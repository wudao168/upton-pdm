[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$SetupPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms,System.Drawing,System.IO.Compression,System.IO.Compression.FileSystem
$root = Split-Path -Parent $PSScriptRoot
$setup = [IO.Path]::GetFullPath($SetupPath)
$version=([xml](Get-Content -LiteralPath (Join-Path $root 'src/Pdm.PreviewAgent.Setup/Pdm.PreviewAgent.Setup.csproj') -Raw)).Project.PropertyGroup.Version
$expected="$version.0"
$stage=Join-Path $root ".artifacts\preview-agent-setup-$version"
$directory = Join-Path $stage ('verify-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory -Force | Out-Null
$assembly = [Reflection.Assembly]::LoadFrom($setup)
$flags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
$script:checks = 0
function Check([bool]$condition, [string]$message) { if(-not $condition){throw "FAIL $message"};$script:checks++;Write-Output "PASS $message" }
function StreamHash($stream) { $hash=[Security.Cryptography.SHA256]::Create();try{[BitConverter]::ToString($hash.ComputeHash($stream)).Replace('-','')}finally{$hash.Dispose()} }
function GuiSubsystem([string]$path) { $stream=[IO.File]::OpenRead($path);$reader=[IO.BinaryReader]::new($stream);try{$stream.Position=0x3c;$offset=$reader.ReadInt32();$stream.Position=$offset+24+68;$reader.ReadUInt16()}finally{$reader.Dispose()} }
Check ($assembly.GetName().Version.ToString() -eq $expected) "complete installer version is $expected"
Check ((GuiSubsystem $setup) -eq 2) 'installer is a Windows GUI executable'
$resources=@($assembly.GetManifestResourceNames())
Check (@($resources|Where-Object{$_ -like 'payload.*'}).Count -eq 7) 'complete installer embeds all seven application payload files'
Check (@($resources|Where-Object{$_ -match 'PdmPreviewAgent\.json|settings\.json|pdm-secrets|\.pdb$'}).Count -eq 0) 'payload excludes development configuration, credentials and PDBs'
$stream=$assembly.GetManifestResourceStream('upgrade.files.json');$reader=[IO.StreamReader]::new($stream);try{$manifest=$reader.ReadToEnd()|ConvertFrom-Json}finally{$reader.Dispose()}
Check ($manifest.Version -eq $expected -and $manifest.Files.Count -eq 7) 'embedded upgrade manifest matches both program versions'
foreach($file in $manifest.Files){
 $name=if($file.Path.StartsWith('preview-worker\')){'payload.worker.'+$file.Path.Substring('preview-worker\'.Length)}else{'payload.agent.'+$file.Path}
 $stream=$assembly.GetManifestResourceStream($name);if(-not $stream){throw "Missing embedded resource $name"};try{$hash=StreamHash $stream}finally{$stream.Dispose()}
 Check ($hash -eq $file.Sha256) ('embedded bytes verified: '+$file.Path)
}
$stream=$assembly.GetManifestResourceStream('upgrade.Update-PreviewAgent.ps1');try{$scriptHash=StreamHash $stream}finally{$stream.Dispose()}
Check ($scriptHash -eq (Get-FileHash -LiteralPath (Join-Path $root 'deploy\Update-PreviewAgent.ps1')).Hash) 'installer carries the tested upgrade and rollback script'
$stream=$assembly.GetManifestResourceStream('upgrade.Update-PreviewAgent.ps1');$reader=[IO.StreamReader]::new($stream);try{$upgradeText=$reader.ReadToEnd()}finally{$reader.Dispose()}
Check ($upgradeText.Contains('RecoverBlockedStartup') -and $upgradeText.Contains('旧版SolidWorks启动卡住')) 'installer includes guarded recovery for the blocked 1.2.2 startup'
$optionsType=$assembly.GetType('Upton.Pdm.PreviewAgent.Setup.SetupOptions',$true)
$options=[Activator]::CreateInstance($optionsType,$true)
Check $options.DedicatedConversionHost 'dedicated conversion host recovery is enabled by default for this installer'
$extract=Join-Path $directory 'extracted'
$options.InstallDirectory=$extract
$runnerType=$assembly.GetType('Upton.Pdm.PreviewAgent.Setup.SetupRunner',$true)
$runner=$runnerType.GetConstructors($flags)[0].Invoke(@($options,$null))
$runnerType.GetMethod('ExtractPayload',$flags).Invoke($runner,[object[]]@([string]$extract))
Check (@(Get-ChildItem -LiteralPath $extract -File -Recurse).Count -eq 7) 'installer extraction produces the complete runtime without external downloads'
Check ((GuiSubsystem (Join-Path $extract 'Upton.Pdm.PreviewAgent.exe')) -eq 2) 'installed agent has no console window'
Check ((Get-Item -LiteralPath (Join-Path $extract 'Upton.Pdm.PreviewAgent.exe')).VersionInfo.FileVersion -eq $expected -and
 (Get-Item -LiteralPath (Join-Path $extract 'preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe')).VersionInfo.FileVersion -eq $expected) 'installed agent and worker are the same release'
$badRoot=$options.InstallDirectory;$options.InstallDirectory=[IO.Path]::GetPathRoot($directory);$blocked=$false
try{$runnerType.GetMethod('ValidateInstallDirectory',$flags).Invoke($runner,@($true,$false))}catch{$blocked=$_.Exception.InnerException.Message -match '独立安装文件夹|公共目录'}
Check $blocked 'disk roots are rejected before install or uninstall operations'
$options.InstallDirectory=$badRoot
$options.Token='installer-test-only'
$runnerType.GetMethod('WriteAgentConfiguration',$flags).Invoke($runner,[object[]]@([string]$extract))
$written=Get-Content -LiteralPath (Join-Path $extract 'PdmPreviewAgent.json') -Raw|ConvertFrom-Json
Check $written.DedicatedConversionHost 'new installations receive the dedicated recovery setting'
$fingerprint=$runnerType.GetMethod('ConnectionConfigurationHash',$flags)
$originalFingerprint=$fingerprint.Invoke($null,[object[]]@([string](Join-Path $extract 'PdmPreviewAgent.json')))
$written.DedicatedConversionHost=$false
[IO.File]::WriteAllText((Join-Path $extract 'PdmPreviewAgent.json'),($written|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
Check ($fingerprint.Invoke($null,[object[]]@([string](Join-Path $extract 'PdmPreviewAgent.json'))) -eq $originalFingerprint) 'enabling recovery does not invalidate preserved connection configuration'
$written.Token='changed-test-token'
[IO.File]::WriteAllText((Join-Path $extract 'PdmPreviewAgent.json'),($written|ConvertTo-Json),[Text.UTF8Encoding]::new($false))
Check ($fingerprint.Invoke($null,[object[]]@([string](Join-Path $extract 'PdmPreviewAgent.json'))) -ne $originalFingerprint) 'a changed access token is still rejected by upgrade verification'
$integrationType=$assembly.GetType('Upton.Pdm.PreviewAgent.Setup.WindowsIntegration',$true)
$key='Software\UPLM\PreviewAgentSetupTest-'+[guid]::NewGuid().ToString('N')
$desktop=Join-Path $directory 'Desktop'
$programs=Join-Path $directory 'Programs'
$constructor=$integrationType.GetConstructors($flags)|Where-Object {$_.GetParameters().Length -eq 5}
$shell=$constructor.Invoke([object[]]@([string]$extract,[string]$desktop,[string]$programs,[Microsoft.Win32.Registry]::CurrentUser,[string]$key))
$wsh=New-Object -ComObject WScript.Shell
try {
 $integrationType.GetMethod('Register',$flags).Invoke($shell,$null)
 $registry=[Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($key)
 $manager=Join-Path $extract 'UplmPreviewAgentSetup.exe'
 $agentExe=Join-Path $extract 'Upton.Pdm.PreviewAgent.exe'
 try{
  Check ($registry.GetValue('UninstallString') -eq ('"'+$manager+'" --uninstall') -and $registry.GetValue('ModifyPath') -eq ('"'+$manager+'" --repair')) 'Windows uninstall and modify commands'
  Check ($registry.GetValue('DisplayVersion') -eq $expected -and $registry.GetValue('InstallLocation') -eq $extract) 'Windows application version and installation location'
 } finally { $registry.Close() }
 $group=Join-Path $programs 'UPLM 转图代理'
 $desktopLink=Join-Path $desktop 'UPLM 转图代理.lnk'
 Check ($wsh.CreateShortcut($desktopLink).TargetPath -eq $agentExe -and $wsh.CreateShortcut($desktopLink).Arguments -eq '--show') 'actual desktop shortcut starts the installed agent'
 Check ($wsh.CreateShortcut((Join-Path $group 'UPLM 转图代理.lnk')).TargetPath -eq $agentExe) 'Start menu launch shortcut'
 foreach($item in @(@('修复','--repair'),@('卸载','--uninstall'))){
    $link=$wsh.CreateShortcut((Join-Path $group ($item[0]+' UPLM 转图代理.lnk')))
    Check ($link.TargetPath -eq $manager -and $link.Arguments -eq $item[1]) ("maintenance command "+$item[1])
    $parsed=$optionsType.GetMethod('Parse',$flags).Invoke($null,[object[]](,[string[]]@($item[1],'--dir',$extract)))
    Check (($parsed.Repair -xor $parsed.Uninstall) -and $parsed.Repair -eq ($item[1] -eq '--repair') -and $parsed.InstallDirectory -eq $extract) 'shortcut opens the requested action only'
 }
 Remove-Item -LiteralPath $desktopLink
 $integrationType.GetMethod('Register',$flags).Invoke($shell,$null)
 Check ((Test-Path $desktopLink) -and @(Get-ChildItem $group).Count -eq 3) 'repair restores missing shortcut without duplication'
 $unrelated=Join-Path $extract '保留资料.txt'
 $nested=Join-Path $extract 'preview-worker\用户记录.txt'
 $config=Join-Path $extract 'PdmPreviewAgent.json'
 $before=(Get-FileHash $config).Hash
 [IO.File]::WriteAllText($unrelated,'test')
 [IO.File]::WriteAllText($nested,'test')
 $runnerType.GetMethod('RemoveProgramFiles',$flags).Invoke($runner,[object[]]@($shell))
 Check (!(Test-Path $manager) -and !($manifest.Files | Where-Object {Test-Path -LiteralPath (Join-Path $extract $_.Path)})) 'uninstall removes only owned application payload and manager'
 Check ((Get-FileHash $config).Hash -eq $before -and (Test-Path $unrelated) -and (Test-Path $nested)) 'uninstall preserves configuration and unrelated files in both directories'
 $runnerType.GetMethod('ExtractPayload',$flags).Invoke($runner,[object[]]@([string]$extract))
 Check (!(Test-Path $group) -and !(Test-Path $desktopLink) -and ![Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($key)) 'uninstall clears shortcuts and registration'
} finally {
 [Microsoft.Win32.Registry]::CurrentUser.DeleteSubKey($key,$false)
 [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($wsh)
}
$preferences=$assembly.GetType('Upton.Pdm.PreviewAgent.Setup.SetupPreferences',$true)
$preferences.GetField('FilePath',$flags).SetValue($null,(Join-Path $directory 'setup-preferences.json'))
[IO.File]::WriteAllText((Join-Path $extract 'PdmPreviewAgent.json'),'{}')
$freshOptions=[Activator]::CreateInstance($optionsType,$true)
$freshOptions.InstallDirectory=Join-Path $directory 'fresh'
$fresh=[Activator]::CreateInstance($assembly.GetType('Upton.Pdm.PreviewAgent.Setup.SetupForm',$true),$flags,$null,@($freshOptions),$null)
try{
 Check ($fresh.GetType().GetField('localButton',$flags).GetValue($fresh).Enabled -and $fresh.GetType().GetField('installButton',$flags).GetValue($fresh).Enabled) 'fresh setup exposes both local installation and registration'
 Check (!$fresh.GetType().GetField('repairButton',$flags).GetValue($fresh).Enabled -and !$fresh.GetType().GetField('uninstallButton',$flags).GetValue($fresh).Enabled) 'fresh setup prevents maintenance of uninstalled directory'
}finally{$fresh.Dispose()}
$form=[Activator]::CreateInstance($assembly.GetType('Upton.Pdm.PreviewAgent.Setup.SetupForm',$true),$flags,$null,@($options),$null)
try{
 $form.StartPosition=[Windows.Forms.FormStartPosition]::Manual;$form.Left=-20000;$form.Top=-20000;$form.Show();[Windows.Forms.Application]::DoEvents()
 $upgrade=$form.GetType().GetField('upgradeButton',$flags).GetValue($form)
 Check ($upgrade.Enabled -and $upgrade.Text.Contains('保留配置')) 'existing installations expose the configuration-preserving upgrade action'
 Check ($form.GetType().GetField('repairButton',$flags).GetValue($form).Enabled) 'repair button available on installed copy'
 Check (!$form.GetType().GetField('passwordBox',$flags) -and !$form.GetType().GetField('userBox',$flags) -and !$form.GetType().GetField('tokenBox',$flags)) 'no login or token fields in the installer'
 Check ($form.GetType().GetField('installButton',$flags).GetValue($form).Text -eq '安装并申请接入') 'installer submits for approval'
 Check ($form.GetType().GetField('dedicatedHost',$flags).GetValue($form).Checked) 'installer clearly exposes dedicated host automatic recovery'
 $bitmap=[Drawing.Bitmap]::new($form.Width,$form.Height);try{$form.DrawToBitmap($bitmap,[Drawing.Rectangle]::new(0,0,$bitmap.Width,$bitmap.Height));$bitmap.Save((Join-Path $directory 'installer.png'))}finally{$bitmap.Dispose()}
 $form.Close();Check $form.IsDisposed 'closing the installer exits instead of leaving a second tray manager'
}finally{$form.Dispose()}
$listener=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0);$listener.Start();$port=$listener.LocalEndpoint.Port;$listener.Stop()
@{Name='安装包隔离验收';Port=$port;Token='fixture-only';RequireApproval=$true;BindAddress='127.0.0.1';ServerUrl="http://127.0.0.1:$port";ShowMainWindow=$true;StartWithWindows=$false;CloseToTray=$true;WorkRoot=(Join-Path $directory 'work')}|ConvertTo-Json|Set-Content -LiteralPath (Join-Path $extract 'PdmPreviewAgent.json') -Encoding UTF8
$exe=Join-Path $extract 'Upton.Pdm.PreviewAgent.exe'
$process=Start-Process -FilePath $exe -ArgumentList @('--tray','--dataroot',('"'+(Join-Path $directory 'agent-data')+'"')) -WindowStyle Hidden -PassThru
try{
 $health=$null;for($attempt=0;$attempt -lt 40;$attempt++){try{$health=Invoke-RestMethod "http://127.0.0.1:$port/health" -TimeoutSec 2;if($health.windowCreated){break}}catch{};Start-Sleep -Milliseconds 250}
 Check ($health.status -eq 'ok' -and $health.agentVersion -eq $expected -and $health.workerVersion -eq $expected) 'actual extracted installer runtime starts and reports both embedded versions'
 Check (!$health.accepting) 'unapproved installation cannot accept conversion jobs'
 Check ($health.windowCreated -and -not $health.windowVisible) 'packaged runtime creates the workbench and supports an explicit tray launch'
}finally{if(-not $process.HasExited){Stop-Process -Id $process.Id;$process.WaitForExit(5000)|Out-Null}}
[pscustomobject]@{Status='passed';Checks=$script:checks;Version=$expected;Setup=$setup;SizeBytes=(Get-Item $setup).Length;Sha256=(Get-FileHash -LiteralPath $setup).Hash;Evidence=$directory;InstalledOnDevelopmentMachine=$false}|
 ConvertTo-Json|Tee-Object -FilePath (Join-Path $stage 'verification.json')
