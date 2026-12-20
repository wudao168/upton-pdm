# 只用进程内回环监听和模拟进程列表，不启动或连接实际数据库。
$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 按本机代码页读取没有 BOM 的脚本，含中文时可能在加载阶段就报错。
$startupPath = Join-Path $PSScriptRoot 'LocalDatabaseStartup.ps1'
if ([BitConverter]::ToString([IO.File]::ReadAllBytes($startupPath), 0, 3) -ne 'EF-BB-BF') {
    throw '自动恢复任务使用 Windows PowerShell 5.1，启动脚本须保存为带 BOM 的 UTF-8。'
}
. $startupPath
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root '.runtime\mysql-8.4.11-winx64\bin\mysqld.exe'
$ini = Join-Path $root '.local\mysql\recovery-c-my.ini'
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
$port = $listener.LocalEndpoint.Port
$listener.Stop()
$server = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, $port)
$attempts = 0
$running = $false
$owner = 22
$mode = 'Normal'
$parent = [pscustomobject]@{ ProcessId=21; ExecutablePath=$exe; CommandLine=('"'+$exe+'" --defaults-file="'+$ini+'"') }
$child = [pscustomobject]@{ ProcessId=22; ExecutablePath=$exe; CommandLine=('"'+$exe+'" "--defaults-file='+$ini+'"') }

function Test-UplmRuntimeProcess { return $script:running }
function Get-CimInstance {
    if ($script:running) { $parent; $child }
}
function Get-NetTCPConnection {
    [pscustomobject]@{ LocalAddress='127.0.0.1'; OwningProcess=$script:owner }
}
function Start-Process {
    param($FilePath,$ArgumentList,$WindowStyle,$ErrorAction,[switch]$PassThru)
    if ($FilePath -ne $exe -or $ArgumentList -ne ('--defaults-file="'+$ini+'"') -or $WindowStyle -ne 'Hidden') {
        throw '启动参数不符。'
    }
    $script:attempts++
    $script:running = $true
    if ($script:mode -eq 'Normal') { $server.Start() }
    if ($script:mode -in 'Exited','HandOff') {
        $script:running = $script:mode -eq 'HandOff'
        $childProcess = [pscustomobject]@{ Id=21; HasExited=$true; ExitCode=1 }
        $childProcess | Add-Member ScriptMethod Dispose { }
        return $childProcess
    }
}
function Assert-StartupFailure([string]$Text) {
    try { Wait-UplmLocalDatabase -Root $root -Port $port -TimeoutSeconds 1 -PollMilliseconds 50 }
    catch { if ($_.Exception.Message.Contains($Text)) { return }; throw }
    throw "未触发保护 $Text"
}

try {
    Wait-UplmLocalDatabase -Root $root -Port $port -PollMilliseconds 10
    Wait-UplmLocalDatabase -Root $root -Port $port -PollMilliseconds 10
    if ($attempts -ne 1 -or $server.Pending()) { throw '重复启动或探测建立了连接。' }
    $owner = 23
    Assert-StartupFailure '无法确认端口'
    $owner = 22
    $child.CommandLine += '.other'
    Assert-StartupFailure '无法确认端口'
    $child.CommandLine = $child.CommandLine.Replace('.other','')
    $server.Stop()
    Assert-StartupFailure '秒内未就绪'
    if ($attempts -ne 1) { throw '正在初始化时重复启动。' }
    $running = $false
    $mode = 'Interrupted'
    Assert-StartupFailure '秒内未就绪'
    if ($attempts -ne 2) { throw '中断时重复启动。' }
    $server.Start()
    Wait-UplmLocalDatabase -Root $root -Port $port -PollMilliseconds 10
    if ($attempts -ne 2 -or $server.Pending()) { throw '故障恢复后重复连接。' }
    $server.Stop()
    $running = $false
    $mode = 'Exited'
    Assert-StartupFailure '提前退出'
    if ($attempts -ne 3) { throw '提前失败后重复启动。' }
    $mode = 'HandOff'
    Assert-StartupFailure '秒内未就绪'
    if ($attempts -ne 4) { throw '父进程退出时重复启动。' }
    Write-Output '通过。覆盖首次启动、重复检查、其他监听进程、其他配置、初始化、超时和恢复。'
}
finally { $server.Stop() }

# 两个独立运行空间同时进入启动函数，共享模拟数据库和同一个命名互斥量。
$shared = [hashtable]::Synchronized(@{ Ready=$false; Starts=[Collections.Concurrent.ConcurrentQueue[int]]::new() })
$barrier = [Threading.Barrier]::new(2)
$worker = {
    param($path,$sharedState,$gate,$number)
    $ErrorActionPreference = 'Stop'
    . $path
    function Get-UplmLocalDatabaseState {
        if ($sharedState.Ready) { return 'Ready' }
        return 'Stopped'
    }
    function Test-UplmRuntimeProcess { return $true }
    function Start-Process {
        $sharedState.Starts.Enqueue(1)
        Start-Sleep -Milliseconds 200
        $sharedState.Ready = $true
    }
    if (!$gate.SignalAndWait(5000)) { throw '启动模拟未能同步。' }
    Wait-UplmLocalDatabase -Root (Split-Path -Parent $path) -Port $number -TimeoutSeconds 5 -PollMilliseconds 10
}
$workers = @()
try {
    foreach ($i in 1..2) {
        $shell = [PowerShell]::Create()
        $null = $shell.AddScript($worker.ToString()).AddArgument((Join-Path $PSScriptRoot 'LocalDatabaseStartup.ps1')).AddArgument($shared).AddArgument($barrier).AddArgument($port)
        $workers += [pscustomobject]@{ Shell=$shell; Result=$shell.BeginInvoke() }
    }
    foreach ($job in $workers) {
        $null = $job.Shell.EndInvoke($job.Result)
        if ($job.Shell.HadErrors) { throw $job.Shell.Streams.Error[0] }
    }
    if ($shared.Starts.Count -ne 1) { throw '并发启动次数不正确。' }
    Write-Output '通过。两个启动入口同时执行，仅创建一次模拟数据库进程。'
}
finally {
    foreach ($job in $workers) { $job.Shell.Dispose() }
    $barrier.Dispose()
}

$api = @{ Listens=$true; Launches=0; Checks=0; Failure=$false }
function Test-UplmLocalApiListener { return $api.Listens }
function Invoke-RestMethod {
    $api.Checks++
    if ($api.Checks -eq 1) { throw '模拟首次数据库核验未通过' }
    return @{ status='ok'; service='upton-plm-api'; apiPort=$port; database='MySql'; mysqlPort=3308 }
}
$start = {
    $api.Launches++
    $api.Listens = !$api.Failure
    $mock = [pscustomobject]@{Id=100;HasExited=$api.Failure;ExitCode=1}
    $mock | Add-Member ScriptMethod Dispose { }
    return $mock
}
$record = @{HealthFailures=0}
Wait-UplmLocalApi -Root $root -Timings $record -StartApi $start -Port $port -PollMilliseconds 10 -TimeoutSeconds 3
if ($api.Launches -or $record.HealthFailures -ne 1 -or $api.Checks -ne 2) { throw '已有服务健康检查不符。' }
$running = $false
$api.Listens = $false
Wait-UplmLocalApi -Root $root -Timings $record -StartApi $start -Port $port -PollMilliseconds 10 -TimeoutSeconds 3
if ($api.Launches -ne 1 -or $record.ApiPid -ne 100) { throw '接口启动计时异常。' }
$api.Listens = $false
$api.Failure = $true
try {
    Wait-UplmLocalApi -Root $root -Timings $record -StartApi $start -Port $port -PollMilliseconds 10 -TimeoutSeconds 2
    throw '未检测到接口进程失败。'
} catch {
    if (!$_.Exception.Message.Contains('进程提前退出') -or $record.ApiExitCode -ne 1) { throw }
}
Write-Output '通过。接口健康检查失败后恢复，未重复启动，进程提前退出可识别。'


$taskStub = [pscustomobject]@{
    State='Ready'
    Actions=@([pscustomobject]@{
        Execute="$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
        WorkingDirectory=$root
        Arguments='-NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $root 'deploy\Start-LocalPdmRuntime-C.ps1') + '"'
    })
    Principal=[pscustomobject]@{UserId='SYSTEM'}
}
$requests = 0
function Get-ScheduledTask { $taskStub }
function Start-ScheduledTask { $script:requests++ }
if (Request-UplmRuntimeTask -Root $root -SessionId 0) { throw '系统会话不能重复委派。' }
if (!(Request-UplmRuntimeTask -Root $root -SessionId 1)) { throw '桌面会话未委派。' }
$taskStub.State = 'Running'
if (!(Request-UplmRuntimeTask -Root $root -SessionId 1) -or $requests -ne 1) { throw '任务不应重复启动。' }
$taskStub.Actions[0].WorkingDirectory = 'wrong'
try {
    Request-UplmRuntimeTask -Root $root -SessionId 1
    throw '未阻止错误路径。'
} catch {
    if (!$_.Exception.Message.Contains('不匹配')) { throw }
}
$checks = 0
function Test-UplmLocalApiListener { $script:checks++; return $script:checks -ge 2 }
Wait-UplmLocalApi -Root $root -Timings @{HealthFailures=0} -StartApi { throw '委派后不应直接启动。' } -ObserveOnly -Port $port -PollMilliseconds 10 -TimeoutSeconds 2
Write-Output '通过。桌面会话只委派一次，系统会话不递归，拒绝错误路径，等待期间不创建重复进程。'
