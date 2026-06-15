param(
    [string]$Exe   = "C:\Users\dhucu\source\repos\RipperStudioModern\src\RipperStudio.Wpf\bin\Debug\net10.0-windows\RipperStudio.exe",
    [string]$Target = "$env:WINDIR\System32\notepad.exe",
    [string]$Start  = "1400019C0"
)

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Start-Process $Exe -ArgumentList @("--demo", $Target, $Start, "--disasmfilter") -PassThru
for ($i = 0; $i -lt 60 -and $p.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 200; $p.Refresh() }
Start-Sleep -Seconds 4

$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
$pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
$win = $AE::RootElement.FindFirst($TS::Children, $pidCond)
if (-not $win) { Write-Output "window not found"; Stop-Process -Id $p.Id -Force; exit 1 }

# Read every TextBox value; the message log holds the [disasmfilter] result line.
$txtCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
$edits = $win.FindAll($TS::Descendants, $txtCond)
foreach ($e in $edits) {
    try {
        $vp = $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $v = $vp.Current.Value
        if ($v -match 'disasmfilter') {
            ($v -split "`n") | Where-Object { $_ -match 'Trace #|disasmfilter' } | ForEach-Object { Write-Output $_.Trim() }
        }
    } catch {}
}

Write-Output "alive: $(-not $p.HasExited)"
Stop-Process -Id $p.Id -Force
