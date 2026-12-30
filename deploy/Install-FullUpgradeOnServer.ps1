[CmdletBinding()]
param([string]$InstallRoot, [PSCredential]$PlmCredential)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServerDeployment.Common.ps1')
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请使用管理员 PowerShell 执行完整升级。'
}

$serverRoot = Split-Path -Parent $PSCommandPath
$packageRoot = Split-Path -Parent $serverRoot
$manifestPath = Join-Path $packageRoot 'manifest.json'
$verifyScript = Join-Path $packageRoot 'Verify-FullUpgradePackage.ps1'
& $verifyScript -PackageRoot $packageRoot
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$serverOnly = $manifest.scope -eq 'web-api-database-preview-worker'

$installRootFull = Resolve-UplmServerRoot $InstallRoot
$appTarget = Join-Path $installRootFull 'app'
$appSource = Join-Path $serverRoot 'app'
$localRoot = Join-Path $installRootFull 'local'
$secretPath = Resolve-UplmSecretsFile $localRoot
$runtimeRoot = Join-Path $installRootFull 'runtime'
$service = Find-UplmService Api
foreach ($required in @($appTarget, $appSource, $secretPath, $runtimeRoot)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "服务器升级所需路径不存在：$required" }
}
if ($null -eq $service) { throw '没有找到 UPLM API 服务；此包仅用于升级现有服务器。' }
$serviceName = $service.Name
Assert-UplmApiServiceDirectory $serviceName $appTarget
$apiRegistryPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$previousEnvironment = @((Get-ItemProperty -LiteralPath $apiRegistryPath -Name Environment -ErrorAction SilentlyContinue).Environment)
$databaseTarget = Get-UplmUpgradeDatabaseTarget $appTarget $previousEnvironment
$databaseName = $databaseTarget.Database
$databaseAccount = $databaseTarget.Account

$mysqlHome = Get-ChildItem -LiteralPath $runtimeRoot -Directory -Filter 'mysql-*-winx64' |
    Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'bin\mysqldump.exe') } |
    Sort-Object Name -Descending |
    Select-Object -First 1
if ($null -eq $mysqlHome) { throw "没有找到服务器 MySQL 运行目录：$runtimeRoot" }
$mysql = Join-Path $mysqlHome.FullName 'bin\mysql.exe'
$mysqlDump = Join-Path $mysqlHome.FullName 'bin\mysqldump.exe'

$secrets = Get-Content -LiteralPath $secretPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace([string]$secrets.mysqlRootPassword)) {
    throw '服务器密钥文件缺少 mysqlRootPassword。'
}

$service.Refresh()
if ($service.Status -ne 'Running') {
    throw "服务 $serviceName 当前不是 Running；请先恢复旧 API 并确认健康检查通过。"
}
try {
    $preflightHealth = Invoke-RestMethod 'http://127.0.0.1:5080/health' -TimeoutSec 5
}
catch {
    throw '升级前 API 健康检查失败；请先恢复旧 API。'
}
if ($preflightHealth.status -ne 'ok' -or $preflightHealth.database -ne 'MySql') {
    throw '升级前 API 或 MySQL 状态不健康，已停止升级。'
}
$previousBootstrap = $null
$runtimeDataDirectories = @('data', '.data')
foreach ($name in $runtimeDataDirectories) {
    if ((Test-Path -LiteralPath (Join-Path $appTarget $name) -PathType Container) -and
        (Test-Path -LiteralPath (Join-Path $appSource $name))) {
        throw "升级包包含正在使用的运行数据目录 $name，已停止升级。"
    }
}
if ($serverOnly) {
    $previousBootstrapPath = Join-Path $appTarget 'wwwroot\client-bootstrap.json'
    if (-not (Test-Path -LiteralPath $previousBootstrapPath -PathType Leaf)) {
        throw '服务器原有客户端配置不存在，不能执行仅服务器升级。'
    }
    $previousBootstrap = Get-Content -LiteralPath $previousBootstrapPath -Raw -Encoding UTF8 | ConvertFrom-Json
}

if ($manifest.createP702245A1 -eq $true -and !$PlmCredential) {
    $PlmCredential = Get-Credential -Message '请输入有历史 BOM 核对和 U9C BOM 维护权限的 PLM 账号。升级通过后将自动补建 P702245 电气件 A1。'
    if (!$PlmCredential) { throw '未提供本次自动补建所需的 PLM 登录凭据，已停止升级。' }
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupRoot = Join-Path $installRootFull "backup\full-upgrade-$stamp"
$backupApp = Join-Path $backupRoot 'app'
$appNext = Join-Path $installRootFull "app-next-$stamp"
$databaseBackup = Join-Path $backupRoot "$databaseName.sql"
$rootClient = Join-Path $backupRoot 'mysql-root-client.ini'
New-Item -ItemType Directory -Path $backupRoot -Force | Out-Null
[IO.File]::WriteAllLines($rootClient, @(
    '[client]',
    'user=root',
    "password=$($secrets.mysqlRootPassword)",
    'host=127.0.0.1',
    'port=3308',
    'protocol=TCP'
), (New-Object Text.UTF8Encoding($false)))
& icacls.exe $rootClient /inheritance:r /grant:r '*S-1-5-32-544:(F)' '*S-1-5-18:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) { throw '无法保护临时数据库备份凭据。' }

New-Item -ItemType Directory -Path $appNext -Force | Out-Null
Get-ChildItem -LiteralPath $appSource -Force | Copy-Item -Destination $appNext -Recurse -Force
Get-ChildItem -LiteralPath $appTarget -File -Filter 'appsettings*.json' | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $appNext $_.Name) -Force
}
if ($serverOnly) {
    $nextWebRoot = Join-Path $appNext 'wwwroot'
    . (Join-Path $serverRoot 'SystemReleaseHistory.ps1')
    Set-UplmServerReleaseMetadata -Bootstrap $previousBootstrap -Version $manifest.version `
        -ReleaseNote $manifest.releaseNote -ReleasedAt $manifest.createdAt
    $nextBootstrapPath = Join-Path $nextWebRoot 'client-bootstrap.json'
    [IO.File]::WriteAllText($nextBootstrapPath, ($previousBootstrap | ConvertTo-Json -Depth 24), [Text.UTF8Encoding]::new($false))
    $previousUpdates = Join-Path $appTarget 'wwwroot\updates'
    if (Test-Path -LiteralPath $previousUpdates -PathType Container) {
        Copy-Item -LiteralPath $previousUpdates -Destination $nextWebRoot -Recurse -Force
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $appNext 'Pdm.Api.dll') -PathType Leaf)) {
    throw '新的 API 暂存目录不完整，尚未切换服务器文件。'
}
$previewWorkerPath = Join-Path $appTarget 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe'
$updatedEnvironment = @($previousEnvironment | Where-Object {
    $_ -and $_ -notmatch '^(PLM_PREVIEW_WORKER_PATH|PLM_DATABASE_NAME|ConnectionStrings__Plm)='
}) + @("PLM_PREVIEW_WORKER_PATH=$previewWorkerPath", "PLM_DATABASE_NAME=$databaseName", "ConnectionStrings__Plm=$($databaseTarget.ConnectionString)")
$deploymentStarted = $false
$originalAppMoved = $false
$newAppActivated = $false
$databaseMayHaveChanged = $false
$carriedDataDirectories = @()
function Move-RuntimeDataDirectory {
    param([string]$SourceApp, [string]$DestinationApp, [string]$Name)

    $source = [IO.Path]::GetFullPath((Join-Path (Resolve-Path -LiteralPath $SourceApp).ProviderPath $Name))
    $destination = [IO.Path]::GetFullPath((Join-Path (Resolve-Path -LiteralPath $DestinationApp).ProviderPath $Name))
    foreach ($path in @($source, $destination)) {
        if (-not $path.StartsWith($installRootFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw "运行数据目录越界：$path"
        }
    }
    [IO.Directory]::Move($source, $destination)
}

function Restore-DatabaseBackup {
    param([string]$MySqlPath, [string]$ClientDefaultsPath, [string]$BackupPath, [string]$DatabaseName)

    # Send the original SQL bytes straight to the client without text or shell conversion.
    $start = [Diagnostics.ProcessStartInfo]::new($MySqlPath)
    $start.Arguments = '"--defaults-file={0}" --no-login-paths --binary-mode=1 "{1}"' -f $ClientDefaultsPath, $DatabaseName
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $source = [IO.File]::OpenRead($BackupPath)
    try {
        $process = [Diagnostics.Process]::Start($start)
        try {
            $source.CopyTo($process.StandardInput.BaseStream)
            $process.StandardInput.Close()
            $process.WaitForExit()
            if ($process.ExitCode -ne 0) { throw "数据库恢复失败，退出码：$($process.ExitCode)" }
        } finally { $process.Dispose() }
    } finally { $source.Dispose() }
}
function Get-DatabaseIdentity {
    $query = "SELECT @@server_uuid, @@datadir, EXISTS(SELECT 1 FROM mysql.user WHERE User = '$databaseAccount');"
    $row = @(& $mysql "--defaults-file=$rootClient" --no-login-paths --connect-timeout=5 --batch --unbuffered --raw --skip-column-names "--database=$databaseName" "--execute=$query")
    if ($LASTEXITCODE -ne 0 -or $row.Count -ne 1) { throw '无法核对将操作的 MySQL 实例与数据库。' }
    $facts = $row[0] -split "`t"
    if ($facts.Count -ne 3 -or $facts[0] -notmatch '^[a-f0-9-]{36}$' -or $facts[2] -ne '1' -or
        $facts[1].Replace('/', '\').TrimEnd('\') -ne (Join-Path $localRoot 'mysql\data')) {
        throw 'MySQL 实例、数据目录或应用账号与升级目标不匹配。'
    }
    return $facts[0]
}
try {
    $databaseIdentity = Get-DatabaseIdentity
    Stop-Service -Name $serviceName -Force
    $service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        $serviceProcess = Get-CimInstance Win32_Service -Filter "Name='$serviceName'" -ErrorAction SilentlyContinue
        if ($null -eq $serviceProcess -or $serviceProcess.ProcessId -eq 0) { break }
        Start-Sleep -Milliseconds 500
    }
    if ($serviceProcess -and $serviceProcess.ProcessId -gt 0) {
        throw "服务进程仍未退出：PID $($serviceProcess.ProcessId)"
    }
    $deploymentStarted = $true

    & $mysqlDump "--defaults-file=$rootClient" --no-login-paths --single-transaction --routines --triggers --hex-blob "--result-file=$databaseBackup" $databaseName
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $databaseBackup -PathType Leaf) -or (Get-Item -LiteralPath $databaseBackup).Length -eq 0) {
        throw '数据库备份失败，尚未替换任何程序文件。'
    }
    # Normalize the bundled client's conditional-comment syntax for trigger statements.
    $dumpText = [IO.File]::ReadAllText($databaseBackup, [Text.Encoding]::UTF8)
    $signalTriggerPattern = '(?m)(/\*!\d+ TRIGGER [^\r\n]*SIGNAL SQLSTATE [^\r\n]*); (\*/;;)$'
    $normalizedDumpText = [Text.RegularExpressions.Regex]::Replace($dumpText, $signalTriggerPattern, '$1 $2')
    if ($normalizedDumpText -ne $dumpText) {
        [IO.File]::WriteAllText($databaseBackup, $normalizedDumpText, [Text.UTF8Encoding]::new($false))
    }
    $databaseBackupHash = (Get-FileHash -LiteralPath $databaseBackup -Algorithm SHA256).Hash

    $appTargetFull = [IO.Path]::GetFullPath($appTarget)
    $appNextFull = [IO.Path]::GetFullPath($appNext)
    if (-not $appTargetFull.StartsWith($installRootFull + '\', [StringComparison]::OrdinalIgnoreCase) -or
        -not $appNextFull.StartsWith($installRootFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "应用目录越界：$appTargetFull"
    }
    Move-Item -LiteralPath $appTargetFull -Destination $backupApp
    $originalAppMoved = $true
    Move-Item -LiteralPath $appNextFull -Destination $appTargetFull
    $newAppActivated = $true
    foreach ($name in $runtimeDataDirectories) {
        if (-not (Test-Path -LiteralPath (Join-Path $backupApp $name) -PathType Container)) { continue }
        Move-RuntimeDataDirectory -SourceApp $backupApp -DestinationApp $appTargetFull -Name $name
        $carriedDataDirectories += $name
    }
    Set-ItemProperty -LiteralPath $apiRegistryPath -Name Environment -Value $updatedEnvironment

    $databaseMayHaveChanged = $true
    Start-Service -Name $serviceName
    $health = $null
    for ($attempt = 0; $attempt -lt 120; $attempt++) {
        try {
            $health = Invoke-RestMethod 'http://127.0.0.1:5080/health' -TimeoutSec 3
            if ($health.status -eq 'ok' -and $health.database -eq 'MySql') { break }
        }
        catch { }
        Start-Sleep -Seconds 1
    }
    if ($null -eq $health -or $health.status -ne 'ok' -or $health.database -ne 'MySql') {
        throw 'API 启动或数据库迁移失败，健康检查未通过。'
    }

    $bootstrap = Invoke-RestMethod 'http://127.0.0.1:5173/client-bootstrap.json' -TimeoutSec 5
    if ($serverOnly) {
        if ($bootstrap.ConfigurationVersion -ne $manifest.version -or
            $bootstrap.ReleaseHistory[0].Version -ne $manifest.version) {
            throw '服务器升级后的网页版本或更新日志与升级包不一致。'
        }
        if ($bootstrap.Desktop.Version -ne $previousBootstrap.Desktop.Version -or
            $bootstrap.SolidWorksAddin.Version -ne $previousBootstrap.SolidWorksAddin.Version) {
            throw '仅服务器升级后客户端版本发生变化，已停止升级。'
        }
    }
    else {
        if ($bootstrap.ConfigurationVersion -ne $manifest.version) {
            throw "服务器客户端升级版本错误：$($bootstrap.ConfigurationVersion)"
        }
        if ($bootstrap.Desktop.Version -ne $manifest.desktopVersion) {
            throw "服务器桌面客户端版本错误：$($bootstrap.Desktop.Version)"
        }
        if ($bootstrap.SolidWorksAddin.Version -ne $manifest.solidWorksAddinVersion) {
            throw "服务器 SolidWorks 插件版本错误：$($bootstrap.SolidWorksAddin.Version)"
        }
    }
    $web = Invoke-WebRequest 'http://127.0.0.1:5173/' -UseBasicParsing -TimeoutSec 5
    if ($web.StatusCode -ne 200) { throw "网页健康检查失败：HTTP $($web.StatusCode)" }

    $migrationTableQuery = "SELECT table_name FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name IN ('plm_schema_migration','pdm_schema_migration');"
    $migrationTables = @(& $mysql "--defaults-file=$rootClient" --no-login-paths --batch --unbuffered --skip-column-names "--database=$databaseName" "--execute=$migrationTableQuery")
    if ($LASTEXITCODE -ne 0 -or $migrationTables.Count -eq 0) {
        throw '无法确认现有数据库的迁移记录表。'
    }
    $migrationTable = $migrationTables[0]
    if ($migrationTables.Count -eq 2) {
        $historyQuery = 'SELECT EXISTS(SELECT 1 FROM plm_schema_migration), EXISTS(SELECT 1 FROM pdm_schema_migration);'
        $rows = @(& $mysql "--defaults-file=$rootClient" --no-login-paths --batch --unbuffered --skip-column-names "--database=$databaseName" "--execute=$historyQuery")
        if ($LASTEXITCODE -ne 0 -or $rows.Count -ne 1 -or $rows[0] -notmatch '^([01])\t([01])$') {
            throw '无法核对新旧数据库迁移台账。'
        }
        if ($Matches[1] -eq '1' -and $Matches[2] -eq '1') { throw '数据库同时包含两份有记录的迁移台账，请先核对历史迁移记录。' }
        $migrationTable = if ($Matches[2] -eq '1') { 'pdm_schema_migration' } else { 'plm_schema_migration' }
    }
    if ($migrationTable -notin @('plm_schema_migration', 'pdm_schema_migration')) { throw '无法确认现有数据库的迁移记录表。' }
    $appliedMigrations = @(& $mysql "--defaults-file=$rootClient" --no-login-paths --batch --unbuffered --skip-column-names "--database=$databaseName" "--execute=SELECT version FROM $migrationTable ORDER BY version")
    if ($LASTEXITCODE -ne 0) { throw '无法读取数据库迁移记录。' }
    $missingMigrations = @($manifest.databaseMigrations | Where-Object { $_ -notin $appliedMigrations })
    if ($missingMigrations.Count -gt 0) {
        throw "数据库迁移未完整应用：$($missingMigrations -join ', ')"
    }

    $receiptRoot = Join-Path $installRootFull 'deployment-receipts'
    New-Item -ItemType Directory -Path $receiptRoot -Force | Out-Null
    [ordered]@{
        deployedAt = [DateTimeOffset]::Now.ToString('O')
        version = $manifest.version
        desktopVersion = $bootstrap.Desktop.Version
        solidWorksAddinVersion = $bootstrap.SolidWorksAddin.Version
        scope = $manifest.scope
        backupRoot = $backupRoot
        databaseBackup = $databaseBackup
        migrationCount = @($manifest.databaseMigrations).Count
        latestMigration = @($manifest.databaseMigrations)[-1]
        health = $health.status
        database = $health.database
        databaseName = $databaseName
        clientBootstrapVersion = $bootstrap.ConfigurationVersion
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $receiptRoot "full-upgrade-$stamp.json") -Encoding UTF8
}
catch {
    $originalError = $_
    if ($deploymentStarted) {
        $currentService = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        if ($currentService -and $currentService.Status -ne 'Stopped') {
            Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue
            $currentService.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
        }
        if ($newAppActivated -and (Test-Path -LiteralPath $appTarget)) {
            foreach ($name in $carriedDataDirectories) {
                Move-RuntimeDataDirectory -SourceApp $appTarget -DestinationApp $backupApp -Name $name
            }
            Move-Item -LiteralPath $appTarget -Destination (Join-Path $backupRoot 'failed-app')
        }
        if ($originalAppMoved -and (Test-Path -LiteralPath $backupApp)) {
            Move-Item -LiteralPath $backupApp -Destination $appTarget
        }
        Set-ItemProperty -LiteralPath $apiRegistryPath -Name Environment -Value $previousEnvironment

        if ($databaseMayHaveChanged) {
            if ((Get-DatabaseIdentity) -ne $databaseIdentity -or
                -not (Test-Path -LiteralPath $databaseBackup -PathType Leaf) -or
                (Get-FileHash -LiteralPath $databaseBackup -Algorithm SHA256).Hash -ne $databaseBackupHash) {
                throw '回滚前 MySQL 实例身份或备份校验不一致。已保留原始备份，未删除数据库。'
            }
            $quotedDatabase = [char]96 + $databaseName + [char]96
            & $mysql "--defaults-file=$rootClient" --no-login-paths "--execute=DROP DATABASE IF EXISTS $quotedDatabase; CREATE DATABASE $quotedDatabase CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;"
            if ($LASTEXITCODE -ne 0) { throw "程序升级失败且数据库重建失败。原始错误：$originalError" }
            try {
                Restore-DatabaseBackup -MySqlPath $mysql -ClientDefaultsPath $rootClient -BackupPath $databaseBackup -DatabaseName $databaseName
            }
            catch {
                throw "程序升级失败且数据库恢复失败。备份位于：$databaseBackup。原始错误：$originalError；恢复错误：$($_.Exception.Message)"
            }
        }
        Start-Service -Name $serviceName
    }
    throw $originalError
}
finally {
    if (Test-Path -LiteralPath $rootClient) { Remove-Item -LiteralPath $rootClient -Force }
    if (Test-Path -LiteralPath $appNext) { Remove-Item -LiteralPath $appNext -Recurse -Force }
}

Write-Host "UPLM 全量升级完成：$($manifest.version)" -ForegroundColor Green
Write-Host "桌面客户端版本：$($bootstrap.Desktop.Version)；SolidWorks 插件版本：$($bootstrap.SolidWorksAddin.Version)"
Write-Host "API 与数据库备份：$backupRoot"
if ($serverOnly) {
    Write-Host '现有客户端配置和自动更新文件已保留，本次未提供或升级客户端。'
}
else {
    Write-Host '现有客户端与 SolidWorks 插件将在程序正常退出后通过服务器发布文件自动升级。'
}

if ($manifest.createP702245A1 -eq $true) {
    # U9C 有独立事务。API 升级提交后再执行，避免外部写入后触发升级回滚。
    $backfillTimer = [Diagnostics.Stopwatch]::StartNew()
    $backfillRecord = [ordered]@{
        version = $manifest.version
        checkedAt = [DateTimeOffset]::Now.ToString('O')
        project = 'P702245'
        status = '需复核'
        report = $null
        receipt = $null
        message = $null
    }
    try {
        $result = & (Join-Path $serverRoot 'Check-P702245ElectricalBackfill.ps1') `
            -ServerUrl 'http://127.0.0.1:5173' -OutputDirectory $receiptRoot `
            -CreateA1 -AfterUpgrade -Credential $PlmCredential
        $backfillRecord.status = $result.status
        $backfillRecord.report = $result.report
        $backfillRecord.receipt = $result.receipt
    }
    catch {
        $backfillRecord.message = $_.Exception.Message
        Write-Warning "P702245 电气件 A1 补建需复核。$($backfillRecord.message)"
    }
    finally { $PlmCredential = $null }
    $backfillRecord.elapsedMilliseconds = $backfillTimer.ElapsedMilliseconds
    $backfillSummary = Join-Path $receiptRoot "full-upgrade-$stamp-P702245.json"
    $backfillRecord | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backfillSummary -Encoding UTF8
    Write-Host "P702245 电气件 A1 $($backfillRecord.status)，升级补建记录 $backfillSummary"
}
