$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = [IO.File]::ReadAllText((Join-Path $root 'fast/MainWindow.xaml.cs'))
$method = [regex]::Match($source, '(?s)    public bool TryRunEnterCommand\(\) \{.*?\r?\n    \}').Value
if (!$method) { throw 'Missing production Ctrl fallback method.' }
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
public class CtrlEnterFallbackCheck {
  List<object> selectableCmdList = new List<object>();
  string cmdTipLast = "", iconEnter = "enter";
  int runs;
  void RunEnterCommand() { runs++; }
$method
  /// <summary>Checks fallback admission without opening windows or executing commands.</summary>
  public static void Run() {
    var check = new CtrlEnterFallbackCheck();
    if (check.TryRunEnterCommand() || check.runs != 0) throw new Exception("Empty input executed.");
    check.cmdTipLast = "Z drive enter";
    if (!check.TryRunEnterCommand() || check.runs != 1) throw new Exception("Enter command did not execute.");
    check.selectableCmdList.Add(new object());
    if (check.TryRunEnterCommand() || check.runs != 1) throw new Exception("Fallback displaced a candidate.");
    check.selectableCmdList.Clear();
    check.cmdTipLast = "ordinary tip";
    if (check.TryRunEnterCommand() || check.runs != 1) throw new Exception("Ordinary input executed.");
  }
}
"@
[CtrlEnterFallbackCheck]::Run()
$hook = [IO.File]::ReadAllText((Join-Path $root 'fast/common/utils/InputHook.cs'))
if ($hook -notmatch '(?s)else if \(App.mainWindow.SelectedCmd != null\) \{\s*App.mainWindow.RunSelectedCmd\(\);\s*\} else if \(!App.mainWindow.TryRunEnterCommand\(\)\)') {
  throw 'Ctrl must execute the selected candidate before considering the Enter fallback.'
}
Write-Output 'Passed Ctrl Enter fallback checks (empty, Enter hint, candidate priority, ordinary hint).'
