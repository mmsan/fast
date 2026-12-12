using System;
using static FastInstaller.InstallerText;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace FastInstaller
{
    [DataContract]
    public sealed class InstallFile
    {
        [DataMember(Name = "path", IsRequired = true)] public string Path;
        [DataMember(Name = "asset", EmitDefaultValue = false)] public string Asset;
        [DataMember(Name = "assetVersion", EmitDefaultValue = false)] public string AssetVersion;
        [DataMember(Name = "size", IsRequired = true)] public long Size;
        [DataMember(Name = "sha256", EmitDefaultValue = false)] public string Sha256;
        [DataMember(Name = "archive", EmitDefaultValue = false)] public string Archive;
        [DataMember(Name = "source", EmitDefaultValue = false)] public string Source;
    }

    [DataContract]
    public sealed class FontRelease
    {
        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "files", IsRequired = true)] public InstallFile[] Files;

        /// <summary>Lists the fixed optional families supported by signed releases.</summary>
        public static IEnumerable<string> Variants
        {
            get { return new[] { "sc", "tc", "jp", "latin" }; }
        }

        /// <summary>Selects the fixed fallback for an explicit UI locale or the current Windows UI culture.</summary>
        public static string FromLocale(string locale)
        {
            var name = (string.IsNullOrEmpty(locale) ? CultureInfo.CurrentUICulture.Name : locale).ToLowerInvariant();
            if (new[] { "zh-hant", "zh-tw", "zh-hk", "zh-mo" }.Any(value => name == value || name.StartsWith(value + "-", StringComparison.Ordinal)))
                return "tc";
            if (new[] { "zh-hans", "zh-cn", "zh-sg" }.Any(value => name == value || name.StartsWith(value + "-", StringComparison.Ordinal)))
                return "sc";
            return name == "ja" || name.StartsWith("ja-", StringComparison.Ordinal) ? "jp" : "latin";
        }

        /// <summary>Returns an exact family name and rejects variants outside the fixed inventory.</summary>
        public static string FamilyName(string variant)
        {
            switch (variant)
            {
                case "sc": return "Noto Sans SC";
                case "tc": return "Noto Sans TC";
                case "jp": return "Noto Sans JP";
                case "latin": return "Noto Sans";
                default: throw new InvalidDataException(T("不支持的安装清单."));
            }
        }

        /// <summary>Returns the fixed filename prefix for a supported optional family.</summary>
        public static string FilePrefix(string variant)
        {
            return FamilyName(variant).Replace(" ", "");
        }

        /// <summary>Authenticates the fixed optional font inventory independently of application files.</summary>
        public void Validate(string variant = "sc")
        {
            var prefix = FilePrefix(variant);
            if (Version == null || !Regex.IsMatch(Version, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z") ||
                Files == null || Files.Length != 3)
                throw new InvalidDataException(T("不支持的安装清单."));
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Files)
            {
                if (file == null || file.Archive != null || file.Source != null || !paths.Add(file.Path) ||
                    (file.Path != prefix + "-Regular.otf" && file.Path != prefix + "-COPYRIGHT.txt" &&
                        file.Path != prefix + "-LICENSE.txt") || file.Size < 1 ||
                    file.Size > (file.Path == prefix + "-Regular.otf" ? 16L * 1024 * 1024 : 64L * 1024))
                    throw new InvalidDataException(T("不支持的安装清单."));
                InstallManifest.ValidateObject(file);
            }
        }
    }

    [DataContract]
    public sealed class InstallLegalDocument
    {
        private const int MaximumTextBytes = 256 * 1024;

        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "text", IsRequired = true)] public string Text;

        /// <summary>Validates one bounded, versioned plain-text document from a signed install manifest.</summary>
        internal void Validate()
        {
            if (Version == null || !Regex.IsMatch(Version,
                    @"\Av(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})\z") ||
                string.IsNullOrWhiteSpace(Text) || Text.Length > MaximumTextBytes)
                throw new InvalidDataException("Invalid signed legal document.");

            var utf8Bytes = 0;
            for (var index = 0; index < Text.Length; index++)
            {
                var character = Text[index];
                if (char.IsControl(character) && character != '\r' && character != '\n' && character != '\t')
                    throw new InvalidDataException("Invalid signed legal document.");
                if (char.IsHighSurrogate(character))
                {
                    if (++index >= Text.Length || !char.IsLowSurrogate(Text[index]))
                        throw new InvalidDataException("Invalid signed legal document.");
                    utf8Bytes += 4;
                }
                else if (char.IsLowSurrogate(character))
                {
                    throw new InvalidDataException("Invalid signed legal document.");
                }
                else
                {
                    utf8Bytes += character <= 0x7f ? 1 : character <= 0x7ff ? 2 : 3;
                }
                if (utf8Bytes > MaximumTextBytes)
                    throw new InvalidDataException("Invalid signed legal document.");
            }
        }
    }

    [DataContract]
    public sealed class InstallLegalDocuments
    {
        [DataMember(Name = "terms", IsRequired = true)] public InstallLegalDocument Terms;
        [DataMember(Name = "privacy", IsRequired = true)] public InstallLegalDocument Privacy;

        /// <summary>Checks that a complete document pair has the region's declared versions.</summary>
        internal void Validate(InstallLegalDocuments canonical = null)
        {
            if (Terms == null || Privacy == null || canonical != null &&
                (Terms.Version != canonical.Terms.Version || Privacy.Version != canonical.Privacy.Version))
                throw new InvalidDataException("Invalid signed legal document pair.");
            Terms.Validate();
            Privacy.Validate();
        }
    }

    [DataContract]
    public sealed class InstallLegalRegion
    {
        [DataMember(Name = "locales", IsRequired = true)] public Translations Locales;

        [DataContract]
        public sealed class Translations
        {
            [DataMember(Name = "en", IsRequired = true)] public InstallLegalDocuments English;
            [DataMember(Name = "zh-CN", IsRequired = true)] public InstallLegalDocuments SimplifiedChinese;
            [DataMember(Name = "zh-TW", IsRequired = true)] public InstallLegalDocuments TraditionalChinese;
            [DataMember(Name = "ja", IsRequired = true)] public InstallLegalDocuments Japanese;
            [DataMember(Name = "ko", IsRequired = true)] public InstallLegalDocuments Korean;
            [DataMember(Name = "es", IsRequired = true)] public InstallLegalDocuments Spanish;
            [DataMember(Name = "de", IsRequired = true)] public InstallLegalDocuments German;
            [DataMember(Name = "fr", IsRequired = true)] public InstallLegalDocuments French;

            /// <summary>Selects a canonical signed translation without inferring a jurisdiction.</summary>
            internal InstallLegalDocuments Get(string locale)
            {
                switch (locale)
                {
                    case "en": return English;
                    case "zh-CN": return SimplifiedChinese;
                    case "zh-TW": return TraditionalChinese;
                    case "ja": return Japanese;
                    case "ko": return Korean;
                    case "es": return Spanish;
                    case "de": return German;
                    case "fr": return French;
                    default: return null;
                }
            }

            /// <summary>Validates every required translation and checks that versions agree.</summary>
            internal void Validate()
            {
                if (English == null) throw new InvalidDataException("Missing signed legal translation.");
                English.Validate();
                foreach (var documents in new[] { SimplifiedChinese, TraditionalChinese, Japanese, Korean, Spanish, German, French })
                {
                    if (documents == null) throw new InvalidDataException("Missing signed legal translation.");
                    documents.Validate(English);
                }
            }
        }

        /// <summary>Requires a complete and version-consistent translation set.</summary>
        internal void Validate()
        {
            if (Locales == null) throw new InvalidDataException("Missing signed legal translations.");
            Locales.Validate();
        }
    }

    [DataContract]
    public sealed class InstallLegal
    {
        [DataMember(Name = "generation", IsRequired = true)] public int Generation;
        [DataMember(Name = "setupSha256", IsRequired = true)] public string SetupSha256;
        [DataMember(Name = "terms", EmitDefaultValue = false)] public InstallLegalDocument Terms;
        [DataMember(Name = "privacy", EmitDefaultValue = false)] public InstallLegalDocument Privacy;
        [DataMember(Name = "regions", EmitDefaultValue = false)] public RegionalDocuments Regions;
        [DataMember(Name = "unified", EmitDefaultValue = false)] public bool Unified;

        // Unified documents still use the existing regional wire token for old Host readers.
        public bool RequiresRegionChoice => Regions != null && !Unified;
        public string DefaultReceiptRegion => Unified ? Global : null;

        public const string China = "cn";
        public const string Global = "global";

        [DataContract]
        public sealed class RegionalDocuments
        {
            [DataMember(Name = "cn", IsRequired = true)] public InstallLegalRegion China;
            [DataMember(Name = "global", IsRequired = true)] public InstallLegalRegion Global;
        }

        /// <summary>Checks that the choice is one of the two signed regional document sets.</summary>
        public static bool IsKnownRegion(string region)
        {
            return region == China || region == Global;
        }

        /// <summary>Reads the exact signed documents for the user's selected region and language.</summary>
        public InstallLegalDocuments GetDocuments(string region, string locale)
        {
            if (Regions == null)
                return region == null ? new InstallLegalDocuments { Terms = Terms, Privacy = Privacy } : null;
            switch (region)
            {
                case China: return Regions.China.Locales.Get(locale);
                case Global: return Regions.Global.Locales.Get(locale);
                default: return null;
            }
        }

        /// <summary>Displays the two signed regions with a shared localized label in Setup and the desktop.</summary>
        public static string RegionLabel(string region, string locale)
        {
            return InstallerText.Translate(region == China ? "中国大陆" : "国际", locale);
        }

        /// <summary>Explains that the choice selects which legal documents are displayed.</summary>
        public static string RegionPrompt(string locale)
        {
            return InstallerText.Translate("请选择适用的协议地区", locale);
        }

        /// <summary>Validates the re-consent generation, bootstrap digest, and both signed legal documents.</summary>
        internal void Validate()
        {
            if (Generation < 1 || SetupSha256 == null ||
                !Regex.IsMatch(SetupSha256, @"\A[a-f0-9]{64}\z"))
                throw new InvalidDataException("Invalid signed legal metadata.");
            if (Regions == null)
            {
                if (Unified) throw new InvalidDataException("Unified legal documents require both compatibility slots.");
                GetDocuments(null, null).Validate();
                return;
            }
            if (Terms != null || Privacy != null || Regions.China == null || Regions.Global == null)
                throw new InvalidDataException("Invalid signed legal regions.");
            Regions.China.Validate();
            Regions.Global.Validate();
            if (Unified)
            {
                foreach (var locale in new[] { "en", "zh-CN", "zh-TW", "ja", "ko", "es", "de", "fr" })
                {
                    var china = GetDocuments(China, locale);
                    var global = GetDocuments(Global, locale);
                    if (china.Terms.Version != global.Terms.Version || china.Terms.Text != global.Terms.Text ||
                        china.Privacy.Version != global.Privacy.Version || china.Privacy.Text != global.Privacy.Text)
                        throw new InvalidDataException("Unified signed legal compatibility slots do not match.");
                }
            }
        }
    }

    [DataContract]
    public sealed class InstallManifest
    {
        [DataMember(Name = "schemaVersion", IsRequired = true)] public int SchemaVersion;
        [DataMember(Name = "installationScope", EmitDefaultValue = false)] public string InstallationScope;
        [DataMember(Name = "machineInstallPolicy", EmitDefaultValue = false)] public string MachineInstallPolicy;
        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "architecture", IsRequired = true)] public string Architecture;
        [DataMember(Name = "files", IsRequired = true)] public InstallFile[] Files;
        [DataMember(Name = "archives", EmitDefaultValue = false)] public InstallFile[] Archives;
        [DataMember(Name = "notoSansSC", EmitDefaultValue = false)] public FontRelease NotoSansSC;
        [DataMember(Name = "notoSansTC", EmitDefaultValue = false)] public FontRelease NotoSansTC;
        [DataMember(Name = "notoSansJP", EmitDefaultValue = false)] public FontRelease NotoSansJP;
        [DataMember(Name = "notoSans", EmitDefaultValue = false)] public FontRelease NotoSans;
        [DataMember(Name = "japaneseSearch", EmitDefaultValue = false)] public JapaneseSearchRelease JapaneseSearch;
        [DataMember(Name = "formulaRuntime", EmitDefaultValue = false)] public FormulaRuntimeRelease FormulaRuntime;
        [DataMember(Name = "legal", EmitDefaultValue = false)] public InstallLegal Legal;
        public const int MaximumBytes = 16 * 1024 * 1024;
        public const string BuiltInAdministratorPolicy = "built-in-administrator";

        /// <summary>Distinguishes the historical dual-scope feed from an indexed release's signed opt-in.</summary>
        internal bool AllowsMachineInstallation => SchemaVersion == 6
            ? InstallationScope == "current-user" && MachineInstallPolicy == BuiltInAdministratorPolicy
            : InstallationScope == null && MachineInstallPolicy == null;

        /// <summary>Returns the signed descriptor for one of the four supported optional families.</summary>
        public FontRelease GetNotoFont(string variant)
        {
            switch (variant)
            {
                case "sc": return NotoSansSC;
                case "tc": return NotoSansTC;
                case "jp": return NotoSansJP;
                case "latin": return NotoSans;
                default: throw new InvalidDataException(T("不支持的安装清单."));
            }
        }

        /// <summary>Returns transport objects, keeping expanded archive members out of the download cache.</summary>
        public IEnumerable<InstallFile> DownloadFiles
        {
            get { return Files.Where(file => file.Archive == null).Concat(Archives ?? new InstallFile[0]); }
        }

        /// <summary>Downloads an archive only when at least one signed member differs from the installation.</summary>
        public InstallFile[] RequiredDownloads(Func<InstallFile, bool> installedMatches)
        {
            return DownloadFiles.Where(file => Archives != null && Archives.Contains(file)
                ? Files.Any(member => member.Archive == file.Path && !installedMatches(member))
                : !installedMatches(file)).ToArray();
        }

        /// <summary>Verifies the exact release bytes against the installer-embedded signing key.</summary>
        public static InstallManifest Verify(byte[] bytes, string signature, string publicKey)
        {
            var manifest = ReadVerified(bytes, signature, publicKey);
            manifest.Validate();
            return manifest;
        }

        /// <summary>Verifies a signed installed marker, including the earlier bundled Core inventory.</summary>
        internal static InstallManifest VerifyInstalled(byte[] bytes, string signature, string publicKey)
        {
            var manifest = ReadVerified(bytes, signature, publicKey);
            manifest.Validate(true);
            return manifest;
        }

        /// <summary>Distinguishes an unverifiable existing installation from a rejected new release.</summary>
        internal static InstallManifest VerifyInstalledForReplacement(byte[] bytes, string signature, string publicKey, string root)
        {
            try { return VerifyInstalled(bytes, signature, publicKey); }
            catch (Exception error) when (error is InvalidDataException || error is FormatException ||
                error is CryptographicException || error is SerializationException)
            {
                throw new ExistingInstallationManifestException(root, error);
            }
        }

        /// <summary>Reports why replacing the existing installation requires recovery first.</summary>
        internal sealed class ExistingInstallationManifestException : InvalidOperationException
        {
            internal const string Code = "existing-installation-manifest-unverified";

            /// <summary>Formats the recovery message for the installation directory being checked.</summary>
            internal ExistingInstallationManifestException(string root, Exception inner = null)
                : base(T("无法验证旧版 FastGoTo 的安装清单，不能直接覆盖。{0}旧版目录：{1}{0}请先卸载旧版 FastGoTo。卸载时保持「删除应用数据和设置」未勾选，再运行此安装器。",
                    Environment.NewLine, root), inner) { }
        }

        /// <summary>Authenticates optional font metadata without requiring this client's Core inventory.</summary>
        public static InstallManifest VerifyFontMetadata(byte[] bytes, string signature, string publicKey)
        {
            var manifest = ReadVerified(bytes, signature, publicKey);
            manifest.ValidateIdentity();
            if (!FontRelease.Variants.Any(variant => manifest.GetNotoFont(variant) != null))
                throw new InvalidDataException(T("不支持的安装清单."));
            manifest.ValidateFonts();
            return manifest;
        }

        /// <summary>Authenticates the optional Japanese component descriptor without requiring this client's Core inventory.</summary>
        public static InstallManifest VerifyJapaneseMetadata(byte[] bytes, string signature, string publicKey)
        {
            var manifest = ReadVerified(bytes, signature, publicKey);
            manifest.ValidateIdentity();
            if (manifest.JapaneseSearch == null)
                throw new InvalidDataException(T("不支持的安装清单."));
            manifest.JapaneseSearch.Validate();
            return manifest;
        }

        /// <summary>Authenticates only the fixed optional formula descriptor before its first actual use.</summary>
        public static InstallManifest VerifyFormulaMetadata(byte[] bytes, string signature, string publicKey)
        {
            var manifest = ReadVerified(bytes, signature, publicKey);
            manifest.ValidateIdentity();
            if (manifest.SchemaVersion < 5 || manifest.FormulaRuntime == null)
                throw FormulaRuntimePackage.Failure("metadata");
            manifest.FormulaRuntime.Validate();
            return manifest;
        }

        /// <summary>Validates every present optional family before any signed descriptor is consumed.</summary>
        private void ValidateFonts()
        {
            foreach (var variant in FontRelease.Variants) GetNotoFont(variant)?.Validate(variant);
        }

        /// <summary>Authenticates the original bounded bytes before deserializing any signed paths.</summary>
        private static InstallManifest ReadVerified(byte[] bytes, string signature, string publicKey)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaximumBytes ||
                string.IsNullOrWhiteSpace(signature) || signature.Length > 2048)
                throw new InvalidDataException(T("安装清单或签名大小无效."));
            VerifyReleaseSignature(bytes, signature, publicKey);
            var manifest = Json.Read<InstallManifest>(bytes);
            if (manifest == null) throw new InvalidDataException(T("不支持的安装清单."));
            return manifest;
        }

        /// <summary>Authenticates release metadata with the embedded RSA signing identity.</summary>
        internal static void VerifyReleaseSignature(byte[] bytes, string signature, string publicKey)
        {
            if (string.IsNullOrWhiteSpace(publicKey))
                throw new InvalidDataException(T("安装器尚未配置发布签名公钥, 请先完成本地发布配置."));
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(publicKey);
                if (rsa.KeySize < 2048 || !rsa.VerifyData(bytes, CryptoConfig.MapNameToOID("SHA256"),
                    Convert.FromBase64String(signature.Trim())))
                    throw new InvalidDataException(T("安装清单签名校验失败."));
            }
        }

        /// <summary>Checks the shared signed release identity before either inventory is consumed.</summary>
        private void ValidateIdentity(bool installed = false)
        {
#if FAST_INSTALLER_INDEXED_RELEASE
            const int maximumSchema = 6;
#else
            int maximumSchema = installed ? 6 : 5;
#endif
            if (SchemaVersion < 1 || SchemaVersion > maximumSchema || Architecture != "x64" ||
                (SchemaVersion == 6 ? InstallationScope != "current-user" : InstallationScope != null) ||
                (MachineInstallPolicy != null && (SchemaVersion != 6 || MachineInstallPolicy != BuiltInAdministratorPolicy)) ||
                Version == null || !Regex.IsMatch(Version, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z"))
                throw new InvalidDataException(T("不支持的安装清单."));
            Legal?.Validate();
        }

        /// <summary>Checks bounded Windows paths and a complete compatible Core file inventory.</summary>
        public void Validate()
        {
            Validate(false);
        }

        /// <summary>Validates the complete signed inventory for the selected installation role.</summary>
        private void Validate(bool installed)
        {
            ValidateIdentity(installed);
            ValidateFonts();
            if (JapaneseSearch != null)
            {
                if (SchemaVersion < 5) throw new InvalidDataException(T("不支持的安装清单."));
                JapaneseSearch.Validate();
            }
            if (FormulaRuntime != null)
            {
                if (SchemaVersion < 5) throw FormulaRuntimePackage.Failure("metadata");
                FormulaRuntime.Validate();
            }
            if (Files == null || Files.Length == 0 || Files.Length > (SchemaVersion == 1 ? 997 : 50000) ||
                (SchemaVersion == 1 ? Archives != null : Archives == null || Archives.Length != (SchemaVersion >= 3 ? 6 : 3)))
                throw new InvalidDataException(T("不支持的安装清单."));
            var supportedArchives = SchemaVersion >= 3
                ? new[] { "node-runtime.zip", "js-dependencies.zip", "js-project.zip", "app-code.zip", "app-dependencies.zip", "app-resources.zip" }
                : new[] { "node-runtime.zip", "js-dependencies.zip", "js-project.zip" };
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var archiveNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var archive in Archives ?? new InstallFile[0])
            {
                if (archive == null || archive.Archive != null || archive.Source != null ||
                    !supportedArchives.Contains(archive.Path) ||
                    !archiveNames.Add(archive.Path)) throw new InvalidDataException(T("不支持的安装清单."));
                ValidateObject(archive);
            }
            long total = 0;
            foreach (var file in Files)
            {
                if (file == null) throw new InvalidDataException(T("安装文件条目缺失."));
                ValidatePath(file.Path, SchemaVersion >= 2);
                if (!paths.Add(file.Path) || file.Archive != ArchiveForPath(file.Path, SchemaVersion) ||
                    (file.Archive != null && !archiveNames.Contains(file.Archive)))
                    throw new InvalidDataException(T("安装文件条目无效: {0}", file.Path));
                if (SchemaVersion >= 5 && file.Archive != null)
                {
                    ValidatePath(file.Source, true);
                    if (file.Size < 0 || file.Size >= 2L * 1024 * 1024 * 1024)
                        throw new InvalidDataException(T("安装文件条目无效: {0}", file.Path));
                    if (RequiresFileAuthentication(file.Path)) ValidateObject(file);
                    else if (file.Sha256 != null || file.Asset != null || file.AssetVersion != null)
                        throw new InvalidDataException(T("安装文件条目无效: {0}", file.Path));
                }
                else
                {
                    if (file.Source != null) throw new InvalidDataException(T("安装文件条目无效: {0}", file.Path));
                    ValidateObject(file);
                }
                total = checked(total + file.Size);
            }
            if (SchemaVersion == 4 && Files.Where(file => file.Archive != null && file.Archive.StartsWith("app-", StringComparison.Ordinal))
                .GroupBy(file => file.Archive + ":" + file.Sha256, StringComparer.Ordinal)
                .Any(group => group.Any(file => file.Size != group.First().Size)))
                throw new InvalidDataException(T("不支持的安装清单."));
            if (SchemaVersion >= 5)
            {
                var members = Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                foreach (var group in Files.Where(file => file.Archive != null)
                    .GroupBy(file => file.Archive + ":" + file.Source, StringComparer.Ordinal))
                {
                    var first = group.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).First();
                    InstallFile source;
                    if (!members.TryGetValue(first.Source, out source) || source.Path != first.Path ||
                        source.Source != source.Path || source.Archive != first.Archive ||
                        group.Any(file => file.Size != source.Size ||
                            (!file.Archive.StartsWith("app-", StringComparison.Ordinal) && file.Source != file.Path)))
                        throw new InvalidDataException(T("安装文件条目无效: {0}", first.Path));
                }
            }
            if (total > 20L * 1024 * 1024 * 1024 ||
                DownloadFiles.Sum(file => file.Size) + (JapaneseSearch?.Archive.Size ?? 0) +
                    (FormulaRuntime == null ? 0 : FormulaRuntime.GetArchives().Sum(archive => archive.Size)) > 20L * 1024 * 1024 * 1024 ||
                Files.Count(file => file.Archive == null) > 997) throw new InvalidDataException(T("安装文件总量过大."));
            if (SchemaVersion >= 2)
            {
                foreach (var name in new[] { "runtimes/node-win-x64/node.exe", "fastjs-runtime/fast.js", "fastjs-runtime/package.json",
                    "fastjs/fast.js", "fastjs/package.json", "fastjs/utils/f.js" })
                    if (!paths.Contains(name)) throw new InvalidDataException(T("安装清单缺少: {0}", name));
                if (archiveNames.Any(name => !Files.Any(file => file.Archive == name)))
                    throw new InvalidDataException(T("不支持的安装清单."));
            }
            foreach (var path in paths)
            {
                var parent = System.IO.Path.GetDirectoryName(path.Replace('/', '\\'));
                while (!string.IsNullOrEmpty(parent))
                {
                    if (paths.Contains(parent.Replace('\\', '/')))
                        throw new InvalidDataException(T("安装路径同时是文件和目录: {0}", parent));
                    parent = System.IO.Path.GetDirectoryName(parent);
                }
            }
            foreach (var name in new[] { "FastGoTo.exe", "FastGoToUpdater.exe", "FastBroker.dll", "FastContracts.dll", "fastHelper.exe", "config.yml" })
                if (!paths.Contains(name)) throw new InvalidDataException(T("安装清单缺少: {0}", name));
            using (var stream = typeof(InstallManifest).Assembly.GetManifestResourceStream("FastBroker.CoreAssets.txt"))
            using (var reader = new StreamReader(stream))
            {
                var currentCore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                string line;
                while ((line = reader.ReadLine()) != null) currentCore.Add("core/" + line.Replace('\\', '/'));
                var legacyJapanese = "core/FastGoTo.Japanese.Kuromoji.dll";
                currentCore.Remove(legacyJapanese);
                var legacyCore = new HashSet<string>(currentCore, StringComparer.OrdinalIgnoreCase) { legacyJapanese };
                var actualCore = new HashSet<string>(paths.Where(path => path.StartsWith("core/", StringComparison.OrdinalIgnoreCase)),
                    StringComparer.OrdinalIgnoreCase);
                var accepted = JapaneseSearch == null
                    ? legacyCore.SetEquals(actualCore)
                    : currentCore.SetEquals(actualCore) || legacyCore.SetEquals(actualCore);
                if (!accepted && installed)
                {
                    // The original bundled inventory predates both PaddleOCRSharp notice files.
                    legacyCore.Remove("core/licenses/OCR/PaddleOCRSharp.LICENSE.txt");
                    legacyCore.Remove("core/licenses/OCR/PaddleOCRSharp.NOTICE.txt");
                    accepted = legacyCore.SetEquals(actualCore);
                }
                if (!accepted)
                    throw new InvalidDataException(T("Core 文件清单与当前安装器不兼容."));
            }
        }

        /// <summary>Rejects traversal, alternate streams, device aliases and private runtime data paths.</summary>
        public static void ValidatePath(string path, bool allowNode = false)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 180 || path.Contains('\\') || path.StartsWith("/") ||
                path.Split('/').Any(part => part.Length == 0 || part == "." || part == ".." ||
                    part.EndsWith(".") || part.EndsWith(" ") || part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase)))
                throw new InvalidDataException(T("不安全的安装路径: {0}", path));
            var node = allowNode && ArchiveForPath(path) != null;
            var translation = path.EndsWith(".i18n.yml", StringComparison.OrdinalIgnoreCase) &&
                (path.IndexOf('/') < 0 || new[] { "common/", "loader/", "sys/", "tools/" }
                    .Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
            var allowed = node || translation || (path.IndexOf('/') < 0
                ? path.Equals("config.yml", StringComparison.OrdinalIgnoreCase) ||
                  path.Equals("license-client.json", StringComparison.OrdinalIgnoreCase) ||
                  new[] { ".dll", ".exe", ".config", ".ico", ".manifest" }.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant())
                : new[] { "core/", "Resources/", "x64/", "runtimes/win-x64/", "inference/", "pinyin/" }
                    .Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
                  new[] { "bin/start_.bat", "bin/event/restart.bat", "bin/event/restart.ps1" }.Contains(path, StringComparer.OrdinalIgnoreCase));
            if (!allowed || (!node && new[] { ".pdb", ".cs", ".dylib", ".so", ".log" }.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant())) ||
                path.Equals("FastGoToSetup.exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("文件不属于产品安装范围: {0}", path));
        }

        /// <summary>Preserves the original three-group Node ownership contract for existing callers.</summary>
        public static string ArchiveForPath(string path)
        {
            return ArchiveForPath(path, 2);
        }

        /// <summary>Assigns each signed file to its fixed runtime, dependency, application or resource group.</summary>
        public static string ArchiveForPath(string path, int schemaVersion)
        {
            if (path == null || schemaVersion < 2) return null;
            if (path.StartsWith("runtimes/node-win-x64/", StringComparison.OrdinalIgnoreCase)) return "node-runtime.zip";
            if (path.StartsWith("fastjs-runtime/node_modules/", StringComparison.OrdinalIgnoreCase)) return "js-dependencies.zip";
            if (path.StartsWith("fastjs-runtime/", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("fastjs/", StringComparison.OrdinalIgnoreCase)) return "js-project.zip";
            if (schemaVersion < 3 || path.Equals("FastGoToUpdater.exe", StringComparison.OrdinalIgnoreCase)) return null;
            if (new[] { "FastGoTo.exe", "FastGoTo.exe.config", "FastGoTo.exe.manifest", "FastBroker.dll", "FastContracts.dll",
                "fastHelper.exe", "fastHelper.exe.config", "core/FastGoToCore.exe", "core/FastGoToCore.exe.config",
                "core/FastBridge.dll", "core/FastContracts.dll", "core/FastGoTo.Japanese.Kuromoji.dll",
                "FastGoTo.Japanese.Kuromoji.dll", "bin/start_.bat", "bin/event/restart.bat", "bin/event/restart.ps1" }
                .Contains(path, StringComparer.OrdinalIgnoreCase)) return "app-code.zip";
            return new[] { ".dll", ".exe", ".config" }.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant())
                ? "app-dependencies.zip" : "app-resources.zip";
        }

        /// <summary>Checks bounded signed object metadata before using it for disk or network operations.</summary>
        internal static void ValidateObject(InstallFile file)
        {
            if (file.Size < 0 || file.Size >= 2L * 1024 * 1024 * 1024 || file.Sha256 == null ||
                !Regex.IsMatch(file.Sha256, @"\A[a-f0-9]{64}\z") || file.Asset != file.Sha256 + ".bin")
                throw new InvalidDataException(T("安装文件条目无效: {0}", file.Path));
            if (file.AssetVersion != null && !Regex.IsMatch(file.AssetVersion, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z"))
                throw new InvalidDataException(T("文件对象版本无效: {0}", file.Path));
        }

        /// <summary>Identifies the fixed executable entry points authenticated before update or maintenance effects.</summary>
        public static bool RequiresFileAuthentication(string path)
        {
            return string.Equals(path, "FastGoTo.exe", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(path, "FastGoToUpdater.exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Checks installed membership by size, authenticating only the fixed maintenance and updater entry points.</summary>
        public static bool MatchesInstalled(string path, InstallFile file)
        {
            if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(path).Length != file.Size) return false;
            return !RequiresFileAuthentication(file.Path) || Matches(path, file);
        }

        /// <summary>Authenticates a transport object or explicit entry point without loading its contents into memory.</summary>
        public static bool Matches(string path, InstallFile file)
        {
            if (file.Sha256 == null || !File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                new FileInfo(path).Length != file.Size) return false;
            using (var stream = File.OpenRead(path))
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == file.Sha256;
        }
    }

    internal static class Json
    {
        /// <summary>Reads bounded UTF-8 JSON using the framework serializer.</summary>
        internal static T Read<T>(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes, false))
                return (T)new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings
                    { MaxItemsInObjectGraph = 1000000 }).ReadObject(stream);
        }

        /// <summary>Serializes local installer configuration without external dependencies.</summary>
        internal static byte[] Write<T>(T value)
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T), new DataContractJsonSerializerSettings
                    { MaxItemsInObjectGraph = 1000000 }).WriteObject(stream, value);
                return stream.ToArray();
            }
        }
    }
}
