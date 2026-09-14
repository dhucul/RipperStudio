# Builds the RipperStudio Modern installer:
#   1. Rebuilds the normal Release program and the self-contained win-x64 program.
#   2. Publishes the rebuilt win-x64 program and compiles dist\RipperStudioSetup.exe.
#
# Usage:  powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try
{
    Write-Host "==> Rebuilding the Release program..." -ForegroundColor Cyan
    dotnet build src/RipperStudio.Wpf/RipperStudio.Wpf.csproj -c Release --no-incremental
    if ($LASTEXITCODE -ne 0) { throw "Release program rebuild failed." }

    Write-Host "==> Rebuilding the self-contained win-x64 program..." -ForegroundColor Cyan
    dotnet build src/RipperStudio.Wpf/RipperStudio.Wpf.csproj `
        -c Release -r win-x64 --self-contained true --no-incremental
    if ($LASTEXITCODE -ne 0) { throw "Self-contained program rebuild failed." }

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
        -c Release -r win-x64 --self-contained true --no-build --no-restore -o $publishDir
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

    $compilerOnPath = Get-Command ISCC.exe -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1 -ExpandProperty Source
    $candidates = @(
        $compilerOnPath,
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $iscc = $candidates | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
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
