param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [string]$Filter = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$argsList = @('test', (Join-Path $root 'VSModToolkit.slnx'), '-c', $Configuration, '--nologo')
if ($Filter) {
    $argsList += @('--filter', $Filter)
}
Write-Host "[test] Running VSModToolkit tests ($Configuration)..."
& dotnet @argsList
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "[test] Passed."
