param(
    [string]$Exe   = (Join-Path $PSScriptRoot "..\src\RipperStudio.Wpf\bin\Release\net10.0-windows\RipperStudio.exe"),
    [string]$Target = "$env:WINDIR\System32\notepad.exe",
    [string]$Start  = "1400019C0"
)
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

if (-not (Test-Path -LiteralPath $Exe -PathType Leaf)) { throw "Application not found: $Exe" }
if (-not (Test-Path -LiteralPath $Target -PathType Leaf)) { throw "Target not found: $Target" }

$p = $null
try {
    $p = Start-Process $Exe -ArgumentList @("--demo", $Target, $Start, "--disasmfilter") -PassThru
    for ($i = 0; $i -lt 60 -and -not $p.HasExited -and $p.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 200; $p.Refresh() }
    if ($p.HasExited) { throw "Application exited before its window appeared (exit $($p.ExitCode))." }
    if ($p.MainWindowHandle -eq 0) { throw "Application window did not appear within 12 seconds." }
    Start-Sleep -Seconds 4

    $AE = [System.Windows.Automation.AutomationElement]
    $TS = [System.Windows.Automation.TreeScope]
    $pidCond = New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $p.Id)
    $win = $AE::RootElement.FindFirst($TS::Children, $pidCond)
    if (-not $win) { throw "Application window was not found through UI Automation." }

    $result = $null
    # Read every TextBox value; the message log holds the [disasmfilter] result line.
    $txtCond = New-Object System.Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
    $edits = $win.FindAll($TS::Descendants, $txtCond)
    foreach ($e in $edits) {
        try {
            $vp = $e.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            $v = $vp.Current.Value
            if ($v -match '\[disasmfilter\]') {
                ($v -split "`n") | Where-Object { $_ -match 'Trace #|disasmfilter' } | ForEach-Object { Write-Output $_.Trim() }
                # Capture the shown/total counts so we can assert the filter actually narrowed
                # the listing, rather than only that the demo reached the log line.
                if ($v -match 'filtered to "call":\s*(\d+) of (\d+) lines shown') {
                    $result = [pscustomobject]@{
                        Shown = [int]$Matches[1]
                        Total = [int]$Matches[2]
                    }
                }
            }
        } catch [System.InvalidOperationException] {
            # Some edit controls do not expose ValuePattern; continue inspecting the others.
        }
    }
    if ($null -eq $result) { throw "Expected [disasmfilter] result was not present in the message log." }
    if ($result.Total -le 0) { throw "The disassembly listing was empty; nothing to filter." }
    if ($result.Shown -ge $result.Total) {
        throw ("Filter did not narrow the listing: {0} of {1} lines still shown." -f $result.Shown, $result.Total)
    }
    if ($result.Shown -le 0) {
        throw "Filter hid every line; expected the 'call' instructions to survive."
    }
    Write-Output ("filter narrowed {0} lines to {1}" -f $result.Total, $result.Shown)
    $p.Refresh()
    if ($p.HasExited) { throw "Application exited during filter verification." }
    Write-Output "alive: True"
}
finally {
    if ($null -ne $p -and -not $p.HasExited) {
        Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        $p.WaitForExit(5000) | Out-Null
    }
}
