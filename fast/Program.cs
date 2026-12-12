using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using FastBroker;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static class Program {
    internal static readonly Stopwatch StartupClock = Stopwatch.StartNew();
    internal static readonly string StartupId = Guid.NewGuid().ToString("N");
    internal static Exception DesktopFailure { get; private set; }
    internal static long IsolationMilliseconds { get; private set; }
    private static readonly I18nText RestartFailureText = new I18nText(
      "FastGoTo could not restart. Wait for the previous instance to finish closing, then open FastGoTo again.",
      "FastGoTo 未能重新启动。请等待旧实例退出，再重新打开 FastGoTo。",
      "FastGoTo 未能重新啟動。請等待舊執行個體結束，再重新開啟 FastGoTo。",
      "FastGoTo no pudo reiniciarse. Espera a que se cierre la instancia anterior y vuelve a abrir FastGoTo.",
      "FastGoTo を再起動できませんでした。以前のインスタンスが終了してから、もう一度開いてください。",
      "FastGoTo konnte nicht neu starten. Warten Sie, bis die vorherige Instanz beendet ist, und öffnen Sie FastGoTo erneut.",
      "FastGoTo n’a pas pu redémarrer. Attendez la fermeture de l’instance précédente, puis rouvrez FastGoTo.",
      ko: "FastGoTo를 다시 시작하지 못했습니다. 이전 인스턴스가 종료된 후 FastGoTo를 다시 여세요.");
    /// <summary>Prepares Core isolation before WPF can create windows or rendering threads.</summary>
    [STAThread]
    private static int Main(string[] args) {
      if (args.Length > 0 && args[0] == "--uninstall-user-data") return UninstallDataMaintenance.Run(args);
      if (args.Length > 0 && args[0] == "--record-setup-consent") return RecordSetupConsent(args);
      var restartFailure = WaitForPreviousHost(args);
      if (restartFailure != null) { ReportRestartFailure(restartFailure); return 2; }
      var exitCode = 2;
      try {
        var isolationWatch = Stopwatch.StartNew();
        try { FastBroker.CoreClient.PrepareDesktop(); }
        catch (Exception error) { DesktopFailure = error; }
        IsolationMilliseconds = isolationWatch.ElapsedMilliseconds;
        exitCode = RunApplication();
      } catch (Exception error) {
        // Startup diagnostics must not include private configuration or Core-controlled text.
        Console.Error.WriteLine("Fast startup failed before readiness: " + error.GetType().Name);
      } finally {
        FastBroker.CoreClient.Shutdown();
      }
      return exitCode;
    }

    /// <summary>Waits for the exact prior Host before preparing the Core desktop or acquiring application resources.</summary>
    private static string WaitForPreviousHost(string[] args) {
      const string prefix = "--resume-after=";
      var waits = args.Where(arg => arg.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
      if (waits.Length == 0) return null;
      if (waits.Length != 1) return "RESTART_ARGUMENT_INVALID";
      var parts = waits[0].Substring(prefix.Length).Split(':');
      if (parts.Length != 2 ||
          !uint.TryParse(parts[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid) ||
          pid == 0 || pid > int.MaxValue ||
          !long.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var created) ||
          created <= 0 || created > DateTime.MaxValue.Ticks)
        return "RESTART_ARGUMENT_INVALID";
      return InstanceHandoff.WaitForPreviousExecutable(pid, created);
    }

    /// <summary>Surfaces a relaunch failure using the same fixed diagnostic in the file log and dialog.</summary>
    internal static void ReportRestartFailure(string code) {
      AppUpdates.StartupDiagnostic("restart-handoff", StartupClock.ElapsedMilliseconds, "failed", code);
      var message = RestartFailureText.Get(I18n.NormalizeLocale(System.Globalization.CultureInfo.CurrentUICulture.Name));
      System.Windows.Forms.MessageBox.Show(message + "\n\n" + code, "FastGoTo",
        System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);
    }

    /// <summary>Accepts one post-install decision from the signed Setup running as the same desktop user.</summary>
    private static int RecordSetupConsent(string[] args) {
      if (args.Length != 2) return 2;
      try {
        var root = AppDomain.CurrentDomain.BaseDirectory;
        var fullAdministrator = InstallationScope.IsFullAdministratorMachineInstallation(root);
        if (fullAdministrator) {
          if (!string.Equals(typeof(Program).Assembly.Location, Path.Combine(root, "FastGoTo.exe"),
              StringComparison.OrdinalIgnoreCase)) return 2;
        } else InstallationScope.CurrentUser.DemandToken();
        using var pipe = InstallerConsentPipe.Connect(args[1]);
        using var sender = InstallerConsentPipe.GetServer(pipe);
        InstallerConsentPipe.DemandSameConsentUser(sender, fullAdministrator);
        using var installed = InstalledPackageLease.LockSetupConsent(root, AppUpdates.ReadInstalledPublicKey(), fullAdministrator);
        if (installed.Legal == null) return 2;
        InstallerConsentPipe.DemandImage(sender, installed.Legal.SetupSha256);
        using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
        if (InstallerConsentPipe.ReadString(reader, 64) != installed.ManifestSha256) return 2;
        var acceptedAtUtc = reader.ReadInt64();
        var locale = InstallerConsentPipe.ReadString(reader, 8);
        var region = installed.Legal.Regions == null ? null : InstallerConsentPipe.ReadString(reader, 6);
        if (acceptedAtUtc <= 0 || acceptedAtUtc > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
            !I18n.SupportedLocales.Contains(locale, StringComparer.Ordinal) || installed.Legal.GetDocuments(region, locale) == null) return 2;
        sender.DemandAlive();
        PendingSetupConsent.Save(installed.ManifestSha256, locale, region, acceptedAtUtc);
        return 0;
      } catch (Exception error) {
        var pathCode = error.Data["FastGoTo.StartupCode"] as string;
        var code = pathCode == "PATH_WRITERS_REJECTED" || pathCode == "PATH_OWNER_REJECTED" ||
          pathCode == "PATH_WORKSPACE_REJECTED" ? pathCode :
          error is UnauthorizedAccessException || error is System.Security.SecurityException ||
          error is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode == 5 ? "ACCESS_DENIED" : "FAILED";
        Console.Error.WriteLine("SETUP-CONSENT code=" + code);
        return 1;
      }
    }
    /// <summary>Keeps WPF initialization and its dependency loading after desktop preparation.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int RunApplication() {
      var app = new App();
      app.InitializeComponent();
      return app.Run();
    }
  }
}
