[CmdletBinding()]
param([string]$InstallRoot = 'C:\UPLM\pdm')

$ErrorActionPreference = 'Stop'
$serviceName = 'UptonPdmApi'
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

$installRootFull = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$appTarget = Join-Path $installRootFull 'app'
$appSource = Join-Path $serverRoot 'app'
$localRoot = Join-Path $installRootFull 'local'
$secretPath = Join-Path $localRoot 'secrets\pdm-secrets.json'
$runtimeRoot = Join-Path $installRootFull 'runtime'
$service = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
foreach ($required in @($appTarget, $appSource, $secretPath, $runtimeRoot)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "服务器升级所需路径不存在：$required" }
}
if ($null -eq $service) { throw "没有找到服务 $serviceName；此包仅用于升级现有服务器。" }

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

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupRoot = Join-Path $installRootFull "backup\full-upgrade-$stamp"
$backupApp = Join-Path $backupRoot 'app'
$appNext = Join-Path $installRootFull "app-next-$stamp"
$databaseBackup = Join-Path $backupRoot 'pdm.sql'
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
& icacls.exe $rootClient /inheritance:r /grant:r 'Administrators:(F)' 'SYSTEM:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) { throw '无法保护临时数据库备份凭据。' }

New-Item -ItemType Directory -Path $appNext -Force | Out-Null
Get-ChildItem -LiteralPath $appSource -Force | Copy-Item -Destination $appNext -Recurse -Force
Get-ChildItem -LiteralPath $appTarget -File -Filter 'appsettings*.json' | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $appNext $_.Name) -Force
}
if ($serverOnly) {
    $nextWebRoot = Join-Path $appNext 'wwwroot'
    Copy-Item -LiteralPath $previousBootstrapPath -Destination $nextWebRoot -Force
    $previousUpdates = Join-Path $appTarget 'wwwroot\updates'
    if (Test-Path -LiteralPath $previousUpdates -PathType Container) {
        Copy-Item -LiteralPath $previousUpdates -Destination $nextWebRoot -Recurse -Force
    }
}
if (-not (Test-Path -LiteralPath (Join-Path $appNext 'Pdm.Api.dll') -PathType Leaf)) {
    throw '新的 API 暂存目录不完整，尚未切换服务器文件。'
}
& $mysqlDump "--defaults-extra-file=$rootClient" --single-transaction --routines --triggers --hex-blob "--result-file=$databaseBackup" pdm
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $databaseBackup) -or (Get-Item -LiteralPath $databaseBackup).Length -eq 0) {
    throw '数据库备份失败，尚未替换任何程序文件。'
}
# MySQL conditional comments wrapping a trigger must not contain the SIGNAL
# statement terminator before the closing comment.  Keep the dump compatible
# with the bundled mysql client used for rollback.
$dumpText = [IO.File]::ReadAllText($databaseBackup, [Text.Encoding]::UTF8)
$signalTriggerPattern = '(?m)(/\*!\d+ TRIGGER [^\r\n]*SIGNAL SQLSTATE [^\r\n]*); (\*/;;)$'
$normalizedDumpText = [Text.RegularExpressions.Regex]::Replace($dumpText, $signalTriggerPattern, '$1 $2')
if ($normalizedDumpText -ne $dumpText) {
    [IO.File]::WriteAllText($databaseBackup, $normalizedDumpText, [Text.UTF8Encoding]::new($false))
}

$apiRegistryPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$serviceName"
$previousEnvironment = @((Get-ItemProperty -LiteralPath $apiRegistryPath -Name Environment -ErrorAction SilentlyContinue).Environment)
$previewWorkerPath = Join-Path $appTarget 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe'
$updatedEnvironment = @($previousEnvironment | Where-Object { $_ -and $_ -notlike 'PDM_PREVIEW_WORKER_PATH=*' }) + "PDM_PREVIEW_WORKER_PATH=$previewWorkerPath"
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
    param([string]$MySqlPath, [string]$ClientDefaultsPath, [string]$BackupPath)

    # Do not pipe Get-Content to mysql: Windows PowerShell turns batched lines into
    # text objects and can corrupt an extended INSERT in a SQL dump. cmd redirection
    # passes the original backup bytes directly to mysql's standard input.
    $command = '""{0}" --defaults-extra-file="{1}" --binary-mode=1 pdm < "{2}""' -f $MySqlPath, $ClientDefaultsPath, $BackupPath
    & $env:ComSpec /d /s /c $command
    if ($LASTEXITCODE -ne 0) { throw "数据库恢复失败，退出码：$LASTEXITCODE" }
}
try {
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
        if ($bootstrap.ConfigurationVersion -ne $previousBootstrap.ConfigurationVersion -or
            $bootstrap.Desktop.Version -ne $previousBootstrap.Desktop.Version -or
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

    $appliedMigrations = @(& $mysql "--defaults-extra-file=$rootClient" --batch --skip-column-names --execute 'SELECT version FROM pdm.pdm_schema_migration ORDER BY version')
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
            & $mysql "--defaults-extra-file=$rootClient" --execute 'DROP DATABASE IF EXISTS pdm; CREATE DATABASE pdm CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;'
            if ($LASTEXITCODE -ne 0) { throw "程序升级失败且数据库重建失败。原始错误：$originalError" }
            try {
                Restore-DatabaseBackup -MySqlPath $mysql -ClientDefaultsPath $rootClient -BackupPath $databaseBackup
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
