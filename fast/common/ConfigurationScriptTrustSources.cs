using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Real entry-file/ancestor handles; Node remains the sole script metadata parser.</summary>
  internal sealed partial class ConfigurationScriptTrustSources : ConfigurationScriptTrustTransactions.ISourceLease {
    internal sealed class Entry { internal string Path, Hash, Identity; internal FileStream Stream; }
    private readonly List<Entry> entries = new List<Entry>();
    private readonly Dictionary<string, SafeFileHandle> directories = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> roots = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly JArray inventory = new JArray();
    private readonly HashSet<string> projectPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly JArray completeTargets;
    private readonly JArray completeEntries;
    private readonly List<string> absentPreviousLocations = new List<string>();
    private readonly HashSet<string> historicalAbsence = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> historicalDeployments = new HashSet<string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> packageDescriptions = new Dictionary<string, string>(StringComparer.Ordinal);
    private readonly Dictionary<string, string> historicalRootIdentities = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly bool complete;
    private string reboundProjectRoot;
    private bool disposed;
    private long bytes;
    internal long RevalidationMilliseconds { get; private set; }
    internal int RevalidationCount { get; private set; }
    internal int HistoricalAbsent { get; private set; }
    internal int HistoricalOccupied { get; private set; }
    internal int HistoricalChanged { get; private set; }
    internal int HistoricalUnavailable { get; private set; }
    internal int HistoricalReplaced { get; private set; }
    internal bool DiagnoseHistoricalOccupants { get; set; }
    private readonly List<string> historicalDiagnostics = new List<string>();
    internal IEnumerable<string> HistoricalDiagnostics => historicalDiagnostics;
    internal int HistoricalDiagnosticsOmitted { get; private set; }
    internal static readonly string PermissionBinding = Hex(Encoding.UTF8.GetBytes("fastgoto.existing-script-capabilities/v1"));
    public string DependencyCoverage => "entry-file";
    public JArray Inventory => (JArray)inventory.DeepClone();
    public string InventoryDigest { get; private set; }
    internal JArray Roots => new JArray(roots.Where(pair => projectPaths.Contains(pair.Value)).OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new JObject { ["libraryId"] = pair.Key, ["canonicalPath"] = pair.Value }));

    internal ConfigurationScriptTrustSources(JArray registeredTargets, IEnumerable<string> selectedIds, bool requireCompleteInventory, bool allowUnsupported = false, JArray sourceEntries = null) {
      completeTargets = ValidateTargets(registeredTargets); complete = requireCompleteInventory;
      completeEntries = (JArray)sourceEntries?.DeepClone();
      try {
        foreach (var configured in Settings.NodeProjectRoots.Where(path => !string.IsNullOrWhiteSpace(path))) projectPaths.Add(ScriptConfigurationService.PhysicalPath(configured));
        foreach (var configured in ConfiguredRootPaths()) {
          if (string.IsNullOrWhiteSpace(configured)) continue;
          var path = ScriptConfigurationService.PhysicalPath(configured);
          ConfigurationScriptTrust.Require(path == Path.GetFullPath(configured).TrimEnd(Path.DirectorySeparatorChar) && path != Path.GetPathRoot(path), "TRUST_ROOT_CHANGED");
          LockAncestors(path, true);
          var package = LockFile(Path.Combine(path, "package.json"), 1024 * 1024);
          package.Stream.Position = 0;
          string json; using (var reader = new StreamReader(package.Stream, new UTF8Encoding(false, true), true, 4096, true)) json = reader.ReadToEnd();
          var id = (string)ConfigurationRuntimeBridge.Parse(json, 1024 * 1024)["fastgoto"]?["libraryId"];
          ConfigurationScriptTrust.Require(ConfigurationRuntimeBridge.Uuid(id) && !roots.ContainsKey(id) &&
            !roots.Values.Any(prior => (Contains(prior, path) || Contains(path, prior)) &&
              !IsInstalledNpmRuntimePair(prior, path, Settings.NodeProjectRoot, Settings.NodeRuntimePackageRoot)), "TRUST_ROOT_CHANGED");
          roots.Add(id, path);
        }
        ConfigurationScriptTrust.Require(roots.Count > 0 && roots.Count <= ConfigurationScriptTrust.MaxRoots, "TRUST_ROOT_CHANGED");
        var requested = selectedIds == null ? null : new HashSet<string>(selectedIds, StringComparer.Ordinal);
        var targets = completeTargets.OfType<JObject>().Where(item => requested == null || requested.Contains((string)item["id"])).ToArray();
        ConfigurationScriptTrust.Require(requested == null || targets.Length == requested.Count, "TRUST_INVENTORY_CHANGED");
        foreach (var target in targets) {
          var id = (string)target["id"]; var library = (string)target["libraryId"]; var relative = (string)target["relativePath"];
          ConfigurationScriptTrust.Require(roots.TryGetValue(library, out var root), "TRUST_ROOT_CHANGED");
          var file = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
          ConfigurationScriptTrust.Require(Contains(root, file) && ScriptFeatureMetadata.Categories.Contains(relative.Split('/')[0], StringComparer.Ordinal) &&
            new[] { ".js", ".mjs", ".cjs" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase), "TRUST_SOURCE_CHANGED");
          LockAncestors(file, false); var entry = LockFile(file, 2 * 1024 * 1024);
          var moduleFormat = EntryFormat(file, root); ConfigurationScriptTrust.Require(moduleFormat == "module" || allowUnsupported, "TRUST_FORMAT_UNSUPPORTED");
          inventory.Add(new JObject { ["id"] = id, ["libraryId"] = library, ["relativePath"] = relative,
            ["permissionBinding"] = PermissionBinding, ["sourceHash"] = entry.Hash, ["canonicalRoot"] = root,
            ["rootIdentity"] = RootIdentity(root), ["canonicalFile"] = file, ["realPathVerified"] = true, ["sourceLeaseReady"] = true, ["isolationReady"] = true,
            ["identityConflict"] = false, ["moduleFormat"] = moduleFormat });
        }
        var digestRows = new JArray(inventory.OfType<JObject>().OrderBy(item => (string)item["id"], StringComparer.Ordinal).Select(item => new JArray(
          new[] { "id", "libraryId", "relativePath", "permissionBinding", "sourceHash", "canonicalRoot", "rootIdentity", "canonicalFile" }.Select(key => item[key].DeepClone()))));
        InventoryDigest = Hex(Encoding.UTF8.GetBytes(digestRows.ToString(Formatting.None)));
        if (completeEntries != null) {
          ConfigurationScriptTrust.Require(complete && selectedIds == null, "TRUST_INVENTORY_CHANGED");
          CaptureCopyInventory(completeEntries);
          // Duplicated IDs remain locked inventory barriers, while only uniquely
          // identified entries may participate in identity reconciliation.
          var identified = completeEntries.OfType<JObject>().Where(item => item["id"].Type != JTokenType.Null)
            .GroupBy(item => (string)item["id"], StringComparer.Ordinal).Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
          var byId = inventory.OfType<JObject>().ToDictionary(item => (string)item["id"], StringComparer.Ordinal);
          ConfigurationScriptTrust.Require(identified.Length == completeTargets.Count && identified.All(item => byId.TryGetValue((string)item["id"], out var source) &&
            (string)source["libraryId"] == (string)item["libraryId"] && (string)source["relativePath"] == (string)item["relativePath"] &&
            (string)source["sourceHash"] == (string)item["sourceSha256"]), "TRUST_INVENTORY_CHANGED");
        }
        if (completeEntries == null) Revalidate();
      } catch { Dispose(); throw; }
    }
    internal static JArray ValidateTargets(JArray value) {
      ConfigurationScriptTrust.Require(value != null && value.Count <= ConfigurationScriptTrust.MaxRows && Encoding.UTF8.GetByteCount(value.ToString(Formatting.None)) <= 8 * 1024 * 1024);
      var ids = new HashSet<string>(StringComparer.Ordinal); var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var item in value) {
        var target = item as JObject; ConfigurationScriptTrust.Exact(target, "id", "libraryId", "relativePath");
        var identity = (JObject)target.DeepClone(); identity["permissionBinding"] = PermissionBinding; ConfigurationScriptTrust.ValidateIdentity(identity);
        ConfigurationScriptTrust.Require(ids.Add((string)target["id"]) && paths.Add((string)target["libraryId"] + "/" + (string)target["relativePath"]), "TRUST_INVENTORY_CHANGED");
      }
      return (JArray)value.DeepClone();
    }
    /// <summary>Locates a legacy binding inside the current completely scanned library scope.</summary>
    internal JObject PreviousLocation(string library, string relative) {
      var located = roots.TryGetValue(library, out var root);
      RequireIdentityScan(complete && located, "previous-library-unscanned");
      return new JObject { ["libraryId"] = library, ["relativePath"] = relative, ["canonicalRoot"] = root };
    }
    /// <summary>Checks whether the prior logical library has a unique root in the complete current scan.</summary>
    internal bool IsLibraryScanned(string library) {
      return complete && roots.ContainsKey(library);
    }
    /// <summary>Uses the configured application for the same entry when the former project is outside the active inventory.</summary>
    internal bool TryUseActiveProjectLocation(JObject prior, JObject current) {
      if (!complete || completeEntries == null || (string)prior["id"] != (string)current["id"] ||
          (string)prior["relativePath"] != (string)current["relativePath"] || IsLibraryScanned((string)prior["libraryId"])) return false;

      var project = Settings.NodeProjectRoot;
      if (string.IsNullOrWhiteSpace(project)) return false;
      var active = Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar);
      var historical = (string)prior["canonicalRoot"];
      if (!string.Equals(active, (string)current["canonicalRoot"], StringComparison.OrdinalIgnoreCase) ||
          roots.Values.Any(root => Contains(root, historical) || Contains(historical, root))) return false;

      ConfigurationScriptTrust.Require(reboundProjectRoot == null || string.Equals(reboundProjectRoot, active,
        StringComparison.OrdinalIgnoreCase), "TRUST_ROOT_CHANGED");
      reboundProjectRoot = active;
      return true;
    }
    /// <summary>Proves an observed inactive owner is absent without adding its library to the active scan.</summary>
    internal bool TryProveHistoricalAbsence(JObject prior) {
      if (!complete) return false;
      ConfigurationScriptIdentity.Validate(prior);
      var root = (string)prior["canonicalRoot"];
      var old = Path.GetFullPath(Path.Combine(root, ((string)prior["relativePath"]).Replace('/', Path.DirectorySeparatorChar)));
      ConfigurationScriptTrust.Require(Contains(root, old), "TRUST_IDENTITY_CHANGED");
      var proofKey = HistoricalLocationKey(prior);
      if (historicalAbsence.Contains(proofKey)) return true;
      var existingLocks = new HashSet<string>(directories.Keys, StringComparer.OrdinalIgnoreCase);
      string missing = null;
      string currentRootIdentity = null;
      var elapsed = Stopwatch.StartNew();
      var phase = "volume"; var phaseStart = 0L; var code = "NONE"; var nativeError = 0;
      var checkedPath = Path.GetPathRoot(old);
      Action<string, string, int> rejected = (reason, path, error) => { code = reason; checkedPath = path; nativeError = error; };
      try {
        var parent = Path.GetDirectoryName(old);
        var current = Path.GetPathRoot(old);
        // A missing/offline volume is unavailable evidence, never proof that the old owner disappeared.
        if (!DirectoryPresent(current, rejected)) { code = "VOLUME_UNAVAILABLE"; throw new DirectoryNotFoundException(); }
        LockAncestors(current, true, rejected);
        phase = "ancestors"; phaseStart = elapsed.ElapsedMilliseconds;
        foreach (var component in parent.Substring(current.Length).Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)) {
          current = Path.Combine(current, component);
          checkedPath = current;
          if (!DirectoryPresent(current, rejected)) { missing = current; break; }
          LockAncestors(current, true, rejected);
          if (string.Equals(current, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) {
            phase = "root-identity"; phaseStart = elapsed.ElapsedMilliseconds; code = "ROOT_IDENTITY_UNAVAILABLE";
            currentRootIdentity = RootIdentity(current, rejected);
            // A different directory incarnation is not evidence that the exact old script slot is occupied.
            if (currentRootIdentity != (string)prior["rootIdentity"])
              RecordHistoricalDiagnostic(prior, root, current, phase, "observed", "ROOT_FILE_ID_CHANGED", 0, elapsed.ElapsedMilliseconds - phaseStart);
            phase = "ancestors"; phaseStart = elapsed.ElapsedMilliseconds; code = "NONE";
          }
        }
        phase = "old-entry"; phaseStart = elapsed.ElapsedMilliseconds; checkedPath = old;
        if (missing == null) { RequireAbsent(old, rejected); missing = old; }
        // Recheck the FIRST missing component, so a newly inserted directory/junction cannot hide an old slot.
        phase = "absence-recheck"; phaseStart = elapsed.ElapsedMilliseconds; checkedPath = missing;
        RequireAbsent(missing, rejected);
      } catch (ConfigurationScriptTrust.TrustException error) {
        if (error.Code == "TRUST_OLD_LOCATION_PRESENT") HistoricalOccupied++;
        else HistoricalChanged++;
        RecordHistoricalDiagnostic(prior, root, checkedPath, phase, "blocked", code == "NONE" ? "TRUST_CHECK_REJECTED" : code, nativeError, elapsed.ElapsedMilliseconds - phaseStart);
        if (error.Code == "TRUST_OLD_LOCATION_PRESENT" && DiagnoseHistoricalOccupants && phase == "old-entry" && checkedPath == old) {
          try { RecordHistoricalOccupant(prior, old); } catch { /* Diagnostics cannot change the occupied rejection. */ }
        }
        missing = null;
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException) {
        HistoricalUnavailable++;
        if (code == "NONE") code = error is UnauthorizedAccessException ? "PATH_ACCESS_DENIED" : error is System.Security.SecurityException ? "PATH_SECURITY_DENIED" : "PATH_IO_UNAVAILABLE";
        var hresult = unchecked((uint)error.HResult);
        var windowsError = (hresult & 0xffff0000u) == 0x80070000u ? (int)(hresult & 0xffffu) : 0;
        RecordHistoricalDiagnostic(prior, root, checkedPath, phase, "unavailable", code, windowsError, elapsed.ElapsedMilliseconds - phaseStart);
        missing = null;
      } finally {
        if (missing == null) foreach (var path in directories.Keys.Where(path => !existingLocks.Contains(path)).ToArray()) {
          directories[path].Dispose(); directories.Remove(path);
        }
      }
      if (missing == null) return false;
      absentPreviousLocations.Add(missing);
      historicalAbsence.Add(proofKey);
      if (currentRootIdentity != null) historicalRootIdentities[root] = currentRootIdentity;
      HistoricalAbsent++;
      phaseStart = elapsed.ElapsedMilliseconds;
      try { Revalidate(); }
      catch {
        RecordHistoricalDiagnostic(prior, root, null, "source-revalidate", "blocked", "SOURCE_REVALIDATION_REJECTED", 0, elapsed.ElapsedMilliseconds - phaseStart);
        throw;
      }
      RecordHistoricalDiagnostic(prior, root, missing, "proof-complete", "absent", "OLD_SLOT_ABSENT", 0, elapsed.ElapsedMilliseconds);
      return true;
    }
    /// <summary>Proves that an inactive historical slot now holds an unchanged copy under the current logical library.</summary>
    internal bool TryProveHistoricalDeployment(JObject prior, JObject current) {
      ConfigurationScriptIdentity.Validate(prior);
      var root = (string)prior["canonicalRoot"];
      var old = Path.GetFullPath(Path.Combine(root, ((string)prior["relativePath"]).Replace('/', Path.DirectorySeparatorChar)));
      var key = HistoricalDeploymentKey(prior, current);
      if (!complete || (string)prior["id"] != (string)current["id"] || (string)prior["relativePath"] != (string)current["relativePath"] ||
          (string)prior["libraryId"] == (string)current["libraryId"] || IsLibraryScanned((string)prior["libraryId"]) || IsPreviousLocationScanned(prior) ||
          !inventory.OfType<JObject>().Any(source => JToken.DeepEquals(source, current))) return false;
      if (historicalDeployments.Contains(key)) { Revalidate(); return true; }
      var existingLocks = new HashSet<string>(directories.Keys, StringComparer.OrdinalIgnoreCase);
      var entryCount = entries.Count;
      var elapsed = Stopwatch.StartNew();
      var phase = "owner-ancestors"; var code = "HISTORICAL_PATH_UNAVAILABLE"; var checkedPath = Path.GetPathRoot(old); var nativeError = 0;
      string liveRootIdentity = null;
      var prepared = false;
      Action<string, string, int> rejected = (reason, path, error) => { code = reason; checkedPath = path; nativeError = error; };
      try {
        ConfigurationScriptTrust.Require(Contains(root, old), "TRUST_IDENTITY_CHANGED");
        var path = Path.GetPathRoot(old);
        ConfigurationScriptTrust.Require(DirectoryPresent(path, rejected), "TRUST_ROOT_CHANGED");
        LockAncestors(path, true, rejected);
        var parent = Path.GetDirectoryName(old);
        foreach (var component in parent.Substring(path.Length).Split(new[] { Path.DirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries)) {
          path = Path.Combine(path, component); checkedPath = path;
          ConfigurationScriptTrust.Require(DirectoryPresent(path, rejected), "TRUST_ROOT_CHANGED");
          LockAncestors(path, true, rejected);
        }
        phase = "owner-root"; checkedPath = root; code = "ROOT_FILE_ID_UNCHANGED";
        liveRootIdentity = RootIdentity(root, rejected);
        ConfigurationScriptTrust.Require(liveRootIdentity != (string)prior["rootIdentity"] && liveRootIdentity != (string)current["rootIdentity"], "TRUST_ROOT_CHANGED");
        phase = "owner-source"; checkedPath = old; code = "HISTORICAL_SOURCE_REJECTED";
        var previous = LockHistoricalFile(old, 2 * 1024 * 1024, elapsed);
        var active = entries.Single(entry => string.Equals(entry.Path, (string)current["canonicalFile"], StringComparison.OrdinalIgnoreCase));
        code = "SAME_FILE_OBJECT";
        ConfigurationScriptTrust.Require(previous.Identity != active.Identity, "TRUST_OLD_LOCATION_PRESENT");
        code = "SOURCE_CONTENT_CHANGED";
        ConfigurationScriptTrust.Require(previous.Hash == (string)prior["sourceHash"] && previous.Hash == active.Hash && active.Hash == (string)current["sourceHash"], "TRUST_SOURCE_CHANGED");
        phase = "owner-package"; checkedPath = Path.Combine(root, "package.json"); code = "HISTORICAL_SOURCE_REJECTED";
        var package = LockHistoricalFile(checkedPath, 1024 * 1024, elapsed);
        var activePackage = entries.Single(entry => string.Equals(entry.Path, Path.Combine((string)current["canonicalRoot"], "package.json"), StringComparison.OrdinalIgnoreCase));
        code = "PACKAGE_CONTENT_CHANGED";
        ConfigurationScriptTrust.Require(package.Hash == activePackage.Hash || HistoricalPackageDescription(package) == HistoricalPackageDescription(activePackage), "TRUST_ROOT_CHANGED");
        prepared = true;
      } catch (Exception error) when (error is ConfigurationScriptTrust.TrustException || error is IOException || error is UnauthorizedAccessException || error is System.Security.SecurityException ||
                                    error is JsonException || error is DecoderFallbackException) {
        if (error is ConfigurationScriptTrust.TrustException trustError && trustError.Code == "HISTORY_READ_LIMIT") code = "HISTORICAL_READ_LIMIT";
        if (error is JsonException || error is DecoderFallbackException) code = "PACKAGE_METADATA_INVALID";
        RecordHistoricalDiagnostic(prior, root, checkedPath, phase, "blocked", code, nativeError, elapsed.ElapsedMilliseconds);
      } finally {
        if (!prepared) {
          for (var index = entries.Count - 1; index >= entryCount; index--) { entries[index].Stream.Dispose(); entries.RemoveAt(index); }
          foreach (var path in directories.Keys.Where(path => !existingLocks.Contains(path)).ToArray()) { directories[path].Dispose(); directories.Remove(path); }
        }
      }
      if (!prepared) return false;
      historicalRootIdentities[root] = liveRootIdentity;
      historicalDeployments.Add(key);
      try { Revalidate(); }
      catch {
        RecordHistoricalDiagnostic(prior, root, null, "source-revalidate", "blocked", "SOURCE_REVALIDATION_REJECTED", 0, elapsed.ElapsedMilliseconds);
        throw;
      }
      HistoricalReplaced++;
      RecordHistoricalDiagnostic(prior, root, old, "owner-complete", "replaced", "OLD_BINDING_REPLACED", 0, elapsed.ElapsedMilliseconds);
      return true;
    }
    /// <summary>Ignores JSON whitespace while preserving all values and key order, including conditional exports and library identity.</summary>
    private string HistoricalPackageDescription(Entry entry) {
      if (packageDescriptions.TryGetValue(entry.Hash, out var description)) return description;
      var content = ReadBytes(entry, 1024 * 1024);
      try {
        description = ConfigurationRuntimeBridge.Parse(new UTF8Encoding(false, true).GetString(content), 1024 * 1024).ToString(Formatting.None);
        packageDescriptions.Add(entry.Hash, description); return description;
      } finally { Array.Clear(content, 0, content.Length); }
    }
    /// <summary>Retains a no-follow historical file without enrolling its inactive root in the current inventory.</summary>
    private Entry LockHistoricalFile(string path, int maximum, Stopwatch elapsed) {
      var existing = entries.SingleOrDefault(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));
      if (existing != null) return existing;
      Entry result = null; byte[] content = null;
      try {
        var remaining = (int)Math.Min(maximum, Math.Max(0, 64 * 1024 * 1024 - bytes));
        ConfigurationScriptTrust.Require(remaining > 0, "HISTORY_READ_LIMIT");
        result = OpenHistoricalFile(path, remaining, elapsed, out content);
        entries.Add(result); var entry = result; result = null; return entry;
      } finally {
        result?.Stream.Dispose();
        if (content != null) { bytes += content.Length; Array.Clear(content, 0, content.Length); }
      }
    }
    /// <summary>Binds a held deployment proof to both exact protected and current identities.</summary>
    private static string HistoricalDeploymentKey(JObject prior, JObject current) {
      return ConfigurationScriptTrust.Digest(new[] { HistoricalLocationKey(prior), (string)prior["id"], (string)prior["libraryId"], (string)prior["sourceHash"],
        (string)current["id"], (string)current["libraryId"], (string)current["relativePath"], (string)current["canonicalRoot"], (string)current["rootIdentity"], (string)current["sourceHash"] });
    }
    /// <summary>Classifies only public example occupants after fresh native verification; never supplies migration evidence.</summary>
    private void RecordHistoricalOccupant(JObject prior, string path) {
      var id = (string)prior["id"];
      var target = id == "2ba96b64-0bfc-4bd9-bd8a-e4a191355242" ? "hello" : id == "7a6b9e3b-3b7b-483e-82a7-f29b982672da" ? "demo" : null;
      if (target == null) return;
      if (historicalDiagnostics.Count >= 64) { HistoricalDiagnosticsOmitted++; return; }
      var current = inventory.OfType<JObject>().Single(item => (string)item["id"] == id);
      var elapsed = Stopwatch.StartNew();
      var phase = "attributes"; var status = "unavailable"; var code = "READ_UNAVAILABLE"; var kind = "unavailable";
      var fileObject = "unavailable"; var sourcePrior = "unavailable"; var sourceCurrent = "unavailable";
      var packagePrior = "unavailable"; var packageCurrent = "unavailable"; var packageRole = "unavailable"; var packageShape = "unavailable";
      Entry source = null, package = null;
      byte[] sourceBytes = null, packageBytes = null, factoryBytes = null;
      try {
        var attributes = File.GetAttributes(path);
        kind = (attributes & FileAttributes.ReparsePoint) != 0 ? "reparse" : (attributes & FileAttributes.Directory) != 0 ? "directory" :
          (attributes & FileAttributes.Device) != 0 ? "other" : "regular-file";
        if (kind != "regular-file") { code = "TYPE_REJECTED"; return; }
        phase = "source";
        source = OpenHistoricalFile(path, 2 * 1024 * 1024, elapsed, out sourceBytes);
        var active = entries.Single(entry => string.Equals(entry.Path, (string)current["canonicalFile"], StringComparison.OrdinalIgnoreCase));
        fileObject = source.Identity == active.Identity ? "same" : "different";
        sourcePrior = source.Hash == (string)prior["sourceHash"] ? "same" : "different";
        sourceCurrent = source.Hash == (string)current["sourceHash"] ? "same" : "different";
        phase = "package";
        package = OpenHistoricalFile(Path.Combine((string)prior["canonicalRoot"], "package.json"), 1024 * 1024, elapsed, out packageBytes);
        var metadata = ConfigurationRuntimeBridge.Parse(new UTF8Encoding(false, true).GetString(packageBytes), 1024 * 1024);
        var library = metadata["fastgoto"]?["libraryId"];
        packageRole = library == null ? "missing" : library.Type == JTokenType.String && ConfigurationRuntimeBridge.Uuid((string)library) ? HistoricalLibraryRole((string)library) : "invalid";
        if (packageRole != "missing" && packageRole != "invalid") {
          packagePrior = (string)library == (string)prior["libraryId"] ? "same" : "different";
          packageCurrent = (string)library == (string)current["libraryId"] ? "same" : "different";
        }
        var factory = entries.Single(entry => string.Equals(entry.Path, Path.Combine((string)current["canonicalRoot"], "package.json"), StringComparison.OrdinalIgnoreCase));
        // This public signed factory hash labels package shape only; it never confers identity ownership.
        if (factory.Hash == "1f5aac0361687f48f6950bfb3ddd5a1b233d686be046d5355c4ddbca9c0956c1") {
          factoryBytes = ReadBytes(factory, 1024 * 1024);
          var expected = ConfigurationRuntimeBridge.Parse(new UTF8Encoding(false, true).GetString(factoryBytes), 1024 * 1024);
          (metadata["fastgoto"] as JObject)?.Remove("libraryId"); (expected["fastgoto"] as JObject)?.Remove("libraryId");
          packageShape = JToken.DeepEquals(metadata, expected) ? "factory-except-library" : "other";
        }
        phase = "complete"; status = "observed"; code = "OCCUPANT_INSPECTED";
      } catch (ConfigurationScriptTrust.TrustException error) { code = error.Code == "HISTORY_READ_LIMIT" ? "READ_LIMIT" : "SOURCE_REJECTED"; }
      catch (UnauthorizedAccessException) { code = "ACCESS_DENIED"; }
      catch (IOException) { code = "IO_UNAVAILABLE"; }
      catch (Exception error) when (error is JsonException || error is DecoderFallbackException || error is System.Security.SecurityException) { code = "METADATA_UNAVAILABLE"; }
      catch (Exception) { code = "READ_UNAVAILABLE"; }
      finally {
        source?.Stream.Dispose(); package?.Stream.Dispose();
        foreach (var bytesRead in new[] { sourceBytes, packageBytes, factoryBytes }) if (bytesRead != null) Array.Clear(bytesRead, 0, bytesRead.Length);
        historicalDiagnostics.Add("CONFIG-IDENTITY-OCCUPANT target=" + target + ";phase=" + phase + ";status=" + status + ";code=" + code + ";kind=" + kind +
          ";rootPath=" + (string.Equals((string)prior["canonicalRoot"], (string)current["canonicalRoot"], StringComparison.OrdinalIgnoreCase) ? "same" : "different") +
          ";filePath=" + (string.Equals(path, (string)current["canonicalFile"], StringComparison.OrdinalIgnoreCase) ? "same" : "different") +
          ";fileObject=" + fileObject + ";sourcePrior=" + sourcePrior + ";sourceCurrent=" + sourceCurrent + ";packagePrior=" + packagePrior + ";packageCurrent=" + packageCurrent +
          ";priorLibrary=" + HistoricalLibraryRole((string)prior["libraryId"]) + ";currentLibrary=" + HistoricalLibraryRole((string)current["libraryId"]) +
          ";packageLibrary=" + packageRole + ";packageShape=" + packageShape + ";elapsedMs=" + Math.Min(120000, elapsed.ElapsedMilliseconds));
      }
    }
    /// <summary>Reads one bounded, no-follow historical file through a deny-write/delete handle.</summary>
    private static Entry OpenHistoricalFile(string path, int maximum, Stopwatch elapsed, out byte[] content) {
      content = null;
      var handle = OpenDirectory(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
      FileStream stream = null;
      try {
        ConfigurationScriptTrust.Require(!handle.IsInvalid, "HISTORY_SOURCE_REJECTED");
        stream = new FileStream(handle, FileAccess.Read); handle = null;
        var identity = NativeIdentity(stream);
        ConfigurationScriptTrust.Require(string.Equals(FinalPath(stream.SafeFileHandle), path, StringComparison.OrdinalIgnoreCase), "HISTORY_SOURCE_REJECTED");
        ConfigurationScriptTrust.Require(stream.Length <= maximum && elapsed.ElapsedMilliseconds <= 1000, "HISTORY_READ_LIMIT");
        content = new byte[(int)stream.Length]; var offset = 0;
        while (offset < content.Length) {
          ConfigurationScriptTrust.Require(elapsed.ElapsedMilliseconds <= 1000, "HISTORY_READ_LIMIT");
          var count = stream.Read(content, offset, Math.Min(65536, content.Length - offset));
          ConfigurationScriptTrust.Require(count > 0, "HISTORY_SOURCE_REJECTED"); offset += count;
        }
        ConfigurationScriptTrust.Require(stream.ReadByte() == -1 && identity == NativeIdentity(stream) &&
          string.Equals(FinalPath(stream.SafeFileHandle), path, StringComparison.OrdinalIgnoreCase), "HISTORY_SOURCE_REJECTED");
        var entry = new Entry { Path = path, Stream = stream, Identity = identity, Hash = Hex(content) }; stream = null; return entry;
      } finally { stream?.Dispose(); handle?.Dispose(); }
    }
    /// <summary>Projects known public library identities to fixed diagnostic categories, never to permissions.</summary>
    private static string HistoricalLibraryRole(string library) {
      return library == "cc1aabf8-0941-4531-b56f-1f9e75a75573" ? "starter" : library == "2f5a00f6-c59c-46ca-8ce7-79a477df520b" ? "runtime" : "other";
    }
    /// <summary>Records bounded branch diagnostics without exporting paths, retained UUIDs or exception text.</summary>
    private void RecordHistoricalDiagnostic(JObject prior, string root, string path, string phase, string status, string code, int nativeError, long milliseconds) {
      if (historicalDiagnostics.Count >= 64) { HistoricalDiagnosticsOmitted++; return; }
      var target = (string)prior["id"] == "2ba96b64-0bfc-4bd9-bd8a-e4a191355242" ? "hello" :
        (string)prior["id"] == "7a6b9e3b-3b7b-483e-82a7-f29b982672da" ? "demo" : "other";
      var volume = Path.GetPathRoot(root);
      var source = path == null ? "scope-unavailable" : string.Equals(path, volume, StringComparison.OrdinalIgnoreCase) ? "previous-volume" :
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ? "previous-root" : Contains(root, path) ? "previous-entry" : "previous-ancestor";
      var depth = 0;
      for (var parent = root; !string.IsNullOrEmpty(parent) && !string.Equals(parent, path, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent)) {
        if (++depth >= 256) break;
      }
      if (source == "previous-entry") depth = 0;
      if (path == null) depth = -1;
      historicalDiagnostics.Add("CONFIG-IDENTITY-PROOF target=" + target + ";phase=" + phase + ";status=" + status + ";code=" + code +
        ";pathSource=" + source + ";ancestorDepth=" + depth + ";nativeError=" + Math.Max(0, Math.Min(65535, nativeError)) +
        ";elapsedMs=" + Math.Max(0, Math.Min(120000, milliseconds)));
    }
    /// <summary>Proves no competing old owner through the complete scope, an absence lease or a held replacement proof.</summary>
    internal void RequirePreviousOwnerAbsent(JObject prior, JObject current) {
      var root = (string)prior["canonicalRoot"];
      var old = Path.GetFullPath(Path.Combine(root, ((string)prior["relativePath"]).Replace('/', Path.DirectorySeparatorChar)));
      ConfigurationScriptTrust.Require(Contains(root, old), "TRUST_IDENTITY_CHANGED");
      if (historicalAbsence.Contains(HistoricalLocationKey(prior))) { Revalidate(); return; }
      if (historicalDeployments.Contains(HistoricalDeploymentKey(prior, current))) { Revalidate(); return; }
      RequireIdentityScan(IsPreviousLocationScanned(prior), "previous-root-unscanned");
      if (string.Equals(old, (string)current["canonicalFile"], StringComparison.OrdinalIgnoreCase)) {
        // Windows can enable case-sensitive directories. Case-folded spelling alone is NOT
        // evidence of one entry; compare physical file IDs before allowing a case-only rename.
        try {
          ConfigurationScriptTrust.Require((File.GetAttributes(old) & FileAttributes.ReparsePoint) == 0, "TRUST_OLD_LOCATION_PRESENT");
          using (var previous = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.Read)) {
            var locked = entries.Single(entry => entry.Path == (string)current["canonicalFile"]);
            ConfigurationScriptTrust.Require(GetFileInformationByHandle(previous.SafeFileHandle, out var oldInfo) &&
              GetFileInformationByHandle(locked.Stream.SafeFileHandle, out var newInfo) && oldInfo.VolumeSerialNumber == newInfo.VolumeSerialNumber &&
              oldInfo.FileIndexHigh == newInfo.FileIndexHigh && oldInfo.FileIndexLow == newInfo.FileIndexLow, "TRUST_OLD_LOCATION_PRESENT");
          }
          return;
        } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
      }
      // A coordinated rename can reuse an old filename for a different script in the same complete inventory.
      if (inventory.OfType<JObject>().Any(source => (string)source["id"] != (string)current["id"] && (string)source["canonicalFile"] == old)) {
        Revalidate();
        return;
      }
      RequireAbsent(old);
      var parent = Path.GetDirectoryName(old);
      while (!Directory.Exists(parent)) { ConfigurationScriptTrust.Require(Contains(root, parent) && !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase), "TRUST_ROOT_CHANGED"); parent = Path.GetDirectoryName(parent); }
      LockAncestors(parent, true); absentPreviousLocations.Add(old); Revalidate();
    }
    /// <summary>Checks only whether a previous owner lies inside the complete current-library scope.</summary>
    internal bool IsPreviousLocationScanned(JObject prior) {
      return complete && roots.Values.Contains((string)prior["canonicalRoot"], StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>Binds cached negative evidence to the exact protected observation; live handles retain the current incarnation.</summary>
    private static string HistoricalLocationKey(JObject prior) {
      return ConfigurationScriptTrust.Digest(new[] { (string)prior["canonicalRoot"], (string)prior["rootIdentity"] ?? "", (string)prior["relativePath"] });
    }
    private static void RequireAbsent(string path, Action<string, string, int> rejected = null) {
      try { File.GetAttributes(path); rejected?.Invoke("OLD_SLOT_OCCUPIED", path, 0); throw new ConfigurationScriptTrust.TrustException("TRUST_OLD_LOCATION_PRESENT"); }
      catch (FileNotFoundException) { }
      catch (DirectoryNotFoundException) { }
      // Access denied, malformed paths, IO errors and all existing object types are rejection.
    }
    private string RootIdentity(string root, Action<string, string, int> rejected = null) {
      if (!directories.TryGetValue(root, out var handle)) {
        rejected?.Invoke("ROOT_HANDLE_UNAVAILABLE", root, 0);
        throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
      }
      if (!GetFileInformationByHandle(handle, out var info)) {
        rejected?.Invoke("DIRECTORY_INFO_FAILED", root, Marshal.GetLastWin32Error());
        throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
      }
      return Hex(Encoding.UTF8.GetBytes("fastgoto.root-file-id/v1:" + info.VolumeSerialNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" +
        info.FileIndexHigh.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + info.FileIndexLow.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
    private Entry LockFile(string file, long maximum) {
      var existing = entries.SingleOrDefault(entry => string.Equals(entry.Path, file, StringComparison.OrdinalIgnoreCase)); if (existing != null) return existing;
      ConfigurationScriptTrust.Require((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0, "TRUST_SOURCE_CHANGED");
      var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
      try {
        ConfigurationScriptTrust.Require(GetFileInformationByHandle(stream.SafeFileHandle, out var info) && info.NumberOfLinks == 1, "TRUST_SOURCE_CHANGED");
        ConfigurationScriptTrust.Require(stream.Length <= maximum && (bytes += stream.Length) <= 64 * 1024 * 1024 &&
          string.Equals(FinalPath(stream.SafeFileHandle), file, StringComparison.OrdinalIgnoreCase), "TRUST_SOURCE_CHANGED");
        string hash; using (var sha = SHA256.Create()) hash = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        var entry = new Entry { Path = file, Stream = stream, Hash = hash, Identity = NativeIdentity(stream) }; entries.Add(entry); stream = null; return entry;
      } finally { stream?.Dispose(); }
    }
    private string EntryFormat(string file, string root) {
      if (string.Equals(Path.GetExtension(file), ".mjs", StringComparison.OrdinalIgnoreCase)) return "module";
      if (string.Equals(Path.GetExtension(file), ".cjs", StringComparison.OrdinalIgnoreCase)) return "unsupported";
      for (var directory = Path.GetDirectoryName(file); Contains(root, directory); directory = Path.GetDirectoryName(directory)) {
        var manifest = Path.Combine(directory, "package.json");
        if (File.Exists(manifest)) {
          LockAncestors(manifest, false); var entry = LockFile(manifest, 1024 * 1024); entry.Stream.Position = 0;
          string json; using (var reader = new StreamReader(entry.Stream, new UTF8Encoding(false, true), true, 4096, true)) json = reader.ReadToEnd();
          return (string)ConfigurationRuntimeBridge.Parse(json, 1024 * 1024)["type"] == "module" ? "module" : "unsupported";
        }
        if (string.Equals(directory, root, StringComparison.OrdinalIgnoreCase)) break;
      }
      return "unsupported";
    }
    private void LockAncestors(string path, bool directory, Action<string, string, int> rejected = null) {
      for (var current = directory ? path : Path.GetDirectoryName(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) {
        if (directories.ContainsKey(current)) continue;
        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) {
          rejected?.Invoke("PATH_REPARSE_POINT", current, 0);
          throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
        }
        var handle = OpenDirectory(current, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) { var error = Marshal.GetLastWin32Error(); handle.Dispose(); rejected?.Invoke("DIRECTORY_OPEN_FAILED", current, error); throw new ConfigurationScriptTrust.TrustException("TRUST_SOURCE_CHANGED"); }
        try {
          if (!GetFileInformationByHandle(handle, out var information)) {
            rejected?.Invoke("DIRECTORY_INFO_FAILED", current, Marshal.GetLastWin32Error());
            throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
          }
          if ((information.Attributes & (uint)FileAttributes.ReparsePoint) != 0 || (information.Attributes & (uint)FileAttributes.Directory) == 0) {
            rejected?.Invoke((information.Attributes & (uint)FileAttributes.ReparsePoint) != 0 ? "PATH_REPARSE_POINT" : "PATH_NOT_DIRECTORY", current, 0);
            throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
          }
          string final;
          try { final = FinalPath(handle); }
          catch (ConfigurationScriptTrust.TrustException) { rejected?.Invoke("FINAL_PATH_UNAVAILABLE", current, Marshal.GetLastWin32Error()); throw; }
          if (!string.Equals(final.TrimEnd(Path.DirectorySeparatorChar), current.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) {
            rejected?.Invoke("FINAL_PATH_CHANGED", current, 0);
            throw new ConfigurationScriptTrust.TrustException("TRUST_ROOT_CHANGED");
          }
          directories.Add(current, handle); handle = null; } finally { handle?.Dispose(); }
      }
    }
    public void RequireRegisteredRoots(JArray requested) {
      var probe = ConfigurationScriptTrust.Empty(); probe["mode"] = "developer"; probe["roots"] = requested.DeepClone(); ConfigurationScriptTrust.Validate(probe);
      foreach (JObject root in requested) ConfigurationScriptTrust.Require(roots.TryGetValue((string)root["libraryId"], out var path) && projectPaths.Contains(path) && path == (string)root["canonicalPath"], "TRUST_ROOT_CHANGED");
    }
    public bool IsInRegisteredScope(JObject evidence, JArray registered) => registered.OfType<JObject>().Any(root =>
      (string)root["libraryId"] == (string)evidence["libraryId"] && (string)root["canonicalPath"] == (string)evidence["canonicalRoot"] && Contains((string)root["canonicalPath"], (string)evidence["canonicalFile"]));
    public void Revalidate() {
      var elapsed = Stopwatch.StartNew(); RevalidationCount++;
      try {
      ConfigurationScriptTrust.Require(!disposed, "TRUST_SOURCE_CHANGED");
      if (reboundProjectRoot != null) {
        var project = Settings.NodeProjectRoot;
        ConfigurationScriptTrust.Require(!string.IsNullOrWhiteSpace(project) && string.Equals(reboundProjectRoot,
          Path.GetFullPath(project).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase), "TRUST_ROOT_CHANGED");
      }
      foreach (var path in absentPreviousLocations) RequireAbsent(path);
      foreach (var root in historicalRootIdentities) ConfigurationScriptTrust.Require(root.Value == RootIdentity(root.Key), "TRUST_ROOT_CHANGED");
      foreach (JObject source in inventory) ConfigurationScriptTrust.Require((string)source["rootIdentity"] == RootIdentity((string)source["canonicalRoot"]), "TRUST_ROOT_CHANGED");
      foreach (var directory in directories) ConfigurationScriptTrust.Require(GetFileInformationByHandle(directory.Value, out var directoryInfo) &&
        (directoryInfo.Attributes & (uint)FileAttributes.ReparsePoint) == 0 && (directoryInfo.Attributes & (uint)FileAttributes.Directory) != 0 &&
        string.Equals(FinalPath(directory.Value).TrimEnd(Path.DirectorySeparatorChar), directory.Key.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase), "TRUST_ROOT_CHANGED");
      foreach (var entry in entries) {
        ConfigurationScriptTrust.Require(NativeIdentity(entry.Stream) == entry.Identity, "TRUST_SOURCE_CHANGED");
        ConfigurationScriptTrust.Require(GetFileInformationByHandle(entry.Stream.SafeFileHandle, out var info) && info.NumberOfLinks == 1, "TRUST_SOURCE_CHANGED");
        ConfigurationScriptTrust.Require(string.Equals(FinalPath(entry.Stream.SafeFileHandle), entry.Path, StringComparison.OrdinalIgnoreCase) &&
          string.Equals(ScriptConfigurationService.PhysicalPath(entry.Path), entry.Path, StringComparison.OrdinalIgnoreCase), "TRUST_SOURCE_CHANGED");
        entry.Stream.Position = 0; using (var sha = SHA256.Create()) ConfigurationScriptTrust.Require(
          BitConverter.ToString(sha.ComputeHash(entry.Stream)).Replace("-", "").ToLowerInvariant() == entry.Hash, "TRUST_SOURCE_CHANGED");
      }
      if (pythonScope != null) { pythonScope(); ConfigurationScriptTrust.Require(pythonFiles.SetEquals(ScanPythonFiles()), "IDENTITY_REPAIR_INVENTORY_CHANGED"); return; }
      var configured = ConfiguredRootPaths().Select(ScriptConfigurationService.PhysicalPath).ToArray();
      ConfigurationScriptTrust.Require(configured.Length == roots.Count && configured.All(path => roots.Values.Contains(path, StringComparer.OrdinalIgnoreCase)), "TRUST_ROOT_CHANGED");
      if (complete) {
        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var visited = 0;
        var runtimeRoot = string.IsNullOrWhiteSpace(Settings.NodeRuntimePackageRoot) ? null : ScriptConfigurationService.PhysicalPath(Settings.NodeRuntimePackageRoot);
        foreach (var root in roots) foreach (var category in ScriptFeatureMetadata.Categories) {
          var top = Path.Combine(root.Value, category); if (!DirectoryPresent(top)) continue;
          var pending = new Stack<string>(); pending.Push(top);
          while (pending.Count > 0) {
            var directory = pending.Pop(); ConfigurationScriptTrust.Require(++visited <= 50000 && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0, "TRUST_INVENTORY_CHANGED");
            foreach (var file in Directory.EnumerateFiles(directory)) {
              if (Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal)) continue;
              if (string.Equals(root.Value, runtimeRoot, StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(file, Path.Combine(root.Value, "watch", "fast-watch.js"), StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(file, Path.Combine(root.Value, "node-init", "full-screen-bridge.js"), StringComparison.OrdinalIgnoreCase))) continue;
              if (!new[] { ".js", ".mjs", ".cjs" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
              ConfigurationScriptTrust.Require((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 && actual.Count < ConfigurationScriptTrust.MaxRows, "TRUST_INVENTORY_CHANGED");
              ConfigurationScriptTrust.Require(actual.Add(root.Key + "/" + file.Substring(root.Value.Length + 1).Replace(Path.DirectorySeparatorChar, '/')), "TRUST_INVENTORY_CHANGED");
            }
            foreach (var child in Directory.EnumerateDirectories(directory)) if (!Path.GetFileName(child).StartsWith(".", StringComparison.Ordinal)) pending.Push(child);
          }
        }
        var expected = new HashSet<string>((completeEntries ?? completeTargets).OfType<JObject>().Select(item => (string)item["libraryId"] + "/" + (string)item["relativePath"]), StringComparer.OrdinalIgnoreCase);
        ConfigurationScriptTrust.Require(actual.SetEquals(expected), "TRUST_INVENTORY_CHANGED");
      }
      } finally { RevalidationMilliseconds += elapsed.ElapsedMilliseconds; }
    }
    /// <summary>Reports a fixed incomplete-scan reason without disclosing retained identities or locations.</summary>
    internal static void RequireIdentityScan(bool condition, string reason) {
      if (condition) return;
      try { Log.log.Info("CONFIG-IDENTITY reason=" + reason); } catch { }
      throw new ConfigurationScriptTrust.TrustException("IDENTITY_SCAN_INCOMPLETE");
    }
    /// <summary>Uses the physical runtime root already resolved by Settings, without its package-link alias.</summary>
    private static IEnumerable<string> ConfiguredRootPaths() {
      return new[] { Settings.NodeRuntimeProjectRoot, Settings.NodeProjectRoot }.Where(path => !string.IsNullOrWhiteSpace(path))
        .Select(path => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar)).Distinct(StringComparer.OrdinalIgnoreCase);
    }
    /// <summary>Recognizes the configured application and its physical npm runtime outside the application's script categories.</summary>
    private static bool IsInstalledNpmRuntimePair(string first, string second, string projectRoot, string runtimePackageRoot) {
      if (string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(runtimePackageRoot)) return false;
      var application = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar);
      var installedRuntime = Path.Combine(application, "node_modules", "fastjs-runtime");
      if (!string.Equals(installedRuntime, Path.GetFullPath(runtimePackageRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)) return false;
      return (string.Equals(first, application, StringComparison.OrdinalIgnoreCase) && string.Equals(second, installedRuntime, StringComparison.OrdinalIgnoreCase)) ||
        (string.Equals(second, application, StringComparison.OrdinalIgnoreCase) && string.Equals(first, installedRuntime, StringComparison.OrdinalIgnoreCase));
    }
    /// <summary>Only missing directories are absent; access and IO failures make a scan incomplete.</summary>
    private static bool DirectoryPresent(string path, Action<string, string, int> rejected = null) {
      try {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
          rejected?.Invoke((attributes & FileAttributes.ReparsePoint) != 0 ? "PATH_REPARSE_POINT" : "PATH_NOT_DIRECTORY", path, 0);
        ConfigurationScriptTrust.Require((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0, "TRUST_INVENTORY_CHANGED");
        return true;
      } catch (FileNotFoundException) { return false; } catch (DirectoryNotFoundException) { return false; }
    }
    private static bool Contains(string root, string file) => file != null && (string.Equals(root, file, StringComparison.OrdinalIgnoreCase) || file.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    private static string Hex(byte[] bytes) { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    private static string FinalPath(SafeFileHandle handle) {
      var buffer = new StringBuilder(32768); var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0); ConfigurationScriptTrust.Require(length > 0 && length < buffer.Capacity, "TRUST_SOURCE_CHANGED");
      var value = buffer.ToString(); if (value.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) value = @"\\" + value.Substring(8); else if (value.StartsWith(@"\\?\", StringComparison.Ordinal)) value = value.Substring(4); return value;
    }
    public void Dispose() { if (disposed) return; disposed = true; foreach (var entry in entries) entry.Stream.Dispose(); foreach (var handle in directories.Values) handle.Dispose(); entries.Clear(); directories.Clear(); historicalDeployments.Clear(); packageDescriptions.Clear(); }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation {
      internal uint Attributes;
      internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
      internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
  }
}
