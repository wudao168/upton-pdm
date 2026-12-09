[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'LocalDotnetSdk.ps1')
$dotnetPath = Resolve-PdmDotnetSdk -ProjectRoot $projectRoot

Push-Location $projectRoot
try {
    pnpm.cmd install --frozen-lockfile
    if ($LASTEXITCODE -ne 0) { throw '前端依赖安装失败。' }
    pnpm.cmd ui:build
    if ($LASTEXITCODE -ne 0) { throw '前端构建失败。' }
    & $dotnetPath restore Pdm.slnx
    if ($LASTEXITCODE -ne 0) { throw '.NET 依赖还原失败。' }
    & $dotnetPath build Pdm.slnx --no-restore --configuration $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw '.NET 构建失败。' }
    & $dotnetPath test Pdm.slnx --no-build --no-restore --configuration $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw '.NET 测试失败。' }

    $desktopPath = Join-Path $projectRoot "src\Pdm.Desktop\bin\$Configuration\net48\Upton.Pdm.Desktop.exe"
    $addinPath = Join-Path $projectRoot "src\Pdm.SolidWorks.Addin\bin\$Configuration\net48\Upton.Pdm.SolidWorks.Addin.dll"
    if (-not (Test-Path -LiteralPath $desktopPath) -or -not (Test-Path -LiteralPath $addinPath)) {
        throw 'Phase 1 build artifacts are incomplete.'
    }

    Get-FileHash -Algorithm SHA256 -LiteralPath $desktopPath, $addinPath |
        Select-Object Path, Hash |
        Format-Table -AutoSize
}
finally {
    Pop-Location
}
