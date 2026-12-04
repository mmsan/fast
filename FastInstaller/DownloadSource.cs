using System;
using static FastInstaller.InstallerText;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FastInstaller
{
    [DataContract]
    public sealed class DownloadSource
    {
        [DataMember(Name = "name", IsRequired = true)] public string Name;
        [DataMember(Name = "manifestUrl", IsRequired = true)] public string ManifestUrl;
        [DataMember(Name = "assetBaseUrl", IsRequired = true)] public string AssetBaseUrl;

        /// <summary>Maps the signed version and flat asset name to a provider-independent HTTP URL.</summary>
        public Uri AssetUri(InstallManifest manifest, InstallFile file)
        {
            return new Uri(new Uri(AssetBaseUrl.Replace("{version}", Uri.EscapeDataString(file.AssetVersion ?? manifest.Version))), file.Asset);
        }
    }

    [DataContract]
    public sealed class SourceConfiguration
    {
        [DataMember(Name = "minimumBytesPerSecond", IsRequired = true)] public long MinimumBytesPerSecond;
        [DataMember(Name = "probeBytes", IsRequired = true)] public int ProbeBytes;
        [DataMember(Name = "probeTimeoutSeconds", IsRequired = true)] public int ProbeTimeoutSeconds;
        [DataMember(Name = "selectionPolicy", EmitDefaultValue = false)] public string SelectionPolicy;
        [DataMember(Name = "sources", IsRequired = true)] public DownloadSource[] Sources;

        /// <summary>Loads embedded release sources or a compatible adjacent configuration.</summary>
        public static SourceConfiguration Load(string path)
        {
            SourceConfiguration embedded = null;
            using (var source = typeof(SourceConfiguration).Assembly.GetManifestResourceStream("FastInstaller.Sources.json"))
            using (var output = new MemoryStream())
            {
                if (source != null)
                {
                    if (source.Length > 64 * 1024) throw new InvalidDataException(T("安装服务配置缺失或过大."));
                    source.CopyTo(output);
                    embedded = Json.Read<SourceConfiguration>(output.ToArray());
                }
            }
            return SelectConfiguration(embedded, () => ReadAdjacentConfiguration(path));
        }

        private static SourceConfiguration ReadAdjacentConfiguration(string path)
        {
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 64 * 1024) throw new InvalidDataException(T("下载源配置过大."));
            return Json.Read<SourceConfiguration>(File.ReadAllBytes(path));
        }

        internal static SourceConfiguration SelectConfiguration(SourceConfiguration embedded, Func<SourceConfiguration> readAdjacent)
        {
#if FAST_INSTALLER_CURRENT_USER_ONLY
            if (embedded?.SelectionPolicy != "primary-speed")
                throw new InvalidDataException("The current-user release requires embedded official sources.");
            SourceClient.ValidateReleaseSources(embedded);
            return embedded;
#else
            if (embedded?.SelectionPolicy == "primary-speed")
            {
                SourceClient.ValidateReleaseSources(embedded);
                return embedded;
            }
            var configuration = readAdjacent() ?? embedded;
            if (configuration?.Sources == null) throw new InvalidDataException(T("安装服务配置无效."));
            return configuration;
#endif
        }
    }

#if FAST_INSTALLER_CURRENT_USER_ONLY
    [DataContract]
    internal sealed class CurrentUserManifestEnvelope
    {
        [DataMember(Name = "manifest", IsRequired = true)] public string Manifest { get; set; }
        [DataMember(Name = "signature", IsRequired = true)] public string Signature { get; set; }
    }
#endif

    public sealed class ReleaseDownload
    {
        public InstallManifest Manifest;
        public byte[] Bytes;
        public string Signature;
    }

    /// <summary>Downloads authenticated assets using configured priority or bounded transfer-speed selection.</summary>
    public sealed partial class SourceClient : IDisposable
    {
        private const string GitHubReleasePath = "/mmsan/fastgoto-releases/releases/";
        private const string DogeHost = "download.fastgoto.com";
        private const string CosHost = "download-backup.fastgoto.com";
        private const int InstallerFirstByteSeconds = 25;
        private const int InstallerTransferRounds = 3;
        private readonly SourceConfiguration configuration;
        private readonly string publicKey;
        private readonly HttpClient client;
        private readonly HttpClient componentHttp = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = Timeout.InfiniteTimeSpan };
        private readonly HashSet<DownloadSource> failed = new HashSet<DownloadSource>();
        private readonly Action<string> report;
        private readonly Dictionary<string, long> installerArchives = new Dictionary<string, long>(StringComparer.Ordinal);
        private Action<string> CheckInstallerMirrorPath { get; set; }
#if FAST_INSTALLER_CURRENT_USER_ONLY
        private const string VersionIndexName = "version-index.txt";
        private const string VersionIndexHeader = "FastGoTo-current-user-index-v1";
        private const int MaximumVersionIndexBytes = 1024;
#endif
        private static readonly Uri RegionEndpoint = new Uri("https://fastgoto.com/api/legal-region");
        private static readonly TimeSpan RegionTimeout = TimeSpan.FromMilliseconds(750);
        private readonly HttpClient regionHttp = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            AutomaticDecompression = DecompressionMethods.None
        }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 256 };
        private MirrorRegion mirrorRegion;

        private enum MirrorRegion { Unchecked, Unknown, China, International }

        private bool IsInstallerDoge(DownloadSource source)
        {
            return installerArchives.Count != 0 && ReferenceEquals(source, configuration.Sources[1]);
        }


        /// <summary>Validates production HTTPS endpoints without a test-only transport bypass.</summary>
        public SourceClient(SourceConfiguration configuration, string publicKey, Action<string> report)
        {
            this.configuration = configuration;
            this.publicKey = publicKey;
            this.report = report ?? (_ => { });
            if (configuration == null || configuration.Sources == null || configuration.Sources.Length > 8 ||
                configuration.MinimumBytesPerSecond < 1 || configuration.MinimumBytesPerSecond > 1024L * 1024 * 1024 ||
                configuration.ProbeBytes < 64 * 1024 || configuration.ProbeBytes > 4 * 1024 * 1024 ||
                configuration.ProbeTimeoutSeconds < 1 || configuration.ProbeTimeoutSeconds > 30 ||
                (configuration.SelectionPolicy != null && configuration.SelectionPolicy != "speed" &&
                    configuration.SelectionPolicy != "priority" && configuration.SelectionPolicy != "primary-speed"))
                throw new InvalidDataException(T("下载检测配置无效."));
#if FAST_INSTALLER_CURRENT_USER_ONLY
            if (configuration.SelectionPolicy != "primary-speed")
                throw new InvalidDataException("The current-user release requires the official source policy.");
#endif
            if (configuration.SelectionPolicy == "primary-speed") ValidateReleaseSources(configuration);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in configuration.Sources)
            {
                if (source == null || string.IsNullOrWhiteSpace(source.Name) || source.Name.Length > 64 || !names.Add(source.Name))
                    throw new InvalidDataException(T("下载源名称无效或重复."));
                if (string.IsNullOrWhiteSpace(source.ManifestUrl) && string.IsNullOrWhiteSpace(source.AssetBaseUrl)) continue;
                ValidateUri(new Uri(source.ManifestUrl));
                var baseUri = new Uri(source.AssetBaseUrl.Replace("{version}", "v1"));
                ValidateUri(baseUri);
                if (!baseUri.AbsolutePath.EndsWith("/") || !string.IsNullOrEmpty(baseUri.Query))
                    throw new InvalidDataException(T("文件源地址必须是以 / 结尾的 HTTPS 目录."));
            }
            client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.None })
                { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("FastGoToSetup/1.0");
        }

        /// <summary>Discovers an authenticated release and loads its signed manifest before using any file paths.</summary>
        public async Task<ReleaseDownload> LoadReleaseAsync(CancellationToken cancellation, bool fontOnly = false)
        {
            var manifestSources = configuration.Sources;
#if FAST_INSTALLER_CURRENT_USER_ONLY
            var regionRequest = LookupMirrorRegionAsync(cancellation);
            var indexRequest = FindVersionIndexAsync(cancellation);
            await Task.WhenAll(regionRequest, indexRequest).ConfigureAwait(false);
            mirrorRegion = await regionRequest.ConfigureAwait(false);
            var index = await indexRequest.ConfigureAwait(false);
            manifestSources = OrderedMirrors();
#endif
            var errors = new List<string>();
            foreach (var source in manifestSources.Where(value => !string.IsNullOrWhiteSpace(value.ManifestUrl)))
            {
                try
                {
                    report(T("检查 {0} 的安装清单...", source.Name));
#if FAST_INSTALLER_CURRENT_USER_ONLY
                    return index == null
                        ? await ReadManifestEnvelopeAsync(source, cancellation, fontOnly).ConfigureAwait(false)
                        : await ReadVersionedManifestAsync(source, index, cancellation, fontOnly).ConfigureAwait(false);
#else
                    var bytes = await ReadSmallAsync(new Uri(source.ManifestUrl), InstallManifest.MaximumBytes, cancellation).ConfigureAwait(false);
                    var signature = Encoding.ASCII.GetString(await ReadSmallAsync(new Uri(new Uri(source.ManifestUrl), "manifest.sig"),
                        2048, cancellation).ConfigureAwait(false));
                    return VerifyRelease(bytes, signature, fontOnly);
#endif
                }
                catch (Exception error) when (IsSourceFailure(error, cancellation))
                {
#if !FAST_INSTALLER_CURRENT_USER_ONLY
                    failed.Add(source);
#endif
                    errors.Add(source.Name + ": " + error.Message);
                }
            }
            cancellation.ThrowIfCancellationRequested();
            throw new IOException(errors.Count == 0 ? T("尚未配置云端下载地址. 请先填写 FastGoToSetup.sources.json.") :
                T("所有下载源的安装清单均不可用. {0}", string.Join("; ", errors)));
        }

        /// <summary>Verifies the exact signed manifest and the scope required by this client.</summary>
        private ReleaseDownload VerifyRelease(byte[] bytes, string signature, bool fontOnly)
        {
            var manifest = fontOnly ? InstallManifest.VerifyFontMetadata(bytes, signature, publicKey) :
                InstallManifest.Verify(bytes, signature, publicKey);
#if FAST_INSTALLER_CURRENT_USER_ONLY
            if (manifest.SchemaVersion != 6 || manifest.InstallationScope != "current-user")
                throw new InvalidDataException("Unexpected signed current-user release scope.");
#endif
            return new ReleaseDownload { Manifest = manifest, Bytes = bytes, Signature = signature };
        }

        /// <summary>Reuses the routing result as a suggestion without choosing the customer's consent region.</summary>
        internal async Task<string> GetAgreementRegionAsync(CancellationToken cancellation)
        {
            if (mirrorRegion == MirrorRegion.Unchecked)
                mirrorRegion = await LookupMirrorRegionAsync(cancellation).ConfigureAwait(false);
            switch (mirrorRegion)
            {
                case MirrorRegion.China: return InstallLegal.China;
                case MirrorRegion.International: return InstallLegal.Global;
                default: return null;
            }
        }

        /// <summary>Returns the first-party routing hint for this operation, with an independent deadline.</summary>
        private async Task<MirrorRegion> LookupMirrorRegionAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var request = new HttpRequestMessage(HttpMethod.Get, RegionEndpoint))
            {
                deadline.CancelAfter(RegionTimeout);
                request.Headers.Accept.ParseAdd("application/json");
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                try
                {
                    var responseTask = regionHttp.SendAsync(request, deadline.Token);
                    if (await Task.WhenAny(responseTask, Task.Delay(Timeout.Infinite, deadline.Token)).ConfigureAwait(false) != responseTask)
                    {
                        _ = responseTask.ContinueWith(completed =>
                        {
                            if (completed.Status == TaskStatus.RanToCompletion) completed.Result.Dispose();
                            else _ = completed.Exception;
                        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                        cancellation.ThrowIfCancellationRequested();
                        return MirrorRegion.Unknown;
                    }
                    using (var response = await responseTask.ConfigureAwait(false))
                    {
                        if (response.StatusCode != HttpStatusCode.OK || !string.Equals(response.Content?.Headers.ContentType?.MediaType,
                            "application/json", StringComparison.OrdinalIgnoreCase)) return MirrorRegion.Unknown;
                        var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        cancellation.ThrowIfCancellationRequested();
                        if (deadline.IsCancellationRequested) return MirrorRegion.Unknown;
                        // The EdgeOne endpoint emits a single recommendation field. Unknown or extended responses use the default policy.
                        var hint = Regex.Match(Encoding.UTF8.GetString(bytes),
                            @"\A[ \t\r\n]*\{[ \t\r\n]*""recommendedRegion""[ \t\r\n]*:[ \t\r\n]*""(china|international)""[ \t\r\n]*\}[ \t\r\n]*\z");
                        if (!hint.Success) return MirrorRegion.Unknown;
                        return hint.Groups[1].Value == "china" ? MirrorRegion.China : MirrorRegion.International;
                    }
                }
                catch (Exception error) when (IsSourceFailure(error, cancellation)) { return MirrorRegion.Unknown; }
                finally { deadline.Cancel(); }
            }
        }

#if FAST_INSTALLER_CURRENT_USER_ONLY
        /// <summary>Prefers regional mirrors while retaining every configured fallback.</summary>
        private DownloadSource[] OrderedMirrors()
        {
            return mirrorRegion == MirrorRegion.China
                ? new[] { configuration.Sources[1], configuration.Sources[2], configuration.Sources[0] }
                : configuration.Sources;
        }

        private sealed class VersionIndex
        {
            public string Version;
            public string ManifestSha256;
        }

        /// <summary>Races only the bounded indexes and stops outstanding lookups after the first verified result.</summary>
        private async Task<VersionIndex> FindVersionIndexAsync(CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            var race = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            var winner = new TaskCompletionSource<VersionIndex>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = Task.WhenAll(configuration.Sources.Select(source => ReadVersionIndexAsync(source, winner, race.Token)));
            try
            {
                using (cancellation.Register(() => winner.TrySetCanceled()))
                {
                    if (await Task.WhenAny(winner.Task, pending).ConfigureAwait(false) == pending)
                        await pending.ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    return winner.Task.Status == TaskStatus.RanToCompletion ? winner.Task.Result : null;
                }
            }
            finally
            {
                try { race.Cancel(); }
                finally
                {
                    _ = pending.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        race.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }
        }

        /// <summary>Accepts a signed version and SHA-256 for the exact manifest bytes, with no remote paths.</summary>
        private async Task ReadVersionIndexAsync(DownloadSource source, TaskCompletionSource<VersionIndex> winner,
            CancellationToken cancellation)
        {
            try
            {
                var uri = new Uri(new Uri(source.ManifestUrl), VersionIndexName);
                var bytes = await ReadSmallAsync(uri, MaximumVersionIndexBytes, cancellation).ConfigureAwait(false);
                var lines = Encoding.ASCII.GetString(bytes).Split('\n');
                // Match the updater's numeric limits and require the v prefix used by hosted releases.
                if (lines.Length != 5 || lines[0] != VersionIndexHeader || lines[4].Length != 0 ||
                    !Regex.IsMatch(lines[1], @"\Av(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){1,3}\z") ||
                    !Regex.IsMatch(lines[2], @"\A[a-f0-9]{64}\z") ||
                    lines[3] != Convert.ToBase64String(Convert.FromBase64String(lines[3])))
                    throw new InvalidDataException("Invalid current-user version index.");
                var payload = Encoding.ASCII.GetBytes(string.Join("\n", lines.Take(3)) + "\n");
                InstallManifest.VerifyReleaseSignature(payload, lines[3], publicKey);
                cancellation.ThrowIfCancellationRequested();
                winner.TrySetResult(new VersionIndex { Version = lines[1], ManifestSha256 = lines[2] });
            }
            catch (Exception error) when (IsSourceFailure(error, cancellation)) { }
        }

        /// <summary>Reads only the selected version from the configured mirror and verifies both its binding and signature.</summary>
        private async Task<ReleaseDownload> ReadVersionedManifestAsync(DownloadSource source, VersionIndex index,
            CancellationToken cancellation, bool fontOnly)
        {
            var directory = new Uri(source.AssetBaseUrl.Replace("{version}", index.Version));
            var bytes = await ReadSmallAsync(new Uri(directory, "manifest.json"), InstallManifest.MaximumBytes, cancellation).ConfigureAwait(false);
            using (var sha256 = SHA256.Create())
                if (!BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", "").Equals(index.ManifestSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Versioned manifest differs from the signed version index.");
            var signature = Encoding.ASCII.GetString(await ReadSmallAsync(new Uri(directory, "manifest.sig"),
                2048, cancellation).ConfigureAwait(false));
            var release = VerifyRelease(bytes, signature, fontOnly);
            if (release.Manifest.Version != index.Version)
                throw new InvalidDataException("Versioned manifest has a different signed version.");
            return release;
        }

        /// <summary>Reads the existing stable envelope when no authenticated version index is available.</summary>
        private async Task<ReleaseDownload> ReadManifestEnvelopeAsync(DownloadSource source, CancellationToken cancellation, bool fontOnly)
        {
            var envelopeBytes = await ReadSmallAsync(new Uri(source.ManifestUrl), InstallManifest.MaximumBytes * 2 + 4096, cancellation).ConfigureAwait(false);
            var envelope = Json.Read<CurrentUserManifestEnvelope>(envelopeBytes);
            if (envelope?.Manifest == null || envelope.Signature == null || envelope.Signature.Length > 2048)
                throw new InvalidDataException("Incomplete current-user signed manifest envelope.");
            return VerifyRelease(Convert.FromBase64String(envelope.Manifest), envelope.Signature, fontOnly);
        }
#endif

        /// <summary>Preserves configured order when requested; legacy configurations retain bounded speed probes.</summary>
        public async Task<DownloadSource[]> SelectSourcesAsync(InstallManifest manifest, CancellationToken cancellation)
        {
            if (configuration.SelectionPolicy == "priority")
            {
                cancellation.ThrowIfCancellationRequested();
                var sources = configuration.Sources.Where(value => !failed.Contains(value) &&
                    !string.IsNullOrWhiteSpace(value.AssetBaseUrl)).ToArray();
                if (sources.Length == 0) throw new IOException(T("所有文件下载源均不可用, 请检查网络后重试."));
                return sources;
            }
            if (configuration.SelectionPolicy == "primary-speed")
            {
                if (CheckInstallerMirrorPath != null)
                {
                    cancellation.ThrowIfCancellationRequested();
                    return configuration.Sources;
                }
#if FAST_INSTALLER_CURRENT_USER_ONLY
                if (mirrorRegion == MirrorRegion.Unchecked)
                    mirrorRegion = await LookupMirrorRegionAsync(cancellation).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
#endif
                var available = configuration.Sources.Where(value => (!failed.Contains(value) || IsInstallerDoge(value)) &&
                    !string.IsNullOrWhiteSpace(value.AssetBaseUrl)).ToArray();
#if FAST_INSTALLER_CURRENT_USER_ONLY
                if (mirrorRegion != MirrorRegion.Unknown)
                {
                    var ordered = OrderedMirrors().Where(available.Contains).ToArray();
                    if (ordered.Length == 0) throw new IOException(T("No usable download mirror is available."));
                    return ordered;
                }
#endif
                return await SelectPrimarySpeedSourcesAsync(available, configuration.Sources.FirstOrDefault(), async primary =>
                {
                    var largest = manifest.DownloadFiles.OrderByDescending(file => file.Size).First();
                    var bytesPerSecond = await ProbeAsync(primary.AssetUri(manifest, largest), largest.Size, cancellation).ConfigureAwait(false);
                    return bytesPerSecond >= configuration.MinimumBytesPerSecond;
                }, cancellation).ConfigureAwait(false);
            }
            var sample = manifest.DownloadFiles.OrderByDescending(file => file.Size).First();
            var measured = new List<KeyValuePair<DownloadSource, double>>();
            foreach (var source in configuration.Sources.Where(value => !failed.Contains(value) && !string.IsNullOrWhiteSpace(value.AssetBaseUrl)))
            {
                try
                {
                    report(T("检测 {0} 的文件下载速度...", source.Name));
                    var speed = await ProbeAsync(source.AssetUri(manifest, sample), sample.Size, cancellation).ConfigureAwait(false);
                    report(source.Name + ": " + (speed / 1000000).ToString("F2") + " MB/s");
                    measured.Add(new KeyValuePair<DownloadSource, double>(source, speed));
                    if (speed >= configuration.MinimumBytesPerSecond)
                        return new[] { source }.Concat(configuration.Sources.Where(value => value != source && !failed.Contains(value) &&
                            !string.IsNullOrWhiteSpace(value.AssetBaseUrl))).ToArray();
                }
                catch (Exception error) when (IsSourceFailure(error, cancellation))
                {
                    failed.Add(source);
                    report(T("{0} 文件下载不可用, 尝试其他源.", source.Name));
                }
            }
            if (measured.Count == 0) throw new IOException(T("所有文件下载源均不可用, 请检查网络后重试."));
            report(T("可用源未达到速度门槛, 使用检测中更快的源."));
            return measured.OrderByDescending(value => value.Value).Select(value => value.Key).ToArray();
        }

        /// <summary>Probes only the preferred source and preserves the configured mirror order.</summary>
        private static async Task<DownloadSource[]> SelectPrimarySpeedSourcesAsync(DownloadSource[] available,
            DownloadSource primary, Func<DownloadSource, Task<bool>> meetsThreshold, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (available.Contains(primary))
            {
                try
                {
                    if (await meetsThreshold(primary).ConfigureAwait(false))
                    {
                        cancellation.ThrowIfCancellationRequested();
                        return available;
                    }
                }
                catch (Exception error) when (IsSourceFailure(error, cancellation)) { }
            }
            cancellation.ThrowIfCancellationRequested();
            if (available.Length == 0) throw new IOException(T("No usable download mirror is available."));
            return available.OrderBy(source => source == primary).ToArray();
        }

        /// <summary>Downloads one file with resume, stall timeouts and hash validation across mirrors.</summary>
        public async Task DownloadAsync(InstallManifest manifest, InstallFile file, DownloadSource[] sources,
            string destination, Action<long> progress, CancellationToken cancellation,
            Func<string, FileMode, FileStream> openPartial = null, Action<string> diagnostic = null)
        {
            if (InstallManifest.Matches(destination, file))
            {
                if (diagnostic != null) ReportDiagnostic(diagnostic, "phase=transport-cache;status=hit;bytes=" + file.Size.ToString(CultureInfo.InvariantCulture));
                return;
            }
            var partial = destination + ".part";
            if (CheckInstallerMirrorPath != null)
            {
                await DownloadInstallerAssetAsync(manifest, file, destination, partial, progress,
                    cancellation, openPartial, diagnostic).ConfigureAwait(false);
                return;
            }
            var errors = new List<string>();
            foreach (var source in sources.Where(value => !failed.Contains(value) || IsInstallerDoge(value)))
            {
                try
                {
                    report(T("从 {0} 下载 {1}", source.Name, file.Path));
                    await DownloadHttpsPartialAsync(manifest, file, source, partial, true,
                        (_, received) => progress?.Invoke(received), cancellation, openPartial, diagnostic).ConfigureAwait(false);
                    CommitVerifiedPartial(partial, destination, cancellation);
                    return;
                }
                catch (Exception error) when (IsSourceFailure(error, cancellation))
                {
                    var asset = source.AssetUri(manifest, file);
                    if (IsInstallerDoge(source) && installerArchives.TryGetValue(asset.AbsoluteUri, out var size) &&
                        size == file.Size && file.Asset == file.Sha256 + ".bin" &&
                        asset.AbsolutePath.EndsWith("/" + file.Asset, StringComparison.Ordinal))
                    {
                        try
                        {
                            await DownloadPinnedDogeAsync(asset, file, partial, null, cancellation).ConfigureAwait(false);
                            CommitVerifiedPartial(partial, destination, cancellation);
                            progress?.Invoke(size);
                            return;
                        }
                        catch (Exception fallbackError) when (IsSourceFailure(fallbackError, cancellation))
                        {
                            errors.Add("Doge HTTP: " + fallbackError.Message);
                        }
                    }
                    else if (!IsInstallerDoge(source)) failed.Add(source);
                    errors.Add(source.Name + ": " + error.Message);
                    report(T("{0} 下载失败, 切换备用源.", source.Name));
                }
            }
            throw new IOException(T("文件下载失败: {0}. {1}", file.Path, string.Join("; ", errors)));
        }

        /// <summary>Compares actual installer transfers and commits only the authenticated winner.</summary>
        private async Task DownloadInstallerAssetAsync(InstallManifest manifest, InstallFile file, string destination,
            string primaryPartial, Action<long> progress, CancellationToken cancellation,
            Func<string, FileMode, FileStream> openPartial, Action<string> diagnostic)
        {
            var partials = new[] { primaryPartial, destination + ".doge.part", destination + ".tencent.part" };
            CheckInstallerMirrorPath(partials[1]);
            CheckInstallerMirrorPath(partials[2]);
            var errors = new List<string>();
            long shown = 0;
            try
            {
                var winner = await RetryInstallerSourcesAsync(
                    (available, failed, token) => RaceInstallerSourcesAsync(
                        configuration.MinimumBytesPerSecond, configuration.ProbeTimeoutSeconds,
                        async (index, received, attempt) =>
                        {
                            var source = configuration.Sources[index];
                            try
                            {
                                await DownloadHttpsPartialAsync(manifest, file, source, partials[index], true,
                                    received, attempt, openPartial, diagnostic, installerPayload: true).ConfigureAwait(false);
                            }
                            catch (Exception error) when (IsSourceFailure(error, attempt) && IsInstallerDoge(source))
                            {
                                var asset = source.AssetUri(manifest, file);
                                if (!installerArchives.TryGetValue(asset.AbsoluteUri, out var size) || size != file.Size ||
                                    file.Asset != file.Sha256 + ".bin" || !CanUsePinnedDogePath(asset, file)) throw;
                                await DownloadPinnedDogeAsync(asset, file, partials[index], received, attempt).ConfigureAwait(false);
                            }
                        },
                        index => report(T("从 {0} 下载 {1}", configuration.Sources[index].Name, file.Path)),
                        position =>
                        {
                            if (position <= shown) return;
                            shown = position;
                            progress?.Invoke(position);
                        },
                        failed, token, available: available),
                    (index, error) =>
                    {
                        var name = configuration.Sources[index].Name;
                        errors.Add(name + ": " + error.Message);
                        report(T("{0} 下载失败, 切换备用源.", name));
                    },
                    cancellation).ConfigureAwait(false);
                CommitVerifiedPartial(partials[winner], destination, cancellation);
                for (var index = 0; index < partials.Length; index++)
                    if (index != winner) DeleteComparisonPartial(partials[index]);
                if (shown < file.Size) progress?.Invoke(file.Size);
            }
            catch (InstallerSourcesExhaustedException error) when (errors.Count > 0)
            {
                throw new IOException(T("文件下载失败: {0}. {1}", file.Path,
                    string.Join("; ", errors.Concat(new[] { error.Message }))), error);
            }
        }

        /// <summary>Retries source exhaustion only while at least one provider had a transient transport failure.</summary>
        internal static async Task<int> RetryInstallerSourcesAsync(
            Func<Func<int, bool>, Action<int, Exception>, CancellationToken, Task<int>> attempt,
            Action<int, Exception> onFailure, CancellationToken cancellation)
        {
            var permanent = new bool[3];
            for (var round = 1; ; round++)
            {
                cancellation.ThrowIfCancellationRequested();
                var retryable = new bool[3];
                try
                {
                    var winner = await attempt(index => !permanent[index], (index, error) =>
                    {
                        retryable[index] = error is InstallerPayloadTransientException;
                        if (!retryable[index]) permanent[index] = true;
                        onFailure?.Invoke(index, error);
                    }, cancellation).ConfigureAwait(false);
                    cancellation.ThrowIfCancellationRequested();
                    return winner;
                }
                catch (InstallerSourcesExhaustedException)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (round >= InstallerTransferRounds || !retryable.Any(value => value)) throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * round), cancellation).ConfigureAwait(false);
                }
            }
        }

        /// <summary>Identifies a network failure that can legitimately succeed on another attempt.</summary>
        internal sealed class InstallerPayloadTransientException : IOException
        {
            /// <summary>Preserves the underlying failure without treating local I/O as retryable.</summary>
            public InstallerPayloadTransientException(string message, Exception inner = null) : base(message, inner) { }
        }

        /// <summary>Distinguishes provider exhaustion from cache and filesystem errors.</summary>
        internal sealed class InstallerSourcesExhaustedException : IOException
        {
            /// <summary>Reports that the selected release has no remaining provider in the current round.</summary>
            public InstallerSourcesExhaustedException() : base(T("No usable download mirror is available.")) { }
        }

        /// <summary>Clears a comparison file without replacing the authenticated result or hiding a transfer failure.</summary>
        private void DeleteComparisonPartial(string path)
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                report(T("缓存清理未完成: {0}", error.Message));
            }
        }

        /// <summary>Tracks the running transfer independently of the reusable bytes in its saved partial.</summary>
        private sealed class InstallerTransfer : IDisposable
        {
            public readonly int Index;
            public readonly CancellationTokenSource Stop;
            public Task<Exception> Result;
            public long Bytes;
            public long Position;

            /// <summary>Creates an individually cancelable attempt within the installer operation.</summary>
            public InstallerTransfer(int index, CancellationToken cancellation)
            {
                Index = index;
                Stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            }

            /// <summary>Releases the cancellation source after the attempt finishes.</summary>
            public void Dispose()
            {
                Stop.Dispose();
            }
        }

        /// <summary>Runs GitHub first and elects a mirror only on verified fallback or a sustained twofold lead.</summary>
        internal static async Task<int> RaceInstallerSourcesAsync(long minimumBytesPerSecond, int comparisonSeconds,
            Func<int, Action<long, long>, CancellationToken, Task> transfer, Action<int> selected, Action<long> progress,
            Action<int, Exception> failed, CancellationToken cancellation, Func<CancellationToken, Task> nextSecond = null,
            Func<int, bool> available = null)
        {
            cancellation.ThrowIfCancellationRequested();
            nextSecond = nextSecond ?? (token => Task.Delay(TimeSpan.FromSeconds(1), token));
            available = available ?? (_ => true);
            var attempts = new List<InstallerTransfer>(6);
            var current = new InstallerTransfer[3];
            var deferredMirrors = new Queue<int>(2);
            var nextMirror = 1;
            var progressLock = new object();
            var selectedIndex = 0;
            var shown = 0L;

            void PublishProgress(long position)
            {
                if (position <= shown) return;
                shown = position;
                progress?.Invoke(position);
            }

            void Select(int index)
            {
                lock (progressLock)
                {
                    if (index == selectedIndex) return;
                    selectedIndex = index;
                    selected?.Invoke(index);
                    PublishProgress(Interlocked.Read(ref current[index].Position));
                }
            }

            InstallerTransfer Start(int index)
            {
                var attempt = new InstallerTransfer(index, cancellation);
                attempts.Add(attempt);
                current[index] = attempt;
                attempt.Result = RunInstallerTransferAsync(transfer, attempt, (bytes, position) =>
                {
                    Interlocked.Exchange(ref attempt.Bytes, bytes);
                    Interlocked.Exchange(ref attempt.Position, position);
                    lock (progressLock)
                    {
                        if (index == selectedIndex) PublishProgress(position);
                    }
                });
                return attempt;
            }

            /// <summary>Resumes deferred mirrors after a primary failure or starts the next untried mirror.</summary>
            InstallerTransfer StartMirror(bool fallback)
            {
                while (fallback && deferredMirrors.Count > 0)
                {
                    var index = deferredMirrors.Dequeue();
                    if (available(index)) return Start(index);
                }
                while (nextMirror <= 2)
                {
                    var index = nextMirror++;
                    if (available(index)) return Start(index);
                }
                return null;
            }

            CancellationTokenSource sample = null;
            Task tick = null;

            void ResetTick()
            {
                sample?.Cancel();
                sample?.Dispose();
                sample = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                tick = nextSecond(sample.Token);
            }

            try
            {
                var primary = available(0) ? Start(0) : null;
                InstallerTransfer mirror = null;
                if (primary != null) selected?.Invoke(0);
                else
                {
                    mirror = StartMirror(fallback: true);
                    if (mirror != null) Select(mirror.Index);
                }
                var pausedPrimary = false;
                var previousPrimary = 0L;
                var previousMirror = 0L;
                var lead = new MirrorSpeedLead();
                var mirrorIntervals = 0;
                ResetTick();
                while (true)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (primary != null && primary.Result.IsCompleted)
                    {
                        var failure = await primary.Result.ConfigureAwait(false);
                        if (failure == null) return 0;
                        failed?.Invoke(primary.Index, failure);
                        primary = null;
                        if (mirror == null)
                        {
                            mirror = StartMirror(fallback: true);
                            previousMirror = 0;
                            mirrorIntervals = 0;
                            ResetTick();
                        }
                        if (mirror != null) Select(mirror.Index);
                    }

                    var mirrorFailed = false;
                    if (mirror != null && mirror.Result.IsCompleted)
                    {
                        var failure = await mirror.Result.ConfigureAwait(false);
                        if (failure == null)
                        {
                            Select(mirror.Index);
                            return mirror.Index;
                        }
                        failed?.Invoke(mirror.Index, failure);
                        mirrorFailed = true;
                        mirror = null;
                    }

                    var primaryRecovered = false;
                    if (tick.IsCompleted)
                    {
                        await tick.ConfigureAwait(false);
                        var totalPrimary = primary == null ? 0 : Interlocked.Read(ref primary.Bytes);
                        var primaryDelta = Math.Max(0, totalPrimary - previousPrimary);
                        primaryRecovered = primary != null && primaryDelta >= minimumBytesPerSecond;
                        previousPrimary = totalPrimary;
                        if (mirror == null)
                        {
                            if (nextMirror == 1 && primary != null && primaryDelta < minimumBytesPerSecond)
                            {
                                mirror = StartMirror(fallback: false);
                                previousPrimary = Interlocked.Read(ref primary.Bytes);
                                if (mirror != null) previousMirror = Interlocked.Read(ref mirror.Bytes);
                            }
                        }
                        else if (primary != null)
                        {
                            var totalMirror = Interlocked.Read(ref mirror.Bytes);
                            var mirrorDelta = Math.Max(0, totalMirror - previousMirror);
                            previousMirror = totalMirror;
                            mirrorIntervals++;
                            var mirrorWins = lead.Observe(primaryDelta, mirrorDelta);
                            var comparisonExpired = mirrorWins == null && mirrorIntervals >= Math.Max(2, comparisonSeconds);
                            if (primaryRecovered || mirrorWins == false || comparisonExpired)
                            {
                                mirror.Stop.Cancel();
                                if (await mirror.Result.ConfigureAwait(false) == null)
                                {
                                    Select(mirror.Index);
                                    return mirror.Index;
                                }
                                deferredMirrors.Enqueue(mirror.Index);
                                mirror = null;
                                if (comparisonExpired && totalMirror == 0 && totalPrimary > 0 && !primaryRecovered)
                                {
                                    mirror = StartMirror(fallback: false);
                                    lead = new MirrorSpeedLead();
                                    mirrorIntervals = 0;
                                    previousPrimary = Interlocked.Read(ref primary.Bytes);
                                    previousMirror = mirror == null ? 0 : Interlocked.Read(ref mirror.Bytes);
                                }
                            }
                            else if (mirrorWins == true)
                            {
                                primary.Stop.Cancel();
                                if (await primary.Result.ConfigureAwait(false) == null) return primary.Index;
                                primary = null;
                                pausedPrimary = true;
                                Select(mirror.Index);
                            }
                        }
                        if (!mirrorFailed) ResetTick();
                    }

                    if (mirrorFailed)
                    {
                        if (pausedPrimary)
                        {
                            primary = Start(0);
                            pausedPrimary = false;
                        }
                        if (primary != null) Select(primary.Index);
                        lead = new MirrorSpeedLead();
                        previousMirror = 0;
                        mirrorIntervals = 0;
                        if (!primaryRecovered)
                        {
                            mirror = StartMirror(fallback: primary == null);
                            if (mirror != null)
                            {
                                previousMirror = Interlocked.Read(ref mirror.Bytes);
                                if (primary == null) Select(mirror.Index);
                            }
                        }
                        previousPrimary = primary == null ? 0 : Interlocked.Read(ref primary.Bytes);
                        ResetTick();
                    }

                    if (primary == null && mirror == null)
                        throw new InstallerSourcesExhaustedException();
                    var pending = new List<Task>(3) { tick };
                    if (primary != null) pending.Add(primary.Result);
                    if (mirror != null) pending.Add(mirror.Result);
                    await Task.WhenAny(pending).ConfigureAwait(false);
                }
            }
            finally
            {
                sample?.Cancel();
                sample?.Dispose();
                foreach (var attempt in attempts)
                    if (!attempt.Result.IsCompleted) attempt.Stop.Cancel();
                try { await Task.WhenAll(attempts.Select(attempt => attempt.Result)).ConfigureAwait(false); }
                finally { foreach (var attempt in attempts) attempt.Dispose(); }
            }
        }

        /// <summary>Turns expected transport failures into results while retaining caller cancellation.</summary>
        private static async Task<Exception> RunInstallerTransferAsync(
            Func<int, Action<long, long>, CancellationToken, Task> transfer, InstallerTransfer attempt, Action<long, long> progress)
        {
            try
            {
                await transfer(attempt.Index, progress, attempt.Stop.Token).ConfigureAwait(false);
                return null;
            }
            catch (Exception error) when (IsSourceFailure(error, CancellationToken.None))
            {
                return error;
            }
        }

        /// <summary>Uses two full, adjacent winning intervals and a twofold aggregate throughput lead.</summary>
        private sealed class MirrorSpeedLead
        {
            private long github;
            private long mirror;

            /// <summary>Elects a route after two complete positive intervals, discarding any unmatched interval.</summary>
            public bool? Observe(long githubBytes, long mirrorBytes)
            {
                if (githubBytes == 0 || mirrorBytes == 0)
                {
                    github = 0;
                    mirror = 0;
                    return null;
                }
                bool? result = github == 0 ? (bool?)null :
                    mirrorBytes > githubBytes && mirror > github && (mirrorBytes + mirror) / 2 >= githubBytes + github;
                github = githubBytes;
                mirror = mirrorBytes;
                return result;
            }
        }

        /// <summary>Downloads and verifies one HTTPS response, reusing an existing partial when allowed.</summary>
        private async Task DownloadHttpsPartialAsync(InstallManifest manifest, InstallFile file, DownloadSource source,
            string partial, bool resume, Action<long, long> progress, CancellationToken cancellation,
            Func<string, FileMode, FileStream> openPartial, Action<string> diagnostic, bool installerPayload = false)
        {
            var sourceIndex = Array.IndexOf(configuration.Sources, source) + 1;
            var watch = diagnostic == null ? null : Stopwatch.StartNew();
            var offset = 0L;
            if (resume && File.Exists(partial))
            {
                offset = new FileInfo(partial).Length;
                if (offset == file.Size && InstallManifest.Matches(partial, file)) return;
                if (offset >= file.Size)
                {
                    File.Delete(partial);
                    offset = 0;
                }
            }
            long receivedBytes = 0;
            using var firstByte = installerPayload ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : null;
            firstByte?.CancelAfter(TimeSpan.FromSeconds(InstallerFirstByteSeconds));
            var startupToken = firstByte?.Token ?? cancellation;
            try
            {
                using var response = await OpenAsync(source.AssetUri(manifest, file), offset == 0 ? (long?)null : offset,
                    null, installerPayload ? InstallerFirstByteSeconds : configuration.ProbeTimeoutSeconds,
                    startupToken, diagnostic, sourceIndex, installerPayload).ConfigureAwait(false);
                if (offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (response.Content.Headers.ContentRange?.From != offset || response.Content.Headers.ContentRange.Length != file.Size)
                        throw new InvalidDataException(T("断点续传范围无效."));
                }
                else
                {
                    if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException(T("下载响应无效."));
                    offset = 0;
                }
                var expected = file.Size - offset;
                if (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value != expected)
                    throw new InvalidDataException(T("下载文件长度无效."));
                var mode = offset == 0 ? FileMode.Create : FileMode.Append;
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = openPartial == null
                    ? new FileStream(partial, mode, FileAccess.Write, FileShare.None)
                    : openPartial(partial, mode))
                {
                    var buffer = new byte[64 * 1024];
                    long received = offset;
                    while (true)
                    {
                        var firstRead = firstByte != null && receivedBytes == 0;
                        var count = installerPayload
                            ? await ReadInstallerPayloadAsync(input, buffer, firstRead, firstRead ? startupToken : cancellation).ConfigureAwait(false)
                            : await ReadWithTimeoutAsync(input, buffer, buffer.Length, 20, cancellation).ConfigureAwait(false);
                        if (count == 0) break;
                        if (firstRead)
                        {
                            startupToken.ThrowIfCancellationRequested();
                            firstByte.CancelAfter(Timeout.InfiniteTimeSpan);
                        }
                        receivedBytes += count;
                        received += count;
                        if (received > file.Size) throw new InvalidDataException(T("下载文件超过清单大小."));
                        await output.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
                        progress?.Invoke(receivedBytes, received);
                    }
                    if (received != file.Size)
                    {
                        var message = T("下载中断, 已保留断点供备用源或下次重试.");
                        if (installerPayload) throw new InstallerPayloadTransientException(message);
                        throw new IOException(message);
                    }
                }
            }
            catch (OperationCanceledException error) when (installerPayload && firstByte.IsCancellationRequested &&
                !cancellation.IsCancellationRequested)
            {
                throw new InstallerPayloadTransientException(T("下载连接长时间没有返回数据."), error);
            }
            if (!InstallManifest.Matches(partial, file))
            {
                File.Delete(partial);
                throw new InvalidDataException(T("下载文件 SHA-256 校验失败."));
            }
            if (diagnostic != null) ReportDiagnostic(diagnostic, string.Format(CultureInfo.InvariantCulture,
                "phase=transport-verified;bytes={0};receivedBytes={1};elapsedMs={2};sourceIndex={3}",
                file.Size, receivedBytes, watch.ElapsedMilliseconds, sourceIndex));
        }

        /// <summary>Classifies network read failures before returning to local file staging.</summary>
        private static async Task<int> ReadInstallerPayloadAsync(Stream stream, byte[] buffer, bool firstRead,
            CancellationToken cancellation)
        {
            try
            {
                return await ReadWithTimeoutAsync(stream, buffer, buffer.Length,
                    firstRead ? InstallerFirstByteSeconds : 20, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (IsTransientInstallerNetworkFailure(error, cancellation))
            {
                throw new InstallerPayloadTransientException(T("下载中断, 已保留断点供备用源或下次重试."), error);
            }
        }

        /// <summary>Moves the authenticated complete transport into the cache after honoring cancellation.</summary>
        private static void CommitVerifiedPartial(string partial, string destination, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(destination)) File.Delete(destination);
            File.Move(partial, destination);
        }

        /// <summary>Buffers only a signed archive and verifies its whole HTTP body before opening an output file.</summary>
        private async Task DownloadPinnedDogeAsync(Uri asset, InstallFile file, string partial,
            Action<long, long> progress, CancellationToken cancellation)
        {
            ValidateReleaseDestination(new Uri("https://" + DogeHost + "/stable/manifest.json"), asset);
            if (!CanUsePinnedDogePath(asset, file))
                throw new InvalidDataException("Unexpected Doge component path.");
            var uri = new UriBuilder(asset) { Scheme = Uri.UriSchemeHttp, Port = 80 }.Uri;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(configuration.ProbeTimeoutSeconds));
                using (var response = await componentHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK ||
                        (response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength != file.Size))
                        throw new InvalidDataException("Invalid Doge component response.");
                    // No redirects or range reuse on the HTTP leg.
                    using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var hash = System.Security.Cryptography.SHA256.Create())
                    {
                        var blocks = new List<byte[]>();
                        long remaining = file.Size;
                        while (remaining > 0)
                        {
                            var block = new byte[(int)Math.Min(remaining, 65536)];
                            var used = 0;
                            while (used < block.Length)
                            {
                                var count = await ReadWithTimeoutAsync(input, block, block.Length - used, 20, cancellation, used).ConfigureAwait(false);
                                if (count == 0) throw new EndOfStreamException();
                                used += count;
                                var received = file.Size - remaining + used;
                                progress?.Invoke(received, received);
                            }
                            hash.TransformBlock(block, 0, used, block, 0);
                            blocks.Add(block);
                            remaining -= used;
                        }
                        if (await ReadWithTimeoutAsync(input, new byte[1], 1, 20, cancellation).ConfigureAwait(false) != 0)
                            throw new InvalidDataException("Oversize Doge component.");
                        hash.TransformFinalBlock(new byte[0], 0, 0);
                        if (!BitConverter.ToString(hash.Hash).Replace("-", "").Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Doge component SHA-256 mismatch.");
                        using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                            foreach (var block in blocks)
                                await output.WriteAsync(block, 0, block.Length, cancellation).ConfigureAwait(false);
                        if (!InstallManifest.Matches(partial, file)) throw new InvalidDataException("Staged component mismatch.");
                        cancellation.ThrowIfCancellationRequested();
                    }
                }
            }
        }

        /// <summary>Limits the historical HTTP fallback to signed objects under its original legacy path.</summary>
        private static bool CanUsePinnedDogePath(Uri asset, InstallFile file)
        {
            return asset.Host == DogeHost && asset.AbsolutePath.EndsWith("/" + file.Sha256 + ".bin", StringComparison.Ordinal) &&
                Regex.IsMatch(asset.AbsolutePath, @"\A/releases/[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}/[a-f0-9]{64}\.bin\z");
        }

        /// <summary>Measures a bounded transfer including connection latency, without relying on HEAD requests.</summary>
        private async Task<double> ProbeAsync(Uri uri, long size, CancellationToken cancellation)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(configuration.ProbeTimeoutSeconds));
                var watch = Stopwatch.StartNew();
                var limit = (int)Math.Min(configuration.ProbeBytes, size);
                using (var response = await OpenAsync(uri, 0, Math.Max(0, limit - 1), configuration.ProbeTimeoutSeconds, deadline.Token).ConfigureAwait(false))
                using (var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                {
                    if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
                        throw new IOException(T("测速响应无效."));
                    var buffer = new byte[64 * 1024];
                    var received = 0;
                    try
                    {
                        while (received < limit)
                        {
                            var count = await ReadWithTimeoutAsync(stream, buffer, Math.Min(buffer.Length, limit - received),
                                configuration.ProbeTimeoutSeconds, deadline.Token).ConfigureAwait(false);
                            if (count == 0) throw new IOException(T("测速文件未完整返回."));
                            received += count;
                        }
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && received > 0) { }
                    return received / Math.Max(0.001, watch.Elapsed.TotalSeconds);
                }
            }
        }

        /// <summary>Reads metadata with a strict byte cap and a single end-to-end timeout.</summary>
        private async Task<byte[]> ReadSmallAsync(Uri uri, int maximum, CancellationToken cancellation)
        {
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(configuration.ProbeTimeoutSeconds));
                using (var response = await OpenAsync(uri, null, null, configuration.ProbeTimeoutSeconds, deadline.Token).ConfigureAwait(false))
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[Math.Min(16 * 1024, maximum + 1)];
                    int count;
                    while ((count = await ReadWithTimeoutAsync(input, buffer, Math.Min(buffer.Length, maximum + 1 - (int)output.Length),
                        configuration.ProbeTimeoutSeconds, deadline.Token).ConfigureAwait(false)) != 0)
                    {
                        if (output.Length + count > maximum) throw new InvalidDataException(T("远程元数据过大."));
                        output.Write(buffer, 0, count);
                    }
                    return output.ToArray();
                }
            }
        }

        /// <summary>Follows bounded redirects while validating every destination and preserving HTTP ranges.</summary>
        private async Task<HttpResponseMessage> OpenAsync(Uri uri, long? from, long? to, int timeoutSeconds, CancellationToken cancellation,
            Action<string> diagnostic = null, int sourceIndex = 0, bool installerPayload = false)
        {
            var origin = uri;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                for (var redirects = 0; redirects <= 8; redirects++)
                {
                    ValidateUri(uri);
                    if (configuration.SelectionPolicy == "primary-speed") ValidateReleaseDestination(origin, uri);
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {
                        if (from.HasValue) request.Headers.Range = new RangeHeaderValue(from, to);
                        HttpResponseMessage response;
                        try
                        {
                            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                        }
                        catch (Exception error) when (installerPayload && IsTransientInstallerNetworkFailure(error, cancellation))
                        {
                            throw new InstallerPayloadTransientException(error.Message, error);
                        }
                        var code = (int)response.StatusCode;
                        if (code >= 300 && code < 400 && response.Headers.Location != null)
                        {
                            uri = new Uri(uri, response.Headers.Location);
                            response.Dispose();
                            continue;
                        }
                        if (diagnostic != null) ReportDiagnostic(diagnostic, string.Format(CultureInfo.InvariantCulture,
                            "phase=http-response;https={0};httpStatus={1};sourceIndex={2}{3}",
                            uri.Scheme == Uri.UriSchemeHttps ? 1 : 0, code, sourceIndex,
                            code >= 300 && code < 400 ? ";redirect=1" : ""));
                        if (installerPayload && IsTransientInstallerHttpStatus(code))
                        {
                            response.Dispose();
                            throw new InstallerPayloadTransientException("HTTP " + code.ToString(CultureInfo.InvariantCulture));
                        }
                        try { response.EnsureSuccessStatusCode(); return response; }
                        catch { response.Dispose(); throw; }
                    }
                }
            }
            throw new IOException(T("下载重定向过多."));
        }

        /// <summary>Allows retry for request timeouts, throttling and temporary upstream HTTP failures.</summary>
        private static bool IsTransientInstallerHttpStatus(int status)
        {
            return status == 408 || status == 429 || status == 500 || status == 502 || status == 503 || status == 504;
        }

        /// <summary>Separates interrupted I/O from TLS trust, permission and protocol failures.</summary>
        private static bool IsTransientInstallerNetworkFailure(Exception error, CancellationToken cancellation)
        {
            if (cancellation.IsCancellationRequested) return false;
            for (var cause = error; cause != null; cause = cause.InnerException)
            {
                if (cause is System.Security.Authentication.AuthenticationException) return false;
                if (cause is WebException web)
                    return web.Status == WebExceptionStatus.Timeout || web.Status == WebExceptionStatus.ConnectFailure ||
                        web.Status == WebExceptionStatus.NameResolutionFailure || web.Status == WebExceptionStatus.ProxyNameResolutionFailure ||
                        web.Status == WebExceptionStatus.ReceiveFailure || web.Status == WebExceptionStatus.SendFailure ||
                        web.Status == WebExceptionStatus.ConnectionClosed || web.Status == WebExceptionStatus.KeepAliveFailure;
                if (cause is System.Net.Sockets.SocketException socket)
                    return socket.SocketErrorCode == System.Net.Sockets.SocketError.TimedOut ||
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionReset ||
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionAborted ||
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused ||
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.NetworkUnreachable ||
                        socket.SocketErrorCode == System.Net.Sockets.SocketError.HostUnreachable;
            }
            return error is OperationCanceledException || error is IOException && !(error is InvalidDataException);
        }

        /// <summary>Isolates optional diagnostic sinks so they cannot change transfer, cancellation or recovery behavior.</summary>
        internal static void ReportDiagnostic(Action<string> diagnostic, string record)
        {
            try { diagnostic?.Invoke(record); }
            catch (Exception) { }
        }

        /// <summary>Closes stalled reads even when the framework network stream does not promptly cancel.</summary>
        private static async Task<int> ReadWithTimeoutAsync(Stream stream, byte[] buffer, int count, int seconds, CancellationToken cancellation, int offset = 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = stream.ReadAsync(buffer, offset, count, cancellation);
            if (await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(seconds), cancellation)).ConfigureAwait(false) != read)
            {
                stream.Dispose();
                cancellation.ThrowIfCancellationRequested();
                throw new IOException(T("下载连接长时间没有返回数据."));
            }
            return await read.ConfigureAwait(false);
        }

        /// <summary>Rejects non-HTTPS endpoints, embedded credentials, and redirect downgrades.</summary>
        private void ValidateUri(Uri uri)
        {
            if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
                throw new InvalidDataException(T("下载地址必须使用不含账号信息的 HTTPS."));
        }

        internal static void ValidateReleaseSources(SourceConfiguration source)
        {
            var github = "https://github.com" + GitHubReleasePath;
            var sources = source.Sources;
#if FAST_INSTALLER_CURRENT_USER_ONLY
            if (sources == null || sources.Length != 3 ||
                !MatchesReleaseSource(sources[0], "https://github.com/mmsan/fastgoto-releases/raw/refs/heads/current-user-stable/manifest-envelope.json", github + "download/current-user-{version}/") ||
                !MatchesReleaseSource(sources[1], "https://" + DogeHost + "/current-user/stable/manifest-envelope.json", "https://" + DogeHost + "/current-user/releases/{version}/") ||
                !MatchesReleaseSource(sources[2], "https://" + CosHost + "/current-user/stable/manifest-envelope.json", "https://" + CosHost + "/current-user/releases/{version}/"))
#else
            if (sources == null || sources.Length != 3 ||
                !MatchesReleaseSource(sources[0], github + "latest/download/manifest.json", github + "download/{version}/") ||
                !MatchesReleaseSource(sources[1], "https://" + DogeHost + "/stable/manifest.json", "https://" + DogeHost + "/releases/{version}/") ||
                !MatchesReleaseSource(sources[2], "https://" + CosHost + "/stable/manifest.json", "https://" + CosHost + "/releases/{version}/"))
#endif
                throw new InvalidDataException("Unexpected official release sources.");
        }

        private static bool MatchesReleaseSource(DownloadSource source, string manifest, string assets)
        {
            return source != null && source.ManifestUrl == manifest && source.AssetBaseUrl == assets;
        }

        /// <summary>Cloud mirrors stay on their custom host. Only GitHub may use its release asset service.</summary>
        internal static void ValidateReleaseDestination(Uri origin, Uri target)
        {
#if FAST_INSTALLER_CURRENT_USER_ONLY
            const string cloudPrefix = "/current-user";
            const string githubPrefix = GitHubReleasePath + "download/current-user-";
            const string stableManifest = "/stable/manifest-envelope.json";
#else
            const string cloudPrefix = "";
            const string githubPrefix = GitHubReleasePath;
            const string stableManifest = "/stable/manifest.json";
#endif
            if (target.IsAbsoluteUri && target.Scheme == Uri.UriSchemeHttps && target.IsDefaultPort &&
                target.UserInfo.Length == 0 && target.Fragment.Length == 0)
            {
#if FAST_INSTALLER_CURRENT_USER_ONLY
                const string stableRef = "/mmsan/fastgoto-releases/raw/refs/heads/current-user-stable/";
                const string rawRef = "/mmsan/fastgoto-releases/refs/heads/current-user-stable/";
                var index = origin.AbsolutePath.EndsWith("/" + VersionIndexName, StringComparison.Ordinal);
                var metadata = index ? VersionIndexName : "manifest-envelope.json";
                if (origin.Host == "github.com" && origin.AbsolutePath == stableRef + metadata && target.Query.Length == 0 &&
                    ((target.Host == "github.com" && target.AbsolutePath == origin.AbsolutePath) ||
                     (target.Host == "raw.githubusercontent.com" && target.AbsolutePath == rawRef + metadata))) return;
                if (index)
                {
                    if ((origin.Host == DogeHost || origin.Host == CosHost) && origin.Host == target.Host &&
                        origin.AbsolutePath == cloudPrefix + "/stable/" + VersionIndexName &&
                        target.AbsolutePath == origin.AbsolutePath && target.Query.Length == 0) return;
                    throw new InvalidDataException("The version index URL is outside the permitted source.");
                }
#endif
                if (origin.Host == "github.com" && origin.AbsolutePath.StartsWith(githubPrefix, StringComparison.Ordinal))
                {
                    if ((target.Host == "github.com" && target.Query.Length == 0 &&
                          target.AbsolutePath.StartsWith(githubPrefix, StringComparison.Ordinal)) ||
                        target.Host == "release-assets.githubusercontent.com") return;
                }
                else if ((origin.Host == DogeHost || origin.Host == CosHost) && target.Host == origin.Host &&
                    target.Query.Length == 0 && (target.AbsolutePath == cloudPrefix + stableManifest ||
                    target.AbsolutePath == cloudPrefix + "/stable/manifest.sig" || target.AbsolutePath.StartsWith(cloudPrefix + "/releases/", StringComparison.Ordinal)))
                {
                    return;
                }
            }
            throw new InvalidDataException("The official release URL is outside the permitted source.");
        }

        /// <summary>Distinguishes source failures from explicit user cancellation and programming errors.</summary>
        private static bool IsSourceFailure(Exception error, CancellationToken cancellation)
        {
            return !cancellation.IsCancellationRequested && (error is IOException || error is HttpRequestException ||
                error is OperationCanceledException || error is InvalidDataException || error is System.Security.Cryptography.CryptographicException ||
                error is SerializationException || error is FormatException);
        }

        /// <summary>Releases all outstanding network connections.</summary>
        public void Dispose()
        {
            regionHttp.Dispose();
            componentHttp.Dispose();
            client.Dispose();
        }
    }
}
