using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Microsoft.Win32;

namespace FastInstaller
{
    /// <summary>Authenticates and retains the fixed optional font group inside one application instance.</summary>
    public sealed class NotoFontPackage : IDisposable
    {
        public const string RelativeDirectory = "Fonts/NotoSansSC";
        private const uint ReadAccess = 0x80000000;
        private const uint WriteAccess = 0x40000000;
        private const uint DeleteAccess = 0x00010000;
        private const uint OpenReparsePoint = 0x00200000;
        private static readonly string[] ReceiptNames = { "release.json", "release.sig" };
        private readonly Dictionary<string, SafeFileHandle> directories =
            new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileStream> files =
            new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
        private readonly string root;
        private readonly string variant;
        private readonly string groupName;
        private readonly string pendingDirectory;
        private readonly string invalidDirectory;
        private readonly string[] fontNames;

        public string FontPath { get; private set; }

        /// <summary>Lists only the fixed files owned by optional-font preparation and recovery.</summary>
        public static IEnumerable<string> ManagedRelativeFiles
        {
            get
            {
                foreach (var variant in FontRelease.Variants)
                {
                    var prefix = FontRelease.FilePrefix(variant);
                    var names = FontNamesFor(variant);
                    foreach (var group in new[] { prefix, "." + prefix + ".pending", "." + prefix + ".invalid" })
                        foreach (var name in names.Concat(ReceiptNames))
                            yield return "Fonts/" + group + "/" + name;
                    foreach (var name in names)
                        yield return "Fonts/." + prefix + ".pending/" + name + ".part";
                }
                yield return "Fonts/.noto-download.lock";
            }
        }

        /// <summary>Returns only the three exact basenames owned by a supported optional family.</summary>
        private static string[] FontNamesFor(string variant)
        {
            var prefix = FontRelease.FilePrefix(variant);
            return new[] { prefix + "-Regular.otf", prefix + "-COPYRIGHT.txt", prefix + "-LICENSE.txt" };
        }

        /// <summary>Checks the explicit optional-font allowlist without excluding an arbitrary font subtree.</summary>
        public static bool IsManagedRelativeFile(string relative)
        {
            return relative != null && ManagedRelativeFiles.Contains(relative.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>Retains the canonical existing application root and each physical local ancestor.</summary>
        private NotoFontPackage(string appRoot, string variant = "sc")
        {
            this.variant = variant;
            groupName = FontRelease.FilePrefix(variant);
            pendingDirectory = "." + groupName + ".pending";
            invalidDirectory = "." + groupName + ".invalid";
            fontNames = FontNamesFor(variant);
            root = CanonicalRoot(appRoot);
            try { LockDirectory(root); }
            catch { Dispose(); throw; }
        }

        /// <summary>Detects an installed family, requiring a Windows Fonts machine registration for all-user installs.</summary>
        public static bool SystemFontAvailable(bool machineWide = false, string variant = "sc")
        {
            var familyName = FontRelease.FamilyName(variant);
            try
            {
                using (var collection = new InstalledFontCollection())
                {
                    var families = collection.Families;
                    try
                    {
                        return families.Any(family => string.Equals(family.Name, familyName, StringComparison.OrdinalIgnoreCase)) &&
                            (!machineWide || HasMachineFont(familyName));
                    }
                    finally { foreach (var family in families) family.Dispose(); }
                }
            }
            catch (Exception error) when (error is ArgumentException || error is ExternalException ||
                error is SecurityException || error is UnauthorizedAccessException || error is IOException)
            {
                return false;
            }
        }

        /// <summary>Does not mistake the elevated administrator's personal fonts for fonts available to every user.</summary>
        private static bool HasMachineFont(string familyName)
        {
            var directory = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Fonts")) +
                Path.DirectorySeparatorChar;
            using (var registration = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts"))
            {
                if (registration == null) return false;
                foreach (var name in registration.GetValueNames())
                {
                    var suffix = name.IndexOf(" (", StringComparison.Ordinal);
                    var registeredFamily = suffix < 0 ? name : name.Substring(0, suffix);
                    if (!string.Equals(registeredFamily, familyName, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(registeredFamily, familyName + " Regular", StringComparison.OrdinalIgnoreCase)) continue;
                    var value = registration.GetValue(name) as string;
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    var path = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(directory, value));
                    if (path.StartsWith(directory, StringComparison.OrdinalIgnoreCase) && File.Exists(path) &&
                        (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0) return true;
                }
            }
            return false;
        }

        /// <summary>Opens a complete signed local group and keeps its files and directory identities read-locked.</summary>
        public static NotoFontPackage OpenLocal(string appRoot, string publicKey, string variant = "sc")
        {
            NotoFontPackage package = null;
            try
            {
                package = OpenGroup(appRoot, FontRelease.FilePrefix(variant), false, true, variant: variant);
                if (package == null) return null;
                package.VerifyGroup(publicKey);
                return package;
            }
            catch (Exception error) when (IsExpectedFailure(error))
            {
                package?.Dispose();
                throw Bounded(error, "local");
            }
        }

        /// <summary>Reuses or atomically prepares the optional signed group without changing system fonts or ACLs.</summary>
        public static async Task PrepareAsync(string appRoot, SourceConfiguration config, string publicKey,
            CancellationToken cancellation, ReleaseDownload preparedRelease = null, string preparedObjectsRoot = null,
            bool machineWide = false, string variant = "sc")
        {
            if (SystemFontAvailable(machineWide, variant)) return;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var groupName = FontRelease.FilePrefix(variant);
                var pendingDirectory = "." + groupName + ".pending";
                var invalidDirectory = "." + groupName + ".invalid";
                if (HasValidGroup(appRoot, groupName, publicKey, variant)) return;
                ReleaseDownload release = null;
                if (preparedRelease != null)
                {
                    release = Authenticate(preparedRelease, publicKey, false);
                    if (release.Manifest.GetNotoFont(variant) == null) return;
                }
                else if (preparedObjectsRoot != null) throw Failure("metadata");

                using (var owner = new NotoFontPackage(appRoot, variant))
                {
                    var fontsRoot = Path.Combine(owner.root, "Fonts");
                    owner.EnsureDirectory(fontsRoot);
                    using (await AcquireDownloadLockAsync(owner, cancellation).ConfigureAwait(false))
                    {
                        if (HasValidGroup(owner.root, groupName, publicKey, variant)) return;
                        using (OpenGroup(owner.root, groupName, false, false, variant: variant)) { }
                        using (OpenGroup(owner.root, invalidDirectory, false, false, variant: variant)) { }
                        if (HasValidGroup(owner.root, pendingDirectory, publicKey, variant))
                        {
                            RemovePartialFiles(owner.root, variant);
                            Promote(owner.root, variant);
                            return;
                        }
                        if (!GroupExists(owner, groupName) && HasValidGroup(owner.root, invalidDirectory, publicKey, variant))
                        {
                            RenameGroup(owner.root, invalidDirectory, groupName, variant);
                            return;
                        }

                        using (var client = preparedObjectsRoot == null ? new SourceClient(config, publicKey, null) : null)
                        {
                            if (release == null)
                                release = Authenticate(await client.LoadReleaseAsync(cancellation, true).ConfigureAwait(false), publicKey, true);
                            var font = release.Manifest.GetNotoFont(variant);
                            if (font == null) return;
                            PreparePending(owner, release, publicKey);
                            var transport = new InstallManifest { Version = release.Manifest.Version, Files = font.Files };
                            DownloadSource[] sources = null;
                            if (client != null)
                                sources = await client.SelectSourcesAsync(transport, cancellation).ConfigureAwait(false);
                            using (var pending = new NotoFontPackage(owner.root, variant))
                            using (var objects = preparedObjectsRoot == null ? null : new NotoFontPackage(preparedObjectsRoot))
                            {
                                var pendingRoot = Path.Combine(fontsRoot, pendingDirectory);
                                pending.LockDirectory(pendingRoot);
                                foreach (var file in transport.Files)
                                {
                                    cancellation.ThrowIfCancellationRequested();
                                    var destination = Path.Combine(pendingRoot, file.Path);
                                    RemoveMismatchedFile(pending, destination, file);
                                    if (objects != null)
                                        await CopyObjectAsync(objects, pending, file, destination, cancellation).ConfigureAwait(false);
                                    else
                                        await client.DownloadAsync(transport, file, sources, destination, null, cancellation,
                                            OpenPartial).ConfigureAwait(false);
                                }
                            }
                            RemovePartialFiles(owner.root, variant);
                            using (var complete = OpenGroup(owner.root, pendingDirectory, false, true, variant: variant))
                            {
                                if (complete == null) throw Failure("local");
                                complete.VerifyGroup(publicKey);
                            }
                            cancellation.ThrowIfCancellationRequested();
                            Promote(owner.root, variant);
                        }
                    }
                }
            }
            catch (Exception error) when (IsExpectedFailure(error))
            {
                throw Bounded(error, "download");
            }
        }

        /// <summary>Authenticates private copies of the exact release bytes instead of trusting caller-supplied objects.</summary>
        private static ReleaseDownload Authenticate(ReleaseDownload release, string publicKey, bool fontOnly)
        {
            if (release?.Bytes == null || release.Bytes.Length < 1 || release.Bytes.Length > InstallManifest.MaximumBytes)
                throw Failure("metadata");
            var bytes = (byte[])release.Bytes.Clone();
            var signature = release.Signature;
            try
            {
                var manifest = fontOnly ? InstallManifest.VerifyFontMetadata(bytes, signature, publicKey) :
                    InstallManifest.Verify(bytes, signature, publicKey);
                if (signature == null || signature.Any(value => value > 127)) throw Failure("metadata");
                return new ReleaseDownload { Bytes = bytes, Signature = signature, Manifest = manifest };
            }
            catch (Exception error) when (IsExpectedFailure(error)) { throw Failure("metadata"); }
        }

        /// <summary>Returns only a validated local group, leaving missing or damaged groups available for bounded recovery.</summary>
        private static bool HasValidGroup(string appRoot, string group, string publicKey, string variant)
        {
            try
            {
                using (var package = OpenGroup(appRoot, group, group == "." + FontRelease.FilePrefix(variant) + ".pending",
                    true, variant: variant))
                {
                    if (package == null) return false;
                    package.VerifyGroup(publicKey);
                    return true;
                }
            }
            catch (InvalidDataException error) when (error.Message == "noto:local" || error.Message == "noto:metadata" ||
                error.Message == "noto:objects") { return false; }
        }

        /// <summary>Retains one fixed group and rejects unknown children before any recovery or consumption.</summary>
        private static NotoFontPackage OpenGroup(string appRoot, string group, bool allowPartial, bool requireComplete,
            bool deleteAccess = false, string variant = "sc")
        {
            var package = new NotoFontPackage(appRoot, variant);
            try
            {
                var path = Path.Combine(package.root, "Fonts", group);
                if (!package.LockDirectory(Path.GetDirectoryName(path), true) || !package.LockDirectory(path, true, deleteAccess))
                {
                    package.Dispose();
                    return null;
                }
                var allowed = new HashSet<string>(package.fontNames.Concat(ReceiptNames), StringComparer.OrdinalIgnoreCase);
                if (allowPartial) foreach (var name in package.fontNames) allowed.Add(name + ".part");
                var count = 0;
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                {
                    if (++count > allowed.Count || !allowed.Contains(Path.GetFileName(entry))) throw Failure("local");
                    package.LockFile(entry, deleteAccess);
                }
                if (requireComplete && package.fontNames.Concat(ReceiptNames).Any(name => !package.files.ContainsKey(Path.Combine(path, name))))
                    throw Failure("local");
                package.FontPath = Path.Combine(path, package.fontNames[0]);
                return package;
            }
            catch { package.Dispose(); throw; }
        }

        /// <summary>Checks signed receipts, exact file hashes and the OpenType CFF header through retained handles.</summary>
        private InstallManifest VerifyGroup(string publicKey)
        {
            var group = Path.GetDirectoryName(FontPath);
            InstallManifest manifest;
            try
            {
                manifest = InstallManifest.VerifyFontMetadata(ReadBounded(files[Path.Combine(group, ReceiptNames[0])], InstallManifest.MaximumBytes),
                    Encoding.ASCII.GetString(ReadBounded(files[Path.Combine(group, ReceiptNames[1])], 2048)), publicKey);
            }
            catch (Exception error) when (IsExpectedFailure(error)) { throw Failure("metadata"); }
            var fontRelease = manifest.GetNotoFont(variant);
            if (fontRelease == null) throw Failure("metadata");
            foreach (var file in fontRelease.Files)
                if (!Matches(files[Path.Combine(group, file.Path)], file)) throw Failure("objects");
            var font = files[FontPath];
            font.Position = 0;
            var header = new byte[12];
            if (font.Read(header, 0, header.Length) != header.Length || header[0] != 'O' || header[1] != 'T' ||
                header[2] != 'T' || header[3] != 'O') throw Failure("objects");
            var tables = (header[4] << 8) | header[5];
            if (tables < 1 || 12L + tables * 16L > font.Length) throw Failure("objects");
            return manifest;
        }

        /// <summary>Preserves resumable bytes only when signed pending metadata identifies the same three objects.</summary>
        private static void PreparePending(NotoFontPackage owner, ReleaseDownload release, string publicKey)
        {
            var compatible = false;
            using (var pending = OpenGroup(owner.root, owner.pendingDirectory, true, false, variant: owner.variant))
            {
                if (pending != null)
                {
                    var path = Path.GetDirectoryName(pending.FontPath);
                    FileStream json, signature;
                    if (pending.files.TryGetValue(Path.Combine(path, ReceiptNames[0]), out json) &&
                        pending.files.TryGetValue(Path.Combine(path, ReceiptNames[1]), out signature))
                    {
                        try
                        {
                            var prior = InstallManifest.VerifyFontMetadata(ReadBounded(json, InstallManifest.MaximumBytes),
                                Encoding.ASCII.GetString(ReadBounded(signature, 2048)), publicKey);
                            var priorFont = prior.GetNotoFont(owner.variant);
                            compatible = priorFont != null && release.Manifest.GetNotoFont(owner.variant).Files.All(file =>
                                priorFont.Files.Any(old => old.Path == file.Path && old.Size == file.Size && old.Sha256 == file.Sha256));
                        }
                        catch (Exception error) when (IsExpectedFailure(error)) { }
                    }
                }
            }
            if (compatible) return;
            DeleteOwnedGroup(owner.root, owner.pendingDirectory, true, owner.variant);
            var pendingRoot = Path.Combine(owner.root, "Fonts", owner.pendingDirectory);
            using (var pending = new NotoFontPackage(owner.root, owner.variant))
            {
                pending.EnsureDirectory(pendingRoot);
                pending.WriteNewFile(Path.Combine(pendingRoot, ReceiptNames[0]), release.Bytes);
                pending.WriteNewFile(Path.Combine(pendingRoot, ReceiptNames[1]), Encoding.ASCII.GetBytes(release.Signature));
            }
        }

        /// <summary>Removes only an authenticated regular destination that cannot be reused for its signed object.</summary>
        private static void RemoveMismatchedFile(NotoFontPackage owner, string path, InstallFile file)
        {
            using (var stream = owner.OpenFile(path, ReadAccess | DeleteAccess, true))
            {
                if (stream == null || Matches(stream, file)) return;
                MarkForDeletion(stream.SafeFileHandle);
            }
        }

        /// <summary>Copies a locked authenticated offline object into the same guarded staging path used by downloads.</summary>
        private static async Task CopyObjectAsync(NotoFontPackage objects, NotoFontPackage pending, InstallFile file,
            string destination, CancellationToken cancellation)
        {
            using (var existing = pending.OpenFile(destination, ReadAccess, true))
                if (existing != null && Matches(existing, file)) return;
            var source = objects.LockFile(Path.Combine(objects.root, file.Asset));
            if (!Matches(source, file)) throw Failure("objects");
            source.Position = 0;
            using (var output = OpenPartial(destination + ".part", FileMode.Create))
            {
                await source.CopyToAsync(output, 64 * 1024, cancellation).ConfigureAwait(false);
                await output.FlushAsync(cancellation).ConfigureAwait(false);
            }
            using (var partial = pending.OpenFile(destination + ".part", ReadAccess | DeleteAccess))
            {
                if (!Matches(partial, file)) throw Failure("objects");
                RenameHandle(partial.SafeFileHandle, destination);
            }
        }

        /// <summary>Retains local ancestors and validates a no-follow exclusive partial before truncation or append.</summary>
        internal static FileStream OpenPartial(string path, FileMode mode)
        {
            if (path == null || !path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                (mode != FileMode.Create && mode != FileMode.Append)) throw Failure("local");
            var name = Path.GetFileName(path);
            if (!FontRelease.Variants.SelectMany(FontNamesFor).Any(value => string.Equals(name, value + ".part", StringComparison.OrdinalIgnoreCase)) &&
                !(name.Length == 73 && name.EndsWith(".bin.part", StringComparison.Ordinal) &&
                    name.Take(64).All(value => value >= '0' && value <= '9' || value >= 'a' && value <= 'f')))
                throw Failure("local");
            var owner = new NotoFontPackage(Path.GetDirectoryName(path));
            SafeFileHandle handle = null;
            FileStream stream = null;
            try
            {
                path = Path.Combine(owner.root, name);
                handle = OpenNative(path, ReadAccess | WriteAccess, 0, IntPtr.Zero, 4, OpenReparsePoint, IntPtr.Zero);
                if (handle.IsInvalid) throw NativeFailure(Marshal.GetLastWin32Error());
                ValidateHandle(handle, path, false);
                stream = new PartialFileStream(handle, owner);
                if (mode == FileMode.Create) stream.SetLength(0);
                else stream.Seek(0, SeekOrigin.End);
                return stream;
            }
            catch
            {
                if (stream != null) stream.Dispose();
                else { handle?.Dispose(); owner.Dispose(); }
                throw;
            }
        }

        /// <summary>Writes a new fixed receipt without opening or truncating an existing filesystem object.</summary>
        private void WriteNewFile(string path, byte[] bytes)
        {
            LockDirectory(Path.GetDirectoryName(path));
            var handle = OpenNative(path, ReadAccess | WriteAccess, 0, IntPtr.Zero, 1, OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); throw NativeFailure(error); }
            try
            {
                ValidateHandle(handle, path, false);
                using (var stream = new FileStream(handle, FileAccess.ReadWrite))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
            }
            finally { handle.Dispose(); }
        }

        /// <summary>Acquires the fixed instance lock with a cancellation-aware fifteen-second contention bound.</summary>
        private static async Task<FileStream> AcquireDownloadLockAsync(NotoFontPackage owner, CancellationToken cancellation)
        {
            var path = Path.Combine(owner.root, "Fonts", ".noto-download.lock");
            var watch = Stopwatch.StartNew();
            for (;;)
            {
                cancellation.ThrowIfCancellationRequested();
                var handle = OpenNative(path, ReadAccess | WriteAccess, 0, IntPtr.Zero, 4, OpenReparsePoint, IntPtr.Zero);
                if (!handle.IsInvalid)
                {
                    try { ValidateHandle(handle, path, false); return new FileStream(handle, FileAccess.ReadWrite); }
                    catch { handle.Dispose(); throw; }
                }
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (error != 32 && error != 33) throw NativeFailure(error);
                if (watch.Elapsed >= TimeSpan.FromSeconds(15)) throw Failure("busy");
                await Task.Delay(100, cancellation).ConfigureAwait(false);
            }
        }

        /// <summary>Creates only a fixed child below already retained parent identities, then retains the new directory.</summary>
        private void EnsureDirectory(string path)
        {
            LockDirectory(Path.GetDirectoryName(path));
            if (!LockDirectory(path, true))
            {
                Directory.CreateDirectory(path);
                LockDirectory(path);
            }
        }

        /// <summary>Checks the physical fixed group directory without following a path alias.</summary>
        private static bool GroupExists(NotoFontPackage owner, string group)
        {
            using (var check = new NotoFontPackage(owner.root, owner.variant))
                return check.LockDirectory(Path.Combine(owner.root, "Fonts", group), true);
        }

        /// <summary>Promotes a verified pending directory without replacing a valid group or leaving an untracked backup.</summary>
        private static void Promote(string appRoot, string variant)
        {
            using (var check = new NotoFontPackage(appRoot, variant))
            {
                DeleteOwnedGroup(appRoot, check.invalidDirectory, false, variant);
                if (GroupExists(check, check.groupName)) RenameGroup(appRoot, check.groupName, check.invalidDirectory, variant);
                RenameGroup(appRoot, check.pendingDirectory, check.groupName, variant);
                DeleteOwnedGroup(appRoot, check.invalidDirectory, false, variant);
            }
        }

        /// <summary>Atomically renames the preflighted directory object by its retained deletion-capable handle.</summary>
        private static void RenameGroup(string appRoot, string source, string destination, string variant)
        {
            using (var group = OpenGroup(appRoot, source, false, false, true, variant))
            {
                if (group == null) throw Failure("local");
                var sourcePath = Path.Combine(group.root, "Fonts", source);
                group.CloseFiles();
                RenameHandle(group.directories[sourcePath], Path.Combine(group.root, "Fonts", destination));
            }
        }

        /// <summary>Deletes only known regular single-link files and their empty fixed group directory through held handles.</summary>
        private static void DeleteOwnedGroup(string appRoot, string group, bool allowPartial, string variant)
        {
            using (var package = OpenGroup(appRoot, group, allowPartial, false, true, variant))
            {
                if (package == null) return;
                foreach (var stream in package.files.Values) MarkForDeletion(stream.SafeFileHandle);
                package.CloseFiles();
                MarkForDeletion(package.directories[Path.Combine(package.root, "Fonts", group)]);
            }
        }

        /// <summary>Removes only the three fixed leftover partial names after their complete objects have been verified.</summary>
        private static void RemovePartialFiles(string appRoot, string variant)
        {
            using (var pending = new NotoFontPackage(appRoot, variant))
            {
                var path = Path.Combine(pending.root, "Fonts", pending.pendingDirectory);
                if (!pending.LockDirectory(path, true)) return;
                foreach (var name in pending.fontNames)
                    using (var stream = pending.OpenFile(Path.Combine(path, name + ".part"), ReadAccess | DeleteAccess, true))
                        if (stream != null) MarkForDeletion(stream.SafeFileHandle);
            }
        }

        /// <summary>Retains ancestors before opening a no-follow directory and denying its rename or deletion.</summary>
        private bool LockDirectory(string path, bool mayBeMissing = false, bool deleteAccess = false)
        {
            path = Path.GetFullPath(path);
            if (directories.ContainsKey(path)) return true;
            var parent = Directory.GetParent(path);
            if (parent != null && !LockDirectory(parent.FullName, mayBeMissing)) return false;
            var handle = OpenNative(path, deleteAccess ? DeleteAccess : 0, 3, IntPtr.Zero, 3,
                0x02000000 | OpenReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (mayBeMissing && (error == 2 || error == 3)) return false;
                throw NativeFailure(error);
            }
            try { ValidateHandle(handle, path, true); directories.Add(path, handle); return true; }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Retains the read-only file object while preventing its contents or name from changing.</summary>
        private FileStream LockFile(string path, bool deleteAccess = false)
        {
            FileStream existing;
            if (files.TryGetValue(path, out existing)) return existing;
            var stream = OpenFile(path, ReadAccess | (deleteAccess ? DeleteAccess : 0));
            files.Add(path, stream);
            return stream;
        }

        /// <summary>Opens a no-follow regular file and verifies its physical identity before reading or deleting it.</summary>
        private FileStream OpenFile(string path, uint access, bool mayBeMissing = false)
        {
            LockDirectory(Path.GetDirectoryName(path));
            var handle = OpenNative(path, access, 1, IntPtr.Zero, 3, OpenReparsePoint | 0x08000000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (mayBeMissing && (error == 2 || error == 3)) return null;
                throw NativeFailure(error);
            }
            try { ValidateHandle(handle, path, false); return new FileStream(handle, FileAccess.Read, 64 * 1024, false); }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Compares the signed size and SHA-256 against an immutable retained file stream.</summary>
        private static bool Matches(FileStream stream, InstallFile file)
        {
            if (stream.Length != file.Size) return false;
            stream.Position = 0;
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == file.Sha256;
        }

        /// <summary>Reads the complete bounded metadata from the same retained object that was validated.</summary>
        private static byte[] ReadBounded(FileStream stream, int maximum)
        {
            if (stream.Length < 1 || stream.Length > maximum) throw Failure("metadata");
            stream.Position = 0;
            var bytes = new byte[(int)stream.Length];
            for (var offset = 0; offset < bytes.Length;)
            {
                var count = stream.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw Failure("metadata");
                offset += count;
            }
            return bytes;
        }

        /// <summary>Rejects remote, drive-root, relative and noncanonical application-root inputs before opening descendants.</summary>
        private static string CanonicalRoot(string appRoot)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(appRoot) || appRoot.Length < 4 || !char.IsLetter(appRoot[0]) ||
                    appRoot[1] != ':' || (appRoot[2] != '\\' && appRoot[2] != '/') || appRoot.IndexOf(':', 2) >= 0)
                    throw Failure("root");
                var result = Path.GetFullPath(appRoot).TrimEnd('\\', '/');
                if (result.Length < 4 || new DriveInfo(Path.GetPathRoot(result)).DriveType == DriveType.Network)
                    throw Failure("root");
                return result;
            }
            catch (Exception error) when (IsExpectedFailure(error)) { throw Bounded(error, "root"); }
        }

        /// <summary>Rejects reparse objects, hardlinks and aliases using the actual opened Windows handle.</summary>
        private static void ValidateHandle(SafeFileHandle handle, string expected, bool directory)
        {
            FileInformation information;
            if (!GetFileInformationByHandle(handle, out information) || (information.Attributes & 0x400) != 0 ||
                ((information.Attributes & 0x10) != 0) != directory || (!directory && information.Links != 1))
                throw Failure("local");
            var name = new StringBuilder(32768);
            var length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
            if (length == 0 || length >= name.Capacity) throw Failure("local");
            var actual = name.ToString();
            if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw Failure("root");
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual.Substring(4);
            if (!string.Equals(Path.GetFullPath(actual).TrimEnd('\\'), Path.GetFullPath(expected).TrimEnd('\\'),
                StringComparison.OrdinalIgnoreCase)) throw Failure("local");
        }

        /// <summary>Renames an already validated object without reopening a potentially substituted source path.</summary>
        private static void RenameHandle(SafeFileHandle handle, string destination)
        {
            var name = Encoding.Unicode.GetBytes(destination);
            var lengthOffset = IntPtr.Size == 8 ? 16 : 8;
            var nameOffset = lengthOffset + 4;
            var bytes = new byte[nameOffset + name.Length + 2];
            Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, bytes, lengthOffset, 4);
            Buffer.BlockCopy(name, 0, bytes, nameOffset, name.Length);
            var buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                if (!SetFileInformationByHandle(handle, 3, buffer, (uint)bytes.Length)) throw NativeFailure(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        /// <summary>Marks only an already validated deletion-capable object for deletion when its handle closes.</summary>
        private static void MarkForDeletion(SafeFileHandle handle)
        {
            var buffer = Marshal.AllocHGlobal(4);
            try
            {
                Marshal.WriteInt32(buffer, 1);
                if (!SetFileInformationByHandle(handle, 4, buffer, 4)) throw NativeFailure(Marshal.GetLastWin32Error());
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        /// <summary>Maps operating-system access and contention failures to fixed non-sensitive diagnostics.</summary>
        private static InvalidDataException NativeFailure(int error)
        {
            return Failure(error == 5 ? "access" : error == 32 || error == 33 ? "busy" : "local");
        }

        /// <summary>Identifies expected metadata, transport and filesystem failures without swallowing cancellation.</summary>
        private static bool IsExpectedFailure(Exception error)
        {
            return error is InvalidDataException || error is IOException || error is UnauthorizedAccessException || error is SecurityException ||
                error is ArgumentException || error is NotSupportedException || error is SerializationException ||
                error is CryptographicException || error is FormatException || error is System.Net.Http.HttpRequestException;
        }

        /// <summary>Preserves the fixed package codes while removing arbitrary underlying error messages and paths.</summary>
        private static InvalidDataException Bounded(Exception error, string fallback)
        {
            if (error is InvalidDataException && new[] { "root", "access", "local", "metadata", "objects", "busy", "download" }
                .Any(code => error.Message == "noto:" + code)) return (InvalidDataException)error;
            return Failure(error is UnauthorizedAccessException || error is SecurityException ? "access" : fallback);
        }

        /// <summary>Creates a bounded package error without an inner exception or local path disclosure.</summary>
        private static InvalidDataException Failure(string code)
        {
            return new InvalidDataException("noto:" + code);
        }

        /// <summary>Releases file handles before a validated directory rename or final disposal.</summary>
        private void CloseFiles()
        {
            foreach (var stream in files.Values) stream.Dispose();
            files.Clear();
        }

        /// <summary>Releases retained font and ancestor objects after the owning font session ends.</summary>
        public void Dispose()
        {
            CloseFiles();
            foreach (var handle in directories.Values.Reverse()) handle.Dispose();
            directories.Clear();
        }

        /// <summary>Keeps partial-file ancestors retained until the transport has closed the writable file.</summary>
        private sealed class PartialFileStream : FileStream
        {
            private readonly NotoFontPackage owner;

            /// <summary>Takes ownership of the validated file handle and its retained directory ancestors.</summary>
            internal PartialFileStream(SafeFileHandle handle, NotoFontPackage owner)
                : base(handle, FileAccess.ReadWrite, 64 * 1024, false)
            {
                this.owner = owner;
            }

            /// <summary>Closes the writable file before releasing its ancestor identities.</summary>
            protected override void Dispose(bool disposing)
            {
                try { base.Dispose(disposing); }
                finally { if (disposing) owner.Dispose(); }
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        /// <summary>Opens a physical filesystem object with explicit sharing, creation and no-follow semantics.</summary>
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenNative(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        /// <summary>Reads the physical file type, size and hardlink count through its retained handle.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

        /// <summary>Resolves the exact retained object to a local canonical DOS path.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

        /// <summary>Applies fixed rename or deletion operations to a previously validated retained object.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, uint informationClass, IntPtr information, uint length);
    }
}
