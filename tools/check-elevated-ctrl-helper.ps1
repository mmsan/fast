$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$source = [IO.File]::ReadAllText((Join-Path $root 'fast/common/utils/ElevatedCtrlHelper.cs'))
$gate = [regex]::Match($source, '(?s)      var isTaskManager = .*?return;').Value
$start = [regex]::Match($source, '(?s)new ProcessStartInfo \{.*?\r?\n        \}').Value
if (!$gate -or !$start) { throw 'Missing production elevated Ctrl helper gate or launch configuration.' }
Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
public static class ElevatedCtrlHelperCheck {
  static bool taskManager, elevated, administrator;
  static Process helper;
  static string eventName = @"Local\fast.ctrl." + Process.GetCurrentProcess().Id;
  static class App { internal static string appPath = @"D:\fixture\"; }
  static class WindowHelper {
    /// <summary>Supplies the fixture Host token state.</summary>
    internal static bool IsAdministrator() {
      return administrator;
    }
  }
  /// <summary>Supplies the foreground process identity without inspecting a real window.</summary>
  static bool IsProcess(IntPtr hwnd, string name) {
    return taskManager && name == "taskmgr";
  }
  /// <summary>Supplies the foreground token state without launching an elevated process.</summary>
  static bool IsElevated(IntPtr hwnd) {
    return elevated;
  }
  /// <summary>Runs the production admission gate without launching the helper.</summary>
  static void Admit(ref bool admitted) {
    var hwnd = IntPtr.Zero;
$gate
    admitted = true;
  }
  /// <summary>Checks every token/window combination and prevents duplicate helper launches.</summary>
  public static void Run() {
    foreach (bool task in new[] { false, true }) {
      foreach (bool high in new[] { false, true }) {
        foreach (bool admin in new[] { false, true }) {
          foreach (bool running in new[] { false, true }) {
            taskManager = task; elevated = high; administrator = admin;
            helper = running ? Process.GetCurrentProcess() : null;
            bool admitted = false;
            Admit(ref admitted);
            if (admitted != (!running && (task || (!admin && high))))
              throw new Exception("Incorrect helper admission: task=" + task + ", elevated=" + high + ", admin=" + admin + ", running=" + running);
            if (helper != null) helper.Dispose();
          }
        }
      }
    }
    var start = $start;
    if (!start.UseShellExecute || start.Verb != "runas" || start.WindowStyle != ProcessWindowStyle.Hidden ||
        start.FileName != App.appPath + "fastHelper.exe" ||
        start.Arguments != Process.GetCurrentProcess().Id + " \"" + eventName + "\"")
      throw new Exception("Helper must request elevation with its existing parent/event arguments.");
  }
}
"@
[ElevatedCtrlHelperCheck]::Run()
Write-Output 'Passed elevated Ctrl helper admission and launch checks without starting a process or showing UAC.'
