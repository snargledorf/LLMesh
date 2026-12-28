param(
    [string]$Version = "0.1.0",
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$FrameworkDependent,
    [switch]$SkipAppBuild,
    [switch]$InstallInnoSetup,
    [string]$NuGetSource = ""
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
$issPath = Join-Path $scriptDir "LLMesh.iss"
$sidecarScript = Join-Path $repoRoot "src\tsnet-proxy\build-sidecar.ps1"
$sidecarExe = Join-Path $repoRoot "src\tsnet-proxy\tsnet-proxy.exe"
$appProjectPath = Join-Path $repoRoot "src\LLMesh\LLMesh.csproj"
$publishDir = Join-Path $repoRoot "artifacts\publish\win-x64"
$outputDir = Join-Path $repoRoot "artifacts\installer"

function Find-IsccPath {
    $cmd = Get-Command iscc -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $candidates = @(
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe")
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path $candidate)) {
            return $candidate
        }
    }

    return $null
}

$isccPath = Find-IsccPath
if (-not $isccPath) {
    if ($InstallInnoSetup) {
        if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
            throw "Inno Setup (ISCC.exe) is not installed and winget is unavailable. Install Inno Setup 6 from https://jrsoftware.org/isdl.php."
        }

        Write-Host "Installing Inno Setup 6 via winget..."
        & winget install --id JRSoftware.InnoSetup --exact --source winget --accept-package-agreements --accept-source-agreements
        if ($LASTEXITCODE -ne 0 -and $LASTEXITCODE -ne -1978335189) {
            throw "Failed to install Inno Setup via winget (exit code $LASTEXITCODE)."
        }

        $isccPath = Find-IsccPath
    }

    if (-not $isccPath) {
        throw "Inno Setup compiler (ISCC.exe) was not found. Re-run with -InstallInnoSetup or run: winget install --id JRSoftware.InnoSetup -e"
    }
}

Write-Host "Using Inno Setup compiler: $isccPath"

Push-Location $repoRoot
try {
    if (-not $SkipAppBuild) {
        Write-Host "Building Go tsnet sidecar (tsnet-proxy.exe)..."
        & $sidecarScript
        if ($LASTEXITCODE -ne 0) {
            throw "Sidecar build failed with exit code $LASTEXITCODE."
        }

        if (Test-Path $publishDir) {
            Remove-Item -Path $publishDir -Recurse -Force
        }

        Write-Host "Restoring NuGet packages for LLMesh..."
        $restoreArgs = @("restore", $appProjectPath, "-r", "win-x64")
        if (-not [string]::IsNullOrWhiteSpace($NuGetSource)) {
            $restoreArgs += @("--source", $NuGetSource)
        }
        & dotnet @restoreArgs
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore failed with exit code $LASTEXITCODE."
        }

        $selfContainedFlag = if ($FrameworkDependent) { "false" } else { "true" }
        Write-Host "Publishing LLMesh ($Configuration, win-x64, self-contained=$selfContainedFlag, version=$Version)..."
        & dotnet publish $appProjectPath `
            -c $Configuration `
            -r win-x64 `
            --self-contained $selfContainedFlag `
            --no-restore `
            "-p:Version=$Version" `
            -o $publishDir

        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
    }

    $publishedExe = Join-Path $publishDir "LLMesh.exe"
    $publishedSidecar = Join-Path $publishDir "tsnet-proxy.exe"
    if (-not (Test-Path $publishedExe)) {
        throw "Expected published binary not found: $publishedExe"
    }
    if (-not (Test-Path $publishedSidecar)) {
        if (Test-Path $sidecarExe) {
            Copy-Item -Path $sidecarExe -Destination $publishedSidecar -Force
        }
        else {
            throw "Expected sidecar binary not found: $publishedSidecar"
        }
    }

    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null

    Write-Host "Compiling installer with Inno Setup..."
    & $isccPath `
        "/DAppVersion=$Version" `
        "/DPublishDir=$publishDir" `
        "/DOutputDir=$outputDir" `
        $issPath

    if ($LASTEXITCODE -ne 0) {
        throw "ISCC.exe failed with exit code $LASTEXITCODE."
    }

    $installerExe = Join-Path $outputDir "LLMesh-Setup-$Version-win-x64.exe"
    if (Test-Path $installerExe) {
        $sizeMb = [Math]::Round((Get-Item $installerExe).Length / 1MB, 2)
        Write-Host ""
        Write-Host "=== Installer Created ($sizeMb MB) ===" -ForegroundColor Green
        Write-Host "  $installerExe"
    }
    else {
        Write-Host "Installer compilation completed. Output directory: $outputDir"
    }
}
finally {
    Pop-Location
}
