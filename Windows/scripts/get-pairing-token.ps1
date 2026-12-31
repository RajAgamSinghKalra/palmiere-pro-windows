param([string]$DotnetPath)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'resolve-dotnet.ps1')
$dotnet = Resolve-PalmierDotnet $DotnetPath
$framework = 'net10.0-windows10.0.19041.0'
$service = Join-Path $windowsRoot "PalmierPro.Service\bin\Debug\$framework\PalmierPro.Service.dll"

Push-Location $windowsRoot
try {
    if (-not (Test-Path $service)) {
        & $dotnet build 'PalmierPro.Service\PalmierPro.Service.csproj'
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    & $dotnet $service --print-pairing-token
    exit $LASTEXITCODE
}
finally { Pop-Location }
