param(
    [switch]$Release,
    [string]$DotnetPath
)

$ErrorActionPreference = 'Stop'
$windowsRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'resolve-dotnet.ps1')
$dotnet = Resolve-PalmierDotnet $DotnetPath
$configuration = if ($Release) { 'Release' } else { 'Debug' }

Push-Location $windowsRoot
try {
    & $dotnet test 'PalmierPro.Windows.slnx' -c $configuration
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally { Pop-Location }

Push-Location (Join-Path $windowsRoot 'PalmierPro.Premiere')
try {
    npm ci
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    npm run check
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    npm test
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally {
    Pop-Location
}
