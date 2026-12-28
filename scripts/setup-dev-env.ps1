param(
    [switch]$SkipDotNet,
    [switch]$SkipGo,
    [switch]$UseDotNetPreview,
    [switch]$IncludeInnoSetup,
    [switch]$Upgrade
)

$ErrorActionPreference = "Stop"

# WinGet exit code when a package is already installed with no applicable upgrade.
$wingetNoUpgradeExitCode = -1978335189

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

function Install-WingetPackage {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Id,
        [Parameter(Mandatory = $true)]
        [string]$DisplayName,
        [switch]$RunUpgrade
    )

    if ($RunUpgrade) {
        Write-Host "Upgrading $DisplayName ($Id) via winget..."
        & winget upgrade --id $Id --exact --source winget --accept-package-agreements --accept-source-agreements
    }
    else {
        Write-Host "Installing $DisplayName ($Id) via winget..."
        & winget install --id $Id --exact --source winget --accept-package-agreements --accept-source-agreements
    }

    if ($LASTEXITCODE -eq $wingetNoUpgradeExitCode) {
        Write-Host "$DisplayName is already up to date."
        return
    }

    if ($LASTEXITCODE -ne 0) {
        throw "Failed to install/upgrade $DisplayName ($Id). winget exited with code $LASTEXITCODE."
    }
}

function Update-SessionPath {
    $machinePath = [Environment]::GetEnvironmentVariable("Path", "Machine")
    $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
    $combined = @($machinePath, $userPath) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    $env:Path = ($combined -join ";")
}

if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
    Write-Error "winget was not found on PATH. Install 'App Installer' from the Microsoft Store and retry."
    exit 1
}

if (-not $SkipDotNet) {
    $dotNetId = if ($UseDotNetPreview) { "Microsoft.DotNet.SDK.Preview" } else { "Microsoft.DotNet.SDK.11" }
    $dotNetLabel = if ($UseDotNetPreview) { ".NET SDK (Preview)" } else { ".NET 11 SDK" }

    if ($Upgrade) {
        Install-WingetPackage -Id $dotNetId -DisplayName $dotNetLabel -RunUpgrade
    }
    elseif (Test-DotNet11Installed) {
        Write-Host ".NET 11 SDK is already installed. Skipping (pass -Upgrade to update)."
    }
    else {
        Install-WingetPackage -Id $dotNetId -DisplayName $dotNetLabel
    }
}
else {
    Write-Host "Skipping .NET SDK installation."
}

if (-not $SkipGo) {
    if ($Upgrade) {
        Install-WingetPackage -Id "GoLang.Go" -DisplayName "Go" -RunUpgrade
    }
    elseif (Test-GoInstalled) {
        Write-Host "Go is already installed. Skipping (pass -Upgrade to update)."
    }
    else {
        Install-WingetPackage -Id "GoLang.Go" -DisplayName "Go"
    }
}
else {
    Write-Host "Skipping Go installation."
}

if ($IncludeInnoSetup) {
    $innoFound = (Get-Command iscc -ErrorAction SilentlyContinue) -or
        (Test-Path "C:\Program Files (x86)\Inno Setup 6\ISCC.exe") -or
        (Test-Path (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"))

    if ($Upgrade) {
        Install-WingetPackage -Id "JRSoftware.InnoSetup" -DisplayName "Inno Setup 6" -RunUpgrade
    }
    elseif ($innoFound) {
        Write-Host "Inno Setup 6 is already installed. Skipping (pass -Upgrade to update)."
    }
    else {
        Install-WingetPackage -Id "JRSoftware.InnoSetup" -DisplayName "Inno Setup 6"
    }
}

Update-SessionPath

Write-Host ""
Write-Host "=== Installed Toolchains ==="

if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    Write-Host "dotnet SDKs:"
    & dotnet --list-sdks
}
else {
    Write-Warning "dotnet is not yet visible on PATH in this session."
}

if (Get-Command go -ErrorAction SilentlyContinue) {
    & go version
}
else {
    Write-Warning "go is not yet visible on PATH in this session."
}

Write-Host ""
Write-Host "Done. If a command is not recognized in another open terminal, restart the terminal to pick up PATH changes."
Write-Host "Next steps:"
Write-Host "  1. .\src\tsnet-proxy\build-sidecar.ps1"
Write-Host "  2. dotnet build src\LLMesh\LLMesh.sln"
Write-Host "  3. dotnet test src\LLMesh\LLMesh.sln"
