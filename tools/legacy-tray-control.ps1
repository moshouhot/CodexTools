param([int]$TargetProcessId, [string]$ExpectedPath, [string]$ExitMenuName, [switch]$Exit)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class LegacyWindowApi {
    public delegate bool Callback(IntPtr window, IntPtr parameter);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback callback, IntPtr parameter);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int size);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int size);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
    public static IntPtr[] Windows(int process) {
        var windows = new List<IntPtr>();
        EnumWindows((window, parameter) => { uint owner; GetWindowThreadProcessId(window, out owner); if (owner == process) windows.Add(window); return true; }, IntPtr.Zero);
        return windows.ToArray();
    }
    public static string Class(IntPtr window) { var text = new StringBuilder(512); GetClassName(window, text, text.Capacity); return text.ToString(); }
    public static string Title(IntPtr window) { var text = new StringBuilder(512); GetWindowText(window, text, text.Capacity); return text.ToString(); }
}
'@
$process = Get-Process -Id $TargetProcessId
if ($ExpectedPath -and $process.Path -ne $ExpectedPath) { throw 'Process path differs from the approved target.' }
$windows = @([LegacyWindowApi]::Windows($TargetProcessId))
if (-not $Exit) {
    $windows | ForEach-Object { [pscustomobject]@{handle=$_.ToInt64();class=[LegacyWindowApi]::Class($_);title=[LegacyWindowApi]::Title($_);visible=[LegacyWindowApi]::IsWindowVisible($_)} } | ConvertTo-Json
    exit 0
}
$trayWindows = @($windows | Where-Object { [LegacyWindowApi]::Class($_) -like 'WindowsForms10.Window.0.*' -and -not [LegacyWindowApi]::IsWindowVisible($_) })
if ($trayWindows.Count -eq 0) { throw 'No legacy WinForms tray callback window exists.' }
$element = $null
foreach ($trayWindow in $trayWindows) {
    if (-not [LegacyWindowApi]::PostMessage($trayWindow, 0x800, [IntPtr]::Zero, [IntPtr]0x205)) { throw 'Tray context menu request failed.' }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 3) {
        $condition = [Windows.Automation.AndCondition]::new(
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetProcessId),
            [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, $ExitMenuName))
        $element = [Windows.Automation.AutomationElement]::RootElement.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
        if ($null -ne $element) { break }
        Start-Sleep -Milliseconds 150
    }
    if ($null -ne $element) { break }
}
if ($null -eq $element) { throw 'The expected Exit menu was not found; no force termination performed.' }
$invoke = $element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
$invoke.Invoke()
if (-not $process.WaitForExit(30000)) { throw 'Legacy app is still waiting for operations; no force termination performed.' }
[pscustomobject]@{process_id=$TargetProcessId;normal_exit=$true;menu=$ExitMenuName} | ConvertTo-Json
