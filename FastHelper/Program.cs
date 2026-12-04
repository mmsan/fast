using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace fastHelper {
  internal static class Program {
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x100;
    private const int WM_KEYUP = 0x101;
    private const int WM_SYSKEYDOWN = 0x104;
    private const int WM_SYSKEYUP = 0x105;
    private const int WM_QUIT = 0x12;
    private const uint LLKHF_INJECTED = 0x10;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x8;

    private static readonly HookProc hookProc = KeyboardHookProc;
    private static readonly CtrlTapDetector ctrlTap = new CtrlTapDetector();
    private static EventWaitHandle ctrlEvent;
    private static Process parent;
    private static IntPtr hook;
    private static uint threadId;
    private static DateTime lastElevatedWindowTime = DateTime.UtcNow;

    [STAThread]
    private static int Main(string[] args) {
      if (args.Length == 1 && args[0] == "--browser-register") return BrowserNativeHost.Register();
      if (args.Length > 0 && args[0].StartsWith("chrome-extension://", StringComparison.Ordinal))
        return BrowserNativeHost.Connect(args);
      if (args.Length > 0 && args[0] == "--keyboard-map") return ApplyKeyboardMap(args);
      if (args.Length == 1 && args[0] == "--self-test") return SelfTest() ? 0 : 1;
      if (args.Length != 2 || !int.TryParse(args[0], out var parentId)) return 2;

      try {
        parent = Process.GetProcessById(parentId);
        ctrlEvent = EventWaitHandle.OpenExisting(args[1]);
      } catch {
        return 3;
      }

      threadId = GetCurrentThreadId();
      hook = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc, IntPtr.Zero, 0);
      if (hook == IntPtr.Zero) return Marshal.GetLastWin32Error();

      using (var timer = new Timer(CheckLifetime, null, 0, 250)) {
        MSG message;
        while (GetMessage(out message, IntPtr.Zero, 0, 0) > 0) {
          TranslateMessage(ref message);
          DispatchMessage(ref message);
        }
      }

      UnhookWindowsHookEx(hook);
      ctrlEvent.Dispose();
      parent.Dispose();
      return 0;
    }

    /// <summary>Applies one registry-only keyboard change and reports failure without opening UI.</summary>
    private static int ApplyKeyboardMap(string[] args) {
      if (args.Length != 3 || args[1].Length > 5500 || args[2].Length > 5500) return 2;
      try {
        var expected = args[1] == "-" ? null : Convert.FromBase64String(args[1]);
        var desired = args[2] == "-" ? null : Convert.FromBase64String(args[2]);
        fast.KeyboardScancodeMap.Apply(expected, desired);
        return 0;
      } catch (InvalidOperationException) { return 3; }
      catch { return 4; }
    }

    /// <summary>只在高权限窗口位于前台时记录 Ctrl 单击。</summary>
    private static IntPtr KeyboardHookProc(int nCode, IntPtr wParam, IntPtr lParam) {
      if (nCode >= 0) {
        var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
        if ((info.flags & LLKHF_INJECTED) == 0) {
          var message = wParam.ToInt32();
          var isDown = message == WM_KEYDOWN || message == WM_SYSKEYDOWN;
          var isUp = message == WM_KEYUP || message == WM_SYSKEYUP;
          var isCtrlDown = isDown && (info.vkCode == 0x11 || info.vkCode == 0xA2 || info.vkCode == 0xA3);
          if ((isDown || isUp) && ctrlTap.Update(info.vkCode, isDown,
                isCtrlDown && IsForegroundElevated(), DateTime.UtcNow)) {
            ctrlEvent.Set();
          }
        }
      }

      return CallNextHookEx(hook, nCode, wParam, lParam);
    }

    /// <summary>高权限窗口消失 10 秒或主程序退出时结束辅助进程。</summary>
    private static void CheckLifetime(object state) {
      try {
        if (parent.HasExited) {
          PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
          return;
        }

        if (IsForegroundElevated()) {
          lastElevatedWindowTime = DateTime.UtcNow;
        } else if ((DateTime.UtcNow - lastElevatedWindowTime).TotalSeconds >= 10) {
          PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        }
      } catch {
        PostThreadMessage(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
      }
    }

    private static bool IsForegroundElevated() {
      GetWindowThreadProcessId(GetForegroundWindow(), out var processId);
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

    private static bool SelfTest() {
      var detector = new CtrlTapDetector();
      var start = DateTime.UtcNow;
      return !detector.Update(0xA2, true, true, start) &&
             detector.Update(0xA2, false, true, start.AddMilliseconds(299)) &&
             !detector.Update(0xA2, true, true, start) &&
             !detector.Update(0x43, true, true, start.AddMilliseconds(20)) &&
             !detector.Update(0xA2, false, true, start.AddMilliseconds(40)) &&
             !detector.Update(0xA2, true, true, start) &&
             !detector.Update(0xA2, false, true, start.AddMilliseconds(301));
    }

    private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT {
      public uint vkCode;
      public uint scanCode;
      public uint flags;
      public uint time;
      public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG {
      public IntPtr hwnd;
      public uint message;
      public IntPtr wParam;
      public IntPtr lParam;
      public uint time;
      public int x;
      public int y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, HookProc callback, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG message, IntPtr window, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG message);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, out int information,
      int informationLength, out int returnLength);
  }

  internal sealed class CtrlTapDetector {
    private DateTime downTime;
    private bool ctrlDown;
    private bool hasOtherKey;
    private bool isElevatedWindow;

    /// <summary>处理一个键盘事件，并返回它是否完成了一次有效 Ctrl 单击。</summary>
    internal bool Update(uint key, bool isDown, bool elevatedWindow, DateTime now) {
      var isCtrl = key == 0x11 || key == 0xA2 || key == 0xA3;
      if (isCtrl) {
        if (isDown && !ctrlDown) {
          ctrlDown = true;
          hasOtherKey = false;
          isElevatedWindow = elevatedWindow;
          downTime = now;
        } else if (!isDown && ctrlDown) {
          ctrlDown = false;
          return isElevatedWindow && !hasOtherKey && (now - downTime).TotalMilliseconds <= 300;
        }
      } else if (isDown && ctrlDown) {
        hasOtherKey = true;
      }

      return false;
    }
  }
}
