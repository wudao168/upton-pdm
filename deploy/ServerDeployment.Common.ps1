function Find-UplmService([ValidateSet('Api', 'MySQL')][string]$Kind) {
    $services = @(Get-Service -Name "UptonPlm$Kind", "UptonPdm$Kind" -ErrorAction SilentlyContinue)
    if ($services.Count -gt 1) { throw "同时发现新旧 UPLM $Kind 服务，无法安全确定操作目标。" }
    if ($services.Count -eq 1) { return $services[0] }
}

function Resolve-UplmServerRoot([string]$InstallRoot) {
    if ($InstallRoot) { return [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\') }
    $defaultRoots = @('C:\UPLM\plm', 'C:\UPLM\pdm')
    $installed = @($defaultRoots | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'app\wwwroot') -PathType Container })
    if ($installed.Count -gt 1) { throw '检测到多个 UPLM 安装目录，请通过 -InstallRoot 指定实际部署。' }
    if ($installed.Count -eq 1) { return $installed[0] }
    return $defaultRoots[0]
}

function Set-UplmPublishedManifest([string]$PreparedPath, [string]$ManifestPath, [string]$ExpectedText) {
    $retryDelays = @(150, 250, 500, 1000, 1500, 2000)
    for ($attempt = 0; ; $attempt++) {
        try {
            if ([IO.File]::ReadAllText($ManifestPath) -cne $ExpectedText) {
                throw '检测到其他发布，已保留当前版本清单。'
            }
            [IO.File]::Replace($PreparedPath, $ManifestPath, [NullString]::Value)
            return
        } catch {
            $errorCode = $_.Exception.GetBaseException().HResult -band 0xffff
            if ($errorCode -notin @(32, 33, 1175) -or ![IO.File]::Exists($PreparedPath)) { throw }
            if ($attempt -ge $retryDelays.Count) {
                throw [IO.IOException]::new("无法替换发布清单（Windows 错误 $errorCode）。请检查文件占用与属性：$ManifestPath", $_.Exception)
            }
            Start-Sleep -Milliseconds $retryDelays[$attempt]
        }
    }
}

function Resolve-UplmSecretsFile([string]$LocalRoot) {
    $current = Join-Path $LocalRoot 'secrets\plm-secrets.json'
    $previous = Join-Path $LocalRoot 'secrets\pdm-secrets.json'
    if (Test-Path -LiteralPath $current -PathType Leaf) {
        if (Test-Path -LiteralPath $previous -PathType Leaf) { throw '同时发现新旧业务凭据，请核对实际运行实例。' }
        return $current
    }
    if (Test-Path -LiteralPath $previous -PathType Leaf) { return $previous }
    return $current
}

function Get-UplmLocalDatabaseConnection([string]$SecretsFile) {
    $database = if ([IO.Path]::GetFileName($SecretsFile) -eq 'pdm-secrets.json') { 'pdm' } else { 'plm' }
    return "Server=127.0.0.1;Port=3308;Database=$database;User ID=${database}_app;GuidFormat=Binary16;SslMode=None;Allow User Variables=true;Connection Timeout=5;Default Command Timeout=30"
}

function Get-UplmServiceEnvironment([string[]]$Entries) {
    $values = @{}
    foreach ($entry in $Entries) {
        if ($entry -match '^([^=]+)=(.*)$') { $values[$Matches[1]] = $Matches[2] }
    }
    return $values
}

function Assert-UplmApiServiceDirectory([string]$Name, [string]$AppDirectory) {
    $registered = Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
    $binary = [regex]::Escape($AppDirectory.TrimEnd('\')) + '\\(?:Pdm|Plm)\.Api\.(?:exe|dll)'
    if (-not $registered -or $registered.PathName -notmatch ('(?:^|\s|\")' + $binary + '(?:\"|\s|$)')) {
        throw '注册的 API 服务不使用本次选定的应用目录。请核对 -InstallRoot。'
    }
}

function Get-UplmUpgradeDatabaseTarget([string]$AppDirectory, [string[]]$EnvironmentEntries, [switch]$AllowLegacyDefaults) {
    $values = Get-UplmServiceEnvironment $EnvironmentEntries
    $environmentName = $values['DOTNET_ENVIRONMENT']
    if (-not $environmentName) { $environmentName = $values['ASPNETCORE_ENVIRONMENT'] }
    if ($environmentName -and $environmentName -notmatch '^[A-Za-z0-9_-]+$') { throw 'API 环境名称无效，请核对服务配置。' }
    $effective = $values['ConnectionStrings__Plm']
    if (-not $effective) { $effective = $values['ConnectionStrings__Pdm'] }
    if (-not $effective) {
        $configFiles = @('appsettings.json')
        if ($environmentName) { $configFiles = @("appsettings.$environmentName.json") + $configFiles }
        foreach ($file in $configFiles) {
            $path = Join-Path $AppDirectory $file
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { continue }
            $config = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
            $effective = $config.ConnectionStrings.Plm
            if ($file -eq 'appsettings.json' -and $effective -eq (Get-UplmLocalDatabaseConnection 'plm-secrets.json')) {
                if ($config.ConnectionStrings.Pdm) { $effective = $config.ConnectionStrings.Pdm }
                elseif ($values['PDM_DB_PASSWORD'] -and -not $values['PLM_DB_PASSWORD']) { $effective = Get-UplmLocalDatabaseConnection 'pdm-secrets.json' }
            }
            if (-not $effective) { $effective = $config.ConnectionStrings.Pdm }
            if ($effective) { break }
        }
    }
    $usedLegacyDefaults = $false
    if (-not $effective) {
        if (-not $AllowLegacyDefaults) { throw '无法从现有 API 配置确定实际数据库。' }
        $effective = Get-UplmLocalDatabaseConnection 'pdm-secrets.json'
        $usedLegacyDefaults = $true
    }
    $connection = [Data.Common.DbConnectionStringBuilder]::new()
    try { $connection.set_ConnectionString($effective) } catch { throw '现有 API 数据库连接配置无效。' }
    $serverKeys = @('Server', 'Host', 'Data Source', 'DataSource', 'Address', 'Addr', 'Network Address')
    $databaseKeys = @('Database', 'Initial Catalog')
    $userKeys = @('User ID', 'UserID', 'Uid', 'User Name', 'Username', 'User')
    $server = @($serverKeys | ForEach-Object { if ($connection.ContainsKey($_)) { $connection[$_] } } | Select-Object -Unique)
    $database = @($databaseKeys | ForEach-Object { if ($connection.ContainsKey($_)) { $connection[$_] } } | Select-Object -Unique)
    $account = @($userKeys | ForEach-Object { if ($connection.ContainsKey($_)) { $connection[$_] } } | Select-Object -Unique)
    $overrideDatabase = $values['PLM_DATABASE_NAME']
    if (-not $overrideDatabase) { $overrideDatabase = $values['PDM_DATABASE_NAME'] }
    if ($overrideDatabase) { $database = @($overrideDatabase) }
    if ($server.Count -ne 1 -or $server[0] -notin @('127.0.0.1', 'localhost') -or $connection['Port'] -ne '3308' -or
        $database.Count -ne 1 -or $database[0] -notmatch '^[A-Za-z0-9_]{1,64}$' -or $database[0] -in @('mysql', 'sys', 'information_schema', 'performance_schema') -or
        $account.Count -ne 1 -or $account[0] -notmatch '^[A-Za-z0-9_]{1,32}$') {
        throw '无法安全确认需要备份和回滚的本机 UPLM 数据库及账号。'
    }
    foreach ($key in $databaseKeys) { [void]$connection.Remove($key) }
    $connection.set_Item('Database', [string]$database[0])
    return [pscustomobject]@{ Database = $database[0]; Account = $account[0]; ConnectionString = $connection.get_ConnectionString(); UsedLegacyDefaults = $usedLegacyDefaults }
}
