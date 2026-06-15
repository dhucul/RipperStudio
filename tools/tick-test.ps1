param([string]$Exe, [string]$Dll, [string]$Start, [string]$Out)

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System; using System.Drawing; using System.Runtime.InteropServices; using System.Threading;
public class Cap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
    [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    public static Bitmap Grab(IntPtr h){ RECT r; GetWindowRect(h, out r); int w=r.R-r.L, ht=r.B-r.T;
        var b=new Bitmap(w,ht); using(var g=Graphics.FromImage(b)) g.CopyFromScreen(r.L,r.T,0,0,new Size(w,ht)); return b; }
    public static void Click(int x,int y){ SetCursorPos(x,y); Thread.Sleep(80);
        mouse_event(0x02,0,0,0,IntPtr.Zero); Thread.Sleep(40); mouse_event(0x04,0,0,0,IntPtr.Zero); }
}
"@
try { [Cap]::SetProcessDpiAwareness(2) | Out-Null } catch {}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Start-Process $Exe -ArgumentList @("--demo", $Dll, $Start) -PassThru
for ($i=0; $i -lt 60 -and $p.MainWindowHandle -eq 0; $i++){ Start-Sleep -Milliseconds 200; $p.Refresh() }
Start-Sleep -Seconds 3

$AE  = [System.Windows.Automation.AutomationElement]
$TS  = [System.Windows.Automation.TreeScope]
$root = $AE::RootElement
$pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $root.FindFirst($TS::Children, $pidCond)
if (-not $win) { Write-Output "window not found"; Stop-Process -Id $p.Id -Force; exit 1 }

$cbCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox)
$cbs = $win.FindAll($TS::Descendants, $cbCond)
Write-Output "found $($cbs.Count) checkbox(es) in window"

$toggled = $false
foreach ($cb in $cbs) {
    $tp = $cb.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    $en = $cb.GetCurrentPropertyValue($AE::IsEnabledProperty)
    if ($en -and $tp.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off) {
        $tp.Toggle()                       # UIA toggle -> Checked event -> live re-trace
        Write-Output "UIA-toggled an enabled OFF checkbox ON"
        $toggled = $true
        break
    }
}
if (-not $toggled) { Write-Output "no enabled OFF checkbox to toggle" }

Start-Sleep -Seconds 2
[Cap]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 500
$bmp = [Cap]::Grab($p.MainWindowHandle)
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png); $bmp.Dispose()
Write-Output "alive after toggle: $(-not $p.HasExited)"
Stop-Process -Id $p.Id -Force
