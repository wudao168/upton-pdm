$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
Set-Location $root
$logs=Join-Path $root '.local/logs'
. (Join-Path $PSScriptRoot 'LocalDatabaseStartup.ps1')
Start-UplmLocalRuntime -Root $root -StartApi {
 $s=Get-Content (Join-Path $root '.local/secrets/pdm-secrets.json') -Raw -Encoding UTF8|ConvertFrom-Json
 $env:ASPNETCORE_ENVIRONMENT='Production'
 $env:PDM_DB_PASSWORD=$s.databasePassword
 $env:PDM_JWT_SIGNING_KEY=$s.jwtSigningKey
 $env:Pdm__Storage__UploadTempRoot=Join-Path $root '.local/uploads'
 $env:Pdm__Storage__ProgramTemplateRoot=Join-Path $root '.local/program-templates'
 $env:Pdm__PreviewWorker__AllowLocalExecution='false'
 $env:PDM_PREVIEW_WORKER_PATH=Join-Path $root '.local/preview-worker/Upton.Pdm.SolidWorks.PreviewWorker.exe'
 $launchOptions = @{
  FilePath = Join-Path $root '.dotnet/dotnet.exe'
  ArgumentList = '"' + $root + '\.local\api\Pdm.Api.dll"'
  WorkingDirectory = Join-Path $root '.local/api'
  RedirectStandardOutput = Join-Path $logs 'autostart-api.stdout.log'
  RedirectStandardError = Join-Path $logs 'autostart-api.stderr.log'
 }
 Start-Process @launchOptions -WindowStyle Hidden -PassThru -ErrorAction Stop
}
