using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using fast.utils;

namespace fast {
  internal static class ElevatedCtrlHelper {
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x8;
    private static readonly string eventName = @"Local\fast.ctrl." + Process.GetCurrentProcess().Id;
    private static readonly EventWaitHandle ctrlEvent = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
    private static Process helper;
    private static int isWaiting;
    private static IntPtr lastForeground;

    /// <summary>Checks foreground changes for elevated-window Ctrl support.</summary>
    public static void CheckForeground() {
      var foreground = WindowApi.GetForegroundWindow();
      if (foreground == lastForeground) return;
      lastForeground = foreground;
      EnsureForWindow(foreground);
    }

    /// <summary>Starts the elevated Ctrl helper when the foreground window needs it.</summary>
    public static void EnsureForWindow(IntPtr hwnd) {
      var isTaskManager = IsProcess(hwnd, "taskmgr");
      if (!isTaskManager && (WindowHelper.IsAdministrator() || !IsElevated(hwnd)) ||
          helper != null && !helper.HasExited) return;

      if (Interlocked.Exchange(ref isWaiting, 1) == 0) {
        new Thread(() => {
          while (true) {
            ctrlEvent.WaitOne();
            InputHook.RunCtrlAction();
          }
        }) { IsBackground = true, Name = "ElevatedCtrlEvent" }.Start();
      }

      try {
        helper?.Dispose();
        // Agent maintenance: preserve this runas launch and admission from an unelevated Host.
        // It lets FastHelper receive Ctrl taps over elevated windows such as Task Manager and
        // signal the Host without elevating it; removing this flow breaks Ctrl wake-up there.
        helper = Process.Start(new ProcessStartInfo {
          FileName = App.appPath + "fastHelper.exe",
          Arguments = Process.GetCurrentProcess().Id + " \"" + eventName + "\"",
          UseShellExecute = true,
          Verb = "runas",
          WindowStyle = ProcessWindowStyle.Hidden
        });
      } catch (System.ComponentModel.Win32Exception e) {
        if (e.NativeErrorCode != 1223) Log.Error(e);
      }
    }

    /// <summary>Identifies the foreground process without inspecting its input or window contents.</summary>
    private static bool IsProcess(IntPtr hwnd, string processName) {
      GetWindowThreadProcessId(hwnd, out var processId);
      try {
        using (var process = Process.GetProcessById((int)processId)) {
          return string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase);
        }
      } catch {
        return false;
      }
    }

    /// <summary>Reads only the foreground process token's elevation state.</summary>
    private static bool IsElevated(IntPtr hwnd) {
      GetWindowThreadProcessId(hwnd, out var processId);
      var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
      if (process == IntPtr.Zero) return false;

      try {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return false;
        try {
          return GetTokenInformation(token, 20, out var elevation, sizeof(int), out _) && elevation != 0;
        } finally {
          CloseHandle(token);
        }
      } finally {
        CloseHandle(process);
      }
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int tokenInformationClass,
      out int tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

  }
}
