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
    $distRoot = [IO.Path]::GetFullPath((Join-Path $root 'dist'))
    $publishDir = [IO.Path]::GetFullPath((Join-Path $distRoot 'publish'))
    $requiredPrefix = $distRoot.TrimEnd([IO.Path]::DirectorySeparatorChar) +
        [IO.Path]::DirectorySeparatorChar
    if (-not $publishDir.StartsWith($requiredPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean publish directory outside '$distRoot'."
    }
    if (Test-Path -LiteralPath $publishDir) {
        Remove-Item -LiteralPath $publishDir -Recurse -Force
    }

    Write-Host "==> Publishing self-contained build..." -ForegroundColor Cyan
    dotnet publish src/RipperStudio.Wpf/RipperStudio.Wpf.csproj `
        -c Release -r win-x64 --self-contained true -o $publishDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

    $versionJson = dotnet msbuild src/RipperStudio.Wpf/RipperStudio.Wpf.csproj `
        -getProperty:Version -getProperty:FileVersion -nologo
    if ($LASTEXITCODE -ne 0) { throw "Could not read application version from MSBuild." }
    $versions = ($versionJson -join [Environment]::NewLine) | ConvertFrom-Json
    $appVersion = $versions.Properties.Version
    $fileVersion = $versions.Properties.FileVersion
    if ([string]::IsNullOrWhiteSpace($appVersion) -or
        [string]::IsNullOrWhiteSpace($fileVersion)) {
        throw "MSBuild returned an empty application version."
    }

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
    & $iscc "/DMyAppVersion=$appVersion" "/DMyAppFileVersion=$fileVersion" `
        "installer\RipperStudio.iss"
    if ($LASTEXITCODE -ne 0) { throw "ISCC compile failed." }

    Write-Host "==> Done: dist\RipperStudioSetup.exe" -ForegroundColor Green
}
finally { Pop-Location }
