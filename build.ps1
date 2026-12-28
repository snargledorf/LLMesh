param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$SkipEnvCheck,
    [switch]$NoInstallDeps,
    [switch]$UseDotNetPreview,
    [switch]$SkipTests,
    [switch]$Publish,
    [switch]$Installer,
    [string]$Version = "0.1.0",
    [string]$NuGetSource = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$setupScript = Join-Path $repoRoot "scripts\setup-dev-env.ps1"
$sidecarScript = Join-Path $repoRoot "src\tsnet-proxy\build-sidecar.ps1"
$sidecarExe = Join-Path $repoRoot "src\tsnet-proxy\tsnet-proxy.exe"
$solutionPath = Join-Path $repoRoot "src\LLMesh\LLMesh.sln"
$appProjectPath = Join-Path $repoRoot "src\LLMesh\LLMesh.csproj"
$publishDir = Join-Path $repoRoot "artifacts\publish\win-x64"

$stopwatch = [System.Diagnostics.Stopwatch]::StartNew()

function Write-Stage {
    param([string]$Message)
    Write-Host ""
    Write-Host "=== $Message ===" -ForegroundColor Cyan
}

function Update-SessionPath {
    $machinePath = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $parts = @()

    foreach ($raw in @($machinePath, $userPath)) {
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $parts += ($raw -split ";" | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
        }
    }

    foreach ($fallbackDir in @("C:\Program Files\dotnet", "C:\Program Files\Go\bin")) {
        if ((Test-Path $fallbackDir) -and -not ($parts -contains $fallbackDir)) {
            $parts += $fallbackDir
        }
    }

    $env:Path = ($parts -join ";")
}

function Test-DotNet11Installed {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        return $false
    }

    $sdks = & dotnet --list-sdks 2>$null
    if ($LASTEXITCODE -ne 0 -or -not $sdks) {
        return $false
    }

    return [bool]($sdks | Where-Object { $_ -match "^11\." })
}

function Test-GoInstalled {
    if (Get-Command go -ErrorAction SilentlyContinue) {
        return $true
    }

    return (Test-Path "C:\Program Files\Go\bin\go.exe")
}

Push-Location $repoRoot
try {
    # 1. Environment Check & Dependency Installation
    if (-not $SkipEnvCheck) {
        Write-Stage "Checking build environment"

        Update-SessionPath
        $hasDotNet11 = Test-DotNet11Installed
        $hasGo = Test-GoInstalled

        $missing = @()
        if (-not $hasDotNet11) {
            $missing += ".NET 11 SDK"
        }
        if (-not $hasGo) {
            $missing += "Go"
        }

        if ($missing.Count -gt 0) {
            $missingList = $missing -join ", "
            if ($NoInstallDeps) {
                throw "Missing required build dependencies: $missingList. Run '.\scripts\setup-dev-env.ps1' to install them."
            }

            if (-not (Test-Path $setupScript)) {
                throw "Missing required build dependencies: $missingList. Setup script not found at '$setupScript'."
            }

            Write-Host "Missing dependencies: $missingList. Installing via scripts\setup-dev-env.ps1..." -ForegroundColor Yellow

            $setupParams = @{}
            if ($hasDotNet11) {
                $setupParams["SkipDotNet"] = $true
            }
            if ($hasGo) {
                $setupParams["SkipGo"] = $true
            }
            if ($UseDotNetPreview -and -not $hasDotNet11) {
                $setupParams["UseDotNetPreview"] = $true
            }

            & $setupScript @setupParams
            if ($LASTEXITCODE -ne 0) {
                throw "Dependency installation failed with exit code $LASTEXITCODE."
            }

            Update-SessionPath

            $stillMissing = @()
            if (-not (Test-DotNet11Installed)) {
                $stillMissing += ".NET 11 SDK"
            }
            if (-not (Test-GoInstalled)) {
                $stillMissing += "Go"
            }
            if ($stillMissing.Count -gt 0) {
                $stillMissingList = $stillMissing -join ", "
                throw "Dependencies are still unavailable after setup: $stillMissingList. Restart your terminal and re-run .\build.ps1."
            }
        }
        else {
            Write-Host "All required build dependencies (.NET 11 SDK, Go) are installed." -ForegroundColor Green
        }
    }
    else {
        Write-Stage "Skipping build environment check"
    }

    # 2. Build Go Sidecar
    Write-Stage "Building Go tsnet sidecar (tsnet-proxy.exe)"
    if (-not (Test-Path $sidecarScript)) {
        throw "Sidecar build script not found at '$sidecarScript'."
    }

    & $sidecarScript
    if ($LASTEXITCODE -ne 0) {
        throw "Sidecar build failed with exit code $LASTEXITCODE."
    }

    if (-not (Test-Path $sidecarExe)) {
        throw "Expected sidecar binary was not found at '$sidecarExe'."
    }

    # 3. Restore & Build .NET 11 Solution
    Write-Stage "Restoring NuGet packages"
    $restoreArgs = @("restore", $solutionPath)
    if (-not [string]::IsNullOrWhiteSpace($NuGetSource)) {
        $restoreArgs += @("--source", $NuGetSource)
    }

    & dotnet @restoreArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed with exit code $LASTEXITCODE."
    }

    Write-Stage "Building .NET 11 solution ($Configuration)"
    & dotnet build $solutionPath -c $Configuration --no-restore
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet build failed with exit code $LASTEXITCODE."
    }

    # 4. Run Tests
    if (-not $SkipTests) {
        Write-Stage "Running tests ($Configuration)"
        & dotnet test $solutionPath -c $Configuration --no-build --verbosity normal
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet test failed with exit code $LASTEXITCODE."
        }
    }
    else {
        Write-Stage "Skipping tests"
    }

    # 5. Optional Publish
    if ($Publish) {
        Write-Stage "Publishing LLMesh ($Configuration, win-x64)"
        if (Test-Path $publishDir) {
            Remove-Item -Path $publishDir -Recurse -Force
        }

        & dotnet publish $appProjectPath -c $Configuration -r win-x64 --self-contained false -o $publishDir
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet publish failed with exit code $LASTEXITCODE."
        }
    }

    # 6. Optional Windows Installer
    if ($Installer) {
        Write-Stage "Building Windows installer (v$Version)"
        $installerScript = Join-Path $repoRoot "installer\build-installer.ps1"
        if (-not (Test-Path $installerScript)) {
            throw "Installer build script not found at '$installerScript'."
        }

        $installerParams = @{
            Version = $Version
            Configuration = $Configuration
        }
        if (-not [string]::IsNullOrWhiteSpace($NuGetSource)) {
            $installerParams["NuGetSource"] = $NuGetSource
        }

        & $installerScript @installerParams
        if ($LASTEXITCODE -ne 0) {
            throw "Installer build failed with exit code $LASTEXITCODE."
        }
    }

    $stopwatch.Stop()
    $elapsed = [Math]::Round($stopwatch.Elapsed.TotalSeconds, 2)
    $appOutDir = Join-Path $repoRoot "src\LLMesh\bin\$Configuration\net11.0"

    Write-Host ""
    Write-Host "=== Build Succeeded ($elapsed s) ===" -ForegroundColor Green
    Write-Host "  Sidecar : $sidecarExe"
    Write-Host "  App Dir : $appOutDir"
    Write-Host "  Binary  : $(Join-Path $appOutDir 'LLMesh.exe')"
    if ($Publish) {
        Write-Host "  Publish : $publishDir"
    }
}
finally {
    Pop-Location
}
