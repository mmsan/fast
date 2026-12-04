using System;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using fast.sys;

// 需要引用 System.Windows.Forms

namespace fast.utils {
  public static class MonitorDpiHelper {
    /// <summary>Uses physical pixel coordinates on the current thread and restores its previous DPI context.</summary>
    internal sealed class PhysicalDpiScope : IDisposable {
      private readonly IntPtr previousContext;

      /// <summary>Disables per-monitor coordinate virtualization for one capture operation.</summary>
      public PhysicalDpiScope() {
        previousContext = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previousContext == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
      }

      /// <summary>Restores the calling thread without changing the application's DPI configuration.</summary>
      public void Dispose() {
        SetThreadDpiAwarenessContext(previousContext);
      }

      [DllImport("user32.dll", SetLastError = true)]
      private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    }

    // 定义 DpiType 枚举，用于 GetDpiForMonitor 函数
    public enum DpiType {
      Effective = 0, // 有效 DPI，考虑了缩放
      Angular = 1, // 角度 DPI
      Raw = 2 // 原始 DPI，不考虑缩放
    }

    // P/Invoke 声明 MonitorFromPoint 函数
    [DllImport("User32.dll")]
    private static extern IntPtr MonitorFromPoint([In] Point pt, [In] uint dwFlags);

    // P/Invoke 声明 GetDpiForMonitor 函数
    [DllImport("Shcore.dll")]
    private static extern int GetDpiForMonitor([In] IntPtr hmonitor, [In] DpiType dpiType, [Out] out uint dpiX,
      [Out] out uint dpiY);

    // MonitorFromPoint 的常量
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    /// <summary>
    /// 获取指定屏幕的原始 DPI。
    /// </summary>
    /// <param name="screen">要获取 DPI 的屏幕对象</param>
    /// <param name="dpiX">输出参数，屏幕的水平 DPI</param>
    /// <param name="dpiY">输出参数，屏幕的垂直 DPI</param>
    public static void GetRawDpiForScreen(Screen screen, out uint dpiX, out uint dpiY) {
      dpiX = 0;
      dpiY = 0;

      // 获取屏幕边界内的一个点
      Point pnt = new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1);

      // 获取该点所在显示器的句柄
      IntPtr monitorHandle = MonitorFromPoint(pnt, MONITOR_DEFAULTTONEAREST);


      if (monitorHandle != IntPtr.Zero) {
        // 调用 GetDpiForMonitor 获取原始 DPI
        GetDpiForMonitor(monitorHandle, DpiType.Raw, out dpiX, out dpiY);
      }
      custom(screen, ref dpiX, ref dpiY);
    }

    /// <summary>
    /// 获取指定屏幕的原始 DPI。
    /// </summary>
    /// <param name="screen">要获取 DPI 的屏幕对象</param>
    /// <param name="dpiX">输出参数，屏幕的水平 DPI</param>
    /// <param name="dpiY">输出参数，屏幕的垂直 DPI</param>
    public static void GetSysDpiForScreen(Screen screen, out uint dpiX, out uint dpiY) {
      dpiX = 0;
      dpiY = 0;




      // 获取屏幕边界内的一个点
      Point pnt = new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1);

      // 获取该点所在显示器的句柄
      IntPtr monitorHandle = MonitorFromPoint(pnt, MONITOR_DEFAULTTONEAREST);

      if (monitorHandle != IntPtr.Zero) {
        // 调用 GetDpiForMonitor 获取原始 DPI
        GetDpiForMonitor(monitorHandle, DpiType.Effective, out dpiX, out dpiY);
      }
      custom(screen, ref dpiX, ref dpiY);

    }

    // Browser DIPs use Windows effective DPI, never the model-specific physical override.
    internal static double GetEffectiveScaleForScreen(Screen screen) {
      var monitor = MonitorFromPoint(new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1), MONITOR_DEFAULTTONEAREST);
      return GetEffectiveScaleForMonitor(monitor);
    }

    /// <summary>Returns Windows scaling for a native display, defaulting to 100% on failure.</summary>
    internal static double GetEffectiveScaleForMonitor(IntPtr monitor) {
      uint x, y;
      return monitor != IntPtr.Zero && GetDpiForMonitor(monitor, DpiType.Effective, out x, out y) == 0 && x >= 96
        ? x / 96.0 : 1.0;
    }

    /// <summary>Reads the target window's awareness; unknown is never treated as per-monitor-aware.</summary>
    internal static int GetWindowAwareness(IntPtr hwnd) {
      try {
        var context = GetWindowDpiAwarenessContext(hwnd);
        return context == IntPtr.Zero ? -1 : GetAwarenessFromDpiAwarenessContext(context);
      } catch (EntryPointNotFoundException) {
        return -1;
      }
    }

    /// <summary>Reads Windows effective DPI without physical overrides or a guessed 100% fallback.</summary>
    internal static bool TryGetEffectiveDpiForScreen(Screen screen, out uint dpi) {
      dpi = 0;
      if (screen == null) return false;
      var monitor = MonitorFromPoint(new Point(screen.Bounds.Left + 1, screen.Bounds.Top + 1), MONITOR_DEFAULTTONEAREST);
      uint x, y;
      if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, DpiType.Effective, out x, out y) != 0 ||
          x != y || x < 48 || x > 960) return false;
      dpi = x;
      return true;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);

    private static void custom(Screen screen, ref uint dpiX, ref uint dpiY) {
      foreach (var e in MonitorControl.allMonitors()) {
        if (e.DeviceName == screen.DeviceName) {
          if (e.Model == "PD2705U") {
            dpiX = 163;
            dpiY = 163;
          }
        }
      }
    }
  }
}
