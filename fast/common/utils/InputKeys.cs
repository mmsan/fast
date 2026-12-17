using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Input;
using MessageBox = System.Windows.MessageBox;
using Point = System.Drawing.Point;

namespace fast.utils {
  /// <summary>
  /// 模拟键盘输入
  /// <!--
  /// 使用：
  /// 1. a c d e　➞　acde
  /// 2. Ctrl Shift Alt c d　➞　Ctrl+Shift+Alt+C  (最后的'd'将被忽略)
  /// 3. "这里是要输入的字符串"　➞　在焦点处输入:这里是要输入的字符串
  /// 4. 自定义脚本
  ///     // ➞ 注释
  ///     sleep 200　➞　等待200ms
  ///     waitClose(查找) ➞ 等待名为'查找'的窗口关闭
  ///     waitShow(查找) ➞ 等待名为'查找'的窗口显示最前面(参数:可以是窗口名|类名, 支持正则表达式)
  ///     moveto(100,100) ➞ 将鼠标移动到坐标处(绝对坐标)
  ///     move(100,100) ➞ 将鼠标移动到坐标处(相对顶端窗口的坐标)
  ///     clickLeft ➞ 点击鼠标左键
  ///     clickRight ➞ 点击鼠标右键
  ///     click(100,100) ➞ moveto(100,100) + clickLeft
  ///     copy(内容) ➞ 将括号内的字符复制到剪切板
  ///     press(a) release(a) ➞ 按下|释放 按键
  ///     copyFromRedis() ➞ 将括号内的字符复制到剪切板 key: ●clipboard (不在这里实现 在fast中实现)
  /// 
  /// 优先级：4　➞　3　➞　2　➞　1
  /// -->
  /// </summary>
  public static class InputKeys {
    [ThreadStatic] internal static bool UnsafeDeleteBlocked;

    static Dictionary<string, Key> keys = new Dictionary<string, Key>();

    static Dictionary<string, string> keysMap = new Dictionary<string, string> {
      #region kvs

      { "enter", "Return" },
      { "`", "Oem3" },
      { "~", "Oem3" },
      { "1", "D1" },
      { "!", "D1" },
      { "2", "D2" },
      { "@", "D2" },
      { "3", "D3" },
      { "#", "D3" },
      { "4", "D4" },
      { "$", "D4" },
      { "5", "D5" },
      { "%", "D5" },
      { "6", "D6" },
      { "^", "D6" },
      { "7", "D7" },
      { "&", "D7" },
      { "8", "D8" },
      { "*", "D8" },
      { "9", "D9" },
      { "(", "D9" },
      { "0", "D0" },
      { ")", "D0" },
      { "-", "OemMinus" },
      { "_", "OemMinus" },
      { "=", "OemPlus" },
      { "+", "OemPlus" },
      { "back", "Back" },
      { "backspace", "Back" },
      { "[", "OemOpenBrackets" },
      { "{", "OemOpenBrackets" },
      { "]", "Oem6" },
      { "}", "Oem6" },
      { "\\", "Oem5" },
      { "|", "Oem5" },
      { ";", "Oem1" },
      { ":", "Oem1" },
      { "'", "OemQuotes" },
      { "\"", "OemQuotes" },
      { ",", "OemComma" },
      { "<", "OemComma" },
      { ".", "OemPeriod" },
      { ">", "OemPeriod" },
      { "?", "OemQuestion" },
      { "/", "OemQuestion" },
      { "esc", "Escape" },
      { "tab", "Tab" },

      #endregion
    };


    public static Dictionary<string, Keys> keysForWinForm = new Dictionary<string, Keys>();

    static InputKeys() {
      foreach (Key k in Enum.GetValues(typeof(Key))) {
        keys[k.ToString().ToUpper()] = k;
      }


      foreach (Keys k in Enum.GetValues(typeof(Keys))) {
        keysForWinForm[k.ToString().ToUpper()] = k;
      }


      keysForWinForm["OEM2"] = Keys.Oem2;
      keysForWinForm["OEM3"] = Keys.Oem3;
      keysForWinForm["OEM4"] = Keys.Oem4;

      foreach (var k in keysMap.Keys) {
        var v = keysMap[k].ToUpper();
        var kk = k.ToUpper();
        if (keys.ContainsKey(v)) {
          keys[kk] = keys[v];
        }

        if (keysForWinForm.ContainsKey(v)) {
          keysForWinForm[kk] = keysForWinForm[v];
        }
      }
    }


    #region 模拟键盘输入

    /// <summary>
    /// 模拟键盘输入
    /// </summary>
    /// <param name="hwnd">目标窗口句柄</param>
    /// <param name="script"></param>
    /// <returns>是否响应</returns>
    public static bool Input(IntPtr hwnd, string script) {
      if (string.IsNullOrWhiteSpace(script)) return false;
      var script2 = script.Trim();
      var keyNamesUpper = script2.ToUpper();

      var keyN = GetKey(keyNamesUpper);
      if (keyN != null) //单个键
      {
        var key = (Key)keyN;
        RejectUnsafeDelete(key);
        Keyboard.Press(key);
        Keyboard.Release(key);
        return true;
      } else {
        // 自定义脚本
        var reuslt = MScript(script2, keyNamesUpper);
        if (reuslt == null) return false;
        if (reuslt.Value) return true;

        //输入字符串
        if (IsInputString(script2)) {
          var inputString = RemoveOutQuotationMarks(script2);

          var topInputInfo = WindowApi.GetGuiThreadInfo(hwnd);
          if (topInputInfo != null) {
            var inputHwnd = topInputInfo.Value.hwndCaret; //光标所在句柄
            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = topInputInfo.Value.hwndFocus;
            }

            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = topInputInfo.Value.hwndActive;
            }

            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = hwnd;
            }

            WindowApi.InputStrUsePostMessage(inputHwnd, inputString);
          } else {
            WindowApi.InputStrUsePostMessage(hwnd, inputString);
            return true;
          }

          return true;
        }


        //组合键
        var keys = keyNamesUpper.Split(' ');
        var hasShift = keys.Contains("SHIFT");
        var hasCtrl = keys.Contains("CTRL");
        var hasAlt = keys.Contains("ALT");
        var hasWin = keys.Contains("WIN");
        if (IsComb(keyNamesUpper) && (hasShift || hasCtrl || hasAlt || hasWin)) //组合键  Ctrl C
        {
          if (hasShift && keys.Any(key => GetKey(key) == Key.Delete)) RejectUnsafeDelete(Key.Delete, true);
          InputCombination(keys, key => Input(hwnd, key));

          return true;
        }


        //多个分离键   如：H e l l o
        if (keys.Length > 1) {
          foreach (var keyName in keys) {
            Input(hwnd, keyName);
          }

          return true;
        }
      }

      return false;
    }

    /// <summary>Blocks permanent deletion against the live shell target before injecting a key.</summary>
    private static void RejectUnsafeDelete(Key key, bool shiftRequested = false) {
      if (key != Key.Delete || (!shiftRequested &&
          (NativeInputMethods.GetAsyncKeyState(NativeInputMethods.VirtualKeyShift) & 0x8000) == 0)) return;
      var windowClass = WindowApi.GetClassName(WindowApi.GetForegroundWindow());
      if (windowClass != "CabinetWClass" && windowClass != "ExploreWClass" &&
          windowClass != "Progman" && windowClass != "WorkerW" && windowClass != "#32769") return;

      UnsafeDeleteBlocked = true;
      F.ReleaseCtrl();
      Keyboard.Release(Key.LWin);
      Keyboard.Release(Key.RWin);
      throw new SilenceException(I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "파일 탐색기와 바탕 화면에서는 Shift+Delete 스크립트를 사용할 수 없습니다. 다른 삭제 방법을 사용하세요.", ["en"] = "Shift+Delete scripts are disabled in File Explorer and on the desktop. Please use another deletion method.",
        ["zh-CN"] = "资源管理器或桌面中的 Shift+Delete 脚本已禁用. 请使用其他删除方式.",
        ["zh-TW"] = "檔案總管或桌面中的 Shift+Delete 指令碼已停用. 請使用其他刪除方式.",
        ["es"] = "Los scripts Shift+Delete están deshabilitados en el Explorador de archivos y el escritorio. Utilice otro método de eliminación.",
        ["ja"] = "エクスプローラーとデスクトップでは Shift+Delete スクリプトは無効です. 別の削除方法を使用してください.",
        ["de"] = "Shift+Delete-Skripte sind im Datei-Explorer und auf dem Desktop deaktiviert. Bitte verwenden Sie eine andere Löschmethode.",
        ["fr"] = "Les scripts Shift+Delete sont désactivés dans l’Explorateur de fichiers et sur le bureau. Utilisez une autre méthode de suppression."
      }));
    }

    private static bool IsComb(string keyNamesUpper) {
      return Regex.IsMatch(keyNamesUpper,
        @"^[A-Za-z0-9 ]+(\s+[`~!@#$%^&*()\-_=+\[{\]}\|;:'"",<.>?/])?(\s+\(\d+\)\s*)?$");
    }


    private static bool isLastInputString = false;
    private static DateTime lastInputKeysDateTime = DateTime.MinValue;
    private static DateTime lastInputStringDateTime = DateTime.MinValue;

    /// <summary>
    /// 模拟键盘输入 字符串复制粘贴
    /// </summary>
    /// <param name="script"></param>
    /// <returns>是否响应</returns>
    public static bool Input(string script) {
      if (string.IsNullOrWhiteSpace(script)) return false;
      var script2 = script.Trim();
      var scriptUpper = script2.ToUpper();

      var keyN = GetKey(scriptUpper);
      if (keyN != null) //单个键
      {
        var key = (Key)keyN;
        RejectUnsafeDelete(key);
        Keyboard.Press(key);
        Keyboard.Release(key);
        return true;
      } else {
        // 自定义脚本
        var reuslt = MScript(script2, scriptUpper);
        if (reuslt == null) return false;
        if (reuslt.Value) return true;


        //输入字符串
        if (IsInputString(script2)) {
          var inputString = RemoveOutQuotationMarks(script2);

          var topHwnd = WindowApi.GetForegroundWindow();

          var topInputInfo = WindowApi.GetGuiThreadInfo(topHwnd);


          if (topInputInfo != null) {
            var inputHwnd = topInputInfo.Value.hwndCaret; //光标所在句柄
            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = topInputInfo.Value.hwndFocus;
            }

            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = topInputInfo.Value.hwndActive;
            }

            if (inputHwnd == IntPtr.Zero) {
              inputHwnd = topHwnd;
            }

            var ts = System.DateTime.Now.Subtract(lastInputKeysDateTime);
            if (!isLastInputString && ts.TotalMilliseconds < 300) {
              Thread.Sleep(300);
            }

            WindowApi.InputStrUsePostMessage(inputHwnd, inputString);
            isLastInputString = true;
            lastInputStringDateTime = DateTime.Now;
            return true;
          }
        }


        var ts2 = System.DateTime.Now.Subtract(lastInputStringDateTime);
        if (!isLastInputString && ts2.TotalMilliseconds < 300) {
          Thread.Sleep(300);
        }

        isLastInputString = false;

        //组合键
        var nKeys = scriptUpper.Split(' ');
        var hasShift = nKeys.Contains("SHIFT");
        var hasCtrl = nKeys.Contains("CTRL");
        var hasAlt = nKeys.Contains("ALT");
        var hasWin = nKeys.Contains("WIN");
        if (IsComb(scriptUpper) && (hasShift || hasCtrl || hasAlt || hasWin)) //组合键  Ctrl C
        {
          if (hasShift && nKeys.Any(key => GetKey(key) == Key.Delete)) RejectUnsafeDelete(Key.Delete, true);
          InputCombination(nKeys, Input);

          lastInputKeysDateTime = DateTime.Now;
          return true;
        }


        //多个分离键   如：H e l l o
        if (nKeys.Length > 1) {
          foreach (var keyName in nKeys) {
            Input(keyName);
          }

          return true;
        }

        lastInputKeysDateTime = DateTime.Now;
      }

      return false;
    }

    /// <summary>Batches ordinary shortcut keys and preserves modifier-wrapped custom script actions.</summary>
    private static void InputCombination(string[] keyNames, Func<string, bool> input) {
      var combination = new List<Key>();
      if (keyNames.Contains("SHIFT")) combination.Add(keyNames.Length == 1 ? Key.LeftShift : Key.RightShift);
      if (keyNames.Contains("CTRL")) combination.Add(Key.RightCtrl);
      if (keyNames.Contains("ALT")) combination.Add(Key.RightAlt);
      if (keyNames.Contains("WIN")) combination.Add(Key.LWin);
      var actions = keyNames.Where(name => name != "SHIFT" && name != "CTRL" && name != "ALT" && name != "WIN").ToArray();
      if (actions.All(name => GetKey(name) != null)) {
        if (actions.Length > 0) {
          var key = GetKey(actions[0]).Value;
          RejectUnsafeDelete(key);
          combination.Add(key);
        }
        Keyboard.TypeChord(combination.ToArray());
        return;
      }

      try {
        foreach (var modifier in combination) Keyboard.Press(modifier);
        foreach (var action in actions) {
          if (input(action)) break;
        }
      } finally {
        foreach (var modifier in combination.AsEnumerable().Reverse()) Keyboard.Release(modifier);
      }
    }

    #endregion


    #region 自定义脚本

    /// <summary>
    /// true 匹配到脚本并执行
    /// false 没有匹配到脚本
    /// null 匹配到脚本但没有执行异常
    /// </summary>
    /// <param name="keyNames"></param>
    /// <param name="keyNamesUpper"></param>
    /// <returns></returns>
    private static bool? MScript(string keyNames, string keyNamesUpper) {
      if (IsComment(keyNames)) return true; // 注释
      if (MSleep(keyNamesUpper)) return true; // 等待

      var waitShowResult = WaitShow(keyNames, keyNamesUpper);
      if (waitShowResult == null || waitShowResult.Value) return waitShowResult; // 等待窗口显示
      if (WaitClose(keyNames, keyNamesUpper)) return true; // 等待窗口关闭
      if (MCopy(keyNames, keyNamesUpper)) return true; // 复制
      if (Moveto(keyNames, keyNamesUpper)) return true; // 鼠标操作
      if (Move(keyNames, keyNamesUpper)) return true; // 鼠标操作
      if (Scroll(keyNames, keyNamesUpper)) return true; // 鼠标滚动
      var clickResult = click(keyNames, keyNamesUpper);
      if (clickResult == null || clickResult.Value) return clickResult; // 点击鼠标左键
      if (ClickLeft(keyNamesUpper)) return true;
      if (ClickRight(keyNamesUpper)) return true;
      if (DownLeft(keyNamesUpper)) return true;
      if (UpLeft(keyNamesUpper)) return true;
      if (DownRight(keyNamesUpper)) return true;
      if (UpRight(keyNamesUpper)) return true;
      if (PressRelease(keyNamesUpper)) return true;
      if (Location(keyNames)) return true; // 文件定位

      return false;
    }


    private static bool IsComment(string keyNames) {
      return Regex.IsMatch(keyNames, "^\\s*//");
    }


    public static string RemoveOutQuotationMarks(string keyNames) {
      var offEnd = Regex.Replace(keyNames, "^\\s*([\']|[\"])", "");
      return Regex.Replace(offEnd, "([\']|[\"])\\s*$", "");
    }


    public static bool IsInputString(string keyNames) {
      return Regex.IsMatch(keyNames, "^\\s*\'[\\s\\S]*\'\\s*$") ||
             Regex.IsMatch(keyNames, "^\\s*\"[\\s\\S]*\"\\s*$");
    }

    private static bool ClickRight(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*CLICKRIGHT");
      if (isMatch) {
        Mouse.Click(MouseButton.Right);
        return true;
      }

      return false;
    }


    private static bool PressRelease(string keyNamesUpper) {
      var isPress = Regex.IsMatch(keyNamesUpper, "^\\s*PRESS\\(");
      var isRelease = Regex.IsMatch(keyNamesUpper, "^\\s*RELEASE\\(");
      if (isPress || isRelease) {
        var k = "";
        if (isPress) {
          k = Regex.Match(keyNamesUpper, @"(?<=PRESS\(\s*).*(?=\s*\))").Value;
        } else {
          k = Regex.Match(keyNamesUpper, @"(?<=RELEASE\(\s*).*(?=\s*\))").Value;
        }

        var key = GetKey(k);
        if (key != null) {
          if (isPress) {
            RejectUnsafeDelete((Key)key);
            Keyboard.Press((Key)key);
          } else {
            Keyboard.Release((Key)key);
          }

          return true;
        }
      }

      return false;
    }


    private static bool DownLeft(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*DOWNLEFT");
      if (isMatch) {
        Mouse.Down(MouseButton.Left);
        return true;
      }

      return false;
    }

    private static bool UpLeft(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*UPLEFT");
      if (isMatch) {
        Mouse.Up(MouseButton.Left);
        return true;
      }

      return false;
    }

    private static bool DownRight(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*DOWNRIGHT");
      if (isMatch) {
        Mouse.Down(MouseButton.Right);
        return true;
      }

      return false;
    }

    private static bool UpRight(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*UPRIGHT");
      if (isMatch) {
        Mouse.Up(MouseButton.Right);
        return true;
      }

      return false;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr ILCreateFromPathW(string path);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr item, uint count, IntPtr children, uint flags);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    /// <summary>Use the input worker's apartment and balance every successful COM initialization.</summary>
    private static bool SelectShellItem(string path) {
      var apartment = Thread.CurrentThread.GetApartmentState();
      if (CoInitializeEx(IntPtr.Zero, apartment == ApartmentState.STA ? 2u : 0u) < 0) return false;
      try {
        var item = ILCreateFromPathW(Path.GetFullPath(path));
        if (item == IntPtr.Zero) return false;
        try {
          return SHOpenFolderAndSelectItems(item, 0, IntPtr.Zero, 0) == 0;
        } finally {
          Marshal.FreeCoTaskMem(item);
        }
      } finally {
        CoUninitialize();
      }
    }

    /// <summary>Reveal a file or folder, falling back to the system Explorer if Shell selection fails.</summary>
    internal static void RevealInExplorer(string path) {
      if (SelectShellItem(path)) return;
      System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo {
        FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
        Arguments = $"/n,/select,\"{path}\"",
        UseShellExecute = false
      })?.Dispose();
    }

    /// <summary>Resolve a location instruction without changing the case of the path.</summary>
    private static bool Location(string keyNames) {
      var match = Regex.Match(keyNames, @"^\s*LOCATION\s*\((.*)\)\s*$", RegexOptions.IgnoreCase);
      if (!match.Success) return false;
      var path = match.Groups[1].Value;
      if (!Directory.Exists(path) && !File.Exists(path)) return true;

      RevealInExplorer(path);
      return true;
    }


    private static bool ClickLeft(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*CLICKLEFT");
      if (isMatch) {
        Mouse.Click(MouseButton.Left);
        return true;
      }

      return false;
    }


    private static bool? click(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*CLICK\\(");
      if (!isMatch) return false;

      keyNames = Regex.Replace(keyNames, @"click", "moveto", RegexOptions.IgnoreCase);
      keyNamesUpper = keyNames.ToUpper();

      var r = Moveto(keyNames, keyNamesUpper);
      if (!r) return null;
      ClickLeft("CLICKLEFT");
      return true;
    }

    private static bool Moveto(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*MOVETO");

      if (isMatch) {
        if (keyNamesUpper.ToLower().Contains("undefined")) return false;

        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.IndexOf(')');
        var argStr = keyNamesUpper.Substring(beginBracket + 1, endBracket - beginBracket - 1);
        var args = argStr.Split(',');
        try {
          args[0] = args[0].Trim();
          args[1] = args[1].Trim();

          if (args[0].Contains(".")) {
            args[0] = args[0].Substring(0, args[0].IndexOf("."));
          }

          if (args[1].Contains(".")) {
            args[1] = args[1].Substring(0, args[1].IndexOf("."));
          }

          if (!Regex.IsMatch(args[0], @"^(\-)?\d+(\.\d+)?$")) {
            return false;
          }

          if (!Regex.IsMatch(args[1], @"^(\-)?\d+(\.\d+)?$")) {
            return false;
          }

          var point = new Point(int.Parse(args[0]),
            int.Parse(args[1]));


          Mouse.MoveTo(point);
          return true;
        } catch (Exception) {
          MessageBox.Show(InvalidMoveCursorArguments(keyNames));
        }
      }

      return false;
    }


    private static bool Move(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*MOVE");
      if (isMatch) {
        if (keyNamesUpper.ToLower().Contains("undefined")) return false;

        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.IndexOf(')');

        var argStr = keyNamesUpper.Substring(beginBracket + 1, endBracket - beginBracket - 1);
        var args = argStr.Split(',');
        try {
          args[0] = args[0].Trim();
          args[1] = args[1].Trim();

          if (args[0].Contains(".")) {
            args[0] = args[0].Substring(0, args[0].IndexOf("."));
          }

          if (args[1].Contains(".")) {
            args[1] = args[1].Substring(0, args[1].IndexOf("."));
          }

          if (!Regex.IsMatch(args[0], @"^(\-)?\d+(\.\d+)?$")) {
            return false;
          }

          if (!Regex.IsMatch(args[1], @"^(\-)?\d+(\.\d+)?$")) {
            return false;
          }

          Mouse.Move(new Point(int.Parse(args[0]),
            int.Parse(args[1])));
          return true;
        } catch (Exception) {
          MessageBox.Show(InvalidMoveCursorArguments(keyNames));
        }
      }

      return false;
    }

    /// <summary>Reports invalid coordinates without changing the original input.</summary>
    private static string InvalidMoveCursorArguments(string keyNames) {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "커서 이동 인수가 잘못되었습니다:", ["en"] = "Invalid cursor movement arguments:", ["zh-CN"] = "移动光标参数有误：",
        ["zh-TW"] = "移動游標參數無效：", ["es"] = "Argumentos de movimiento del cursor no válidos:",
        ["ja"] = "カーソル移動の引数が無効です:", ["de"] = "Ungültige Argumente für die Cursorbewegung:",
        ["fr"] = "Arguments de déplacement du curseur non valides :"
      }) + " " + keyNames;
    }

    private static bool Scroll(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*SCROLL");
      if (isMatch) {
        if (keyNamesUpper.ToLower().Contains("undefined")) return false;

        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.IndexOf(')');

        var argStr = keyNamesUpper.Substring(beginBracket + 1, endBracket - beginBracket - 1);
        try {
          if (argStr.Contains(".")) {
            argStr = argStr.Substring(0, argStr.IndexOf("."));
          }


          if (!Regex.IsMatch(argStr, @"^(\-)?\d+(\.\d+)?$")) {
            return false;
          }


          Mouse.Scroll(int.Parse(argStr));
          return true;
        } catch (Exception) {
          MessageBox.Show(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "스크롤 인수가 잘못되었습니다:", ["en"] = "Invalid scroll argument:", ["zh-CN"] = "光标滚动参数有误：",
            ["zh-TW"] = "游標捲動參數無效：", ["es"] = "Argumento de desplazamiento no válido:",
            ["ja"] = "スクロール引数が無効です:", ["de"] = "Ungültiges Scrollargument:",
            ["fr"] = "Argument de défilement non valide :"
          }) + " " + keyNames);
        }
      }

      return false;
    }


    /// <summary>
    ///  等待  "sleep 200"
    /// </summary>
    /// <param name="keyNamesUpper"></param>
    /// <returns>true:执行了等待  false命令不是等待</returns>
    public static bool MSleep(string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*SLEEP");
      if (isMatch) {
        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.IndexOf(')');
        if (beginBracket != -1 && endBracket != -1) {
          var value = keyNamesUpper.Substring(beginBracket + 1, endBracket - beginBracket - 1);

          var time = int.Parse(value);
          Thread.Sleep(time);
          return true;
        }

        var values = Regex.Replace(keyNamesUpper, "^\\s*SLEEP ", "").Split(' ');
        foreach (var value in values) //只认第一个有效的毫秒数
        {
          var time = int.Parse(value);
          Thread.Sleep(time);
          return true;
        }
      }

      return false;
    }


    /// <summary>
    /// 复制字符到剪切板  "copy(good)"
    /// </summary>
    /// <param name="keyNames"></param>
    /// <param name="keyNamesUpper"></param>
    /// <returns></returns> 
    private static bool MCopy(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*COPY");
      if (isMatch) {
        var beginBracket = keyNames.IndexOf('(');
        var endBracket = keyNames.LastIndexOf(')');

        var argStr = " ";
        if (endBracket - beginBracket - 1 > 0) {
          argStr = keyNames.Substring(beginBracket + 1, endBracket - beginBracket - 1);
        }

        var t = Regex.Replace(argStr, @"\ufffe", "\n");
        WindowApi.copy(t);
        return true;
      }

      return false;
    }


    /// <summary>
    /// 等待窗口显示  "waitShow(查找)"
    /// </summary>
    /// <param name="keyNames"></param>
    /// <param name="keyNamesUpper"></param>
    /// <returns></returns>
    private static bool? WaitShow(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*WAITSHOW");
      if (isMatch) {
        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.LastIndexOf(')');
        var title = keyNames.Substring(beginBracket + 1, endBracket - beginBracket - 1).Trim();
        try {
          var titleRegex = new Regex(title);
          var timeout = true;

          // 最多等6秒
          DateTime t_ = DateTime.Now;
          while (true) {
            if (DateTime.Now.Subtract(t_).TotalMilliseconds > 6_000) break;
            var match = titleRegex.IsMatch(WindowApi.GetTitle(WindowApi.GetForegroundWindow())) ||
                        titleRegex.IsMatch(WindowApi.GetClassName(WindowApi.GetForegroundWindow())) ||
                        titleRegex.IsMatch(WindowApi.GetProcess(WindowApi.GetForegroundWindow()).ProcessName);
            if (match) {
              timeout = false;
              break;
            }
            Thread.Sleep(100);
          }

          if (timeout) return false;
          return true;
        } catch (Exception) {
        }
      }

      return false;
    }
    
    /// <summary>
    /// 等待窗口关闭  "waitClose(查找)"
    /// </summary>
    /// <param name="keyNames"></param>
    /// <param name="keyNamesUpper"></param>
    /// <returns></returns>
    private static bool WaitClose(string keyNames, string keyNamesUpper) {
      var isMatch = Regex.IsMatch(keyNamesUpper, "^\\s*WAITCLOSE");
      if (isMatch) {
        var beginBracket = keyNamesUpper.IndexOf('(');
        var endBracket = keyNamesUpper.LastIndexOf(')');
        var title = keyNames.Substring(beginBracket + 1, endBracket - beginBracket - 1).Trim();

        // 最多等20秒
        for (int i = 0; i < 400; i++) {
          if (WindowApi.FindWindow(null, title) == IntPtr.Zero) {
            break;
          }

          Thread.Sleep(50);
        }

        return true;
      }

      return false;
    }

    #endregion


    #region 辅助方法

    [DllImport("user32.dll", EntryPoint = "GetKeyboardState")]
    public static extern int GetKeyboardState(byte[] pbKeyState);

    public static bool IsCapsLock {
      get {
        byte[] bs = new byte[256];
        GetKeyboardState(bs);
        return (bs[0x14] == 1);
      }
    }


    public static Key? GetKey(string keyName) {
      if (keys.ContainsKey(keyName)) {
        return keys[keyName];
      }

      if (keyName == "ENTER") {
        return keys["RETURN"];
      }


      return null;
    }

    public static Keys? GetKeys(string keyName) {
      if (keysForWinForm.ContainsKey(keyName)) {
        return keysForWinForm[keyName];
      }


      return null;
    }

    #endregion
  }
}
