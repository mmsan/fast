using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastBroker;
using static FastInstaller.InstallerText;

namespace FastInstaller
{
    /// <summary>Keeps the decision in the initiating Setup process until the exact installation succeeds.</summary>
    internal static class InstallerConsent
    {
        private const string HostCommand = "--record-setup-consent";
        private const string MachineCommand = "--install-machine-plan";
        private static string MachineTarget => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FastGoTo");

        /// <summary>Shows Setup consent for a new installation or a higher signed consent generation.</summary>
        internal static bool RequiresAgreement(string target, ReleaseDownload release, string publicKey)
        {
            var legal = release.Manifest.Legal;
            if (legal == null) return false;
            if (!File.Exists(Path.Combine(target, "FastGoTo.install.json"))) return true;
            try
            {
                var previous = ReadInstalled(target, publicKey, out _);
                return previous.Legal == null || previous.Legal.Generation < legal.Generation ||
                    legal.Regions != null && previous.Legal.Regions == null;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException ||
                error is System.Runtime.Serialization.SerializationException || error is System.Security.Cryptography.CryptographicException)
            {
                return true;
            }
        }

        /// <summary>Asks the authenticated installed Host to persist the decision as the initiating normal user.</summary>
        internal static async Task<bool> SaveAsync(string target, ReleaseDownload release, long acceptedAtUtc, string locale,
            string region, string publicKey)
        {
            try
            {
                InstallationScope.CurrentUser.DemandToken();
                var installed = ReadInstalled(target, publicKey, out var installedHash);
                using (var bytes = new MemoryStream(release.Bytes, false))
                    if (InstallerConsentPipe.Hash(bytes) != installedHash || installed.Legal?.GetDocuments(region, locale) == null) return false;
                using (var self = Process.GetCurrentProcess()) InstallerConsentPipe.DemandImage(self, installed.Legal.SetupSha256);
                var path = Path.Combine(target, "FastGoTo.exe");
                var scope = InstallationScope.FromRoot(target);
                scope.ValidateFile(path);
                var record = installed.Files.Single(file => file.Path == "FastGoTo.exe");
                using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (image.Length != record.Size || InstallerConsentPipe.Hash(image) != record.Sha256) return false;

                var nonce = InstallerConsentPipe.NewNonce();
                using var pipe = InstallerConsentPipe.Create(nonce, false);
                using var child = Process.Start(new ProcessStartInfo(path, HostCommand + " " + nonce) {
                    WorkingDirectory = target, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
                });
                if (child == null) return false;
                await InstallerConsentPipe.WaitForChildAsync(pipe, child, CancellationToken.None).ConfigureAwait(false);
                using (var writer = new BinaryWriter(pipe, Encoding.UTF8, true))
                {
                    writer.Write(installedHash);
                    writer.Write(acceptedAtUtc);
                    writer.Write(locale);
                    if (installed.Legal.Regions != null) writer.Write(region);
                    writer.Flush();
                }
                // On timeout the result is unknown. The next normal startup reads the authenticated receipt.
                return await Task.Run(() => child.WaitForExit(90000) && child.ExitCode == 0).ConfigureAwait(false);
            }
            catch (Exception) { return false; }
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
                try
                {
                    while (true)
                    {
                        var stage = reader.ReadInt32();
                        if (stage == -1) payloadReady?.Invoke();
                        else if (stage >= 0 && stage <= 100) progress?.Invoke(stage);
                        else throw new InvalidDataException("InstallerWorkerProgressRejected");
                    }
                }
                catch (EndOfStreamException) { }
                child.WaitForExit();
                if (child.ExitCode == 3) throw new OperationCanceledException(cancellation);
                if (child.ExitCode != 0) throw new InvalidOperationException(T("未能完成安装"));
            }).ConfigureAwait(false);
        }

        /// <summary>Executes only an authenticated, exact machine installation plan as the elevated child.</summary>
        internal static int? RunMachineWorker(string[] args)
        {
            if (args.Length == 0 || args[0] != MachineCommand) return null;
            if (Program.CurrentUserOnly || args.Length != 2) return 2;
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
                if (!Program.IsCanonicalLocale(locale)) return 2;
                var length = reader.ReadInt32();
                if (length <= 0 || length > InstallManifest.MaximumBytes) return 2;
                var bytes = reader.ReadBytes(length);
                if (bytes.Length != length) return 2;
                var signature = InstallerConsentPipe.ReadString(reader, 2048);
                var key = Program.PublicKey();
                var manifest = InstallManifest.Verify(bytes, signature, key);
                Program.DemandTargetManifestScope(manifest);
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
                finally
                {
                    stopMonitor.Cancel();
                    monitor.GetAwaiter().GetResult();
                }
            }
            catch (OperationCanceledException) { return 3; }
            catch (Exception) { return 1; }
        }

        /// <summary>Reads the publisher-signed installed marker through the selected scope's path policy.</summary>
        private static InstallManifest ReadInstalled(string target, string publicKey, out string manifestHash)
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
            return InstallManifest.VerifyInstalled(bytes, signature, publicKey);
        }
    }
}
