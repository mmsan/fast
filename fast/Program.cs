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
    /// <summary>Prepares Core isolation before WPF can create windows or rendering threads.</summary>
    [STAThread]
    private static int Main(string[] args) {
      if (args.Length > 0 && args[0] == "--uninstall-user-data") return UninstallDataMaintenance.Run(args);
      if (args.Length > 0 && args[0] == "--record-setup-consent") return RecordSetupConsent(args);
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

    /// <summary>Accepts one post-install decision from the signed Setup running as this profile's normal user.</summary>
    private static int RecordSetupConsent(string[] args) {
      if (args.Length != 2) return 2;
      try {
        InstallationScope.CurrentUser.DemandToken();
        using var pipe = InstallerConsentPipe.Connect(args[1]);
        using var sender = InstallerConsentPipe.GetServer(pipe);
        InstallerConsentPipe.DemandSameNormalUser(sender);
        var root = AppDomain.CurrentDomain.BaseDirectory;
        using var installed = InstalledPackageLease.Acquire(root, AppUpdates.ReadInstalledPublicKey());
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
        App.RecordSetupConsent(installed, locale, region, acceptedAtUtc);
        return 0;
      } catch (Exception error) {
        Console.Error.WriteLine("SETUP-CONSENT code=" + error.GetType().Name);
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
