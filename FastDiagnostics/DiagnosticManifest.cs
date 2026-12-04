using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace FastDiagnostics
{
    [DataContract]
    internal sealed class DiagnosticFile
    {
        [DataMember(Name = "path", IsRequired = true)] internal string Path;
        [DataMember(Name = "size", IsRequired = true)] internal long Size;
        [DataMember(Name = "sha256", IsRequired = true)] internal string Sha256;
        [DataMember(Name = "expandedFiles", EmitDefaultValue = false)] internal int ExpandedFiles;
        [DataMember(Name = "expandedBytes", EmitDefaultValue = false)] internal long ExpandedBytes;
    }

    [DataContract]
    internal sealed class DiagnosticInstrumentation
    {
        [DataMember(Name = "privateTestOnly")] internal bool PrivateTestOnly;
        [DataMember(Name = "requiresTestConfig")] internal bool RequiresTestConfig;
        [DataMember(Name = "instrumentedHostSha256")] internal string HostSha256;
    }

    [DataContract]
    internal sealed class DiagnosticManifest
    {
        internal const int MaximumBytes = 16 * 1024 * 1024;
        internal const int MaximumFiles = 50000;
        internal const long MaximumExpandedBytes = 20L * 1024 * 1024 * 1024;
        internal const long MaximumFileBytes = 2L * 1024 * 1024 * 1024;
        internal static readonly string[] ArchiveNames = { "runtime.zip", "node-runtime.zip", "js-dependencies.zip", "js-project.zip" };
        [DataMember(Name = "schemaVersion", IsRequired = true)] internal int SchemaVersion;
        [DataMember(Name = "buildId", IsRequired = true)] internal string BuildId;
        [DataMember(Name = "licenseQuotaProfile", IsRequired = true)] internal string LicenseQuotaProfile;
        [DataMember(Name = "freeUsageLimit", IsRequired = true)] internal int FreeUsageLimit;
        [DataMember(Name = "testingOnly", IsRequired = true)] internal bool TestingOnly;
        [DataMember(Name = "builderRecipeSha256", EmitDefaultValue = false)] internal string BuilderRecipeSha256;
        [DataMember(Name = "productInputSha256", EmitDefaultValue = false)] internal string ProductInputSha256;
        [DataMember(Name = "files", IsRequired = true)] internal DiagnosticFile[] Files;
        [DataMember(Name = "privateInstrumentation", EmitDefaultValue = false)] internal DiagnosticInstrumentation PrivateInstrumentation;

        /// <summary>Authenticates the original manifest bytes with the build-embedded publisher key before parsing them.</summary>
        internal static DiagnosticManifest Verify(byte[] bytes, byte[] signature)
        {
            string key;
            using (var stream = typeof(DiagnosticManifest).Assembly.GetManifestResourceStream("FastDiagnostics.PublicKey.xml"))
            {
                if (stream == null || stream.Length > 16384) throw new DiagnosticFailure("DIAG_PUBLISHER_KEY");
                using (var reader = new StreamReader(stream)) key = reader.ReadToEnd();
            }
            using (var rsa = new RSACryptoServiceProvider())
            {
                rsa.PersistKeyInCsp = false;
                rsa.FromXmlString(key);
                if (rsa.KeySize < 2048 || !rsa.VerifyData(bytes, CryptoConfig.MapNameToOID("SHA256"),
                    Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(signature).Trim())))
                    throw new DiagnosticFailure("DIAG_SIGNATURE");
            }
            DiagnosticManifest manifest;
            using (var input = new MemoryStream(bytes, false))
                manifest = (DiagnosticManifest)new DataContractJsonSerializer(typeof(DiagnosticManifest),
                    new DataContractJsonSerializerSettings { MaxItemsInObjectGraph = 400000 }).ReadObject(input);
            manifest.Validate();
            return manifest;
        }

        /// <summary>Checks the signed quota profile independently of the optional private diagnostic Host.</summary>
        internal bool HasValidQuotaProfile =>
            LicenseQuotaProfile == "production" && FreeUsageLimit == 100 && !TestingOnly;

        /// <summary>Rejects Windows path aliases, unbounded payloads and file/directory conflicts throughout the signed inventory.</summary>
        private void Validate()
        {
            if ((SchemaVersion != 2 && SchemaVersion != 3) || BuildId == null || !Regex.IsMatch(BuildId, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}\z") ||
                Files == null || Files.Length == 0 || Files.Length > 64 || Files.Any(file => file == null) ||
                !HasValidQuotaProfile)
                throw new DiagnosticFailure("DIAG_MANIFEST_SCHEMA");
            if (SchemaVersion == 3 && (BuilderRecipeSha256 == null || ProductInputSha256 == null ||
                !Regex.IsMatch(BuilderRecipeSha256, @"\A[a-f0-9]{64}\z") || !Regex.IsMatch(ProductInputSha256, @"\A[a-f0-9]{64}\z") ||
                !new HashSet<string>(ArchiveNames.Concat(new[] { "FastGoToDiagnostics.exe", "start-timing.cmd", "README.txt",
                    "acceptance-prompt.txt", "fix-notes.txt", "publisher-verification.json" }), StringComparer.Ordinal)
                    .SetEquals(Files.Select(file => file.Path))))
                throw new DiagnosticFailure("DIAG_MANIFEST_SCHEMA");
            var paths = ValidatePaths(Files.Select(file => file.Path));
            long total = 0;
            long expandedBytes = 0;
            int expandedFiles = 0;
            foreach (var file in Files)
            {
                bool archive = file.Path == "runtime.zip" || SchemaVersion == 3 && ArchiveNames.Contains(file.Path);
                if (file.Path.IndexOf('/') >= 0 || file.Path.Equals("runtime", StringComparison.OrdinalIgnoreCase) ||
                    (ArchiveNames.Contains(file.Path, StringComparer.OrdinalIgnoreCase) && !archive))
                    throw new DiagnosticFailure("DIAG_MANIFEST_SCHEMA");
                if (file.Size < 0 || file.Size > MaximumExpandedBytes || (!archive && file.Size >= MaximumFileBytes) || file.Sha256 == null ||
                    !Regex.IsMatch(file.Sha256, @"\A[a-f0-9]{64}\z"))
                    throw new DiagnosticFailure("DIAG_MANIFEST_SIZE");
                if (archive ? file.Size == 0 || file.ExpandedFiles < 1 || file.ExpandedFiles > MaximumFiles ||
                    file.ExpandedBytes < 1 || file.ExpandedBytes > MaximumExpandedBytes : file.ExpandedFiles != 0 || file.ExpandedBytes != 0)
                    throw new DiagnosticFailure("DIAG_MANIFEST_SIZE");
                total = checked(total + file.Size);
                expandedBytes = checked(expandedBytes + file.ExpandedBytes);
                expandedFiles = checked(expandedFiles + file.ExpandedFiles);
            }
            if (total > MaximumExpandedBytes || expandedBytes > MaximumExpandedBytes || expandedFiles > MaximumFiles ||
                !paths.Contains("FastGoToDiagnostics.exe") || !paths.Contains("runtime.zip"))
                throw new DiagnosticFailure("DIAG_MANIFEST_SIZE");
        }

        /// <summary>Returns only the fixed transport objects, in the order used by cache and publisher identities.</summary>
        internal DiagnosticFile[] GetArchives()
        {
            return (SchemaVersion == 2 ? ArchiveNames.Take(1) : ArchiveNames)
                .Select(name => Files.Single(file => file.Path == name)).ToArray();
        }

        /// <summary>Binds completion to every authenticated archive while preserving existing schema-2 cache identities.</summary>
        internal byte[] CompletionBytes()
        {
            var archives = GetArchives();
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            if (SchemaVersion == 2)
                return System.Text.Encoding.ASCII.GetBytes("FastGoToDiagnostics-v2\n" + archives[0].Sha256 + "\n" +
                    archives[0].ExpandedFiles.ToString(culture) + "\n" + archives[0].ExpandedBytes.ToString(culture) + "\n");
            return System.Text.Encoding.ASCII.GetBytes("FastGoToDiagnostics-v3\n" + string.Concat(archives.Select(archive =>
                archive.Path + "|" + archive.Size.ToString(culture) + "|" + archive.Sha256 + "|" +
                archive.ExpandedFiles.ToString(culture) + "|" + archive.ExpandedBytes.ToString(culture) + "\n")));
        }

        /// <summary>Rejects duplicate paths, case aliases and file/directory conflicts before any payload is written.</summary>
        internal static HashSet<string> ValidatePaths(IEnumerable<string> inventory)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var components = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in inventory)
            {
                ValidatePath(path);
                if (!paths.Add(path)) throw new DiagnosticFailure("DIAG_PATH_ALIAS");
                string prefix = "";
                foreach (string part in path.Split('/'))
                {
                    prefix = prefix.Length == 0 ? part : prefix + "/" + part;
                    string previous;
                    if (components.TryGetValue(prefix, out previous) && previous != prefix)
                        throw new DiagnosticFailure("DIAG_PATH_ALIAS");
                    components[prefix] = prefix;
                }
            }
            foreach (var path in paths)
            {
                for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                    if (paths.Contains(path.Substring(0, slash))) throw new DiagnosticFailure("DIAG_PATH_ALIAS");
            }
            return paths;
        }

        /// <summary>Allows only bounded relative file paths with one canonical Windows spelling per component.</summary>
        private static void ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length > 220 || path.Contains('\\') || path.StartsWith("/") ||
                path.Split('/').Any(part => part.Length == 0 || part == "." || part == ".." ||
                    part.EndsWith(".", StringComparison.Ordinal) || part.EndsWith(" ", StringComparison.Ordinal) ||
                    part.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
                    Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|\z)", RegexOptions.IgnoreCase)))
                throw new DiagnosticFailure("DIAG_MANIFEST_PATH");
        }

        /// <summary>Returns a lower-case SHA-256 identifier without preserving private input text.</summary>
        internal static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes));
        }

        /// <summary>Formats the fixed-size digest used by the signed inventory.</summary>
        internal static string Hex(byte[] bytes)
        {
            return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        }
    }
}
