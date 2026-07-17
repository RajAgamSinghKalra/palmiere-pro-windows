$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path $PSScriptRoot -Parent
$dotnetCandidate = Join-Path $env:USERPROFILE '.dotnet-palmier-10\dotnet.exe'
$dotnet = if (Test-Path $dotnetCandidate) { $dotnetCandidate } else { (Get-Command dotnet).Source }
$framework = 'net10.0-windows10.0.19041.0'
$service = Join-Path $windowsRoot "PalmierPro.Service\bin\Debug\$framework\PalmierPro.Service.dll"

if (-not (Test-Path $service)) {
    & $dotnet build (Join-Path $windowsRoot 'PalmierPro.Service\PalmierPro.Service.csproj')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

& $dotnet $service --print-pairing-token
