#requires -Version 5.1
<#
.SYNOPSIS
    将正式首装的四个 UPLM 运行目录迁到 D:\UPLM-Runtime。
.DESCRIPTION
    默认只读预检。-Apply 先备份数据库、迁移配置及四个目录，再停止 API，
    复制目录和 NTFS 权限并重启验证。备份期间暂停内网请求和 CAD 后台，原文件保留。
    本脚本用于直接通过 5173 提供服务的部署。若另有反向代理或本机写入程序，
    请在维护窗口先暂停该入口或程序，并暂停其他发布和管理操作。
.EXAMPLE
    .\Move-UplmRuntimeDirectories.ps1
.EXAMPLE
    .\Move-UplmRuntimeDirectories.ps1 -Apply
.EXAMPLE
    .\Move-UplmRuntimeDirectories.ps1 -RecoverFrom 'D:\UPLM-Runtime-Backups\迁移编号\migration.json'
#>
[CmdletBinding(DefaultParameterSetName = 'Plan')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'Apply')][switch]$Apply,
    [Parameter(Mandatory = $true, ParameterSetName = 'Recover')][string]$RecoverFrom,
    [string]$ExpectedServerIp = '10.7.7.88',
    [string]$BackupRoot = 'D:\UPLM-Runtime-Backups'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
$PSNativeCommandUseErrorActionPreference = $false
$script:DestinationRoot = 'D:\UPLM-Runtime'
$script:VerifyKey = 'Pdm__FreshStorage__VerifyAccess'
$script:Utf8 = [Text.UTF8Encoding]::new($false, $true)

function Get-MigrationPaths {
    $origin = 'C:\ProgramData\UPTON-PLM'
    foreach ($row in @(
        @{ Key = 'uploadTempRoot'; History = 'uploads'; Env = 'Plm__Storage__UploadTempRoot'; Relative = 'Work\Uploads' },
        @{ Key = 'browserCadArchiveRoot'; History = 'browserCad'; Env = 'Plm__Storage__BrowserCadArchiveRoot'; Relative = 'Work\BrowserCadArchives' },
        @{ Key = 'conversionWorkRoot'; History = 'conversion'; Env = 'Plm__Storage__ConversionWorkRoot'; Relative = 'Work\Conversion' },
        @{ Key = 'clientLogRoot'; History = 'clientLogs'; Env = 'Plm__ClientLogs__Root'; Relative = 'Logs\Clients' }
    )) {
        [pscustomobject]@{ Key = $row.Key; History = $row.History; Env = $row.Env; Relative = $row.Relative
            From = Join-Path $origin $row.Relative; To = Join-Path $script:DestinationRoot $row.Relative }
    }
}

function Get-NormalPath([string]$Path) {
    if ($Path -notmatch '^[a-zA-Z]:\\') { throw '迁移所用路径必须是本机磁盘的绝对路径。' }
    return [IO.Path]::GetFullPath($Path).TrimEnd('\')
}

function Assert-PlainPath([string]$Path) {
    $absolute = Get-NormalPath $Path
    for ($parent = $absolute; $parent; $parent = [IO.Path]::GetDirectoryName($parent)) {
        if ($parent -match '^[a-zA-Z]:$') { break }
        if (!(Test-Path -LiteralPath $parent)) { continue }
        if ((Get-Item -LiteralPath $parent -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "路径包含目录联接或符号链接：$parent"
        }
    }
}

function Test-PathOverlap([string]$Left, [string]$Right) {
    $leftPrefix = $Left.TrimEnd('\', '/') + '\'
    $rightPrefix = $Right.TrimEnd('\', '/') + '\'
    return $leftPrefix.StartsWith($rightPrefix, [StringComparison]::OrdinalIgnoreCase) -or
        $rightPrefix.StartsWith($leftPrefix, [StringComparison]::OrdinalIgnoreCase)
}

function Get-FixedNtfsDrive([string]$Path) {
    $drive = [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path))
    if (!$drive.IsReady -or $drive.DriveType -ne [IO.DriveType]::Fixed -or $drive.DriveFormat -ne 'NTFS') {
        throw "需要本机固定 NTFS 磁盘：$Path"
    }
    return $drive
}

function Get-ServiceExe([string]$CommandLine) {
    if ($CommandLine -match '^\s*(?:"(?<file>[^"]+)"|(?<file>[^\s"]+\.exe))(?:\s|$)') { return Get-NormalPath $Matches.file }
    throw '无法核实服务的可执行文件路径。'
}

function Get-RegistryEnvironment($Context) {
    return @((Get-ItemProperty -LiteralPath $Context.Registry -Name Environment).Environment)
}

function Get-EnvironmentValue($Entries, [string]$Name) {
    $matched = @($Entries | Where-Object { $_ -like "$Name=*" })
    if ($matched.Count -gt 1) { throw "服务设置重复：$Name" }
    if ($matched.Count) { return $matched[0].Substring($Name.Length + 1) }
    return $null
}

function Get-ManagedEnvironment($Context) {
    $entries = @(Get-RegistryEnvironment $Context)
    foreach ($key in $Context.Keys) {
        $value = Get-EnvironmentValue $entries $key
        if ($null -ne $value) { "$key=$value" }
    }
}

function Set-ManagedEnvironment($Context, [string[]]$Entries) {
    $retained = @(Get-RegistryEnvironment $Context | Where-Object { $Context.Keys -notcontains (($_ -split '=', 2)[0]) })
    Set-ItemProperty -LiteralPath $Context.Registry -Name Environment -Value ([string[]]($retained + $Entries))
}

function Convert-ToHex([string]$Value) { ([BitConverter]::ToString($script:Utf8.GetBytes($Value))).Replace('-', '') }

function Convert-FromHex([string]$Hex) {
    if ($Hex -notmatch '^(?:[0-9A-Fa-f]{2})+$') { throw '存储设置备份格式无效。' }
    $bytes = [byte[]]::new($Hex.Length / 2)
    for ($index = 0; $index -lt $bytes.Length; $index++) { $bytes[$index] = [Convert]::ToByte($Hex.Substring(2 * $index, 2), 16) }
    return $script:Utf8.GetString($bytes)
}

function Invoke-MigrationSql($Context, [string]$Sql) {
    $options = @($Context.MySqlOptions) + @('--batch','--unbuffered','--raw','--skip-column-names','--default-character-set=utf8mb4','--binary-mode')
    if (@($options | Where-Object { $_ -match '["\r\n]' -or $_.EndsWith('\') }).Count) { throw 'MySQL 客户端参数格式无效。' }
    $start = [Diagnostics.ProcessStartInfo]::new($Context.MySql)
    $start.Arguments = ($options | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $script:Utf8
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $query = $script:Utf8.GetBytes($Sql + "`n")
        $process.StandardInput.BaseStream.Write($query, 0, $query.Length)
        $process.StandardInput.Close()
        if (!$process.WaitForExit(45000)) { $process.Kill(); throw '本机 MySQL 查询超时，请核对连接和数据库锁状态。' }
        $null = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw '本机 MySQL 查询失败。请核对业务数据库、服务状态和已保护的 MySQL 客户端配置。' }
        $stdout.GetAwaiter().GetResult() -split '\r?\n' | Where-Object { $_ -ne '' }
    } finally { $process.Dispose() }
}

function Get-StorageHex($Context) {
    $result = @(Invoke-MigrationSql $Context "SELECT HEX(setting_value) FROM pdm_system_setting WHERE setting_key='server_storage_locations';")
    if ($result.Count -ne 1 -or $result[0] -notmatch '^(?:[0-9A-F]{2})+$') { throw '没有读取到唯一的 UPLM 存储设置。' }
    return $result[0]
}

function Set-StorageHex($Context, [string]$Old, [string]$New) {
    if ($Old -notmatch '^(?:[0-9A-F]{2})+$' -or $New -notmatch '^(?:[0-9A-F]{2})+$') { throw '拒绝写入无效的存储配置编码。' }
    $sql = "UPDATE pdm_system_setting SET setting_value=CONVERT(UNHEX('$New') USING utf8mb4), updated_at=UTC_TIMESTAMP(6) WHERE setting_key='server_storage_locations' AND BINARY HEX(setting_value)='$Old'; SELECT ROW_COUNT();"
    $changed = @(Invoke-MigrationSql $Context $sql)
    if ($changed.Count -ne 1 -or $changed[0] -ne '1' -or (Get-StorageHex $Context) -cne $New) { throw '存储配置发生并发变化或保存校验失败。' }
}

function New-StorageSettings([string]$Original, $Paths) {
    $value = Convert-FromHex $Original | ConvertFrom-Json
    if ($value.usesFixedRuntimeDirectories -ne $true -or [long]$value.version -lt 1) { throw '此脚本适用于正式首装的固定运行目录。' }
    foreach ($path in $Paths) {
        if ($value.($path.Key) -ine $path.From) { throw "当前设置与截图所示迁移起点不一致：$($path.Key)" }
    }
    $rollback = Convert-FromHex $Original | ConvertFrom-Json
    $rollback.version = [long]$value.version + 2
    $value.version = [long]$value.version + 1
    foreach ($path in $Paths) {
        $value.($path.Key) = $path.To
        if ($value.historicalRoots -and $value.historicalRoots.PSObject.Properties[$path.History]) {
            $value.historicalRoots.($path.History) = @($value.historicalRoots.($path.History) | Where-Object {
                [string]$_ -and ([string]$_).Replace('/', '\').TrimEnd('\') -ine $path.From
            })
        }
    }
    return [pscustomobject]@{ Value = $value; Next = Convert-ToHex ($value | ConvertTo-Json -Depth 35 -Compress)
        Rollback = Convert-ToHex ($rollback | ConvertTo-Json -Depth 35 -Compress) }
}

function Get-DbIdentity($Context) {
    $result = @(Invoke-MigrationSql $Context "SELECT CONCAT(DATABASE(), '|', @@port, '|', @@server_uuid);")
    if ($result.Count -ne 1 -or $result[0] -notlike "$($Context.Database)|$($Context.DbPort)|*") { throw '无法核对本机 UPLM 数据库身份。' }
    return $result[0]
}

function Get-MigrationMySqlListenerId($Service, [string]$Executable, [int]$Port) {
    $owners = @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue |
        Where-Object { $_.LocalAddress -in @('127.0.0.1', '0.0.0.0', '::') } |
        Select-Object -ExpandProperty OwningProcess -Unique)
    if (!$owners.Count) { throw "本机没有进程监听 API 配置的 MySQL 端口 $Port，请核对 UPLM MySQL 服务。" }
    if ($owners.Count -ne 1 -or !$owners[0]) { throw "无法唯一确认 MySQL 端口 $Port 的监听进程，检测到的 PID 为 $($owners -join '、')。" }
    $listenerId = [int]$owners[0]
    if ($listenerId -eq $Service.ProcessId) { return $listenerId }

    # Match the ownership rule used by the full server installer for the MySQL Windows monitor.
    $workers = @(Get-CimInstance Win32_Process -Filter "ProcessId=$listenerId" -ErrorAction SilentlyContinue)
    if ($workers.Count -ne 1 -or $workers[0].ParentProcessId -ne $Service.ProcessId -or $workers[0].ExecutablePath -ine $Executable) {
        throw "MySQL 端口 $Port 的监听进程（PID $listenerId）不属于 $($Service.Name) 服务（PID $($Service.ProcessId)），请核对端口归属。"
    }
    return $listenerId
}

function Get-Context([string]$ServerIp) {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw '请在正式服务器的管理员 PowerShell 中执行。' }
    if ($ServerIp -notmatch '^[0-9]+(?:\.[0-9]+){3}$' -or !(Get-NetIPAddress -AddressFamily IPv4 -IPAddress $ServerIp -ErrorAction SilentlyContinue)) {
        throw "此计算机没有目标地址 $ServerIp，未连接或修改其他服务器。"
    }
    $services = @(Get-CimInstance Win32_Service -Filter "Name='UptonPlmApi' OR Name='UptonPdmApi'")
    $databases = @(Get-CimInstance Win32_Service -Filter "Name='UptonPlmMySQL' OR Name='UptonPdmMySql'")
    if ($services.Count -ne 1 -or $databases.Count -ne 1 -or $databases[0].State -ne 'Running') { throw '无法唯一确认 UPLM API 服务和运行中的 MySQL 服务。' }
    $service = $services[0]
    $api = Get-ServiceExe $service.PathName
    $mySqlServer = Get-ServiceExe $databases[0].PathName
    if ([IO.Path]::GetFileName($api) -ine 'Pdm.Api.exe' -or [IO.Path]::GetFileName($mySqlServer) -ine 'mysqld.exe') { throw 'API 或 MySQL 宿主与正式首装布局不符。' }
    $apiDir = Split-Path -Parent $api
    $root = Split-Path -Parent $apiDir
    $registry = "HKLM:\SYSTEM\CurrentControlSet\Services\$($service.Name)"
    $entries = @((Get-ItemProperty -LiteralPath $registry -Name Environment).Environment)
    $dbConnection = Get-EnvironmentValue $entries 'ConnectionStrings__Plm'
    if (!$dbConnection) { $dbConnection = Get-EnvironmentValue $entries 'ConnectionStrings__Pdm' }
    if (!$dbConnection) {
        $environment = Get-EnvironmentValue $entries 'DOTNET_ENVIRONMENT'
        if (!$environment) { $environment = Get-EnvironmentValue $entries 'ASPNETCORE_ENVIRONMENT' }
        if (!$environment) { $environment = 'Production' }
        if ($environment -notmatch '^[A-Za-z0-9_-]+$') { throw '无法确认生产服务加载的配置。' }
        foreach ($file in @("appsettings.$environment.json", 'appsettings.json')) {
            $candidate = Join-Path $apiDir $file
            if (!(Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
            $config = Get-Content -LiteralPath $candidate -Raw -Encoding UTF8 | ConvertFrom-Json
            if (!$config.PSObject.Properties['ConnectionStrings']) { continue }
            foreach ($key in 'Plm','Pdm') {
                if ($config.ConnectionStrings.PSObject.Properties[$key]) { $dbConnection = $config.ConnectionStrings.$key; break }
            }
            if ($dbConnection) { break }
        }
    }
    if (!$dbConnection) { throw '无法从 API 服务配置确认实际数据库。' }
    $connection = [Data.Common.DbConnectionStringBuilder]::new()
    # PowerShell treats property assignments on this dictionary as option writes.
    try { $connection.set_ConnectionString($dbConnection) }
    catch { throw 'API 服务的 MySQL 连接字符串格式无效，请核对部署配置。' }
    $hostName = [string]$connection['server']
    if ($hostName -notin @('127.0.0.1', 'localhost')) { throw 'API 的 MySQL 配置未指向本机回环地址，迁移需要先核对数据库地址。' }
    $port = 0
    if (![int]::TryParse([string]$connection['port'], [ref]$port) -or $port -lt 1 -or $port -gt 65535) {
        throw 'API 的 MySQL 配置缺少有效的 TCP 端口，请核对部署配置。'
    }
    $database = Get-EnvironmentValue $entries 'PLM_DATABASE_NAME'
    if (!$database) { $database = Get-EnvironmentValue $entries 'PDM_DATABASE_NAME' }
    if (!$database) { $database = [string]$connection['database'] }
    if ($database -notmatch '^[a-zA-Z0-9_]{1,64}$' -or $database -in @('mysql','sys','information_schema','performance_schema')) {
        throw 'API 的 MySQL 配置未指定有效的业务库名，请核对部署配置。'
    }
    $listenerId = Get-MigrationMySqlListenerId $databases[0] $mySqlServer $port
    $defaults = Join-Path $root 'local\secrets\mysql-root-client.ini'
    $bin = Split-Path -Parent $mySqlServer
    $workerFile = Join-Path $root 'cad-archive-worker\storage-roots.txt'
    # API and worker resolve this file beside the API directory, including on a formal installation.
    foreach ($file in @($api, $mySqlServer, $defaults, (Join-Path $bin 'mysql.exe'), (Join-Path $bin 'mysqldump.exe'), $workerFile)) {
        Assert-PlainPath $file
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "缺少正式部署所需文件：$file" }
    }
    $paths = @(Get-MigrationPaths)
    $envKeys = @($paths.Env) + @($paths.Env | ForEach-Object { $_ -replace '^Plm__', 'Pdm__' }) + @($script:VerifyKey)
    return [pscustomobject]@{ Ip = $ServerIp; Root = $root; Api = $api; Service = $service.Name; Account = $service.StartName
        Registry = $registry; WorkerFile = $workerFile; Keys = $envKeys; Paths = $paths; Database = $database; DbPort = $port
        DbService = $databases[0].Name; DbServiceProcessId = $databases[0].ProcessId; DbListenerProcessId = $listenerId
        MySql = Join-Path $bin 'mysql.exe'; MySqlDump = Join-Path $bin 'mysqldump.exe'
        MySqlOptions = @("--defaults-file=$defaults", '--no-login-paths', '--protocol=TCP', '--host=127.0.0.1', "--port=$port", '--connect-timeout=5', "--database=$database") }
}

function Get-RuntimeTree([string]$Root) {
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count) {
        foreach ($item in (Get-ChildItem -LiteralPath ($pending.Pop()) -Force)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "目录内含链接，无法保证完整复制：$($item.FullName)" }
            if ($item.PSIsContainer) { $pending.Push($item.FullName) }
            $item
        }
    }
}

function Get-CadRoots($Context, $Settings) {
    $old = $Context.Paths | Where-Object History -eq 'browserCad'
    $roots = @(Get-Content -LiteralPath $Context.WorkerFile -Encoding UTF8 | Where-Object { ![string]::IsNullOrWhiteSpace($_) })
    if (!$roots.Count -or (Get-NormalPath $roots[0]) -ine $old.From) { throw 'CAD 工作进程的当前目录与数据库记录不一致。' }
    $history = if ($Settings.historicalRoots -and $Settings.historicalRoots.PSObject.Properties['browserCad']) { $Settings.historicalRoots.browserCad }
    return @($roots + @($history) | Where-Object { $_ } | ForEach-Object { Get-NormalPath $_ } | Select-Object -Unique)
}

function Assert-JobsIdle($Context, $CadRoots) {
    $pending = 0
    foreach ($root in $CadRoots) {
        Assert-PlainPath $root
        if (!(Test-Path -LiteralPath $root -PathType Container)) { continue }
        foreach ($folder in (Get-ChildItem -LiteralPath $root -Directory -Force | Where-Object Name -Match '^[a-fA-F0-9]{32}$')) {
            Assert-PlainPath $folder.FullName
            $jobPath = Join-Path $folder.FullName 'job.json'
            if (!(Test-Path -LiteralPath $jobPath)) { continue }
            Assert-PlainPath $jobPath
            $job = Get-Content -LiteralPath $jobPath -Encoding UTF8 -Raw | ConvertFrom-Json
            if ($job.state -in @('Uploading','Queued','Processing','Committing')) { $pending++; continue }
            if ($job.state -eq 'Succeeded' -and (Test-Path -LiteralPath (Join-Path $folder.FullName 'native-preview-bindings.json'))) {
                $previews = Get-Item -LiteralPath (Join-Path $folder.FullName 'native-previews.json') -ErrorAction SilentlyContinue
                $attached = Get-Item -LiteralPath (Join-Path $folder.FullName 'native-previews-attached.json') -ErrorAction SilentlyContinue
                if (($job.PSObject.Properties['previewsPending'] -and $job.previewsPending) -or
                    ($previews -and (!$attached -or $previews.LastWriteTimeUtc -gt $attached.LastWriteTimeUtc))) { $pending++ }
            }
        }
    }
    $publishing = @(Invoke-MigrationSql $Context "SELECT COUNT(*) FROM release_package WHERE state='Publishing';")
    if ($publishing.Count -ne 1 -or $publishing[0] -notmatch '^\d+$') { throw '无法核对正在执行的发布和转图任务。' }
    if ($pending -or [long]$publishing[0]) { throw "仍有 $pending 个网页 CAD 任务和 $($publishing[0]) 个发布任务在处理，请在维护窗口内等任务结束后重试。" }
}

function Get-CadWatchers($Context) {
    $workers = @(Get-CimInstance Win32_Process -Filter "Name='Upton.Pdm.CadArchiveWorker.exe' OR Name='Pdm.CadArchiveWorker.exe'")
    $watch = @($workers | Where-Object { $_.CommandLine -match '(?:^|\s)--watch(?:-config)?(?:\s|$)' })
    $expected = '\s--watch-config\s+"?' + [regex]::Escape($Context.WorkerFile) + '"?\s*$'
    if ($watch.Count -gt 1 -or @($watch | Where-Object CommandLine -NotMatch $expected).Count -or
        @($workers | Where-Object { !$_.CommandLine }).Count -or ($workers.Count -and !$watch.Count)) {
        throw '发现独立、重复或使用旧目录启动的 CAD 工作进程，请先由维护人员核对。'
    }
    return $watch
}

function Write-AtomicText([string]$Path, [string]$Value) {
    $tmp = $Path + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    $previous = $tmp + '.previous'
    try {
        [IO.File]::WriteAllText($tmp, $Value, $script:Utf8)
        if ([IO.File]::Exists($Path)) {
            [IO.File]::Replace($tmp, $Path, $previous)
            [IO.File]::Delete($previous)
        }
        else { [IO.File]::Move($tmp, $Path) }
    } finally { if ([IO.File]::Exists($tmp)) { [IO.File]::Delete($tmp) } }
}

function Save-Journal($State, [string]$Path, [string]$Phase) {
    $previous = $State.Phase
    $State.Phase = $Phase
    try { Write-AtomicText $Path ($State | ConvertTo-Json -Depth 35) }
    catch { $State.Phase = $previous; throw }
}

function Set-WorkerConfig($Context, [string]$Text) {
    Assert-PlainPath $Context.WorkerFile
    Write-AtomicText $Context.WorkerFile $Text
}

function Pause-CadWorker($Context, [string]$Id) {
    $flag = $Context.WorkerFile + '.pause'
    $ack = $Context.WorkerFile + '.paused'
    $workers = @(Get-CadWatchers $Context)
    $started = [DateTime]::UtcNow
    if (Test-Path -LiteralPath $flag) {
        Assert-PlainPath $flag
        if ([IO.File]::ReadAllText($flag) -cne $Id) { throw 'CAD 工作进程已被其他备份或迁移暂停。' }
    } else {
        $stream = [IO.File]::Open($flag, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try { $bytes = $script:Utf8.GetBytes($Id); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
    }
    if (!$workers.Count) { return }
    $deadline = $started.AddSeconds(60)
    do {
        if ([IO.File]::Exists($ack)) {
            try {
                $record = Get-Content -LiteralPath $ack -Raw -Encoding UTF8 | ConvertFrom-Json
                $pausedAt = if ($record.PausedAt -is [DateTime]) { $record.PausedAt.ToUniversalTime() }
                    else { [DateTimeOffset]::Parse([string]$record.PausedAt).UtcDateTime }
                if ([int]$record.ProcessId -eq [int]$workers[0].ProcessId -and $pausedAt -ge $started) { return }
            } catch { }
        }
        Start-Sleep -Milliseconds 400
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'CAD 工作进程未确认暂停，未继续迁移。'
}

function Resume-CadWorker($Context, [string]$Id) {
    $flag = $Context.WorkerFile + '.pause'
    if ([IO.File]::Exists($flag) -and [IO.File]::ReadAllText($flag) -ceq $Id) { [IO.File]::Delete($flag) }
}

function Assert-WorkerHeartbeat([string]$Root, [datetime]$Since) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    $heartbeat = Join-Path $Root 'worker-heartbeat.txt'
    do {
        $item = Get-Item -LiteralPath $heartbeat -ErrorAction SilentlyContinue
        if ($item -and $item.LastWriteTimeUtc -ge $Since) { return }
        Start-Sleep -Milliseconds 300
    } while ([DateTime]::UtcNow -lt $deadline)
    throw '未观察到 CAD 工作进程在目标目录更新心跳。'
}

function Assert-ServiceHealth($Context) {
    $deadline = [DateTime]::UtcNow.AddSeconds(90)
    do {
        try {
            $service = Get-CimInstance Win32_Service -Filter "Name='$($Context.Service)'"
            $listeners = @(Get-NetTCPConnection -State Listen -OwningProcess $service.ProcessId -ErrorAction SilentlyContinue)
            if ($service.State -eq 'Running' -and $listeners.LocalPort -contains 5080 -and $listeners.LocalPort -contains 5173) {
                $health = Invoke-RestMethod -Uri 'http://127.0.0.1:5080/health' -TimeoutSec 4
                if ($health.status -eq 'ok' -and $health.database -eq 'MySql') { return }
            }
        } catch { }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'UPLM API 未通过本机 5080／5173 健康及进程归属校验。'
}

function Stop-VerifiedApi($Context) {
    $service = Get-CimInstance Win32_Service -Filter "Name='$($Context.Service)'"
    if ((Get-ServiceExe $service.PathName) -ine $Context.Api) { throw 'API 服务的可执行文件已变化，停止切换。' }
    if ($service.State -ne 'Stopped') { Stop-Service -Name $Context.Service }
    (Get-Service -Name $Context.Service).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(45))
    if (@(Get-NetTCPConnection -State Listen -LocalPort 5080, 5173 -ErrorAction SilentlyContinue).Count) { throw 'API 停止后仍有程序监听 UPLM 的端口。' }
    $converters = @(Get-CimInstance Win32_Process -Filter "Name='Upton.Pdm.SolidWorks.PreviewWorker.exe'")
    if (@($converters | Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf('C:\ProgramData\UPTON-PLM\Work\Conversion', [StringComparison]::OrdinalIgnoreCase) -ge 0 }).Count) {
        throw '服务器本机转图进程仍在使用原目录。'
    }
}

function Assert-MaintenanceFirewall {
    if (@(Get-NetFirewallProfile -PolicyStore ActiveStore | Where-Object { $_.Enabled -ne 'True' }).Count) { throw 'Windows 防火墙配置未全部启用，不能安全隔离内网流量。' }
}

function Set-MaintenanceGate($Context, [string]$Id) {
    Assert-MaintenanceFirewall
    $name = 'UPLM-RuntimeMigration-' + $Id
    if (!(Get-NetFirewallRule -Name $name -PolicyStore PersistentStore -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name $name -DisplayName 'UPLM 运行目录维护' -PolicyStore PersistentStore -Direction Inbound -Action Block -Protocol TCP -LocalPort 5173 -Program $Context.Api -Profile Any | Out-Null
    }
    $rule = Get-NetFirewallRule -Name $name -PolicyStore ActiveStore -ErrorAction SilentlyContinue
    if (!$rule -or $rule.Enabled -ne 'True' -or $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Block') { throw '维护期间的内网隔离规则未生效。' }
}

function Remove-MaintenanceGate([string]$Id) {
    $name = 'UPLM-RuntimeMigration-' + $Id
    if (Get-NetFirewallRule -Name $name -PolicyStore PersistentStore -ErrorAction SilentlyContinue) {
        Remove-NetFirewallRule -Name $name -PolicyStore PersistentStore
    }
}

function New-PrivateBackup([string]$Path) {
    [void][IO.Directory]::CreateDirectory($Path)
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($oldRule in @($acl.Access)) { $acl.RemoveAccessRuleAll($oldRule) }
    foreach ($sid in @('S-1-5-18','S-1-5-32-544')) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new([Security.Principal.SecurityIdentifier]::new($sid), 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Save-DatabaseBackup($Context, [string]$Directory) {
    $dumpExe = $Context.MySqlDump
    $options = $Context.MySqlOptions | Where-Object { $_ -notlike '--database=*' -and $_ -notlike '--connect-timeout=*' }
    $output = Join-Path $Directory ($Context.Database + '.sql')
    & $dumpExe @options --single-transaction --quick --routines --triggers --events --hex-blob --set-gtid-purged=OFF "--result-file=$output" $Context.Database 2> (Join-Path $Directory 'mysql-backup.log')
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $output -PathType Leaf) -or (Get-Item -LiteralPath $output).Length -eq 0) { throw '数据库备份失败，未停服务或更改路径。' }
    (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash | Set-Content -LiteralPath ($output + '.sha256') -Encoding ASCII
}

function Get-AclSignature([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $sidType = [Security.Principal.SecurityIdentifier]
    $rules = @($acl.GetAccessRules($true, $true, $sidType) | ForEach-Object {
        "$($_.IdentityReference.Value)|$([int]$_.FileSystemRights)|$($_.AccessControlType)|$($_.InheritanceFlags)|$($_.PropagationFlags)"
    } | Sort-Object)
    return (@($acl.GetOwner($sidType).Value, $acl.GetGroup($sidType).Value) + $rules) -join "`n"
}

function Copy-RuntimeDirectory($Path, [string]$BackupDirectory, [switch]$ForBackup) {
    Assert-PlainPath $Path.From
    $destination = if ($ForBackup) { Join-Path (Join-Path $BackupDirectory 'files') $Path.Relative } else { $Path.To }
    Assert-PlainPath $destination
    if (Test-Path -LiteralPath $destination) { throw "目标已存在，未覆盖：$destination" }
    $source = @(Get-RuntimeTree $Path.From)
    if ($ForBackup) {
        $log = Join-Path $BackupDirectory ("backup-$($Path.Key).log")
        # The backup inherits the restricted ACL from the migration record directory.
        $copyOptions = @('/COPY:DAT')
    } else {
        $log = Join-Path $BackupDirectory ("copy-$($Path.Key).log")
        [void][IO.Directory]::CreateDirectory($destination)
        $rootAcl = Get-Acl -LiteralPath $Path.From
        $rootAcl.SetAccessRuleProtection($true, $true)
        Set-Acl -LiteralPath $destination -AclObject $rootAcl
        $copyOptions = @('/COPYALL', '/SECFIX')
    }
    & robocopy.exe $Path.From $destination @copyOptions /E /DCOPY:DAT /R:2 /W:2 /MT:8 /XJ /NP "/UNILOG:$log" | Out-Null
    if ($LASTEXITCODE -ge 2) { throw "目录复制出现失败、额外文件或差异，请检查日志：$log" }
    $actual = @(Get-RuntimeTree $destination)
    if ($source.Count -ne $actual.Count -or (!$ForBackup -and (Get-AclSignature $Path.From) -cne (Get-AclSignature $destination))) {
        throw "复制的清单或根目录权限不一致：$($Path.Key)"
    }
    $prefixLength = $Path.From.Length + 1
    foreach ($entry in $source) {
        $relative = $entry.FullName.Substring($prefixLength)
        $target = Join-Path $destination $relative
        $copy = Get-Item -LiteralPath $target -Force
        if ($copy.PSIsContainer -ne $entry.PSIsContainer -or (!$ForBackup -and (Get-AclSignature $entry.FullName) -cne (Get-AclSignature $target))) {
            throw "复制后的目录类型、权限或所有者不一致：$relative"
        }
        if (!$entry.PSIsContainer -and ($copy.Length -ne $entry.Length -or
            (Get-FileHash -LiteralPath $entry.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash)) {
            throw "复制文件内容不一致：$relative"
        }
    }
    return $source.Count
}

function Get-Plan($Context, [string]$Backup) {
    Assert-ServiceHealth $Context
    Assert-MaintenanceFirewall
    Assert-PlainPath $Backup
    Assert-PlainPath $script:DestinationRoot
    $targetDisk = Get-FixedNtfsDrive $script:DestinationRoot
    $backupDisk = Get-FixedNtfsDrive $Backup
    if (Test-Path -LiteralPath $script:DestinationRoot) { throw "迁移目标应为新的目录：$script:DestinationRoot。若已有上次留下的副本，请核对后另行保留。" }
    $original = Get-StorageHex $Context
    $before = Convert-FromHex $original | ConvertFrom-Json
    $next = New-StorageSettings $original $Context.Paths
    $cadRoots = @(Get-CadRoots $Context $before)
    foreach ($root in $cadRoots) { Assert-PlainPath $root }
    if (Test-Path -LiteralPath ($Context.WorkerFile + '.pause')) { throw '检测到已有 CAD 备份或维护暂停，不能同时迁移。' }
    $workers = @(Get-CadWatchers $Context)
    Assert-JobsIdle $Context $cadRoots

    $databaseMeta = @(Invoke-MigrationSql $Context "SELECT @@datadir; SELECT COALESCE(SUM(data_length+index_length),0) FROM information_schema.tables WHERE table_schema=DATABASE();")
    if ($databaseMeta.Count -ne 2 -or $databaseMeta[1] -notmatch '^\d+$') { throw '无法核对 MySQL 数据目录和备份空间。' }
    $reserved = @($Context.Root, $databaseMeta[0], 'C:\ProgramData\UPTON-PLM', $before.projectFileRoot,
        $before.oplAttachmentRoot, $before.programTemplateRoot, $before.backupRoot) + $cadRoots
    foreach ($root in $reserved | Where-Object { $_ }) {
        if ((Test-PathOverlap $script:DestinationRoot $root) -or (Test-PathOverlap $Backup $root)) { throw "迁移或暂存备份目录与现有业务根目录重叠：$root" }
    }
    if (Test-PathOverlap $script:DestinationRoot $Backup) { throw '迁移目标和备份目录必须彼此独立。' }
    if ((Test-Path -LiteralPath $Backup) -and !(Test-Path -LiteralPath $Backup -PathType Container)) { throw '备份目标不是目录。' }
    $size = [long]0
    $counts = @{}
    foreach ($path in $Context.Paths) {
        Assert-PlainPath $path.From
        if (!(Test-Path -LiteralPath $path.From -PathType Container)) { throw "源目录不存在：$($path.From)" }
        $totals = Get-RuntimeTree $path.From | Where-Object { !$_.PSIsContainer } | Measure-Object -Property Length -Sum
        $counts[$path.Key] = 0
        if ($totals -and $totals.Count) {
            $size += [long]$totals.Sum
            $counts[$path.Key] = $totals.Count
        }
    }
    $sample = $Context.Paths[0]
    & robocopy.exe $sample.From $sample.To /L /LEV:1 /E /COPYALL /DCOPY:DAT /R:0 /W:0 /XJ /NFL /NDL /NJH /NJS | Out-Null
    if ($LASTEXITCODE -ge 8) { throw 'Robocopy 只读预检失败，请确认管理员具备读取源目录和复制 NTFS 安全及审核权限的资格。' }
    $estimatedDump = 2 * [long]$databaseMeta[1]
    $sameDisk = $targetDisk.Name -ieq $backupDisk.Name
    $estimatedBackup = $size + $estimatedDump
    if ($targetDisk.AvailableFreeSpace -lt ($size + 512MB + $(if ($sameDisk) { $estimatedBackup } else { 0 })) -or
        (!$sameDisk -and $backupDisk.AvailableFreeSpace -lt ($estimatedBackup + 512MB))) { throw 'D 盘或备份卷可用空间不足。空间估算包含目录备份、迁移副本、数据库备份和余量。' }

    $oldEnvironment = @(Get-ManagedEnvironment $Context)
    $newEnvironment = @($oldEnvironment | Where-Object { ($_ -split '=', 2)[0] -ieq $script:VerifyKey })
    foreach ($path in $Context.Paths) {
        $newEnvironment += "$($path.Env)=$($path.To)"
        $legacy = $path.Env -replace '^Plm__', 'Pdm__'
        if ($oldEnvironment -like "$legacy=*") { $newEnvironment += "$legacy=$($path.To)" }
    }
    $watch = $Context.Paths | Where-Object History -eq 'browserCad'
    $otherRoots = @($cadRoots | Where-Object { $_ -ine $watch.From -and $_ -ine $watch.To })
    $nextSettings = $next.Value
    if (!$nextSettings.historicalRoots) { $nextSettings.historicalRoots = ConvertFrom-Json '{}' }
    if ($nextSettings.historicalRoots.PSObject.Properties['browserCad']) { $nextSettings.historicalRoots.browserCad = $otherRoots }
    elseif ($otherRoots.Count) { $nextSettings.historicalRoots | Add-Member -NotePropertyName browserCad -NotePropertyValue $otherRoots }
    $newWorker = (@($watch.To) + $otherRoots) -join "`r`n"

    return [pscustomobject]@{ Format = 'UPLM-RuntimeMove-v1'; Id = [guid]::NewGuid().ToString('N'); Phase = 'Prepared'
        Computer = $env:COMPUTERNAME; ServerIp = $Context.Ip; Api = $Context.Api; Service = $Context.Service; WorkerFile = $Context.WorkerFile
        DatabaseIdentity = Get-DbIdentity $Context; Original = $original; Next = Convert-ToHex ($nextSettings | ConvertTo-Json -Depth 35 -Compress); Rollback = $next.Rollback
        OldEnvironment = $oldEnvironment; NewEnvironment = $newEnvironment; OldWorker = [IO.File]::ReadAllText($Context.WorkerFile)
        NewWorker = $newWorker + "`r`n"; WorkerWasRunning = [bool]$workers.Count; CadRoots = $cadRoots
        SourceBytes = $size; FileCounts = $counts; EstimatedDumpBytes = $estimatedDump; BackupRoot = $Backup }
}

function Assert-Original($Context, $State) {
    if ((Get-DbIdentity $Context) -cne $State.DatabaseIdentity -or (Get-StorageHex $Context) -cne $State.Original -or
        ((@(Get-ManagedEnvironment $Context) | Sort-Object) -join "`n") -cne ((@($State.OldEnvironment) | Sort-Object) -join "`n") -or
        [IO.File]::ReadAllText($Context.WorkerFile) -cne $State.OldWorker) { throw '预检后存储设置、服务配置或工作进程目录已变化。' }
}

function Restore-Migration($Context, $State, [string]$Journal) {
    if ($State.Phase -eq 'Accepted') {
        Assert-ServiceHealth $Context
        if ((Get-StorageHex $Context) -cne $State.Next) { throw '已验收的配置后来又发生变化，需由维护人员核对。' }
        Resume-CadWorker $Context $State.Id
        Remove-MaintenanceGate $State.Id
        return
    }
    if ($State.Phase -eq 'RolledBack') { throw '该次迁移已回退，服务恢复状态请查看记录。' }
    if ($State.Phase -eq 'Prepared') {
        Resume-CadWorker $Context $State.Id
        Remove-MaintenanceGate $State.Id
        Save-Journal $State $Journal 'RolledBack'
        return
    }
    if ((Get-DbIdentity $Context) -cne $State.DatabaseIdentity) { throw '数据库身份已变化，未覆盖现有配置。' }
    $current = Get-StorageHex $Context
    if ($current -cnotin @($State.Original, $State.Next, $State.Rollback)) { throw '数据库存储设置已被其他操作修改，保留维护隔离及两份文件，请核对记录。' }
    if ($current -ceq $State.Next -and !(Get-NetFirewallRule -Name ('UPLM-RuntimeMigration-' + $State.Id) -PolicyStore ActiveStore -ErrorAction SilentlyContinue)) {
        throw '迁移期间的内网隔离已不存在，D 盘可能已有后续写入，需核对后再回退。'
    }
    Set-MaintenanceGate $Context $State.Id
    Stop-VerifiedApi $Context
    Pause-CadWorker $Context $State.Id
    $knownWorker = [IO.File]::ReadAllText($Context.WorkerFile)
    if ($knownWorker -cnotin @($State.OldWorker, $State.NewWorker)) { throw 'CAD 工作进程配置已被其他操作修改。' }
    $existingEnv = (@(Get-ManagedEnvironment $Context) | Sort-Object) -join "`n"
    $knownEnvs = @(((@($State.OldEnvironment) | Sort-Object) -join "`n"), ((@($State.NewEnvironment) | Sort-Object) -join "`n"),
        ((@(Get-VerifyEnvironment $State.NewEnvironment) | Sort-Object) -join "`n"))
    if ($existingEnv -cnotin $knownEnvs) { throw '迁移期间 API 的相关环境变量已被其他操作修改。' }
    foreach ($path in $Context.Paths) {
        Assert-PlainPath $path.From
        if (!(Test-Path -LiteralPath $path.From -PathType Container)) { throw "原目录不可用：$($path.From)" }
    }
    if ($current -ceq $State.Next) { Set-StorageHex $Context $current $State.Rollback }
    Set-ManagedEnvironment $Context $State.OldEnvironment
    Set-WorkerConfig $Context $State.OldWorker
    Start-Service -Name $Context.Service
    Assert-ServiceHealth $Context
    Resume-CadWorker $Context $State.Id
    Remove-MaintenanceGate $State.Id
    Save-Journal $State $Journal 'RolledBack'
}

function Get-VerifyEnvironment($Entries) {
    @($Entries | Where-Object { ($_ -split '=', 2)[0] -ine $script:VerifyKey }) + "$($script:VerifyKey)=true"
}

function Invoke-Cutover($Context, $State, [string]$Journal) {
    $directory = Split-Path -Parent $Journal
    try {
        $time = [Diagnostics.Stopwatch]::StartNew()
        Write-Host '正在备份业务数据库和当前存储配置。'
        Save-DatabaseBackup $Context $directory
        Assert-Original $Context $State
        Set-MaintenanceGate $Context $State.Id
        Pause-CadWorker $Context $State.Id
        Assert-JobsIdle $Context $State.CadRoots
        Write-Host '正在备份四个运行目录并核对文件内容。'
        foreach ($path in $Context.Paths) { $null = Copy-RuntimeDirectory $path $directory -ForBackup }
        Assert-Original $Context $State
        $backupSeconds = $time.Elapsed.TotalSeconds
        $time.Restart()
        # Mark the service as potentially stopped before issuing the transition.
        Save-Journal $State $Journal 'Switching'
        Stop-VerifiedApi $Context
        Assert-JobsIdle $Context $State.CadRoots
        Assert-Original $Context $State
        $pauseSeconds = $time.Elapsed.TotalSeconds
        $time.Restart()
        Write-Host '正在逐目录复制、核对文件内容及 NTFS 权限。'
        $copied = [ordered]@{}
        foreach ($path in $Context.Paths) { $copied[$path.Key] = Copy-RuntimeDirectory $path $directory }
        $copySeconds = $time.Elapsed.TotalSeconds
        $time.Restart()
        Assert-Original $Context $State
        # Write the worker roots before startup. Otherwise initialization remembers the copied C drive queue as a second active root.
        Set-WorkerConfig $Context $State.NewWorker
        Set-ManagedEnvironment $Context (Get-VerifyEnvironment $State.NewEnvironment)
        Set-StorageHex $Context $State.Original $State.Next
        Write-Host '正在启动 API，并以服务账户验证目录可读写。'
        Start-Service -Name $Context.Service
        Assert-ServiceHealth $Context
        if ((Get-StorageHex $Context) -cne $State.Next -or [IO.File]::ReadAllText($Context.WorkerFile).TrimEnd() -cne $State.NewWorker.TrimEnd()) {
            throw '重启后存储记录或 CAD 工作目录与准备的配置不一致。'
        }
        Set-ManagedEnvironment $Context $State.NewEnvironment
        $resumed = [DateTime]::UtcNow
        Resume-CadWorker $Context $State.Id
        if ($State.WorkerWasRunning) {
            $newCad = ($Context.Paths | Where-Object History -eq 'browserCad').To
            Assert-WorkerHeartbeat $newCad $resumed
        }
        $verificationSeconds = $time.Elapsed.TotalSeconds
        # Once traffic is reopened, new work on D: must never be rolled back by this script.
        Save-Journal $State $Journal 'Accepted'
        Remove-MaintenanceGate $State.Id
        [pscustomobject]@{ Status = '已迁移并通过服务验证'; Record = $Journal; CopiedEntries = $copied
            BackupSeconds = [Math]::Round($backupSeconds, 1); PauseSeconds = [Math]::Round($pauseSeconds, 1)
            CopyAndCheckSeconds = [Math]::Round($copySeconds, 1); RestartAndCheckSeconds = [Math]::Round($verificationSeconds, 1)
            CadHeartbeat = if ($State.WorkerWasRunning) { '已验证新目录心跳' } else { '迁移前后台未运行，请联机后验证' } }
    } catch {
        $failure = $_.Exception.Message
        try { Restore-Migration $Context $State $Journal }
        catch { throw "迁移中断：$failure。自动恢复仍需处理：$($_.Exception.Message)。请保留两份目录和迁移记录 $Journal。" }
        if ($State.Phase -eq 'Accepted') { throw "迁移配置已验收，维护隔离已恢复：$failure。记录保存在 $Journal。" }
        throw "迁移未完成，已恢复原配置和服务：$failure。记录保存在 $Journal。"
    }
}

function Invoke-RuntimeMigration([string]$Mode, [string]$ServerIp, [string]$Backup, [string]$Recovery) {
    $context = Get-Context $ServerIp
    $mutexHash = [Security.Cryptography.SHA256]::Create()
    try { $lockKey = ([BitConverter]::ToString($mutexHash.ComputeHash([Text.Encoding]::UTF8.GetBytes($context.Root.ToLowerInvariant())))).Replace('-', '') }
    finally { $mutexHash.Dispose() }
    $mutex = [Threading.Mutex]::new($false, ('Global\UPLM-StorageBackup-' + $lockKey))
    $locked = $false
    try {
        try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
        if (!$locked) { throw '本机已有备份或迁移正在执行。' }
        if ($Mode -eq 'Recover') {
            $journal = Get-NormalPath $Recovery
            Assert-PlainPath $journal
            $state = Get-Content -LiteralPath $journal -Encoding UTF8 -Raw | ConvertFrom-Json
            if ($state.Format -ne 'UPLM-RuntimeMove-v1' -or $state.Id -notmatch '^[a-f0-9]{32}$' -or $state.ServerIp -ne $context.Ip -or
                $state.Computer -ne $env:COMPUTERNAME -or $state.Api -ne $context.Api -or $state.Service -ne $context.Service -or
                $state.WorkerFile -ne $context.WorkerFile -or $state.Phase -notin @('Prepared','Switching','Accepted','RolledBack') -or
                $journal -ine (Join-Path (Join-Path $state.BackupRoot $state.Id) 'migration.json')) { throw '恢复记录与本次服务器或安装实例不符。' }
            Restore-Migration $context $state $journal
            return [pscustomobject]@{ Phase = $state.Phase; Record = $journal }
        }

        $plan = Get-Plan $context (Get-NormalPath $Backup)
        if ($Mode -ne 'Apply') {
            return [pscustomobject]@{ Status = '只读预检通过'; Server = $context.Ip; ApiService = $context.Service; ApiAccount = $context.Account
                Database = $context.Database; DatabasePort = $context.DbPort; DatabaseService = $context.DbService
                DatabaseServiceProcessId = $context.DbServiceProcessId; DatabaseListenerProcessId = $context.DbListenerProcessId
                BackupRoot = $plan.BackupRoot; SourceBytes = $plan.SourceBytes; EstimatedDumpBytes = $plan.EstimatedDumpBytes
                CadWorkerRunning = $plan.WorkerWasRunning; Directories = @($context.Paths | ForEach-Object {
                    [pscustomobject]@{ Source = $_.From; Target = $_.To; FileCount = $plan.FileCounts[$_.Key] }
                }) }
        }
        $directory = Join-Path $plan.BackupRoot $plan.Id
        Assert-PlainPath $directory
        if (Test-Path -LiteralPath $directory) { throw '迁移记录目录已存在。' }
        New-PrivateBackup $directory
        $journal = Join-Path $directory 'migration.json'
        Save-Journal $plan $journal 'Prepared'
        Write-Host "迁移记录：$journal"
        Invoke-Cutover $context $plan $journal
    } finally {
        if ($locked) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-RuntimeMigration $PSCmdlet.ParameterSetName $ExpectedServerIp $BackupRoot $RecoverFrom | ConvertTo-Json -Depth 8
}
