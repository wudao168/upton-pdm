$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'ServerDeployment.Common.ps1')
Set-Location $root
$logs=Join-Path $root '.local/logs'
function PortReady([int]$port) {
 $tcp=[Net.Sockets.TcpClient]::new()
 try { $a=$tcp.BeginConnect('127.0.0.1',$port,$null,$null); if(-not $a.AsyncWaitHandle.WaitOne(1000)){return $false}; $tcp.EndConnect($a); return $true } catch {return $false} finally {$tcp.Dispose()}
}
if(-not (PortReady 3308)) {
 Start-Process (Join-Path $root '.runtime/mysql-8.4.11-winx64/bin/mysqld.exe') -ArgumentList ('--defaults-file="'+$root+'\.local\mysql\recovery-c-my.ini"') -WindowStyle Hidden
 for($i=0;$i -lt 120;$i++){if(PortReady 3308){break};Start-Sleep -Seconds 2}
 if(-not (PortReady 3308)){throw 'Database startup timed out'}
}
if(-not (PortReady 5080)) {
 $existing=Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" | Where-Object {$_.CommandLine -like ('*'+$root+'\.local\api\Pdm.Api.dll*')}
 if(-not $existing) {
 $secretFile=Resolve-UplmSecretsFile (Join-Path $root '.local')
 $s=Get-Content -LiteralPath $secretFile -Raw -Encoding UTF8|ConvertFrom-Json
 $env:ConnectionStrings__Plm=Get-UplmLocalDatabaseConnection $secretFile
 $env:ASPNETCORE_ENVIRONMENT='Production'
 $env:PLM_DB_PASSWORD=$s.databasePassword
 $env:PLM_JWT_SIGNING_KEY=$s.jwtSigningKey
 $env:Plm__Storage__UploadTempRoot=Join-Path $root '.local/uploads'
 $env:Plm__Storage__ProgramTemplateRoot=Join-Path $root '.local/program-templates'
 $env:Plm__PreviewWorker__AllowLocalExecution='false'
 $env:PLM_PREVIEW_WORKER_PATH=Join-Path $root '.local/preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe'
 if ([IO.Path]::GetFileName($secretFile) -eq 'pdm-secrets.json') {
  $env:PDM_DB_PASSWORD=$env:PLM_DB_PASSWORD
  $env:PDM_JWT_SIGNING_KEY=$env:PLM_JWT_SIGNING_KEY
  $env:ConnectionStrings__Pdm=$env:ConnectionStrings__Plm
  $env:Pdm__Storage__UploadTempRoot=$env:Plm__Storage__UploadTempRoot
  $env:Pdm__Storage__ProgramTemplateRoot=$env:Plm__Storage__ProgramTemplateRoot
  $env:Pdm__PreviewWorker__AllowLocalExecution=$env:Plm__PreviewWorker__AllowLocalExecution
  $env:PDM_PREVIEW_WORKER_PATH=$env:PLM_PREVIEW_WORKER_PATH
 }
 Start-Process (Join-Path $root '.dotnet/dotnet.exe') -ArgumentList ('"'+$root+'\.local\api\Pdm.Api.dll"') -WorkingDirectory (Join-Path $root '.local/api') -WindowStyle Hidden -RedirectStandardOutput (Join-Path $logs 'autostart-api.stdout.log') -RedirectStandardError (Join-Path $logs 'autostart-api.stderr.log')
 }
}
for($i=0;$i -lt 90;$i++){try{$h=Invoke-RestMethod http://127.0.0.1:5080/health -TimeoutSec 3;if($h.status -eq 'ok'){exit 0}}catch{};Start-Sleep -Seconds 2}
throw 'API startup timed out'
