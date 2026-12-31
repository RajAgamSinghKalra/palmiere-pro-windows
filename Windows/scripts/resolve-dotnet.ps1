function Resolve-PalmierDotnet {
    param([string]$DotnetPath)

    if ($DotnetPath) {
        if (-not (Test-Path -LiteralPath $DotnetPath -PathType Leaf)) {
            throw "The specified .NET executable does not exist: $DotnetPath"
        }
        return (Resolve-Path -LiteralPath $DotnetPath).Path
    }

    $candidates = @(
        $env:PALMIER_DOTNET_PATH
        (Join-Path $env:USERPROFILE '.dotnet-palmier-10\dotnet.exe')
        (Join-Path $PSScriptRoot '..\..\..\..\validation-toolchains\dotnet\dotnet.exe')
    )
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    $installed = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($installed) { return $installed.Source }
    throw 'Install the .NET 10 SDK or specify -DotnetPath with a portable dotnet.exe.'
}
