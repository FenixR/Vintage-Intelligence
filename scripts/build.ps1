param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Write-Host "[build] Building VSModToolkit ($Configuration)..."
dotnet build (Join-Path $root 'VSModToolkit.slnx') -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "[build] Succeeded."
