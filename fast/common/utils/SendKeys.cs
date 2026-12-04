using System;
using System.ComponentModel;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Permissions;
using System.Threading;
using System.Windows.Input;
using Cursor = System.Windows.Forms.Cursor;

namespace fast.utils {
  /// <summary>Win32 declarations for simulated keyboard and mouse input.</summary>
  internal static class NativeInputMethods {
    internal const int VirtualKeyShift = 0x10;
    // VkKeyScan packs modifier state into the high byte and the virtual key into the low byte.
    internal const int VirtualKeyShiftMask = 0x0100;
    internal const int VirtualKeyCodeMask = 0x00FF;

    internal const int KeyEventExtendedKey = 0x0001;
    internal const int KeyEventKeyUp = 0x0002;
    internal const int KeyEventUnicode = 0x0004;
    internal const int KeyEventScanCode = 0x0008;

    internal const int MouseEventVirtualDesktop = 0x4000;

    internal const int VirtualScreenLeftMetric = 76;
    internal const int VirtualScreenTopMetric = 77;
    internal const int VirtualScreenWidthMetric = 78;
    internal const int VirtualScreenHeightMetric = 79;

    internal const int XButton1 = 0x0001;
    internal const int XButton2 = 0x0002;
    internal const int WheelDelta = 120;

    internal const int InputMouse = 0;
    internal const int InputKeyboard = 1;

    // Preserve Win32 structure and field names for comparison with the native declarations.
    [StructLayout(LayoutKind.Sequential)]
    internal struct INPUT {
      internal int type;
      internal INPUTUNION union;
    }

    [StructLayout(LayoutKind.Explicit)]
    internal struct INPUTUNION {
      [FieldOffset(0)] internal MOUSEINPUT mouseInput;
      [FieldOffset(0)] internal KEYBDINPUT keyboardInput;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MOUSEINPUT {
      internal int dx;
      internal int dy;
      internal int mouseData;
      internal int dwFlags;
      internal int time;
      internal IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct KEYBDINPUT {
      internal short wVk;
      internal short wScan;
      internal int dwFlags;
      internal int time;
      internal IntPtr dwExtraInfo;
    }

    [Flags]
    internal enum MouseInputFlags {
      Move = 0x0001,
      LeftDown = 0x0002,
      LeftUp = 0x0004,
      RightDown = 0x0008,
      RightUp = 0x0010,
      MiddleDown = 0x0020,
      MiddleUp = 0x0040,
      XDown = 0x0080,
      XUp = 0x0100,
      Wheel = 0x0800,
      Absolute = 0x8000,
    }

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Auto)]
    internal static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    internal static extern int MapVirtualKey(int nVirtKey, int nMapType);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int SendInput(int nInputs, ref INPUT input, int cbSize);

    /// <summary>Injects an ordered batch without interleaving other keyboard events.</summary>
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern int SendInput(int nInputs, [In] INPUT[] inputs, int cbSize);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern short VkKeyScan(char ch);

    /// <summary>Reads the current system key state independently of a thread's input queue.</summary>
    [DllImport("user32.dll")]
    internal static extern short GetAsyncKeyState(int virtualKey);
  }

  /// <summary>Simulates mouse movement, button presses and wheel input.</summary>
  public static class Mouse {
    private static readonly Random ClickDelayRandom = new Random();

    /// <summary>Clicks a mouse button.</summary>
    public static void Click(MouseButton mouseButton) {
      F.isClicking = true;
      try {
        Down(mouseButton);
        Thread.Sleep(90 + ClickDelayRandom.Next(1, 50));
        Up(mouseButton);
      } finally {
        F.isClicking = false;
      }
    }

    /// <summary>Double-clicks a mouse button.</summary>
    public static void DoubleClick(MouseButton mouseButton) {
      Click(mouseButton);
      Click(mouseButton);
    }

    /// <summary>Performs a mouse-down operation for a specified mouse button.</summary>
    public static void Down(MouseButton mouseButton) {
      switch (mouseButton) {
        case MouseButton.Left:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.LeftDown);
          break;
        case MouseButton.Right:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.RightDown);
          break;
        case MouseButton.Middle:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.MiddleDown);
          break;
        case MouseButton.XButton1:
          SendMouseInput(0, 0, NativeInputMethods.XButton1, NativeInputMethods.MouseInputFlags.XDown);
          break;
        case MouseButton.XButton2:
          SendMouseInput(0, 0, NativeInputMethods.XButton2, NativeInputMethods.MouseInputFlags.XDown);
          break;
        default:
          throw new InvalidOperationException("Unsupported MouseButton input.");
      }
    }

    /// <summary>Moves relative to the foreground window; negative coordinates count from its right or bottom edge.</summary>
    /// <param name="point">Offset from the window edges, in screen pixels.</param>
    public static void Move(Point point) {
      WindowApi.RECT topWindowRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(WindowApi.GetForegroundWindow(), ref topWindowRect);

      WaitForClickToFinish();
      SendMouseInput(
        point.X >= 0 ? point.X + topWindowRect.Left : point.X + topWindowRect.Right,
        point.Y >= 0 ? point.Y + topWindowRect.Top : point.Y + topWindowRect.Bottom,
        0,
        NativeInputMethods.MouseInputFlags.Move | NativeInputMethods.MouseInputFlags.Absolute
      );
    }

    /// <summary>Moves relative to the foreground window; negative coordinates count from its right or bottom edge.</summary>
    public static void Move(int x, int y) {
      Move(new Point(x, y));
    }

    /// <summary>Moves to absolute screen coordinates.</summary>
    public static void MoveTo(int x, int y) {
      MoveTo(new Point(x, y));
    }

    /// <summary>Waits up to two seconds for an automated click to finish.</summary>
    private static void WaitForClickToFinish() {
      DateTime startedAt = DateTime.Now;
      while (F.isClicking) {
        if (DateTime.Now.Subtract(startedAt).TotalMilliseconds > 2_000) break;
        Thread.Sleep(10);
      }
    }

    /// <summary>Moves to absolute screen coordinates.</summary>
    public static void MoveTo(Point point) {
      WaitForClickToFinish();
      SendMouseInput(
        point.X,
        point.Y,
        0,
        NativeInputMethods.MouseInputFlags.Move | NativeInputMethods.MouseInputFlags.Absolute
      );
    }

    /// <summary>Moves to the screen origin and releases pressed mouse buttons.</summary>
    public static void Reset() {
      MoveTo(new Point(0, 0));

      if (System.Windows.Input.Mouse.LeftButton == MouseButtonState.Pressed) {
        SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.LeftUp);
      }

      if (System.Windows.Input.Mouse.MiddleButton == MouseButtonState.Pressed) {
        SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.MiddleUp);
      }

      if (System.Windows.Input.Mouse.RightButton == MouseButtonState.Pressed) {
        SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.RightUp);
      }

      if (System.Windows.Input.Mouse.XButton1 == MouseButtonState.Pressed) {
        SendMouseInput(0, 0, NativeInputMethods.XButton1, NativeInputMethods.MouseInputFlags.XUp);
      }

      if (System.Windows.Input.Mouse.XButton2 == MouseButtonState.Pressed) {
        SendMouseInput(0, 0, NativeInputMethods.XButton2, NativeInputMethods.MouseInputFlags.XUp);
      }
    }

    /// <summary>Simulates scrolling of the mouse wheel up or down.</summary>
    /// <param name="lines">Wheel detents, positive for up and negative for down; the target controls the scroll distance.</param>
    public static void Scroll(double lines) {
      int amount = (int)(NativeInputMethods.WheelDelta * lines);
      SendMouseInput(0, 0, amount, NativeInputMethods.MouseInputFlags.Wheel);
    }

    /// <summary>Performs a mouse-up operation for a specified mouse button.</summary>
    public static void Up(MouseButton mouseButton) {
      switch (mouseButton) {
        case MouseButton.Left:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.LeftUp);
          break;
        case MouseButton.Right:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.RightUp);
          break;
        case MouseButton.Middle:
          SendMouseInput(0, 0, 0, NativeInputMethods.MouseInputFlags.MiddleUp);
          break;
        case MouseButton.XButton1:
          SendMouseInput(0, 0, NativeInputMethods.XButton1, NativeInputMethods.MouseInputFlags.XUp);
          break;
        case MouseButton.XButton2:
          SendMouseInput(0, 0, NativeInputMethods.XButton2, NativeInputMethods.MouseInputFlags.XUp);
          break;
        default:
          throw new InvalidOperationException("Unsupported MouseButton input.");
      }
    }

    /// <summary>Increments the cursor display counter through Windows Forms.</summary>
    public static void Show() {
      Cursor.Show();
    }

    /// <summary>Sends mouse input.</summary>
    /// <param name="x">x coordinate</param>
    /// <param name="y">y coordinate</param>
    /// <param name="data">Wheel delta or X-button identifier, depending on the flags.</param>
    /// <param name="flags">Mouse event flags.</param>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    private static void SendMouseInput(int x, int y, int data, NativeInputMethods.MouseInputFlags flags) {
      PermissionSet permissions = new PermissionSet(PermissionState.Unrestricted);
      permissions.Demand();
      F.movePointAuto.X = x;
      F.movePointAuto.Y = y;
      int inputFlags = (int)flags;

      if ((inputFlags & (int)NativeInputMethods.MouseInputFlags.Absolute) != 0) {
        // Absolute position requires normalized coordinates.
        NormalizeCoordinates(ref x, ref y);
        inputFlags |= NativeInputMethods.MouseEventVirtualDesktop;
      }

      NativeInputMethods.INPUT input = new NativeInputMethods.INPUT();
      input.type = NativeInputMethods.InputMouse;
      input.union.mouseInput.dx = x;
      input.union.mouseInput.dy = y;
      input.union.mouseInput.mouseData = data;
      input.union.mouseInput.dwFlags = inputFlags;
      input.union.mouseInput.time = 0;

      input.union.mouseInput.dwExtraInfo = new IntPtr(888);

      if (NativeInputMethods.SendInput(1, ref input, Marshal.SizeOf(input)) == 0) {
        throw new Win32Exception(Marshal.GetLastWin32Error());
      }
    }

    /// <summary>Converts screen pixels to absolute input coordinates on the virtual desktop.</summary>
    private static void NormalizeCoordinates(ref int x, ref int y) {
      int screenWidth = NativeInputMethods.GetSystemMetrics(NativeInputMethods.VirtualScreenWidthMetric);
      int screenHeight = NativeInputMethods.GetSystemMetrics(NativeInputMethods.VirtualScreenHeightMetric);
      int screenLeft = NativeInputMethods.GetSystemMetrics(NativeInputMethods.VirtualScreenLeftMetric);
      int screenTop = NativeInputMethods.GetSystemMetrics(NativeInputMethods.VirtualScreenTopMetric);

      // Target each pixel's center to avoid rounding into an adjacent pixel.
      x = ((x - screenLeft) * 65536) / screenWidth + 65536 / (screenWidth * 2);
      y = ((y - screenTop) * 65536) / screenHeight + 65536 / (screenHeight * 2);
    }
  }

  /// <summary>Simulates keyboard input and replays captured key events.</summary>
  public static class Keyboard {
    private static readonly IntPtr ManualReplayTag = new IntPtr(Guid.NewGuid().GetHashCode() | 1);
    private static readonly IntPtr AutomaticReplayTag = new IntPtr((Guid.NewGuid().GetHashCode() & ~1) | 2);
    private static readonly IntPtr LeaderReplayTag = new IntPtr(ManualReplayTag.ToInt64() ^ 2);

    /// <summary>Presses down a key.</summary>
    public static void Press(Key key) {
      SendKeyboardInput(key, true);
    }

    /// <summary>Releases a key.</summary>
    public static void Release(Key key) {
      SendKeyboardInput(key, false);
    }

    /// <summary>Releases keys reported as pressed by WPF.</summary>
    public static void Reset() {
      foreach (Key key in Enum.GetValues(typeof(Key))) {
        if (key != Key.None && (System.Windows.Input.Keyboard.GetKeyStates(key) & KeyStates.Down) > 0) {
          Release(key);
        }
      }
    }

    /// <summary>Presses and releases the specified key.</summary>
    public static void Type(Key key) {
      Press(key);
      Release(key);
    }

    /// <summary>Sends a complete shortcut without interleaving other input between its down/up events.</summary>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    internal static void TypeChord(Key[] keys) {
      new PermissionSet(PermissionState.Unrestricted).Demand();
      var inputs = keys.Select(key => CreateKeyboardInput(key, true, true))
        .Concat(keys.Reverse().Select(key => CreateKeyboardInput(key, false, true))).ToArray();
      SendKeyboardInputs(inputs);
    }

    /// <summary>Replays one captured manual leader edge using the current Windows input time.</summary>
    internal static bool SendVirtualKey(Key key, bool press) {
      return SendKeyboardInput(key, press, false, true);
    }

    /// <summary>Replays a captured manual leader pair in one uninterrupted input batch.</summary>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    internal static int TypeVirtualKey(Key key) {
      new PermissionSet(PermissionState.Unrestricted).Demand();
      var down = CreateKeyboardInput(key, true, false);
      down.union.keyboardInput.dwExtraInfo = LeaderReplayTag;
      var up = CreateKeyboardInput(key, false, false);
      up.union.keyboardInput.dwExtraInfo = LeaderReplayTag;
      return NativeInputMethods.SendInput(2, new[] { down, up }, Marshal.SizeOf(down));
    }

    /// <summary>Identifies captured input whose hook-side processing has already completed.</summary>
    internal static bool TryGetReplayOrigin(uint flags, IntPtr extraInfo, out bool manual) {
      manual = extraInfo == ManualReplayTag || extraInfo == LeaderReplayTag;
      return (flags & 0x10) != 0 && (manual || extraInfo == AutomaticReplayTag);
    }

    /// <summary>Keeps generated leader text subject to the existing manual-only window guard.</summary>
    internal static bool IsLeaderReplay(IntPtr extraInfo) {
      return extraInfo == LeaderReplayTag;
    }

    /// <summary>Replays one captured edge with its key metadata and input origin.</summary>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    internal static bool ReplayInput(uint virtualKey, uint scanCode, uint flags, bool manual) {
      new PermissionSet(PermissionState.Unrestricted).Demand();
      var unicode = virtualKey == 0xE7;
      var input = new NativeInputMethods.INPUT {
        type = NativeInputMethods.InputKeyboard,
        union = new NativeInputMethods.INPUTUNION {
          keyboardInput = new NativeInputMethods.KEYBDINPUT {
            wVk = unicode ? (short)0 : unchecked((short)virtualKey),
            wScan = unchecked((short)scanCode),
            dwFlags = (unicode ? NativeInputMethods.KeyEventUnicode :
                      ((flags & 1) != 0 ? NativeInputMethods.KeyEventExtendedKey : 0)) |
                      ((flags & 0x80) != 0 ? NativeInputMethods.KeyEventKeyUp : 0),
            dwExtraInfo = manual ? ManualReplayTag : AutomaticReplayTag
          }
        }
      };
      return NativeInputMethods.SendInput(1, ref input, Marshal.SizeOf(input)) == 1;
    }

    /// <summary>Types text using the current keyboard layout, with Unicode fallback for unsupported characters.</summary>
    /// <param name="text">The text to type.</param>
    /// <remarks>Mapped keys retain the caller's held modifiers and Caps Lock state.</remarks>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    public static void Type(string text) {
      if (text == null) throw new ArgumentNullException(nameof(text));
      if (text.Length == 0) return;
      new PermissionSet(PermissionState.Unrestricted).Demand();
      // Thread-local queued state can miss a held Shift; snapshot the system state before injecting input.
      bool shiftWasDown = (NativeInputMethods.GetAsyncKeyState(NativeInputMethods.VirtualKeyShift) & 0x8000) != 0;

      foreach (char c in text) {
        int virtualKey = NativeInputMethods.VkKeyScan(c);
        Key key = virtualKey == -1 ? Key.None : KeyInterop.KeyFromVirtualKey(virtualKey & NativeInputMethods.VirtualKeyCodeMask);
        // Ctrl/Alt and layout-specific modifiers can trigger shortcuts; send those characters as text.
        bool useUnicode = key == Key.None ||
          (virtualKey & ~(NativeInputMethods.VirtualKeyShiftMask | NativeInputMethods.VirtualKeyCodeMask)) != 0;
        var down = useUnicode
          ? new NativeInputMethods.INPUT {
            type = NativeInputMethods.InputKeyboard,
            union = new NativeInputMethods.INPUTUNION {
              keyboardInput = new NativeInputMethods.KEYBDINPUT {
                wScan = unchecked((short)c),
                dwFlags = NativeInputMethods.KeyEventUnicode
              }
            }
          }
          : CreateKeyboardInput(key, true, true);
        var up = down;
        up.union.keyboardInput.dwFlags |= NativeInputMethods.KeyEventKeyUp;
        bool pressShift = !useUnicode && (virtualKey & NativeInputMethods.VirtualKeyShiftMask) != 0 &&
          !shiftWasDown;

        SendKeyboardInputs(pressShift
          ? new[] { CreateKeyboardInput(Key.RightShift, true, true), down, up, CreateKeyboardInput(Key.RightShift, false, true) }
          : new[] { down, up });
      }
    }

    /// <summary>Sends balanced keyboard events, releasing inserted key presses if the batch is incomplete.</summary>
    private static void SendKeyboardInputs(NativeInputMethods.INPUT[] inputs) {
      int sent = NativeInputMethods.SendInput(inputs.Length, inputs, Marshal.SizeOf(inputs[0]));
      int error = sent == inputs.Length ? 0 : Marshal.GetLastWin32Error();
      if (sent == inputs.Length) return;

      for (int i = sent - 1; i >= 0; i--) {
        if ((inputs[i].union.keyboardInput.dwFlags & NativeInputMethods.KeyEventKeyUp) != 0) continue;
        if (inputs.Take(sent).Skip(i + 1).Any(input =>
            input.union.keyboardInput.wVk == inputs[i].union.keyboardInput.wVk &&
            input.union.keyboardInput.wScan == inputs[i].union.keyboardInput.wScan &&
            (input.union.keyboardInput.dwFlags & NativeInputMethods.KeyEventKeyUp) != 0)) continue;
        var release = inputs[i];
        release.union.keyboardInput.dwFlags |= NativeInputMethods.KeyEventKeyUp;
        NativeInputMethods.SendInput(1, ref release, Marshal.SizeOf(release));
      }

      throw new Win32Exception(error, "Keyboard input was not fully inserted; the target may have received part of the input.");
    }

    /// <summary>Injects keyboard input into the system.</summary>
    /// <param name="press">True to inject a key press, false to inject a key release.</param>
    /// <param name="useScanCode">True to identify the key by scan code; false to use its virtual key.</param>
    /// <param name="manualReplay">True for captured leader text that needs manual bookkeeping and automatic-input protection.</param>
    [PermissionSet(SecurityAction.Assert, Name = "FullTrust")]
    private static bool SendKeyboardInput(Key key, bool press, bool useScanCode = true, bool manualReplay = false) {
      PermissionSet permissions = new PermissionSet(PermissionState.Unrestricted);
      permissions.Demand();

      var input = CreateKeyboardInput(key, press, useScanCode);
      if (manualReplay) input.union.keyboardInput.dwExtraInfo = LeaderReplayTag;
      return NativeInputMethods.SendInput(1, ref input, Marshal.SizeOf(input)) == 1;
    }

    /// <summary>Builds a keyboard event with consistent key metadata and the current Windows input time.</summary>
    private static NativeInputMethods.INPUT CreateKeyboardInput(Key key, bool press, bool useScanCode) {
      NativeInputMethods.INPUT input = new NativeInputMethods.INPUT();
      input.type = NativeInputMethods.InputKeyboard;
      input.union.keyboardInput.wVk = (short)KeyInterop.VirtualKeyFromKey(key);
      input.union.keyboardInput.wScan = (short)NativeInputMethods.MapVirtualKey(input.union.keyboardInput.wVk, 0);

      int inputFlags = 0;

      if (useScanCode && input.union.keyboardInput.wScan > 0) {
        inputFlags |= NativeInputMethods.KeyEventScanCode;
      }

      if (!press) {
        inputFlags |= NativeInputMethods.KeyEventKeyUp;
      }

      input.union.keyboardInput.dwFlags = inputFlags;

      if (ExtendedKeys.Contains(key)) {
        input.union.keyboardInput.dwFlags |= NativeInputMethods.KeyEventExtendedKey;
      }

      input.union.keyboardInput.time = 0;
      input.union.keyboardInput.dwExtraInfo = new IntPtr(0);

      return input;
    }

    // Keys currently sent with KEYEVENTF_EXTENDEDKEY; WPF uses Key.Return for both Enter keys.
    private static readonly Key[] ExtendedKeys =
      new Key[] {
        Key.RightAlt,
        Key.RightCtrl,
        Key.NumLock,
        Key.Insert,
        Key.Delete,
        Key.Home,
        Key.End,
        Key.Prior,
        Key.Next,
        Key.Up,
        Key.Down,
        Key.Left,
        Key.Right,
        Key.Apps,
        Key.RWin,
        Key.LWin
      };
  }
}
