[CmdletBinding()]
param([string]$InstallRoot = 'C:\Program Files\UPLM Preview Agent', [int]$PreserveProcessId = 0, [switch]$EnableDedicatedRecovery, [switch]$RecoverBlockedStartup, [switch]$Launch, [switch]$Automatic, [ValidatePattern('^[a-fA-F0-9]{64}\z')][string]$PackageHash, [switch]$Repair)

[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
$ErrorActionPreference = 'Stop'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请以管理员身份打开 PowerShell，再执行本升级脚本。'
}
$InstallRoot = [IO.Path]::GetFullPath($InstallRoot).TrimEnd('\')
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'files.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$configPath = Join-Path $InstallRoot 'PdmPreviewAgent.json'
if (-not (Test-Path -LiteralPath $configPath)) { throw '未找到现有转图代理配置，请确认安装目录。' }
$configHash = (Get-FileHash -LiteralPath $configPath).Hash
$config = Get-Content -LiteralPath $configPath -Raw -Encoding UTF8 | ConvertFrom-Json
$port = if ($config.Port) { [int]$config.Port } else { 5199 }
$foreground = [version]$manifest.Version -ge [version]'1.2.0.0'
if ($foreground) {
    $hash = [Security.Cryptography.SHA256]::Create()
    try { $identity = [BitConverter]::ToString($hash.ComputeHash([Text.Encoding]::UTF8.GetBytes(($InstallRoot + '\').ToLowerInvariant()))).Replace('-','').Substring(0,16) }
    finally { $hash.Dispose() }
    $preferences = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) "UPLM\preview-agent\$identity\settings.json"
    if (Test-Path -LiteralPath $preferences) {
        $saved = Get-Content -LiteralPath $preferences -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($saved.Port) { $port = [int]$saved.Port }
    }
}
$healthHost = if ($config.BindAddress -and $config.BindAddress -notin @('0.0.0.0','::','*','+')) { [string]$config.BindAddress } else { '127.0.0.1' }
if ($healthHost.Contains(':') -and -not $healthHost.StartsWith('[')) { $healthHost = "[$healthHost]" }
$healthUrl = "http://${healthHost}:$port/health"
$workerPath = [IO.Path]::GetFullPath((Join-Path $InstallRoot 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe'))
if ($config.WorkerPath -and [IO.Path]::GetFullPath($config.WorkerPath) -ne $workerPath) { throw '转换程序配置位于自定义目录，请确认部署路径后再升级。' }
$copies = foreach ($file in $manifest.Files) {
    $source = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot ('payload\' + $file.Path)))
    $target = [IO.Path]::GetFullPath((Join-Path $InstallRoot $file.Path))
    if (-not $source.StartsWith(([IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'payload')) + '\'), [StringComparison]::OrdinalIgnoreCase) -or
        -not $target.StartsWith($InstallRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw '升级文件路径不合法。' }
    if ((Get-FileHash -LiteralPath $source).Hash -ne $file.Sha256) { throw "升级包文件校验失败：$($file.Path)" }
    [pscustomobject]@{ Source=$source; Target=$target; Relative=$file.Path; Hash=$file.Sha256 }
}
$taskName = 'UPLM Preview Agent'
$task = if ($Repair) { Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue } else { Get-ScheduledTask -TaskName $taskName }
$missingTask = $Repair -and !$task
$preserveDisabled = $Repair -and (($task -and !$task.Settings.Enabled) -or ($missingTask -and ($saved.StartWithWindows -eq $false -or ($null -eq $saved.StartWithWindows -and $config.StartWithWindows -eq $false))))
if (!$missingTask -and -not ($task.Actions.Execute | Where-Object { $_.Trim('"') -eq (Join-Path $InstallRoot 'Upton.Pdm.PreviewAgent.exe') })) { throw '现有计划任务路径与安装目录不一致。' }
# 切换程序由独立计划任务运行，停止原任务时不会中断备份或恢复。
if ($Launch) {
    $name = "$taskName Update"
    $existing = Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
    if ($existing -and $existing.State -eq 'Running') { throw '已有升级正在执行。' }
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $hashArgument = if ($PackageHash) { ' -PackageHash ' + $PackageHash } else { '' }
    $action = New-ScheduledTaskAction -Execute (Join-Path $PSHOME 'powershell.exe') -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -WindowStyle Hidden -File "' + $PSCommandPath + '" -InstallRoot "' + $InstallRoot + '" -Automatic' + $hashArgument)
    $account = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
    Register-ScheduledTask -TaskName $name -Action $action -Principal $account -Force | Out-Null
    Start-ScheduledTask -TaskName $name
    Start-Sleep -Seconds 2
    while ((Get-ScheduledTask -TaskName $name).State -eq 'Running') { Start-Sleep -Seconds 1 }
    if ((Get-ScheduledTaskInfo -TaskName $name).LastTaskResult -ne 0) { throw '更新任务未完成。' }
    return
}
$health = $null
try { $health = Invoke-RestMethod $healthUrl -TimeoutSec 5 }
catch {
    $agentPaths = @((Join-Path $InstallRoot 'Upton.Pdm.PreviewAgent.exe'), $workerPath)
    $active = @(Get-CimInstance Win32_Process | Where-Object {
        ($_.ExecutablePath -and $agentPaths -contains $_.ExecutablePath) -or $_.Name -in @('Upton.Pdm.PreviewAgent.exe','Upton.Pdm.SolidWorks.PreviewWorker.exe')
    })
    if ($active.Count -gt 0 -or [string]$task.State -eq 'Running') {
        throw "转图代理仍在运行，但无法读取状态（$healthUrl）。请先等待当前任务完成，并检查代理窗口和监听地址，再重新升级；尚未替换任何程序文件。"
    }
    Write-Host '旧转图代理已停止，且没有代理或转换进程；将直接更新程序并启动代理。' -ForegroundColor Yellow
}
if ($Automatic -and (!$health -or !$health.updating -or [version]$manifest.Version -le [version]$health.agentVersion)) { throw '自动升级状态不符。' }
if ($null -ne $health) {
    $processing = if ($null -ne $health.processing) { [bool]$health.processing } else { [bool]$health.busy }
    if (!$Automatic -and $health.updating) { throw '自动更新正在进行，请稍后再维护。' }
    if ($processing -or $health.queued -gt 0) {
        $lastProgress = [DateTime]::MinValue
        $blocked = ($RecoverBlockedStartup -and $EnableDedicatedRecovery -and [version]$manifest.Version -ge [version]'1.2.3.0' -and
            $health.agentVersion -eq '1.2.2.0' -and $null -ne $health.solidWorksPid -and [int]$health.solidWorksPid -eq 0 -and
            $health.total -gt 0 -and $health.completed -lt $health.total -and
            [string]$health.conversionStage -match '^(启动或连接SolidWorks|已处理文件：)' -and
            [DateTime]::TryParse([string]$health.progressUpdatedAt, [ref]$lastProgress) -and
            ([DateTime]::Now - $lastProgress).TotalSeconds -ge 60)
        if (-not $blocked) { throw '转图任务仍在执行或排队，请完成后再升级。' }
        Write-Host '检测到旧版SolidWorks启动卡住，自动结束当前预览请求后升级；源图档保持不变，更新后请重试原任务。' -ForegroundColor Yellow
    }
    if ([IO.Path]::GetFullPath($health.workerPath) -ne $workerPath) { throw '当前工作进程位于自定义目录，请确认部署路径后再升级。' }
}
$originalVersion=$health.agentVersion
$originalId=$health.agentId
$taskXml = $null
$managerTask = $null
$managerTaskXml = $null
if ($foreground) {
    if (!$missingTask -and -not $task.Principal.UserId) { throw '无法核对原代理运行账号，未替换任何文件，请检查计划任务配置。' }
    if (!$Repair -and !$task.Settings.Enabled) { throw '原代理任务已停用，请先核对启动设置，未切换程序。' }
    if (!$missingTask) { $taskXml = Export-ScheduledTask -TaskName $taskName }
    $managerTask = Get-ScheduledTask -TaskName "$taskName Manager" -ErrorAction SilentlyContinue
    if ($managerTask -and ($managerTask.Actions.Execute | Where-Object { $_.Trim('"') -eq (Join-Path $InstallRoot 'UplmPreviewAgentSetup.exe') })) {
        $managerTaskXml = Export-ScheduledTask -TaskName "$taskName Manager"
    } else { $managerTask = $null }
}
$backup = Join-Path $InstallRoot ('backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -ItemType Directory -Path $backup -Force | Out-Null
Copy-Item -LiteralPath $configPath -Destination (Join-Path $backup 'PdmPreviewAgent.json')
if ($EnableDedicatedRecovery -and $preferences -and (Test-Path -LiteralPath $preferences)) {
    Copy-Item -LiteralPath $preferences -Destination (Join-Path $backup 'agent-settings.json')
}
if ($taskXml) { $taskXml | Set-Content -LiteralPath (Join-Path $backup 'agent-task.xml') -Encoding Unicode }
if ($managerTaskXml) { $managerTaskXml | Set-Content -LiteralPath (Join-Path $backup 'manager-task.xml') -Encoding Unicode }
foreach ($copy in $copies) {
    if (Test-Path -LiteralPath $copy.Target) {
        $saved = Join-Path $backup $copy.Relative
        New-Item -ItemType Directory -Path (Split-Path $saved) -Force | Out-Null
        Copy-Item -LiteralPath $copy.Target -Destination $saved
    }
}
function Stop-AgentProcesses {
    if (!$missingTask -or $taskMigrationApplied) { Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue }
    $paths = @((Join-Path $InstallRoot 'Upton.Pdm.PreviewAgent.exe'), $workerPath)
    if ($managerTask) {
        Stop-ScheduledTask -TaskName "$taskName Manager"
        $paths += Join-Path $InstallRoot 'UplmPreviewAgentSetup.exe'
    }
    foreach ($process in Get-CimInstance Win32_Process) {
        if ($process.ProcessId -ne $PreserveProcessId -and $process.ExecutablePath -and $paths -contains $process.ExecutablePath) {
            Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
    # 计划任务停止是异步操作。等待原进程、监听端口和文件锁全部释放。
    for ($n=0; $n -lt 50; $n++) {
        $locked = $false
        foreach ($copy in $copies) {
            if (![IO.File]::Exists($copy.Target)) { continue }
            try { [IO.File]::Open($copy.Target,'Open','ReadWrite','None').Dispose() }
            catch [IO.IOException] { $locked=$true; break }
            catch [UnauthorizedAccessException] { $locked=$true; break }
        }
        if (!$locked -and !(Test-AgentListener) -and !(Get-Process -Name 'Upton.Pdm.PreviewAgent','Upton.Pdm.SolidWorks.PreviewWorker' -ErrorAction SilentlyContinue | Where-Object { $paths -contains $_.Path })) { return }
        Start-Sleep -Milliseconds 200
    }
    throw '原进程、监听端口或程序文件仍被占用，未继续覆盖。'
}
function Test-AgentListener {
    [bool]([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() | Where-Object { $_.Port -eq $port -and ($healthHost -eq '127.0.0.1' -or $_.Address.ToString() -eq $healthHost.Trim('[',']')) })
}
function Write-RollbackResult {
    if (!$Automatic -or !$PackageHash) { return }
    $marker=Join-Path $InstallRoot ".preview-updates\$PackageHash.zip.attempted"
    $attempt=[IO.File]::ReadAllLines($marker)
    if ($attempt.Count -ne 3 -or $attempt[0] -ne $manifest.Version -or $attempt[1] -notmatch '^[1-9][0-9]{0,8}$' -or $attempt[2] -ne 'pending') { return }
    $attempt[2]='restored'
    $temp=$marker+'.'+[guid]::NewGuid().ToString('N')
    [IO.File]::WriteAllLines($temp,$attempt)
    [IO.File]::Replace($temp,$marker,(Join-Path $backup 'attempt-before-rollback.txt'))
}
$taskMigrationApplied = $false
$changed = $false
$step = '等待原进程和端口释放'
try {
    Stop-AgentProcesses
    $step = '替换并核对程序文件'
    $changed = $true
    foreach ($copy in $copies) {
        New-Item -ItemType Directory -Path (Split-Path $copy.Target) -Force | Out-Null
        Copy-Item -LiteralPath $copy.Source -Destination $copy.Target -Force
        if ((Get-FileHash -LiteralPath $copy.Target).Hash -ne $copy.Hash) { throw "安装文件校验失败：$($copy.Relative)" }
    }
    if ((Get-FileHash -LiteralPath $configPath).Hash -ne $configHash) { throw '原有连接配置发生变化，已停止升级。' }
    if ($EnableDedicatedRecovery) {
        $config | Add-Member -NotePropertyName DedicatedConversionHost -NotePropertyValue $true -Force
        [IO.File]::WriteAllText($configPath, ($config | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        if ($preferences -and (Test-Path -LiteralPath $preferences)) {
            $savedPreferences = Get-Content -LiteralPath $preferences -Raw -Encoding UTF8 | ConvertFrom-Json
            $savedPreferences | Add-Member -NotePropertyName DedicatedConversionHost -NotePropertyValue $true -Force
            [IO.File]::WriteAllText($preferences, ($savedPreferences | ConvertTo-Json -Depth 10), [Text.UTF8Encoding]::new($false))
        }
    }
    # 自动升级保留现有登录任务，避免重新注册正在退出的任务。
    if ($foreground -and !$Automatic) {
        $step = '恢复登录任务'
        $taskMigrationApplied = $true
        $action = New-ScheduledTaskAction -Execute (Join-Path $InstallRoot 'Upton.Pdm.PreviewAgent.exe') -Argument '--startup' -WorkingDirectory $InstallRoot
        $account = if ($missingTask) { [Security.Principal.WindowsIdentity]::GetCurrent().Name } else { $task.Principal.UserId }
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $account
        $principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Highest
        $settings = if ($missingTask) { New-ScheduledTaskSettingsSet } else { $task.Settings }
        $settings.ExecutionTimeLimit='PT0S'
        $settings.RestartInterval='PT1M'
        $settings.RestartCount=3
        if ($preserveDisabled) { $settings.Enabled = $false }
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
        if ($managerTask) { Disable-ScheduledTask -TaskName "$taskName Manager" | Out-Null }
    }
    if ($Automatic) {
        $step = '转换程序启动自检'
        $probe = Start-Process -FilePath $workerPath -ArgumentList '--probe-startup' -WindowStyle Hidden -PassThru -RedirectStandardError (Join-Path $backup 'startup-probe.log')
        $null = $probe.Handle
        if (!$probe.WaitForExit(180000)) { $probe.Kill(); throw '新版转换程序启动自检超时。' }
        if ($probe.ExitCode -ne 0) { throw '新版转换程序未通过 SolidWorks 启动自检。' }
    }
    if ($preserveDisabled) {
        Write-Host '修复已校验程序文件，保留原有的禁用自动启动设置。请从桌面手动启动。'
        return
    }
    $step = '启动并核对新版代理'
    Start-ScheduledTask -TaskName $taskName
    $verified = $false
    for ($attempt=0; $attempt -lt 20; $attempt++) {
        Start-Sleep -Seconds 1
        try {
            $health = Invoke-RestMethod $healthUrl -TimeoutSec 2
            if ((!$Automatic -or ($originalId -and $health.agentId -eq $originalId)) -and $health.agentVersion -eq $manifest.Version -and $health.workerVersion -eq $manifest.Version -and $health.workerExists -and (!$Automatic -or $health.accepting)) { $verified=$true; break }
        } catch { }
    }
    if (-not $verified) { throw '新版代理未通过健康或版本检查。' }
    [pscustomobject]@{ Result='升级成功'; Version=$manifest.Version; Backup=$backup; ConfigurationPreserved=$true; DedicatedRecoveryEnabled=[bool]$EnableDedicatedRecovery } |
        ConvertTo-Json | Tee-Object -FilePath (Join-Path $backup 'upgrade-result.json')
    Write-Host '升级完成，代理和转换程序版本已核对。' -ForegroundColor Green
} catch {
    $failure = $_
    if ($changed) {
        Stop-AgentProcesses
        foreach ($copy in $copies) {
            $saved = Join-Path $backup $copy.Relative
            if (Test-Path -LiteralPath $saved) {
                Copy-Item -LiteralPath $saved -Destination $copy.Target -Force
                if ((Get-FileHash -LiteralPath $saved).Hash -ne (Get-FileHash -LiteralPath $copy.Target).Hash) { throw '原版本文件恢复校验失败，请用完整安装包修复。' }
            }
        }
    }
    if ($EnableDedicatedRecovery) {
        Copy-Item -LiteralPath (Join-Path $backup 'PdmPreviewAgent.json') -Destination $configPath -Force
        if (Test-Path -LiteralPath (Join-Path $backup 'agent-settings.json')) {
            Copy-Item -LiteralPath (Join-Path $backup 'agent-settings.json') -Destination $preferences -Force
        }
    }
    if ($taskMigrationApplied) {
        if ($missingTask) { Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue }
        else { Register-ScheduledTask -TaskName $taskName -Xml $taskXml -Force | Out-Null }
        if ($managerTaskXml) {
            Register-ScheduledTask -TaskName "$taskName Manager" -Xml $managerTaskXml -Force | Out-Null
            if ([string]$managerTask.State -eq 'Running') { Start-ScheduledTask -TaskName "$taskName Manager" }
        }
    }
    if ($Automatic) {
        $detail = "版本 $($manifest.Version) 在「$step」失败，已保留原版本。请核对备份目录 $backup"
        try {
            [IO.File]::WriteAllText((Join-Path $backup 'upgrade-error.log'),$failure.ToString())
            [void][IO.Directory]::CreateDirectory((Split-Path $preferences))
            $log = Join-Path (Split-Path $preferences) 'updates.log'
            $old = if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Encoding UTF8 -TotalCount 99 }
            [IO.File]::WriteAllLines($log, @((Get-Date -Format 'yyyy-MM-dd HH:mm:ss') + '   ' + $detail) + @($old), [Text.UTF8Encoding]::new($false))
        } catch { Write-Warning '更新记录暂时无法写入。' }
    }
    if (!$missingTask -and !$preserveDisabled) { Start-ScheduledTask -TaskName $taskName }
    if ($Automatic -and $PackageHash -and (Get-FileHash -LiteralPath $configPath).Hash -eq $configHash) {
        for ($n=0; $n -lt 20; $n++) {
            Start-Sleep -Seconds 1
            try { $restored=Invoke-RestMethod $healthUrl -TimeoutSec 2 } catch { continue }
            if ($restored.agentId -and $restored.agentId -eq $originalId -and $restored.agentVersion -eq $originalVersion -and
                $restored.workerVersion -eq $originalVersion -and $restored.accepting -and !$restored.updating) {
                Write-RollbackResult
                break
            }
        }
    }
    throw "升级失败，已恢复备份：$backup。原因：$failure"
}
