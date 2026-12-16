using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Management.Instrumentation;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using fast.cmds;
using fast.tools;
using fast.utils;
using Microsoft.Win32;
using ServiceStack.Text;
using Application = System.Windows.Application;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using Keyboard = fast.utils.Keyboard;
using MessageBox = System.Windows.Forms.MessageBox;
using Point = System.Drawing.Point;
using WindowApi = fast.utils.WindowApi;

namespace fast {
  /// <summary>
  /// App.xaml 的交互逻辑
  /// </summary>
  public partial class App : Application {
    private static readonly Dictionary<string, string> UnhandledExceptionText = new Dictionary<string, string> {
      ["ko"] = "처리되지 않은 예외:", ["en"] = "Unhandled exception:", ["zh-CN"] = "未处理异常:", ["zh-TW"] = "未處理的例外:",
      ["es"] = "Excepción no controlada:", ["ja"] = "未処理の例外:",
      ["de"] = "Unbehandelte Ausnahme:", ["fr"] = "Exception non gérée :"
    };
    public static bool OpenAfterRelease { get; private set; }
    internal static bool IsAuthenticatedFullAdministratorInstallation { get; private set; }
    internal static (IntPtr Window, uint Thread, uint Process) StartupSearchSource { get; private set; }
    private bool updateHandoff;
    private bool startupRecovery;
    private bool firstUseDeclined;
    private IDisposable installedRootLease;
    private IDisposable installedDataLease;
    private static readonly I18nText RunningInstallationText = new I18nText(
      "FastGoTo is already running. Wait for startup or exit the existing instance before starting this installation.",
      "FastGoTo 已在运行. 请等待启动完成, 或先退出已有实例后再启动此安装.",
      "FastGoTo 已在執行. 請等待啟動完成, 或先結束現有執行個體後再啟動此安裝.",
      "FastGoTo ya se está ejecutando. Espera al inicio o cierra la instancia existente antes de abrir esta instalación.",
      "FastGoTo は実行中です. 起動完了を待つか, 既存のアプリを終了してからこのインストールを起動してください.",
      "FastGoTo wird bereits ausgeführt. Warten Sie auf den Start oder beenden Sie die vorhandene Instanz.",
      "FastGoTo est déjà en cours d’exécution. Attendez son démarrage ou fermez l’instance existante.",
      ko: "FastGoTo가 이미 실행 중입니다. 시작이 완료될 때까지 기다리거나 기존 인스턴스를 종료한 후 이 설치본을 시작하세요.");

    /// <summary>Stops the running services before a user-requested host exit.</summary>
    internal static void ExitProgram() {
      using (var db = F.GetDbClient()) {
        db.Set("__isFastRunning", 1, TimeSpan.FromSeconds(3600));
      }
      GrpcMessageBus.Publish(Channels.ToStopJsServer, "");
      GrpcMessageBus.Publish(Channels.ToStopPyServer, System.Guid.NewGuid().ToString());
      Current.Shutdown();
    }

    /// <summary>
    /// 应用退出时释放托盘图标。
    /// </summary>
    protected override void OnExit(ExitEventArgs e) {
      if (firstUseDeclined) {
        InstanceHandoff.Stop();
        FastBroker.CoreClient.Shutdown();
        installedRootLease?.Dispose(); installedDataLease?.Dispose();
        logCleanupTimer?.Dispose(); mutex?.Dispose();
        base.OnExit(e);
        return;
      }
      if (!startupRecovery) ConfigurationRuntimeBridge.StopUnifiedBackup();
      if (startupRecovery || updateHandoff) {
        installedRootLease?.Dispose(); installedDataLease?.Dispose();
        logCleanupTimer?.Dispose(); mutex?.Dispose();
        base.OnExit(e);
        return;
      }
      if (Settings.TaskbarControlEnabled) WindowHelper.ShowTask();
      try { TaskThread.Stop(); }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("Final runtime state could not be captured: " + error.GetType().Name); }
        catch { }
        e.ApplicationExitCode = 2;
      }
      try { SaveBeforeExit(DB.StopRuntimeWrites); }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("Pending runtime state could not be saved: " + error.GetType().Name); }
        catch { }
        e.ApplicationExitCode = 2;
      }
      try { SaveBeforeExit(LicenseRuntime.Stop); }
      catch (Exception error) {
        try { Log.ErrorOnlyLog("Pending license usage could not be saved: " + error.GetType().Name); }
        catch { }
        e.ApplicationExitCode = 2;
      }
      if (!FastBroker.CoreClient.Shutdown()) {
        Log.Error("Core stopped, but its scratch cleanup could not be completed.");
      }
      JapaneseSearchManager.Stop();
      FormulaRuntimeManager.Stop();
      installedRootLease?.Dispose();
      installedDataLease?.Dispose();
      Notify.DisposeTrayIcon();
      logCleanupTimer?.Dispose();
      mutex?.Dispose();
      base.OnExit(e);
    }

    /// <summary>Retries one transient final-save failure while the database and Core are still available.</summary>
    private static void SaveBeforeExit(Action save) {
      try { save(); }
      catch { save(); }
    }

    /// <summary>
    /// 快捷/bin目录  (最后没有/)
    /// </summary>
    public static string appPath =
      new FileInfo(typeof(App).Assembly.Location).DirectoryName + "\\";
    public static readonly string writableRoot = GetWritableRoot(appPath,
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    public static string binDirectory = Path.Combine(writableRoot, "bin");
    public static string configFile = Path.Combine(writableRoot, "config.yml");

    /// <summary>Selects per-user storage only for a marked installed application.</summary>
    internal static string GetWritableRoot(string executableDirectory, string localApplicationData) {
      return File.Exists(Path.Combine(executableDirectory, "FastGoTo.install.json"))
        ? Path.Combine(localApplicationData, "FastGoTo") : executableDirectory;
    }

    /// <summary>Keeps installed temporary files and Core scratch outside the read-only application directory.</summary>
    internal static string GetTemporaryRoot(string executableDirectory, string userRoot, string systemTemp) {
      var portable = string.Equals(executableDirectory, userRoot, StringComparison.OrdinalIgnoreCase);
      return Path.Combine(portable ? systemTemp : userRoot, portable ? "FastGoTo" : "Temp") + Path.DirectorySeparatorChar;
    }

    /// <summary>Uses the existing local Node layout; only split installed seeds need a writable per-user copy.</summary>
    internal static string GetDefaultNodeProjectRoot(string executableDirectory, string userRoot) {
      var seedRoot = Path.GetFullPath(Path.Combine(executableDirectory, "fastjs"));
      if (string.Equals(executableDirectory, userRoot, StringComparison.OrdinalIgnoreCase)) return seedRoot;
      var splitRuntime = Path.Combine(executableDirectory, "fastjs-runtime", "fast.js");
      var nestedRuntime = Path.Combine(seedRoot, "node_modules", "fastjs-runtime", "fast.js");
      if (!File.Exists(splitRuntime) && File.Exists(nestedRuntime)) {
        RejectInstalledReparsePoints(seedRoot);
        RejectInstalledReparsePoints(nestedRuntime);
        RejectInstalledReparsePoints(Path.Combine(executableDirectory, "runtimes", "node-win-x64", "node.exe"));
        return seedRoot;
      }
      var required = new[] {
        "FastGoTo.install.json", "fastjs-runtime/fast.js", "fastjs-runtime/package.json",
        "fastjs/fast.js", "fastjs/package.json", "fastjs/utils/f.js"
      }.Select(relative => Path.Combine(executableDirectory, relative)).ToArray();
      if (!required.All(File.Exists)) return "";
      foreach (var path in required) RejectInstalledReparsePoints(path);
      RejectInstalledReparsePoints(Path.Combine(executableDirectory, "runtimes", "node-win-x64", "node.exe"));
      var projectRoot = Path.Combine(userRoot, "fastjs");
      RejectInstalledReparsePoints(projectRoot);
      return projectRoot;
    }
    /// <summary>Rejects symbolic links and junctions before using installed writable paths.</summary>
    private static void RejectInstalledReparsePoints(string path) {
      for (var current = new DirectoryInfo(Path.GetFullPath(path)); current != null; current = current.Parent) {
        if ((Directory.Exists(current.FullName) || File.Exists(current.FullName)) &&
            (File.GetAttributes(current.FullName) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Installed data paths cannot traverse a reparse point.");
      }
    }

    /// <summary>Copies generic installed starter files without replacing user edits or traversing junctions.</summary>
    private static void CopyMissingInstalledNodeFiles(string source, string destination) {
      RejectInstalledReparsePoints(source);
      RejectInstalledReparsePoints(destination);
      Directory.CreateDirectory(destination);
      RejectInstalledReparsePoints(destination);
      foreach (var file in Directory.GetFiles(source)) {
        var target = Path.Combine(destination, Path.GetFileName(file));
        RejectInstalledReparsePoints(file);
        RejectInstalledReparsePoints(target);
        if (File.Exists(target)) continue;
        try { File.Copy(file, target, false); }
        catch (IOException) {
          if (!File.Exists(target)) throw;
          RejectInstalledReparsePoints(target);
          continue;
        }
        RejectInstalledReparsePoints(target);
        File.SetAttributes(target, File.GetAttributes(target) & ~FileAttributes.ReadOnly);
      }
      foreach (var directory in Directory.GetDirectories(source))
        CopyMissingInstalledNodeFiles(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }

    /// <summary>Replaces only the unchanged v1.0.0/v1.0.1 factory package that omitted its library identity.</summary>
    private static void RepairLegacyInstalledStarter(string source, string destination) {
      var package = Path.Combine(destination, "package.json");
      RejectInstalledReparsePoints(package);
      if (!File.Exists(package)) return;
      const string legacyHash = "8d4b7a9e02cfefaafe3be2a312e4879970883ecf110f3fee32355f6c6fe4df3a";
      using (var input = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read))
      using (var sha = System.Security.Cryptography.SHA256.Create())
        if (BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant() != legacyHash) return;
      var template = Path.Combine(source, "package.json");
      RejectInstalledReparsePoints(template);
      var temporary = package + "." + System.Guid.NewGuid().ToString("N") + ".tmp";
      try {
        File.Copy(template, temporary, false);
        RejectInstalledReparsePoints(package);
        using (var input = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var sha = System.Security.Cryptography.SHA256.Create())
          if (BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant() != legacyHash)
            throw new InvalidDataException("STARTER-PROVISION stage=legacy-identity code=package-changed");
        File.Replace(temporary, package, null);
      } finally {
        if (File.Exists(temporary)) { RejectInstalledReparsePoints(temporary); File.Delete(temporary); }
      }
    }

    /// <summary>Creates an application-owned data directory without accepting redirected path components.</summary>
    internal static string EnsureRuntimeDirectory(string relative) {
      var directory = Path.Combine(writableRoot, relative);
      RejectInstalledReparsePoints(directory);
      try { Directory.CreateDirectory(directory); }
      catch (Exception error) when (error is UnauthorizedAccessException || error is IOException) {
        FastBroker.InstallationPathIssue.AtDirectory(error, directory);
        throw;
      }
      RejectInstalledReparsePoints(directory);
      return directory;
    }

    /// <summary>Creates required writable directories for both layouts and copies only installed seed files.</summary>
    private static void InitializeInstalledData() {
      foreach (var relative in new[] { "", "bin", "bin/data", "bin/event", "bin/hotkey", "bin/shortcut", "fast-notes", "bat", "Logs" }) {
        try { EnsureRuntimeDirectory(relative); }
        catch (Exception error) when ((relative == "bin/hotkey" || relative == "bin/shortcut") &&
            ((error is IOException && !(error is InvalidDataException)) || error is UnauthorizedAccessException)) {
          // The optional watcher retries this directory and reports its bounded degraded status.
        }
      }
      if (string.Equals(writableRoot, appPath, StringComparison.OrdinalIgnoreCase)) return;
      foreach (var relative in new[] { "bin/start_.bat", "bin/event/restart.bat", "bin/event/restart.ps1", "config.yml" }) {
        var source = Path.Combine(appPath, relative);
        var destination = Path.Combine(writableRoot, relative);
        RejectInstalledReparsePoints(source);
        RejectInstalledReparsePoints(destination);
        if (File.Exists(destination) || !File.Exists(source)) continue;
        // A migrated settings database must not import the shipped YAML again on subsequent starts.
        if (relative == "config.yml" && File.Exists(Path.Combine(writableRoot, "FastGoTo.db"))) continue;
        try { File.Copy(source, destination, false); }
        catch (IOException) {
          if (!File.Exists(destination)) throw;
          RejectInstalledReparsePoints(destination);
          continue;
        }
        RejectInstalledReparsePoints(destination);
        File.SetAttributes(destination, File.GetAttributes(destination) & ~FileAttributes.ReadOnly);
      }
      var nodeRoot = GetDefaultNodeProjectRoot(appPath, writableRoot);
      if (!string.IsNullOrWhiteSpace(nodeRoot) && !string.Equals(Path.GetFullPath(nodeRoot).TrimEnd(Path.DirectorySeparatorChar),
          Path.GetFullPath(Path.Combine(appPath, "fastjs")).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) {
        CopyMissingInstalledNodeFiles(Path.Combine(appPath, "fastjs"), nodeRoot);
        RepairLegacyInstalledStarter(Path.Combine(appPath, "fastjs"), nodeRoot);
      }
    }
    public static string LogDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo", "Logs");

    static StateBox _stateBox;
    static OkBox _okBox;
    static OkBox _cancelBox;

    /// <summary>按需创建状态提示窗口。</summary>
    public static StateBox stateBox {
      get {
        if (_stateBox != null) return _stateBox;
        if (Current.Dispatcher.CheckAccess()) _stateBox = new StateBox();
        else Current.Dispatcher.Invoke(() => _stateBox = _stateBox ?? new StateBox());
        return _stateBox;
      }
    }

    /// <summary>按需创建成功提示窗口。</summary>
    public static OkBox okBox {
      get {
        if (_okBox != null) return _okBox;
        if (Current.Dispatcher.CheckAccess()) _okBox = new OkBox();
        else Current.Dispatcher.Invoke(() => _okBox = _okBox ?? new OkBox());
        return _okBox;
      }
    }

    /// <summary>按需创建取消提示窗口。</summary>
    public static OkBox cancelBox {
      get {
        if (_cancelBox != null) return _cancelBox;
        if (Current.Dispatcher.CheckAccess()) _cancelBox = new OkBox(IconFont.prohibited, OkBoxColor.OrangeRed);
        else Current.Dispatcher.Invoke(() =>
          _cancelBox = _cancelBox ?? new OkBox(IconFont.prohibited, OkBoxColor.OrangeRed));
        return _cancelBox;
      }
    }
    public static string desktop;

    public static readonly bool isPc = SystemInformation.ComputerName.ToLower() == "pc";

    // static string temp = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) + "\\temp";
    static string temp = Path.GetTempPath(); // 已反斜杠结尾
    static string tempFastGoTo = GetTemporaryRoot(appPath, writableRoot, temp);

    public static string tempDir {
      get {
        var installed = !string.Equals(writableRoot, appPath, StringComparison.OrdinalIgnoreCase);
        if (installed) RejectInstalledReparsePoints(tempFastGoTo);
        if (!Directory.Exists(tempFastGoTo)) {
          try {
            if (installed) tempFastGoTo = FastBroker.CoreDeployment.CreateInstalledTemp(tempFastGoTo);
            else Directory.CreateDirectory(tempFastGoTo);
          } catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) {
            if (installed) {
              FastBroker.InstallationPathIssue.AtDirectory(e, tempFastGoTo);
              throw;
            }
            tempFastGoTo = Path.Combine(
              AppDomain.CurrentDomain.BaseDirectory,
              "temp",
              "FastGoTo"
            ) + "\\";
            try { Directory.CreateDirectory(tempFastGoTo); }
            catch (Exception fallback) when (fallback is IOException || fallback is UnauthorizedAccessException) {
              FastBroker.InstallationPathIssue.AtDirectory(fallback, tempFastGoTo);
              throw;
            }
          }
        }

        return tempFastGoTo;
      }

      set { }
    }

    public static Process nodejsProcess; // fast.js 服务程序进程ID
    public static Process pythonProcess; // fast.py 服务程序进程ID


    public static List<string> nodejsPids = new List<string>();
    public static readonly object nodejsPidsLock = new object();


    public static string EyeshieldImagesDir { get; set; }
    public static MainWindow mainWindow;
    public static Setting setting;


    public static double screenScaleSys = 1.0;
    public static double screenScale = 1.0;
    public static uint mainDpi = 0;


    /// <summary>
    /// 当前程序进程名
    /// </summary>
    public static string ProcessName = Process.GetCurrentProcess().ProcessName;

    /// <summary>
    /// 桌面句柄
    /// </summary>
    public static IntPtr DesktopHwnd;

    public static IntPtr DesktopChildHwnd;
    public static IntPtr DesktopGrandsonHwnd;

    /// <summary>
    /// 输入焦点的信息
    /// </summary>
    public static WindowApi.GUITHREADINFO? topInputInfo;

    private static IntPtr lastWindowHwnd;


    public static List<WindowApi.RECT> screenRects;
    public static WindowApi.RECT verticalScreen;


    /// <summary>
    /// 顶端窗口是否中文输入
    /// </summary>
    public static bool isTopChineseInput;


    public static Dictionary<IntPtr, bool> windowChineseInput = new Dictionary<IntPtr, bool>();

    public static IntPtr LastWindowHwnd {
      get { return lastWindowHwnd; }
      set {
        lastWindowHwnd = value;
        topInputInfo = WindowApi.GetGuiThreadInfo(lastWindowHwnd);
      }
    }

    private static string lastWindowsProcessName;

    public static FocusCmdContentBean topWindow; // 焦点窗口
    public static IntPtr topHwnd=IntPtr.Zero; // 焦点窗口
    public static string topTitle = ""; // 焦点窗口
    public static string topProcess = ""; // 焦点窗口
    public static IntPtr lastIdeaHwnd; // 焦点窗口

    /// <summary>
    /// 没有exe后缀
    /// </summary>
    public static string LastWindowsProcessName {
      get { return lastWindowsProcessName; }
      set {
        lastWindowsProcessName = value;
        BatVar.TopWindowProcessName = lastWindowsProcessName;
      }
    }

    private static string lastWindowsTitle;

    public static string LastWindowsTitle {
      get { return lastWindowsTitle; }
      set {
        lastWindowsTitle = value;
        BatVar.TopWindowTitle = lastWindowsTitle;
      }
    }


    public static void SetIco(Window window) {
      var streamResourceInfo = GetResourceStream(
        new Uri("pack://application:,,,/ico.ico"));
      if (streamResourceInfo != null) {
        var iconStream = streamResourceInfo.Stream;
        window.Icon = BitmapFrame.Create(iconStream);
      }
    }

    public App() {
      EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
        new RoutedEventHandler(ApplyDefaultWindowFont));
#if !DEBUG
      AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
      Current.DispatcherUnhandledException += App_DispatcherUnhandledException;
#endif


    }

    /// <summary>Implicit Window styles do not match subclasses. Supply the UI font only for unstyled text.</summary>
    private static void ApplyDefaultWindowFont(object sender, RoutedEventArgs e) {
      var window = (Window)sender;
      var source = DependencyPropertyHelper.GetValueSource(window, Window.FontFamilyProperty);
      if (source.BaseValueSource == BaseValueSource.Default && !source.IsCurrent)
        window.SetResourceReference(Window.FontFamilyProperty, "AppFontFamily");
    }

    static long totalMenoryG;

    public static long getTotalMenoryG() {
      if (totalMenoryG == 0) {
        totalMenoryG = WindowApi.getTotalMenoryG();
      }

      return totalMenoryG;
    }

    /// <summary>
    /// 未处理异常 全局异常处理
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e) {
      if (e.Exception.GetType() == typeof(FastException)) {
        Log.Error(e.Exception.Message);
        e.Handled = true;
        if (mainWindow == null) Shutdown(2);
        return;
      }

      if (e.Exception.GetType() == typeof(SilenceException)) {
        e.Handled = true;
        if (mainWindow == null) Shutdown(2);
        return;
      }

      if (!e.Handled) {
        Log.Error(I18n.TLong(UnhandledExceptionText) + " " + sender + " " + e.Exception);
      }

      e.Handled = true; // 该异常被处理了，不再作为UnhandledException抛出了。
      // A failed startup must not leave an invisible process holding the singleton lock.
      if (mainWindow == null) Shutdown(2);
    }

    void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e) {
      if (e.ExceptionObject?.GetType() == typeof(SilenceException)) {
        return;
      }

      Log.Error(I18n.TLong(UnhandledExceptionText) + " " + sender + " " + e.ExceptionObject);
    }


    // 单例
    // 默认打开文件
    Mutex mutex;
    private System.Threading.Timer logCleanupTimer;

    /// <summary>Deletes dated main-program logs older than the retention window.</summary>
    private static void CleanupOldLogs(string directory) {
      try {
        var cutoff = DateTime.Today.AddDays(-14);
        foreach (var file in Directory.EnumerateFiles(directory, "*.log*")) {
          var name = Path.GetFileName(file);
          if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{4}-\d{2}-\d{2}\.log(?:\.\d+)?$")) continue;
          if (!DateTime.TryParseExact(name.Substring(0, 10), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date) || date >= cutoff) continue;
          try { File.Delete(file); }
          catch (IOException) { }
          catch (UnauthorizedAccessException) { }
        }
      } catch (IOException) { }
      catch (UnauthorizedAccessException) { }
    }

    //        [STAThread]
    /// <summary>Records actual input to a foreground Host window for the signed-in device session.</summary>
    private static void OnInteractiveAccountInput(object sender, RoutedEventArgs args) {
      if (sender is Window window && window.IsActive) LicenseRuntime.NoteInteractiveAccountUse();
    }

    void App_Startup(object sender, StartupEventArgs e) {
      try {
        var logDirectory = LogDirectory;
        Directory.CreateDirectory(logDirectory);
        AppUpdates.StartupDiagnostic("launch", 0, e.Args.Contains("-autorun", StringComparer.OrdinalIgnoreCase) ? "logon" : "other");
        AppUpdates.StartupDiagnostic("desktop-isolation", Program.IsolationMilliseconds);
        CleanupOldLogs(logDirectory);
        logCleanupTimer = new System.Threading.Timer(_ => CleanupOldLogs(logDirectory), null, TimeSpan.FromDays(1), TimeSpan.FromDays(1));
      } catch (Exception error) {
        ShowStartupFailure("startup-log", FastBroker.InstallationPathIssue.AtDirectory(error, LogDirectory));
        return;
      }
      StartupSearchSource = WindowApi.CaptureSearchSource();
      bool ret;
      mutex = new Mutex(true, "ElectronicNeedleTherapySystem", out ret);
      if (!ret && !InstanceHandoff.IsCurrentExecutableRunning()) {
        ShowRunningInstallation(); Shutdown(0); return;
      }
      if (!ret && e.Args.Length == 0 && InstanceHandoff.Forward("--activate-recovery-only")) {
        Shutdown(0); return;
      }
      if (ret) {
        var stage = "desktop-isolation";
        try {
          if (Program.DesktopFailure != null) { ShowStartupFailure(stage, Program.DesktopFailure); return; }
          stage = "installed-root";
          installedRootLease = AppUpdates.MeasureStartup("installed-root", AppUpdates.LockInstalledRoot);
          stage = "shared-data";
          if (!AcquireInstalledDataLease()) { Shutdown(0); return; }
          stage = "update";
          if (AppUpdates.TryApplyAtStartup(e.Args) && loader.Js.StopBundledNodeForUpdate()) {
            updateHandoff = true; Shutdown(0); return;
          }
          stage = "installed-data";
          AppUpdates.MeasureStartup("installed-data", InitializeInstalledData);
          stage = "core-configure";
          AppUpdates.MeasureStartup("core-configure", InitializeCore);
          stage = "usage-recovery";
          if (!CheckUsageBeforeStartup(InstanceHandoff.Start)) { Shutdown(2); return; }
          stage = "first-use-consent";
          if (!ConfirmFirstUse(e.Args)) { firstUseDeclined = true; Shutdown(0); return; }
          JapaneseSearchManager.PublishLocaleHint(SettingsService.Snapshot().Locale);
          if (!JapaneseSearchManager.EnsureLocale(Settings.Locale)) { Shutdown(0); return; }
        }
        catch (Exception error) {
          var cleanup = Stopwatch.StartNew();
          var stopped = FastBroker.CoreClient.Shutdown();
          AppUpdates.StartupDiagnostic("core-failure-cleanup", cleanup.ElapsedMilliseconds, stopped ? "ok" : "failed",
            stopped ? "NONE" : "CORE_CLEANUP_FAILED");
          ShowStartupFailure(stage, error);
          return;
        }
        try { ScriptPackageInstaller.RecoverBeforeDiscovery(); }
        catch (Exception error) {
          // The installer latches recovery failures closed while unrelated Host features remain available.
          Log.ErrorOnlyLog("Script package recovery failed before discovery; package installation remains blocked until recovery: " + error.GetType().Name);
        }
        TaskThread.PrepareHostServices();
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewKeyDownEvent,
          new System.Windows.Input.KeyEventHandler(OnInteractiveAccountInput), true);
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseDownEvent,
          new MouseButtonEventHandler(OnInteractiveAccountInput), true);
        ThemeManager.Apply(Settings.Theme);
        FontManager.Apply(Settings.Font, Settings.CodeFont);
        // Status-bar definitions are plain command data; prepare Core while WPF constructs the window.
        Runner.aThread = () => { _ = fast.loader.StatusBarTool.mCmds.Count; };
        InstanceHandoff.Start();
        Exit += (source, eventArgs) => { ScriptPackageStartup.Stop(); InstanceHandoff.Stop(); LocalBridgeBootstrap.Stop(); };
      }


      OpenAfterRelease |= e.Args.Contains("--show-after-release");
      var forwardedArgs = e.Args.Where(arg => arg != "--show-after-release" &&
        !arg.StartsWith("--resume-after=", StringComparison.Ordinal) && !AppUpdates.IsInternalArgument(arg)).ToArray();

      // A cold Start Menu launch opens after window initialization. A warm launch uses the fixed instance command.
      var openMainOnStartup = ret && forwardedArgs.SequenceEqual(new[] { "--open", "main" });
      OpenAfterRelease |= openMainOnStartup;
      var packageRequest = ScriptPackageOpenRequest.Parse(forwardedArgs, out var packagePath);
      if (packageRequest == ScriptPackageOpenRequest.Kind.Invalid) {
        Console.Error.WriteLine("Invalid script package open arguments.");
        Shutdown(2);
        return;
      }
      if (packageRequest == ScriptPackageOpenRequest.Kind.Package) {
        // Package paths never enter DefaultOpen or any command/script executor.
        var accepted = false;
        if (ret) accepted = ScriptPackageStartup.QueueInstall(packagePath);
        else {
          var deadline = DateTime.UtcNow.AddSeconds(15);
          while (DateTime.UtcNow < deadline) {
            if (InstanceHandoff.ForwardPackage(packagePath)) { accepted = true; break; }
            Thread.Sleep(250);
          }
        }
        if (!accepted) {
          Console.Error.WriteLine("Script package preview could not be opened in the primary instance.");
          Shutdown(2);
          return;
        }
      } else if (!openMainOnStartup && forwardedArgs.Length > 0) {
        //        var proc = new Process();
        //        var isOutReading = true;
        //        proc.StartInfo.FileName = "start "+ e.Args[0];
        //        proc.StartInfo.UseShellExecute = false;
        //        proc.StartInfo.RedirectStandardError = true;
        //        proc.StartInfo.RedirectStandardInput = true;
        //        proc.StartInfo.RedirectStandardOutput = true;
        //        proc.Start();


        if (forwardedArgs[0] == "-autorun") {
          DB.Set("autorun", forwardedArgs[0], TimeSpan.FromSeconds(60));
        }

        var args = new StringBuilder();
        foreach (var arg in forwardedArgs) {
          if (args.Length == 0) {
            args.Append(arg);
          } else {
            args.Append(" ");
            args.Append(arg);
          }
        }


        var openArgs = args.ToString();
        Runner.Handler forward = () => {
          var deadline = DateTime.Now.AddSeconds(15);
          while (DateTime.Now < deadline) {
            if (ret && FixedOpenCommands.TryDispatch(openArgs, out var fixedAccepted)) {
              if (fixedAccepted) return;
              Thread.Sleep(100);
              continue;
            }
            if (ret && !TaskThread.IsGrpcServerStarted) {
              Thread.Sleep(100);
              continue;
            }
            if (ret ? GrpcMessageBus.Publish(Channels.DefaultOpen, openArgs) > 0 : InstanceHandoff.Forward(openArgs)) return;
            Thread.Sleep(500);
          }
        };
        if (ret) Runner.aThread = forward;
        else forward();
      }

      if (!ret) {
        Shutdown(0);
        return;
      }
      // Only the successfully initialized primary instance may construct MainWindow.
      StartupUri = new Uri("MainWindow.xaml", UriKind.Relative);
    }

    /// <summary>Serializes installed and portable Hosts because both use the same protected user database.</summary>
    private bool AcquireInstalledDataLease() {
      var installed = !string.Equals(writableRoot, appPath, StringComparison.OrdinalIgnoreCase);
      var fullAdministrator = installed && installedRootLease is FastBroker.InstalledPackageLease package &&
        package.AuthorizeFullAdministratorData(typeof(App).Assembly.Location, AppUpdates.ReadInstalledPublicKey);
      if (installed && FastBroker.InstallationScope.FromRoot(appPath).IsCurrentUser &&
          FastBroker.InstallationScope.IsInteractiveFullAdministrator())
        throw new UnauthorizedAccessException("This installation requires a normal Windows token.") {
          Data = { ["FastGoTo.StartupCode"] = "CURRENT_USER_TOKEN_REQUIRED" }
        };
      try {
        installedDataLease = UninstallDataMaintenance.AcquireDataLease(
          requireNormalToken: installed && !fullAdministrator, validatePrivateData: fullAdministrator);
      }
      catch (Exception error) when (FastBroker.InstallationPathIssue.FromException(error)?.Code == "PATH_IN_USE" &&
          Equals(error.Data["FastGoTo.SharedDataOperation"], "shared-data-host-lock")) {
        ShowRunningInstallation(); return false;
      }
      catch (UnauthorizedAccessException error) {
        FastBroker.InstallationPathIssue.AtDirectory(error, UninstallDataMaintenance.DataRoot);
        throw;
      }
      IsAuthenticatedFullAdministratorInstallation = fullAdministrator;
      return true;
    }

    /// <summary>Explains a shared-data owner conflict without forwarding requests to another installation.</summary>
    private static void ShowRunningInstallation() {
      MessageBox.Show(RunningInstallationText.Get(I18n.NormalizeLocale(System.Globalization.CultureInfo.CurrentUICulture.Name)),
        "FastGoTo", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>Collects a durable decision before starting ordinary services.</summary>
    private bool ConfirmFirstUse(string[] args) {
      var installed = installedRootLease as FastBroker.InstalledPackageLease;
      var legal = installed?.ReadLegal(AppUpdates.ReadInstalledPublicKey);
      if (legal == null) return true;
      PendingSetupConsent.Apply(installed);
      if (LicenseRuntime.HasFirstUseConsent(legal)) return true;
      AppUpdates.StartupDiagnostic("first-use-consent", 0, "dialog");
      var managedUpdate = AppUpdates.ReportFirstUseConsent(args, "waiting");
      var oldMode = ShutdownMode;
      ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
      try {
        var accepted = new FirstUseConsentWindow(legal).ShowDialog() == true;
        if (managedUpdate) {
          AppUpdates.ReportFirstUseConsent(args, accepted ? "accepted" : "declined");
          // Keep the exact candidate identity alive until the worker observes refusal and rolls back.
          if (!accepted) System.Threading.Thread.Sleep(TimeSpan.FromSeconds(305));
        }
        return accepted;
      } finally { MainWindow = null; ShutdownMode = oldMode; }
    }

    /// <summary>Explains a startup rejection using bounded codes, without displaying private exception text.</summary>
    private void ShowStartupFailure(string stage, Exception error) {
      startupRecovery = true;
      var deployment = error as FastBroker.CoreDeploymentException;
      var pathCode = error.Data["FastGoTo.StartupCode"] as string;
      var code = deployment?.Code ?? (pathCode == "PATH_WRITERS_REJECTED" || pathCode == "PATH_OWNER_REJECTED" ||
        pathCode == "PATH_WORKSPACE_REJECTED" || pathCode == "CURRENT_USER_TOKEN_REQUIRED" ? pathCode :
        error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode == 5
          ? "ACCESS_DENIED" : "STARTUP_FAILED");
      var source = code == "CURRENT_USER_TOKEN_REQUIRED" ? appPath :
        error.Data["FastGoTo.SharedDataOperation"] as string ?? deployment?.PathSource ?? "unknown";
      AppUpdates.StartupDiagnostic(stage, 0, "failed", code);
      var pathIssue = FastBroker.InstallationPathIssue.FromException(error, stage == "installed-data" ? writableRoot : null);
      var issueStage = error.Data["FastGoTo.StartupPhase"] as string;
      switch (issueStage) {
        case "desktop-isolation":
        case "core-runtime-root":
        case "installed-root":
        case "core-configure":
        case "installed-data":
        case "shared-data":
        case "startup-log":
        case "update":
        case "usage-recovery":
        case "first-use-consent":
          break;
        default:
          issueStage = stage;
          break;
      }
      ShutdownMode = ShutdownMode.OnExplicitShutdown;
      var recovery = new StartupRecoveryWindow(stage, code, source, pathIssue, issueStage);
      MainWindow = recovery;
      recovery.Closed += (sender, args) => Shutdown(2);
      recovery.Show();
    }


    /// <summary>Starts the same executable after graceful host exit without invoking an external restart script.</summary>
    internal static void RestartHost(bool showMain) {
      try {
        using (var current = Process.GetCurrentProcess()) {
          var start = new ProcessStartInfo(typeof(App).Assembly.Location) {
            UseShellExecute = false,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory,
            Arguments = FormattableString.Invariant($"--resume-after={current.Id}:{current.StartTime.ToUniversalTime().Ticks}") +
              (showMain ? " --open main" : "")
          };
          using (var child = Process.Start(start)) {
            if (child == null) throw new InvalidOperationException("Host restart unavailable.");
          }
        }
      } catch (Exception error) when (error is InvalidOperationException || error is System.ComponentModel.Win32Exception) {
        var code = error is System.ComponentModel.Win32Exception native ? "WIN32_" + native.NativeErrorCode : "RESTART_LAUNCH_FAILED";
        Program.ReportRestartFailure(code);
        return;
      }
      Current.Shutdown();
    }

    /// <summary>Selects the Core deployment path at build time; both paths use the same sandbox.</summary>
    private static void InitializeCore() {
      InitializeCore((Current as App)?.installedRootLease as FastBroker.InstalledPackageLease);
    }

    /// <summary>Initializes Core from the installed package lease or the existing portable root.</summary>
    private static void InitializeCore(FastBroker.InstalledPackageLease installed) {
      FastBroker.CoreClient.DiagnosticReceived -= ShowCoreDiagnostic;
      FastBroker.CoreClient.DiagnosticReceived += ShowCoreDiagnostic;
      FastBroker.CoreClient.PerformanceMeasured -= AppUpdates.RecordCorePerformance;
      FastBroker.CoreClient.PerformanceMeasured += AppUpdates.RecordCorePerformance;
      if (installed != null) tempFastGoTo = installed.SelectHostTemporaryDirectory(tempFastGoTo);
      var source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "core");
#if RELEASE
      var coreAssets = AppUpdates.MeasureStartup("core-runtime-root", () => installed == null
        ? FastBroker.CoreDeployment.Prepare(source) : installed.PrepareInstalledCore(AppUpdates.ReadInstalledPublicKey));
#else
      var coreAssets = AppUpdates.MeasureStartup("core-runtime-root", () => FastBroker.CoreDeployment.PrepareDebug(source));
#endif
      var japaneseSearchRoot = JapaneseSearchManager.Initialize(coreAssets);
      FastBroker.CoreClient.Initialize(coreAssets, tempDir, japaneseSearchRoot);
      LicenseRuntime.Configure();
    }

    /// <summary>Displays untrusted Core diagnostics as literal text without resource or action authority.</summary>
    private static void ShowCoreDiagnostic(FastContracts.CoreDiagnostic diagnostic) {
      if (diagnostic.OnlyLog) {
        Log.ErrorOnlyLog(diagnostic.Message);
        return;
      }
      var message = diagnostic.Message;
      if (!string.IsNullOrWhiteSpace(diagnostic.FromFile) && diagnostic.FromLine > 0) {
        message += "\n" + diagnostic.FromFile + ":" + diagnostic.FromLine;
      }
      mainWindow?.ResultHandler(new fast.utils.ResultBean {
        Title = diagnostic.Title,
        Info = diagnostic.IsError ? null : message,
        Error = diagnostic.IsError ? message : null,
        IsPlainText = true,
        Tag = diagnostic.Tag
      });
    }
    static String lastExplorerPath;
    static readonly object explorerPathTaskLock = new object();
    static Task<string> explorerPathTask;
    static IntPtr explorerPathTaskHwnd;

    /// <summary>
    /// 当前路径 资源管理器
    /// </summary>
    /// <returns></returns>
    public static string GetExplorerPath() {
      // UI 线程只能读取缓存，避免同步 COM 查询阻塞窗口显示。
      if (Current != null && Current.Dispatcher.CheckAccess()) {
        return lastExplorerPath ?? "";
      }

      // 同一个 Explorer 窗口内切换目录时，窗口句柄不会变化，因此不能按窗口切换缓存路径。
      lastExplorerPath = GetExplorerPath(lastWindowHwnd);
      return lastExplorerPath;
    }

    public static Task<string> GetExplorerPathAsync() {
      return GetExplorerPathAsync(lastWindowHwnd);
    }

    public static Task<string> GetExplorerPathAsync(IntPtr hwnd) {
      if (hwnd == IntPtr.Zero) {
        return Task.FromResult("");
      }

      lock (explorerPathTaskLock) {
        if (explorerPathTask != null && !explorerPathTask.IsCompleted &&
            explorerPathTaskHwnd == hwnd) {
          return explorerPathTask;
        }

        explorerPathTaskHwnd = hwnd;
        explorerPathTask = Task.Run(() => {
          var path = GetExplorerPath(hwnd);
          if (lastWindowHwnd == hwnd) {
            lastExplorerPath = path;
          }

          return path;
        });

        return explorerPathTask;
      }
    }

    public static string GetCachedExplorerPath() {
      return lastExplorerPath ?? "";
    }

    public static string GetExplorerPath(IntPtr hwnd) {
      var path = GetExplorerPathCore(hwnd);
      if (lastWindowHwnd == hwnd) {
        lastExplorerPath = path;
      }

      return path;
    }

    public static IntPtr FindExplorerWindow(string directoryPath) {
      if (string.IsNullOrWhiteSpace(directoryPath)) {
        return IntPtr.Zero;
      }

      string targetPath;
      try {
        targetPath = Path.GetFullPath(directoryPath)
          .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
      } catch {
        return IntPtr.Zero;
      }

      object shellApplication = null;
      object shellWindows = null;
      try {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType == null) {
          return IntPtr.Zero;
        }

        shellApplication = Activator.CreateInstance(shellType);
        shellWindows = InvokeComMember(shellApplication, "Windows", BindingFlags.InvokeMethod);
        if (shellWindows == null) {
          return IntPtr.Zero;
        }

        var count = Convert.ToInt32(InvokeComMember(shellWindows, "Count", BindingFlags.GetProperty));
        for (var i = count - 1; i >= 0; i--) {
          object explorerWindow = null;
          try {
            explorerWindow = InvokeComMember(shellWindows, "Item", BindingFlags.InvokeMethod, i);
            if (explorerWindow == null) {
              continue;
            }

            var locationUrl = Convert.ToString(
              InvokeComMember(explorerWindow, "LocationURL", BindingFlags.GetProperty));
            var explorerPath = GetFileSystemPath(locationUrl);
            if (string.IsNullOrWhiteSpace(explorerPath)) {
              continue;
            }

            explorerPath = Path.GetFullPath(explorerPath)
              .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(explorerPath, targetPath, StringComparison.OrdinalIgnoreCase)) {
              continue;
            }

            var hwnd = Convert.ToInt64(
              InvokeComMember(explorerWindow, "HWND", BindingFlags.GetProperty));
            return new IntPtr(hwnd);
          } catch {
          }
        }
      } catch (Exception e) {
        Log.Error(e);
      }

      return IntPtr.Zero;
    }

    private static string GetExplorerPathCore(IntPtr hwnd) {
      if (hwnd == IntPtr.Zero) {
        return "";
      }

      if (DesktopHwnd == hwnd || IsDesktopProcess(hwnd)) {
        return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
      }

      var addressTitle = "";
      var addressPath = "";
      WindowApi.EnumChildWindows(hwnd, (childHwnd, _) => {
        if (!string.Equals(WindowApi.GetClassName(childHwnd), "ToolbarWindow32",
              StringComparison.Ordinal)) {
          return true;
        }

        var title = WindowApi.GetTitle(childHwnd);
        if (string.IsNullOrWhiteSpace(title)) {
          return true;
        }

        var separator = title.IndexOf(':');
        if (separator <= 1) {
          separator = title.IndexOf('：');
        }
        if (separator <= 0) {
          return true;
        }

        addressTitle = title;
        addressPath = F.GetCache<string>("explorer-address:" + title) ??
                      GetPathFromExplorerAddressTitle(title);
        return string.IsNullOrWhiteSpace(addressPath);
      }, IntPtr.Zero);

      if (!string.IsNullOrWhiteSpace(addressPath)) {
        return addressPath;
      }

      object shellApplication = null;
      object shellWindows = null;

      try {
        var shellType = Type.GetTypeFromProgID("Shell.Application");
        if (shellType == null) {
          return "";
        }

        shellApplication = Activator.CreateInstance(shellType);
        shellWindows = InvokeComMember(shellApplication, "Windows", BindingFlags.InvokeMethod);
        if (shellWindows == null) {
          return "";
        }

        var count = Convert.ToInt32(InvokeComMember(shellWindows, "Count", BindingFlags.GetProperty));
        for (var i = 0; i < count; i++) {
          object explorerWindow = null;

          try {
            explorerWindow = InvokeComMember(shellWindows, "Item", BindingFlags.InvokeMethod, i);
            if (explorerWindow == null) {
              continue;
            }

            var explorerHwnd = Convert.ToInt64(
              InvokeComMember(explorerWindow, "HWND", BindingFlags.GetProperty));
            if (explorerHwnd != hwnd.ToInt64()) {
              continue;
            }

            var locationUrl = Convert.ToString(
              InvokeComMember(explorerWindow, "LocationURL", BindingFlags.GetProperty));
            var path = GetFileSystemPath(locationUrl);
            if (!string.IsNullOrWhiteSpace(path) && !string.IsNullOrWhiteSpace(addressTitle)) {
              F.SetCache("explorer-address:" + addressTitle, path);
            }

            return path;
          } catch (Exception e) {
            // Explorer 窗口可能正在关闭，单个窗口读取失败不影响其它窗口。
            if (!IsIgnorableExplorerComException(e)) {
              Log.Error(e);
            }
          }
        }
      } catch (Exception e) {
        Log.Error(e);
      }

      return "";
    }

    /// <summary>
    /// 从 Explorer 地址栏标题中提取本地或 UNC 路径。
    /// </summary>
    private static string GetPathFromExplorerAddressTitle(string title) {
      for (var i = 0; i < title.Length; i++) {
        var isDrivePath = i + 2 < title.Length && char.IsLetter(title[i]) &&
                          title[i + 1] == ':' && (title[i + 2] == '\\' || title[i + 2] == '/');
        var isUncPath = i + 1 < title.Length && title[i] == '\\' && title[i + 1] == '\\';
        if (!isDrivePath && !isUncPath) {
          continue;
        }

        var path = title.Substring(i).Trim();
        F.SetCache("explorer-address:" + title, path);
        return path;
      }

      return "";
    }

    private static bool IsIgnorableExplorerComException(Exception exception) {
      while (exception is TargetInvocationException && exception.InnerException != null) {
        exception = exception.InnerException;
      }

      return exception is COMException comException &&
        comException.ErrorCode == unchecked((int)0x80004005);
    }

    private static object InvokeComMember(object target, string memberName,
      BindingFlags bindingFlags, params object[] args) {
      return target.GetType().InvokeMember(memberName, bindingFlags, null, target, args);
    }

    private static string GetFileSystemPath(string locationUrl) {
      if (string.IsNullOrWhiteSpace(locationUrl)) {
        return "";
      }

      Uri location;
      if (!Uri.TryCreate(locationUrl, UriKind.Absolute, out location) || !location.IsFile) {
        // This PC、库等虚拟 Shell 位置没有对应的文件系统目录。
        return "";
      }

      return location.LocalPath;
    }

    private static bool IsDesktopProcess(IntPtr hwnd) {
      try {
        return string.Equals(WindowApi.GetProcess(hwnd).ProcessName,
          "360DesktopLite64", StringComparison.OrdinalIgnoreCase);
      } catch (ArgumentException) {
        return false;
      } catch (Exception e) {
        Log.Error(e);
        return false;
      }
    }

    public static void getSelectFilePathFromExplorer(EventHandler successHandler, EventHandler errorHandler) {
      utils.Runner.ThreadUI(mainWindow, () => {
        Thread.Sleep(100);
        WindowApi.EmptyClipboard();

        var isOk = false;
        for (int i = 0; i < 5; i++) {
          InputKeys.Input("ctrl c");
          Thread.Sleep(200);

          if (Clipboard.ContainsData(DataFormats.FileDrop)) {
            for (int j = 0; j < 5; j++) {
              var d = Clipboard.GetData(DataFormats.FileDrop) as string[];
              if (d != null) {
                isOk = true;
                successHandler?.Invoke(d[0], null);
                break;
              }
            }
          }
        }

        if (!isOk) {
          errorHandler?.Invoke(null, null);
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "경로를 복사하지 못했습니다!", ["en"] = "Failed to copy path!", ["zh-CN"] = "复制路径失败!", ["zh-TW"] = "複製路徑失敗!",
            ["es"] = "No se pudo copiar la ruta.", ["ja"] = "パスのコピーに失敗しました。",
            ["de"] = "Pfad konnte nicht kopiert werden.", ["fr"] = "Impossible de copier le chemin."
          }));
        }
      });
    }


    public static void KillProcess(string processName) {
      Process myproc = new Process();
      //得到所有打开的进程   
      try {
        foreach (Process thisproc in Process.GetProcessesByName(processName)) {
          //找到程序进程,kill之。
          if (!thisproc.CloseMainWindow()) {
            thisproc.Kill();
          }
        }
      } catch (Exception Exc) {
        Log.Error(Exc.Message);
      }
    }

    public static void KillProcess(int pid) {
      Process myproc = new Process();
      //得到所有打开的进程   
      try {
        foreach (Process thisproc in Process.GetProcesses()) {
          if (thisproc.Id == pid) {
            //找到程序进程,kill之。
            if (!thisproc.CloseMainWindow()) {
              thisproc.Kill();
            }
          }
        }
      } catch (Exception Exc) {
        Log.Error(Exc.Message);
      }
    }
  }
}
