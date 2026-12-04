using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using FastContracts;

namespace FastBroker {
  /// <summary>Retains bounded Core diagnostics for display without including them in logged exception text.</summary>
  public sealed class CoreRequestException : InvalidOperationException {
    public string DisplayDetail { get; }
    public string FailureOrigin { get; internal set; }

    /// <summary>Separates the ordinary failure summary from untrusted display-only diagnostics.</summary>
    public CoreRequestException(string message, string displayDetail) : base(message) {
      DisplayDetail = displayDetail;
    }
  }

  public static partial class CoreClient {
    /// <summary>Receives request-bound plain-text diagnostics; handlers must enqueue UI work without calling Core.</summary>
    public static event Action<CoreDiagnostic> DiagnosticReceived;

    /// <summary>Associates validated diagnostics with their original caller thread for bounded timing observers.</summary>
    public static event Action<CoreDiagnostic, int> DiagnosticReceivedForRequest;

    /// <summary>Receives fixed performance phases and numeric measurements; handlers must not call Core.</summary>
    public static event Action<string, long, long> PerformanceMeasured;

    /// <summary>Keeps optional timing observers from changing the result of an authorized request.</summary>
    private static void MeasurePerformance(string phase, long elapsedMilliseconds, long count = 1) {
      try { PerformanceMeasured?.Invoke(phase, Math.Max(0, elapsedMilliseconds), Math.Max(0, count)); }
      catch { }
    }

    /// <summary>Forwards validated diagnostics to the open display host.</summary>
    internal static void ReceiveDiagnostic(CoreDiagnostic diagnostic, int callerThreadId) {
      var warmTiming = traceCalls && diagnostic?.OnlyLog == true ? System.Text.RegularExpressions.Regex.Match(diagnostic.Message ?? "",
        @"\ACORE-CATALOG-WARM phase=(projection|aliases|delta|delta-projection|delta-aliases|flatten|resident);status=(begin|ok);elapsedMs=([0-9]{1,10});members=([0-9]{1,6});updates=([0-9]{1,6})(?:;cacheHits=([0-9]{1,19});cacheMisses=([0-9]{1,19});cacheEntries=([0-9]{1,5});cacheCharacters=([0-9]{1,8});cacheValues=([0-9]{1,6}))?\z") : null;
      if (warmTiming?.Success == true) {
        if (System.Threading.Interlocked.Increment(ref callTraceRecords) <= 8192) {
          Console.Error.WriteLine(diagnostic.Message);
          if (warmTiming.Groups[2].Value == "ok")
            MeasurePerformance("startup-catalog-" + warmTiming.Groups[1].Value,
              long.Parse(warmTiming.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture),
              long.Parse(warmTiming.Groups[5].Value, System.Globalization.CultureInfo.InvariantCulture));
        }
      } else DiagnosticReceived?.Invoke(diagnostic);
      try { DiagnosticReceivedForRequest?.Invoke(diagnostic, callerThreadId); }
      catch { }
    }

    private static readonly object Gate = new object();
    private static readonly object OcrGate = new object();
    private static readonly object RenderGate = new object();
    private static readonly object LayoutGate = new object();
    private static readonly object InputGate = new object();
    private static readonly object ImageShutdownGate = new object();
    private static readonly System.Threading.SemaphoreSlim ImageSlots =
      new System.Threading.SemaphoreSlim(ProtocolFrame.ImageConcurrency, ProtocolFrame.ImageConcurrency);
    private static readonly object CatalogBuildGate = new object();
    // Gate owns creation/replay; only its fully verified session is published to independent callers.
    private static CoreSession renderReadySession;
    private static int stoppingRendering;
    private static readonly byte[] RenderLaneCapability = System.Text.Encoding.ASCII.GetBytes("request-lanes/3");
    private static CoreSession session;
    private static CoreDesktop desktop;
    private static string profileName;
    private static string root;
    private static string resolvedTempRoot;
    private static string japaneseSearchRoot;
    private static FileStream japaneseSearchLease;
    private static bool japaneseSearchEnabled;
    private static bool japaneseSearchGrantAttempted;
    private static readonly string[] JapaneseSearchCacheRequiredFiles = {
      "FastGoTo.Japanese.Kuromoji.dll", "THIRD-PARTY-NOTICES.txt", "japanese-search.zip",
      "release.json", "release.sig"
    };
    private static readonly HashSet<string> JapaneseSearchCacheFiles = new HashSet<string>(
      JapaneseSearchCacheRequiredFiles.Concat(new[] { "japanese-search.lock" }), StringComparer.OrdinalIgnoreCase);
    private static bool cleanupFailed;
    private static readonly bool traceCalls = Environment.GetEnvironmentVariable("FAST_CORE_TIMING") == "1";
    private static readonly Stopwatch callClock = Stopwatch.StartNew();
    private static int callTraceRecords;

    /// <summary>Prepares the normal singleton or one exact test-run Core identity before WPF startup.</summary>
    public static void PrepareDesktop(string testRunId = null) {
      lock (Gate) {
        if (desktop != null) throw new InvalidOperationException("Core desktop is already prepared.");
        if (testRunId == null) {
          profileName = "FastGoTo.Core";
          desktop = CoreSandbox.PrepareNormalDesktop();
        } else {
          Guid runId;
          if (!Guid.TryParseExact(testRunId, "N", out runId))
            throw new ArgumentException("Invalid test run ID", "testRunId");
          profileName = "FastGoTo.Core.Test." + runId.ToString("N");
          desktop = CoreSandbox.PrepareDesktop(profileName);
        }
      }
    }

    /// <summary>Prepares one GUID-scoped recovery-test profile with an explicit create-or-reopen requirement.</summary>
    public static void PrepareRecoveryTestDesktop(string testRunId, bool createNew) {
      if (!Guid.TryParseExact(testRunId, "N", out var runId))
        throw new ArgumentException("Invalid test run ID", nameof(testRunId));
      lock (Gate) {
        if (desktop != null) throw new InvalidOperationException("Core desktop is already prepared.");
        profileName = "FastGoTo.Core.Test." + runId.ToString("N");
        desktop = CoreSandbox.PrepareRecoveryTestDesktop(profileName, createNew);
      }
    }

    /// <summary>Configures the dedicated, reviewed Core asset directory before any Core request.</summary>
    public static void Initialize(string assetRoot, string applicationTempRoot = null, string japaneseSearchRoot = null) {
      lock (Gate) {
        if (session != null) throw new InvalidOperationException("Core is already running.");
        if (japaneseSearchLease != null || japaneseSearchGrantAttempted)
          throw new InvalidOperationException("Japanese search is already enabled or is being cleaned up.");
        if (desktop == null) throw new InvalidOperationException("Core desktop must be prepared before WPF startup.");
        root = Path.GetFullPath(assetRoot);
        resolvedTempRoot = applicationTempRoot;
        CoreClient.japaneseSearchRoot = string.IsNullOrWhiteSpace(japaneseSearchRoot)
          ? null : NormalizeJapaneseSearchRoot(japaneseSearchRoot);
        japaneseSearchEnabled = false;
        japaneseSearchGrantAttempted = false;
        cleanupFailed = false;
        stoppingCatalogWarmups = false;
        System.Threading.Volatile.Write(ref stoppingRendering, 0);
      }
    }

    /// <summary>Enables the preconfigured verified Japanese cache for the current Core AppContainer.</summary>
    public static void EnableJapaneseSearch() {
      lock (Gate) {
        if (japaneseSearchEnabled) return;
        if (root == null || desktop == null || japaneseSearchRoot == null)
          throw new InvalidOperationException("Japanese search cache was not configured before Core startup.");
        string cacheRoot = SecureAssets.ValidateRoot(japaneseSearchRoot);
        string assetRoot = CoreDeployment.ValidateRuntimeRoot(root);
        if (cacheRoot.Equals(assetRoot, StringComparison.OrdinalIgnoreCase) ||
            cacheRoot.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            assetRoot.StartsWith(cacheRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
          throw new InvalidDataException("Japanese search cache must be separate from the Core package.");
        ValidateJapaneseSearchCache(cacheRoot);

        string assemblyPath = Path.Combine(cacheRoot, "FastGoTo.Japanese.Kuromoji.dll");
        var lease = new FileStream(assemblyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try {
          japaneseSearchGrantAttempted = true;
          SecureAssets.GrantReadOnly(cacheRoot, desktop.Sid);
          japaneseSearchLease = lease;
          japaneseSearchEnabled = true;
        } catch {
          lease.Dispose();
          try {
            SecureAssets.RevokeReadOnly(cacheRoot, desktop.Sid);
            japaneseSearchGrantAttempted = false;
          } catch { }
          throw;
        }
      }
    }

    /// <summary>Validates the exact ready package contents before granting its directory to Core.</summary>
    private static void ValidateJapaneseSearchCache(string cacheRoot) {
      var entries = Directory.GetFileSystemEntries(cacheRoot);
      var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var entry in entries) {
        if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0 || Directory.Exists(entry))
          throw new InvalidDataException("Japanese search cache contains a redirected or unexpected entry.");
        string name = Path.GetFileName(entry);
        if (!JapaneseSearchCacheFiles.Contains(name) || !names.Add(name))
          throw new InvalidDataException("Japanese search cache contains an unexpected entry.");
      }
      if (JapaneseSearchCacheRequiredFiles.Any(name => !names.Contains(name)))
        throw new InvalidDataException("Japanese search cache is incomplete.");
    }

    /// <summary>Normalizes a configured cache path without requiring the future version directory to exist.</summary>
    private static string NormalizeJapaneseSearchRoot(string path) {
      string fullPath = Path.GetFullPath(path);
      string volumeRoot = Path.GetPathRoot(fullPath);
      while (fullPath.Length > volumeRoot.Length &&
          (fullPath[fullPath.Length - 1] == Path.DirectorySeparatorChar ||
           fullPath[fullPath.Length - 1] == Path.AltDirectorySeparatorChar))
        fullPath = fullPath.Substring(0, fullPath.Length - 1);
      return fullPath;
    }

    /// <summary>Evaluates caller-owned condition headers, returning no executable text or new actions.</summary>
    public static CommandConditionResponse EvaluateCommandConditions(CommandConditionRequest request) {
      if (request == null || request.Validate(out _) != CommandConditionError.None)
        throw new ArgumentException("Invalid command conditions.", nameof(request));
      var response =
        Call<CommandConditionRequest, CommandConditionResponse>(ProtocolOperation.CommandConditions, request);
      if (response == null || !response.Validate(request))
        throw new InvalidDataException("Invalid Core condition results.");
      return response;
    }

    /// <summary>Requests only a bounded registration or command-selection decision.</summary>
    public static HotkeyResponse Hotkeys(HotkeyRequest request) {
      if (request == null) throw new ArgumentNullException(nameof(request));
      if (request.Trigger < 0) {
        var registration = CallIndependent<HotkeyRequest, HotkeyResponse>(ProtocolOperation.HotkeyDecision, request);
        if (registration == null || registration.License != null || registration.Command != -1)
          throw new InvalidDataException("Invalid Core hotkey registration result.");
        return registration;
      }
      if (request.Rules == null || request.Trigger >= request.Rules.Length ||
          request.Rules[request.Trigger]?.Groups == null || request.CommandTokens == null ||
          request.CommandTokens.Length > 16384 || request.CommandTokens.Any(token => token <= 0))
        throw new ArgumentException("Invalid triggered hotkey request.", nameof(request));
      return WithLicense(context => {
        request.License = context;
        var response = Call<HotkeyRequest, HotkeyResponse>(ProtocolOperation.HotkeyDecision, request);
        if (response?.Register == null || response.Unregister == null ||
            response.Register.Length > request.Rules.Length || response.Unregister.Length > request.Rules.Length ||
            response.Register.Distinct().Count() != response.Register.Length ||
            response.Unregister.Distinct().Count() != response.Unregister.Length ||
            response.Register.Concat(response.Unregister).Any(id => id < 0 || id >= request.Rules.Length) ||
            response.Command < -1 || response.Command >= request.CommandTokens.Length ||
            response.License == null || !response.License.Validate(LicenseSessionOperation.Inspect, context.ConfigurationHash))
          throw new InvalidDataException("Invalid Core hotkey decision.");
        if (!response.License.AllowsExecution()) {
          if (response.Command != -1 || response.Register.Length != 0 || response.Unregister.Length != 0)
            throw new InvalidDataException("Invalid denied hotkey result.");
        } else if (response.Command >= 0 && (request.Disabled ||
            !request.Rules[request.Trigger].Groups.Any(group => group != null &&
              (group.Process == "*" || group.Process == request.Process ||
               group.Process == "idea64" && (request.Process == "clion64" || request.Process == "studio64")) &&
              group.EligibleCommands != null && group.EligibleCommands.Contains(response.Command))))
          throw new InvalidDataException("Core selected an unauthorized hotkey command.");
        return response;
      }, response => response.License);
    }

    /// <summary>Runs an explicit stateless catalog for isolated legacy callers; retains no host snapshot.</summary>
    public static SearchResponse Search(SearchRequest request) {
      if (request == null || !SearchLocaleRules.IsValid(request.SearchLocale, request.SearchRuleVersion) ||
          request.Commands == null || request.Commands.Count > 100000)
        throw new ArgumentException("Missing or oversized search catalog.");
      return WithLicense(context => {
        request.License = context;
        var response = Call<SearchRequest, SearchResponse>(ProtocolOperation.Search, request);
        var tokens = new HashSet<int>(request.Commands.Select(command => command.Token));
        ValidateSearchResponse(request, response, tokens, false);
        return response;
      }, response => response.License);
    }

    /// <summary>Accepts only source-bound results and a bounded license outcome before opaque state is persisted.</summary>
    private static void ValidateSearchResponse(SearchRequest request, SearchResponse response, HashSet<int> tokens, bool syncOnly) {
      if (response?.Results == null || response.Results.Count > 200000 ||
          response.Results.Any(result => result == null || !tokens.Contains(result.Token)))
        throw new InvalidDataException("Invalid Core command search results.");
      if (syncOnly) {
        if (response.License != null || response.Results.Count != 0)
          throw new InvalidDataException("Invalid Core catalog synchronization result.");
      } else if (response.License == null ||
          !response.License.Validate(LicenseSessionOperation.Inspect, request.License?.ConfigurationHash) ||
          !response.License.AllowsExecution() && response.Results.Count != 0)
        throw new InvalidDataException("Invalid Core search license result.");
    }

    /// <summary>Requests geometry for the broker's own command window.</summary>
    public static LayoutState Layout(LayoutState request) {
      if (request == null || request.Operation < LayoutOperation.Place ||
          request.Operation > LayoutOperation.DefaultWindowScale ||
          request.Dpi > 10000 || request.SystemScale <= 0 || request.Ratio <= 0 ||
          !ValidLayoutNumbers(request) || !ValidLayoutRect(request.Target) || !ValidLayoutRect(request.Own) ||
          !ValidLayoutRect(request.Screen) || !ValidLayoutRect(request.LastScreen) ||
          !ValidLayoutRect(request.CurrentScreen) ||
          !ValidResultHeights(request.ResultHeights) ||
          ((request.Operation == LayoutOperation.ResizeResults || request.Operation == LayoutOperation.ToggleResults) &&
           request.ResultHeights == null) ||
          (request.Operation == LayoutOperation.Scale && request.ManualScale <= 0) ||
          (request.Operation == LayoutOperation.FixedWindowScale &&
           (request.DesignWidth <= 0 || request.DesignHeight <= 0)) ||
          (request.Operation == LayoutOperation.SettingsWindowHeight &&
           (request.CurrentScreen.Bottom <= request.CurrentScreen.Top || request.DesignHeight <= 0)) ||
          (request.Operation == LayoutOperation.NoteEditorSize &&
           (request.CurrentScreen.Bottom <= request.CurrentScreen.Top || request.DesignWidth <= 0 ||
            request.DesignHeight <= 0 || request.PanelActualHeight < 0 || request.PanelActualHeight > request.DesignHeight)) ||
          (request.Operation == LayoutOperation.FitWindowPane &&
           (request.CurrentScreen.Right <= request.CurrentScreen.Left ||
            request.CurrentScreen.Bottom <= request.CurrentScreen.Top ||
            request.DesignWidth <= 0 || request.DesignHeight <= 0 || request.GridWidth < 0)) ||
          (request.Operation == LayoutOperation.AdjustManualScale &&
           (request.MinimumScale <= 0 || request.MaximumScale < request.MinimumScale)))
        throw new ArgumentException("Invalid layout measurements.", nameof(request));
      var response = CallIndependent<LayoutState, LayoutState>(ProtocolOperation.WindowLayout, request);
      if (response == null || response.Operation != request.Operation || response.Action < 0 || response.Action > 3 ||
          response.Dpi > 10000 || !ValidLayoutNumbers(response) || !ValidResultHeights(response.ResultHeights) ||
          response.MaxHeight < 0 ||
          !KnownTarget(response.Target, request) ||
          !KnownRectangle(response.LastScreen, request.LastScreen, request.Screen) ||
          !KnownRectangle(response.CurrentScreen, request.CurrentScreen, request.Screen) ||
          response.MouseX != 0 && response.MouseX != request.MouseX ||
          new[] { response.MinLeft, response.MinTop, response.MaxRight, response.MaxBottom }
            .Any(value => value < -10000000 || value > 10000000) ||
          response.SystemScale <= 0 || response.Ratio <= 0 ||
          (response.ApplyResultHeight && response.ResultMaxHeight < 0) ||
          (request.Operation == LayoutOperation.Place && response.Action == 3 && response.ResultMaxHeight < 0) ||
          (request.Operation == LayoutOperation.ToggleResults && response.ResultMaxHeight < 0) ||
          (request.Operation == LayoutOperation.ConstrainedResultHeight && response.ResultMaxHeight < 0) ||
          (request.Operation != LayoutOperation.Place && response.Action != 0) ||
          (response.ApplyScale && request.Operation != LayoutOperation.Scale) ||
          (response.ApplyResultHeight && request.Operation != LayoutOperation.FinishPlacement &&
           request.Operation != LayoutOperation.ResizeResults) ||
          (response.MoveToMouseAnchor && request.Operation != LayoutOperation.AnchorResults) ||
          (response.ResetLimits && request.Operation != LayoutOperation.ToggleResults) ||
          (response.ApplyPreliminaryTop && request.Operation != LayoutOperation.FinishPlacement) ||
          (request.Operation == LayoutOperation.Scale && response.ApplyScale && response.ScaledWidth <= 0) ||
          (request.Operation == LayoutOperation.DefaultWindowScale && (response.Ratio < 0.5 || response.Ratio > 1)) ||
          (request.Operation == LayoutOperation.FixedWindowScale &&
           (response.ScaledWidth <= 0 || response.ScaledHeight <= 0)) ||
          (request.Operation == LayoutOperation.SettingsWindowHeight &&
           (response.ScaledHeight <= 0 || response.ResultMinHeight <= 0 ||
            response.ResultMinHeight > response.ScaledHeight ||
            response.ScaledHeight * request.SystemScale > request.CurrentScreen.Bottom - request.CurrentScreen.Top)) ||
          (request.Operation == LayoutOperation.NoteEditorSize &&
           (response.ScaledWidth <= 0 || response.ScaledHeight <= 0 || response.ResultMaxHeight < 0 ||
            response.DesignHeight <= 0 || response.DesignHeight > request.DesignHeight ||
            response.ResultMaxHeight > request.PanelActualHeight ||
            response.ScaledHeight * request.SystemScale > request.CurrentScreen.Bottom - request.CurrentScreen.Top ||
            response.ScaledHeight > request.DesignHeight * request.Ratio / request.SystemScale)) ||
          (request.Operation == LayoutOperation.FitWindowPane && !ValidWindowPane(response, request)) ||
          (request.Operation == LayoutOperation.MinimumHeight && response.ResultMinHeight < 0) ||
          (request.Operation == LayoutOperation.AdjustManualScale &&
           (response.ManualScale < request.MinimumScale || response.ManualScale > request.MaximumScale)))
        throw new InvalidDataException("Invalid Core geometry.");
      return response;
    }

    /// <summary>Bounds pane dimensions and the resulting physical window to the caller's work area.</summary>
    private static bool ValidWindowPane(LayoutState response, LayoutState request) {
      var area = request.CurrentScreen;
      var left = request.Own.Left + (response.WindowLeft - request.WindowLeft) * request.SystemScale;
      var top = request.Own.Top + (response.WindowTop - request.WindowTop) * request.SystemScale;
      const double tolerance = 0.001;
      return response.DesignWidth > 0 && response.DesignWidth <= request.DesignWidth &&
        response.GridWidth >= 0 && response.GridWidth <= request.GridWidth &&
        response.ScaledWidth > 0 && response.ScaledHeight > 0 && response.ScaledHeight <= request.DesignHeight &&
        Math.Abs(response.ScaledWidth - response.DesignWidth - response.GridWidth) <= tolerance &&
        left >= area.Left - tolerance && top >= area.Top - tolerance &&
        left + response.ScaledWidth * request.SystemScale <= area.Right + tolerance &&
        top + response.ScaledHeight * request.SystemScale <= area.Bottom + tolerance;
    }

    /// <summary>Checks every numeric window measurement before and after the restricted call.</summary>
    private static bool ValidLayoutNumbers(LayoutState value) {
      return new[] {
        value.InputHeight, value.Left, value.Top, value.WindowLeft, value.WindowTop,
        value.PreliminaryWindowTop, value.FinalWindowTop, value.ActualWidth, value.ActualHeight,
        value.SurfaceMarginTop, value.MaxHeight, value.LimitLeft, value.LimitTop,
        value.Ratio, value.ManualScale, value.MinimumScale, value.MaximumScale,
        value.SystemScale, value.DesignWidth, value.DesignHeight,
        value.GridWidth, value.ScaledWidth, value.ScaledHeight, value.InputPanelHeight,
        value.CommandsHeight, value.BorderHeight, value.ResultHeight, value.ResultMaxHeight,
        value.ResultMinHeight, value.PanelMinHeight, value.PanelActualHeight,
        value.PreviousResultMaxHeight, value.MouseAnchorTop, value.MouseAnchorLeft
      }.All(number => !double.IsNaN(number) && !double.IsInfinity(number) && Math.Abs(number) <= 10000000);
    }

    /// <summary>Bounds measured result heights without carrying result text across the boundary.</summary>
    private static bool ValidResultHeights(double[] heights) {
      return heights == null || heights.Length <= 100000 && heights.All(height =>
        !double.IsNaN(height) && !double.IsInfinity(height) && height >= 0 && height <= 10000000);
    }

    /// <summary>Limits native rectangles carried in layout messages.</summary>
    private static bool ValidLayoutRect(LayoutRect value) {
      return new[] { value.Left, value.Top, value.Right, value.Bottom }
        .All(number => number >= -10000000 && number <= 10000000);
    }

    /// <summary>Allows the supplied target, monitor, or the exact requested target reflection.</summary>
    private static bool KnownTarget(LayoutRect value, LayoutState request) {
      if (KnownRectangle(value, request.Target, request.Screen)) return true;
      if (!request.MirrorTarget || request.Operation != LayoutOperation.Place) return false;
      var reflected = request.Target;
      reflected.Right = request.Target.Left;
      reflected.Left = request.Target.Left - (request.Target.Right - request.Target.Left);
      return value.Equals(reflected);
    }

    /// <summary>Allows only rectangles supplied by this broker snapshot.</summary>
    private static bool KnownRectangle(LayoutRect value, LayoutRect original, LayoutRect screen) {
      return value.Equals(original) || value.Equals(screen);
    }

    /// <summary>Runs a request on the only inherited Core channel; failure invalidates the session.</summary>
    internal static TResponse Call<TRequest, TResponse>(ProtocolOperation operation, TRequest request) {
      if (operation == ProtocolOperation.CommandConditions || operation == ProtocolOperation.ExecutionPreparation ||
          operation == ProtocolOperation.TemplateSelection || operation == ProtocolOperation.InputPositions ||
          operation == ProtocolOperation.InputSteps)
        return CallIndependent<TRequest, TResponse>(operation, request);
      return CallCore<TRequest, TResponse>(operation, request);
    }

    /// <summary>Runs reviewed independent work without taking the stateful decision gate after startup.</summary>
    private static TResponse CallIndependent<TRequest, TResponse>(ProtocolOperation operation, TRequest request,
        SharedImageTransfer[] images = null, int timeout = 5000, Func<CoreSession, byte[], byte[]> admittedCall = null) {
      object laneGate;
      switch (operation) {
        case ProtocolOperation.WindowLayout: laneGate = LayoutGate; break;
        case ProtocolOperation.Markdown: laneGate = RenderGate; break;
        case ProtocolOperation.Ocr: laneGate = OcrGate; break;
        // MatchImage reserves a permit before allocating shared sections.
        case ProtocolOperation.ImageRecognition: laneGate = null; break;
        case ProtocolOperation.CommandConditions:
        case ProtocolOperation.ExecutionPreparation:
        case ProtocolOperation.TemplateSelection:
        case ProtocolOperation.InputPositions:
        case ProtocolOperation.InputSteps: laneGate = InputGate; break;
        case ProtocolOperation.HotkeyDecision:
          if (!(request is HotkeyRequest hotkey) || hotkey.Trigger >= 0)
            throw new ArgumentException("Only hotkey registration is independent.", nameof(request));
          laneGate = InputGate;
          break;
        default: throw new ArgumentException("Invalid independent operation.", nameof(operation));
      }
      if (laneGate != null && !System.Threading.Monitor.TryEnter(laneGate, timeout))
        throw new CoreRequestException("Core lane admission timed out; no request was sent.", null);
      CoreSession active = null;
      Exception encodingError = null;
      try {
        if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
          throw new InvalidOperationException("Core is stopping.");
        active = System.Threading.Volatile.Read(ref renderReadySession);
        if (active == null || active.IsClosed || !ReferenceEquals(active, System.Threading.Volatile.Read(ref session))) {
          // Cold startup/recovery only. A ready session never takes the ordinary RPC Gate.
          lock (Gate) {
            if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
              throw new InvalidOperationException("Core is stopping.");
            if (root == null || desktop == null)
              throw new InvalidOperationException("Core assets and desktop are not configured.");
            if (session != null && session.IsClosed) session = null;
            if (session == null) StartSession();
            active = System.Threading.Volatile.Read(ref renderReadySession);
            if (active == null || !ReferenceEquals(active, session) || active.IsClosed)
              throw new InvalidOperationException("Core request lane is not ready.");
          }
        }
        if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
          throw new InvalidOperationException("Core is stopping.");
        var timer = traceCalls || PerformanceMeasured != null ? Stopwatch.StartNew() : null;
        try {
          if (images != null) foreach (var transfer in images) transfer.Share(active);
          byte[] payload;
          try { payload = ContractJson.Encode(request); }
          catch (Exception error) { encodingError = error; throw; }
          TraceCoreCall(operation, "lane-request-begin", 0);
          var reply = admittedCall == null ? active.Call(operation, payload, timeout) : admittedCall(active, payload);
          MeasureCallStage(operation, "lane-request", timer);
          var response = ContractJson.Decode<TResponse>(reply);
          if (active.IsClosed || !ReferenceEquals(active, System.Threading.Volatile.Read(ref session)) ||
              System.Threading.Volatile.Read(ref stoppingRendering) != 0)
            throw new InvalidOperationException("Core session changed before reply completion.");
          return response;
        } finally {
          if (images != null) foreach (var transfer in images) transfer.Revoke();
        }
      } catch (LicenseAccessException) { throw; }
      catch (Exception error) {
        // A shared-session failure still fails all its calls; never dispose a newer global session.
        if (!ReferenceEquals(error, encodingError) && active != null) {
          System.Threading.Interlocked.CompareExchange(ref renderReadySession, null, active);
          active.Dispose();
          if (!active.ScratchCleaned) cleanupFailed = true;
        }
        var message = ReferenceEquals(error, encodingError)
          ? "The restricted Core independent request could not be encoded. type=" + error.GetType().Name
          : "The restricted Core independent request failed; its shared session was closed. type=" + error.GetType().Name;
        if (error is CoreRequestException failure) throw new CoreRequestException(message, failure.DisplayDetail);
        var origin = error.TargetSite;
        throw new CoreRequestException(message, null) {
          FailureOrigin = error.GetType().Name + " at " + origin?.DeclaringType?.Name + "." + origin?.Name
        };
      } finally { if (laneGate != null) System.Threading.Monitor.Exit(laneGate); }
    }

    /// <summary>Serializes decision or image requests and revokes every transferred section on completion.</summary>
    private static TResponse CallCore<TRequest, TResponse>(ProtocolOperation operation, TRequest request,
      SharedImageTransfer[] images = null, int timeoutMilliseconds = 5000, bool measureSearch = false,
      CoreSession requiredSession = null) {
      var callTimer = traceCalls || PerformanceMeasured != null && (operation == ProtocolOperation.ProtectedData ||
        operation == ProtocolOperation.LicenseSession) ? Stopwatch.StartNew() : null;
      TraceCoreCall(operation, "begin", 0);
      if (traceCalls && request is CommandCatalogRequest catalog &&
          new[] { "capabilities", "put", "putBatch", "get", "remove", "search", "childNamesSync", "childNames" }.Contains(catalog.Operation))
        TraceCoreCall(operation, "catalog-" + catalog.Operation, 0);
      lock (Gate) {
        MeasureCallStage(operation, "gate", callTimer);
        if (root == null || desktop == null)
          throw new InvalidOperationException("Core assets and desktop are not configured.");
        string stage = "encode";
        int payloadBytes = 0;
        CoreSession active = requiredSession ?? session;
        Exception encodingError = null;
        try {
          try {
            if (images != null) {
              stage = "start";
              if (session != null && session.IsClosed) session = null;
              if (session == null) StartSession();
              MeasureCallStage(operation, stage, callTimer);
              stage = "share-image";
              active = session;
              foreach (var transfer in images) transfer.Share(active);
              MeasureCallStage(operation, stage, callTimer);
            }

            stage = "encode";
            var timer = measureSearch ? Stopwatch.StartNew() : null;
            byte[] payload;
            try { payload = ContractJson.Encode(request); }
            catch (Exception error) { encodingError = error; throw; }
            payloadBytes = payload.Length;
            if (timer != null) MeasurePerformance("search-ipc-encode", timer.ElapsedMilliseconds);
            MeasureCallStage(operation, stage, callTimer);
            stage = "start";
            if (requiredSession != null) {
              if (active.IsClosed || !ReferenceEquals(active, session))
                throw new InvalidOperationException("The required Core session closed before dispatch.");
            } else if (images == null) {
              if (session != null && session.IsClosed) session = null;
              if (session == null) StartSession();
              active = session;
            } else if (active == null || active.IsClosed || !ReferenceEquals(active, session)) {
              // Shared image handles belong to exactly the process that received them.
              throw new InvalidOperationException("Core image session closed before dispatch.");
            }
            MeasureCallStage(operation, stage, callTimer);
            stage = "request";
            TraceCoreCall(operation, "request-begin", 0);
            timer?.Restart();
            var reply = active.Call(operation, payload, timeoutMilliseconds);
            if (timer != null) MeasurePerformance("search-ipc-roundtrip", timer.ElapsedMilliseconds);
            MeasureCallStage(operation, stage, callTimer);
            stage = "decode";
            timer?.Restart();
            var result = ContractJson.Decode<TResponse>(reply);
            if (timer != null) MeasurePerformance("search-ipc-decode", timer.ElapsedMilliseconds);
            MeasureCallStage(operation, stage, callTimer);
            return result;
          }
          finally {
            if (images != null)
              foreach (var transfer in images)
                transfer.Revoke();
          }
        }
        catch (Exception error) {
          MeasureCallStage(operation, stage, callTimer, false);
          var native = error as Win32Exception;
          var search = request as SearchRequest;
          var diagnostic = "operation=" + operation + ";stage=" + stage + ";type=" + error.GetType().Name +
                           ";win32=" + (native == null ? 0 : native.NativeErrorCode) + ";bytes=" + payloadBytes +
                           ";commands=" + (search == null || search.Commands == null ? 0 : search.Commands.Count);
          Console.Error.WriteLine("CORE_FAILURE " + diagnostic);
          if (!ReferenceEquals(error, encodingError) && active != null) {
            System.Threading.Interlocked.CompareExchange(ref renderReadySession, null, active);
            active.Dispose();
            if (!active.ScratchCleaned) cleanupFailed = true;
            if (ReferenceEquals(session, active)) session = null;
          }
          MeasureCallStage(operation, "close", callTimer);
          // Deserializer exception text may contain attacker-controlled Core bytes.
          var message = (ReferenceEquals(error, encodingError)
            ? "The restricted Core request could not be encoded. "
            : "The restricted Core request failed; its session was closed. ") + diagnostic;
          if (error is CoreRequestException failure) throw new CoreRequestException(message, failure.DisplayDetail);
          throw new CoreRequestException(message, null);
        }
      }
    }

    /// <summary>Reports only a fixed operation/stage and outcome; timing observers cannot change request handling.</summary>
    private static void MeasureCallStage(ProtocolOperation operation, string stage, Stopwatch timer, bool succeeded = true) {
      if (timer == null) return;
      MeasurePerformance("core-" + stage + "-" + operation, timer.ElapsedMilliseconds, succeeded ? 1 : 0);
      TraceCoreCall(operation, stage, timer.ElapsedMilliseconds, succeeded);
      timer.Restart();
    }

    /// <summary>Bounds opt-in contention diagnostics to fixed operation/stage identifiers and numeric timing.</summary>
    private static void TraceCoreCall(ProtocolOperation operation, string stage, long elapsedMilliseconds, bool succeeded = true) {
      if (!traceCalls) return;
      if (succeeded && elapsedMilliseconds < 20 && operation != ProtocolOperation.ProtectedData &&
          operation != ProtocolOperation.LicenseSession && stage != "catalog-search" &&
          stage != "recovery-begin" && stage != "recovery" && stage != "prepare-begin" && stage != "prepare" &&
          stage != "warm-begin" && stage != "warm") return;
      if (System.Threading.Interlocked.Increment(ref callTraceRecords) > 8192) return;
      try {
        Console.Error.WriteLine("CORE-CALL operation=" + operation + ";phase=" + stage +
          ";thread=" + System.Threading.Thread.CurrentThread.ManagedThreadId + ";sinceStartMs=" + callClock.ElapsedMilliseconds +
          ";elapsedMs=" + Math.Max(0, elapsedMilliseconds) + ";status=" + (succeeded ? "ok" : "failed"));
      } catch { }
    }

    /// <summary>Starts the restricted Core and restores successful authorized dictionary changes.</summary>
    private static void StartSession() {
      System.Threading.Volatile.Write(ref renderReadySession, null);
      if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
        throw new InvalidOperationException("Core is stopping.");
      var timer = Stopwatch.StartNew();
      try {
        session = CoreSandbox.Start(Path.Combine(root, "FastGoToCore.exe"), root, profileName,
          resolvedTempRoot, desktop, japaneseSearchRoot);
      } finally {
        MeasurePerformance("startup-core-sandbox", timer.ElapsedMilliseconds);
      }
      try {
        timer.Restart();
        try {
          var lane = session.Call(ProtocolOperation.Ping, RenderLaneCapability, 5000);
          if (lane == null || lane.Length != RenderLaneCapability.Length + 1 || lane[0] != ProtocolFrame.Version ||
              !lane.Skip(1).SequenceEqual(RenderLaneCapability))
            throw new InvalidDataException("Core request lane capability unavailable.");
          var capability = ContractJson.Decode<CommandCatalogResponse>(session.Call(ProtocolOperation.CommandCatalog,
            ContractJson.Encode(new CommandCatalogRequest { Operation = "capabilities" }), 5000));
          if (capability?.Applied != true || capability.PreparedCatalogVersion != 3) throw new InvalidDataException("Catalog capability unavailable.");
        } catch {
          throw new CoreRequestException("Core package startup/compatibility check failed.",
            "Host/Core package mismatch or startup failure. Install matching Host/Core packages with request-lanes/3 and catalog warmup 3 support; no fallback was used.");
        } finally {
          MeasurePerformance("startup-core-capability", timer.ElapsedMilliseconds);
        }
        timer.Restart();
        try { ReplayPinyinMutations(); }
        finally { MeasurePerformance("startup-core-pinyin", timer.ElapsedMilliseconds); }
        if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
          throw new InvalidOperationException("Core is stopping.");
        System.Threading.Volatile.Write(ref renderReadySession, session);
      } catch {
        System.Threading.Volatile.Write(ref renderReadySession, null);
        session.Dispose();
        if (!session.ScratchCleaned) cleanupFailed = true;
        session = null;
        throw;
      }
    }

    /// <summary>Reserves the OCR lane before local capture/decoding; dispose on the same thread, without awaiting.</summary>
    public static IDisposable ReserveOcr() {
      return new OcrReservation();
    }

    /// <summary>Extends the reentrant OCR gate across caller-owned image acquisition.</summary>
    private sealed class OcrReservation : IDisposable {
      private bool released;

      /// <summary>Waits for recognition capacity before the caller allocates image pixels.</summary>
      public OcrReservation() {
        if (!System.Threading.Monitor.TryEnter(OcrGate, 60000))
          throw new CoreRequestException("Core OCR admission timed out; no image was acquired.", null);
        if (System.Threading.Volatile.Read(ref stoppingRendering) != 0) {
          System.Threading.Monitor.Exit(OcrGate);
          throw new InvalidOperationException("Core is stopping.");
        }
      }

      /// <summary>Returns recognition capacity once, including acquisition failures.</summary>
      public void Dispose() {
        if (released) return;
        System.Threading.Monitor.Exit(OcrGate);
        released = true;
      }
    }

    /// <summary>Recognizes only the supplied authorized bitmap through a temporary read-only image section.</summary>
    public static OcrResponse Ocr(Bitmap image, int scalePercent) {
      return Ocr(image, scalePercent, 0, 0);
    }

    /// <summary>Supplies measured monitor dimensions for bounded parallel screen OCR inside Core.</summary>
    public static OcrResponse Ocr(Bitmap image, int scalePercent, int screenWidth, int screenHeight) {
      if (scalePercent <= 0 || scalePercent > 1000) throw new ArgumentOutOfRangeException(nameof(scalePercent));
      if (screenWidth < 0 || screenWidth > 12000 || screenHeight < 0 || screenHeight > 12000 ||
          (screenWidth == 0) != (screenHeight == 0)) throw new ArgumentOutOfRangeException(nameof(screenWidth));
      lock (OcrGate) {
        using (var transfer = new SharedImageTransfer(image)) {
          var result = CallVision<OcrRequest, OcrResponse>(ProtocolOperation.Ocr,
            new OcrRequest { Image = transfer.Buffer, ScalePercent = scalePercent,
              ScreenWidth = screenWidth, ScreenHeight = screenHeight }, new[] { transfer });
          if (result?.Boxes == null || result.Boxes.Length > 10000 || result.Boxes.Any(box => box == null ||
                !ValidBox(box.X, box.Y, box.Width, box.Height, image) || box.Text == null || box.Text.Length > 65536 ||
                float.IsNaN(box.Score) || float.IsInfinity(box.Score) || box.Score < 0 || box.Score > 1) ||
              result.Boxes.Sum(box => (long)box.Text.Length) > 2000000)
            throw new InvalidDataException("Invalid Core OCR result.");
          return result;
        }
      }
    }

    /// <summary>Matches only supplied screen/template pixels without granting capture or file access to Core.</summary>
    public static ImageRecognitionResponse MatchImage(Bitmap screen, Bitmap template, ImageRecognitionMode mode,
      bool withColor) {
      if (!Enum.IsDefined(typeof(ImageRecognitionMode), mode)) throw new ArgumentOutOfRangeException(nameof(mode));
      if (!ImageSlots.Wait(60000))
        throw new CoreRequestException("Core image admission timed out; no request was sent.", null);
      try {
        if (System.Threading.Volatile.Read(ref stoppingRendering) != 0)
          throw new InvalidOperationException("Core is stopping.");
        using (var source = new SharedImageTransfer(screen))
        using (var pattern = new SharedImageTransfer(template)) {
          var result = CallVision<ImageRecognitionRequest, ImageRecognitionResponse>(ProtocolOperation.ImageRecognition,
            new ImageRecognitionRequest
              { Screen = source.Buffer, Template = pattern.Buffer, Mode = mode, WithColor = withColor },
            new[] { source, pattern });
          if (result?.Matches == null || result.Matches.Count > 10000 || result.Matches.Any(match => match == null ||
                !ValidBox(match.X, match.Y, match.Width, match.Height, screen) ||
                float.IsNaN(match.Rate) || float.IsInfinity(match.Rate) || match.Rate < 0 || match.Rate > 1))
            throw new InvalidDataException("Invalid Core image result.");
          return result;
        }
      } finally { ImageSlots.Release(); }
    }

    /// <summary>Commits only the short admission under license persistence; recognition stays on its own lane.</summary>
    private static TResponse CallVision<TRequest, TResponse>(ProtocolOperation operation, TRequest request,
      SharedImageTransfer[] images) where TResponse : class {
      const int timeout = 60000;
      var response = CallIndependent<TRequest, VisionExecutionResponse<TResponse>>(operation, request, images, timeout,
        (active, payload) => {
          if (!VisionAdmissionRequest.ValidRequest(payload)) throw new InvalidDataException("Invalid recognition request size.");
          var admission = WithLicense(context => {
            byte[] reply;
            lock (Gate) {
              if (active.IsClosed || !ReferenceEquals(active, session) || System.Threading.Volatile.Read(ref stoppingRendering) != 0)
                throw new InvalidOperationException("Core image session changed before admission.");
              reply = active.Call(ProtocolOperation.VisionAdmission, ContractJson.Encode(new VisionAdmissionRequest {
                Feature = operation, Request = payload, Context = context
              }), 5000);
            }
            var decision = ContractJson.Decode<VisionAdmissionResponse>(reply);
            if (decision.License == null || decision.License.AllowsExecution() != (decision.Ticket != 0))
              throw new InvalidDataException("Invalid recognition admission response.");
            return decision;
          }, decision => decision.License, vision: operation == ProtocolOperation.Ocr || operation == ProtocolOperation.ImageRecognition);
          if (active.IsClosed || !ReferenceEquals(active, System.Threading.Volatile.Read(ref session)))
            throw new InvalidOperationException("Core image session changed before execution.");
          return active.Call(operation, ContractJson.Encode(new VisionExecutionRequest {
            Ticket = admission.Ticket, Request = payload
          }), timeout);
        });
      if (response.Denied && response.Result == null) throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
      if (response.Denied || response.Result == null) throw new InvalidDataException("Invalid recognition execution response.");
      return response.Result;
    }

    /// <summary>Bounds untrusted result geometry to the caller-owned image coordinate space.</summary>
    private static bool ValidBox(int x, int y, int width, int height, Bitmap image) {
      return width > 0 && height > 0 && width <= image.Width && height <= image.Height &&
             x >= width / 2 && x <= image.Width - (width + 1) / 2 &&
             y >= height / 2 && y <= image.Height - (height + 1) / 2;
    }

    /// <summary>Stops only this broker's Core and closes its inherited channel.</summary>
    public static bool Shutdown() {
      return Shutdown(false);
    }

    /// <summary>Stops the Core process for recovery readback while retaining the isolation desktop prepared before WPF startup.</summary>
    public static bool StopForRecoveryReadback() {
      return Shutdown(true);
    }

    /// <summary>Releases session resources and grants before reconfiguration or final shutdown.</summary>
    private static bool Shutdown(bool keepDesktop) {
      System.Threading.Volatile.Write(ref stoppingRendering, 1);
      System.Threading.Volatile.Write(ref renderReadySession, null);
      CoreSession warming;
      lock (Gate) { stoppingCatalogWarmups = true; warming = warmSession; }
      warming?.Dispose();
      lock (ImageShutdownGate) {
        for (int i = 0; i < ProtocolFrame.ImageConcurrency; i++) ImageSlots.Wait();
        try {
          // Independent lanes only nest Gate; shutdown takes each lane before Gate.
          lock (LayoutGate)
          lock (RenderGate)
          lock (InputGate)
          lock (OcrGate)
          lock (CatalogBuildGate)
          lock (Gate) {
            ShutdownCommandCatalog();
            ClearPinyinReplay();
            session?.Dispose();
            if (session != null && !session.ScratchCleaned) cleanupFailed = true;
            session = null;
            if (desktop != null && root != null) {
              try {
                SecureAssets.RevokeReadOnly(root, desktop.Sid);
              }
              catch {
                cleanupFailed = true;
              }
            }
            if (desktop != null && japaneseSearchGrantAttempted && japaneseSearchRoot != null) {
              try {
                SecureAssets.RevokeReadOnly(japaneseSearchRoot, desktop.Sid);
                japaneseSearchGrantAttempted = false;
              } catch {
                cleanupFailed = true;
              }
            }
            japaneseSearchLease?.Dispose();
            japaneseSearchLease = null;
            japaneseSearchEnabled = false;
            japaneseSearchGrantAttempted = false;

            if (!keepDesktop) {
              desktop?.Dispose();
              if (desktop != null && !desktop.ProfileDeleted) cleanupFailed = true;
              desktop = null;
              profileName = null;
            }
            isolatedLicense = null;
            root = null;
            resolvedTempRoot = null;
            japaneseSearchRoot = null;
            CoreDeployment.Release();
            return !cleanupFailed;
          }
        } finally { ImageSlots.Release(ProtocolFrame.ImageConcurrency); }
      }
    }
  }
}
