#region init

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.UI.WebControls.WebParts;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using fast.cmds;
using fast.loader;
using fast.@on;
using fast.tools;
using fast.utils;
using FastContracts;
using FastBroker;
using JiebaNet.Segmenter.Common;
using Newtonsoft.Json;
using ServiceStack.Common;
using ServiceStack.Text;
using static System.Net.Mime.MediaTypeNames;
using static Microsoft.WindowsAPICodePack.Shell.PropertySystem.SystemProperties.System;
using Clipboard = System.Windows.Clipboard;
using Cmd = fast.utils.Cmd;
using EnumerableExtensions = ServiceStack.Common.Extensions.EnumerableExtensions;
using Guid = System.Guid;
using InputKeys = fast.utils.InputKeys;
using Json = fast.utils.Json;
using Keyboard = fast.utils.Keyboard;
using MessageBox = System.Windows.MessageBox;
using Mouse = fast.utils.Mouse;
using Note = fast.loader.Note;
using Point = System.Drawing.Point;
using PrimaryScreen = fast.utils.PrimaryScreen;
using ResultBean = fast.utils.ResultBean;
using Shortcut = fast.loader.Shortcut;
using ThreadState = System.Threading.ThreadState;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  internal class CmdBeanHandler {
    /// <summary>
    /// 鼠标放到不会影响输入的位置
    /// </summary>
    public static System.Drawing.Point ZeroPoint;

    public static bool isRunningScriptWithoutHotkey = false;

    const string positionRegStr =
      @"\[\[([^\[\]]*?|(\[[^\[\]]*?\][^\[\]]+?)+|([^\[\]]+?\[[^\[\]]*?\])+|([^\[\]]+?\[[^\[\]]*?\])+[^\[\]]+?)\]\]";

    public static readonly Regex positionRegDemo =
      new Regex(
        @"\[\[([^\[\]]*?|(\[[^\[\]]*?\][^\[\]]+?)+|([^\[\]]+?\[[^\[\]]*?\])+|([^\[\]]+?\[[^\[\]]*?\])+[^\[\]]+?)\]\]");

    public static readonly Regex positionReg = new Regex(positionRegStr);

    private static DateTime lastRunIn = DateTime.Now;

    private static object _lock = new object();

    // Execution ownership is captured before scheduling, never read from a latest-token field.
    private static readonly AsyncLocal<long> autoDotContext = new AsyncLocal<long>();
    private static readonly ConcurrentDictionary<long, AutoDotRun> autoDotRuns = new();
    private static readonly AsyncLocal<bool> autoDotRootContext = new AsyncLocal<bool>();
    private static Action<bool> autoDotPositionCompletion;

    private sealed class AutoDotRun {
      internal readonly long Token;
      private int pending = 1;
      private bool failed;
      private bool finished;
      private bool rootDone;
      private bool hasInput;
      internal AutoDotRun(long token) {
        Token = token;
        System.Threading.Tasks.Task.Delay(60000).ContinueWith(_ => Finish(false));
      }
      internal void Add() { lock (this) { if (!finished) pending++; } }
      internal void Fail() { lock (this) { failed = true; } }
      internal void RootDone(bool success) {
        lock (this) {
          if (rootDone || finished) return;
          rootDone = true;
          Done(success);
        }
      }
      internal void InputDone(bool success, bool nonEmpty) {
        lock (this) { hasInput |= success && nonEmpty; Done(success); }
      }
      internal void Done(bool success) {
        lock (this) {
          if (finished) return;
          failed |= !success;
          if (--pending == 0) Finish(!failed && hasInput);
        }
      }
      private void Finish(bool success) {
        lock (this) {
          if (finished) return;
          finished = true;
          autoDotRuns.TryRemove(Token, out _);
          GlobalHook.CompleteAutoDotExecution(Token, success);
        }
      }
    }

    private sealed class AutoDotInput {
      private readonly AutoDotRun run;
      private readonly bool nonEmpty;
      private readonly bool invokeAfterPosition;
      private bool hostDone, positionDone, failed, published;
      internal long Token => run.Token;
      internal AutoDotInput(AutoDotRun run, bool nonEmpty, bool invokeAfterPosition = true) { this.run = run; this.nonEmpty = nonEmpty; this.invokeAfterPosition = invokeAfterPosition; run.Add(); }
      internal void HostDone(bool success) { lock (this) { hostDone = true; positionDone |= !invokeAfterPosition; failed |= !success; Publish(); } }
      internal void PositionDone(bool success) { lock (this) { positionDone = true; failed |= !success; Publish(); } }
      private void Publish() {
        if (published || !hostDone || (!failed && !positionDone)) return;
        published = true;
        if (failed || !invokeAfterPosition) { run.InputDone(!failed, nonEmpty); return; }
        // Await the complete callback, including awaited nested input, before releasing this input.
        if (!PublishRequest.of("afterPosition", null, reply => run.InputDone(!reply.ContainsKey("msg"), nonEmpty), run.Token))
          run.InputDone(false, nonEmpty);
      }
    }

    public static T WithAutoDotToken<T>(long token, Func<T> action) {
      var previous = autoDotContext.Value;
      autoDotContext.Value = token;
      try { return action(); } finally { autoDotContext.Value = previous; }
    }

    public static Action<bool> TakeAutoDotPositionCompletion(out long token) {
      var completion = Interlocked.Exchange(ref autoDotPositionCompletion, null);
      token = (completion?.Target as AutoDotInput)?.Token ?? 0;
      return completion;
    }

    public static ResultBean Run(CmdBean cmd, Runner.Handler callback = null, long autoDotToken = 0) {
      if (autoDotToken == 0) return RunOwned(cmd, callback);
      var run = new AutoDotRun(autoDotToken);
      if (!autoDotRuns.TryAdd(autoDotToken, run)) return null;
      try {
        var previousRoot = autoDotRootContext.Value;
        autoDotRootContext.Value = true;
        try { return WithAutoDotToken(autoDotToken, () => RunOwned(cmd, callback)); }
        finally { autoDotRootContext.Value = previousRoot; }
      } catch { run.RootDone(false); throw; }
    }

    /// <summary>Preserves normal command admission while carrying a single native selection to its tool.</summary>
    internal static ResultBean RunNativeSelection(CmdBean command, ConfigurationRuntimeEffects.NativeApiDeviceLaunch launch) {
      try { return RunOwned(command, null, launch); }
      catch (Exception error) { Log.Error(error); return null; }
    }

    /// <summary>Keeps the search presentation's source bound to the queued command.</summary>
    internal static ResultBean RunSearchSelection(CmdBean command, (IntPtr Window, uint Thread, uint Process) source) {
      try { return RunOwned(command, null, searchSource: source); }
      catch (Exception error) { Log.Error(error); return null; }
    }

    private static ResultBean RunOwned(CmdBean cmd, Runner.Handler callback = null,
        ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch = null,
        (IntPtr Window, uint Thread, uint Process)? searchSource = null) {

      if (!ScriptConfigurationService.BeforeExecute(cmd)) { FinishAutoDotRoot(false); callback?.Invoke(); return null; }
      if (cmd.IsAuto) {
        return Run_(cmd, callback);
      }

      if (cmd.WhatEnum == CmdWhatEnum.Copy ||
          cmd.WhatEnum == CmdWhatEnum.HotkeyToJs ||
          cmd.WhatEnum == CmdWhatEnum.Tool) {
        return Run_(cmd, callback, nativeApiLaunch);
      }

      lock (_lock) {
        // ctrl k 不执行自定义热键
        if (cmd.WhatEnum == CmdWhatEnum.Shortcut
            && Regex.IsMatch(cmd.Executor, @"(\uffff|^)\s*ctrl k\s*(\uffff|$)")) {
          F.RunUI(() => { App.mainWindow.UnAllHotkey(); });
          isRunningScriptWithoutHotkey = true;
          return Run_(cmd, () => {
            F.Debounce(1000, () => {
              F.RunUI(() => {
                isRunningScriptWithoutHotkey = false;
                App.mainWindow.RegistHotkeys();
              });
            });
          });
        }

        return Run_(cmd, callback, searchSource: searchSource);
      }
    }

    public static DateTime startRunTime = DateTime.MinValue;

    public static bool isCmdRunning {
      get { return DateTime.Now.Subtract(startRunTime).TotalMilliseconds < 8 * 1000; }
      set { startRunTime = value ? DateTime.Now : DateTime.MinValue; }
    }


    private static int manualRefreshPending;

    /// <summary>Coalesces background manual refreshes without reloading watched scripts.</summary>
    public static void RequestRefreshCmds() {
      if (Interlocked.CompareExchange(ref manualRefreshPending, 1, 0) != 0) return;
      F.RunUIAsync(async () => {
        try {
          ShiftSpace.clearTabPostions();
          App.mainWindow.InfoPanel.Children.Clear();
          App.mainWindow.isOpenPassive = true;
          await System.Threading.Tasks.Task.Run(RefreshManualCommands);
          StartupNavigation.ShowStartup();
        } catch (Exception error) {
          Log.Error(error);
        } finally {
          Interlocked.Exchange(ref manualRefreshPending, 0);
        }
      });
    }

    /// <summary>Refreshes unwatched paths and legacy hotkeys with one final index warmup.</summary>
    private static void RefreshManualCommands() {
      var deferred = Search.DeferIndexWarmup;
      Search.DeferIndexWarmup = true;
      try {
        // Legacy .scs watchers do not reconcile missed creation, deletion or rename events.
        HotkeyCmd.Refresh();
        TopPathCmd.Refresh();
        PathCmd.Refresh();
        Shortcut.RefreshCache();
        FinishCommandRefresh();
      } finally {
        Search.DeferIndexWarmup = deferred;
      }
      if (!deferred) Search.Default().WarmIndexes();
    }

    public static void RefreshCmds() {
      F.RunUI(() => { ShiftSpace.clearTabPostions(); });
      HotkeyCmd.Refresh();
      TopPathCmd.Refresh();
      PathCmd.Refresh();
      Shortcut.Refresh();
      Js.Refresh();
      Input.Refresh();
      Tool.Refresh();
      FinishCommandRefresh();
    }

    /// <summary>Rebuilds only locale-dependent commands without resetting unrelated shortcuts or paths.</summary>
    public static void RefreshLocalizedCmds() {
      if (Settings.Locale == "zh-CN" || Settings.Locale == "zh-TW") TaskThread.EnsureChineseSearchDictionary();
      Search.Default().clearOldReuslt();
      Search.Browser().clearOldReuslt();
      var deferred = Search.DeferIndexWarmup;
      Search.DeferIndexWarmup = true;
      try {
        Js.Refresh(false);
        Input.Refresh();
        Tool.Refresh();
      } finally {
        Search.DeferIndexWarmup = deferred;
      }
      FinishCommandRefresh();
      if (!deferred) Search.Browser().WarmIndexes();
    }

    /// <summary>Publishes refreshed search state and clears stale result UI.</summary>
    private static void FinishCommandRefresh() {
      F.RunUI(() => {
        Search.Default().Refresh(true);
        App.mainWindow.InfoPanel.Children.Clear();
        App.mainWindow.isOpenPassive = true;
        if (App.mainWindow.IsVisible) App.mainWindow.maxWindow();
      });
      if (!Search.DeferIndexWarmup) Search.Default().WarmIndexes();
    }

    /// <summary>Rebuilds changed search-directory commands off the settings window's UI thread.</summary>
    public static void RefreshSearchPathsAsync() {
      F.Debounce(150, () => System.Threading.Tasks.Task.Run(() => {
        try {
          PathCmd.Refresh();
          F.RunUIAsync(() => {
            ShiftSpace.clearTabPostions();
            Search.Default().Refresh(true);
            App.mainWindow.InfoPanel.Children.Clear();
            App.mainWindow.isOpenPassive = true;
            App.mainWindow.maxWindow();
          });
        } catch (Exception error) {
          Log.ErrorOnlyLog(error);
        }
      }));
    }


    /// <summary>Returns the active main window to startup navigation, or dismisses inactive UI and temporary positions.</summary>
    public static void ClearInfosAndPositions() {
      F.RunUI(() => {
        if (App.mainWindow.isCtrlF) {
          App.mainWindow.ExitRichSearch();
          App.mainWindow.CmdTextBox.Clear();
          App.mainWindow.setCmdTip("");
          return;
        }
        App.mainWindow.Hide(restorePreviousWindow: App.mainWindow.IsActive);
        ShiftSpace.clearTabPostions();
        App.mainWindow.InfoPanel.Children.Clear();
        F.CloseAllMsgBox();
      });
    }

    public static void SetSimpleName(CmdBean cmd) {
      if (cmd.NameSimple != null) return;
      var name = CoreClient.GetSimpleCommandName(new CommandModelRequest {
        Operation = CommandModelOperation.SimpleName, Name = cmd.Name,
        SearchLocale = Settings.Locale, SearchRuleVersion = SearchLocaleRules.CurrentVersion,
        Kind = (int)cmd.WhatEnum, Types = F.GetTypes(),
        WordsWithNum = F.WordsWithNum.ToArray()
      });
      var label = cmd.CanEndDoubleSpace ? I18n.T("Can end with two spaces") :
        cmd.CanEndSpace ? I18n.T("Can end with one space") : null;
      if (label != null) {
        var sign = (cmd.CanEndDoubleSpace ? "[//²//]" : "[//¹//]") + "(" + label + ")";
        name = Regex.Replace(name, @"^([^\]]+\]|[\u4E00-\u9FA5A-Za-z0-9_]+)", match => match.Value + sign);
      }
      cmd.NameSimple = name;
    }

    #endregion

    #region run

    private static ResultBean Run_(CmdBean cmd, Runner.Handler callback = null,
        ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch = null,
        (IntPtr Window, uint Thread, uint Process)? searchSource = null) {
      if (!cmd.IsAuto) {
        GlobalHook.lastCtrlTime = DateTime.MinValue;
        isCmdRunning = true;
      }

      ResultBean result = null;
      try {
        var inputTimingPhase = InputTiming.Point("before-run-begin");
        if (!BeforeRun(cmd, searchSource)) {
          FinishAutoDotRoot(false);
          isCmdRunning = false;
          callback?.Invoke();
          return null;
        }
        InputTiming.Point("before-run-end", inputTimingPhase);
        switch (cmd.WhatEnum) {
          // 可能在焦点窗口输入内容  在执行命令中调用 AfterRun(str)
          case CmdWhatEnum.Bat:
            result = RunBat(cmd);
            break;
          case CmdWhatEnum.Input:
          case CmdWhatEnum.Clip:
          case CmdWhatEnum.Shortcut:
            result = RunInput(cmd, callback, true, null, cmd.WhatEnum == CmdWhatEnum.Clip ? searchSource : null);
            FinishAutoDotRoot(true);
            callback = null;
            break;
          case CmdWhatEnum.Tool:
            result = RunTool(cmd, nativeApiLaunch);
            break;
          case CmdWhatEnum.HotkeyToJs:
            if (!isRunningScriptWithoutHotkey) {
              RunHotkeyToJs(cmd, callback);
              callback = null;
              AfterRun(cmd);
            }

            break;

          // 不会再焦点窗口输入内容
          case CmdWhatEnum.StatusBarTool:
            result = RunStatusBarTool(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Js:
            result = RunJs(cmd, true, callback);
            callback = null;
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Python:
            result = RunPython(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.In:
            lastRunIn = DateTime.Now;
            result = RunJs(cmd, false, callback);
            callback = null;
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Copy:
            MainWindow.lastRunCopyCmd = DateTime.Now;
            MainWindow.lastResponseCopyCmd = DateTime.MinValue;
            result = RunCopy(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.TopPathCmd:
          case CmdWhatEnum.PathCmd:
            result = RunPathCmd(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.ShowMsgBox:
            ShowMsgBox(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Note:
            RunNote(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Notes:
            RunNotes(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Link:
            RunLink(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.ToWindow:
            RunToWindow(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Clipboard:
            RunClipboard(cmd);
            AfterRun(cmd);
            break;
          case CmdWhatEnum.Focus:
            RunFocus(cmd);
            AfterRun(cmd);
            break;

          case CmdWhatEnum.Default:
            AfterRun(cmd);
            break;
          default:
            AfterRun(cmd);
            Log.Error(cmd.WhatEnum + " : " +
              I18n.T("This command type has no registered execution handler"));
            break;
        }
      } catch (FastBroker.LicenseAccessException e) {
        FinishAutoDotRoot(false);
        isCmdRunning = false;
        RebackInputLanguageToChinese();
        LicenseRuntime.ShowRestriction(e.Status, e.PreviouslySubscribed);
      } catch (Exception e) {
        FinishAutoDotRoot(false);
        isCmdRunning = false;
        RebackInputLanguageToChinese();
        Log.Error(e);
      }

      if (cmd.WhatEnum != CmdWhatEnum.Input && cmd.WhatEnum != CmdWhatEnum.Clip &&
          cmd.WhatEnum != CmdWhatEnum.Shortcut && cmd.WhatEnum != CmdWhatEnum.In && cmd.WhatEnum != CmdWhatEnum.Js)
        FinishAutoDotRoot(false);
      callback?.Invoke();
      return result;
    }

    #endregion

    #region runNote

    private static void RunNote(CmdBean cmd) {
      var note = "";
      if (cmd.Executor.Contains("\n") && cmd.SourceName.EndsWith(Note.signGroup)) {
        note = cmd.Executor.TrimEnd();
      } else {
        note = Note.Read(cmd.Executor).TrimEnd();
      }

      utils.Runner.ThreadUI(App.mainWindow, () => {
        Window box = F.Show($"{IconFont.edit} {cmd.NameSimple}",
          note,
          false);
        Runner.aThread = () => {
          Thread.Sleep(1000);
          F.RunUI(() => {
            box.Activate();
            box.Focus();
          });
        };

      });
    }

    /// <summary>
    /// 判断网址是否可以访问
    /// </summary>
    /// <param name="Url"></param>
    /// <returns></returns>
    protected static bool CheckPageUrl(string url) {
      bool result = false;
      try {
        if (url.IndexOf("http").Equals(-1)) {
          url = "http://" + url;
        }

        HttpWebRequest myHttpWebRequest = (HttpWebRequest)WebRequest.Create(url);
        myHttpWebRequest.UserAgent = "Mozilla/5.0 (Windows NT 6.1; WOW64; Trident/7.0; rv:11.0) like Gecko";
        myHttpWebRequest.Method = "GET";
        HttpWebResponse myHttpWebResponse = (HttpWebResponse)myHttpWebRequest.GetResponse();
        if (myHttpWebResponse.StatusCode == HttpStatusCode.OK) {
          result = true;
        }

        myHttpWebResponse.Close();
      } catch {
        result = false;
      }

      return result;
    }

    private static void RunNotes(CmdBean cmd) {
      utils.Runner.aThread = () => {
        string url = Settings.HexoNoteLocalBaseUrl.TrimEnd('/') + "/";
        if (!string.IsNullOrWhiteSpace(Settings.HexoNoteBaseUrl) && !CheckPageUrl(url)) {
          url = Settings.HexoNoteBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(cmd.SourceName);
        } else {
          url += Uri.EscapeDataString(cmd.SourceName);
        }

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
      };
    }

    private static void RunLink(CmdBean cmd) {
      utils.Runner.aThread = () => {
        var text = loader.Link.Read(cmd.Executor);
        foreach (var e in new Regex("[\n]").Split(text)) {
          if (!e.IsNullOrEmpty()) {
            var path = e;

            path = Regex.Replace(path,
              @"(?<=c:\\users\\).*?(?=\\appdata\\)",
              Environment.UserName,
              RegexOptions.IgnoreCase);

            if (!path.Contains("'") && !path.Contains("\"")) {
              if (!File.Exists(path) && !Directory.Exists(path)) {
                if (Regex.IsMatch(path, @"^[C-Fc-f]:")) {
                  var pathC = Regex.Replace(path, @"^[C-Fc-f]:", "C:");
                  var pathD = Regex.Replace(path, @"^[C-Fc-f]:", "D:");
                  var pathE = Regex.Replace(path, @"^[C-Fc-f]:", "E:");
                  var pathF = Regex.Replace(path, @"^[C-Fc-f]:", "F:");
                  if (File.Exists(pathC)) {
                    path = pathC;
                  } else if (File.Exists(pathD) && !Directory.Exists(pathD)) {
                    path = pathD;
                  } else if (File.Exists(pathE) && !Directory.Exists(pathE)) {
                    path = pathE;
                  } else if (File.Exists(pathF) && !Directory.Exists(pathF)) {
                    path = pathF;
                  } else {
                    Log.Error($"[{I18n.T("File not found")}] {path}");
                    return;
                  }
                }
              }

              if (File.Exists(path)) {
                path = $"\"{path}\"";
                Keyboard.Release(Key.LWin);
                Keyboard.Press(Key.LWin);
                Keyboard.Press(Key.R);
                Keyboard.Release(Key.R);
                Keyboard.Release(Key.LWin);
                Thread.Sleep(300);
                InputKeys.Input("'" + path + "'");
                Thread.Sleep(100);
                InputKeys.Input("return");
                return;
              }

              path = $"\"{path}\"";
            }

            if (!string.IsNullOrWhiteSpace(cmd.Arguments) && Regex.IsMatch(path, @"https?:.*=\S*$")) {
              path = Regex.Replace(path, @"(?<==).*$", cmd.Arguments.Trim());
            }

            if (path.StartsWith("\"") && path.EndsWith("\"")) {
              path = path.Sub(1, path.Length - 1);
            }

            Cmd.RunCmd($"start \"\" \"{path}\"");
          }
        }
      };
    }

    #endregion

    #region input

    public static DateTime lastInpuTime = DateTime.MinValue;
    public static DateTime lastRunF13 = DateTime.Now;
    public static DateTime lastPositionTime = DateTime.MinValue;
    public static DateTime lastCbTime = DateTime.MinValue;
    static ConcurrentQueue<Action> cbs = new ConcurrentQueue<Action>();
    public const string scriptSync = "__scriptSync__";


    static int cbsSleep = 20;
    static Thread cbsThread;
    private static int pendingScriptInputs;

    /// <summary>Includes queued scripts when checking whether automatic input has finished.</summary>
    internal static bool HasPendingInput => isCmdRunning || isRunningInput || F.isInputting || Volatile.Read(ref pendingScriptInputs) > 0;

    /// <summary>Warms pure execution/input preparation without executing or metering a script.</summary>
    internal static void WarmInput() {
      LicenseRuntime.QueueSearchPreparation();
      InputKeys.GetKey("ENTER");
      CoreClient.PrepareExecution(new ExecutionPreparationRequest {
        Operation = ExecutionPreparationOperation.BeforeRun, KeepUi = true, IsInputOrShortcut = true
      });
      CoreClient.PrepareInputSteps(new InputStepRequest {
        Commands = new[] { "ctrl v", "copy(sample)", "left (2)" }
      });
    }

    private static void FinishAutoDotRoot(bool success) {
      if (autoDotRuns.TryGetValue(autoDotContext.Value, out var run)) {
        if (!success) run.Fail();
        if (autoDotRootContext.Value) run.RootDone(success);
      }
    }

    public static ResultBean RunInput(CmdBean cmdBean, Runner.Handler callback = null, bool isWait = true,
      Action<bool> completedCallback = null) {
      return RunInput(cmdBean, callback, isWait, completedCallback, null);
    }

    /// <summary>Queues input and preserves the original search target for a saved clip.</summary>
    private static ResultBean RunInput(CmdBean cmdBean, Runner.Handler callback, bool isWait,
      Action<bool> completedCallback, (IntPtr Window, uint Thread, uint Process)? clipSource) {
      var inputTiming = InputTiming.Capture();
      var autoDotToken = autoDotContext.Value;
      var isClip = cmdBean.WhatEnum == CmdWhatEnum.Clip;
      var autoDotInput = autoDotRuns.TryGetValue(autoDotToken, out var inputRun)
        ? new AutoDotInput(inputRun, isClip || !string.IsNullOrWhiteSpace(cmdBean.Executor), !isClip) : null;
      var queuedAt = InputTiming.Point("input-enqueue");
      var terminalTarget = WindowsTerminalInput.CaptureInputTarget();
      if (DateTime.Now.Subtract(MainWindow.lastRunCopyCmd).TotalMilliseconds < 500) {
        MainWindow.lastResponseCopyCmd = DateTime.Now;
      }

      if (cmdBean.SourceName != scriptSync) {
        utils.Runner.aThread = () => {
          InputTiming.Point("input-worker-start", queuedAt);
          RunInput_(cmdBean, callback, isWait, completedCallback, terminalTarget, autoDotInput, clipSource);
          if (cmdBean.WhatEnum == CmdWhatEnum.Shortcut) {
            F.reBackCtrl();
          }
        };
        return null;
      }

      cbsSleep = 1;
      F.Debounce(3000, () => { cbsSleep = 20; });
      Interlocked.Increment(ref pendingScriptInputs);
      cbs.Enqueue(() => InputTiming.Run(inputTiming, () => {
        InputTiming.Point("input-queue-dequeued", queuedAt);
        RunInput_(cmdBean, callback, isWait, completedCallback, terminalTarget, autoDotInput, clipSource);
        return true;
      }));
      if (cbsThread == null || cbsThread?.ThreadState == ThreadState.Stopped) {
        cbsThread = new Thread(() => {
          while (true) {
            if (cbs.TryDequeue(out var action)) {
              action();
            } else {
              Thread.Sleep(cbsSleep);
            }
          }
        }) {
          IsBackground = true
        };
        cbsThread?.Start();
      }


      return null;
    }


    static DateTime timeCountCtrlShiftW = DateTime.MinValue;
    static int countCtrlShiftW;

    public static int CountCtrlShiftW {
      get {
        if (DateTime.Now.Subtract(timeCountCtrlShiftW).TotalMilliseconds > 2000) return 0;

        return countCtrlShiftW;
      }
      set {
        timeCountCtrlShiftW = DateTime.Now;
        countCtrlShiftW = value;
      }
    }


    private static void RunInput_(CmdBean cmdBean, Runner.Handler callback, bool isWait, Action<bool> completedCallback,
        WindowsTerminalInput.Snapshot terminalTarget, AutoDotInput autoDotInput,
        (IntPtr Window, uint Thread, uint Process)? clipSource) {
      WindowsTerminalInput.SetInputTarget(terminalTarget);
      var succeeded = false;
      try {
        var inputTimingPhase = InputTiming.Point("input-busy-wait-begin");
        while (ShiftSpace.isTabing || F.isInputting || autoDotPositionCompletion != null) {
          Thread.Sleep(5);
        }
        inputTimingPhase = InputTiming.Point("input-busy-wait-end", inputTimingPhase);

        lastInpuTime = DateTime.Now;

        if (cmdBean.SourceName == scriptSync) {
          F.isInputting = true;
        }

        var pauseInputUntil = F.timePauseInput.AddMilliseconds(2000);
        while (F.timePauseInput != DateTime.MinValue && DateTime.Now < pauseInputUntil) {
          Thread.Sleep(Math.Max(1, Math.Min((int)Math.Ceiling((pauseInputUntil - DateTime.Now).TotalMilliseconds), 20)));
        }
        InputTiming.Point("input-pause-wait-end", inputTimingPhase);

        if ((cmdBean.SourceName == scriptSync || !cmdBean.IsNotChangeUI) && !PrepareInputForeground(cmdBean.SourceName == scriptSync))
          throw new SilenceException("Input stopped because no external foreground window was ready after hiding FastGoTo.");
        if (clipSource.HasValue && WindowApi.GetForegroundWindow() != clipSource.Value.Window)
          throw new SilenceException("The original search window is no longer the paste target.");
        WindowsTerminalInput.BeforeInputStep();
        if (terminalTarget != null && CountCtrlShiftW > 0)
          throw new InvalidOperationException("Windows Terminal completion cannot use editor deletion commands.");
        if (CountCtrlShiftW > 0) {
          if (!Regex.IsMatch(cmdBean.Executor, @"\b(ctrl|shift)\s+(enter|return|w)\b", RegexOptions.IgnoreCase)) {
            for (var i = 0; i < CountCtrlShiftW; i++) {
              MainWindow.CtrlShiftW();
            }

            CountCtrlShiftW = 0;
          }
        }

        try {
          var inputStarted = InputTiming.Point("input-execute-begin");
          InputKeys.UnsafeDeleteBlocked = false;
          succeeded = RunInput__(cmdBean, isWait, autoDotInput, clipSource);
          InputTiming.Point("input-execute-end", inputStarted);
        } catch (SilenceException) {
        } catch (Exception e) {
          Log.Error(e);
        }

        try {
          var afterStarted = InputTiming.Point("input-after-run-begin");
          AfterRun(cmdBean);
          RebackPoint();
          InputTiming.Point("input-after-run-end", afterStarted);

          for (var i = 0; i < 10; i++) {
            cmdBean.Has[i] = null;
          }
        } catch (Exception e) {
          succeeded = false;
          Log.Error(e);
        }
      } catch (Exception e) {
        succeeded = false;
        isCmdRunning = false;
        Log.Error(e);
      } finally {
        if (WindowsTerminalInput.ClipboardTouched) RebackClip();
        WindowsTerminalInput.ClearInputTarget();
        if (cmdBean?.SourceName == scriptSync) {
          F.isInputting = false;
          Interlocked.Decrement(ref pendingScriptInputs);
        }
        RebackInputLanguageToChinese();

        var inputSucceeded = succeeded && !InputKeys.UnsafeDeleteBlocked;
        try {
          callback?.Invoke();
          completedCallback?.Invoke(inputSucceeded);
          InputTiming.Point("input-complete");
        } catch (Exception e) {
          inputSucceeded = false;
          Log.Error(e);
        } finally {
          autoDotInput?.HostDone(inputSucceeded);
        }
      }
    }

    static double screenScale = PrimaryScreen.DpiX() / 96.0;
    public static DateTime copyTimeInput = DateTime.MinValue;
    public static DateTime timeAutoShiftSpace = DateTime.MinValue;
    public static bool isshiftLefting;
    public static int countShiftSelect;
    public static Point pointBackup;


    public static void BackupClip() {
      if (!ManualClipboard.HasValue && string.IsNullOrWhiteSpace(MainWindow.copyTextManual)) {
        MainWindow.setCopyTextManual(MainWindow.getClipText());
      }
    }


    static int delayRebackClip = 200;

    public static void RebackClip() {
      F.Debounce(delayRebackClip, () => {
        if (F.isInputting ||
            DateTime.Now.Subtract(timeWaitPaste).TotalMilliseconds < 2000 ||
            DateTime.Now.Subtract(ShiftSpace.timeShiftSpace).TotalMilliseconds < delayRebackClip ||
            DateTime.Now.Subtract(lastInpuTime).TotalMilliseconds < delayRebackClip ||
            ShiftSpace.isTabing ||
            App.mainWindow.isFinding ||
            App.mainWindow.isCtrlVing ||
            App.mainWindow.isCtrlCing ||
            isCmdRunning || isRunningHotkey || isRunningInput || isRunningScriptWithoutHotkey ||
            ShiftSpace.isShiftSpacing) {
          Runner.aThread = RebackClip;
          return;
        }



        ManualClipboard.Restore();
      });
    }

    static DateTime timeWaitPaste = DateTime.MinValue;

    /// <summary>Replaces the initial delay only for JS clipboard paste into an already focused, stable editor.</summary>
    private static void WaitForInputStart(CmdBean cmdBean, bool isClipboardPaste) {
      var started = Stopwatch.StartNew();
      var target = App.LastWindowHwnd;
      var foregroundChangedAt = App.mainWindow.lastTimeTopHwndChanged;

      /// <summary>Rechecks the same editor target and released modifiers around the focus acknowledgement.</summary>
      bool TargetReady() {
        return F.isCodeEditer() && target != IntPtr.Zero && target == App.LastWindowHwnd && target == App.topHwnd &&
          target == TaskThread.TopWindow?.Hwnd && target.ToString() == App.topWindow?.hwnd &&
          target == WindowApi.GetForegroundWindow() && foregroundChangedAt == App.mainWindow.lastTimeTopHwndChanged &&
          DateTime.Now.Subtract(foregroundChangedAt).TotalMilliseconds >= 1000 &&
          !F.IsDown((int)Keys.ControlKey) && !F.IsDown((int)Keys.ShiftKey) && !F.IsDown((int)Keys.Menu) &&
          !F.IsDown((int)Keys.LWin) && !F.IsDown((int)Keys.RWin);
      }

      if (isClipboardPaste && cmdBean.WhatEnum == CmdWhatEnum.Input && cmdBean.IcoString == IconFont.js &&
          cmdBean.IsNotChangeUI && cmdBean.IsUseForLastWindow && !cmdBean.IsContinuousInput &&
          TargetReady() &&
          JsGrpcClient.TryIsEditorFocused(out var focused, 100) && focused && TargetReady()) {
        InputTiming.Point("input-start-editor-ready");
        return;
      }

      // A failed readiness check consumes the original wait budget instead of adding another delay.
      var remaining = 200 - (int)started.ElapsedMilliseconds;
      if (remaining > 0) Thread.Sleep(remaining);
      InputTiming.Point("input-start-delay-end");
    }

    /// <summary>Pastes a saved clip while its destination and the clipboard remain valid.</summary>
    private static bool PasteSavedClip(CmdBean cmdBean, IntPtr targetHwnd,
        (IntPtr Window, uint Thread, uint Process)? clipSource) {
      if (clipSource.HasValue && (clipSource.Value.Window != targetHwnd ||
          !WindowApi.IsLiveSearchSource(clipSource.Value, includeCapturedMessageWindow: true))) return false;

      var observedClipboardSequence = ManualClipboard.SequenceNumber;
      if (!Clip.TryRead(cmdBean, out var clipValue) || WindowApi.GetForegroundWindow() != targetHwnd) return false;
      var pasted = false;
      uint pasteSequence = 0;
      ClipPastePayload payload = null;
      try {
        F.ClipThread(() => {
          if (WindowApi.GetForegroundWindow() != targetHwnd) return;
          if (ManualClipboard.SequenceNumber != observedClipboardSequence && !ManualClipboard.IsAutomaticWrite) return;
          var preparationSequence = ManualClipboard.SequenceNumber;
          if (ClipPastePayload.IsRich(clipValue)) {
            payload = ClipPastePayload.Create(clipValue, cmdBean.Arguments);
            if (WindowApi.GetForegroundWindow() != targetHwnd) return;
            if (ManualClipboard.SequenceNumber != preparationSequence && !ManualClipboard.IsAutomaticWrite) return;
            ManualClipboard.MarkAutomaticWrite();
            try { System.Windows.Forms.Clipboard.SetDataObject(payload.Data, true, 10, 20); }
            finally { ManualClipboard.MarkAutomaticWrite(); }
          } else {
            WindowApi.copy(cmdBean.Arguments + clipValue);
          }
          pasteSequence = ManualClipboard.SequenceNumber;
          if (WindowApi.GetForegroundWindow() != targetHwnd ||
              ManualClipboard.SequenceNumber != pasteSequence) return;
          Keyboard.Press(Key.RightCtrl);
          try {
            if (WindowApi.GetForegroundWindow() != targetHwnd ||
                ManualClipboard.SequenceNumber != pasteSequence) return;
            try { Keyboard.Press(Key.V); }
            finally { Keyboard.Release(Key.V); }
          }
          finally { Keyboard.Release(Key.RightCtrl); }
          pasted = true;
        });
        if (pasted) Thread.Sleep(100);
      } catch (Exception e) {
        Log.Error(e, "Clipboard value could not be prepared or pasted.");
      } finally {
        payload?.Dispose();
        F.RebackClipboardIfSequence(pasteSequence);
      }
      return pasted;
    }

    private static bool RunInput__(CmdBean cmdBean, bool isWait = true, AutoDotInput autoDotInput = null,
        (IntPtr Window, uint Thread, uint Process)? clipSource = null) {
      WindowsTerminalInput.PrepareQueuedInput(cmdBean.Executor);
      var inputTimingPhase = InputTiming.Point("input-target-begin");
      // > publishRequest
      var isShortcut = cmdBean.WhatEnum == CmdWhatEnum.Shortcut;
      if (isShortcut && Regex.IsMatch(cmdBean.Executor, @"^\s*>\s*[A-Za-z0-9]+\s*$")) {
        var name = Regex.Matches(cmdBean.Executor, @"[A-Za-z0-9]+")[0].Value;

        var jsCmdBean = getJsCmdBean(cmdBean, null);
        bool ok = false;
        PublishRequest.of(name, jsCmdBean.ToJson(), (dict) => { ok = true; });
        DateTime t_ = DateTime.Now;
        while (!ok) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 10_000) {
            Runner.aThread = () => {
              Thread.Sleep(200);
              Log.Error(I18n.T("Timed out waiting for a response;") + " publishRequest: " + name);
            };
            return false;
          }

          Thread.Sleep(10);
        }

        autoDotInput?.PositionDone(true);
        return true;
      }

      if (DateTime.Now.Subtract(App.mainWindow.lastTimeTopHwndChanged).TotalMilliseconds < 1000) {
        Thread.Sleep(200);
      }

      // 执行 In|F24 的时候 不用等待
      if (isWait && !isShortcut) {
        // Input must respect the foreground selected by Windows after search dismissal.
        var topHwnd = WindowApi.GetForegroundWindow();
        if (topHwnd == IntPtr.Zero || topHwnd == App.mainWindow.Hwnd) return false;

        if (DateTime.Now.Subtract(lastRunIn).TotalMilliseconds > 100 &&
            DateTime.Now.Subtract(lastRunF13).TotalMilliseconds > 100) {
          Thread.Sleep(100);
        }

        if (WindowApi.GetForegroundWindow() != topHwnd) {
          Log.Error("Input stopped because the foreground window changed before input started.");
          return false;
        }
      }

      if ((cmdBean.WhatEnum == CmdWhatEnum.Input || cmdBean.WhatEnum == CmdWhatEnum.Shortcut) &&
          hasOneKeyInput(cmdBean.Executor ?? "")) {
        switchToEnInput(); // Recheck after queue waits.
      }

      // Clip: execution always reads the Host-bound file, not a stale search preview.
      if (cmdBean.WhatEnum == CmdWhatEnum.Clip) {
        var targetHwnd = WindowApi.GetForegroundWindow();
        if (targetHwnd == IntPtr.Zero || targetHwnd == App.mainWindow.Hwnd) return false;
        return PasteSavedClip(cmdBean, targetHwnd, clipSource);
      }


      // 开发 fast  [[1] ], [[end] ] ➞ [[11] ], 
      var inputWindowTitle = WindowApi.GetTitle(WindowApi.GetForegroundWindow());
      if (inputWindowTitle.StartsWith("fast ")) {
        cmdBean.Executor = Regex.Replace(cmdBean.Executor, @"\[\[(\d+?)\]\]", "[[$1$1]]");
        cmdBean.Executor = Regex.Replace(cmdBean.Executor, @"\[\[\s*(end)\s*\]\]", "[[$1$1]]");
      } else if (inputWindowTitle.Contains("jupyter")) {
        cmdBean.Executor = Regex.Replace(cmdBean.Executor, @"\[\[(\d+)\]\]", "[[_$1]]");
        if (cmdBean.Executor.Contains("...")) {
          var match = positionReg.Match(cmdBean.Executor);
          while (match.Success) {
            var m = match.Groups[0].Value;
            if (m.Contains("...")) {
              cmdBean.Executor = cmdBean.Executor.ReplaceFirst(m, m.ReplaceFirst("...", ".."));
            }

            match = match.NextMatch();
          }
        }
      }

      inputTimingPhase = InputTiming.Point("input-target-end", inputTimingPhase);
      var executor = cmdBean.Executor;

      var notRebackPoint = executor.Contains("__notRebackPoint__");
      if (notRebackPoint) {
        executor = executor.Replace("__notRebackPoint__", "");
      }

      {
        var isMove = Regex.IsMatch(executor, @"^\s*(move([tT]o)?(?=.+click)|click)\(");
        if (!notRebackPoint &&
        (cmdBean.SourceName == scriptSync ||
         cmdBean.WhatEnum == CmdWhatEnum.Input) &&
            (hasOneKeyInput(cmdBean.Executor) ||
             isMove)) {
          BackupPoint();
        }
      }

      if (isShortcut) {
        if (executor.Contains("{") || cmdBean.SourceName.Contains("/d")) {
          if (handleScript(cmdBean, ref executor)) return false;
        }

        DateTime t_ = DateTime.Now;
        while (WindowApi.GetProcessName(WindowApi.GetForegroundWindow()) == App.ProcessName) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 300) break;
          Thread.Sleep(10);
        }

        if (F.isTerminal()) {
          ShiftSpace.clearTopTabPositions();
        }
      }

      // 字符串输入 ➞ copy ctrl+v
      var cmds = executor.Split('\uffff');
      if (Regex.IsMatch(executor, @"['""]")) {
        bool has = false;
        var ls = cmds.Select(v => {
          v = v.Trim();

          if (Regex.IsMatch(v, @"^('|"").*\\1$")) {
            has = true;
            v = v.Sub(1, v.Length - 1);
            v = $"copy({v})\uffffctrl v";
          }

          return v;
        }).ToList();
        if (has) {
          cmds = Regex.Split(ls.Join("\uffff"), @"\uffff");
        }
      }


      // One closed preparation batch; private argument contents stay in the host.
      var stepRequest = new InputStepRequest {
        Commands = cmds, IsShortcut = isShortcut, IsTerminal = F.isTerminal(),
        ArgumentsEndSpace = cmdBean.Arguments != null && cmdBean.Arguments.EndsWith(" ")
      };
      inputTimingPhase = InputTiming.Point("input-step-policy-begin", inputTimingPhase);
      var preparedSteps = CoreClient.PrepareInputSteps(stepRequest).Steps;
      inputTimingPhase = InputTiming.Point("input-step-policy-end", inputTimingPhase);
      var copyIndex = 0;
      byte positionIndex = 0;
      var pasteIndex = 0;
      var positions = new List<string>();
      var isSuccessAll = true;
      var hasShiftSpace = false;
      var lastCmd = "";

      var index = 0;
      bool hasMove = false;
      bool hasCopy = false;
      bool isInputString = true;
      var isMouseRight = string.Equals(cmdBean.SourceName, "xshell", StringComparison.OrdinalIgnoreCase) && cmdBean.FilePath.Contains("mouse-right");


      string clipboardPasteText = null;
      string endSpacesCopy = null; //  ➞ 自动补空格(idea 粘贴后空格消失)
      foreach (var cmd_ in cmds) {
        index++;
        var preparedStep = preparedSteps[index - 1];
        if (preparedStep.Skip) continue;
        try {
          var stepStarted = InputTiming.Point("input-step-begin");
          while (ShiftSpace.isTabing) {
            Thread.Sleep(5);
          }

          var cmdLower = cmd_.ToLower();
          if (preparedStep.ShiftSpace) {
            hasShiftSpace = true;
            timeAutoShiftSpace = DateTime.Now;
            continue;
          }

          var cmd = cmd_.Trim();
          if (cmd.StartsWith("//")) continue;

          // copyFromRedis ➞ •clipboard
          var cmdUpper = cmd.ToUpper();
          var isMatch = Regex.IsMatch(cmdUpper, "^\\s*COPYFROMREDIS");
          if (isMatch) {
            var text = DB.Get<string>("●clipboard");
            F.ClipThread(() => { WindowApi.copy(text); });
            continue;
          }


          // Keep the initial protection unless the editor explicitly confirms it is ready.
          if (lastCmd == "") {
            if (isWait && !isMouseRight) {
              WaitForInputStart(cmdBean, preparedStep.Copy && index < cmds.Length &&
                string.Equals(cmds[index].Trim(), "ctrl v", StringComparison.OrdinalIgnoreCase));
            }
          } else if (InputKeys.IsInputString(cmd) &&
                     !lastCmd.Trim().ToLower().StartsWith("sleep")) {
            Thread.Sleep(300);
          }


          if ((cmdBean.SourceName == scriptSync || !cmdBean.IsNotChangeUI) && !PrepareInputForeground())
            throw new SilenceException("Input stopped because no external foreground window was ready after hiding FastGoTo.");
          WindowsTerminalInput.BeforeInputStep(cmd);
          lastCmd = cmd;
          InputTiming.Point("input-step-delays-end", stepStarted);
          var isSuccess = false;
          // sleep
          if (InputKeys.MSleep(cmdUpper)) continue; // 等待
          // 复制可能异常
          var isMatchCopy = preparedStep.Copy;
          if (isMatchCopy) hasCopy = true;
          if (preparedStep.InvalidCount) {
            Log.Error(cmd + getGotoUI(cmdBean), "countException",
              IconFont.teaCup + " [" + I18n.T("Execution count is invalid") + "] " +
              (cmdBean.SourceName == scriptSync ? "" : cmdBean.Name), true);
            throw new SilenceException();
          }
          var count = preparedStep.Count;
          var countLeft = preparedStep.CountLeft;
          var hasTab = preparedStep.HasTab;
          cmd = CoreClient.ApplyInputStep(cmd_, preparedStep, cmdBean.Arguments);

          // [[|]]  ➞ 分割自动替换掉
          cmd = Regex.Replace(cmd, @"\[\[\s*\|\s*\]\]", "");
          bool isWithoutPosition = false;

          var cmd__ = Regex.Replace(cmd, @"(?<=^.*?)\(__withoutPosition__", "(");
          if (cmd__ != cmd) {
            cmd = cmd__;
            isWithoutPosition = true;
          }

          inputTimingPhase = InputTiming.Point("input-positions-begin");
          var cmdOld = cmd;
          cmd = getPositions(cmd, positions, isMatchCopy && !isWithoutPosition);
          // [_[ xxx ]_]  ➞ 转义 非位置
          cmd = Regex.Replace(cmd, @"\[_\[", "[[");
          cmd = Regex.Replace(cmd, @"\]_\]", "]]");


          // 仅 [[end] ] 在尾部, 自动去除 
          if (positions != null && positions.Count > 0) {
            var list = new List<string>(positions);
            sortPositions(list);
            var last = list[list.Count - 1];
            if (F.IsAutoPosition(last) && (cmd.EndsWith(last) || cmd.EndsWith(last + ")"))) {
              var pattern = @"(?<! )(\[\[(end)+\]\])+(?=\)$)";
              if (!isMatchCopy) {
                pattern = @"(?<! )(\[\[(end)+\]\])+";
              }

              var cmd2 = Regex.Replace(cmdOld, pattern, "");
              if (cmd2 != cmd) {
                cmd = cmd2;
                positions.Clear();
                cmd = getPositions(cmd, positions, isMatchCopy && !isWithoutPosition);
              }
            }
          }

          if (positions.Count > 0) {
            var topTitle = F.simpleWindowTitle(WindowApi.GetTitle(WindowApi.GetForegroundWindow()));
            ShiftSpace.tabPositions.TryGetValue(topTitle, out var occupied);
            var rename = CoreClient.InputPositions(new InputPositionRequest {
              Operation = InputPositionOperation.Rename, Markers = positions.ToArray(),
              OccupiedMarkers = occupied?.ToArray() ?? Array.Empty<string>(),
              IsTerminal = F.isTerminal(), InitialCounter = positionIndex
            });
            var renames = new Dictionary<string, string>();
            for (var i = 0; i < positions.Count; i++) {
              var marker = positions[i];
              for (var j = 0; j < rename.SuffixCounts[i]; j++) {
                positionIndex = unchecked((byte)(positionIndex + 1));
                marker = Regex.Replace(marker, @"]]$", "_" + positionIndex + "]]");
              }
              if (marker != positions[i]) renames[positions[i]] = marker;
            }
            foreach (var pair in renames) {
              cmd = cmd.Replace(pair.Key, pair.Value);
              positions[positions.IndexOf(pair.Key)] = pair.Value;
            }
          }

          InputTiming.Point("input-positions-end", inputTimingPhase);
          // 特殊字符串输入
          if (InputKeys.IsInputString(cmd)) {
            var inputString = InputKeys.RemoveOutQuotationMarks(cmd);
            if (F.isWindowsTerminal() && WindowsTerminalInput.IsActive) WindowsTerminalInput.BeforePaste(inputString);
            if (F.isTerminal() || Regex.IsMatch(inputString, @"([^\x00-\xff`]|['""`])")) {
              WindowsTerminalInput.MarkClipboardTouched();
              BackupClip();
              App.mainWindow.ctrlV(inputString, allowPasteFormatting: true);
              RebackClip();
              continue;
            }
          } else {
            isInputString = false;
          }

          if (Regex.IsMatch(cmd, @"^\s*ctrl\s+c\s*$")) {
            MainWindow.setCopyTextManual(null);
          }

          var isClick = Regex.IsMatch(cmdLower, @"^\s*click(left|right)");

          var isMove = Regex.IsMatch(cmd, @"^\s*move([tT]o)?\(");
          if (isMove) {
            hasMove = true;
            F.autoMoveTime = DateTime.Now;
          }


          if (isClick && !hasMove) { // 不移动鼠标 直接点击
            if (!pointBackup.IsEmpty) {
              Mouse.MoveTo(new Point(pointBackup.X + 1, pointBackup.Y + 1));
            }

            // xshell 右键 缩短等待时间
            if (isMouseRight) {
              PublishRequest.of("xshell-mouse-right", null, null);
              App.mainWindow.timeNoDelayF13 = DateTime.Now;
            }
          }


          if (isMatchCopy) {
            inputTimingPhase = InputTiming.Point("input-clipboard-begin");
            if (Regex.IsMatch(executor, "\\bctrl\\s+(shift\\s+)?\\bv\\b", RegexOptions.IgnoreCase)) {
              timeWaitPaste = DateTime.Now;
            }

            copyIndex = index;
            copyTimeInput = DateTime.Now;
            var copyStart = cmd.IndexOf('(') + 1;
            var copyLength = cmd.LastIndexOf(')') - copyStart;
            clipboardPasteText = copyLength > 0 ? cmd.Substring(copyStart, copyLength).Replace('\ufffe', '\n') : " ";
            endSpacesCopy = ((Match)EnumerableExtensions.First(Regex.Matches(cmd, @" +(?=\)$)")))?.Value;
            if (endSpacesCopy != null && endSpacesCopy.Length >= 1 && endSpacesCopy.Length < 5) {
              cmd = cmd.Sub(0, cmd.Length - endSpacesCopy.Length - 1) + ')';
            } else {
              endSpacesCopy = "";
            }

            WindowsTerminalInput.MarkClipboardTouched();
            F.ClipThread(() => {
              BackupClip();
              MainWindow.LastClipTime = DateTime.MinValue;
              if (cmdBean.IcoString == IconFont.js || cmdBean.IcoString == IconFont.code)
                isSuccess = InputKeys.Input(cmd);
              else
                isSuccess = InputKeys.Input(cmdBean.IsUseForLastWindow ? App.LastWindowHwnd : WindowApi.GetForegroundWindow(), cmd);
            });
            InputTiming.Point("input-clipboard-end", inputTimingPhase);
          } else {
            inputTimingPhase = InputTiming.Point("input-key-send-begin");
            var isMatchPaste = Regex.IsMatch(cmdUpper, "^\\s*CTRL\\s+.*\\bV\\s*$");
            if (isMatchPaste) {
              pasteIndex = index;
            }

            if (count == 0) {
              isSuccess = true;
            } else {
              for (var i = 0; i < count; i++) {
                WindowsTerminalInput.BeforeInputStep(cmd);
                if (isMatchPaste && F.isWindowsTerminal() && WindowsTerminalInput.IsActive)
                  WindowsTerminalInput.BeforePaste(clipboardPasteText ?? MainWindow.getClipText());
                if (isClick ||
                    cmdBean.IcoString == IconFont.js ||
                    cmdBean.IcoString == IconFont.code) {
                  isSuccess = InputKeys.Input(cmd);
                } else {
                  isSuccess = InputKeys.Input(cmdBean.IsUseForLastWindow ? App.LastWindowHwnd : WindowApi.GetForegroundWindow(),
                    cmd);
                }

                // if (isMatchPaste) {
                //   Thread.Sleep(50);
                // }

                if (countLeft > -1) {
                  for (var j = 0; j < countLeft; j++) {
                    WindowsTerminalInput.BeforeInputStep("left");
                    InputKeys.Input("left");
                  }
                }

                if (hasTab && !F.isWindowsTerminal()) {
                  InputKeys.Input("tab");
                  Thread.Sleep(150);
                }
              }
            }


            if (count == 1 && Regex.IsMatch(cmdUpper, @"SHIFT\s+(HOME|END)\b")) {
              countShiftSelect = 2;
              WaitShiftSelect();
            } else if (count > 10 && Regex.IsMatch(cmdUpper, @"SHIFT\s+(UP|DOWN|LEFT|RIGHT)\b")) {
              countShiftSelect = count;
              WaitShiftSelect();
            }

            var timeWaitPaste_ = timeWaitPaste;
            if (isMatchPaste) {
              Runner.aThread = () => {
                Thread.Sleep(100);
                if (timeWaitPaste_ == timeWaitPaste) {
                  timeWaitPaste = DateTime.MinValue;
                }
              };

              if (!string.IsNullOrEmpty(endSpacesCopy)) {
                for (var i = 0; i < endSpacesCopy.Length; i++) {
                  Thread.Sleep(10);
                  WindowsTerminalInput.BeforeInputStep("' '");
                  InputKeys.Input("space");
                }
              }
            }


            InputTiming.Point("input-key-send-end", inputTimingPhase);
            endSpacesCopy = null;
          }

          if (isMove) {
            F.autoMoveTime = DateTime.Now;
            var beginBracket = cmd.IndexOf('(');
            var endBracket = cmd.IndexOf(')');
            var argStr = cmd.Substring(beginBracket + 1, endBracket - beginBracket - 1);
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

              if (Regex.IsMatch(args[0], @"^(\-)?\d+(\.\d+)?$") && Regex.IsMatch(args[1], @"^(\-)?\d+(\.\d+)?$")) {
                F.movePoint = new Point(int.Parse(args[0]), int.Parse(args[1]));

                if (Regex.IsMatch(cmd, @"^\s*move[tT]o")) {
                  WindowApi.RECT topWindowRect = new WindowApi.RECT();
                  WindowApi.GetWindowRect(WindowApi.GetForegroundWindow(), ref topWindowRect);
                  F.movePoint.X = F.movePoint.X >= 0
                    ? F.movePoint.X + topWindowRect.Left
                    : F.movePoint.X + topWindowRect.Right;
                  F.movePoint.Y = F.movePoint.Y >= 0
                    ? F.movePoint.Y + topWindowRect.Top
                    : F.movePoint.Y + topWindowRect.Bottom;
                }
              }
            } catch (Exception) {
            }
          }

          if (!isSuccess) {
            isSuccessAll = false;
            if (cmdBean.SourceName == scriptSync) {
              Log.Info("**" + cmd + "**" + getGotoUI(cmdBean),
                null, cmdBean.IcoString + " [" + I18n.T("Execution failed") + "] ", false);
            } else {
              Log.Error(cmd, null,
                cmdBean.IcoString + " [" + I18n.T("Execution failed") + "] " + cmdBean.Name, false);
            }

            break;
          }
        } catch (SilenceException) {
          isSuccessAll = false;
          break;
        } catch (Exception e) {
          isSuccessAll = false;
          if (cmdBean.SourceName == scriptSync) {
            Log.Info("**" + cmd_ + "**" + getGotoUI(cmdBean),
              null, cmdBean.IcoString + " [" + I18n.T("Execution failed") + "] ", false);
          } else {
            Log.Error(cmd_, null,
              cmdBean.IcoString + " [" + I18n.T("Execution failed") + "] " + cmdBean.Name, false);
          }

          Log.Error(e);
          break;
        }
      }

      if (copyIndex > 0) {
        if (pasteIndex >= copyIndex) {
          RebackClip();
        }
      }

      if (hasShiftSpace) {
        while (ShiftSpace.isTabing) {
          Thread.Sleep(5);
        }

        F.RunUI(ShiftSpace.handleShiftSpace);
        while (ShiftSpace.isShiftSpacing) {
          Thread.Sleep(5);
        }
      }


      // tab → 跳转位置
      if (isSuccessAll) {
        if (positions.Count > 0) {
          if (autoDotInput != null) {
            Action<bool> positionCompletion = autoDotInput.PositionDone;
            var previous = Interlocked.Exchange(ref autoDotPositionCompletion, positionCompletion);
            previous?.Invoke(false);
            System.Threading.Tasks.Task.Delay(60000).ContinueWith(_ => {
              if (Interlocked.CompareExchange(ref autoDotPositionCompletion, null, positionCompletion) == positionCompletion)
                positionCompletion(false);
            });
          }
          hasPosition = true;
          sortPositions(positions);

          // 加入 tab 执行堆栈
          var topTitle = F.simpleWindowTitle(WindowApi.GetTitle(WindowApi.GetForegroundWindow()));

          ShiftSpace.tabPositionsLast = Json.ToObject<Dictionary<string, Stack<string>>>(
            JsonConvert.SerializeObject(ShiftSpace.tabPositions));
          lastPositionTime = DateTime.Now;

          ShiftSpace.lastPutTabTime = DateTime.Now;


          var tabPositions = ShiftSpace.tabPositions;
          if (!tabPositions.ContainsKey(topTitle)) tabPositions[topTitle] = new Stack<string>();
          foreach (var e in positions) {
            tabPositions[topTitle].Push(e);
          }

          App.mainWindow.RegisterTab(); // 注册热键
          if (!F.isWindowsTerminal()) utils.Runner.aThread = () => {
            ShiftSpace.isAutoTab = true;
            Thread.Sleep(50);
            Keyboard.Press(Key.Tab);
            Keyboard.Release(Key.Tab);
          };
        } else {
          var positionStarted = InputTiming.Point("after-position-publish-begin");
          if (autoDotInput != null) autoDotInput.PositionDone(true);
          else PublishRequest.of("afterPosition", null);
          InputTiming.Point("after-position-publish-end", positionStarted);


          if (F.isTerminal() && !F.isWindowsTerminal()) {
            if ((cmdBean.WhatEnum == CmdWhatEnum.Input && (hasCopy || isInputString)) ||
                DateTime.Now.Subtract(lastRunIn).TotalMilliseconds < 1000) {
              Keyboard.Press(Key.Enter);
              Keyboard.Release(Key.Enter);
            }
          }
        }
      }
      return isSuccessAll;
    }

    /// <summary>Returns hidden source metadata for Ctrl-click navigation.</summary>
    private static string getGotoUI(CmdBean cmdBean) {
      if (cmdBean.SourceName == scriptSync && !string.IsNullOrWhiteSpace(cmdBean.FilePath)) {
        var path = Regex.Replace(cmdBean.FilePath, @":\d+(?::\d+)?$", "");
        path = Regex.Replace(path, @"\?(?:v|entry)=.*$", "");
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile) {
          path = uri.LocalPath;
        }
        if (File.Exists(path)) {
          return "\n__from__" + cmdBean.FilePath + "__";
        }
      }

      return "";
    }


    public static bool hasPosition = false;

    /// <summary>Applies structurally validated branch choices computed by Core.</summary>
    private static bool handleScript(CmdBean cmdBean, ref string executor) {
      var request = new TemplateSelectionRequest {
        Template = executor,
        Name = cmdBean.SourceName,
        HasArguments = cmdBean.Arguments != null && cmdBean.Arguments.Trim().Length > 0,
        Has = (cmdBean.Has ?? Array.Empty<string>()).Select(value => value != null).ToArray(),
        FirstNumber = cmdBean.d,
        SecondNumber = cmdBean.d2,
        FirstNumberText = cmdBean.d?.ToString() ?? "",
        SecondNumberText = cmdBean.d2?.ToString() ?? ""
      };
      if (!request.IsValid()) {
        var message = I18n.T("The command template is invalid");
        Log.Error(message, "templateSelection",
          IconFont.teaCup + " [" + message + "] " + cmdBean.Name, true);
        throw new SilenceException();
      }
      try {
        executor = FastBroker.CoreClient.SelectTemplate(request);
      } catch (Exception exception) when (exception is ArgumentException || exception is InvalidDataException ||
                                         exception is IOException || exception is TimeoutException) {
        var message = I18n.T("Failed to calculate the command template");
        Log.Error(message, "templateSelection",
          IconFont.teaCup + " [" + message + "] " + cmdBean.Name, true);
        throw new SilenceException();
      }
      return false;
    }

    public static void WaitShiftSelect() {
      var wait = 2;
      if (F.isIdea()) {
        wait = 1;
      } else if (F.isVscode()) {
        wait = 1;
      } else if (F.isVisualStudio()) {
        wait = 15;
      }

      wait *= countShiftSelect;
      if (wait > 0) {
        Thread.Sleep(wait);
      }
    }

    public static bool isMouseLocked;
    static DateTime timeBackupPoint = DateTime.MinValue;

    /// <summary>Backs up the mouse position unless the foreground process disables restoration.</summary>
    public static void BackupPoint() {
      if (Settings.withoutBackupPointProcess.Contains(WindowApi.GetProcessName(WindowApi.GetForegroundWindow()))) {
        return;
      }

      var point = Control.MousePosition;
      //鼠标 → 原点    防止影响快捷输入
      if (!(ZeroPoint.X == point.Y && ZeroPoint.Y == point.Y)) {
        foreach (var screenRect in App.screenRects) {
          var isMouseOn = screenRect.Left <= point.X && point.X <= screenRect.Right &&
                          screenRect.Top <= point.Y && point.Y <= screenRect.Bottom;
          if (isMouseOn) {
            ZeroPoint = new Point(screenRect.Right - 16, screenRect.Bottom - 13);
          }
        }

        Mouse.MoveTo(ZeroPoint);
        timeBackupPoint = DateTime.Now;
      }

      isMouseLocked = true;
      F.Debounce(4500, () => { isMouseLocked = false; });


      if (pointBackup.IsEmpty && Math.Pow(ZeroPoint.X - point.X, 2) + Math.Pow(ZeroPoint.Y - point.Y, 2) > 10000) {
        pointBackup = point;
      }
    }


    public static void RebackPoint() {
      F.Debounce(200, () => {
        if (isCmdRunning || isRunningHotkey || isRunningInput || isRunningScriptWithoutHotkey) {
          RebackPoint();
          return;
        }
        isMouseLocked = false;
        if (pointBackup.X == 0 && pointBackup.Y == 0) return;
        var point = Control.MousePosition;
        if (Math.Pow(pointBackup.X - point.X, 2) + Math.Pow(pointBackup.Y - point.Y, 2) > 10000) {
          Mouse.MoveTo(new Point(pointBackup.X + 1, pointBackup.Y + 1));
        }
        pointBackup = new Point();
      });
    }

    /// <summary>Applies the closed ordering of this invocation's existing markers.</summary>
    private static void sortPositions(List<string> positions) {
      if (positions.Count <= 1) return;
      var source = positions.ToArray();
      var result = CoreClient.InputPositions(new InputPositionRequest {
        Operation = InputPositionOperation.Sort, Markers = source
      });
      positions.Clear();
      positions.AddRange(result.Order.Select(index => source[index]));
    }

    public static String positionTop = "[[❄]]";

    /// <summary>Locates caller-owned marker spans and applies only Core-selected numeric suffixes.</summary>
    public static string getPositions(string str, List<string> positions, bool isMatchCopy = true) {
      if (str.Contains(positionTop)) {
        positions.Add(positionTop);
        return str;
      }
      if (!(isMatchCopy || Regex.IsMatch(str, "^\\s*'[\\s\\S]*'\\s*$") ||
            Regex.IsMatch(str, "^\\s*\"[\\s\\S]*\"\\s*$"))) return str;
      var matches = Regex.Matches(str, positionRegStr).Cast<Match>().ToArray();
      if (matches.Length == 0) return str;
      var excluded = matches.Select(match => App.mainWindow.positionsInArgStr.Contains(match.Value)).ToArray();
      var result = CoreClient.InputPositions(new InputPositionRequest {
        Operation = InputPositionOperation.Extract, Markers = matches.Select(match => match.Value).ToArray(),
        ExistingPositions = positions.ToArray(), Excluded = excluded, IsEditFastJs = F.isEditFastJs(),
        ExcludeAddedPositions = ReferenceEquals(positions, App.mainWindow.positionsInArgStr)
      });
      var replacements = new string[matches.Length];
      for (var i = 0; i < matches.Length; i++) {
        var marker = matches[i].Value;
        var suffix = result.Suffixes[i];
        replacements[i] = suffix < 0 ? marker : marker.Substring(0, marker.Length - 2) + "_" +
          (suffix == 0 ? "" : suffix.ToString()) + "]]";
        if (result.Included[i]) positions.Add(replacements[i]);
      }
      for (var i = matches.Length - 1; i >= 0; i--) {
        if (result.Suffixes[i] >= 0)
          str = str.Substring(0, matches[i].Index) + replacements[i] + str.Substring(matches[i].Index + matches[i].Length);
      }
      return str;
    }

    #endregion

    #region run...

    private static void RunToWindow(CmdBean cmd) {
      utils.Runner.ThreadUI(App.mainWindow, () => {
        if (ToWindow.TryGetTarget(cmd, out var target)) WindowApi.SetForeground(target);
        else Log.Error("Window selection is stale; refresh the command list.");
      });
    }

    private static void RunClipboard(CmdBean cmd) {
      utils.Runner.aThread = () => {
        var jsCmd = new ClipboardRunBean() { id = cmd.Executor, args = cmd.Arguments };
        GrpcMessageBus.Publish(Channels.ToCliipboardRun, Json.ToJson(jsCmd));
      };
    }

    private static void RunFocus(CmdBean cmd) {
      utils.Runner.aThread = () => {
        var jsCmd = new FocusCmdRunBean() { id = cmd.Executor, args = cmd.Arguments };

        GrpcMessageBus.Publish(Channels.ToFocusCmdRun, Json.ToJson(jsCmd));
      };
    }


    const string runJsHotkey = "runJsHotkey";
    public static bool isRunningHotkey = false;
    public static bool isRunningInput = false;

    /// <summary>Keeps the bounded hotkey guard while distinguishing async work from an unresponsive runtime.</summary>
    private static void RunHotkeyToJs(CmdBean cmd, Runner.Handler callback) {
      isRunningHotkey = true;
      utils.Runner.aThread = () => {
        int responseState = 0;
        PublishRequest.of(runJsHotkey, cmd.FilePath + ',' + cmd.Executor,
          r => {
            if (r.TryGetValue("running", out var running) && running is bool active && active)
              Interlocked.CompareExchange(ref responseState, 1, 0);
            else
              Interlocked.Exchange(ref responseState, 2);
          });
        DateTime t_ = DateTime.Now;
        while (Volatile.Read(ref responseState) != 2) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 6_000) {
            if (Volatile.Read(ref responseState) == 0) {
              Runner.aThread = () => {
                Thread.Sleep(200);
                Log.Error(I18n.T("Timed out waiting for a response;") + " publishRequest: " + runJsHotkey);
              };
            }
            break;
          }

          Thread.Sleep(10);
        }

        isRunningHotkey = false;
        F.reBackCtrl();
        callback?.Invoke();
      };
    }

    private static void ShowMsgBox(CmdBean cmd) {
      utils.Runner.ThreadUI(App.mainWindow, () => {
        F.Show(cmd.Name, cmd.Executor, !cmd.isNotAutoClose, cmd.Tag);
        // 提示音
        if (cmd.hasSound) Sound.msgSound?.Play();
      });
    }

    private static ResultBean RunTool(CmdBean cmdBean, ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch = null) {
      utils.Runner.ThreadUI(App.mainWindow, () => {
        var sourceName = cmdBean.SourceName;
        if (sourceName == null || !Tool.MCmdTypes.TryGetValue(sourceName, out var toolType)) {
          try {
            bool retiredPathTool = sourceName == "路径 选中 ➞ path 环境变量 ↓↓↓" ||
              sourceName == "路径 当前目录 ➞ path 环境变量 ↓↓↓";
            Log.Error(I18n.TLong(retiredPathTool
              ? new System.Collections.Generic.Dictionary<string, string> {
                ["ko"] = "이 PATH 설정 도구는 더 이상 제공되지 않습니다. 기존 PATH 값은 변경되지 않았습니다.", ["en"] = "This PATH-writing tool has been retired. Existing PATH values have not been changed.",
                ["zh-CN"] = "此 PATH 写入工具已退役，现有 PATH 未作更改。",
                ["zh-TW"] = "此 PATH 寫入工具已退役，現有 PATH 未作變更。",
                ["es"] = "Esta herramienta para modificar PATH se ha retirado. Los valores existentes de PATH no se han modificado.",
                ["ja"] = "この PATH 書き込みツールは廃止されました。既存の PATH は変更されていません。",
                ["de"] = "Dieses Werkzeug zum Ändern von PATH wurde eingestellt. Die vorhandenen PATH-Werte wurden nicht geändert.",
                ["fr"] = "Cet outil de modification du PATH a été retiré. Les valeurs existantes du PATH n’ont pas été modifiées."
              }
              : new System.Collections.Generic.Dictionary<string, string> {
                ["ko"] = "이 도구는 더 이상 사용할 수 없습니다.", ["en"] = "This tool is no longer available.",
                ["zh-CN"] = "此工具已不可用。",
                ["zh-TW"] = "此工具已無法使用。",
                ["es"] = "Esta herramienta ya no está disponible.",
                ["ja"] = "このツールは利用できなくなりました。",
                ["de"] = "Dieses Werkzeug ist nicht mehr verfügbar.",
                ["fr"] = "Cet outil n’est plus disponible."
              }) + (string.IsNullOrEmpty(sourceName) ? string.Empty : " : " + sourceName));
          } finally {
            AfterRun(cmdBean);
          }
          return;
        }
        if (toolType == typeof(fast.tools.ApiDeviceAuthorizationWindow) &&
            !string.IsNullOrWhiteSpace(cmdBean.Arguments) && nativeApiLaunch == null) {
          Log.Error(fast.tools.ApiDeviceAuthorizationWindow.FailureMessage("parameters"));
          AfterRun(cmdBean); return;
        }
        try { nativeApiLaunch?.Claim(cmdBean, toolType); }
        catch { AfterRun(cmdBean); throw; }
        var instance = Tool.CreateInstance(toolType, out var activatedExistingWindow, nativeApiLaunch);
        if (activatedExistingWindow) {
          AfterRun(cmdBean);
          return;
        }
        var tool = instance as Window;
        if (tool == null) {
          var t = instance as ITool;
          if (t != null) {
            Runner.aThread = () => {
              t.Main();
              AfterRun(cmdBean);
            };
          } else {
            AfterRun(cmdBean);
          }

          return;
        }

        // 多行参数格式  只有两个参数   第一个空格或者回车分隔
        var iArgs = tool as IArgs;
        if (iArgs != null && !string.IsNullOrEmpty(cmdBean.Arguments)) {
          var firstSpaceIndex = cmdBean.Arguments.IndexOf(' ');
          var firstReturnIndex = cmdBean.Arguments.IndexOf('\r');
          var arg2Index = 0;
          if (firstSpaceIndex > -1)
            if (firstReturnIndex > -1 && firstSpaceIndex > firstReturnIndex)
              arg2Index = firstReturnIndex;
            else
              arg2Index = firstSpaceIndex;
          else
            arg2Index = firstReturnIndex > -1 ? firstReturnIndex : 0;
          if (arg2Index > 0) {
            string[] args = {
              cmdBean.Arguments.Substring(0, arg2Index), cmdBean.Arguments.Substring(arg2Index + 1)
            };

            iArgs.SetArgs(args);
          } else {
            string[] args = {
              cmdBean.Arguments
            };

            iArgs.SetArgs(args);
          }
        }

        tool.Title = cmdBean.NameSimple;
        App.SetIco(tool);
        tool.Show();

        AfterRun(cmdBean);
      });
      return null;
    }

    private static ResultBean RunPathCmd(CmdBean cmdBean) {
      utils.Runner.aThread = () => {
        var lastTopHwnd = IntPtr.Zero;
        if (File.Exists(cmdBean.FilePath)) // 文件
        {
          var lastDotIndex = cmdBean.FilePath.LastIndexOf(".");
          var extension = cmdBean.FilePath.Substring(lastDotIndex);

          // 指定打开程序
          switch (extension) {
            case ".txt":
            case ".css":
            case ".jsFile":
            case ".xml":
            case ".cs":
            case ".java":
            case ".ini":
              CodeEdit.Edit(cmdBean.FilePath);
              return;
          }
        } else {
          // 记录文件夹窗口句柄
          if (App.LastWindowsProcessName == "explorer" && cmdBean.IsUseForLastWindow) lastTopHwnd = App.LastWindowHwnd;
        }

        Cmd.RunCmd("start \"\" \"" + cmdBean.FilePath + "\"");


        if (lastTopHwnd != IntPtr.Zero)
          WindowApi.PostMessage(lastTopHwnd, WindowApi.WM_SYSCOMMAND, WindowApi.SC_CLOSE, 0); //关闭
      };

      return null;
    }


    private static ResultBean RunStatusBarTool(CmdBean cmdBean) {
      utils.Runner.ThreadUI(App.mainWindow, () => {
        App.mainWindow.Visibility = Visibility.Hidden;

        var method = StatusBarTool.methodInfos[cmdBean.SourceName];

        method.Invoke(null, null);
      });
      return null;
    }


    private static ResultBean RunPython(CmdBean cmdBean) {
      handleDs(cmdBean);

      // Capture before queuing. Caller identity is never Python target authorization.
      var caller = ScriptExecutionIdentity.Current;
      var callerIdentity = caller == null ? null : new {
        scriptId = caller.ScriptId,
        sourceId = caller.SourceId,
        entryFile = caller.EntryFile,
        language = caller.Language,
        kind = caller.Kind,
      };

      utils.Runner.aThread = () => {
        var pyCmd = new PyCmdBean {
          file = cmdBean.FilePath,
          callerIdentity = callerIdentity,
          arguments = cmdBean.Arguments,
          clipboard = MainWindow.LastClipbaordContent,
          d = cmdBean.d,
          d2 = cmdBean.d2,
          ds = cmdBean.ds,
          has0 = cmdBean.Has[0],
          has1 = cmdBean.Has[1],
          has2 = cmdBean.Has[2],
          has3 = cmdBean.Has[3],
          has4 = cmdBean.Has[4],
          has5 = cmdBean.Has[5],
          has6 = cmdBean.Has[6],
          has7 = cmdBean.Has[7],
          has8 = cmdBean.Has[8],
          has9 = cmdBean.Has[9],
          has10 = cmdBean.Has[10],
          has11 = cmdBean.Has[11],
          has12 = cmdBean.Has[12],
          has13 = cmdBean.Has[13],
          has14 = cmdBean.Has[14],
          has15 = cmdBean.Has[15],
          has16 = cmdBean.Has[16],
          has17 = cmdBean.Has[17],
          has18 = cmdBean.Has[18],
          has19 = cmdBean.Has[19],
          has20 = cmdBean.Has[20],
          has21 = cmdBean.Has[21],
          has22 = cmdBean.Has[22],
          has23 = cmdBean.Has[23],
          has24 = cmdBean.Has[24],
          has25 = cmdBean.Has[25],
          has26 = cmdBean.Has[26],
          has27 = cmdBean.Has[27],
          has28 = cmdBean.Has[28],
          has29 = cmdBean.Has[29],
          hasIndex = cmdBean.hasIndex,
        };

        GrpcMessageBus.Publish(Channels.ToRunPyCmd, Json.ToJson(pyCmd));
        cmdBean.Arguments = "";
        cmdBean.d = null;
        cmdBean.d2 = null;
        for (var i = 0; i < cmdBean.Has.Length; i++) {
          cmdBean.Has[i] = null;
        }
      };
      return null;
    }

    /// <summary>Applies source-bound numeric mappings and removals selected by Core.</summary>
    private static void handleDs(CmdBean cmd) {
      var preparation = CoreClient.PrepareExecution(new ExecutionPreparationRequest {
        Operation = ExecutionPreparationOperation.IndexedNumbers,
        Indexes = cmd.indexMatchBySearch == null ? new Dictionary<string, int>() :
          new Dictionary<string, int>(cmd.indexMatchBySearch),
        Numbers = cmd.numbersBySearch == null ? new Dictionary<string, string>() :
          new Dictionary<string, string>(cmd.numbersBySearch)
      });
      if (cmd.ds == null) cmd.ds = new Dictionary<int, string>();
      else cmd.ds.Clear();
      foreach (var pair in preparation.Numbers) cmd.ds[pair.Key] = pair.Value;
      // Keys are validated against this invocation's original map. Core never returns replacement script text.
      foreach (var key in preparation.RemovedKeys) {
        cmd.Search = Regex.Replace(cmd.Search, $"(^| ){Regex.Escape(key)}(?=( |$))", "");
      }
    }


    private static ResultBean RunJs(CmdBean cmdBean, bool isJsCmd, Runner.Handler callback) {
      if (cmdBean.IsContentItem && cmdBean.ContentBinding == null) { FinishAutoDotRoot(false); Log.Error("Content source is unavailable. Search for the item again."); callback?.Invoke(); return null; }
      if (cmdBean.ContentBinding != null) { FinishAutoDotRoot(false); NodeContentSources.Dispatch(cmdBean.ContentBinding, "open", callback); return null; }
      var autoDotToken = autoDotContext.Value;
      utils.Runner.aThread = () => {
        var inputTimingPhase = InputTiming.Point("node-dispatch-prepare-begin");
        var child = cmdBean.ExecutionChild;
        var jsCmd = getJsCmdBean(cmdBean, child, isJsCmd);
        inputTimingPhase = InputTiming.Point("node-dispatch-publish-begin", inputTimingPhase);
        jsCmd.autoDotToken = autoDotToken.ToString();
        if (autoDotRuns.TryGetValue(autoDotToken, out var run))
          jsCmd.autoDotResponseId = PublishRequest.RegisterCompletion(autoDotToken, reply => run.RootDone(reply.TryGetValue("success", out var success) && success is bool ok && ok));
        if (GrpcMessageBus.Publish(Channels.ToRunJsCmd, Json.ToJson(jsCmd)) <= 0 && run != null) run.RootDone(false);
        InputTiming.Point("node-dispatch-publish-end", inputTimingPhase);
        cmdBean.Arguments = null;
        cmdBean.d = null;
        cmdBean.d2 = null;
        for (var i = 0; i < cmdBean.Has.Length; i++) {
          cmdBean.Has[i] = null;
        }

        callback?.Invoke();
      };
      return null;
    }

    private static ResultBean RunCopy(CmdBean cmdBean) {
      var child = cmdBean.ExecutionChild;
      var jsCmd = getJsCmdBean(cmdBean, child);
      Dictionary<string, object> result = null;
      var name = "runCopy";
      PublishRequest.of(name, Json.ToJson(jsCmd), r => { result = r; });

      DateTime t_ = DateTime.Now;
      while (result == null) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) {
          Log.Error(I18n.T("Timed out waiting for a response;") + " publishRequest: " + name);
          break;
        }

        Thread.Sleep(5);
      }


      // 可能有 input
      if (result != null && !result.ContainsKey("ok")) {
        Thread.Sleep(50);
      }

      return new ResultBean {
        result = result,
      };
    }

    public static JsCmdBean getJsCmdBean(CmdBean cmdBean, string child, bool isJsCmd = false) {
      if (cmdBean.IsContentItem) throw new InvalidOperationException("Content items require their registered source action.");
      handleDs(cmdBean);

      var jsCmd = new JsCmdBean {
        inputTimingId = WindowsTerminalInput.CurrentRequestId ?? InputTiming.Capture()?.Id,
        systemInitRunId = cmdBean.SystemInitRunId,
        isFromClick = cmdBean.IsRunFromClick,
        isJsCmd = isJsCmd,
        isAuto = App.mainWindow.lastCmd != cmdBean && cmdBean.IsAuto,
        argStrEnd = ShiftSpace.argStrEnd,
        file = cmdBean.FilePath,
        arguments = cmdBean.Arguments,
        cmdStr = App.mainWindow.cmdStrAll,
        canArgOld = cmdBean.canArgOld,
        child = child,
        search = cmdBean.Search,
        clipboard = MainWindow.LastClipbaordContent,
        d = cmdBean.d,
        d2 = cmdBean.d2,
        ds = cmdBean.ds,
        has0 = cmdBean.Has[0],
        has1 = cmdBean.Has[1],
        has2 = cmdBean.Has[2],
        has3 = cmdBean.Has[3],
        has4 = cmdBean.Has[4],
        has5 = cmdBean.Has[5],
        has6 = cmdBean.Has[6],
        has7 = cmdBean.Has[7],
        has8 = cmdBean.Has[8],
        has9 = cmdBean.Has[9],
        has10 = cmdBean.Has[10],
        has11 = cmdBean.Has[11],
        has12 = cmdBean.Has[12],
        has13 = cmdBean.Has[13],
        has14 = cmdBean.Has[14],
        has15 = cmdBean.Has[15],
        has16 = cmdBean.Has[16],
        has17 = cmdBean.Has[17],
        has18 = cmdBean.Has[18],
        has19 = cmdBean.Has[19],
        has20 = cmdBean.Has[20],
        has21 = cmdBean.Has[21],
        has22 = cmdBean.Has[22],
        has23 = cmdBean.Has[23],
        has24 = cmdBean.Has[24],
        has25 = cmdBean.Has[25],
        has26 = cmdBean.Has[26],
        has27 = cmdBean.Has[27],
        has28 = cmdBean.Has[28],
        has29 = cmdBean.Has[29],
        hasIndex = cmdBean.hasIndex,
        tid = DateTime.Now,
      };

      return jsCmd;
    }


    /// <summary>
    /// 在后台执行批处理并立即恢复命令状态。
    /// </summary>
    private static ResultBean RunBat(CmdBean cmdBean) {
      utils.Runner.aThread = () => {
        if (File.Exists(cmdBean.Executor)) {
          ResultBean resultBean = null;

          // 命令文件名加引号 文件含有空格也可以执行
          var cmdStr = "\"" + cmdBean.Executor + "\"" + " " + cmdBean.Arguments ?? "";

          var watch = Stopwatch.StartNew();

          if (cmdBean.IsUseForLastWindow) //批处理中有用到来自程序传入的变量
            resultBean = Cmd.RunCmd(cmdStr, (o, e) => {
              // 环境变量
              var process = (Process)o;

              foreach (var propertyInfo in typeof(BatVar).GetProperties()) {
                var varName = propertyInfo.Name;
                var value = propertyInfo.GetValue(null, null);
                if (value != null)
                  process.StandardInput.WriteLine("set \"" + varName + "=" + value.ToString() + "\"");
              }
            }, null, Settings.BatchCommandRoot);
          else
            resultBean = Cmd.RunCmd(cmdStr, workingDirectory: Settings.BatchCommandRoot);

          // 处理结果
          if (watch.ElapsedMilliseconds > 2000)
            resultBean.IsLaterDisplay = true;
          else
            resultBean.IsLaterDisplay = false;

          var arg = string.IsNullOrWhiteSpace(cmdBean.Arguments)
            ? ""
            : "." + cmdBean.Arguments;

          if (resultBean.Error != null && Regex.IsMatch(resultBean.Error, "[^\\s\n\r]+"))
            resultBean.Title = $"{cmdBean.IcoString}  {cmdBean.Name}.{arg}";

          if (resultBean.Info != null && Regex.IsMatch(resultBean.Info, "[^\\s\n\r]+"))
            resultBean.Title = $"{cmdBean.IcoString}  {cmdBean.Name}.{arg}";

          // 响应结果
          App.mainWindow.ResultHandler(resultBean);

          cmdBean.Arguments = ""; //执行完 清理参数
        } else {
          MessageBox.Show(I18n.T("Not found: ") + cmdBean.Executor);
        }
      };

      AfterRun(cmdBean);
      return null;
    }

    #endregion

    #region before after

    /// <summary>Adopts Windows' foreground after dismissal without activating a cached previous window.</summary>
    private static bool PrepareInputForeground(bool restoreScriptTarget = false) {
      var hwnd = WindowApi.GetForegroundWindow();
      if (hwnd == App.mainWindow.Hwnd) {
        var restored = true;
        F.RunUI(() => {
          if (WindowApi.GetForegroundWindow() != App.mainWindow.Hwnd) return;
          var target = App.LastWindowHwnd;
          App.mainWindow.Hide(restorePreviousWindow: false);
          if (restoreScriptTarget) {
            restored = target != IntPtr.Zero && target != App.mainWindow.Hwnd &&
              WindowApi.SetForeground(target) && WindowApi.GetForegroundWindow() == target;
          }
        });
        if (!restored) return false;
      }

      var wait = Stopwatch.StartNew();
      var candidate = hwnd == App.LastWindowHwnd ? hwnd : IntPtr.Zero;
      var reason = "missing-foreground";
      while (wait.ElapsedMilliseconds < 500) {
        hwnd = WindowApi.GetForegroundWindow();
        reason = hwnd == IntPtr.Zero ? "missing-foreground" : hwnd == App.mainWindow.Hwnd ? "search-still-foreground" : "foreground-settling";
        if (hwnd != IntPtr.Zero && hwnd != App.mainWindow.Hwnd && hwnd == candidate) {
          try {
            var processName = WindowApi.GetProcessName(hwnd);
            var title = WindowApi.GetTitle(hwnd);
            if (WindowApi.GetForegroundWindow() != hwnd) {
              return false;
            }
            if (!string.IsNullOrEmpty(processName)) {
              App.LastWindowHwnd = hwnd;
              App.LastWindowsProcessName = processName;
              App.LastWindowsTitle = title;
              return WindowApi.GetForegroundWindow() == hwnd;
            }
            reason = "process-unavailable";
          } catch (Exception e) when (e is System.ComponentModel.Win32Exception || e is InvalidOperationException || e is ArgumentException) {
            reason = e.GetType().Name;
          }
        }
        candidate = hwnd;
        Thread.Sleep(20);
      }
      return false;
    }

    public static bool isPressShift;
    public static bool isPressCtrl;
    public static bool isPressAlt;
    private static readonly Dictionary<IntPtr, WindowHelper.InputLanguageState> inputLanguagesLast =
      new Dictionary<IntPtr, WindowHelper.InputLanguageState>();


    private static bool BeforeRun(CmdBean cmd, (IntPtr Window, uint Thread, uint Process)? searchSource) {
      var preparationTiming = InputTiming.Point("before-run-core-begin");
      var preparation = CoreClient.PrepareExecution(new ExecutionPreparationRequest {
        Operation = ExecutionPreparationOperation.BeforeRun,
        DifferentLastCommand = App.mainWindow.lastCmd != cmd, IsAuto = cmd.IsAuto,
        FromClick = cmd.IsRunFromClick, IsJsHotkey = cmd.WhatEnum == CmdWhatEnum.HotkeyToJs,
        IsLanguageHotkey = cmd.WhatEnum == CmdWhatEnum.HotkeyToJs &&
          (cmd.FilePath.EndsWith("f20.js") || cmd.FilePath.EndsWith("f19.js")),
        KeepUi = cmd.IsNotChangeUI, UseLastWindow = cmd.IsUseForLastWindow,
        IsInputOrShortcut = cmd.WhatEnum == CmdWhatEnum.Input || cmd.WhatEnum == CmdWhatEnum.Shortcut
      });
      InputTiming.Point("before-run-core-end", preparationTiming);
      if (preparation.ResetLanguageTracking) {
        lock (inputLanguagesLast) {
          inputLanguagesLast.Clear();
        }
        App.windowChineseInput[App.topHwnd] = false;
      }



      if (preparation.SkipPreparation) {
        return true;
      }

      if (preparation.HideWindow) { // Only the open host applies changes to its own UI.
        var pasteFromSearch = cmd.WhatEnum == CmdWhatEnum.Clip && searchSource.HasValue;
        var failure = DismissSearchForCommand(pasteFromSearch || (cmd.WhatEnum == CmdWhatEnum.Js && !cmd.IsAuto), searchSource);
        if (failure != null) {
          if (pasteFromSearch) {
            Log.log.Warn("CLIP-SEARCH-FOCUS code=" + failure);
            return false;
          }
          Log.log.Warn("JS-SEARCH-FOCUS code=" + failure);
        }
      }

      preparationTiming = InputTiming.Point("before-run-conditions-begin");
      handleHas(cmd);
      InputTiming.Point("before-run-conditions-end", preparationTiming);

      // 先松开一些键
      // ctrl shift alt 记住状态
      isPressCtrl = false;
      isPressShift = false;
      isPressAlt = false;
      if ((Control.ModifierKeys & Keys.Control) == Keys.Control) {
        Keyboard.Release(Key.LeftCtrl);
        isPressCtrl = true;
      }

      if ((Control.ModifierKeys & Keys.Shift) == Keys.Shift) {
        Keyboard.Release(Key.LeftShift);
        isPressShift = true;
      }

      if ((Control.ModifierKeys & Keys.Alt) == Keys.Alt) {
        Keyboard.Release(Key.LeftAlt);
        isPressAlt = true;
      }

      if (preparation.InspectSingleKey) {
        if (hasOneKeyInput(cmd.Executor)) {
          switchToEnInput();
        }
      }
      return true;
    }

    /// <summary>Hands focus back to the captured source before the search window loses its foreground rights.</summary>
    private static string DismissSearchForCommand(bool restoreSearchSource,
        (IntPtr Window, uint Thread, uint Process)? selectionSource) {
      var verifySource = false;
      (IntPtr Window, uint Thread, uint Process) source = default;
      string failure = null;
      var window = App.mainWindow;
      F.RunUI(() => {
        var foreground = WindowApi.GetForegroundWindow();
        verifySource = restoreSearchSource && (selectionSource.HasValue || foreground == window.Hwnd);
        if (verifySource) {
          source = selectionSource ?? window.SearchSource;
          if (window.IsVisible && source != window.SearchSource) {
            failure = "search-presentation-changed";
            return;
          }
          if (source.Window == IntPtr.Zero) failure = "source-missing";
          else if (!WindowApi.IsLiveSearchSource(source, includeCapturedMessageWindow: true)) failure = "source-unavailable";
          else if (foreground == window.Hwnd) WindowApi.RequestForegroundHandoff(source.Window, source.Process);
          else if (foreground != IntPtr.Zero && foreground != source.Window) {
            failure = "foreground-changed";
            return;
          }
        }
        window.Hide(restorePreviousWindow: false);
      });
      if (!verifySource || failure != null) return failure;
      if (!WindowApi.WaitForeground(source.Window)) return "handoff-timeout";
      return WindowApi.IsLiveSearchSource(source, includeCapturedMessageWindow: true) &&
        WindowApi.GetForegroundWindow() == source.Window
        ? null : "source-changed";
    }

    public static bool hasOneKeyInput(string script) {
      return Regex.IsMatch(script, @"(\uffff|^)\s*[A-Za-z]\s*(\uffff|$)");
    }

    /// <summary>Prepares external shortcut keys for English input while preserving their target's original state.</summary>
    public static void switchToEnInput() {
      lock (inputLanguagesLast) {
        var prepared = WindowHelper.TryPrepareEnglishInput(WindowApi.GetForegroundWindow(), out var original);
        if (original != null && !inputLanguagesLast.ContainsKey(original.Window)) {
          inputLanguagesLast.Add(original.Window, original);
        }
        if (!prepared) {
          throw new InvalidOperationException(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "대상 입력기를 영어 모드로 전환할 수 없어 단축 입력을 중단했습니다.", ["en"] = "The target input method could not switch to English. Shortcut input was stopped.",
            ["zh-CN"] = "目标输入法无法切换到英文模式, 已停止快捷输入.",
            ["zh-TW"] = "目標輸入法無法切換到英文模式, 已停止快捷輸入.",
            ["es"] = "No se pudo cambiar el método de entrada a inglés. Se detuvo la entrada del atajo.",
            ["ja"] = "入力方式を英語モードに切り替えられないため、ショートカット入力を停止しました。",
            ["de"] = "Die Eingabemethode konnte nicht auf Englisch umgestellt werden. Die Tastenkürzeleingabe wurde gestoppt.",
            ["fr"] = "Impossible de passer la méthode de saisie en anglais. La saisie du raccourci a été arrêtée."
          }));
        }
      }
    }

    public static void handleHas(CmdBean cmd) {
      lock (cmd) {
        handleHas_(cmd);
      }
    }

    public static void handleHas_(CmdBean cmd) {
      var response = CoreClient.MatchCommandKeys(new CommandModelRequest {
        // MatchHas does not consume Name; transient execution commands may have no display name.
        Operation = CommandModelOperation.MatchHas, Name = "",
        SearchLocale = Settings.Locale, SearchRuleVersion = SearchLocaleRules.CurrentVersion,
        Kind = (int)cmd.WhatEnum, Search = cmd.Search,
        CurrentInput = string.IsNullOrWhiteSpace(cmd.Search) ? "" :
          cmd.WhatEnum == CmdWhatEnum.In ? cmd.Search : (App.mainWindow.cmdString ?? ""),
        NameLower = cmd.NameLower ?? "", ExistingKeys = cmd.ExecutionKeys,
        ExistingHas = (string[])cmd.Has.Clone(), KeysNoIndex = cmd.keysNoIndex?.ToArray(),
        WordsWithNum = F.WordsWithNum.ToArray(), Synonyms = F.synonym
      });
      cmd.wordsMatch = response.WordsMatch;
      Array.Copy(response.Has, cmd.Has, cmd.Has.Length);
      Array.Copy(response.HasIndex, cmd.hasIndex, cmd.hasIndex.Length);
      cmd.indexMatchBySearch = response.IndexMatchBySearch;
      cmd.keysNoIndex = response.KeysNoIndex == null ? null : new HashSet<string>(response.KeysNoIndex);
    }

    public static string excludeFunName(CmdBean cmd, string search) {
      // 排除 funName
      // set - list1 set2
      // set set
      // │   │
      // │   └── set2
      // └────── 匹配 funName set 
      var ms = Regex.Matches(search, @"\S+\b");
      if (ms.Count > 0) {
        string matchStr = ms[0].Value;
        if (cmd.ChildName1.StartsWith(matchStr)) {
          search = Regex.Replace(search, @"^\S+\b", "");
        }
      }

      return search;
    }

    /// <summary>Restores temporary shortcut input state to its original window after execution completes.</summary>
    public static void RebackInputLanguageToChinese() {
      lock (inputLanguagesLast) {
        if (inputLanguagesLast.Count == 0) return;
      }
      F.Debounce(500, () => {
        lock (inputLanguagesLast) {
          if (isCmdRunning || isRunningInput || F.isInputting || Volatile.Read(ref pendingScriptInputs) > 0) {
            RebackInputLanguageToChinese();
            return;
          }

          foreach (var original in inputLanguagesLast.Values) {
            if (!WindowHelper.RestoreInputLanguage(original)) {
              Log.Error(I18n.TLong(new Dictionary<string, string> {
                ["ko"] = "대상 창의 원래 입력기 상태를 복원할 수 없습니다.", ["en"] = "Could not restore the target window's original input method state.",
                ["zh-CN"] = "无法恢复原窗口的输入法状态.",
                ["zh-TW"] = "無法恢復原視窗的輸入法狀態.",
                ["es"] = "No se pudo restaurar el estado original del método de entrada de la ventana.",
                ["ja"] = "元のウィンドウの入力方式の状態を復元できませんでした。",
                ["de"] = "Der ursprüngliche Eingabemethodenstatus des Fensters konnte nicht wiederhergestellt werden.",
                ["fr"] = "Impossible de restaurer l’état initial de la méthode de saisie de la fenêtre."
              }));
            }
          }
          inputLanguagesLast.Clear();
        }
      });
    }

    private static void AfterRun(CmdBean cmd) {
      try {
        _AfterRun(cmd);
      } finally {
        isCmdRunning = false;
      }
    }

    private static void _AfterRun(CmdBean cmd) {
      if ((App.mainWindow.lastCmd != cmd && cmd.IsAuto) || cmd.IsRunFromClick) {
        return;
      }

      cmd.IsRunFromHide = false;
      if (cmd.IsUseForLastWindow || cmd.WhatEnum == CmdWhatEnum.Input || cmd.WhatEnum == CmdWhatEnum.Shortcut) {
        // 输入法 → 默认
        lock (inputLanguagesLast) {
          if (inputLanguagesLast.Count == 0) OnTopChanged.backInputLanguage();
        }
        // 以下有瑕疵
        // 鼠标未归位移动 距设定点200半径内 → 原点 → 移动相对设定点移动路径
        //var x = mousePoint.X - ZeroPoint.X;
        //var y = mousePoint.Y - ZeroPoint.Y;
        //var r = Math.Sqrt(x * x + y * y);
        //if (r < 200) {
        //  var pointNew = new Point(App.topMousePoint.X + x, App.topMousePoint.Y + y);
        //  Mouse.MoveTo(pointNew);
        //}p's
      }


      RebackInputLanguageToChinese();

      bool keepCtrl = cmd.IsContinuousInput && isPressCtrl;
      bool keepShift = cmd.IsContinuousInput && isPressShift;
      bool keepAlt = cmd.IsContinuousInput && isPressAlt;

      bool leftCtrlDown = F.IsDown((int)Keys.LControlKey);
      bool rightCtrlDown = F.IsDown((int)Keys.RControlKey);
      bool leftShiftDown = F.IsDown((int)Keys.LShiftKey);
      bool rightShiftDown = F.IsDown((int)Keys.RShiftKey);
      bool leftAltDown = F.IsDown((int)Keys.LMenu);
      bool rightAltDown = F.IsDown((int)Keys.RMenu);

      // Ctrl
      if (!keepCtrl) {
        if (leftCtrlDown) Keyboard.Release(Key.LeftCtrl);
        if (rightCtrlDown) Keyboard.Release(Key.RightCtrl);
      } else if (!leftCtrlDown && !rightCtrlDown) {
        Keyboard.Press(Key.LeftCtrl);
      }

      // Shift
      if (!keepShift) {
        if (leftShiftDown) Keyboard.Release(Key.LeftShift);
        if (rightShiftDown) Keyboard.Release(Key.RightShift);
      } else if (!leftShiftDown && !rightShiftDown) {
        Keyboard.Press(Key.LeftShift);
      }

      // Alt
      if (!keepAlt) {
        if (leftAltDown) Keyboard.Release(Key.LeftAlt);
        if (rightAltDown) Keyboard.Release(Key.RightAlt);
      } else if (!leftAltDown && !rightAltDown) {
        Keyboard.Press(Key.LeftAlt);
      }

      TaskThread.isPressCtrl = keepCtrl;
      TaskThread.isPressShift = keepShift;
      TaskThread.isPressAlt = keepAlt;
    }

    #endregion
  }

  /// <summary>
  /// 命令分类
  /// 位置决定排序
  /// </summary>
  public enum CmdWhatEnum {
    /// <summary>
    /// 默认 防止没有设置命令类型 执行错误
    /// </summary>
    Default,

    /// <summary>
    /// 剪切板命令
    /// </summary>
    Clipboard,

    /// <summary>
    /// 焦点命令
    /// </summary>
    Focus,

    /// <summary>
    /// 快捷键
    /// </summary>
    Shortcut,

    /// <summary>
    /// 程序自带命令
    /// </summary>
    Tool,

    /// <summary>
    /// 窗口切换
    /// </summary>
    ToWindow,

    /// <summary>
    /// 文件或文件夹
    /// </summary>
    TopPathCmd,

    /// <summary>
    /// python
    /// </summary>
    Python,

    /// <summary>
    /// js命令
    /// </summary>
    Js,

    /// <summary>
    /// 批处理
    /// </summary>
    Bat,


    /// <summary>
    /// 笔记
    /// </summary>
    Note,


    /// <summary>
    /// 大笔记 markdown
    /// </summary>
    Notes,


    /// <summary>
    /// 链接
    /// </summary>
    Link,


    /// <summary>
    /// 自动输入
    /// </summary>
    In,

    /// <summary>
    /// 代码块整理
    /// </summary>
    Copy,

    /// <summary>
    /// 剪切板
    /// </summary>
    Clip,

    /// <summary>
    /// 文件或文件夹
    /// </summary>
    PathCmd,

    //-------------------------------------------------------------- 以下不参与排序
    // 🔔 同步修改 CmdBean:不参与排序的

    /// <summary>
    /// 输入
    /// </summary>
    Input,


    /// <summary>
    /// 显示消息窗口
    /// </summary>
    ShowMsgBox,

    /// <summary>
    /// 状态栏命令 如:编辑命令
    /// </summary>
    StatusBarTool,

    /// <summary>
    /// 热键调用js
    /// </summary>
    HotkeyToJs,
  }
}
