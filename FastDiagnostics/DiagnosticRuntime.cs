using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using FastGoTo.Testing;
using FastBroker;
using Microsoft.Win32.SafeHandles;

namespace FastDiagnostics
{
    /// <summary>Expands authenticated archives into an independently validated inherited per-user execution tree.</summary>
    internal sealed class DiagnosticRuntime : IDisposable
    {
        private readonly InstallationScope scope = InstallationScope.CurrentUser;
        private readonly Dictionary<string, SafeFileHandle> executionDirectories =
            new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SafeFileHandle> sourceDirectories =
            new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private string[] requiredRuntimeFiles;
        private static readonly string[] DefaultDirectories = {
            "bin", "bin/data", "bin/event", "bin/hotkey", "bin/shortcut", "fast-notes", "bat", "Logs"
        };
        private StreamWriter log;
        private bool publisherTestMode;
        private readonly List<string> pendingLog = new List<string>();
        private PublisherTestRootAdmission publisherCacheAdmission;
        private PublisherTestRootAdmission publisherRunAdmission;
        private long phaseStarted;
        private int copiedFiles;
        private long copiedBytes;
        internal string FailureCode { get; private set; } = "DIAG_TOKEN";

        /// <summary>Authenticates the input, prepares or reuses one private cache, and optionally waits for its owned Host.</summary>
        internal int Run(string packageRoot, bool prepareOnly, bool automaticSearch = false, string cacheRoot = null, string searchLocale = null, string testConfig = null,
            string testRootMode = null, bool publisherTestPrepare = false)
        {
            publisherTestMode = ValidateArguments(prepareOnly, automaticSearch, cacheRoot, searchLocale, testConfig, testRootMode, publisherTestPrepare);
            scope.DemandToken();
            string local = null;
            if (!publisherTestMode)
            {
                // The ordinary launcher retains its original Known Folder and inherited ACL refusal policy.
                FailureCode = "DIAG_EXECUTION_PARENT";
                local = Canonical(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
                LockExecutionDirectory(local);
                scope.ValidateDirectory(local);
                if (testConfig != null) testConfig = ValidateTestConfigurationPath(testConfig, local);
                OpenLog(local, testConfig);
            }
            FailureCode = "DIAG_LAUNCHER_ROOT";
            string executable = Canonical(Assembly.GetExecutingAssembly().Location);
            using (var launcherFile = OpenExecutionFile(executable)) { }
            Directory.SetCurrentDirectory(Path.GetDirectoryName(executable));
            Begin("manifest", "DIAG_MANIFEST");
            string source = packageRoot == null ? Path.GetDirectoryName(executable) : Canonical(packageRoot);
            byte[] manifestBytes;
            byte[] signature;
            using (var input = OpenSourceFile(Path.Combine(source, "diagnostic-manifest.json")))
                manifestBytes = ReadBounded(input, DiagnosticManifest.MaximumBytes);
            using (var input = OpenSourceFile(Path.Combine(source, "diagnostic-manifest.sig")))
                signature = ReadBounded(input, 2048);
            var manifest = DiagnosticManifest.Verify(manifestBytes, signature);
            if (publisherTestMode) RequirePublisherTestManifest(manifest);
            if (!prepareOnly && manifest.PrivateInstrumentation != null && manifest.PrivateInstrumentation.RequiresTestConfig && testConfig == null)
                throw new DiagnosticFailure("DIAG_TEST_CONFIG_REQUIRED");
            var launcher = manifest.Files.SingleOrDefault(file => file.Path == "FastGoToDiagnostics.exe");
            if (launcher == null || !string.Equals(Path.GetFileName(executable), launcher.Path, StringComparison.Ordinal))
                throw new DiagnosticFailure("DIAG_LAUNCHER_IDENTITY");
            using (var input = OpenExecutionFile(executable)) VerifySource(input, launcher);
            var archives = manifest.GetArchives();
            byte[] completion = manifest.CompletionBytes();
            string hash = DiagnosticManifest.Hash(completion);
            string cacheId = hash.Substring(0, 24);
            int expandedFiles = archives.Sum(archive => archive.ExpandedFiles);
            long expandedBytes = archives.Sum(archive => archive.ExpandedBytes);
            End("manifest", "OK", expandedFiles, expandedBytes);
            FailureCode = "DIAG_EXECUTION_PARENT";
            if (!publisherTestMode && Exists(Path.Combine(local, "FastGoTo", "Publisher", "workspace.json")) &&
                (cacheRoot == null || string.Equals(Path.GetPathRoot(Canonical(cacheRoot)),
                    Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase)))
                throw new DiagnosticFailure("DIAG_CACHE_ROOT_REQUIRED");
            string parent = publisherTestMode ? PublisherTestRootGuard.Canonical(cacheRoot) :
                cacheRoot == null ? Path.Combine(local, "FastGoToDiagnosticRuns") : Canonical(cacheRoot);
            if (parent.Length <= Path.GetPathRoot(parent).Length) throw new DiagnosticFailure("DIAG_EXECUTION_PARENT");
            if (IsWithin(parent, source) || IsWithin(source, parent)) throw new DiagnosticFailure("DIAG_EXECUTION_PARENT");
            if (publisherTestMode)
            {
                // The cache owner can differ from the launcher owner. No bootstrap is read to discover it.
                FailureCode = "DIAG_PUBLISHER_OWNER";
                publisherCacheAdmission = PublisherTestRootGuard.AcquireOwnerForDirectory(Path.GetDirectoryName(parent));
                if (!string.Equals(parent, Path.Combine(publisherCacheAdmission.OwnerRoot, "diagnostic-cache"), StringComparison.OrdinalIgnoreCase))
                    throw new DiagnosticFailure("DIAG_PUBLISHER_CACHE_ROOT");
            }
            string runtime;
            Begin("archive-verify", "DIAG_ARCHIVE_VERIFY");
            var archiveInputs = new List<FileStream>();
            var zips = new List<ZipArchive>();
            try
            {
                var members = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var archive in archives)
                {
                    var input = OpenSourceFile(Path.Combine(source, archive.Path));
                    archiveInputs.Add(input);
                    VerifyArchive(input, archive);
                    var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
                    zips.Add(zip);
                    var entries = ValidateArchive(zip, archive, manifest.SchemaVersion == 3);
                    DiagnosticManifest.ValidatePaths(members.Keys.Concat(entries.Keys));
                    foreach (var entry in entries) members.Add(entry.Key, entry.Value);
                }
                ValidateRuntimeInventory(members);
                End("archive-verify", "OK", archives.Length, archives.Sum(archive => archive.Size));
                Begin("cache", "DIAG_EXECUTION_PARENT");
                EnsureExecutionDirectory(parent);
                using (var preparationLock = AcquirePreparationLock(Path.Combine(parent, hash + ".lock")))
                {
                    string pointer = Path.Combine(parent, hash + ".current");
                    string cache;
                    bool publishPointer = false;
                    if (Exists(pointer))
                    {
                        using (var input = OpenExecutionFile(pointer))
                        {
                            string name = Encoding.ASCII.GetString(ReadBounded(input, 100));
                            if (!Regex.IsMatch(name, @"\A" + cacheId + @"(?:-[a-f0-9]{16})?\n\z"))
                                throw new DiagnosticFailure("DIAG_CACHE_POINTER");
                            cache = Path.Combine(parent, name.TrimEnd('\n'));
                        }
                        RequireCompleteCache(cache, completion, members);
                        End("cache", "HIT", expandedFiles, expandedBytes);
                    }
                    else
                    {
                        bool complete = false;
                        cache = Path.Combine(parent, cacheId);
                        if (Exists(cache))
                        {
                            LockExecutionDirectory(cache);
                            scope.ValidateDirectory(cache);
                            if (Exists(Path.Combine(cache, "READY")))
                            {
                                RequireCompleteCache(cache, completion, members);
                                complete = true;
                            }
                            else
                            {
                                int entries = 0;
                                ValidateIncompleteCache(cache, ref entries);
                                if (Directory.EnumerateDirectories(parent, cacheId + "-*")
                                    .Where(path => Regex.IsMatch(Path.GetFileName(path), @"\A" + cacheId + @"-[a-f0-9]{16}\z"))
                                    .Take(2).Count() == 2) throw new DiagnosticFailure("DIAG_CACHE_RETRY_LIMIT");
                                cache = Path.Combine(parent, cacheId + "-" + Guid.NewGuid().ToString("N").Substring(0, 16));
                            }
                        }
                        if (!complete)
                        {
                            if (Exists(cache)) throw new DiagnosticFailure("DIAG_CACHE_COLLISION");
                            EnsureExecutionDirectory(cache);
                            WriteNewFile(Path.Combine(cache, "MANIFEST"), completion);
                            string destination = Path.Combine(cache, "runtime");
                            EnsureExecutionDirectory(destination);
                            End("cache", "MISS", expandedFiles, expandedBytes);
                            Begin("archive-extract", "DIAG_ARCHIVE_EXTRACT");
                            for (int index = 0; index < archives.Length; index++)
                                ExtractArchive(zips[index], destination, archives[index]);
                            foreach (string directory in DefaultDirectories)
                                EnsureExecutionDirectory(Path.Combine(destination, directory.Replace('/', '\\')));
                            ValidateRuntimeStartup(destination, members);
                            scope.ValidateDirectory(destination);
                            PublishNewMarker(Path.Combine(cache, "READY"), completion);
                            End("archive-extract", "OK", copiedFiles, copiedBytes);
                        }
                        else End("cache", "HIT", expandedFiles, expandedBytes);
                        publishPointer = true;
                    }
                    if (publishPointer)
                        PublishNewMarker(pointer, Encoding.ASCII.GetBytes(Path.GetFileName(cache) + "\n"));
                    runtime = Path.Combine(cache, "runtime");
                    LockExecutionDirectory(runtime);
                    scope.ValidateDirectory(runtime);
                }
            }
            finally
            {
                foreach (var zip in zips) zip.Dispose();
                foreach (var input in archiveInputs) input.Dispose();
            }
            ReleaseSourceDirectories();
            Log("prepared", "OK", clock.ElapsedMilliseconds, expandedFiles, expandedBytes);
            if (prepareOnly && !publisherTestMode) return 0;
            if (testConfig != null)
            {
                // This opt-in belongs only to signed private diagnostic bytes, never the installation-feed Host.
                if (!automaticSearch || searchLocale != null || manifest.PrivateInstrumentation == null ||
                    !manifest.PrivateInstrumentation.PrivateTestOnly || !manifest.PrivateInstrumentation.RequiresTestConfig ||
                    !Regex.IsMatch(manifest.PrivateInstrumentation.HostSha256 ?? "", @"\A[a-f0-9]{64}\z"))
                    throw new DiagnosticFailure("DIAG_TEST_HOST_REQUIRED");

            }
            if (!publisherTestMode) Begin("launch", "DIAG_HOST_START");
            else FailureCode = "DIAG_HOST_START";
            using (var hostFile = OpenExecutionFile(Path.Combine(runtime, "FastGoTo.exe")))
            {
                if (testConfig != null || publisherTestMode) {
                    using (var hashAlgorithm = SHA256.Create())
                        if (DiagnosticManifest.Hex(hashAlgorithm.ComputeHash(hostFile)) != manifest.PrivateInstrumentation.HostSha256)
                            throw new DiagnosticFailure("DIAG_TEST_HOST_IDENTITY");
                    hostFile.Position = 0;
                }
                if (publisherTestMode)
                {
                    // The held authenticated Host, not the signed launcher or caller's JSON, selects the run owner.
                    FailureCode = "DIAG_PUBLISHER_OWNER";
                    publisherRunAdmission = PublisherTestRootGuard.AcquireOwner(Path.Combine(runtime, "FastGoTo.exe"));
                    if (!string.Equals(publisherRunAdmission.OwnerRoot, publisherCacheAdmission.OwnerRoot, StringComparison.OrdinalIgnoreCase))
                        throw new DiagnosticFailure("DIAG_PUBLISHER_OWNER");
                    if (publisherTestPrepare)
                    {
                        publisherRunAdmission.ValidateIdentity();
                        FlushPendingLogToError();
                        Console.Out.WriteLine("PUBLISHER_TEST_HOST_BASE64=" + Convert.ToBase64String(Encoding.UTF8.GetBytes(publisherRunAdmission.HostImagePath)));
                        return 0;
                    }
                    FailureCode = "DIAG_TEST_CONFIG";
                    testConfig = ValidatePublisherTestConfigurationPath(testConfig, publisherRunAdmission);
                    OpenLog(null, testConfig);
                    publisherRunAdmission.ValidateIdentity();
                }
                if (publisherTestMode) Begin("launch", "DIAG_HOST_START");
                var start = new ProcessStartInfo(Path.Combine(runtime, "FastGoTo.exe"),
                    testConfig != null ? "--test-config \"" + testConfig + "\"" + (publisherTestMode ? " --test-root-mode publisher" : "") :
                    automaticSearch ? "--benchmark-search" + (searchLocale == null ? "" : " --benchmark-search-locale " + searchLocale)
                        : "--show-after-release")
                {
                    WorkingDirectory = runtime,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                start.WindowStyle = ProcessWindowStyle.Hidden;
                start.RedirectStandardError = publisherTestMode;
                start.EnvironmentVariables["FAST_SEARCH_TIMING"] = "1";
                if (testConfig != null) start.EnvironmentVariables["FAST_TEST_AUTOMATIC_SEARCH"] = "1";
                else start.EnvironmentVariables.Remove("FAST_TEST_AUTOMATIC_SEARCH");
                using (var host = Process.Start(start))
                {
                    if (host == null) throw new DiagnosticFailure("DIAG_HOST_START");
                    Task<int> stderr = null;
                    string stamp = publisherTestMode ? "CORE_PROFILE_CREATED FastGoTo.Core.Test." + publisherRunAdmission.RunId : null;
                    Exception hostFailure = null;
                    try
                    {
                        if (publisherTestMode)
                        {
                            stderr = Task.Run(() => CountPublisherProfileStamps(host.StandardError, stamp));
                        }
                        End("launch", "OK", 1, 0);
                        FailureCode = "DIAG_HOST_WAIT";
                        if (automaticSearch && !host.WaitForExit(600000))
                        {
                            RequestOwnedHostExit(host);
                            if (testConfig != null && !host.WaitForExit(5000)) {
                                // The private test window rejects normal installation exit messages.
                                // Only this retained child handle can be terminated, never a name-based process lookup.
                                host.Kill();
                                host.WaitForExit(5000);
                            }
                            Log("host-timeout", host.WaitForExit(20000) ? "EXITED" : "EXIT_UNCONFIRMED", 0, 0, 0);
                            throw new DiagnosticFailure("DIAG_AUTOMATIC_SEARCH_TIMEOUT");
                        }
                        if (!automaticSearch) host.WaitForExit();
                        Log("host-exit", host.ExitCode == 0 ? "OK" : "HOST_NONZERO", 0, 0, 0);
                        return host.ExitCode;
                    }
                    catch (Exception error)
                    {
                        hostFailure = error;
                        throw;
                    }
                    finally
                    {
                        if (publisherTestMode)
                        {
                            try
                            {
                                StopOwnedPublisherHost(host);
                                CompletePublisherStderr(stderr, Console.Error, stamp);
                            }
                            catch (Exception) { if (hostFailure == null) throw; }
                        }
                    }
                }
            }
        }

        /// <summary>Drains Host stderr with bounded storage and counts at most two exact admitted profile stamps.</summary>
        internal static int CountPublisherProfileStamps(TextReader input, string expected)
        {
            var line = new char[expected.Length + 1];
            int length = 0;
            int value;
            int count = 0;
            while ((value = input.Read()) != -1)
            {
                if (value == '\n')
                {
                    int contentLength = length > 0 && length <= line.Length && line[length - 1] == '\r' ? length - 1 : length;
                    if (contentLength == expected.Length && string.CompareOrdinal(new string(line, 0, contentLength), expected) == 0)
                        count = Math.Min(2, count + 1);
                    length = 0;
                }
                else if (length < line.Length) line[length++] = (char)value;
                else length = line.Length + 1;
            }
            if (length == expected.Length && string.CompareOrdinal(new string(line, 0, length), expected) == 0)
                count = Math.Min(2, count + 1);
            return count;
        }

        /// <summary>Bounds pipe completion and forwards only counted stamps after Host exit.</summary>
        internal static void CompletePublisherStderr(Task<int> stderr, TextWriter output, string stamp)
        {
            if (stderr == null) return;
            try
            {
                if (!stderr.Wait(5000)) throw new DiagnosticFailure("DIAG_HOST_STDERR_TIMEOUT");
                for (int i = 0; i < stderr.Result; i++) output.WriteLine(stamp);
            }
            catch (AggregateException) { throw new DiagnosticFailure("DIAG_HOST_STDERR"); }
            catch (IOException) { throw new DiagnosticFailure("DIAG_HOST_STDERR"); }
        }

        /// <summary>Rejects implicit fallback and conflicting publisher selectors before any token or filesystem work.</summary>
        internal static bool ValidateArguments(bool prepareOnly, bool automaticSearch, string cacheRoot,
            string searchLocale, string testConfig, string testRootMode, bool publisherTestPrepare)
        {
            bool publisher = testRootMode == "publisher" || publisherTestPrepare;
            if (searchLocale != null && (!automaticSearch || prepareOnly || !IsCanonicalSearchLocale(searchLocale)) ||
                prepareOnly && automaticSearch || testRootMode != null && testRootMode != "publisher" ||
                testRootMode != null && (testConfig == null || !automaticSearch || prepareOnly || searchLocale != null) ||
                publisherTestPrepare && (!prepareOnly || automaticSearch || testConfig != null || testRootMode != null || searchLocale != null) ||
                publisher && string.IsNullOrWhiteSpace(cacheRoot) ||
                testConfig != null && (!automaticSearch || prepareOnly || searchLocale != null))
                throw new DiagnosticFailure("DIAG_ARGUMENTS");
            return publisher;
        }

        /// <summary>Keeps publisher pins alive through confirmed stop of the exact retained child, including launch/wait failures.</summary>
        private static void StopOwnedPublisherHost(Process host)
        {
            if (host.HasExited) return;
            RequestOwnedHostExit(host);
            if (!host.WaitForExit(5000)) host.Kill();
            // A requested kill is not evidence of exit. The controller retains its own timeout/cleanup owner.
            host.WaitForExit();
        }

        /// <summary>Restricts the opt-in root to signed private instrumentation with a valid quota profile.</summary>
        private static void RequirePublisherTestManifest(DiagnosticManifest manifest)
        {
            if (!manifest.HasValidQuotaProfile ||
                manifest.PrivateInstrumentation == null || !manifest.PrivateInstrumentation.PrivateTestOnly ||
                !manifest.PrivateInstrumentation.RequiresTestConfig ||
                !Regex.IsMatch(manifest.PrivateInstrumentation.HostSha256 ?? "", @"\A[a-f0-9]{64}\z"))
                throw new DiagnosticFailure("DIAG_TEST_HOST_REQUIRED");
        }

        /// <summary>Reads only an exact admitted run after the cached Host has been authenticated.</summary>
        private static string ValidatePublisherTestConfigurationPath(string value, PublisherTestRootAdmission admission)
        {
            string path = Canonical(value);
            string root = Path.GetDirectoryName(path);
            string name = Path.GetFileName(root);
            if (path.Length > 240 || path.Any(char.IsControl) || path.IndexOf('"') >= 0 ||
                !string.Equals(path, value, StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(name ?? "", @"\Afast-[a-f0-9]{32}\z") || Path.GetFileName(path) != "instance.json")
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
            string runId = name.Substring(5);
            admission.AdmitRun(root, runId);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 16 };
            var spec = serializer.DeserializeObject(admission.ReadInput(path, 65536)) as Dictionary<string, object>;
            if (spec == null || RequiredText(spec, "testRootMode") != "publisher" || RequiredText(spec, "runId") != runId ||
                RequiredText(spec, "profile") != "Production" || !RequiredTrue(spec, "offlineTestSettings") ||
                !RequiredTrue(spec, "automaticSearch") || !IsCanonicalSearchLocale(RequiredText(spec, "automaticSearchLocale")))
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
            RequireExactPath(spec, "root", admission.Root);
            RequireExactPath(spec, "publisherHostPath", admission.HostImagePath);
            RequireExactPath(spec, "baseSnapshot", Path.Combine(root, "base-settings.json"));
            RequireExactPath(spec, "overlayFile", Path.Combine(root, "offline-test-overlay.yml"));
            var projects = RequiredObject(spec, "project");
            if (projects.Count != 2) throw new DiagnosticFailure("DIAG_TEST_PROJECT");
            RequireExactPath(projects, "nodejs", Path.Combine(root, "nodejs"));
            RequireExactPath(projects, "python", Path.Combine(root, "python"));
            var ports = RequiredObject(spec, "ports");
            var selected = new HashSet<int>();
            if (ports.Count != 4) throw new DiagnosticFailure("DIAG_TEST_PORT");
            foreach (string key in new[] { "csharp", "node", "editor", "http" })
            {
                object raw;
                if (!ports.TryGetValue(key, out raw) || !(raw is int)) throw new DiagnosticFailure("DIAG_TEST_PORT");
                int port = (int)raw;
                if (port < 1024 || port > 65535 || port >= 9070 && port <= 9073 || !selected.Add(port))
                    throw new DiagnosticFailure("DIAG_TEST_PORT");
            }
            if (admission.ReadInput(Path.Combine(root, "offline-test-overlay.yml"), 65536).Trim() != "{}")
                throw new DiagnosticFailure("DIAG_TEST_OVERLAY");
            var snapshotSerializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024, RecursionLimit = 32 };
            if (!(snapshotSerializer.DeserializeObject(admission.ReadInput(Path.Combine(root, "base-settings.json"), 4 * 1024 * 1024)) is Dictionary<string, object>))
                throw new DiagnosticFailure("DIAG_TEST_SNAPSHOT");
            if (admission.ReadInput(Path.Combine(root, "nodejs", "fast.js"), 65536).Length != 0 ||
                admission.ReadInput(Path.Combine(root, "python", "fast.py"), 65536).Length != 0)
                throw new DiagnosticFailure("DIAG_TEST_PROJECT");
            admission.ValidateDirectory(Path.Combine(root, "logs"));
            admission.ValidateIdentity();
            return path;
        }

        /// <summary>Rejects JSON coercion for authority-bearing names and paths.</summary>
        private static string RequiredText(Dictionary<string, object> value, string key)
        {
            object raw;
            if (!value.TryGetValue(key, out raw) || !(raw is string) || string.IsNullOrEmpty((string)raw))
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
            return (string)raw;
        }

        /// <summary>Requires a literal true boolean, not a string or number.</summary>
        private static bool RequiredTrue(Dictionary<string, object> value, string key)
        {
            object raw;
            return value.TryGetValue(key, out raw) && raw is bool && (bool)raw;
        }

        /// <summary>Requires a bounded parsed JSON object rather than a collection or coerced value.</summary>
        private static Dictionary<string, object> RequiredObject(Dictionary<string, object> value, string key)
        {
            object raw;
            if (!value.TryGetValue(key, out raw) || !(raw is Dictionary<string, object>))
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
            return (Dictionary<string, object>)raw;
        }

        /// <summary>Checks exact canonical authority without allowing relative or alternate path spellings.</summary>
        private static void RequireExactPath(Dictionary<string, object> value, string key, string expected)
        {
            string path = RequiredText(value, key);
            if (!string.Equals(path, expected, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Canonical(path), path, StringComparison.OrdinalIgnoreCase))
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
        }

        /// <summary>Accepts only a bounded bootstrap under a current owned private run, without reading normal settings.</summary>
        private string ValidateTestConfigurationPath(string value, string local)
        {
            var canonical = Canonical(value);
            var testRoot = Path.GetDirectoryName(canonical);
            var parent = Path.Combine(local, "FastTestRuns");
            if (canonical.Length > 240 || canonical.Any(char.IsControl) || canonical.IndexOf('"') >= 0 ||
                !string.Equals(canonical, value, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetDirectoryName(testRoot), parent, StringComparison.OrdinalIgnoreCase) ||
                !Regex.IsMatch(Path.GetFileName(testRoot), @"\Afast-[a-f0-9]{32}\z") ||
                !string.Equals(Path.GetFileName(canonical), "instance.json", StringComparison.Ordinal))
                throw new DiagnosticFailure("DIAG_TEST_CONFIG");
            using (var marker = OpenExecutionFile(Path.Combine(testRoot, ".fast-test-owner")))
                if (Encoding.UTF8.GetString(ReadBounded(marker, 64)).Trim() != Path.GetFileName(testRoot).Substring(5))
                    throw new DiagnosticFailure("DIAG_TEST_CONFIG_OWNER");
            using (var config = OpenExecutionFile(canonical)) { ReadBounded(config, 65536); }
            return canonical;
        }

        /// <summary>Allows only fixed canonical locale tokens in normal Host benchmark arguments.</summary>
        internal static bool IsCanonicalSearchLocale(string locale)
        {
            return locale == "en" || locale == "zh-CN" || locale == "zh-TW" || locale == "es" ||
                locale == "ja" || locale == "de" || locale == "fr";
        }

        /// <summary>Requests only the retained diagnostic Host's normal exit without terminating user processes.</summary>
        private static void RequestOwnedHostExit(Process host)
        {
            if (host.HasExited) return;
            uint message = RegisterWindowMessage("FastGoTo.Exit.v1");
            if (message == 0) return;
            EnumWindows((window, unused) => {
                uint owner;
                GetWindowThreadProcessId(window, out owner);
                if (owner != host.Id || host.HasExited) return true;
                UIntPtr result;
                return SendMessageTimeout(window, message, IntPtr.Zero, IntPtr.Zero, 2, 1000, out result) == IntPtr.Zero || result.ToUInt64() != 1;
            }, IntPtr.Zero);
        }

        private delegate bool EnumerateWindow(IntPtr window, IntPtr parameter);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string message);
        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumerateWindow callback, IntPtr parameter);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);

        /// <summary>Loads required startup files and the exact reviewed Core inventory from build-embedded metadata.</summary>
        private static string[] LoadRequiredRuntimeFiles()
        {
            var required = new List<string> {
                "FastGoTo.exe", "FastGoTo.exe.config", "FastGoToUpdater.exe", "FastBroker.dll",
                "FastContracts.dll", "fastHelper.exe", "config.yml"
            };
            using (var stream = typeof(DiagnosticRuntime).Assembly.GetManifestResourceStream("FastBroker.CoreAssets.txt"))
            {
                if (stream == null || stream.Length > 65536) throw new DiagnosticFailure("DIAG_RUNTIME_INCOMPLETE");
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null) required.Add("core/" + line.Replace('\\', '/'));
                }
            }
            if (required.Count == 7) throw new DiagnosticFailure("DIAG_RUNTIME_INCOMPLETE");
            DiagnosticManifest.ValidatePaths(required);
            return required.ToArray();
        }

        /// <summary>Hashes the archive once through its retained read-only handle, then rewinds the same authenticated object.</summary>
        private static void VerifyArchive(FileStream input, DiagnosticFile archive)
        {
            if (input.Length != archive.Size) throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
            using (var hash = SHA256.Create())
                if (DiagnosticManifest.Hex(hash.ComputeHash(input)) != archive.Sha256)
                    throw new DiagnosticFailure("DIAG_ARCHIVE_HASH");
            input.Position = 0;
        }

        /// <summary>Checks the complete authenticated ZIP inventory and signed expansion bounds before writing any entry.</summary>
        private Dictionary<string, ZipArchiveEntry> ValidateArchive(ZipArchive zip, DiagnosticFile archive, bool separateArchives)
        {
            if (zip.Entries.Count != archive.ExpandedFiles || zip.Entries.Count > DiagnosticManifest.MaximumFiles)
                throw new DiagnosticFailure("DIAG_ARCHIVE_SCHEMA");
            DiagnosticManifest.ValidatePaths(zip.Entries.Select(entry => entry.FullName));
            var members = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var entry in zip.Entries)
            {
                if (separateArchives)
                {
                    string owner = entry.FullName.StartsWith("runtimes/node-win-x64/", StringComparison.OrdinalIgnoreCase) ? "node-runtime.zip" :
                        entry.FullName.StartsWith("fastjs-runtime/node_modules/", StringComparison.OrdinalIgnoreCase) ? "js-dependencies.zip" :
                        entry.FullName.StartsWith("fastjs-runtime/", StringComparison.OrdinalIgnoreCase) ||
                        entry.FullName.StartsWith("fastjs/", StringComparison.OrdinalIgnoreCase) ? "js-project.zip" : "runtime.zip";
                    if (archive.Path != owner) throw new DiagnosticFailure("DIAG_ARCHIVE_SCHEMA");
                }
                int unixType = (entry.ExternalAttributes >> 16) & 0xf000;
                if ((unixType != 0 && unixType != 0x8000) || (entry.ExternalAttributes & 0x410) != 0)
                    throw new DiagnosticFailure("DIAG_ARCHIVE_TYPE");
                string name = entry.FullName.Substring(entry.FullName.LastIndexOf('/') + 1);
                if (name.Equals("FastGoTo.install.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("FastGoTo.install.sig", StringComparison.OrdinalIgnoreCase))
                    throw new DiagnosticFailure("DIAG_PORTABLE_REQUIRED");
                if (entry.Length < 0 || entry.Length >= DiagnosticManifest.MaximumFileBytes)
                    throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
                total = checked(total + entry.Length);
                if (total > archive.ExpandedBytes || total > DiagnosticManifest.MaximumExpandedBytes)
                    throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
                members.Add(entry.FullName, entry);
            }
            if (total != archive.ExpandedBytes) throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
            return members;
        }

        /// <summary>Requires the complete cross-archive inventory and exactly the reviewed Core set before extraction.</summary>
        private void ValidateRuntimeInventory(Dictionary<string, ZipArchiveEntry> members)
        {
            var paths = DiagnosticManifest.ValidatePaths(members.Keys);
            requiredRuntimeFiles = LoadRequiredRuntimeFiles();
            if (requiredRuntimeFiles.Any(path => !paths.Contains(path) || members[path].Length == 0) ||
                DefaultDirectories.Any(directory => paths.Contains(directory)))
                throw new DiagnosticFailure("DIAG_RUNTIME_INCOMPLETE");
            var core = new HashSet<string>(requiredRuntimeFiles.Where(path => path.StartsWith("core/", StringComparison.Ordinal)),
                StringComparer.OrdinalIgnoreCase);
            if (!core.SetEquals(paths.Where(path => path.StartsWith("core/", StringComparison.OrdinalIgnoreCase))))
                throw new DiagnosticFailure("DIAG_RUNTIME_INCOMPLETE");
        }

        /// <summary>Serializes one archive identity's preparation without truncating or deleting an existing lock object.</summary>
        private FileStream AcquirePreparationLock(string path)
        {
            long deadline = clock.ElapsedMilliseconds + 120000;
            while (true)
            {
                FileStream stream;
                try { stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException error)
                {
                    if ((error.HResult & 0xffff) != 32 || clock.ElapsedMilliseconds >= deadline)
                        throw new DiagnosticFailure("DIAG_PREPARATION_LOCK");
                    Thread.Sleep(200);
                    continue;
                }
                try
                {
                    ValidateHandle(stream.SafeFileHandle, path, false);
                    scope.ValidateFile(path);
                    if (stream.Length != 0) throw new DiagnosticFailure("DIAG_PREPARATION_LOCK");
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }
        }

        /// <summary>Accepts only a completed cache under retained safe ancestors; completion is same-user bookkeeping, not signature authority.</summary>
        private void RequireCompleteCache(string cache, byte[] completion, Dictionary<string, ZipArchiveEntry> members)
        {
            LockExecutionDirectory(cache);
            scope.ValidateDirectory(cache);
            string runtime = Path.Combine(cache, "runtime");
            LockExecutionDirectory(runtime);
            scope.ValidateDirectory(runtime);
            string ready = Path.Combine(cache, "READY");
            if (!Exists(ready)) throw new DiagnosticFailure("DIAG_CACHE_INCOMPLETE");
            using (var marker = OpenExecutionFile(ready))
                if (!ReadBounded(marker, 2048).SequenceEqual(completion))
                    throw new DiagnosticFailure("DIAG_CACHE_MARKER");
            ValidateRuntimeStartup(runtime, members);
        }

        /// <summary>Checks required cached objects and static lengths without reading or hashing their contents or writable settings.</summary>
        private void ValidateRuntimeStartup(string runtime, Dictionary<string, ZipArchiveEntry> members)
        {
            if (Exists(Path.Combine(runtime, "FastGoTo.install.json")) || Exists(Path.Combine(runtime, "FastGoTo.install.sig")))
                throw new DiagnosticFailure("DIAG_PORTABLE_REQUIRED");
            foreach (string relative in requiredRuntimeFiles)
            {
                using (var input = OpenExecutionFile(Path.Combine(runtime, relative.Replace('/', '\\'))))
                    if (input.Length < 1 || input.Length >= DiagnosticManifest.MaximumFileBytes ||
                        (relative != "config.yml" && input.Length != members[relative].Length))
                        throw new DiagnosticFailure("DIAG_CACHE_RUNTIME");
            }
        }

        /// <summary>Preserves a safe interrupted attempt, rejecting unsafe descendants before choosing a fresh sibling attempt.</summary>
        private void ValidateIncompleteCache(string path, ref int count)
        {
            LockExecutionDirectory(path);
            scope.ValidateDirectory(path);
            foreach (string entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (++count > DiagnosticManifest.MaximumFiles * 2) throw new DiagnosticFailure("DIAG_CACHE_INCOMPLETE");
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new DiagnosticFailure("DIAG_UNSAFE_CACHE");
                if ((attributes & FileAttributes.Directory) != 0) ValidateIncompleteCache(entry, ref count);
                else using (var input = OpenExecutionFile(entry)) { }
            }
        }

        /// <summary>Expands authenticated regular members into new inherited files without rehashing or forcing each file to disk.</summary>
        private void ExtractArchive(ZipArchive zip, string runtime, DiagnosticFile archive)
        {
            var buffer = new byte[65536];
            int initialFiles = copiedFiles;
            long initialBytes = copiedBytes;
            foreach (var entry in zip.Entries)
            {
                string destination = Canonical(Path.Combine(runtime, entry.FullName.Replace('/', '\\')));
                if (!IsWithin(destination, runtime)) throw new DiagnosticFailure("DIAG_MANIFEST_PATH");
                EnsureExecutionDirectory(Path.GetDirectoryName(destination));
                long received = 0;
                using (var input = entry.Open())
                using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
                {
                    ValidateHandle(output.SafeFileHandle, destination, false);
                    int count;
                    while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                    {
                        received = checked(received + count);
                        if (received > entry.Length || copiedBytes - initialBytes + received > archive.ExpandedBytes)
                            throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
                        output.Write(buffer, 0, count);
                    }
                    if (received != entry.Length) throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
                    ValidateHandle(output.SafeFileHandle, destination, false);
                    scope.ValidateFile(destination);
                }
                copiedFiles++;
                copiedBytes += received;
            }
            if (copiedFiles - initialFiles != archive.ExpandedFiles || copiedBytes - initialBytes != archive.ExpandedBytes)
                throw new DiagnosticFailure("DIAG_ARCHIVE_SIZE");
        }

        /// <summary>Verifies the running launcher's signed on-disk entry without loading any source payload assembly.</summary>
        private static void VerifySource(FileStream input, DiagnosticFile entry)
        {
            if (input.Length != entry.Size) throw new DiagnosticFailure("DIAG_LAUNCHER_HASH");
            using (var hash = SHA256.Create())
                if (DiagnosticManifest.Hex(hash.ComputeHash(input)) != entry.Sha256)
                    throw new DiagnosticFailure("DIAG_LAUNCHER_HASH");
        }

        /// <summary>Creates only missing children; publisher mode uses the admitted protected DACL without repairing existing entries.</summary>
        private void EnsureExecutionDirectory(string path)
        {
            path = Canonical(path);
            if (!publisherTestMode && executionDirectories.ContainsKey(path)) return;
            string parent = Path.GetDirectoryName(path);
            if (publisherTestMode)
            {
                var admission = publisherRunAdmission != null && publisherRunAdmission.Root != null ? publisherRunAdmission : publisherCacheAdmission;
                if (admission == null) throw new DiagnosticFailure("DIAG_PUBLISHER_OWNER");
                admission.CreatePrivateDirectory(path);
            }
            else if (!Exists(path))
            {
                if (string.IsNullOrEmpty(parent)) throw new DiagnosticFailure("DIAG_EXECUTION_PARENT");
                EnsureExecutionDirectory(parent);
                Directory.CreateDirectory(path);
            }
            LockExecutionDirectory(path);
            scope.ValidateDirectory(path);
        }

        /// <summary>Pins execution ancestors before each descendant, using the installed-package no-delete directory-handle technique.</summary>
        private void LockExecutionDirectory(string path)
        {
            path = Canonical(path);
            if (publisherCacheAdmission != null && IsWithin(path, publisherCacheAdmission.OwnerRoot))
                publisherCacheAdmission.ValidateDirectory(path);
            if (executionDirectories.ContainsKey(path)) return;
            var parent = Directory.GetParent(path);
            if (parent != null) LockExecutionDirectory(parent.FullName);
            executionDirectories.Add(path, OpenPinnedDirectory(path));
        }

        /// <summary>Pins source ancestors against redirection without requiring untrusted input to pass executable ACL policy.</summary>
        private void LockSourceDirectory(string path)
        {
            path = Canonical(path);
            if (sourceDirectories.ContainsKey(path)) return;
            var parent = Directory.GetParent(path);
            if (parent != null) LockSourceDirectory(parent.FullName);
            sourceDirectories.Add(path, OpenPinnedDirectory(path));
        }

        /// <summary>Retains the actual directory object while denying rename and rejecting final-path aliases or reparses.</summary>
        private static SafeFileHandle OpenPinnedDirectory(string path)
        {
            var handle = OpenDirectory(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new DiagnosticFailure("DIAG_DIRECTORY_LOCK"); }
            try { ValidateHandle(handle, path, true); return handle; }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Reads source bytes only through a retained regular single-link handle that denies writes and deletion.</summary>
        private FileStream OpenSourceFile(string path)
        {
            path = Canonical(path);
            LockSourceDirectory(Path.GetDirectoryName(path));
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            try { ValidateHandle(stream.SafeFileHandle, path, false); return stream; }
            catch { stream.Dispose(); throw; }
        }

        /// <summary>Opens one trusted cache object without allowing replacement while its metadata or Host bytes are in use.</summary>
        private FileStream OpenExecutionFile(string path)
        {
            path = Canonical(path);
            LockExecutionDirectory(Path.GetDirectoryName(path));
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            try
            {
                ValidateHandle(stream.SafeFileHandle, path, false);
                scope.ValidateFile(path);
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }

        /// <summary>Publishes only a new regular inherited file, flushing its bounded completion bytes before it can be reused.</summary>
        private void WriteNewFile(string path, byte[] bytes)
        {
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ValidateHandle(output.SafeFileHandle, path, false);
                output.Write(bytes, 0, bytes.Length);
                output.Flush(true);
                scope.ValidateFile(path);
            }
        }

        /// <summary>Makes a flushed completion or cache-pointer record visible only by an atomic same-directory rename.</summary>
        private void PublishNewMarker(string path, byte[] bytes)
        {
            string pending = path + "-" + Guid.NewGuid().ToString("N") + ".pending";
            WriteNewFile(pending, bytes);
            File.Move(pending, path);
            using (var input = OpenExecutionFile(path))
                if (!ReadBounded(input, 2048).SequenceEqual(bytes)) throw new DiagnosticFailure("DIAG_CACHE_MARKER");
        }

        /// <summary>Reads only bounded retained metadata, rejecting empty files and premature EOF.</summary>
        private static byte[] ReadBounded(FileStream input, int maximum)
        {
            if (input.Length < 1 || input.Length > maximum) throw new DiagnosticFailure("DIAG_METADATA_SIZE");
            var bytes = new byte[(int)input.Length];
            for (int offset = 0; offset < bytes.Length;)
            {
                int count = input.Read(bytes, offset, bytes.Length - offset);
                if (count == 0) throw new DiagnosticFailure("DIAG_METADATA_READ");
                offset += count;
            }
            return bytes;
        }

        /// <summary>Checks the opened physical object, rejecting hardlinks, remote paths, reparses and name aliases.</summary>
        private static void ValidateHandle(SafeFileHandle handle, string expected, bool directory)
        {
            FileInformation information;
            if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out information) ||
                (information.Attributes & 0x400) != 0 || ((information.Attributes & 0x10) != 0) != directory ||
                (!directory && information.Links != 1)) throw new DiagnosticFailure("DIAG_OBJECT_IDENTITY");
            var name = new StringBuilder(32768);
            uint length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
            if (length == 0 || length >= name.Capacity) throw new DiagnosticFailure("DIAG_OBJECT_PATH");
            string actual = name.ToString();
            if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw new DiagnosticFailure("DIAG_OBJECT_PATH");
            if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual.Substring(4);
            if (!string.Equals(Canonical(actual), Canonical(expected), StringComparison.OrdinalIgnoreCase))
                throw new DiagnosticFailure("DIAG_OBJECT_PATH");
        }

        /// <summary>Accepts one bounded absolute local DOS path without changing a volume root into a drive-relative path.</summary>
        private static string Canonical(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path.Length >= 260 || path[1] != ':' ||
                path[2] != '\\' || path.IndexOf(':', 2) >= 0) throw new DiagnosticFailure("DIAG_LOCAL_PATH");
            string full = Path.GetFullPath(path);
            return full.Length == 3 ? full : full.TrimEnd('\\');
        }

        /// <summary>Compares canonical directory boundaries without mistaking sibling prefixes for containment.</summary>
        private static bool IsWithin(string path, string root)
        {
            return string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Detects existing unsafe entries without converting permission errors or dangling reparses into absence.</summary>
        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Creates a per-invocation bounded log only under retained validated inherited user-data directories.</summary>
        private void OpenLog(string local, string testConfig)
        {
            FailureCode = "DIAG_LOG";
            string directory = testConfig == null ? Path.Combine(local, "FastGoTo", "Logs") :
                Path.Combine(Path.GetDirectoryName(testConfig), "logs");
            EnsureExecutionDirectory(directory);
            string path = Path.Combine(directory, "diagnostic-prepare-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N") + ".log");
            var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            try
            {
                ValidateHandle(output.SafeFileHandle, path, false);
                scope.ValidateFile(path);
                log = new StreamWriter(output, new UTF8Encoding(false));
            }
            catch { output.Dispose(); throw; }
            foreach (string record in pendingLog) log.WriteLine(record);
            pendingLog.Clear();
            Log("token", "MEDIUM", clock.ElapsedMilliseconds, 0, 0);
        }

        /// <summary>Starts a fixed phase and selects the bounded fallback code for unexpected framework failures.</summary>
        private void Begin(string phase, string failure)
        {
            FailureCode = failure;
            phaseStarted = clock.ElapsedMilliseconds;
            Log(phase, "START", 0, copiedFiles, copiedBytes);
        }

        /// <summary>Records phase duration separately from Host launch or lifetime.</summary>
        private void End(string phase, string code, int files, long bytes)
        {
            Log(phase, code, clock.ElapsedMilliseconds - phaseStarted, files, bytes);
        }

        /// <summary>Records fixed diagnostic values without source paths, stack traces, build text or configuration.</summary>
        private void Log(string phase, string code, long milliseconds, int files, long bytes)
        {
            string record = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "phase={0} code={1} duration_ms={2} files={3} bytes={4}", FixedToken(phase), FixedToken(code), milliseconds, files, bytes);
            if (log == null)
            {
                // At most 64 fixed-field records, held only in memory until an authenticated run is admitted.
                if (publisherTestMode && pendingLog.Count < 64) pendingLog.Add(record);
                return;
            }
            log.WriteLine(record);
            log.Flush();
        }

        /// <summary>Admits only bounded producer-defined diagnostic category text to the log.</summary>
        private static string FixedToken(string value)
        {
            return value != null && Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]{1,64}\z") ? value : "unknown";
        }

        /// <summary>Records a bounded failure even when the original error made the normal log unavailable.</summary>
        internal void RecordFailure(string code, bool publisherRequested = false)
        {
            if (publisherRequested) publisherTestMode = true;
            try
            {
                if (log != null || publisherTestMode)
                {
                    Log("failure", FixedToken(code), clock.ElapsedMilliseconds - phaseStarted, copiedFiles, copiedBytes);
                    if (log == null) FlushPendingLogToError();
                }
            }
            catch (Exception) { }
        }

        /// <summary>Emits only bounded fixed-field preparation evidence, never a fallback normal-user log.</summary>
        private void FlushPendingLogToError()
        {
            foreach (string record in pendingLog) Console.Error.WriteLine(record);
            pendingLog.Clear();
        }

        /// <summary>Releases untrusted input paths after verified extraction or an authenticated cache decision is complete.</summary>
        private void ReleaseSourceDirectories()
        {
            foreach (var handle in sourceDirectories.Values.Reverse()) handle.Dispose();
            sourceDirectories.Clear();
        }

        /// <summary>Retains execution path objects until the owned Host exits, then releases them without altering existing data.</summary>
        public void Dispose()
        {
            try { if (log != null) log.Dispose(); }
            catch (Exception) { }
            ReleaseSourceDirectories();
            foreach (var handle in executionDirectories.Values.Reverse()) handle.Dispose();
            executionDirectories.Clear();
            if (publisherRunAdmission != null) { publisherRunAdmission.Dispose(); publisherRunAdmission = null; }
            if (publisherCacheAdmission != null) { publisherCacheAdmission.Dispose(); publisherCacheAdmission = null; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInformation
        {
            internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
            internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }

        /// <summary>Opens a directory without following a final reparse point or granting delete sharing.</summary>
        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security,
            uint creation, uint flags, IntPtr template);

        /// <summary>Reads the physical identity and hardlink count of the retained object.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

        /// <summary>Rejects non-disk objects before any stream contents are trusted.</summary>
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint GetFileType(SafeFileHandle handle);

        /// <summary>Resolves the retained object to its actual local DOS path.</summary>
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    }
}
