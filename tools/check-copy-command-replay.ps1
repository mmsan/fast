#requires -Version 7.0
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$hook = [IO.File]::ReadAllText((Join-Path $root 'fast/common/utils/InputHook.cs'))
$window = [IO.File]::ReadAllText((Join-Path $root 'fast/MainWindow.xaml.cs'))
$send = [IO.File]::ReadAllText((Join-Path $root 'fast/common/utils/SendKeys.cs'))
$method = [regex]::Match($hook, '(?s)    private static bool HandleCopyInput\(.*?\r?\n    \}').Value
$clear = [regex]::Match($window, '(?s)    public static void clearInputForCopy\(.*?\r?\n    \}').Value
$deletes = [regex]::Match($window, '(?s)      for \(var i = 0; i < cmdStr.Length; i\+\+\) \{.*?\r?\n      \}').Value
if (!$method -or !$deletes -or !$clear) { throw 'Missing production tracker or deletion loop.' }
if ($hook -notmatch '(?s)TryGetReplayOrigin\(.*?HandleCopyInput\(\(Keys\)info.vkCode, \(info.flags & 0x80\) == 0, replayManual\).*?return CallNextHookEx.*?KeyboardHookMapping.TryMap' -or
    $hook -notmatch '(?s)pendingJReplay == null && !keyboardReplayPaused && !keyboardReplayDraining && keyboardReplay.Count == 0 &&\s*HandleCopyInput\(vkCode, isDown, !F.isAutoInputting\(\)\)' -or
    $send -notmatch '(?s)SendVirtualKey\(Key key, bool press\).*?SendKeyboardInput\(key, press, false, true\)' -or
    $send -notmatch '(?s)TypeVirtualKey\(Key key\).*?down.union.keyboardInput.dwExtraInfo = LeaderReplayTag;.*?up.union.keyboardInput.dwExtraInfo = LeaderReplayTag;' -or
    $send -notmatch 'if \(manualReplay\) input.union.keyboardInput.dwExtraInfo = LeaderReplayTag;' -or
    $send -notmatch 'manual = extraInfo == ManualReplayTag \|\| extraInfo == LeaderReplayTag;' -or
    $hook -notmatch '\(!replayManual \|\| Keyboard.IsLeaderReplay\(info.dwExtraInfo\)\) && InputHook.IsAutomatedInputBlocked\(\)') { throw 'Replay routing, manual tagging or protected-window exclusion changed.' }
Add-Type -TypeDefinition @"
using System;
using System.Text;
public static class CopyReplayCheck {
  enum Keys { Back=8, Tab=9, Enter=13, Space=32, PageUp=33, PageDown=34, End=35, Home=36, Left=37, Up=38, Right=39, Down=40, D0=48, D9=57, A=65, C=67, E=69, F=70, I=73, J=74, V=86, W=87, X=88, Z=90, LWin=91, RWin=92, LShiftKey=160, RShiftKey=161, LControlKey=162, RControlKey=163, LMenu=164, RMenu=165, F22=133, F24=135, OemMinus=189, OemPeriod=190 }
  enum Key { Back }
  enum Visibility { Hidden, Visible }
  static Keys lastKeyAlone;
  static DateTime lastCombKeyTime, lastInputLetterTime, lastCtrlXTime, lastCtrlCTime, lastDotTime;
  static bool isCtrlZLast;
  static int deletes;
  static string command;
  static class InputHook { internal static DateTime leftDownTime = DateTime.MinValue; internal static bool isPositionLast; }
  static class WindowApi {
    /// <summary>Returns the simulated foreground.</summary>
    internal static IntPtr GetForegroundWindow() {
      return new IntPtr(1);
    }
  }
  static class GlobalHook {
    internal static Keys lastKeyAlone = Keys.C;
    internal static DateTime lastDotTime = DateTime.MinValue;
  }
  static class Runner { internal static Action aThread; }
  static class App { internal static Window mainWindow = new Window(); }
  class Window { internal bool canCtrlZ; internal Visibility Visibility = Visibility.Hidden; }
  static class F {
    internal static bool ctrl, shift, alt, canCtrlW = true;
    internal static DateTime autoPressTime = DateTime.MinValue;
    /// <summary>Returns the simulated Ctrl state.</summary>
    internal static bool hasCtrl() {
      return ctrl;
    }
    /// <summary>Returns the simulated Shift state.</summary>
    internal static bool hasShift() {
      return shift;
    }
    /// <summary>Returns the simulated Alt state.</summary>
    internal static bool hasAlt() {
      return alt;
    }
    /// <summary>Returns the simulated Ctrl and Shift state.</summary>
    internal static bool hasCtrlShift() {
      return ctrl && shift;
    }
    /// <summary>Returns whether a simulated modifier is held.</summary>
    internal static bool hasCombkey() {
      return ctrl || shift || alt;
    }
    /// <summary>Uses the non-Chinese fixture path.</summary>
    internal static bool IsTopChineseInput() {
      return false;
    }
  }
  static class MainWindow {
    internal static StringBuilder inputForCopy = new StringBuilder();
    internal static DateTime timeInputForCopy = DateTime.MinValue;
    internal static bool isCtrCing = false;
    internal static StringBuilder inputForIn = new StringBuilder();
    static DateTime timeClearInputForCopy = DateTime.MinValue;
    static bool isNonContinuousInput = false;
$clear
    /// <summary>Captures the command and runs the production deletion loop.</summary>
    internal static void handleCopyCmd(IntPtr target, DateTime inputTime) {
      if (target != new IntPtr(1) || inputTime != timeInputForCopy) throw new Exception("Snapshot changed.");
      var cmdStr = inputForCopy.ToString();
      command = cmdStr;
$deletes
    }
  }
  static class Keyboard {
    /// <summary>Counts simulated delete presses.</summary>
    internal static void Press(Key key) {
      deletes++;
    }
    /// <summary>Accepts a simulated delete release.</summary>
    internal static void Release(Key key) {
    }
  }
  static class Thread {
    /// <summary>Suppresses delays inside the extracted deletion loop.</summary>
    internal static void Sleep(int value) {
    }
  }
  /// <summary>Accepts position invalidation.</summary>
  static void OffPosition() {
  }
$method
  /// <summary>Runs a delivered key edge through the production tracker.</summary>
  static void Edge(Keys key, bool down, bool manual = true) {
    HandleCopyInput(key, down, manual);
  }
  /// <summary>Runs both edges of a delivered key.</summary>
  static void Type(Keys key) {
    Edge(key, true);
    Edge(key, false);
  }
  /// <summary>Resets the fixture state.</summary>
  static void Reset() {
    MainWindow.inputForCopy.Clear();
    MainWindow.timeInputForCopy = DateTime.MinValue;
    Runner.aThread = null;
    F.ctrl = F.shift = F.alt = false;
    deletes = 0;
    command = null;
  }
  /// <summary>Checks the tracked text.</summary>
  static void Expect(string expected) {
    if (MainWindow.inputForCopy.ToString() != expected) throw new Exception("Expected " + expected + ", got " + MainWindow.inputForCopy);
  }
  /// <summary>Exercises replay tracking and command admission.</summary>
  public static void Run() {
    Reset(); F.autoPressTime = DateTime.Now; System.Threading.Thread.Sleep(60); Type(Keys.J); Type(Keys.I); Type(Keys.E); Expect("jie"); F.ctrl = true;
    if (!HandleCopyInput(Keys.C, true, true) || Runner.aThread == null) throw new Exception("Ctrl+C was not admitted.");
    Runner.aThread(); if (command != "jie" || deletes != 3) throw new Exception("Wrong command or deletion count.");
    Reset(); Type(Keys.J); Type(Keys.J); Type(Keys.F); Type(Keys.F); Expect("jjff");
    Edge(Keys.Back, true); Edge(Keys.Back, false); Expect("jjf");
    Edge(Keys.E, true, false); Edge(Keys.E, false, false); Expect("");
    Type(Keys.J); Expect("j"); F.ctrl = F.shift = true; Edge(Keys.Left, true); Expect("");
    Reset(); Type(Keys.J); F.canCtrlW = false; F.ctrl = true;
    if (HandleCopyInput(Keys.C, true, true) || Runner.aThread != null) throw new Exception("Disabled copy command admitted.");
    F.canCtrlW = true;
  }
}
"@
[CopyReplayCheck]::Run()
$tags = ([regex]::Matches($send, '    private static readonly IntPtr (?:Manual|Automatic|Leader)ReplayTag = .*?;') | ForEach-Object Value) -join "`n"
$origin = [regex]::Match($send, '(?s)    internal static bool TryGetReplayOrigin\(.*?\r?\n    \}').Value
$leader = [regex]::Match($send, '(?s)    internal static bool IsLeaderReplay\(.*?\r?\n    \}').Value
if (!$origin -or !$leader) { throw 'Missing production replay-origin recognition.' }
Add-Type -TypeDefinition @"
using System;
public static class CopyReplayOriginCheck {
$tags
$origin
$leader
  /// <summary>Checks manual bookkeeping without bypassing generated-input protection.</summary>
  public static void Run() {
    if (ManualReplayTag == AutomaticReplayTag || ManualReplayTag == LeaderReplayTag || AutomaticReplayTag == LeaderReplayTag)
      throw new Exception("Replay origins collide.");
    foreach (var tag in new[] { ManualReplayTag, AutomaticReplayTag, LeaderReplayTag }) {
      bool manual;
      if (!TryGetReplayOrigin(0x10, tag, out manual) || manual != (tag != AutomaticReplayTag))
        throw new Exception("Replay origin misclassified.");
      foreach (bool blocked in new[] { false, true }) {
        bool rejected = (!manual || IsLeaderReplay(tag)) && blocked;
        if (rejected != (blocked && tag != ManualReplayTag)) throw new Exception("Protected replay guard changed.");
      }
      if (TryGetReplayOrigin(0, tag, out manual)) throw new Exception("Physical input accepted as tagged replay.");
    }
  }
}
"@
[CopyReplayOriginCheck]::Run()
Write-Output 'Passed copy-command replay tracker checks.'
