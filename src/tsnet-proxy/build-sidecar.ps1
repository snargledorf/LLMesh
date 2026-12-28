param(
    [switch]$CopyToApp
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $scriptDir

try {
    if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
        Write-Error "Go toolchain (go) was not found on PATH. Install Go 1.23+ from https://go.dev/dl/ and retry."
        exit 1
    }

    Write-Host "Resolving Go module dependencies..."
    go mod tidy
    if ($LASTEXITCODE -ne 0) {
        throw "go mod tidy failed with exit code $LASTEXITCODE"
    }

    $env:GOOS = "windows"
    $env:GOARCH = "amd64"
    $outputPath = Join-Path $scriptDir "tsnet-proxy.exe"

    Write-Host "Building tsnet-proxy.exe (windows/amd64)..."
    go build -ldflags "-s -w" -o $outputPath .
    if ($LASTEXITCODE -ne 0) {
        throw "go build failed with exit code $LASTEXITCODE"
    }

    $sizeMb = [Math]::Round((Get-Item $outputPath).Length / 1MB, 2)
    Write-Host "Built $outputPath ($sizeMb MB)"

    if ($CopyToApp) {
        $appBinRoots = @(
            (Join-Path $scriptDir "..\LLMesh\bin\Debug\net11.0"),
            (Join-Path $scriptDir "..\LLMesh\bin\Release\net11.0")
        )
        foreach ($dir in $appBinRoots) {
            if (Test-Path $dir) {
                Copy-Item -Path $outputPath -Destination (Join-Path $dir "tsnet-proxy.exe") -Force
                Write-Host "Copied sidecar to $dir"
            }
        }
    }
}
finally {
    Pop-Location
}
