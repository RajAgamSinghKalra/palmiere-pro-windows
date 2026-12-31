param(
    [switch]$Release,
    [string]$DotnetPath
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'resolve-dotnet.ps1')
$dotnet = Resolve-PalmierDotnet $DotnetPath
$configuration = if ($Release) { 'Release' } else { 'Debug' }
$framework = 'net10.0-windows10.0.19041.0'
$service = Join-Path $windowsRoot "PalmierPro.Service\bin\$configuration\$framework\PalmierPro.Service.dll"

Push-Location $windowsRoot
try {
    if (-not (Test-Path $service)) {
        & $dotnet build 'PalmierPro.Service\PalmierPro.Service.csproj' -c $configuration
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    & $dotnet $service
    exit $LASTEXITCODE
}
finally { Pop-Location }
