$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = [IO.File]::ReadAllText((Join-Path $root 'fast/common/utils/InputHook.cs'))
$move = [regex]::Match($source, '(?s)      var isMove = .*?;').Value
$reset = [regex]::Match($source, '(?s)      if \(isMove\) \{.*?(?=\r?\n\r?\n\r?\n      if \(manualInput)').Value
$admit = [regex]::Match($source, '(?s)if \((MainWindow.inputForCopy.Length > 0 &&.*?)\r?\n              \)').Groups[1].Value
$window = [IO.File]::ReadAllText((Join-Path $root 'fast/MainWindow.xaml.cs'))
$clear = [regex]::Match($window, '(?s)    public static void clearInputForCopy\(.*?\r?\n    \}').Value
if (!$move -or !$reset -or !$admit -or !$clear) { throw 'Missing production copy-command navigation, invalidation or admission code.' }
Add-Type -TypeDefinition @"
using System;
using System.Text;
using System.Threading;
public static class CopyCommandSelectionCheck {
  enum Keys { C, V, Back, Space, Enter, Up, Down, Left, Right, Home, End }
  static class MainWindow {
    internal static StringBuilder inputForCopy = new StringBuilder();
    internal static StringBuilder inputForIn = new StringBuilder();
    internal static DateTime timeInputForCopy;
    static DateTime timeClearInputForCopy;
    static bool isNonContinuousInput;
$clear
  }
  static class InputHook { internal static DateTime leftDownTime = DateTime.MinValue; }
  static class GlobalHook {
    internal static Keys lastKeyAlone;
    internal static DateTime lastDotTime = DateTime.MinValue;
  }
  static class Runner { internal static Action aThread; }
  static class F {
    internal static bool chinese;
    /// <summary>Keeps fixture navigation on the manual input path.</summary>
    internal static bool isAutoInputting() {
      return false;
    }
    /// <summary>Supplies the selected fixture input-method state.</summary>
    internal static bool IsTopChineseInput() {
      return chinese;
    }
  }
  /// <summary>Runs production navigation invalidation before a later physical Ctrl+C.</summary>
  static void Navigate(Keys vkCode, bool hasShift, bool hasCtrl) {
    bool isDown = true, manualInput = true, isCtrlZLast = false, isNotCtrlKey = true, isInputChar = false;
$move
$reset
  }
  /// <summary>Evaluates the production buffered-command admission condition without sending keys.</summary>
  static bool CanRunCopyCommand() {
    var now = DateTime.Now;
    return $admit;
  }
  /// <summary>Seeds the command buffer as if two characters had just been typed.</summary>
  static void TypeCommand() {
    MainWindow.inputForCopy.Clear();
    MainWindow.inputForCopy.Append("ab");
    MainWindow.timeInputForCopy = DateTime.Now;
  }
  /// <summary>Checks plain input, Shift selections, ordinary navigation and subsequent fresh input.</summary>
  public static void Run() {
    TypeCommand();
    if (!CanRunCopyCommand()) throw new Exception("Plain typed command no longer runs.");
    foreach (Keys key in new[] { Keys.Up, Keys.Down, Keys.Left, Keys.Right, Keys.Home, Keys.End }) {
      foreach (bool shift in new[] { false, true }) {
        foreach (bool ctrl in new[] { false, true }) {
          foreach (bool chinese in new[] { false, true }) {
            F.chinese = chinese;
            GlobalHook.lastKeyAlone = chinese ? Keys.Enter : Keys.C;
            TypeCommand();
            Navigate(key, shift, ctrl);
            Navigate(key, shift, ctrl);
            if (CanRunCopyCommand() || MainWindow.inputForCopy.Length != 0)
              throw new Exception("Navigation retained a copy command: " + key + ", Shift=" + shift + ", Ctrl=" + ctrl + ", IME=" + chinese);
          }
        }
      }
    }
    TypeCommand();
    MainWindow.clearInputForCopy();
    if (!CanRunCopyCommand()) throw new Exception("Ordinary IME commit protection changed.");
    TypeCommand();
    if (!CanRunCopyCommand()) throw new Exception("Fresh input after selection no longer runs.");
  }
}
"@
[CopyCommandSelectionCheck]::Run()
Write-Output 'Passed copy-command checks: plain input, Shift/Ctrl+arrows/Home/End, repeated navigation, Chinese IME commit, fresh input.'
