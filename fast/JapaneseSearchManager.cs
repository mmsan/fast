using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using FastInstaller;

namespace fast {
  /// <summary>Prepares the signed optional Japanese search package before a Japanese locale becomes active.</summary>
  internal static class JapaneseSearchManager {
    private static readonly SemaphoreSlim Preparation = new SemaphoreSlim(1, 1);
    private static string appRoot;
    private static string publicKey;
    private static ReleaseDownload release;
    private static JapaneseSearchPackage package;
    private static volatile bool ready;

    internal static long DownloadSize => release?.Manifest.JapaneseSearch?.Archive.Size ?? 0;

    /// <summary>Binds the installed release's immutable cache path before the Core session is configured.</summary>
    internal static string Initialize(string coreRoot) {
      if (File.Exists(Path.Combine(coreRoot, "FastGoTo.Japanese.Kuromoji.dll"))) {
        ready = true;
        return null;
      }
      appRoot = Path.GetDirectoryName(typeof(JapaneseSearchManager).Assembly.Location);
      using (var stream = typeof(JapaneseSearchManager).Assembly.GetManifestResourceStream("FastGoTo.UpdatePublicKey.xml"))
      using (var reader = new StreamReader(stream)) publicKey = reader.ReadToEnd();
      release = JapaneseSearchPackage.ReadInstalledRelease(appRoot, publicKey);
      if (release.Manifest.JapaneseSearch == null) return null;
      return JapaneseSearchPackage.GetCacheRoot(release.Manifest.JapaneseSearch);
    }

    /// <summary>Uses the existing dispatcher during startup and settings changes while package work runs asynchronously.</summary>
    internal static bool EnsureLocale(string locale, Window owner = null) {
      if (I18n.NormalizeLocale(locale) != "ja" || ready) return true;
      var application = Application.Current;
      var previousMainWindow = application.MainWindow;
      var previousShutdownMode = application.ShutdownMode;
      application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
      try {
        var dialog = new JapaneseSearchDownloadDialog { Owner = owner,
          WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner };
        return dialog.ShowDialog() == true;
      } finally {
        application.MainWindow = previousMainWindow;
        application.ShutdownMode = previousShutdownMode;
      }
    }

    /// <summary>Rejects noninteractive commits before persistence when the selected locale cannot index Japanese names.</summary>
    internal static void RequireReady(string locale) {
      if (I18n.NormalizeLocale(locale) == "ja" && !ready)
        throw new InvalidOperationException("JAPANESE-SEARCH code=readiness");
    }

    /// <summary>Publishes only the saved language choice for a future initiating-user installer, without changing protected state.</summary>
    internal static void PublishLocaleHint(string rawLocale, bool atStartup = false) {
      try {
        var locale = string.IsNullOrWhiteSpace(rawLocale) ? "system" : I18n.NormalizeLocale(rawLocale);
        if (JapaneseSearchPackage.ReadLocaleHint() == locale) return;
        JapaneseSearchPackage.WriteLocaleHint(locale);
      } catch (Exception) {
        if (atStartup && !AppUpdates.DiagnosticTimingEnabled) return;
        try { Log.log.Warn("JAPANESE-SEARCH code=locale-hint-write"); }
        catch { }
      }
    }

    /// <summary>Verifies a cached component or downloads its signed version, then grants only the prebound Core directory.</summary>
    internal static async Task PrepareAsync(CancellationToken cancellation, Action<long> progress) {
      await Preparation.WaitAsync(cancellation).ConfigureAwait(false);
      JapaneseSearchPackage prepared = null;
      try {
        if (ready) return;
        if (release == null) throw new InvalidOperationException("JAPANESE-SEARCH code=metadata");
        try { prepared = JapaneseSearchPackage.OpenLocal(appRoot, publicKey, release); }
        catch (InvalidDataException) { /* Repair only the exact signed Japanese package. */ }
        if (prepared == null) {
          var configuration = SourceConfiguration.Load(Path.Combine(appRoot, "FastGoToSetup.sources.json"));
          prepared = await JapaneseSearchPackage.PrepareAsync(appRoot, configuration, publicKey, cancellation,
            release, progress).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        // Enabling Core commits the prepared lease; late cancellation cannot undo that grant.
        FastBroker.CoreClient.EnableJapaneseSearch();
        package = prepared;
        prepared = null;
        ready = true;
      } finally {
        prepared?.Dispose();
        Preparation.Release();
      }
    }

    /// <summary>Releases the verified cache lease only after the Core process has exited.</summary>
    internal static void Stop() {
      package?.Dispose();
      package = null;
    }
  }
}
