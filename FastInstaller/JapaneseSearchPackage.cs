using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using Microsoft.Win32.SafeHandles;

namespace FastInstaller
{
    /// <summary>Describes only the fixed Japanese tokenizer archive and its two bounded members.</summary>
    [DataContract]
    public sealed class JapaneseSearchRelease
    {
        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "archive", IsRequired = true)] public InstallFile Archive;
        [DataMember(Name = "files", IsRequired = true)] public InstallFile[] Files;

        /// <summary>Rejects arbitrary code packages, redirects, duplicate members and unbounded metadata.</summary>
        public void Validate()
        {
            if (string.IsNullOrEmpty(Version) || !System.Text.RegularExpressions.Regex.IsMatch(Version, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z") ||
                Archive == null || Archive.Path != "japanese-search.zip" || Archive.Archive != null || Archive.Source != null ||
                Archive.Size < 1 || Archive.Size > 20L * 1024 * 1024 || Files == null || Files.Length != 2)
                throw new InvalidDataException("JAPANESE-SEARCH code=metadata");
            InstallManifest.ValidateObject(Archive);
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in Files)
            {
                if (file == null || !names.Add(file.Path) || file.Archive != null || file.Source != null ||
                    file.Asset != null || file.AssetVersion != null || file.Size < 1 ||
                    (file.Path != "FastGoTo.Japanese.Kuromoji.dll" && file.Path != "THIRD-PARTY-NOTICES.txt") ||
                    file.Size > (file.Path == "FastGoTo.Japanese.Kuromoji.dll" ? 16L : 1L) * 1024 * 1024 ||
                    !System.Text.RegularExpressions.Regex.IsMatch(file.Sha256 ?? "", @"\A[a-f0-9]{64}\z"))
                    throw new InvalidDataException("JAPANESE-SEARCH code=metadata");
            }
        }
    }

    /// <summary>Retains one signed Japanese dictionary package in the owning user's immutable version cache.</summary>
    public sealed partial class JapaneseSearchPackage : IDisposable
    {
        private const string ArchiveName = "japanese-search.zip";
        private static readonly string[] ReadyNames = { ArchiveName, "FastGoTo.Japanese.Kuromoji.dll",
            "THIRD-PARTY-NOTICES.txt", "release.json", "release.sig" };
        private readonly Dictionary<string, SafeFileHandle> directories = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly List<FileStream> files = new List<FileStream>();
        public string Root { get; private set; }

        /// <summary>Retains the physical cache directory and all ancestors before inspecting its contents.</summary>
        internal JapaneseSearchPackage(string root)
        {
            Root = Path.GetFullPath(root).TrimEnd('\\');
            try { LockDirectory(Root); }
            catch { Dispose(); throw; }
        }

        /// <summary>Keeps downloaded code for the protected profile installation under the same trusted profile.</summary>
        internal static string ComponentDataRoot
        {
            get
            {
                if (string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'), InstallationScope.CurrentUserRoot,
                    StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fastgoto-components");
                if (string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'), InstallationScope.SystemCurrentUserRoot,
                    StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(Path.GetDirectoryName(InstallationScope.SystemCurrentUserRoot), ".fastgoto-components");
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo");
            }
        }

        /// <summary>Binds the fixed user cache to the signed archive content, independent of application version.</summary>
        public static string GetCacheRoot(JapaneseSearchRelease release)
        {
            release.Validate();
            return Path.Combine(ComponentDataRoot, "SearchComponents", "Japanese", release.Archive.Sha256);
        }

        /// <summary>Identifies the sole optional archive owned by an installation, without allowing an arbitrary subtree.</summary>
        public static string SeedRelativePath(JapaneseSearchRelease release)
        {
            release.Validate();
            return "Components/Japanese/" + release.Archive.Sha256 + "/" + ArchiveName;
        }

        /// <summary>Lists the optional installation seed only; runtime caches never belong to the installation tree.</summary>
        public static IEnumerable<string> ManagedRelativeFiles(InstallManifest manifest)
        {
            if (manifest.JapaneseSearch != null) yield return SeedRelativePath(manifest.JapaneseSearch);
        }

        /// <summary>Authenticates the exact installed release using retained no-follow metadata handles.</summary>
        public static ReleaseDownload ReadInstalledRelease(string appRoot, string publicKey)
        {
            try
            {
                using (var owner = new JapaneseSearchPackage(appRoot))
                {
                    var bytes = ReadBounded(owner.LockFile(Path.Combine(owner.Root, "FastGoTo.install.json")), InstallManifest.MaximumBytes);
                    var signature = Encoding.ASCII.GetString(ReadBounded(owner.LockFile(Path.Combine(owner.Root, "FastGoTo.install.sig")), 2048));
                    return new ReleaseDownload { Bytes = bytes, Signature = signature, Manifest = InstallManifest.VerifyInstalled(bytes, signature, publicKey) };
                }
            }
            catch (Exception error) when (Expected(error)) { throw Bounded(error, "metadata"); }
        }

        /// <summary>Verifies the archive and critical dictionary from locked objects and retains them until Core exits.</summary>
        public static JapaneseSearchPackage OpenLocal(string appRoot, string publicKey, ReleaseDownload release)
        {
            JapaneseSearchPackage owner = null;
            try
            {
                var manifest = Authenticate(release, publicKey);
                var descriptor = manifest.JapaneseSearch;
                var root = GetCacheRoot(descriptor);
                if (!Directory.Exists(root)) return null;
                owner = new JapaneseSearchPackage(root);
                InstallationScope.CurrentUser.ValidateDirectory(root);
                var names = Directory.GetFileSystemEntries(root).Select(Path.GetFileName).ToArray();
                if (ReadyNames.Any(name => !File.Exists(Path.Combine(root, name)))) { owner.Dispose(); return null; }
                if (names.Any(name => !ReadyNames.Contains(name, StringComparer.Ordinal) && name != "japanese-search.lock"))
                    throw Failure("inventory");
                var receiptStream = owner.LockFile(Path.Combine(root, "release.json"));
                var signatureStream = owner.LockFile(Path.Combine(root, "release.sig"));
                JapaneseSearchRelease receipt;
                try
                {
                    var receiptBytes = ReadBounded(receiptStream, InstallManifest.MaximumBytes);
                    var receiptSignature = Encoding.ASCII.GetString(ReadBounded(signatureStream, 2048));
                    receipt = InstallManifest.VerifyJapaneseMetadata(receiptBytes, receiptSignature, publicKey).JapaneseSearch;
                }
                catch (Exception error) when (Expected(error)) { throw Failure("receipt"); }
                if (receipt.Archive.Sha256 != descriptor.Archive.Sha256 || receipt.Files.Any(file =>
                    !descriptor.Files.Any(expected => expected.Path == file.Path && expected.Size == file.Size && expected.Sha256 == file.Sha256)))
                    throw Failure("receipt");
                if (!Matches(owner.LockFile(Path.Combine(root, ArchiveName)), descriptor.Archive)) throw Failure("archive");
                foreach (var file in descriptor.Files)
                {
                    var path = Path.Combine(root, file.Path);
                    InstallationScope.CurrentUser.ValidateFile(path);
                    if (!Matches(owner.LockFile(path), file)) throw Failure("entry");
                }
                return owner;
            }
            catch (Exception error) when (Expected(error)) { owner?.Dispose(); throw Bounded(error, "local"); }
        }

        /// <summary>Prepares only the authenticated archive inside a fresh installer stage for the selected language.</summary>
        public static async Task PrepareSeedAsync(string appRoot, SourceConfiguration configuration, string publicKey,
            CancellationToken cancellation, ReleaseDownload release, string preparedRoot = null, Action<long> progress = null)
        {
            try
            {
                var descriptor = Authenticate(release, publicKey).JapaneseSearch;
                var destination = Path.Combine(appRoot, SeedRelativePath(descriptor).Replace('/', '\\'));
                if (preparedRoot != null && !File.Exists(Path.Combine(preparedRoot, descriptor.Archive.Asset))) throw Failure("objects");
                EnsureSeedDirectory(Path.GetDirectoryName(destination));
                using (var owner = new JapaneseSearchPackage(Path.GetDirectoryName(destination)))
                    await AcquireArchiveAsync(owner, release, configuration, publicKey, cancellation,
                        preparedRoot == null ? null : Path.Combine(preparedRoot, descriptor.Archive.Asset), destination, progress).ConfigureAwait(false);
            }
            catch (Exception error) when (Expected(error)) { throw Bounded(error, "download"); }
        }

        /// <summary>Downloads or resumes one signed archive, expands its exact bounded inventory, and publishes readiness last.</summary>
        public static async Task<JapaneseSearchPackage> PrepareAsync(string appRoot, SourceConfiguration configuration,
            string publicKey, CancellationToken cancellation, ReleaseDownload release, Action<long> progress = null)
        {
            try
            {
                var descriptor = Authenticate(release, publicKey).JapaneseSearch;
                cancellation.ThrowIfCancellationRequested();
                JapaneseSearchPackage local;
                try { local = OpenLocal(appRoot, publicKey, release); }
                catch (InvalidDataException error) when (error.Message == "JAPANESE-SEARCH code=archive" ||
                    error.Message == "JAPANESE-SEARCH code=entry" || error.Message == "JAPANESE-SEARCH code=receipt") { local = null; }
                if (local != null) return local;
                var root = GetCacheRoot(descriptor);
                InstallationScope.CurrentUser.CreateDirectory(root, false);
                using (var owner = new JapaneseSearchPackage(root))
                using (await owner.AcquireLockAsync(cancellation).ConfigureAwait(false))
                {
                    // An interrupted preparation owns only these fixed names; never clear user data or another version.
                    var allowed = ReadyNames.Concat(new[] { "japanese-search.lock", descriptor.Archive.Asset, descriptor.Archive.Asset + ".part" });
                    if (Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Any(name => !allowed.Contains(name, StringComparer.Ordinal)))
                        throw Failure("inventory");
                    var cached = Path.Combine(root, ArchiveName);
                    var seed = Path.Combine(appRoot, SeedRelativePath(descriptor).Replace('/', '\\'));
                    await AcquireArchiveAsync(owner, release, configuration, publicKey, cancellation, seed, cached, progress).ConfigureAwait(false);
                    foreach (var remainder in new[] { descriptor.Archive.Asset, descriptor.Archive.Asset + ".part" })
                        if (File.Exists(Path.Combine(root, remainder))) owner.DeleteFile(Path.Combine(root, remainder));
                    using (var archive = owner.LockFile(cached))
                    using (var zip = new ZipArchive(archive, ZipArchiveMode.Read, true))
                    {
                        var remaining = descriptor.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                        if (zip.Entries.Count != remaining.Count) throw Failure("inventory");
                        foreach (var entry in zip.Entries)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            InstallFile expected;
                            var type = (entry.ExternalAttributes >> 16) & 0xf000;
                            if (!remaining.TryGetValue(entry.FullName, out expected) || entry.Length != expected.Size ||
                                (type != 0 && type != 0x8000) || (entry.ExternalAttributes & 0x400) != 0) throw Failure("inventory");
                            remaining.Remove(entry.FullName);
                            var path = Path.Combine(root, expected.Path);
                            if (File.Exists(path))
                            {
                                using (var existing = owner.OpenFile(path))
                                    if (Matches(existing, expected)) continue;
                                owner.DeleteFile(path);
                            }
                            using (var input = entry.Open()) owner.WriteNew(path, input, expected.Size, cancellation);
                            using (var completed = owner.OpenFile(path))
                                if (!Matches(completed, expected)) throw Failure("entry");
                        }
                    }
                    cancellation.ThrowIfCancellationRequested();
                    owner.ReplaceReceipt("release.json", release.Bytes);
                    owner.ReplaceReceipt("release.sig", Encoding.ASCII.GetBytes(release.Signature));
                }
                return OpenLocal(appRoot, publicKey, release) ?? throw Failure("readiness");
            }
            catch (Exception error) when (Expected(error)) { throw Bounded(error, "download"); }
        }

        /// <summary>Uses only metadata whose raw signature was checked against the application-embedded trust root.</summary>
        private static InstallManifest Authenticate(ReleaseDownload release, string publicKey)
        {
            if (release == null) throw Failure("metadata");
            return InstallManifest.VerifyJapaneseMetadata(release.Bytes, release.Signature, publicKey);
        }

        /// <summary>Acquires a per-content lock without blocking cancellation or keeping a live Core waiting indefinitely.</summary>
        private async Task<FileStream> AcquireLockAsync(CancellationToken cancellation)
        {
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                try { return OpenFile(Path.Combine(Root, "japanese-search.lock"), 0xC0000000, 4, 0); }
                catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(150, cancellation).ConfigureAwait(false); }
            }
        }

        /// <summary>Reuses a signed seed or transfers the one pinned content object with existing source fallback and resume rules.</summary>
        private static async Task AcquireArchiveAsync(JapaneseSearchPackage owner, ReleaseDownload release,
            SourceConfiguration configuration, string publicKey, CancellationToken cancellation, string seed,
            string destination, Action<long> progress)
        {
            var descriptor = Authenticate(release, publicKey).JapaneseSearch;
            if (File.Exists(destination))
            {
                using (var input = owner.OpenFile(destination))
                    if (Matches(input, descriptor.Archive)) { progress?.Invoke(input.Length); return; }
                owner.DeleteFile(destination);
            }
            if (seed != null && File.Exists(seed))
            {
                using (var source = new JapaneseSearchPackage(Path.GetDirectoryName(seed)))
                using (var input = source.OpenFile(seed))
                {
                    if (!Matches(input, descriptor.Archive)) throw Failure("archive");
                    input.Position = 0;
                    owner.WriteNew(destination, input, descriptor.Archive.Size, cancellation);
                    progress?.Invoke(descriptor.Archive.Size);
                    return;
                }
            }
            if (configuration == null) throw Failure("source");
            var download = Path.Combine(owner.Root, descriptor.Archive.Asset);
            using (var client = new SourceClient(configuration, publicKey, null))
            {
                var transport = new InstallManifest { Version = Authenticate(release, publicKey).Version, Files = new[] { descriptor.Archive } };
                var sources = await client.SelectSourcesAsync(transport, cancellation).ConfigureAwait(false);
                await client.DownloadAsync(transport, descriptor.Archive, sources, download, progress, cancellation,
                    NotoFontPackage.OpenPartial).ConfigureAwait(false);
            }
            using (var input = owner.OpenFile(download))
            {
                if (!Matches(input, descriptor.Archive)) throw Failure("archive");
                input.Position = 0;
                owner.WriteNew(destination, input, descriptor.Archive.Size, cancellation);
            }
            owner.DeleteFile(download);
        }

        /// <summary>Creates only missing installer-owned directories without changing existing ACLs.</summary>
        private static void EnsureSeedDirectory(string path)
        {
            if (Directory.Exists(path)) return;
            EnsureSeedDirectory(Path.GetDirectoryName(path));
            using (var parent = new JapaneseSearchPackage(Path.GetDirectoryName(path))) Directory.CreateDirectory(path);
        }

        /// <summary>Locks each physical ancestor against rename before opening a descendant.</summary>
        internal void LockDirectory(string path)
        {
            if (directories.ContainsKey(path)) return;
            var parent = Directory.GetParent(path);
            if (parent != null) LockDirectory(parent.FullName);
            var handle = OpenNative(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw Failure("directory"); }
            try { ValidateHandle(handle, path, true); directories.Add(path, handle); }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Retains a no-follow regular single-link file without permitting content writes or deletion.</summary>
        internal FileStream LockFile(string path)
        {
            var stream = OpenFile(path);
            files.Add(stream);
            return stream;
        }

        /// <summary>Validates the actual opened file identity rather than trusting a preceding path observation.</summary>
        internal FileStream OpenFile(string path, uint access = 0x80000000, uint creation = 3, uint share = 1, int bufferSize = 65536)
        {
            LockDirectory(Path.GetDirectoryName(path));
            var handle = OpenNative(path, access, share, IntPtr.Zero, creation, 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var code = Marshal.GetLastWin32Error(); handle.Dispose();
                if (code == 32 || code == 33) throw new IOException("JAPANESE-SEARCH code=busy");
                throw Failure("file");
            }
            try { ValidateHandle(handle, path, false); return new FileStream(handle, access == 0x80000000 || access == 0x80010000 ? FileAccess.Read : FileAccess.ReadWrite, bufferSize, false); }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Writes a new bounded file exclusively and flushes it before readiness can become visible.</summary>
        internal void WriteNew(string path, Stream input, long maximum, CancellationToken cancellation, bool durable = true)
        {
            using (var output = OpenFile(path, 0xC0000000, 1, 0))
                CopyBounded(input, output, maximum, cancellation, new byte[65536], durable);
        }

        /// <summary>Retains the exclusively created object through readiness and use, denying other writes or replacement.</summary>
        internal FileStream WriteNewRetained(string path, Stream input, long maximum, CancellationToken cancellation, byte[] buffer)
        {
            // Node reads retained modules; other writers and deletion remain denied.
            var output = OpenFile(path, 0xC0000000, 1, 1, 1);
            try
            {
                CopyBounded(input, output, maximum, cancellation, buffer, false);
                output.Position = 0;
                files.Add(output);
                return output;
            }
            catch { output.Dispose(); throw; }
        }

        /// <summary>Copies exactly the signed member length without hashing ordinary expanded files.</summary>
        private static void CopyBounded(Stream input, FileStream output, long maximum, CancellationToken cancellation,
            byte[] buffer, bool durable)
        {
            long copied = 0; int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                if ((copied += count) > maximum) throw Failure("size");
                output.Write(buffer, 0, count);
            }
            if (copied != maximum) throw Failure("size");
            output.Flush(durable);
        }

        /// <summary>Replaces only a fixed readiness receipt while holding the directory identity.</summary>
        internal void ReplaceReceipt(string name, byte[] bytes)
        {
            var path = Path.Combine(Root, name);
            if (File.Exists(path)) DeleteFile(path);
            using (var input = new MemoryStream(bytes, false)) WriteNew(path, input, bytes.Length, CancellationToken.None);
        }

        /// <summary>Commits the fixed receipt while retaining its created identity against later writes or replacement.</summary>
        internal void ReplaceReceiptRetained(string name, byte[] bytes)
        {
            var path = Path.Combine(Root, name);
            if (File.Exists(path)) DeleteFile(path);
            using (var input = new MemoryStream(bytes, false))
            {
                var receipt = WriteNewRetained(path, input, bytes.Length, CancellationToken.None, new byte[65536]);
                receipt.Flush(true);
            }
        }

        /// <summary>Deletes only the validated regular file represented by the retained deletion-capable handle.</summary>
        internal void DeleteFile(string path)
        {
            using (var stream = OpenFile(path, 0x80010000, 3, 1))
            {
                var value = 1;
                if (!SetFileInformationByHandle(stream.SafeFileHandle, 4, ref value, 4)) throw Failure("delete");
            }
        }

        /// <summary>Compares signed size and hash on the same immutable object subsequently used by the caller.</summary>
        internal static bool Matches(FileStream stream, InstallFile file)
        {
            stream.Position = 0;
            if (stream.Length != file.Size) return false;
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == file.Sha256;
        }

        /// <summary>Reads bounded metadata from its retained file handle.</summary>
        internal static byte[] ReadBounded(FileStream stream, int maximum)
        {
            if (stream.Length < 1 || stream.Length > maximum) throw Failure("metadata");
            stream.Position = 0;
            var bytes = new byte[(int)stream.Length];
            for (var offset = 0; offset < bytes.Length;)
            {
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read == 0) throw Failure("metadata");
                offset += read;
            }
            return bytes;
        }

        /// <summary>Rejects redirects, aliases and hardlinks by inspecting the opened physical Windows object.</summary>
        private static void ValidateHandle(SafeFileHandle handle, string expected, bool directory)
        {
            FileInformation information;
            if (!GetFileInformationByHandle(handle, out information) || (information.Attributes & 0x400) != 0 ||
                ((information.Attributes & 0x10) != 0) != directory || !directory && information.Links != 1) throw Failure("identity");
            var name = new StringBuilder(32768);
            var size = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
            if (size == 0 || size >= name.Capacity) throw Failure("identity");
            var actual = name.ToString();
            if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw Failure("path");
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual.Substring(4);
            if (!string.Equals(Path.GetFullPath(actual).TrimEnd('\\'), Path.GetFullPath(expected).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) throw Failure("path");
        }

        /// <summary>Classifies failures without exposing paths, private contents or underlying exception messages.</summary>
        private static bool Expected(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is CryptographicException ||
                error is System.Security.SecurityException || error is ArgumentException || error is InvalidOperationException ||
                error is FormatException || error is SerializationException || error is System.Xml.XmlException ||
                error is System.Net.Http.HttpRequestException;
        }

        /// <summary>Preserves only the fixed package error code and strips all private inner exceptions.</summary>
        private static InvalidDataException Bounded(Exception error, string fallback)
        {
            return error is InvalidDataException && error.Message.StartsWith("JAPANESE-SEARCH code=", StringComparison.Ordinal)
                ? (InvalidDataException)error : Failure(error is UnauthorizedAccessException ? "access" : fallback);
        }

        /// <summary>Creates a bounded operational diagnostic without a path or private payload.</summary>
        private static InvalidDataException Failure(string code)
        {
            return new InvalidDataException("JAPANESE-SEARCH code=" + code);
        }

        /// <summary>Releases critical bytes after the owning Core has stopped using the package.</summary>
        public void Dispose()
        {
            foreach (var stream in files) stream.Dispose();
            files.Clear();
            foreach (var handle in directories.Values.Reverse()) handle.Dispose();
            directories.Clear();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenNative(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref int information, uint size);
    }
}
