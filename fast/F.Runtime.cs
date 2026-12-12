using Emgu.CV;
using Emgu.CV.CvEnum;
using Emgu.CV.Flann;
using Emgu.CV.Rapid;
using Emgu.CV.Reg;
using Emgu.CV.Structure;
using Emgu.CV.XFeatures2D;
using fast.loader;
using fast.tools;
using fast.utils;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using JiebaNet.Segmenter.Common;
using log4net;
using ServiceStack.Common;
using ShimSkiaSharp;
using SkiaSharp;
using Svg;
using Svg.Skia;
using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.UI.WebControls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using WpfMath.Fonts;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using XamlMath.Fonts;
using XTSoft.Util;
using YamlDotNet.Core.Tokens;
using static log4net.Appender.ColoredConsoleAppender;
using static System.Net.Mime.MediaTypeNames;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.Tab;
using Cmd = fast.utils.Cmd;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Control = System.Windows.Forms.Control;
using Guid = System.Guid;
using Image = System.Windows.Controls.Image;
using InputKeys = fast.utils.InputKeys;
using Json = fast.utils.Json;
using Key = System.Windows.Input.Key;
using Keyboard = fast.utils.Keyboard;
using Point = System.Drawing.Point;
using SKCanvas = SkiaSharp.SKCanvas;
using SKFilterQuality = SkiaSharp.SKFilterQuality;
using SKPaint = SkiaSharp.SKPaint;
using SKRect = SkiaSharp.SKRect;
using StringExtensions = ServiceStack.Common.StringExtensions;
using Timer = System.Timers.Timer;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  public partial class F {
    #region runtime
    /// <summary>
    /// 获取指定窗口的屏幕矩形。
    /// </summary>
    /// <param name="hwnd">窗口句柄</param>
    /// <returns>窗口矩形</returns>
    public static WindowApi.RECT getRect(IntPtr hwnd) {
      WindowApi.RECT rect = new WindowApi.RECT();
      WindowApi.GetWindowRect(hwnd, ref rect);
      return rect;
    }

    /// <summary>
    /// 获取当前 IntelliJ 系列编辑器的状态信息。
    /// </summary>
    /// <returns>编辑器状态字典；无法获取时返回空字典</returns>
    public static Dictionary<string, object> getIdeaState() {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      Dictionary<string, object> res = new Dictionary<string, object>();

      var topHwnd = WindowApi.GetForegroundWindow();
      // 获取 idea 状态
      if (!isIdea(WindowApi.GetProcessName(topHwnd))) {
        topHwnd = App.lastIdeaHwnd;
      }

      var process = WindowApi.GetProcess(topHwnd);
      if (process == null || !isIdea(process.ProcessName)) {
        return res;
      }

      var rect = getRect(topHwnd);
      var filename = Path.Combine(App.tempDir, DateTime.Now.ToFileTime() + ".png");
      using (var img = new Images().ScreenShot(rect.Right - 350 - 240, rect.Bottom - 38, rect.Right - 150,
               rect.Bottom)) {
        img.Save(filename);
      }
      bool ok = false;
      PublishRequest.of("ideaState", filename, r => {
        ok = true;
        res = r;
      });

      DateTime t_ = DateTime.Now;
      while (!ok) {
        if (DateTime.Now.Subtract(t_).TotalMilliseconds > 400) {
          break;
        }

        Thread.Sleep(1);
      }

      if (!res.IsEmpty()) {
        res["ok"] = true;
      }

      return res;
    }


    /// <summary>
    /// 判断 Ctrl 键当前或刚刚是否处于按下状态。
    /// </summary>
    /// <returns>检测到 Ctrl 状态时返回 true</returns>
    public static bool hasCtrl() {
      return Control.ModifierKeys == Keys.Control ||
             DateTime.Now.Subtract(GlobalHook.lastCtrlDownTime).TotalMilliseconds < 200 ||
             DateTime.Now.Subtract(GlobalHook.lastCtrlUpTime).TotalMilliseconds < 200;
    }

    /// <summary>
    /// 判断 Shift 键当前或刚刚是否处于按下状态。
    /// </summary>
    /// <returns>检测到 Shift 状态时返回 true</returns>
    public static bool hasShift() {
      return Control.ModifierKeys == Keys.Shift ||
             DateTime.Now.Subtract(GlobalHook.lastShiftDownTime).TotalMilliseconds < 200 ||
             DateTime.Now.Subtract(GlobalHook.lastShiftUpTime).TotalMilliseconds < 200;
    }

    /// <summary>
    /// 判断 Alt 键当前或刚刚是否处于按下状态。
    /// </summary>
    /// <returns>检测到 Alt 状态时返回 true</returns>
    public static bool hasAlt() {
      return Control.ModifierKeys == Keys.Alt ||
             DateTime.Now.Subtract(GlobalHook.lastAltDownTime).TotalMilliseconds < 200 ||
             DateTime.Now.Subtract(GlobalHook.lastAltUpTime).TotalMilliseconds < 200;
    }

    /// <summary>
    /// 判断当前是否仅按下 Ctrl 和 Shift 组合键。
    /// </summary>
    /// <returns>组合键匹配时返回 true</returns>
    public static bool hasCtrlShift() {
      return Control.ModifierKeys == (Keys.Shift | Keys.Control);
    }

    /// <summary>
    /// 判断当前是否仅按下 Ctrl 和 Alt 组合键。
    /// </summary>
    /// <returns>组合键匹配时返回 true</returns>
    public static bool hasCtrlAlt() {
      return Control.ModifierKeys == (Keys.Alt | Keys.Control);
    }

    /// <summary>
    /// 判断当前是否仅按下 Shift 和 Alt 组合键。
    /// </summary>
    /// <returns>组合键匹配时返回 true</returns>
    public static bool hasShiftAlt() {
      return Control.ModifierKeys == (Keys.Alt | Keys.Shift);
    }

    /// <summary>
    /// 判断当前是否同时按下 Ctrl、Shift 和 Alt。
    /// </summary>
    /// <returns>组合键匹配时返回 true</returns>
    public static bool hasCtrlShiftAlt() {
      return Control.ModifierKeys == (Keys.Shift | Keys.Control | Keys.Alt);
    }

    /// <summary>
    /// 判断当前是否存在任一受支持的修饰键组合。
    /// </summary>
    /// <returns>存在修饰键状态时返回 true</returns>
    public static bool hasCombkey() {
      return hasCtrl() || hasAlt() || hasShift() || hasCtrlShift() || hasCtrlAlt() || hasShiftAlt() ||
             hasCtrlShiftAlt();
    }


    /// <summary>
    /// 展开命令中的预定义标题正则表达式。
    /// </summary>
    /// <param name="cmd">要处理的命令</param>
    public static void FormatCmdRegexp(CmdBean cmd) {
      if (cmd?.titleRegexp != null) {
        cmd.titleRegexp = formatCmdRegexp(cmd.titleRegexp);
      }

      if (cmd?.titleRegexpNot != null) {
        cmd.titleRegexpNot = formatCmdRegexp(cmd.titleRegexpNot);
      }
    }

    /// <summary>
    /// 将正则表达式别名和组合写法展开为实际表达式。
    /// </summary>
    /// <param name="cmdTitleRegexp">原始标题正则表达式</param>
    /// <returns>展开后的正则表达式</returns>
    private static string formatCmdRegexp(string cmdTitleRegexp) {
      if (cmdTitleRegexp.Contains("|")) {
        var ss = Regex.Split(cmdTitleRegexp, @"\s*\|\s*");
        var r = "(";
        bool isAllMatch = true;
        foreach (var s in ss) {
          if (!regexpMap.ContainsKey(s)) {
            isAllMatch = false;
            break;
          }

          r += (r == "(" ? "" : "|") + regexpMap[s];
        }

        if (isAllMatch) {
          cmdTitleRegexp = r + ")";
        }
      } else if (regexpMap.ContainsKey(cmdTitleRegexp)) {
        cmdTitleRegexp = regexpMap[cmdTitleRegexp];
      }

      return cmdTitleRegexp;
    }

    /// <summary>
    /// 使用窗口变化事件维护的当前窗口信息判断是否属于 Chrome 或 Edge。
    /// </summary>
    /// <returns>当前窗口是受支持浏览器时返回 true</returns>
    public static bool isBrowser() {
      var process = App.topWindow?.process;
      return process == "chrome" || process == "msedge";
    }

    /// <summary>
    /// 判断当前前台进程是否为 IntelliJ 系列编辑器。
    /// </summary>
    /// <returns>是 IntelliJ 系列编辑器时返回 true</returns>
    public static bool isIdea() {
      return isIdea(WindowApi.GetProcessName(WindowApi.GetForegroundWindow()));
    }

    /// <summary>
    /// 判断 VS Code 当前是否打开 Jupyter Notebook 文件。
    /// </summary>
    /// <returns>窗口标题包含 ipynb 文件时返回 true</returns>
    public static bool isCodeIpynb() {
      var hwnd = WindowApi.GetForegroundWindow();
      return WindowApi.GetProcessName(hwnd) == "Code" && Regex.IsMatch(WindowApi.GetTitle(hwnd), @"\.ipynb\b");
    }


    public const string ideaProcess = "idea64";


    /// <summary>
    /// 判断指定进程是否为 IntelliJ 系列编辑器。
    /// </summary>
    /// <param name="process">进程名称</param>
    /// <returns>匹配受支持编辑器进程时返回 true</returns>
    public static bool isIdea(string process) {
      return process == ideaProcess ||
             process == "clion64" ||
             process == "studio64";
    }

    /// <summary>
    /// 判断指定进程或当前前台进程是否为 VS Code。
    /// </summary>
    /// <param name="process">可选的进程名称</param>
    /// <returns>进程是 VS Code 时返回 true</returns>
    public static bool isVscode(string process = null) {
      return (process ?? WindowApi.GetProcessName(WindowApi.GetForegroundWindow())) == "Code";
    }

    /// <summary>
    /// 判断当前前台进程是否为 Visual Studio。
    /// </summary>
    /// <returns>当前进程是 Visual Studio 时返回 true</returns>
    public static bool isVisualStudio() {
      return isVisualStudio(WindowApi.GetProcessName(WindowApi.GetForegroundWindow()));
    }

    /// <summary>
    /// 判断指定进程是否为 Visual Studio。
    /// </summary>
    /// <param name="process">进程名称</param>
    /// <returns>进程名称为 devenv 时返回 true</returns>
    public static bool isVisualStudio(string process) {
      return process == "devenv";
    }


    public static bool canCtrlW = false;

    /// <summary>
    /// 判断指定进程或当前进程是否为受支持的代码编辑器。
    /// </summary>
    /// <param name="process">可选的进程名称</param>
    /// <returns>属于受支持编辑器时返回 true</returns>
    public static bool isCodeEditer(string process = null) {
      process = process ?? WindowApi.GetProcessName(WindowApi.GetForegroundWindow());
      return isIdea(process) || isVscode(process) || isVisualStudio(process);
    }

    /// <summary>
    /// 判断当前窗口是否正在编辑 fast 项目的 JavaScript 文件。
    /// </summary>
    /// <returns>窗口标题匹配时返回 true</returns>
    public static bool isEditFastJs() {
      return Regex.IsMatch(WindowApi.GetTitle(WindowApi.GetForegroundWindow()), @"\bfast\b.*\.js\b");
    }

    /// <summary>
    /// 根据窗口标题判断当前是否正在编辑代码文件。
    /// </summary>
    /// <returns>标题包含受支持代码扩展名时返回 true</returns>
    public static bool isCode() {
      return Regex.IsMatch(WindowApi.GetTitle(WindowApi.GetForegroundWindow()), @"\.(c|js|java|cs|go|py|cpp|xaml|json|xml|html|bat|sh|sql|ts|vue)\b");
    }

    /// <summary>
    /// 判断顶端窗口当前是否使用中文输入法。
    /// </summary>
    /// <returns>使用中文输入法时返回 true</returns>
    public static bool IsTopChineseInput() {
      return WindowHelper.IsTopChineseInput(WindowApi.GetForegroundWindow());
    }

    public static readonly ConcurrentDictionary<string, CancellationTokenSource> map = new();

    /// <summary>
    /// 延迟执行操作；同一调用位置再次调用时会重新计时。
    /// </summary>
    /// <param name="delayMs">延迟毫秒数</param>
    /// <param name="action">延迟后执行的操作</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    public static void Debounce(
      int delayMs,
      Action action,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0
    ) {
      if (action == null) return;
      if (delayMs < 0) delayMs = 0;

      var key = file + ":" + member + ":" + line;

      if (map.TryGetValue(key, out var prev)) {
        try {
          prev.Cancel();
        } catch (ObjectDisposedException) {
        }
      }

      var cts = new CancellationTokenSource();
      map[key] = cts;

      _ = RunnerAsync(key, cts, delayMs, action);
    }

    /// <summary>
    /// 等待防抖延迟并执行操作，同时清理对应任务。
    /// </summary>
    /// <param name="key">任务键</param>
    /// <param name="cts">任务取消令牌源</param>
    /// <param name="delayMs">延迟毫秒数</param>
    /// <param name="action">要执行的操作</param>
    /// <returns>表示异步执行过程的任务</returns>
    static async Task RunnerAsync(string key, CancellationTokenSource cts, int delayMs, Action action) {
      try {
        try {
          await Task.Delay(delayMs, cts.Token);
        } catch (TaskCanceledException) {
        }

        if (!cts.IsCancellationRequested &&
            map.TryGetValue(key, out var current) &&
            ReferenceEquals(current, cts)) {
          try {
            action();
          } catch (Exception e) {
            Log.ErrorOnlyLog("Debounce action error: " + e);
          } finally {
            // action 可能会在回调内再次调用同一个 Debounce。此时 map[key]
            // 已经指向新的 CancellationTokenSource，旧任务不能把新任务删除。
            ((ICollection<KeyValuePair<string, CancellationTokenSource>>)map).Remove(
              new KeyValuePair<string, CancellationTokenSource>(key, cts));
          }
        }
      } finally {
        cts.Dispose();
      }
    }

    /// <summary>
    /// 使用默认 150 毫秒延迟执行防抖操作。
    /// </summary>
    /// <param name="action">要执行的操作</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    public static void Debounce(
      Action action,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0) {
      Debounce(150, action, file, member, line);
    }

    /// <summary>
    /// 按指定延迟执行防抖操作。
    /// </summary>
    /// <param name="action">要执行的操作</param>
    /// <param name="timeMs">延迟毫秒数</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    public static void Debounce(
      Action action,
      int timeMs,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0) {
      Debounce(timeMs, action, file, member, line);
    }

    /// <summary>
    /// 使用默认 150 毫秒间隔执行节流操作。
    /// </summary>
    /// <param name="action">要执行的操作</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    /// <returns>本次操作被接受时返回 true</returns>
    public static bool Throttle(
      Action action,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0) {
      return Throttle(150, action, file, member, line);
    }

    /// <summary>
    /// 按指定间隔执行节流操作。
    /// </summary>
    /// <param name="action">要执行的操作</param>
    /// <param name="intervalMs">最小执行间隔毫秒数</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    /// <returns>本次操作被接受时返回 true</returns>
    public static bool Throttle(
      Action action,
      int intervalMs,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0) {
      return Throttle(intervalMs, action, file, member, line);
    }

    private static readonly ConcurrentDictionary<string, long> throttleMap =
      new ConcurrentDictionary<string, long>();

    private static readonly ConcurrentDictionary<string, byte> throttleRunningMap =
      new ConcurrentDictionary<string, byte>();

    /// <summary>
    /// 按调用位置生成键并执行线程安全的节流操作。
    /// </summary>
    /// <param name="intervalMs">最小执行间隔毫秒数</param>
    /// <param name="action">要执行的操作</param>
    /// <param name="file">调用方文件路径</param>
    /// <param name="member">调用方成员名称</param>
    /// <param name="line">调用方行号</param>
    /// <returns>操作已执行或已安排时返回 true</returns>
    public static bool Throttle(
      int intervalMs,
      Action action,
      [CallerFilePath] string file = "",
      [CallerMemberName] string member = "",
      [CallerLineNumber] int line = 0
    ) {
      if (action == null) return false;

      string key = file + ":" + member + ":" + line;

      if (!throttleRunningMap.TryAdd(key, 0)) {
        return false;
      }

      long now = Stopwatch.GetTimestamp();
      long intervalTicks =
        (long)intervalMs * Stopwatch.Frequency / 1000;

      while (true) {
        long last = throttleMap.GetOrAdd(key, 0);

        if (now - last < intervalTicks) {
          throttleRunningMap.TryRemove(key, out _);
          return false;
        }

        if (!throttleMap.TryUpdate(key, now, last)) {
          continue;
        }

        Task.Run(() => {
          try {
            action();
          } catch (Exception ex) {
            Log.Show("Throttle action error: " + ex);
          } finally {
            throttleRunningMap.TryRemove(key, out _);
          }
        });

        return true;
      }
    }

    private static readonly object browserUrlLock = new object();
    private static string browserUrl = "", browserUrlRequestId, browserUrlTitle, browserUrlProcess;
    private static IntPtr browserUrlHwnd;
    private static long browserUrlRequestedAt;
    private static DateTime browserUrlTime = DateTime.MinValue;
    private static TaskCompletionSource<string> browserUrlPending;
    private static long browserUrlConfirmedTicks;
    private static long browserUrlLastAttempt;

    /// <summary>Returns only a recently confirmed URL for the same foreground browser; refreshes expired state asynchronously.</summary>
    public static string currentUrl {
      get {
        lock (browserUrlLock) {
          if (loader.Js.isJsServerStart && browserUrl.Length > 0 &&
              Stopwatch.GetTimestamp() - browserUrlConfirmedTicks < Stopwatch.Frequency * 1.5 &&
              IsBrowserUrlWindowCurrent()) return browserUrl;
        }
        _ = RefreshCurrentUrl();
        return "";
      }
      internal set {
        throw new InvalidOperationException("Browser URLs require a confirmed refresh.");
      }
    }

    /// <summary>Gets the observation time of the last accepted browser snapshot, not its transport arrival time.</summary>
    public static DateTime currentUrlTime {
      get { lock (browserUrlLock) return browserUrlTime; }
    }

    /// <summary>Checks native foreground identity and title without relying on delayed focus notifications.</summary>
    private static bool IsBrowserUrlWindowCurrent() {
      return browserUrlHwnd != IntPtr.Zero && WindowApi.GetForegroundWindow() == browserUrlHwnd &&
        WindowApi.GetTitle(browserUrlHwnd) == browserUrlTitle;
    }

    /// <summary>Invalidates both the cached value and any pending reply when Windows changes foreground context.</summary>
    public static void InvalidateCurrentUrl() {
      lock (browserUrlLock) {
        browserUrl = "";
        browserUrlRequestId = null;
        browserUrlTime = DateTime.MinValue;
        browserUrlLastAttempt = 0;
        browserUrlPending?.TrySetResult("");
        browserUrlPending = null;
      }
    }

    /// <summary>Coalesces bounded, nonce-bound live browser queries without blocking the UI or search callers.</summary>
    public static Task<string> RefreshCurrentUrl() {
      lock (browserUrlLock) {
        if (!loader.Js.isJsServerStart) return Task.FromResult("");
        if (browserUrlPending != null) {
          if (IsBrowserUrlWindowCurrent()) return browserUrlPending.Task;
          InvalidateCurrentUrl();
        }
        var attempt = Stopwatch.GetTimestamp();
        if (attempt - browserUrlLastAttempt < Stopwatch.Frequency / 10) return Task.FromResult("");
        browserUrlLastAttempt = attempt;
        try {
          var hwnd = WindowApi.GetForegroundWindow();
          var title = WindowApi.GetTitle(hwnd);
          if (hwnd != browserUrlHwnd || title != browserUrlTitle) browserUrl = "";
          using (var process = WindowApi.GetProcess(hwnd)) {
            var name = process?.ProcessName.ToLowerInvariant();
            if (name != "chrome" && name != "msedge") return Task.FromResult("");
            browserUrlHwnd = hwnd;
            browserUrlProcess = name;
          }
          browserUrlTitle = title;
          browserUrlRequestId = Guid.NewGuid().ToString("N");
          browserUrlRequestedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
          var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
          browserUrlPending = pending;
          var requestId = browserUrlRequestId;
          var data = Newtonsoft.Json.JsonConvert.SerializeObject(new {
            requestId, hwnd = browserUrlHwnd.ToString(), title = browserUrlTitle,
            process = browserUrlProcess, requestedAt = browserUrlRequestedAt
          });
          _ = ExpireBrowserUrlRequest(requestId, pending);
          _ = Task.Run(() => PublishBrowserUrlRequest(requestId, data, pending));
          return pending.Task;
        } catch (Exception) {
          browserUrl = "";
          browserUrlPending?.TrySetResult("");
          browserUrlPending = null;
          return Task.FromResult("");
        }
      }
    }

    /// <summary>Keeps message-bus transport waits off the UI thread and outside the cache lock.</summary>
    private static void PublishBrowserUrlRequest(string requestId, string data, TaskCompletionSource<string> pending) {
      if (GrpcMessageBus.Publish(Channels.RequestCommon, Newtonsoft.Json.JsonConvert.SerializeObject(new {
            type = "refreshBrowserUrl", data
          }), backgroundRequest: true) != 0) return;
      lock (browserUrlLock) {
        if (browserUrlRequestId != requestId || browserUrlPending != pending) return;
        browserUrlRequestId = null;
        browserUrlPending = null;
        browserUrl = "";
        pending.TrySetResult("");
      }
    }

    /// <summary>Discards late responses instead of allowing timed-out work to revive stale browser context.</summary>
    private static async Task ExpireBrowserUrlRequest(string requestId, TaskCompletionSource<string> pending) {
      await Task.Delay(700).ConfigureAwait(false);
      lock (browserUrlLock) {
        if (browserUrlRequestId != requestId || browserUrlPending != pending) return;
        browserUrlRequestId = null;
        browserUrlPending = null;
        browserUrl = "";
        pending.TrySetResult("");
      }
    }

    /// <summary>Accepts only the active request's fresh observation for the unchanged native foreground browser.</summary>
    public static bool ConfirmCurrentUrl(string data) {
      if (string.IsNullOrEmpty(data) || data.Length > 65536) return false;
      try {
        var reply = Newtonsoft.Json.Linq.JObject.Parse(data);
        lock (browserUrlLock) {
          var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
          var observedAt = reply.Value<long?>("observedAt");
          var url = reply.Value<string>("url");
          if (browserUrlPending == null || reply.Value<string>("requestId") != browserUrlRequestId ||
              reply.Value<string>("hwnd") != browserUrlHwnd.ToString() ||
              reply.Value<string>("title") != browserUrlTitle || reply.Value<string>("process") != browserUrlProcess ||
              reply.Value<long?>("requestedAt") != browserUrlRequestedAt ||
              now - browserUrlRequestedAt < 0 || now - browserUrlRequestedAt > 700 ||
              !observedAt.HasValue || observedAt < browserUrlRequestedAt || observedAt > now ||
              url == null || url.Length > 32768 || url.Any(char.IsControl) ||
              (url.Length > 0 && !Uri.TryCreate(url, UriKind.Absolute, out _)) || !IsBrowserUrlWindowCurrent()) return false;
          browserUrl = url;
          browserUrlTime = DateTimeOffset.FromUnixTimeMilliseconds(observedAt.Value).LocalDateTime;
          browserUrlConfirmedTicks = Stopwatch.GetTimestamp() - (now - observedAt.Value) * Stopwatch.Frequency / 1000;
          var pending = browserUrlPending;
          browserUrlPending = null;
          pending.TrySetResult(url);
          return true;
        }
      } catch (Exception) {
        return false;
      }
    }
    public const string ftypesStr = "${f.types}";


    /// <summary>
    /// 从配置读取文件类型定义，并在失败时保留当前值。
    /// </summary>
    /// <returns>当前文件类型定义字符串</returns>
    public static string GetTypes() {
      try {
        using (var db = GetDbClient()) {
          var value = db.Get<string>("__types__");
          if (!string.IsNullOrWhiteSpace(value)) types = value;
        }
      } catch (Exception ex) {
        Log.ErrorOnlyLog($"读取类型定义失败: {ex.Message}");
      }

      return types;
    }

    public static Dispatcher UIDispatcher => App.Current.Dispatcher;

    /// <summary>
    /// 在 UI 调度器上同步执行操作。
    /// </summary>
    /// <param name="action">要执行的 UI 操作</param>
    public static void RunUI(Action action) {
      if (UIDispatcher.CheckAccess()) action();
      else UIDispatcher.Invoke(action);
    }

    /// <summary>
    /// 在 UI 调度器上异步安排操作。
    /// </summary>
    /// <param name="action">要安排的 UI 操作</param>
    public static void RunUIAsync(Action action) {
      UIDispatcher.BeginInvoke(action);
    }


    /// <summary>
    /// 在 UI 调度器上同步执行剪贴板操作。
    /// </summary>
    /// <param name="action">要执行的剪贴板操作</param>
    public static void ClipThread(Action action) {
      App.Current.Dispatcher.Invoke(action);
    }

    /// <summary>
    /// 打开 Windows“运行”窗口并等待其成为前台窗口。
    /// </summary>
    public static void WinR() {
      do {
        Keyboard.Press(Key.RWin);
        Keyboard.Press(Key.R);
        Keyboard.Release(Key.R);
        Keyboard.Release(Key.RWin);
        Thread.Sleep(300);
        if (WindowApi.GetTitle(WindowApi.GetForegroundWindow()) != "运行") {
          Keyboard.Press(Key.RWin);
          Keyboard.Release(Key.RWin);
          Thread.Sleep(200);
        }
      } while (WindowApi.GetTitle(WindowApi.GetForegroundWindow()) != "运行");
    }


    /// <summary>
    /// 计算字符串的 MD5 哈希值。
    /// </summary>
    /// <param name="msg">待计算的文本</param>
    /// <returns>小写十六进制 MD5；失败时返回空字符串</returns>
    public static string GetMD5HashFromString(string msg) {
      try {
        using (var md5 = MD5.Create()) {
          byte[] retVal = md5.ComputeHash(Encoding.UTF8.GetBytes(msg ?? string.Empty));
          StringBuilder sb = new StringBuilder(32);
          for (int i = 0; i < retVal.Length; i++) {
            sb.Append(retVal[i].ToString("X2"));
          }

          return sb.ToString();
        }
      } catch (Exception) {
      }

      return "";
    }


    /// <summary>
    /// 判断位置表达式是否使用自动定位标记。
    /// </summary>
    /// <param name="position">位置表达式</param>
    /// <returns>包含受支持自动定位标记时返回 true</returns>
    public static bool IsAutoPosition(string position) {
      return Regex.IsMatch(position.ToLower(), @"\[\[end.*\]\]") ||
             Regex.IsMatch(position, @"\[\[[\d_]+\]\]");
    }


    public const string sepCn = "　。？ ！，、；：“”‘’（）《》〈〉【】〖〗『』「」〔〕";
    public const string sepEn = ": ,;#\\n\\r\\t\\(\\)\\[\\]<>{}\\'\\\"\\\\";
    public const string sep = "[^" + sepEn + sepCn + "]*";
    public const string sep_ = "[" + sepEn + sepCn + "]";
    public const string url = "(https?:|ftp:|\\b[c-kC-K]:)\\S*";


    /// <summary>
    /// Restarts only the host; the existing Node service reconnects without losing its tasks.
    /// </summary>
    public static void Restart() { Restart(false); }

    /// <summary>Restarts the Host and optionally opens the main window once ready.</summary>
    internal static void Restart(bool showMain) {
      releaseAll();
      RunUI(() => App.RestartHost(showMain));
    }


    /// <summary>
    /// 创建用于匹配选中文本及其边界的正则表达式。
    /// </summary>
    /// <param name="selectText">要匹配的文本</param>
    /// <returns>构造完成的正则表达式</returns>
    public static Regex GetWordRe(string selectText) {
      var wordRe = new Regex($"({url})?" + Regex.Escape(selectText) + sep);
      return wordRe;
    }

    /// <summary>
    /// 判断文本开头是否包含图标字符或 Markdown 标题标记。
    /// </summary>
    /// <param name="str">待检查的文本</param>
    /// <returns>存在图标或标题标记时返回 true</returns>
    public static bool HasIcon(string str) {
      if (str == null) return false;
      str = str.TrimStart();
      return Regex.IsMatch(str, @"^([\ue000-\uefff•●] |##+ )");
    }

    #endregion
  }
}
