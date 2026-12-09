[CmdletBinding(DefaultParameterSetName = 'Drive')]
param(
    [Parameter(Mandatory = $true)][string]$LanBaseUrl,
    [string]$InstallRoot = 'C:\UPLM\plm',
    [switch]$UsePreparedEnvironment,
    [Parameter(ParameterSetName = 'Drive')][string]$DataDrive = 'D:',
    [Parameter(Mandatory = $true, ParameterSetName = 'Share')][string]$BusinessRoot,
    [string]$BackupRoot
)

$ErrorActionPreference = 'Stop'

function Resolve-SetupDirectory([string]$Path, [string]$Label, [switch]$ShareOnly, [switch]$LocalOnly) {
    $value = $Path.Trim().Replace('/', '\')
    $share = [regex]::Match($value, '^\\\\[^\\.?][^\\]*\\(?<name>[^\\]+)(?:\\|$)')
    $isShare = $share.Success
    $isLocal = $value -match '^[A-Za-z]:\\'
    if ((!$isShare -and !$isLocal) -or ($ShareOnly -and !$isShare) -or ($LocalOnly -and !$isLocal)) {
        throw "$Label 必须是可访问的绝对目录。共享位置请使用 \\服务器\共享名\子目录。"
    }
    if ($isShare -and $share.Groups['name'].Value -match '^(?:[A-Z]|ADMIN|IPC)\$$') {
        throw "$Label 不能使用 Windows 管理共享，请使用明确配置的业务或备份共享。"
    }
    try {
        $full = [IO.Path]::GetFullPath($value).TrimEnd('\')
        $root = [IO.Path]::GetPathRoot($full + '\')
    } catch {
        throw "$Label 路径无效：$value"
    }
    if ($full.Equals($root.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase)) {
        throw "$Label 请使用子目录。"
    }
    if (!(Test-Path -LiteralPath $root -PathType Container)) {
        throw "$Label 所在磁盘或共享不可访问：$root"
    }
    if ($isLocal) {
        $driveType = [IO.DriveInfo]::new($root).DriveType
        if ($driveType -eq [IO.DriveType]::Network) {
            throw "$Label 使用了映射盘符，请改用 UNC 共享目录。"
        }
        if ($LocalOnly -and $driveType -ne [IO.DriveType]::Fixed) {
            throw "$Label 必须位于服务器本机固定磁盘：$root"
        }
    }
    for ($current = $full; $current -and $current.Length -ge $root.Length; $current = [IO.Path]::GetDirectoryName($current)) {
        try {
            $item = Get-Item -LiteralPath $current -Force -ErrorAction Stop
        } catch [System.Management.Automation.ItemNotFoundException] {
            continue
        } catch {
            throw "$Label 无法核对目录：$current"
        }
        if (!$item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$Label 必须使用普通目录，路径包含文件或链接：$current"
        }
    }
    return $full
}

function Assert-SetupDirectoriesSeparate([string]$First, [string]$Second) {
    $firstPrefix = $First + '\'
    $secondPrefix = $Second + '\'
    if ($firstPrefix.StartsWith($secondPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        $secondPrefix.StartsWith($firstPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "首装目录不能相同或互相包含：$First、$Second"
    }
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '请使用管理员 PowerShell 执行服务器首装。' }
try { $lanUri = [Uri]$LanBaseUrl.TrimEnd('/') } catch { throw "内网访问地址无效：$LanBaseUrl" }
if (-not $lanUri.IsAbsoluteUri -or $lanUri.Scheme -notin @('http', 'https')) { throw 'LanBaseUrl 必须是完整 HTTP/HTTPS 地址，例如 http://10.7.7.62:5173。' }
if ($lanUri.Port -ne 5173) { throw 'LanBaseUrl 必须使用 UPLM 网页端口 5173。' }
$LanBaseUrl = $lanUri.AbsoluteUri.TrimEnd('/')

$serverOs = Get-CimInstance Win32_OperatingSystem
if ($serverOs.Caption -notmatch 'Windows Server' -or [version]$serverOs.Version -lt [version]'10.0.17763') { throw '此首装包仅支持 Windows Server 2019 x64 或更高版本。' }
$serverRoot = Split-Path -Parent $PSCommandPath
$packageRoot = Split-Path -Parent $serverRoot
$manifestPath = Join-Path $packageRoot 'manifest.json'
$appSource = Join-Path $serverRoot 'app'
$mysqlZip = Join-Path $serverRoot 'mysql-8.4.11-winx64.zip'
$vcRedist = Join-Path $serverRoot 'vc_redist.x64.exe'
$clientRoot = Join-Path $packageRoot 'Client'
$requiredFiles = @($manifestPath, (Join-Path $appSource 'Pdm.Api.exe'), (Join-Path $appSource 'Pdm.Api.dll'), (Join-Path $clientRoot 'Install-UPLMClient.ps1'), (Join-Path $clientRoot 'Uninstall-UPLMClient.ps1'))
if (-not $UsePreparedEnvironment) { $requiredFiles += @($mysqlZip, $vcRedist) }
foreach ($required in $requiredFiles) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "部署包不完整：$required" }
}
if (Get-Service -Name 'UptonPlmApi', 'UptonPdmApi' -ErrorAction SilentlyContinue) { throw '已检测到 UPLM API 服务。请按现有环境的迁移或升级流程处理。' }
$installRootFull = Resolve-SetupDirectory $InstallRoot '程序安装目录' -LocalOnly
if (Test-Path -LiteralPath (Join-Path $installRootFull 'app\Pdm.Api.exe')) { throw "目标目录已经包含 UPLM 应用：$installRootFull" }

if ($PSCmdlet.ParameterSetName -eq 'Share') {
    $businessRootFull = Resolve-SetupDirectory $BusinessRoot '业务存储目录' -ShareOnly
} else {
    if ($DataDrive.Trim() -notmatch '^([a-zA-Z])(?::[/\\]?)?$') {
        throw '业务存储盘符无效，请输入 D: 这类本机盘符。'
    }
    $businessRootFull = Resolve-SetupDirectory ($Matches[1].ToUpperInvariant() + ':\PDM') '业务存储目录' -LocalOnly
}
$appData = [Environment]::GetFolderPath([Environment+SpecialFolder]::CommonApplicationData)
if ([string]::IsNullOrWhiteSpace($appData)) { throw '无法确定服务器的 ProgramData 目录，首装已停止。' }
$machineStorage = Resolve-SetupDirectory (Join-Path $appData 'UPTON-PLM') '本机工作和日志目录' -LocalOnly
Assert-SetupDirectoriesSeparate $businessRootFull $installRootFull
Assert-SetupDirectoriesSeparate $businessRootFull $machineStorage
Assert-SetupDirectoriesSeparate $installRootFull $machineStorage
$backupRootFull = ''
if (![string]::IsNullOrWhiteSpace($BackupRoot)) {
    $backupRootFull = Resolve-SetupDirectory $BackupRoot '备份目标根目录'
    foreach ($root in @($installRootFull, $businessRootFull, $machineStorage)) {
        Assert-SetupDirectoriesSeparate $backupRootFull $root
    }
}
$businessPaths = [ordered]@{}
foreach ($name in @('Vault', 'Release', 'MaterialAttachments', 'ProgramTemplates', 'StandardStructures')) {
    $businessPaths[$name] = Resolve-SetupDirectory (Join-Path $businessRootFull $name) '业务分类目录'
}
$workPaths = [ordered]@{}
foreach ($relative in @('Work\Uploads', 'Work\BrowserCadArchives', 'Work\Conversion', 'Logs\Clients')) {
    $workPaths[$relative] = Resolve-SetupDirectory (Join-Path $machineStorage $relative) '本机工作和日志目录' -LocalOnly
}

$occupiedPorts = @(5080, 5173)
if (-not $UsePreparedEnvironment) {
    if (Get-Service -Name 'UptonPlmMySQL', 'UptonPdmMySQL' -ErrorAction SilentlyContinue) { throw '已检测到 UPLM MySQL 服务。请先核对预装环境或迁移流程。' }
    $occupiedPorts += 3308
}
foreach ($port in $occupiedPorts) {
    if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue | Select-Object -First 1) { throw "端口 $port 已被占用，首装已停止。" }
}

$runtimeRoot = Join-Path $installRootFull 'runtime'
$mysqlHome = Join-Path $runtimeRoot 'mysql-8.4.11-winx64'
$localRoot = Join-Path $installRootFull 'local'
$secretsRoot = Join-Path $localRoot 'secrets'
$secretPath = Join-Path $secretsRoot 'plm-secrets.json'
$rootClient = Join-Path $secretsRoot 'mysql-root-client.ini'
$myIni = Join-Path $localRoot 'mysql\my.ini'
$mysqlData = Join-Path $localRoot 'mysql\data'
$mysqld = Join-Path $mysqlHome 'bin\mysqld.exe'
$mysql = Join-Path $mysqlHome 'bin\mysql.exe'
$appTarget = Join-Path $installRootFull 'app'
$dataProtectionRoot = Join-Path $installRootFull 'secrets\data-protection-keys'
$rebootRequired = $false

if ($UsePreparedEnvironment) {
    $environmentStatusPath = Join-Path $localRoot 'environment-status.json'
    foreach ($required in @($environmentStatusPath, $mysqld, $mysql, $myIni, $rootClient)) {
        if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "预装环境文件缺失：$required" }
    }
    if ((Test-Path -LiteralPath $secretPath) -or (Test-Path -LiteralPath (Join-Path $secretsRoot 'pdm-secrets.json'))) {
        throw '目标目录已有业务凭据。请先核对是否为已有部署或上一次首装未完成。'
    }

    $environmentStatus = Get-Content -LiteralPath $environmentStatusPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($environmentStatus.format -eq 'upton-pdm-server-environment-v1' -or (Get-Service -Name 'UptonPdmMySQL' -ErrorAction SilentlyContinue)) {
        throw '检测到旧 PDM 预装环境。请保留原服务和数据，按迁移流程处理后再部署。'
    }
    if ($environmentStatus.format -ne 'upton-plm-server-environment-v1' -or $environmentStatus.mysqlVersion -ne '8.4.11' -or
        $environmentStatus.mysqlService -ne 'UptonPlmMySQL' -or $environmentStatus.mysqlHost -ne '127.0.0.1' -or $environmentStatus.mysqlPort -ne 3308) {
        throw '预装环境收据与本次首装所需的 MySQL 配置不一致。'
    }

    $mysqlService = Get-CimInstance Win32_Service -Filter "Name = 'UptonPlmMySQL'"
    $binaryPath = [regex]::Escape($mysqld)
    $configPath = [regex]::Escape($myIni)
    $expectedCommand = '^(?:"{0}"|{0})\s+(?:"--defaults-file={1}"|--defaults-file=(?:"{1}"|{1}))\s+"?UptonPlmMySQL"?\s*$' -f $binaryPath, $configPath
    if ($mysqlService.State -ne 'Running' -or $mysqlService.PathName -notmatch $expectedCommand) {
        throw '预装的 UptonPlmMySQL 未运行，或服务使用了其他程序与配置路径。'
    }
    $mysqlListeners = @(Get-NetTCPConnection -State Listen -LocalPort 3308 -ErrorAction SilentlyContinue)
    if ($mysqlListeners.Count -ne 1 -or $mysqlListeners[0].LocalAddress -ne '127.0.0.1') {
        throw '预装 MySQL 必须由本次核对的服务独占监听 127.0.0.1:3308。'
    }
    $listenerPid = $mysqlListeners[0].OwningProcess
    if ($listenerPid -ne $mysqlService.ProcessId) {
        # The Windows service monitor can start another mysqld process to own the socket.
        $mysqlProcess = Get-CimInstance Win32_Process -Filter "ProcessId = $listenerPid"
        if ($mysqlProcess.ParentProcessId -ne $mysqlService.ProcessId -or $mysqlProcess.ExecutablePath -ne $mysqld) {
            throw '预装 MySQL 的监听进程不属于本次核对的服务。'
        }
    }

    $rootClientLines = @(Get-Content -LiteralPath $rootClient -Encoding UTF8)
    $expectedOptions = @('[client]', 'user=root', 'host=127.0.0.1', 'port=3308', 'protocol=TCP')
    if ($rootClientLines.Count -ne 6 -or ($rootClientLines[0, 1, 3, 4, 5] -join "`n") -cne ($expectedOptions -join "`n") -or
        $rootClientLines[2] -cnotmatch '^password="(MysqlRoot![A-Za-z0-9_-]{24,})"$') {
        throw '预装 MySQL 管理凭据格式不匹配，请先运行环境核验。'
    }
    $mysqlRootPassword = $Matches[1]
    $verifySql = @'
SELECT @@version, @@port, @@bind_address, @@datadir,
       EXISTS(SELECT 1 FROM information_schema.schemata WHERE LOWER(schema_name) IN ('plm', 'pdm')),
       EXISTS(SELECT 1 FROM mysql.user WHERE LOWER(user) IN ('plm_app', 'pdm_app'));
'@
    $databaseFacts = & $mysql "--defaults-file=$rootClient" --no-login-paths --connect-timeout=5 --ssl-mode=REQUIRED --batch --unbuffered --raw --skip-column-names "--execute=$verifySql"
    if ($LASTEXITCODE -ne 0 -or @($databaseFacts).Count -ne 1) { throw '无法使用预装凭据登录 MySQL 并核对环境。' }
    $facts = $databaseFacts -split "`t"
    if ($facts.Count -ne 6 -or $facts[0] -ne '8.4.11' -or $facts[1] -ne '3308' -or $facts[2] -ne '127.0.0.1' -or
        $facts[3].Replace('/', '\').TrimEnd('\') -ne $mysqlData) {
        throw '预装 MySQL 的实际版本、监听配置或数据目录与预期不一致。'
    }
    if ($facts[4] -ne '0' -or $facts[5] -ne '0') { throw '预装实例已存在业务数据库或账号，首装已停止。' }
}
else {
    $vcProcess = Start-Process -FilePath $vcRedist -ArgumentList '/install', '/quiet', '/norestart' -Wait -PassThru
    if ($vcProcess.ExitCode -notin @(0, 1638, 3010)) { throw "VC++ x64 运行库安装失败，退出码：$($vcProcess.ExitCode)" }
    $rebootRequired = $vcProcess.ExitCode -eq 3010
}

foreach ($directory in (@($installRootFull, $runtimeRoot, $localRoot, $secretsRoot, $dataProtectionRoot, $appTarget,
    $mysqlData, (Join-Path $localRoot 'mysql\logs'), (Join-Path $localRoot 'mysql\tmp'),
    (Join-Path $localRoot 'vault'), (Join-Path $localRoot 'release'), (Join-Path $localRoot 'uploads'), (Join-Path $localRoot 'program-templates')) + @($businessPaths.Values) + @($workPaths.Values))) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}
if (-not $UsePreparedEnvironment) {
    if (-not (Test-Path -LiteralPath $mysqld -PathType Leaf)) { Expand-Archive -LiteralPath $mysqlZip -DestinationPath $runtimeRoot -Force }
    if (-not (Test-Path -LiteralPath $mysqld -PathType Leaf)) { throw 'MySQL 解压后缺少 mysqld.exe。' }
}

function New-RandomText([int]$byteCount) {
    $bytes = New-Object byte[] $byteCount
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}
if (-not $UsePreparedEnvironment) { $mysqlRootPassword = 'MysqlRoot!' + (New-RandomText 24) }
$secrets = [ordered]@{
    mysqlRootPassword = $mysqlRootPassword; databasePassword = 'PlmDb!' + (New-RandomText 24)
    bootstrapAdminUsername = 'admin'; bootstrapAdminPassword = 'PlmAdmin!' + (New-RandomText 24)
    jwtSigningKey = New-RandomText 48; createdAt = [DateTimeOffset]::Now.ToString('O')
}
$secrets | ConvertTo-Json | Set-Content -LiteralPath $secretPath -Encoding UTF8
& icacls.exe $secretPath /inheritance:r /grant:r '*S-1-5-32-544:(F)' '*S-1-5-18:(F)' | Out-Null
if ($LASTEXITCODE -ne 0) { throw '无法保护服务器密钥文件。' }

$databaseSetupSql = @('CREATE DATABASE plm CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;', "CREATE USER 'plm_app'@'127.0.0.1' IDENTIFIED BY '$($secrets.databasePassword)';", "GRANT ALL PRIVILEGES ON plm.* TO 'plm_app'@'127.0.0.1';", 'FLUSH PRIVILEGES;')
if ($UsePreparedEnvironment) {
    $databaseSetupSql | & $mysql "--defaults-file=$rootClient" --no-login-paths --connect-timeout=5 --ssl-mode=REQUIRED
}
else {
    [IO.File]::WriteAllLines($rootClient, @('[client]', 'user=root', "password=$($secrets.mysqlRootPassword)", 'host=127.0.0.1', 'port=3308', 'protocol=TCP'), [Text.UTF8Encoding]::new($false))
    & icacls.exe $rootClient /inheritance:r /grant:r '*S-1-5-32-544:(F)' '*S-1-5-18:(F)' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '无法保护 MySQL 管理凭据。' }

    [IO.File]::WriteAllLines($myIni, @('[mysqld]', "basedir=$($mysqlHome.Replace('\','/'))", "datadir=$($mysqlData.Replace('\','/'))", "tmpdir=$((Join-Path $localRoot 'mysql\tmp').Replace('\','/'))", 'port=3308', 'bind-address=127.0.0.1', 'mysqlx=0', 'character-set-server=utf8mb4', 'collation-server=utf8mb4_0900_ai_ci', 'skip-log-bin', "log-error=$((Join-Path $localRoot 'mysql\logs\mysql-error.log').Replace('\','/'))", 'pid-file=upton-plm-mysql.pid'), [Text.UTF8Encoding]::new($false))
    if (-not (Test-Path -LiteralPath (Join-Path $mysqlData 'auto.cnf') -PathType Leaf)) {
        & $mysqld "--defaults-file=$myIni" --initialize-insecure --console
        if ($LASTEXITCODE -ne 0) { throw 'MySQL 初始化失败。' }
    }
    & $mysqld --install UptonPlmMySQL "--defaults-file=$myIni"
    if ($LASTEXITCODE -ne 0) { throw 'MySQL 服务注册失败。' }
    & sc.exe config UptonPlmMySQL start= auto | Out-Null
    & sc.exe failure UptonPlmMySQL reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null
    Start-Service UptonPlmMySQL
    for ($index = 0; $index -lt 60; $index++) { if (Test-NetConnection 127.0.0.1 -Port 3308 -InformationLevel Quiet) { break }; Start-Sleep -Seconds 1 }
    if (-not (Test-NetConnection 127.0.0.1 -Port 3308 -InformationLevel Quiet)) { throw 'MySQL 未能在端口 3308 启动。' }
    (@("ALTER USER 'root'@'localhost' IDENTIFIED BY '$($secrets.mysqlRootPassword)';") + $databaseSetupSql) | & $mysql --protocol=TCP --host=127.0.0.1 --port=3308 --user=root
}
if ($LASTEXITCODE -ne 0) { throw 'MySQL 应用账号初始化失败。' }

Copy-Item -Path (Join-Path $appSource '*') -Destination $appTarget -Recurse -Force
$apiSettings = [ordered]@{
    ASPNETCORE_ENVIRONMENT = 'Production'
    DOTNET_ENVIRONMENT = 'Production'
    PLM_DATABASE_NAME = 'plm'
    Plm__Database__Provider = 'MySql'
    PLM_DB_PASSWORD = $secrets.databasePassword
    PLM_JWT_SIGNING_KEY = $secrets.jwtSigningKey
    Plm__Storage__UploadTempRoot = $workPaths['Work\Uploads']
    Plm__Storage__BrowserCadArchiveRoot = $workPaths['Work\BrowserCadArchives']
    Plm__Storage__ConversionWorkRoot = $workPaths['Work\Conversion']
    Plm__Storage__ProgramTemplateRoot = $businessPaths.ProgramTemplates
    Plm__Storage__StandardStructureRoot = $businessPaths.StandardStructures
    Plm__ClientLogs__Root = $workPaths['Logs\Clients']
}
$apiExe = Join-Path $appTarget 'Pdm.Api.exe'
$initializer = [Diagnostics.ProcessStartInfo]::new($apiExe, '--initialize-fresh-storage')
$initializer.WorkingDirectory = $appTarget
$initializer.UseShellExecute = $false
$initializer.CreateNoWindow = $true
foreach ($entry in $apiSettings.GetEnumerator()) {
    $initializer.EnvironmentVariables[$entry.Key] = $entry.Value
}
# Complete the one-time initialization without passing the storage profile to the service.
$initializer.EnvironmentVariables.Remove('PDM_BOOTSTRAP_ADMIN_PASSWORD')
$initializer.EnvironmentVariables.Remove('PLM_BOOTSTRAP_ADMIN_PASSWORD')
$initializer.EnvironmentVariables.Remove('Pdm__FreshStorage__VerifyAccess')
$initializer.EnvironmentVariables['Pdm__Database__RunMigrations'] = 'true'
$initializer.EnvironmentVariables['Pdm__FreshStorage__BusinessRoot'] = $businessRootFull
$initializer.EnvironmentVariables['Pdm__FreshStorage__BackupRoot'] = $backupRootFull
$initProcess = [Diagnostics.Process]::Start($initializer)
try {
    if (!$initProcess.WaitForExit(300000)) {
        $initProcess.Kill()
        throw '首装存储初始化超时，UPLM API 服务尚未启动。请核对 MySQL 状态与所选目录。'
    }
    if ($initProcess.ExitCode -ne 0) {
        throw '首装存储初始化失败，UPLM API 服务尚未启动。请核对 MySQL 和目录配置后联系维护人员。'
    }
} finally {
    $initProcess.Dispose()
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$desktopPayload = Join-Path $clientRoot 'payload\desktop'
$addinPayload = Join-Path $clientRoot 'payload\solidworks-addin'
$locator = [ordered]@{ BootstrapUrl = "$LanBaseUrl/client-bootstrap.json" } | ConvertTo-Json
$utf8 = New-Object Text.UTF8Encoding($false)
foreach ($payload in @($desktopPayload, $addinPayload)) { [IO.File]::WriteAllText((Join-Path $payload 'uplm-bootstrap.json'), $locator, $utf8) }
$bootstrapPath = Join-Path $appTarget 'wwwroot\client-bootstrap.json'
$bootstrap = Get-Content -LiteralPath $bootstrapPath -Raw -Encoding UTF8 | ConvertFrom-Json
$bootstrap.ConfigurationVersion = $manifest.version
$bootstrap.ApiBaseUrl = "$LanBaseUrl/"
$bootstrap.UiBaseUrl = "$LanBaseUrl/"
# Keep the signed ZIP bytes. Updates preserve the installed locator and resolve
# relative download URLs against the gateway chosen at installation.
[IO.File]::WriteAllText($bootstrapPath, ($bootstrap | ConvertTo-Json -Depth 8), $utf8)

$apiBin = '"{0}"' -f $apiExe
New-Service -Name UptonPlmApi -BinaryPathName $apiBin -DisplayName 'UPLM API' -Description 'UPLM API on ports 5080 and 5173' -StartupType Manual | Out-Null
& sc.exe config UptonPlmApi depend= UptonPlmMySQL | Out-Null
& sc.exe failure UptonPlmApi reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null
$apiRegistry = 'HKLM:\SYSTEM\CurrentControlSet\Services\UptonPlmApi'
$apiEnvironment = @($apiSettings.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" })
$firstStartEnvironment = $apiEnvironment + @("PLM_BOOTSTRAP_ADMIN_PASSWORD=$($secrets.bootstrapAdminPassword)", 'Pdm__FreshStorage__VerifyAccess=true')
New-ItemProperty -LiteralPath $apiRegistry -Name Environment -PropertyType MultiString -Value $firstStartEnvironment -Force | Out-Null
try {
    Start-Service UptonPlmApi
    $health = $null
    for ($index = 0; $index -lt 90; $index++) {
        try {
            $health = Invoke-RestMethod 'http://127.0.0.1:5080/health' -TimeoutSec 3
            if ($health.status -eq 'ok' -and $health.database -eq 'MySql') { break }
        } catch { }
        if ((Get-Service UptonPlmApi).Status -eq 'Stopped') { break }
        Start-Sleep -Seconds 1
    }
    if ($null -eq $health -or $health.status -ne 'ok' -or $health.database -ne 'MySql') {
        throw 'UPLM API 或本机 MySQL 健康检查失败。'
    }
} catch {
    Stop-Service UptonPlmApi -ErrorAction SilentlyContinue
    throw 'UPLM API 首次启动未通过，服务保持手动启动。请查看 Windows 应用程序日志，并核对本机 MySQL 和 UPLM API 服务账号对所选目录的访问权限。'
}
Set-ItemProperty -LiteralPath $apiRegistry -Name Environment -Value $apiEnvironment
Set-Service -Name UptonPlmApi -StartupType Automatic
& sc.exe failure UptonPlmApi reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null
Get-NetFirewallRule -DisplayName 'UPLM LAN UI (5173)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
New-NetFirewallRule -DisplayName 'UPLM LAN UI (5173)' -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5173 -RemoteAddress LocalSubnet -Profile Domain,Private | Out-Null
$onlineBootstrap = Invoke-RestMethod 'http://127.0.0.1:5173/client-bootstrap.json' -TimeoutSec 5
if ($onlineBootstrap.ConfigurationVersion -ne $manifest.version -or $onlineBootstrap.Desktop.Version -ne $manifest.desktopVersion -or $onlineBootstrap.SolidWorksAddin.Version -ne $manifest.solidWorksAddinVersion) { throw '在线客户端升级配置与部署包版本不一致。' }
$status = [ordered]@{ installedAt = [DateTimeOffset]::Now.ToString('O'); version = $manifest.version; lanBaseUrl = $LanBaseUrl; mysqlService = 'UptonPlmMySQL'; apiService = 'UptonPlmApi'; health = $health.status; bootstrapAdminSecret = $secretPath; clientTools = $clientRoot; rebootRequired = $rebootRequired
    storage = [ordered]@{ businessRoot = $businessRootFull; backupRoot = $backupRootFull; workAndLogsRoot = $machineStorage } }
$status | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $localRoot 'installation-status.json') -Encoding UTF8
Write-Host "UPLM Windows Server 2019 首装完成：$($manifest.version)" -ForegroundColor Green
Write-Host "客户端工具目录：$clientRoot"
Write-Host "首次管理员密码受保护地保存在：$secretPath"
if ($rebootRequired) { Write-Warning 'VC++ 运行库要求重启；请重启服务器后复核服务状态。' }
