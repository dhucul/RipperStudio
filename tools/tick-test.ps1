param(
    [Parameter(Mandatory)][ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string]$Exe,
    [Parameter(Mandatory)][ValidateScript({ Test-Path -LiteralPath $_ -PathType Leaf })]
    [string]$Dll,
    [Parameter(Mandatory)][string]$Start,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'

Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @"
using System; using System.Drawing; using System.Runtime.InteropServices; using System.Threading;
public class Cap {
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, IntPtr e);
    [DllImport("shcore.dll")] public static extern int SetProcessDpiAwareness(int v);
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
    public static Bitmap Grab(IntPtr h){ RECT r; if(!GetWindowRect(h, out r)) throw new InvalidOperationException("GetWindowRect failed."); int w=r.R-r.L, ht=r.B-r.T;
        if(w<=0 || ht<=0) throw new InvalidOperationException("Window has no capturable area.");
        var b=new Bitmap(w,ht); using(var g=Graphics.FromImage(b)) g.CopyFromScreen(r.L,r.T,0,0,new Size(w,ht)); return b; }
    public static void Click(int x,int y){ SetCursorPos(x,y); Thread.Sleep(80);
        mouse_event(0x02,0,0,0,IntPtr.Zero); Thread.Sleep(40); mouse_event(0x04,0,0,0,IntPtr.Zero); }
}
"@
try { [Cap]::SetProcessDpiAwareness(2) | Out-Null } catch {}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = $null
$bmp = $null
try {
    $outDir = Split-Path -Parent ([IO.Path]::GetFullPath($Out))
    if (-not (Test-Path -LiteralPath $outDir)) {
        New-Item -ItemType Directory -Path $outDir | Out-Null
    }
    $p = Start-Process $Exe -ArgumentList @("--demo", $Dll, $Start) -PassThru
    for ($i=0; $i -lt 60 -and -not $p.HasExited -and $p.MainWindowHandle -eq 0; $i++){ Start-Sleep -Milliseconds 200; $p.Refresh() }
    if ($p.HasExited) { throw "Application exited before its window appeared (exit $($p.ExitCode))." }
    if ($p.MainWindowHandle -eq 0) { throw "Application window did not appear within 12 seconds." }
    Start-Sleep -Seconds 3

    $AE  = [System.Windows.Automation.AutomationElement]
    $TS  = [System.Windows.Automation.TreeScope]
    $root = $AE::RootElement
    $pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
    $win = $root.FindFirst($TS::Children, $pidCond)
    if (-not $win) { throw "Application window was not found through UI Automation." }

    $cbCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox)
    $callListCondition = New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, 'CallList')
    $callList = $win.FindFirst($TS::Descendants, $callListCondition)
    if (-not $callList) { throw "Call list was not found through UI Automation." }
    $logCondition = New-Object System.Windows.Automation.PropertyCondition($AE::AutomationIdProperty, 'MessageLog')
    $messageLog = $win.FindFirst($TS::Descendants, $logCondition)
    if (-not $messageLog) { throw "Message log was not found through UI Automation." }
    function Read-TraceNumber {
        $value = $messageLog.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
        $traces = [regex]::Matches($value, 'Trace #(\d+)')
        if ($traces.Count -eq 0) { return 0 }
        return [int]$traces[$traces.Count - 1].Groups[1].Value
    }
    $beforeTrace = Read-TraceNumber
    if ($beforeTrace -eq 0) { throw "Initial trace did not complete." }
    $cbs = $callList.FindAll($TS::Descendants, $cbCond)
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
    if (-not $toggled) { throw "No enabled, unchecked call-follow checkbox was available to toggle." }

    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 200
        $p.Refresh()
        if ($p.HasExited) { throw "Application exited after the toggle." }
        $afterTrace = Read-TraceNumber
    } while ($afterTrace -le $beforeTrace -and [DateTime]::UtcNow -lt $deadline)
    if ($afterTrace -le $beforeTrace) { throw "Toggling a call did not complete a new trace within 30 seconds." }
    Write-Output "call-follow retrace completed: #$beforeTrace -> #$afterTrace"
    [Cap]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 500
    $bmp = [Cap]::Grab($p.MainWindowHandle)
    $bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
    if (-not (Test-Path -LiteralPath $Out -PathType Leaf)) { throw "Screenshot was not created." }
    Write-Output "alive after toggle: $(-not $p.HasExited)"
}
finally {
    if ($null -ne $bmp) { $bmp.Dispose() }
    if ($null -ne $p -and -not $p.HasExited) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $p.WaitForExit(5000) | Out-Null
    }
}
