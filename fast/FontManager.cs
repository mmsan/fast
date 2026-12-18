using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using FastInstaller;
using fast.common;
using fast.utils;

namespace fast {
  /// <summary>Loads the configurable UI and code font stacks.</summary>
  static class FontManager {
    const string BuiltInFonts = "./Resources/#iconfont,./Resources/#fast,./Resources/#fast2";
    static readonly Uri ResourceBaseUri = new Uri("pack://application:,,,/");
    public const string DefaultFonts = "Consolas";
    public const string DefaultCodeFonts = "Consolas";
    static readonly object DownloadGate = new object();
    static readonly CancellationTokenSource Stopping = new CancellationTokenSource();
    static readonly Dictionary<string, FontFamily> Families = new Dictionary<string, FontFamily>(StringComparer.Ordinal);
    static readonly Dictionary<string, NotoFontPackage> Leases = new Dictionary<string, NotoFontPackage>(StringComparer.Ordinal);
    static string requestedLocale = I18n.NormalizeLocale(null);
    static string requestedVariant = FontRelease.FromLocale(null);
    static bool explicitLocale;
    static long selectionSequence;
    static int generation;
    static CancellationTokenSource activeDownload;
    static bool downloading;
    static bool observing;
    static DateTime retryAfter;
    static Timer retryTimer;
    public static FontFamily ChineseFont { get; private set; }
    public static event EventHandler FontAvailabilityChanged;

    /// <summary>Returns verified families for picker previews and explicit saved font names.</summary>
    public static IEnumerable<KeyValuePair<string, FontFamily>> AvailableFallbackFonts {
      get {
        lock (DownloadGate)
          return Families.Select(pair => new KeyValuePair<string, FontFamily>(FontRelease.FamilyName(pair.Key), pair.Value)).ToArray();
      }
    }

    public static string CurrentFonts { get; private set; } = DefaultFonts;
    public static string CurrentCodeFonts { get; private set; } = DefaultCodeFonts;

    /// <summary>Resolves the normal default UI stack from installed fonts before settings are readable. The window owns the returned file lease.</summary>
    internal static FontFamily GetStartupFontFamily(string locale, out IDisposable lease) {
      locale = I18n.NormalizeLocale(locale);
      var variant = FontRelease.FromLocale(locale);
      lease = null;
      NotoFontPackage local = null;
      try {
        var fallback = FindSystemFont(variant);
        if (fallback == null) {
          var root = Path.GetDirectoryName(typeof(FontManager).Assembly.Location);
          local = NotoFontPackage.OpenLocal(root, ReadPublicKey(), variant);
          if (local != null) fallback = LoadApplicationFont(local.FontPath, variant);
        }
        var stack = CreateFontFamily(DefaultFonts, locale, variant, fallback);
        lease = local;
        local = null;
        return stack;
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
        error is System.Security.Cryptography.CryptographicException || error is FormatException || error is InvalidDataException) {
        return CreateFontFamily(DefaultFonts, locale, variant, null);
      } finally { local?.Dispose(); }
    }

    /// <summary>Applies the font stacks from the active settings model.</summary>
    public static void ApplyConfigured(string path) {
      Apply(Settings.Font, Settings.CodeFont);
    }

    /// <summary>Applies UI and code font stacks to application resources.</summary>
    public static void Apply(string fonts, string codeFonts) {
      if (Application.Current == null) return;
      CurrentFonts = Normalize(fonts, DefaultFonts);
      CurrentCodeFonts = Normalize(codeFonts, DefaultCodeFonts);
      var normalStartup = Application.Current is App;
      var nextLocale = normalStartup ? Settings.Locale : I18n.NormalizeLocale(null);
      var nextVariant = FontRelease.FromLocale(nextLocale);
      var nextExplicitLocale = normalStartup && !string.IsNullOrWhiteSpace(SettingsService.Snapshot().Locale);
      lock (DownloadGate) {
        requestedLocale = nextLocale;
        explicitLocale = nextExplicitLocale;
        if (requestedVariant != nextVariant) {
          requestedVariant = nextVariant;
          generation++;
          retryAfter = DateTime.MinValue;
          activeDownload?.Cancel();
          Families.TryGetValue(nextVariant, out var family);
          ChineseFont = family;
        }
      }
      RefreshResources();
      if (normalStartup) ReportSelection();
      if (!observing && normalStartup) {
        observing = true;
        Application.Current.Activated += (sender, args) => QueueFontPreparation();
        Application.Current.Exit += (sender, args) => {
          Stopping.Cancel();
          retryTimer?.Dispose();
          foreach (var lease in Leases.Values) lease.Dispose();
          Leases.Clear();
        };
      }
      if (normalStartup) QueueFontPreparation();
    }

    /// <summary>Updates dynamic resources without changing the configured font names.</summary>
    static void RefreshResources() {
      Application.Current.Resources["AppFontFamily"] = CreateFontFamily(CurrentFonts, requestedLocale, requestedVariant, ChineseFont);
      Application.Current.Resources["CodeFontFamily"] = CreateFontFamily(CurrentCodeFonts, requestedLocale, requestedVariant, ChineseFont);
    }

    /// <summary>Preserves explicit user fonts and appends the active locale's implicit fallback.</summary>
    static FontFamily CreateFontFamily(string fonts, string locale, string variant, FontFamily fallback) {
      var available = AvailableFallbackFonts.ToArray();
      var sources = fonts.Split(',').Select(font => {
        var name = font.Trim();
        return available.FirstOrDefault(pair => string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)).Value?.Source ?? name;
      }).Where(font => !string.IsNullOrWhiteSpace(font))
        .Concat(fallback == null ? new string[0] : new[] { fallback.Source })
        .Concat(WindowsFallbacks(locale, variant).Split(',')).Distinct(StringComparer.OrdinalIgnoreCase);
      return new FontFamily(ResourceBaseUri, BuiltInFonts + "," + string.Join(",", sources));
    }

    /// <summary>Uses Windows families appropriate to the selected UI language while Noto is unavailable.</summary>
    static string WindowsFallbacks(string locale, string variant) {
      // Korean uses installed Windows fonts; the signed optional inventory remains unchanged.
      if (locale == "ko") return "Malgun Gothic,맑은 고딕,Gulim,Global User Interface";
      if (variant == "tc") return "Microsoft JhengHei UI,Microsoft JhengHei,PMingLiU,Global User Interface";
      if (variant == "jp") return "Yu Gothic UI,Yu Gothic,Meiryo,MS Gothic,Global User Interface";
      if (variant == "sc") return "Microsoft YaHei UI,Microsoft YaHei,SimSun,Global User Interface";
      return "Segoe UI,Arial,Global User Interface";
    }

    /// <summary>Coalesces activation and timer retries without blocking startup or repeating dialogs.</summary>
    static void QueueFontPreparation() {
      string variant;
      int capturedGeneration;
      CancellationTokenSource cancellation;
      lock (DownloadGate) {
        if (downloading || ChineseFont != null || Stopping.IsCancellationRequested || DateTime.UtcNow < retryAfter) return;
        downloading = true;
        variant = requestedVariant;
        capturedGeneration = generation;
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(Stopping.Token);
        cancellation.CancelAfter(TimeSpan.FromMinutes(2));
        activeDownload = cancellation;
      }
      _ = Task.Run(() => PrepareFontAsync(variant, capturedGeneration, cancellation));
    }

    /// <summary>Prefers the system font, then an authenticated local group, then the existing release downloader.</summary>
    static async Task PrepareFontAsync(string variant, int capturedGeneration, CancellationTokenSource cancellation) {
      NotoFontPackage local = null;
      var retryCurrent = false;
      try {
        var system = FindSystemFont(variant);
        if (system != null) {
          await PublishFontAsync(system, null, variant, capturedGeneration).ConfigureAwait(false);
        } else {
          await DiscoverLocalFontsAsync(capturedGeneration, cancellation.Token).ConfigureAwait(false);
          lock (DownloadGate) {
            if (capturedGeneration != generation || Families.ContainsKey(variant)) return;
          }
          var root = Path.GetDirectoryName(typeof(FontManager).Assembly.Location);
          var publicKey = ReadPublicKey();
          try { local = NotoFontPackage.OpenLocal(root, publicKey, variant); }
          catch (InvalidDataException) { /* Repair only the fixed group through the authenticated downloader. */ }
          if (local == null) {
            var configuration = SourceConfiguration.Load(Path.Combine(root, "FastGoToSetup.sources.json"));
            await NotoFontPackage.PrepareAsync(root, configuration, publicKey, cancellation.Token, variant: variant).ConfigureAwait(false);
            local = NotoFontPackage.OpenLocal(root, publicKey, variant);
          }
          if (local == null) throw new InvalidDataException("noto:unavailable");
          var family = LoadApplicationFont(local.FontPath, variant);
          if (await PublishFontAsync(family, local, variant, capturedGeneration).ConfigureAwait(false)) local = null;
        }
        await DiscoverLocalFontsAsync(capturedGeneration, cancellation.Token).ConfigureAwait(false);
      } catch (OperationCanceledException) {
        if (!Stopping.IsCancellationRequested && capturedGeneration == generation) ReportStatus(variant, "fallback", "windows", "timeout");
      } catch (Exception error) {
        if (capturedGeneration == generation)
          ReportStatus(variant, "fallback", "windows", error is UnauthorizedAccessException || error.Message == "noto:access" ? "read-only" : "unavailable");
      } finally {
        local?.Dispose();
        lock (DownloadGate) {
          downloading = false;
          if (ReferenceEquals(activeDownload, cancellation)) activeDownload = null;
          if (capturedGeneration != generation) retryCurrent = true;
          else if (ChineseFont == null && !Stopping.IsCancellationRequested) {
            retryAfter = DateTime.UtcNow.AddMinutes(5);
            if (retryTimer == null) retryTimer = new Timer(_ => QueueFontPreparation(), null,
              TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
          }
        }
        cancellation.Dispose();
        if (retryCurrent && !Stopping.IsCancellationRequested) QueueFontPreparation();
      }
    }

    /// <summary>Reads the unchanged embedded release trust root for all optional font families.</summary>
    static string ReadPublicKey() {
      using (var stream = typeof(FontManager).Assembly.GetManifestResourceStream("FastGoTo.UpdatePublicKey.xml"))
      using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
    }

    /// <summary>Discovers already-provisioned families for explicit selections without downloading unused families.</summary>
    static async Task DiscoverLocalFontsAsync(int capturedGeneration, CancellationToken cancellation) {
      var root = Path.GetDirectoryName(typeof(FontManager).Assembly.Location);
      var publicKey = ReadPublicKey();
      foreach (var variant in FontRelease.Variants) {
        cancellation.ThrowIfCancellationRequested();
        lock (DownloadGate) { if (capturedGeneration != generation || Families.ContainsKey(variant)) continue; }
        NotoFontPackage local = null;
        try {
          local = NotoFontPackage.OpenLocal(root, publicKey, variant);
          if (local == null) continue;
          var family = LoadApplicationFont(local.FontPath, variant);
          if (await PublishFontAsync(family, local, variant, capturedGeneration).ConfigureAwait(false)) local = null;
        } catch (Exception error) when (error is InvalidDataException || error is IOException || error is UnauthorizedAccessException) {
          // A damaged unused group is retried only when its locale is selected.
        } finally { local?.Dispose(); }
      }
    }

    /// <summary>Accepts the exact regional or Latin family only when it supplies representative glyphs.</summary>
    static FontFamily FindSystemFont(string variant) {
      var name = FontRelease.FamilyName(variant);
      var family = Fonts.SystemFontFamilies.FirstOrDefault(font =>
        string.Equals(font.Source, name, StringComparison.OrdinalIgnoreCase) ||
        font.FamilyNames.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)));
      return HasRequiredGlyphs(family, variant) ? family : null;
    }

    /// <summary>Resolves a verified external file using an absolute source usable beside pack-URI icon fonts.</summary>
    static FontFamily LoadApplicationFont(string path, string variant) {
      var glyph = new GlyphTypeface(new Uri(path, UriKind.Absolute));
      var name = FontRelease.FamilyName(variant);
      if (!glyph.FamilyNames.Values.Any(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidDataException("noto:family");
      var directory = new Uri(Path.GetDirectoryName(path) + Path.DirectorySeparatorChar, UriKind.Absolute);
      var family = new FontFamily(ResourceBaseUri, directory.AbsoluteUri.Replace(",", "%2C") + "#" + name);
      if (!HasRequiredGlyphs(family, variant)) throw new InvalidDataException("noto:glyphs");
      return family;
    }

    /// <summary>Checks the regular typeface rather than mistaking a fallback family name for an available font.</summary>
    static bool HasRequiredGlyphs(FontFamily family, string variant) {
      if (family == null) return false;
      var samples = variant == "latin" ? new[] { 0x0041, 0x00E9, 0x00F1, 0x00DF, 0x0153 } :
        variant == "jp" ? new[] { 0x65E5, 0x672C, 0x3042, 0x30A2 } :
        variant == "tc" ? new[] { 0x7E41, 0x9AD4, 0x4E2D, 0x6587 } : new[] { 0x4E2D, 0x6587 };
      return new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal).TryGetGlyphTypeface(out var glyph) &&
        glyph.FamilyNames.Values.Any(name => string.Equals(name, FontRelease.FamilyName(variant), StringComparison.OrdinalIgnoreCase)) &&
        samples.All(value => glyph.CharacterToGlyphMap.ContainsKey(value));
    }

    /// <summary>Refreshes current-session resources and picker previews on the UI dispatcher.</summary>
    static async Task<bool> PublishFontAsync(FontFamily family, NotoFontPackage lease, string variant, int capturedGeneration) {
      var application = Application.Current;
      if (application == null || application.Dispatcher.HasShutdownStarted || Stopping.IsCancellationRequested) {
        return false;
      }
      return await application.Dispatcher.InvokeAsync(() => {
        lock (DownloadGate) {
          if (Stopping.IsCancellationRequested || capturedGeneration != generation) return false;
          if (Leases.TryGetValue(variant, out var prior)) prior.Dispose();
          if (lease != null) Leases[variant] = lease;
          else Leases.Remove(variant);
          Families[variant] = family;
          if (requestedVariant == variant) ChineseFont = family;
        }
        retryTimer?.Dispose();
        retryTimer = null;
        RefreshResources();
        if (requestedVariant == variant) ReportSelection();
        FontAvailabilityChanged?.Invoke(null, EventArgs.Empty);
        ReportStatus(variant, "ready", lease == null ? "system" : "application", "none");
        return true;
      }).Task.ConfigureAwait(false);
    }

    /// <summary>Records fixed family/status identifiers without paths, settings or network exception text.</summary>
    static void ReportStatus(string variant, string status, string source, string code) {
      if (!AppUpdates.DiagnosticTimingEnabled) return;
      try { Log.log.Info("FONT-ASSET font=noto-sans;variant=" + variant + ";status=" + status + ";source=" + source + ";code=" + code); }
      catch { }
    }

    /// <summary>Records the selected verified fallback only after reading the published resource chains.</summary>
    static void ReportSelection() {
      if (!AppUpdates.DiagnosticTimingEnabled) return;
      try {
        string message;
        lock (DownloadGate) {
          var resources = Application.Current.Resources;
          var family = ChineseFont;
          var uiBound = ContainsFont(resources["AppFontFamily"] as FontFamily, family);
          var codeBound = ContainsFont(resources["CodeFontFamily"] as FontFamily, family);
          var glyphsVerified = HasRequiredGlyphs(family, requestedVariant);
          var ready = uiBound && codeBound && glyphsVerified;
          var source = ready ? (Leases.ContainsKey(requestedVariant) ? "application" : "system") : "windows";
          message = string.Format(CultureInfo.InvariantCulture,
            "FONT-SELECTION sequence={0};generation={1};locale={2};mode={3};variant={4};status={5};source={6};uiBound={7};codeBound={8};glyphsVerified={9}",
            Interlocked.Increment(ref selectionSequence), generation, requestedLocale, explicitLocale ? "explicit" : "system",
            requestedVariant, ready ? "ready" : "fallback", source, uiBound ? 1 : 0, codeBound ? 1 : 0, glyphsVerified ? 1 : 0);
        }
        Log.log.Info(message);
      } catch { }
    }

    /// <summary>Requires an exact source entry instead of a matching family-name substring.</summary>
    static bool ContainsFont(FontFamily stack, FontFamily family) {
      return stack != null && family != null && stack.Source.Split(',').Any(source =>
        string.Equals(source.Trim(), family.Source, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Normalizes only the user-visible list, keeping the implicit fallback out of settings.</summary>
    static string Normalize(string value, string fallback) {
      if (string.IsNullOrWhiteSpace(value)) return fallback;
      var fonts = value.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToArray();
      return fonts.Length == 0 ? fallback : string.Join(",", fonts);
    }
  }
}
