using JiebaNet.Segmenter.Common;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using ServiceStack.Common.Extensions;
using Keyboard = fast.utils.Keyboard;
using fast.loader;
using fast.utils;
using JiebaNet.Segmenter;
using System.Windows;
using System.Windows.Forms;
using InputKeys = fast.utils.InputKeys;
using Mouse = fast.utils.Mouse;
using Point = System.Drawing.Point;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;
using System.Runtime.InteropServices;
using fast.common.utils;
using fast.sys;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  internal class ShiftSpace {
    public static bool isShiftSpacing;
    public static DateTime timeShiftSpace = DateTime.MinValue;

    #region tab

    public static void cancelCtrlAForTerminal() {
      if (F.isWindowsTerminal()) return; // UIA capture never changed the selection or mouse.
      if (F.isWezterm()) {
        Keyboard.Press(Key.RightCtrl);
        Keyboard.Press(Key.RightAlt);
        Keyboard.Press(Key.C);
        Keyboard.Release(Key.C);
        Keyboard.Release(Key.RightAlt);
        Keyboard.Release(Key.RightCtrl);
      } else {
        Mouse.Move(350, 200);
        Mouse.Click(MouseButton.Left);
      }

      CmdBeanHandler.RebackPoint();
    }


    public static string argStrForIn = "";


    public static DateTime lastTabTime = DateTime.MinValue;
    public static DateTime lastBackTimeIdea = DateTime.MinValue;
    public static DateTime lastPutTabTime = DateTime.MinValue;
    public static long maxDelayTime = 8 * 60_000L;
    public static bool isTabing = false;

    /// In 命令 定位
    public static void handleTab() {
      // Set the guard before taking the pending slot so a queued input cannot overtake this Tab.
      isTabing = true;
      // Capture the owning completion before asynchronous dispatch, never at the end of a newer Tab.
      var completion = CmdBeanHandler.TakeAutoDotPositionCompletion(out var autoDotToken);
      Runner.aThread = () => {
        var signalled = false;
        var positionSucceeded = false;
        var failed = false;
        Action<bool> complete = completion == null ? null : success => {
          signalled = true;
          positionSucceeded = success;
        };
        try {
          using (GlobalHook.EnterAutoDotPositioning(autoDotToken)) {
            handleTab_(complete);
          }
        } catch (Exception e) {
          failed = true;
          Log.Error(e);
        } finally {
          // Leave the internal focus scope before sending any completion that can rearm input.
          try { completion?.Invoke(signalled && positionSucceeded && !failed); }
          finally { isTabing = false; }
        }
      };
    }

    public static void clearCmdForTerminal(string cmdStr) {
      WindowsTerminalInput.GuardMutation();
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.ClearExpected(cmdStr);
        return;
      }
      if (F.isCmd()) {
        Keyboard.Press(Key.Home);
        Keyboard.Release(Key.Home);
        Keyboard.Press(Key.Escape);
        Keyboard.Release(Key.Escape);
        return;
      }

      if (F.isXshell()) {
        Runner.aThread = () => {
          Keyboard.Press(Key.RightCtrl);
          Keyboard.Press(Key.U);
          Keyboard.Release(Key.U);
          Keyboard.Release(Key.RightCtrl);
        };
        Thread.Sleep(50);
        return;
      }

      for (var i = 0; i < cmdStr.Length + 5; i++) {
        Keyboard.Press(Key.Back);
        Keyboard.Release(Key.Back);
      }

      Thread.Sleep(20);
    }

    public static bool isAutoTab = false;
    const string arrow = "(➜|\\->|=>)";

    private static void handleTab_(Action<bool> autoDotPositionCompletion = null) {
      if (F.isWindowsTerminal()) WindowsTerminalInput.EnsureCurrentTarget();
      App.mainWindow.isCtrlVing = false;
      if (DateTime.Now.Subtract(lastTabTime).TotalMilliseconds > maxDelayTime &&
          DateTime.Now.Subtract(lastPutTabTime).TotalMilliseconds > maxDelayTime) {
        tabPositions.Clear();
        App.mainWindow.UnRegisterTab();
        Runner.aThread = () => {
          Thread.Sleep(100);
          InputKeys.Input("tab");
        };
        return;
      }

      lastTabTime = DateTime.Now;
      // 命令主窗口 (fast.exe)
      var isFastFocused = false;
      F.RunUI(() =>
        isFastFocused = App.mainWindow.CmdTextBox.IsFocused && App.mainWindow.Visibility == Visibility.Visible);
      if (isFastFocused) {
        // 切换命令 ➞ 切换信息
        if (App.mainWindow.selectableCmdList.Count > 0) {
          if (App.mainWindow.selectableCmdList[App.mainWindow.selectableCmdList.Count - 1] !=
              App.mainWindow.SelectedCmd) {
            F.RunUI(App.mainWindow.SelectNextCmd);
            return;
          }
        }

        App.mainWindow.UnRegisterTab();
        Runner.aThread = () => {
          F.RunUI(() => {
            App.mainWindow.CmdTextBox.Focusable = false;
            App.mainWindow.SelectNextCmd();
          });
          Thread.Sleep(100);
          InputKeys.Input("tab");
          F.RunUI(() => {
             App.mainWindow.CmdTextBox.Focusable = true; });
        };

        return;
      }


      //  → 剪切板
      var topTitle = F.simpleWindowTitle(WindowApi.GetTitle(WindowApi.GetForegroundWindow()));
      if (!tabPositions.ContainsKey(topTitle) || tabPositions[topTitle].Count == 0) {
        App.mainWindow.UnRegisterTab();
        Runner.aThread = () => {
          Thread.Sleep(100);
          InputKeys.Input("tab");
        };
        return;
      }


      var position = tabPositions[topTitle].Pop();
      var defaultValue = Regex.Match(position, "(?<=\\().+(?=\\))").Value;
      var script = Regex.Match(position, "(?<=<).+(?=>(_\\d+)?]]$)").Value;


      // 最后一个tab 用来删除位置信息
      if (defaultValue.IsNullOrEmpty() && script.IsNullOrEmpty() && tabPositions[topTitle].Count == 0 &&
          lastTabPosition == position) {
        if (F.isTerminal()) {
          ctrlAForTerminal();
          var text = App.mainWindow.ctrlC();

          var cmd = getCmdForTerminal(text);
          lastTextForTerminal = cmd;
          clearCmdForTerminal(lastTextForTerminal);
          lastTextForTerminal = Regex.Replace(lastTextForTerminal,
            $"{Regex.Escape(position)}\\s*{arrow}\\s*", "");
          App.mainWindow.ctrlV(lastTextForTerminal);
          if (!F.isWindowsTerminal()) {
            Keyboard.Press(Key.Enter);
            Keyboard.Release(Key.Enter);
          }
        } else {
          F.RunUI(() => {InputKeys.Input("Back"); });
        }

        lastTabPosition = "";
        App.mainWindow.UnRegisterTab();
        return;
      }

      var isDefaultTab2 = false; // 有默认值的第二次 tab
      var isSelectDefault1 = false; // 当前选中的是第一个 tab 内容
      var isAddLastTabToDel = false;
      bool ok = false;
      Runner.aThread = () => {
        string currentPosition = null;
        string cmdForTerminal = null;
        var isInputNewValue = false;

        if (F.isTerminal()) {
          // 获取当前位置: [[xxx]] ➜ 
          if (!string.IsNullOrWhiteSpace(lastTabPosition)) {
            ctrlAForTerminal();

            App.mainWindow.ctrlC(out currentPosition);
            currentPosition = getCmdForTerminal(currentPosition);
            cmdForTerminal = currentPosition;

            isInputNewValue = lastTextForTerminal.Trim() != currentPosition.Trim();
            var matches = Regex.Matches(currentPosition, $"{Regex.Escape(lastTabPosition)}(?=\\s*{arrow}\\s*)");
            if (matches.Count > 0) {
              currentPosition = matches[0].Value;
            }
          }
        } else {
          App.mainWindow.ctrlC(out currentPosition);
        }


        bool isAllDefault = false;
        bool isAllScript = false;
        if (defaultValue.IsNullOrEmpty()) {
          lastTabDefaultValue = "";
        } else {
          isDefaultTab2 = !isInputNewValue && lastTabDefaultValue == defaultValue;


          isAllDefault = Regex.IsMatch(position, @"^\[\[\(.+\)(_\d+)?\]\]$"); // [[(xx)]]
          if (isAllDefault && !isDefaultTab2) {
            runTab();
          }


          if (isDefaultTab2) {
            isSelectDefault1 = currentPosition == position;
            // 不使用默认值 直接调到下一个tab
            if (!isSelectDefault1 && tabPositions[topTitle].Count > 0) {
              runTab();
              ok = true;
              lastTabDefaultValue = "";
              return;
            }
          }


          lastTabDefaultValue = defaultValue;
        }

        if (script.IsNullOrEmpty()) {
          lastTabScript = "";
        } else {
          isDefaultTab2 = !isInputNewValue && lastTabScript == script;
          isAllScript = Regex.IsMatch(position, @"^\[\[\<.+\>(_\d+)?\]\]$"); // [[<xx>]]
          if (isAllScript && !isDefaultTab2) {
            runTab();
          }

          if (isDefaultTab2) {
            isSelectDefault1 = currentPosition == position;
            // 不使用默认值 直接调到下一个tab
            if (!isSelectDefault1 && tabPositions[topTitle].Count > 0) {
              runTab();
              ok = true;
              lastTabScript = "";
              return;
            }
          }


          lastTabScript = script;
        }

        // 使用默认值 
        if (isSelectDefault1) {
          if (F.isTerminal()) {
            lastTextForTerminal = cmdForTerminal;
            clearCmdForTerminal(lastTextForTerminal);
            lastTextForTerminal = Regex.Replace(lastTextForTerminal,
              $"{Regex.Escape(lastTabPosition)}\\s*{arrow}\\s*", defaultValue);
            App.mainWindow.ctrlV(lastTextForTerminal);
            if (tabPositions[topTitle].Count == 0) {
              if (!F.isWindowsTerminal()) {
                Keyboard.Press(Key.Enter);
                Keyboard.Release(Key.Enter);
              }
            } else {
              runTab();
            }
          } else {
            if (script.IsNotEmpty()) {
              Runner.aThread = () => { F.script(Regex.Replace(script, @"\ufffd", "\uffff")); };
            } else {
              App.mainWindow.ctrlV(defaultValue);
            }

            if (isAllDefault) {
              for (var i = 0; i < defaultValue.Length; i++) {
                Keyboard.Press(Key.RightShift);
                Keyboard.Press(Key.Left);
                Keyboard.Release(Key.Left);
                Keyboard.Release(Key.RightShift);
              }
            }
          }

          lastTabDefaultValue = "";
          lastTabScript = "";

          F.rebackClipboard();

          ok = true;
          // 执行完取消热键
          if (tabPositions[topTitle].Count == 0) {
            App.mainWindow.UnRegisterTab();
          }

          return;
        }

        // 上一次位置信息没有删除 则删除
        if (!lastTabPosition.IsNullOrEmpty() && lastTabPosition == currentPosition) {
          tabPositions[topTitle].Push(position);
          if (F.isTerminal()) {
            lastTextForTerminal = cmdForTerminal;
            clearCmdForTerminal(lastTextForTerminal);
            lastTextForTerminal = Regex.Replace(lastTextForTerminal,
              $"{Regex.Escape(lastTabPosition)}\\s*{arrow}\\s*", "");
            App.mainWindow.ctrlV(lastTextForTerminal);
            runTab();
          } else {
            lastTabDefaultValue = "";
            F.RunUI(() => {
              InputKeys.Input("Back"); 
            });
          }

          lastTabPosition = "";
          lastTabScript = "";

          // 执行完取消热键
          if (tabPositions[topTitle].Count == 0) {
            App.mainWindow.UnRegisterTab();
          }

          ok = true;
          // tabPositions[topTitle].Push(position); 
          return;
        }

        // 最后一个位置 再按一次tab删除位置提示
        bool hasAdd = false;
        if (tabPositions[topTitle].Count == 0 && lastTabPosition != position) {
          hasAdd = true;
          tabPositions[topTitle].Push(position);
          isAddLastTabToDel = true;
        }

        lastTabPosition = position;


        if (!hasAdd && !(defaultValue.IsNullOrEmpty() && script.IsNullOrEmpty()) && !isDefaultTab2) {
          tabPositions[topTitle].Push(position); // 将当前位置再次放入等第二次 tab
        }

        var isSelected = true;
        if (F.isTerminal()) {
          ctrlAForTerminal();
          var text = App.mainWindow.ctrlC();
          var cmd = getCmdForTerminal(text);

          if (!string.IsNullOrWhiteSpace(cmd)) {
            if (!Regex.IsMatch(cmd, @"\[\[.*\]\]")) {
              if (!F.isWindowsTerminal()) {
                Keyboard.Press(Key.Enter);
                Keyboard.Release(Key.Enter);
              }
            } else {
              lastTextForTerminal = cmd;
              if (!F.IsAutoPosition(position)) {
                clearCmdForTerminal(lastTextForTerminal);
                //  [[tab]] ➞ 普通 tab ➞ 文件名补全
                if (position == "[[tab]]") {
                  var i = lastTextForTerminal.IndexOf(position);
                  lastTextForTerminal = lastTextForTerminal.ReplaceFirst(position, "");
                  App.mainWindow.ctrlV(lastTextForTerminal);
                  gotoPositionForTerminal(i, lastTextForTerminal);

                  App.mainWindow.UnRegisterTab();
                  Thread.Sleep(50);
                  InputKeys.Input("tab");
                  Thread.Sleep(100);
                  if (tabPositions[topTitle].Count > 0) {
                    App.mainWindow.RegisterTab();

                    ctrlAForTerminal();
                    var _text = App.mainWindow.ctrlC();
                    var _cmd = getCmdForTerminal(_text);
                    if (lastTextForTerminal != _cmd) {
                      runTab();
                    }
                  } else {
                    ctrlAForTerminal();
                    var _text = App.mainWindow.ctrlC();
                    var _cmd = getCmdForTerminal(_text);

                    if (lastTextForTerminal != _cmd) {
                      if (!F.isWindowsTerminal()) {
                        Keyboard.Press(Key.Enter);
                        Keyboard.Release(Key.Enter);
                      }
                    }
                  }

                  return;
                }


                var newValue = position + (F.isCmd() || F.isWindowsTerminal() ? " -> " : "➜ ");
                lastTextForTerminal = lastTextForTerminal.Replace(position, newValue);
                App.mainWindow.ctrlV(lastTextForTerminal);
                var index = lastTextForTerminal.IndexOf(newValue) + newValue.Length;
                gotoPositionForTerminal(index, lastTextForTerminal);
              }
            }
          }
        } else {
          isSelected = ctrlF(position, true);
          if (!isSelected) {
            Log.Error(I18n.T("Search failed; a regular expression may be active."));
          } else {
            var t = App.mainWindow.ctrlC(true);
            if (t != position) {
              isSelected = ctrlF(position, true);
            }
          }
        }

        // 执行完取消热键
        if (tabPositions[topTitle].Count == 0) {
          App.mainWindow.UnRegisterTab();
        }

        F.rebackClipboard();
        autoBack(isSelected, position, topTitle, isAddLastTabToDel, autoDotPositionCompletion);

        ok = true;
      };

      DateTime t_ = DateTime.Now;
      while (!ok) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 2_000) break;
        Thread.Sleep(5);
      }
    }

    private static void runTab() {
      var terminalTarget = F.isWindowsTerminal() ? WindowsTerminalInput.CaptureCurrentTarget() : null;
      Runner.aThread = () => {
        DateTime t__ = DateTime.Now;
        while (!(App.mainWindow.isHotKeyRegisterTab && !isTabing)) {
          if (DateTime.Now.Subtract(t__).TotalMilliseconds > 2_500) break;
          Thread.Sleep(10);
        }

        if (App.mainWindow.isHotKeyRegisterTab && !isTabing) {
          F.RunUI(() => {
            WindowsTerminalInput.EnsureCapturedTarget(terminalTarget);
            F.ReleaseCtrl();
            InputKeys.Input("tab");
          });
        }
      };
    }

    static DateTime timeInputDubleUnderLine = DateTime.MinValue;

    public static void ctrlAForTerminal(bool isKeepEndSapce = false) {
      WindowsTerminalInput.GuardMutation();
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.SelectCommand();
        return;
      }
      if (F.isCmd()) {
        Keyboard.Press(Key.End);
        Keyboard.Release(Key.End);

        Keyboard.Press(Key.RightShift);
        Keyboard.Press(Key.Home);
        Keyboard.Release(Key.Home);
        Keyboard.Release(Key.RightShift);
        return;
      }

      if (isKeepEndSapce) {
        timeInputDubleUnderLine = DateTime.Now;
        for (var i = 0; i < 2; i++) {
          Keyboard.Press(Key.LeftShift);
          Keyboard.Press(Key.OemMinus);
          Keyboard.Release(Key.OemMinus);
          Keyboard.Release(Key.LeftShift);
        }

        Thread.Sleep(20);
      }

      CmdBeanHandler.BackupPoint();
      Keyboard.Press(Key.End);
      Keyboard.Release(Key.End);
      if (F.isWezterm()) Mouse.Move(new Point(50, 50));

      Thread.Sleep(20);
      if (F.isXshell()) Thread.Sleep(30);
      MainWindow.timeAutoCopyText = DateTime.Now.AddMilliseconds(200);
      for (var i = 0; i < 2; i++) {
        Keyboard.Press(Key.RightCtrl);
        Keyboard.Press(Key.A);
        Keyboard.Release(Key.A);
        Keyboard.Release(Key.RightCtrl);
        Thread.Sleep(30);
      }
    }

    public static string getCmdForTerminal(string text_, bool isKeepEndSapce = false) {
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.EnsureCurrentTarget();
        return text_; // Exact UIA command text, not prompt-stripped screen/clipboard history.
      }
      if (F.isCmd()) return text_;

      // 清除 tab 文件名提示
      var text = Regex.Replace(text_, @"(?<=(\r?\n|^))[\u4E00-\u9FA5A-Za-z0-9_ \/\-\.:'""`]+(\r?\n|$)", "");

      text = handleCmdStr(text);
      var t = text;

      // xx > ls        root@pc ➞ xx > ls
      text = Regex.Replace(text, @"\s{5,}(\S+\s+)*\S+@\S+\s*$", "");
      // xx > ls ➞ ls
      text = Regex.Replace(text, @"^(.*?(@.*?#|>|➜  \S+\s+|❯|╰─)|\[.+?]\s+)\s*", "");


      // 没有命令提示符 ➞ 最后一行
      if (t == text) {
        text = handleCmdStr(text_);
      }

      text = Regex.Replace(text, @"__$", ""); // keep end spaces
      clearDoubleUnderLine();
      cancelCtrlAForTerminal();
      return text;
    }

    private static string handleCmdStr(string text) {
      // ✖ 空行
      text = Regex.Replace(text, @"(?<=\r?\n) *(\r?\n|$)", "");

      // ➞ 最后一行
      text = Regex.Replace(text, @"(\r?\n)+$", "");
      text = Regex.Replace(text, @"[\s\S]*\r?\n", "");
      return text;
    }

    public static void clearDoubleUnderLine() {
      if (F.isWindowsTerminal()) return; // This adapter never inserts the __ sentinel.
      if (DateTime.Now.Subtract(timeInputDubleUnderLine).TotalMilliseconds < 2000) {
        timeInputDubleUnderLine = DateTime.MinValue;
        for (var i = 0; i < 2; i++) {
          Keyboard.Press(Key.Back);
          Keyboard.Release(Key.Back);
        }
      }
    }

    private static void gotoPositionForTerminal(int index, string text = null) {
      WindowsTerminalInput.GuardMutation();
      if (F.isWindowsTerminal()) WindowsTerminalInput.EnsureCurrentTarget();
      bool isFromRight = false;
      if (text != null && 2 * index > text.Length) {
        isFromRight = true;
        index = text.Length - index;
      }

      if (isFromRight) {
        Keyboard.Press(Key.End);
        Keyboard.Release(Key.End);
      } else {
        Keyboard.Press(Key.Home);
        Keyboard.Release(Key.Home);
      }

      Thread.Sleep(20);
      var xshell = F.isXshell();
      for (var i = 0; i < index; i++) {
        if (xshell) {
          Thread.Sleep(2);
        }

        if (isFromRight) {
          Keyboard.Press(Key.Left);
          Keyboard.Release(Key.Left);
        } else {
          Keyboard.Press(Key.Right);
          Keyboard.Release(Key.Right);
        }
      }
    }

    // 自动删除 [[end] ]   [ [1]]
    private static void autoBack(bool isSelected, string position, string topTitle, bool isAddLastTabToDel,
        Action<bool> autoDotPositionCompletion = null) {
      if (isSelected &&
          (position == CmdBeanHandler.positionTop || F.IsAutoPosition(position))) {
        if (isAutoTab) {
          isAutoTab = false;
        }


        if (F.isTerminal()) {
          clearCmdForTerminal(lastTextForTerminal);

          var index = lastTextForTerminal.IndexOf(position);
          lastTextForTerminal = lastTextForTerminal.ReplaceFirst(position, "");


          App.mainWindow.ctrlV(lastTextForTerminal);
          F.rebackClipboard();
          gotoPositionForTerminal(index, lastTextForTerminal);
        } else {
          if (!(F.isCodeEditer() && JsGrpcClient.TryDeleteSelection(position))) {
            if (App.LastWindowsProcessName == "devenv") {
              InputKeys.Input("Space");
              Thread.Sleep(100);
            }

            Keyboard.Press(Key.Back);
            Keyboard.Release(Key.Back);
          }
        }

        lastTabPosition = "";
        if (tabPositions[topTitle].Count == 0) {
          App.mainWindow.UnRegisterTab();
        }


        if (isAddLastTabToDel) {
          if (tabPositions[topTitle].Count > 0) {
            tabPositions[topTitle].Pop();
          }
        }
      }

      if (CmdBeanHandler.hasPosition) {
        CmdBeanHandler.hasPosition = false;
        if (autoDotPositionCompletion != null) autoDotPositionCompletion(isSelected);
        else PublishRequest.of("afterPosition", null);
      }
    }

    public static void clearTabPostions() {
      lastTabPosition = null;
      lastTabDefaultValue = null;
      tabPositions.Clear();
      tabPositionsLast?.Clear();
    }


    /// <summary>
    /// key: topWindowTitle
    /// value: [","[ [end]]"]
    /// </summary>
    public static Dictionary<String, Stack<String>> tabPositions = new Dictionary<string, Stack<string>>();

    public static Dictionary<String, Stack<String>> tabPositionsLast = null;
    public static string lastTextForTerminal;
    public static string lastTabPosition;
    public static string lastTabDefaultValue;
    public static string lastTabScript;

    #endregion

    #region ctrlF

    public static bool ctrlF(string position, bool isWithoutBackup) {
      var r = ctrlF_(position, 0);
      if (!isWithoutBackup) {
        F.rebackClipboard();
      }

      return r;
    }

    public static bool ctrlF(string position) {
      return ctrlF(position, true);
    }

    public static bool ctrlF_(string position, int level = 0) {
      if (F.isCodeEditer() && JsGrpcClient.TryFind(position)) return true;

      // ctrl f
      // F.ReleaseCtrl();
      Keyboard.Press(Key.RightCtrl);
      Keyboard.Press(Key.F);
      Keyboard.Release(Key.F);
      Keyboard.Release(Key.RightCtrl);


      if (F.isCodeIpynb()) {
        Thread.Sleep(300);
      } else if (F.isCodeEditer()) {
        Thread.Sleep(200);
      } else {
        Thread.Sleep(300);
      }

      // ctrl v
      try {
        bool isPasted;
        DateTime t__ = DateTime.Now;
        DateTime t___ = DateTime.Now;
        var lastCopy = "";

        if (F.isCodeEditer() && !JsGrpcClient.TryMoveUpIfLastLine()) {
          Keyboard.Press(Key.RightShift);
          Keyboard.Press(Key.Up);
          Keyboard.Release(Key.Up);
          Keyboard.Release(Key.RightShift);
          Keyboard.Press(Key.Home);
          Keyboard.Release(Key.Home);
        }
        
        while (true) {
          if (F.isCodeEditer()) {
            bool isVisibleFinder = false;
            int delay = 600;
            if (F.isIdea()) {
              delay = 2000;
            }

            if (DateTime.Now.Subtract(t___).TotalMilliseconds > 500) {
              t___ = DateTime.Now;
              Keyboard.Press(Key.RightCtrl);
              Keyboard.Press(Key.F);
              Keyboard.Release(Key.F);
              Keyboard.Release(Key.RightCtrl);
            }

            if (DateTime.Now.Subtract(t__).TotalMilliseconds > delay) break;
            {
              var t = App.mainWindow.ctrlC(true);
              if (t.Contains("\n")) {
                Thread.Sleep(string.IsNullOrWhiteSpace(t) ? 20 : 100);
                continue;
              }

              isVisibleFinder = !string.IsNullOrWhiteSpace(t);
            }

            bool isContinueOut = false;
            bool isBreakOut = false;
            if (!isVisibleFinder && F.isIdea()) {
              Thread.Sleep(100);
              // input ~
              Keyboard.Press(Key.RightShift);
              Keyboard.Press(Key.Oem3);
              Keyboard.Release(Key.Oem3);
              Keyboard.Release(Key.RightShift);
              DateTime t2 = DateTime.Now;
              while (true) {
                if (DateTime.Now.Subtract(t2).TotalMilliseconds > 3_000) break;
                var t = App.mainWindow.ctrlC(true);
                if (t.Contains("\n")) {
                  if (lastCopy.Contains("\n") && t != lastCopy) {
                    isBreakOut = true;
                    break;
                  }

                  lastCopy = t;
                  isContinueOut = true;
                  Keyboard.Press(Key.Back);
                  Keyboard.Release(Key.Back);
                  continue;
                }

                if (t.Contains("~")) break;
                Thread.Sleep(100);
              }
            }

            if (isContinueOut) continue;
            if (isBreakOut) break;
          }


          Keyboard.Press(Key.End);
          Keyboard.Release(Key.End);
          if (F.isIdea()) Keyboard.Press(Key.RightCtrl);
          Keyboard.Press(Key.RightShift);
          Keyboard.Press(Key.Home);
          Keyboard.Release(Key.Home);
          Keyboard.Release(Key.RightShift);
          if (F.isIdea()) Keyboard.Release(Key.RightCtrl);

          F.ClipThread(() => {
            MainWindow.LastClipTime = DateTime.MinValue;
            WindowApi.copy(position);
            MainWindow.getClipText();
          });
          if (F.isCodeIpynb()) {
            Thread.Sleep(200);
          }

          Keyboard.Press(Key.RightCtrl);
          Keyboard.Press(Key.V);
          Keyboard.Release(Key.V);
          Keyboard.Release(Key.RightCtrl);

          Keyboard.Press(Key.RightShift);
          Keyboard.Press(Key.Home);
          Keyboard.Release(Key.Home);
          Keyboard.Release(Key.RightShift);
          {
            var t = App.mainWindow.ctrlC(true);
            isPasted = t == position;
            if (isPasted) break;
          }

          Thread.Sleep(100);
        }
      } catch (Exception e) {
        Log.Error($"ctrlF ctrlV:\n" + e);
      }

      App.mainWindow.isCtrlVing = true;

      App.mainWindow.isCtrlVing = false;


      if (F.isCodeIpynb()) {
        Thread.Sleep(100);
        InputF3();
      }

      bool isEsc = false;
      // Esc → 关闭查询窗口 → 编辑窗口获取焦点
      // vs 注意把ctrl f最后一条记录提示框 总是显示 关闭
      Runner.aThread = () => {
        var restoreEscape = false;
        try {
          F.RunUI(() => {
            var escape = HotkeyCmd.HotkeyCmds.Keys.FirstOrDefault(hotkey =>
              hotkey.RegistValue != 0 && hotkey.Ctrlkey == 0 && hotkey.Keys == Keys.Escape);
            if (escape == null) return;
            var id = escape.RegistValue;
            HotKey.UnRegister(App.mainWindow, id);
            App.mainWindow.hotKeyIds.Remove(id);
            escape.RegistValue = 0;
            restoreEscape = true;
          });

          Keyboard.Release(Key.RightCtrl);
          Keyboard.Release(Key.RightShift);
          Keyboard.Release(Key.RightAlt);

          Keyboard.Press(Key.Escape);
          Keyboard.Release(Key.Escape);
          Keyboard.Press(Key.Escape);
          Keyboard.Release(Key.Escape);

          Thread.Sleep(20);
        } finally {
          Volatile.Write(ref isEsc, true);
          if (restoreEscape) App.mainWindow.RegistHotkeys();
        }
      };


      while (!Volatile.Read(ref isEsc)) {
        Thread.Sleep(5);
      }

      if (F.isIdea()) {
        Keyboard.Press(Key.Up);
        Keyboard.Release(Key.Up);
      }

      if (!F.isCodeIpynb()) {
        InputF3();
      }

      Thread.Sleep(88);

      // 验证
      var isOk = false;
      DateTime t_ = DateTime.Now;
      while (!isOk) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 600) break;
        isOk = App.mainWindow.ctrlC(true) == position;
        if (isOk) break;
      }

      if (!isOk && level < 2) return ctrlF_(position, level + 1);
      return isOk;
    }


    private static void InputF3() {
      if (F.isCodeIpynb()) {
        Keyboard.Press(Key.Return);
        Keyboard.Release(Key.Return);
      } else {
        // f3
        Keyboard.Press(Key.F3);
        Keyboard.Release(Key.F3);
        Keyboard.Press(Key.F3);
        Keyboard.Release(Key.F3);
      }
    }

    #endregion

    #region shift space

    static DateTime timeAutoShiftSpace = DateTime.MinValue;
    static int countAutoShiftSpace;

    /// <summary>Normalizes shorthand before selecting and expanding the acknowledged replacement.</summary>
    private static void AutoShiftSpace(string text, long autoDotToken = 0) {
      WindowsTerminalInput.GuardMutation();
      if (F.isTerminal() && !F.isWindowsTerminal()) {
        clearCmdForTerminal(text);
      }

      if (DateTime.Now.Subtract(timeAutoShiftSpace).TotalMilliseconds < 1000) {
        timeAutoShiftSpace = DateTime.Now;
        if (countAutoShiftSpace++ > 3) {
          Log.Error(I18n.T("AutoShiftSpace interval is too short"), null, null, true);
          GlobalHook.CancelAutoDotExecution(autoDotToken);
          return;
        }
      } else {
        countAutoShiftSpace = 0;
      }

      timeAutoShiftSpace = DateTime.Now;
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.BeforePaste(text);
        WindowsTerminalInput.ClearExpected(WindowsTerminalInput.CaptureCurrentTarget().Command);
      }
      // Complete editor replacement before selection RPCs; injected paste may still be queued.
      if (!F.isCodeEditer() || !JsGrpcClient.TryInput(text)) {
        App.mainWindow.ctrlV(text, true);
      }
      copyCurrentLine();
      F.rebackClipboard();
      ShiftHome();
      handleShiftSpace_(text, autoDotToken: autoDotToken);
    }

    private static bool isN1FastJs(string textTrim) {
      return Regex.IsMatch(textTrim, @"^n[0-3]$") &&
             Settings.IsNodeProjectTitle(App.topTitle) &&
             Regex.IsMatch(App.topTitle, @" .+\.js$");
    }

    static string currentLine = "";
    public static string argStrEnd = "";

    public static void ShiftHome() {
      WindowsTerminalInput.GuardMutation();
      timeShiftSpace = DateTime.Now;
      F.ReleaseCtrl();
      // terminal
      if (F.isTerminal()) {
        ctrlAForTerminal(true);
        return;
      }

      shiftHome();
    }

    private static void shiftHome() {
      if (F.isCodeEditer() && JsGrpcClient.TryShiftHome()) return;
      int n = 2;
      // 选中当前行
      for (var i = 0; i < n; i++) {
        Keyboard.Press(Key.RightShift);
        Keyboard.Press(Key.Home);
        Keyboard.Release(Key.Home);
        Keyboard.Release(Key.RightShift);
        if (i != n - 1) {
          Thread.Sleep(10);
        }
      }

      if (F.isCodeEditer()) {
        n = 10;
        for (var i = 0; i < n; i++) {
          string t = null;
          for (var j = 0; j < 3; j++) {
            t = App.mainWindow.ctrlC();
            if (!string.IsNullOrEmpty(t)) break;
          }

          if (!string.IsNullOrWhiteSpace(t) && currentLine.StartsWith(t)) break;
          var tt=t;
          Keyboard.Press(Key.RightShift);
          Keyboard.Press(Key.Left);
          Keyboard.Release(Key.Left);
          Keyboard.Release(Key.RightShift);
          for (var j = 0; j < 3; j++) {
            t = App.mainWindow.ctrlC();
            if (!string.IsNullOrEmpty(t)) break;
          }


          if (t.Contains("\n")) {
            Keyboard.Press(Key.RightShift);
            Keyboard.Press(Key.Right);
            Keyboard.Release(Key.Right);
            Keyboard.Release(Key.RightShift);
            break;
          }

          Keyboard.Press(Key.RightShift);
          Keyboard.Press(Key.Home);
          Keyboard.Release(Key.Home);
          Keyboard.Release(Key.RightShift);
          if(tt.Length<t.Length) {
            Keyboard.Press(Key.RightShift);
            Keyboard.Press(Key.Home);
            Keyboard.Release(Key.Home);
            Keyboard.Release(Key.RightShift);
          }

          if (i != n - 1) {
            Thread.Sleep(10);
          }
        }
      }
    }
    
    static string sepPatternAfter =
      "(?<after>(([A-Za-z_]\\d*|((?<!\\d)-)?\\d+(\\.\\d+)?)\\s*)+)$";

    // (标点|^)中文s ➞ xxx中文.s
    // (标点|^)123s ➞ xxx123.s
    static string sepPattern =
      "(?<before>([^-\u4E00-\u9FA5A-Za-z0-9_$\\s.,;]|^)[\u4e00-\u9fa5A-Za-z\\d ]*([^\\x00-\\xff]+|-?\\s*[\u4e00-\u9fa5]+)\\s*|\\d+(?!\\d)|\\breturn )" +
      sepPatternAfter;

    static string sepPatternSymbol =
      "([^-\u4E00-\u9FA5A-Za-z0-9_$\\s.,;]\\s*)(?=(-\\d+|[A-Za-z0-9_]+)(\\s+(-\\d+|[A-Za-z0-9_]+))*\\s*$)";


    public static void handleShiftSpace_(string textFromSelf = null, string discontinuousSuffix = null, long autoDotToken = 0) {
      WindowsTerminalInput.GuardMutation();
      F.ReleaseCtrl();
      App.mainWindow.positionsInArgStr.Clear();

      var inputTimingPhase = InputTiming.Point("selection-read-begin");
      var text2 = textFromSelf ?? App.mainWindow.ctrlC();
      if (string.IsNullOrEmpty(text2)) {
        for (var i = 0; i < 3; i++) {
          text2 = App.mainWindow.ctrlC();
          if (!string.IsNullOrEmpty(text2)) break;
        }
      }

      if (text2.Contains("\n")) {
        for (var i = 0; i < 3; i++) {
          Thread.Sleep(50);
          text2 = App.mainWindow.ctrlC();
          if (!text2.Contains("\n")) break;
        }
      }


      if (textFromSelf == null && F.isTerminal()) {
        clearTopTabPositions();
        text2 = getCmdForTerminal(text2, true);
      }

      InputTiming.Point("selection-read-end", inputTimingPhase);
      lastTextForTerminal = text2;

      if (textFromSelf == null) {
        App.mainWindow.lastInCmdStr = text2;
        App.mainWindow.canCtrlZ = !F.isWindowsTerminal(); // Keep native shell undo, never editor Ctrl+Z retries.
        App.mainWindow.isDoubleLastInCmdStr = false;
      }

      if (string.IsNullOrEmpty(argStrEnd)) {
        var tt = text2;
        if (!currentLine.Contains(tt)) {
          tt = text2.TrimEnd();
        }

        argStrEnd = currentLine.ReplaceFirst(tt, "");
      }

      var text = text2;

      // A saved Clip title is a complete command, even when shorthand heuristics could split it.
      var exactTitle = text.TrimEnd();
      if (text.TrimStart() == text && Clip.HasExactTitle(exactTitle)) {
        ShiftSpace_(exactTitle, "", autoDotToken);
        return;
      }

      // xxxab ➞ xxx.ab  ab 为非连续输入
      var inputForIn = GlobalHook.IsAutoDotExecutionValid(autoDotToken) ? (discontinuousSuffix ?? "") : "";
      inputForIn = Regex.Replace(inputForIn, @".*\-(?!\d+)\s*", "");


      if (!string.IsNullOrWhiteSpace(inputForIn) &&
          !inputForIn.Contains('.') &&
          text.EndsWith(inputForIn)
      ) {
        var surplus = text.Sub(0, text.Length - inputForIn.Length);
        if (Regex.IsMatch(surplus, @"[\u4E00-\u9FA5A-Za-z0-9_]$")) {
          AutoShiftSpace(surplus + '.' + inputForIn, autoDotToken);
          return;
        }
      }


      // py|rust i++ i--
      var textTrim = text.Trim();
      if (
        (text.EndsWith("++") || text.EndsWith("--")) &&
        !textTrim.Contains(" ")
      ) {
        var varName = text.Substring(0, text.Length - 2);
        var title = WindowApi.GetTitle(WindowApi.GetForegroundWindow());
        var isPy = Regex.IsMatch(title, F.pyRegexp);
        if (isPy || Regex.IsMatch(title, F.rustRegexp)) {
          if ('+' == text[text.Length - 1]) {
            text = varName + " += 1";
          } else {
            text = varName + " -= 1";
          }

          if (!isPy) text += ";";


          GlobalHook.CancelAutoDotExecution(autoDotToken);
          WindowApi.copy(text);
          Runner.aThread = () => {
            Thread.Sleep(100);
            Keyboard.Press(Key.RightCtrl);
            Keyboard.Press(Key.V);
            Keyboard.Release(Key.V);
            Keyboard.Release(Key.RightCtrl);
          };
          return;
        }
      }

      // 兼容参数中有小数
      List<string> decimals = new List<string>();
      var regex = new Regex(@"(?<![a-zA-Z])(\-)?\d+(\.\d+)?(?=[A-Za-z0-9 .-]*$)");
      var match = regex.Match(text);
      var text_ = text;
      while (match.Success) {
        decimals.Add(match.Groups[0].Value);
        match = match.NextMatch();
      }

      foreach (var s in decimals) {
        text_ = text_.ReplaceAll(s, s.Replace(".", "x"));
      }

      var t = text_;
      if (isAddDot(text_)) {
        var ms = Regex.Matches(text_, @"(\s*\d+x\d+\s*)+$");
        string matchStr = null;
        if (ms.Count > 0) {
          matchStr = ms[0].Value;
        }

        var hasFloat = !matchStr.IsNullOrEmpty();
        if (hasFloat) {
          t = Regex.Replace(text_, @"(\s*\d+x\d+\s*)+$", "");
        }
        // 中文s ➞ xxx中文.s
        var t_ = Regex.Replace(t, @"(?<before>[\u4e00-\u9fa5])(?<after>[A-Za-z0-9]+$)", "${before}.${after}");
        if (t != t_) {
          AutoShiftSpace(t_, autoDotToken);
          return;
        }
        // (标点|^)中文s ➞ xxx中文.s
        // (标点|^)123s ➞ xxx123.s
        t_ = Regex.Replace(t, sepPattern, "${before}.${after}");
        if (t != t_) {
          if (hasFloat && Regex.IsMatch(t, @"\d+x\d+")) t_ += Regex.Replace(matchStr, @"x", ".");
          AutoShiftSpace(t_, autoDotToken);
          return;
        }
        // 标点
        // )s ➞ ).s
        t_ = Regex.Replace(t, sepPatternSymbol, "$1.");
        if (t_ != t) {
          if (hasFloat) t_ += Regex.Replace(matchStr, @"x", ".");
          AutoShiftSpace(t_, autoDotToken);
          return;
        }

        // 1s ➞ 1.s
        if (Regex.IsMatch(textTrim, @"^\d+[A-Za-z]+$")) {
          text = Regex.Replace(text, @"(\d+)(?=\D+$)", "$1.");
          AutoShiftSpace(text, autoDotToken);
          return;
        }
      }

      // s1 ➞ s 1
      var isWordWithNum = F.WordsWithNum.Contains(textTrim);
      if (Regex.IsMatch(textTrim, @"^[A-Za-z]+\d+$") &&
          !isWordWithNum) {
        if (!isN1FastJs(textTrim)) {
          text = Regex.Replace(text, @"(\d+)", " $1");
          AutoShiftSpace(text, autoDotToken);
          return;
        }
      }

      var lastSpotIndex = text_.LastIndexOf(".");

      // 默认命令 参数(开头的空格)  没有点
      var cmdStr = text.TrimStart();
      var argStr = Regex.Match(text, "^ *").Value; // 开头的空格

      var lastIndexCo = t.LastIndexOf(",");
      var lastIndexSe = t.LastIndexOf(";");

      // 逗号命令(,)
      if (lastIndexCo > lastIndexSe) {
        var lastSpotIndex3 = text_.LastIndexOf("...");
        if (lastIndexCo > lastSpotIndex ||
            text_.EndsWith(",.") ||
            (lastIndexCo > -1 && lastSpotIndex3 > -1 && lastSpotIndex3 + 2 == lastSpotIndex)) {
          cmdStr = ", " + text.Substring(lastIndexCo + 1);
          argStr = text.Substring(0, lastIndexCo);

          ShiftSpace_(cmdStr, argStr, autoDotToken);
          return;
        }
      }

      // 分号命令(;)
      {
        if (lastIndexSe > lastSpotIndex) {
          cmdStr = "; " + text.Substring(lastIndexSe + 1);
          argStr = text.Substring(0, lastIndexSe);
          ShiftSpace_(cmdStr, argStr, autoDotToken);
          return;
        }
      }

      // // 斜杠命令(/)
      // {
      //   var lastIndex = text_.LastIndexOf("/");
      //   if (lastIndex > lastSpotIndex) {
      //     cmdStr = "? " + text.Substring(lastIndex + 1);
      //     argStr = text.Substring(0, lastIndex);
      //
      //     ShiftSpace_(cmdStr, argStr, autoDotToken);
      //     return;
      //   }
      // }


      // 自动补点(标点后可以不用输点)
      // _.size(arr)s ➞ _.size(arr).s
      // if (isAddDot(text)) {
      //   var _text = Regex.Replace(text, sepPattern, "${before}.${after}");
      //   if (_text != text) {
      //     AutoShiftSpace(_text);
      //     return;
      //   }
      // }


      var cmdStrTrim = cmdStr.Trim();

      if (lastSpotIndex != -1) {
        cmdStr = text.Substring(lastSpotIndex + 1);
        argStr = text.Substring(0, lastSpotIndex);
        // 自动补空格 i1 ➞ i 1
        if (!isN1FastJs(cmdStrTrim) && !F.WordsWithNum.Contains(Regex.Replace(cmdStrTrim, @".*\.", ""))) {
          cmdStr = Regex.Replace(cmdStr, @"^([A-Za-z]+)(\d+)", "$1 $2");
        }
      }

      // in 查询命令中 支持小数
      if (Regex.IsMatch(cmdStr, @"^\d") &&
          Regex.IsMatch(argStr, @"[\s+\-*/=]\d$")
      ) {
        lastSpotIndex = argStr.LastIndexOf('.');
        if (lastSpotIndex != -1) {
          cmdStr = text.Substring(lastSpotIndex + 1);
          argStr = text.Substring(0, lastSpotIndex);
        }
      }

      if (Regex.IsMatch(cmdStr, @"^[=+\-*/%0-9]\*?[^\s]+")) {
        if (!Regex.IsMatch(cmdStr, @"^\-[1-5]\s*$")) {
          cmdStr = Regex.Replace(cmdStr, @"^([=+\-*/%]\*?)", "$1 ");
        }
      }
      // vs (.la) 自动动挪到外面, 可无视继续输入
      // if (App.LastWindowsProcessName == "devenv" &&
      //     argStr.EndsWith("()") && cmdStr == "la") {
      //   argStr = Regex.Replace(argStr, @"\)$", "");
      //   InputKeys.Input("back");
      //   InputKeys.Input("')'");
      //   InputKeys.Input("Left");
      // }

      // ..开始的 in ➞ 相当于在行尾执行 in
      var isDoubleDot = argStr.EndsWith(".") && !argStr.EndsWith("\\.");
      if (isDoubleDot) {
        if (string.IsNullOrWhiteSpace(argStrEnd)) {
          argStr = argStr.Substring(0, argStr.Length - 1);
        } else {
          // 选中当前行
          Keyboard.Press(Key.Right);
          Keyboard.Release(Key.Right);
          Thread.Sleep(50);
          for (var i = 0; i < 5; i++) {
            Keyboard.Press(Key.RightShift);
            Keyboard.Press(Key.End);
            Keyboard.Release(Key.End);
            Keyboard.Release(Key.RightShift);
          }

          Thread.Sleep(120);

          string text2_ = App.mainWindow.ctrlC(true);
          if (string.IsNullOrWhiteSpace(text2_)) {
            text2_ = App.mainWindow.ctrlC(true);
          }

          Runner.aThread = () => {
            try {
            var endStr = "";

            if (text2_.IsNotEmpty()) {
              endStr = text2_.TrimEnd();


              if (textFromSelf == null) {
                App.mainWindow.lastInCmdStr = text + endStr;
                App.mainWindow.canCtrlZ = true;
                App.mainWindow.isDoubleLastInCmdStr = true;
              }
            }

            argStr = argStr.Substring(0, argStr.Length - 1);
            if (argStr.EndsWith(". ")) {
              argStr = argStr.Substring(0, argStr.Length - 1);
            }

            argStr += endStr;

            Keyboard.Press(Key.Right);
            Keyboard.Release(Key.Right);
            Thread.Sleep(80);
            ShiftHome();
            if (cmdStr == null || cmdStrTrim.IsEmpty()) {
              App.mainWindow.ctrlV(argStr);
              F.rebackClipboard();
              GlobalHook.CancelAutoDotExecution(autoDotToken);
              return;
            }

            argStrEnd = null;
            ShiftSpace_(cmdStr, argStr, autoDotToken);
            } catch (Exception error) {
              GlobalHook.CancelAutoDotExecution(autoDotToken);
              Log.Error(error);
            }
          };

          return;
        }
      }

      // . .j ➞ .${}
      if (argStr.EndsWith(". ")) {
        argStr = argStr.Substring(0, argStr.Length - 1);
      }

      if (cmdStr.IsEmpty()) {
        // 执行上一次 In
        // 1. 空行
        // 2. ;.
        // 3. ..
        // var isRunLastCmd = string.IsNullOrWhiteSpace(text) ||
        //                    Regex.IsMatch(argStr, @";\s*$") ||
        //                    isDoubleDot;
        // if (isRunLastCmd) {
        if (App.mainWindow.lastInCmd != null) {
          if (DateTime.Now.Subtract(CmdBeanHandler.lastInpuTime).TotalMilliseconds < 600) {
            Log.Error(I18n.T("Shift+Space was pressed too soon after the previous input"), "shift+space", null, false);
            GlobalHook.CancelAutoDotExecution(autoDotToken);
            return;
          }

          WindowsTerminalInput.GuardMutation();
          var repeatTarget = F.isWindowsTerminal() ? WindowsTerminalInput.CaptureCurrentTarget() : null;
          F.RunUI(() => WindowsTerminalInput.RunCompletion(repeatTarget, () => {
            App.mainWindow.lastInCmd.Arguments = argStr;
            CmdBeanHandler.Run(App.mainWindow.lastInCmd, autoDotToken: autoDotToken);
          }));
        } else {
          GlobalHook.CancelAutoDotExecution(autoDotToken);
        }

        return;
        // }

        // 执行 __empty__
        // cmdStr = "__empty__";
      }


      ShiftSpace_(cmdStr, argStr, autoDotToken);
    }

    public static bool hasSearchArg = false;

    private static void ShiftSpace_(string cmdStr, string argStr, long autoDotToken = 0) {
      var inputTimingPhase = InputTiming.Point("query-normalize-begin");
      hasSearchArg = false;
      var isAuto = DateTime.Now.Subtract(CmdBeanHandler.timeAutoShiftSpace).TotalMilliseconds < 500;

      if (argStr == null) {
        argStr = "";
      }

      argStrForIn = argStr;


      var trimStart = cmdStr.TrimStart();
      var cmdStrForSearch = trimStart;

      // 双空格开始参数
      if (cmdStrForSearch.Contains("  ")) {
        var ss = Regex.Split(cmdStrForSearch, @"\s{2,}");
        hasSearchArg = ss.Length > 1;
        cmdStrForSearch = ss[0];
      }



      cmdStrForSearch=App.mainWindow.handleStartNumOfCmdstr(cmdStrForSearch);
      double? d1 = null;
      double? d2 = null;
      Dictionary<string, string> dd = null;



      // var isArg = Regex.IsMatch(cmdStrForSearch, @"^(.|\d{2,2}) ");
      // var regex = new Regex(@"(?<= )-?(0|[1-9]\d*)(\.\d+)?");
      // var match = regex.Match(cmdStrForSearch);
      // while (match.Success) {
      //   var d = match.Groups[0].Value;
      //   var index = match.Groups[0].Index;
      //
      //   if (d1 == null) {
      //     d1 = double.Parse(d);
      //     if (isArg) {
      //       cmdStrForSearch += " /d";
      //     } else {
      //       cmdStrForSearch = cmdStrForSearch.ReplaceFirst(d, "/d");
      //     }
      //   } else {
      //     d2 = double.Parse(d);
      //     if (isArg) {
      //       cmdStrForSearch += " /d2";
      //     } else {
      //       cmdStrForSearch = cmdStrForSearch.ReplaceFirst(d, "/d2");
      //     }
      //   }
      //
      //   if (dd == null) {
      //     dd = new Dictionary<string, string>();
      //   }
      //
      //   var lastKey = Regex.Split(cmdStrForSearch.Sub(0, index).Trim(), @"\s+").Last();
      //   dd[lastKey] = d;
      //   match = match.NextMatch();
      // }

      App.mainWindow.handleNumOfCmdstr(ref cmdStrForSearch, ref d1, ref dd, ref d2);
      if (Regex.IsMatch(cmdStrForSearch, @"^-?\d\s+")) { // .1 .2 ... ➞ xxx(1,2).1 x ➞ xxx(x,2) 
        // 参数不参与查询
        if (cmdStrForSearch.StartsWith("-")) {
          cmdStrForSearch = cmdStrForSearch.Substring(0, 2);
        } else {
          cmdStrForSearch = cmdStrForSearch.Substring(0, 1);
        }
      } else if (cmdStrForSearch.StartsWith("=")) {
        cmdStrForSearch = "=";
      } else if (Regex.IsMatch(cmdStrForSearch, @"^.\s")) {
        cmdStrForSearch = cmdStrForSearch.Substring(0, 1);
        if (!string.IsNullOrWhiteSpace(trimStart.Substring(1))) {
          hasSearchArg = true;
        }
      } else if (Regex.IsMatch(cmdStrForSearch, @"^\d{2,2}\s")) {
        cmdStrForSearch = cmdStrForSearch.Substring(0, 2);
      } else if (cmdStrForSearch.StartsWith("** ")) {
        cmdStrForSearch = cmdStrForSearch.Substring(0, 2);
      }

      inputTimingPhase = InputTiming.Point("query-begin", inputTimingPhase);
      var cmds = Search.Default().FindIn(cmdStrForSearch.ToLower());
      inputTimingPhase = InputTiming.Point("query-end", inputTimingPhase, cmds.Count);
      List<CmdBean> removes = new List<CmdBean>();
      foreach (var cmdBean in cmds) {
        if (!cmdBean.canArgs && argStr.Trim().IsNotEmpty()) {
          removes.Add(cmdBean);
        }
      }

      foreach (var cmdBean in removes) {
        cmds.Remove(cmdBean);
      }


      if (cmds.Count == 0) {
        GlobalHook.CancelAutoDotExecution(autoDotToken);
        if (!F.isWindowsTerminal()) InputKeys.Input("right");
        MainWindow.clearInputForCopy(true);
        App.mainWindow.ResultHandler(new ResultBean() {
          Title = $"{IconFont.code} {I18n.T("No match:")}",
          Error = cmdStr.Length < 2 ? $"   [{cmdStr}] {I18n.T("Enter at least 2 characters")}" : $"   [{cmdStr}]",
          IsLaterDisplay = true,
          Tag = isAuto ? "noIn auto" : "noIn"
        });

        if (F.isTerminal()) {
          clearDoubleUnderLine();
        }
      } else {
        var title = string.Format(I18n.T("Matches for [{0}]: {1}"), cmdStr, cmds.Count);
        var cmd = cmds[0];
        var info = "";
        var len = cmds.Count < 7 ? cmds.Count : 6;
        inputTimingPhase = InputTiming.Point("match-display-begin", inputTimingPhase, len);
        for (var i = 0; i < len; i++) {
          var cmdBean = cmds[i];
          CmdBeanHandler.SetSimpleName(cmdBean);
          var name = cmdBean.NameSimple;
          name = F.sepWithDoubleSpaces(name);
          name = Regex.Replace(name, @"↑", "[//↑//](↑ ➞ " + I18n.T("Priority +1") + ")");
          name = Regex.Replace(name, @"↓", "[//↓//](↓ ➞ " + I18n.T("Priority -1") + ")");
          info += InputMatchRow(cmdBean, name, i == 0, len == 1);
        }

        if (cmds.Count > 6) {
          info += "\n| ! ! | //...// | ! ! |";
        }


        inputTimingPhase = InputTiming.Point("match-display-end", inputTimingPhase);
        CmdBeanHandler.getPositions(argStr, App.mainWindow.positionsInArgStr);
        inputTimingPhase = InputTiming.Point("argument-positions-end", inputTimingPhase);

        cmd.Arguments = argStr;
        cmd.Search = cmdStr;
        cmd.IsRunFromHide = true;
        cmd.d = d1;
        cmd.d2 = d2;
        cmd.numbersBySearch = dd;

        WindowsTerminalInput.GuardMutation();
        var completionTarget = F.isWindowsTerminal() ? WindowsTerminalInput.CaptureCurrentTarget() : null;
        Runner.aThread = () => {
          InputTiming.Point("command-worker-start", inputTimingPhase);
          App.mainWindow.lastInCmd = cmd;
          var commandStarted = InputTiming.Point("command-run-begin");
          try {
            WindowsTerminalInput.RunCompletion(completionTarget, () => CmdBeanHandler.Run(cmd, autoDotToken: autoDotToken));
          } catch (Exception error) {
            GlobalHook.CancelAutoDotExecution(autoDotToken);
            Log.Error(error);
            return;
          }
          InputTiming.Point("command-run-dispatched", commandStarted);
          var resultStarted = InputTiming.Point("match-result-format-begin");

          var tip = cmd.wordsMatch;
          if (!string.IsNullOrWhiteSpace(tip)) {
            var keys = "`" + Regex.Split(tip.Trim(), @"[ 　]+").Join("``") + "`";
            tip = $"//{I18n.T("Matched words:")}// {keys}\n";
          }

          if (!string.IsNullOrWhiteSpace(cmd.Tips)) {
            if (Regex.IsMatch(cmd.Tips, @"\r?\n\s*('|```)\s*(\r?\n|$)")) {
              tip += $"\n{cmd.Tips}\n";
            } else {
              tip += $"'\n{cmd.Tips}\n'\n";
            }
          }

          if (!string.IsNullOrWhiteSpace(cmd.doc)) {
            cmd.doc = Regex.Replace(cmd.doc, @"(?<=\r?\n\r?\n.*\S.*\r?\n)\r?\n(?=.*\S.*(\r?\n|$))", "");
            tip += $"'\n{cmd.doc}\n'\n";
          }

          if (F.isTerminal() && !F.isWindowsTerminal()) {
            clearCmdForTerminal(lastTextForTerminal);
          }

          resultStarted = InputTiming.Point("match-result-format-end", resultStarted);
          App.mainWindow.ResultHandler(new ResultBean() {
            Title = $"{IconFont.code} {title}",
            Info = tip + info,
            IsLaterDisplay = true,
            Tag = isAuto ? "inList auto" : "inList",
          });
          InputTiming.Point("match-result-enqueued", resultStarted);
        };
      }
    }


    /// <summary>Aligns input-match labels and reuses each command's existing source coordinates.</summary>
    private static string InputMatchRow(CmdBean command, string name, bool selected, bool single) {
      if (command.WhatEnum == CmdWhatEnum.Clip) name += "\n       clip";
      name = Regex.Replace(name, @"\r?\n|\r", "!!\\n!!").Replace("|", "\\|");
      if (command.TipSearch != null)
        name += $" [//{command.TipSearch}//](!!{Regex.Replace(command.TipSearchInfo, @"\)", "\\)")}!!)";
      var marker = selected ? $"[//{IconFont.ok}//]({I18n.T("Matching commands")})" : "! !";
      var location = command.FilePath;
      // Synthetic input defaults currently carry the EOF row rather than a declaration row.
      if (!string.IsNullOrWhiteSpace(location) && !(command.WhatEnum == CmdWhatEnum.In && command.ExecutionChild == "_default") &&
          command.Executor?.StartsWith(location + ":", StringComparison.OrdinalIgnoreCase) == true &&
          Regex.IsMatch(command.Executor.Substring(location.Length), @"\A:[1-9][0-9]*(?::[1-9][0-9]*)?\z"))
        location = command.Executor;
      var source = string.IsNullOrWhiteSpace(location) ? "! !" : MarkdownRenderer.gotoUi(location, "↗");
      return $"\n| {marker} | {name} | {source} |" + (single ? "\n| ! ! | ! ! | ! ! |" : "");
    }

    private static bool isAddDot(string text) {
      // var ss = Regex.Matches(text, @"[A-Za-z0-9 .-_]+$");
      // if (ss.Count>0 && ss[0].Value.Length > 30) return false;

      return !Regex.IsMatch(text, @"[\.,;]([A-Za-z0-9_][A-Za-z0-9_ ]*|>|>>.*)?$");
    }

    public static void clearTopTabPositions() {
      if (tabPositions.ContainsKey(App.topTitle)) {
        lastTabPosition = null;
        lastTabDefaultValue = null;
        tabPositions[App.topTitle]?.Clear();
      }
    }


    public static DateTime lastShiftSpaceTime = DateTime.MinValue;

    /// <summary>
    /// 执行 In
    /// </summary>
    public static void handleShiftSpace() {
      if (MainWindow.isLocked) {
        InputTiming.Resolve()?.Mark("hotkey-locked");
        return;
      }
      if (isShiftSpacing && DateTime.Now.Subtract(MainWindow.lastShiftSpaceTime).TotalMilliseconds < 5000) {
        InputTiming.Resolve()?.Mark("hotkey-busy");
        return;
      }
      
      var autoDotToken = GlobalHook.BeginAutoDotExecution(out var discontinuousSuffix);
      MainWindow.clearInputForCopy();
      MainWindow.lastShiftSpaceTime = DateTime.Now;
      MainWindow.lastShiftSpaceTitle = App.topTitle;

      var hotkeyTarget = WindowApi.GetForegroundWindow();
      isShiftSpacing = true;
      var inputTiming = InputTiming.Resolve();
      inputTiming?.Mark("hotkey-dispatch");
      Runner.aThread = () => InputTiming.Run(inputTiming, () => {
        try {
          if (WindowApi.GetForegroundWindow() != hotkeyTarget) {
            GlobalHook.CancelAutoDotExecution(autoDotToken);
            return true;
          }
          var phase = InputTiming.Point("shift-worker-start");
          if (F.isWindowsTerminal()) {
            // Fail closed before editor-style selection/copy or any injected key.
            WindowsTerminalInput.SelectCommand();
            App.mainWindow.canCtrlZ = false;
          } else {
            WindowsTerminalInput.Reset();
            App.mainWindow.BeginInputUndo();
          }
          phase = InputTiming.Point("idea-undo-checkpoint-end", phase);
          copyCurrentLine();
          phase = InputTiming.Point("current-line-end", phase);
          ShiftHome();
          InputTiming.Point("shift-home-end", phase);
          handleShiftSpace_(discontinuousSuffix: discontinuousSuffix, autoDotToken: autoDotToken);
          lastShiftSpaceTime = DateTime.Now;
        } catch (Exception e) {
          GlobalHook.CancelAutoDotExecution(autoDotToken);
          Log.Error(e);
        } finally {
          isShiftSpacing = false;
          InputTiming.Point("shift-discovery-end");
        }
        return true;
      });
    }

    private static void copyCurrentLine(string last = null) {
      if (F.isWindowsTerminal()) {
        currentLine = "";
        argStrEnd = null;
        return;
      }
      if (F.isCodeEditer()) {
        F.ReleaseCtrl();
        if (JsGrpcClient.TryGetCurrentLineContent(out var pluginLine)) {
          currentLine = pluginLine + "\n";
        } else {
          bool hasEnter = false;
          for (var i = 0; i < 3; i++) {
            currentLine = App.mainWindow.ctrlC();
            if (!hasEnter && currentLine.IsNullOrEmpty() && F.IsTopChineseInput() &&
                DateTime.Now.Subtract(GlobalHook.lastInputLetterTime).TotalMilliseconds < 2500) {
              hasEnter = true;
              Keyboard.Press(Key.Return);
              Keyboard.Release(Key.Return);
            }
  
            if (!string.IsNullOrEmpty(currentLine)) break;
          }
        }
      }
      if (currentLine.IsNotEmpty() && !currentLine.Contains("\n")) {
        if (last != currentLine) {
          InputKeys.Input("right");
          copyCurrentLine(currentLine);
        } else { // reback
          InputKeys.Input("left");
        }
      }


      argStrEnd = null;
    }

    #endregion
  }
}
