#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = [IO.File]::ReadAllText((Join-Path $root 'fast/MainWindow.xaml.cs'))
$prefix = [regex]::Match($source, '(?s)    static void OnClipboardChanged\(string text, bool\? isForCodeValue = null,\s*bool\? isForCodeOnlyValue = null\) \{(.*?)      clipboardExpiry.Change').Groups[1].Value
if (!$prefix) { throw 'Missing clipboard notification capture path.' }
$copyMethod = [regex]::Match($source, '(?s)    public string ctrlC\(bool isWithoutBackup = false,.*?\r?\n    \}').Value
if (!$copyMethod) { throw 'Missing production editor copy path.' }
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
public class ManualClipboardCheck {
  static Action onClipChangedTask = null;
  static DateTime LastAutoClipTime = DateTime.MinValue;
  static bool isCtrCing;
  static uint sequence = 10;
  static uint GetClipboardSequenceNumber() { return sequence; }
  static string getClipText() { return "elapsed"; }
  static class CmdBeanHandler { internal static DateTime copyTimeInput = DateTime.MinValue; }
  static class App { internal static ManualClipboardCheck mainWindow = new ManualClipboardCheck(); }
  bool isCtrlCing;
  static string copyTextManual = null;
  static void setCopyTextManual(string text) { copyTextManual = text; }
  static string ctrlC_() { return "physical selection"; }
  static class ShiftSpace { internal static bool isTabing = false; }
  static class JsGrpcClient {
    internal static bool available = true;
    internal static bool TryGetSelectedText(out string text, bool selectionOnly) { text = "editor selection"; return available; }
  }
  static class Clipboard {
    internal static System.Collections.Specialized.StringCollection GetFileDropList() { return new System.Collections.Specialized.StringCollection(); }
  }
  static class Json { internal static string ToJson(object value) { return "files"; } }
  static void OnClipboardChanged(string text, bool? isForCodeValue, bool? isForCodeOnlyValue) { Notify(text); }
$copyMethod
  static class ManualClipboard {
    internal static bool HasValue { get { return captures > 0; } }
    internal static bool IsAutomaticWrite;
    internal static int captures;
    internal static void Capture() { captures++; }
  }
  static class F {
    internal static bool isTerminal() { return false; }
    internal static bool isCodeEditer() { return true; }
    internal static void rebackClipboard() { }
    internal static bool changeSequence, automaticBeforeCapture;
    internal static void ClipThread(Action action) {
      if (changeSequence) sequence++;
      if (automaticBeforeCapture) ManualClipboard.IsAutomaticWrite = true;
      action();
    }
  }
  /// <summary>Executes the production notification prefix without touching the system clipboard.</summary>
  static void Notify(string text = null) {
$prefix
  }
  /// <summary>Checks external copies and exclusion of temporary or superseded clipboard data.</summary>
  public static void Run() {
    Notify();
    Notify();
    if (ManualClipboard.captures != 2) throw new Exception("External/menu copies were not captured.");
    Notify("editor bridge selection");
    App.mainWindow.isCtrlCing = true;
    onClipChangedTask = () => { App.mainWindow.isCtrlCing = false; };
    Notify();
    onClipChangedTask = null;
    App.mainWindow.isCtrlCing = false;
    isCtrCing = true;
    Notify();
    isCtrCing = false;
    ManualClipboard.IsAutomaticWrite = true;
    Notify();
    ManualClipboard.IsAutomaticWrite = false;
    LastAutoClipTime = DateTime.Now;
    Notify();
    LastAutoClipTime = DateTime.MinValue;
    CmdBeanHandler.copyTimeInput = DateTime.Now;
    Notify();
    CmdBeanHandler.copyTimeInput = DateTime.MinValue;
    F.changeSequence = true;
    Notify();
    F.changeSequence = false;
    F.automaticBeforeCapture = true;
    Notify();
    F.automaticBeforeCapture = false;
    ManualClipboard.IsAutomaticWrite = false;
    if (ManualClipboard.captures != 2) throw new Exception("Temporary or superseded clipboard was captured.");
    Notify();
    if (ManualClipboard.captures != 3) throw new Exception("A subsequent external copy was lost.");
    for (int i = 0; i < 2; i++) {
      if (App.mainWindow.ctrlC() != "editor selection") throw new Exception("Editor bridge result changed.");
      if (isCtrCing || App.mainWindow.isCtrlCing) throw new Exception("Editor bridge left automatic copy active.");
      Notify();
      if (ManualClipboard.captures != 4 + i) throw new Exception("Copy after Input kept the old backup.");
    }
    try {
      App.mainWindow.ctrlC(bridgeResult: ok => { throw new InvalidOperationException("fixture"); });
      throw new Exception("Fixture did not throw.");
    } catch (InvalidOperationException) { }
    if (isCtrCing || App.mainWindow.isCtrlCing) throw new Exception("Failed bridge left automatic copy active.");
    JsGrpcClient.available = false;
    if (App.mainWindow.ctrlC() != "physical selection" || isCtrCing || App.mainWindow.isCtrlCing)
      throw new Exception("Physical fallback did not clear copy state.");
  }
}
"@
[ManualClipboardCheck]::Run()
Write-Output 'Passed manual clipboard capture checks (external/menu copies, bridge, automatic selection/write, timing gates, sequence races).'
