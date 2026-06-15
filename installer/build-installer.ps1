# Builds the RipperStudio Modern installer:
#   1. Publishes a self-contained win-x64 build (no .NET prerequisite) to dist\publish
#   2. Compiles installer\RipperStudio.iss into dist\RipperStudioSetup.exe
#
# Usage:  powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try
{
    Write-Host "==> Publishing self-contained build..." -ForegroundColor Cyan
    dotnet publish src/RipperStudio.Wpf/RipperStudio.Wpf.csproj `
        -c Release -r win-x64 --self-contained true -o dist/publish
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) {
        throw "Inno Setup (ISCC.exe) not found. Install it with:  winget install JRSoftware.InnoSetup"
    }

    Write-Host "==> Compiling installer with $iscc ..." -ForegroundColor Cyan
    & $iscc "installer\RipperStudio.iss"
    if ($LASTEXITCODE -ne 0) { throw "ISCC compile failed." }

    Write-Host "==> Done: dist\RipperStudioSetup.exe" -ForegroundColor Green
}
finally { Pop-Location }
