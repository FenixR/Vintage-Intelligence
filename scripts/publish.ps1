param(
    [string]$Runtime = 'win-x64',
    [string]$OutputRoot = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $root 'publish'
}

Write-Host "[publish] Publishing VSModToolkit.MCP and VSModToolkit.CLI ($Runtime)..."
dotnet publish (Join-Path $root 'src/VSModToolkit.MCP/VSModToolkit.MCP.csproj') -c Release -r $Runtime --self-contained false -p:PublishSingleFile=true -o (Join-Path $OutputRoot 'mcp') --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet publish (Join-Path $root 'src/VSModToolkit.CLI/VSModToolkit.CLI.csproj') -c Release -r $Runtime --self-contained false -p:PublishSingleFile=true -o (Join-Path $OutputRoot 'cli') --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "[publish] Output written to $OutputRoot"
