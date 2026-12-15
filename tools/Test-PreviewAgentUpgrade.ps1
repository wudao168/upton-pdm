[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repository 'deploy\Update-PreviewAgent.ps1'
$code = [IO.File]::ReadAllText($source).Replace("`r`n", "`n")
$guard = @'
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw '请以管理员身份打开 PowerShell，再执行本升级脚本。'
}
'@
if (-not $code.Contains($guard)) { throw '未找到正式脚本的管理员检查，未执行隔离测试。' }
# Only the sandbox copy omits elevation; every service/process/network command is mocked below.
$code = $code.Replace($guard, '# 隔离测试不操作真实服务，无需管理员权限。')
$testRoot = Join-Path $repository ('tmp\preview-upgrade-tests-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testRoot -Force | Out-Null
$passed = 0
foreach ($scenario in @('auto-success','auto-rollback','auto-wrong-host','auto-busy','stopped', 'active-unreachable', 'running-task', 'busy', 'custom-bind', 'startup-failure', 'tampered', 'foreground', 'foreground-rollback', 'paused-idle', 'preserve-installer', 'dedicated', 'dedicated-preferences', 'dedicated-rollback', 'blocked-startup', 'active-conversion', 'fresh-startup', 'repair-missing', 'repair-disabled', 'repair-busy', 'repair-updating')) {
    $startupRecovery = $scenario -in @('blocked-startup','active-conversion','fresh-startup')
    $automaticTest=$scenario -like 'auto-*'
    $version = if ($automaticTest) { '1.5.3.0' } elseif ($startupRecovery) { '1.2.3.0' } elseif ($scenario -like 'repair-*' -or $scenario -like 'foreground*' -or $scenario -like 'dedicated*' -or $scenario -in @('paused-idle','preserve-installer')) { '1.2.0.0' } else { '1.1.4.0' }
    $directory = Join-Path $testRoot $scenario
    $package = Join-Path $directory 'package'
    $install = Join-Path $directory 'install'
    New-Item -ItemType Directory -Path (Join-Path $package 'payload\preview-worker'), (Join-Path $install 'preview-worker') -Force | Out-Null
    $scriptFile = Join-Path $package 'Update-PreviewAgent.ps1'
    $isolatedCode = $code.Replace("[Environment]::GetFolderPath('LocalApplicationData')", "'" + $directory.Replace("'", "''") + "'")
    $isolatedCode=$isolatedCode.Replace('function Test-AgentListener {', 'function Test-AgentListener { return $false;')
    [IO.File]::WriteAllText($scriptFile, $isolatedCode, [Text.UTF8Encoding]::new($true))
    $files = foreach ($relative in @('Upton.Pdm.PreviewAgent.exe', 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe')) {
        [IO.File]::WriteAllText((Join-Path $install $relative), 'old-program')
        $payload = Join-Path (Join-Path $package 'payload') $relative
        [IO.File]::WriteAllText($payload, 'new-program')
        [pscustomobject]@{ Path = $relative; Sha256 = (Get-FileHash -LiteralPath $payload).Hash }
    }
    @{ Version = $version; Files = @($files) } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $package 'files.json') -Encoding UTF8
    $bind = if ($scenario -eq 'custom-bind') { '10.7.7.177' } else { '0.0.0.0' }
    $configuration = Join-Path $install 'PdmPreviewAgent.json'
    @{ Port = 5199; BindAddress = $bind; Token = 'preserve-test-configuration' } | ConvertTo-Json | Set-Content -LiteralPath $configuration -Encoding UTF8
    $configurationHash = (Get-FileHash -LiteralPath $configuration).Hash
    $preferencesPath = $null
    if ($scenario -in @('dedicated-preferences','dedicated-rollback')) {
        $hasher = [Security.Cryptography.SHA256]::Create()
        try { $identity = [BitConverter]::ToString($hasher.ComputeHash([Text.Encoding]::UTF8.GetBytes(($install + '\').ToLowerInvariant()))).Replace('-','').Substring(0,16) }
        finally { $hasher.Dispose() }
        $preferencesPath = Join-Path $directory "UPLM\preview-agent\$identity\settings.json"
        New-Item -ItemType Directory -Path (Split-Path $preferencesPath) -Force | Out-Null
        @{ Port=5199; Token='dpapi:preserve-encrypted-token'; Name='保留代理名称'; DedicatedConversionHost=$false } | ConvertTo-Json | Set-Content -LiteralPath $preferencesPath -Encoding UTF8
    }
    if ($scenario -eq 'tampered') { [IO.File]::WriteAllText((Join-Path $package 'payload\Upton.Pdm.PreviewAgent.exe'), 'corrupt') }
    if ($scenario -eq 'repair-missing') {
        Remove-Item -LiteralPath (Join-Path $install $files[1].Path)
    }
    $state = [pscustomobject]@{ Started = $false; Starts = 0; Stops = 0; Migrated = $false; ManagerDisabled = $false; Restored = 0; Calls = [Collections.Generic.List[string]]::new() }
    function Get-ScheduledTask {
        param($TaskName)
        if ($scenario -eq 'repair-missing') { return }
        if ($TaskName -like '* Manager') {
            if ($version -eq '1.2.0.0') { [pscustomobject]@{ State = 'Ready'; Actions = [pscustomobject]@{ Execute = (Join-Path $install 'UplmPreviewAgentSetup.exe') } } }
            return
        }
        [pscustomobject]@{ State = $(if ($scenario -in @('active-unreachable','running-task')) { 'Running' } else { 'Ready' });
            Actions = [pscustomobject]@{ Execute = (Join-Path $install 'Upton.Pdm.PreviewAgent.exe') }; Principal = [pscustomobject]@{ UserId = 'test-user' }; Settings = [pscustomobject]@{Enabled=($scenario -ne 'repair-disabled');ExecutionTimeLimit='';RestartInterval='';RestartCount=0} }
    }
    function New-ScheduledTaskSettingsSet { [pscustomobject]@{Enabled=$true;ExecutionTimeLimit='';RestartInterval='';RestartCount=0} }
    function Unregister-ScheduledTask { param($TaskName,$Confirm,$ErrorAction) $state.Restored++ }
    function Invoke-RestMethod {
        param($Uri, $TimeoutSec)
        $state.Calls.Add([string]$Uri)
        if ($automaticTest) {
            $v=if($state.Started -and $scenario -eq 'auto-success'){$version}else{'1.5.1.0'}
            return [pscustomobject]@{agentId=$(if($state.Started -and $scenario -eq 'auto-wrong-host'){'other'}else{'original'});workerExists=$true;accepting=$state.Started;processing=($scenario -eq 'auto-busy');queued=0;updating=!$state.Started;agentVersion=$v;workerVersion=$v;workerPath=(Join-Path $install 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe')}
        }
        if (-not $state.Started -and $scenario -notin @('busy','repair-busy','repair-updating','custom-bind','paused-idle','preserve-installer','blocked-startup','active-conversion','fresh-startup')) { throw '模拟代理已停止' }
        [pscustomobject]@{ workerExists = $true; busy = ($scenario -in @('busy','paused-idle') -or $startupRecovery -and -not $state.Started); updating=($scenario -eq 'repair-updating'); processing = ($scenario -in @('busy','repair-busy') -or $startupRecovery -and -not $state.Started); queued = 0; workerPath = (Join-Path $install 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe');
            solidWorksPid = $(if ($scenario -eq 'active-conversion') {123} else {0});total=32;completed=0;
            conversionStage = $(if ($scenario -eq 'active-conversion') {'转换文件：drawing.SLDDRW'} else {'启动或连接SolidWorks'});
            progressUpdatedAt = $(if ($scenario -eq 'fresh-startup') {[DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')} else {[DateTime]::Now.AddMinutes(-3).ToString('yyyy-MM-dd HH:mm:ss')});
            agentVersion = $(if ($scenario -in @('startup-failure','foreground-rollback','dedicated-rollback')) { '1.1.3.0' } elseif($startupRecovery -and -not $state.Started){'1.2.2.0'} else { $version }); workerVersion = $version }
    }
    function Get-CimInstance {
        param($ClassName)
        if ($scenario -eq 'active-unreachable') { [pscustomobject]@{ Name = 'Upton.Pdm.PreviewAgent.exe'; ExecutablePath = (Join-Path $install 'Upton.Pdm.PreviewAgent.exe'); ProcessId = 123 } }
        if ($scenario -eq 'preserve-installer') { [pscustomobject]@{ Name = 'UplmPreviewAgentSetup.exe'; ExecutablePath = (Join-Path $install 'UplmPreviewAgentSetup.exe'); ProcessId = 321 } }
    }
    function Stop-ScheduledTask { param($TaskName) $state.Stops++ }
    function Start-ScheduledTask { param($TaskName) $state.Started = $true; $state.Starts++ }
    function Get-Process { param($Name,$ErrorAction) }
    function Start-Process { param($ArgumentList,[switch]$PassThru,$FilePath, $WorkingDirectory, $WindowStyle, $RedirectStandardOutput, $RedirectStandardError) if($automaticTest){
        $result=[pscustomobject]@{Handle=1;ExitCode=$(if($scenario -eq 'auto-success'){0}else{1})}
        $result | Add-Member ScriptMethod WaitForExit {return $true}
        return $result
    };if($WindowStyle -ne 'Normal'){throw '前台代理启动方式不正确'};$state.Started=$true;$state.Starts++ }
    function Stop-Process { param($Id, [switch]$Force, $ErrorAction) throw '不应在隔离测试中停止任何真实进程。' }
    function Start-Sleep { param($Seconds,$Milliseconds)
        if($Milliseconds -and $state.Lock){$state.Lock.Dispose();$state.Lock=$null}
    }
    function Export-ScheduledTask { param($TaskName) '<Task />' }
    function New-ScheduledTaskAction { param($Execute, $Argument, $WorkingDirectory) [pscustomobject]@{ Execute = $Execute; Argument = $Argument } }
    function New-ScheduledTaskTrigger { param([switch]$AtLogOn, $User) [pscustomobject]@{ AtLogOn = $AtLogOn; User = $User } }
    function New-ScheduledTaskPrincipal { param($UserId, $LogonType, $RunLevel) [pscustomobject]@{ UserId = $UserId; LogonType = $LogonType } }
    function Disable-ScheduledTask { param($TaskName) $state.ManagerDisabled = $true }
    function Register-ScheduledTask {
        param($TaskName, $Action, $Trigger, $Principal, $Settings, $Xml, [switch]$Force)
        if ($Xml) { $state.Restored++; if ($TaskName -like '* Manager') { $state.ManagerDisabled = $false }; return }
        if ($Principal.LogonType -ne 'Interactive' -or -not $Trigger.AtLogOn -or $Action.Argument -ne '--startup') { throw '代理任务未切换为前台交互登录启动' }
        if ($scenario -eq 'repair-disabled' -and $Settings.Enabled) {throw '已关闭的登录启动被意外恢复'}
        $state.Migrated = $true
    }
    $failure = $null
    $extra=@{}
    if ($automaticTest) {
        $extra=@{Automatic=$true;PackageHash=('a'*64)}
        $cache=New-Item -ItemType Directory -Path (Join-Path $install '.preview-updates')
        $marker=Join-Path $cache.FullName ($extra.PackageHash+'.zip.attempted')
        [IO.File]::WriteAllLines($marker,[string[]]@($version,'1','pending'))
        if($scenario -eq 'auto-success') {
            $state|Add-Member NoteProperty Lock ([IO.File]::Open((Join-Path $install $files[0].Path),'Open','Read','Read'))
        }
    }
    try { & $scriptFile @extra -InstallRoot $install -PreserveProcessId 321 -Repair:($scenario -like 'repair-*') -EnableDedicatedRecovery:($scenario -like 'dedicated*' -or $startupRecovery) -RecoverBlockedStartup:$startupRecovery | Out-Null } catch { $failure = $_.Exception.Message }
    if ($scenario -eq 'repair-disabled' -and $state.Starts -ne 0) {throw '修复不应更改已禁用的启动设置'}
    if($automaticTest) {
        $expectedState=if($scenario -eq 'auto-rollback'){'restored'}else{'pending'}
        if((Get-Content -LiteralPath $marker)[2] -ne $expectedState){throw "回退核验错误 $scenario $failure"}
        if($scenario -in 'auto-rollback','auto-wrong-host'){
            $history=Get-ChildItem -LiteralPath $directory -Filter 'updates.log' -Recurse
            if(!$history -or !([IO.File]::ReadAllText($history.FullName).Contains('转换程序启动自检'))){throw '未记录回退阶段'}
        }
        if($scenario -eq 'auto-success' -and $state.Lock){throw '未等待文件释放'}
    }
    $success = $scenario -in @('auto-success','repair-missing','repair-disabled','stopped','custom-bind','foreground','paused-idle','preserve-installer','dedicated','dedicated-preferences','blocked-startup')
    if ($success -and $failure) { throw "$scenario 升级不应失败：$failure" }
    if (-not $success -and -not $failure) { throw "$scenario 未阻止预期的失败" }
    if (($scenario -like 'dedicated*' -or $startupRecovery) -and $success) {
        $afterConfiguration=Get-Content -LiteralPath $configuration -Raw -Encoding UTF8|ConvertFrom-Json
        if (!$afterConfiguration.DedicatedConversionHost -or $afterConfiguration.Token -ne 'preserve-test-configuration') { throw '专用转图回收未启用或原令牌被改变' }
    } elseif ((Get-FileHash -LiteralPath $configuration).Hash -ne $configurationHash) { throw "$scenario 改写了配置" }
    if ($preferencesPath) {
        $afterPreferences=Get-Content -LiteralPath $preferencesPath -Raw -Encoding UTF8|ConvertFrom-Json
        if ($afterPreferences.Token -ne 'dpapi:preserve-encrypted-token' -or $afterPreferences.Name -ne '保留代理名称' -or $afterPreferences.DedicatedConversionHost -ne $success) { throw "$scenario 未正确保存或回退原用户设置" }
    }
    foreach ($relative in $files.Path) {
        $expected = if ($success) { 'new-program' } else { 'old-program' }
        if ([IO.File]::ReadAllText((Join-Path $install $relative)) -ne $expected) { throw "$scenario 程序文件状态不正确" }
    }
    if ($success -or $scenario -in @('auto-rollback','auto-wrong-host','startup-failure','foreground-rollback','dedicated-rollback')) {
        $backups = @(Get-ChildItem -LiteralPath $install -Directory -Filter 'backup-*')
        if ($backups.Count -ne 1 -or [IO.File]::ReadAllText((Join-Path $backups[0].FullName $files[0].Path)) -ne 'old-program') { throw "$scenario 未备份原程序" }
    } elseif ($state.Stops -ne 0 -or $state.Starts -ne 0) { throw "$scenario 在校验失败时操作了任务" }
    if ($scenario -eq 'startup-failure' -and ($failure -notmatch '已恢复备份' -or $state.Starts -ne 2)) { throw '启动失败未恢复原程序并重启任务' }
    if ($scenario -eq 'custom-bind' -and @($state.Calls | Where-Object { $_ -ne 'http://10.7.7.177:5199/health' }).Count) { throw '未使用配置的监听地址' }
    if ($scenario -eq 'foreground' -and (-not $state.Migrated -or -not $state.ManagerDisabled)) { throw '未切换前台任务或停用旧管理窗口任务' }
    if ($scenario -eq 'foreground-rollback' -and ($state.Restored -ne 2 -or $state.ManagerDisabled)) { throw '升级失败未恢复原任务配置' }
    Write-Output "PASS $scenario"
    $passed++
}
Write-Output "升级脚本隔离验收：$passed 项通过；测试文件保留于 $testRoot"
