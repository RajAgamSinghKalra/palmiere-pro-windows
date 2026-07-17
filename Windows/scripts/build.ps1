param(
    [switch]$Release
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path $PSScriptRoot -Parent
$dotnetCandidate = Join-Path $env:USERPROFILE '.dotnet-palmier-10\dotnet.exe'
$dotnet = if (Test-Path $dotnetCandidate) { $dotnetCandidate } else { (Get-Command dotnet).Source }
$configuration = if ($Release) { 'Release' } else { 'Debug' }

& $dotnet test (Join-Path $windowsRoot 'PalmierPro.Windows.slnx') -c $configuration
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Push-Location (Join-Path $windowsRoot 'PalmierPro.Premiere')
try {
    npm install
    npm run check
    npm run build
}
finally {
    Pop-Location
}
