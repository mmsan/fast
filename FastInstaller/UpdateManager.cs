using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;

namespace FastInstaller
{
    /// <summary>Coordinates only signed product updates and their bounded local startup transaction.</summary>
    internal static class UpdateManager
    {
        private const string Marker = "FastGoTo.install.json";
        private const string Signature = "FastGoTo.install.sig";
        private const string Updater = "FastGoToUpdater.exe";
        private const string StartUserWorker = "--update-start-user";
        private const string StartElevatedWorker = "--update-elevated";
        private const int SmallFileLimit = 64 * 1024;
        private const int CandidateHealthTimeoutSeconds = 300;

        internal enum WorkerStartupPhase { Validate, PrepareFiles, StartProcess, RecordResult }

        [EventSource(Name = "FastGoTo-Updater")]
        private sealed class WorkerStartupEvents : EventSource
        {
            internal static readonly WorkerStartupEvents Log = new WorkerStartupEvents();

            [Event(1, Level = EventLevel.Error)]
            public void StubFailed(string phase, string category, int nativeError)
            {
                if (IsEnabled()) WriteEvent(1, phase, category, nativeError);
            }

            [Event(2, Level = EventLevel.Error)]
            public void PermissionRejected(string phase, string directory, string code, string reason, string action)
            {
                if (IsEnabled()) WriteEvent(2, phase, directory, code, reason, action);
            }
        }

        /// <summary>Tracks the current local operation even before an update state directory can be opened.</summary>
        private sealed class UpdateDiagnostic
        {
            private readonly bool reportToCaller;
            private string step;
            private string directory;
            private Exception reported;

            /// <summary>Relays direct command errors and uses the existing updater trace for detached processes.</summary>
            internal UpdateDiagnostic(bool reportToCaller)
            {
                this.reportToCaller = reportToCaller;
            }

            /// <summary>Records the fixed step and its operation directory for errors without a typed path.</summary>
            internal void Locate(string step, string directory)
            {
                this.step = step;
                this.directory = directory;
            }

            /// <summary>Reports a permission failure without changing the command result or recovery.</summary>
            internal void Report(Exception error)
            {
                if (step == null || ReferenceEquals(reported, error)) return;
                try
                {
                    var issue = InstallationPathIssue.FromException(error, directory);
                    if (issue == null) return;
                    reported = error;
                    if (reportToCaller)
                    {
                        var bytes = Encoding.UTF8.GetBytes(issue.ToUpdateRecord(step) + "\n");
                        using (var stream = Console.OpenStandardError()) stream.Write(bytes, 0, bytes.Length);
                    }
                    else
                    {
                        var locale = InstallerText.Locale;
                        WorkerStartupEvents.Log.PermissionRejected(step, issue.Directory, issue.Code,
                            issue.Reason(locale), issue.Guidance(locale));
                    }
                }
                catch (Exception) { } // Diagnostics must not change the updater's exit or recovery behavior.
            }

            /// <summary>Keeps the same permission detail in existing transaction diagnostics after the Host has exited.</summary>
            internal string Describe(Exception error)
            {
                try
                {
                    var issue = InstallationPathIssue.FromException(error, directory);
                    if (issue != null)
                    {
                        var locale = InstallerText.Locale;
                        return step + " | " + issue.Directory + " | " + issue.Code + " | " + issue.Reason(locale) + " " + issue.Guidance(locale);
                    }
                }
                catch (Exception) { }
                return ErrorText(error);
            }
        }

        /// <summary>Reports only the updater stage, exception category and native error, without paths or exception text.</summary>
        internal static void ReportWorkerStartupFailure(WorkerStartupPhase phase, string category, int nativeError = 0)
        {
            try { WorkerStartupEvents.Log.StubFailed(phase.ToString(), category, nativeError); }
            catch (Exception) { } // Diagnostics must not change the updater's exit or recovery behavior.
        }

        /// <summary>Identifies the internal worker startup commands for both installation scopes.</summary>
        internal static bool IsWorkerStartupCommand(string command)
        {
            return command == StartUserWorker || command == StartElevatedWorker;
        }
        private const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.CreateDirectories |
            FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes;

        [DataContract]
        internal sealed class UpdateState
        {
            [DataMember(Name = "lastCheckUtcTicks")] public long LastCheckUtcTicks;
            [DataMember(Name = "failedVersions")] public string[] FailedVersions;
            [DataMember(Name = "lastError")] public string LastError;
            [DataMember(Name = "automaticUpdatesDisabled")] public bool AutomaticUpdatesDisabled;
        }

        [DataContract]
        internal sealed class ReadyUpdate
        {
            [DataMember(Name = "schemaVersion")] public int SchemaVersion;
            [DataMember(Name = "nonce")] public string Nonce;
            [DataMember(Name = "root")] public string Root;
            [DataMember(Name = "version")] public string Version;
            [DataMember(Name = "manifestSha256")] public string ManifestSha256;
            [DataMember(Name = "originalManifestSha256")] public string OriginalManifestSha256;
            [DataMember(Name = "japaneseSearchPrepared", EmitDefaultValue = false)] public bool JapaneseSearchPrepared;
        }

        [DataContract]
        private sealed class TransactionRecord
        {
            [DataMember(Name = "nonce")] public string Nonce;
            [DataMember(Name = "root")] public string Root;
            [DataMember(Name = "version")] public string Version;
            [DataMember(Name = "processId")] public int ProcessId;
            [DataMember(Name = "startUtcTicks")] public long StartUtcTicks;
            [DataMember(Name = "hostProcessId")] public int HostProcessId;
            [DataMember(Name = "hostStartUtcTicks")] public long HostStartUtcTicks;
            [DataMember(Name = "backup")] public string Backup;
            [DataMember(Name = "image")] public string Image;
            [DataMember(Name = "stage")] public string Stage;
            [DataMember(Name = "error")] public string Error;
        }

        /// <summary>Owns only the update candidate tree until signed startup commit releases its crash cleanup.</summary>
        private sealed class CandidateJob : IDisposable
        {
            private IntPtr job;
            internal Process Process { get; private set; }

            /// <summary>Creates the exact image suspended and atomically enrolled before any candidate code can run.</summary>
            internal CandidateJob(string executable, string argument, string directory)
            {
                RequireNormalUser();
                executable = Canonical(executable);
                var created = new CreatedProcess();
                IntPtr attributes = IntPtr.Zero, jobs = IntPtr.Zero;
                var initialized = false;
                try
                {
                    job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    var limits = new JobExtendedLimitInformation();
                    limits.Basic.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE; no inherited handle or breakaway grant.
                    if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobExtendedLimitInformation))))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    IntPtr size = IntPtr.Zero;
                    InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                    if (size == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                    attributes = Marshal.AllocHGlobal(size);
                    if (!InitializeProcThreadAttributeList(attributes, 1, 0, ref size))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    initialized = true;
                    jobs = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(jobs, job);
                    if (!UpdateProcThreadAttribute(attributes, 0, new IntPtr(0x2000D), jobs,
                        new IntPtr(IntPtr.Size), IntPtr.Zero, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    var startup = new StartupInfoEx { Info = new StartupInfo {
                        Size = Marshal.SizeOf(typeof(StartupInfoEx)), Flags = 1 }, Attributes = attributes };
                    if (!CreateProcess(executable, new StringBuilder(Program.Quote(executable) + " " + argument),
                        IntPtr.Zero, IntPtr.Zero, false, 0x00080000 | 0x00000004 | 0x08000000,
                        IntPtr.Zero, directory, ref startup, out created))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    Process = System.Diagnostics.Process.GetProcessById(created.ProcessId);
                    if (Process.Handle == IntPtr.Zero) throw new InvalidDataException("The candidate handle is invalid.");
                    var image = new StringBuilder(512);
                    var imageLength = image.Capacity;
                    bool enrolled;
                    if (!QueryFullProcessImageName(created.Process, 0, image, ref imageLength) ||
                        !IsProcessInJob(created.Process, job, out enrolled))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    using (var parent = System.Diagnostics.Process.GetCurrentProcess())
                    {
                        if (!enrolled || !SamePath(image.ToString(), executable) || IsElevated(Process) ||
                            !HasUserToken(Process, WindowsIdentity.GetCurrent().User) ||
                            !IsChildOf(Process, parent.Id, parent.StartTime.ToUniversalTime().Ticks))
                            throw new InvalidDataException("The suspended update candidate identity is invalid.");
                    }
                    if (ResumeThread(created.Thread) == uint.MaxValue)
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                catch { Dispose(); throw; }
                finally
                {
                    if (created.Thread != IntPtr.Zero) CloseHandle(created.Thread);
                    if (created.Process != IntPtr.Zero) CloseHandle(created.Process);
                    if (initialized) DeleteProcThreadAttributeList(attributes);
                    if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
                    if (jobs != IntPtr.Zero) Marshal.FreeHGlobal(jobs);
                }
            }

            /// <summary>Disarms candidate cleanup only after the parent authenticates the completed healthy transaction.</summary>
            internal void Commit()
            {
                if (job == IntPtr.Zero) throw new InvalidOperationException("The update candidate job is no longer active.");
                var limits = new JobExtendedLimitInformation();
                if (!SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf(typeof(JobExtendedLimitInformation))))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                CloseHandle(job);
                job = IntPtr.Zero;
            }

            /// <summary>Closes this parent's sole job handle so failure terminates only the owned candidate tree.</summary>
            internal void Stop()
            {
                if (job == IntPtr.Zero) return;
                CloseHandle(job);
                job = IntPtr.Zero;
                Process?.WaitForExit(10000);
            }

            /// <summary>Releases candidate process handles after either cleanup or authenticated commit.</summary>
            public void Dispose()
            {
                try { Stop(); }
                finally { Process?.Dispose(); Process = null; }
            }
        }

        /// <summary>Handles the fixed updater commands without constructing installer UI.</summary>
        internal static int? Run(string[] args)
        {
            if (args == null || args.Length == 0 || !new[] { "--update-check", "--update-package", "--update-apply",
                "--update-parent", StartElevatedWorker, StartUserWorker, "--update-worker" }.Contains(args[0])) return null;
            var workerStartupPhase = WorkerStartupPhase.Validate;
            var diagnostic = new UpdateDiagnostic(args[0] == "--update-check" || args[0] == "--update-apply");
            try
            {
                if (args.Length == 2 && args[0] == "--update-package")
                {
                    var root = InstalledRoot();
                    var package = LocalRelease.Open(args[1], Program.PublicKey());
                    CheckAsync(root, StateRoot(root), null, Program.PublicKey(), CancellationToken.None,
                        true, package, Program.CaptureEffectiveLocale(), diagnostic)
                        .GetAwaiter().GetResult();
                    var ready = ReadReady(StateRoot(root), root, Program.PublicKey(), false);
                    return ready != null && ready.Version == package.Release.Manifest.Version &&
                        ready.ManifestSha256 == Hash(package.Release.Bytes) ? 0 : 1;
                }
                if (args[0] == "--update-check" && TryParseUpdateCheck(args, out var now, out var locale))
                {
                    var root = InstalledRoot();
                    diagnostic.Locate("read-installed-release", root);
                    var sourcePath = Path.Combine(root, "FastGoToSetup.sources.json");
                    EnsurePlain(sourcePath, true);
                    CheckAsync(root, StateRoot(root), SourceConfiguration.Load(sourcePath),
                        Program.PublicKey(), CancellationToken.None, now, null, locale, diagnostic).GetAwaiter().GetResult();
                    return 0;
                }
                if (args.Length == 3 && args[0] == "--update-apply")
                    return PrepareParent(ParseInt(args[1]), ParseTicks(args[2]), diagnostic);
                if (args.Length == 5 && args[0] == "--update-parent")
                    return RunParent(Canonical(args[1]), args[2], ParseInt(args[3]), ParseTicks(args[4]), diagnostic);
                if (args.Length == 5 && IsWorkerStartupCommand(args[0]))
                    return PrepareWorker(Canonical(args[1]), Canonical(args[2]), ParseInt(args[3]), ParseTicks(args[4]),
                        args[0] == StartUserWorker, ref workerStartupPhase, diagnostic);
                if (args.Length == 7 && args[0] == "--update-worker")
                    return RunWorker(Canonical(args[1]), Canonical(args[2]), ParseInt(args[3]), ParseTicks(args[4]),
                        ParseInt(args[5]), ParseTicks(args[6]), diagnostic);
                return 2;
            }
            catch (Exception error)
            {
                if (IsWorkerStartupCommand(args[0]))
                    ReportWorkerStartupFailure(workerStartupPhase, error.GetType().Name,
                        error is Win32Exception win32 ? win32.NativeErrorCode : 0);
                diagnostic.Report(error);
                return 1; // Best-effort update checks must never create a modal error dialog.
            }
        }

        /// <summary>Parses the schedule override and normalizes the optional initiating-user locale.</summary>
        private static bool TryParseUpdateCheck(string[] args, out bool now, out string locale)
        {
            now = false;
            locale = Program.CaptureEffectiveLocale();
            var sawLocale = false;
            for (var index = 1; index < args.Length; index++)
            {
                if (args[index] == "--now" && !now) { now = true; continue; }
                if (args[index] == "--search-locale" && !sawLocale && index + 1 < args.Length &&
                    InstallerText.TryNormalizeLocaleArgument(args[index + 1], out var requestedLocale))
                {
                    locale = requestedLocale;
                    index++;
                    sawLocale = true;
                    continue;
                }
                return false;
            }
            return true;
        }

        /// <summary>Checks daily or on explicit request and caches only missing content-addressed product files.</summary>
        private static async Task CheckAsync(string root, string stateRoot, SourceConfiguration configuration,
            string publicKey, CancellationToken cancellation, bool now = false, LocalRelease package = null,
            string effectiveLocale = null, UpdateDiagnostic diagnostic = null)
        {
            diagnostic = diagnostic ?? new UpdateDiagnostic(false);
            diagnostic.Locate("prepare-update-storage", null);
            using var profile = RetainProfile(root);
            diagnostic.Locate("read-installed-release", root);
            var installed = ReadRelease(root, Marker, Signature, publicKey);
            RequireUpdater(root, installed.Manifest);
            diagnostic.Locate("prepare-update-storage", stateRoot);
            EnsureStateRoot(stateRoot, WindowsIdentity.GetCurrent().User, true);
            using (var lease = TryLease(Path.Combine(stateRoot, "update.lock"), diagnostic))
            {
                if (lease == null) return;
                diagnostic.Locate("read-update-state", stateRoot);
                var previous = ReadReady(stateRoot, root, publicKey, false);
                if (previous != null && (WorkerIsActive(TransactionPath(stateRoot, previous.Nonce)) ||
                    HasRetainedBackup(root, previous, publicKey))) return;
                var state = ReadState(stateRoot);
                if (state.AutomaticUpdatesDisabled) return;
                var nowTicks = DateTime.UtcNow.Ticks;
                if (!now && !CheckDue(state, nowTicks)) return;
                state.LastCheckUtcTicks = nowTicks;
                state.LastError = null;
                diagnostic.Locate("write-update-transaction", stateRoot);
                WriteState(stateRoot, state);
                try
                {
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    using (var source = package == null ? new SourceClient(configuration, publicKey, null) : null)
                    {
                        deadline.CancelAfter(TimeSpan.FromMinutes(30));
                        var release = package == null ? await source.LoadReleaseAsync(deadline.Token).ConfigureAwait(false) : package.Release;
                        Program.DemandTargetManifestScope(release.Manifest, InstallationScope.FromRoot(root));
                        if (!IsNewerVersion(release.Manifest.Version, installed.Manifest.Version) || Failed(state, release.Manifest.Version))
                        {
                            if (previous != null) ClearReady(stateRoot, previous);
                            return;
                        }
                        if (!release.Manifest.Files.Any(file => file.Path.Equals(Updater, StringComparison.OrdinalIgnoreCase)))
                            throw new InvalidDataException("The signed release does not contain the updater.");
                        var objects = Path.Combine(stateRoot, "objects");
                        diagnostic.Locate("prepare-update-objects", objects);
                        EnsurePlain(objects);
                        if (IsProfileStateRoot(stateRoot))
                            PrepareProfileUpdateObjects(objects, stateRoot, InstallerEngine.LegacyJournalPath(root));
                        else
                            Directory.CreateDirectory(objects);
                        var prepareJapanese = release.Manifest.JapaneseSearch != null &&
                            (InstallerText.NormalizeLocale(effectiveLocale) == "ja" || HasJapaneseSeed(root, installed.Manifest));
                        var required = RequiredObjects(root, release.Manifest).ToList();
                        if (prepareJapanese) required.Add(release.Manifest.JapaneseSearch.Archive);
                        if (IsProfileStateRoot(stateRoot))
                            foreach (var file in required)
                                PrepareProfileUpdateObject(objects, file.Asset, stateRoot, InstallerEngine.LegacyJournalPath(root));
                        var remaining = required.Where(file => !MatchesObject(objects, file)).ToList();
                        foreach (var archive in (release.Manifest.Archives ?? new InstallFile[0]).Where(file => remaining.Contains(file)).ToArray())
                            if (TryCopyArchiveCache(root, objects, archive, deadline.Token)) remaining.Remove(archive);
                        if (prepareJapanese && remaining.Contains(release.Manifest.JapaneseSearch.Archive) &&
                            TryCopyJapaneseSeed(root, objects, installed.Manifest, release.Manifest.JapaneseSearch.Archive, deadline.Token))
                            remaining.Remove(release.Manifest.JapaneseSearch.Archive);
                        if (previous != null && previous.ManifestSha256 == Hash(release.Bytes) &&
                            remaining.Count == 0 && (!prepareJapanese || previous.JapaneseSearchPrepared)) return;
                        var sources = remaining.Count == 0 || package != null ? new DownloadSource[0] :
                            await source.SelectSourcesAsync(release.Manifest, deadline.Token).ConfigureAwait(false);
                        foreach (var file in remaining)
                        {
                            var target = Path.Combine(objects, file.Asset);
                            EnsurePlain(target, true);
                            EnsurePlain(target + ".part", true);
                            if (package == null)
                            {
                                await source.DownloadAsync(release.Manifest, file, sources, target, null, deadline.Token).ConfigureAwait(false);
                                if (!MatchesObject(objects, file)) throw new InvalidDataException("Cached update file failed verification.");
                            }
                            else
                            {
                                using (var input = ZipPayload.OpenVerified(Path.Combine(package.Root, file.Asset), file, deadline.Token))
                                {
                                    if (input == null) throw new InvalidDataException("Cached update file failed verification.");
                                    ZipPayload.CopyVerified(input, target, file, deadline.Token);
                                }
                            }
                        }
                        try
                        {
                            using (var fontDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
                            {
                                fontDeadline.CancelAfter(TimeSpan.FromMinutes(2));
                                await PrepareFontObjects(root, release, source, package?.Root, objects,
                                    fontDeadline.Token).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
                        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                            error is CryptographicException) { /* Optional fonts retain the Windows fallback. */ }
                        // Every archive is staged; only signed raw files can be reused from the installed tree.
                        var nonce = Guid.NewGuid().ToString("N");
                        diagnostic.Locate("write-update-transaction", Path.Combine(stateRoot, nonce));
                        var transaction = TransactionPath(stateRoot, nonce);
                        if (IsProfileStateRoot(stateRoot)) InstallationScope.CurrentUser.CreateDirectory(transaction, false);
                        else Directory.CreateDirectory(transaction);
                        var ready = new ReadyUpdate { SchemaVersion = 1, Nonce = nonce, Root = root,
                            Version = release.Manifest.Version, ManifestSha256 = Hash(release.Bytes),
                            OriginalManifestSha256 = Hash(installed.Bytes), JapaneseSearchPrepared = prepareJapanese };
                        AtomicWrite(Path.Combine(transaction, "manifest.json"), release.Bytes);
                        AtomicWrite(Path.Combine(transaction, "manifest.sig"), Encoding.ASCII.GetBytes(release.Signature));
                        AtomicWrite(Path.Combine(transaction, "ready.json"), Json.Write(ready));
                        diagnostic.Locate("write-update-transaction", stateRoot);
                        AtomicWrite(Path.Combine(stateRoot, "ready.json"), Json.Write(ready));
                        diagnostic.Locate("prepare-update-objects", objects);
                        PruneObjects(objects, release.Manifest, prepareJapanese);
                    }
                }
                catch (Exception error)
                {
                    diagnostic.Report(error);
                    state.LastError = diagnostic.Describe(error);
                    diagnostic.Locate("write-update-transaction", stateRoot);
                    WriteState(stateRoot, state);
                    throw;
                }
            }
        }

        /// <summary>Copies the signed updater outside the install before the startup host is allowed to exit.</summary>
        private static int PrepareParent(int hostId, long hostTicks, UpdateDiagnostic diagnostic)
        {
            RequireNormalUser();
            var root = InstalledRoot();
            diagnostic.Locate("prepare-update-storage", null);
            using var profile = RetainProfile(root);
            diagnostic.Locate("read-installed-release", root);
            var key = Program.PublicKey();
            var installed = ReadRelease(root, Marker, Signature, key);
            var updater = RequireUpdater(root, installed.Manifest);
            var stateRoot = StateRoot(root);
            diagnostic.Locate("prepare-update-storage", stateRoot);
            EnsureStateRoot(stateRoot, WindowsIdentity.GetCurrent().User, false);
            diagnostic.Locate("read-update-state", stateRoot);
            var ready = ReadReady(stateRoot, root, key, true);
            if (ready == null || !HasRetainedBackup(root, ready, key) &&
                (Failed(ReadState(stateRoot), ready.Version) || !IsNewerVersion(ready.Version, installed.Manifest.Version))) return 0;
            using (var host = ExactProcess(hostId, hostTicks, Path.Combine(root, "FastGoTo.exe"), true,
                InstallationScope.FromRoot(root).OwnerSid))
            {
                if (host == null) return 1;
                diagnostic.Locate("prepare-update-handoff", Path.Combine(stateRoot, ready.Nonce));
                var transaction = TransactionPath(stateRoot, ready.Nonce);
                var copy = Path.Combine(transaction, Updater);
                EnsurePlain(copy, true);
                if (!InstallManifest.Matches(copy, updater))
                {
                    var temporary = copy + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    File.Copy(Path.Combine(root, Updater), temporary, false);
                    if (!InstallManifest.Matches(temporary, updater)) throw new InvalidDataException("Updater copy failed verification.");
                    PromoteFile(temporary, copy);
                }
                if (IsProfileStateRoot(stateRoot)) InstallationScope.CurrentUser.ValidateFile(copy);
                using (var verified = ZipPayload.OpenVerified(copy, updater, CancellationToken.None))
                {
                    if (verified == null) throw new InvalidDataException("Updater copy failed verification.");
                    PhysicalAssetHandles.ValidateHandle(verified.SafeFileHandle, copy, false);
                    diagnostic.Locate("start-update-worker", transaction);
                    using (Process.Start(new ProcessStartInfo(copy, Arguments("--update-parent", root, ready.Nonce,
                        hostId.ToString(CultureInfo.InvariantCulture), hostTicks.ToString(CultureInfo.InvariantCulture)))
                        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                            WorkingDirectory = transaction })) { }
                }
            }
            return 0;
        }

        /// <summary>Owns normal-user host launch while the scope-authorized worker owns filesystem changes.</summary>
        private static int RunParent(string root, string nonce, int hostId, long hostTicks, UpdateDiagnostic diagnostic)
        {
            RequireNormalUser();
            diagnostic.Locate("prepare-update-storage", null);
            using var profile = RetainProfile(root);
            var scope = InstallationScope.FromRoot(root);
            Program.DemandConfiguredScope(scope, root);
            var stateRoot = StateRoot(root);
            diagnostic.Locate("prepare-update-storage", stateRoot);
            EnsureStateRoot(stateRoot, WindowsIdentity.GetCurrent().User, false);
            var transaction = TransactionPath(stateRoot, nonce);
            if (!SamePath(typeof(UpdateManager).Assembly.Location, Path.Combine(transaction, Updater)))
                throw new InvalidDataException("Update parent is outside its transaction.");
            using (var lease = TryLease(Path.Combine(stateRoot, "update.lock"), diagnostic))
            {
                if (lease == null) return 0;
                diagnostic.Locate("read-update-state", stateRoot);
                var key = Program.PublicKey();
                var ready = ReadReady(stateRoot, root, key, true);
                if (ready == null || ready.Nonce != nonce || WorkerIsActive(transaction)) return 0;
                diagnostic.Locate("read-installed-release", root);
                var installed = ReadRelease(root, Marker, Signature, key);
                var recovery = HasRetainedBackup(root, ready, key);
                if (!recovery && (Failed(ReadState(stateRoot), ready.Version) ||
                    !IsNewerVersion(ready.Version, installed.Manifest.Version))) return 0;
                var updater = RequireUpdater(root, installed.Manifest);
                if (!InstallManifest.Matches(typeof(UpdateManager).Assembly.Location, updater))
                    throw new InvalidDataException("Update parent does not match the signed updater.");
                using (var self = Process.GetCurrentProcess())
                {
                    diagnostic.Locate("prepare-update-handoff", transaction);
                    var handoff = Record(ready, self);
                    handoff.HostProcessId = hostId;
                    handoff.HostStartUtcTicks = hostTicks;
                    AtomicWrite(Path.Combine(transaction, "handoff.json"), Json.Write(handoff));
                    if (!WaitForExit(hostId, hostTicks, Path.Combine(root, "FastGoTo.exe"), TimeSpan.FromSeconds(60))) return 0;
                    CandidateJob candidate = null;
                    bool workerStarted = false;
                    try
                    {
                        diagnostic.Locate("start-update-worker", root);
                        RequireProtectedInstallation(root);
                        diagnostic.Locate("prepare-update-handoff", transaction);
                        ResetAttempt(transaction, ready);
                        diagnostic.Locate("start-update-worker", root);
                        using (var stub = Process.Start(new ProcessStartInfo(Path.Combine(root, Updater),
                            Arguments(scope.IsCurrentUser ? StartUserWorker : StartElevatedWorker, root, transaction, self.Id.ToString(CultureInfo.InvariantCulture),
                                self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)))
                            { UseShellExecute = !scope.IsCurrentUser, Verb = scope.IsCurrentUser ? string.Empty : "runas",
                                CreateNoWindow = scope.IsCurrentUser, WindowStyle = ProcessWindowStyle.Hidden,
                                WorkingDirectory = Path.GetDirectoryName(root) }))
                        {
                            workerStarted = true;
                            diagnostic.Locate("apply-update", root);
                            var watch = Stopwatch.StartNew();
                            while (watch.Elapsed < TimeSpan.FromMinutes(18))
                            {
                                var status = ReadRecord(transaction, "status.json", ready);
                                if (status != null && IsFinal(status.Stage))
                                {
                                    if (status.Stage == "healthy")
                                    {
                                        var promoted = ReadRelease(root, Marker, Signature, key);
                                        var record = ReadRecord(transaction, "candidate.json", ready);
                                        if (candidate == null || record == null || record.ProcessId != candidate.Process.Id ||
                                            record.StartUtcTicks != candidate.Process.StartTime.ToUniversalTime().Ticks ||
                                            Hash(promoted.Bytes) != ready.ManifestSha256 || InstallerEngine.HasJournalEntry(root) ||
                                            !HealthyCandidate(transaction, ready, self.Id, handoff.StartUtcTicks))
                                            throw new InvalidDataException("The candidate's healthy commit could not be authenticated.");
                                        candidate.Commit();
                                        ClearReady(stateRoot, ready);
                                        return 0;
                                    }
                                    candidate?.Stop();
                                    if (status.Stage != "rollback-failed" && status.Stage != "consent-declined" && status.Stage != "consent-timeout") LaunchHost(root, "--update-skip-once");
                                    return 1;
                                }
                                var applied = ReadRecord(transaction, "applied.json", ready);
                                if (candidate == null && !recovery && applied != null)
                                {
                                    var release = ReadRelease(root, Marker, Signature, key);
                                    if (Hash(release.Bytes) != ready.ManifestSha256)
                                        throw new InvalidDataException("Promoted inventory does not match the pending release.");
                                    if (!MatchesInstalled(root, release.Manifest.Files.Single(file =>
                                        file.Path.Equals("FastGoTo.exe", StringComparison.OrdinalIgnoreCase))))
                                        throw new InvalidDataException("The promoted host failed verification.");
                                    RequireProtectedPath(root, Path.Combine(root, "FastGoTo.exe"));
                                    candidate = new CandidateJob(Path.Combine(root, "FastGoTo.exe"), "--update-health-check=" + nonce, root);
                                    AtomicWrite(Path.Combine(transaction, "candidate.json"), Json.Write(Record(ready, candidate.Process)));
                                }
                                if (candidate != null && candidate.Process.HasExited)
                                    throw new IOException("The update candidate exited before confirming startup.");
                                if (stub != null && stub.HasExited && stub.ExitCode != 0 &&
                                    !File.Exists(Path.Combine(transaction, "worker.json")))
                                    throw new IOException(string.Format(CultureInfo.InvariantCulture,
                                        "The update worker could not start. Stub PID={0}; exit={1}.", stub.Id, stub.ExitCode));
                                Thread.Sleep(150);
                            }
                            throw new TimeoutException("The bounded update transaction did not finish.");
                        }
                    }
                    catch (Win32Exception error) when (!scope.IsCurrentUser && error.NativeErrorCode == 1223)
                    {
                        LaunchHost(root, "--update-skip-once");
                        return 0;
                    }
                    catch (Exception error)
                    {
                        diagnostic.Report(error);
                        var detail = diagnostic.Describe(error);
                        candidate?.Stop();
                        if (!workerStarted || !WorkerIsActive(transaction))
                        {
                            var status = ReadRecord(transaction, "status.json", ready);
                            if (workerStarted && !File.Exists(Path.Combine(transaction, "applied.json")) && status == null)
                            {
                                FailVersion(stateRoot, ready.Version, detail);
                                WriteStatus(transaction, ready, "failed", detail);
                                ClearReady(stateRoot, ready);
                            }
                            if (!File.Exists(Path.Combine(transaction, "applied.json")) ||
                                (status != null && status.Stage == "rolled-back")) LaunchHost(root, "--update-skip-once");
                        }
                        else
                        {
                            // A concrete cancellation asks the worker to stop this candidate and restore its retained backup.
                            var cancel = Record(ready, self);
                            cancel.Stage = "cancel";
                            cancel.Error = detail;
                            AtomicWrite(Path.Combine(transaction, "cancel.json"), Json.Write(cancel));
                            var rollback = Stopwatch.StartNew();
                            while (rollback.Elapsed < TimeSpan.FromSeconds(110))
                            {
                                var status = ReadRecord(transaction, "status.json", ready);
                                if (status != null && IsFinal(status.Stage))
                                {
                                    if (status.Stage != "rollback-failed" && status.Stage != "consent-declined" && status.Stage != "consent-timeout") LaunchHost(root, "--update-skip-once");
                                    break;
                                }
                                if (candidate != null && candidate.Process.HasExited) candidate.Stop();
                                Thread.Sleep(150);
                            }
                        }
                        return 1;
                    }
                    finally
                    {
                        candidate?.Dispose();
                        if (scope.IsCurrentUser) CleanupWorker(root, transaction, ready, updater);
                    }
                }
            }
        }

        /// <summary>Starts an exact verified worker copy in the protected parent, then leaves the app directory unlocked.</summary>
        private static int PrepareWorker(string root, string transaction, int parentId, long parentTicks, bool currentUserCommand,
            ref WorkerStartupPhase phase, UpdateDiagnostic diagnostic)
        {
            diagnostic.Locate("start-update-worker", null);
            using var profile = RetainProfile(root);
            var scope = InstallationScope.FromRoot(root);
            if (currentUserCommand && !scope.IsCurrentUser)
                throw new UnauthorizedAccessException("The current-user update command requires a current-user installation.");
            Program.DemandConfiguredScope(scope, root);
            scope.DemandToken();
            diagnostic.Locate("start-update-worker", root);
            RequireProtectedInstallation(root);
            if (!SamePath(typeof(UpdateManager).Assembly.Location, Path.Combine(root, Updater)))
                throw new InvalidDataException("The update stub must be the installed signed executable.");
            using (var parent = ExactProcess(parentId, parentTicks, Path.Combine(transaction, Updater), true, scope.OwnerSid))
            {
                if (parent == null) throw new InvalidDataException("The initiating update parent is no longer running.");
                diagnostic.Locate("prepare-update-storage", null);
                var stateRoot = ParentStateRoot(parent, root);
                diagnostic.Locate("read-update-state", transaction);
                var ready = ValidateTransaction(stateRoot, root, transaction, Program.PublicKey());
                diagnostic.Locate("read-installed-release", root);
                var installed = ReadRelease(root, Marker, Signature, Program.PublicKey());
                var updater = RequireUpdater(root, installed.Manifest);
                if (!InstallManifest.Matches(parent.MainModule.FileName, updater))
                    throw new InvalidDataException("The initiating update parent is not the signed updater.");
                phase = WorkerStartupPhase.PrepareFiles;
                var copy = Path.Combine(WorkerDirectory(root), "." + Path.GetFileName(root) + ".updater-" +
                    ready.Nonce + "-" + Guid.NewGuid().ToString("N") + ".exe");
                diagnostic.Locate("start-update-worker", Path.GetDirectoryName(copy));
                EnsurePlain(copy, true);
                var started = false;
                try
                {
                    using (var output = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    using (var input = File.OpenRead(Path.Combine(root, Updater))) input.CopyTo(output);
                    var security = new FileSecurity();
                    security.SetAccessRuleProtection(true, false);
                    security.SetOwner(scope.OwnerSid ?? new SecurityIdentifier("S-1-5-32-544"));
                    var writers = scope.IsCurrentUser ? new[] { scope.OwnerSid } :
                        new[] { new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") };
                    foreach (var sid in writers)
                        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
                    File.SetAccessControl(copy, security);
                    RequireProtectedPath(root, copy);
                    if (!InstallManifest.Matches(copy, updater)) throw new InvalidDataException("Protected worker copy failed verification.");
                    if (!scope.IsCurrentUser && !MoveFileEx(copy, null, 4)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    phase = WorkerStartupPhase.StartProcess;
                    using (var self = Process.GetCurrentProcess())
                    using (var worker = Process.Start(new ProcessStartInfo(copy, Arguments("--update-worker", root, transaction,
                        parentId.ToString(CultureInfo.InvariantCulture), parentTicks.ToString(CultureInfo.InvariantCulture),
                        self.Id.ToString(CultureInfo.InvariantCulture), self.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture)))
                        { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                            WorkingDirectory = Path.GetDirectoryName(root) }))
                    {
                        started = true;
                        if (scope.IsCurrentUser)
                        {
                            phase = WorkerStartupPhase.RecordResult;
                            diagnostic.Locate("write-update-transaction", transaction);
                            var record = Record(ready, worker);
                            record.Image = copy;
                            AtomicWrite(Path.Combine(transaction, "worker.json"), Json.Write(record));
                        }
                    }
                }
                finally
                {
                    if (scope.IsCurrentUser && !started && File.Exists(copy))
                    {
                        RequireProtectedPath(root, copy);
                        if (InstallManifest.Matches(copy, updater)) File.Delete(copy);
                    }
                }
            }
            return 0;
        }

        /// <summary>Promotes a prepared signed release, waits at most five minutes for startup health, and otherwise rolls back.</summary>
        private static int RunWorker(string root, string transaction, int parentId, long parentTicks, int stubId, long stubTicks,
            UpdateDiagnostic diagnostic)
        {
            diagnostic.Locate("apply-update", null);
            using var profile = RetainProfile(root);
            var scope = InstallationScope.FromRoot(root);
            Program.DemandConfiguredScope(scope, root);
            scope.DemandToken();
            diagnostic.Locate("apply-update", root);
            RequireProtectedInstallation(root);
            using (var parent = ExactProcess(parentId, parentTicks, Path.Combine(transaction, Updater), true, scope.OwnerSid))
            {
                if (parent == null) throw new InvalidDataException("The initiating update parent is no longer running.");
                diagnostic.Locate("prepare-update-storage", null);
                var stateRoot = ParentStateRoot(parent, root);
                diagnostic.Locate("read-update-state", transaction);
                var key = Program.PublicKey();
                var ready = ValidateTransaction(stateRoot, root, transaction, key);
                if (!IsWorkerImage(typeof(UpdateManager).Assembly.Location, root, ready.Nonce))
                    throw new InvalidDataException("The update worker is outside its protected path.");
                diagnostic.Locate("read-installed-release", root);
                var installed = ReadRelease(root, Marker, Signature, key);
                var updater = RequireUpdater(root, installed.Manifest);
                RequireProtectedPath(root, typeof(UpdateManager).Assembly.Location);
                if (!InstallManifest.Matches(typeof(UpdateManager).Assembly.Location, updater) ||
                    !InstallManifest.Matches(parent.MainModule.FileName, updater))
                    throw new InvalidDataException("Update executables do not match the signed installed updater.");
                diagnostic.Locate("write-update-transaction", transaction);
                using (var lease = TryLease(Path.Combine(transaction, "worker.lock"), diagnostic))
                {
                    if (lease == null) return 1;
                    using (var self = Process.GetCurrentProcess())
                    {
                        var record = Record(ready, self);
                        record.Image = typeof(UpdateManager).Assembly.Location;
                        AtomicWrite(Path.Combine(transaction, "worker.json"), Json.Write(record));
                    }
                    var engine = new InstallerEngine(null, key, null, null, scope.IsCurrentUser);
                    string backup = null;
                    diagnostic.Locate("apply-update", root);
                    try
                    {
                        if (!WaitForExit(stubId, stubTicks, Path.Combine(root, Updater), TimeSpan.FromSeconds(20)))
                            throw new IOException("The original updater did not release its executable.");
                        if (parent.HasExited) throw new IOException("The update parent exited before promotion could begin.");
                        var prior = ReadRecord(transaction, "applied.json", ready);
                        var retained = engine.FindRetainedBackup(root, ready.OriginalManifestSha256, ready.ManifestSha256);
                        if (prior != null || retained != null)
                        {
                            // Recovery does not load sources or make a network request.
                            if (retained == null || prior != null && !SamePath(prior.Backup, retained))
                                throw new InvalidDataException("The user handoff does not match the protected retained-backup journal.");
                            backup = retained;
                            FailVersion(stateRoot, ready.Version, "The previous update did not confirm startup.");
                            if (prior != null) StopRecordedCandidate(transaction, ready, prior.ProcessId, prior.StartUtcTicks);
                            RollbackWithExitWait(engine, root, backup);
                            backup = null;
                            WriteStatus(transaction, ready, "rolled-back", null);
                            ClearReady(stateRoot, ready);
                            return 1;
                        }
                        if (Hash(installed.Bytes) != ready.OriginalManifestSha256)
                            throw new InvalidDataException("The installation changed after the update was prepared.");
                        var release = ReadRelease(transaction, "manifest.json", "manifest.sig", key);
                        if (Hash(release.Bytes) != ready.ManifestSha256) throw new InvalidDataException("Pending release changed.");
                        if (Failed(ReadState(stateRoot), ready.Version) || !IsNewerVersion(release.Manifest.Version, installed.Manifest.Version))
                            throw new InvalidDataException("The pending release is failed or does not advance the installed version.");
                        using (var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(15)))
                            backup = engine.InstallAsync(root, deadline.Token, release, Path.Combine(stateRoot, "objects"), true)
                                .GetAwaiter().GetResult();
                        if (string.IsNullOrEmpty(backup)) throw new InvalidDataException("An update must retain its previous installation.");
                        var applied = Record(ready, parent);
                        applied.Backup = backup;
                        AtomicWrite(Path.Combine(transaction, "applied.json"), Json.Write(applied));
                        var watch = Stopwatch.StartNew();
                        string consentOutcome = null;
                        // Cold language indexes and authenticated service readiness must finish before health can commit.
                        while (watch.Elapsed < TimeSpan.FromSeconds(CandidateHealthTimeoutSeconds))
                        {
                            if (parent.HasExited) throw new IOException("The update parent exited before startup committed.");
                            if (ReadRecord(transaction, "cancel.json", ready) != null) break;
                            var consentStage = ReadCandidateConsent(transaction, ready, parentId, parentTicks);
                            consentOutcome = ClassifyConsentOutcome(consentStage, false);
                            if (consentOutcome != null) break;
                            if (consentStage != "waiting" && HealthyCandidate(transaction, ready, parentId, parentTicks))
                            {
                                engine.CompleteUpdate(root, backup);
                                backup = null;
                                WriteStatus(transaction, ready, "healthy", null);
                                ClearReady(stateRoot, ready);
                                return 0;
                            }
                            Thread.Sleep(150);
                        }
                        if (consentOutcome == null && watch.Elapsed >= TimeSpan.FromSeconds(CandidateHealthTimeoutSeconds))
                            consentOutcome = ClassifyConsentOutcome(ReadCandidateConsent(transaction, ready, parentId, parentTicks), true);
                        if (consentOutcome != null)
                        {
                            StopRecordedCandidate(transaction, ready, parentId, parentTicks);
                            RollbackWithExitWait(engine, root, backup);
                            backup = null;
                            WriteStatus(transaction, ready, consentOutcome, null);
                            ClearReady(stateRoot, ready);
                            return 0;
                        }
                        throw new IOException("The candidate did not confirm successful startup within " + CandidateHealthTimeoutSeconds + " seconds.");
                    }
                    catch (Exception error)
                    {
                        diagnostic.Report(error);
                        var detail = diagnostic.Describe(error);
                        try
                        {
                            FailVersion(stateRoot, ready.Version, detail);
                            StopRecordedCandidate(transaction, ready, parentId, parentTicks);
                            diagnostic.Locate("apply-update", root);
                            if (backup != null) RollbackWithExitWait(engine, root, backup);
                            diagnostic.Locate("write-update-transaction", transaction);
                            WriteStatus(transaction, ready, backup == null ? "failed" : "rolled-back", detail);
                            ClearReady(stateRoot, ready);
                        }
                        catch (Exception rollbackError)
                        {
                            diagnostic.Report(rollbackError);
                            var rollbackDetail = diagnostic.Describe(rollbackError);
                            FailVersion(stateRoot, ready.Version, rollbackDetail);
                            WriteStatus(transaction, ready, "rollback-failed", rollbackDetail);
                        }
                        return 1;
                    }
                }
            }
        }

        /// <summary>Removes only this user's exact signed worker copy after its recorded process has exited.</summary>
        private static void CleanupWorker(string root, string transaction, ReadyUpdate ready, InstallFile updater)
        {
            try
            {
                var worker = ReadRecord(transaction, "worker.json", ready);
                if (worker == null) return;
                var scope = InstallationScope.FromRoot(root);
                if (!scope.IsCurrentUser || worker.ProcessId <= 0 || worker.StartUtcTicks <= 0 ||
                    string.IsNullOrEmpty(worker.Image) || !IsWorkerImage(worker.Image, root, ready.Nonce))
                    throw new InvalidDataException("The worker cleanup identity is invalid.");
                if (!File.Exists(worker.Image)) return;
                RequireProtectedPath(root, worker.Image);
                var owner = File.GetAccessControl(worker.Image, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                if (!scope.OwnerSid.Equals(owner) || !InstallManifest.Matches(worker.Image, updater))
                    throw new InvalidDataException("The retained worker copy could not be authenticated.");
                using (var process = ExactProcess(worker.ProcessId, worker.StartUtcTicks, worker.Image, true, scope.OwnerSid))
                    if (process != null && !process.WaitForExit(10000))
                        throw new IOException("The worker is still running; its verified copy was retained.");
                RequireProtectedPath(root, worker.Image);
                if (!InstallManifest.Matches(worker.Image, updater))
                    throw new InvalidDataException("The worker copy changed before cleanup.");
                File.Delete(worker.Image);
            }
            catch (Exception error)
            {
                try
                {
                    var diagnostic = new TransactionRecord { Nonce = ready.Nonce, Root = root, Version = ready.Version,
                        Error = ErrorText(error) };
                    AtomicWrite(Path.Combine(transaction, "worker-cleanup.json"), Json.Write(diagnostic));
                }
                catch (Exception) { } // Cleanup must preserve the transaction's promotion or rollback result.
            }
        }

        /// <summary>Retries only the exact retained-backup rollback while the candidate's owned children release file locks.</summary>
        private static void RollbackWithExitWait(InstallerEngine engine, string root, string backup)
        {
            var watch = Stopwatch.StartNew();
            while (true)
            {
                try { engine.Rollback(root, backup); return; }
                catch (IOException) when (watch.Elapsed < TimeSpan.FromSeconds(15)) { Thread.Sleep(200); }
            }
        }

        /// <summary>Returns a consent state only from the exact live candidate of this transaction.</summary>
        private static string ReadCandidateConsent(string transaction, ReadyUpdate ready, int parentId, long parentTicks)
        {
            var candidate = ReadRecord(transaction, "candidate.json", ready);
            var consent = ReadRecord(transaction, "consent.json", ready);
            if (candidate == null || consent == null || candidate.ProcessId != consent.ProcessId ||
                candidate.StartUtcTicks != consent.StartUtcTicks) return null;
            using (var process = ExactProcess(candidate.ProcessId, candidate.StartUtcTicks,
                Path.Combine(ready.Root, "FastGoTo.exe"), true, InstallationScope.FromRoot(ready.Root).OwnerSid))
                return process != null && IsChildOf(process, parentId, parentTicks) ? consent.Stage : null;
        }

        /// <summary>Classifies consent exits separately from ordinary startup timeout within the existing deadline.</summary>
        private static string ClassifyConsentOutcome(string stage, bool deadlineReached)
        {
            if (stage == "declined") return "consent-declined";
            if (stage == "waiting" && deadlineReached) return "consent-timeout";
            return null;
        }

        /// <summary>Accepts health only from the exact still-running normal-user candidate recorded by its parent.</summary>
        private static bool HealthyCandidate(string transaction, ReadyUpdate ready, int parentId, long parentTicks)
        {
            var candidate = ReadRecord(transaction, "candidate.json", ready);
            var health = ReadRecord(transaction, "health.json", ready);
            if (candidate == null || health == null || candidate.ProcessId != health.ProcessId ||
                candidate.StartUtcTicks != health.StartUtcTicks) return false;
            using (var process = ExactProcess(candidate.ProcessId, candidate.StartUtcTicks,
                Path.Combine(ready.Root, "FastGoTo.exe"), true, InstallationScope.FromRoot(ready.Root).OwnerSid))
                return process != null && IsChildOf(process, parentId, parentTicks);
        }

        /// <summary>Stops only the PID, creation time, and installed executable named by this concrete update transaction.</summary>
        private static void StopRecordedCandidate(string transaction, ReadyUpdate ready, int parentId, long parentTicks)
        {
            TransactionRecord candidate;
            try { candidate = ReadRecord(transaction, "candidate.json", ready); }
            catch (SerializationException) { return; }
            catch (InvalidDataException) { return; }
            if (candidate == null) return;
            using (var process = ExactProcess(candidate.ProcessId, candidate.StartUtcTicks,
                Path.Combine(ready.Root, "FastGoTo.exe"), true, InstallationScope.FromRoot(ready.Root).OwnerSid))
                if (process != null && IsChildOf(process, parentId, parentTicks)) StopCandidate(process, ready.Root);
        }

        /// <summary>Rechecks the candidate's process identity immediately before terminating only that process.</summary>
        private static void StopCandidate(Process candidate, string root)
        {
            if (candidate == null) return;
            try
            {
                if (candidate.HasExited) return;
                using (var exact = ExactProcess(candidate.Id, candidate.StartTime.ToUniversalTime().Ticks,
                    Path.Combine(root, "FastGoTo.exe"), true, InstallationScope.FromRoot(root).OwnerSid))
                {
                    if (exact == null) return;
                    exact.Kill();
                    exact.WaitForExit(10000);
                }
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { if (!candidate.HasExited) throw; }
        }

        /// <summary>Launches the installed host from the normal-user parent without shell elevation or inherited update commands.</summary>
        private static Process LaunchHost(string root, string argument)
        {
            RequireNormalUser();
            RequireProtectedPath(root, Path.Combine(root, "FastGoTo.exe"));
            return Process.Start(new ProcessStartInfo(Path.Combine(root, "FastGoTo.exe"), argument)
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = root });
        }

        /// <summary>Resolves the local application directory only from the installed updater image.</summary>
        private static string InstalledRoot()
        {
            var image = Canonical(typeof(UpdateManager).Assembly.Location);
            if (!Path.GetFileName(image).Equals(Updater, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Update commands require the installed updater.");
            var root = Canonical(Path.GetDirectoryName(image));
            Program.DemandConfiguredScope(InstallationScope.FromRoot(root), root);
            return root;
        }

        /// <summary>Keeps each installation scope in its own update store outside application files and user databases.</summary>
        private static string StateRoot(string root)
        {
            return Canonical(InstallationScope.UpdateStateRoot(root, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
        }

        /// <summary>Derives the initiating user's real LocalAppData from its process token, including credentialed UAC.</summary>
        private static string ParentStateRoot(Process parent, string root)
        {
            IntPtr token;
            if (!OpenProcessToken(parent.Handle, 8, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                using (var identity = new WindowsIdentity(token))
                {
                    var scope = InstallationScope.FromRoot(root);
                    if (scope.IsCurrentUser && !scope.OwnerSid.Equals(identity.User))
                        throw new UnauthorizedAccessException("The update parent belongs to another user.");
                    IntPtr pointer;
                    var folder = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
                    Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref folder, 0, token, out pointer));
                    try
                    {
                        var stateRoot = Canonical(InstallationScope.UpdateStateRoot(root, Marshal.PtrToStringUni(pointer)));
                        try { EnsureStateRoot(stateRoot, identity.User, false); }
                        catch (Exception error)
                        {
                            InstallationPathIssue.AtDirectory(error, stateRoot);
                            throw;
                        }
                        return stateRoot;
                    }
                    finally { Marshal.FreeCoTaskMem(pointer); }
                }
            }
            finally { CloseHandle(token); }
        }

        /// <summary>Creates private update storage and rejects redirected or broadly writable ancestors.</summary>
        private static void EnsureStateRoot(string stateRoot, SecurityIdentifier user, bool create)
        {
            EnsurePlain(stateRoot);
            if (create && !Directory.Exists(stateRoot))
            {
                var acl = new DirectorySecurity();
                acl.SetAccessRuleProtection(true, false);
                foreach (var sid in new[] { user, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
                    acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                        InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                Directory.CreateDirectory(stateRoot, acl);
            }
            if (!Directory.Exists(stateRoot))
            {
                // Directory.Exists hides attribute access failures. Preserve the missing-path result for absent storage.
                InstallationScope.PathExists(stateRoot);
                throw new DirectoryNotFoundException(stateRoot);
            }
            if (IsProfileStateRoot(stateRoot) &&
                !Directory.GetAccessControl(stateRoot, AccessControlSections.Access).AreAccessRulesProtected)
            {
                var error = new UnauthorizedAccessException("Profile update storage must have a protected DACL.");
                InstallationPathIssue.AtDirectory(error, stateRoot, "PATH_WORKSPACE_REJECTED");
                throw error;
            }
            var isAncestor = false;
            for (var directory = new DirectoryInfo(stateRoot); directory != null; directory = directory.Parent)
            {
                try
                {
                    if (IsProfileStateRoot(stateRoot) &&
                        SamePath(directory.FullName, Path.GetDirectoryName(InstallationScope.CurrentUserRoot)))
                        InstallationScope.CurrentUser.ValidateDirectory(directory.FullName);
                    else
                        CheckStateAccess(Directory.GetAccessControl(directory.FullName, AccessControlSections.Access | AccessControlSections.Owner),
                            user, directory.FullName, isAncestor);
                }
                catch (Exception error)
                {
                    InstallationPathIssue.AtDirectory(error, directory.FullName);
                    throw;
                }
                isAncestor = true;
            }
        }

        /// <summary>Repairs the current profile's disposable object store only while the caller holds the update lease.</summary>
        internal static void PrepareProfileUpdateObjects(string objects, string stateRoot, string legacyJournal)
        {
            CoreDeployment.RepairUnusedInstallationWorkspace(objects, null, () =>
                CoreDeployment.DemandNoPendingInstallationUpdate(legacyJournal,
                    Path.Combine(stateRoot, ".FastGoTo.update.json"), Path.Combine(stateRoot, "ready.json")),
                requireProtectedDacl: false);
            InstallationScope.CurrentUser.CreateDirectory(objects, false);
        }

        /// <summary>Discards only rejected, regenerable objects of a signed release under the active update lease.</summary>
        internal static void PrepareProfileUpdateObject(string objects, string asset, string stateRoot, string legacyJournal)
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(asset, @"\A[a-f0-9]{64}\.bin\z"))
                throw new InvalidDataException("Update cache object name is invalid.");
            var scope = InstallationScope.CurrentUser;
            foreach (var name in new[] { asset, asset + ".part" })
            {
                var path = Path.Combine(objects, name);
                if (!InstallationScope.PathExists(path)) continue;
                try { scope.ValidateFileEntry(path); }
                catch (InvalidDataException error) when (InstallationPathIssue.FromException(error)?.Code == "PATH_WRITERS_REJECTED")
                {
                    scope.ValidateDirectory(objects);
                    CoreDeployment.DemandNoPendingInstallationUpdate(legacyJournal,
                        Path.Combine(stateRoot, ".FastGoTo.update.json"), Path.Combine(stateRoot, "ready.json"));
                    using var handle = PhysicalAssetHandles.OpenDirectory(path, 0x10080, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
                    if (handle.IsInvalid) throw InstallationPathIssue.AtDirectory(new System.ComponentModel.Win32Exception(
                        System.Runtime.InteropServices.Marshal.GetLastWin32Error()), objects);
                    PhysicalAssetHandles.ValidateHandle(handle, path, false);
                    if (!scope.OwnerSid.Equals(File.GetAccessControl(path, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))))
                        throw;
                    PhysicalAssetHandles.DeleteRetainedFile(handle, path);
                }
            }
        }

        /// <summary>Requires the selected scope's ownership policy for the installation and its necessary parent.</summary>
        private static void RequireProtectedInstallation(string root)
        {
            var scope = InstallationScope.FromRoot(root);
            scope.ValidateDirectory(Path.GetDirectoryName(root));
            scope.ValidateDirectory(root);
            RequireProtectedPath(root, Path.Combine(root, Updater));
        }

        /// <summary>Validates a static executable against its explicit installation scope.</summary>
        private static void RequireProtectedPath(string root, string path)
        {
            InstallationScope.FromRoot(root).ValidateFile(path);
        }

        /// <summary>Allows only the initiating update user's trusted identities to own or write state directories.</summary>
        internal static void CheckStateAccess(DirectorySecurity security, SecurityIdentifier user, string path, bool isAncestor)
        {
            if (isAncestor && string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase) &&
                new DriveInfo(path).DriveType == DriveType.Fixed)
            {
                InstallationScope.ValidateAccess(security, path, true, user);
                return;
            }
            var owner = ((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier))).Value;
            if (owner != user?.Value && owner != "S-1-5-18" && owner != "S-1-5-32-544" &&
                owner != "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
            {
                var error = new UnauthorizedAccessException("Update path has an untrusted owner: " + path);
                InstallationPathIssue.AtDirectory(error, path, "PATH_OWNER_REJECTED");
                throw error;
            }
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var rights = rule.FileSystemRights & WriteRights;
                if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                    rights == 0 || (rights & ~FileSystemRights.CreateDirectories) == 0) continue;
                var sid = ((SecurityIdentifier)rule.IdentityReference).Value;
                if (sid != user?.Value && sid != "S-1-5-18" && sid != "S-1-5-32-544" &&
                    sid != "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
                {
                    var error = new UnauthorizedAccessException("Update path is writable by another identity: " + path);
                    InstallationPathIssue.AtDirectory(error, path, "PATH_WRITERS_REJECTED");
                    throw error;
                }
            }
        }

        /// <summary>Authenticates a bounded inventory before using any release paths or downloaded files.</summary>
        private static ReleaseDownload ReadRelease(string root, string marker, string signature, string publicKey)
        {
            EnsurePlain(root);
            var bytes = ReadBytes(Path.Combine(root, marker), InstallManifest.MaximumBytes);
            var signed = Encoding.ASCII.GetString(ReadBytes(Path.Combine(root, signature), 2048));
            return new ReleaseDownload { Bytes = bytes, Signature = signed, Manifest = marker == Marker ?
                InstallManifest.VerifyInstalled(bytes, signed, publicKey) : InstallManifest.Verify(bytes, signed, publicKey) };
        }

        /// <summary>Checks the signed updater entry before any copy, launch, or UAC request.</summary>
        private static InstallFile RequireUpdater(string root, InstallManifest manifest)
        {
            var updater = manifest.Files.SingleOrDefault(file => file.Path.Equals(Updater, StringComparison.OrdinalIgnoreCase));
            if (updater == null || !MatchesInstalled(root, updater)) throw new InvalidDataException("Installed updater is missing or changed.");
            return updater;
        }

        /// <summary>Checks a safe signed path without following an ancestor junction.</summary>
        private static bool MatchesInstalled(string root, InstallFile file)
        {
            var path = Path.Combine(root, file.Path.Replace('/', Path.DirectorySeparatorChar));
            EnsurePlain(path, true);
            return InstallManifest.Matches(path, file);
        }

        /// <summary>Checks only the flat signed content-addressed cache object.</summary>
        private static bool MatchesObject(string objects, InstallFile file)
        {
            var path = Path.Combine(objects, file.Asset);
            EnsurePlain(path, true);
            return InstallManifest.Matches(path, file);
        }

        /// <summary>Requires all archives without inspecting expanded installed members, retaining raw-file reuse.</summary>
        private static InstallFile[] RequiredObjects(string root, InstallManifest manifest)
        {
            return manifest.Files.Where(file => file.Archive == null && !MatchesInstalled(root, file))
                .Concat(manifest.Archives ?? new InstallFile[0]).ToArray();
        }

        /// <summary>Detects a previously selected Japanese component only from its signed exact seed object.</summary>
        private static bool HasJapaneseSeed(string root, InstallManifest manifest)
        {
            if (manifest.JapaneseSearch == null) return false;
            foreach (var relative in JapaneseSearchPackage.ManagedRelativeFiles(manifest))
            {
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                if (InstallManifest.Matches(path, manifest.JapaneseSearch.Archive)) return true;
            }
            return false;
        }

        /// <summary>Reuses an unchanged signed Japanese seed without copying the full Core tree into update storage.</summary>
        private static bool TryCopyJapaneseSeed(string root, string objects, InstallManifest installed,
            InstallFile target, CancellationToken cancellation)
        {
            if (installed.JapaneseSearch == null || installed.JapaneseSearch.Archive.Sha256 != target.Sha256) return false;
            foreach (var relative in JapaneseSearchPackage.ManagedRelativeFiles(installed))
            {
                var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!InstallManifest.Matches(path, installed.JapaneseSearch.Archive)) continue;
                using (var input = ZipPayload.OpenVerified(path, target, cancellation))
                {
                    if (input == null) return false;
                    ZipPayload.CopyVerified(input, Path.Combine(objects, target.Asset), target, cancellation);
                    return true;
                }
            }
            return false;
        }

        /// <summary>Stages optional font objects without making their availability a prerequisite for an update.</summary>
        private static async Task PrepareFontObjects(string root, ReleaseDownload release, SourceClient source, string packageRoot,
            string objects, CancellationToken cancellation)
        {
            var machine = !InstallationScope.FromRoot(root).IsCurrentUser;
            var variants = machine || packageRoot != null ? FontRelease.Variants : new[] { FontRelease.FromLocale(null) };
            var files = variants.Where(variant => !NotoFontPackage.SystemFontAvailable(machine, variant))
                .SelectMany(variant => release.Manifest.GetNotoFont(variant)?.Files ?? new InstallFile[0]).ToArray();
            if (files.Length == 0) return;
            var transport = new InstallManifest { Version = release.Manifest.Version, Files = files };
            DownloadSource[] sources = null;
            foreach (var file in transport.Files)
            {
                if (MatchesObject(objects, file)) continue;
                var target = Path.Combine(objects, file.Asset);
                EnsurePlain(target);
                EnsurePlain(target + ".part");
                if (packageRoot == null)
                {
                    if (sources == null) sources = await source.SelectSourcesAsync(transport, cancellation).ConfigureAwait(false);
                    await source.DownloadAsync(transport, file, sources, target, null, cancellation,
                        NotoFontPackage.OpenPartial).ConfigureAwait(false);
                }
                else
                {
                    using (var input = ZipPayload.OpenVerified(Path.Combine(packageRoot, file.Asset), file, cancellation))
                    {
                        if (input == null) throw new InvalidDataException("Optional font object is unavailable.");
                        using (var output = NotoFontPackage.OpenPartial(target + ".part", FileMode.Create))
                        {
                            await input.CopyToAsync(output, 64 * 1024, cancellation).ConfigureAwait(false);
                            output.Flush(true);
                        }
                    }
                    EnsurePlain(target);
                    if (File.Exists(target)) File.Replace(target + ".part", target, null);
                    else File.Move(target + ".part", target);
                }
                if (!MatchesObject(objects, file)) throw new InvalidDataException("Optional font object failed verification.");
            }
        }

        /// <summary>Reuses a readable protected sibling archive only after validating its locked complete bytes.</summary>
        private static bool TryCopyArchiveCache(string root, string objects, InstallFile archive, CancellationToken cancellation)
        {
            try
            {
                var cache = InstallerEngine.DownloadCachePath(root);
                EnsurePlain(cache);
                if (!Directory.Exists(cache)) return false;
                InstallationScope.FromRoot(root).ValidateDirectory(cache);
                using (var input = ZipPayload.OpenVerified(Path.Combine(cache, archive.Asset), archive, cancellation))
                {
                    if (input == null) return false;
                    ZipPayload.CopyVerified(input, Path.Combine(objects, archive.Asset), archive, cancellation);
                    return true;
                }
            }
            catch (Exception error) when (error is UnauthorizedAccessException || error is IOException ||
                error is InvalidDataException || error is System.Security.SecurityException) { return false; }
        }

        /// <summary>Rejects incomplete staging before host exit; the worker authenticates each locked object before use.</summary>
        private static bool ObjectsPresent(string root, string objects, InstallManifest manifest, bool japaneseSearchPrepared)
        {
            foreach (var file in RequiredObjects(root, manifest))
            {
                var path = Path.Combine(objects, file.Asset);
                EnsurePlain(path);
                if (!File.Exists(path) || new FileInfo(path).Length != file.Size) return false;
            }
            if (japaneseSearchPrepared &&
                (manifest.JapaneseSearch == null || !MatchesObject(objects, manifest.JapaneseSearch.Archive))) return false;
            return true;
        }

        /// <summary>Loads the signed pending release and binds its metadata to the installed root and exact nonce directory.</summary>
        private static ReadyUpdate ReadReady(string stateRoot, string root, string key, bool requireCurrent)
        {
            var path = Path.Combine(stateRoot, "ready.json");
            if (!InstallationScope.PathExists(path)) return null;
            ValidateProfileStateFile(stateRoot, path);
            var ready = Json.Read<ReadyUpdate>(ReadBytes(path, SmallFileLimit));
            if (ready == null || ready.SchemaVersion != 1 || !IsNonce(ready.Nonce) || !SamePath(ready.Root, root) ||
                !IsHash(ready.ManifestSha256) || !IsHash(ready.OriginalManifestSha256))
                throw new InvalidDataException("Pending update metadata is invalid.");
            var transaction = TransactionPath(stateRoot, ready.Nonce);
            var ownPath = Path.Combine(transaction, "ready.json");
            ValidateProfileStateFile(stateRoot, ownPath);
            var own = Json.Read<ReadyUpdate>(ReadBytes(ownPath, SmallFileLimit));
            if (own == null || own.SchemaVersion != ready.SchemaVersion || own.Nonce != ready.Nonce || !SamePath(own.Root, root) ||
                own.Version != ready.Version || own.ManifestSha256 != ready.ManifestSha256 ||
                own.OriginalManifestSha256 != ready.OriginalManifestSha256 ||
                own.JapaneseSearchPrepared != ready.JapaneseSearchPrepared)
                throw new InvalidDataException("Pending update transaction was changed.");
            var release = ReadRelease(transaction, "manifest.json", "manifest.sig", key);
            Program.DemandTargetManifestScope(release.Manifest, InstallationScope.FromRoot(root));
            if (release.Manifest.Version != ready.Version || Hash(release.Bytes) != ready.ManifestSha256 ||
                ready.JapaneseSearchPrepared && release.Manifest.JapaneseSearch == null)
                throw new InvalidDataException("Pending update does not match its signed inventory.");
            if (requireCurrent)
            {
                var installed = ReadRelease(root, Marker, Signature, key);
                var hash = Hash(installed.Bytes);
                if (hash != ready.OriginalManifestSha256)
                {
                    if (hash != ready.ManifestSha256) throw new InvalidDataException("Installed product no longer matches this pending update.");
                    if (new InstallerEngine(null, key, null, null, InstallationScope.FromRoot(root).IsCurrentUser)
                        .FindRetainedBackup(root, ready.OriginalManifestSha256, ready.ManifestSha256) == null)
                    {
                        ClearReady(stateRoot, ready);
                        return null; // The signed target is already committed, including a crash just before clearing the pointer.
                    }
                }
                else if (!ObjectsPresent(root, Path.Combine(stateRoot, "objects"), release.Manifest,
                    ready.JapaneseSearchPrepared)) return null;
            }
            return ready;
        }

        /// <summary>Allows elevated work only in the initiating user's exact known update transaction.</summary>
        private static ReadyUpdate ValidateTransaction(string stateRoot, string root, string transaction, string key)
        {
            var nonce = Path.GetFileName(transaction);
            if (!SamePath(transaction, TransactionPath(stateRoot, nonce))) throw new InvalidDataException("Update transaction is outside user storage.");
            var ready = ReadReady(stateRoot, root, key, true);
            if (ready == null || ready.Nonce != nonce) throw new InvalidDataException("The requested transaction is not pending.");
            return ready;
        }

        /// <summary>Permits suppression bypass only for the exact signed retained-backup journal's rollback.</summary>
        private static bool HasRetainedBackup(string root, ReadyUpdate ready, string key)
        {
            return new InstallerEngine(null, key, null, null, InstallationScope.FromRoot(root).IsCurrentUser)
                .FindRetainedBackup(root, ready.OriginalManifestSha256, ready.ManifestSha256) != null;
        }

        /// <summary>Archives the previous result and removes only its cancellation before a leased recovery attempt.</summary>
        private static void ResetAttempt(string transaction, ReadyUpdate ready)
        {
            if (ReadRecord(transaction, "status.json", ready) != null)
                PromoteFile(Path.Combine(transaction, "status.json"), Path.Combine(transaction, "status.previous.json"));
            if (ReadRecord(transaction, "cancel.json", ready) != null) File.Delete(Path.Combine(transaction, "cancel.json"));
            if (ReadRecord(transaction, "consent.json", ready) != null) File.Delete(Path.Combine(transaction, "consent.json"));
        }

        /// <summary>Reads the fixed small transaction record and rejects foreign roots, versions, and nonces.</summary>
        private static TransactionRecord ReadRecord(string transaction, string name, ReadyUpdate ready)
        {
            var path = Path.Combine(transaction, name);
            if (!File.Exists(path)) return null;
            var record = Json.Read<TransactionRecord>(ReadBytes(path, SmallFileLimit));
            if (record == null || record.Nonce != ready.Nonce || !SamePath(record.Root, ready.Root) || record.Version != ready.Version)
                throw new InvalidDataException("Update handshake identity is invalid.");
            return record;
        }

        /// <summary>Captures a PID and creation time, which remain bound to this one update attempt.</summary>
        private static TransactionRecord Record(ReadyUpdate ready, Process process)
        {
            return new TransactionRecord { Nonce = ready.Nonce, Root = ready.Root, Version = ready.Version,
                ProcessId = process.Id, StartUtcTicks = process.StartTime.ToUniversalTime().Ticks };
        }

        /// <summary>Reports the final fixed update outcome only after filesystem restoration or backup completion.</summary>
        private static void WriteStatus(string transaction, ReadyUpdate ready, string stage, string error)
        {
            AtomicWrite(Path.Combine(transaction, "status.json"), Json.Write(new TransactionRecord {
                Nonce = ready.Nonce, Root = ready.Root, Version = ready.Version, Stage = stage, Error = error }));
        }

        /// <summary>Removes only the ready pointer belonging to this exact transaction.</summary>
        private static void ClearReady(string stateRoot, ReadyUpdate ready)
        {
            var path = Path.Combine(stateRoot, "ready.json");
            if (!File.Exists(path)) return;
            var pointer = Json.Read<ReadyUpdate>(ReadBytes(path, SmallFileLimit));
            if (pointer != null && pointer.Nonce == ready.Nonce && SamePath(pointer.Root, ready.Root)) { EnsurePlain(path); File.Delete(path); }
        }

        /// <summary>Keeps a bounded persistent failure list so failed versions are never retried automatically.</summary>
        private static void FailVersion(string stateRoot, string version, string error)
        {
            var state = ReadState(stateRoot);
            if (!Failed(state, version))
            {
                // ponytail: retain 256 failed identities; disable automatic work instead of forgetting a failed version.
                if (state.FailedVersions.Length == 256) state.AutomaticUpdatesDisabled = true;
                else state.FailedVersions = state.FailedVersions.Concat(new[] { version }).ToArray();
            }
            state.LastError = error;
            WriteState(stateRoot, state);
        }

        /// <summary>Reads the small daily-check and failed-version state, rejecting invalid timestamps or unbounded data.</summary>
        private static UpdateState ReadState(string stateRoot)
        {
            var path = Path.Combine(stateRoot, "state.json");
            var present = InstallationScope.PathExists(path);
            if (present) ValidateProfileStateFile(stateRoot, path);
            var state = present ? Json.Read<UpdateState>(ReadBytes(path, SmallFileLimit)) : new UpdateState();
            if (state == null || state.LastCheckUtcTicks < 0 || state.LastCheckUtcTicks > DateTime.MaxValue.Ticks ||
                (state.FailedVersions != null && (state.FailedVersions.Length > 256 ||
                    state.FailedVersions.Any(version => version == null || !Regex.IsMatch(version, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z")))))
                throw new InvalidDataException("Update state is invalid.");
            state.FailedVersions = state.FailedVersions ?? new string[0];
            return state;
        }

        /// <summary>Atomically saves the check timestamp before network activity or a failure before reporting rollback.</summary>
        private static void WriteState(string stateRoot, UpdateState state)
        {
            AtomicWrite(Path.Combine(stateRoot, "state.json"), Json.Write(state));
        }

        /// <summary>Preserves the 24-hour limit even if the local clock moves backwards.</summary>
        private static bool CheckDue(UpdateState state, long now)
        {
            return state.LastCheckUtcTicks == 0 || now >= state.LastCheckUtcTicks && now - state.LastCheckUtcTicks >= TimeSpan.TicksPerDay;
        }

        /// <summary>Compares signed numeric release versions; only journal recovery can restore an older installation.</summary>
        internal static bool IsNewerVersion(string candidate, string installed)
        {
            const string pattern = @"\Av?(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){1,3}\z";
            if (!Regex.IsMatch(candidate ?? string.Empty, pattern) || !Regex.IsMatch(installed ?? string.Empty, pattern))
                throw new InvalidDataException("Signed update versions must contain two to four numeric components.");
            var next = Version.Parse(candidate.TrimStart('v'));
            var current = Version.Parse(installed.TrimStart('v'));
            return new Version(next.Major, next.Minor, Math.Max(next.Build, 0), Math.Max(next.Revision, 0)).CompareTo(
                new Version(current.Major, current.Minor, Math.Max(current.Build, 0), Math.Max(current.Revision, 0))) > 0;
        }

        /// <summary>Checks exact failed signed version identities without suppressing authenticated journal recovery.</summary>
        private static bool Failed(UpdateState state, string version)
        {
            return state.AutomaticUpdatesDisabled || (state.FailedVersions ?? new string[0]).Contains(version, StringComparer.Ordinal);
        }

        /// <summary>Checks the worker lease so a lost parent cannot allow a background cache cleanup during promotion.</summary>
        private static bool WorkerIsActive(string transaction)
        {
            if (!Directory.Exists(transaction)) return false;
            using (var lease = TryLease(Path.Combine(transaction, "worker.lock"))) return lease == null;
        }

        /// <summary>Serializes concrete update work without waiting or interrupting a running host.</summary>
        private static FileStream TryLease(string path, UpdateDiagnostic diagnostic = null)
        {
            EnsurePlain(path);
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException error)
            {
                // A held lease is an ordinary no-op and must not become a permission diagnostic.
                if ((error.HResult & 0xffff) != 32 && (error.HResult & 0xffff) != 33) diagnostic?.Report(error);
                return null;
            }
        }

        /// <summary>Returns a live process only after checking its exact image, creation time and required token identity.</summary>
        private static Process ExactProcess(int id, long ticks, string executable, bool normalUser, SecurityIdentifier user = null)
        {
            Process process = null;
            try
            {
                process = Process.GetProcessById(id);
                var image = new StringBuilder(512);
                var imageLength = image.Capacity;
                if (!QueryFullProcessImageName(process.Handle, 0, image, ref imageLength))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != ticks ||
                    !SamePath(image.ToString(), executable) || normalUser && IsElevated(process) ||
                    user != null && !HasUserToken(process, user))
                { process.Dispose(); return null; }
                return process;
            }
            catch (ArgumentException) { process?.Dispose(); return null; }
            catch (InvalidOperationException) { process?.Dispose(); return null; }
            catch (Win32Exception) { process?.Dispose(); return null; }
        }

        /// <summary>Checks the operating-system token user for workers and hosts belonging to a current-user installation.</summary>
        private static bool HasUserToken(Process process, SecurityIdentifier user)
        {
            IntPtr token;
            if (!OpenProcessToken(process.Handle, 8, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                using (var identity = new WindowsIdentity(token)) return user.Equals(identity.User);
            }
            finally { CloseHandle(token); }
        }

        /// <summary>Waits only for a specified executable instance, bounded so a running host is never forcibly interrupted.</summary>
        private static bool WaitForExit(int id, long ticks, string executable, TimeSpan timeout)
        {
            using (var process = ExactProcess(id, ticks, executable, false))
                return process == null || process.WaitForExit((int)timeout.TotalMilliseconds);
        }

        /// <summary>Reads the operating-system token elevation flag rather than trusting a command-line claim.</summary>
        private static bool IsElevated(Process process)
        {
            IntPtr token;
            if (!OpenProcessToken(process.Handle, 8, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                int elevation, size;
                if (!GetTokenInformation(token, 20, out elevation, sizeof(int), out size)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return elevation != 0;
            }
            finally { CloseHandle(token); }
        }

        /// <summary>Checks the OS-observed parent PID so a forged candidate record cannot name an unrelated running host.</summary>
        private static bool IsChildOf(Process process, int parentId, long parentTicks)
        {
            if (parentId <= 0 || parentTicks <= 0 || process.StartTime.ToUniversalTime().Ticks < parentTicks) return false;
            var information = new ProcessBasicInformation();
            uint returned;
            if (NtQueryInformationProcess(process.Handle, 0, ref information, (uint)Marshal.SizeOf(information), out returned) != 0)
                throw new InvalidOperationException("The candidate process ancestry could not be verified.");
            return information.ParentProcessId.ToUInt64() == (ulong)parentId;
        }

        /// <summary>Ensures the process responsible for candidate launch cannot inherit administrator privileges.</summary>
        private static void RequireNormalUser()
        {
            using (var self = Process.GetCurrentProcess())
                if (IsElevated(self)) throw new UnauthorizedAccessException("The update parent must run without elevation.");
        }

        /// <summary>Constrains each transaction to a fresh exact lowercase hexadecimal name under the known store.</summary>
        private static string TransactionPath(string stateRoot, string nonce)
        {
            if (!IsNonce(nonce)) throw new InvalidDataException("Update nonce is invalid.");
            var transaction = Canonical(Path.Combine(stateRoot, nonce));
            EnsurePlain(transaction);
            if (IsProfileStateRoot(stateRoot) && InstallationScope.PathExists(transaction))
                InstallationScope.CurrentUser.ValidateDirectory(transaction);
            return transaction;
        }

        /// <summary>Selects the new fixed profile storage without changing historical update locations.</summary>
        private static bool IsProfileStateRoot(string stateRoot)
        {
            return SamePath(stateRoot, StateRoot(InstallationScope.CurrentUserRoot));
        }

        /// <summary>Validates mutable state records inside the protected current-user update store before use.</summary>
        private static void ValidateProfileStateFile(string stateRoot, string path)
        {
            if (IsProfileStateRoot(stateRoot)) InstallationScope.CurrentUser.ValidateFile(path);
        }

        /// <summary>Places profile worker copies in the protected update store and retains older scope locations.</summary>
        private static string WorkerDirectory(string root)
        {
            return string.Equals(Canonical(root), InstallationScope.CurrentUserRoot, StringComparison.OrdinalIgnoreCase)
                ? StateRoot(root) : Path.GetDirectoryName(root);
        }

        /// <summary>Retains the bounded profile chain for the full profile update operation.</summary>
        private static IDisposable RetainProfile(string root)
        {
            return InstallerEngine.RetainProfile(root);
        }

        /// <summary>Maps a transaction to its sole temporary worker image in the protected directory.</summary>
        private static bool IsWorkerImage(string image, string root, string nonce)
        {
            if (!IsNonce(nonce)) throw new InvalidDataException("Update nonce is invalid.");
            return SamePath(Path.GetDirectoryName(image), WorkerDirectory(root)) &&
                Regex.IsMatch(Path.GetFileName(image), @"\A\." + Regex.Escape(Path.GetFileName(root)) +
                    @"\.updater-" + nonce + @"-[a-f0-9]{32}\.exe\z", RegexOptions.IgnoreCase);
        }

        /// <summary>Prunes only obsolete flat content-addressed objects, leaving user data and transaction evidence untouched.</summary>
        private static void PruneObjects(string objects, InstallManifest manifest, bool keepJapanese)
        {
            var keep = manifest.DownloadFiles.Concat(FontRelease.Variants.SelectMany(variant =>
                manifest.GetNotoFont(variant)?.Files ?? new InstallFile[0]))
                .Concat(keepJapanese && manifest.JapaneseSearch != null
                    ? new[] { manifest.JapaneseSearch.Archive } : new InstallFile[0])
                .Select(file => file.Asset).ToArray();
            foreach (var path in Directory.EnumerateFiles(objects, "*", SearchOption.TopDirectoryOnly))
            {
                EnsurePlain(path);
                var name = Path.GetFileName(path);
                if (!Regex.IsMatch(name, @"\A[a-f0-9]{64}\.bin(?:\.part)?\z"))
                    throw new InvalidDataException("Unknown file in update object storage.");
                if (!keep.Contains(name.EndsWith(".part", StringComparison.Ordinal) ? name.Substring(0, name.Length - 5) : name)) File.Delete(path);
            }
        }

        /// <summary>Reads metadata with a strict length bound from a regular local file.</summary>
        private static byte[] ReadBytes(string path, int maximum)
        {
            try
            {
                EnsurePlain(path, true);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length == 0 || stream.Length > maximum) throw new InvalidDataException("Update metadata size is invalid.");
                    var bytes = new byte[(int)stream.Length];
                    var offset = 0;
                    while (offset < bytes.Length)
                    {
                        var count = stream.Read(bytes, offset, bytes.Length - offset);
                        if (count == 0) throw new EndOfStreamException();
                        offset += count;
                    }
                    return bytes;
                }
            }
            catch (Exception error)
            {
                InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(path));
                throw;
            }
        }

        /// <summary>Flushes metadata to a new same-directory file and atomically replaces the previous complete value.</summary>
        private static void AtomicWrite(string path, byte[] bytes)
        {
            EnsurePlain(path, true);
            if (bytes == null || bytes.Length == 0 || bytes.Length > InstallManifest.MaximumBytes)
                throw new InvalidDataException("Update write size is invalid.");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                PromoteFile(temporary, path);
            }
            catch (Exception error)
            {
                InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(path));
                throw;
            }
            finally { if (File.Exists(temporary)) { EnsurePlain(temporary, true); File.Delete(temporary); } }
        }

        /// <summary>Uses the Windows atomic same-volume replacement for an already validated local file.</summary>
        private static void PromoteFile(string temporary, string path)
        {
            EnsurePlain(temporary, true);
            EnsurePlain(path, true);
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }

        /// <summary>Rejects junctions and symbolic links in every component before reading or mutating a path.</summary>
        private static void EnsurePlain(string path, bool file = false)
        {
            var full = Canonical(path);
            for (var item = new DirectoryInfo(full); item != null; item = item.Parent)
            {
                var directory = file && item.FullName == full ? item.Parent?.FullName : item.FullName;
                try
                {
                    if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                        throw InstallationPathIssue.AtDirectory(new InvalidDataException("Update paths cannot contain reparse points."),
                            directory, "PATH_REPARSE_REJECTED");
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, directory); throw; }
            }
        }

        /// <summary>Accepts only bounded absolute local paths, without UNC shares, ADS, or root-directory operations.</summary>
        private static string Canonical(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' ||
                (path[2] != '\\' && path[2] != '/') || !Path.IsPathRooted(path))
                throw new InvalidDataException("A local absolute update path is required.");
            var full = Path.GetFullPath(path);
            if (full.Length > 3) full = full.TrimEnd('\\');
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length > 240 || full.IndexOf(':', 2) >= 0 || full.IndexOf('"') >= 0)
                throw new InvalidDataException("Update path is invalid.");
            return full;
        }

        /// <summary>Compares local canonical paths using Windows case-insensitive path identity.</summary>
        private static bool SamePath(string left, string right)
        {
            return string.Equals(Canonical(left), Canonical(right), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Hashes the exact signed inventory bytes, independent of serializer property order.</summary>
        private static string Hash(byte[] bytes)
        {
            using (var algorithm = SHA256.Create()) return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Recognizes the sole accepted transaction-name grammar.</summary>
        private static bool IsNonce(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[a-f0-9]{32}\z");
        }

        /// <summary>Recognizes the signed-byte hash grammar used by local transaction metadata.</summary>
        private static bool IsHash(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[a-f0-9]{64}\z");
        }

        /// <summary>Recognizes only terminal update stages; arbitrary file text cannot request an operation.</summary>
        private static bool IsFinal(string stage)
        {
            return stage == "healthy" || stage == "rolled-back" || stage == "failed" || stage == "rollback-failed" ||
                stage == "consent-declined" || stage == "consent-timeout";
        }

        /// <summary>Parses a positive bounded process identifier from a fixed positional argument.</summary>
        private static int ParseInt(string value)
        {
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new InvalidDataException("Update process identity is invalid.");
            return number;
        }

        /// <summary>Parses an actual UTC process creation timestamp, never an arbitrary integer sentinel.</summary>
        private static long ParseTicks(string value)
        {
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks <= 0 || ticks > DateTime.MaxValue.Ticks)
                throw new InvalidDataException("Update process creation time is invalid.");
            return ticks;
        }

        /// <summary>Quotes only the updater's fixed argument positions using the existing installer quoting helper.</summary>
        private static string Arguments(params string[] values)
        {
            return string.Join(" ", values.Select(Program.Quote));
        }

        /// <summary>Bounds a local diagnostic without copying configuration, credentials, or remote response bodies.</summary>
        private static string ErrorText(Exception error)
        {
            var value = error.GetType().Name + ": " + error.Message;
            return value.Length > 512 ? value.Substring(0, 512) : value;
        }


        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            internal int Size;
            internal string Reserved, Desktop, Title;
            internal int X, Y, Width, Height, XChars, YChars, Fill, Flags;
            internal short Show, Reserved2;
            internal IntPtr Reserved2Ptr, Input, Output, Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfoEx
        {
            internal StartupInfo Info;
            internal IntPtr Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CreatedProcess
        {
            internal IntPtr Process, Thread;
            internal int ProcessId, ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasicLimitInformation
        {
            internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            internal int LimitFlags;
            internal UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            internal int ActiveProcessLimit;
            internal IntPtr Affinity;
            internal int PriorityClass, SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            internal ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobExtendedLimitInformation
        {
            internal JobBasicLimitInformation Basic;
            internal IoCounters Io;
            internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }

        /// <summary>Creates the parent's unnamed, noninherited candidate job.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr security, string name);

        /// <summary>Arms or disarms the candidate job's close cleanup without changing sandbox jobs.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(IntPtr job, int kind, ref JobExtendedLimitInformation limits, int size);

        /// <summary>Allocates the Windows process-creation attribute list.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

        /// <summary>Provides atomic job enrollment at candidate creation, supported by the existing Windows 10 minimum.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value,
            IntPtr size, IntPtr previous, IntPtr returned);

        /// <summary>Releases a successfully initialized process attribute list.</summary>
        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr list);

        /// <summary>Creates only the caller-validated candidate image using the unchanged normal-user token.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processAttributes,
            IntPtr threadAttributes, bool inheritHandles, int flags, IntPtr environment, string directory,
            ref StartupInfoEx startup, out CreatedProcess process);

        /// <summary>Checks the actual image while the native child is still suspended.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int size);

        /// <summary>Verifies atomic enrollment before any candidate thread is resumed.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool enrolled);

        /// <summary>Allows candidate code to execute only after its ownership checks and job enrollment succeed.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint ResumeThread(IntPtr thread);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInformation(IntPtr token, int kind, out int information, int size, out int returned);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existing, string replacement, int flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessBasicInformation
        {
            internal int ExitStatus;
            internal IntPtr Peb;
            internal UIntPtr Affinity;
            internal int BasePriority;
            internal UIntPtr ProcessId;
            internal UIntPtr ParentProcessId;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int kind, ref ProcessBasicInformation information,
            uint size, out uint returned);
    }
}
