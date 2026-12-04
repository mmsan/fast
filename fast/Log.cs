using log4net;
using FastContracts;
using log4net.Appender;
using log4net.Config;
using ServiceStack.Text;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Documents;
using fast.utils;
using ResultBean = fast.utils.ResultBean;

[assembly: log4net.Config.XmlConfigurator(ConfigFile = "Log4Net.config", Watch = true)]

namespace fast {
  /// <summary>Temporary, bounded Shift+Space timings; records only fixed phases and numeric durations.</summary>
  internal sealed class InputTiming {
    private static readonly AsyncLocal<InputTiming> context = new AsyncLocal<InputTiming>();
    private static InputTiming latest;
    private static readonly InputTiming[] recent = new InputTiming[32];
    private static int sequence;
    private readonly long started = System.Diagnostics.Stopwatch.GetTimestamp();
    private int points;
    internal readonly string Id = Program.StartupId + ":" + Interlocked.Increment(ref sequence);

    /// <summary>Captures the physical shortcut without logging or doing IPC on the keyboard hook.</summary>
    internal static void BeginKey() {
      if (!AppUpdates.DiagnosticTimingEnabled) return;
      var value = new InputTiming();
      Volatile.Write(ref recent[(Volatile.Read(ref sequence) - 1) % recent.Length], value);
      Volatile.Write(ref latest, value);
    }

    /// <summary>Returns the active invocation on this execution context.</summary>
    internal static InputTiming Capture() {
      var value = context.Value;
      return value != null && Milliseconds(value.started) < 120000 ? value : null;
    }

    /// <summary>Binds a delayed hotkey dispatch or a matching diagnostic reply to its physical shortcut.</summary>
    internal static InputTiming Resolve(string id = null) {
      var value = Volatile.Read(ref latest);
      if (id != null) value = recent.FirstOrDefault(item => item?.Id == id);
      return value != null && Milliseconds(value.started) < 120000 ? value : null;
    }

    /// <summary>Propagates a captured timing context through queued work without changing its result.</summary>
    internal static T Run<T>(InputTiming value, Func<T> action) {
      var previous = context.Value;
      context.Value = value;
      try { return action(); }
      finally { context.Value = previous; }
    }

    /// <summary>Records one checkpoint and returns its monotonic timestamp for the next phase.</summary>
    internal static long Point(string phase, long phaseStarted = 0, long count = -1) {
      return Capture()?.Mark(phase, phaseStarted, count: count) ?? 0;
    }

    /// <summary>Writes one bounded phase, including durations measured inside Node.</summary>
    internal long Mark(string phase, long phaseStarted = 0, double? phaseMilliseconds = null, long count = -1) {
      var now = System.Diagnostics.Stopwatch.GetTimestamp();
      var point = Interlocked.Increment(ref points);
      if (point <= 160) try {
        Log.log.Info((99 + point) + " :| INPUT-TIMING id=" + Id + ";phase=" + phase +
          ";phaseMs=" + (phaseMilliseconds ?? (phaseStarted == 0 ? 0 : Milliseconds(phaseStarted))).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
          ";totalMs=" + Milliseconds(started).ToString("F3", System.Globalization.CultureInfo.InvariantCulture) +
          ";thread=" + Thread.CurrentThread.ManagedThreadId + ";count=" + count);
      } catch { }
      return now;
    }

    /// <summary>Converts monotonic timestamps without depending on wall-clock adjustments.</summary>
    private static double Milliseconds(long since) {
      return (System.Diagnostics.Stopwatch.GetTimestamp() - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    }
  }

  public class Log {
    public static ILog log = LogManager.GetLogger("mLog");
    private const string ProtectedSecret = "******";
    private static readonly Regex[] SecretPatterns = {
      new Regex(@"(\b[a-z][a-z0-9+.-]*\\?:(?:\\?/){2}[^\\\s/@:]+:)[^\\\s@]+(\\?@)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
      new Regex("((?:^|[\\s,;{])['\\\"]?(?:password|passwd|pwd|secret|api[_-]?key|access[_-]?token|auth[_-]?token)['\\\"]?\\s*(?:=|:)\\s*['\\\"]?)[^\\s,;}\\\"']+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
      new Regex("((?:--?|/)(?:password|passwd|pwd|secret|api-key|token)(?:\\s+|=))(?:\\\"[^\\\"]*\\\"|'[^']*'|\\S+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
      new Regex(@"(\bAuthorization\s*:\s*(?:Bearer|Basic)\s+)\S+", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };



    private sealed class ScriptLogResult {
      internal readonly string SourceId;
      internal bool Persisted;
      internal ScriptLogResult(string sourceId) { SourceId = sourceId; }
    }

    private sealed class ScriptLogMessage {
      internal readonly object Message;
      internal readonly string SourceId;
      internal ScriptLogMessage(object message, string sourceId) { Message = message; SourceId = sourceId; }
    }

    private static readonly ConditionalWeakTable<ResultBean, ScriptLogResult> resultIdentities =
      new ConditionalWeakTable<ResultBean, ScriptLogResult>();

    /// <summary>Source spelling is diagnostic metadata; it never grants execution or storage authority.</summary>
    private static string ResolveLogSourceId(string scriptId, string sourceId) {
      if (!FeatureIdentity.TryCanonical(scriptId, out var canonical) || canonical != scriptId) return null;
      if (sourceId == null) return FeatureIdentity.ToBase62(canonical);
      string sourceCanonical = null;
      if (!(sourceId.Length == 22 ? FeatureIdentity.TryCanonicalBase62(sourceId, out sourceCanonical) :
          (sourceId.Length == 32 || sourceId.Length == 36) && FeatureIdentity.TryCanonical(sourceId, out sourceCanonical)) ||
          sourceCanonical != canonical) return null;
      return sourceId;
    }

    private static string CurrentLogSourceId() {
      var identity = ScriptExecutionIdentity.Current;
      return identity == null ? null : ResolveLogSourceId(identity.ScriptId, identity.SourceId);
    }

    private static string WithLogSourceId(string text, string sourceId) =>
      sourceId == null ? text : "[scriptId=" + sourceId + "] " + text;

    /// <summary>Capture before the result enters the UI queue, including an explicitly missing identity.</summary>
    internal static void CaptureResultScriptIdentity(ResultBean result) {
      if (result != null) resultIdentities.GetValue(result, _ => new ScriptLogResult(CurrentLogSourceId()));
    }

    /// <summary>Bind external log metadata only when both representations identify the same UUID.</summary>
    internal static ResultBean WithResultScriptIdentity(ResultBean result, string scriptId, string sourceId) {
      if (result != null) resultIdentities.Add(result, new ScriptLogResult(ResolveLogSourceId(scriptId, sourceId)));
      return result;
    }

    /// <summary>Persist identified results once before UI deduplication can discard another script's record.</summary>
    internal static void PersistScriptResultError(ResultBean result) {
      if (result == null || string.IsNullOrWhiteSpace(result.Error)) return;
      CaptureResultScriptIdentity(result);
      if (!resultIdentities.TryGetValue(result, out var identity) || identity.SourceId == null) return;
      lock (identity) {
        if (identity.Persisted) return;
        ErrorOnlyLog(result.Error, identity.SourceId);
        identity.Persisted = true;
      }
    }

    /// <summary>Python's identified f.log keeps its existing info UI while persisting an INFO record.</summary>
    internal static void PersistScriptResultInfo(ResultBean result) {
      if (result == null || string.IsNullOrWhiteSpace(result.Info)) return;
      CaptureResultScriptIdentity(result);
      if (!resultIdentities.TryGetValue(result, out var identity) || identity.SourceId == null) return;
      lock (identity) {
        if (identity.Persisted) return;
        log.Info(ProtectSecrets(WithLogSourceId(I18n.Resolve(result.Info), identity.SourceId)));
        identity.Persisted = true;
      }
    }

    /// <summary>A queued result never borrows the identity active when its UI callback eventually runs.</summary>
    internal static void ErrorOnlyLogResult(ResultBean result) {
      CaptureResultScriptIdentity(result);
      if (resultIdentities.TryGetValue(result, out var identity)) {
        if (identity.SourceId == null) { ErrorOnlyLog(result.Error, null); return; }
        lock (identity) {
          if (identity.Persisted) return;
          ErrorOnlyLog(result.Error, identity.SourceId);
          identity.Persisted = true;
        }
      } else ErrorOnlyLog(result.Error, null);
    }

    public static void Info(object msg, string tag = null, string title = null, bool isShow = false) {
      if (IsMax()) return;
      ShowInfo(I18n.Resolve(msg.ToString()), tag, title, isShow);
    }

    public static void Warn(object msg) {
      if (IsMax()) return;
      var text = I18n.Resolve(msg.ToString());
      log.Warn(ProtectSecrets(WithLogSourceId(text, CurrentLogSourceId())));
      ShowInfo(text);
    }

    public static void Debug(object msg, string tag = null) {
      if (IsMax()) return;
      if (log.IsDebugEnabled) {
        var text = I18n.Resolve(msg.ToString());
        log.Debug(ProtectSecrets(WithLogSourceId(text, CurrentLogSourceId())));
        ShowInfo(text, tag);
      }
    }

    private static int maxLog = 10000;
    private static readonly object logStateLock = new object();
    private static List<ScriptLogMessage> msgsLast = new List<ScriptLogMessage>();
    static DateTime lastMsgsClearTime = DateTime.MinValue;

    public static void ErrorOnlyLog(object msg) {
      ErrorOnlyLog(msg, CurrentLogSourceId());
    }

    private static void ErrorOnlyLog(object msg, string sourceId) {
      log.Error(ProtectSecrets(WithLogSourceId(I18n.Resolve(msg.ToString()), sourceId)));
    }

    public static void Error(object msg, string tag = null, string title = null, bool isShow = false) {
#if RELEASE
      if (msg is FastBroker.CoreRequestException) return;
#endif
      if (IsMax()) return;
      var sourceId = CurrentLogSourceId();
      // 避免一个信息无限递归打印
      lock (logStateLock) {
        if (DateTime.Now.Subtract(lastMsgsClearTime).TotalMilliseconds > 1000) {
          msgsLast.Clear();
          lastMsgsClearTime = DateTime.Now;
        }

        foreach (var o in msgsLast) {
          if (ReferenceEquals(o.Message, msg) && o.SourceId == sourceId) {
            return;
          }
        }

        msgsLast.Add(new ScriptLogMessage(msg, sourceId));
      }


      if (msg is FastBroker.CoreRequestException failure && !string.IsNullOrEmpty(failure.DisplayDetail)) {
        log.Error(ProtectSecrets(WithLogSourceId(failure.ToString(), sourceId)));
        App.mainWindow?.ResultHandler(new ResultBean {
          Title = title ?? $"{IconFont.fastLogo} {DebugTitle()}",
          Info = failure + "\n\nCore:\n" + failure.DisplayDetail,
          IsPlainText = true, IsLaterDisplay = !isShow, Tag = tag
        });
        return;
      }
      ShowErr(I18n.Resolve(msg.ToString()), tag, title, isShow);
    }

    private static bool IsMax() {
      var isMax = false;

      if (maxLog == 0) {
        Runner.aThread = () => {
          Thread.Sleep(2000);
          maxLog = 10000;
          ShowErr(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "로그 개수 제한 도달:", ["en"] = "Log limit reached:", ["zh-CN"] = "打印日志数超:", ["zh-TW"] = "日誌數量已達上限:",
            ["es"] = "Límite de registros alcanzado:", ["ja"] = "ログ数の上限に達しました:",
            ["de"] = "Protokolllimit erreicht:", ["fr"] = "Limite des journaux atteinte:"
          }) + maxLog);
        };
      }

      if (maxLog-- < 0) {
        maxLog = -1;
        isMax = true;
      }

      return isMax;
    }


    public static void Show(object msg,
      [CallerFilePath] string fromFile = "",
      [CallerLineNumber] int fromLine = 0) {
      Show("", msg, null, false, fromFile, fromLine);
    }

    public static void Show(string title, object msg, string tag = null, bool isError = false,
      [CallerFilePath] string fromFile = "",
      [CallerLineNumber] int fromLine = 0) {
      title = I18n.Resolve(title) ?? "";
      msg = I18n.Resolve(msg.ToString());
      if(Regex.IsMatch(title, @"^\s*\d+\s*:\|\s*(\r?\n *\| )?")) {
        msg=title+msg;
        title = "";
      }
      if (!string.IsNullOrWhiteSpace(fromFile) && fromLine > 0 && !msg.ToString().Contains("__from__")) {
        msg = $"{msg}\n__from__{fromFile.Replace('\\', '/')}:{fromLine}__";
      }
      F.RunUIAsync(() => {
        var isMainWindowVisible = App.mainWindow.IsVisible;
        var isOpenFromCtrlC2Old = App.mainWindow.isOpenPassive;

        if (isMainWindowVisible) {
          App.mainWindow.isOpenPassive = false;
        }

        F.Show(title, msg.ToString(), true, tag, isError);
        if (isMainWindowVisible) {
          App.mainWindow.isOpenPassive = isOpenFromCtrlC2Old;
        }
      });
    }


    static List<string> errs = new();

    private static void ShowErr(string msg, string tag = null, string title = null, bool isShow = false) {
      // 不重复记录
      var shouldLog = false;
      var persistedMessage = WithLogSourceId(msg, CurrentLogSourceId());
      lock (logStateLock) {
        if (!errs.Contains(persistedMessage)) {
          errs.Add(persistedMessage);
          var max = 10;
          if (errs.Count > max) {
            for (int i = 0, n = errs.Count - max; i < n; i++) {
              errs.RemoveAt(0);
            }
          }
          shouldLog = true;
        }
      }
      if (shouldLog) log.Error(ProtectSecrets(persistedMessage));


      var locate = I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "위치로 이동", ["en"] = "Locate", ["zh-CN"] = "定位", ["zh-TW"] = "定位", ["es"] = "Localizar",
        ["ja"] = "場所を表示", ["de"] = "Suchen", ["fr"] = "Localiser"
      });
      msg = Regex.Replace(msg, @"\b(?<method>fast\.[a-zA-Z$_][a-zA-Z$0-9_]*\.[a-zA-Z$_][a-zA-Z$0-9_]*)(?=\()",
        "[//${method}//](@goto ${method})(" + locate + ")");

      // 启动阶段 mainWindow 还没有创建时，只记录日志，不尝试显示到窗口。
      if (App.mainWindow == null) return;

      App.mainWindow.ResultHandler(new ResultBean() {
        Title = title ?? $"{IconFont.fastLogo} {DebugTitle()}",
        Error = Regex.Replace("   " + msg, @"(\r?\n|\r(?!\n))", "\n   "),
        IsLaterDisplay = !isShow,
        Tag = tag,
      });
    }

    private static void ShowInfo(string msg, string tag = null, string title = null, bool isShow = false) {
      App.mainWindow.ResultHandler(new ResultBean() {
        Title = title ?? $"{IconFont.fastLogo} {DebugTitle()}",
        Info = title == ""?msg:Regex.Replace("   " + msg, @"(\r?\n|\r(?!\n))", "\n   "),
        IsLaterDisplay = !isShow,
        Tag = tag,
      });
    }

    /// <summary>Returns the localized default title used by visible diagnostics.</summary>
    private static string DebugTitle() {
      return I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "디버그 정보:", ["en"] = "Debug information:", ["zh-CN"] = "调试信息:", ["zh-TW"] = "偵錯資訊:",
        ["es"] = "Información de depuración:", ["ja"] = "デバッグ情報:",
        ["de"] = "Debuginformationen:", ["fr"] = "Informations de débogage :"
      });
    }


    public static void Fatal(string msg) {
      if (IsMax()) return;
      log.Fatal(ProtectSecrets(WithLogSourceId(msg, CurrentLogSourceId())));
      ShowErr(msg);
    }

    /// <summary>Replaces credentials in URLs, named values, command options, and authorization headers.</summary>
    private static string ProtectSecrets(string text) {
      foreach (var pattern in SecretPatterns) text = pattern.Replace(text, match =>
        match.Groups[1].Value + ProtectedSecret + (match.Groups.Count > 2 ? match.Groups[2].Value : ""));
      return text;
    }
  }
}
