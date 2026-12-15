$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'ServerDeployment.Common.ps1')
Set-Location $root
$logs=Join-Path $root '.local/logs'
. (Join-Path $PSScriptRoot 'LocalDatabaseStartup.ps1')
Start-UplmLocalRuntime -Root $root -StartApi {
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
 $launchOptions = @{
  FilePath = Join-Path $root '.dotnet/dotnet.exe'
  ArgumentList = '"' + $root + '\.local\api\Pdm.Api.dll"'
  WorkingDirectory = Join-Path $root '.local/api'
  RedirectStandardOutput = Join-Path $logs 'autostart-api.stdout.log'
  RedirectStandardError = Join-Path $logs 'autostart-api.stderr.log'
 }
 Start-Process @launchOptions -WindowStyle Hidden -PassThru -ErrorAction Stop
}
