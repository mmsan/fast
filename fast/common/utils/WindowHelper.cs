using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using fast.common.utils;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;

namespace fast.utils {
  /// <summary>Shows a non-interactive hover hint outside the owner's layout and clipping bounds.</summary>
  internal sealed class HoverTip {
    private readonly FrameworkElement target;
    private readonly Popup popup;
    private readonly System.Windows.Controls.TextBlock label;
    private readonly DispatcherTimer timer;
    private UIElement source;
    private string text;
    private bool preferLeft;

    /// <summary>Keep the popup tied to the lifetime of its window and the hovered element.</summary>
    internal HoverTip(Window owner, FrameworkElement target, Popup popup, System.Windows.Controls.TextBlock label, int delay) {
      this.target = target;
      this.popup = popup;
      this.label = label;
      popup.PlacementTarget = target;
      popup.CustomPopupPlacementCallback = Place;
      popup.Opened += OnOpened;
      timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delay) };
      timer.Tick += Open;
      owner.LocationChanged += (s, e) => Hide();
      owner.Deactivated += (s, e) => Hide();
      owner.IsVisibleChanged += (s, e) => Hide();
      owner.PreviewMouseDown += (s, e) => Hide();
      owner.PreviewMouseWheel += (s, e) => Hide();
      owner.PreviewKeyDown += (s, e) => Hide();
    }

    /// <summary>Schedule only the latest hint, without restarting its delay on every mouse move.</summary>
    internal void Show(UIElement element, string value, bool left = false) {
      if (source == element && text == value && preferLeft == left) return;
      Hide();
      if (!element.IsMouseOver || !element.IsVisible || string.IsNullOrWhiteSpace(value)) return;
      source = element;
      text = value;
      preferLeft = left;
      source.MouseLeave += OnLeave;
      source.IsVisibleChanged += OnVisibilityChanged;
      timer.Start();
    }

    /// <summary>Resolve the current pointer position after the hover delay, in the scaled target's coordinates.</summary>
    private void Open(object sender, EventArgs e) {
      timer.Stop();
      if (source == null || !source.IsMouseOver || !target.IsVisible) {
        Hide();
        return;
      }
      label.Text = MarkdownRenderer.HTMLDeCode(text);
      var position = System.Windows.Input.Mouse.GetPosition(target);
      var cursor = WindowHelper.GetHoverCursorBounds(target, position);
      cursor.Union(position);
      popup.PlacementRectangle = cursor;
      popup.IsOpen = true;
    }

    /// <summary>Keep the layered popup window transparent to mouse input even when WPF shifts it at a screen edge.</summary>
    private void OnOpened(object sender, EventArgs e) {
      if (!(PresentationSource.FromVisual(popup.Child) is System.Windows.Interop.HwndSource sourceWindow)) return;
      const int extendedStyle = -20;
      const int clickThrough = 0x20;
      const int noActivate = 0x08000000;
      var handle = sourceWindow.Handle;
      int style = MsgBox.GetWindowLong(handle, extendedStyle);
      MsgBox.SetWindowLong(handle, extendedStyle, style | clickThrough | noActivate);
    }

    /// <summary>Places the visible hint next to the cursor and lets WPF choose a screen fit.</summary>
    private CustomPopupPlacement[] Place(Size size, Size cursor, Point offset) {
      // WPF supplies screen-pixel sizes for the visible child and the cursor rectangle.
      // Comparing the child size with its local render size accounts for both DPI and Viewbox scaling.
      var content = (FrameworkElement)popup.Child;
      var renderSize = content.RenderSize;
      double scaleX = renderSize.Width > 0 ? size.Width / renderSize.Width : 1;
      double scaleY = renderSize.Height > 0 ? size.Height / renderSize.Height : 1;
      const double gap = 4;
      double insetX = content.Margin.Left * scaleX;
      double insetY = content.Margin.Top * scaleY;
      double left = -size.Width - gap * scaleX - insetX;
      double right = cursor.Width + gap * scaleX - insetX;
      double first = preferLeft ? left : right;
      double second = preferLeft ? right : left;
      double centerY = (cursor.Height - size.Height) / 2 - insetY;
      double centerX = (cursor.Width - size.Width) / 2 - insetX;
      return new[] {
        new CustomPopupPlacement(new Point(first, centerY), PopupPrimaryAxis.Vertical),
        new CustomPopupPlacement(new Point(second, centerY), PopupPrimaryAxis.Vertical),
        new CustomPopupPlacement(new Point(centerX, cursor.Height + gap * scaleY - insetY), PopupPrimaryAxis.Horizontal),
        new CustomPopupPlacement(new Point(centerX, -size.Height - gap * scaleY - insetY), PopupPrimaryAxis.Horizontal)
      };
    }

    /// <summary>Cancel pending hints when the pointer leaves the message.</summary>
    private void OnLeave(object sender, System.Windows.Input.MouseEventArgs e) {
      Hide();
    }

    /// <summary>Close hints when a result is removed or hidden.</summary>
    private void OnVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) {
      Hide();
    }

    /// <summary>Release references to the previous message and cancel any pending opening.</summary>
    internal void Hide() {
      timer.Stop();
      if (source == null) return;
      source.MouseLeave -= OnLeave;
      source.IsVisibleChanged -= OnVisibilityChanged;
      source = null;
      text = null;
      popup.IsOpen = false;
      label.Text = "";
    }
  }

  /// <summary>
  /// windows 操作类
  /// </summary>
  public class WindowHelper {
    /// <summary>Measures visible cursor pixels in the tooltip container's coordinates, including DPI and Viewbox scaling.</summary>
    public static Rect GetHoverCursorBounds(UIElement container, Point position) {
      var cursor = System.Windows.Forms.Cursor.Current ?? System.Windows.Forms.Cursors.Default;
      using (var icon = System.Drawing.Icon.FromHandle(cursor.Handle))
      using (var bitmap = icon.ToBitmap()) {
        int left = bitmap.Width, top = bitmap.Height, right = 0, bottom = 0;
        for (var y = 0; y < bitmap.Height; y++) {
          for (var x = 0; x < bitmap.Width; x++) {
            if (bitmap.GetPixel(x, y).A == 0) continue;
            left = Math.Min(left, x);
            top = Math.Min(top, y);
            right = Math.Max(right, x + 1);
            bottom = Math.Max(bottom, y + 1);
          }
        }
        if (right == 0 || bottom == 0) return new Rect(position, new Size(0, 0));
        var hotspot = cursor.HotSpot;
        var screen = container.PointToScreen(position);
        var topLeft = container.PointFromScreen(new Point(screen.X - hotspot.X + left, screen.Y - hotspot.Y + top));
        var bottomRight = container.PointFromScreen(new Point(screen.X - hotspot.X + right,
          screen.Y - hotspot.Y + bottom));
        return new Rect(topLeft, bottomRight);
      }
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(ref Point lpPoint);

    [DllImport("user32.dll", EntryPoint = "FindWindowEx", SetLastError = true)]
    public static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass,
      string lpszWindow);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", SetLastError = true)]
    public static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);

    /// <summary>Changes window stacking without moving, resizing or activating the window.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    private static bool taskbarHidden;

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarRect {
      public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData {
      public uint Size;
      public IntPtr Window;
      public uint CallbackMessage;
      public uint Edge;
      public AppBarRect Rect;
      public IntPtr State;
    }

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint message, ref AppBarData data);

    /// <summary>Updates the current user's Windows taskbar auto-hide setting and verifies the result.</summary>
    public static bool SetTaskbarAutoHide(bool enabled) {
      var data = new AppBarData {
        Size = (uint)Marshal.SizeOf(typeof(AppBarData)),
        Window = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null)
      };
      if (data.Window == IntPtr.Zero) return false;
      var state = SHAppBarMessage(4, ref data).ToInt64(); // ABM_GETSTATE
      // Windows 7+ omits ABS_ALWAYSONTOP from GETSTATE; keep the taskbar above topmost windows.
      data.State = new IntPtr((enabled ? state | 1 : state & ~1L) | 2); // ABS_AUTOHIDE | ABS_ALWAYSONTOP
      SHAppBarMessage(10, ref data); // ABM_SETSTATE
      return (SHAppBarMessage(4, ref data).ToInt64() & 1) == (enabled ? 1 : 0);
    }

    public static Point GetCursorPos() {
      Point point = new Point();

      GetCursorPos(ref point);
      return point;
    }

    /// <summary>
    /// 获取显示器信息
    /// </summary>
    /// <returns></returns>
    public static Screen[] GetScreens() {
      return Screen.AllScreens;
    }

    /// <summary>
    /// 读取剪切板
    /// key:类型
    /// value：内容
    /// </summary>
    /// <returns></returns>
    public static KeyValue GetDataFromClipboard() {
      string key = null;

      object value = null;

      Runner.aTry = () => {
        if (Clipboard.ContainsData(DataFormats.FileDrop)) {
          key = DataFormats.FileDrop;

          value = Clipboard.GetData(DataFormats.FileDrop);
        } else if (Clipboard.ContainsData(DataFormats.Bitmap)) {
          key = DataFormats.Bitmap;

          value = Clipboard.GetData(DataFormats.Bitmap);
        } else if (Clipboard.ContainsData(DataFormats.Text)) {
          for (int i = 0; i < 10; i++) {
            try {
              key = DataFormats.Text;
              value = Clipboard.GetData(DataFormats.Text);
              break;
            } catch (Exception) {
            }
          }
        }
      };
      return new KeyValue(key, value);
    }


    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    /// <summary>Checks the foreground window's input language without activating a layout.</summary>
    public static bool IsTopChineseInput(IntPtr hWnd=default) {
      if (hWnd == IntPtr.Zero) {
        hWnd=WindowApi.GetForegroundWindow();
      }

      uint processId;
      uint threadId = GetWindowThreadProcessId(hWnd, out processId);

      if (threadId == 0) {
        return false;
      }

      IntPtr hkl = GetKeyboardLayout(threadId);

      if (hkl == IntPtr.Zero) {
        return false;
      }

      foreach (InputLanguage lang in InputLanguage.InstalledInputLanguages) {
        if (lang.Handle == hkl) {
          return lang.Culture.TwoLetterISOLanguageName == "zh";
        }
      }

      // The low word of HKL contains LANGID; Chinese has primary language ID 0x04.
      return (hkl.ToInt64() & 0x3ff) == 0x04;
    }

    /// <summary>
    /// 切换输入法 → 中文
    /// </summary>
    /// <param name="language"></param>
    public static void ChangeInputLanguageToChinese(IntPtr hwnd=default) {
      if(hwnd==IntPtr.Zero) hwnd=WindowApi.GetForegroundWindow();
      ChangeInputLanguage("zh", hwnd);
    }

    /// <summary>
    /// 切换输入法 → English
    /// </summary>
    /// <param name="language"></param>
    public static void ChangeInputLanguageToEnglish(IntPtr hwnd=default) {
      if(hwnd==IntPtr.Zero) hwnd=WindowApi.GetForegroundWindow();
      ChangeInputLanguage("en", hwnd);
    }


    // 定义 SendMessage 函数
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    private const int WM_INPUTLANGCHANGEREQUEST = 0x0050;
    private const int ImeNativeOrFullShape = 0x0001 | 0x0008;

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hwnd);

    [DllImport("imm32.dll", EntryPoint = "ImmGetDescriptionW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ImmGetDescription(IntPtr layout, StringBuilder description, uint capacity);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("msctf.dll")]
    private static extern int TF_CreateInputProcessorProfiles(out ITfInputProcessorProfiles profiles);

    [ComImport, Guid("1F02B6C5-7842-4EE6-8A0B-9A24183A95CA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfInputProcessorProfiles {
      void _VtblGap1_9();
      [PreserveSig]
      int GetLanguageProfileDescription(ref Guid clsid, ushort language, ref Guid profile,
        [MarshalAs(UnmanagedType.BStr)] out string description);
    }

    [ComImport, Guid("71C6E74C-0F28-11D8-A82A-00065B84435C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITfInputProcessorProfileMgr {
      void _VtblGap1_7();
      [PreserveSig]
      int GetActiveProfile(ref Guid category, out InputProcessorProfile profile);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputProcessorProfile {
      internal uint Type;
      internal ushort Language;
      internal Guid ClassId, Profile, Category;
      internal IntPtr SubstituteLayout;
      internal uint Capabilities;
      internal IntPtr Layout;
      internal uint Flags;
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", ExactSpelling = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, IntPtr wParam,
      IntPtr lParam, uint flags, uint timeout, out IntPtr result);

    /// <summary>Original window-owned input state for temporary shortcut preparation.</summary>
    internal sealed class InputLanguageState {
      internal IntPtr Window, Layout, ImeWindow, OpenStatus, ConversionMode;
      internal uint ThreadId, ProcessId;
      internal bool HasImeState;
    }

    /// <summary>Read-only diagnostic values reported by the focused window's IMM compatibility interface.</summary>
    internal sealed class InputMethodDiagnostics {
      internal IntPtr Window, Layout, ImeWindow, OpenStatus, ConversionMode;
      internal string Name, NameSource, LayoutName, Language;
      internal bool OpenRead, ConversionRead;
    }

    /// <summary>Captures the foreground input target before a diagnostic popup can change focus.</summary>
    internal static InputMethodDiagnostics ReadInputMethodDiagnostics() {
      var hwnd = WindowApi.GetForegroundWindow();
      var focus = WindowApi.GetGuiThreadInfo(hwnd)?.hwndFocus ?? IntPtr.Zero;
      if (focus != IntPtr.Zero) hwnd = focus;
      var info = new InputMethodDiagnostics { Window = hwnd };
      uint processId;
      var threadId = GetWindowThreadProcessId(hwnd, out processId);
      if (threadId == 0) return info;
      info.Layout = GetKeyboardLayout(threadId);
      if (info.Layout == IntPtr.Zero) return info;
      var language = InputLanguage.InstalledInputLanguages.Cast<InputLanguage>()
        .FirstOrDefault(item => item.Handle == info.Layout);
      info.LayoutName = language?.LayoutName;
      try {
        info.Language = CultureInfo.GetCultureInfo((int)(info.Layout.ToInt64() & 0xffff)).Name;
      } catch (CultureNotFoundException) {
        // A transient/custom layout may not expose a recognized Windows culture.
      }
      var description = new StringBuilder(256);
      if (ImmGetDescription(info.Layout, description, (uint)description.Capacity) > 0)
        info.Name = description.ToString();
      info.NameSource = "IMM";
      // TSF active profiles belong to the calling thread; never report ours for an external target.
      if (threadId == GetCurrentThreadId()) {
        var name = ReadCurrentThreadInputMethodName();
        if (!string.IsNullOrEmpty(name)) {
          info.Name = name;
          info.NameSource = "TSF";
        }
      }
      info.ImeWindow = ImmGetDefaultIMEWnd(hwnd);
      info.OpenRead = TryImeControl(info.ImeWindow, 5, IntPtr.Zero, out info.OpenStatus);
      info.ConversionRead = TryImeControl(info.ImeWindow, 1, IntPtr.Zero, out info.ConversionMode);
      return info;
    }

    /// <summary>Reads the calling UI thread's active TSF profile description without activating a profile.</summary>
    private static string ReadCurrentThreadInputMethodName() {
      ITfInputProcessorProfiles profiles = null;
      try {
        if (TF_CreateInputProcessorProfiles(out profiles) < 0 || profiles == null) return null;
        var category = new Guid("34745C63-B2F0-4784-8B67-5E12C8701A31"); // GUID_TFCAT_TIP_KEYBOARD
        InputProcessorProfile profile;
        if (((ITfInputProcessorProfileMgr)profiles).GetActiveProfile(ref category, out profile) < 0 ||
            profile.Type != 1) return null; // TF_PROFILETYPE_INPUTPROCESSOR
        string description;
        return profiles.GetLanguageProfileDescription(ref profile.ClassId, profile.Language,
          ref profile.Profile, out description) >= 0 ? description : null;
      } catch (COMException) {
        return null;
      } catch (InvalidCastException) {
        return null;
      } finally {
        if (profiles != null) Marshal.ReleaseComObject(profiles);
      }
    }

    /// <summary>Sends a bounded IME control request without attaching threads or injecting toggle keys.</summary>
    private static bool TryImeControl(IntPtr hwnd, int command, IntPtr value, out IntPtr result) {
      result = IntPtr.Zero;
      return hwnd != IntPtr.Zero && SendMessageTimeout(hwnd, WindowApi.WM_IME_CONTROL,
        new IntPtr(command), value, 0x22, 100, out result) != IntPtr.Zero; // ABORTIFHUNG | ERRORONEXIT
    }

    /// <summary>Requests conversion/open state and verifies the values reported by the target IME.</summary>
    private static bool TrySetImeState(IntPtr hwnd, IntPtr conversionMode, IntPtr openStatus) {
      IntPtr result;
      return TryImeControl(hwnd, 2, conversionMode, out result) &&
             TryImeControl(hwnd, 6, openStatus, out result) &&
             TryImeControl(hwnd, 5, IntPtr.Zero, out result) && result == openStatus &&
             TryImeControl(hwnd, 1, IntPtr.Zero, out result) && result == conversionMode;
    }

    /// <summary>Matches a layout to the supported UI locale, preserving the Chinese script distinction.</summary>
    internal static bool InputLanguageMatches(IntPtr layout, string locale) {
      if (layout == IntPtr.Zero) return false;
      try {
        var culture = InputLanguage.InstalledInputLanguages.Cast<InputLanguage>()
          .FirstOrDefault(item => item.Handle == layout)?.Culture ??
          CultureInfo.GetCultureInfo((int)(layout.ToInt64() & 0xffff));
        return locale.StartsWith("zh-", StringComparison.Ordinal)
          ? I18n.NormalizeLocale(culture.Name) == locale
          : culture.TwoLetterISOLanguageName == locale;
      } catch (CultureNotFoundException) {
        return false;
      }
    }

    /// <summary>Identifies the supported locales whose IMEs have native and alphanumeric modes.</summary>
    internal static bool HasNativeInputMode(string locale) {
      return locale == "zh-CN" || locale == "zh-TW" || locale == "ja" || locale == "ko";
    }

    /// <summary>Reads the selected language's native mode rather than treating every non-English layout as Chinese.</summary>
    internal static bool IsNativeInputMode(InputMethodDiagnostics input, string locale) {
      if ((locale == "zh-CN" || locale == "zh-TW") && input.OpenRead && input.OpenStatus == IntPtr.Zero) return false;
      return locale != "en" && InputLanguageMatches(input.Layout, locale) &&
        (!HasNativeInputMode(locale) || !input.OpenRead || !input.ConversionRead ||
         (input.OpenStatus != IntPtr.Zero && (input.ConversionMode.ToInt64() & 0x0001) != 0));
    }

    /// <summary>Requests only an installed layout matching the selected language.</summary>
    internal static bool TryChangeInputLanguage(string locale, IntPtr hwnd, IntPtr focus = default) {
      if (hwnd == IntPtr.Zero || WindowApi.GetForegroundWindow() != hwnd) return false;
      var languages = InputLanguage.InstalledInputLanguages.Cast<InputLanguage>();
      var language = languages.FirstOrDefault(item => item.Culture.Name == (locale == "en" ? "en-US" : locale)) ??
        languages.FirstOrDefault(item => InputLanguageMatches(item.Handle, locale));
      IntPtr result;
      if (focus != IntPtr.Zero && focus != hwnd && WindowApi.GetGuiThreadInfo(hwnd)?.hwndFocus != focus) return false;
      return language != null && SendMessageTimeout(focus == IntPtr.Zero ? hwnd : focus, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero,
        language.Handle, 0x22, 100, out result) != IntPtr.Zero;
    }

    /// <summary>Checks Chinese input by effective mode. A closed IME may retain its native conversion flags.</summary>
    private static bool TrySwitchChineseMode(IntPtr imeWindow, bool native) {
      IntPtr result;
      var open = native ? new IntPtr(1) : IntPtr.Zero;
      if (!TryImeControl(imeWindow, 6, open, out result) ||
          !TryImeControl(imeWindow, 5, IntPtr.Zero, out result)) return false;
      if (result == IntPtr.Zero) return !native;
      if (!TryImeControl(imeWindow, 1, IntPtr.Zero, out result)) return false;
      var mode = result.ToInt64();
      var requested = native ? mode | 1L : mode & ~ImeNativeOrFullShape;
      if (mode == requested) return true;
      return TryImeControl(imeWindow, 2, new IntPtr(requested), out result) &&
             TryImeControl(imeWindow, 5, IntPtr.Zero, out result) && result != IntPtr.Zero &&
             TryImeControl(imeWindow, 1, IntPtr.Zero, out result) &&
             (native ? (result.ToInt64() & 1) != 0 : (result.ToInt64() & ImeNativeOrFullShape) == 0);
    }

    /// <summary>Prefers the selected language's current IME mode, then falls back to an installed layout.</summary>
    internal static bool TrySwitchInputMode(IntPtr hwnd, bool native, string locale, IntPtr expectedFocus = default) {
      if (hwnd == IntPtr.Zero || WindowApi.GetForegroundWindow() != hwnd) return false;
      native = native && locale != "en";
      for (var attempt = 0; attempt < 3; attempt++) {
        if (WindowApi.GetForegroundWindow() != hwnd) return false;
        var focus = WindowApi.GetGuiThreadInfo(hwnd)?.hwndFocus ?? IntPtr.Zero;
        if (focus == IntPtr.Zero) focus = hwnd;
        if (expectedFocus != IntPtr.Zero && focus != expectedFocus) return false;
        uint processId;
        var threadId = GetWindowThreadProcessId(focus, out processId);
        if (threadId == 0) return false;
        var layout = GetKeyboardLayout(threadId);
        var selected = InputLanguageMatches(layout, locale);
        var imeLocale = native ? locale : new[] { "zh-CN", "zh-TW", "ja", "ko" }
          .FirstOrDefault(candidate => InputLanguageMatches(layout, candidate));
        if ((selected || !native) && HasNativeInputMode(imeLocale)) {
          var imeWindow = ImmGetDefaultIMEWnd(focus);
          IntPtr mode;
          // shortcut: IMM-compatible IMEs only; add a vendor adapter for a confirmed unsupported IME.
          if (imeLocale == "zh-CN" || imeLocale == "zh-TW") {
            if (TrySwitchChineseMode(imeWindow, native)) return WindowApi.GetForegroundWindow() == hwnd;
          } else if (TryImeControl(imeWindow, 1, IntPtr.Zero, out mode)) {
            var nativeMode = imeLocale == "ja" ? (mode.ToInt64() & ~0x0002) | ImeNativeOrFullShape : mode.ToInt64() | 0x0001;
            var requestedMode = native ? nativeMode : mode.ToInt64() & ~ImeNativeOrFullShape;
            // Korean uses alphanumeric conversion while the IME remains open.
            var open = native || imeLocale == "ko" ? new IntPtr(1) : IntPtr.Zero;
            if (TrySetImeState(imeWindow, new IntPtr(requestedMode), open)) return true;
          }
        }
        if (native && selected && !HasNativeInputMode(locale)) return true;
        if (!native && InputLanguageMatches(layout, "en")) return true;
        if (attempt == 0) {
          // Allow delayed Chinese IME readback even without a separate English layout.
          if (!TryChangeInputLanguage(native ? locale : "en", hwnd, focus) &&
              imeLocale != "zh-CN" && imeLocale != "zh-TW") return false;
        }
        if (attempt < 2) System.Threading.Thread.Sleep(20);
      }
      return false;
    }

    /// <summary>Temporarily requests English for external shortcut keys and captures the actual original state.</summary>
    internal static bool TryPrepareEnglishInput(IntPtr hwnd, out InputLanguageState restore) {
      restore = null;
      var focus = WindowApi.GetGuiThreadInfo(hwnd)?.hwndFocus ?? IntPtr.Zero;
      if (focus != IntPtr.Zero) hwnd = focus;
      var state = new InputLanguageState { Window = hwnd };
      state.ThreadId = GetWindowThreadProcessId(hwnd, out state.ProcessId);
      if (state.ThreadId == 0) return false;
      state.Layout = GetKeyboardLayout(state.ThreadId);
      if (state.Layout == IntPtr.Zero) return false;
      var korean = InputLanguageMatches(state.Layout, "ko");
      if (!IsTopChineseInput(hwnd) && !InputLanguageMatches(state.Layout, "ja") && !korean) return true;

      state.ImeWindow = ImmGetDefaultIMEWnd(hwnd);
      state.HasImeState = TryImeControl(state.ImeWindow, 5, IntPtr.Zero, out state.OpenStatus) &&
                          TryImeControl(state.ImeWindow, 1, IntPtr.Zero, out state.ConversionMode);
      var languages = InputLanguage.InstalledInputLanguages.Cast<InputLanguage>();
      var english = languages.FirstOrDefault(lang => lang.Culture.Name == "en-US") ??
                    languages.FirstOrDefault(lang => lang.Culture.TwoLetterISOLanguageName == "en");
      IntPtr result;
      if (english != null && SendMessageTimeout(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero,
          english.Handle, 0x22, 100, out result) != IntPtr.Zero &&
          GetKeyboardLayout(state.ThreadId) == english.Handle) {
        restore = state;
        return true;
      }

      if (state.HasImeState) {
        // ponytail: IMM compatibility messages; add a vendor adapter only for a verified unsupported TSF-only IME.
        // Native and full-shape conversion must both be off for ordinary command keys.
        var englishMode = new IntPtr(state.ConversionMode.ToInt64() & ~ImeNativeOrFullShape);
        if (TrySetImeState(state.ImeWindow, englishMode, korean ? new IntPtr(1) : IntPtr.Zero)) {
          restore = state;
          return true;
        }
      }

      if (!RestoreInputLanguage(state)) restore = state; // Retain failed rollback for completion-time recovery.
      return false;
    }

    /// <summary>Restores the captured layout and IME mode only to the original surviving window.</summary>
    internal static bool RestoreInputLanguage(InputLanguageState state) {
      uint processId;
      if (state == null || WindowApi.IsWindow(state.Window) == 0 ||
          GetWindowThreadProcessId(state.Window, out processId) != state.ThreadId ||
          processId != state.ProcessId) return true;

      IntPtr result;
      if (GetKeyboardLayout(state.ThreadId) != state.Layout &&
          (SendMessageTimeout(state.Window, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, state.Layout,
            0x22, 100, out result) == IntPtr.Zero || GetKeyboardLayout(state.ThreadId) != state.Layout)) return false;
      if (!state.HasImeState) return true;
      var imeWindow = ImmGetDefaultIMEWnd(state.Window);
      return TrySetImeState(imeWindow, state.ConversionMode, state.OpenStatus);
    }

    /// <summary>Requests an installed input language; missing optional languages leave the window unchanged.</summary>
    public static void ChangeInputLanguage(string cultureName, IntPtr hwnd) {
      try {
        if (hwnd == IntPtr.Zero) return;
        IntPtr targetHkl = IntPtr.Zero;
        foreach (InputLanguage lang in InputLanguage.InstalledInputLanguages) {
          if (!lang.Culture.Name.StartsWith(cultureName, StringComparison.OrdinalIgnoreCase)) continue;
          if (targetHkl == IntPtr.Zero) targetHkl = lang.Handle;
          if (cultureName == "en" && lang.Culture.Name != "en-US") continue;
          targetHkl = lang.Handle;
          break;
        }

        if (targetHkl == IntPtr.Zero) return;
        SendMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, targetHkl);
      } catch (Exception ex) {
        Log.Error(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "시스템 입력 언어를 전환하지 못했습니다: ", ["en"] = "Failed to switch the system input language: ",
          ["zh-CN"] = "切换系统输入语言时发生错误: ",
          ["zh-TW"] = "切換系統輸入語言時發生錯誤: ",
          ["es"] = "Error al cambiar el idioma de entrada del sistema: ",
          ["ja"] = "システムの入力言語の切り替え中にエラーが発生しました: ",
          ["de"] = "Beim Wechseln der Systemsprache für die Eingabe ist ein Fehler aufgetreten: ",
          ["fr"] = "Erreur lors du changement de la langue de saisie du système : "
        }) + ex.Message);
      }
    }


    /// <summary>
    /// 是否是win8及以上的系统
    /// </summary>
    public static bool IsWin8UpSystem {
      get {
        Version currentVersion = Environment.OSVersion.Version;
        Version compareToVersion = new Version("6.2");
        return currentVersion.CompareTo(compareToVersion) >= 0;
      }
    }

    public static bool IsAdministrator() {
      WindowsIdentity current = WindowsIdentity.GetCurrent();
      WindowsPrincipal windowsPrincipal = new WindowsPrincipal(current);
      return windowsPrincipal.IsInRole(WindowsBuiltInRole.Administrator);
    }


    /// <summary>
    /// 切换输入法(用快捷键)
    /// </summary>
    public static void ChangeInputLanguageEnglish() {
      if (IsWin8UpSystem) {
        return;
      }

      InputKeys.Input("Ctrl Shift");
      InputKeys.Input("Shift");
    }

    /// <summary>
    /// 切换输入法(用快捷键)
    /// </summary>
    public static void ChangeInputLanguageBack() {
      if (IsWin8UpSystem) {
        return;
      }

      InputKeys.Input("Shift");
      InputKeys.Input("Ctrl Shift");
    }


    /// <summary>
    /// 隐藏任务栏
    /// </summary>
    public static void HideTask() {
      HideTask(true);
    }

    /// <summary>
    /// 显示任务栏
    /// </summary>
    public static void ShowTask() {
      HideTask(false);
    }

    /// <summary>Reapplies the requested taskbar state after Explorer shows it or foreground windows change.</summary>
    internal static void RefreshTaskbarVisibility() {
      if (Settings.TaskbarControlEnabled) HideTask(taskbarHidden);
    }

    /// <summary>
    /// 进程是否运行
    /// </summary>
    /// <param name="name">进程名   没有后缀</param>
    /// <returns></returns>
    public static bool IsProcessRunning(String name) {
      return Process.GetProcessesByName(name).Any();
    }

    /// <summary>
    /// 取得当前运行目录
    /// </summary>
    /// <returns></returns>
    public static string GetCurrentPath() {
      return Environment.CurrentDirectory;
    }


    private static void HideTask(bool isHide) {
      taskbarHidden = isHide;
      try {
        IntPtr trayHwnd = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null);
        IntPtr hStar = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Button", null);

        if (isHide) {
          ShowWindow(trayHwnd, 0);
          ShowWindow(hStar, 0);
        } else {
          ShowWindow(trayHwnd, 8); // SW_SHOWNA: preserve auto-hide position without activating the taskbar.
          // A borderless foreground window can cover the auto-hide edge after SW_HIDE/SW_SHOWNA.
          const uint flags = 0x0001 | 0x0002 | 0x0010; // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE
          if (trayHwnd != IntPtr.Zero && !SetWindowPos(trayHwnd, new IntPtr(-1), 0, 0, 0, 0, flags))
            Log.Error(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
          ShowWindow(hStar, 8);
        }
      } catch {
      }
    }
  }
}
