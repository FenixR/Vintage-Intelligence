param(
    [string[]]$GamePaths = @(),
    [switch]$InstallFfmpeg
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

if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    $shouldInstall = $InstallFfmpeg.IsPresent
    if (-not $shouldInstall -and [Environment]::UserInteractive -and -not $env:CI) {
        $answer = Read-Host "[setup] Optional: install ffmpeg for vs_debug_session video capture (action='record')? [y/N]"
        $shouldInstall = ($answer -match '^(y|yes)$')
    }

    if ($shouldInstall) {
        if ($IsWindows -or $env:OS -eq 'Windows_NT') {
            if (Get-Command winget -ErrorAction SilentlyContinue) {
                Write-Host "[setup] Installing ffmpeg via winget..."
                winget install --id Gyan.FFmpeg -e --source winget --accept-package-agreements --accept-source-agreements
                if ($LASTEXITCODE -ne 0) {
                    Write-Warning "[setup] winget ffmpeg install returned exit code $LASTEXITCODE."
                }
            } else {
                Write-Warning "[setup] winget not found. Install ffmpeg manually and add it to PATH (or set VSMOD_FFMPEG_PATH)."
            }
        } else {
            Write-Host "[setup] Install ffmpeg with your package manager (e.g. 'brew install ffmpeg' or 'sudo apt install ffmpeg')."
        }
    } else {
        Write-Host "[setup] Skipping optional ffmpeg install (video capture requires ffmpeg on PATH or VSMOD_FFMPEG_PATH)."
    }
} else {
    Write-Host "[setup] Found ffmpeg: $((Get-Command ffmpeg).Source)"
}

Write-Host "[setup] Complete."
