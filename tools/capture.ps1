param(
    [Parameter(Mandatory)][ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string]$Exe,
    [Parameter(Mandatory)][string]$Out,
    [string[]]$AppArgs = @()
)
$ErrorActionPreference = 'Stop'

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System;
using System.Drawing;
using System.Runtime.InteropServices;
public class WinCap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int n);
    [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public static Bitmap Grab(IntPtr h) {
        RECT r; if (!GetWindowRect(h, out r)) throw new InvalidOperationException("GetWindowRect failed.");
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        if (w <= 0 || ht <= 0) throw new InvalidOperationException("Window has no capturable area.");
        var bmp = new Bitmap(w, ht);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, ht));
        return bmp;
    }
}
"@

try { [WinCap]::SetProcessDpiAwareness(2) | Out-Null } catch {}

$p = $null
$bmp = $null
try {
    $outDir = Split-Path -Parent ([IO.Path]::GetFullPath($Out))
    if (-not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir | Out-Null
    }
    $p = if ($AppArgs.Count -gt 0) { Start-Process $Exe -ArgumentList $AppArgs -PassThru }
         else { Start-Process $Exe -PassThru }
    for ($i = 0; $i -lt 50 -and -not $p.HasExited -and $p.MainWindowHandle -eq 0; $i++) {
        Start-Sleep -Milliseconds 200
        $p.Refresh()
    }
    if ($p.HasExited) { throw "Application exited before its window appeared (exit $($p.ExitCode))." }
    if ($p.MainWindowHandle -eq 0) { throw "Application window did not appear within 10 seconds." }
    Start-Sleep -Seconds 2
    $h = $p.MainWindowHandle
    [WinCap]::ShowWindow($h, 9) | Out-Null   # SW_RESTORE
    [WinCap]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 800

    $bmp = [WinCap]::Grab($h)
    $width, $height = $bmp.Width, $bmp.Height
    $bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
    if (-not (Test-Path -LiteralPath $Out -PathType Leaf)) { throw "Screenshot was not created." }
    Write-Output "Captured ${width}x${height} -> $Out  (pid $($p.Id))"
}
finally {
    if ($null -ne $bmp) { $bmp.Dispose() }
    if ($null -ne $p -and -not $p.HasExited) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $p.WaitForExit(5000) | Out-Null
    }
}
