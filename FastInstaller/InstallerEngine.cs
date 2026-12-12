using System;
using static FastInstaller.InstallerText;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using FastBroker;
using Microsoft.Win32;

namespace FastInstaller
{
    // Only Setup compiles this part. Shared clients cannot register archives for HTTP fallback.
    public sealed partial class SourceClient
    {
        internal InstallManifest VerifyOnlineInstallerManifest(ReleaseDownload release)
        {
            installerArchives.Clear();
            CheckInstallerMirrorPath = null;
            var manifest = InstallManifest.Verify(release.Bytes, release.Signature, publicKey);
            if (configuration.SelectionPolicy == "primary-speed" && publicKey == Program.PublicKey())
            {
                CheckInstallerMirrorPath = InstallerEngine.CheckPlainAncestors;
                foreach (var archive in manifest.Archives ?? new InstallFile[0])
                    installerArchives[configuration.Sources[1].AssetUri(manifest, archive).AbsoluteUri] = archive.Size;
            }
            return manifest;
        }
    }

    /// <summary>Stages a verified complete product and promotes it without modifying the previous installation in place.</summary>
    public sealed class InstallerEngine
    {
        private const string Marker = "FastGoTo.install.json";
        private const string Signature = "FastGoTo.install.sig";
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FastGoTo";
        private const string CoreProvisionFailure = "FastGoTo.SetupCoreProvisionFailure";
        private const string RetrySecureStaging = "FastGoTo.SetupRetrySecureStaging";
        private readonly SourceConfiguration configuration;
        private readonly string publicKey;
        private readonly Action<string> report;
        private readonly Action<double> progress;
        private readonly Stopwatch progressInterval = Stopwatch.StartNew();
        private double reportedProgress = -1;
        private readonly InstallationScope scope;

        /// <summary>Reports fixed installation phases in milliseconds without exposing paths or affecting installation.</summary>
        public event Action<string, long> PhaseCompleted;
        /// <summary>Signals the start of final installation after payload and optional component acquisition.</summary>
        internal event Action PayloadReady;
        /// <summary>Identifies an old installation that still contains files after safe uninstall cleanup.</summary>
        internal string RetiredInstallationPath { get; private set; }

        /// <summary>Reads the native machine type without mistaking ARM64 x64 emulation for x64 hardware.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        /// <summary>Rejects unsupported Windows clients and missing framework prerequisites before any writes.</summary>
        internal static void RequireSupportedPlatform()
        {
            using (var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var windows = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            using (var framework = machine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
            {
                if (windows == null ||
                    !string.Equals(windows.GetValue("InstallationType") as string, "Client", StringComparison.OrdinalIgnoreCase) ||
                    !(windows.GetValue("CurrentMajorVersionNumber") is int major) || major < 10 ||
                    !int.TryParse(windows.GetValue("CurrentBuildNumber") as string, out var build) || build < 18362 ||
                    !IsWow64Process2(new IntPtr(-1), out _, out var nativeMachine) || nativeMachine != 0x8664)
                    throw new PlatformNotSupportedException(T("FastGoTo 需要原生 x64 Windows 10 1903 (内部版本 18362) 或更高版本, 或 Windows 11. 不支持 ARM64 和 Windows Server."));
                if (!(framework?.GetValue("Release") is int release) || release < 528040)
                    throw new PlatformNotSupportedException(T("FastGoTo 需要已安装的 .NET Framework 4.8 或更高版本. 请修复或更新 Windows 后重试; 安装程序不会自动安装此组件."));
            }
        }

        [DataContract]
        private sealed class PromotionJournal
        {
            [DataMember] public string Root;
            [DataMember] public string Backup;
            [DataMember] public string OriginalHash;
            [DataMember] public string TargetHash;
        }

        /// <summary>Accepts only endpoint configuration; installation decisions stay in this open executable.</summary>
        public InstallerEngine(SourceConfiguration configuration, string publicKey, Action<string> report, Action<double> progress,
            bool currentUser = false)
        {
            this.configuration = configuration;
            this.publicKey = publicKey;
            this.report = report ?? (_ => { });
            this.progress = progress ?? (_ => { });
            scope = currentUser ? InstallationScope.CurrentUser : InstallationScope.Machine;
            Program.DemandConfiguredScope(scope);
        }

        [DataContract]
        internal sealed class InstallTiming
        {
            [DataMember(Name = "schema")] public int Schema = 1;
            [DataMember(Name = "runId")] public string RunId = Guid.NewGuid().ToString("N");
            [DataMember(Name = "startedUtc")] public string StartedUtc = DateTime.UtcNow.ToString("o");
            [DataMember(Name = "completedUtc")] public string CompletedUtc;
            [DataMember(Name = "scope")] public string Scope;
            [DataMember(Name = "manifestVersion")] public string ManifestVersion;
            [IgnoreDataMember] public bool PersistenceAttempted;
            [DataMember(Name = "outcome")] public string Outcome = "failed";
            [DataMember(Name = "mode")] public string Mode;
            [DataMember(Name = "lastCompletedPhase")] public string LastCompletedPhase = "none";
            [DataMember(Name = "totalMs")] public long TotalMs;
            [DataMember(Name = "health")] public string Health = "NOT_MEASURED";
            [DataMember(Name = "processIdentityRetries", EmitDefaultValue = false)] public int ProcessIdentityRetries;
            [DataMember(Name = "processIdentityError", EmitDefaultValue = false)] public int ProcessIdentityError;
            [DataMember(Name = "failureCode", EmitDefaultValue = false)] public string FailureCode;
            [DataMember(Name = "secureStagingRetries", EmitDefaultValue = false)] public int SecureStagingRetries;
            [DataMember(Name = "phases")] public List<InstallPhaseTiming> Phases = new List<InstallPhaseTiming>();

            /// <summary>Aggregates fixed phase names without retaining package paths.</summary>
            internal void AddPhase(string name, long milliseconds)
            {
                if (name.StartsWith("extract:", StringComparison.Ordinal)) name = "extract";
                if (!new[] { "prepare", "current-tree-check", "extract", "object-resolution", "optional-font",
                    "optional-japanese-search", "core-provision", "promotion", "old-tree-cleanup" }.Contains(name)) return;
                LastCompletedPhase = name;
                var item = Phases.FirstOrDefault(value => value.Name == name);
                if (item == null) Phases.Add(item = new InstallPhaseTiming { Name = name });
                item.Milliseconds = Math.Min(86400000L, item.Milliseconds + Math.Max(0, milliseconds));
                item.Count++;
            }
        }

        [DataContract]
        internal sealed class InstallPhaseTiming
        {
            [DataMember(Name = "name")] public string Name;
            [DataMember(Name = "elapsedMs")] public long Milliseconds;
            [DataMember(Name = "count")] public int Count;
        }

        /// <summary>Downloads missing files or archives, provisions Core access, and rolls back a failed promotion.</summary>
        public Task<string> InstallAsync(string destination, CancellationToken cancellation,
            ReleaseDownload preparedRelease = null, string preparedRoot = null, bool keepBackup = false, string effectiveLocale = null)
        {
            return RunInstallAsync(destination, cancellation, preparedRelease, preparedRoot, keepBackup, effectiveLocale, null);
        }

        /// <summary>Installs the resolved online release with the same authenticated source session used to display its agreements.</summary>
        internal Task<string> InstallOnlineAsync(string destination, CancellationToken cancellation, ReleaseDownload release,
            SourceClient source, string effectiveLocale)
        {
            if (release == null) throw new ArgumentNullException(nameof(release));
            if (source == null) throw new ArgumentNullException(nameof(source));
            return RunInstallAsync(destination, cancellation, release, null, false, effectiveLocale, source);
        }

        /// <summary>Records the outcome of staging and promoting an online or locally prepared release.</summary>
        private async Task<string> RunInstallAsync(string destination, CancellationToken cancellation,
            ReleaseDownload preparedRelease, string preparedRoot, bool keepBackup, string effectiveLocale, SourceClient onlineSource)
        {
            RetiredInstallationPath = null;
            var timing = new InstallTiming { Mode = keepBackup ? "update-apply" : preparedRoot == null ? "online" : "offline",
                Scope = scope.IsCurrentUser ? "current-user" : "machine" };
            var watch = Stopwatch.StartNew();
            Action<string, long> observer = timing.AddPhase;
            PhaseCompleted += observer;
            try
            {
                while (true)
                {
                    try
                    {
                        return await InstallCoreAsync(destination, cancellation, preparedRelease, preparedRoot, keepBackup,
                            effectiveLocale, onlineSource, timing, watch).ConfigureAwait(false);
                    }
                    catch (Exception error) when (timing.SecureStagingRetries == 0 && Equals(error.Data[RetrySecureStaging], true))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        timing.SecureStagingRetries++;
                        timing.FailureCode = null;
                        timing.PersistenceAttempted = false;
                        report(T("正在从已校验的安装文件重新准备受保护的目录..."));
                    }
                }
            }
            catch (OperationCanceledException) { timing.Outcome = "cancelled"; throw; }
            catch (InstallManifest.ExistingInstallationManifestException)
            {
                timing.FailureCode = InstallManifest.ExistingInstallationManifestException.Code;
                throw;
            }
            finally
            {
                PhaseCompleted -= observer;
                if (!timing.PersistenceAttempted)
                {
                    try
                    {
                        scope.DemandToken();
                        var root = ValidateDestination(destination);
                        ValidateProtectedDirectory(Path.GetDirectoryName(root));
                        using (AcquireInstallationLease(root, false)) FinishInstallTiming(root, timing, watch);
                    }
                    catch (Exception) { ReportTimingUnavailable(); }
                }
            }
        }

        /// <summary>Finishes the report while holding the installation lease.</summary>
        private void FinishInstallTiming(string root, InstallTiming timing, Stopwatch watch)
        {
            timing.PersistenceAttempted = true;
            timing.TotalMs = Math.Max(0, Math.Min(86400000L, watch.ElapsedMilliseconds));
            timing.CompletedUtc = DateTime.UtcNow.ToString("o");
            try { WriteInstallTiming(root, timing); }
            catch (Exception) { ReportTimingUnavailable(); }
        }

        /// <summary>Reports a timing persistence failure without affecting the installation.</summary>
        private void ReportTimingUnavailable()
        {
            try { report("INSTALL-TIMING status=unavailable"); }
            catch (Exception) { }
        }

        /// <summary>Atomically retains one bounded report in the installation's protected download cache.</summary>
        private void WriteInstallTiming(string destination, InstallTiming timing)
        {
            var root = ValidateDestination(destination);
            ValidateProtectedDirectory(Path.GetDirectoryName(root));
            var cache = DownloadCachePath(root);
            CreateProtectedDirectory(cache, false);
            ValidateProtectedDirectory(cache);
            WriteTimingFile(Path.Combine(cache, "install-timing.json"), Json.Write(timing));
        }

        /// <summary>Keeps consent diagnostics under the initiating normal user's protected cache for either installation scope.</summary>
        internal static void WriteConsentTiming(string destination, byte[] bytes)
        {
            var scope = InstallationScope.CurrentUser;
            scope.DemandToken();
            var root = InstallationScope.FromRoot(destination).IsCurrentUser ? destination : InstallationScope.CurrentUserRoot;
            using var profile = RetainProfile(root);
            var cache = DownloadCachePath(root);
            scope.CreateDirectory(cache, false);
            var path = Path.Combine(cache, "consent-timing.json");
            if (InstallationScope.PathExists(path)) scope.ValidateFile(path);
            WriteTimingFile(path, bytes);
        }

        /// <summary>Atomically replaces a single bounded timing report in its validated directory.</summary>
        private static void WriteTimingFile(string path, byte[] bytes)
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            CheckPlainAncestors(path);
            if (bytes.Length > 8192) throw new InvalidDataException("Install timing exceeds its bound.");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        /// <summary>Performs the installation while the public entry point records its overall outcome.</summary>
        private async Task<string> InstallCoreAsync(string destination, CancellationToken cancellation,
            ReleaseDownload preparedRelease, string preparedRoot, bool keepBackup, string effectiveLocale,
            SourceClient onlineSource, InstallTiming timing, Stopwatch timingWatch)
        {
            reportedProgress = -1;
            progressInterval.Restart();
            var phase = Stopwatch.StartNew();
            RequireSupportedPlatform();
            scope.DemandToken();
            scope.DemandRoot(destination);
            using var profile = RetainProfile(destination);
            if (string.Equals(Path.GetFullPath(destination).TrimEnd('\\'), InstallationScope.SystemCurrentUserRoot,
                StringComparison.OrdinalIgnoreCase)) CoreDeployment.PrepareInstallationWorkspace();
            if (scope.IsCurrentUser && !Directory.Exists(Path.GetDirectoryName(Path.GetFullPath(destination))))
                scope.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination)), false);
            var root = ValidateDestination(destination);
            var parent = Path.GetDirectoryName(root);
            ValidateProtectedDirectory(parent);
            if (onlineSource == null && (preparedRelease == null) != (preparedRoot == null))
                throw new ArgumentException(T("待应用的清单和文件目录必须同时提供."));
            if (preparedRoot != null) CheckPlainTree(preparedRoot);
            var cache = DownloadCachePath(root);
            var lease = AcquireInstallationLease(root, out var retiredCache);
            var stage = Path.Combine(parent, "." + Path.GetFileName(root) + ".install-" + Guid.NewGuid().ToString("N"));
            var backup = stage + ".previous";
            var rollbackStage = stage + ".repair";
            var provisioningCore = false;
            var mayRepairCoreUpdate = scope.IsCurrentUser;
            InstallManifest stagingManifest = null;
            string stagingPath = null;
            string retiredStaging = null;
            Microsoft.Win32.SafeHandles.SafeFileHandle rejectedInstallation = null;
            try
            {
                CompletePhase("prepare", phase);
                phase.Restart();
                RecoverMissingRoot(root);
                var quarantineCore = false;
                string repairVersion = null;
                InstallManifest rollbackManifest = null;
                InstallManifest retiredManifest = null;
                InstallManifest installed = null;
                string retiredCore = null;
                if (Directory.Exists(root))
                {
                    if (mayRepairCoreUpdate && !keepBackup && configuration != null && RequiresInstallationRetirement(root))
                    {
                        CoreDeployment.DemandNoPendingInstallationUpdate(Path.Combine(root, InstallationScope.CoreRepairPendingName));
                        rejectedInstallation = RetainOwnedDirectoryForRetirement(root, InstallationScope.CurrentUser);
                        installed = ReadRetiredInstallationManifest(root, publicKey, replacing: true);
                        repairVersion = installed.Version;
                    }
                    else
                    {
                        ValidateProtectedDirectory(root);
                        quarantineCore = RequiresCoreQuarantine(root);
                        if (quarantineCore && keepBackup && !mayRepairCoreUpdate)
                            throw new InvalidDataException(T("请使用可信的 FastGoTo 安装程序修复 Core 权限."));
                        installed = ValidateOwnedInstallation(root, quarantineCore, replacing: true);
                        if (quarantineCore) retiredManifest = installed;
                        if (keepBackup && mayRepairCoreUpdate && (quarantineCore || !Directory.Exists(Path.Combine(root, "core"))))
                            rollbackManifest = installed;
                        if (quarantineCore || rollbackManifest != null) repairVersion = installed.Version;
                    }
                }
                await RecheckInstallProcessIdentityAsync(root, path => EnsureStopped(path, installed), timing, cancellation).ConfigureAwait(false);
                var hadJapaneseSeed = rejectedInstallation == null && installed != null && HasInstalledJapaneseSeed(root, installed);
                var unfinished = ReadJournal(root);
                if (unfinished != null && Directory.Exists(unfinished.Backup))
                    throw new InvalidDataException(T("上次更新尚未完成, 请先启动 FastGoTo 以恢复该次更新."));
                stagingPath = stage;
                CreateProtectedDirectory(stage, true);
                // Protect the active Core directory before extracting any signed member.
                CreateProtectedDirectory(Path.Combine(stage, "core"), true);
                CompletePhase("current-tree-check", phase);
                using (var ownedSource = preparedRoot == null && onlineSource == null ? new SourceClient(configuration, publicKey, report) : null)
                {
                    var source = onlineSource ?? ownedSource;
                    var resolution = Stopwatch.StartNew();
                    var release = preparedRelease ?? await source.LoadReleaseAsync(cancellation).ConfigureAwait(false);
                    var manifest = source == null ? InstallManifest.Verify(release.Bytes, release.Signature, publicKey) :
                        source.VerifyOnlineInstallerManifest(release);
                    Program.DemandTargetManifestScope(manifest, scope);
                    stagingManifest = manifest;
                    if (repairVersion != null && UpdateManager.IsNewerVersion(repairVersion, manifest.Version))
                        throw new InvalidDataException(T("请选择与已安装版本相同或更新的 Core 修复包."));
                    timing.ManifestVersion = manifest.Version;
                    DownloadSource[] sources = null;
                    var total = manifest.DownloadFiles.Sum(file => file.Size);
                    var stageTotal = manifest.Files.Sum(file => file.Size + ZipPayload.ProgressFileWeight);
                    long completed = 0;
                    long staged = 0;
                    double acquired = 0;
                    Action<long> stagedBytes = count =>
                    {
                        staged += count;
                        ReportProgress((total == 0 ? 35 : 35.0 * acquired / total) +
                            (stageTotal == 0 ? 55 : 55.0 * staged / stageTotal));
                    };
                    foreach (var file in manifest.DownloadFiles)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        var cached = Path.Combine(cache, file.Asset);
                        var members = manifest.Files.Where(member => member.Archive == file.Path).ToArray();
                        var archive = members.Length > 0;
                        var before = completed;
                        Action<long> receivedBytes = received =>
                        {
                            acquired = Math.Max(acquired, before + Math.Min(file.Size, received));
                            ReportProgress((total == 0 ? 35 : 35.0 * acquired / total) +
                                (stageTotal == 0 ? 55 : 55.0 * staged / stageTotal));
                        };
                        if (archive)
                        {
                            var input = ZipPayload.OpenVerified(cached, file, cancellation);
                            try
                            {
                                if (input == null)
                                {
                                    if (source == null)
                                    {
                                        input = ZipPayload.OpenVerified(Path.Combine(preparedRoot, file.Asset), file, cancellation);
                                        if (input == null) throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", file.Path));
                                        long copied = 0;
                                        ZipPayload.CopyVerified(input, cached, file, cancellation, count => receivedBytes(copied += count));
                                    }
                                    else
                                    {
                                        if (sources == null)
                                            sources = await source.SelectSourcesAsync(manifest, cancellation).ConfigureAwait(false);
                                        CheckPlainAncestors(cached + ".part");
                                        await source.DownloadAsync(manifest, file, sources, cached,
                                            receivedBytes, cancellation).ConfigureAwait(false);
                                        input = ZipPayload.OpenVerified(cached, file, cancellation);
                                        if (input == null) throw new InvalidDataException(T("暂存文件校验失败: {0}", file.Path));
                                    }
                                }
                                receivedBytes(file.Size);
                                resolution.Stop();
                                phase.Restart();
                                ZipPayload.ExtractVerified(input, file, members, stage, cancellation,
                                    manifest.SchemaVersion >= 4 && file.Path.StartsWith("app-", StringComparison.Ordinal), stagedBytes);
                                CompletePhase("extract:" + file.Path, phase);
                                resolution.Start();
                            }
                            finally { input?.Dispose(); }
                        }
                        else if (rejectedInstallation == null && !(quarantineCore && file.Path.StartsWith("core/", StringComparison.OrdinalIgnoreCase)) &&
                            InstallManifest.Matches(FilePath(root, file.Path), file))
                        {
                            report(T("复用已校验文件: {0}", file.Path));
                            receivedBytes(file.Size);
                            CopyToStage(FilePath(root, file.Path), stage, file, stagedBytes);
                        }
                        else
                        {
                            if (source != null)
                            {
                                if (!InstallManifest.Matches(cached, file))
                                {
                                    if (sources == null)
                                        sources = await source.SelectSourcesAsync(manifest, cancellation).ConfigureAwait(false);
                                    CheckPlainAncestors(cached + ".part");
                                    await source.DownloadAsync(manifest, file, sources, cached,
                                        receivedBytes, cancellation).ConfigureAwait(false);
                                }
                            }
                            else
                            {
                                var prepared = Path.Combine(preparedRoot, file.Asset);
                                if (!InstallManifest.Matches(prepared, file))
                                    throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", file.Path));
                                cached = prepared;
                            }
                            receivedBytes(file.Size);
                            CopyToStage(cached, stage, file, stagedBytes);
                        }
                        completed += file.Size;
                        receivedBytes(file.Size);
                    }
                    ReportProgress(90);
                    CompletePhase("object-resolution", resolution);
                    var fontVariants = scope.IsCurrentUser && preparedRoot == null ?
                        new[] { FontRelease.FromLocale(null) } : FontRelease.Variants.ToArray();
                    if (fontVariants.Any(variant => manifest.GetNotoFont(variant) != null))
                    {
                        phase.Restart();
                        try
                        {
                            using (var fontTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                            {
                                fontTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                                foreach (var variant in fontVariants)
                                {
                                    var font = manifest.GetNotoFont(variant);
                                    if (font == null || scope.IsCurrentUser && preparedRoot != null &&
                                        !font.Files.All(file => File.Exists(Path.Combine(preparedRoot, file.Asset)))) continue;
                                    await NotoFontPackage.PrepareAsync(stage, configuration, publicKey,
                                        fontTimeout.Token, release, preparedRoot, !scope.IsCurrentUser, variant).ConfigureAwait(false);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                        {
                            report(T("字体下载不可用, 将使用 Windows 字体."));
                        }
                        catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException ||
                            error is System.Security.Cryptography.CryptographicException)
                        {
                            report(T("字体下载不可用, 将使用 Windows 字体."));
                        }
                        CompletePhase("optional-font", phase);
                    }
                    if (manifest.JapaneseSearch != null)
                    {
                        var locale = NormalizeEffectiveLocale(effectiveLocale);
                        var preparedArchive = preparedRoot == null ? null : Path.Combine(preparedRoot, manifest.JapaneseSearch.Archive.Asset);
                        var preparedMatches = preparedArchive != null && InstallManifest.Matches(preparedArchive, manifest.JapaneseSearch.Archive);
                        if (locale == "ja" || hadJapaneseSeed || keepBackup && preparedMatches)
                        {
                            phase.Restart();
                            report(T("正在准备日文搜索组件..."));
                            await JapaneseSearchPackage.PrepareSeedAsync(stage, configuration, publicKey,
                                cancellation, release, preparedRoot, received => ReportProgress(90 +
                                    4.0 * Math.Min(manifest.JapaneseSearch.Archive.Size, received) /
                                    manifest.JapaneseSearch.Archive.Size)).ConfigureAwait(false);
                            CompletePhase("optional-japanese-search", phase);
                        }
                    }
                    PayloadReady?.Invoke();
                    report(T("校验完整 Core 包并配置隔离权限..."));
                    phase.Restart();
                    provisioningCore = true;
                    ValidateProtectedDirectory(cache);
                    ValidateProtectedDirectory(stage);
                    File.WriteAllBytes(Path.Combine(stage, Marker), release.Bytes);
                    File.WriteAllText(Path.Combine(stage, Signature), release.Signature);
                    var sourceConfig = Path.Combine(stage, "FastGoToSetup.sources.json");
                    if (configuration != null) File.WriteAllBytes(sourceConfig, Json.Write(configuration));
                    else
                    {
                        var installedConfig = Path.Combine(root, "FastGoToSetup.sources.json");
                        SourceConfiguration.Load(installedConfig);
                        File.Copy(installedConfig, sourceConfig);
                    }
                    File.Copy(Path.Combine(stage, "FastGoToUpdater.exe"), Path.Combine(stage, "FastGoToSetup.exe"));
                    ProvisionCore(stage);
                    provisioningCore = false;
                    stagingPath = null;
                    CompletePhase("core-provision", phase);
                    ReportProgress(95);
                    cancellation.ThrowIfCancellationRequested();
                    phase.Restart();
                    await RecheckInstallProcessIdentityAsync(root, path => EnsureStopped(path, installed), timing, cancellation).ConfigureAwait(false);
                    if (rollbackManifest != null)
                    {
                        stagingPath = rollbackStage;
                        stagingManifest = rollbackManifest;
                        provisioningCore = true;
                        PrepareRollbackCore(rollbackManifest, rollbackStage, stage, cache, cancellation, retiredCache);
                        stagingPath = null;
                        provisioningCore = false;
                    }
                    report(T("安装已校验文件..."));
                    if (keepBackup)
                    {
                        if (!Directory.Exists(root)) throw new InvalidDataException(T("自动更新必须保留已有安装."));
                        var pending = ReadJournal(root);
                        if (pending != null && Directory.Exists(pending.Backup))
                            throw new InvalidDataException(T("上次更新仍有保留备份, 请先恢复或完成该次更新."));
                        WriteJournal(root, new PromotionJournal { Root = root, Backup = backup,
                            OriginalHash = Hash(File.ReadAllBytes(Path.Combine(root, Marker))), TargetHash = Hash(release.Bytes) });
                    }
                    var insertedRollbackCore = false;
                    var movedExistingRoot = false;
                    try
                    {
                        if (quarantineCore) retiredCore = RetireCore(root);
                        if (rollbackManifest != null)
                        {
                            Directory.Move(Path.Combine(rollbackStage, "core"), Path.Combine(root, "core"));
                            insertedRollbackCore = true;
                        }
                        if (Directory.Exists(root))
                        {
                            if (rejectedInstallation == null) Directory.Move(root, backup);
                            else CoreDeployment.RenameRetainedDirectory(rejectedInstallation, backup);
                            movedExistingRoot = true;
                        }
                        Directory.Move(stage, root);
                    }
                    catch
                    {
                        if (movedExistingRoot)
                        {
                            if (rejectedInstallation == null) Directory.Move(backup, root);
                            else CoreDeployment.RenameRetainedDirectory(rejectedInstallation, root);
                        }
                        if (insertedRollbackCore && retiredCore != null)
                            Directory.Move(Path.Combine(root, "core"), Path.Combine(rollbackStage, "core"));
                        if (retiredCore != null) Directory.Move(retiredCore, Path.Combine(root, "core"));
                        if (keepBackup) ClearJournal(root, backup);
                        throw;
                    }
                    CompletePhase("promotion", phase);
                    ReportProgress(98);
                    // Promotion has completed; cancellation cannot interrupt cleanup into a partial installation.
                    phase.Restart();
                    if (retiredCore != null) CleanupRetiredCore(retiredCore, retiredManifest);
                    if (rejectedInstallation != null)
                        CleanupRetiredInstallation(backup, installed, rejectedInstallation);
                    else if (!keepBackup && Directory.Exists(backup)) DeleteOwnedTree(backup, parent);
                    if (!keepBackup) PruneArchiveCache(root, manifest);
                    CompletePhase("old-tree-cleanup", phase);
                    try { RegisterInstallation(root, manifest.Version); }
                    catch (Exception error) { report(T("文件已安装, 开始菜单或卸载登记未完成: {0}", error.Message)); }
                    ReportProgress(100);
                    report(T("安装完成: {0}", manifest.Version));
                    timing.Outcome = "success";
                    return keepBackup && Directory.Exists(backup) ? backup : null;
                }
            }
            catch (OperationCanceledException) { timing.Outcome = "cancelled"; throw; }
            catch (Exception error)
            {
                timing.Outcome = "failed";
                var issue = InstallationPathIssue.FromException(error, root);
                if (issue != null)
                {
                    timing.FailureCode = issue.Code;
                    if (provisioningCore) error.Data[CoreProvisionFailure] = true;
                    if (stagingPath != null && mayRepairCoreUpdate &&
                        CanRebuildStaging(root, stagingPath, issue, allowIdleWorkspaces: !keepBackup))
                    {
                        // Do not promote or recursively traverse the rejected staging tree.
                        retiredStaging = stagingPath;
                        if (InstallationScope.PathExists(stagingPath)) RetireRejectedStaging(stagingPath, stagingManifest);
                        error.Data[RetrySecureStaging] = true;
                    }
                }
                throw;
            }
            finally
            {
                try
                {
                    try
                    {
                        if (retiredStaging != rollbackStage && Directory.Exists(rollbackStage)) DeleteOwnedTree(rollbackStage, parent);
                        if (retiredStaging != stage && Directory.Exists(stage)) DeleteOwnedTree(stage, parent);
                    }
                    catch (Exception) { timing.Outcome = "failed"; throw; }
                }
                finally
                {
                    try { FinishInstallTiming(root, timing, timingWatch); }
                    finally { rejectedInstallation?.Dispose(); lease.Dispose(); }
                }
            }
        }

        /// <summary>Restricts retries to the transient staging tree and its two installer-owned workspaces.</summary>
        private static bool CanRebuildStaging(string root, string stage, InstallationPathIssue issue, bool allowIdleWorkspaces)
        {
            if (issue.Code != "PATH_WRITERS_REJECTED") return false;
            var directory = issue.GetAbsoluteDirectory();
            if (directory == null) return false;
            return string.Equals(directory, stage, StringComparison.OrdinalIgnoreCase) ||
                directory.StartsWith(stage + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                (allowIdleWorkspaces && IsProfileRoot(root) &&
                    (string.Equals(directory, Path.GetDirectoryName(JournalPath(root)), StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(directory, DownloadCachePath(root), StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>Detaches rejected temporary bytes and removes only paths from the authenticated release.</summary>
        private static void RetireRejectedStaging(string stage, InstallManifest manifest)
        {
            using var directory = RetainOwnedDirectoryForRetirement(stage, InstallationScope.CurrentUser);
            var retired = stage + ".previous-" + Guid.NewGuid().ToString("N");
            CoreDeployment.RenameRetainedDirectory(directory, retired);
            var owned = manifest?.Files.Select(file => file.Path).Concat(new[] { Marker, Signature,
                "FastGoToSetup.exe", "FastGoToSetup.sources.json" }) ?? Enumerable.Empty<string>();
            PhysicalAssetHandles.TryDeleteRetiredFiles(retired, owned, directory);
        }

        /// <summary>Rebuilds the old signed Core in private staging so health rollback never depends on rejected installed bytes.</summary>
        private void PrepareRollbackCore(InstallManifest installed, string rollbackStage, string candidateStage,
            string cache, CancellationToken cancellation, string retiredCache = null)
        {
            CreateProtectedDirectory(rollbackStage, true);
            CreateProtectedDirectory(Path.Combine(rollbackStage, "core"), true);
            var members = installed.Files.Where(file => file.Path.StartsWith("core/", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var group in members.Where(file => file.Archive != null).GroupBy(file => file.Archive))
            {
                var archive = installed.Archives.Single(item => item.Path == group.Key);
                RestoreRetiredCacheObject(retiredCache, cache, archive, cancellation);
                using (var stream = ZipPayload.OpenVerified(Path.Combine(cache, archive.Asset), archive, cancellation))
                {
                    if (stream == null) throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", archive.Path));
                    var all = installed.Files.Where(file => file.Archive == archive.Path).ToArray();
                    ZipPayload.ExtractVerified(stream, archive, all, rollbackStage, cancellation,
                        installed.SchemaVersion >= 4 && archive.Path.StartsWith("app-", StringComparison.Ordinal));
                }
            }
            foreach (var file in members.Where(file => file.Archive == null))
            {
                cancellation.ThrowIfCancellationRequested();
                var source = Path.Combine(cache, file.Asset);
                if (candidateStage != null && InstallManifest.Matches(FilePath(candidateStage, file.Path), file))
                    source = FilePath(candidateStage, file.Path);
                else RestoreRetiredCacheObject(retiredCache, cache, file, cancellation);
                if (!InstallManifest.Matches(source, file)) throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", file.Path));
                CopyToStage(source, rollbackStage, file, _ => { });
            }
            ProvisionCore(rollbackStage);
        }

        /// <summary>Reuses only a locked object whose bytes match the authenticated previous Core release.</summary>
        internal static void RestoreRetiredCacheObject(string retiredCache, string cache, InstallFile file,
            CancellationToken cancellation)
        {
            if (retiredCache == null) return;
            var target = Path.Combine(cache, file.Asset);
            if (InstallationScope.PathExists(target)) return;
            var source = Path.Combine(retiredCache, file.Asset);
            using var directory = PhysicalAssetHandles.OpenDirectory(retiredCache, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            try { PhysicalAssetHandles.ValidateHandle(directory, retiredCache, true); }
            catch (InvalidDataException) { return; }
            using var handle = PhysicalAssetHandles.OpenDirectory(source, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            try { PhysicalAssetHandles.ValidateHandle(handle, source, false); }
            catch (InvalidDataException) { return; }
            using var input = new FileStream(handle, FileAccess.Read);
            cancellation.ThrowIfCancellationRequested();
            if (input.Length == file.Size && InstallerConsentPipe.Hash(input) == file.Sha256)
                ZipPayload.CopyVerified(input, target, file, cancellation);
        }

        /// <summary>Repairs only the current registered user's active Core from the adjacent installed updater and signed local cache.</summary>
        internal void RepairRunningInstallationCore()
        {
            var image = typeof(InstallerEngine).Assembly.Location;
            var root = Path.GetDirectoryName(image);
            scope.DemandToken();
            scope.DemandRoot(root);
            if (!scope.IsCurrentUser || !string.Equals(Path.GetFileName(image), "FastGoToUpdater.exe", StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException();
            using var profile = RetainProfile(root);
            using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey + ".CurrentUser"))
                if (!string.Equals(key?.GetValue("InstallLocation") as string, root, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
            var retained = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            try
            {
                PhysicalAssetHandles.RetainWorkspaceChain(root, retained);
                ValidateProtectedDirectory(Path.GetDirectoryName(root));
                ValidateProtectedDirectory(root);
                using (AcquireInstallationLease(root, out var retiredCache))
                using (var marker = LockRepairFile(Path.Combine(root, Marker)))
                using (var signature = LockRepairFile(Path.Combine(root, Signature)))
                using (var host = LockRepairFile(Path.Combine(root, "FastGoTo.exe")))
                using (var updater = LockRepairFile(image))
                {
                    if (ReadJournal(root) != null) throw new InvalidDataException(T("上次更新尚未完成, 请先启动 FastGoTo 以恢复该次更新."));
                    var installed = ValidateOwnedInstallation(root, true, allowPendingCoreRepair: true);
                    foreach (var name in new[] { "FastGoTo.exe", "FastGoToUpdater.exe" })
                        if (!InstallManifest.Matches(Path.Combine(root, name), installed.Files.Single(file =>
                            string.Equals(file.Path, name, StringComparison.OrdinalIgnoreCase))))
                            throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", name));
                    RepairCoreFromCache(root, installed, retiredCache);
                }
            }
            finally { foreach (var handle in retained) handle.Dispose(); }
        }

        /// <summary>Keeps an exact ACL-validated, single-link installed file immutable throughout cold-start repair.</summary>
        private FileStream LockRepairFile(string path)
        {
            scope.ValidateFile(path);
            var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try { PhysicalAssetHandles.ValidateHandle(file.SafeFileHandle, path, false); return file; }
            catch { file.Dispose(); throw; }
        }

        /// <summary>Repairs permissions on identical signed objects or promotes freshly verified bytes for a changed Core.</summary>
        internal void RepairCoreFromCache(string root, InstallManifest installed, string retiredCache = null)
        {
            if (!scope.IsCurrentUser) throw new UnauthorizedAccessException();
            using var admission = InstallationScope.LockCoreRepairAdmission(root);
            var parent = Path.GetDirectoryName(root);
            var repair = Path.Combine(parent, "." + Path.GetFileName(root) + ".repair-" + Guid.NewGuid().ToString("N"));
            var core = Path.Combine(root, "core");
            var pending = Path.Combine(root, InstallationScope.CoreRepairPendingName);
            var resuming = InstallationScope.HasPendingCoreRepair(root);
            if (resuming)
                using (LockRepairFile(pending)) { }
            try
            {
                PrepareRollbackCore(installed, repair, null, DownloadCachePath(root), CancellationToken.None, retiredCache);
                var verified = Path.Combine(repair, "core");
                foreach (var process in Process.GetProcessesByName("FastGoToCore"))
                    using (process)
                        if (string.Equals(ReadProcessImage(process.Id), Path.Combine(core, "FastGoToCore.exe"), StringComparison.OrdinalIgnoreCase))
                            throw new InstallationProcessRunningException(InstallationProcessKind.Core, process.Id);
                Action markPending = () => { if (!resuming) { WriteCoreRepairMarker(pending); resuming = true; } };
                using (var tree = new CoreRepairTree(scope.OwnerSid))
                {
                    if (tree.RepairIfMatching(verified, core, resuming, markPending))
                    {
                        if (resuming) File.Delete(pending);
                        return;
                    }
                }
                markPending();
                var retired = Directory.Exists(core) ? RetireCore(root) : null;
                try { Directory.Move(verified, core); }
                catch
                {
                    if (retired != null && !Directory.Exists(core)) Directory.Move(retired, core);
                    throw;
                }
                File.Delete(pending);
                if (retired != null) CleanupRetiredCore(retired, installed);
            }
            finally { if (Directory.Exists(repair)) DeleteOwnedTree(repair, parent); }
        }

        /// <summary>Moves the old Core entry as one object under its already validated installation parent.</summary>
        private static string RetireCore(string root)
        {
            var core = Path.Combine(root, "core");
            var retired = Path.Combine(Path.GetDirectoryName(root), "." + Path.GetFileName(root) + ".rejected-core-" + Guid.NewGuid().ToString("N"));
            using var handle = PhysicalAssetHandles.OpenDirectory(core, 0x10080, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            PhysicalAssetHandles.ValidateHandle(handle, core, true);
            CoreDeployment.RenameRetainedDirectory(handle, retired);
            return retired;
        }

        /// <summary>Removes the previous signed manifest's file names after activation, preserving unrelated entries.</summary>
        private void CleanupRetiredCore(string retired, InstallManifest previous)
        {
            var owned = previous.Files.Where(file => file.Path.StartsWith("core/", StringComparison.OrdinalIgnoreCase))
                .Select(file => file.Path.Substring("core/".Length));
            if (!PhysicalAssetHandles.TryDeleteRetiredFiles(retired, owned))
                report(T("原 Core 目录已隔离至 {0}.", retired));
        }

        /// <summary>Durably records incomplete verification before mutation, even under an inherit-only writable parent ACE.</summary>
        private void WriteCoreRepairMarker(string path)
        {
            var security = new FileSecurity();
            security.SetOwner(scope.OwnerSid);
            security.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { scope.OwnerSid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            using (var marker = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096,
                FileOptions.WriteThrough, security))
            {
                marker.WriteByte(1);
                marker.Flush(true);
            }
        }

        /// <summary>Bounds monotonic UI updates to ten per second, with completion emitted only on success.</summary>
        private void ReportProgress(double value)
        {
            value = Math.Max(reportedProgress, Math.Min(100, Math.Max(0, value)));
            if (value <= reportedProgress || value < 100 && reportedProgress >= 0 && progressInterval.ElapsedMilliseconds < 100) return;
            reportedProgress = value;
            progressInterval.Restart();
            progress(value);
        }

        /// <summary>Notifies each optional observer independently with a bounded nonnegative elapsed time.</summary>
        private void CompletePhase(string name, Stopwatch watch)
        {
            watch.Stop();
            var observers = PhaseCompleted;
            if (observers == null) return;
            var milliseconds = Math.Max(0, Math.Min(86400000L, watch.ElapsedMilliseconds));
            foreach (Action<string, long> observer in observers.GetInvocationList())
                try { observer(name, milliseconds); }
                catch (Exception) { }
        }

        /// <summary>Locates only this installation's flat sibling download cache.</summary>
        internal static string DownloadCachePath(string root)
        {
            return InstallationScope.DownloadCachePath(root);
        }

        /// <summary>Retains current archives and deletes only obsolete owned bins directly inside the protected sibling cache.</summary>
        private void PruneArchiveCache(string root, InstallManifest manifest)
        {
            var cache = DownloadCachePath(root);
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(cache)), Path.GetDirectoryName(root), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录."));
            CheckPlainAncestors(cache);
            ValidateProtectedDirectory(cache);
            var keep = new HashSet<string>((manifest.Archives ?? new InstallFile[0]).Select(file => file.Asset), StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(cache, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(path);
                if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-f0-9]{64}\.bin\z") || keep.Contains(name)) continue;
                CheckPlainAncestors(path);
                try { File.Delete(path); }
                catch (IOException error) { report(T("缓存清理未完成: {0}", error.Message)); }
            }
        }

        /// <summary>Restores a signed sibling backup after an unsuccessful startup health check.</summary>
        public void Rollback(string destination, string backup)
        {
            scope.DemandToken();
            using var profile = RetainProfile(destination);
            using var lease = AcquireInstallationLease(ValidateDestination(destination));
            var root = ValidateBackup(destination, backup, out var installed);
            EnsureStopped(root, installed);
            VerifyOwnedFiles(backup);
            var failed = Path.Combine(Path.GetDirectoryName(root), "." + Path.GetFileName(root) + ".install-" + Guid.NewGuid().ToString("N"));
            Directory.Move(root, failed);
            try { Directory.Move(backup, root); }
            catch { Directory.Move(failed, root); throw; }
            ClearJournal(root, backup);
            DeleteOwnedTree(failed, Path.GetDirectoryName(root));
            var manifest = InstallManifest.VerifyInstalled(File.ReadAllBytes(Path.Combine(root, Marker)),
                File.ReadAllText(Path.Combine(root, Signature)), publicKey);
            PruneArchiveCache(root, manifest);
            try
            {
                RegisterInstallation(root, manifest.Version);
            }
            catch (Exception error) { report(T("已恢复文件, 卸载登记未完成: {0}", error.Message)); }
        }

        /// <summary>Deletes only the retained signed backup after the new host confirms successful startup.</summary>
        public void CompleteUpdate(string destination, string backup)
        {
            scope.DemandToken();
            using var profile = RetainProfile(destination);
            using var lease = AcquireInstallationLease(ValidateDestination(destination));
            var root = ValidateBackup(destination, backup, out _);
            var manifest = InstallManifest.VerifyInstalled(File.ReadAllBytes(Path.Combine(root, Marker)),
                File.ReadAllText(Path.Combine(root, Signature)), publicKey);
            var phase = Stopwatch.StartNew();
            DeleteOwnedTree(backup, Path.GetDirectoryName(root));
            ClearJournal(root, backup);
            PruneArchiveCache(root, manifest);
            CompletePhase("old-tree-cleanup", phase);
        }

        /// <summary>Recovers the exact signed backup reference even if the worker exited before saving its user handoff.</summary>
        internal string FindRetainedBackup(string destination, string originalHash, string targetHash)
        {
            using var profile = RetainProfile(destination);
            var root = ValidateDestination(destination);
            var journal = ReadJournal(root);
            if (journal == null || !Directory.Exists(journal.Backup)) return null;
            if (journal.OriginalHash != originalHash || journal.TargetHash != targetHash)
                throw new InvalidDataException(T("保留备份不属于当前更新."));
            ValidateBackup(root, journal.Backup, out _);
            if (Hash(File.ReadAllBytes(Path.Combine(root, Marker))) != targetHash ||
                Hash(File.ReadAllBytes(Path.Combine(journal.Backup, Marker))) != originalHash)
                throw new InvalidDataException(T("保留备份与签名版本不匹配."));
            return journal.Backup;
        }

        /// <summary>Reads the bounded protected journal, accepting one validated legacy sibling during migration.</summary>
        private PromotionJournal ReadJournal(string root)
        {
            ValidateProtectedDirectory(Path.GetDirectoryName(root));
            var path = ExistingJournalPath(root);
            if (path == null) return null;
            if (IsProfileRoot(root)) scope.ValidateFile(path);
            CheckPlainAncestors(path);
            if (new FileInfo(path).Length > 4096) throw new InvalidDataException(T("更新记录过大."));
            var journal = Json.Read<PromotionJournal>(File.ReadAllBytes(path));
            if (journal == null || !string.Equals(journal.Root, root, StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(journal.Backup) ||
                !System.Text.RegularExpressions.Regex.IsMatch(journal.OriginalHash ?? "", @"\A[a-f0-9]{64}\z") ||
                !System.Text.RegularExpressions.Regex.IsMatch(journal.TargetHash ?? "", @"\A[a-f0-9]{64}\z"))
                throw new InvalidDataException(T("更新记录无效."));
            ValidateBackupName(root, journal.Backup);
            return journal;
        }

        /// <summary>Flushes backup identity inside the protected update store before the first directory rename.</summary>
        private static void WriteJournal(string root, PromotionJournal journal)
        {
            var path = JournalPath(root);
            if (IsProfileRoot(root)) InstallationScope.CurrentUser.CreateDirectory(Path.GetDirectoryName(path), false);
            if (ExistingJournalPath(root) != null)
                throw new InvalidDataException(T("上次更新尚未完成, 请先启动 FastGoTo 以恢复该次更新."));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var bytes = Json.Write(journal);
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        /// <summary>Removes a completed journal only when it names this exact transaction backup.</summary>
        private void ClearJournal(string root, string backup)
        {
            var journal = ReadJournal(root);
            if (journal != null && string.Equals(journal.Backup, backup, StringComparison.OrdinalIgnoreCase))
                File.Delete(ExistingJournalPath(root));
        }

        /// <summary>Lets a newly downloaded bootstrap restore a signed root lost between the two directory renames.</summary>
        private void RecoverMissingRoot(string root)
        {
            if (Directory.Exists(root)) return;
            var journal = ReadJournal(root);
            if (journal == null || !Directory.Exists(journal.Backup)) return;
            ValidateOwnedInstallation(journal.Backup);
            if (Hash(File.ReadAllBytes(Path.Combine(journal.Backup, Marker))) != journal.OriginalHash)
                throw new InvalidDataException(T("无法恢复上次安装: 备份版本不匹配."));
            VerifyOwnedFiles(journal.Backup);
            Directory.Move(journal.Backup, root);
            ClearJournal(root, journal.Backup);
        }

        /// <summary>Checks signed backup ownership and sizes, authenticating only the fixed executable entry points.</summary>
        private void VerifyOwnedFiles(string root)
        {
            var manifest = InstallManifest.VerifyInstalled(File.ReadAllBytes(Path.Combine(root, Marker)),
                File.ReadAllText(Path.Combine(root, Signature)), publicKey);
            foreach (var file in manifest.Files)
            {
                var path = FilePath(root, file.Path);
                CheckPlainAncestors(path);
                scope.ValidateFile(path);
                if (!InstallManifest.MatchesInstalled(path, file))
                    throw new InvalidDataException(T("备份文件校验失败: {0}", file.Path));
            }
        }

        /// <summary>Stores new profile journals inside the protected update root; other scopes keep their existing path.</summary>
        internal static string JournalPath(string root)
        {
            var parent = IsProfileRoot(root) ? InstallationScope.UpdateStateRoot(root,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) : Path.GetDirectoryName(root);
            return Path.Combine(parent, "." + Path.GetFileName(root) + ".update.json");
        }

        /// <summary>Names the original sibling journal only for a profile installation.</summary>
        internal static string LegacyJournalPath(string root)
        {
            return Path.Combine(Path.GetDirectoryName(root), "." + Path.GetFileName(root) + ".update.json");
        }

        /// <summary>Recognizes the fixed current-user profile installation path.</summary>
        private static bool IsProfileRoot(string root)
        {
            return string.Equals(Path.GetFullPath(root).TrimEnd('\\'), InstallationScope.CurrentUserRoot,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Retains the bounded profile path throughout a profile installation transaction.</summary>
        internal static IDisposable RetainProfile(string root, bool retiringInstallation = false)
        {
            if (!IsProfileRoot(root)) return null;
            try { return CoreDeployment.RetainCurrentUserInstallationProfile(retiringInstallation); }
            catch (InvalidDataException error) when (error.Data["FastGoTo.SetupWorkspace"] is string path)
            {
                throw ExplainWorkspaceFailure(path, error);
            }
        }

        /// <summary>Distinguishes an active or pending/update workspace from an idle folder the user can back up.</summary>
        private static InvalidDataException ExplainWorkspaceFailure(string path, InvalidDataException error)
        {
            return new InvalidDataException(Equals(error.Data["FastGoTo.SetupWorkspacePending"], true) ?
                T("更新尚待恢复，无法修复工作目录 {0}。请保留该目录并先恢复更新。", path) :
                T("无法修复安装工作目录 {0}。请关闭安装器和更新程序，确认没有待恢复的更新，再将该目录改名备份后重试。", path), error);
        }

        /// <summary>Rejects two journals and redirected paths instead of choosing an ambiguous recovery record.</summary>
        private static string ExistingJournalPath(string root)
        {
            var current = JournalPath(root);
            CheckPlainAncestors(current);
            var present = JournalFileExists(current) ? current : null;
            if (IsProfileRoot(root))
            {
                var legacy = LegacyJournalPath(root);
                CheckPlainAncestors(legacy);
                if (JournalFileExists(legacy))
                {
                    if (present != null) throw new InvalidDataException("Multiple installation update journals exist.");
                    present = legacy;
                }
            }
            return present;
        }

        /// <summary>Reports any validated-location journal entry, rejecting ambiguous or squatted entries.</summary>
        internal static bool HasJournalEntry(string root)
        {
            return ExistingJournalPath(root) != null;
        }

        /// <summary>Rejects a squatted directory or redirected entry instead of mistaking it for an absent journal.</summary>
        private static bool JournalFileExists(string path)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException("Installation update journal is not a regular file.");
                return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Hashes signed inventory bytes for the protected promotion journal.</summary>
        private static string Hash(byte[] bytes)
        {
            using (var hash = System.Security.Cryptography.SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Limits transaction cleanup to the exact protected sibling backup naming scheme.</summary>
        private string ValidateBackup(string destination, string backup, out InstallManifest installed)
        {
            var root = ValidateDestination(destination);
            var parent = Path.GetDirectoryName(root);
            ValidateProtectedDirectory(parent);
            ValidateBackupName(root, backup);
            installed = ValidateOwnedInstallation(root);
            ValidateOwnedInstallation(backup);
            return root;
        }

        /// <summary>Checks backup identity without requiring either directory to have been promoted yet.</summary>
        private static void ValidateBackupName(string root, string backup)
        {
            var parent = Path.GetDirectoryName(root);
            var prefix = "." + Path.GetFileName(root) + ".install-";
            var name = Path.GetFileName(backup);
            if (backup == null || !Path.IsPathRooted(backup) ||
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(backup)), parent, StringComparison.OrdinalIgnoreCase) ||
                !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(".previous", StringComparison.Ordinal) ||
                name.Length != prefix.Length + 32 + ".previous".Length ||
                !System.Text.RegularExpressions.Regex.IsMatch(name.Substring(prefix.Length, 32), @"\A[a-f0-9]{32}\z"))
                throw new InvalidDataException(T("更新备份路径无效."));
        }

        /// <summary>Runs only the signed installed Host's fixed normal-user maintenance action before static uninstall.</summary>
        internal void ClearUserData(string destination)
        {
            InstallationScope.CurrentUser.DemandToken();
            using var profile = RetainProfile(destination, retiringInstallation: true);
            var root = ValidateDestination(destination);
            ValidateOwnedInstallation(root);
            var manifest = InstallManifest.VerifyInstalled(File.ReadAllBytes(Path.Combine(root, Marker)),
                File.ReadAllText(Path.Combine(root, Signature)), publicKey);
            var host = Path.Combine(root, "FastGoTo.exe");
            scope.ValidateFile(host);
            var entry = manifest.Files.Single(item => item.Path.Equals("FastGoTo.exe", StringComparison.OrdinalIgnoreCase));
            if (!InstallManifest.Matches(host, entry)) throw new InvalidDataException(T("数据清理程序校验失败."));
            using (var current = Process.GetCurrentProcess())
            using (var child = Process.Start(new ProcessStartInfo(host, "--uninstall-user-data " + current.Id + " " +
                current.StartTime.ToUniversalTime().Ticks) { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = root }))
            {
                if (child == null) throw new IOException(T("数据清理未完成, 部分数据或设置可能已清除. 程序尚未卸载, 可以重试或取消清理选项."));
                child.WaitForExit();
                if (child.ExitCode == 5)
                    throw new IOException(T("请先退出当前用户的 FastGoTo 及其 Node/Python 服务后再清理共享数据."));
                if (child.ExitCode == 6)
                    throw new IOException(T("另一个安装范围仍在使用共享数据. 请先保留数据卸载另一安装, 再清理最后一个安装."));
                if (child.ExitCode == 8)
                    throw new IOException(T("无法确认共享数据目录可以安全清理。可取消勾选“删除应用数据和设置”，保留数据并继续卸载。"));
                if (child.ExitCode != 0)
                    throw new IOException(T("数据清理未完成, 部分数据或设置可能已清除. 程序尚未卸载, 可以重试或取消清理选项."));
            }
        }

        /// <summary>Removes only a signed installer-owned static tree; protected per-user stores are preserved.</summary>
        public void Uninstall(string destination)
        {
            RetiredInstallationPath = null;
            reportedProgress = -1;
            progressInterval.Restart();
            scope.DemandToken();
            using var profile = RetainProfile(destination, retiringInstallation: true);
            var root = ValidateDestination(destination);
            using var lease = AcquireInstallationLease(root);
            ValidateProtectedDirectory(Path.GetDirectoryName(root));
            var unfinished = ReadJournal(root);
            if (unfinished != null && Directory.Exists(unfinished.Backup))
                throw new InvalidDataException(T("上次更新尚未完成, 请先启动 FastGoTo 以恢复该次更新."));
            if (typeof(InstallerEngine).Assembly.Location.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(T("卸载程序必须从临时副本运行."));
            var retirementScope = scope;
            if (retirementScope.IsCurrentUser && RequiresInstallationRetirement(root))
                UninstallRetiredInstallation(root, retirementScope);
            else
            {
                var quarantineCore = retirementScope.IsCurrentUser && RequiresCoreQuarantine(root);
                var installed = ValidateOwnedInstallation(root, retirementScope.IsCurrentUser ? (bool?)quarantineCore : null);
                EnsureStopped(root, installed);
                ReportProgress(35);
                var retiredCore = quarantineCore ? RetireCore(root) : null;
                DeleteOwnedTree(root, Path.GetDirectoryName(root));
                if (retiredCore != null) CleanupRetiredCore(retiredCore, installed);
            }
            ReportProgress(85);
            ScriptPackageAssociation.Unregister(root);
            var hive = scope.IsCurrentUser ? Registry.CurrentUser : Registry.LocalMachine;
            var registration = scope.IsCurrentUser ? UninstallKey + ".CurrentUser" : UninstallKey;
            using (var key = hive.OpenSubKey(registration))
            {
                if (string.Equals(key?.GetValue("InstallLocation") as string, root, StringComparison.OrdinalIgnoreCase))
                {
                    key.Close();
                    hive.DeleteSubKeyTree(registration, false);
                    RemoveOwnedShortcut(ShortcutPath(), root);
                    if (scope.IsCurrentUser) RemoveOwnedShortcut(LegacyUserShortcutPath(), root);
                }
            }
            if (scope.IsCurrentUser)
                using (var startup = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    if (string.Equals(startup?.GetValue("FastGoTo") as string,
                        "\"" + Path.Combine(root, "FastGoTo.exe") + "\" -autorun", StringComparison.OrdinalIgnoreCase))
                        startup.DeleteValue("FastGoTo", false);
            ReportProgress(100);
            report(T("卸载完成, 已保留当前用户的数据和设置."));
        }

        /// <summary>Allows detaching only an exact current-user root rejected for extra writers.</summary>
        private bool RequiresInstallationRetirement(string root)
        {
            try { ValidateProtectedDirectory(root); return false; }
            catch (Exception error) when (error is InvalidDataException || error is CoreDeploymentException)
            {
                var issue = InstallationPathIssue.FromException(error, root);
                if (issue?.Code == "PATH_WRITERS_REJECTED" &&
                    string.Equals(issue.GetAbsoluteDirectory(), root, StringComparison.OrdinalIgnoreCase)) return true;
                throw;
            }
        }

        /// <summary>Detaches the authenticated installation and removes only signed paths with physical handles.</summary>
        private void UninstallRetiredInstallation(string root, InstallationScope retirementScope)
        {
            using var directory = RetainOwnedDirectoryForRetirement(root, retirementScope);
            var manifest = ReadRetiredInstallationManifest(root, publicKey);
            EnsureStopped(root, manifest);
            var retired = root + ".previous-" + Guid.NewGuid().ToString("N");
            ReportProgress(35);
            CoreDeployment.RenameRetainedDirectory(directory, retired);
            CleanupRetiredInstallation(retired, manifest, directory);
        }

        /// <summary>Removes authenticated names from a physically detached tree and reports what remains.</summary>
        private void CleanupRetiredInstallation(string retired, InstallManifest manifest,
            Microsoft.Win32.SafeHandles.SafeFileHandle directory)
        {
            var owned = manifest.Files.Select(file => file.Path).Concat(new[] { Marker, Signature, "FastGoToSetup.exe" });
            if (!PhysicalAssetHandles.TryDeleteRetiredFiles(retired, owned, directory))
                RetiredInstallationPath = retired;
        }

        /// <summary>Pins the exact directory and confirms its ownership before using its handle to move it.</summary>
        private static Microsoft.Win32.SafeHandles.SafeFileHandle RetainOwnedDirectoryForRetirement(string root, InstallationScope scope)
        {
            var directory = PhysicalAssetHandles.OpenDirectory(root, 0x10080, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            try
            {
                if (directory.IsInvalid)
                    throw InstallationPathIssue.AtDirectory(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()), root);
                PhysicalAssetHandles.ValidateHandle(directory, root, true);
                var owner = Directory.GetAccessControl(root, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                if (!scope.OwnerSid.Equals(owner))
                    throw InstallationPathIssue.AtDirectory(new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录.")),
                        root, "PATH_OWNER_REJECTED");
                scope.ValidateWorkspaceReplacementRights(root);
                return directory;
            }
            catch { directory.Dispose(); throw; }
        }

        /// <summary>Authenticates the signed installation identity using only its two pinned regular files.</summary>
        private static InstallManifest ReadRetiredInstallationManifest(string root, string publicKey, bool replacing = false)
        {
            using var marker = OpenUninstallInventoryFile(Path.Combine(root, Marker), InstallManifest.MaximumBytes);
            using var signature = OpenUninstallInventoryFile(Path.Combine(root, Signature), 2048);
            using var signatureReader = new StreamReader(signature);
            using var markerReader = new BinaryReader(marker);
            var bytes = markerReader.ReadBytes((int)marker.Length);
            var encodedSignature = signatureReader.ReadToEnd();
            return replacing ? InstallManifest.VerifyInstalledForReplacement(bytes, encodedSignature, publicKey, root) :
                InstallManifest.VerifyInstalled(bytes, encodedSignature, publicKey);
        }

        /// <summary>Authenticates the exact installed Setup copy against the signed updater before copying it out of a rejected tree.</summary>
        internal static FileStream OpenVerifiedUninstallBootstrap(string root, string publicKey)
        {
            using var directory = RetainOwnedDirectoryForRetirement(root, InstallationScope.CurrentUser);
            var manifest = ReadRetiredInstallationManifest(root, publicKey, replacing: true);
            var updater = manifest.Files.Single(file => string.Equals(file.Path, "FastGoToUpdater.exe", StringComparison.OrdinalIgnoreCase));
            var setup = Path.Combine(root, "FastGoToSetup.exe");
            var image = OpenUninstallInventoryFile(setup, 64 * 1024 * 1024);
            try
            {
                if (image.Length != updater.Size || InstallerConsentPipe.Hash(image) != updater.Sha256)
                    throw new InstallManifest.ExistingInstallationManifestException(root);
                image.Position = 0;
                return image;
            }
            catch { image.Dispose(); throw; }
        }

        /// <summary>Opens an exact bounded file without following a link or allowing concurrent writes.</summary>
        private static FileStream OpenUninstallInventoryFile(string path, int maxBytes)
        {
            var handle = PhysicalAssetHandles.OpenDirectory(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            try
            {
                if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                PhysicalAssetHandles.ValidateHandle(handle, path, false);
                var file = new FileStream(handle, FileAccess.Read);
                if (file.Length > 0 && file.Length <= maxBytes) return file;
                file.Dispose();
                throw new InvalidDataException(T("不支持的安装清单."));
            }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Serializes every installation mutation, including recovery, across bootstrap and update workers.</summary>
        private FileStream AcquireInstallationLease(string root, bool repairWorkspace = true)
        {
            return AcquireInstallationLease(root, out _, repairWorkspace);
        }

        /// <summary>Retains the installer lock and reports an optional detached cache for signed recovery.</summary>
        private FileStream AcquireInstallationLease(string root, out string retiredCache, bool repairWorkspace = true)
        {
            var cache = DownloadCachePath(root);
            retiredCache = repairWorkspace && IsProfileRoot(root) ?
                PrepareProfileDownloadCache(cache, JournalPath(root), LegacyJournalPath(root)) : null;
            CreateProtectedDirectory(cache, false);
            CheckPlainTree(cache);
            var path = Path.Combine(cache, "installer.lock");
            var lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try { PhysicalAssetHandles.ValidateHandle(lease.SafeFileHandle, path, false); return lease; }
            catch { lease.Dispose(); throw; }
        }

        /// <summary>Recovers only an idle download cache, preserving a pending install's rollback inputs.</summary>
        internal static string PrepareProfileDownloadCache(string cache, string journal, string legacyJournal)
        {
            try
            {
                return CoreDeployment.RepairUnusedInstallationWorkspace(cache, "installer.lock",
                    () => CoreDeployment.DemandNoPendingInstallationUpdate(journal, legacyJournal),
                    requireProtectedDacl: false);
            }
            catch (InvalidDataException error) when (error.Data["FastGoTo.SetupWorkspace"] is string path)
            {
                throw ExplainWorkspaceFailure(path, error);
            }
        }

        /// <summary>Authenticates the old inventory and refuses to delete untracked local files.</summary>
        private InstallManifest ValidateOwnedInstallation(string root, bool? quarantineCore = null, bool allowPendingCoreRepair = false,
            bool replacing = false)
        {
            ValidateProtectedDirectory(root);
            if (!quarantineCore.HasValue && RequiresCoreQuarantine(root))
                throw new InvalidDataException(T("请使用可信的 FastGoTo 安装程序修复 Core 权限."));
            var marker = Path.Combine(root, Marker);
            CheckPlainAncestors(marker);
            CheckPlainAncestors(Path.Combine(root, Signature));
            if (!File.Exists(marker) || new FileInfo(marker).Length > InstallManifest.MaximumBytes ||
                !File.Exists(Path.Combine(root, Signature)) || new FileInfo(Path.Combine(root, Signature)).Length > 2048)
                throw new InvalidDataException(T("目标目录已有文件, 但不是此安装器管理的安装目录. 请使用独立的新目录."));
            var bytes = File.ReadAllBytes(marker);
            var signature = File.ReadAllText(Path.Combine(root, Signature));
            var old = replacing ? InstallManifest.VerifyInstalledForReplacement(bytes, signature, publicKey, root) :
                InstallManifest.VerifyInstalled(bytes, signature, publicKey);
            var owned = new HashSet<string>(old.Files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
            if (allowPendingCoreRepair) owned.Add(InstallationScope.CoreRepairPendingName);
            owned.UnionWith(NotoFontPackage.ManagedRelativeFiles);
            owned.UnionWith(JapaneseSearchPackage.ManagedRelativeFiles(old));
            foreach (var path in new[] { Marker, Signature, "FastGoToSetup.exe", "FastGoToSetup.sources.json" }) owned.Add(path);
            ValidateOwnedEntries(root, root, owned, quarantineCore == true ? Path.Combine(root, "core") : null);
            return old;
        }

        /// <summary>Detects rejected permissions on the concrete active Core directory after validating its install root.</summary>
        private bool RequiresCoreQuarantine(string root)
        {
            var core = Path.Combine(root, "core");
            FileAttributes attributes;
            try { attributes = File.GetAttributes(core); }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new InvalidDataException(T("安装目录包含重定向路径: {0}", core));
            try
            {
                ValidateProtectedDirectory(core);
                if (scope.IsCurrentUser) ValidateCoreDescendants(core);
                return false;
            }
            catch (InvalidDataException) { return true; }
            catch (CoreDeploymentException error) when (error.Code == "CORE_DIRECTORY_ACL_REJECTED") { return true; }
        }

        /// <summary>Checks children of a validated Core directory and stops before entering any rejected subtree.</summary>
        private void ValidateCoreDescendants(string directory)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException(T("安装目录包含重定向路径: {0}", path));
                if ((attributes & FileAttributes.Directory) == 0) scope.ValidateFileEntry(path);
                else
                {
                    scope.ValidateDirectoryEntry(path, false);
                    ValidateCoreDescendants(path);
                }
            }
        }

        /// <summary>Checks signed file ownership and plain directories without entering a Core selected for opaque quarantine.</summary>
        private static void ValidateOwnedEntries(string root, string directory, HashSet<string> owned, string excludedCore)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (string.Equals(path, excludedCore, StringComparison.OrdinalIgnoreCase)) continue;
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException(T("安装目录包含重定向路径: {0}", path));
                if ((attributes & FileAttributes.Directory) != 0) ValidateOwnedEntries(root, path, owned, excludedCore);
                else if (!owned.Contains(path.Substring(root.Length + 1).Replace('\\', '/')) && !RemoveEmptyLegacyLog(root, path))
                    throw new InvalidDataException(T("安装目录含有额外文件, 请先移走后重试: {0}", path));
            }
        }

        /// <summary>Removes only the original empty log4net artifact while exclusively holding its physical file handle.</summary>
        private static bool RemoveEmptyLegacyLog(string root, string path)
        {
            if (!string.Equals(Path.GetDirectoryName(path), root, StringComparison.OrdinalIgnoreCase)) return false;
            var name = Path.GetFileName(path);
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A\(null\)[0-9]{4}-[0-9]{2}-[0-9]{2}\.log\z")) return false;
            DateTime date;
            if (!DateTime.TryParseExact(name.Substring(6, 10), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out date)) return false;
            using (var handle = OpenLegacyLog(path, 0x00010081, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (handle.IsInvalid) return false;
                LegacyFileInformation info;
                if (!GetLegacyFileInformation(handle, out info) || (info.Attributes & 0x410) != 0 || info.Links != 1 ||
                    info.SizeHigh != 0 || info.SizeLow != 3) return false;
                var streams = new byte[64];
                if (!GetLegacyStreamInformation(handle, 7, streams, (uint)streams.Length) ||
                    BitConverter.ToUInt32(streams, 0) != 0 || BitConverter.ToUInt32(streams, 4) != 14 ||
                    Encoding.Unicode.GetString(streams, 24, 14) != "::$DATA") return false;
                using (var file = new FileStream(handle, FileAccess.Read))
                {
                    if (file.ReadByte() != 0xef || file.ReadByte() != 0xbb || file.ReadByte() != 0xbf || file.ReadByte() != -1)
                        return false;
                    var disposition = Marshal.AllocHGlobal(4);
                    try
                    {
                        Marshal.WriteInt32(disposition, 1);
                        if (!SetLegacyFileInformation(handle, 4, disposition, 4))
                            throw new IOException("Could not remove the empty legacy log.");
                    }
                    finally { Marshal.FreeHGlobal(disposition); }
                }
            }
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LegacyFileInformation
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenLegacyLog(string path, uint access, uint share,
            IntPtr security, uint creation, uint flags, IntPtr template);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
        private static extern bool GetLegacyFileInformation(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out LegacyFileInformation info);

        [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        private static extern bool GetLegacyStreamInformation(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int info, byte[] buffer, uint length);

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool SetLegacyFileInformation(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint info, IntPtr buffer, uint length);

        /// <summary>Preserves the optional Japanese package only when its prior signed seed is complete.</summary>
        private static bool HasInstalledJapaneseSeed(string root, InstallManifest old)
        {
            if (old.JapaneseSearch == null) return false;
            foreach (var relative in JapaneseSearchPackage.ManagedRelativeFiles(old))
            {
                var path = FilePath(root, relative);
                if (InstallManifest.Matches(path, old.JapaneseSearch.Archive)) return true;
            }
            return false;
        }

        /// <summary>Maps the pre-elevation locale through the installer's fixed supported locale set.</summary>
        private static string NormalizeEffectiveLocale(string locale)
        {
            var normalized = InstallerText.NormalizeLocale(locale);
            return new[] { "en", "zh-CN", "zh-TW", "ja", "es", "de", "fr" }.Contains(normalized, StringComparer.Ordinal)
                ? normalized : "en";
        }

        /// <summary>Rejects an application tree that a non-elevated identity could replace or change permissions on.</summary>
        private void ValidateProtectedDirectory(string path)
        {
            scope.ValidateDirectory(path);
        }

        /// <summary>Checks a directory's actual owner and effective write grants without treating child creation as replacement.</summary>
        internal static void ValidateProtectedDirectoryAccess(DirectorySecurity acl, string path, bool allowSiblingDirectories = false)
        {
            InstallationScope.ValidateAccess(acl, path, allowSiblingDirectories);
        }

        /// <summary>Reuses the Broker's exact asset checks and grants only the fixed Core AppContainer SID.</summary>
        private static void ProvisionCore(string stage)
        {
            var core = Path.Combine(stage, "core");
            try { CoreDeployment.Prepare(core); }
            finally { CoreDeployment.Release(); }
            IntPtr pointer;
            var error = DeriveAppContainerSidFromAppContainerName("FastGoTo.Core", out pointer);
            if (error != 0) Marshal.ThrowExceptionForHR(error);
            try
            {
                var sid = new SecurityIdentifier(pointer);
                var acl = Directory.GetAccessControl(stage);
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
                Directory.SetAccessControl(stage, acl);
                SecureAssets.GrantReadOnly(core, sid);
            }
            finally { FreeSid(pointer); }
        }

        /// <summary>Creates an administrator-owned tree without broad write or broad AppContainer grants.</summary>
        private void CreateProtectedDirectory(string path, bool readable)
        {
            scope.CreateDirectory(path, readable);
        }

        /// <summary>Reports the running image only when its path belongs to the authenticated installation inventory.</summary>
        private static void EnsureStopped(string root, InstallManifest installed)
        {
            var prefix = root + Path.DirectorySeparatorChar;
            var candidates = new[] { ("FastGoTo", InstallationProcessKind.Host), ("FastGoToCore", InstallationProcessKind.Core),
                ("fastHelper", InstallationProcessKind.Helper), ("node", InstallationProcessKind.Node),
                ("python", InstallationProcessKind.Python), ("pythonw", InstallationProcessKind.PythonWindowless) };
            foreach (var (name, kind) in candidates)
            {
                var python = kind == InstallationProcessKind.Python || kind == InstallationProcessKind.PythonWindowless;
                foreach (var process in Process.GetProcessesByName(name))
                    using (process)
                    {
                        string path;
                        try { path = ReadProcessImage(process.Id); }
                        catch (Exception error) when ((kind == InstallationProcessKind.Node || python) &&
                            (error is System.ComponentModel.Win32Exception || error is InvalidOperationException)) { continue; }
                        if (path == null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        var relative = path.Substring(prefix.Length).Replace(Path.DirectorySeparatorChar, '/');
                        if (string.Equals(Path.GetFileName(path), name + ".exe", StringComparison.OrdinalIgnoreCase) &&
                            installed?.Files.Any(file => string.Equals(file.Path, relative, StringComparison.OrdinalIgnoreCase)) == true)
                            throw new InstallationProcessRunningException(kind, process.Id);
                        // Preserve the existing block for unknown in-tree images, without attributing them to FastGoTo.
                        if (!python)
                            throw new InstallationProcessRunningException(InstallationProcessKind.Unknown, 0);
                    }
            }
        }

        internal enum InstallationProcessKind { Unknown, Host, Core, Helper, Node, Python, PythonWindowless }

        /// <summary>Translates verified process and path failures with localized recovery instructions.</summary>
        internal static string OperationFailure(Exception error, string directory, string locale, out bool hasPathGuidance)
        {
            hasPathGuidance = false;
            if (error is InstallationProcessRunningException process)
                return ProcessBlockingMessage(process.Kind, process.ProcessId, locale);
            var issue = InstallationPathIssue.FromException(error, directory);
            if (issue?.Code == "PATH_IN_USE")
                return ProcessBlockingMessage(InstallationProcessKind.Unknown, 0, locale);
            var actualDirectory = issue?.GetAbsoluteDirectory();
            if (actualDirectory == null) return error.Message;

            hasPathGuidance = true;
            var step = Equals(error.Data[CoreProvisionFailure], true) ? "core-configure" : "installed-root";
            return string.Join(Environment.NewLine,
                Format("阶段：{0}", locale, InstallationPathIssue.StepName(step, locale)),
                Format("目录：{0}", locale, actualDirectory),
                Format("错误码：{0}", locale, issue.Code), issue.Reason(locale), issue.Guidance(locale));
        }

        /// <summary>Names the verified process and guides the user to the matching Task Manager entry.</summary>
        private static string ProcessBlockingMessage(InstallationProcessKind kind, int processId, string locale)
        {
            if (kind == InstallationProcessKind.Host)
                return Format("FastGoTo 仍在运行（PID {0}）。请先退出 FastGoTo，再重试。", locale, processId);
            string executable;
            switch (kind)
            {
                case InstallationProcessKind.Core: executable = "FastGoToCore.exe"; break;
                case InstallationProcessKind.Helper: executable = "fastHelper.exe"; break;
                case InstallationProcessKind.Node: executable = "Node.js (node.exe)"; break;
                case InstallationProcessKind.Python: executable = "Python (python.exe)"; break;
                case InstallationProcessKind.PythonWindowless: executable = "Python (pythonw.exe)"; break;
                default:
                    return Translate("这个目录或其中的文件正在被占用。", locale) + " " +
                        Translate("请退出 FastGoTo，关闭其后台 Node.js 或 Python 服务以及其他安装或更新窗口，再重试。", locale);
            }
            return Format("FastGoTo 的后台进程仍在运行（{0}，PID {1}）。请在 Windows 任务管理器的“详细信息”页核对进程名称和 PID，关闭该进程后重试。",
                locale, executable, processId);
        }

        /// <summary>Contains only a fixed process kind and a positive Windows PID for an identified blocker.</summary>
        internal sealed class InstallationProcessRunningException : IOException
        {
            internal InstallationProcessKind Kind { get; }
            internal int ProcessId { get; }

            internal InstallationProcessRunningException(InstallationProcessKind kind, int processId)
                : base(ProcessBlockingMessage(kind, processId, Locale))
            {
                Kind = kind;
                ProcessId = processId;
            }
        }

        /// <summary>Repeats only the read-only process scan when Windows cannot resolve a process image.</summary>
        internal static async Task RecheckInstallProcessIdentityAsync(string root, Action<string> check, InstallTiming timing, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            // The caller holds the installation lease. A missing target has no existing program files to replace.
            // Do not use Directory.Exists: it also returns false for some permission errors.
            try { File.GetAttributes(root); }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }

            try { check(root); }
            catch (ProcessIdentityUnavailableException first)
            {
                timing.ProcessIdentityRetries++;
                timing.ProcessIdentityError = first.NativeErrorCode;
                await Task.Delay(TimeSpan.FromSeconds(1), cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                try { check(root); }
                catch (ProcessIdentityUnavailableException last)
                {
                    timing.ProcessIdentityError = last.NativeErrorCode;
                    throw;
                }
            }
        }

        /// <summary>Distinguishes a failed process-image query from a known running installation.</summary>
        internal sealed class ProcessIdentityUnavailableException : System.ComponentModel.Win32Exception
        {
            internal ProcessIdentityUnavailableException(int error) : base(error,
                T("无法确认 FastGoTo 相关进程是否已退出。请先关闭仍在运行的 FastGoTo。Windows 错误码：{0}。", error)) { }
        }

        /// <summary>Reads a process image without requiring memory-read access to another ordinary user's process.</summary>
        private static string ReadProcessImage(int processId)
        {
            var handle = OpenProcess(0x1000, false, processId);
            if (handle == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 87 || error == 1168) return null;
                throw new ProcessIdentityUnavailableException(error);
            }
            try
            {
                var path = new StringBuilder(32768);
                var size = path.Capacity;
                if (!QueryFullProcessImageName(handle, 0, path, ref size))
                    throw new ProcessIdentityUnavailableException(Marshal.GetLastWin32Error());
                return Path.GetFullPath(path.ToString());
            }
            finally { CloseHandle(handle); }
        }

        /// <summary>Requires a local non-root path short enough for all validated package files.</summary>
        private string ValidateDestination(string destination)
        {
            scope.DemandRoot(destination);
            if (string.IsNullOrWhiteSpace(destination) || !Path.IsPathRooted(destination))
                throw new InvalidDataException(T("安装目录必须是本地绝对路径."));
            var root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar);
            if (!scope.IsCurrentUser) Program.DemandConfiguredScope(scope, root);
            if (root.StartsWith(@"\\") || root.Length > 70 || root == Path.GetPathRoot(root).TrimEnd('\\') ||
                !Directory.Exists(Path.GetDirectoryName(root)) || File.Exists(root))
                throw new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录."));
            CheckPlainAncestors(root);
            return root;
        }

        /// <summary>Combines only already-validated manifest paths beneath the installation root.</summary>
        private static string FilePath(string root, string relative)
        {
            return Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        /// <summary>Rejects redirected path components before reading, moving, or deleting them.</summary>
        internal static void CheckPlainAncestors(string path)
        {
            for (var item = new DirectoryInfo(Path.GetFullPath(path)); item != null; item = item.Parent)
                if ((Directory.Exists(item.FullName) || File.Exists(item.FullName)) &&
                    (File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException(T("安装路径不能经过符号链接或目录联接."));
        }

        /// <summary>Copies one signed regular file into staging and verifies its resulting bytes.</summary>
        private static void CopyToStage(string source, string stage, InstallFile file, Action<long> copied)
        {
            var target = FilePath(stage, file.Path);
            CheckPlainAncestors(source);
            CheckPlainAncestors(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(source, target);
            if (!InstallManifest.Matches(target, file))
                throw new InvalidDataException(T("暂存文件校验失败: {0}", file.Path));
            copied(file.Size + ZipPayload.ProgressFileWeight);
        }

        /// <summary>Checks every subtree before a recursive operation; junctions are never followed.</summary>
        private static void CheckPlainTree(string root)
        {
            CheckPlainAncestors(root);
            foreach (var path in Directory.GetFileSystemEntries(root))
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException(T("安装目录包含重定向路径: {0}", path));
                if (Directory.Exists(path)) CheckPlainTree(path);
            }
        }

        /// <summary>Deletes a preflighted owned tree only after verifying its immediate parent boundary.</summary>
        private static void DeleteOwnedTree(string root, string parent)
        {
            if (!string.Equals(Path.GetDirectoryName(Path.GetFullPath(root)), Path.GetFullPath(parent), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(T("拒绝清理安装目录之外的路径."));
            CheckPlainTree(root);
            Directory.Delete(root, true);
        }

        private const string MainShortcutArguments = "--open main";

        /// <summary>Registers the installed uninstaller and an explicit Start Menu launch.</summary>
        private void RegisterInstallation(string root, string version)
        {
            var executable = Path.Combine(root, "FastGoTo.exe");
            var hive = scope.IsCurrentUser ? Registry.CurrentUser : Registry.LocalMachine;
            using (var key = hive.CreateSubKey(scope.IsCurrentUser ? UninstallKey + ".CurrentUser" : UninstallKey))
            {
                key.SetValue("DisplayName", "FastGoTo");
                key.SetValue("DisplayVersion", version);
                key.SetValue("InstallLocation", root);
                key.SetValue("DisplayIcon", executable);
                key.SetValue("UninstallString", "\"" + Path.Combine(root, "FastGoToSetup.exe") + "\" --uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            ScriptPackageAssociation.Register(root);
            var shellType = Type.GetTypeFromProgID("WScript.Shell", true);
            var shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                var path = ShortcutPath();
                CheckPlainAncestors(path);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                var type = shortcut.GetType();
                if (File.Exists(path) && !string.Equals(type.InvokeMember("TargetPath", BindingFlags.GetProperty,
                    null, shortcut, null) as string, executable, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(T("开始菜单中已有指向其他位置的 FastGoTo 快捷方式, 请先移走后重试."));
                type.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { executable });
                type.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { root });
                if (string.IsNullOrEmpty(type.InvokeMember("Arguments", BindingFlags.GetProperty, null, shortcut, null) as string))
                    type.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { MainShortcutArguments });
                type.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            finally
            {
                if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
            if (scope.IsCurrentUser) RemoveOwnedShortcut(LegacyUserShortcutPath(), root);
        }

        /// <summary>Uses the product name in the selected scope's Start Menu folder.</summary>
        private string ShortcutPath()
        {
            return Path.Combine(Environment.GetFolderPath(scope.IsCurrentUser ? Environment.SpecialFolder.Programs :
                Environment.SpecialFolder.CommonPrograms), "FastGoTo.lnk");
        }

        /// <summary>Locates the old user-scope display name for migration and uninstall cleanup.</summary>
        private static string LegacyUserShortcutPath()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "FastGoTo (current user).lnk");
        }

        /// <summary>Removes only a shortcut still targeting this installation with default or legacy arguments.</summary>
        private static void RemoveOwnedShortcut(string path, string root)
        {
            if (!File.Exists(path)) return;
            CheckPlainAncestors(path);
            var shellType = Type.GetTypeFromProgID("WScript.Shell", true);
            var shell = Activator.CreateInstance(shellType);
            object shortcut = null;
            try
            {
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                var type = shortcut.GetType();
                var arguments = type.InvokeMember("Arguments", BindingFlags.GetProperty, null, shortcut, null) as string;
                if (string.Equals(type.InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string,
                    Path.Combine(root, "FastGoTo.exe"), StringComparison.OrdinalIgnoreCase) &&
                    (string.IsNullOrEmpty(arguments) || arguments == MainShortcutArguments))
                    File.Delete(path);
            }
            finally
            {
                if (shortcut != null) Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
        }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
        private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

        [DllImport("advapi32.dll")]
        private static extern IntPtr FreeSid(IntPtr sid);

        /// <summary>Opens only bounded process-identity query access.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        /// <summary>Reads the actual executable path from the opened process object.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder path, ref int size);

        /// <summary>Releases a query-only process handle.</summary>
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
