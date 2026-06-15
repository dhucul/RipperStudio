param(
    [string]$Exe,
    [string]$Out,
    [string[]]$AppArgs = @()
)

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
        RECT r; GetWindowRect(h, out r);
        int w = r.Right - r.Left, ht = r.Bottom - r.Top;
        var bmp = new Bitmap(w, ht);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(r.Left, r.Top, 0, 0, new Size(w, ht));
        return bmp;
    }
}
"@

try { [WinCap]::SetProcessDpiAwareness(2) | Out-Null } catch {}

$p = if ($AppArgs.Count -gt 0) { Start-Process $Exe -ArgumentList $AppArgs -PassThru }
     else { Start-Process $Exe -PassThru }
for ($i = 0; $i -lt 50 -and $p.MainWindowHandle -eq 0; $i++) {
    Start-Sleep -Milliseconds 200
    $p.Refresh()
}
Start-Sleep -Seconds 2
$h = $p.MainWindowHandle
[WinCap]::ShowWindow($h, 9) | Out-Null   # SW_RESTORE
[WinCap]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 800

$bmp = [WinCap]::Grab($h)
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output "Captured $($bmp.Width)x$($bmp.Height) -> $Out  (pid $($p.Id))"
Stop-Process -Id $p.Id -Force
