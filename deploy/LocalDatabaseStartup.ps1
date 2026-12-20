function Test-UplmRuntimeProcess([string]$Name) {
    $found = [Diagnostics.Process]::GetProcessesByName($Name)
    try { return $found.Length -gt 0 }
    finally { foreach ($item in $found) { $item.Dispose() } }
}

# 运行时检查不打开 MySQL 连接，避免守护任务每次留下未完成的握手。
function Get-UplmLocalDatabaseState {
    param([string]$Executable, [string]$Config, [int]$Port, [switch]$WaitForListener)

    $listeners = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
        Where-Object { $_.Port -eq $Port -and $_.Address.ToString() -in '127.0.0.1','0.0.0.0','::' })
    if (!$listeners.Count) {
        if ($WaitForListener) { return 'Starting' }
        # 冷启动尚无 mysqld 时不为一次空查询加载 CIM。发现进程仍按完整路径核验。
        if (!(Test-UplmRuntimeProcess 'mysqld')) { return 'Stopped' }
    }
    $processes = @(Get-CimInstance Win32_Process -Filter "Name='mysqld.exe'" -ErrorAction Stop)
    # 父进程可能只引用文件名，子进程也可能将整个参数放在双引号内。
    $pattern = '(?:^|\s)--defaults-file=' + [regex]::Escape($Config) + '(?:\s|$)'
    $matching = @($processes | Where-Object {
        $_.ExecutablePath -eq $Executable -and $_.CommandLine -and
            $_.CommandLine.Replace('/', '\').Replace('"', '') -match $pattern
    })
    if ($listeners.Count) {
        $owners = @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction Stop |
            Where-Object { $_.LocalAddress -in '127.0.0.1','0.0.0.0','::' } |
            Select-Object -ExpandProperty OwningProcess -Unique)
        if ($owners.Count -ne 1 -or $owners[0] -notin $matching.ProcessId) {
            throw "无法确认端口 $Port 属于本机 PLM 数据库。请核对监听进程和配置文件。"
        }
        return 'Ready'
    }
    if ($matching.Count) { return 'Starting' }
    if ($processes | Where-Object { !$_.CommandLine -or $_.CommandLine.Contains($Config) }) {
        throw '无法确认已有数据库进程的启动配置。请核对运行账户及数据库路径。'
    }
    return 'Stopped'
}

function Wait-UplmLocalDatabase {
    param(
        [Parameter(Mandatory)][string]$Root,
        [int]$Port = 3308,
        [ValidateRange(1,600)][int]$TimeoutSeconds = 240,
        [ValidateRange(1,10000)][int]$PollMilliseconds = 500,
        [hashtable]$Timings = @{}
    )
    $executable = Join-Path $Root '.runtime\mysql-8.4.11-winx64\bin\mysqld.exe'
    $config = Join-Path $Root '.local\mysql\recovery-c-my.ini'
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $mutex = [Threading.Mutex]::new($false, "Global\UPLM.LocalDatabaseStartup.$Port")
    $acquired = $false
    $process = $null
    try {
        try { $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds($TimeoutSeconds)) }
        catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (!$acquired) { throw '等待其他数据库启动任务超时，请核对运行状态。' }
        $state = Get-UplmLocalDatabaseState $executable $config $Port
        $Timings.DatabaseState = $state
        $Timings.CheckMs = $timer.ElapsedMilliseconds
        if ($state -eq 'Ready') { return }
        # mysqld 初始化期间可能同时存在父子进程，尚未监听并不代表需要再启动一次。
        if ($state -eq 'Stopped') {
            $options = @{
                FilePath = $executable
                ArgumentList = '--defaults-file="' + $config + '"'
            }
            $process = Start-Process @options -WindowStyle Hidden -PassThru -ErrorAction Stop
            $Timings.DatabasePid = $process.Id
        }
        while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
            Start-Sleep -Milliseconds $PollMilliseconds
            if ((Get-UplmLocalDatabaseState $executable $config $Port -WaitForListener) -eq 'Ready') { return }
            # Windows 上的父进程可能交给子进程接管，退出后再次核对同一配置，禁止直接再启动。
            if ($process -and $process.HasExited) {
                $state = Get-UplmLocalDatabaseState $executable $config $Port
                if ($state -eq 'Ready') { return }
                if ($state -eq 'Stopped') {
                    $Timings.DatabaseExitCode = $process.ExitCode
                    throw '本机数据库启动进程提前退出，且没有同配置的接管进程。请检查数据库错误日志。'
                }
                $process.Dispose()
                $process = $null
            }
            if (!$process -and !(Test-UplmRuntimeProcess 'mysqld')) {
                throw '等待期间本机数据库进程已退出，请检查数据库错误日志。'
            }
        }
        throw "本机数据库在 $TimeoutSeconds 秒内未就绪，请检查数据库错误日志。"
    }
    finally {
        $Timings.DatabaseMs = $timer.ElapsedMilliseconds
        if ($process) { $process.Dispose() }
        if ($acquired) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}


# 只有真实的 /health 数据库查询成功才报告就绪，不单独连接 MySQL 探活。
function Test-UplmLocalApiListener([int]$Port) {
    foreach ($entry in [Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners()) {
        if ($entry.Port -eq $Port -and $entry.Address.ToString() -in '127.0.0.1','0.0.0.0','::') { return $true }
    }
    return $false
}

function Wait-UplmLocalApi {
    param(
        [string]$Root, [hashtable]$Timings, [scriptblock]$StartApi, [switch]$ObserveOnly,
        [int]$Port = 5080, [int]$TimeoutSeconds = 180, [int]$PollMilliseconds = 500
    )
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $mutex = $null
    $process = $null
    $acquired = $false
    try {
        # 发起方只等健康检查，不能持有系统任务启动所需的互斥量。
        if ($ObserveOnly) {
            $Timings.ApiState = 'Scheduled'
        } else {
            $mutex = [Threading.Mutex]::new($false, "Global\UPLM.LocalApiStartup.$Port")
            try { $acquired = $mutex.WaitOne([TimeSpan]::FromSeconds($TimeoutSeconds)) }
            catch [Threading.AbandonedMutexException] { $acquired = $true }
            if (!$acquired) { throw '等待其他 PLM 启动任务超时，请检查服务状态。' }
            $Timings.ApiState = 'Listening'
            if (!(Test-UplmLocalApiListener $Port)) {
                $existing = $null
                if (Test-UplmRuntimeProcess 'dotnet') {
                    $apiPath = Join-Path $Root '.local\api\Pdm.Api.dll'
                    $existing = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction Stop |
                        Where-Object { $_.CommandLine -and $_.CommandLine.IndexOf($apiPath,[StringComparison]::OrdinalIgnoreCase) -ge 0 }
                }
                $Timings.ApiState = 'Starting'
                if (!$existing -and !(Test-UplmLocalApiListener $Port)) {
                    $Timings.ApiState = 'Stopped'
                    $process = & $StartApi
                    $Timings.ApiPid = $process.Id
                }
            }
        }
        while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
            if ($process -and $process.HasExited) {
                $Timings.ApiExitCode = $process.ExitCode
                throw 'PLM 接口进程提前退出，请检查接口启动和数据库连接日志。'
            }
            if (Test-UplmLocalApiListener $Port) {
                if (!$Timings.ContainsKey('ListeningMs')) { $Timings.ListeningMs = $timer.ElapsedMilliseconds }
                try {
                    $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 6 -ErrorAction Stop
                    if ($health.status -eq 'ok' -and $health.service -eq 'upton-plm-api' -and
                        $health.apiPort -eq $Port -and $health.database -eq 'MySql' -and $health.mysqlPort -eq 3308) { return }
                } catch {
                    $Timings.HealthFailures++
                }
            }
            Start-Sleep -Milliseconds $PollMilliseconds
        }
        throw 'PLM 启动超时，请核对接口进程和数据库健康状态。'
    }
    finally {
        $Timings.ApiMs = $timer.ElapsedMilliseconds
        if ($process) { $process.Dispose() }
        if ($acquired) { $mutex.ReleaseMutex() }
        if ($mutex) { $mutex.Dispose() }
    }
}

# 已安装的本机守护任务在系统会话启动服务，避免交互式发布工具退出时连带终止 API。
function Request-UplmRuntimeTask {
    param([string]$Root, [int]$SessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId)
    if ($SessionId -eq 0 -or (Test-UplmLocalApiListener 5080)) { return $false }
    $task = Get-ScheduledTask -TaskPath '\' -TaskName 'UPLM-LocalRuntime-Autostart' -ErrorAction SilentlyContinue
    if (!$task -or $task.State -eq 'Disabled') { return $false }
    $action = $task.Actions[0]
    $launchers = @('Start-LocalPdmRuntime-C.ps1','Start-LocalPdmRuntime.ps1') | ForEach-Object {
        '-NoProfile -ExecutionPolicy Bypass -File "' + (Join-Path $Root "deploy\$_") + '"'
    }
    if ($task.Actions.Count -ne 1 -or $action.WorkingDirectory -ne $Root -or
        $action.Execute -ne "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -or
        $action.Arguments -notin $launchers -or $task.Principal.UserId -notin 'SYSTEM','S-1-5-18','NT AUTHORITY\SYSTEM') {
        throw '本机自动恢复任务的目录、启动脚本或执行身份不匹配，请核对任务配置。'
    }
    if ($task.State -ne 'Running') { Start-ScheduledTask -InputObject $task -ErrorAction Stop }
    return $true
}

function Start-UplmLocalRuntime {
    param([Parameter(Mandatory)][string]$Root, [Parameter(Mandatory)][scriptblock]$StartApi)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $record = @{ StartedAt=[DateTimeOffset]::Now.ToString('o'); Healthy=$false; HealthFailures=0 }
    try {
        $scheduled = Request-UplmRuntimeTask -Root $Root
        if ($scheduled) { $record.DatabaseState = 'Scheduled' }
        else { Wait-UplmLocalDatabase -Root $Root -Timings $record }
        Wait-UplmLocalApi -Root $Root -Timings $record -StartApi $StartApi -ObserveOnly:$scheduled
        $record.Healthy = $true
    }
    finally {
        $record.TotalMs = $timer.ElapsedMilliseconds
        if (!$record.Healthy -or $record.DatabaseState -ne 'Ready' -or $record.ApiState -ne 'Listening' -or $record.HealthFailures) {
            try {
                $line = ($record | ConvertTo-Json -Compress) + [Environment]::NewLine
                [IO.File]::AppendAllText((Join-Path $Root '.local\logs\runtime-startup.jsonl'),$line)
            } catch { Write-Warning '未能记录本次启动耗时，请检查日志目录。' }
        }
    }
}
