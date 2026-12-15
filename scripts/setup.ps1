param(
    [string[]]$GamePaths = @()
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

Write-Host "[setup] Verifying .NET 10 SDK..."
$sdks = dotnet --list-sdks
if (-not ($sdks | Where-Object { $_ -match '^10\.' })) {
    throw ".NET 10 SDK is required. Installed SDKs:`n$($sdks -join "`n")"
}

& (Join-Path $PSScriptRoot 'build.ps1') -Configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& (Join-Path $PSScriptRoot 'publish.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

foreach ($gp in $GamePaths) {
    if (Test-Path $gp) {
        Write-Host "[setup] Registering Vintage Story install: $gp"
        dotnet run --project (Join-Path $root 'src/VSModToolkit.CLI/VSModToolkit.CLI.csproj') -c Release --no-build -- vs_register_install --gamePath $gp
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } else {
        Write-Warning "[setup] Skipping missing path: $gp"
    }
}

Write-Host "[setup] Complete."
