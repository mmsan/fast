using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Interop;
using fast;

namespace fast.sys {
  public static class HotKey {
    /// <summary>Indicates whether global hotkey registration is allowed in the current runtime mode.</summary>
    internal static bool CanRegisterInCurrentMode => true;

    public delegate void MHandler(int keyId);
    private static int nextId;
    private static readonly System.Collections.Generic.Dictionary<int, Tuple<IntPtr, MHandler>> Registered =
      new System.Collections.Generic.Dictionary<int, Tuple<IntPtr, MHandler>>();
    private static readonly System.Collections.Generic.HashSet<HwndSource> Sources =
      new System.Collections.Generic.HashSet<HwndSource>();

    /// <summary>Registers a broker-owned WPF hotkey and reports conflicts as a zero registration ID.</summary>
    public static int Register(Window window, HotKeySource.KeyModifiers keyModifiers, Keys key, MHandler handler) {
      return Register(window, (uint)keyModifiers, key, handler);
    }

    /// <summary>Registers one key without retrying a conflicting chord under unrelated IDs.</summary>
    public static int Register(Window window, uint keyModifiers, Keys key, MHandler handler, int layer = 5,
      IEnumerable<string> sourceFiles = null) {
      return Register(PresentationSource.FromVisual(window) as HwndSource, keyModifiers, key, handler, sourceFiles: sourceFiles);
    }

    /// <summary>Registers a broker-owned WinForms hotkey.</summary>
    public static int Register(Form form, HotKeySource.KeyModifiers keyModifiers, Keys key, MHandler handler) {
      return Register(HwndSource.FromHwnd(form.Handle), (uint)keyModifiers, key, handler);
    }

    /// <summary>Owns native registration, callback identity, and one hook per window.</summary>
    private static int Register(HwndSource source,uint modifiers,Keys key,MHandler handler,IEnumerable<string> sourceFiles = null) {
      if ((!CanRegisterInCurrentMode) || source == null || handler == null) return 0;
      var handle = source.Handle;
      for (var attempt = 0; attempt < 0xBFFF; attempt++) {
        nextId = nextId >= 0xBFFF ? 1 : nextId + 1;
        if (Registered.ContainsKey(nextId)) continue;
        if (!HotKeySource.RegisterHotKey(handle, nextId, modifiers, (int)key)) {
          var error = Marshal.GetLastWin32Error();
          var message = RegistrationErrorMessage(modifiers, key, error);
          if (sourceFiles != null) {
            foreach (var file in sourceFiles) {
              var link = SourceLink(file);
              if (link.Length != 0) message += "\n  " + link;
            }
          }
          Log.Error(message);
          return 0;
        }
        Registered.Add(nextId, Tuple.Create(handle, handler));
        if (Sources.Add(source)) {
          source.AddHook(MainWindowProc);
          source.Disposed += (sender, args) => {
            Sources.Remove(source);
            var remove = new System.Collections.Generic.List<int>();
            foreach (var pair in Registered) if (pair.Value.Item1 == handle) remove.Add(pair.Key);
            foreach (var id in remove) Registered.Remove(id);
          };
        }
        return nextId;
      }
      Log.Error("Hotkey registration capacity exceeded.");
      return 0;
    }

    /// <summary>Explains known Windows shortcuts without attributing other registration conflicts to a specific owner.</summary>
    private static string RegistrationErrorMessage(uint modifiers, Keys key, int error) {
      var chord = FormatChord(modifiers, key);
      if (error != 1409) return string.Format(I18n.T("Could not register hotkey {0}"), chord);
      if (modifiers == (uint)(HotKeySource.KeyModifiers.Ctrl | HotKeySource.KeyModifiers.Win) &&
          (key == Keys.Left || key == Keys.Right))
        return string.Format(I18n.T("Cannot register hotkey {0}: Windows reserves this key combination for switching virtual desktops. Choose another hotkey."), chord);
      return string.Format(I18n.T("Cannot register hotkey {0}: this key combination is already in use. Choose another hotkey."), chord);
    }

    /// <summary>Formats a native hotkey chord for user-facing messages.</summary>
    private static string FormatChord(uint modifiers, Keys key) {
      var parts = new List<string>();
      if ((modifiers & (uint)HotKeySource.KeyModifiers.Ctrl) != 0) parts.Add("Ctrl");
      if ((modifiers & (uint)HotKeySource.KeyModifiers.Shift) != 0) parts.Add("Shift");
      if ((modifiers & (uint)HotKeySource.KeyModifiers.Alt) != 0) parts.Add("Alt");
      if ((modifiers & (uint)HotKeySource.KeyModifiers.Win) != 0) parts.Add("Win");
      parts.Add(key.ToString());
      return string.Join("+", parts);
    }

    /// <summary>Links only to an existing absolute file path without navigation metadata or markup delimiters.</summary>
    internal static string SourceLink(string file) {
      if (string.IsNullOrWhiteSpace(file) || !Path.IsPathRooted(file) || !File.Exists(file) ||
          file.IndexOf(':', 2) >= 0 || file.IndexOfAny(new[] { '[', ']', '(', ')', '\r', '\n' }) >= 0)
        return string.Empty;
      return MarkdownRenderer.gotoUi(file);
    }

    /// <summary>Unregisters only this window's known hotkey and removes its callback.</summary>
    public static void UnRegister(Window window, int keyId) {
      var handle = new WindowInteropHelper(window).Handle;
      Tuple<IntPtr, MHandler> entry;
      if (!Registered.TryGetValue(keyId, out entry) || entry.Item1 != handle) return;
      if (!HotKeySource.UnregisterHotKey(handle, keyId))
        Log.Error("Hotkey unregistration failed, Windows error " + Marshal.GetLastWin32Error());
      Registered.Remove(keyId);
    }

    /// <summary>Dispatches a registered callback only for the window that owns the ID.</summary>
    private static IntPtr MainWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) {
      Tuple<IntPtr, MHandler> entry;
      if (msg == HotKeySource.WM_HOTKEY && Registered.TryGetValue(wParam.ToInt32(), out entry) && entry.Item1 == hwnd) {
        handled = true;
        LicenseRuntime.NoteInteractiveAccountUse();
        entry.Item2(wParam.ToInt32());
      }
      return IntPtr.Zero;
    }

  }
  public static class HotKeySource {

    /// <summary>
    /// 如果函数执行成功，返回值不为0。
    /// 如果函数执行失败，返回值为0。要得到扩展错误信息，调用GetLastError。.NET方法:Marshal.GetLastWin32Error()
    /// </summary>
    /// <param name="hWnd">要定义热键的窗口的句柄</param>
    /// <param name="id">定义热键ID（不能与其它ID重复）  </param>
    /// <param name="fsModifiers">标识热键是否在按Alt、Ctrl、Shift、Windows等键时才会生效</param>
    /// <param name="vk">定义热键的内容,WinForm中可以使用Keys枚举转换，
    /// WPF中Key枚举是不正确的,应该使用System.WindowHelper.Forms.Keys枚举，或者自定义正确的枚举或int常量</param>
    /// <returns></returns>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(
        IntPtr hWnd,
        int id,
        KeyModifiers fsModifiers,
        int vk
        );

    /// <summary>
    /// 如果函数执行成功，返回值不为0。
    /// 如果函数执行失败，返回值为0。要得到扩展错误信息，调用GetLastError。.NET方法:Marshal.GetLastWin32Error()
    /// </summary>
    /// <param name="hWnd">要定义热键的窗口的句柄</param>
    /// <param name="id">定义热键ID（不能与其它ID重复）  </param>
    /// <param name="fsModifiers">标识热键是否在按Alt、Ctrl、Shift、Windows等键时才会生效</param>
    /// <param name="vk">定义热键的内容,WinForm中可以使用Keys枚举转换，
    /// WPF中Key枚举是不正确的,应该使用System.WindowHelper.Forms.Keys枚举，或者自定义正确的枚举或int常量</param>
    /// <returns></returns>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(
        IntPtr hWnd,
        int id,
        uint fsModifiers,
        int vk
        );

    /// <summary>
    /// 取消注册热键
    /// </summary>
    /// <param name="hWnd">要取消热键的窗口的句柄</param>
    /// <param name="id">要取消热键的ID</param>
    /// <returns></returns>
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(
        IntPtr hWnd,
        int id
        );

    /// <summary>
    /// 向全局原子表添加一个字符串，并返回这个字符串的唯一标识符,成功则返回值为新创建的原子ID,失败返回0
    /// </summary>
    /// <param name="lpString"></param>
    /// <returns></returns>
    [DllImport("kernel32", SetLastError = true)]
    public static extern short GlobalAddAtom(string lpString);

    [DllImport("kernel32", SetLastError = true)]
    public static extern short GlobalDeleteAtom(short nAtom);

    /// <summary>
    /// 定义了辅助键的名称（将数字转变为字符以便于记忆，也可去除此枚举而直接使用数值）
    /// </summary>
    [Flags()]
    public enum KeyModifiers {
      None = 0,
      Alt = 1,
      Ctrl = 2,
      Shift = 4,
      Win = 8
    }
    /// <summary>
    /// 热键的对应的消息ID
    /// </summary>
    public const int WM_HOTKEY = 0x312;
  }
}
