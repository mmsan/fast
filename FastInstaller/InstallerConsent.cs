using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using static FastInstaller.InstallerText;
using InstallationProcessKind = FastInstaller.InstallerEngine.InstallationProcessKind;
using InstallationProcessRunningException = FastInstaller.InstallerEngine.InstallationProcessRunningException;

namespace FastInstaller
{
    /// <summary>Keeps the decision in the initiating Setup process until the exact installation succeeds.</summary>
    internal static class InstallerConsent
    {
        private const string HostCommand = "--record-setup-consent";
        private const string MachineCommand = "--install-machine-plan";
        private const int MachineExistingManifestRejected = 4;
        private const int MachineInstallBlocked = 5;
        private const int MachineBlockedFrame = -2;
        private static string MachineTarget => InstallationScope.MachineRoot;

        [DataContract]
        private sealed class ConsentTiming
        {
            private readonly Stopwatch watch = Stopwatch.StartNew();
            [DataMember(Name = "schema")] public int Schema = 1;
            [DataMember(Name = "startedUtc")] public string StartedUtc = DateTime.UtcNow.ToString("o");
            [DataMember(Name = "completedUtc")] public string CompletedUtc;
            [DataMember(Name = "stage")] public string Stage = "authorize-setup";
            [DataMember(Name = "outcome")] public string Outcome = "failed";
            [DataMember(Name = "totalMs")] public long TotalMs;
            [DataMember(Name = "childExitCode", EmitDefaultValue = false)] public int? ChildExitCode;
            [DataMember(Name = "failureCode", EmitDefaultValue = false)] public string FailureCode;
            [DataMember(Name = "completedStageMs")] public Dictionary<string, long> CompletedStageMs = new Dictionary<string, long>();

            /// <summary>Records the previous stage's completion time relative to the save attempt.</summary>
            internal void Next(string stage)
            {
                CompletedStageMs.Add(Stage, Math.Min(86400000L, watch.ElapsedMilliseconds));
                Stage = stage;
            }

            /// <summary>Finishes the report without persisting receipt data or exception text.</summary>
            internal void Finish(string target)
            {
                CompletedUtc = DateTime.UtcNow.ToString("o");
                TotalMs = Math.Min(86400000L, watch.ElapsedMilliseconds);
                try { InstallerEngine.WriteConsentTiming(target, Json.Write(this)); }
                catch (Exception) { } // Diagnostic storage is best effort and cannot change the consent result.
            }
        }

        /// <summary>Shows Setup consent for a new installation or a higher signed consent generation.</summary>
        internal static bool RequiresAgreement(string target, ReleaseDownload release, string publicKey)
        {
            var legal = release.Manifest.Legal;
            if (legal == null) return false;
            if (!File.Exists(Path.Combine(target, "FastGoTo.install.json"))) return true;
            try
            {
                var previous = ReadInstalled(target, publicKey, out _, replacing: true);
                return previous.Legal == null || previous.Legal.Generation < legal.Generation ||
                    legal.Regions != null && previous.Legal.Regions == null;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is System.Runtime.Serialization.SerializationException || error is System.Security.Cryptography.CryptographicException ||
                RequiresAgreementAfterAclFailure(error, target))
            {
                return true;
            }
        }

        /// <summary>Prompts again when an exact current-user installation fails the writer policy.</summary>
        private static bool RequiresAgreementAfterAclFailure(Exception error, string target)
        {
            var issue = InstallationPathIssue.FromException(error);
            return issue?.Code == "PATH_WRITERS_REJECTED" && InstallationScope.FromRoot(target).IsCurrentUser &&
                string.Equals(issue.GetAbsoluteDirectory(), Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Asks the authenticated installed Host to persist the decision as the initiating desktop user.</summary>
        internal static async Task<bool> SaveAsync(string target, ReleaseDownload release, long acceptedAtUtc, string locale,
            string region, string publicKey)
        {
            var timing = new ConsentTiming();
            try
            {
                var fullAdministrator = !Program.CurrentUserOnly && InstallationScope.IsFullAdministratorMachineInstallation(target);
                if (!fullAdministrator) InstallationScope.CurrentUser.DemandToken();
                timing.Next("verify-installed-manifest");
                var installed = ReadInstalled(target, publicKey, out var installedHash);
                if (fullAdministrator) Program.DemandTargetManifestScope(installed, InstallationScope.Machine);
                using (var bytes = new MemoryStream(release.Bytes, false))
                    if (InstallerConsentPipe.Hash(bytes) != installedHash || installed.Legal?.GetDocuments(region, locale) == null)
                    {
                        timing.Outcome = "rejected";
                        return false;
                    }
                timing.Next("verify-setup-image");
                using (var self = Process.GetCurrentProcess()) InstallerConsentPipe.DemandImage(self, installed.Legal.SetupSha256);
                timing.Next("verify-host-image");
                var path = Path.Combine(target, "FastGoTo.exe");
                var scope = InstallationScope.FromRoot(target);
                scope.ValidateFile(path);
                var record = installed.Files.Single(file => file.Path == "FastGoTo.exe");
                using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (image.Length != record.Size || InstallerConsentPipe.Hash(image) != record.Sha256)
                {
                    timing.Outcome = "rejected";
                    return false;
                }

                timing.Next("create-pipe");
                var nonce = InstallerConsentPipe.NewNonce();
                using var pipe = InstallerConsentPipe.Create(nonce, false);
                timing.Next("launch-host");
                using var child = Process.Start(new ProcessStartInfo(path, HostCommand + " " + nonce) {
                    WorkingDirectory = target, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                });
                if (child == null) return false;
                timing.Next("connect-host-pipe");
                await InstallerConsentPipe.WaitForChildAsync(pipe, child, CancellationToken.None).ConfigureAwait(false);
                timing.Next("write-request");
                using (var writer = new BinaryWriter(pipe, Encoding.UTF8, true))
                {
                    writer.Write(installedHash);
                    writer.Write(acceptedAtUtc);
                    writer.Write(locale);
                    if (installed.Legal.Regions != null) writer.Write(region);
                    writer.Flush();
                }
                timing.Next("wait-for-host-exit");
                // On timeout the result is unknown. The next normal startup reads the authenticated receipt.
                if (!await Task.Run(() => child.WaitForExit(90000)).ConfigureAwait(false))
                {
                    timing.Outcome = "child-timeout-unknown";
                    return false;
                }
                timing.ChildExitCode = child.ExitCode;
                timing.Next("complete");
                timing.Outcome = timing.ChildExitCode == 0 ? "success" : "child-failed";
                return timing.ChildExitCode == 0;
            }
            catch (InstallerConsentPipe.ChildExitedException error)
            {
                timing.Outcome = "child-exited-before-handoff";
                timing.ChildExitCode = error.ExitCode;
                return false;
            }
            catch (OperationCanceledException) when (timing.Stage == "connect-host-pipe")
            {
                timing.Outcome = "pipe-timeout";
                return false;
            }
            catch (Exception error)
            {
                var code = error.Data["FastGoTo.StartupCode"] as string;
                if (code == "PATH_WRITERS_REJECTED" || code == "PATH_OWNER_REJECTED" || code == "PATH_WORKSPACE_REJECTED")
                    timing.FailureCode = code;
                else if (error is UnauthorizedAccessException || error is System.Security.SecurityException ||
                    error is System.ComponentModel.Win32Exception win32 && win32.NativeErrorCode == 5)
                    timing.FailureCode = "ACCESS_DENIED";
                if (error is UnauthorizedAccessException) timing.Outcome = "rejected";
                return false;
            }
            finally { timing.Finish(target); }
        }

        /// <summary>Transfers only the already verified install plan through UAC; the consent remains with this user.</summary>
        internal static async Task InstallMachineAsync(string target, ReleaseDownload release, string effectiveLocale,
            CancellationToken cancellation, bool offline, Action<double> progress = null, Action payloadReady = null)
        {
            InstallationScope.CurrentUser.DemandToken();
            if (!string.Equals(target, MachineTarget, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("InstallerMachineTargetRejected");
            cancellation.ThrowIfCancellationRequested();
            var nonce = InstallerConsentPipe.NewNonce();
            using var pipe = InstallerConsentPipe.Create(nonce, true);
            using var child = Process.Start(new ProcessStartInfo(typeof(Program).Assembly.Location, MachineCommand + " " + nonce) {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
            });
            if (child == null) throw new InvalidOperationException(T("未能完成安装"));
            await InstallerConsentPipe.WaitForChildAsync(pipe, child, cancellation).ConfigureAwait(false);
            await Task.Run(() =>
            {
                using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
                writer.Write(offline);
                writer.Write(effectiveLocale);
                writer.Write(release.Bytes.Length);
                writer.Write(release.Bytes);
                writer.Write(release.Signature);
                writer.Flush();
                using var registration = cancellation.Register(() => {
                    try { pipe.WriteByte(1); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                });
                using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
                InstallationProcessRunningException blocker = null;
                try
                {
                    while (true)
                    {
                        var stage = reader.ReadInt32();
                        if (blocker != null) throw new InvalidDataException("InstallerWorkerProgressRejected");
                        if (stage == MachineBlockedFrame)
                        {
                            var kind = (InstallationProcessKind)reader.ReadInt32();
                            var pid = reader.ReadInt32();
                            if (!Enum.IsDefined(typeof(InstallationProcessKind), kind) ||
                                (kind == InstallationProcessKind.Unknown ? pid != 0 : pid <= 0))
                                throw new InvalidDataException("InstallerWorkerProgressRejected");
                            blocker = new InstallationProcessRunningException(kind, pid);
                        }
                        else if (stage == -1) payloadReady?.Invoke();
                        else if (stage >= 0 && stage <= 100) progress?.Invoke(stage);
                        else throw new InvalidDataException("InstallerWorkerProgressRejected");
                    }
                }
                catch (EndOfStreamException) { }
                child.WaitForExit();
                if (child.ExitCode == 3) throw new OperationCanceledException(cancellation);
                if (child.ExitCode == MachineExistingManifestRejected)
                    throw new InstallManifest.ExistingInstallationManifestException(target);
                if (child.ExitCode == MachineInstallBlocked && blocker != null) throw blocker;
                if (child.ExitCode != 0) throw new InvalidOperationException(T("未能完成安装"));
            }).ConfigureAwait(false);
        }

        /// <summary>Executes only an authenticated, exact machine installation plan as the elevated child.</summary>
        internal static int? RunMachineWorker(string[] args)
        {
            if (args.Length == 0 || args[0] != MachineCommand) return null;
            if (Program.UsesIndexedRelease || args.Length != 2) return 2;
            try
            {
                InstallationScope.Machine.DemandToken();
                InstallerEngine.RequireSupportedPlatform();
                using var pipe = InstallerConsentPipe.Connect(args[1]);
                using var parent = InstallerConsentPipe.GetServer(pipe);
                using (var self = Process.GetCurrentProcess())
                    if (!string.Equals(InstallerConsentPipe.ImagePath(self), InstallerConsentPipe.ImagePath(parent),
                        StringComparison.OrdinalIgnoreCase))
                        return 2;
                using var reader = new BinaryReader(pipe, Encoding.UTF8, true);
                var offline = reader.ReadBoolean();
                var locale = InstallerConsentPipe.ReadString(reader, 8);
                if (!InstallerText.IsCanonicalLocale(locale)) return 2;
                var length = reader.ReadInt32();
                if (length <= 0 || length > InstallManifest.MaximumBytes) return 2;
                var bytes = reader.ReadBytes(length);
                if (bytes.Length != length) return 2;
                var signature = InstallerConsentPipe.ReadString(reader, 2048);
                var key = Program.PublicKey();
                var manifest = InstallManifest.Verify(bytes, signature, key);
                Program.DemandTargetManifestScope(manifest, InstallationScope.Machine);
                parent.DemandAlive();
                var release = new ReleaseDownload { Bytes = bytes, Signature = signature, Manifest = manifest };
                var setupRoot = AppDomain.CurrentDomain.BaseDirectory;
                if (offline)
                {
                    var local = LocalRelease.Open(setupRoot, key);
                    if (!local.Release.Bytes.SequenceEqual(bytes)) return 2;
                }
                var installedSources = Path.Combine(MachineTarget, "FastGoToSetup.sources.json");
                var configuration = offline && File.Exists(installedSources) ? null :
                    SourceConfiguration.Load(Path.Combine(setupRoot, "FastGoToSetup.sources.json"));
                using var cancellation = new CancellationTokenSource();
                using var stopMonitor = new CancellationTokenSource();
                // A cancellation byte or a disconnected parent asks the transaction to stop safely.
                var monitor = Task.Run(async () => {
                    try { await pipe.ReadAsync(new byte[1], 0, 1, stopMonitor.Token).ConfigureAwait(false); }
                    catch (IOException) { }
                    catch (ObjectDisposedException) { }
                    catch (OperationCanceledException) when (stopMonitor.IsCancellationRequested) { }
                    finally { if (!stopMonitor.IsCancellationRequested) cancellation.Cancel(); }
                });
                try
                {
                    using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
                    Action<int> status = value => {
                        try { writer.Write(value); writer.Flush(); }
                        catch (IOException) { cancellation.Cancel(); }
                    };
                    var engine = new InstallerEngine(configuration, key, null, value => status((int)value), false);
                    engine.PayloadReady += () => status(-1);
                    if (offline)
                        engine.InstallAsync(MachineTarget, cancellation.Token, release, setupRoot,
                            effectiveLocale: locale).GetAwaiter().GetResult();
                    else
                        using (var source = new SourceClient(configuration, key, null))
                            engine.InstallOnlineAsync(MachineTarget, cancellation.Token, release, source, locale).GetAwaiter().GetResult();
                    return 0;
                }
                catch (Exception error) when (error is InstallationProcessRunningException ||
                    InstallationPathIssue.FromException(error, MachineTarget)?.Code == "PATH_IN_USE")
                {
                    var blocker = error as InstallationProcessRunningException;
                    try
                    {
                        using var writer = new BinaryWriter(pipe, Encoding.UTF8, true);
                        writer.Write(MachineBlockedFrame);
                        writer.Write((int)(blocker?.Kind ?? InstallationProcessKind.Unknown));
                        writer.Write(blocker?.ProcessId ?? 0);
                        writer.Flush();
                    }
                    catch (IOException) { }
                    return MachineInstallBlocked;
                }
                finally
                {
                    stopMonitor.Cancel();
                    monitor.GetAwaiter().GetResult();
                }
            }
            catch (OperationCanceledException) { return 3; }
            catch (InstallManifest.ExistingInstallationManifestException) { return MachineExistingManifestRejected; }
            catch (Exception) { return 1; }
        }

        /// <summary>Reads the publisher-signed installed marker through the selected scope's path policy.</summary>
        private static InstallManifest ReadInstalled(string target, string publicKey, out string manifestHash, bool replacing = false)
        {
            var scope = InstallationScope.FromRoot(target);
            scope.DemandRoot(target);
            scope.ValidateDirectory(target);
            var marker = Path.Combine(target, "FastGoTo.install.json");
            var sig = Path.Combine(target, "FastGoTo.install.sig");
            scope.ValidateFile(marker);
            scope.ValidateFile(sig);
            var bytes = LocalRelease.ReadMetadata(marker, InstallManifest.MaximumBytes);
            var signature = Encoding.ASCII.GetString(LocalRelease.ReadMetadata(sig, 2048));
            using (var stream = new MemoryStream(bytes, false)) manifestHash = InstallerConsentPipe.Hash(stream);
            return replacing ? InstallManifest.VerifyInstalledForReplacement(bytes, signature, publicKey, target) :
                InstallManifest.VerifyInstalled(bytes, signature, publicKey);
        }
    }
}
