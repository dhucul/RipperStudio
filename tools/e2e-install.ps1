# End-to-end installer check. RUN ELEVATED (the setup + app require admin).
# Does: silent install -> launch + screenshot -> kill -> silent uninstall, and
# writes results + a screenshot to dist\ for the caller to read back.
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$distDir = [IO.Path]::GetFullPath((Join-Path $root 'dist'))
$setup = Join-Path $distDir 'RipperStudioSetup.exe'
$result = Join-Path $distDir 'e2e-result.txt'
$shot = Join-Path $distDir 'e2e-shot.png'
$installDir = [IO.Path]::GetFullPath((Join-Path ${env:ProgramFiles} 'RipperStudio Modern'))
$exe = Join-Path $installDir 'RipperStudio.exe'
$unins = Join-Path $installDir 'unins000.exe'

$expectedInstallDir = [IO.Path]::GetFullPath(
    ([IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'RipperStudio Modern')))
if (-not $installDir.Equals($expectedInstallDir, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Refusing to modify unexpected installation path '$installDir'."
}
if (-not (Test-Path -LiteralPath $distDir)) {
    New-Item -ItemType Directory -Path $distDir | Out-Null
}

$log = [System.Collections.Generic.List[string]]::new()
function Write-ResultLine([string]$message) { $log.Add($message) }
function Get-InstalledFileCount {
    if (-not (Test-Path -LiteralPath $installDir)) { return 0 }
    return @(Get-ChildItem -LiteralPath $installDir -Recurse -File -ErrorAction Stop).Count
}

$admin = ([Security.Principal.WindowsPrincipal]::new(
    [Security.Principal.WindowsIdentity]::GetCurrent())).IsInRole(
        [Security.Principal.WindowsBuiltinRole]::Administrator)
Write-ResultLine "elevated: $admin"
Write-ResultLine "install target: $installDir"

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System; using System.Drawing; using System.Runtime.InteropServices;
public class Cap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L,T,R,B; }
    public static Bitmap Grab(IntPtr h) {
        RECT r; if (!GetWindowRect(h, out r)) throw new InvalidOperationException("GetWindowRect failed.");
        int w=r.R-r.L, ht=r.B-r.T;
        if (w<=0 || ht<=0) throw new InvalidOperationException("Window has no capturable area.");
        var b=new Bitmap(w,ht);
        using(var g=Graphics.FromImage(b)) g.CopyFromScreen(r.L,r.T,0,0,new Size(w,ht));
        return b;
    }
}
"@

$appProcess = $null
$bitmap = $null
$failure = $null
$installAttempted = $false
try {
    if (-not $admin) { throw "This verification script must run elevated." }
    if (-not (Test-Path -LiteralPath $setup -PathType Leaf)) {
        throw "Installer not found: $setup"
    }
    if (Test-Path -LiteralPath $installDir) {
        throw "Install target already exists; refusing to overwrite an existing installation."
    }

    Write-ResultLine "== install =="
    $installAttempted = $true
    $installLog = Join-Path $distDir 'e2e-install.log'
    $setupProcess = Start-Process $setup -ArgumentList '/VERYSILENT','/SUPPRESSMSGBOXES',
        '/NORESTART',"/LOG=$installLog" -Wait -PassThru
    Write-ResultLine "  setup exit code: $($setupProcess.ExitCode)"
    if ($setupProcess.ExitCode -ne 0) {
        throw "Installer exited with code $($setupProcess.ExitCode)."
    }
    if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) {
        throw "Installed executable was not created."
    }
    Write-ResultLine "  installed exe exists: True"

    Write-ResultLine "== launch =="
    $appProcess = Start-Process $exe -PassThru
    for ($i=0; $i -lt 60 -and -not $appProcess.HasExited -and
        $appProcess.MainWindowHandle -eq 0; $i++) {
        Start-Sleep -Milliseconds 200
        $appProcess.Refresh()
    }
    if ($appProcess.HasExited) {
        throw "Installed application exited before its window appeared (exit $($appProcess.ExitCode))."
    }
    if ($appProcess.MainWindowHandle -eq 0) {
        throw "Installed application window did not appear within 12 seconds."
    }
    Start-Sleep -Seconds 2
    Write-ResultLine "  app running: True; window handle != 0: True"
    Write-ResultLine "  window title: $($appProcess.MainWindowTitle)"
    [Cap]::SetForegroundWindow($appProcess.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 500
    $bitmap = [Cap]::Grab($appProcess.MainWindowHandle)
    $bitmap.Save($shot, [System.Drawing.Imaging.ImageFormat]::Png)
    if (-not (Test-Path -LiteralPath $shot -PathType Leaf)) {
        throw "Installer test screenshot was not created."
    }
    Write-ResultLine "  screenshot: $shot"
}
catch {
    $failure = $_
    Write-ResultLine "EXCEPTION: $($_.Exception.Message)"
}
finally {
    if ($null -ne $bitmap) { $bitmap.Dispose() }
    if ($null -ne $appProcess -and -not $appProcess.HasExited) {
        Stop-Process -Id $appProcess.Id -Force -ErrorAction SilentlyContinue
        $appProcess.WaitForExit(5000) | Out-Null
        Write-ResultLine "  app stopped"
    }

    Write-ResultLine "== uninstall =="
    try {
        if (-not $installAttempted) {
            Write-ResultLine "  skipped: installer was not started"
        }
        elseif (Test-Path -LiteralPath $unins -PathType Leaf) {
            $uninstallProcess = Start-Process $unins -ArgumentList '/VERYSILENT',
                '/SUPPRESSMSGBOXES','/NORESTART' -Wait -PassThru
            Write-ResultLine "  uninstall exit code: $($uninstallProcess.ExitCode)"
            if ($uninstallProcess.ExitCode -ne 0) {
                throw "Uninstaller exited with code $($uninstallProcess.ExitCode)."
            }
            for ($i=0; $i -lt 60; $i++) {
                if ((Get-InstalledFileCount) -eq 0) { break }
                Start-Sleep -Milliseconds 500
            }
        }
        if ($installAttempted) {
            $remaining = Get-InstalledFileCount
            if ((Test-Path -LiteralPath $installDir) -and $remaining -eq 0) {
                Remove-Item -LiteralPath $installDir -Recurse -Force
            }
            Write-ResultLine "  files removed: $($remaining -eq 0)"
            Write-ResultLine "  install dir removed: $(-not (Test-Path -LiteralPath $installDir))"
            if ($remaining -ne 0) { throw "$remaining installed file(s) remain after uninstall." }
        }
    }
    catch {
        Write-ResultLine "UNINSTALL EXCEPTION: $($_.Exception.Message)"
        if ($null -eq $failure) { $failure = $_ }
    }
    $log | Set-Content -LiteralPath $result -Encoding UTF8
}

if ($null -ne $failure) { throw $failure }
