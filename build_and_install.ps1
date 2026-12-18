$ErrorActionPreference = "Stop"

Write-Host "=== BTD6 Co-op P2P - Build & Install ===" -ForegroundColor Cyan

# 1. Check .NET SDK
$sdks = & dotnet --list-sdks 2>$null
if (-not $sdks) {
    Write-Host "[ERROR] No .NET SDK found (only runtime is installed)." -ForegroundColor Red
    Write-Host "Install .NET 6.0 SDK with: winget install Microsoft.DotNet.SDK.6" -ForegroundColor Yellow
    exit 1
}

# 2. Build the mod (automatically copies BTD6CoopP2P.dll into BTD6\Mods)
Write-Host "Building BTD6CoopP2P.dll..." -ForegroundColor Green
dotnet build "$PSScriptRoot\BTD6CoopP2P.csproj" -c Release

if ($LASTEXITCODE -eq 0) {
    Write-Host "`nDone! BTD6CoopP2P.dll was built and copied to your BTD6 Mods folder." -ForegroundColor Green
}
