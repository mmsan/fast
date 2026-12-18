using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Hands marked installed applications to the independent updater without involving Core.</summary>
  internal static class AppUpdates {
    private const string UpdaterName = "FastGoToUpdater.exe";
    private const int MaximumManifestBytes = 16 * 1024 * 1024;
    private static int backgroundStarted;
    private static Timer backgroundTimer;
    internal static readonly bool DiagnosticTimingEnabled =
      string.Equals(Environment.GetEnvironmentVariable("FAST_SEARCH_TIMING"), "1", StringComparison.Ordinal);
    [ThreadStatic] private static Dictionary<string, long> searchPerformance;
    [ThreadStatic] private static long searchPerformanceSequence;

    /// <summary>Measures a fixed startup phase without recording paths, configuration or exception text.</summary>
    internal static T MeasureStartup<T>(string phase, Func<T> action) {
      var watch = Stopwatch.StartNew();
      StartupDiagnostic(phase, 0, "begin");
      try {
        var result = action();
        StartupDiagnostic(phase, watch.ElapsedMilliseconds, "ok");
        return result;
      } catch (Exception error) {
        if (error.Data["FastGoTo.StartupPhase"] == null) error.Data["FastGoTo.StartupPhase"] = phase;
        var deployment = error as FastBroker.CoreDeploymentException;
        StartupDiagnostic(phase, watch.ElapsedMilliseconds, error.GetType().Name,
          deployment?.Code ?? "STARTUP_PHASE_FAILED", deployment?.PathSource ?? "unknown",
          deployment?.AncestorDepth ?? -1, deployment?.PrincipalType ?? "none", deployment?.RightsMask ?? 0,
          deployment?.Inherited ?? false);
        throw;
      }
    }

    /// <summary>Measures an effectful startup phase through the same bounded timing fields.</summary>
    internal static void MeasureStartup(string phase, Action action) {
      MeasureStartup(phase, () => { action(); return true; });
    }

    /// <summary>Writes constant phase/status identifiers and monotonic durations to the file log only.</summary>
    internal static void StartupDiagnostic(string phase, long elapsedMilliseconds, string status = "ok",
      string code = "NONE", string pathSource = "none", int ancestorDepth = -1,
      string principalType = "none", long rightsMask = 0, bool inherited = false) {
      if (!DiagnosticTimingEnabled && code == "NONE" &&
          (status is "begin" or "ok" or "pending" or "ready" or "dialog" or "confirmed" || phase == "launch")) return;
      try {
        Log.log.Info("STARTUP-TIMING phase=" + phase + ";elapsedMs=" + Math.Max(0, elapsedMilliseconds) +
          ";sinceStartMs=" + Program.StartupClock.ElapsedMilliseconds + ";status=" + status +
          ";code=" + code + ";pathSource=" + pathSource + ";ancestorDepth=" + ancestorDepth +
          ";principalType=" + principalType + ";rightsMask=" + rightsMask + ";inherited=" + (inherited ? 1 : 0) +
          ";runId=" + Program.StartupId);
      } catch { }
    }

    /// <summary>Correlates bounded command-add spans without exposing command, path or configuration values.</summary>
    internal static void CatalogAddDiagnostic(string catalog, int call, int commands, string phase, long elapsedMilliseconds, string status = "ok") {
      if (!DiagnosticTimingEnabled || call < 1 || call > 64) return;
      try {
        Log.log.Info("CATALOG-ADD-TIMING runId=" + Program.StartupId + ";catalog=" + catalog + ";call=" + call +
          ";commands=" + commands + ";projectMode=" + (Settings.UsesBundledNodeExecutable ? "bundled" : "configured") +
          ";phase=" + phase + ";elapsedMs=" + Math.Max(0, elapsedMilliseconds) +
          ";sinceStartMs=" + Program.StartupClock.ElapsedMilliseconds + ";status=" + status);
      } catch { }
    }

    /// <summary>Writes bounded content-registration counts at an automatic-search boundary.</summary>
    internal static void ContentRegistrationSummary(string boundary) {
      if (!DiagnosticTimingEnabled || (boundary != "start" && boundary != "end")) return;
      try {
        var snapshot = NodeContentSources.GetDiagnosticSnapshot();
        Log.log.Info("STARTUP-TIMING phase=content-registration-summary;elapsedMs=0;sinceStartMs=" +
          Math.Min(int.MaxValue, Program.StartupClock.ElapsedMilliseconds).ToString(CultureInfo.InvariantCulture) +
          ";status=ok;code=NONE;pathSource=none;ancestorDepth=-1;principalType=none;rightsMask=0;inherited=0;runId=" + Program.StartupId +
          ";boundary=" + boundary + ";admitted=" + snapshot.Admitted.ToString(CultureInfo.InvariantCulture) + ";pending=" + snapshot.Pending.ToString(CultureInfo.InvariantCulture) +
          ";completed=" + snapshot.Completed.ToString(CultureInfo.InvariantCulture) + ";failed=" + snapshot.Failed.ToString(CultureInfo.InvariantCulture) +
          ";unchanged=" + snapshot.Unchanged.ToString(CultureInfo.InvariantCulture) + ";rebuilds=" + snapshot.Rebuilds.ToString(CultureInfo.InvariantCulture));
      } catch { }
    }

    /// <summary>Retains the marked installation's validated root; download and promotion own complete byte verification.</summary>
    internal static IDisposable LockInstalledRoot() {
      var root = InstallRoot();
      if (!UpdateFileExists(Path.Combine(root, "FastGoTo.install.json"))) return null;
      return FastBroker.InstalledPackageLease.LockStartupRoot(root, ReadInstalledPublicKey);
    }

    /// <summary>Checks signed installed ownership and the maintenance entry points before explicit user-data cleanup.</summary>
    internal static IDisposable LockInstalledPackage() {
      var root = InstallRoot();
      if (!File.Exists(Path.Combine(root, "FastGoTo.install.json"))) return null;
      return FastBroker.InstalledPackageLease.Acquire(root, ReadInstalledPublicKey());
    }

    /// <summary>Reads the installed-package publisher key embedded in the Host.</summary>
    internal static string ReadInstalledPublicKey() {
      using (var stream = typeof(AppUpdates).Assembly.GetManifestResourceStream("FastGoTo.UpdatePublicKey.xml"))
      using (var reader = new StreamReader(stream)) return reader.ReadToEnd();
    }

    /// <summary>Associates nested numeric broker timings with the exact captured input sequence on this search thread.</summary>
    internal static void BeginSearchTiming(long sequence) {
      searchPerformanceSequence = sequence;
      searchPerformance = sequence < 0 ? null : new Dictionary<string, long>(StringComparer.Ordinal);
    }

    /// <summary>Receives fixed broker phase names; it never calls Core or serializes query/result data.</summary>
    internal static void RecordCorePerformance(string phase, long milliseconds, long count) {
      InputTiming.Capture()?.Mark("broker-" + phase, phaseMilliseconds: milliseconds, count: count);
      if (phase.StartsWith("startup-", StringComparison.Ordinal)) {
        StartupDiagnostic(phase, milliseconds);
        return;
      }
      var captured = searchPerformance;
      if (captured == null || !phase.StartsWith("search-", StringComparison.Ordinal)) return;
      captured[phase + "Ms"] = Math.Max(0, milliseconds);
      if (phase == "search-broker-prepare" || phase == "search-broker-validate") captured[phase + "Count"] = Math.Max(0, count);
    }

    /// <summary>Flushes one bounded numeric record, including incomplete requests, then discards the measurement scope.</summary>
    internal static void EndSearchTiming() {
      var captured = searchPerformance;
      searchPerformance = null;
      if (captured == null) return;
      try {
        Log.log.Info("CORE-SEARCH-TIMING querySeq=" + searchPerformanceSequence + ";" +
          string.Join(";", captured.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value)));
      } catch { }
    }

    /// <summary>Exits startup only after an authenticated updater acknowledges this exact host's handoff.</summary>
    internal static bool TryApplyAtStartup(string[] args) {
      if ((args ?? new string[0]).Any(IsInternalArgument) || IsAdministrator()) return false;
      var phase = "read-installed-release";
      var locale = I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name);
      try {
        var root = InstallRoot();
        if (!UpdateFileExists(Path.Combine(root, "FastGoTo.install.json"))) return false;
        phase = "read-update-state";
        var stateRoot = UpdateRoot();
        var pointerPath = Path.Combine(stateRoot, "ready.json");
        if (!UpdateFileExists(pointerPath)) return false;
        var profileInstallation = SamePath(root, FastBroker.InstallationScope.CurrentUserRoot);
        if (profileInstallation) FastBroker.InstallationScope.CurrentUser.ValidateFile(pointerPath);
        var pointer = ReadJson(pointerPath, 64 * 1024);
        var nonce = pointer.Value<string>("nonce");
        if (!IsNonce(nonce) || !SamePath(pointer.Value<string>("root"), root)) return false;
        phase = "verify-updater";
        var updater = VerifyUpdater(root);
        phase = "prepare-update-handoff";
        var transaction = Path.Combine(stateRoot, nonce);
        RequirePlain(transaction);
        if (profileInstallation) FastBroker.InstallationScope.CurrentUser.ValidateDirectory(transaction);
        using (var self = Process.GetCurrentProcess()) {
          var ticks = self.StartTime.ToUniversalTime().Ticks;
          phase = "start-update-worker";
          StartLoggedUpdater(updater, "--update-apply " + self.Id + " " + ticks, root, locale);
          phase = "prepare-update-handoff";
          var watch = Stopwatch.StartNew();
          while (watch.Elapsed < TimeSpan.FromSeconds(8)) {
            var handoff = Path.Combine(transaction, "handoff.json");
            if (UpdateFileExists(handoff)) {
              if (profileInstallation) FastBroker.InstallationScope.CurrentUser.ValidateFile(handoff);
              var accepted = ReadJson(handoff, 64 * 1024);
              if (accepted.Value<string>("nonce") == nonce && SamePath(accepted.Value<string>("root"), root) &&
                accepted.Value<int>("hostProcessId") == self.Id && accepted.Value<long>("hostStartUtcTicks") == ticks) {
                using (var parent = Process.GetProcessById(accepted.Value<int>("processId"))) {
                  if (!parent.HasExited && parent.StartTime.ToUniversalTime().Ticks == accepted.Value<long>("startUtcTicks") &&
                    SamePath(parent.MainModule.FileName, Path.Combine(transaction, UpdaterName))) return true;
                }
              }
            }
            Thread.Sleep(80);
          }
        }
      } catch (Exception error) {
        LogUpdatePathIssue(phase, FastBroker.InstallationPathIssue.FromException(error), locale);
      } // A failed or cancelled handoff must leave ordinary application startup available.
      return false;
    }

    /// <summary>Switches a prepared npm dependency before launch. Network work runs separately from startup.</summary>
    internal static void UpdateProjectRuntime(string project, string executable) {
      try {
        var root = InstallRoot();
        if (!File.Exists(Path.Combine(root, "FastGoTo.install.json")) || IsAdministrator()) return;
        var package = ReadJson(Path.Combine(project, "package.json"), 1024 * 1024);
        var spec = (string)package.SelectToken("dependencies.fastjs-runtime");
        if (spec == null || !Regex.IsMatch(spec, @"\A(latest|[~^]\d+\.\d+\.\d+)\z")) return;
        if (!File.Exists(Path.Combine(project, "package-lock.json"))) return;
        var modules = Path.Combine(project, "node_modules");
        var runtime = Path.Combine(modules, "fastjs-runtime");
        RequirePlain(modules);
        var target = (string)ReadJson(Path.Combine(root, "fastjs-runtime", "package.json"), 1024 * 1024)["version"];
        if (target == null || !Regex.IsMatch(target, @"\A[0-9]+\.[0-9]+\.[0-9]+\z")) return;
        var stage = Path.Combine(modules, ".fastgoto-runtime-" + target);
        var apply = File.Exists(Path.Combine(stage, "ready.json"));
        if (apply) RequirePlain(stage);
        if (Directory.Exists(runtime)) RequirePlain(runtime);
        if (!apply && (string)ReadJson(Path.Combine(runtime, "package.json"), 1024 * 1024)["version"] == target) return;
        var start = new ProcessStartInfo(executable, "--input-type=commonjs - " + target + (apply ? " apply" : " prepare")) {
          WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
          RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.EnvironmentVariables.Remove("NODE_OPTIONS");
        start.EnvironmentVariables.Remove("NODE_PATH");
        using (var script = new StreamReader(typeof(AppUpdates).Assembly.GetManifestResourceStream("fast.UpdateProjectRuntime.cjs")))
        using (var child = Process.Start(start)) {
          child.BeginErrorReadLine();
          child.BeginOutputReadLine();
          child.StandardInput.Write(script.ReadToEnd());
          child.StandardInput.Close();
          if (apply) {
            // Never interrupt the rename/rollback section between the package and lockfile.
            child.WaitForExit();
            if (child.ExitCode != 0) Log.log.Info("FastJS runtime update deferred.");
          }
        }
      } catch (Exception) {
        Log.log.Info("FastJS runtime update skipped.");
      }
    }

    /// <summary>Schedules hidden best-effort checks for long-running hosts; the updater persists the 24-hour network gate.</summary>
    internal static void StartBackgroundCheck() {
      if (Interlocked.Exchange(ref backgroundStarted, 1) != 0) return;
      backgroundTimer = new Timer(CheckInBackground, null, TimeSpan.Zero, TimeSpan.FromHours(24));
    }

    /// <summary>Launches only the signed adjacent updater, with no window or changes to the running application.</summary>
    private static void CheckInBackground(object unused) {
      var phase = "read-installed-release";
      var locale = I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name);
      try {
        var root = InstallRoot();
        if (!UpdateFileExists(Path.Combine(root, "FastGoTo.install.json"))) return;
        phase = "verify-updater";
        var updater = VerifyUpdaterPackage(root, out var supportsSearchLocale);
        locale = Settings.Locale;
        var arguments = "--update-check";
        if (supportsSearchLocale && I18n.SupportedLocales.Contains(locale, StringComparer.Ordinal))
          arguments += " --search-locale " + locale;
        phase = "start-update-check";
        StartLoggedUpdater(updater, arguments, root, locale);
      } catch (Exception error) {
        LogUpdatePathIssue(phase, FastBroker.InstallationPathIssue.FromException(error), locale);
      }
    }

    /// <summary>Starts the verified updater hidden and observes its permission reports without delaying the Host.</summary>
    private static void StartLoggedUpdater(string updater, string arguments, string root, string locale) {
      try {
        var child = Process.Start(new ProcessStartInfo(updater, arguments) {
          UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = root,
          RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
        });
        if (child != null) _ = ObserveUpdater(child, locale);
      } catch (System.ComponentModel.Win32Exception error) {
        FastBroker.InstallationPathIssue.AtDirectory(error, root);
        throw;
      }
    }

    /// <summary>Owns the child pipe until the updater closes it, without waiting on the UI or timer thread.</summary>
    private static async Task ObserveUpdater(Process child, string locale) {
      using (child) {
        try { await ReadUpdaterDiagnostics(child.StandardError, locale).ConfigureAwait(false); }
        catch (IOException) { }
        catch (InvalidOperationException) { }
      }
    }

    /// <summary>Accepts only complete, bounded permission records and drains all other updater output.</summary>
    private static async Task ReadUpdaterDiagnostics(TextReader input, string locale) {
      const int limit = FastBroker.InstallationPathIssue.UpdateRecordLimit;
      var buffer = new char[256];
      var line = new StringBuilder();
      var oversized = false;
      var reported = 0;
      int count;
      while ((count = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) != 0) {
        for (var index = 0; index < count; index++) {
          var character = buffer[index];
          if (character == '\n') {
            if (!oversized && reported < 8 && FastBroker.InstallationPathIssue.TryReadUpdateRecord(
                line.ToString().TrimEnd('\r'), out var phase, out var issue)) {
              LogUpdatePathIssue(phase, issue, locale);
              reported++;
            }
            line.Clear();
            oversized = false;
          } else if (line.Length <= limit) {
            line.Append(character);
          } else {
            oversized = true;
          }
        }
      }
    }

    /// <summary>Writes a local update diagnostic with the exact directory, reason and recovery action.</summary>
    private static void LogUpdatePathIssue(string phase, FastBroker.InstallationPathIssue issue, string locale) {
      if (issue == null) return;
      try {
        Log.log.Info("UPDATE-PATH " + new JObject {
          ["phase"] = phase, ["step"] = FastBroker.InstallationPathIssue.StepName(phase, locale),
          ["directory"] = issue.Directory, ["code"] = issue.Code,
          ["reason"] = issue.Reason(locale), ["action"] = issue.Guidance(locale)
        }.ToString(Newtonsoft.Json.Formatting.None));
      } catch (Exception) { }
    }

    /// <summary>Acknowledges successful startup only in this user's exact nonce-bound update transaction.</summary>
    internal static void ConfirmStartup(string[] args) {
      if (IsAdministrator()) return;
      var nonce = UpdateHealthNonce(args);
      if (nonce == null) return;
      var healthWatch = Stopwatch.StartNew();
      StartupDiagnostic("update-health", 0, "begin");
      Task.Run(() => {
        var phase = "updater";
        var status = "rejected";
        try { if (WriteStartupRecord(nonce, null, ref phase)) status = "confirmed"; }
        catch (Exception error) {
          status = error.GetType().Name;
          LogUpdatePathIssue("confirm-update-startup", FastBroker.InstallationPathIssue.FromException(error),
            I18n.NormalizeLocale(CultureInfo.CurrentUICulture.Name));
        }
        finally { StartupDiagnostic("update-health-" + phase, healthWatch.ElapsedMilliseconds, status); }
      });
    }

    /// <summary>Reports consent state without creating a successful startup record.</summary>
    internal static bool ReportFirstUseConsent(string[] args, string stage) {
      if (stage != "waiting" && stage != "accepted" && stage != "declined")
        throw new ArgumentOutOfRangeException(nameof(stage));
      var nonce = UpdateHealthNonce(args);
      if (nonce == null) return false;
      var phase = "updater";
      if (IsAdministrator() || !WriteStartupRecord(nonce, stage, ref phase))
        throw new InvalidDataException("Update consent transaction could not be authenticated.");
      return true;
    }

    /// <summary>Obtains the single nonce allowed by the existing update startup argument.</summary>
    private static string UpdateHealthNonce(string[] args) {
      var healthArgs = (args ?? new string[0]).Where(arg => arg != null &&
        arg.StartsWith("--update-health-check=", StringComparison.Ordinal)).ToArray();
      if (healthArgs.Length != 1) return null;
      var nonce = healthArgs[0].Substring("--update-health-check=".Length);
      if (!IsNonce(nonce)) return null;
      return nonce;
    }

    /// <summary>Writes a bounded record bound to the installed manifest and exact candidate process.</summary>
    private static bool WriteStartupRecord(string nonce, string consentStage, ref string healthPhase) {
      var root = InstallRoot();
      var manifestPath = Path.Combine(root, "FastGoTo.install.json");
      if (!UpdateFileExists(manifestPath)) return false;
      VerifyUpdater(root);
      healthPhase = "transaction";
      var transaction = Path.Combine(UpdateRoot(), nonce);
      RequirePlain(transaction);
      if (SamePath(root, FastBroker.InstallationScope.CurrentUserRoot))
        FastBroker.InstallationScope.CurrentUser.ValidateDirectory(transaction);
      var manifestHash = Hash(ReadBytes(manifestPath, MaximumManifestBytes));
      using (var self = Process.GetCurrentProcess()) {
        return WriteCandidateStartupRecord(transaction, root, nonce, manifestHash, self.Id,
          self.StartTime.ToUniversalTime().Ticks, consentStage);
      }
    }

    /// <summary>Verifies the leased update records and writes only the requested startup signal.</summary>
    private static bool WriteCandidateStartupRecord(string transaction, string root, string nonce, string manifestHash,
        int processId, long startUtcTicks, string consentStage) {
      var ready = ReadJson(Path.Combine(transaction, "ready.json"), 64 * 1024);
      if (ready.Value<int>("schemaVersion") != 1 || ready.Value<string>("nonce") != nonce ||
          !SamePath(ready.Value<string>("root"), root) || ready.Value<string>("manifestSha256") != manifestHash) return false;
      var version = ready.Value<string>("version");
      var applied = ReadJson(Path.Combine(transaction, "applied.json"), 64 * 1024);
      if (applied.Value<string>("nonce") != nonce || !SamePath(applied.Value<string>("root"), root) ||
          applied.Value<string>("version") != version) return false;
      var watch = Stopwatch.StartNew();
      while (watch.Elapsed < TimeSpan.FromSeconds(5)) {
        var candidatePath = Path.Combine(transaction, "candidate.json");
        if (UpdateFileExists(candidatePath)) {
          var candidate = ReadJson(candidatePath, 64 * 1024);
          if (candidate.Value<string>("nonce") != nonce || !SamePath(candidate.Value<string>("root"), root) ||
              candidate.Value<string>("version") != version || candidate.Value<int>("processId") != processId ||
              candidate.Value<long>("startUtcTicks") != startUtcTicks) return false;
          var consentPath = Path.Combine(transaction, "consent.json");
          if (consentStage == null && UpdateFileExists(consentPath)) {
            var consent = ReadJson(consentPath, 64 * 1024);
            if (consent.Value<string>("stage") != "accepted" || consent.Value<string>("nonce") != nonce ||
                !SamePath(consent.Value<string>("root"), root) || consent.Value<string>("version") != version ||
                consent.Value<int>("processId") != processId || consent.Value<long>("startUtcTicks") != startUtcTicks)
              return false;
          }
          var record = new JObject {
            ["nonce"] = nonce, ["root"] = root, ["version"] = version,
            ["processId"] = processId, ["startUtcTicks"] = startUtcTicks
          };
          if (consentStage != null) record["stage"] = consentStage;
          AtomicWrite(Path.Combine(transaction, consentStage == null ? "health.json" : "consent.json"),
            Encoding.UTF8.GetBytes(record.ToString(Newtonsoft.Json.Formatting.None)));
          return true;
        }
        Thread.Sleep(80);
      }
      return false;
    }

    /// <summary>Consumes private updater flags before existing instance handoff or ordinary command execution.</summary>
    internal static bool IsInternalArgument(string argument) {
      return argument == "--update-skip-once" || argument != null &&
        argument.StartsWith("--update-health-check=", StringComparison.Ordinal);
    }

    /// <summary>Verifies the exact installed manifest bytes before trusting or hashing its updater entry.</summary>
    private static string VerifyUpdater(string root) {
      return VerifyUpdaterPackage(root, out _);
    }

    /// <summary>Reports the optional locale capability only from the same authenticated metadata as the exact updater binary.</summary>
    private static string VerifyUpdaterPackage(string root, out bool supportsSearchLocale) {
      supportsSearchLocale = false;
      var manifest = ReadInstalledInventory(root);
      var files = (JArray)manifest["files"];
      var entry = files.SingleOrDefault(file => string.Equals(file.Value<string>("path"), UpdaterName, StringComparison.OrdinalIgnoreCase));
      var sha = entry?.Value<string>("sha256");
      var size = entry?.Value<long>("size") ?? -1;
      if (sha == null || !Regex.IsMatch(sha, @"\A[a-f0-9]{64}\z") || entry.Value<string>("asset") != sha + ".bin" ||
          entry.Value<string>("archive") != null || entry.Value<string>("source") != null ||
          size < 1 || size >= 2L * 1024 * 1024 * 1024)
        throw new InvalidDataException("Signed updater entry is missing or invalid.");
      var updater = Path.Combine(root, UpdaterName);
      RequirePlain(updater, true);
      if (!UpdateFileExists(updater)) throw new InvalidDataException("Installed updater changed.");
      try {
        using (var stream = File.OpenRead(updater))
        using (var algorithm = SHA256.Create())
          if (stream.Length != size ||
              BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() != sha)
            throw new InvalidDataException("Installed updater changed.");
      } catch (Exception error) when (error is UnauthorizedAccessException || error is IOException) {
        FastBroker.InstallationPathIssue.AtDirectory(error, root);
        throw;
      }
      supportsSearchLocale = manifest["japaneseSearch"] is JObject;
      return updater;
    }

    private static JObject ReadInstalledInventory(string root) {
      var bytes = ReadBytes(Path.Combine(root, "FastGoTo.install.json"), MaximumManifestBytes);
      var signature = Encoding.ASCII.GetString(ReadBytes(Path.Combine(root, "FastGoTo.install.sig"), 2048));
      using (var stream = typeof(AppUpdates).Assembly.GetManifestResourceStream("FastGoTo.UpdatePublicKey.xml"))
      using (var reader = new StreamReader(stream))
      using (var rsa = new RSACryptoServiceProvider()) {
        rsa.PersistKeyInCsp = false;
        rsa.FromXmlString(reader.ReadToEnd());
        if (rsa.KeySize < 2048 || !rsa.VerifyData(bytes, CryptoConfig.MapNameToOID("SHA256"), Convert.FromBase64String(signature.Trim())))
          throw new InvalidDataException("Installed updater signature failed verification.");
      }
      return ParseVerifiedInventory(root, bytes);
    }

    private static JObject ParseVerifiedInventory(string root, byte[] bytes) {
      var manifest = JObject.Parse(Encoding.UTF8.GetString(bytes));
      var schema = manifest.Value<int>("schemaVersion");
      var version = manifest.Value<string>("version");
      var machinePolicy = manifest["machineInstallPolicy"];
      var signedMachineFallback = machinePolicy?.Type == JTokenType.String &&
        (string)machinePolicy == FastInstaller.InstallManifest.BuiltInAdministratorPolicy;
      if (schema < 1 || schema > 6 || manifest.Value<string>("architecture") != "x64" ||
          version == null || !Regex.IsMatch(version, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,63}\z") ||
          (schema == 6 ? manifest.Value<string>("installationScope") != "current-user" ||
            (machinePolicy != null && !signedMachineFallback) ||
            (!FastBroker.InstallationScope.FromRoot(root).IsCurrentUser && !signedMachineFallback) :
            manifest["installationScope"] != null || machinePolicy != null))
        throw new InvalidDataException("Installed update inventory is incompatible.");
      var files = manifest["files"] as JArray;
      if (files == null || files.Count == 0 || files.Count > (schema == 1 ? 997 : 50000))
        throw new InvalidDataException("Installed update inventory is invalid.");
      return manifest;
    }

    /// <summary>Bind the displayed release to this executable and its installed signed inventory.</summary>
    internal static string StatusVersion(string fallback) {
      try {
        var host = typeof(AppUpdates).Assembly.Location;
        var root = Path.GetDirectoryName(host);
        if (!SamePath(host, Path.Combine(InstallRoot(), "FastGoTo.exe"))) return fallback;
        var manifest = ReadInstalledInventory(root);
        var entry = ((JArray)manifest["files"]).Single(file =>
          string.Equals(file.Value<string>("path"), "FastGoTo.exe", StringComparison.OrdinalIgnoreCase));
        RequirePlain(host);
        using (var stream = File.OpenRead(host))
        using (var algorithm = SHA256.Create()) {
          if (stream.Length != entry.Value<long>("size") ||
              !string.Equals(BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", ""),
                entry.Value<string>("sha256"), StringComparison.OrdinalIgnoreCase)) return fallback;
        }
        return manifest.Value<string>("version");
      } catch (Exception) { return fallback; }
    }

    /// <summary>Resolves the host's installation path, independent of mutable per-user storage.</summary>
    private static string InstallRoot() {
      return Path.GetFullPath(App.appPath).TrimEnd('\\');
    }

    /// <summary>Uses only the known per-user update store, never a path supplied by the candidate command line.</summary>
    private static string UpdateRoot() {
      return FastBroker.InstallationScope.UpdateStateRoot(InstallRoot(), Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
    }

    /// <summary>Checks the current token before allowing any normal-user update handoff.</summary>
    private static bool IsAdministrator() {
      return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>Recognizes only the fixed lowercase hexadecimal transaction nonce.</summary>
    private static bool IsNonce(string nonce) {
      return nonce != null && Regex.IsMatch(nonce, @"\A[a-f0-9]{32}\z");
    }

    /// <summary>Compares absolute local paths with Windows case-insensitive semantics.</summary>
    private static bool SamePath(string left, string right) {
      return !string.IsNullOrWhiteSpace(left) && !string.IsNullOrWhiteSpace(right) &&
        string.Equals(Path.GetFullPath(left).TrimEnd('\\'), Path.GetFullPath(right).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Distinguishes inaccessible update metadata from files that have not been staged.</summary>
    private static bool UpdateFileExists(string path) {
      try { return (File.GetAttributes(path) & FileAttributes.Directory) == 0; }
      catch (FileNotFoundException) { return false; }
      catch (DirectoryNotFoundException) { return false; }
      catch (UnauthorizedAccessException error) {
        FastBroker.InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(path));
        throw;
      }
    }

    /// <summary>Rejects links in every path component before reading update metadata or writing the health acknowledgment.</summary>
    private static void RequirePlain(string path, bool file = false) {
      var full = Path.GetFullPath(path);
      if (!Path.IsPathRooted(path) || full.StartsWith(@"\\", StringComparison.Ordinal) || full.IndexOf(':', 2) >= 0)
        throw new InvalidDataException("Update storage must be a local absolute path.");
      for (var item = new DirectoryInfo(full); item != null; item = item.Parent) {
        var directory = file && item.FullName == full ? item.Parent?.FullName : item.FullName;
        try {
          if ((File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
            throw FastBroker.InstallationPathIssue.AtDirectory(
              new InvalidDataException("Update paths cannot contain reparse points."), directory, "PATH_REPARSE_REJECTED");
        } catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (UnauthorizedAccessException error) {
          FastBroker.InstallationPathIssue.AtDirectory(error, directory);
          throw;
        }
      }
    }

    /// <summary>Reads small fixed JSON records without following junctions or accepting unbounded metadata.</summary>
    private static JObject ReadJson(string path, int maximum) {
      return JObject.Parse(Encoding.UTF8.GetString(ReadBytes(path, maximum)));
    }

    /// <summary>Reads a bounded regular file with shared-read semantics and an exact expected byte count.</summary>
    private static byte[] ReadBytes(string path, int maximum) {
      RequirePlain(path, true);
      try {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
          if (stream.Length < 1 || stream.Length > maximum) throw new InvalidDataException("Update metadata is too large or empty.");
          var bytes = new byte[(int)stream.Length];
          var offset = 0;
          while (offset < bytes.Length) {
            var read = stream.Read(bytes, offset, bytes.Length - offset);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
          }
          return bytes;
        }
      } catch (Exception error) when (error is UnauthorizedAccessException || error is IOException) {
        FastBroker.InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(path));
        throw;
      }
    }

    /// <summary>Atomically publishes only this host's small health record within its already validated transaction directory.</summary>
    private static void AtomicWrite(string path, byte[] bytes) {
      RequirePlain(path, true);
      if (bytes.Length < 1 || bytes.Length > 64 * 1024) throw new InvalidDataException("Health record size is invalid.");
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
          stream.Write(bytes, 0, bytes.Length);
          stream.Flush(true);
        }
        RequirePlain(path, true);
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
      } catch (Exception error) when (error is UnauthorizedAccessException || error is IOException) {
        FastBroker.InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(path));
        throw;
      } finally {
        if (File.Exists(temporary)) { RequirePlain(temporary, true); File.Delete(temporary); }
      }
    }

    /// <summary>Hashes the exact installed manifest bytes to bind startup to the prepared signed release.</summary>
    private static string Hash(byte[] bytes) {
      using (var algorithm = SHA256.Create())
        return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
    }
  }
}
