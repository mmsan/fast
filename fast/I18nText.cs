using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace fast {
  /// <summary>Resolves process-local deferred translations.</summary>
  internal static class I18n {
    private static int nextId;
    private static readonly ConcurrentDictionary<int, I18nText> Texts = new ConcurrentDictionary<int, I18nText>();
    private static readonly Regex Marker = new Regex(@"\{\{i18n:(\d+)\}\}");
    private static readonly IReadOnlyList<string> Locales = Array.AsReadOnly(new[] { "en", "zh-CN", "zh-TW", "es", "ja", "de", "fr", "ko" });

    /// <summary>Gets the locales offered by the current WPF configuration.</summary>
    public static IReadOnlyList<string> SupportedLocales => Locales;

    /// <summary>Normalizes a configured or Windows UI locale to a supported locale.</summary>
    public static string NormalizeLocale(string locale) {
      return MatchSupportedLocale(locale) ?? "en";
    }

    /// <summary>Checks whether a configured locale belongs to a supported family.</summary>
    public static bool IsSupportedLocale(string locale) {
      return MatchSupportedLocale(locale) != null;
    }

    /// <summary>Returns the supported family for a locale, or null when unsupported.</summary>
    private static string MatchSupportedLocale(string locale) {
      var value = (locale ?? "").Trim();
      if (value.Length == 0) value = CultureInfo.CurrentUICulture.Name;
      value = value.Replace('_', '-');
      if (Regex.IsMatch(value, @"^zh-(CN|SG|Hans)(-|$)", RegexOptions.IgnoreCase)) return "zh-CN";
      if (Regex.IsMatch(value, @"^zh-(TW|HK|MO|Hant)(-|$)", RegexOptions.IgnoreCase)) return "zh-TW";
      var exact = Locales.FirstOrDefault(item => item.Equals(value, StringComparison.OrdinalIgnoreCase));
      if (exact != null) return exact;
      var language = value.Split('-')[0];
      return Locales.FirstOrDefault(item => item.Equals(language, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Translates a short source literal from its adjacent companion resource.</summary>
    public static string T(string source, [CallerFilePath] string sourceFile = "") {
      return I18nResources.Text(sourceFile, source, Settings.Locale);
    }

    /// <summary>Selects long text from inline locale mappings without a YAML key.</summary>
    public static string TLong(IDictionary<string, string> translations) {
      return I18nResources.LongText(translations, Settings.Locale);
    }

    /// <summary>Registers a deferred translation and returns its process-local ID.</summary>
    internal static int Register(I18nText text) {
      var id = Interlocked.Increment(ref nextId);
      Texts[id] = text;
      return id;
    }

    /// <summary>Resolves every deferred translation marker in text for the current locale.</summary>
    public static string Resolve(string text) {
      if (string.IsNullOrEmpty(text)) return text;
      return Marker.Replace(text, match => int.TryParse(match.Groups[1].Value, out var id) && Texts.TryGetValue(id, out var value)
        ? value.Get(Settings.Locale)
        : match.Value);
    }
  }

  /// <summary>Deferred text that is resolved only at this process's output boundary.</summary>
  public sealed class I18nText {
    private readonly Lazy<int> id;
    private readonly string en;
    private readonly string zhCN;
    private readonly string zhTW;
    private readonly string es;
    private readonly string ja;
    private readonly string de;
    private readonly string fr;
    private readonly string ko;

    /// <summary>Preserves the original constructor for existing compiled callers.</summary>
    public I18nText(string en, string zhCN, string zhTW, string es, string ja, string de, string fr)
      : this(en, zhCN, zhTW, es, ja, de, fr, null) { }

    /// <param name="en">English</param>
    /// <param name="zhCN">Simplified Chinese</param>
    /// <param name="zhTW">Traditional Chinese</param>
    /// <param name="es">Spanish</param>
    /// <param name="ja">Japanese</param>
    /// <param name="de">German</param>
    /// <param name="fr">French</param>
    /// <param name="ko">Korean</param>
    public I18nText(string en, string zhCN = null, string zhTW = null, string es = null, string ja = null, string de = null, string fr = null, string ko = null) {
      this.en = en ?? "";
      this.zhCN = zhCN;
      this.zhTW = zhTW;
      this.es = es;
      this.ja = ja;
      this.de = de;
      this.fr = fr;
      this.ko = ko;
      // Immediate settings labels must not remain in the process-wide marker registry.
      id = new Lazy<int>(() => I18n.Register(this));
    }

    internal string Get(string locale) {
      switch (locale) {
        case "zh-CN": return zhCN ?? en;
        case "zh-TW": return zhTW ?? en;
        case "es": return es ?? en;
        case "ja": return ja ?? en;
        case "de": return de ?? en;
        case "fr": return fr ?? en;
        case "ko": return ko ?? en;
        default: return en;
      }
    }

    /// <summary>Returns the process-local deferred-translation marker.</summary>
    public override string ToString() => $"{{{{i18n:{id.Value}}}}}";
  }
}
