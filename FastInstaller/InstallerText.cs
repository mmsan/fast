using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.Serialization.Json;
using System.Text.RegularExpressions;
using FastBroker;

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

        /// <summary>Checks the fixed locale tokens used in internal handoffs and saved hints.</summary>
        internal static bool IsCanonicalLocale(string locale)
        {
            return Array.Exists(Languages, item => item.Locale == locale);
        }

        /// <summary>Accepts a locale value or falls back to English, while rejecting missing values and option tokens.</summary>
        internal static bool TryNormalizeLocaleArgument(string value, out string locale)
        {
            locale = null;
            if (string.IsNullOrWhiteSpace(value) || value.TrimStart().StartsWith("-", StringComparison.Ordinal))
                return false;
            locale = NormalizeLocale(value);
            return true;
        }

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

        /// <summary>Explains the observed startup permissions and shows where to reopen the installer.</summary>
        internal static string StartupTokenGuidance(CurrentUserTokenRejection reason, string locale, string installerPath)
        {
            string key;
            switch (reason)
            {
                case CurrentUserTokenRejection.Elevated:
                    key = "安装器是以管理员权限打开的。请用平时登录 Windows 的账户以普通权限重新打开。";
                    break;
                case CurrentUserTokenRejection.NoLinkedToken:
                    key = "当前管理员身份没有对应的普通权限。请登录要安装 FastGoTo 的 Windows 账户。若该账户仍只能以管理员权限运行，请联系系统管理员。";
                    break;
                case CurrentUserTokenRejection.BelowMedium:
                    key = "安装器当前在低权限环境中运行。请回到平时登录的 Windows 桌面后重试。";
                    break;
                case CurrentUserTokenRejection.DifferentAccount:
                    key = "打开安装器的身份与安装账户不同。请登录要安装 FastGoTo 的 Windows 账户后重试。";
                    break;
                default:
                    key = "当前的 Windows 权限无法用于安装。请从平时登录的 Windows 桌面重试。";
                    break;
            }
            var message = Translate(key, locale);
            if (string.IsNullOrEmpty(installerPath)) return message;
            return message + Environment.NewLine + Environment.NewLine +
                Translate("请在文件资源管理器中找到此文件，然后直接双击打开。", locale) + Environment.NewLine + installerPath;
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

namespace FastBroker
{
    public sealed partial class InstallationPathIssue
    {
        /// <summary>Gets the localized explanation of this permission or workspace error.</summary>
        public string Reason(string locale)
        {
            return FastInstaller.InstallerText.Translate(ReasonKey(Code), locale);
        }

        /// <summary>Gets the localized recovery action for this error.</summary>
        public string Guidance(string locale)
        {
            string key;
            switch (Code)
            {
                case "PATH_IN_USE": key = "请关闭其他 FastGoTo、安装器或更新程序，再重试。"; break;
                case "PATH_UPDATE_PENDING": key = "请保留此目录和备份，先恢复待处理的安装或更新。"; break;
                case "PATH_REPARSE_REJECTED": key = "请核对目录位置，再使用可信安装器修复。"; break;
                default: key = "请在目录属性的“安全 > 高级”中核对所有者和写入权限，再使用可信安装器修复。"; break;
            }
            return FastInstaller.InstallerText.Translate(key, locale);
        }

        /// <summary>Shows the fixed startup or update phase in user-facing terms.</summary>
        public static string StepName(string step, string locale)
        {
            string key;
            switch (step)
            {
                case "installed-root":
                case "read-installed-release":
                case "verify-updater": key = "检查安装目录"; break;
                case "core-runtime-root":
                case "core-configure": key = "准备 Core 运行环境"; break;
                case "installed-data":
                case "shared-data": key = "准备共享数据"; break;
                case "startup-log": key = "准备启动日志"; break;
                case "start-update-check": key = "启动后台更新检查"; break;
                case "prepare-update-storage":
                case "read-update-state": key = "检查更新工作目录"; break;
                case "prepare-update-objects": key = "准备更新下载缓存"; break;
                case "write-update-transaction":
                case "prepare-update-handoff":
                case "start-update-worker": key = "准备应用更新"; break;
                case "apply-update":
                case "update": key = "应用更新"; break;
                case "confirm-update-startup": key = "确认新版本启动"; break;
                default: return IsStep(step) ? step : "unknown";
            }
            return FastInstaller.InstallerText.Translate(key, locale);
        }
    }
}
