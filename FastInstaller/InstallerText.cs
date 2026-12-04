using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;

namespace FastInstaller
{
    /// <summary>Resolves embedded installer text using the Windows display language without host dependencies.</summary>
    internal static class InstallerText
    {
        private static readonly Dictionary<string, Dictionary<string, string>> Resources = Load();

        // Self-names stay recognizable even when Setup is showing an unfamiliar language.
        internal static readonly (string Locale, string Name)[] Languages =
        {
            ("en", "English"), ("zh-CN", "\u7B80\u4F53\u4E2D\u6587"), ("zh-TW", "\u7E41\u9AD4\u4E2D\u6587"),
            ("ja", "\u65E5\u672C\u8A9E"), ("ko", "\uD55C\uAD6D\uC5B4"), ("es", "Espa\u00F1ol"), ("de", "Deutsch"),
            ("fr", "Fran\u00E7ais")
        };

        /// <summary>Gets the same supported display language family as the main application.</summary>
        internal static string Locale => NormalizeLocale(CultureInfo.CurrentUICulture.Name);

        /// <summary>Maps Windows regional/script variants to eight supported locales, falling back to English.</summary>
        internal static string NormalizeLocale(string locale)
        {
            var value = (locale ?? "").Trim();
            if (value.Length == 0) value = CultureInfo.CurrentUICulture.Name;
            value = value.Replace('_', '-');
            if (Regex.IsMatch(value, @"^zh-(CN|SG|Hans)(-|$)", RegexOptions.IgnoreCase)) return "zh-CN";
            if (Regex.IsMatch(value, @"^zh-(TW|HK|MO|Hant)(-|$)", RegexOptions.IgnoreCase)) return "zh-TW";
            switch (value.Split('-')[0].ToLowerInvariant())
            {
                case "es": return "es";
                case "ja": return "ja";
                case "ko": return "ko";
                case "de": return "de";
                case "fr": return "fr";
                default: return "en";
            }
        }

        /// <summary>Formats a localized source literal, falling back to English when a translation is unavailable.</summary>
        internal static string T(string source, params object[] arguments)
        {
            var text = Translate(source, Locale);
            return arguments.Length == 0 ? text : string.Format(CultureInfo.CurrentCulture, text, arguments);
        }

        internal static string Format(string source, string locale, params object[] arguments)
        {
            var text = Translate(source, locale);
            return arguments.Length == 0 ? text : string.Format(CultureInfo.GetCultureInfo(locale), text, arguments);
        }

        /// <summary>Reads the translation for a previously normalized display language.</summary>
        internal static string Translate(string source, string locale)
        {
            var text = source;
            if (Resources.TryGetValue(source, out var translations))
            {
                if (!(translations.TryGetValue(locale, out text) && !string.IsNullOrWhiteSpace(text)) &&
                    !(translations.TryGetValue("en", out text) && !string.IsNullOrWhiteSpace(text))) text = source;
            }
            return text;
        }

        /// <summary>Loads all languages from this executable so setup needs no language sidecars.</summary>
        private static Dictionary<string, Dictionary<string, string>> Load()
        {
            using (var stream = typeof(InstallerText).Assembly.GetManifestResourceStream("FastInstaller.Text.json"))
                return (Dictionary<string, Dictionary<string, string>>)new DataContractJsonSerializer(
                    typeof(Dictionary<string, Dictionary<string, string>>),
                    new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true }).ReadObject(stream);
        }
    }
}
