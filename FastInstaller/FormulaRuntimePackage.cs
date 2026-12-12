using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Serialization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;

namespace FastInstaller
{
    /// <summary>Describes the pinned JavaScript-only formula runtime and its bounded legacy or split inventory.</summary>
    [DataContract]
    public sealed class FormulaRuntimeRelease
    {
        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "archive", EmitDefaultValue = false)] public InstallFile Archive;
        [DataMember(Name = "archives", EmitDefaultValue = false)] public InstallFile[] Archives;
        [DataMember(Name = "cacheKey", EmitDefaultValue = false)] public string CacheKey;
        [DataMember(Name = "files", IsRequired = true)] public InstallFile[] Files;
        public static readonly string[] CriticalPaths = {
            "node_modules/mathjax-node/package.json", "node_modules/mathjax-node/lib/main.js",
            "node_modules/mathjax/package.json", "node_modules/mathjax/unpacked/MathJax.js",
            "node_modules/jsdom/package.json", "node_modules/jsdom/lib/api.js"
        };

        /// <summary>Rejects unbounded packages, executable binaries, conflicting paths and ambiguous entry points.</summary>
        public void Validate()
        {
            if (!Regex.IsMatch(Version ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z") ||
                Files == null || Files.Length < CriticalPaths.Length || Files.Length > 10000)
                throw FormulaRuntimePackage.Failure("metadata");
            var split = Archives != null;
            if (split ? Archive != null || Archives.Length != 2 || Archives.Any(archive => archive == null) : Archive == null || CacheKey != null)
                throw FormulaRuntimePackage.Failure("metadata");
            var archives = GetArchives();
            for (var index = 0; index < archives.Length; index++)
            {
                var archive = archives[index];
                if (archive.Path != (split ? "formula-runtime-" + (index + 1) + ".zip" : "formula-runtime.zip") ||
                    archive.Archive != null || archive.Source != null || archive.Size < 1 || archive.Size > 64L * 1024 * 1024)
                    throw FormulaRuntimePackage.Failure("metadata");
                InstallManifest.ValidateObject(archive);
            }
            if (archives.Sum(archive => archive.Size) > 64L * 1024 * 1024 || split && CacheKey != ComputeCacheKey(Archives))
                throw FormulaRuntimePackage.Failure("metadata");
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var file in Files)
            {
                if (file == null || file.Path == null || !file.Path.StartsWith("node_modules/", StringComparison.Ordinal) || !paths.Add(file.Path) ||
                    (split ? !archives.Any(archive => archive.Path == file.Archive) : file.Archive != null) ||
                    file.Source != null || file.Asset != null || file.AssetVersion != null ||
                    file.Size < 0 || file.Size > 32L * 1024 * 1024 ||
                    new[] { ".exe", ".dll", ".node", ".so", ".dylib" }.Contains(Path.GetExtension(file.Path).ToLowerInvariant()) ||
                    (CriticalPaths.Contains(file.Path, StringComparer.Ordinal) ? !Regex.IsMatch(file.Sha256 ?? "", @"\A[a-f0-9]{64}\z") : file.Sha256 != null))
                    throw FormulaRuntimePackage.Failure("metadata");
                InstallManifest.ValidatePath("fastjs-runtime/" + file.Path, true);
                total = checked(total + file.Size);
            }
            if (total > 256L * 1024 * 1024 || CriticalPaths.Any(path => !Files.Any(file => file.Path == path)) ||
                split && archives.Any(archive => !Files.Any(file => file.Archive == archive.Path)))
                throw FormulaRuntimePackage.Failure("metadata");
            if (split)
            {
                var ordered = Files.OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
                for (var index = 0; index < ordered.Length; index++)
                    if (ordered[index].Archive != archives[index % 2].Path) throw FormulaRuntimePackage.Failure("metadata");
            }
            foreach (var file in Files)
                for (var parent = Path.GetDirectoryName(file.Path.Replace('/', '\\')); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    if (paths.Contains(parent.Replace('\\', '/'))) throw FormulaRuntimePackage.Failure("metadata");
        }

        /// <summary>Returns the authenticated transports without adding the optional component to base installation.</summary>
        internal InstallFile[] GetArchives()
        {
            return Archives ?? new[] { Archive };
        }

        /// <summary>Binds the split cache to the exact fixed-order archive bytes, independent of application version.</summary>
        private static string ComputeCacheKey(InstallFile[] archives)
        {
            var text = "formula-runtime-split-v1\nformula-runtime-1.zip:" + archives[0].Sha256 +
                "\nformula-runtime-2.zip:" + archives[1].Sha256;
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.ASCII.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
    }

    /// <summary>Prepares only the signed formula extension in the owning user's content-addressed cache.</summary>
    public sealed class FormulaRuntimePackage : IDisposable
    {
        private readonly JapaneseSearchPackage files;
        private readonly HashSet<string> ensuredDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly InstallationScope.TreeValidation security = new InstallationScope.TreeValidation(InstallationScope.CurrentUser);
        private readonly List<FormulaRuntimePackage> preparedParts = new List<FormulaRuntimePackage>();
        public string Root => files.Root;
        public bool IsBundled { get; private set; }

        /// <summary>Reuses the existing component no-follow, single-link and retained-handle implementation.</summary>
        private FormulaRuntimePackage(string root)
        {
            files = new JapaneseSearchPackage(root);
            ensuredDirectories.Add(files.Root);
        }

        /// <summary>Binds cache ownership to archive content rather than an arbitrary caller-selected directory.</summary>
        public static string GetCacheRoot(FormulaRuntimeRelease descriptor)
        {
            descriptor.Validate();
            return Path.Combine(JapaneseSearchPackage.ComponentDataRoot, "RuntimeComponents", "Formula", descriptor.CacheKey ?? descriptor.Archive.Sha256);
        }

        /// <summary>Identifies the intact archive seed used only by a complete offline diagnostic packet.</summary>
        public static string SeedRelativePath(FormulaRuntimeRelease descriptor, InstallFile archive = null)
        {
            descriptor.Validate();
            archive = archive ?? descriptor.Archive;
            if (archive == null || !descriptor.GetArchives().Contains(archive)) throw Failure("metadata");
            return "Components/Formula/" + (descriptor.CacheKey ?? descriptor.Archive.Sha256) + "/" + archive.Path;
        }

        /// <summary>Authenticates installed metadata or the fixed, signed portable diagnostic metadata.</summary>
        public static ReleaseDownload ReadRelease(string appRoot, string publicKey)
        {
            try
            {
                var installed = File.Exists(Path.Combine(appRoot, "FastGoTo.install.json")) || File.Exists(Path.Combine(appRoot, "FastGoTo.install.sig"));
                using (var owner = new JapaneseSearchPackage(appRoot))
                {
                    var bytes = JapaneseSearchPackage.ReadBounded(owner.LockFile(Path.Combine(appRoot,
                        installed ? "FastGoTo.install.json" : "FastGoTo.formula.json")), InstallManifest.MaximumBytes);
                    var signature = Encoding.ASCII.GetString(JapaneseSearchPackage.ReadBounded(owner.LockFile(Path.Combine(appRoot,
                        installed ? "FastGoTo.install.sig" : "FastGoTo.formula.sig")), 2048));
                    var manifest = installed ? InstallManifest.VerifyInstalled(bytes, signature, publicKey) :
                        InstallManifest.VerifyFormulaMetadata(bytes, signature, publicKey);
                    return new ReleaseDownload { Bytes = bytes, Signature = signature, Manifest = manifest };
                }
            }
            catch (Exception error) when (Expected(error)) { throw Bounded(error, "metadata"); }
        }

        /// <summary>Retains the explicitly signed legacy bundled entry points, never selecting an undeclared local library.</summary>
        public static FormulaRuntimePackage OpenBundled(string appRoot, ReleaseDownload release, string publicKey)
        {
            FormulaRuntimePackage owner = null;
            try
            {
                var manifest = InstallManifest.VerifyInstalled(release.Bytes, release.Signature, publicKey);
                if (manifest.FormulaRuntime != null) throw Failure("metadata");
                var entries = manifest.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                var scope = InstallationScope.FromRoot(appRoot);
                owner = new FormulaRuntimePackage(appRoot) { IsBundled = true };
                foreach (var name in FormulaRuntimeRelease.CriticalPaths)
                {
                    InstallFile member;
                    if (!entries.TryGetValue("fastjs-runtime/" + name, out member)) throw Failure("metadata");
                    var path = Path.Combine(owner.Root, "fastjs-runtime", name.Replace('/', '\\'));
                    scope.ValidateFile(path);
                    var stream = owner.files.LockFile(path);
                    if (stream.Length != member.Size || member.Sha256 != null && !JapaneseSearchPackage.Matches(stream, member))
                        throw Failure("entry");
                }
                return owner;
            }
            catch (Exception error) when (Expected(error)) { owner?.Dispose(); throw Bounded(error, "local"); }
            catch { owner?.Dispose(); throw; }
        }

        /// <summary>Authenticates the cached archive and retains its exact bounded tree and critical entry points.</summary>
        public static FormulaRuntimePackage OpenLocal(ReleaseDownload release, string publicKey, CancellationToken cancellation,
            Action<string> diagnostic = null)
        {
            FormulaRuntimePackage owner = null;
            var validationClock = diagnostic == null ? null : System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var descriptor = Authenticate(release, publicKey).FormulaRuntime;
                var root = GetCacheRoot(descriptor);
                if (!Directory.Exists(root))
                {
                    SourceClient.ReportDiagnostic(diagnostic, "phase=component-cache;status=miss");
                    return null;
                }
                owner = new FormulaRuntimePackage(root);
                if (!File.Exists(Path.Combine(root, "release.json")) || !File.Exists(Path.Combine(root, "release.sig")) ||
                    descriptor.GetArchives().Any(archive => !File.Exists(Path.Combine(root, archive.Path))))
                {
                    owner.Dispose();
                    SourceClient.ReportDiagnostic(diagnostic, "phase=component-cache;status=incomplete");
                    return null;
                }
                FormulaRuntimeRelease receipt;
                try
                {
                    var receiptBytes = JapaneseSearchPackage.ReadBounded(owner.files.LockFile(Path.Combine(root, "release.json")), InstallManifest.MaximumBytes);
                    var receiptSignature = Encoding.ASCII.GetString(JapaneseSearchPackage.ReadBounded(owner.files.LockFile(Path.Combine(root, "release.sig")), 2048));
                    receipt = InstallManifest.VerifyFormulaMetadata(receiptBytes, receiptSignature, publicKey).FormulaRuntime;
                }
                catch (Exception error) when (error is InvalidDataException || error is FormatException || error is SerializationException ||
                    error is System.Security.Cryptography.CryptographicException || error is System.Xml.XmlException) { throw Failure("receipt"); }
                var expectedFiles = descriptor.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
                var receiptArchives = receipt.GetArchives();
                var archives = descriptor.GetArchives();
                if (receipt.Version != descriptor.Version || receipt.CacheKey != descriptor.CacheKey ||
                    receiptArchives.Length != archives.Length || receiptArchives.Where((archive, index) =>
                        archive.Path != archives[index].Path || archive.Sha256 != archives[index].Sha256 || archive.Size != archives[index].Size).Any() ||
                    receipt.Files.Length != descriptor.Files.Length ||
                    receipt.Files.Any(file => !expectedFiles.TryGetValue(file.Path, out var expected) ||
                        expected.Size != file.Size || expected.Sha256 != file.Sha256 || expected.Archive != file.Archive))
                    throw Failure("receipt");
                foreach (var archive in archives)
                    if (!JapaneseSearchPackage.Matches(owner.files.LockFile(Path.Combine(root, archive.Path)), archive)) throw Failure("archive");
                owner.ValidateTree(descriptor, true, cancellation);
                SourceClient.ReportDiagnostic(diagnostic, "phase=cache-validation;status=complete;members=" + descriptor.Files.Length +
                    ";elapsedMs=" + (validationClock?.ElapsedMilliseconds ?? 0));
                SourceClient.ReportDiagnostic(diagnostic, "phase=component-cache;status=hit");
                return owner;
            }
            catch (Exception error) when (Expected(error)) { owner?.Dispose(); throw Bounded(error, "local"); }
            catch { owner?.Dispose(); throw; }
        }

        /// <summary>Downloads one signed archive and commits readiness after exact bounded extraction, with cancellation and retry.</summary>
        public static async Task<FormulaRuntimePackage> PrepareAsync(string appRoot, SourceConfiguration configuration,
            string publicKey, CancellationToken cancellation, ReleaseDownload release, Action<long> progress = null,
            Action<string> diagnostic = null)
        {
            FormulaRuntimePackage owner = null;
            FormulaRuntimePackage[] parts = null;
            try
            {
                var bytes = release?.Bytes == null ? null : (byte[])release.Bytes.Clone();
                var signature = release?.Signature;
                var manifest = InstallManifest.VerifyFormulaMetadata(bytes, signature, publicKey);
                release = new ReleaseDownload { Bytes = bytes, Signature = signature, Manifest = manifest };
                var descriptor = manifest.FormulaRuntime;
                cancellation.ThrowIfCancellationRequested();
                var root = GetCacheRoot(descriptor);
                InstallationScope.CurrentUser.CreateDirectory(root, false);
                owner = new FormulaRuntimePackage(root);
                using (await owner.AcquireLockAsync(cancellation).ConfigureAwait(false))
                {
                    FormulaRuntimePackage completed;
                    try { completed = OpenLocal(release, publicKey, cancellation, diagnostic); }
                    catch (InvalidDataException error) when (error.Message == "FORMULA-RUNTIME code=archive" ||
                        error.Message == "FORMULA-RUNTIME code=entry" || error.Message == "FORMULA-RUNTIME code=size" ||
                        error.Message == "FORMULA-RUNTIME code=receipt" || error.Message == "FORMULA-RUNTIME code=inventory") { completed = null; }
                    if (completed != null) return completed;
                    owner.ValidateTree(descriptor, false, cancellation);
                    var archives = descriptor.GetArchives();
                    parts = new FormulaRuntimePackage[archives.Length];
                    for (var index = 0; index < parts.Length; index++) parts[index] = new FormulaRuntimePackage(root);
                    var inputs = new FileStream[archives.Length];
                    var received = new long[archives.Length];
                    Action<string>[] diagnostics = archives.Select((archive, index) => diagnostic == null ? null :
                        (Action<string>)(record => ReportArchiveDiagnostic(diagnostic, record, index))).ToArray();
                    await RunPartsAsync(archives.Length, async (index, stopped) =>
                    {
                        var archive = archives[index];
                        var part = parts[index];
                        var cached = Path.Combine(root, archive.Path);
                        Action<long> report = progress == null ? null : (Action<long>)(value =>
                        {
                            lock (received) { received[index] = value; progress(received.Sum()); }
                        });
                        await part.AcquireArchiveAsync(appRoot, configuration, publicKey, stopped, release, archive,
                            cached, report, diagnostics[index]).ConfigureAwait(false);
                        inputs[index] = part.files.LockFile(cached);
                        part.security.ValidateFile(cached);
                        if (!JapaneseSearchPackage.Matches(inputs[index], archive)) throw Failure("archive");
                        foreach (var remainder in new[] { archive.Asset, archive.Asset + ".part" })
                        {
                            var path = Path.Combine(root, remainder);
                            if (File.Exists(path)) part.files.DeleteFile(path);
                        }
                    }, cancellation).ConfigureAwait(false);
                    await RunPartsAsync(archives.Length, (index, stopped) =>
                    {
                        var members = descriptor.Files.Where(file => descriptor.Archives == null || file.Archive == archives[index].Path).ToArray();
                        parts[index].ExtractArchive(inputs[index], members, stopped, diagnostics[index]);
                        return Task.CompletedTask;
                    }, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    var readinessClock = diagnostic == null ? null : System.Diagnostics.Stopwatch.StartNew();
                    SourceClient.ReportDiagnostic(diagnostic, "phase=readiness;status=begin");
                    owner.ValidateWrittenInventory(descriptor, cancellation);
                    owner.files.ReplaceReceiptRetained("release.json", release.Bytes);
                    owner.files.ReplaceReceiptRetained("release.sig", Encoding.ASCII.GetBytes(release.Signature));
                    owner.security.ValidateFile(Path.Combine(root, "release.json"));
                    owner.security.ValidateFile(Path.Combine(root, "release.sig"));
                    SourceClient.ReportDiagnostic(diagnostic, "phase=component-receipt;status=committed");
                    SourceClient.ReportDiagnostic(diagnostic, "phase=readiness;status=complete;members=" + descriptor.Files.Length +
                        ";elapsedMs=" + (readinessClock?.ElapsedMilliseconds ?? 0));
                    owner.preparedParts.AddRange(parts);
                    parts = null;
                    var prepared = owner;
                    owner = null;
                    return prepared;
                }
            }
            catch (Exception error) when (Expected(error)) { throw Bounded(error, "prepare"); }
            finally
            {
                if (parts != null) foreach (var part in parts) part?.Dispose();
                owner?.Dispose();
            }
        }

        /// <summary>Adds only the fixed transport index to existing bounded opt-in records.</summary>
        private static void ReportArchiveDiagnostic(Action<string> diagnostic, string record, int index)
        {
            SourceClient.ReportDiagnostic(diagnostic, record + ";archiveIndex=" + (index + 1));
        }

        /// <summary>Joins both independent workers before cleanup and preserves the first actual failure.</summary>
        private static async Task RunPartsAsync(int count, Func<int, CancellationToken, Task> action, CancellationToken cancellation)
        {
            using (var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                ExceptionDispatchInfo failure = null;
                var jobs = Enumerable.Range(0, count).Select(index => Task.Run(async () =>
                {
                    try { await action(index, stopped.Token).ConfigureAwait(false); }
                    catch (Exception error)
                    {
                        Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
                        stopped.Cancel();
                    }
                })).ToArray();
                await Task.WhenAll(jobs).ConfigureAwait(false);
                failure?.Throw();
                cancellation.ThrowIfCancellationRequested();
            }
        }

        /// <summary>Validates one signed part before writing and keeps every created object protected through use.</summary>
        private void ExtractArchive(FileStream input, InstallFile[] members, CancellationToken cancellation, Action<string> diagnostic)
        {
            input.Position = 0;
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                var expected = members.ToDictionary(file => file.Path, StringComparer.Ordinal);
                if (zip.Entries.Count != expected.Count) throw Failure("inventory");
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in zip.Entries)
                {
                    InstallFile member;
                    var type = (entry.ExternalAttributes >> 16) & 0xf000;
                    if (!expected.TryGetValue(entry.FullName, out member) || !seen.Add(entry.FullName) || entry.Length != member.Size ||
                        (type != 0 && type != 0x8000) || (entry.ExternalAttributes & 0x400) != 0) throw Failure("inventory");
                }
                var clock = diagnostic == null ? null : System.Diagnostics.Stopwatch.StartNew();
                SourceClient.ReportDiagnostic(diagnostic, "phase=extract;status=begin;members=" + members.Length);
                var buffer = new byte[65536];
                foreach (var entry in zip.Entries)
                {
                    cancellation.ThrowIfCancellationRequested();
                    var member = expected[entry.FullName];
                    var path = Path.Combine(Root, member.Path.Replace('/', '\\'));
                    EnsureDirectory(Path.GetDirectoryName(path));
                    if (File.Exists(path)) files.DeleteFile(path);
                    FileStream output;
                    using (var content = entry.Open()) output = files.WriteNewRetained(path, content, member.Size, cancellation, buffer);
                    security.ValidateFile(path);
                    if (member.Sha256 != null && !JapaneseSearchPackage.Matches(output, member)) throw Failure("entry");
                }
                SourceClient.ReportDiagnostic(diagnostic, "phase=extract;status=complete;members=" + members.Length +
                    ";elapsedMs=" + (clock?.ElapsedMilliseconds ?? 0));
            }
        }

        /// <summary>Rejects extra or missing entries after joined writes without reopening the already retained files.</summary>
        private void ValidateWrittenInventory(FormulaRuntimeRelease descriptor, CancellationToken cancellation)
        {
            var members = new HashSet<string>(descriptor.Files.Select(file => file.Path), StringComparer.Ordinal);
            var allowed = new HashSet<string>(members, StringComparer.Ordinal) { "release.json", "release.sig", "formula-runtime.lock" };
            foreach (var archive in descriptor.GetArchives()) allowed.Add(archive.Path);
            var directories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in members)
                for (var parent = Path.GetDirectoryName(member.Replace('/', '\\')); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    directories.Add(parent.Replace('\\', '/'));
            var found = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(); pending.Push(Root);
            while (pending.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                foreach (var path in Directory.GetFileSystemEntries(pending.Pop()))
                {
                    var relative = path.Substring(Root.Length + 1).Replace('\\', '/');
                    var attributes = File.GetAttributes(path);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw Failure("identity");
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (!directories.Contains(relative)) throw Failure("inventory");
                        pending.Push(path);
                    }
                    else if (!allowed.Contains(relative) || !found.Add(relative)) throw Failure("inventory");
                }
            }
            if (members.Any(path => !found.Contains(path))) throw Failure("inventory");
        }

        /// <summary>Allows only signed member paths and the component's fixed transaction files.</summary>
        private void ValidateTree(FormulaRuntimeRelease descriptor, bool complete, CancellationToken cancellation)
        {
            var members = descriptor.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
            var allowed = new HashSet<string>(members.Keys, StringComparer.Ordinal) { "release.json", "release.sig", "formula-runtime.lock" };
            foreach (var archive in descriptor.GetArchives())
            {
                allowed.Add(archive.Path);
                if (!complete) { allowed.Add(archive.Asset); allowed.Add(archive.Asset + ".part"); }
            }
            var directories = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in members.Keys)
                for (var parent = Path.GetDirectoryName(member.Replace('/', '\\')); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                    directories.Add(parent.Replace('\\', '/'));
            var found = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(); pending.Push(Root);
            while (pending.Count != 0)
            {
                cancellation.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                files.LockDirectory(directory);
                security.ValidateDirectory(directory);
                foreach (var path in Directory.GetFileSystemEntries(directory))
                {
                    cancellation.ThrowIfCancellationRequested();
                    var relative = path.Substring(Root.Length + 1).Replace('\\', '/');
                    if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
                    {
                        if (!directories.Contains(relative)) throw Failure("inventory");
                        pending.Push(path);
                        continue;
                    }
                    if (!allowed.Contains(relative) || !found.Add(relative)) throw Failure("inventory");
                    security.ValidateFile(path);
                    if (relative == "formula-runtime.lock") continue;
                    if (!complete) { using (files.OpenFile(path)) { } continue; }
                    // The transfer object authenticates all bytes; only fixed load entry points are rehashed.
                    var stream = files.LockFile(path);
                    InstallFile member;
                    if (!members.TryGetValue(relative, out member)) continue;
                    if (stream.Length != member.Size) throw Failure("size");
                    if (member.Sha256 != null && !JapaneseSearchPackage.Matches(stream, member)) throw Failure("entry");
                }
            }
            if (complete && members.Keys.Any(path => !found.Contains(path))) throw Failure("inventory");
        }

        /// <summary>Creates and locks only missing private directories below the already retained cache root.</summary>
        private void EnsureDirectory(string path)
        {
            if (ensuredDirectories.Contains(path)) return;
            EnsureDirectory(Path.GetDirectoryName(path));
            security.CreateDirectory(path);
            files.LockDirectory(path);
            ensuredDirectories.Add(path);
        }

        /// <summary>Serializes preparations across processes without an unbounded wait or unresponsive cancellation.</summary>
        private async Task<FileStream> AcquireLockAsync(CancellationToken cancellation)
        {
            var deadline = DateTime.UtcNow.AddMinutes(3);
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                try { return files.OpenFile(Path.Combine(Root, "formula-runtime.lock"), 0xC0000000, 4, 0); }
                catch (IOException) when (DateTime.UtcNow < deadline) { await Task.Delay(150, cancellation).ConfigureAwait(false); }
            }
        }

        /// <summary>Reuses an authenticated seed or downloads through the configured signed-object source fallback.</summary>
        private async Task AcquireArchiveAsync(string appRoot, SourceConfiguration configuration, string publicKey,
            CancellationToken cancellation, ReleaseDownload release, InstallFile archive, string destination, Action<long> progress, Action<string> diagnostic)
        {
            var descriptor = release.Manifest.FormulaRuntime;
            if (File.Exists(destination))
            {
                using (var input = files.OpenFile(destination))
                    if (JapaneseSearchPackage.Matches(input, archive))
                    {
                        SourceClient.ReportDiagnostic(diagnostic, "phase=archive-acquire;status=verified;source=cache;bytes=" + input.Length);
                        progress?.Invoke(input.Length);
                        return;
                    }
                files.DeleteFile(destination);
            }
            var seed = Path.Combine(appRoot, SeedRelativePath(descriptor, archive).Replace('/', '\\'));
            if (File.Exists(seed))
            {
                using (var source = new JapaneseSearchPackage(Path.GetDirectoryName(seed)))
                using (var input = source.OpenFile(seed))
                {
                    if (!JapaneseSearchPackage.Matches(input, archive)) throw Failure("archive");
                    input.Position = 0;
                    files.WriteNew(destination, input, archive.Size, cancellation);
                    SourceClient.ReportDiagnostic(diagnostic, "phase=archive-acquire;status=verified;source=seed;bytes=" + archive.Size);
                    progress?.Invoke(input.Length);
                    return;
                }
            }
            if (configuration == null) throw Failure("source");
            var download = Path.Combine(Root, archive.Asset);
            using (var client = new SourceClient(configuration, publicKey, null))
            {
                var transport = new InstallManifest { Version = release.Manifest.Version, Files = new[] { archive } };
                SourceClient.ReportDiagnostic(diagnostic, "phase=source-select;status=begin");
                var sources = await client.SelectSourcesAsync(transport, cancellation).ConfigureAwait(false);
                SourceClient.ReportDiagnostic(diagnostic, "phase=source-select;status=selected;count=" + sources.Length);
                await client.DownloadAsync(transport, archive, sources, download, progress, cancellation,
                    NotoFontPackage.OpenPartial, diagnostic).ConfigureAwait(false);
            }
            using (var input = files.OpenFile(download))
            {
                if (!JapaneseSearchPackage.Matches(input, archive)) throw Failure("archive");
                input.Position = 0;
                files.WriteNew(destination, input, archive.Size, cancellation);
            }
            SourceClient.ReportDiagnostic(diagnostic, "phase=archive-acquire;status=verified;source=download;bytes=" + archive.Size);
            files.DeleteFile(download);
        }

        /// <summary>Consumes only immutable metadata authenticated against the Host-embedded trust root.</summary>
        private static InstallManifest Authenticate(ReleaseDownload release, string publicKey)
        {
            if (release == null) throw Failure("metadata");
            return InstallManifest.VerifyFormulaMetadata(release.Bytes, release.Signature, publicKey);
        }

        /// <summary>Classifies operational failures without exposing private paths or exception payloads.</summary>
        private static bool Expected(Exception error)
        {
            return error is IOException || error is InvalidDataException || error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException ||
                error is FormatException || error is SerializationException || error is System.Security.SecurityException ||
                error is System.Security.Cryptography.CryptographicException || error is System.Xml.XmlException || error is System.Net.Http.HttpRequestException;
        }

        /// <summary>Preserves fixed formula error codes while stripping other component or platform details.</summary>
        private static InvalidDataException Bounded(Exception error, string fallback)
        {
            return error is InvalidDataException && error.Message.StartsWith("FORMULA-RUNTIME code=", StringComparison.Ordinal)
                ? (InvalidDataException)error : Failure(error is UnauthorizedAccessException ? "access" : fallback);
        }

        /// <summary>Creates a fixed, payload-free operational diagnostic.</summary>
        internal static InvalidDataException Failure(string code)
        {
            return new InvalidDataException("FORMULA-RUNTIME code=" + code);
        }

        /// <summary>Releases the cache identities after this Host has stopped issuing formula requests.</summary>
        public void Dispose()
        {
            foreach (var part in preparedParts) part.Dispose();
            preparedParts.Clear();
            files.Dispose();
        }
    }
}
