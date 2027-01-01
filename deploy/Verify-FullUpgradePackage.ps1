[CmdletBinding()]
param([string]$PackageRoot = '')

$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($PackageRoot)) {
    $PackageRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
}
$packageRootFull = [IO.Path]::GetFullPath($PackageRoot).TrimEnd('\')
$manifestPath = Join-Path $packageRootFull 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
    throw "升级包缺少清单：$manifestPath"
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.format -notin @('upton-plm-full-upgrade-v1', 'upton-pdm-full-upgrade-v1')) {
    throw "不支持的升级包格式：$($manifest.format)"
}
if ([string]::IsNullOrWhiteSpace([string]$manifest.version)) {
    throw '升级包版本为空。'
}
$serverOnly = $manifest.scope -eq 'web-api-database-preview-worker'
if (-not $serverOnly -and $manifest.scope -ne 'web-api-database-client-solidworks-addin-preview-worker') {
    throw "不支持的升级范围：$($manifest.scope)"
}
if (-not $serverOnly -and ([string]::IsNullOrWhiteSpace([string]$manifest.desktopVersion) -or
    [string]::IsNullOrWhiteSpace([string]$manifest.solidWorksAddinVersion))) {
    throw '升级包缺少独立的桌面客户端或 SolidWorks 插件版本。'
}

foreach ($entry in @($manifest.files)) {
    $relativePath = ([string]$entry.path).Replace('/', '\')
    $filePath = [IO.Path]::GetFullPath((Join-Path $packageRootFull $relativePath))
    if (-not $filePath.StartsWith($packageRootFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "升级包文件路径越界：$relativePath"
    }
    if (-not (Test-Path -LiteralPath $filePath -PathType Leaf)) {
        throw "升级包文件缺失：$relativePath"
    }
    $file = Get-Item -LiteralPath $filePath
    if ($file.Length -ne [long]$entry.length) {
        throw "升级包文件长度不一致：$relativePath"
    }
    $actualHash = (Get-FileHash -LiteralPath $filePath -Algorithm SHA256).Hash
    if (-not [string]::Equals($actualHash, [string]$entry.sha256, [StringComparison]::OrdinalIgnoreCase)) {
        throw "升级包文件哈希不一致：$relativePath"
    }
}

$required = @(
    'Server\app\Pdm.Api.exe',
    'Server\app\Pdm.Api.dll',
    'Server\app\hostfxr.dll',
    'Server\app\hostpolicy.dll',
    'Server\app\coreclr.dll',
    'Server\app\Pdm.Infrastructure.dll',
    'Server\app\wwwroot\index.html',
    'Server\app\preview-worker\Upton.Pdm.SolidWorks.PreviewWorker.exe',
    'Server\app\preview-worker\pdfium.dll',
    'Server\app\preview-worker\SolidWorks.Interop.sldworks.dll',
    'Server\app\preview-worker\SolidWorks.Interop.swconst.dll',
    'Server\app\preview-worker\SolidWorks.Interop.swpublished.dll',
    'Server\Install-FullUpgradeOnServer.ps1'
)
if (-not $serverOnly) {
    $required += 'Server\app\wwwroot\client-bootstrap.json'
    $required += "Client\UPLM-Client-Setup-$($manifest.version).exe"
}
if ($manifest.format -eq 'upton-plm-full-upgrade-v1') { $required += 'Server\ServerDeployment.Common.ps1' }
if ($manifest.PSObject.Properties['createP702245A1'] -and $manifest.createP702245A1 -isnot [bool]) {
    throw '升级清单中的 P702245 自动补建开关无效。'
}
if ($manifest.createP702245A1 -eq $true) {
    $backfillPath = 'Server\Check-P702245ElectricalBackfill.ps1'
    $inventory = @($manifest.files | Where-Object { ([string]$_.path).Replace('/', '\') -eq $backfillPath })
    if ($inventory.Count -ne 1) { throw '升级清单没有唯一列出 P702245 补建脚本及其校验值。' }
    $required += $backfillPath
}
foreach ($relativePath in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRootFull $relativePath) -PathType Leaf)) {
        throw "完整升级包缺少必要文件：$relativePath"
    }
}

if (-not $serverOnly) {
    $bootstrap = Get-Content -LiteralPath (Join-Path $packageRootFull 'Server\app\wwwroot\client-bootstrap.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($bootstrap.ConfigurationVersion -ne $manifest.version) {
        throw "客户端自动升级版本不匹配：$($bootstrap.ConfigurationVersion)"
    }
    if ($bootstrap.Desktop.Version -ne $manifest.desktopVersion) {
        throw "桌面客户端版本不匹配：$($bootstrap.Desktop.Version)"
    }
    if ($bootstrap.SolidWorksAddin.Version -ne $manifest.solidWorksAddinVersion) {
        throw "SolidWorks 插件版本不匹配：$($bootstrap.SolidWorksAddin.Version)"
    }
}
else {
    foreach ($clientPath in @('Client', 'Server\app\wwwroot\client-bootstrap.json', 'Server\app\wwwroot\updates')) {
        if (Test-Path -LiteralPath (Join-Path $packageRootFull $clientPath)) {
            throw "仅服务器升级包意外包含客户端文件：$clientPath"
        }
    }
}
if (@($manifest.databaseMigrations).Count -eq 0) {
    throw '完整升级包没有数据库迁移清单。'
}
foreach ($migration in @($manifest.databaseMigrations)) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRootFull "Server\database-migrations\$migration.sql") -PathType Leaf)) {
        throw "数据库迁移脚本缺失：$migration"
    }
}

Write-Host "完整升级包校验通过：$($manifest.version)" -ForegroundColor Green
