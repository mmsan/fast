using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace fast.sys {
  public class MouseHook {

 

    private GCHandle _gch;
    private IntPtr hHook;
    private const int WM_LBUTTONDOWN = 0x201;
    private const int WM_MOUSEMOVE = 0x0200;
    public const int WH_MOUSE_LL = 14;
    public Win32Api.HookProc hProc;



    public IntPtr SetHook() {
      if (hHook != IntPtr.Zero) {
        return hHook;
      }

      hProc = MouseHookProc;
      _gch = GCHandle.Alloc(hProc); // ⭐ 防止被GC回收
      hHook = Win32Api.SetWindowsHookEx(WH_MOUSE_LL, hProc, IntPtr.Zero, 0);
      return hHook;
    }

    public void UnHook() {
      if (hHook != IntPtr.Zero) {
        Win32Api.UnhookWindowsHookEx(hHook);
        hHook = IntPtr.Zero;
      }

      if (_gch.IsAllocated)
        _gch.Free();
    }

    /// <summary>处理鼠标通知, 将未拦截的事件传递给后续钩子.</summary>
    private IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam) {
      if (nCode < 0) {
        return Win32Api.CallNextHookEx(hHook, nCode, wParam, lParam);
      }

      if (MouseEvent != null) {
        if (MouseEvent.Invoke(nCode, wParam, lParam) != IntPtr.Zero) {
          return new IntPtr(1); // 结束消息 不再传递
        }
      }

      // 没有订阅鼠标移动时，不做任何额外工作。
      if (MouseMoveEvent != null && unchecked((int)wParam.ToInt64()) == WM_MOUSEMOVE) {
        Win32Api.MSLLHOOKSTRUCT hook =
          Marshal.PtrToStructure<Win32Api.MSLLHOOKSTRUCT>(lParam);

        if (MouseMoveEvent != null) {
          var e = new MouseEventArgs(MouseButtons.None, 0, hook.pt.x, hook.pt.y, 0);
           MouseMoveEvent(this, e);
        }
      }

      return Win32Api.CallNextHookEx(hHook, nCode, wParam, lParam);
    }

    public delegate void MouseMoveHandler(object sender, MouseEventArgs e);

    public event MouseMoveHandler MouseMoveEvent;

    public event Win32Api.HookProc MouseEvent;
  }


  public class Win32Api {
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
      public int x;
      public int y;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
      public POINT pt;
      public uint mouseData;
      public uint flags;
      public uint time;
      public UIntPtr dwExtraInfo;
    }

    public delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);

    //安装钩子
    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    public static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hInstance, int threadId);

    //卸载钩子
    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    public static extern bool UnhookWindowsHookEx(IntPtr idHook);

    //调用下一个钩子
    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    public static extern IntPtr CallNextHookEx(IntPtr idHook, int nCode, IntPtr wParam, IntPtr lParam);
  }
}
