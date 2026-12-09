function Resolve-PdmDotnetSdk {
    param([Parameter(Mandatory)][string]$ProjectRoot)

    $version = (Get-Content -LiteralPath (Join-Path $ProjectRoot 'global.json') -Raw | ConvertFrom-Json).sdk.version
    $roots = @(
        (Join-Path $ProjectRoot '.dotnet'),
        (Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'dotnet')
    )
    Push-Location -LiteralPath $ProjectRoot
    try {
        foreach ($root in $roots) {
            $dotnet = Join-Path $root 'dotnet.exe'
            if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { continue }
            $selected = & $dotnet --version 2>$null | Select-Object -Last 1
            if ($LASTEXITCODE -ne 0 -or $selected -notmatch '^\d+\.\d+\.\d+(?:-[\w.-]+)?$') { continue }
            $sdk = Join-Path $root "sdk/$selected/Sdks"
            $required = @('Microsoft.NET.Sdk/Sdk/Sdk.props', 'Microsoft.NET.Sdk/Sdk/Sdk.targets', 'Microsoft.NET.Sdk.Web/Sdk/Sdk.props')
            if (!($required | Where-Object { !(Test-Path -LiteralPath (Join-Path $sdk $_) -PathType Leaf) })) {
                return $dotnet
            }
        }
    }
    finally {
        Pop-Location
    }
    throw "未找到完整的 .NET SDK（项目要求 $version）。请使用已安装的系统 SDK，或修复项目的 .dotnet 目录。"
}
