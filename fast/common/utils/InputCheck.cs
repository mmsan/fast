using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace fast.utils {
  public static class InputCheck {
    private sealed class IdeaInputState {
      public bool Inputable;
      public string ConnectionId;
      public long Sequence;
    }

    private static readonly object IdeaInputStateLock = new object();
    private static readonly Dictionary<int, IdeaInputState> IdeaInputStates =
      new Dictionary<int, IdeaInputState>();

    private enum InputDecision {
      Unknown,
      No,
      Yes
    }

    private const int StableSamples = 2;
    private const int MaxSamples = 8;
    private const int SampleIntervalMs = 20;

    private const int EM_GETREADONLY = 0x00CF;

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetOpenStatus(IntPtr hIMC);

    [DllImport("imm32.dll")]
    private static extern bool ImmGetConversionStatus(IntPtr hIMC, out int lpfdwConversion, out int lpfdwSentence);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>
    /// 稳定判断当前焦点是否可输入文本。通过连续采样降低焦点切换瞬间带来的误判。
    /// </summary>
    public static bool IsInputable() {
      int stableCount = 0;

      for (int i = 0; i < MaxSamples; i++) {
        if (IsInputableCore()) {
          stableCount++;
          if (stableCount >= StableSamples) {
            return true;
          }
        } else {
          stableCount = 0;
        }

        Thread.Sleep(SampleIntervalMs);
      }

      return false;
    }

    private static bool IsInputableCore() {
      var foreground = WindowApi.GetForegroundWindow();
      bool ideaInputable;
      if (TryGetIdeaInputable(foreground, out ideaInputable)) {
        return ideaInputable;
      }

      var focusedElement = System.Windows.Input.Keyboard.FocusedElement as DependencyObject;

      if (IsCurrentProcessWindow(foreground) && IsWpfEditableTarget(focusedElement)) {
        return true;
      }

      if (IsUiaEditableTarget(foreground)) {
        return true;
      }

      var guiInfo = WindowApi.GetGuiThreadInfo(foreground);

      if (guiInfo == null) {
        return IsNativeEditableTargetByForeground(foreground);
      }

      IntPtr focusHwnd = guiInfo.Value.hwndCaret;
      if (focusHwnd == IntPtr.Zero) {
        focusHwnd = guiInfo.Value.hwndFocus;
      }

      if (focusHwnd == IntPtr.Zero) {
        focusHwnd = foreground;
      }

      if (IsUiaEditableTarget(focusHwnd)) {
        return true;
      }

      return IsNativeEditableTarget(focusHwnd, guiInfo.Value);
    }

    public static bool IsIdeaInputable() {
      bool inputable;
      return TryGetIdeaInputable(WindowApi.GetForegroundWindow(), out inputable) && inputable;
    }

    public static bool IsVSCodeEditorFocused() {
      try {
        var foreground = WindowApi.GetForegroundWindow();
        if (foreground == IntPtr.Zero || !IsVSCodeProcess(GetProcessNameByHwnd(foreground))) {
          return false;
        }

        var focused = System.Windows.Automation.AutomationElement.FocusedElement;
        return focused != null && BelongsToForegroundWindow(focused, foreground) &&
               focused.Current.IsEnabled && focused.Current.HasKeyboardFocus &&
               focused.Current.ControlType == System.Windows.Automation.ControlType.Edit &&
               string.Equals(focused.Current.ClassName, "native-edit-context", StringComparison.Ordinal);
      } catch (System.Windows.Automation.ElementNotAvailableException) {
        return false;
      } catch (InvalidOperationException) {
        return false;
      } catch (COMException) {
        return false;
      }
    }

    public static void SetIdeaInputable(int processId, bool inputable, string connectionId, long sequence) {
      if (processId <= 0) {
        return;
      }

      lock (IdeaInputStateLock) {
        IdeaInputState current;
        if (IdeaInputStates.TryGetValue(processId, out current) &&
            string.Equals(current.ConnectionId, connectionId, StringComparison.Ordinal) &&
            sequence > 0 && current.Sequence > sequence) {
          return;
        }

        IdeaInputStates[processId] = new IdeaInputState {
          Inputable = inputable,
          ConnectionId = connectionId ?? string.Empty,
          Sequence = sequence
        };
      }
    }

    public static void RemoveIdeaInputable(int processId, string connectionId) {
      if (processId <= 0) {
        return;
      }

      lock (IdeaInputStateLock) {
        IdeaInputState state;
        if (!IdeaInputStates.TryGetValue(processId, out state)) {
          return;
        }

        if (string.IsNullOrEmpty(connectionId) ||
            string.Equals(state.ConnectionId, connectionId, StringComparison.Ordinal)) {
          IdeaInputStates.Remove(processId);
        }
      }
    }

    private static bool TryGetIdeaInputable(IntPtr foreground, out bool inputable) {
      inputable = false;
      if (foreground == IntPtr.Zero) {
        return false;
      }

      uint processId;
      GetWindowThreadProcessId(foreground, out processId);
      lock (IdeaInputStateLock) {
        IdeaInputState state;
        if (!IdeaInputStates.TryGetValue((int)processId, out state)) {
          return false;
        }

        inputable = state.Inputable;
        return true;
      }
    }

    private static bool IsUiaEditableTarget(IntPtr foregroundOrFocusHwnd) {
      try {
        var focused = System.Windows.Automation.AutomationElement.FocusedElement;
        if (focused == null) {
          return false;
        }

        var processName = GetProcessNameByHwnd(foregroundOrFocusHwnd);
        if (string.IsNullOrWhiteSpace(processName)) {
          processName = GetProcessNameById(focused.Current.ProcessId);
        }

        if (!BelongsToForegroundWindow(focused, foregroundOrFocusHwnd)) {
          return false;
        }

        var walker = System.Windows.Automation.TreeWalker.ControlViewWalker;
        var current = focused;
        int depth = 0;
        while (current != null && depth < 10) {
          if (IsUiaElementEditable(current, processName)) {
            return true;
          }

          current = walker.GetParent(current);
          depth++;
        }

        return false;
      } catch (System.Windows.Automation.ElementNotAvailableException) {
        return false;
      } catch (InvalidOperationException) {
        return false;
      } catch (COMException) {
        return false;
      }
    }

    private static bool IsNativeEditableTargetByForeground(IntPtr foregroundHwnd) {
      if (foregroundHwnd == IntPtr.Zero) {
        return false;
      }

      var className = GetClassName(foregroundHwnd);
      var processName = GetProcessNameByHwnd(foregroundHwnd);

      if (string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase)) {
        return false;
      }

      return false;
    }

    private static bool BelongsToForegroundWindow(System.Windows.Automation.AutomationElement element, IntPtr foregroundOrFocusHwnd) {
      int nativeHandle;
      int elementProcessId;
      try {
        nativeHandle = element.Current.NativeWindowHandle;
        elementProcessId = element.Current.ProcessId;
      } catch (System.Windows.Automation.ElementNotAvailableException) {
        return false;
      }

      uint targetProcessId;
      GetWindowThreadProcessId(foregroundOrFocusHwnd, out targetProcessId);
      if (targetProcessId != 0 && elementProcessId != (int)targetProcessId) {
        return false;
      }

      if (nativeHandle == 0) {
        return targetProcessId != 0;
      }

      var elementTop = WindowApi.GetTopParent(new IntPtr(nativeHandle));
      var targetTop = WindowApi.GetTopParent(foregroundOrFocusHwnd);

      if (elementTop == IntPtr.Zero || targetTop == IntPtr.Zero) {
        return targetProcessId != 0;
      }

      return elementTop == targetTop;
    }

    private static bool IsUiaElementEditable(System.Windows.Automation.AutomationElement element, string processName) {
      if (element == null) {
        return false;
      }

      bool isEnabled;
      try {
        isEnabled = element.Current.IsEnabled;
      } catch (System.Windows.Automation.ElementNotAvailableException) {
        return false;
      }

      if (!isEnabled) {
        return false;
      }

      var controlType = element.Current.ControlType;
      var className = element.Current.ClassName ?? string.Empty;
      bool hasTextPattern = element.TryGetCurrentPattern(System.Windows.Automation.TextPattern.Pattern, out _);
      bool isKeyboardFocusable = element.Current.IsKeyboardFocusable;
      bool hasKeyboardFocus = element.Current.HasKeyboardFocus;

      // VSCode 特殊处理：只认明确的输入控件，避免资源管理器和聊天正文误判。
      if (IsVSCodeProcess(processName)) {
        if (controlType == System.Windows.Automation.ControlType.Tree ||
            controlType == System.Windows.Automation.ControlType.List ||
            controlType == System.Windows.Automation.ControlType.Button ||
            controlType == System.Windows.Automation.ControlType.Menu ||
            controlType == System.Windows.Automation.ControlType.MenuBar ||
            controlType == System.Windows.Automation.ControlType.Tab ||
            controlType == System.Windows.Automation.ControlType.ToolBar) {
          return false;
        }

        if (controlType == System.Windows.Automation.ControlType.Edit ||
            controlType == System.Windows.Automation.ControlType.ComboBox) {
          return hasKeyboardFocus || isKeyboardFocusable;
        }

        object vsCodePattern;
        if (element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out vsCodePattern)) {
          var valuePattern = vsCodePattern as System.Windows.Automation.ValuePattern;
          if (valuePattern != null && !valuePattern.Current.IsReadOnly && hasKeyboardFocus) {
            return true;
          }
        }

        if ((controlType == System.Windows.Automation.ControlType.Document ||
             controlType == System.Windows.Automation.ControlType.Custom ||
             controlType == System.Windows.Automation.ControlType.Pane) &&
            hasKeyboardFocus && IsVSCodeInputClass(className)) {
          return true;
        }

        return false;
      }

      // Explorer 特殊处理：只信任真正拿到焦点的编辑类控件，避免在文件列表等区域误报。
      if (string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase)) {
        if (controlType == System.Windows.Automation.ControlType.Edit) {
          return hasKeyboardFocus;
        }

        if (controlType == System.Windows.Automation.ControlType.ComboBox) {
          return hasKeyboardFocus && hasTextPattern;
        }

        return false;
      }

      object pattern;
      if (element.TryGetCurrentPattern(System.Windows.Automation.ValuePattern.Pattern, out pattern)) {
        var valuePattern = pattern as System.Windows.Automation.ValuePattern;
        if (valuePattern != null && !valuePattern.Current.IsReadOnly) {
          if (controlType == System.Windows.Automation.ControlType.Edit ||
              controlType == System.Windows.Automation.ControlType.ComboBox) {
            return hasKeyboardFocus || isKeyboardFocusable;
          }
        }
      }

      if (controlType == System.Windows.Automation.ControlType.Edit) {
        return hasKeyboardFocus;
      }

      if (controlType == System.Windows.Automation.ControlType.ComboBox) {
        return hasKeyboardFocus && (hasTextPattern || isKeyboardFocusable);
      }

      return false;
    }

    private static bool IsVSCodeProcess(string processName) {
      if (string.IsNullOrWhiteSpace(processName)) {
        return false;
      }

      var p = processName.Trim();
      return p.Equals("code", StringComparison.OrdinalIgnoreCase) ||
             p.Equals("code - insiders", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVSCodeInputClass(string className) {
      if (string.IsNullOrWhiteSpace(className)) {
        return false;
      }

      var cls = className.Trim();
      return cls.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0 ||
             cls.IndexOf("Edit", StringComparison.OrdinalIgnoreCase) >= 0 ||
             cls.IndexOf("Input", StringComparison.OrdinalIgnoreCase) >= 0 ||
             cls.IndexOf("Monaco", StringComparison.OrdinalIgnoreCase) >= 0 ||
             cls.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static bool IsWpfEditableTarget(DependencyObject focusedElement) {
      if (focusedElement == null) {
        return false;
      }

      var passwordBox = FindAncestorOrSelf<PasswordBox>(focusedElement);
      if (passwordBox != null) {
        return passwordBox.IsEnabled && passwordBox.IsVisible;
      }

      var textBoxBase = FindAncestorOrSelf<TextBoxBase>(focusedElement);
      if (textBoxBase != null) {
        return textBoxBase.IsEnabled && textBoxBase.IsVisible && !textBoxBase.IsReadOnly;
      }

      var comboBox = FindAncestorOrSelf<ComboBox>(focusedElement);
      if (comboBox != null && comboBox.IsEditable) {
        return comboBox.IsEnabled && comboBox.IsVisible;
      }

      return false;
    }

    private static bool IsNativeEditableTarget(IntPtr hwnd, WindowApi.GUITHREADINFO guiInfo) {
      if (hwnd == IntPtr.Zero || !IsWindowEnabled(hwnd)) {
        return false;
      }

      var className = GetClassName(hwnd);
      var processName = GetProcessNameByHwnd(hwnd);
      if (string.IsNullOrWhiteSpace(className)) {
        if (string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase)) {
          return false;
        }

        return HasCaret(guiInfo) && HasImeContext(hwnd);
      }

      className = className.Trim();
      var classNameUpper = className.ToUpperInvariant();

      if (classNameUpper == "EDIT" ||
          classNameUpper.StartsWith("RICHEDIT", StringComparison.Ordinal) ||
          classNameUpper.Contains(".EDIT.") ||
          classNameUpper.Contains("RICHEDIT")) {
        return WindowApi.SendMessage(hwnd, EM_GETREADONLY, 0, 0) == 0;
      }

      if (classNameUpper == "SCINTILLA") {
        return true;
      }

      if (classNameUpper.StartsWith("CHROME_WIDGETWIN", StringComparison.Ordinal) ||
          classNameUpper.Contains("CHROME") || classNameUpper.Contains("WEBVIEW") || classNameUpper.Contains("RENDERWIDGET")) {
        return false;
      }

      if (string.Equals(processName, "explorer", StringComparison.OrdinalIgnoreCase)) {
        return false;
      }

      return HasCaret(guiInfo) && HasImeContext(hwnd);
    }

    private static bool HasCaret(WindowApi.GUITHREADINFO guiInfo) {
      return guiInfo.hwndCaret != IntPtr.Zero;
    }

    private static bool HasCaretRect(WindowApi.GUITHREADINFO guiInfo) {
      var rect = guiInfo.rectCaret;
      return rect.Left != 0 || rect.Top != 0 || rect.Right != 0 || rect.Bottom != 0;
    }

    private static string GetProcessNameById(int processId) {
      if (processId <= 0) {
        return string.Empty;
      }

      try {
        return Process.GetProcessById(processId).ProcessName;
      } catch {
        return string.Empty;
      }
    }

    private static string GetProcessNameByHwnd(IntPtr hwnd) {
      if (hwnd == IntPtr.Zero) {
        return string.Empty;
      }

      try {
        uint processId;
        GetWindowThreadProcessId(hwnd, out processId);
        return GetProcessNameById((int)processId);
      } catch {
        return string.Empty;
      }
    }

    private static bool IsCurrentProcessWindow(IntPtr hwnd) {
      if (hwnd == IntPtr.Zero) {
        return false;
      }

      uint processId;
      GetWindowThreadProcessId(hwnd, out processId);
      return processId == (uint)Process.GetCurrentProcess().Id;
    }

    private static bool HasImeContext(IntPtr hwnd) {
      IntPtr hImc = ImmGetContext(hwnd);
      if (hImc == IntPtr.Zero) {
        return false;
      }

      ImmReleaseContext(hwnd, hImc);
      return true;
    }

    private static string GetClassName(IntPtr hwnd) {
      StringBuilder sb = new StringBuilder(256);
      int length = WindowApi.GetClassName(hwnd, sb, sb.Capacity);
      return length > 0 ? sb.ToString() : string.Empty;
    }

    private static T FindAncestorOrSelf<T>(DependencyObject obj) where T : DependencyObject {
      var current = obj;
      while (current != null) {
        if (current is T matched) {
          return matched;
        }

        current = GetParent(current);
      }

      return null;
    }

    private static DependencyObject GetParent(DependencyObject obj) {
      if (obj == null) {
        return null;
      }

      if (obj is Visual || obj is Visual3D) {
        return VisualTreeHelper.GetParent(obj);
      }

      if (obj is FrameworkContentElement fce) {
        return fce.Parent;
      }

      if (obj is ContentElement ce) {
        return ContentOperations.GetParent(ce);
      }

      return null;
    }
  }
}
