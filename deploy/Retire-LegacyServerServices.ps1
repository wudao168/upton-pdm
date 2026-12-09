#Requires -Version 5.1
[CmdletBinding()]
param(
    [switch]$Apply,
    [string]$ResumeFrom,
    [string]$BackupRoot = 'C:\ProgramData\UPLM\LegacyRetirement'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'StorageBackup.Common.ps1')
$apiName = 'UptonPdmApi'
$dbName = 'UptonPdmMySQL'
$legacyNames = @($apiName, $dbName)
$utf8 = [Text.UTF8Encoding]::new($false)
$backupFormat = 'upton-plm-legacy-service-retirement-v1'

function Read-Service([string]$Name) {
    Get-CimInstance Win32_Service -Filter "Name='$Name'" -ErrorAction Stop
}

function Assert-NoNewServices {
    if ((Read-Service 'UptonPlmApi') -or (Read-Service 'UptonPlmMySQL')) {
        throw '检测到新版 UPLM 服务，请先核对切换状态。'
    }
}

function Invoke-CheckedNative([string]$File, [string[]]$Arguments, [string]$FailureMessage, [int[]]$AllowedCodes = @(0)) {
    $ErrorActionPreference = 'Continue'
    $output = @(& $File @Arguments 2>&1)
    $code = $LASTEXITCODE
    if ($code -notin $AllowedCodes) {
        if ($backupDirectory) { $output | Out-File -LiteralPath (Join-Path $backupDirectory 'native-error.log') -Append -Encoding UTF8 }
        throw "$FailureMessage（退出码 $code）"
    }
    [pscustomobject]@{ Code = $code; Output = @($output | ForEach-Object { [string]$_ }) }
}

function New-ProtectedBackupDirectory([string]$Parent) {
    if ($Parent -notmatch '^[A-Za-z]:\\' -or [IO.DriveInfo]::new([IO.Path]::GetPathRoot($Parent)).DriveType -ne 'Fixed') {
        throw '请将备份目录设在本机固定磁盘。'
    }
    Assert-PdmOrdinaryBackupPath $Parent
    New-Item -ItemType Directory -Path $Parent -Force | Out-Null
    $path = Join-Path $Parent ('retire-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path $path | Out-Null
    $acl = [Security.AccessControl.DirectorySecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    $acl.SetOwner([Security.Principal.SecurityIdentifier]::new('S-1-5-32-544'))
    foreach ($id in @('S-1-5-32-544','S-1-5-18')) {
        $sid = [Security.Principal.SecurityIdentifier]::new($id)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($sid, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
    }
    Set-Acl -LiteralPath $path -AclObject $acl
    return $path
}

function Assert-ProtectedBackupDirectory([string]$Path) {
    Assert-PdmOrdinaryBackupPath $Path
    $acl = Get-Acl -LiteralPath $Path
    $sidType = [Security.Principal.SecurityIdentifier]
    $trusted = @('S-1-5-32-544', 'S-1-5-18')
    $rules = @($acl.GetAccessRules($true, $true, $sidType))
    if (-not $acl.AreAccessRulesProtected -or $acl.GetOwner($sidType).Value -notin $trusted -or
        ($rules | Where-Object { $_.IdentityReference.Value -notin $trusted })) {
        throw '退役备份目录的权限与脚本创建的管理员专用目录不一致。'
    }
}

function Assert-BackupLocation([string]$Parent, [string]$LegacyRoot) {
    foreach ($root in @($LegacyRoot, 'C:\UPLM\plm')) {
        if (($Parent.TrimEnd('\') + '\').StartsWith(($root.TrimEnd('\') + '\'), [StringComparison]::OrdinalIgnoreCase)) {
            throw '备份目录必须位于旧安装目录和新首装目录之外。'
        }
    }
}

function Get-LegacyPaths($Api, $Database) {
    $parts = Get-PdmBackupCommandParts $Api.PathName
    $appFile = if ($parts.Argument) { $parts.Argument } else { $parts.Executable }
    $appDirectory = Split-Path -Parent $appFile
    if ((Split-Path -Leaf $appDirectory) -ne 'app' -or $appDirectory -notmatch '^[A-Za-z]:\\') {
        throw '旧 API 路径与标准服务器部署不符，请先核实现有安装。'
    }
    $root = [IO.Path]::GetFullPath((Split-Path -Parent $appDirectory)).TrimEnd('\')
    if ($root.Length -le 3) { throw '无法安全确认旧系统的安装根目录。' }
    $apiPaths = Get-PdmBackupRuntimePaths $root $Api -SkipEndpointDiscovery
    $null = Assert-PdmBackupApiCommand $Api.PathName $apiPaths
    $local = Join-Path $root 'local'
    $ini = Join-Path $local 'mysql\my.ini'
    $iniPattern = [regex]::Escape($ini)
    $binaryPattern = [regex]::Escape((Join-Path $root 'runtime')) + '\\mysql-[0-9.]+-winx64\\bin\\mysqld\.exe'
    $pattern = '^(?:"(?<bin>{0})"|(?<bin>{0}))\s+(?:"--defaults-file={1}"|--defaults-file=(?:"{1}"|{1}))\s+"?UptonPdmMySQL"?\s*$' -f $binaryPattern, $iniPattern
    if ($Database.PathName -notmatch $pattern) {
        throw '旧 MySQL 的程序或配置路径与旧 API 安装不一致，已停止。'
    }
    $serverExecutable = $Matches.bin
    $bin = Split-Path -Parent $serverExecutable
    $paths = [pscustomobject]@{
        Root = $root; App = $appDirectory; Local = $local; Ini = $ini
        Data = Join-Path $local 'mysql\data'; Server = $serverExecutable
        Client = Join-Path $bin 'mysql.exe'; Dump = Join-Path $bin 'mysqldump.exe'
    }
    foreach ($file in @($paths.Ini, $paths.Server, $paths.Client, $paths.Dump, (Join-Path $paths.Data 'auto.cnf'))) {
        Assert-PdmOrdinaryBackupPath $file
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "缺少旧环境所需文件：$file" }
    }
    return $paths
}

function Assert-ServiceCanRetire($Service, [string[]]$Names) {
    if ($Service.StartName -notin @('LocalSystem', 'NT AUTHORITY\SYSTEM') -or $Service.State -notin @('Running', 'Stopped')) {
        throw "旧服务 $($Service.Name) 的运行账户或状态需要单独核对。"
    }
    $handle = Get-Service -Name $Service.Name
    try {
        $other = @($handle.DependentServices | Where-Object { $_.Name -notin $Names })
        if ($other.Count) { throw "旧服务 $($Service.Name) 还有其他 Windows 服务依赖，已停止。依赖：$($other.Name -join '、')" }
    } finally { $handle.Dispose() }
}

function Stop-CheckedService($Expected) {
    $current = Read-Service $Expected.Name
    if (-not $current -or $current.PathName -ne $Expected.PathName -or $current.StartName -ne $Expected.StartName) {
        throw "旧服务 $($Expected.Name) 的注册发生变化。"
    }
    Assert-ServiceCanRetire $current $legacyNames
    if ($current.State -eq 'Stopped') { return }
    $null = Invoke-CheckedNative sc.exe @('stop', $Expected.Name) "无法停止旧服务 $($Expected.Name)。" @(0, 1062)
    $handle = Get-Service -Name $Expected.Name
    try {
        $handle.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(60))
    } finally { $handle.Dispose() }
}

function Remove-StoppedLegacyServices($Record) {
    Assert-NoNewServices
    foreach ($expected in $Record.services) {
        $null = Get-StoppedLegacyService $expected
    }
    foreach ($expected in $Record.services) {
        Assert-NoNewServices
        if (Get-StoppedLegacyService $expected) {
            $null = Invoke-CheckedNative sc.exe @('delete', $expected.Name) "未能注销旧服务 $($expected.Name)。" @(0, 1060, 1072)
        }
        $timer = [Diagnostics.Stopwatch]::StartNew()
        do {
            $query = Invoke-CheckedNative sc.exe @('query', $expected.Name) "无法验证旧服务 $($expected.Name)。" @(0, 1060, 1072)
            if ($query.Code -eq 1060) { break }
            Start-Sleep -Milliseconds 400
        } while ($timer.Elapsed.TotalSeconds -lt 8)
        if ($query.Code -ne 1060) { throw "旧服务 $($expected.Name) 尚待 Windows 释放。请关闭打开的服务管理器窗口后，用本次备份目录继续。" }
        Write-Host "已注销 $($expected.Name)。"
    }
}

function Get-StoppedLegacyService($Expected) {
    $current = Read-Service $Expected.Name
    if ($current) {
        if ($current.State -ne 'Stopped' -or $current.PathName -ne $Expected.PathName -or $current.StartName -ne $Expected.StartName) {
            throw "旧服务 $($Expected.Name) 的停止状态或注册已发生变化。"
        }
        Assert-ServiceCanRetire $current $legacyNames
        return $current
    }
}

function Confirm-PreparedBackup($Record) {
    if ($Record.format -ne $backupFormat -or $Record.machine -ne $env:COMPUTERNAME -or
        ($Record.services.Name -join ',') -ne ($legacyNames -join ',') -or
        $Record.database -notmatch '^[A-Za-z0-9_]{1,64}$' -or $Record.legacyRoot -notmatch '^[A-Za-z]:\\' -or
        $Record.sqlBytes -le 0 -or $Record.triggerBytes -le 0) {
        throw '退役回执与本机旧服务不匹配。'
    }
    $requiredFiles = @("$($Record.database).sql", "$($Record.database)-triggers.sql", "$apiName.reg", "$dbName.reg", "$apiName-sddl.txt", "$dbName-sddl.txt")
    foreach ($required in $requiredFiles) {
        if (@($Record.files | Where-Object name -eq $required).Count -ne 1) { throw "退役回执缺少唯一的本批次备份文件：$required" }
    }
    foreach ($entry in $Record.files) {
        $file = Join-Path $backupDirectory $entry.name
        if ($entry.name -notmatch '^[\w.-]+$' -or $entry.name -in @('.', '..')) { throw '备份回执含有越界路径。' }
        Assert-PdmOrdinaryBackupPath $file
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $entry.sha256) { throw "备份校验失败：$file" }
    }
    $dumpFile = Join-Path $backupDirectory "$($Record.database).sql"
    $triggerFile = Join-Path $backupDirectory "$($Record.database)-triggers.sql"
    if ((Get-Item -LiteralPath $dumpFile).Length -ne $Record.sqlBytes -or (Get-Item -LiteralPath $triggerFile).Length -ne $Record.triggerBytes -or
        -not (Test-CompleteSqlDump $dumpFile) -or -not (Test-CompleteSqlDump $triggerFile)) {
        throw '数据库备份长度或完成标记与回执不符。'
    }
}

function Test-CompleteSqlDump([string]$Path) {
    return ((Get-Item -LiteralPath $Path).Length -gt 0 -and [bool](Get-Content -LiteralPath $Path -Tail 8 | Select-String -SimpleMatch '-- Dump completed on'))
}

function Confirm-LegacyDatabaseIdentity([string[]]$Output, [string]$DataPath, [string]$UuidFile, $Target) {
    if ($Output.Count -ne 2 -or $Output[1] -ne $Target.Database) {
        throw '业务库与服务配置不匹配，或者旧实例存在其他用户库。'
    }
    $facts = $Output[0] -split "\t"
    if ($facts.Count -ne 4 -or $facts[0] -notmatch '^[0-9a-f-]{36}$' -or
        $UuidFile -notmatch ('(?m)^server-uuid=' + [regex]::Escape($facts[0]) + '\r?$') -or
        $facts[1].TrimEnd('/') -ne $DataPath.Replace('\','/')) {
        throw '旧 MySQL 实例标识或数据目录与服务配置不匹配。'
    }
    if ($facts[2] -ne '1' -or ($Target.UsedLegacyDefaults -and $facts[3] -ne '1')) {
        throw '未能确认旧 UPLM 数据库的应用账号或迁移记录。'
    }
    return $facts[0]
}

function Write-RetirementResult([string]$Backup) {
    Write-Host "旧服务已注销。备份与回执：$Backup"
    $freshRoot = 'C:\UPLM\plm'
    if ((Test-Path -LiteralPath $freshRoot) -and (Get-ChildItem -LiteralPath $freshRoot -Force | Select-Object -First 1)) {
        Write-Warning "$freshRoot 仍包含文件。旧目录已保留，正式首装前请核对目录内容。"
    }
}

$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) -or -not [Environment]::Is64BitProcess) {
    throw '请使用管理员身份打开 64 位 Windows PowerShell。'
}
if ($ResumeFrom -and -not $Apply) { throw '继续注销时请使用 -Apply 和本机记录的 -ResumeFrom 路径。' }
$backupDirectory = $null
$mutex = [Threading.Mutex]::new($false, 'Global\UPLM-Server-Environment')
$locked = $false
$removalStarted = $false
$stoppedByThisRun = [Collections.Generic.List[string]]::new()
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw '另一项 UPLM 环境操作正在运行。' }
    Assert-NoNewServices

    if ($ResumeFrom) {
        $backupDirectory = (Resolve-Path -LiteralPath $ResumeFrom).ProviderPath
        Assert-ProtectedBackupDirectory $backupDirectory
        $resumeReceipt = Join-Path $backupDirectory 'retirement-backup.json'
        $resumeMarker = Join-Path $backupDirectory 'retirement-ready.sha256'
        Assert-PdmOrdinaryBackupPath $resumeReceipt
        Assert-PdmOrdinaryBackupPath $resumeMarker
        if (-not (Test-Path -LiteralPath $resumeMarker -PathType Leaf) -or
            [IO.File]::ReadAllText($resumeMarker) -ne (Get-FileHash -LiteralPath $resumeReceipt -Algorithm SHA256).Hash) {
            throw '此备份尚未完成停库复核，或回执已变化，不能用它继续注销旧服务。'
        }
        $record = Get-Content -LiteralPath $resumeReceipt -Raw -Encoding UTF8 | ConvertFrom-Json
        Confirm-PreparedBackup $record
        Assert-BackupLocation $backupDirectory $record.legacyRoot
        if (Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object LocalPort -eq 3308) { throw '3308 仍被占用，未继续注销旧服务。' }
        $removalStarted = $true
        Remove-StoppedLegacyServices $record
        Write-RetirementResult $backupDirectory
        return
    }

    $api = Read-Service $apiName
    $db = Read-Service $dbName
    if (-not $api -and -not $db) { Write-Host '本机未发现这两个旧 UPLM 服务。'; return }
    if (-not $api -or -not $db) { throw '仅找到一项旧服务。若上次已备份并开始注销，请使用 -ResumeFrom 继续。' }
    $paths = Get-LegacyPaths $api $db
    foreach ($service in @($api, $db)) { Assert-ServiceCanRetire $service $legacyNames }
    if ($db.State -ne 'Running') { throw '旧 MySQL 当前未运行，无法生成本次 SQL 备份。' }
    $tasks = @(Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskName -in @('UPLM-LocalRuntime-Autostart', 'UPLM-BrowserCadArchive') -and $_.State -ne 'Disabled' })
    if ($tasks.Count) { throw "检测到仍启用的 UPLM 后台任务，请核对其状态后再退役：$($tasks.TaskName -join '、')" }
    $listeners = @(Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object LocalPort -eq 3308)
    if ($listeners.Count -ne 1 -or $listeners[0].LocalAddress -ne '127.0.0.1') { throw '旧 MySQL 必须独占监听本机 127.0.0.1:3308。' }
    if ($listeners[0].OwningProcess -ne $db.ProcessId) {
        $worker = Get-CimInstance Win32_Process -Filter "ProcessId=$($listeners[0].OwningProcess)" -ErrorAction Stop
        if ($worker.ParentProcessId -ne $db.ProcessId -or $worker.ExecutablePath -ne $paths.Server) {
            throw '3308 监听进程不属于本次核对的旧 MySQL 服务。'
        }
    }
    $apiSettings = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$apiName"
    $target = Get-UplmUpgradeDatabaseTarget $paths.App @($apiSettings.Environment) -AllowLegacyDefaults
    if ($target.UsedLegacyDefaults) {
        Write-Host '旧 API 连接配置缺失。备份前将用本机 MySQL 核对旧版默认连接、账号和迁移台账。'
    }
    Write-Host "旧安装目录：$($paths.Root)。业务库：$($target.Database)。"
    if (-not $Apply) { Write-Host '只读核对完成。使用 -Apply 才会备份、停止并注销旧服务。'; return }

    $backupParent = [IO.Path]::GetFullPath($BackupRoot)
    Assert-BackupLocation $backupParent $paths.Root
    $backupDirectory = New-ProtectedBackupDirectory $backupParent
    Assert-ProtectedBackupDirectory $backupDirectory
    Write-Host "本次备份目录：$backupDirectory"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    foreach ($service in @($api, $db)) {
        $export = Join-Path $backupDirectory "$($service.Name).reg"
        $null = Invoke-CheckedNative reg.exe @('export', "HKLM\SYSTEM\CurrentControlSet\Services\$($service.Name)", $export, '/y') "旧服务配置导出失败：$($service.Name)。"
        $sddl = Invoke-CheckedNative sc.exe @('sdshow', $service.Name) "无法备份旧服务访问控制：$($service.Name)。"
        [IO.File]::WriteAllLines((Join-Path $backupDirectory "$($service.Name)-sddl.txt"), [string[]]$sddl.Output, $utf8)
    }
    $configuration = @(
        @(Get-ChildItem -LiteralPath $paths.App -File -Filter 'appsettings*.json').FullName
        $paths.Ini
        Join-Path $paths.App 'wwwroot\client-bootstrap.json'
        Resolve-UplmSecretsFile $paths.Local
        @(Get-ChildItem -LiteralPath (Join-Path $paths.Root 'secrets\data-protection-keys') -Filter '*.xml' -File -ErrorAction SilentlyContinue).FullName
    )
    foreach ($file in $configuration) {
        if ($file -and (Test-Path -LiteralPath $file -PathType Leaf)) {
            Assert-PdmOrdinaryBackupPath $file
            $destination = Join-Path $backupDirectory (Split-Path -Leaf $file)
            [IO.File]::WriteAllBytes($destination, [IO.File]::ReadAllBytes($file))
        }
    }
    $clientSource = Join-Path $paths.Local 'secrets\mysql-root-client.ini'
    $clientSettings = Join-Path $backupDirectory 'mysql-root-client.ini'
    if (Test-Path -LiteralPath $clientSource -PathType Leaf) {
        Assert-PdmOrdinaryBackupPath $clientSource
        [IO.File]::WriteAllBytes($clientSettings, [IO.File]::ReadAllBytes($clientSource))
    } else {
        $secretsFile = Join-Path $backupDirectory 'pdm-secrets.json'
        if (-not (Test-Path -LiteralPath $secretsFile -PathType Leaf)) { throw '找不到受保护的旧 MySQL 管理凭据。' }
        $password = (Get-Content -LiteralPath $secretsFile -Raw -Encoding UTF8 | ConvertFrom-Json).mysqlRootPassword
        if (-not $password -or $password -match '[\r\n]') { throw '旧 MySQL 管理凭据无法安全使用。' }
        $escaped = $password.Replace('\', '\\').Replace('"', '\"')
        [IO.File]::WriteAllLines($clientSettings, @('[client]', 'user=root', ('password="{0}"' -f $escaped)), $utf8)
    }
    $dbOptions = @("--defaults-file=$clientSettings", '--no-login-paths', '--protocol=TCP', '--host=127.0.0.1', '--port=3308', '--user=root')
    $identitySql = @"
SELECT @@server_uuid, REPLACE(@@datadir, CHAR(92), '/'),
       EXISTS(SELECT 1 FROM mysql.user WHERE User = '$($target.Account)'),
       EXISTS(SELECT 1 FROM information_schema.tables
              WHERE table_schema = '$($target.Database)' AND table_name IN ('pdm_schema_migration','plm_schema_migration'));
SELECT schema_name FROM information_schema.schemata
WHERE schema_name NOT IN ('mysql','sys','information_schema','performance_schema');
"@
    $probe = Invoke-CheckedNative $paths.Client ($dbOptions + @('--connect-timeout=5','--batch','--unbuffered','--skip-column-names',"--execute=$identitySql")) '无法核对旧 MySQL 实例和业务库。'
    $uuidFile = [IO.File]::ReadAllText((Join-Path $paths.Data 'auto.cnf'))
    $dbUuid = Confirm-LegacyDatabaseIdentity $probe.Output $paths.Data $uuidFile $target
    if ($api.State -eq 'Running') { $stoppedByThisRun.Add($apiName) }
    Stop-CheckedService $api
    $sessions = Invoke-CheckedNative $paths.Client ($dbOptions + @('--connect-timeout=5','--batch','--unbuffered','--skip-column-names',
        "--execute=SELECT COUNT(*) FROM information_schema.processlist WHERE ID<>CONNECTION_ID() AND USER NOT IN ('system user','event_scheduler');")) '无法核对旧库剩余连接。'
    if ($sessions.Output.Count -ne 1 -or $sessions.Output[0] -ne '0') { throw '旧库仍有其他连接，暂停退役。' }
    $dumpFile = Join-Path $backupDirectory "$($target.Database).sql"
    $triggerFile = Join-Path $backupDirectory "$($target.Database)-triggers.sql"
    $null = Invoke-CheckedNative $paths.Dump ($dbOptions + @('--single-transaction','--routines','--skip-triggers','--events','--hex-blob','--set-gtid-purged=OFF',"--result-file=$dumpFile",$target.Database)) '数据库备份失败。'
    $null = Invoke-CheckedNative $paths.Dump ($dbOptions + @('--no-data','--no-create-info','--triggers','--set-gtid-purged=OFF',"--result-file=$triggerFile",$target.Database)) '数据库触发器备份失败。'
    if (-not (Test-CompleteSqlDump $dumpFile) -or -not (Test-CompleteSqlDump $triggerFile)) {
        throw '数据库备份缺少完成标记。'
    }
    # Keep the main dump streamed on disk. Only the small trigger dump needs normalization.
    $triggerSql = [IO.File]::ReadAllText($triggerFile, [Text.Encoding]::UTF8)
    $restorable = ConvertTo-PdmRestorableSqlDump $triggerSql
    if ($restorable -cne $triggerSql) { [IO.File]::WriteAllText($triggerFile, $restorable, $utf8) }
    $files = @(Get-ChildItem -LiteralPath $backupDirectory -File | ForEach-Object {
        [pscustomobject]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    })
    $record = [ordered]@{
        format = $backupFormat; machine = $env:COMPUTERNAME; legacyRoot = $paths.Root
        database = $target.Database; serverUuid = $dbUuid; sqlBytes = (Get-Item -LiteralPath $dumpFile).Length
        triggerBytes = (Get-Item -LiteralPath $triggerFile).Length; usedLegacyDatabaseDefaults = $target.UsedLegacyDefaults
        services = @(@($api, $db) | Select-Object Name,PathName,StartName,StartMode,State)
        files = $files; backupsSeconds = [Math]::Round($timer.Elapsed.TotalSeconds, 2)
    }
    $receipt = Join-Path $backupDirectory 'retirement-backup.json'
    [IO.File]::WriteAllText("$receipt.pending", ($record | ConvertTo-Json -Depth 6), $utf8)
    [IO.File]::Move("$receipt.pending", $receipt)
    Write-Host "数据库导出和配置备份通过，耗时 $($record.backupsSeconds) 秒。"
    if ((Read-Service $apiName).State -ne 'Stopped') { throw '备份期间旧 API 再次启动，未注销旧服务。' }
    $stoppedByThisRun.Add($dbName)
    Stop-CheckedService $db
    if (Get-NetTCPConnection -State Listen -ErrorAction Stop | Where-Object LocalPort -eq 3308) { throw '3308 仍被占用，未注销旧服务。' }
    $readyMarker = Join-Path $backupDirectory 'retirement-ready.sha256'
    [IO.File]::WriteAllText("$readyMarker.pending", (Get-FileHash -LiteralPath $receipt -Algorithm SHA256).Hash, $utf8)
    [IO.File]::Move("$readyMarker.pending", $readyMarker)
    $removalStarted = $true
    Remove-StoppedLegacyServices ([pscustomobject]$record)
    Write-RetirementResult $backupDirectory
} catch {
    if (-not $removalStarted) {
        foreach ($name in @($dbName, $apiName)) {
            if ($stoppedByThisRun.Contains($name)) {
                try {
                    $original = if ($name -eq $dbName) { $db } else { $api }
                    $current = Read-Service $name
                    if ($current.PathName -ne $original.PathName -or $current.StartName -ne $original.StartName) { throw '服务身份已变化。' }
                    if ($current.State -eq 'Stop Pending') {
                        $handle = Get-Service -Name $name
                        try { $handle.WaitForStatus([System.ServiceProcess.ServiceControllerStatus]::Stopped, [TimeSpan]::FromSeconds(30)) }
                        finally { $handle.Dispose() }
                        $current = Read-Service $name
                    }
                    if ($current.State -eq 'Stopped') { Start-Service -Name $name -ErrorAction Stop }
                    elseif ($current.State -ne 'Running') { throw '服务尚未恢复到运行状态。' }
                } catch { Write-Warning "未能恢复 $name，请核对服务状态。备份目录：$backupDirectory" }
            }
        }
    } elseif ($backupDirectory) {
        Write-Warning "原数据已保留。服务注销若未完成，可添加 -ResumeFrom '$backupDirectory' 继续同一批次。"
    }
    throw
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
