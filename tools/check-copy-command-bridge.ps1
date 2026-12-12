#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText((Join-Path (Split-Path $PSScriptRoot -Parent) 'fast/MainWindow.xaml.cs'))
$method = [regex]::Match($source, '(?s)    public static void handleCopyCmd\(IntPtr targetWindow, DateTime inputTime\) \{.*?\r?\n    \}').Value
if (!$method) { throw 'Missing production copy-command bridge handler.' }
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
public static class CopyBridgeCheck {
  enum Visibility { Hidden, Visible }
  enum Keys { C = 67, RControlKey = 163 }
  static DateTime timeInputForCopy;
  static IntPtr foreground;
  static bool editor, held, bridgeSuccess, navigation, command;
  static string selection;
  static int rpcCount, failAt;
  static Action duringRpc;
  static List<string> replay = new List<string>();
  static class App { internal static Window mainWindow = new Window(); }
  class Window { internal Visibility Visibility; }
  static class WindowApi {
    /// <summary>Returns the simulated foreground window.</summary>
    internal static IntPtr GetForegroundWindow() {
      return foreground;
    }
  }
  static class F {
    /// <summary>Returns the simulated editor classification.</summary>
    internal static bool isCodeEditer() {
      return editor;
    }
    /// <summary>Returns the simulated physical modifier state.</summary>
    internal static bool hasCtrl() {
      return held;
    }
  }
  static class JsGrpcClient {
    /// <summary>Returns the configured bridge reply and applies any concurrent change.</summary>
    internal static bool TryGetSelectedText(out string text, bool selectionOnly) {
      if (!selectionOnly) throw new Exception("Selection-only flag missing.");
      rpcCount++;
      text = selection;
      if (duringRpc != null) duringRpc();
      return bridgeSuccess;
    }
  }
  static class Keyboard {
    /// <summary>Records simulated key injection and optionally fails one call.</summary>
    internal static bool ReplayInput(uint key, uint scan, uint flags, bool manual) {
      if (!manual || scan != 0) throw new Exception("Unexpected replay metadata.");
      replay.Add(key + ":" + flags);
      return replay.Count != failAt;
    }
  }
  static class Log {
    /// <summary>Suppresses expected simulated injection failures.</summary>
    internal static void Error(object error) {
    }
  }
  /// <summary>Records whether navigation invalidation was requested.</summary>
  static void clearInputForCopy(bool isNavigation) {
    navigation = isNavigation;
  }
  /// <summary>Records execution of the original command path.</summary>
  static void handleCopyCmd_() {
    command = true;
  }
$method
  /// <summary>Resets the simulated state before each case.</summary>
  static void Reset() {
    timeInputForCopy = new DateTime(2020, 1, 1);
    foreground = new IntPtr(1);
    editor = bridgeSuccess = true;
    held = navigation = command = false;
    selection = "text";
    rpcCount = failAt = 0;
    duringRpc = null;
    replay.Clear();
    App.mainWindow.Visibility = Visibility.Hidden;
  }
  /// <summary>Checks a simulated handler outcome.</summary>
  static void Check(bool expectedCommand, bool expectedNavigation, int expectedRpc, string expectedReplay) {
    handleCopyCmd(new IntPtr(1), new DateTime(2020, 1, 1));
    if (command != expectedCommand || navigation != expectedNavigation || rpcCount != expectedRpc || string.Join(",", replay.ToArray()) != expectedReplay)
      throw new Exception("Unexpected outcome: command=" + command + ", navigation=" + navigation + ", rpc=" + rpcCount + ", replay=" + string.Join(",", replay.ToArray()));
  }
  /// <summary>Exercises selection, fallback, stale requests and replay cleanup.</summary>
  public static void Run() {
    Reset(); Check(false, true, 1, "163:1,67:0,67:128,163:129");
    Reset(); selection = " \t"; held = true; Check(false, true, 1, "67:0,67:128");
    Reset(); selection = ""; Check(true, false, 1, "");
    Reset(); bridgeSuccess = false; Check(true, false, 1, "");
    Reset(); editor = false; Check(true, false, 0, "");
    Reset(); timeInputForCopy = DateTime.MinValue; Check(false, false, 0, "");
    Reset(); foreground = new IntPtr(2); Check(false, false, 0, "");
    Reset(); App.mainWindow.Visibility = Visibility.Visible; Check(false, false, 0, "");
    Reset(); foreground = IntPtr.Zero; handleCopyCmd(IntPtr.Zero, timeInputForCopy);
    if (command || navigation || rpcCount != 0 || replay.Count != 0) throw new Exception("Missing foreground was accepted.");
    foreach (bool success in new[] { false, true }) {
      Reset(); bridgeSuccess = success; duringRpc = () => timeInputForCopy = DateTime.MinValue; Check(false, false, 1, "");
      Reset(); bridgeSuccess = success; duringRpc = () => foreground = new IntPtr(2); Check(false, false, 1, "");
      Reset(); bridgeSuccess = success; duringRpc = () => App.mainWindow.Visibility = Visibility.Visible; Check(false, false, 1, "");
    }
    Reset(); failAt = 1; Check(false, true, 1, "163:1,67:128,163:129");
    Reset(); failAt = 2; Check(false, true, 1, "163:1,67:0,67:128,163:129");
    Reset(); held = true; failAt = 1; Check(false, true, 1, "67:0,67:128");
    Reset(); failAt = 3; Check(false, true, 1, "163:1,67:0,67:128,163:129");
  }
}
"@
[CopyBridgeCheck]::Run()
$hook = [IO.File]::ReadAllText((Join-Path (Split-Path $PSScriptRoot -Parent) 'fast/common/utils/InputHook.cs'))
if ($hook -notmatch '(?s)var copyInputTime = MainWindow.timeInputForCopy;\s*var copyWindow = WindowApi.GetForegroundWindow\(\);\s*Runner.aThread = \(\) => \{ MainWindow.handleCopyCmd\(copyWindow, copyInputTime\); \};') {
  throw 'Copy-command dispatch must capture its original foreground/input and query the bridge off the hook thread.'
}
Write-Output 'Passed copy-command editor bridge checks.'
