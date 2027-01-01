param(
    [string]$Runtime = '',
    [string]$OutputRoot = '',
    [switch]$SingleFile
)

$ErrorActionPreference = 'Stop'
if ($SingleFile -and -not $Runtime) {
    throw "-SingleFile requires -Runtime (e.g., -Runtime win-x64)."
}

$root = Split-Path -Parent $PSScriptRoot
if (-not $OutputRoot) {
    $OutputRoot = Join-Path $root 'publish'
}

$mcpOut = Join-Path $OutputRoot 'mcp'
$cliOut = Join-Path $OutputRoot 'cli'
$pluginOut = Join-Path $OutputRoot 'plugin/vsmodtoolkit'

foreach ($cleanDir in @($mcpOut, $cliOut, $pluginOut)) {
    if (Test-Path $cleanDir) {
        Remove-Item -Recurse -Force $cleanDir
    }
}

$commonArgs = @('-c', 'Release', '--nologo')
if ($Runtime) {
    $commonArgs += @('-r', $Runtime, '--self-contained', 'false')
    if ($SingleFile) {
        $commonArgs += '-p:PublishSingleFile=true'
    }
}

$modeLabel = if ($Runtime) { "$Runtime$(if ($SingleFile) { ', single-file' } else { '' })" } else { 'portable' }
Write-Host "[publish] Publishing VSModToolkit.MCP and VSModToolkit.CLI ($modeLabel)..."

dotnet publish (Join-Path $root 'src/VSModToolkit.MCP/VSModToolkit.MCP.csproj') @commonArgs -o $mcpOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

dotnet publish (Join-Path $root 'src/VSModToolkit.CLI/VSModToolkit.CLI.csproj') @commonArgs -o $cliOut
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $Runtime) {
    # Keep only Vintage Story desktop RIDs (drops ~45 MB of mobile/exotic e_sqlite3 natives).
    $keepRids = @('win-x64', 'linux-x64', 'osx-x64', 'osx-arm64')
    foreach ($outDir in @($mcpOut, $cliOut)) {
        $runtimesDir = Join-Path $outDir 'runtimes'
        if (Test-Path $runtimesDir) {
            Get-ChildItem -Path $runtimesDir -Directory | Where-Object { $_.Name -notin $keepRids } | ForEach-Object {
                Remove-Item -Recurse -Force $_.FullName
            }
        }
    }
}

Write-Host "[publish] Staging standalone plugin bundle at $pluginOut..."
New-Item -ItemType Directory -Force -Path $pluginOut | Out-Null
New-Item -ItemType Directory -Force -Path (Join-Path $pluginOut 'bin') | Out-Null

foreach ($rel in @('plugin.json', 'LICENSE', 'README.md')) {
    $srcFile = Join-Path $root $rel
    if (Test-Path $srcFile) {
        Copy-Item -Force $srcFile (Join-Path $pluginOut $rel)
    }
}

$claudeDir = Join-Path $root '.claude-plugin'
if (Test-Path $claudeDir) {
    Copy-Item -Recurse -Force $claudeDir (Join-Path $pluginOut '.claude-plugin')
}

foreach ($dirName in @('assets', 'skills')) {
    $srcDir = Join-Path $root $dirName
    if (Test-Path $srcDir) {
        Copy-Item -Recurse -Force $srcDir (Join-Path $pluginOut $dirName)
    }
}

Copy-Item -Recurse -Force $mcpOut (Join-Path $pluginOut 'bin/mcp')
Copy-Item -Recurse -Force $cliOut (Join-Path $pluginOut 'bin/cli')

if ($Runtime -and $SingleFile) {
    $mcpExe = if ($Runtime -like 'win-*') { 'VSModToolkit.MCP.exe' } else { 'VSModToolkit.MCP' }
    $pluginServer = @{
        command = "`${PLUGIN_ROOT}/bin/mcp/$mcpExe"
        args    = @()
    }
    $exampleServer = @{
        command = "./bin/mcp/$mcpExe"
        args    = @()
    }
} else {
    $pluginServer = @{
        command = 'dotnet'
        args    = @('${PLUGIN_ROOT}/bin/mcp/VSModToolkit.MCP.dll')
    }
    $exampleServer = @{
        command = 'dotnet'
        args    = @('./bin/mcp/VSModToolkit.MCP.dll')
    }
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$pluginMcpConfig = @{ mcpServers = @{ vsmodtoolkit = $pluginServer } } | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $pluginOut 'mcp_config.json'), $pluginMcpConfig + "`n", $utf8NoBom)

$exampleMcpConfig = @{ mcpServers = @{ vsmodtoolkit = $exampleServer } } | ConvertTo-Json -Depth 5
[System.IO.File]::WriteAllText((Join-Path $pluginOut '.mcp.json.example'), $exampleMcpConfig + "`n", $utf8NoBom)

Write-Host "[publish] Output written to $OutputRoot"
