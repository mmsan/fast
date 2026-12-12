$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$handler = [IO.File]::ReadAllText((Join-Path $root 'fast/CmdBeanHandler.cs'))
$window = [IO.File]::ReadAllText((Join-Path $root 'fast/MainWindow.xaml.cs'))
$policy = [regex]::Match($handler, '(?s)    internal static bool RequiresPreviousWindow\(CmdBean cmd\) \{.*?\r?\n    \}').Value
$hide = [regex]::Match($window, '(?s)    public void Hide\(bool restorePreviousWindow\) \{.*?\r?\n    \}').Value
$kinds = [regex]::Match($handler, '(?s)  public enum CmdWhatEnum \{.*?\r?\n  \}').Value
if (!$policy -or !$hide -or !$kinds) { throw 'Missing production foreground restoration methods.' }
Add-Type -TypeDefinition @"
using System;
$kinds
public class CmdBean {
  public bool IsUseForLastWindow;
  public CmdWhatEnum WhatEnum;
}
public class HideBase {
  public Action OnHide;
  public void Hide() { OnHide(); }
}
public class ForegroundRestoreCheck : HideBase {
  bool restorePreviousWindowOnHide = true;
$policy
$hide
  /// <summary>Verifies command admission and per-hide state without taking desktop focus.</summary>
  public static void Run() {
    foreach (CmdWhatEnum kind in Enum.GetValues(typeof(CmdWhatEnum))) {
      var command = new CmdBean { WhatEnum = kind };
      bool input = kind == CmdWhatEnum.Input || kind == CmdWhatEnum.Shortcut || kind == CmdWhatEnum.Clip;
      if (RequiresPreviousWindow(command) != input) throw new Exception("Wrong restoration for " + kind);
      command.IsUseForLastWindow = true;
      if (!RequiresPreviousWindow(command)) throw new Exception("Lost explicit target protection for " + kind);
    }
    var window = new ForegroundRestoreCheck();
    window.OnHide = () => {
      if (window.restorePreviousWindowOnHide) throw new Exception("Window launch restored history.");
    };
    window.Hide(false);
    if (!window.restorePreviousWindowOnHide) throw new Exception("Suppression leaked to later input.");
    window.OnHide = () => { throw new InvalidOperationException(); };
    try { window.Hide(false); } catch (InvalidOperationException) { }
    if (!window.restorePreviousWindowOnHide) throw new Exception("Failed hide leaked suppression.");
    window.OnHide = () => {
      if (!window.restorePreviousWindowOnHide) throw new Exception("Input restoration was suppressed.");
    };
    window.Hide(true);
  }
}
"@
[ForegroundRestoreCheck]::Run()
if ($handler -notmatch 'Hide\(restorePreviousWindow: RequiresPreviousWindow\(cmd\)\)') {
  throw 'Execution must choose restoration from the command being executed.'
}
$start = $window.IndexOf('} else if (e.Key == Key.F1)')
$end = $window.IndexOf('} else if (e.Key == Key.F9)', $start)
$launches = $window.Substring($start, $end - $start)
if ($launches -match '\bHide\(\)' -or ([regex]::Matches($launches, 'Hide\(restorePreviousWindow: false\)').Count -ne 5)) {
  throw 'F1 configuration and F2 editor/folder launches must skip historical activation.'
}
if ($window -notmatch '(?s)if \(!restorePreviousWindowOnHide\) \{\s*isFromMsgBox = false;\s*\} else if \(isFromMsgBox\)') {
  throw 'Suppression must cover message-box, desktop and ordinary restoration paths.'
}
Write-Output 'PASS: command focus policy, hide state cleanup, configuration/editor routing, all restoration branches.'
