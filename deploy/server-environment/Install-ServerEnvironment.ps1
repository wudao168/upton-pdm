#Requires -Version 5.1
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    [string]$InstallRoot = 'C:\UPLM\plm',
    [Parameter(Mandatory, ParameterSetName = 'Verify')][switch]$VerifyOnly,
    [Parameter(Mandatory, ParameterSetName = 'Media')][switch]$VerifyMedia,
    [Parameter(Mandatory, ParameterSetName = 'Preflight')][switch]$Preflight,
    [Parameter(Mandatory, ParameterSetName = 'Dependencies')][switch]$PrerequisitesOnly
)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
$format = 'upton-plm-server-environment-v1'
$serviceName = 'UptonPlmMySQL'
$dbHost = '127.0.0.1'
$dbPort = 3308
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'media.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$mysqlVersion = $manifest.mysql.version
# The Windows ZIP's docs/INFO_BIN records MSVC compiler 19.29.30159.0 for MySQL 8.4.11.
# Use the bundled runtime version for other MySQL builds until their toolset is verified.
$vcMinimumVersion = if ($mysqlVersion -eq '8.4.11') { [version]'14.29.30159.0' } else { [version]$manifest.visualCpp.version }
$phase = [ordered]@{}
$total = [Diagnostics.Stopwatch]::StartNew()

function Invoke-Phase([string]$Name, [scriptblock]$Action) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try { & $Action } finally {
        $phase[$Name] = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
        Write-Host ("${Name}用时 {0:N2} 秒" -f $timer.Elapsed.TotalSeconds)
    }
}

function Test-Media {
    foreach ($media in @($manifest.mysql, $manifest.visualCpp)) {
        $path = Join-Path $PSScriptRoot "payload\$($media.file)"
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "介质缺失：$path" }
        if ((Get-Item -LiteralPath $path).Length -ne $media.bytes -or
            (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $media.sha256) {
            throw "介质校验失败，请重新复制整个环境包：$path"
        }
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $vcInstaller
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)CN=Microsoft Corporation(?:,|$)') {
        throw '微软 VC++ 安装器签名校验失败。请核对服务器证书信任状态及安装介质。'
    }
}

function Get-VcRuntimeVersion {
    $runtimeKey = 'HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64'
    $runtimeInfo = Get-ItemProperty -LiteralPath $runtimeKey -ErrorAction SilentlyContinue
    $version = $null
    if ($runtimeInfo.Installed -eq 1 -and [version]::TryParse(([string]$runtimeInfo.Version).TrimStart('v', 'V'), [ref]$version)) {
        return $version
    }
}

function Install-VcRuntime([version]$InstalledVersion, [switch]$InUse) {
    if ($InstalledVersion -ge $vcMinimumVersion) {
        Write-Host "现有 VC++ x64 $InstalledVersion 满足 MySQL $mysqlVersion 的环境要求，已复用。"
        return $InstalledVersion
    }
    if ($InUse) {
        Write-Warning "安装介质校验已通过。当前未确认已安装所需的 VC++ x64（至少 $vcMinimumVersion），且检测到相关服务或端口正在使用，请在维护时段补齐运行库。"
        exit 2
    }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try {
        $installer = Start-Process -FilePath $vcInstaller -ArgumentList '/install','/quiet','/norestart' -WindowStyle Hidden -Wait -PassThru
        if ($installer.ExitCode -eq 3010) {
            Write-Warning 'VC++ 需要重启。请安排重启后重新执行同一条命令。'
            exit 3010
        }
        $installed = Get-VcRuntimeVersion
        if ($installer.ExitCode -notin @(0, 1638) -or $installed -lt $vcMinimumVersion) {
            throw "未能确认 VC++ x64 运行库安装成功，安装器退出码 $($installer.ExitCode)。"
        }
        Write-Host "VC++ x64 $installed 运行库已就绪。"
        return $installed
    } finally {
        $phase['VC++ 安装'] = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
    }
}

function Get-ApiFootprint {
    [pscustomobject]@{
        Services = @(Get-Service -Name 'UptonPlmApi', 'UptonPdmApi' -ErrorAction SilentlyContinue)
        Files = @('Pdm.Api.dll', 'Pdm.Api.exe', 'Plm.Api.dll', 'Plm.Api.exe' | ForEach-Object {
            Join-Path $install "app\$_"
        } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    }
}

function Get-EnvironmentListeners([switch]$AllowWithoutProcess) {
    $ports = @($dbPort, 5080, 5173)
    try {
        Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object { $_.LocalPort -in $ports }
    } catch {
        if ($AllowWithoutProcess) {
            try {
                $localEndpoints = [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()
                foreach ($endpoint in $localEndpoints) {
                    if ($endpoint.Port -in $ports) {
                        [pscustomobject]@{ LocalAddress = $endpoint.Address.ToString(); LocalPort = $endpoint.Port; OwningProcess = $null }
                    }
                }
                return
            } catch {
                Write-Verbose '备用监听查询也未成功。'
            }
        }
        throw '无法核对服务器端口监听，请使用管理员 Windows PowerShell 复核。'
    }
}

function Write-EnvironmentPreflight($Api, $MySqlServices, $Listeners, $VcVersion) {
    Write-Host "检查目录：$install"
    $statusNames = @{ Running = '运行中'; Stopped = '已停止'; Paused = '已暂停' }
    $services = @($Api.Services) + @($MySqlServices)
    if ($services.Count -eq 0) { Write-Host '未发现已注册的新旧 UPLM 服务。' }
    foreach ($service in $services) {
        $status = $statusNames[[string]$service.Status]
        if (-not $status) { $status = '状态正在变更' }
        Write-Host "服务 $($service.Name)（$status）"
    }
    foreach ($file in $Api.Files) { Write-Host "发现 API 文件：$file" }
    foreach ($listener in $Listeners) {
        if (-not $listener.OwningProcess) {
            Write-Host "监听地址 $($listener.LocalAddress):$($listener.LocalPort)，进程信息不可用"
            continue
        }
        $processName = (Get-Process -Id $listener.OwningProcess -ErrorAction SilentlyContinue).ProcessName
        if (-not $processName) { $processName = '进程名称未知' }
        Write-Host "监听地址 $($listener.LocalAddress):$($listener.LocalPort)，进程 $processName，PID $($listener.OwningProcess)"
    }
    if ($Listeners.Count -eq 0) { Write-Host '未发现 3308、5080、5173 的 TCP 监听。' }
    if ($VcVersion) { Write-Host "VC++ x64 已安装，版本 $VcVersion。" }
    else { Write-Host '未检测到已登记的 VC++ x64 运行库。' }
}

function Invoke-MySql([string]$ClientSettings, [string]$Sql, [switch]$ExpiredPassword) {
    $processInfo = [Diagnostics.ProcessStartInfo]::new()
    $processInfo.FileName = $mysql
    $processInfo.Arguments = '"--defaults-file={0}" --no-login-paths --connect-timeout=3 --ssl-mode=REQUIRED --batch --unbuffered --skip-column-names' -f $ClientSettings
    if ($ExpiredPassword) { $processInfo.Arguments += ' --connect-expired-password' }
    $processInfo.UseShellExecute = $false
    $processInfo.CreateNoWindow = $true
    $processInfo.RedirectStandardInput = $true
    $processInfo.RedirectStandardOutput = $true
    $processInfo.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($processInfo)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.WriteLine($Sql)
        $process.StandardInput.Close()
        if (-not $process.WaitForExit(12000)) {
            $process.Kill()
            throw 'MySQL 本机验证命令超时。'
        }
        $errorOutput.GetAwaiter().GetResult() | Out-Null
        [pscustomobject]@{ ExitCode = $process.ExitCode; Output = $output.GetAwaiter().GetResult().Trim() }
    } finally { $process.Dispose() }
}

function Write-ClientSettings([string]$Path, [string]$Password) {
    $escaped = $Password.Replace('\', '\\').Replace('"', '\"')
    [IO.File]::WriteAllLines($Path, @('[client]', 'user=root', ('password="{0}"' -f $escaped), "host=$dbHost", "port=$dbPort", 'protocol=TCP'), $utf8)
}

function Assert-ServicePath($Service) {
    $expected = '^"?' + [Regex]::Escape($mysqld) + '"?\s+(?:"--defaults-file=' +
        [Regex]::Escape($ini) + '"|--defaults-file="' + [Regex]::Escape($ini) +
        '"|--defaults-file=' + [Regex]::Escape($ini) + ')\s+"?' + $serviceName + '"?\s*$'
    if ($Service.PathName -notmatch $expected -or $Service.StartName -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM')) {
        throw "已存在同名 MySQL 服务，但其程序、配置或运行身份与本环境不符：$serviceName。"
    }
}

function Get-MySqlService {
    Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
}

function Get-MySqlListeners {
    @(Get-NetTCPConnection -State Listen -LocalPort $dbPort -ErrorAction SilentlyContinue)
}

function Test-ServiceListener($Listener, $Service) {
    if (-not $Service -or $Listener.LocalAddress -ne $dbHost) { return $false }
    if ($Listener.OwningProcess -eq $Service.ProcessId) { return $true }
    # MySQL for Windows can keep an SCM monitor and listen from its child process.
    $worker = Get-CimInstance Win32_Process -Filter "ProcessId=$($Listener.OwningProcess)"
    return ($worker -and $worker.ParentProcessId -eq $Service.ProcessId -and $worker.ExecutablePath -eq $mysqld)
}

function Assert-Listener($Service) {
    $listeners = @(Get-MySqlListeners)
    if ($listeners.Count -ne 1 -or -not (Test-ServiceListener $listeners[0] $Service)) {
        throw "MySQL 服务的实际监听与预期不符，应仅监听 ${dbHost}:$dbPort。"
    }
}

function Assert-Ready {
    $service = Get-MySqlService
    if (-not $service -or $service.State -ne 'Running' -or $service.StartMode -ne 'Auto') {
        throw 'MySQL 服务未处于运行和自动启动状态。'
    }
    Assert-ServicePath $service
    Assert-Listener $service
    $query = "SELECT CONCAT_WS('|', VERSION(), @@port, @@bind_address, @@character_set_server, @@collation_server, REPLACE(@@datadir, CHAR(92), '/'));"
    $result = Invoke-MySql $rootClient $query
    $parts = $result.Output -split '\|'
    if ($result.ExitCode -ne 0 -or $parts.Count -ne 6 -or
        ($parts[0..4] -join '|') -ne "$mysqlVersion|$dbPort|$dbHost|utf8mb4|utf8mb4_0900_ai_ci" -or
        $parts[5].TrimEnd('/') -ne $dataDir.Replace('\', '/')) {
        throw 'MySQL 登录或版本、数据目录及字符集校验失败。请查看 MySQL 错误日志。'
    }
}

$vcInstaller = Join-Path $PSScriptRoot "payload\$($manifest.visualCpp.file)"
$mysqlZip = Join-Path $PSScriptRoot "payload\$($manifest.mysql.file)"
if ($VerifyMedia) {
    Invoke-Phase '介质校验' { Test-Media }
    Write-Host '离线介质校验通过。'
    return
}

$install = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
if ($InstallRoot -notmatch '^[A-Za-z]:\\' -or $install.Length -le 2) { throw '请为 InstallRoot 指定本机盘符下的专用目录。' }

if ($Preflight) {
    $api = Get-ApiFootprint
    $databaseServices = @(Get-Service -Name 'UptonPlmMySQL', 'UptonPdmMySQL' -ErrorAction SilentlyContinue)
    $listening = @(Get-EnvironmentListeners -AllowWithoutProcess)
    Write-EnvironmentPreflight $api $databaseServices $listening (Get-VcRuntimeVersion)
    return
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '请使用管理员 Windows PowerShell 执行。' }
$os = Get-CimInstance Win32_OperatingSystem
if ($os.ProductType -eq 1 -or [version]$os.Version -lt [version]'10.0.17763' -or
    [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or -not [Environment]::Is64BitProcess) {
    throw '需要 Windows Server 2019 或更新版本的 x64 系统和 64 位 Windows PowerShell。'
}
if ([version]$os.Version -ge [version]'10.0.26100') {
    Write-Warning 'Oracle 当前 MySQL 8.4 支持清单未列出 Windows Server 2025。正式使用前请在目标服务器完成兼容性验收。'
}
$drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($install))
if ($drive.DriveType -ne 'Fixed' -or $drive.DriveFormat -ne 'NTFS') { throw '请选择本机固定 NTFS 磁盘。' }

$runtime = Join-Path $install 'runtime'
$mysqlHome = Join-Path $runtime "mysql-$mysqlVersion-winx64"
$mysqld = Join-Path $mysqlHome 'bin\mysqld.exe'
$mysql = Join-Path $mysqlHome 'bin\mysql.exe'
$local = Join-Path $install 'local'
$mysqlLocal = Join-Path $local 'mysql'
$dataDir = Join-Path $mysqlLocal 'data'
$logDir = Join-Path $mysqlLocal 'logs'
$tempDir = Join-Path $mysqlLocal 'tmp'
$ini = Join-Path $mysqlLocal 'my.ini'
$secrets = Join-Path $local 'secrets'
$rootClient = Join-Path $secrets 'mysql-root-client.ini'
$initLog = Join-Path $secrets 'mysql-initialize.stderr'
$initStdout = Join-Path $secrets 'mysql-initialize.stdout'
$tempClient = Join-Path $secrets 'mysql-initial-client.ini'
$owner = Join-Path $secrets 'server-environment-install'
$receipt = Join-Path $local 'environment-status.json'
$pendingReceipt = $receipt + '.pending'

$mutex = [Threading.Mutex]::new($false, 'Global\UPLM-Server-Environment')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '另一项 UPLM 环境安装或校验正在运行。' }
    if ($PrerequisitesOnly) {
        $api = Get-ApiFootprint
        $databaseServices = @(Get-Service -Name 'UptonPlmMySQL', 'UptonPdmMySQL' -ErrorAction SilentlyContinue)
        $listening = @(Get-EnvironmentListeners -AllowWithoutProcess)
        $vcVersion = Get-VcRuntimeVersion
        Write-EnvironmentPreflight $api $databaseServices $listening $vcVersion
        Invoke-Phase '介质校验' { Test-Media }
        # Updating a shared runtime can require applications to close. Keep running services intact.
        $activeServices = @(@($api.Services) + $databaseServices | Where-Object { $_.Status -ne 'Stopped' })
        $null = Install-VcRuntime $vcVersion -InUse:($activeServices.Count -gt 0 -or $listening.Count -gt 0)
        Write-Host 'VC++ 和离线介质已就绪。数据库服务、数据目录和 UPLM 应用未变更。'
        return
    }
    for ($parent = $install; $parent; $parent = Split-Path -Parent $parent) {
        $item = Get-Item -LiteralPath $parent -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "环境路径不能经过重解析点：$parent" }
    }
    foreach ($path in @($runtime, $mysqlHome, $local, $mysqlLocal, $dataDir, $logDir, $tempDir, $secrets, $ini, $rootClient, $owner, $receipt, $pendingReceipt, $initLog, $initStdout, $tempClient)) {
        $item = Get-Item -LiteralPath $path -Force -ErrorAction SilentlyContinue
        if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "环境目录或配置不能是重解析点：$path" }
    }
    if ($VerifyOnly -or (Test-Path -LiteralPath $receipt)) {
        if (-not (Test-Path -LiteralPath $receipt -PathType Leaf)) { throw '尚无环境安装回执，请先执行安装。' }
        $status = Get-Content -LiteralPath $receipt -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($status.format -eq 'upton-pdm-server-environment-v1' -and $status.mysqlService -eq 'UptonPdmMySQL') {
            throw '此目录使用旧 PDM 环境。请保留原环境并按迁移流程处理，不能用此安装包原地改名。'
        }
        if ($status.format -ne $format -or $status.mysqlVersion -ne $mysqlVersion -or $status.mysqlService -ne $serviceName -or
            $status.mysqlHost -ne $dbHost -or $status.mysqlPort -ne $dbPort) { throw '环境回执与本安装包不匹配。' }
        Invoke-Phase '数据库复核' { Assert-Ready }
        $status
        return
    }

    $api = Get-ApiFootprint
    $legacyDatabase = Get-Service -Name 'UptonPdmMySQL' -ErrorAction SilentlyContinue
    if ($api.Services.Count -gt 0 -or $api.Files.Count -gt 0 -or $legacyDatabase) {
        $databaseServices = @(Get-Service -Name 'UptonPlmMySQL' -ErrorAction SilentlyContinue)
        if ($legacyDatabase) { $databaseServices += $legacyDatabase }
        $listening = @(Get-EnvironmentListeners -AllowWithoutProcess)
        Write-EnvironmentPreflight $api $databaseServices $listening (Get-VcRuntimeVersion)
        Write-Warning '此主机已存在服务或应用文件，首装已停止。只准备 VC++ 和离线介质时，重新运行命令并添加 -PrerequisitesOnly。'
        exit 2
    }
    $existing = Get-MySqlService
    if ($existing) { Assert-ServicePath $existing }
    if (-not (Test-Path -LiteralPath $owner -PathType Leaf)) {
        if ($existing -or ((Test-Path -LiteralPath $install) -and (Get-ChildItem -LiteralPath $install -Force | Select-Object -First 1))) {
            throw '检测到现有 MySQL 服务或非空安装目录，请核对原有环境。'
        }
        if ($drive.AvailableFreeSpace -lt 2GB) { throw '安装盘至少需要 2 GiB 可用空间，后续业务数据容量须另行预留。' }
    }
    if ((Test-Path -LiteralPath $owner) -and [IO.File]::ReadAllText($owner) -ne $format) { throw '既有环境安装标记无效。' }
    $listening = @(Get-EnvironmentListeners)
    if ($listening | Where-Object { $_.LocalPort -eq $dbPort -and -not (Test-ServiceListener $_ $existing) }) {
        throw "端口 $dbPort 已被其他监听使用。请先核对端口占用。"
    }
    Invoke-Phase '介质校验' { Test-Media }

    $installedVcVersion = Install-VcRuntime (Get-VcRuntimeVersion) -InUse:($listening.Count -gt 0 -or ($existing -and $existing.State -ne 'Stopped'))

    if (-not (Test-Path -LiteralPath $owner)) {
        New-Item -ItemType Directory -Path $install -Force | Out-Null
        $security = [Security.AccessControl.DirectorySecurity]::new()
        $security.SetAccessRuleProtection($true, $false)
        $admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
        $security.SetOwner($admins)
        foreach ($sid in @($admins, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'))) {
            $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
                $sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
        }
        Set-Acl -LiteralPath $install -AclObject $security
        New-Item -ItemType Directory -Path $secrets -Force | Out-Null
        [IO.File]::WriteAllText($owner, $format, $utf8)
    }
    New-Item -ItemType Directory -Path $runtime, $dataDir, $logDir, $tempDir -Force | Out-Null

    Invoke-Phase '解压 MySQL' {
        if (-not (Test-Path -LiteralPath $mysqld -PathType Leaf)) {
            $stage = Join-Path $runtime ('.environment-' + [Guid]::NewGuid().ToString('N'))
            try {
                Add-Type -AssemblyName System.IO.Compression.FileSystem
                [IO.Compression.ZipFile]::ExtractToDirectory($mysqlZip, $stage)
                $candidate = Join-Path $stage (Split-Path -Leaf $mysqlHome)
                if (-not (Test-Path -LiteralPath (Join-Path $candidate 'bin\mysqld.exe') -PathType Leaf)) { throw 'MySQL 解压结果缺少程序。' }
                [IO.Directory]::Move($candidate, $mysqlHome)
            } finally {
                if ($stage.StartsWith($runtime + '\.environment-', [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath $stage)) {
                    Remove-Item -LiteralPath $stage -Recurse -Force
                }
            }
        }
    }
    $settings = @('[mysqld]', ('basedir="{0}"' -f $mysqlHome.Replace('\', '/')),
        ('datadir="{0}"' -f $dataDir.Replace('\', '/')), ('tmpdir="{0}"' -f $tempDir.Replace('\', '/')),
        "port=$dbPort", "bind-address=$dbHost", 'mysqlx=0', 'character-set-server=utf8mb4',
        'collation-server=utf8mb4_0900_ai_ci', 'skip-log-bin',
        ('log-error="{0}"' -f (Join-Path $logDir 'mysql-error.log').Replace('\', '/')), 'pid-file=upton-plm-mysql.pid')
    if (-not (Test-Path -LiteralPath $ini)) { [IO.File]::WriteAllLines($ini, $settings, $utf8) }
    if (Compare-Object -ReferenceObject $settings -DifferenceObject ([IO.File]::ReadAllLines($ini)) -SyncWindow 0) {
        throw 'MySQL 配置已发生变化，安装已停止。请核对现有配置。'
    }
    if (-not (Test-Path -LiteralPath $rootClient)) {
        $random = [byte[]]::new(24)
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($random) } finally { $rng.Dispose() }
        $password = 'MysqlRoot!' + [Convert]::ToBase64String($random).Replace('+', '-').Replace('/', '_')
        Write-ClientSettings $rootClient $password
    }
    Invoke-Phase '初始化数据库' {
        if (-not (Get-ChildItem -LiteralPath $dataDir -Force | Select-Object -First 1)) {
            $initializer = Start-Process -FilePath $mysqld -ArgumentList ('"--defaults-file={0}" --initialize --console' -f $ini) `
                -WindowStyle Hidden -Wait -PassThru -RedirectStandardError $initLog -RedirectStandardOutput $initStdout
            if ($initializer.ExitCode -ne 0) { throw "MySQL 初始化失败。诊断文件位于受保护的目录：$secrets" }
        }
        if (-not (Test-Path -LiteralPath (Join-Path $dataDir 'mysql.ibd') -PathType Leaf)) { throw 'MySQL 初始化未完成。已保留数据目录和诊断文件。' }
    }
    Invoke-Phase '启动数据库服务' {
        if (-not $existing) {
            & $mysqld --install $serviceName "--defaults-file=$ini" | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'MySQL 服务注册失败。' }
        }
        $service = Get-MySqlService
        if (-not $service) { throw 'MySQL 服务未注册。' }
        Assert-ServicePath $service
        if ($service.StartMode -ne 'Auto') { Set-Service -Name $serviceName -StartupType Automatic }
        if ($service.State -ne 'Running') { Start-Service -Name $serviceName }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Get-MySqlListeners) -and $timer.Elapsed.TotalSeconds -lt 45) { Start-Sleep -Milliseconds 300 }
        if (-not (Get-MySqlListeners)) { throw "MySQL 未能启动监听。请查看 $logDir。" }
        Assert-Listener (Get-MySqlService)
    }
    Invoke-Phase '设置凭据和复核' {
        $test = Invoke-MySql $rootClient 'SELECT 1;'
        if ($test.ExitCode -ne 0) {
            if (-not (Test-Path -LiteralPath $initLog -PathType Leaf)) { throw '无法验证数据库管理员凭据。' }
            $temporary = [Regex]::Match([IO.File]::ReadAllText($initLog), 'temporary password is generated for root@localhost: (\S+)')
            $permanent = [Regex]::Match([IO.File]::ReadAllText($rootClient), '(?m)^password="(MysqlRoot![A-Za-z0-9_-]{32})"\r?$')
            if (-not $temporary.Success -or -not $permanent.Success) { throw '无法读取待初始化的数据库凭据。' }
            Write-ClientSettings $tempClient $temporary.Groups[1].Value
            $reset = Invoke-MySql $tempClient ("ALTER USER 'root'@'localhost' IDENTIFIED BY '{0}';" -f $permanent.Groups[1].Value) -ExpiredPassword
            if ($reset.ExitCode -ne 0) { throw 'MySQL 初始密码设置失败。已保留受保护的诊断文件。' }
        }
        Assert-Ready
        foreach ($path in @($initLog, $initStdout, $tempClient)) {
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
        }
    }

    $status = [ordered]@{
        format = $format; installedAt = [DateTimeOffset]::Now.ToString('O'); installRoot = $install
        windows = $os.Caption; windowsBuild = $os.BuildNumber; visualCppMediaVersion = $manifest.visualCpp.version
        visualCppMinimumVersion = $vcMinimumVersion.ToString(); visualCppInstalledVersion = $installedVcVersion.ToString()
        mysqlVersion = $mysqlVersion; mysqlService = $serviceName; mysqlHost = $dbHost; mysqlPort = $dbPort
        seconds = $phase; totalSeconds = [Math]::Round($total.Elapsed.TotalSeconds, 2)
    }
    [IO.File]::WriteAllText($pendingReceipt, ($status | ConvertTo-Json -Depth 4), $utf8)
    [IO.File]::Move($pendingReceipt, $receipt)
    Write-Host "服务器环境安装完成。回执保存在 $receipt"
    [pscustomobject]$status
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
