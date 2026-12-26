using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using fast.common.utils;
using fast.loader;
using fast.on;
using fast.tools;
using fast.utils;
using fastGrpc;
using FastGrpc;
using Grpc.Core;
using Grpc.Core.Interceptors;
using JiebaNet.Segmenter.Common;
using Microsoft.WindowsAPICodePack.Shell.PropertySystem;
using ServiceStack.Common;
using ServiceStack.Text;
using Cmd = fast.utils.Cmd;
using Guid = System.Guid;
using InputKeys = fast.utils.InputKeys;
using Js = fast.loader.Js;
using Keyboard = fast.utils.Keyboard;
using Mouse = fast.utils.Mouse;
using Shortcut = fast.loader.Shortcut;
using StringExtensions = ServiceStack.Common.Extensions.StringExtensions;
using Timer = System.Timers.Timer;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  public static partial class TaskThread {
    internal static readonly string ContentStartupId = Guid.NewGuid().ToString("N");
    internal static volatile bool ContentSourcesReady;
    private static readonly ManualResetEventSlim initialInputCatalogReady = new ManualResetEventSlim();
    private static int startupHealthRequested, startupHealthConfirmed, startupHealthPendingLogged, startupCatalogPendingLogged;
    private static volatile bool stopping, runtimeStateReady;




    #region init

    public const long EyeshieldDelay = 1000 * 60 * 50; // 持续工作时间(ms)
    public const long restTime = 1000 * 60 * 10; // 持续休息时间(ms)


    // 窗口自动关闭时间(s)
    const int TimeOfAfterATimeClose = 300;
    const string commandCacheVersionKey = "__commandCacheVersion";
    const string lastEyeshieldInputTimeKey = "lastEyeshieldInputTime";
    [DllImport("kernel32.dll")]
    static extern ulong GetTickCount64();

    static readonly string systemInitStateKey = "__systemInitState:" + DateTime.UtcNow
      .AddMilliseconds(-(long)GetTickCount64()).ToString("yyyyMMddHHmmssfff");
    static readonly object systemInitLock = new object();
    static readonly string systemInitRunId = systemInitStateKey;
    static HashSet<string> systemInitPending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    static HashSet<string> systemInitCompleted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // true → 取消窗口自动关闭
    public static bool IsOffAutoClose;

    private static event EventHandler TaskEven;

    /// <summary>
    /// key:TaskBean.Id
    /// </summary>
    public static System.Collections.Concurrent.ConcurrentDictionary<string, EventHandler> Tasks =
      new System.Collections.Concurrent.ConcurrentDictionary<string, EventHandler>();

    /// <summary>
    /// 线程任务 : 
    /// 1.窗口管理
    /// 2.任务
    /// </summary>
    static Thread mThread;

    static readonly object grpcServerLock = new object();
    private static bool hostServicesPrepared;
    private static bool runtimeServicesPending;

    /// <summary>Restores Host prerequisites before admitting an existing Node session, independently of window loading.</summary>
    internal static void PrepareHostServices() {
      lock (grpcServerLock) {
        if (hostServicesPrepared) return;
        AppUpdates.MeasureStartup("host-services", () => {
          StartGrpcServer();
          Settings.Refresh();
        });
        try {
          if (CredentialVault.InitializeForStartup())
            Log.Error(CredentialVault.LegacyArchiveNotice, tag: "script-configuration-recovery");
        } catch (Exception error) {
          Log.Error("Script credential storage requires recovery: " + error.GetType().Name, tag: "script-configuration-recovery");
        }
        if (IsGrpcServerStarted && !string.IsNullOrWhiteSpace(Settings.NodeProjectRoot))
          AppUpdates.MeasureStartup("node-early-admission", NodeServiceSession.Start);
        hostServicesPrepared = true;
      }
    }
    static Server grpcServer;
    private static System.Threading.Timer grpcRetryTimer;
    internal static volatile bool IsGrpcServerStarted;

    private static void StartGrpcServer() {
      lock (grpcServerLock) {
        if (grpcServer != null || stopping) return;
        try {
          grpcServer = GrpcPortBinding.Start(() => new Server(new[] {
            new ChannelOption("grpc.max_receive_message_length", 32 * 1024 * 1024),
            new ChannelOption("grpc.max_send_message_length", 32 * 1024 * 1024)
          }) {
            Services = {
              Exe.BindService(new ExeImpl()).Intercept(new OpenServiceInterceptor()),
              MessageBus.BindService(new MessageBusImpl()).Intercept(new OpenServiceInterceptor())
            }
          }, 9070, true, out var actualPort);
          ServiceEndpoints.HostPort = actualPort;
          IsGrpcServerStarted = true;
          grpcRetryTimer?.Dispose();
          grpcRetryTimer = null;
          ServiceEndpoints.HostPortInUse = false;
          if (hostServicesPrepared && !string.IsNullOrWhiteSpace(Settings.NodeProjectRoot)) NodeServiceSession.Start();
          StartPendingRuntimeServices();
        } catch (GrpcPortBinding.PortInUseException) {
          if (grpcRetryTimer == null) {
            ServiceEndpoints.HostPortInUse = true;
            Log.ErrorOnlyLog("Host RPC is waiting for TCP port 9070 to become available.");
            grpcRetryTimer = new System.Threading.Timer(RetryGrpcServer, null, 1000, 1000);
          }
        }
      }
    }

    /// <summary>Retries only occupied-port startup without blocking the application dispatcher.</summary>
    private static void RetryGrpcServer(object state) {
      lock (grpcServerLock) {
        if (grpcRetryTimer == null || stopping) return;
        try { StartGrpcServer(); }
        catch (Exception error) {
          grpcRetryTimer?.Dispose();
          grpcRetryTimer = null;
          ServiceEndpoints.HostPortInUse = false;
          Log.Error("Host RPC listener startup failed: " + error.GetType().Name);
        }
      }
    }

    /// <summary>Starts the pending interpreters once their authenticated Host endpoint exists. Called under the server lock.</summary>
    private static void StartPendingRuntimeServices() {
      if (!runtimeServicesPending || !IsGrpcServerStarted || stopping) return;
      runtimeServicesPending = false;
      Runner.aThread = () => AppUpdates.MeasureStartup("node-service-start", Js.StartJsServer);
      Runner.aThread = Python.StartPyServer;
    }

    private static readonly object searchDictionaryGate = new object();
    private static bool searchDictionaryLoaded;
    private static bool searchDictionaryLoading;

    /// <summary>Imports the existing user dictionary only when Chinese search or an explicit Pinyin tool needs it.</summary>
    internal static void EnsureChineseSearchDictionary() {
      lock (searchDictionaryGate) {
        if (searchDictionaryLoaded || searchDictionaryLoading) return;
        searchDictionaryLoading = true;
        try {
          var dictFile = new FileInfo(App.appPath + "dictionary.txt");
          if (dictFile.Exists) {
            var file = dictFile.FullName;
            var encode = EncodingType.GetType(file);
            using (StreamReader streamReader = new StreamReader(file, encode)) {
              string input;
              while ((input = streamReader.ReadLine()) != null) {
                input = input.Trim();
                if (input.StartsWith("#")) continue;


                var zhs = "";
                var pys = "";
                bool isZhOver = false;
                for (var i = 0; i < input.Length; i++) {
                  var el = input[i];

                  if (!isZhOver) {
                    if (el == ' ' || el == '　') {
                      isZhOver = true;
                    }

                    if (!isZhOver) {
                      zhs += el;
                    }
                  } else {
                    pys += el;
                  }
                }

                pys = pys.TrimStart();
                var ss = Regex.Split(pys, @"\s+");
                if (!string.IsNullOrWhiteSpace(zhs) && ss.Length > 0) {
                  for (var i = 0; i < zhs.Length; i++) {
                    var zh = zhs[i];
                    if (Pinyin.cnCharDicTone.ContainsKey(zh)) {
                      Pinyin.AddWord(zh, zhs, ss[i]);
                    }
                  }
                }
              }
            }
          }

          searchDictionaryLoaded = true;
        } finally {
          searchDictionaryLoading = false;
        }
      }
    }

    /// <summary>
    /// Prepares startup and returns the signal to release command loading after UI initialization.
    /// </summary>
    public static Action Start() {
      if (mThread != null) return null;

      if (ScriptPackageInstaller.StartupRecoveryFailed)
        Log.Error("Script package recovery failed. Package installation is blocked; repair recovery state and restart Host.", tag: "script-package-recovery");

      try {
        SystemAudio.SetScreenOff(false);
      } catch (Exception e) {
        Log.Error("Screen-off audio recovery failed: " + e.GetType().Name);
      }

      PrepareHostServices();
      Runner.aThread = () => {
        try { ConfigurationRuntimeEffects.RecoverConfigurationVaultBeforeOpen(); }
        catch (Exception error) {
          Log.Error("Script configuration recovery could not complete: " + error.GetType().Name, tag: "script-configuration-recovery");
        }
        ScriptConfigurationService.PrepareBindings();
        ConfigurationRuntimeBridge.ScheduleUnifiedBackup();
        if (ConfigurationRuntimeBridge.HasPendingUnifiedRecovery()) ConfigurationRuntimeEffects.Open();
      };
      lock (grpcServerLock) {
        runtimeServicesPending = true;
        StartPendingRuntimeServices();
      }


      // 混淆失败 重新混淆
      // var lastHwnd = "lastHwnd";
      // if (DB.Get<string>(lastHwnd) == App.mainWindow.Hwnd.ToString()) {
      //   Cmd.RunCmd("start \"fast hx.bat\"");
      //   return;
      // }
      // DB.Set(lastHwnd, App.mainWindow.Hwnd.ToString());


      F.releaseAll();


      IsCloseWindowWithTitle += (title) => Settings.AutoCloseWindowNames.Contains(title);
      IsCloseWindowWithClassName += (className) => Settings.AutoCloseWindowClassNames.Contains(className);


      // 3.执行命令加载器
      var startupReady = new ManualResetEventSlim(false);




      Runner.aThread = () => {
        startupReady.Wait();
        startupReady.Dispose();
        using (var db = F.GetDbClient()) {
          db.Set("__isFastRunning", 1, TimeSpan.FromSeconds(60));
        }

        int highStreng = DB.Get<int>(Channels.HighStrengthTime);
        if (highStreng == 0) {
          DB.Set(Channels.HighStrengthTime, 0, TimeSpan.FromHours(24 - DateTime.Now.Hour));
        } else {
          highStrengthTime = highStreng;
        }

        var s = DB.Get<string>(Channels.ideaFastHwnd);
        if (s != null) {
          F.ideaFastHwnd = new IntPtr(long.Parse(s));
        }

        s = DB.Get<string>(Channels.vsCodeFastHwnd);
        if (s != null) {
          F.vsCodeFastHwnd = new IntPtr(long.Parse(s));
        }

        EnumWindows();

        {
          RestoreEyeshieldState();
          runtimeStateReady = true;
        }
        InitTask();
        initEveryDay(false); // 主程序启动时不重启外部 JS 服务

        using (var db = F.GetDbClient()) {
          if (db.Get<string>("__willOpenFast") != null) {
            db.Remove("__willOpenFast");
            App.mainWindow.Dispatcher.BeginInvoke(new Action(() => {
              App.mainWindow.Open();
              App.mainWindow.CmdTextBox.Focus();
              App.mainWindow.isOpenPassive = true;
            }));
          }
        }

        UpdateCacheVersion();

        if (Settings.Locale == "zh-CN" || Settings.Locale == "zh-TW") EnsureChineseSearchDictionary();

        var catalogWatch = Stopwatch.StartNew();
        AppUpdates.StartupDiagnostic("command-catalog", 0, "begin");
        Search.DeferIndexWarmup = true;
        try {
          using (var nameCache = FastBroker.CoreClient.BeginNameParseCache(
            Path.Combine(App.binDirectory, "data", "startup-name-parse-v1.gz"), Settings.Locale)) {
            InitCmdsInfos(includeInput: false);
          }
        } finally {
          Search.DeferIndexWarmup = false;
        }
        Search.Default().Refresh(true);
        Search.Default().WarmIndexes();
        AppUpdates.StartupDiagnostic("command-catalog", catalogWatch.ElapsedMilliseconds);
        try {
          AppUpdates.MeasureStartup("input-preparation", CmdBeanHandler.WarmInput);
        } catch (Exception error) {
          Log.Error(error);
        }
        ContentSourcesReady = true;
        Js.PublishHandshake();
        StartupNavigation.ShowStartup();


        // 加载上一次未自动关闭窗口


        var autoCloseWindows = DB.GetAllItemsFromList(Channels.LastOpenWindows);
        foreach (var intPtr in autoCloseWindows) {
          IntPtr h = new IntPtr(long.Parse(intPtr));
          TopWindowMsg top = new TopWindowMsg(h);
          currentOpenWindows[top.Hwnd] = new KeyValuePair<string, string>(
            top.GetTitle(),
            top.GetProcess().ProcessName
          );

          currentOpenWindowTimes[top.Hwnd] = 0;
        }


        // desktop ➞ fast
        App.desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        DB.Set(Channels.Desktop, App.desktop);
        DB.Set(Channels.tempDir, App.tempDir);

        // Periodic maintenance consumes the initialized catalog and must not compete with its first load.
        mThread.Start();

        // Ordinary commands are ready before the editor Input catalog starts loading.
        try {
          AppUpdates.MeasureStartup("input-catalog", Input.Init);
        } catch (Exception error) {
          Log.Error(error);
        } finally {
          initialInputCatalogReady.Set();
        }
        System.Threading.Tasks.Task.Run(ItemInventory.Start);

        Volatile.Write(ref startupHealthRequested, 1);
        ConfirmStartupAfterServicesReady();
        AppUpdates.StartBackgroundCheck();

        // 开机启动 
        var autoRun = DB.Get<string>("autorun");
        if (!string.IsNullOrEmpty(autoRun)) {
          DB.Remove("autorun");
          Runner.aThread = RunSystemInit;
        }
      };
 
      // 加载默认正则表达式配置项

      // 线程任务
      mThread = new Thread(ThreadDo) {
        Priority = ThreadPriority.Lowest,
        IsBackground = true
      };


      AppUpdates.MeasureStartup("startup-file-watchers", watchFile);

      // topWindow
      //刷新顶端窗口信息
      topHwnd = TopWindowMsg.GetForegroundWindow();
      TopWindow = new TopWindowMsg(topHwnd);
      App.mainWindow.OnTopHwndChange(TopWindow, true, true);
      lastForegroundTitle = TopWindow.GetTitle();

   
      Runner.aThread = () => {
        Thread.Sleep(3000);
        App.mainWindow.Dispatcher.BeginInvoke(new Action(() => {
          Sound.Init();
        }), DispatcherPriority.ApplicationIdle);
      };

      isInitOk = true;
      return startupReady.Set;


      // edge tools
      // new Edge().Show();
    }

    /// <summary>Waits for initial input membership before a content candidate captures the combined catalog.</summary>
    internal static void WaitForInitialInputCatalog(CancellationToken cancellation) {
      AppUpdates.MeasureStartup("content-catalog-input-wait", () => {
        if (!initialInputCatalogReady.Wait(180000, cancellation))
          throw new TimeoutException("Initial input catalog is not ready.");
      });
    }

    /// <summary>Retries passive startup readiness after a catalog change, outside the caller's publication locks.</summary>
    internal static void RequestStartupHealthConfirmation() {
      if (Volatile.Read(ref startupHealthRequested) == 0 || Volatile.Read(ref startupHealthConfirmed) != 0) return;
      ThreadPool.QueueUserWorkItem(_ => {
        try { ConfirmStartupAfterServicesReady(); }
        catch (Exception error) { Log.Error(error); }
      });
    }

    /// <summary>Commits update health after the authenticated configuration and live catalog indexes are ready.</summary>
    internal static void ConfirmStartupAfterServicesReady() {
      if (Volatile.Read(ref startupHealthRequested) == 0 || Volatile.Read(ref startupHealthConfirmed) != 0) return;
      if (ScriptConfigurationService.DeferUntilReady(ConfirmStartupAfterServicesReady)) {
        if (Interlocked.Exchange(ref startupHealthPendingLogged, 1) == 0)
          AppUpdates.StartupDiagnostic("configuration-ready", 0, "pending");
        return;
      }
      if (!string.IsNullOrWhiteSpace(Settings.NodeProjectRoot) &&
          (!Js.isJsServerStart || !ScriptConfigurationService.IsPreparedForCurrentGeneration())) return;
      if (!Search.Default().AreIndexesReady || NodeContentSources.HasPendingRegistrations) {
        if (Interlocked.Exchange(ref startupCatalogPendingLogged, 1) == 0)
          AppUpdates.StartupDiagnostic("command-catalog-ready", 0, "pending");
        return;
      }
      if (Interlocked.Exchange(ref startupHealthConfirmed, 1) != 0) return;
      AppUpdates.StartupDiagnostic("configuration-ready", Program.StartupClock.ElapsedMilliseconds, "ready");
      AppUpdates.ConfirmStartup(Environment.GetCommandLineArgs().Skip(1).ToArray());
    }

    /// <summary>
    /// 执行当前 Windows 启动批次尚未确认的 system-init 脚本；JS 服务重启后会重试未确认项。
    /// </summary>
    static void RunSystemInit() {
      string[] files;
      try {
        files = Settings.GetNodeProjectDirectories("system-init")
          .SelectMany(directory => directory.GetFiles("*.js", SearchOption.AllDirectories))
          .Select(file => file.FullName)
          .Distinct(StringComparer.OrdinalIgnoreCase)
          .ToArray();
      } catch (Exception error) {
        Log.Error(error);
        return;
      }

      lock (systemInitLock) {
        try {
          using (var db = F.GetDbClient()) {
            var value = db.Get<string>(systemInitStateKey);
            if (!string.IsNullOrWhiteSpace(value)) {
              systemInitCompleted = new HashSet<string>(
                value.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries),
                StringComparer.OrdinalIgnoreCase);
            }
          }
          // Preserve only exact acknowledged files from the configured runtime alias in this boot.
          var packageRoot = Settings.NodeRuntimePackageRoot;
          var runtimeRoot = Settings.NodeRuntimeProjectRoot;
          if (!string.IsNullOrWhiteSpace(packageRoot) && !string.IsNullOrWhiteSpace(runtimeRoot)) {
            packageRoot = Path.GetFullPath(packageRoot).TrimEnd(Path.DirectorySeparatorChar);
            runtimeRoot = Path.GetFullPath(runtimeRoot).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(packageRoot, runtimeRoot, StringComparison.OrdinalIgnoreCase)) {
              var prefix = runtimeRoot + Path.DirectorySeparatorChar;
              foreach (var file in files.Where(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) {
                var alias = packageRoot + Path.DirectorySeparatorChar + file.Substring(prefix.Length);
                if (!systemInitCompleted.Contains(alias)) continue;
                if (!string.Equals(ScriptConfigurationService.PhysicalPath(alias), file, StringComparison.OrdinalIgnoreCase))
                  throw new InvalidDataException("Runtime startup path changed.");
                systemInitCompleted.Add(file);
              }
            }
          }
        } catch (Exception e) {
          Log.Error(e);
          return; // An unreadable completion record or changed junction must not rerun acknowledged startup work.
        }

        systemInitPending = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        systemInitPending.ExceptWith(systemInitCompleted);
      }

      while (true) {
        string[] pending;
        lock (systemInitLock) {
          if (systemInitPending.Count == 0) return;
          pending = systemInitPending.ToArray();
        }

        while (!Js.isJsServerStart) Thread.Sleep(1000);
        foreach (var file in pending) {
          new CmdBean {
            Name = "[开机启动] bin/js/system-init/" + Path.GetFileName(file),
            FilePath = file,
            IcoString = IconFont.js,
            WhatEnum = CmdWhatEnum.Js,
            Executor = file,
            SystemInitRunId = systemInitRunId,
            IsNotChangeUI = true,
            IsAuto = false,
          }.Run();
        }

        Thread.Sleep(10_000);
      }
    }

    /// <summary>记录一个已执行的 system-init 脚本。</summary>
    public static bool SystemInitDone(string runId, string file) {
      lock (systemInitLock) {
        if (runId != systemInitRunId || string.IsNullOrWhiteSpace(file)) return false;
        if (systemInitCompleted.Contains(file)) return true;
        if (!systemInitPending.Contains(file)) return false;

        try {
          systemInitCompleted.Add(file);
          using (var db = F.GetDbClient()) {
            db.Set(systemInitStateKey, string.Join("\n", systemInitCompleted));
            if (systemInitPending.Count == 1) {
              foreach (var key in db.SearchKeys("__systemInitState:*").Where(key => key != systemInitStateKey))
                db.Remove(key);
            }
          }
          systemInitPending.Remove(file);
          return true;
        } catch (Exception e) {
          systemInitCompleted.Remove(file);
          Log.Error(e);
          return false;
        }
      }
    }

    /// <summary>
    /// 在命令格式版本变更时清空缓存
    /// </summary>
    private static void UpdateCacheVersion() {
      var currentVersion = MainWindow.version;
      using (var db = F.GetDbClient()) {
        var previousVersion = db.Get<string>(commandCacheVersionKey);
        if (previousVersion != null && GetMinorVersion(previousVersion) != GetMinorVersion(currentVersion)) {
          ClearCache.Clear();
        }

        if (previousVersion != currentVersion) db.Set(commandCacheVersionKey, currentVersion);
      }
    }

    /// <summary>
    /// 获取版本号的第二段
    /// </summary>
    private static string GetMinorVersion(string version) {
      return version.Split('.').Skip(1).FirstOrDefault();
    }

    /// <summary>Loads or counts selected loaders; startup defers Input without changing other callers.</summary>
    public static List<string> InitCmdsInfos(bool isInitCmds = true, bool includeInput = true) {
      return CmdsInfos(isInitCmds, includeInput, false, out _);
    }

    internal static List<string> StatusCmdsInfos(out int total) => CmdsInfos(false, true, true, out total);

    internal static string StatusCmdsTotal(int total) => I18n.T("合计: ") + total;

    internal static string StatusUsageDuration() => I18n.T("深度用电脑 ") +
      Math.Round(highStrengthTime / 3600.0, 1) + I18n.T(" 小时");

    private static List<string> CmdsInfos(bool isInitCmds, bool includeInput, bool statusLayout, out int total) {
      Dictionary<string, int> counts = new Dictionary<string, int>();
      List<string> infos = new List<string>();


      var loaderTypes = UTypes.GetAllTypes()
        .Where(t => t.GetCustomAttributes(true).Any(a => a is Loader) && (includeInput || t != typeof(Input)))
        .ToArray();

      foreach (var t in loaderTypes) {
        var methods = t.GetMethods();
        var init = methods.FirstOrDefault(method => method.Name == "Init" && method.GetParameters().Length == 0);
        var count = methods.FirstOrDefault(method => method.Name == "Count" && method.GetParameters().Length == 0);
        try {
          if (isInitCmds && init != null) init.Invoke(null, null);
          var value = count == null ? 0 : (int)count.Invoke(null, null);

          counts[t.Name] = value;
          if (isInitCmds && init == null) infos.Add(I18n.T("未找到 Init(): ") + t.Name);
          if (count == null) infos.Add(I18n.T("未找到 Count(): ") + t.Name);
        } catch (TargetInvocationException e) {
          Log.Error(I18n.T("命令加载器执行失败: ") + $"{t.FullName}\n{e.InnerException ?? e}");
          throw;
        }
      }

      total = 0;
      var statusCells = new List<string>();

      foreach (var k in loaderTypes.Select(t => t.Name)) {
        if (counts[k] == 0) continue;

        if (statusLayout) {
          statusCells.Add($"{k} //{counts[k]}//");
        } else infos.Add($"{k}: {counts[k]}");
        total += counts[k];
      }

      if (statusLayout) {
        if (statusCells.Count == 0) statusCells.Add("— //0//");
        for (var index = 0; index < statusCells.Count; index += 3) {
          infos.Add("|" + string.Join(index == 0 ? "│" : "|", Enumerable.Range(0, 3).Select(offset =>
            index + offset < statusCells.Count ? statusCells[index + offset] : "")) + "|");
          if (index == 0) infos.Add("|---|---|---|");
        }
        // The native table parser needs a body row even when all items fit in its first row.
        if (statusCells.Count <= 3) infos.Add("||||");
        infos.Add("");
      }

      if (!statusLayout) {
        infos.Add(StatusCmdsTotal(total));
        infos.Add("\n" + StatusUsageDuration());
      }
      return infos;
    }


    /// <summary>
    /// 加载完成
    /// </summary>
    public static bool isInitOk;

    private static FileSystemWatcher shortcutWatcher;

    /// <summary>Starts independent optional data watchers so one unavailable directory cannot abort UI startup.</summary>
    private static void watchFile() {
      WatchShortcutDirectory();
      App.Current.Exit += (sender, args) => shortcutWatcher?.Dispose();
      var hotkeyWatcher = WatchUserDirectory("hotkey", true,
        () => App.EnsureRuntimeDirectory(Path.Combine("bin", "hotkey")), HotkeyCmd.Refresh);
      App.Current.Exit += (sender, args) => hotkeyWatcher?.Dispose();
    }

    /// <summary>Rebinds shortcut watching to the current notes folder.</summary>
    internal static void WatchShortcutDirectory() {
      shortcutWatcher?.Dispose();
      shortcutWatcher = WatchUserDirectory("shortcut", false, Shortcut.EnsureDirectory, Shortcut.Refresh);
    }

    /// <summary>Repairs missing data directories and reports bounded, recoverable watcher failures.</summary>
    private static FileSystemWatcher WatchUserDirectory(string component, bool recursive, Func<string> ensureDirectory, Action refresh) {
      FileSystemWatcher watcher = null;
      try {
        var directory = ensureDirectory();
        watcher = new FileSystemWatcher(directory) {
          IncludeSubdirectories = recursive,
          NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName
        };
        watcher.Changed += (sender, args) => F.Debounce(() => refresh());
        if (component == "shortcut") {
          watcher.Filter = "*.scs";
          watcher.Created += (sender, args) => F.Debounce(() => refresh());
          watcher.Deleted += (sender, args) => F.Debounce(() => refresh());
          watcher.Renamed += (sender, args) => F.Debounce(() => refresh());
        }
        watcher.Error += (sender, args) => AppUpdates.StartupDiagnostic("startup-watch-" + component, 0,
          "degraded", "WATCH_DIRECTORY_READ_FAILED", "user-" + component + "-directory");
        watcher.EnableRaisingEvents = true;
        return watcher;
      } catch (Exception error) when ((error is IOException && !(error is InvalidDataException)) ||
          error is UnauthorizedAccessException || error is ArgumentException) {
        watcher?.Dispose();
        AppUpdates.StartupDiagnostic("startup-watch-" + component, 0, "degraded",
          error is UnauthorizedAccessException ? "WATCH_DIRECTORY_ACCESS_DENIED" : "WATCH_DIRECTORY_UNAVAILABLE",
          "user-" + component + "-directory");
        return null;
      }
    }

    /// <summary>Persists explicit phase transitions immediately; idle recovery snapshots may be coalesced.</summary>
    private static void RefreshRestTimeToRedis(bool deferPersistence = false) {
      var value = DateTime.Now.AddMilliseconds(-restStopwatch.ElapsedMilliseconds - pastBeforeRestart).ToFileTime().ToString();
      if (deferPersistence) DB.SaveRuntimeHash(Channels.KeyFastVars, Channels.TimeLastRest, value);
      else {
        try { DB.SetEntryInHash(Channels.KeyFastVars, Channels.TimeLastRest, value); }
        catch {
          DB.SaveRuntimeHash(Channels.KeyFastVars, Channels.TimeLastRest, value);
          throw;
        }
      }
    }

    private static void RestoreEyeshieldState() {
      pastBeforeRestart = 0;
      try {
        var now = DateTime.Now;
        var lastInputValue = DB.GetValueFromHash(Channels.KeyFastVars, lastEyeshieldInputTimeKey);
        var hasRested = !Int64.TryParse(lastInputValue, out var lastInputFileTime) ||
                        now.Subtract(DateTime.FromFileTime(lastInputFileTime)).TotalMilliseconds >= restTime;
        var phaseStartedAtValue = DB.GetValueFromHash(
          Channels.KeyFastVars, Channels.TimeLastRest);
        if (!String.IsNullOrEmpty(phaseStartedAtValue) &&
            Int64.TryParse(phaseStartedAtValue, out var phaseStartedAtFileTime)) {
          var phaseStartedAt = DateTime.FromFileTime(phaseStartedAtFileTime);
          hasRested |= phaseStartedAt.Date != now.Date;
          if (!hasRested) {
            pastBeforeRestart = Math.Max(
              0L,
              (long)now.Subtract(phaseStartedAt).TotalMilliseconds);
          }
        }

        using (var db = F.GetDbClient()) {
          isResting = !hasRested && db.Get<string>(restflag) == "1";
          if (hasRested) {
            db.Set(restflag, "0");
          }
        }

      } catch (Exception e) {
        Log.Error(e);
        pastBeforeRestart = 0;
        isResting = false;
      }

      restStopwatch.Restart();
      if (pastBeforeRestart == 0) {
        RefreshRestTimeToRedis();
      }
      DB.SetEntryInHash(Channels.KeyFastVars, lastEyeshieldInputTimeKey,
        InputHook.lastInputTime.ToFileTime().ToString());
      F.RunUI(() => {
        if (isResting) {
          App.mainWindow.IsLocked = true;
        }
        Eyeshield();
      });
    }

    // 第二天重新加载
    private static void initEveryDay(bool restartJs) {
      // 从本地 DB 读取今天高强度使用电脑时间
      Search.Default().isShowInCmd = DB.Get<bool>(Channels.IsShowInCmd);
      DB.Remove(Channels.Temp);
      DB.SetEntryInHash(Channels.Temp, "__init", "");
      if (restartJs) Js.RestartFastJs();
    }


    /// <summary>Requests scheduler shutdown and captures recovery values before the database queue is sealed.</summary>
    public static void Stop() {
      stopping = true;
      lock (grpcServerLock) {
        grpcRetryTimer?.Dispose();
        grpcRetryTimer = null;
        ServiceEndpoints.HostPortInUse = false;
        runtimeServicesPending = false;
      }
      lock (RestResetGate) {
        restResetGeneration++;
        if (!runtimeStateReady) return;
        if (explicitRestResetPending) {
          pastBeforeRestart = 0;
          restStopwatch.Restart();
          explicitRestResetPending = false;
        }
        RefreshRestTimeToRedis(true);
        DB.SaveRuntimeHash(Channels.KeyFastVars, lastEyeshieldInputTimeKey,
          InputHook.lastInputTime.ToFileTime().ToString());
        var now = DateTime.Now;
        DB.SaveRuntimeCounter(Channels.HighStrengthTime, initTaskTime.Date == now.Date ? highStrengthTime : 0,
          TimeSpan.FromHours(24 - now.Hour));
      }
    }

    #endregion

    #region 定时任务

    /// <summary>
    /// 记录加载任务时间
    /// </summary>
    private static DateTime initTaskTime = DateTime.Now;

    /// <summary>
    /// 加载任务(限当天)
    /// </summary>
    private static void InitTask() {
      Tasks.Clear(); // 清除历史  防止:休眠后执行前一天的任务
      try {
        TaskInit.Init();
      } catch (Exception e) {
        Log.Error(I18n.T("任务加载失败:") + e.StackTrace);
      }

      initTaskTime = DateTime.Now;
    }

    static int lastCrontabMinute = 61;

    /// <summary>
    /// 执行定时任务
    /// </summary>
    private static void RunCrontab() {
      if (DateTime.Now.Minute == lastCrontabMinute) {
        return;
      }

      lastCrontabMinute = DateTime.Now.Minute;


      //刷新定时任务容器
      TaskEven = null;
      foreach (var eventHandler in Tasks.Values) {
        TaskEven += eventHandler;
      }

      // 执行定时任务
      if (TaskEven != null) {
        Runner.ThreadUI(App.mainWindow, () => { TaskEven(null, null); });
      }
    }

    #endregion

    #region 系统空闲

    // 创建结构体用于返回捕获时间 
    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO {
      // 设置结构体块容量 
      [MarshalAs(UnmanagedType.U4)] public int cbSize;

      // 捕获的时间 
      [MarshalAs(UnmanagedType.U4)] public uint dwTime;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    public static DateTime lastInputTime;

    //获取键盘和鼠标没有操作的时间
    public static long DurationLastInput() {
      // LASTINPUTINFO vLastInputInfo = new LASTINPUTINFO();
      // vLastInputInfo.cbSize = Marshal.SizeOf(vLastInputInfo);
      // // 捕获时间 
      // if (!GetLastInputInfo(ref vLastInputInfo)) return 0;
      // var dwTime = vLastInputInfo.dwTime;
      //
      // if(lastDwTime!=dwTime) {
      //   lastInputTime = DateTime.Now;;
      // }
      //
      // lastDwTime = dwTime;


      return (long)DateTime.Now.Subtract(InputHook.lastInputTime).TotalMilliseconds;
    }

    #endregion

    #region 遍历窗口

    /// <summary>
    /// 打开的窗口[hwnd] → [title,process]
    /// </summary>
    public static Dictionary<IntPtr, KeyValuePair<string, string>> currentOpenWindows =
      new Dictionary<IntPtr, KeyValuePair<string, string>>();

    static Dictionary<IntPtr, short> currentOpenWindowTimes = new Dictionary<IntPtr, short>(); //hwnd → 10s

    /// <summary>
    /// 临时取消自动关闭的窗口
    /// </summary>
    public static List<IntPtr> notAutoCloseWindows = new List<IntPtr>();

    public static IntPtr topHwnd;
    public static TopWindowMsg TopWindow;
    private static string lastForegroundTitle;
    private const uint EventSystemForeground = 0x0003;
    private const uint EventObjectCreate = 0x8000;
    private const uint EventObjectDestroy = 0x8001;
    private const uint EventObjectShow = 0x8002;
    private const uint EventObjectHide = 0x8003;
    private const uint EventObjectStateChange = 0x800A;
    private const uint EventObjectParentChange = 0x800F;
    private const uint EventObjectLocationChange = 0x800B;
    private const uint EventObjectNameChange = 0x800C;
    private const uint EventObjectFocus = 0x8005;
    private const uint WinEventOutOfContext = 0x0000;
    private static readonly WinEventProc foregroundEventProc = OnWindowEvent;
    private static readonly List<IntPtr> foregroundEventHooks = new List<IntPtr>();
    private static DispatcherTimer foregroundEventTimer;
    private static bool pendingLocationChange, pendingForegroundChange, pendingForegroundName, pendingAnyShow;
    private static readonly HashSet<IntPtr> pendingShowWindows = new HashSet<IntPtr>();

    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int objectId,
      int childId, uint eventThread, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
      WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    /// <summary>Subscribes to foreground, taskbar visibility, title and geometry changes on the WPF message thread.</summary>
    public static void StartWindowEvents() {
      if (foregroundEventTimer != null) return;
      foregroundEventTimer = new DispatcherTimer(DispatcherPriority.Input, App.mainWindow.Dispatcher);
      foregroundEventTimer.Tick += (_, __) => {
        foregroundEventTimer.Stop();
        ProcessWindowEvent();
      };
      var eventTypes = new[] { EventSystemForeground, EventObjectCreate, EventObjectDestroy,
        EventObjectShow, EventObjectHide, EventObjectStateChange, EventObjectParentChange,
        EventObjectNameChange, EventObjectLocationChange, EventObjectFocus };
      try {
        foreach (var eventType in eventTypes) {
          var hook = SetWinEventHook(eventType, eventType, IntPtr.Zero, foregroundEventProc, 0, 0,
            WinEventOutOfContext);
          if (hook == IntPtr.Zero) Log.Error("Window event hook failed: " + eventType);
          else foregroundEventHooks.Add(hook);
        }
      } catch (Exception error) {
        Log.Error("Window event hooks unavailable: " + error.GetType().Name);
      }
      windowScan.SetHooksAvailable(foregroundEventHooks.Count == eventTypes.Length);
      Microsoft.Win32.SystemEvents.PowerModeChanged += OnWindowScanPowerModeChanged;
      System.Windows.Application.Current.Exit += (_, __) => {
        foregroundEventTimer.Stop();
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnWindowScanPowerModeChanged;
        foreach (var hook in foregroundEventHooks) UnhookWinEvent(hook);
        foregroundEventHooks.Clear();
        windowScan.SetHooksAvailable(false);
      };
    }

    private static void OnWindowScanPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args) {
      if (args.Mode == Microsoft.Win32.PowerModes.Resume) windowScan.RequestFull();
    }

    /// <summary>Out-of-context callbacks run on the hook's UI thread: filter and queue only.</summary>
    private static void OnWindowEvent(IntPtr hook, uint eventType, IntPtr hwnd, int objectId,
      int childId, uint eventThread, uint eventTime) {
      WindowsTerminalInput.OnWindowEvent(eventType, hwnd);
      // A new Explorer view can focus a child after the foreground event was coalesced.
      // Recheck the real foreground on the dispatcher, never use the child as the target.
      var focusChanged = eventType == EventObjectFocus && TopWindowMsg.GetForegroundWindow() != topHwnd;
      if (hwnd == IntPtr.Zero) return;
      if (objectId == 0 && childId == 0) {
        if (eventType != EventObjectLocationChange) windowScan.Mark(hwnd, eventType == EventObjectCreate);
      } else if (!focusChanged) return;
      if (eventType == EventSystemForeground || focusChanged) pendingForegroundChange = true;
      else if (eventType == EventObjectShow) {
        if (pendingShowWindows.Count < 4096) pendingShowWindows.Add(hwnd);
        else pendingAnyShow = true;
      }
      else if (eventType == EventObjectNameChange && hwnd == topHwnd) pendingForegroundName = true;
      else if (eventType == EventObjectLocationChange && hwnd == topHwnd) pendingLocationChange = true;
      else return;
      if (!foregroundEventTimer.IsEnabled) {
        foregroundEventTimer.Interval = TimeSpan.FromMilliseconds(50);
        foregroundEventTimer.Start();
      }
    }

    /// <summary>Processes the latest foreground state at most once every 50 milliseconds.</summary>
    private static void ProcessWindowEvent() {
      var locationChanged = pendingLocationChange;
      var foregroundChanged = pendingForegroundChange;
      var nameChanged = pendingForegroundName;
      pendingLocationChange = pendingForegroundChange = pendingForegroundName = false;
      try {
        if (foregroundChanged || pendingAnyShow || pendingShowWindows.Contains(WindowApi.FindWindow("Shell_TrayWnd", null)))
          WindowHelper.RefreshTaskbarVisibility();
        pendingShowWindows.Clear();
        pendingAnyShow = false;
        foregroundChanged |= TopWindowMsg.GetForegroundWindow() != topHwnd;
        if (foregroundChanged || nameChanged) F.InvalidateCurrentUrl();
        if (foregroundChanged || nameChanged || locationChanged) RefreshTopWindow(locationChanged);
      } catch (Exception error) { Log.Error(error); }
    }

    /// <summary>Refreshes foreground identity and title when Windows reports either change.</summary>
    private static void RefreshTopWindow(bool locationChanged) {
      var hwnd = TopWindowMsg.GetForegroundWindow();
      if (hwnd == IntPtr.Zero) return;
      var current = new TopWindowMsg(hwnd);
      var className = current.GetClassName();
      if (className == "MultitaskingViewFrame" || className == "ForegroundStaging" ||
          className == "TaskSwitcherWnd" || className == "TaskSwitcherOverlayWnd") return;
      var title = current.GetTitle();
      var contextChanged = TopWindow == null || TopWindow.Hwnd != hwnd || lastForegroundTitle != title;
      if (!contextChanged && !locationChanged) return;
      if (!contextChanged) {
        App.mainWindow.OnTopWindowLocationChanged(hwnd);
        return;
      }
      if (contextChanged) topHwndChanged?.Invoke(null, null);
      topHwnd = hwnd;
      TopWindow = current;
      lastForegroundTitle = title;
      App.mainWindow.OnTopHwndChange(current);
      if (Settings.AutoCloseWindowNames.Contains(current.GetTitle()) ||
          Settings.AutoCloseWindowClassNames.Contains(className)) {
        CloseWindow(hwnd);
        return;
      }
      RefreshDesktopHwnd();
      string processName;
      try {
        processName = current.GetProcess().ProcessName;
      } catch (InvalidOperationException) {
        // The foreground process can exit before its queued window event is handled.
        return;
      } catch (System.ComponentModel.Win32Exception) {
        return;
      }
      if (isAutoClose(hwnd, processName, className)) {
        currentOpenWindows[hwnd] = new KeyValuePair<string, string>(title, processName);
        currentOpenWindowTimes[hwnd] = 0;
      }
    }
    private static byte pastTime = 101; //程序一启动就执行一次缓慢任务
    public static EventHandler topHwndChanged;

    public static readonly int ScreenWidth = Screen.PrimaryScreen.WorkingArea.Width;
    public static readonly int ScreenHeight = Screen.PrimaryScreen.WorkingArea.Height;
    static readonly int MPointX = ScreenWidth - 100;
    static readonly int MPointY = ScreenHeight - 100;


    public struct WindowInfo {
      public IntPtr hwnd;
      public string windowName;
      public string className;
      internal int processId;
      internal long processStarted;
    }

    /// <summary>
    /// Dictionary[hwnd, windowInfo]
    /// </summary>
    public static Dictionary<IntPtr, WindowInfo> WindowInfos = new Dictionary<IntPtr, TaskThread.WindowInfo>();

    public static Dictionary<IntPtr, WindowInfo> windowInfosOld = new Dictionary<IntPtr, WindowInfo>();


    static IntPtr GetParent(IntPtr hwnd) {
      var father = WindowApi.GetParent(hwnd);
      if (father == IntPtr.Zero) {
        return hwnd;
      }

      return GetParent(father);
    }

    /// <summary>
    /// 遍历窗口 是否关闭  返回true将被关闭
    /// </summary>
    /// <param name="hwnd"></param>
    /// <returns></returns>
    public delegate bool IsCloseWindowWithTitleHandler(string title);


    /// <summary>
    /// 遍历窗口 是否关闭  返回true将被关闭
    /// </summary>
    public static event IsCloseWindowWithTitleHandler IsCloseWindowWithTitle;


    /// <summary>
    /// 遍历窗口 是否关闭  返回true将被关闭
    /// </summary>
    /// <param name="hwnd"></param>
    /// <returns></returns>
    public delegate bool IsCloseWindowWithClassNameHandler(string className);


    /// <summary>
    /// 遍历窗口 是否关闭  返回true将被关闭
    /// </summary>
    public static event IsCloseWindowWithClassNameHandler IsCloseWindowWithClassName;


    #endregion

    #region 窗口处理辅助

    static HashSet<IntPtr> autoCloseWindowsSet = new HashSet<IntPtr>();

    private static void CloseWindow() {
      var keys = new HashSet<IntPtr>(currentOpenWindows.Keys);


      foreach (var key in keys) {
        // 不被自动关闭的窗口不受管理
        if (notAutoCloseWindows.Contains(key)) {
          continue;
        }


        //窗口被激活重新计时
        if (TopWindow.Hwnd == key || !currentOpenWindowTimes.ContainsKey(key)) {
          currentOpenWindowTimes[key] = 0;
        } else {
          currentOpenWindowTimes[key] += (short)(longInterval / 10);
        }


        var isKeyWaitClose = false;

        if (!WindowApi.ExistWindow(key)) {
          //清除已经关闭的窗口
          F.RunUI(() => WindowInfos.Remove(key));
          currentOpenWindows.Remove(key);
          App.windowChineseInput.Remove(key);
          currentOpenWindowTimes.Remove(key);
          if (autoCloseWindowsSet.Remove(key)) {
            OnAutoCloseWindowsSetChange();
          }
        } else if (Settings.AutoCloseProcessLostFocus.Contains(currentOpenWindows[key].Value)) {
          //失去焦点关闭
          if (currentOpenWindowTimes[key] > 0) {
            CloseWindow(key);
          } else {
            isKeyWaitClose = true;
          }
        } else if (Settings.AutoCloseProcessNames.Contains(currentOpenWindows[key].Value)) {
          //自动关闭
          CloseWindow(key);
        } else if (Settings.AutoCloseProcessAfterATime.Contains(currentOpenWindows[key].Value) ||
                   Settings.AutoCloseWindowLaterNames.Contains(currentOpenWindows[key].Key) ||
                   currentOpenWindows[key].Key.Contains("[autoClose]")) {
          //时间到关闭
          if (currentOpenWindowTimes[key] > TimeOfAfterATimeClose) {
            CloseWindow(key);
          } else {
            isKeyWaitClose = true;
          }
        } else if (currentOpenWindows[key].Value == "cmd" && WindowApi.GetTitle(key).Contains("[autoClose]")) {
          //时间到关闭
          if (currentOpenWindowTimes[key] > TimeOfAfterATimeClose) {
            CloseWindow(key);
          } else {
            isKeyWaitClose = true;
          }
        }

        if (isKeyWaitClose) {
          if (autoCloseWindowsSet.Add(key)) {
            OnAutoCloseWindowsSetChange();
          }
        }
      }
    }


    private static void OnAutoCloseWindowsSetChange() {
      SqliteStore.ReplaceList(Channels.LastOpenWindows, autoCloseWindowsSet.Select(hwnd => hwnd.ToString()));
    }

    public static void CloseWindow(IntPtr hwnd) {
      try {
        if (IsOffAutoClose) return;
        if (autoCloseWindowsSet.Contains(hwnd)) {
          autoCloseWindowsSet.Remove(hwnd);
          OnAutoCloseWindowsSetChange();
        }

#if DEBUG
            var sb = new StringBuilder(100);
            WindowApi.GetClassName(hwnd, sb, 100);
            if (currentOpenWindows.ContainsKey(hwnd)) Log.Info(I18n.T("关闭窗口:") + currentOpenWindows[hwnd].Key + "\n" + I18n.T("类名:") + sb);
#endif
        WindowApi.PostMessage(hwnd, WindowApi.WM_SYSCOMMAND, WindowApi.SC_CLOSE, 0); //关闭

        if (currentOpenWindows.ContainsKey(hwnd)) currentOpenWindows.Remove(hwnd);
        if (currentOpenWindowTimes.ContainsKey(hwnd)) currentOpenWindowTimes.Remove(hwnd);
      } catch (Exception) {
      }
    }


    private static void HideWindow(IntPtr hwnd) {
#if DEBUG
            var sb = new StringBuilder(100);
            WindowApi.GetClassName(hwnd, sb, 100);
            Log.Info(I18n.T("关闭窗口:") + currentOpenWindows[hwnd].Key + "\n" + I18n.T("类名:") + sb);
#endif
      WindowApi.PostMessage(hwnd, WindowApi.WM_SYSCOMMAND, WindowApi.SW_HIDE, 0); //关闭
      currentOpenWindows.Remove(hwnd);
      currentOpenWindowTimes.Remove(hwnd);
    }

    private static IntPtr TaskbarHwnd;

    /// <summary>
    /// 刷新桌面句柄
    /// </summary>
    private static void RefreshDesktopHwnd() {
      if (App.DesktopHwnd == IntPtr.Zero || WindowApi.ExistWindow(App.DesktopHwnd)) {
        TaskbarHwnd = WindowApi.FindWindow("Shell_TrayWnd", "");

        var sb = new StringBuilder(100);
        WindowApi.GetClassName(TopWindow.Hwnd, sb, 100);
        if (sb.ToString() == "WorkerW") {
          var childHwnd = WindowApi.FindWindowEx(TopWindow.Hwnd, IntPtr.Zero, "SHELLDLL_DefView", null);

          if (childHwnd != IntPtr.Zero) {
            App.DesktopChildHwnd = childHwnd;
            App.DesktopHwnd = TopWindow.Hwnd;
            var grandson = WindowApi.FindWindowEx(childHwnd, IntPtr.Zero, "SysListView32", null);
            if (grandson != IntPtr.Zero) {
              App.DesktopGrandsonHwnd = grandson;
            }
          }
        }
      }
    }

    #endregion

    #region 线程任务

    /// <summary>
    /// 线程任务
    /// </summary>
    private static void ThreadDo() {
      //执行任务
      while (!stopping) {
        try {
          RunCrontab();
          ElevatedCtrlHelper.CheckForeground();
          EveryDo();
          Thread.Sleep(100);
        } catch (Exception e) {
          if (!(e.StackTrace.Contains("System.Diagnostics.Process.EnsureState") ||
                e.StackTrace.Contains("System.Diagnostics.Process.GetProcessById"))) {
            Log.Error(I18n.T("任务调度异常 : ") + $"{e.Message}\n{e.StackTrace}");
          }
        }
      }
    }

    public static bool isPressCtrl, isPressShift, isPressAlt;
    public static DateTime lastInitInputHookTime = DateTime.Now;


    private static void EveryDo() {
      // 自动释放按键
      // if (GetLastInputTime() > 2000) {
      //   if (isPressCtrl) {
      //     isPressCtrl = false;
      //     Keyboard.Release(Key.RightCtrl);
      //   }
      //
      //   if (isPressShift) {
      //     isPressShift = false;
      //     Keyboard.Release(Key.RightShift);
      //   }
      //
      //   if (isPressAlt) {
      //     isPressAlt = false;
      //     Keyboard.Release(Key.RightAlt);
      //   }
      // }


      // 跨天  重新加载任务
      var overrunAday = DateTime.Now.Day != initTaskTime.Day ||
                        DateTime.Now.Month != initTaskTime.Month ||
                        DateTime.Now.Year != initTaskTime.Year;
      if (overrunAday) {
        // 深度使用电脑时间归零
        lock (RestResetGate) {
          if (stopping) return;
          highStrengthTime = 0;
          DB.Set(Channels.HighStrengthTime, highStrengthTime, TimeSpan.FromHours(24 - DateTime.Now.Hour));
        }

        InitTask();

        initEveryDay(true);
      }


      PumpWindowChanges();

      // 10s 一次
      slownessThread();


      // 系统空闲一定时间 横线下不执行
      if (DurationLastInput() > 1000 * 45) // 系统空闲
      {
        return;
      }

      // -----------------------------------------------------------------------


      if (!restStopwatch.IsRunning) {
        restStopwatch.Restart();
      }

      // 10s 一次
      slownessThreadNotDoSpaceTime();
    }

    /// <summary>Identifies managed windows from observed identity, excluding the desktop and Explorer shell.</summary>
    private static bool isAutoClose(IntPtr hwnd, string processName, string className) {
      // 添加托管窗口 排除桌面
      var isTopWindowWillAutoClose = hwnd != App.DesktopHwnd &&
                                     hwnd != App.DesktopChildHwnd &&
                                     hwnd != App.DesktopGrandsonHwnd &&
                                     hwnd != TaskbarHwnd;
      //资源管理器只关闭文件夹
      return isTopWindowWillAutoClose && !string.IsNullOrEmpty(processName) &&
             (processName != "explorer" || className == "CabinetWClass");
    }

    /// <summary>
    /// 实时性不高的执行间隔
    /// </summary>
    private static short longInterval = 100; // 100 → 10s间隔


    /// <summary>
    /// 10s 执行一次 
    /// 完事儿, 记得将不用的 action 清理出列表
    /// </summary>
    public static List<Action> DoEach10SList = new List<Action>();

    /// <summary>
    /// 10s 执行一次  (空闲不执行)
    /// 完事儿, 记得将不用的 action 清理出列表
    /// </summary>
    public static List<Action> DoEach10SButFreeList = new List<Action>();


    /// <summary>
    /// 睡眠时间 分钟
    /// </summary>
    /// <param name="RootSystemPowerKey"></param>
    /// <param name="SchemePersonalityGuid"></param>
    /// <param name="SubGroupOfPowerSettionsGuid"></param>
    /// <param name="PowerSettingGuid"></param>
    /// <param name="DefultAcindex"></param>
    /// <returns></returns>
    [DllImport("PowrProf.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern uint PowerReadACDefaultIndex(
      IntPtr RootSystemPowerKey,
      ref Guid SchemePersonalityGuid,
      ref Guid SubGroupOfPowerSettionsGuid,
      ref Guid PowerSettingGuid,
      ref int DefultAcindex); // 分钟


    /// <summary>
    /// 屏幕关闭时间 分钟
    /// </summary>
    /// <param name="RootSystemPowerKey"></param>
    /// <param name="SchemePersonalityGuid"></param>
    /// <param name="SubGroupOfPowerSettionsGuid"></param>
    /// <param name="PowerSettingGuid"></param>
    /// <param name="DefultAcindex"></param>
    /// <returns></returns>
    [DllImport("PowrProf.dll", CharSet = CharSet.Auto, SetLastError = true)]
    static extern uint PowerReadACValueIndex(
      IntPtr RootSystemPowerKey,
      ref Guid SchemePersonalityGuid,
      ref Guid SubGroupOfPowerSettionsGuid,
      ref Guid PowerSettingGuid,
      ref int DefultAcindex); // 分钟


    /// <summary>
    /// 获取睡眠时间 分钟
    /// </summary>
    /// <returns></returns>
    static int getWinSleepTime() {
      Guid GUID_TYPICAL_POWER_SAVINGS = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
      Guid GUID_SLEEP_SUBGROUP = new Guid("238C9FA8-0AAD-41ED-83F4-97BE242C8F20");
      Guid GUID_STANDBY_TIMEOUT = new Guid("29F6C1DB-86DA-48C5-9FDB-F2B67B1F44DA");
      int value = 0;

      PowerReadACDefaultIndex(
        IntPtr.Zero,
        ref GUID_TYPICAL_POWER_SAVINGS,
        ref GUID_SLEEP_SUBGROUP,
        ref GUID_STANDBY_TIMEOUT,
        ref value
      );

      return value;
    }


    private static int past5sTime = 0;


    static DateTime timeWatchCpu = DateTime.MinValue;

    /// <summary>
    /// 10s 执行一次
    /// </summary>
    private static void slownessThread() {
      if (past5sTime++ > longInterval / 2) { // 5s 一次
        past5sTime = 0;
        if (IsGrpcServerStarted) {
          Js.EnsureFastJsRun();
          Python.EnsureFastPyRun();
        }
      }

      if (pastTime++ > longInterval) { // 10s 一次
        pastTime = 0;

        // cpu 高占用重启
        if (DateTime.Now.Subtract(timeWatchCpu).TotalMilliseconds > 5000) {
          var max = 90;
          Runner.aThread = () => {
            if (WindowApi.cpuUsage(App.ProcessName) > max) {
              Runner.aThread = () => {
                for (var i = 0; i < 8; i++) {
                  timeWatchCpu = DateTime.Now;
                  if (WindowApi.cpuUsage(App.ProcessName) < max) return;
                  Thread.Sleep(1000);
                }
                // F.Restart();
              };
            }
          };
        }


        // 执行队列
        if (DoEach10SList.Count > 0) {
          var list2 = new List<Action>(DoEach10SList);
          F.RunUI(() => {
            foreach (var action in list2) {
              action.Invoke();
            }
          });
        }


        F.RunUI(() => { App.mainWindow.GetScreens(); });
        lock (RestResetGate) {
          if (!stopping) DB.SaveRuntimeHash(Channels.KeyFastVars, lastEyeshieldInputTimeKey,
            InputHook.lastInputTime.ToFileTime().ToString());
        }
        if (DurationLastInput() > restTime) { // 长时间空闲  ➞ 休息过
          if (isResting) {
            restLock(false);
          } else {
            ResetWatch(true);
          }

        }

        // 护眼
        Eyeshield();
      }
    }


    public static Stopwatch restStopwatch = new Stopwatch();

    /// <summary>
    /// 上一次休息到程序重启间隔
    /// </summary>
    public static long pastBeforeRestart = 0;

    private static volatile bool isResting = false;
    /// <summary>Whether a scheduled rest is currently in progress.</summary>
    public static bool IsResting => isResting;
    private static System.Windows.Window restMsgBox;

    /// <summary>
    /// 定时休息
    /// </summary>
    private static void Eyeshield() {
      var past = restStopwatch.ElapsedMilliseconds + pastBeforeRestart;
      if (isResting) {
        if (past >= restTime) {
          restLock(false);
        }
      } else if (Settings.EnableRest && past >= EyeshieldDelay) {
        restLock(true);
      }
    }

    /// <summary>Checks the process-lived signal held while an integration test is running.</summary>
    internal static bool IsIntegrationTestRestPaused() {
      if (!Mutex.TryOpenExisting(@"Local\FastGoTo.IntegrationTest.RestPause", out var signal)) return false;
      signal.Dispose();
      return true;
    }

    static string restflag = "__v5fx8";
    private static readonly object RestResetGate = new object();
    private static long restResetGeneration;
    private static bool explicitRestResetPending;

    /// <summary>Resets the live phase and immediately saves an explicit user or phase change.</summary>
    public static void resetWatch() {
      ResetWatch(false);
    }

    /// <summary>Resets live timing independently of noncritical idle snapshot persistence.</summary>
    private static void ResetWatch(bool deferPersistence) {
      long generation;
      lock (RestResetGate) {
        if (stopping) return;
        if (!deferPersistence) {
          restResetGeneration++;
          explicitRestResetPending = true;
        }
        generation = restResetGeneration;
      }
      Runner.aThread = () => {
        lock (RestResetGate) {
          if (stopping || generation != restResetGeneration || deferPersistence && isResting) return;
          pastBeforeRestart = 0;
          restStopwatch.Reset();
          restStopwatch.Restart();
          if (!deferPersistence) explicitRestResetPending = false;
          RefreshRestTimeToRedis(deferPersistence);
        }
      };
    }

    private static void restLock(bool isLock) {
      if (isResting == isLock) {
        return;
      }
      if (isLock && (IsIntegrationTestRestPaused())) return;

      resetWatch();
      if (isLock) {
        Runner.ThreadPoolUI(App.mainWindow, () => { restMsgBox = F.Show("", I18n.T("休息一下")); });
        using (var db = F.GetDbClient()) {
          db.Set(restflag, "1");
        }

        isResting = true;
        if (!App.mainWindow.IsLocked) {
          App.mainWindow.IsLocked = true;
        }
      } else {
        using (var db = F.GetDbClient()) {
          db.Set(restflag, "0");
        }

        isResting = false;
        Runner.ThreadPoolUI(App.mainWindow, () => {
          restMsgBox?.Close();
          restMsgBox = null;
        });
        App.mainWindow.IsLocked = false;
      }
    }


    static int osMsgIndex = 0;
    private static long processMemoryPhysicalBytes;
    private static readonly Dictionary<string, long> highProcessMemoryNotifications =
      new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Publishes high private-memory observations; request scripts own all handling decisions.</summary>
    private static void PublishHighProcessMemory() {
      if (processMemoryPhysicalBytes == 0) {
        try {
          using (var searcher = new System.Management.ManagementObjectSearcher(
              "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem"))
          using (var systems = searcher.Get()) {
            foreach (System.Management.ManagementObject system in systems) {
              using (system) processMemoryPhysicalBytes = Convert.ToInt64(system["TotalPhysicalMemory"]);
            }
          }
        } catch { return; }
      }
      if (processMemoryPhysicalBytes <= 0) return;
      var groups = new Dictionary<string, (long Bytes, int Count)>(StringComparer.OrdinalIgnoreCase);
      foreach (var process in Process.GetProcesses()) {
        using (process) {
          try {
            var name = process.ProcessName;
            var bytes = process.PrivateMemorySize64;
            if (bytes < 0) continue;
            groups.TryGetValue(name, out var group);
            groups[name] = (checked(group.Bytes + bytes), group.Count + 1);
          } catch (Exception error) when (error is System.ComponentModel.Win32Exception ||
              error is InvalidOperationException || error is NotSupportedException ||
              error is OverflowException || error is System.Security.SecurityException) { }
        }
      }
      foreach (var absent in highProcessMemoryNotifications.Keys.Where(name => !groups.ContainsKey(name)).ToArray())
        highProcessMemoryNotifications.Remove(absent);
      var now = Stopwatch.GetTimestamp();
      var published = 0;
      foreach (var group in groups) {
        var percent = group.Value.Bytes * 100.0 / processMemoryPhysicalBytes;
        if (percent < 37.5 || highProcessMemoryNotifications.TryGetValue(group.Key, out var last) &&
            (now - last) / (double)Stopwatch.Frequency < 60) continue;
        if (PublishRequest.of("processMemoryHigh", new {
          processName = group.Key, privateBytes = group.Value.Bytes, totalPhysicalBytes = processMemoryPhysicalBytes,
          memoryPercent = percent, thresholdPercent = 37.5, processCount = group.Value.Count,
          observedAtUtc = DateTime.UtcNow.ToString("O")
        }.ToJson())) highProcessMemoryNotifications[group.Key] = now;
        if (++published >= 16) break;
      }
    }

    /// <summary>
    /// 10s 执行一次
    /// 🔔 系统空闲时不执行
    /// </summary>
    private static void slownessThreadNotDoSpaceTime() {
      if (pastTime == 0) {
        // 高强度使用电脑提示
        HighStrengthTip();

        bool isVisibleFast = false;
        F.RunUI(() => { isVisibleFast = App.mainWindow.IsActive; });
        if (!isVisibleFast) {
          PumpWindowChanges(maintenance: true);
        }


        CloseWindow();

        // 执行队列
        if (DoEach10SButFreeList.Count > 0) {
          var list2 = new List<Action>(DoEach10SButFreeList);
          F.RunUI(() => {
            foreach (var action in list2) {
              action.Invoke();
            }
          });
        }


        PublishHighProcessMemory();
        if (osMsgIndex % 360 == 0) {
          try { SqliteStore.SweepExpired(); }
          catch (Exception error) { Log.ErrorOnlyLog("Store expiration sweep failed: " + error.GetType().Name); }
        }

        // 系统提醒
        if (osMsgIndex++ % 12 == 0) { // 2分钟 一次
          double useage = WindowApi.getMenoryRate();
          if (useage > 0.9) {
            Log.Show(I18n.T("内存占用率: ") + WindowApi.getMenoryRate());
          }
        }
      }
    }

    #endregion

    #region 休息

    private static int highStrengthTime; // 单位秒

    /// <summary>
    /// 高强度使用电脑 提示
    /// </summary>
    private static void HighStrengthTip() {
      lock (RestResetGate) {
        if (stopping) return;
        highStrengthTime += 10;
        var now = DateTime.Now;
        DB.SaveRuntimeCounter(Channels.HighStrengthTime, highStrengthTime, TimeSpan.FromHours(24 - now.Hour));
      }
    }


    /// <summary>
    /// 定时休息
    /// </summary>
    #endregion
  }
}


