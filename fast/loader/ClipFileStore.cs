using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace fast.loader
{
    /// <summary>
    /// A directory of opaque UTF-8, no-preamble .md values. Pass the clips directory,
    /// not its parent. Callers normalize titles before calling the CRUD methods.
    /// Expected values use ordinal equality, including whitespace and empty strings.
    /// Store instances serialize through a file lock. Uncoordinated external editors
    /// are detected by optimistic checks, not by a filesystem compare-and-swap API.
    /// </summary>
    public sealed class ClipFileStore
    {
        private const string StateName = ".clip-state";
        private const int MaxTitleLength = 252; // Windows component limit minus .md.
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string directory;
        private readonly string stateDirectory;

        public ClipFileStore(string directoryPath)
        {
            if (String.IsNullOrWhiteSpace(directoryPath))
                throw new ArgumentException("A clips directory is required.", "directoryPath");
            directory = Path.GetFullPath(directoryPath);
            Directory.CreateDirectory(directory);
            RejectReparsePoint(directory);
            stateDirectory = Path.Combine(directory, StateName);
            Directory.CreateDirectory(stateDirectory);
            RejectReparsePoint(stateDirectory);
            using (AcquireLock()) RecoverImports();
        }

        public string DirectoryPath { get { return directory; } }

        public string[] ListKeys()
        {
            using (AcquireLock())
            {
                RecoverImports();
                var keys = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in Directory.GetFiles(directory))
                {
                    if (!String.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase))
                        continue;
                    RejectReparsePoint(path);
                    string key = Path.GetFileNameWithoutExtension(path);
                    ValidateKey(key);
                    if (!seen.Add(key)) throw new IOException("Ambiguous case-insensitive clip filename: " + key);
                    keys.Add(key);
                }
                return keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray();
            }
        }

        public bool TryRead(string key, out string value)
        {
            ValidateKey(key);
            using (AcquireLock())
            {
                RecoverImports();
                string path = FindPath(key);
                if (path == null) { value = null; return false; }
                value = ReadValue(path);
                return true;
            }
        }

        public void Create(string key, string value)
        {
            ValidateKey(key);
            RequireValue(value, "value");
            using (AcquireLock())
            {
                RecoverImports();
                EnsureAbsent(key);
                PublishNew(PathFor(key), value);
            }
        }

        public void Update(string key, string value, string expectedValue)
        {
            ValidateKey(key);
            RequireValue(value, "value");
            RequireValue(expectedValue, "expectedValue");
            using (AcquireLock())
            {
                RecoverImports();
                UpdateCore(RequirePath(key), value, expectedValue);
            }
        }

        /// <summary>
        /// Never overwrites another key. A rename with unchanged content is a single
        /// filesystem move. A rename plus edit publishes the destination before removing
        /// the source: interruption may leave both copies, but never removes the sole copy.
        /// A case-only rename is explicitly rejected before any mutation.
        /// </summary>
        public void Rename(string oldKey, string newKey, string value, string expectedValue)
        {
            ValidateKey(oldKey);
            ValidateKey(newKey);
            RequireValue(value, "value");
            RequireValue(expectedValue, "expectedValue");
            using (AcquireLock())
            {
                RecoverImports();
                string source = RequirePath(oldKey);
                CheckExpected(source, expectedValue);
                if (String.Equals(oldKey, newKey, StringComparison.OrdinalIgnoreCase))
                {
                    if (!String.Equals(Path.GetFileNameWithoutExtension(source), newKey, StringComparison.Ordinal))
                        throw new ArgumentException("A case-only rename is not supported. Use a different intermediate title.", "newKey");
                    UpdateCore(source, value, expectedValue);
                    return;
                }
                EnsureAbsent(newKey);
                if (String.Equals(value, expectedValue, StringComparison.Ordinal))
                {
                    CheckExpected(source, expectedValue);
                    File.Move(source, PathFor(newKey));
                    return;
                }
                PublishNew(PathFor(newKey), value);
                // If an external edit races this operation, preserve BOTH files and report.
                CheckExpected(source, expectedValue);
                File.Delete(source);
            }
        }

        public void Delete(string key, string expectedValue)
        {
            ValidateKey(key);
            RequireValue(expectedValue, "expectedValue");
            using (AcquireLock())
            {
                RecoverImports();
                string path = RequirePath(key);
                CheckExpected(path, expectedValue);
                File.Delete(path);
            }
        }

        /// <summary>
        /// Copies legacy entries only; it never changes the legacy database. A completed
        /// receipt is keyed by the exact original legacy key (SHA-256), not by its current
        /// filename or value. Keep .clip-state with clips when copying/backing up this store.
        /// A receipt remains after rename/delete, preventing legacy data from reappearing.
        /// Invalid normalized titles receive a safe fallback; collisions receive a suffix.
        /// Individual input/IO failures are reported and remain eligible for a later retry.
        /// </summary>
        public ClipImportResult ImportLegacy(IEnumerable<KeyValuePair<string, string>> entries,
                                             Func<string, string> normalize)
        {
            if (entries == null) throw new ArgumentNullException("entries");
            if (normalize == null) throw new ArgumentNullException("normalize");
            var result = new ClipImportResult();
            using (AcquireLock())
            {
                RecoverImports();
                foreach (var entry in entries)
                {
                    try
                    {
                        ImportEntry(entry, normalize, result);
                    }
                    catch (ArgumentException ex) { result.AddIssue(entry.Key, ex.Message); }
                    catch (IOException ex) { result.AddIssue(entry.Key, ex.Message); }
                    catch (UnauthorizedAccessException ex) { result.AddIssue(entry.Key, ex.Message); }
                    catch (NotSupportedException ex) { result.AddIssue(entry.Key, ex.Message); }
                }
            }
            return result;
        }

        public static void ValidateKey(string key)
        {
            if (String.IsNullOrWhiteSpace(key) || key.Length > MaxTitleLength)
                throw new ArgumentException("A nonempty Windows filename of at most 252 characters is required.", "key");
            if (key[key.Length - 1] == ' ' || key[key.Length - 1] == '.')
                throw new ArgumentException("Clip titles cannot end in a space or period.", "key");
            foreach (char c in key)
            {
                if (c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0)
                    throw new ArgumentException("Clip title contains a character forbidden in Windows filenames.", "key");
            }
            string stem = key.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                stem == "CONIN$" || stem == "CONOUT$" ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                                     stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 "123456789\u00b9\u00b2\u00b3".IndexOf(stem[3]) >= 0))
                throw new ArgumentException("Clip title is a reserved Windows device name.", "key");
            Utf8.GetByteCount(key); // Reject malformed UTF-16 instead of silently replacing it.
        }

        private void ImportEntry(KeyValuePair<string, string> entry, Func<string, string> normalize,
                                 ClipImportResult result)
        {
            if (entry.Key == null) throw new ArgumentException("A legacy key cannot be null.");
            RequireValue(entry.Value, "legacy value");
            string id = Hash(entry.Key);
            string planPath = StatePath(id, ".plan");
            string donePath = StatePath(id, ".done");
            if (File.Exists(donePath))
            {
                var completed = ReadPlan(donePath);
                result.AddMapping(entry.Key, completed.Key, false);
                return;
            }
            if (File.Exists(planPath))
            {
                CompleteImport(id);
                result.AddMapping(entry.Key, ReadPlan(donePath).Key, false);
                return;
            }

            string key;
            try
            {
                key = normalize(entry.Key);
                ValidateKey(key);
            }
            catch (ArgumentException ex)
            {
                key = "Legacy " + id.Substring(0, 16);
                result.AddIssue(entry.Key, "Imported with a fallback title: " + ex.Message, false);
            }
            key = AvailableImportKey(key, id);
            string payload = StatePath(id, ".pending");
            string valueHash = Hash(entry.Value);
            if (File.Exists(payload))
            {
                // An interruption before plan publication may leave a complete staged value.
                // Never discard a staged value that differs from this legacy snapshot.
                if (!String.Equals(Hash(ReadValue(payload)), valueHash, StringComparison.Ordinal))
                    throw new IOException("A different pending legacy value requires inspection: " + id);
            }
            else PublishNew(payload, entry.Value);
            PublishNew(planPath, SerializePlan(new ImportPlan(key, valueHash)));
            CompleteImport(id);
            result.AddMapping(entry.Key, ReadPlan(donePath).Key, true);
        }

        private void RecoverImports()
        {
            foreach (string path in Directory.GetFiles(stateDirectory, "*.plan").OrderBy(p => p, StringComparer.Ordinal))
            {
                RejectReparsePoint(path);
                string id = Path.GetFileNameWithoutExtension(path);
                if (id.Length != 64 || id.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
                    throw new IOException("Invalid legacy import journal filename.");
                CompleteImport(id);
            }
        }

        private void CompleteImport(string id)
        {
            string planPath = StatePath(id, ".plan");
            string donePath = StatePath(id, ".done");
            if (File.Exists(donePath))
                throw new IOException("Both pending and completed legacy receipts exist: " + id);
            ImportPlan plan = ReadPlan(planPath);
            string pendingPath = StatePath(id, ".pending");
            if (File.Exists(pendingPath))
            {
                if (!String.Equals(Hash(ReadValue(pendingPath)), plan.ValueHash, StringComparison.Ordinal))
                    throw new IOException("Pending legacy content does not match its journal: " + id);
                string freeKey = AvailableImportKey(plan.Key, id);
                if (!String.Equals(freeKey, plan.Key, StringComparison.Ordinal))
                {
                    // A file appeared after planning. Preserve it and redirect this import.
                    plan = new ImportPlan(freeKey, plan.ValueHash);
                    ReplaceText(planPath, SerializePlan(plan));
                }
                File.Move(pendingPath, PathFor(plan.Key));
            }
            // The pending payload disappears ONLY when the atomic move publishes it.
            // If the process stops after that move, a missing payload proves publication;
            // do not recreate it even when the user has since renamed/deleted the clip.
            File.Move(planPath, donePath);
        }

        private string AvailableImportKey(string preferred, string id)
        {
            if (FindPath(preferred) == null && !Directory.Exists(PathFor(preferred))) return preferred;
            for (int attempt = 1; attempt <= 10000; attempt++)
            {
                string suffix = " (legacy " + id.Substring(0, 16) + (attempt == 1 ? "" : "-" + attempt) + ")";
                string prefix = TruncateTitle(preferred, MaxTitleLength - suffix.Length);
                string candidate = prefix + suffix;
                if (FindPath(candidate) == null && !Directory.Exists(PathFor(candidate))) return candidate;
            }
            throw new IOException("No unused clip filename could be allocated for the legacy entry.");
        }

        private static string TruncateTitle(string value, int maximum)
        {
            if (value.Length <= maximum) return value;
            int length = maximum;
            if (length > 0 && Char.IsHighSurrogate(value[length - 1])) length--;
            return value.Substring(0, length);
        }

        private FileStream AcquireLock()
        {
            RejectReparsePoint(directory);
            RejectReparsePoint(stateDirectory);
            string path = Path.Combine(stateDirectory, "store.lock");
            RejectReparsePointIfPresent(path);
            // Fail promptly rather than blocking the launcher indefinitely.
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        private string PathFor(string key) { return Path.Combine(directory, key + ".md"); }
        private string StatePath(string id, string extension) { return Path.Combine(stateDirectory, id + extension); }

        private string FindPath(string key)
        {
            string wanted = key + ".md";
            string found = null;
            foreach (string path in Directory.GetFileSystemEntries(directory))
            {
                if (!String.Equals(Path.GetFileName(path), wanted, StringComparison.OrdinalIgnoreCase)) continue;
                RejectReparsePoint(path);
                if (Directory.Exists(path)) throw new IOException("A directory occupies the clip filename: " + key);
                if (found != null) throw new IOException("Ambiguous case-insensitive clip filename: " + key);
                found = path;
            }
            return found;
        }

        private string RequirePath(string key)
        {
            string path = FindPath(key);
            if (path == null) throw new FileNotFoundException("Clip does not exist: " + key, PathFor(key));
            return path;
        }

        private void EnsureAbsent(string key)
        {
            if (FindPath(key) != null) throw new IOException("A clip with this title already exists: " + key);
        }

        private static void RequireValue(string value, string parameter)
        {
            if (value == null) throw new ArgumentNullException(parameter);
            Utf8.GetByteCount(value);
        }

        private static string ReadValue(string path)
        {
            RejectReparsePoint(path);
            // Decode bytes directly: a leading U+FEFF in the value is data, not a preamble
            // to be silently removed by StreamReader's BOM detection.
            return Utf8.GetString(File.ReadAllBytes(path));
        }

        private static void CheckExpected(string path, string expected)
        {
            if (!String.Equals(ReadValue(path), expected, StringComparison.Ordinal))
                throw new ClipConflictException("The clip changed after it was read. Reload it before saving or deleting.");
        }

        private static void UpdateCore(string path, string value, string expected)
        {
            CheckExpected(path, expected);
            if (String.Equals(value, expected, StringComparison.Ordinal)) return;
            string temporary = WriteTemporary(Path.GetDirectoryName(path), value);
            try
            {
                CheckExpected(path, expected);
                File.Replace(temporary, path, null); // No delete-and-recreate fallback.
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void PublishNew(string destination, string value)
        {
            string temporary = WriteTemporary(Path.GetDirectoryName(destination), value);
            try { File.Move(temporary, destination); } // Atomic, no-overwrite publication.
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void ReplaceText(string destination, string value)
        {
            RejectReparsePoint(destination);
            string temporary = WriteTemporary(Path.GetDirectoryName(destination), value);
            try { File.Replace(temporary, destination, null); }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string WriteTemporary(string parent, string value)
        {
            string path = Path.Combine(parent, ".clip-" + Guid.NewGuid().ToString("N") + ".tmp");
            byte[] bytes = Utf8.GetBytes(value);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            return path;
        }

        private static string Hash(string value)
        {
            using (var hash = SHA256.Create())
            {
                byte[] bytes = hash.ComputeHash(Utf8.GetBytes(value));
                var text = new StringBuilder(bytes.Length * 2);
                foreach (byte b in bytes) text.Append(b.ToString("x2"));
                return text.ToString();
            }
        }

        private static string SerializePlan(ImportPlan plan)
        {
            return "clip-import-v1\n" + Convert.ToBase64String(Utf8.GetBytes(plan.Key)) + "\n" + plan.ValueHash + "\n";
        }

        private static ImportPlan ReadPlan(string path)
        {
            string[] lines = ReadValue(path).Split('\n');
            if (lines.Length != 4 || lines[0] != "clip-import-v1" || lines[3] != "" ||
                lines[2].Length != 64 || lines[2].Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
                throw new IOException("Invalid legacy import receipt: " + Path.GetFileName(path));
            string key;
            try { key = Utf8.GetString(Convert.FromBase64String(lines[1])); }
            catch (FormatException ex) { throw new IOException("Invalid legacy import title encoding.", ex); }
            ValidateKey(key);
            return new ImportPlan(key, lines[2]);
        }

        private static void RejectReparsePoint(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Symbolic links and reparse points are not supported in the clip store.");
        }

        private static void RejectReparsePointIfPresent(string path)
        {
            if (File.Exists(path) || Directory.Exists(path)) RejectReparsePoint(path);
        }

        private sealed class ImportPlan
        {
            public readonly string Key;
            public readonly string ValueHash;
            public ImportPlan(string key, string valueHash) { Key = key; ValueHash = valueHash; }
        }
    }

    public sealed class ClipConflictException : IOException
    {
        public ClipConflictException(string message) : base(message) { }
    }

    public sealed class ClipImportResult
    {
        private readonly List<ClipImportIssue> issues = new List<ClipImportIssue>();
        private readonly List<ClipImportMapping> mappings = new List<ClipImportMapping>();
        public int ImportedCount { get; private set; }
        public int AlreadyImportedCount { get; private set; }
        public int FailedCount { get; private set; }
        public IList<ClipImportIssue> Issues { get { return issues.AsReadOnly(); } }
        public IList<ClipImportMapping> Mappings { get { return mappings.AsReadOnly(); } }
        internal void AddIssue(string key, string message, bool isFailure = true)
        {
            if (isFailure) FailedCount++;
            issues.Add(new ClipImportIssue(key, message, isFailure));
        }
        internal void AddMapping(string legacyKey, string fileKey, bool imported)
        {
            if (imported) ImportedCount++; else AlreadyImportedCount++;
            mappings.Add(new ClipImportMapping(legacyKey, fileKey));
        }
    }

    public sealed class ClipImportIssue
    {
        public string LegacyKey { get; private set; }
        public string Message { get; private set; }
        public bool IsFailure { get; private set; }
        internal ClipImportIssue(string key, string message, bool isFailure)
        { LegacyKey = key; Message = message; IsFailure = isFailure; }
    }

    public sealed class ClipImportMapping
    {
        public string LegacyKey { get; private set; }
        public string FileKey { get; private set; }
        internal ClipImportMapping(string legacyKey, string fileKey) { LegacyKey = legacyKey; FileKey = fileKey; }
    }
}
