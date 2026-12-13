using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using fast.loader;
using fast.sys;
using fast.utils;
using ServiceStack.Common;
using ServiceStack.Text;
using static fast.sys.Win32Api;
using Keyboard = fast.utils.Keyboard;
using KeyEventArgs = System.Windows.Forms.KeyEventArgs;
using KeyEventHandler = System.Windows.Forms.KeyEventHandler;
using Mouse = fast.utils.Mouse;
using MouseEventArgs = System.Windows.Forms.MouseEventArgs;
using MouseEventHandler = System.Windows.Forms.MouseEventHandler;
using Point = System.Drawing.Point;

namespace fast {
  /// <summary>
  /// 键盘 鼠标 输入钩子
  /// </summary>
  class InputHook {
    #region init

    /// 声明一个hook对象
    /// </summary>
    static GlobalHook hook;

    private static MouseHook mh;
    static Thread hookThread;
    static bool hookThreadRunning;
    static readonly object manualInputOnlyWindowsLock = new object();
    static readonly HashSet<IntPtr> manualInputOnlyWindows = new HashSet<IntPtr>();

    /// <summary>阻止自动生成的键盘和鼠标输入操作指定窗口。</summary>
    public static void RequireManualInput(Window window) {
      if (window == null) throw new ArgumentNullException(nameof(window));

      var hwnd = IntPtr.Zero;
      void register() {
        hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        lock (manualInputOnlyWindowsLock) manualInputOnlyWindows.Add(hwnd);
      }

      window.SourceInitialized += (_, __) => register();
      window.Closed += (_, __) => {
        if (hwnd == IntPtr.Zero) return;
        lock (manualInputOnlyWindowsLock) manualInputOnlyWindows.Remove(hwnd);
      };
      register();
    }

    /// <summary>判断当前活动窗口是否拒绝自动生成的输入。</summary>
    internal static bool IsAutomatedInputBlocked() {
      var hwnd = WindowApi.GetForegroundWindow();
      if (hwnd == IntPtr.Zero) return false;
      lock (manualInputOnlyWindowsLock) return manualInputOnlyWindows.Contains(hwnd);
    }

    public static void Init() {
      if (hookThreadRunning) return;

      hookThreadRunning = true;

      hookThread = new Thread(() => {
        while (hookThreadRunning) {
          try {
            Init_();
            RunMessageLoop();
            break;
          } catch {
            Thread.Sleep(500);
          }
        }
      });

      hookThread.IsBackground = true;
      hookThread.Priority = ThreadPriority.AboveNormal;
      hookThread.SetApartmentState(ApartmentState.STA);
      hookThread.Start();
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG {
      public IntPtr hwnd;
      public uint message;
      public IntPtr wParam;
      public IntPtr lParam;
      public uint time;
      public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT {
      public int x;
      public int y;
    }

    [DllImport("user32.dll")]
    static extern sbyte GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    static extern IntPtr DispatchMessage([In] ref MSG lpmsg);

    static void RunMessageLoop() {
      MSG msg;
      while (GetMessage(out msg, IntPtr.Zero, 0, 0) != 0) {
        if (hook != null && hook.ProcessKeyboardReplay(msg.message, msg.wParam, msg.lParam)) {
          if (!hookThreadRunning) break;
          continue;
        }
        TranslateMessage(ref msg);
        DispatchMessage(ref msg);
      }
    }

    public static void Stop() {
      hookThreadRunning = false;

      mh?.UnHook();
      hook?.Stop();
      hook = null;

      if (hookThread != null && hookThread.IsAlive) {
        hookThread.Join(1000);
        hookThread = null;
      }
    }


    private static void Init_() {
      if (hook != null) {
        Stop();
      }

      //初始化钩子对象
      KeyboardMappingService.InitializeHooks();
      hook = new GlobalHook();

      hook.KeyDown += hook_KeyDown;
      //        hook.KeyPress += hook_KeyPress;
      hook.KeyUp += hook_KeyUp;
      //        hook.OnMouseActivity += hook_OnMouseActivity;

      mh = new MouseHook();
      var mouseHook = mh.SetHook();
      mh.MouseEvent += MouseHook;

      bool r = hook.Start();
      if (!r) {
        Log.Error(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "키보드 및 마우스 후크를 설치하지 못했습니다!", ["en"] = "Failed to install keyboard and mouse hooks!", ["zh-CN"] = "安装键盘鼠标钩子失败!",
          ["zh-TW"] = "安裝鍵盤與滑鼠掛鉤失敗!", ["es"] = "No se pudieron instalar los ganchos de teclado y ratón.",
          ["ja"] = "キーボードとマウスのフックを設定できませんでした。",
          ["de"] = "Tastatur- und Maushooks konnten nicht installiert werden.",
          ["fr"] = "Impossible d'installer les hooks du clavier et de la souris."
        }));
      }
    }

    private static Dictionary<string, bool> isPositionLast_ = new Dictionary<string, bool>();

    /// <summary>
    /// 🔔 false(一定准确) true(不一定准确)
    /// </summary>
    public static bool isPositionLast {
      get {
        var hwnd = WindowApi.GetForegroundWindow();
        var key = hwnd + WindowApi.GetTitle(hwnd);
        return !isPositionLast_.ContainsKey(key) || isPositionLast_[key];
      }
      set {
        var hwnd = WindowApi.GetForegroundWindow();
        isPositionLast_[hwnd + WindowApi.GetTitle(hwnd)] = value;
      }
    }

    public static DateTime timeLastLeftClick = DateTime.MinValue;
    static DateTime moveTime = DateTime.MinValue;
    public static DateTime leftDownTime = DateTime.MinValue;
    public static DateTime rightDownTime = DateTime.MinValue;
    public static DateTime leftUpTime = DateTime.MinValue;
    public static DateTime rightUpTime = DateTime.MinValue;
    private static bool _isAutoLast;

    public static bool isAutoLast {
      get => _isAutoLast;
      set {
        if (_isAutoLast && !value) {
          App.mainWindow.autoHwnd = IntPtr.Zero;
          F.RunUI(() => { App.stateBox.Hide(); });
        }

        _isAutoLast = value;
      }
    }

    #endregion

    #region mouse

    static DateTime lastTimeMouseRightHotkey = DateTime.MinValue;
    static DateTime lastTimeClickMsg = DateTime.MinValue;
    static Point mousePointRightDown;
    public static int xMouseLeft;
    public static int yMouseLeft;


    // 🔔 格式化成小写
    public static List<string> titlesRightClose = new List<string> {
      "已安装脚本",
      "扩展",
      "历史记录",
      "设置",
      "csdn",
      "51cto",
      ".pdf",
      "chrome 应用商店",
    };


    private static IntPtr MouseHook(int nCode, IntPtr wParam, IntPtr lParam) {
      var now = DateTime.Now;
      if (!F.isAutoInputting() && wParam.ToInt32() != 512) {
        lastInputTime = now;
      }

      if (MainWindow.isOverRest) {
        MainWindow.isOverRest = !MainWindow.isOverRest;
        TaskThread.resetWatch();
      }

      if (
        wParam.ToInt32() == 513 ||
        wParam.ToInt32() == 514 ||
        wParam.ToInt32() == 516 ||
        wParam.ToInt32() == 517
      ) {
        isAutoLast = false;
      }

      Win32Api.MSLLHOOKSTRUCT mouseInfo =
        Marshal.PtrToStructure<Win32Api.MSLLHOOKSTRUCT>(lParam);
      const uint LLMHF_INJECTED = 0x00000001;
      bool isManualInput = (mouseInfo.flags & LLMHF_INJECTED) == 0;
      if (!isManualInput && IsAutomatedInputBlocked()) return new IntPtr(1);
      if (wParam.ToInt32() is 513 or 516 or 519 or 523)
        tools.ChangedRegionOverlay.DismissOnClick();
      if (isManualInput) GlobalHook.AutoDotManualMouseActivity();
      if (isManualInput && (wParam.ToInt32() == 514 || wParam.ToInt32() == 517))
        GlobalHook.AutoDotManualClick();

        if (isManualInput) {
          F.setTimeManualInput();
        }
        else {
          F.setTimeAutoInput();
        }

        switch (wParam.ToInt32()) {
          case 512: // 移动
            moveTime = now;
            // 自动移动时 禁用手动移动
            if (isManualInput && CmdBeanHandler.isMouseLocked) {
              if (mouseInfo.pt.x != F.movePointAuto.X || mouseInfo.pt.y != F.movePointAuto.Y) {
                return new IntPtr(1);
              }
            }

            break;
          case 513: // 左键
            lastShiftValidDownTime = DateTime.MinValue;
            lastNotShiftDownTime = DateTime.Now;
            MainWindow.clearInputForCopy(true, true);
            leftDownTime = now;
            break;
          case 514: // 左键 释放
                    // isPositionLast = true (宽松)
                    // isPositionLast = false (严格)
            isPositionLast = true;
            MainWindow.clearInputForCopy(true, true);

            timeLastLeftClick = now;
            // 鼠标拖动选择
            if (leftDownTime < moveTime && now.Subtract(leftDownTime).TotalMilliseconds > 500) {
              isPositionLast = false;
            }

            // 双击
            if (leftUpTime >= moveTime && now.Subtract(timeLastLeftClick).TotalMilliseconds < 400) {
              isPositionLast = false;
            }


            // shift 辅助选择
            if ((int)Control.ModifierKeys == (int)Keys.Shift) {
              isPositionLast = false;
            }

            leftUpTime = now;
            xMouseLeft = mouseInfo.pt.x;
            yMouseLeft = mouseInfo.pt.y;


            // msgBox 不激活 单击
            if (isManualInput) {
              var hwnd = WindowApi.WindowFromPoint(new Point(xMouseLeft, yMouseLeft));
              // UI 忙于处理剪贴板时, 鼠标释放事件也必须立即继续传递.
              F.RunUIAsync(() => {
                if (DateTime.Now.Subtract(lastTimeClickMsg).TotalMilliseconds > 800 &&
                    MsgBox.allMsgBoxes.Any(v => new WindowInteropHelper(v).Handle == hwnd && !v.IsActive)) {
                  lastTimeClickMsg = DateTime.Now;
                  Runner.aThread = () => {
                    Thread.Sleep(20);
                    Mouse.Down(MouseButton.Left);
                    Mouse.Up(MouseButton.Left);
                  };
                }
              });
            }
            break;
          case 516: // 右键
            rightDownTime = now;
            var topProcess = WindowApi.GetProcessName(WindowApi.GetForegroundWindow()).ToLowerInvariant(); {
              mousePointRightDown = new Point(mouseInfo.pt.x, mouseInfo.pt.y);
              Dictionary<string, object> d = new() {
                ["x"] = mouseInfo.pt.x,
                ["y"] = mouseInfo.pt.y,
                ["hasCtrl"] = F.hasCtrl()
              };
              PublishRequest.of("clickRight", d.ToJson());
            }

            if (!MainWindow.isOffHotkey &&
                HotkeyCmd.mouseRightCmds.ContainsKey(topProcess) &&
                !CmdBeanHandler.isRunningHotkey &&
                !CmdBeanHandler.isRunningScriptWithoutHotkey
            ) {
              lastTimeMouseRightHotkey = DateTime.Now;
              Runner.aThread = () => {
                App.mainWindow.xFromMouseRight = mousePointRightDown.X;
                App.mainWindow.yFromMouseRight = mousePointRightDown.Y;
                HotkeyCmd.mouseRightCmds[topProcess].Run();
              };
              return new IntPtr(1); // 结束消息 不再传递
            }


            break;
          case 517: // 右键 释放
            rightUpTime = now;
            if (DateTime.Now.Subtract(lastTimeMouseRightHotkey).TotalMilliseconds < 800) {
              return new IntPtr(1);
            }

            break;
          case 523: // 拓展功能 按下
            InputKeys.Input("f18");
            return new IntPtr(1); // 结束消息 不再传递
          case 524: // 拓展功能 释放
            return new IntPtr(1); // 结束消息 不再传递
          default:

            break;
        }

      return IntPtr.Zero;
    }

    #endregion

    #region key

    public static bool IsClickShift() {
      if (lastShiftValidDownTime.Subtract(lastNotShiftDownTime).TotalMilliseconds > 800 &&
          DateTime.Now.Subtract(lastShiftValidDownTime).TotalMilliseconds < 900) {
        return true;
      }

      return false;
    }


    private static void Ctrl(KeyEventArgs e) {
      if (e.KeyCode == Keys.LControlKey && lastCtrlDownTime > lastNotCtrlDownTime) {
        if (DateTime.Now.Subtract(lastCtrlDownTime).TotalMilliseconds < 300) {
          RunCtrlAction();
        }

        lastNotCtrlDownTime = DateTime.Now;
      }
    }

    /// <summary>执行已经确认有效的单击 Ctrl 行为。</summary>
    public static void RunCtrlAction() {
      if (App.mainWindow?.IsSelectedCommandPending == true) return;
      var now = DateTime.Now;
      lastCtrlDownTime = now;
      F.RunUI(() => {
        if (App.mainWindow?.IsSelectedCommandPending == true) return;
        if (now.Subtract(lastClickCtrlTime).TotalMilliseconds < 300) {
          RunLastTopCmd();
        } else if (now.Subtract(lastClickCtrlTime).TotalMilliseconds > 300) {
          if (App.mainWindow != null && !App.mainWindow.IsVisible) {
            App.mainWindow.OpenSearchAll();
          } else if (App.mainWindow.CmdTextBox.Text.IsEmpty() &&
                     App.mainWindow.CurrentSearch != Search.Default()) {
            App.mainWindow.Open();
          } else if (App.mainWindow.SelectedCmd != null) {
            App.mainWindow.RunSelectedCmdFromNativeInput();
          } else if (!App.mainWindow.TryRunEnterCommand()) {
            MainWindow.timeHideFromCtrl = DateTime.Now;
            App.mainWindow.Hide();
          }
        }
      });

      lastClickCtrlTime = now;
      lastNotCtrlDownTime = now;
    }


    static DateTime lastDoubleShiftTime = DateTime.MinValue;

    private static void Shift(KeyEventArgs e) {
      if (!Settings.EnableShiftTapShortcuts) return;
      var now = DateTime.Now;
      if (now.Subtract(lastDoubleShiftTime).TotalMilliseconds < 500) {
        return;
      }

      if (DateTime.Now.Subtract(F.timeOpenShiftCmd).TotalMilliseconds < 300) return;

      if (e.KeyCode == Keys.LShiftKey &&
          lastShiftValidDownTime > lastNotShiftDownTime) {
        if (now.Subtract(lastShiftValidDownTime).TotalMilliseconds < 300) {
          if (F.isBrowser()) {
            if (now.Subtract(lastClickShiftTime).TotalMilliseconds < 300) {
              // 双击 Shift
              //            RunLastTopCmd();
              lastDoubleShiftTime = now;
            } else {
              if (now.Subtract(lastDoubleShiftTime).TotalMilliseconds > 300) {
                F.RunUI(() => {
                  // 单击 Shift
                  if (App.mainWindow.CmdTextBox.Text.IsEmpty()) {
                    // 指定查询
                    if (App.mainWindow.Placeholder == IconFont.linkedShapes) {
                      // 关闭
                      App.mainWindow.Placeholder = "";
                      App.mainWindow.Hide();
                    } else {
                      App.mainWindow.Open(App.mainWindow.LastNotDefaultSearch);
                    }
                  } else if (App.mainWindow.SelectedCmd != null) {
                    // 执行
                    App.mainWindow.RunSelectedCmdFromNativeInput();
                  }
                });
              }
            }
          } else {
            GlobalHook.lastOnlyShiftTime = now;
            GlobalHook.lastUDLRTime = now;
          }

          lastClickShiftTime = now;
        }
      }
    }

    private static void RunLastTopCmd() {
      if (App.LastWindowsProcessName != null &&
          App.mainWindow.lastCmdBeansOfTopProcessName.ContainsKey(App.LastWindowsProcessName)) {
        App.mainWindow.lastCmd = App.mainWindow.lastCmdBeansOfTopProcessName[App.LastWindowsProcessName];
        App.mainWindow.lastCmdBeansOfTopProcessName[App.LastWindowsProcessName].Run();
      }
    }


    public static DateTime lastAltDownTime = DateTime.MinValue;
    public static DateTime lastNotAltDownTime = DateTime.MinValue;

    public static DateTime lastCtrlDownTime = DateTime.MinValue;
    public static DateTime lastNotCtrlDownTime = DateTime.MinValue;

    public static DateTime lastShiftValidDownTime = DateTime.MinValue;
    public static DateTime lastShiftUpTime = DateTime.MinValue;
    public static DateTime lastNotShiftDownTime = DateTime.MinValue;
    public static DateTime lastShiftDownTime = DateTime.MinValue;


    public static DateTime lastCDownTime = DateTime.MinValue;
    public static DateTime lastVDownTime = DateTime.MinValue;
    public static DateTime lastXDownTime = DateTime.MinValue;
    public static DateTime lastInputTime = DateTime.Now;
    public static DateTime lastDownDownTime = DateTime.MinValue;
    public static DateTime lastRightDownTime = DateTime.MinValue;

    /// <summary>
    /// 键盘按下
    /// </summary>
    static void hook_KeyDown(object sender, KeyEventArgs e) {
      //      var text = "键盘按下, " + e.KeyData.ToString() + " 键码:" + e.KeyValue;
      //      Log.Show(text);
      var now = DateTime.Now;
      if (!F.isAutoInputting()) {
        lastInputTime = now;
      }

      if (MainWindow.isOverRest) {
        MainWindow.isOverRest = !MainWindow.isOverRest;
        TaskThread.resetWatch();
      }

      if (!F.isAutoInputting() && !F.isInputting && !CmdBeanHandler.isCmdRunning) {
        // ctrl
        if (e.KeyCode != Keys.LControlKey) {
          lastNotCtrlDownTime = now;
        } else if (e.KeyCode == Keys.LControlKey &&
                   (lastNotCtrlDownTime >= lastCtrlDownTime || lastCtrlDownTime == DateTime.MinValue)) {
          lastCtrlDownTime = now;
        }

        // alt
        if (e.KeyCode != Keys.LMenu) {
          lastNotAltDownTime = now;
        } else if (e.KeyCode == Keys.LMenu && lastNotAltDownTime >= lastAltDownTime) {
          lastAltDownTime = now;
        }
      }

      // C
      if (e.KeyCode == Keys.C) {
        lastCDownTime = now;
      }

      // V
      if (e.KeyCode == Keys.V) {
        lastVDownTime = now;
      }

      // X
      if (e.KeyCode == Keys.X) {
        lastXDownTime = now;
      }

      // down
      if (e.KeyCode == Keys.Down) {
        lastDownDownTime = now;
      }

      // right
      if (e.KeyCode == Keys.Right) {
        lastRightDownTime = now;
      }


      // ctrl+z 恢复上一次输入位置
      if (e.KeyCode == Keys.Z && Control.ModifierKeys == Keys.Control) {
        if (ShiftSpace.tabPositionsLast != null &&
            now.Subtract(CmdBeanHandler.lastPositionTime).TotalMilliseconds < 3000) {
          ShiftSpace.tabPositions = ShiftSpace.tabPositionsLast;
        }
      }


      // shift
      if (e.KeyCode == Keys.LShiftKey) {
        lastShiftDownTime = now;
      } else {
        lastNotShiftDownTime = now;
      }
    }

    public static DateTime lastClickCtrlTime = DateTime.MinValue;
    public static DateTime lastUpCtrlTime = DateTime.MinValue;
    public static DateTime lastUpShiftTime = DateTime.MinValue;
    public static DateTime lastClickShiftTime = DateTime.MinValue;
    public static DateTime lastClickAltTime = DateTime.MinValue;
    public static DateTime lastCtrlUpTime = DateTime.MinValue;


    public static DateTime lastHotkeyTime = DateTime.MinValue;

    public static DateTime timeCanShiftCmd = DateTime.MinValue;

    /// <summary>
    /// 键盘抬起
    /// </summary>
    static void hook_KeyUp(object sender, KeyEventArgs e) {
      if (DateTime.Now.Subtract(F.timeReleaseCtrl).TotalMilliseconds < 200) return;

      var now = DateTime.Now;
      if (!F.isAutoInputting()) {
        lastInputTime = now;
      }

      if (MainWindow.isOverRest) {
        MainWindow.isOverRest = !MainWindow.isOverRest;
        TaskThread.resetWatch();
      }

      lastNotAltDownTime = now;
      if (CmdBeanHandler.isCmdRunning) {
        return;
      }

      if (now.Subtract(lastHotkeyTime).TotalMilliseconds < 500) {
        lastCDownTime = DateTime.MinValue;
        return;
      }


      if (now.Subtract(lastAltDownTime).TotalMilliseconds > 500) {
        if (e.KeyCode == Keys.LShiftKey) {
          if (now.Subtract(lastUpShiftTime).TotalMilliseconds > 100 &&
              now.Subtract(GlobalHook.lastCtrlTime).TotalMilliseconds > 500) {
            lastUpShiftTime = now;
            Shift(e);
          }
        }

        if (e.KeyCode == Keys.LControlKey &&
            now.Subtract(lastUpCtrlTime).TotalMilliseconds > 100 &&
            now.Subtract(GlobalHook.lastShiftTime).TotalMilliseconds > 500) {
          lastUpCtrlTime = now;
          Ctrl(e);
        }
      }
    }


    public static DateTime pasteTime = DateTime.MinValue;

    /// <summary>
    /// 刚刚是否粘贴
    /// </summary>
    /// <returns></returns>
    public static bool isPaste() {
      var b = DateTime.Now.Subtract(lastCtrlDownTime).TotalMilliseconds < 1300 &&
              DateTime.Now.Subtract(lastVDownTime).TotalMilliseconds < 800 &&
              DateTime.Now.Subtract(lastShiftValidDownTime).TotalMilliseconds > 800;

      if (b) {
        pasteTime = lastVDownTime;
      }

      return b;
    }

    #endregion
  }
  

  #region struct

  [StructLayout(LayoutKind.Sequential)]
  public class POINT {
    public int x;
    public int y;
  }

  [StructLayout(LayoutKind.Sequential)]
  public class MouseHookStruct {
    public POINT pt;
    public int hwnd;
    public int wHitTestCode;
    public int dwExtraInfo;
  }

  [StructLayout(LayoutKind.Sequential)]
  public class KeyboardHookStruct {
    public int vkCode; //Specifies a virtual-key code. The code must be a value in the range 1 to 254.
    public int scanCode; // Specifies a hardware scan code for the key.
    public int flags; // Specifies the extended-key flag, event-injected flag, context code, and transition-state flag.
    public int time; // Specifies the time stamp for this message.
    public int dwExtraInfo; // Specifies extra information associated with the message.
  }

  #endregion

  public class GlobalHook : IDisposable {
    #region init

    public delegate int GlobalHookProc(int nCode, Int32 wParam, IntPtr lParam);


    public void Dispose() {
      Stop();
    }

    public event KeyEventHandler KeyDown;
    public event KeyPressEventHandler KeyPress;
    public event KeyEventHandler KeyUp;

    /// <summary>
    /// 定义键盘钩子句柄
    /// </summary>
    static IntPtr _hKeyboardHook = IntPtr.Zero;

    /// <summary>
    /// 键盘钩子常量(from Microsoft SDK  Winuser.h )
    /// </summary>
    public const int WH_KEYBOARD_LL = 13;


    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(
      int idHook,
      GlobalHookProc lpfn,
      IntPtr hInstance,
      uint threadId
    );

    /// <summary>
    /// 卸载钩子方法
    /// </summary>
    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    public static extern bool UnhookWindowsHookEx(IntPtr idHook);

    /// <summary>
    /// 使用这个函数钩信息传递给链中的下一个钩子过程。
    /// </summary>
    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    public static extern int CallNextHookEx(IntPtr idHook, int nCode, int wParam, IntPtr lParam);

    private GlobalHookProc _proc;

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);

    public bool Start() {
      if (_hKeyboardHook != IntPtr.Zero)
        return true;

      _proc = KeyboardHookProc;
      keyboardReplayThreadId = GetCurrentThreadId();
      keyboardReplayStopped = false;
      keyboardReplayStopSignal.Reset();

      _hKeyboardHook = SetWindowsHookEx(
        WH_KEYBOARD_LL,
        _proc,
        IntPtr.Zero,
        0
      );

      if (_hKeyboardHook == IntPtr.Zero)
        return false;

      autoDotForegroundHook = SetWinEventHook(3, 3, IntPtr.Zero, autoDotWinEvent, 0, 0, 0);
      autoDotFocusHook = SetWinEventHook(0x8005, 0x8005, IntPtr.Zero, autoDotWinEvent, 0, 0, 0);
      autoDot.Invalidate();
      return true;
    }

    public void Stop() {
      if (_hKeyboardHook == IntPtr.Zero)
        return;

      if (GetCurrentThreadId() == keyboardReplayThreadId) {
        StopKeyboardReplay();
        return;
      }
      if (!PostThreadMessage(keyboardReplayThreadId, KeyboardReplayMessage, IntPtr.Zero, new IntPtr(1)) ||
          !keyboardReplayStopSignal.Wait(1000)) {
        throw new InvalidOperationException("The keyboard replay thread did not stop in time.");
      }
    }


    [DllImport("user32")]
    public static extern int ToAscii(int uVirtKey,
      int uScanCode, // [in] Specifies the hardware scan code of the key to be translated. The high-order bit of this value is set if the key is up (not pressed).
      byte[] lpbKeyState, // [in] Pointer to a 256-byte array that contains the current keyboard state. Each element (byte) in the array contains the state of one key. If the high-order bit of a byte is set, the key is down (pressed). The low bit, if set, indicates that the key is toggled on. In this function, only the toggle bit of the CAPS LOCK key is relevant. The toggle state of the NUM LOCK and SCROLL LOCK keys is ignored.
      byte[] lpwTransKey, // [out] Pointer to the buffer that receives the translated character or characters.
      int fuState); // [in] Specifies whether a menu is active. This parameter must be 1 if a menu is active, or 0 otherwise.

    //The GetKeyboardState function copies the status of the 256 virtual keys to the specified buffer.
    [DllImport("user32")]
    public static extern int GetKeyboardState(byte[] pbKeyState);

    private const int WM_KEYDOWN = 0x100;
    private const int WM_KEYUP = 0x101;
    private const int WM_SYSKEYDOWN = 0x104;
    private const int WM_SYSKEYUP = 0x105;

    private static void OffPosition() {
      if (InputHook.isPositionLast) {
        F.Debounce(100, () => { InputHook.isPositionLast = false; });
      }
    }

    #endregion

    #region GlobalHook

    public static DateTime lastUDLRTime_ = DateTime.MinValue;
    public static bool isFromShiftF13lastUDLR;
    const int delayShift = 2000;

    /// <summary>
    /// 命令名字
    /// </summary>
    public static DateTime lastUDLRTime {
      get => lastUDLRTime_;
      set {
        lastUDLRTime_ = value;


        F.Debounce(20, () => {
          if (lastUDLRTime_ == DateTime.MinValue) {
            isFromShiftF13lastUDLR = false;
            if (App.stateBox.Visibility == Visibility.Visible) {
              F.RunUI(() => { App.stateBox.Hide(); });
            }
          } else {
            F.RunUI(() => {
              if (App.stateBox.Visibility != Visibility.Visible) {
                var mainWindowIsActive = App.mainWindow.IsActive;
                App.stateBox.Show();
                if (mainWindowIsActive) App.mainWindow.Activate();
                App.stateBox.MsgText.Text = IconFont.shipWheel;
              }

              if (lastUDLRTime_ == lastOnlyShiftTime) {
                App.stateBox.MsgText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
              } else {
                App.stateBox.MsgText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextMutedBrush");
              }

              F.Debounce(delayShift, () => {
                F.RunUI(() => {
                  if (isFromShiftF13lastUDLR) return;
                  App.stateBox.Hide();
                });
              });
            });
          }
        });
      }
    }

    public static DateTime lastShiftTabTime = DateTime.MinValue;
    public static DateTime lastCtrlTime = DateTime.MinValue;
    public static DateTime lastInputLetterTime = DateTime.MinValue; // 非组合键

    /// <summary>Checks the active Shift selection source against its own setting.</summary>
    private static bool IsShiftSelectionActive(DateTime now) {
      return isFromShiftF13lastUDLR
        ? Settings.EnableShiftF13Shortcuts && lastUDLRTime > DateTime.MinValue
        : Settings.EnableShiftTapShortcuts && now.Subtract(lastUDLRTime).TotalMilliseconds < delayShift;
    }

    public static DateTime lastCtrlDownTime = DateTime.MinValue;
    public static DateTime lastAltDownTime = DateTime.MinValue;
    public static DateTime lastCtrlUpTime = DateTime.MinValue;
    public static DateTime lastShiftTime = DateTime.MinValue;
    public static DateTime lastShiftUpTime = DateTime.MinValue;
    public static DateTime lastShiftDownTime = DateTime.MinValue;

    public static DateTime lastRCtrlDownTime = DateTime.MinValue;
    public static DateTime lastRCtrlUpTime = DateTime.MinValue;

    public static DateTime lastRShiftDownTime = DateTime.MinValue;
    public static DateTime lastRShiftUpTime = DateTime.MinValue;

    public static DateTime lastRAltDownTime = DateTime.MinValue;
    public static DateTime lastRAltUpTime = DateTime.MinValue;

    public static DateTime lastAltUpTime = DateTime.MinValue;
    public static DateTime lastOnlyShiftTime = DateTime.MinValue;
    public static DateTime lastContinueOnlyShiftTime = DateTime.MinValue;
    public static DateTime lastAltTime = DateTime.MinValue;
    public static DateTime lastPressF13Time = DateTime.MinValue;
    public static DateTime lastLastPressF13Time = DateTime.MinValue;
    public static DateTime lastCombKeyTime = DateTime.MinValue;
    public static DateTime lastCtrlCTime = DateTime.MinValue;
    public static DateTime lastCtrlXTime = DateTime.MinValue;
    public static Keys lastKeyAlone = Keys.F21;
    public static bool isCtrlDown = false;
    public static bool isAltDown = false;
    public static bool isShiftDown = false;
    public static bool isCtrlZLast = false;

    public static DateTime lastFDownTime = DateTime.MinValue;
    public static DateTime lastNotFDownTime = DateTime.MinValue;
    public static DateTime lastFUpTime = DateTime.MinValue;
    public static DateTime lastJDownTime = DateTime.MinValue;
    public static DateTime lastNotJDownTime = DateTime.MinValue;
    public static DateTime lastJUpTime = DateTime.MinValue;
    public static DateTime lastDotTime = DateTime.MinValue;
    public static DateTime timePressCtrl = DateTime.MinValue;
    public static bool isLongPressAltWin = false;
    short delayComb = 300;


    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT {
      public uint vkCode;
      public uint scanCode;
      public uint flags;
      public uint time;
      public IntPtr dwExtraInfo;
    }



    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;
    private const uint LLKHF_INJECTED = 0x10;

    private bool suppressFUp;
    private bool suppressJUp;
    private bool jZenActive;
    private bool replayedFDown;
    private KBDLLHOOKSTRUCT jDownInput;
    private Queue<(KBDLLHOOKSTRUCT Input, bool Manual)> pendingJReplay;
    private bool releasingPendingJ;

    private const uint KeyboardReplayMessage = 0x8001;
    private const int KeyboardReplayDelay = 50;
    private readonly Queue<(KBDLLHOOKSTRUCT Input, bool Manual)> keyboardReplay =
      new Queue<(KBDLLHOOKSTRUCT Input, bool Manual)>();
    private readonly ManualResetEventSlim keyboardReplayStopSignal = new ManualResetEventSlim();
    private System.Threading.Timer keyboardReplayTimer;
    private uint keyboardReplayThreadId;
    private int keyboardReplayVersion;
    private int keyboardReplayFailures;
    private bool keyboardReplayPaused;
    private bool keyboardReplayDraining;
    private bool keyboardReplayStopped;

    /// <summary>Runs a J direction chord and keeps Zen active until J is released.</summary>
    private bool TryRunJZen(Keys key) {
      var to = key switch {
        Keys.E => Channels.CtrlAltI,
        Keys.D => Channels.CtrlAltK,
        Keys.S => Channels.CtrlAltJ,
        Keys.F => Channels.CtrlAltL,
        _ => null
      };
      if (to == null) return false;
      autoDot.Invalidate(); // A real J direction chord is a shortcut, not typed suffix text.
      pendingJReplay = null;
      jZenActive = true;
      F.notAutoPressTime = DateTime.Now;
      Runner.aThread = () => { GrpcMessageBus.Publish(to, ""); };
      return true;
    }

    /// <summary>Starts one real delivery interval without blocking the keyboard hook.</summary>
    private void StartKeyboardReplayTimer() {
      keyboardReplayPaused = true;
      keyboardReplayTimer?.Dispose();
      var version = ++keyboardReplayVersion;
      keyboardReplayTimer = new System.Threading.Timer(_ => {
        if (!PostThreadMessage(keyboardReplayThreadId, KeyboardReplayMessage, new IntPtr(version), IntPtr.Zero)) {
          Log.ErrorOnlyLog("Unable to schedule buffered keyboard input.");
        }
      }, null, KeyboardReplayDelay, KeyboardReplayDelay);
    }

    /// <summary>Places a delivery interval after any already buffered leader input.</summary>
    private void PauseKeyboardReplay() {
      if (keyboardReplayPaused || keyboardReplayDraining || keyboardReplay.Count > 0) {
        // A zero virtual key is an internal pause marker, never a keyboard event.
        keyboardReplay.Enqueue((default, false));
      } else {
        StartKeyboardReplayTimer();
      }
    }

    /// <summary>Buffers an already processed edge while a preceding replay is waiting.</summary>
    private bool QueueKeyboardReplay(KBDLLHOOKSTRUCT input, bool manual) {
      if (!keyboardReplayStopped && pendingJReplay != null &&
          !(releasingPendingJ && !manual && input.vkCode == (uint)Keys.J)) {
        pendingJReplay.Enqueue((input, manual));
        return true;
      }
      if (keyboardReplayStopped || (!keyboardReplayPaused && !keyboardReplayDraining && keyboardReplay.Count == 0))
        return false;
      keyboardReplay.Enqueue((input, manual));
      return true;
    }

    /// <summary>Types the pending J on its physical release, then resumes its captured followers.</summary>
    private void ReleasePendingJReplay(KBDLLHOOKSTRUCT release) {
      var pending = pendingJReplay;
      var down = jDownInput;
      var wasReleasing = releasingPendingJ;
      releasingPendingJ = true;
      try {
        if (!InputHook.IsAutomatedInputBlocked()) {
          F.notAutoPressTime = DateTime.Now;
          var sent = Keyboard.TypeVirtualKey(Key.J);
          if (sent == 2) {
            PauseKeyboardReplay();
          } else {
            if (sent == 0) keyboardReplay.Enqueue((down, false));
            keyboardReplay.Enqueue((release, false));
            keyboardReplay.Enqueue((default, false));
          }
        }
      } finally {
        releasingPendingJ = wasReleasing;
        if (ReferenceEquals(pendingJReplay, pending)) pendingJReplay = null;
      }
      foreach (var input in pending) keyboardReplay.Enqueue(input);
      if (!keyboardReplayPaused && !keyboardReplayDraining) DrainKeyboardReplay();
    }

    /// <summary>Delivers buffered effects in order, retaining unsent input for bounded retries.</summary>
    private void DrainKeyboardReplay(bool stopping = false) {
      keyboardReplayDraining = true;
      try {
        while (keyboardReplay.Count > 0) {
          var next = keyboardReplay.Peek();
          if (next.Input.vkCode == 0) {
            keyboardReplay.Dequeue();
            if (!stopping) {
              StartKeyboardReplayTimer();
              return;
            }
            continue;
          }
          if (!Keyboard.ReplayInput(next.Input.vkCode, next.Input.scanCode, next.Input.flags, next.Manual)) {
            if (!stopping && ++keyboardReplayFailures < 3) {
              StartKeyboardReplayTimer();
              return;
            }
            Log.ErrorOnlyLog("Unable to replay buffered keyboard input; attempting remaining edges.");
            stopping = true;
          }
          keyboardReplay.Dequeue();
          keyboardReplayFailures = 0;
          if (!stopping && next.Manual && next.Input.vkCode >= (uint)Keys.A &&
              next.Input.vkCode <= (uint)Keys.Z && (next.Input.flags & 0x80) == 0) {
            StartKeyboardReplayTimer();
            return;
          }
        }
      } finally {
        keyboardReplayDraining = false;
      }
    }

    /// <summary>Handles timer and shutdown messages on the thread that owns the keyboard hook.</summary>
    internal bool ProcessKeyboardReplay(uint message, IntPtr version, IntPtr operation) {
      if (message != KeyboardReplayMessage) return false;
      if (operation == new IntPtr(1)) {
        StopKeyboardReplay();
      } else if (!keyboardReplayStopped && keyboardReplayPaused && version.ToInt64() == keyboardReplayVersion) {
        keyboardReplayPaused = false;
        keyboardReplayTimer?.Dispose();
        keyboardReplayTimer = null;
        DrainKeyboardReplay();
      }
      return true;
    }

    /// <summary>Flushes captured effects before removing their owning hook.</summary>
    private void StopKeyboardReplay() {
      autoDot.Invalidate();
      if (autoDotForegroundHook != IntPtr.Zero) UnhookWinEvent(autoDotForegroundHook);
      if (autoDotFocusHook != IntPtr.Zero) UnhookWinEvent(autoDotFocusHook);
      autoDotForegroundHook = autoDotFocusHook = IntPtr.Zero;
      try {
        if (pendingJReplay != null) {
          var release = jDownInput;
          release.flags |= 0x80;
          ReleasePendingJReplay(release);
        }
        keyboardReplayStopped = true;
        keyboardReplayPaused = false;
        keyboardReplayTimer?.Dispose();
        keyboardReplayTimer = null;
        DrainKeyboardReplay(true);
        UnhookWindowsHookEx(_hKeyboardHook);
        _hKeyboardHook = IntPtr.Zero;
        KeyboardHookMapping.ReleaseHeld();
      } finally {
        keyboardReplayStopSignal.Set();
      }
    }

    static List<object> direcktionList = new List<object> {
      161, 163,
      (int)Keys.PageUp, (int)Keys.PageDown, (int)Keys.W,
      (int)Keys.LControlKey, (int)Keys.LShiftKey, (int)Keys.RShiftKey, (int)Keys.LMenu,
      (int)Keys.I, (int)Keys.K, (int)Keys.J, (int)Keys.L,
      (int)Keys.Up, (int)Keys.Down, (int)Keys.Left, (int)Keys.Right,
      (int)Keys.Control, (int)Keys.Shift, (int)Keys.Alt
    };

    private const int VK_RWIN = 0x5C;
    private const int VK_RCONTROL = 0xA3;

    // Discontinuous input is independent of the legacy clipboard-copy buffer.
    private static readonly AutoDotState autoDot = new AutoDotState();
    private static long autoDotFocusGeneration;
    private static IntPtr autoDotForegroundHook;
    private static IntPtr autoDotFocusHook;
    private delegate void AutoDotWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int objectId, int childId, uint thread, uint time);
    private static readonly AutoDotWinEvent autoDotWinEvent = OnAutoDotWinEvent;

    [StructLayout(LayoutKind.Sequential)]
    private struct AutoDotGuiInfo {
      public uint Size, Flags;
      public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
      public int Left, Top, Right, Bottom;
    }
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint thread, ref AutoDotGuiInfo info);
    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, AutoDotWinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    private static long AutoDotNow() {
      return (long)(System.Diagnostics.Stopwatch.GetTimestamp() * (1000.0 / System.Diagnostics.Stopwatch.Frequency));
    }
    private static AutoDotTarget CaptureAutoDotTarget() {
      var foreground = WindowApi.GetForegroundWindow();
      uint process;
      var thread = GetWindowThreadProcessId(foreground, out process);
      var info = new AutoDotGuiInfo { Size = (uint)Marshal.SizeOf(typeof(AutoDotGuiInfo)) };
      if (foreground == IntPtr.Zero || thread == 0 || !GetGUIThreadInfo(thread, ref info) ||
          WindowApi.GetForegroundWindow() != foreground ||
          autoDotForegroundHook == IntPtr.Zero || autoDotFocusHook == IntPtr.Zero)
        return default(AutoDotTarget); // No reliable target observation: disable this heuristic only.
      return new AutoDotTarget(foreground, info.Focus, thread, Interlocked.Read(ref autoDotFocusGeneration));
    }
    private static void OnAutoDotWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int objectId, int childId, uint thread, uint time) {
      // Observe switches even when the user leaves and returns without typing. Focus events also
      // distinguish child controls sharing a foreground HWND (including accessibility child IDs).
      uint process;
      var foregroundThread = GetWindowThreadProcessId(WindowApi.GetForegroundWindow(), out process);
      if (evt == 3 || thread == foregroundThread) {
        if (evt != 3 && autoDot.AcceptPositioningFocus(CaptureAutoDotTarget())) return;
        Interlocked.Increment(ref autoDotFocusGeneration);
        autoDot.Invalidate();
      }
    }
    internal static long BeginAutoDotExecution(out string suffix) {
      return autoDot.Begin(CaptureAutoDotTarget(), AutoDotNow(), out suffix);
    }
    internal static IDisposable EnterAutoDotPositioning(long token) {
      return new AutoDotPositioningScope(token, autoDot.EnterPositioning(token, CaptureAutoDotTarget()));
    }
    private sealed class AutoDotPositioningScope : IDisposable {
      private readonly long token;
      private bool entered;
      internal AutoDotPositioningScope(long token, bool entered) { this.token = token; this.entered = entered; }
      public void Dispose() {
        if (!entered) return;
        entered = false;
        autoDot.ExitPositioning(token, CaptureAutoDotTarget());
      }
    }
    internal static void AutoDotManualMouseActivity() { autoDot.ManualMouseActivity(); }
    internal static bool IsAutoDotExecutionValid(long token) {
      return autoDot.IsExecutionValid(token, CaptureAutoDotTarget());
    }
    internal static void CompleteAutoDotExecution(long token, bool success) {
      autoDot.Complete(token, success, CaptureAutoDotTarget());
    }
    internal static void CancelAutoDotExecution(long token) { CompleteAutoDotExecution(token, false); }
    internal static void AutoDotManualClick() {
      if (F.hasCtrl() || F.hasShift() || F.hasAlt() || F.IsDown((int)Keys.LWin) || F.IsDown((int)Keys.RWin))
        autoDot.Invalidate();
      else autoDot.Start(CaptureAutoDotTarget());
    }

    private static void ObserveAutoDotPhysicalKey(Keys key, bool down) {
      autoDot.PhysicalKey(CaptureAutoDotTarget(), (int)key, down, F.hasCtrl(), F.hasShift(), F.hasAlt(),
        F.IsDown((int)Keys.LWin) || F.IsDown((int)Keys.RWin));
    }
    private static void ObserveAutoDotDeliveredKey(Keys key, bool down, bool manual) {
      autoDot.DeliveredKey(CaptureAutoDotTarget(), (int)key, down, manual,
        F.hasCtrl(), F.hasShift(), F.hasAlt(), F.IsDown((int)Keys.LWin) || F.IsDown((int)Keys.RWin), AutoDotNow());
    }

    /// <summary>Tracks delivered input so buffered command text matches literal F/J replay and its followers.</summary>
    private static bool HandleCopyInput(Keys vkCode, bool isDown, bool manualInput, bool? autoDotManualInput = null) {
      ObserveAutoDotDeliveredKey(vkCode, isDown, autoDotManualInput ?? manualInput);
      var now = DateTime.Now;
      var hasShift = F.hasShift();
      var hasCtrl = F.hasCtrl();
      var hasAlt = F.hasAlt();
      var isNotCtrlKey = vkCode != Keys.LControlKey &&
                         vkCode != Keys.LShiftKey &&
                         vkCode != Keys.LWin &&
                         vkCode != Keys.LMenu &&
                         vkCode != Keys.RControlKey &&
                         vkCode != Keys.RShiftKey &&
                         vkCode != Keys.RWin &&
                         vkCode != Keys.RMenu;

      if (!hasAlt && !hasCtrl && !hasShift) {
        lastKeyAlone = vkCode;
      }

      var hasCtrlShift = F.hasCtrlShift();
      var hasCombkey = F.hasCombkey();
      if (hasCombkey) {
        lastCombKeyTime = now;
      }

      bool isInputChar = false;
      var isMove = vkCode == Keys.Up ||
                   vkCode == Keys.Down ||
                   vkCode == Keys.Left ||
                   vkCode == Keys.Right ||
                   vkCode == Keys.Home ||
                   vkCode == Keys.End;
      if (
        ((hasCtrlShift || hasShift) && isMove) ||
        (hasCtrl && vkCode == Keys.A) ||
        (hasShift && vkCode == Keys.Home) ||
        (hasShift && vkCode == Keys.End) ||
        (hasShift && vkCode == Keys.PageUp) ||
        (hasCtrl && vkCode == Keys.W) ||
        (hasCtrlShift && vkCode == Keys.W) ||
        (hasShift && vkCode == Keys.F22) ||
        vkCode == Keys.F22 ||
        (hasShift && vkCode == Keys.PageDown)
      ) {
        OffPosition();
      } else if (isNotCtrlKey &&
                 vkCode != Keys.F24 &&
                 !MainWindow.isCtrCing &&
                 !(hasAlt && vkCode == Keys.Tab) &&
                 !(hasCtrl && vkCode == Keys.Tab)
      ) {
        // 有实质输入
        if ((hasCtrl && vkCode == Keys.V) ||
            vkCode == Keys.Back ||
            now.Subtract(lastCombKeyTime).TotalMilliseconds > 300) {
          InputHook.isPositionLast = true;
        }

        if (!hasCtrl && !hasAlt && !hasShift && vkCode != Keys.Enter) {
          lastInputLetterTime = DateTime.Now;
        } else if (isDown && vkCode != Keys.Space) {
          lastInputLetterTime = DateTime.MinValue;
        }

        if (manualInput && isDown) {
          // 手动输入
          if (!(hasCtrl && vkCode == Keys.Z) && DateTime.Now.Subtract(F.autoPressTime).TotalMilliseconds > 200) {
            App.mainWindow.canCtrlZ = false;
          }

          if (hasCtrl && vkCode == Keys.X) lastCtrlXTime = DateTime.Now;


          if (hasCtrl && vkCode == Keys.C) {
            lastCtrlCTime = DateTime.Now;
            if (F.canCtrlW && App.mainWindow.Visibility != Visibility.Visible) {
              if (MainWindow.inputForCopy.Length > 0 &&
                  now.Subtract(MainWindow.timeInputForCopy).TotalMilliseconds < 5000 &&
                  DateTime.Now.Subtract(InputHook.leftDownTime).TotalMilliseconds > 1300 &&
                  !string.IsNullOrWhiteSpace(MainWindow.inputForCopy.ToString())
              ) {
                var copyInputTime = MainWindow.timeInputForCopy;
                var copyWindow = WindowApi.GetForegroundWindow();
                Runner.aThread = () => { MainWindow.handleCopyCmd(copyWindow, copyInputTime); };
                return true;
              }
            }
          }

          if (!hasCombkey || hasShift) {
            // 输入字母 数值
            if (MainWindow.timeInputForCopy == DateTime.MinValue ||
                now.Subtract(MainWindow.timeInputForCopy).TotalMilliseconds < 5000) {
              string c = null;
              if (vkCode >= Keys.A && vkCode <= Keys.Z) {
                c = hasShift ? vkCode.ToString().ToUpper() : vkCode.ToString().ToLower();
              } else if (vkCode >= Keys.D0 && vkCode <= Keys.D9) {
                c = vkCode.ToString().Substring(1);
              } else if (vkCode == Keys.Space) {
                c = hasShift ? null : " ";
              } else if (vkCode == Keys.OemPeriod) {
                c = ".";
                lastDotTime = DateTime.Now;
              } else if (vkCode == Keys.OemMinus) {
                c = "-";
              } else if (vkCode == Keys.Back) {
                if (MainWindow.inputForCopy.Length > 0) {
                  isInputChar = true;
                  MainWindow.timeInputForCopy = now;
                  MainWindow.inputForCopy.Remove(MainWindow.inputForCopy.Length - 1, 1);
                } else {
                  MainWindow.clearInputForCopy(true);
                }
              }

              if (c != null) {
                isInputChar = true;
                MainWindow.timeInputForCopy = now;
                MainWindow.inputForCopy.Append(c);
              }
            }
          }
        }
      }


      if (isMove) {
        MainWindow.clearInputForCopy(manualInput && isDown, !isCtrlZLast, isNavigation: true);
      } else if (isNotCtrlKey && !isInputChar && isDown && vkCode != Keys.Back) {
        var isShiftSpace = (hasShift && vkCode == Keys.Space);
        MainWindow.clearInputForCopy(manualInput && isDown,
          (hasCtrl && vkCode == Keys.V) ||
          isShiftSpace, isShiftSpace
        );
      }


      if (manualInput && isDown && hasCombkey) {
        isCtrlZLast = vkCode == Keys.Z && hasCtrl;
      }

      return false;
    }

    private int KeyboardHookProc(int nCode, Int32 wParam, IntPtr lParam) {
      if (nCode < 0) return CallNextHookEx(_hKeyboardHook, nCode, wParam, lParam);
      var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
      if (Keyboard.TryGetReplayOrigin(info.flags, info.dwExtraInfo, out var replayManual)) {
        if ((!replayManual || Keyboard.IsLeaderReplay(info.dwExtraInfo)) && InputHook.IsAutomatedInputBlocked()) return 1;
        if (HandleCopyInput((Keys)info.vkCode, (info.flags & 0x80) == 0, replayManual)) return 1;
        return CallNextHookEx(_hKeyboardHook, nCode, wParam, lParam);
      }
      if ((info.flags & LLKHF_INJECTED) == 0)
        ObserveAutoDotPhysicalKey((Keys)info.vkCode, (info.flags & 0x80) == 0);
      if (KeyboardHookMapping.TryMap(info.vkCode, info.scanCode, info.flags, wParam)) return 1;
      bool isManual = (info.flags & LLKHF_INJECTED) == 0 ||
                      KeyboardHookMapping.IsOwnInput(info.flags, info.dwExtraInfo);
      if (!isManual && InputHook.IsAutomatedInputBlocked()) return 1;
        if (isManual) {
          F.setTimeManualInput();
          if (InputHook.IsAutomatedInputBlocked() &&
              (info.vkCode == (uint)Keys.F || info.vkCode == (uint)Keys.J)) {
            if ((info.flags & 0x80) != 0) {
              if (info.vkCode == (uint)Keys.F) {
                suppressFUp = replayedFDown = false;
                lastFUpTime = DateTime.Now;
              } else {
                suppressJUp = false;
                jZenActive = false;
                lastJUpTime = DateTime.Now;
                if (pendingJReplay != null) ReleasePendingJReplay(info);
              }
            }
            if (QueueKeyboardReplay(info, true)) return 1;
            return CallNextHookEx(_hKeyboardHook, nCode, wParam, lParam);
          }
        } else {
          F.setTimeAutoInput();
        }



      // it was ok and someone listens to events
      if ((nCode >= 0) && (KeyDown != null || KeyUp != null || KeyPress != null)) {
        KeyboardHookStruct kbh =
          (KeyboardHookStruct)Marshal.PtrToStructure(lParam,
            typeof(KeyboardHookStruct));
        Keys vkCode = (Keys)kbh.vkCode;
        if (vkCode == Keys.NoName || vkCode == Keys.None)
          return CallNextHookEx(_hKeyboardHook, nCode, wParam, lParam);
        var isDown = wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN;
        var isCharKey = (int)vkCode < 128;
        var now = DateTime.Now;

        var hasShift = F.hasShift();
        var hasCtrl = F.hasCtrl();
        var hasAlt = F.hasAlt();
        if (isDown && (info.flags & LLKHF_INJECTED) == 0 && vkCode == Keys.Space && hasShift && !hasCtrl && !hasAlt)
          InputTiming.BeginKey();

        if (!isDown &&
            vkCode != Keys.LControlKey &&
            vkCode != Keys.RControlKey &&
            App.mainWindow != null &&
            App.mainWindow.IsHotkeyLockedForCtrlK()) {
          App.mainWindow.RestoreHotkeysAfterCtrlK();
        }

        // raise KeyDown
        if (KeyDown != null && isDown) {
          var allowTemporaryShiftSelection = isManual && Settings.EnableShiftTapShortcuts && !isFromShiftF13lastUDLR;
          if (vkCode == Keys.LControlKey) {
            lastCtrlTime = now;
            lastCtrlDownTime = now;
            if (timePressCtrl == DateTime.MaxValue) {
              timePressCtrl = now;
            }


            if (allowTemporaryShiftSelection &&
                (now.Subtract(lastShiftTime).TotalMilliseconds < 300 ||
                 now.Subtract(lastUDLRTime).TotalMilliseconds < delayShift)) {
              lastUDLRTime = now;
            }

            if (allowTemporaryShiftSelection && now.Subtract(lastShiftTime).TotalMilliseconds < 300 &&
                now.Subtract(lastAltTime).TotalMilliseconds < 300) {
              lastUDLRTime = DateTime.MinValue;
            }
          } else if (vkCode == Keys.LShiftKey) {
            lastShiftTime = now;
            lastShiftDownTime = now;

            if (allowTemporaryShiftSelection && now.Subtract(lastCtrlTime).TotalMilliseconds < 300) {
              isFromShiftF13lastUDLR = false;
              lastUDLRTime = now;
            }

            if (allowTemporaryShiftSelection && now.Subtract(lastCtrlTime).TotalMilliseconds < 300 &&
                now.Subtract(lastAltTime).TotalMilliseconds < 300) {
              lastUDLRTime = DateTime.MinValue;
            }
          } else if (vkCode == Keys.RControlKey) {
            lastRCtrlDownTime = now;
          } else if (vkCode == Keys.RShiftKey) {
            lastRShiftDownTime = now;
          } else if (vkCode == Keys.RMenu) {
            lastRAltDownTime = now;
          } else if (vkCode == Keys.LMenu) {
            lastAltTime = now;
            lastAltDownTime = now;
            if (allowTemporaryShiftSelection && now.Subtract(lastShiftTime).TotalMilliseconds < 300 &&
                now.Subtract(lastCtrlTime).TotalMilliseconds < 300) {
              lastUDLRTime = DateTime.MinValue;
            }
          } else if (vkCode == Keys.F24) {
            lastLastPressF13Time = lastPressF13Time;
            lastPressF13Time = now;
          }
        }

        if (!isDown && vkCode == Keys.K && hasCtrl && !hasShift && !hasAlt) {
          // 判断当前窗口是否注册了 Ctrl+K（仅 Ctrl 修饰，不含 Shift/Alt）。
          bool hasCtrlK = App.mainWindow != null && App.mainWindow.IsCtrlKHotkeyRegistered();
          if (!hasCtrlK) {
            App.mainWindow.LockHotkeysForCtrlK();
          }
        }

        if (vkCode == Keys.RControlKey) {
          lastRCtrlDownTime = now;
          if (isDown) {
            lastRCtrlDownTime = now;
          } else {
            lastRCtrlUpTime = now;
          }
        } else if (vkCode == Keys.RShiftKey) {
          if (isDown) {
            lastRShiftDownTime = now;
          } else {
            lastRShiftUpTime = now;
          }
        } else if (vkCode == Keys.RMenu) {
          if (isDown) {
            lastRAltDownTime = now;
          } else {
            lastRAltUpTime = now;
          }
        }
        

        // cmd [[xx]]: enter ➞ tab
        var topWindowHwnd = WindowApi.GetForegroundWindow();
        var topWindowTitle = F.simpleWindowTitle(WindowApi.GetTitle(topWindowHwnd));
        if (vkCode == Keys.Enter &&
            F.isTerminal() && !F.isWindowsTerminal() &&
            ShiftSpace.tabPositions != null &&
            topWindowHwnd != IntPtr.Zero &&
            ShiftSpace.tabPositions.ContainsKey(topWindowTitle) &&
            ShiftSpace.tabPositions[topWindowTitle].Count > 0) {
          Keyboard.Press(Key.Tab);
          Keyboard.Release(Key.Tab);
          return 1;
        }



        // 重启 ctrl + rightAlt (映射为 F23)
        if (hasCtrl && vkCode == Keys.F23) {
          using (var db = F.GetDbClient()) {
            db.Set(
              "__willOpenFast",
              DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
              TimeSpan.FromSeconds(15)
            );
          }

          F.Restart();
          return 1;
        }



        // 寂寞的 ctrl c
        if (!App.mainWindow.isCtrlCing && vkCode == Keys.C && hasCtrl && !hasShift && !hasAlt && isDown) {
          F.Debounce(600, () => {
            if (MainWindow.timeClicpChanged < now) {
              PublishRequest.of("ctrlCNone");
            }
          });
        }

        // F J ➞ 辅助键
        // Replayed key pairs must reach the IME without entering the chord logic again.
        if (isManual && isDown && ((vkCode == Keys.F && suppressFUp) || (vkCode == Keys.J && suppressJUp)))
          return 1;
        if (Settings.EnableFJShortcuts && (isCharKey || vkCode == Keys.Oem1) && isManual) {
          // A direction released before its held J confirms an early Zen chord.
          if (!isDown && suppressJUp && pendingJReplay != null && pendingJReplay.Count > 0 &&
              !InputHook.IsAutomatedInputBlocked() &&
              pendingJReplay.All(input => input.Manual && input.Input.vkCode == info.vkCode &&
                                         (input.Input.flags & 0x80) == 0) && TryRunJZen(vkCode))
            return 1;
          if (isDown) {
            // f + ikjl ➞ up down left right
            if (lastFDownTime > lastFUpTime) {
              if (now.Subtract(lastFDownTime).TotalMilliseconds >= delayComb) {
                autoDot.Invalidate(); // Real F leader chords interrupt discontinuous input.
                if (vkCode == Keys.I) {
                  Keyboard.Press(Key.Up);
                  Keyboard.Release(Key.Up);
                  return 1;
                }

                if (vkCode == Keys.K) {
                  Keyboard.Press(Key.Down);
                  Keyboard.Release(Key.Down);
                  return 1;
                }

                if (vkCode == Keys.J) {
                  Keyboard.Press(Key.Left);
                  Keyboard.Release(Key.Left);
                  return 1;
                }

                if (vkCode == Keys.L) {
                  Keyboard.Press(Key.Right);
                  Keyboard.Release(Key.Right);
                  return 1;
                }

                if (vkCode == Keys.Y) {
                  Keyboard.Press(Key.Home);
                  Keyboard.Release(Key.Home);
                  return 1;
                }

                if (vkCode == Keys.H) {
                  Keyboard.Press(Key.End);
                  Keyboard.Release(Key.End);
                  return 1;
                }

                if (vkCode == Keys.P) {
                  Keyboard.Press(Key.PageUp);
                  Keyboard.Release(Key.PageUp);
                  return 1;
                }

                if (vkCode == Keys.Oem1) {
                  Keyboard.Press(Key.PageDown);
                  Keyboard.Release(Key.PageDown);
                  return 1;
                }
              } else {
                if (vkCode != Keys.F) {
                  lastFUpTime = DateTime.Now;
                  F.notAutoPressTime = DateTime.Now;
                  replayedFDown = true;
                  if (vkCode >= Keys.A && vkCode <= Keys.Z && vkCode != Keys.J &&
                      !InputHook.IsAutomatedInputBlocked()) {
                    lastNotFDownTime = lastNotJDownTime = now;
                    if (Keyboard.SendVirtualKey(Key.F, true)) {
                      PauseKeyboardReplay();
                      keyboardReplay.Enqueue((info, true));
                      return 1;
                    }
                    replayedFDown = false;
                  } else {
                    Keyboard.SendVirtualKey(Key.F, true);
                  }
                }
              }
            }

            // j + edsf ➞ 禅模式: up down left right
            if (lastJDownTime > lastJUpTime || jZenActive) {
              if (jZenActive || now.Subtract(lastJDownTime).TotalMilliseconds >= delayComb) {
                if (TryRunJZen(vkCode)) return 1;
              } else {
                if (vkCode != Keys.J) {
                  lastJUpTime = DateTime.Now;
                  F.notAutoPressTime = DateTime.Now;
                  pendingJReplay = new Queue<(KBDLLHOOKSTRUCT Input, bool Manual)>();
                  if (vkCode >= Keys.A && vkCode <= Keys.Z) {
                    lastNotFDownTime = lastNotJDownTime = now;
                    pendingJReplay.Enqueue((info, true));
                    return 1;
                  }
                }
              }
            }
          }

          if (!(lastCtrlDownTime > lastCtrlUpTime ||
                lastShiftDownTime > lastShiftUpTime ||
                lastAltDownTime > lastAltUpTime ||
                lastRCtrlDownTime > lastRCtrlUpTime ||
                lastRShiftDownTime > lastRShiftUpTime ||
                lastRAltDownTime > lastRAltUpTime)) {
            // f + ...
            if (isDown && vkCode != Keys.F) lastNotFDownTime = DateTime.Now;
            if (isDown && vkCode == Keys.F && pendingJReplay == null && !IsShiftSelectionActive(now)) {
              lastFDownTime = now;
              suppressFUp = true;
              return 1;
            }

            // j + ...
            if (isDown && vkCode != Keys.J) lastNotJDownTime = DateTime.Now;
            if (isDown && vkCode == Keys.J) {
              lastJDownTime = now;
              jDownInput = info;
              suppressJUp = true;
              jZenActive = false;
              return 1;
            }
          }
        }

        // Match every intercepted physical F/J down with an intercepted up, including modifier changes.
        if (isManual && !isDown && vkCode == Keys.F && suppressFUp) {
          suppressFUp = false;
          if (replayedFDown) {
            replayedFDown = false;
            Keyboard.SendVirtualKey(Key.F, false);
          } else if (!hasCtrl && !hasShift && !hasAlt &&
                     now.Subtract(lastFDownTime).TotalMilliseconds < delayComb &&
                     lastFDownTime > lastNotFDownTime) {
            F.notAutoPressTime = now;
            var sent = Keyboard.TypeVirtualKey(Key.F);
            if (sent == 1) Keyboard.SendVirtualKey(Key.F, false);
            if (sent > 0) PauseKeyboardReplay();
          }
          lastFUpTime = now;
          return 1;
        }
        if (isManual && !isDown && vkCode == Keys.J && suppressJUp) {
          suppressJUp = false;
          var wasZen = jZenActive;
          jZenActive = false;
          if (pendingJReplay != null) {
            ReleasePendingJReplay(info);
          } else if (!wasZen && !hasCtrl && !hasShift && !hasAlt &&
                     now.Subtract(lastJDownTime).TotalMilliseconds < delayComb &&
                     lastJDownTime > lastNotJDownTime) {
            F.notAutoPressTime = now;
            var sent = Keyboard.TypeVirtualKey(Key.J);
            if (sent == 1) Keyboard.SendVirtualKey(Key.J, false);
            if (sent > 0) PauseKeyboardReplay();
          }
          lastJUpTime = now;
          return 1;
        }

        // raise KeyUp
        if (KeyUp != null && (wParam == WM_KEYUP || wParam == WM_SYSKEYUP)) {
          Keys keyData = vkCode;
          KeyEventArgs e = new KeyEventArgs(keyData);
          KeyUp(this, e);
          var isReleaseAuto = DateTime.Now.Subtract(F.timeReleaseCtrl).TotalMilliseconds < 80;
          if (vkCode == Keys.LControlKey) {
            if (!isReleaseAuto || lastCtrlDownTime > lastCtrlUpTime) {
              lastCtrlUpTime = now;
            }

            CmdBeanHandler.isPressCtrl = false;
          } else if (vkCode == Keys.LShiftKey) {
            if (!isReleaseAuto || lastShiftDownTime > lastShiftUpTime) {
              lastShiftUpTime = now;
            }

            CmdBeanHandler.isPressShift = false;
          } else if (vkCode == Keys.LMenu || lastAltDownTime > lastAltUpTime) {
            if (!isReleaseAuto) {
              lastAltUpTime = now;
            }

            CmdBeanHandler.isPressAlt = false;
          }
        }

        if (pendingJReplay == null && !keyboardReplayPaused && !keyboardReplayDraining && keyboardReplay.Count == 0 &&
            HandleCopyInput(vkCode, isDown, !F.isAutoInputting(), isManual)) return 1;

        // ctrlZ In
        if (hasCtrl && vkCode == Keys.Z && !F.isWindowsTerminal() &&
            now.Subtract(MainWindow.lastShiftSpaceTime).TotalMilliseconds < 15000 &&
            App.mainWindow.canCtrlZ &&
            Regex.Replace(MainWindow.lastShiftSpaceTitle, @"\*", "") ==
            Regex.Replace(WindowApi.GetTitle(WindowApi.GetForegroundWindow()), @"\*", "")
        ) {
          App.mainWindow.ctrlZ();
          return 1;
        }

        if (hasShift && vkCode == Keys.Tab) {
          lastShiftTabTime = now;
        }

        if (isManual && isDown && vkCode == Keys.Escape && !hasCtrl && !hasShift && !hasAlt &&
            isFromShiftF13lastUDLR && lastUDLRTime != DateTime.MinValue) {
          lastOnlyShiftTime = lastContinueOnlyShiftTime = DateTime.MinValue;
          lastUDLRTime = lastCtrlTime = lastShiftTime = DateTime.MinValue;
        }

        // fast.exe 
        if (KeyDown != null && App.mainWindow.Visibility == Visibility.Visible) {
          // F5
          if (vkCode == Keys.F5) {
            if (isDown) CmdBeanHandler.RequestRefreshCmds();
            return 1;
          }

          // Esc
          if (isDown && vkCode == Keys.Escape && Control.ModifierKeys == Keys.None &&
              !F.IsDown((int)Keys.LWin) && !F.IsDown((int)Keys.RWin)) {
            F.Debounce(CmdBeanHandler.ClearInfosAndPositions);
            return 1;
          }
        }


        // raise KeyDown
        if (KeyDown != null && isDown) {
          Keys keyData = vkCode;
          KeyEventArgs e = new KeyEventArgs(keyData);
          KeyDown(this, e);

          var isUDLR = IsShiftSelectionActive(now);
          bool isUDLRFromOnlyShift = isUDLR && (lastUDLRTime == lastOnlyShiftTime || isFromShiftF13lastUDLR);


          if (isUDLRFromOnlyShift && (
              now.Subtract(lastUDLRTime).TotalMilliseconds < 50 || (
                Control.ModifierKeys != Keys.Control &&
                Control.ModifierKeys != Keys.Shift)
            )) { // left
            bool has = false;
            var to = "";
            if (vkCode == Keys.E) {
              has = true;
              to = Channels.CtrlAltI;
            } else if (vkCode == Keys.D) {
              has = true;
              to = Channels.CtrlAltK;
            } else if (vkCode == Keys.S) {
              has = true;
              to = Channels.CtrlAltJ;
            } else if (vkCode == Keys.F) {
              has = true;
              to = Channels.CtrlAltL;
            }

            if (has) {
              GrpcMessageBus.Publish(to, "");

              lastUDLRTime = now;
              lastOnlyShiftTime = now;
              lastContinueOnlyShiftTime = now;
              return 1;
            }
          }

          if (isUDLR && (vkCode == Keys.E || vkCode == Keys.D || vkCode == Keys.S || vkCode == Keys.F)) {
            lastUDLRTime = now;
            return 1;
          }

          // if (isUDLR) { // right
          //   bool has = false;
          //   if (vkCode == Keys.I) {
          //     has = true;
          //     Keyboard.Press(Key.Up);
          //     Keyboard.Release(Key.Up);
          //   }
          //
          //   if (vkCode == Keys.K) {
          //     has = true;
          //     Keyboard.Press(Key.Down);
          //     Keyboard.Release(Key.Down);
          //   }
          //
          //   if (vkCode == Keys.J) {
          //     has = true;
          //     Keyboard.Press(Key.Left);
          //     Keyboard.Release(Key.Left);
          //   }
          //
          //   if (vkCode == Keys.L) {
          //     has = true;
          //     Keyboard.Press(Key.Right);
          //     Keyboard.Release(Key.Right);
          //   }
          //
          //   if (vkCode == Keys.U) {
          //     has = true;
          //     Keyboard.Press(Key.PageUp);
          //     Keyboard.Release(Key.PageUp);
          //   }
          //
          //   if (vkCode == Keys.O) {
          //     has = true;
          //     Keyboard.Press(Key.PageDown);
          //     Keyboard.Release(Key.PageDown);
          //   }
          //
          //   if (vkCode == Keys.H) {
          //     has = true;
          //     Keyboard.Press(Key.LeftCtrl);
          //     Keyboard.Press(Key.W);
          //     Keyboard.Release(Key.W);
          //     Keyboard.Release(Key.LeftCtrl);
          //   }
          //
          //   if (vkCode == Keys.Y) {
          //     has = true;
          //     Keyboard.Press(Key.LeftCtrl);
          //     Keyboard.Press(Key.LeftShift);
          //     Keyboard.Press(Key.W);
          //     Keyboard.Release(Key.W);
          //     Keyboard.Release(Key.LeftShift);
          //     Keyboard.Release(Key.LeftCtrl);
          //   }
          //
          //   if (has) {
          //     if (isUDLRFromOnlyShift) {
          //       lastContinueOnlyShiftTime = now;
          //       lastOnlyShiftTime = now;
          //     }
          //
          //     lastUDLRTime = now;
          //     return 1;
          //   }
          // }



          var isOnlyShift = now.Subtract(lastContinueOnlyShiftTime).TotalMilliseconds < delayShift;
          if ((
                !isOnlyShift && !direcktionList.Contains(vkCode)
              ) ||
              (!isOnlyShift &&
               lastCtrlUpTime > lastCtrlTime &&
               lastShiftUpTime > lastShiftTime &&
               !direcktionList.Contains(vkCode))) {
            if (vkCode == Keys.LShiftKey || vkCode == Keys.RShiftKey) {
            } else {
              lastUDLRTime = DateTime.MinValue;
              lastCtrlTime = DateTime.MinValue;
              lastShiftTime = DateTime.MinValue;
            }
          }

          if (vkCode == Keys.LShiftKey) {
            if (InputHook.lastShiftValidDownTime < InputHook.lastShiftUpTime) {
              InputHook.lastShiftValidDownTime = now;
            }
          }
        }

        if (lastUDLRTime != DateTime.MinValue && (
          (!hasShift && DateTime.Now.Subtract(lastUDLRTime).TotalMilliseconds > 300 &&
           (vkCode == Keys.Left || vkCode == Keys.Right)) ||
          vkCode == Keys.Back ||
          vkCode == Keys.Delete)) {
          lastCtrlTime = DateTime.MinValue;
          lastShiftTime = DateTime.MinValue;
        }

        if (KeyPress != null && isDown) {
          byte[] keyState = new byte[256];
          GetKeyboardState(keyState);
          byte[] inBuffer = new byte[2];
          if (ToAscii((int)vkCode,
            kbh.scanCode,
            keyState,
            inBuffer,
            kbh.flags) == 1) {
            KeyPressEventArgs e = new KeyPressEventArgs((char)inBuffer[0]);
            KeyPress(this, e);
          }
        }

        // These flags describe keys physically held by the user, not injected shortcut keys.
        if (isDown) {
          if (isManual) {
            if (vkCode == Keys.LControlKey) isCtrlDown = true;
            else if (vkCode == Keys.LShiftKey) isShiftDown = true;
            else if (vkCode == Keys.LMenu) isAltDown = true;
          }
        } else {
          if (vkCode == Keys.LShiftKey) InputHook.lastShiftUpTime = now;
          if (isManual) {
            if (vkCode == Keys.LControlKey) isCtrlDown = false;
            else if (vkCode == Keys.LShiftKey) isShiftDown = false;
            else if (vkCode == Keys.LMenu) isAltDown = false;
          }
        }
      }


      // Forward allowed events so IME and other keyboard hooks can process replayed keys too.
      if (QueueKeyboardReplay(info, isManual)) return 1;
      return CallNextHookEx(_hKeyboardHook, nCode, wParam, lParam);
    }

    #endregion
  }
}
