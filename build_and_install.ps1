$ErrorActionPreference = "Stop"

Write-Host "=== BTD6 Co-op P2P - Bygg & Installer ===" -ForegroundColor Cyan

# 1. Sjekk .NET SDK
$sdks = & dotnet --list-sdks 2>$null
if (-not $sdks) {
    Write-Host "[FEIL] Fant ingen .NET SDK (kun runtime er installert)." -ForegroundColor Red
    Write-Host "Installer .NET 6.0 SDK med: winget install Microsoft.DotNet.SDK.6" -ForegroundColor Yellow
    exit 1
}

# 2. Bygg modden (kopierer automatisk BTD6CoopP2P.dll inn i BTD6\Mods)
Write-Host "Bygger BTD6CoopP2P.dll..." -ForegroundColor Green
dotnet build "$PSScriptRoot\BTD6CoopP2P.csproj" -c Release

if ($LASTEXITCODE -eq 0) {
    Write-Host "`nFerdig! BTD6CoopP2P.dll er bygget og kopiert til BTD6 Mods-mappen din." -ForegroundColor Green
}
