// Shared only by publisher tooling, the diagnostic launcher and the private instrumented Host.
// Do not link this file into the ordinary Host or use it as a fallback after a legacy ACL refusal.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FastGoTo.Testing {
  /// <summary>Native, retained admission of an explicitly selected publisher-owned test root.</summary>
  public static class PublisherTestRootGuard {
    public static string GetCurrentImagePath() {
      using (var process = Process.GetCurrentProcess()) return Canonical(process.MainModule.FileName);
    }

    public static PublisherTestRootAdmission AcquireOwner(string hostImagePath) {
      return new PublisherTestRootAdmission(hostImagePath, false);
    }

    // Preparation only. The private Host must always use AcquireOwner(GetCurrentImagePath()).
    public static PublisherTestRootAdmission AcquireOwnerForDirectory(string existingDirectory) {
      return new PublisherTestRootAdmission(existingDirectory, true);
    }

    public static PublisherTestRootAdmission Acquire(string hostImagePath, string root, string runId) {
      var admission = AcquireOwner(hostImagePath);
      try { admission.AdmitRun(root, runId); return admission; }
      catch { admission.Dispose(); throw; }
    }

    public static string Canonical(string path) {
      if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path.Length >= 260 ||
          !((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z')) ||
          path[1] != ':' || path[2] != '\\' || path.IndexOf(':', 2) >= 0 || path.IndexOf('/') >= 0 ||
          path.IndexOf('\0') >= 0) throw Fail("LOCAL_PATH");
      string full = Path.GetFullPath(path);
      if (full.Length > 3 && full.EndsWith("\\", StringComparison.Ordinal)) throw Fail("PATH_ALIAS");
      foreach (string segment in full.Substring(3).Split('\\')) {
        if (segment.Length == 0 && full.Length == 3) continue;
        if (segment.Length == 0 || segment.EndsWith(".", StringComparison.Ordinal) ||
            segment.EndsWith(" ", StringComparison.Ordinal) || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(segment, @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?\z", RegexOptions.IgnoreCase))
          throw Fail("PATH_ALIAS");
      }
      if (!string.Equals(full, path, StringComparison.OrdinalIgnoreCase)) throw Fail("PATH_ALIAS");
      return full;
    }

    internal static bool Within(string path, string root) {
      return string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }
    internal static InvalidDataException Fail(string code) { return new InvalidDataException("PUBLISHER_TEST_" + code); }
  }

  public sealed class PublisherTestRun {
    public string Root { get; internal set; }
    public string RunId { get; internal set; }
    public FileStream Lease { get; internal set; }
    public PublisherTestRootAdmission Admission { get; internal set; }
  }

  public sealed class PublisherTestRootAdmission : IDisposable {
    private const uint ReadControl = 0x00020000, DeleteAccess = 0x00010000;
    private const uint BackupOpenReparse = 0x02200000, OpenReparse = 0x00200000;
    private readonly Dictionary<string, Pinned> directories = new Dictionary<string, Pinned>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileStream> inputs = new Dictionary<string, FileStream>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Pinned> leasePins = new Dictionary<string, Pinned>(StringComparer.OrdinalIgnoreCase);
    private readonly string currentSid;
    private string anchor;
    private Pinned runPin;
    private FileStream controllerLease;
    private bool disposed, cleanupStarted;
    public string HostImagePath { get; private set; }
    public string OwnerRoot { get; private set; }
    public string WorkspaceRoot { get; private set; }
    public string TestRunsRoot { get { return localParent ?? Path.Combine(OwnerRoot, "test-runs"); } }
    private readonly string localParent;
    public string Root { get; private set; }
    public string RunId { get; private set; }

    // Separate scope for derived immutable cache bytes. It cannot admit a test Host or create a release transaction.
    public static PublisherTestRootAdmission OpenPreparedCache(string workspace) {
      return new PublisherTestRootAdmission(workspace);
    }

    private PublisherTestRootAdmission(string workspace) {
      currentSid = WindowsIdentity.GetCurrent().User.Value;
      try {
        WorkspaceRoot = PublisherTestRootGuard.Canonical(workspace);
        if (GetDriveType(Path.GetPathRoot(WorkspaceRoot)) != 3 || WorkspaceRoot.Length <= 3)
          throw Error("CACHE_WORKSPACE");
        OwnerRoot = WorkspaceRoot;
        anchor = WorkspaceRoot;
        PinChain(WorkspaceRoot, false);
        ValidateAcl(directories[anchor].Handle, true);
        Root = Path.Combine(WorkspaceRoot, "cache");
      } catch { Dispose(); throw; }
    }

    // Local formal P0 never accepts a caller-selected base directory.
    public static PublisherTestRootAdmission OpenLocalP0() { return new PublisherTestRootAdmission(); }

    private PublisherTestRootAdmission() {
      currentSid = WindowsIdentity.GetCurrent().User.Value;
      OwnerRoot = PublisherTestRootGuard.Canonical(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
      localParent = Path.Combine(OwnerRoot, "FastTestRuns");
      anchor = localParent;
      try {
        if (GetDriveType(Path.GetPathRoot(OwnerRoot)) != 3) throw Error("FIXED_VOLUME");
        PinChain(OwnerRoot, false);
        foreach (var item in directories.Values) ValidateLocalAncestor(item);
      } catch { Dispose(); throw; }
    }

    private void ValidateLocalAncestor(Pinned item) {
      VerifyPinned(item);
      // The no-delete pin preserves object identity. Refuse alternate principals that could
      // redirect it, change its security, or replace its children during this invocation.
      CheckLocalAncestorAccess(ReadSecurityDescriptor(item.Handle), currentSid, item.Path == Path.GetPathRoot(item.Path));
    }

    private static void CheckLocalAncestorAccess(RawSecurityDescriptor descriptor, string currentSid, bool volume) {
      string owner = descriptor.Owner == null ? null : descriptor.Owner.Value;
      if (owner != currentSid && owner != "S-1-5-18" && owner != "S-1-5-32-544" &&
          !(volume && owner == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"))
        throw Error("LOCAL_ANCESTOR_OWNER");
      if (descriptor.DiscretionaryAcl == null) throw Error("LOCAL_ANCESTOR_DACL");
      foreach (GenericAce ace in descriptor.DiscretionaryAcl) {
        var rule = ace as CommonAce;
        if (rule == null || rule.IsCallback) throw Error("LOCAL_ANCESTOR_ACE");
        if (rule.AceQualifier == AceQualifier.AccessDenied || (rule.AceFlags & AceFlags.InheritOnly) != 0) continue;
        if (rule.AceQualifier != AceQualifier.AccessAllowed) throw Error("LOCAL_ANCESTOR_ACE");
        string sid = rule.SecurityIdentifier.Value;
        if (sid == currentSid || sid == "S-1-5-18" || sid == "S-1-5-32-544") continue;
        const int mutable = 0x500D0152; // generic all/write, owner/DACL/delete, delete-child, attributes/EA, add-file
        int mask = mutable | (volume ? 0 : 4);
        if ((rule.AccessMask & mask) != 0) throw Error("LOCAL_ANCESTOR_WRITE");
      }
    }

    public void CheckFormalEvidenceOwner(string session) {
      ValidateId(session);
      if (HostImagePath == null || Path.GetFileName(OwnerRoot) != "formal-scratch-" + session ||
          !string.Equals(HostImagePath, Path.Combine(OwnerRoot, "test-product", "FastGoTo.exe"), StringComparison.OrdinalIgnoreCase))
        throw Error("FORMAL_EVIDENCE_OWNER");
      ValidateIdentity();
      PinChain(Path.Combine(WorkspaceRoot, "evidence", Path.GetFileName(OwnerRoot)), true);
    }

    public string CreateVerificationSettingsDirectory(string session) {
      CheckFormalEvidenceOwner(session);
      if (Root == null || RunId == null) throw Error("FORMAL_RUN_REQUIRED");
      string path = Path.Combine(Root, "verification-settings");
      CreateDirectoryAtomic(path);
      PinDirectory(path, true);
      return path;
    }

    public void SaveFormalP0Evidence(PublisherTestRootAdmission local, string session, bool completed) {
      CheckFormalEvidenceOwner(session);
      if (local == null || (local.localParent == null && !object.ReferenceEquals(this, local))) throw Error("FORMAL_RUN_REQUIRED");
      local.ValidateControllerOwnership(local.controllerLease);
      string destination = Path.Combine(WorkspaceRoot, "evidence", Path.GetFileName(OwnerRoot));
      foreach (string relative in new[] { "p0-result.json", "p0-runner.log", @"probe-session\output.log", @"logs\node.log", @"logs\python.log" }) {
        string source = Path.Combine(local.Root, relative);
        uint attributes;
        if (!TryAttributes(source, out attributes) && (!completed || relative.StartsWith(@"logs\"))) continue;
        using (var digest = System.Security.Cryptography.SHA256.Create()) {
          var input = local.OpenInput(source, 4 * 1024 * 1024);
          input.Position = 0;
          byte[] expected = digest.ComputeHash(input);
          input.Position = 0;
          string name = local.RunId + "-" + Path.GetFileName(relative);
          using (var output = NewPrivateFile(Path.Combine(destination, name))) {
            input.CopyTo(output); output.Flush(true); output.Position = 0;
            if (!expected.SequenceEqual(digest.ComputeHash(output))) throw Error("FORMAL_EVIDENCE_HASH");
          }
        }
      }
    }

    public string LocalIdentity {
      get {
        if (localParent == null || runPin == null) throw Error("LOCAL_RUN_REQUIRED");
        ValidateIdentity();
        var id = runPin.Identity;
        return string.Format(CultureInfo.InvariantCulture, "{0:x8}{1:x8}{2:x8}", id.Volume, id.IndexHigh, id.IndexLow);
      }
    }

    public void BindLocalRun(string root, string runId, string identity) {
      if (localParent == null || identity == null || !Regex.IsMatch(identity, @"\A[a-f0-9]{24}\z")) throw Error("LOCAL_IDENTITY");
      AdmitRun(root, runId);
      if (LocalIdentity != identity) throw Error("LOCAL_IDENTITY");
    }

    internal PublisherTestRootAdmission(string path, bool directoryOnly) {
      currentSid = WindowsIdentity.GetCurrent().User.Value;
      try {
        path = PublisherTestRootGuard.Canonical(path);
        if (GetDriveType(Path.GetPathRoot(path)) != 3) throw Error("FIXED_VOLUME");
        string start = directoryOnly ? path : Path.GetDirectoryName(path);
        var owners = new List<string>();
        for (var cursor = new DirectoryInfo(start); cursor != null; cursor = cursor.Parent) {
          if (Regex.IsMatch(cursor.Name, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}-[a-f0-9]{32}\z") &&
              cursor.Parent != null && cursor.Parent.Name == "work" && cursor.Parent.Parent != null)
            owners.Add(cursor.FullName);
        }
        if (owners.Count != 1) throw Error("OWNER_PATH");
        OwnerRoot = owners[0];
        WorkspaceRoot = Path.GetDirectoryName(Path.GetDirectoryName(OwnerRoot));
        // Pin the full volume-to-object chain before reading the marker or relying on an ACL.
        PinChain(start, false);
        anchor = WorkspaceRoot;
        var parent = Directory.GetParent(WorkspaceRoot);
        if (parent != null && parent.FullName.Length > 3 && IsStrictProtected(directories[parent.FullName])) anchor = parent.FullName;
        ValidateAcl(directories[anchor].Handle, true);
        for (var cursor = new DirectoryInfo(start); cursor != null && PublisherTestRootGuard.Within(cursor.FullName, anchor); cursor = cursor.Parent)
          ValidateAcl(directories[cursor.FullName].Handle, cursor.FullName == anchor);
        string markerPath = Path.Combine(OwnerRoot, ".fast-publisher-work.json");
        string markerText = ReadTrustedInput(markerPath, 8192, false);
        var propertyNames = Regex.Matches(markerText, "\"(?<key>(?:\\\\.|[^\"\\\\])*)\"\\s*:")
          .Cast<Match>().Select(match => match.Groups["key"].Value).ToArray();
        if (propertyNames.Length != 5 || propertyNames.Distinct(StringComparer.Ordinal).Count() != 5 ||
            propertyNames.Any(key => !new[] { "schemaVersion", "root", "id", "ownerSid", "createdUtc" }.Contains(key)))
          throw Error("OWNER_MARKER_SCHEMA");
        var serializer = new JavaScriptSerializer { MaxJsonLength = 8192, RecursionLimit = 8 };
        var marker = serializer.DeserializeObject(markerText) as Dictionary<string, object>;
        string id = Text(marker, "id"), owner = Text(marker, "ownerSid"), created = Text(marker, "createdUtc");
        object schema;
        DateTimeOffset timestamp;
        if (marker == null || marker.Count != 5 || !marker.TryGetValue("schemaVersion", out schema) || !(schema is int) || (int)schema != 1 ||
            !Regex.IsMatch(id, @"\A[a-f0-9]{32}\z") || !OwnerRoot.EndsWith("-" + id, StringComparison.Ordinal) ||
            !string.Equals(PublisherTestRootGuard.Canonical(Text(marker, "root")), OwnerRoot, StringComparison.OrdinalIgnoreCase) ||
            owner != currentSid || !DateTimeOffset.TryParseExact(created, "o", CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp) ||
            timestamp.Offset != TimeSpan.Zero || timestamp > DateTimeOffset.UtcNow.AddMinutes(5)) throw Error("OWNER_MARKER");
        PinBusyLease(Path.Combine(OwnerRoot, ".active"));
        if (!directoryOnly) {
          if (!string.Equals(Path.GetFileName(path), "FastGoTo.exe", StringComparison.OrdinalIgnoreCase)) throw Error("HOST_IMAGE");
          // No content is consumed here. The caller authenticates diagnostic payload bytes first.
          OpenInput(path, 0);
          HostImagePath = path;
        }
      } catch { Dispose(); throw; }
    }

    private static string Text(Dictionary<string, object> value, string key) {
      object result;
      if (value == null || !value.TryGetValue(key, out result) || !(result is string) || string.IsNullOrWhiteSpace((string)result))
        throw Error("MARKER_FIELD");
      return (string)result;
    }

    public PublisherTestRun CreateRun(string runId) {
      Check(); ValidateId(runId);
      if (Root != null || (HostImagePath == null && localParent == null)) throw Error("RUN_STATE");
      ValidateIdentity();
      CreatePrivateDirectory(TestRunsRoot);
      string root = Path.Combine(TestRunsRoot, "fast-" + runId);
      CreateDirectoryAtomic(root); // CREATE_NEW semantics: never adopt or repair an existing run.
      Root = root; RunId = runId;
      runPin = PinDirectory(root, true);
      try {
        // Legacy retention must never age out an interrupted formal run without verified evidence.
        // Write this before the legacy marker that makes a directory eligible for retention.
        if (localParent != null) {
          using (var pending = NewPrivateFile(Path.Combine(root, ".formal-p0-evidence-pending"))) { pending.Flush(true); }
        }
        using (var marker = NewPrivateFile(Path.Combine(root, ".fast-test-owner"))) {
          byte[] bytes = Encoding.UTF8.GetBytes(runId); marker.Write(bytes, 0, bytes.Length); marker.Flush(true);
        }
        controllerLease = NewPrivateFile(Path.Combine(root, ".fast-test-active"));
        PinBusyLease(Path.Combine(root, ".fast-test-active"));
        ReadInput(Path.Combine(root, ".fast-test-owner"), 64);
        return new PublisherTestRun { Root = Root, RunId = RunId, Lease = controllerLease, Admission = this };
      } catch {
        if (controllerLease != null) { controllerLease.Dispose(); controllerLease = null; }
        // Never recursively erase partial state on an uncertain creation outcome.
        throw;
      }
    }

    public void AdmitRun(string root, string runId) {
      Check(); ValidateId(runId);
      if ((HostImagePath == null && localParent == null) || Root != null) throw Error("RUN_STATE");
      root = PublisherTestRootGuard.Canonical(root);
      if (!string.Equals(root, Path.Combine(TestRunsRoot, "fast-" + runId), StringComparison.OrdinalIgnoreCase)) throw Error("RUN_ROOT");
      PinChain(root, true);
      Root = root; RunId = runId; runPin = directories[root];
      if (ReadInput(Path.Combine(root, ".fast-test-owner"), 64).Trim() != runId) throw Error("RUN_MARKER");
      PinBusyLease(Path.Combine(root, ".fast-test-active"));
      ValidateIdentity();
    }

    public void ValidateDirectory(string path) {
      Check(); path = AllowedPath(path); PinChain(path, true);
    }

    public void CreatePrivateDirectory(string path) {
      Check(); path = AllowedPath(path);
      if (directories.ContainsKey(path)) return; // Existing pinned Core scratch may receive its authorized AppContainer ACE later.
      var parent = Path.GetDirectoryName(path);
      if (!directories.ContainsKey(parent)) CreatePrivateDirectory(parent);
      uint attributes;
      if (!TryAttributes(path, out attributes)) CreateDirectoryAtomic(path);
      PinDirectory(path, true);
    }

    public string ReadInput(string path, int maximumBytes) {
      Check(); path = AllowedPath(path);
      if (maximumBytes < 1 || maximumBytes > 4 * 1024 * 1024) throw Error("INPUT_BOUND");
      return ReadTrustedInput(path, maximumBytes, true);
    }

    /// <summary>Rewrites only derived config.yml through its validated exclusive object handle, supporting Host replacement.</summary>
    public void WriteDerivedConfiguration(byte[] bytes) {
      Check();
      if (Root == null || bytes == null || bytes.Length > 65536) throw Error("CONFIG_BOUND");
      string path = Path.Combine(Root, "config.yml");
      var handle = CreateFile(path, 0x40000000 | ReadControl, 0, IntPtr.Zero, 4, OpenReparse, IntPtr.Zero);
      if (handle.IsInvalid) { handle.Dispose(); throw NativeError("CONFIG_OPEN"); }
      FileStream stream = null;
      try {
        ValidateHandle(handle, path, false); ValidateAcl(handle, false);
        stream = new FileStream(handle, FileAccess.Write, 4096, false);
        if (stream.Length > 65536) throw Error("CONFIG_BOUND");
        stream.SetLength(0); stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
      } finally { if (stream != null) stream.Dispose(); else handle.Dispose(); }
    }

    public void ValidateFile(string path) {
      Check(); path = AllowedPath(path); OpenInput(path, 0);
    }

    public void ReleaseInput(string path) {
      Check(); path = PublisherTestRootGuard.Canonical(path);
      if (Root == null || !PublisherTestRootGuard.Within(path, Root)) throw Error("INPUT_SCOPE");
      FileStream stream;
      if (inputs.TryGetValue(path, out stream)) { stream.Dispose(); inputs.Remove(path); }
    }

    public void ValidateIdentity() {
      Check();
      foreach (var pair in directories) {
        VerifyPinned(pair.Value);
        if (localParent != null && !PublisherTestRootGuard.Within(pair.Key, anchor)) ValidateLocalAncestor(pair.Value);
        // Only stable authority ancestors are rechecked. Core may legitimately add child-profile ACLs below the run.
        if (PublisherTestRootGuard.Within(pair.Key, anchor) &&
            (Root == null || !PublisherTestRootGuard.Within(pair.Key, Root) || pair.Key == Root))
          ValidateAcl(pair.Value.Handle, pair.Key == anchor);
      }
      foreach (var pair in leasePins) { VerifyPinned(pair.Value); AssertLeaseBusy(pair.Key); }
    }

    public void ValidateControllerOwnership(FileStream lease) {
      Check();
      if (Root == null || controllerLease == null || !object.ReferenceEquals(controllerLease, lease) || !lease.CanWrite ||
          !string.Equals(lease.Name, Path.Combine(Root, ".fast-test-active"), StringComparison.OrdinalIgnoreCase)) throw Error("CONTROLLER_LEASE");
      ValidateIdentity();
      FileInformation info = ValidateHandle(lease.SafeFileHandle, lease.Name, false);
      if (!SameIdentity(info, leasePins[lease.Name].Identity)) throw Error("CONTROLLER_IDENTITY");
      if (ReadInput(Path.Combine(Root, ".fast-test-owner"), 64).Trim() != RunId) throw Error("RUN_MARKER");
    }

    /// <summary>Caller must first prove exact process/profile idleness. Does not scan or adopt other roots.</summary>
    public void CompleteRun(FileStream lease) {
      ValidateControllerOwnership(lease);
      if (cleanupStarted) throw Error("CLEANUP_STATE");
      cleanupStarted = true;
      string markerPath = Path.Combine(Root, ".fast-test-owner");
      string activePath = Path.Combine(Root, ".fast-test-active");
      var entries = new List<Pinned>();
      var deleteHandles = new List<SafeFileHandle>();
      try {
        // Bound traversal and pin each parent before enumerating children. Never follow a redirect.
        var pending = new Stack<string>(); pending.Push(Root);
        while (pending.Count != 0) {
          string directory = pending.Pop();
          var pinned = PinDirectory(directory, false);
          foreach (string child in Directory.EnumerateFileSystemEntries(directory)) {
            if (entries.Count >= 100000) throw Error("CLEANUP_BOUND");
            string path = PublisherTestRootGuard.Canonical(child);
            uint attributes;
            if (!TryAttributes(path, out attributes) || (attributes & 0x400) != 0) throw Error("CLEANUP_REPARSE");
            if ((attributes & 0x10) != 0) { var entry = PinDirectory(path, false); entries.Add(entry); pending.Push(path); }
            else {
              using (var handle = OpenMetadata(path, false)) entries.Add(new Pinned(path, null, ValidateHandle(handle, path, false)));
            }
          }
        }
        // Finish all identity/lease checks before relinquishing authority reads or the original exclusive lease.
        ValidateControllerOwnership(lease);
        foreach (string path in inputs.Keys.Where(p => PublisherTestRootGuard.Within(p, Root)).ToArray()) ReleaseInput(path);
        // Preflight every other file while the ORIGINAL run lease still proves controller ownership.
        // An early busy-file failure leaves that lease intact so the same controller can safely retry.
        var fileDeletes = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Where(p => (p.Identity.Attributes & 0x10) == 0 && p.Path != activePath)) {
          var handle = OpenDelete(entry.Path, false);
          deleteHandles.Add(handle);
          if (!SameIdentity(entry.Identity, ValidateHandle(handle, entry.Path, false))) throw Error("CLEANUP_IDENTITY");
          fileDeletes.Add(entry.Path, handle);
        }
        Pinned activePin = leasePins[activePath]; activePin.Handle.Dispose(); leasePins.Remove(activePath);
        lease.Dispose(); controllerLease = null;
        var activeDelete = OpenDelete(activePath, false); deleteHandles.Add(activeDelete);
        if (!SameIdentity(activePin.Identity, ValidateHandle(activeDelete, activePath, false))) throw Error("CLEANUP_IDENTITY");
        fileDeletes.Add(activePath, activeDelete);
        foreach (var entry in entries.Where(p => (p.Identity.Attributes & 0x10) == 0 && p.Path != markerPath))
          MarkDelete(fileDeletes[entry.Path]);
        foreach (var pair in fileDeletes.Where(p => p.Key != markerPath)) pair.Value.Dispose();
        foreach (var entry in entries.Where(p => (p.Identity.Attributes & 0x10) != 0).OrderByDescending(p => p.Path.Length))
          DeleteDirectory(entry);
        string[] remaining = Directory.EnumerateFileSystemEntries(Root).Take(2).ToArray();
        if (remaining.Length != 1 || !string.Equals(remaining[0], markerPath, StringComparison.OrdinalIgnoreCase)) throw Error("CLEANUP_CHANGED");
        VerifyPinned(runPin);
        runPin.Handle.Dispose(); directories.Remove(Root);
        using (var rootDelete = OpenDelete(Root, true)) {
          if (!SameIdentity(runPin.Identity, ValidateHandle(rootDelete, Root, true))) throw Error("CLEANUP_IDENTITY");
          MarkDelete(fileDeletes[markerPath]); fileDeletes[markerPath].Dispose();
          MarkDelete(rootDelete);
        }
      } finally {
        foreach (var handle in deleteHandles) handle.Dispose();
        if (controllerLease != null && controllerLease.CanWrite) cleanupStarted = false;
      }
    }

    private void DeleteDirectory(Pinned entry) {
      VerifyPinned(entry);
      if (Directory.EnumerateFileSystemEntries(entry.Path).Any()) throw Error("CLEANUP_CHANGED");
      // A new handle must name the captured object after dropping our no-delete pin. A replacement is never deleted.
      entry.Handle.Dispose(); directories.Remove(entry.Path);
      using (var handle = OpenDelete(entry.Path, true)) {
        if (!SameIdentity(entry.Identity, ValidateHandle(handle, entry.Path, true)))
          throw Error("CLEANUP_IDENTITY");
        MarkDelete(handle);
      }
    }

    private static void MarkDelete(SafeFileHandle handle) {
      var disposition = new FileDisposition { Delete = true };
      if (!SetFileInformationByHandle(handle, 4, ref disposition, 1)) throw NativeError("DELETE");
    }

    private SafeFileHandle OpenDelete(string path, bool directory) {
      // Exclusive access prevents a new reader/writer or name substitution while this exact object is deleted.
      var handle = CreateFile(path, DeleteAccess | ReadControl, 0, IntPtr.Zero, 3,
        directory ? BackupOpenReparse : OpenReparse, IntPtr.Zero);
      if (handle.IsInvalid) { handle.Dispose(); throw NativeError("CLEANUP_BUSY"); }
      return handle;
    }

    private string AllowedPath(string path) {
      path = PublisherTestRootGuard.Canonical(path);
      if (!PublisherTestRootGuard.Within(path, Root ?? OwnerRoot)) throw Error("PATH_SCOPE");
      return path;
    }

    private string ReadTrustedInput(string path, int maximumBytes, bool scoped) {
      if (scoped) path = AllowedPath(path);
      var stream = OpenInput(path, maximumBytes);
      if (stream.Length > maximumBytes) throw Error("INPUT_SIZE");
      byte[] bytes = new byte[(int)stream.Length]; stream.Position = 0;
      for (int offset = 0; offset < bytes.Length;) {
        int read = stream.Read(bytes, offset, bytes.Length - offset);
        if (read == 0) throw Error("INPUT_READ"); offset += read;
      }
      string text = new UTF8Encoding(false, true).GetString(bytes);
      return text.Length > 0 && text[0] == '\uFEFF' ? text.Substring(1) : text;
    }

    private FileStream OpenInput(string path, int maximumBytes) {
      FileStream existing;
      if (inputs.TryGetValue(path, out existing)) {
        ValidateHandle(existing.SafeFileHandle, path, false); return existing;
      }
      PinChain(Path.GetDirectoryName(path), true);
      var handle = CreateFile(path, 0x80000000 | ReadControl, 1, IntPtr.Zero, 3, OpenReparse, IntPtr.Zero);
      if (handle.IsInvalid) { handle.Dispose(); throw NativeError("INPUT_OPEN"); }
      FileStream stream = null;
      try {
        ValidateHandle(handle, path, false); ValidateAcl(handle, false);
        stream = new FileStream(handle, FileAccess.Read, 4096, false);
        if (maximumBytes != 0 && (stream.Length > maximumBytes)) throw Error("INPUT_SIZE");
        inputs.Add(path, stream); return stream;
      } catch { if (stream != null) stream.Dispose(); else handle.Dispose(); throw; }
    }

    private void PinBusyLease(string path) {
      var handle = OpenMetadata(path, false);
      try {
        var info = ValidateHandle(handle, path, false);
        if (info.SizeHigh != 0 || info.SizeLow > 4096) throw Error("LEASE_SIZE");
        ValidateAcl(handle, false);
        AssertLeaseBusy(path);
        leasePins.Add(path, new Pinned(path, handle, info));
      } catch { handle.Dispose(); throw; }
    }

    private static void AssertLeaseBusy(string path) {
      using (var probe = CreateFile(path, 0xC0000000, 0, IntPtr.Zero, 3, OpenReparse, IntPtr.Zero)) {
        if (!probe.IsInvalid) throw Error("LEASE_NOT_HELD");
        // Only a sharing violation proves a conflicting live owner. Access denied/missing are not leases.
        if (Marshal.GetLastWin32Error() != 32) throw Error("LEASE_UNPROVEN");
      }
    }

    private void PinChain(string path, bool strict) {
      if (directories.ContainsKey(path)) return;
      string parent = Path.GetDirectoryName(path);
      if (!string.IsNullOrEmpty(parent)) PinChain(parent, strict);
      PinDirectory(path, strict && anchor != null && PublisherTestRootGuard.Within(path, anchor));
    }

    private Pinned PinDirectory(string path, bool strict) {
      Pinned existing;
      if (directories.TryGetValue(path, out existing)) return existing;
      var handle = OpenMetadata(path, true);
      try {
        var pinned = new Pinned(path, handle, ValidateHandle(handle, path, true));
        if (strict) ValidateAcl(handle, path == anchor || (localParent != null && Path.GetDirectoryName(path) == localParent));
        directories.Add(path, pinned); return pinned;
      } catch { handle.Dispose(); throw; }
    }

    private static SafeFileHandle OpenMetadata(string path, bool directory) {
      // Metadata-only access can coexist with FileShare.None data leases; no handle is inheritable.
      var handle = CreateFile(path, ReadControl, 3, IntPtr.Zero, 3, directory ? BackupOpenReparse : OpenReparse, IntPtr.Zero);
      if (handle.IsInvalid) { handle.Dispose(); throw NativeError("PIN_OPEN"); }
      return handle;
    }

    private bool IsStrictProtected(Pinned pin) {
      try { ValidateAcl(pin.Handle, true); return true; }
      catch (InvalidDataException) { return false; }
    }

    private static RawSecurityDescriptor ReadSecurityDescriptor(SafeFileHandle handle) {
      IntPtr owner, group, dacl, sacl, descriptor;
      uint result = GetSecurityInfo(handle, 1, 0x15, out owner, out group, out dacl, out sacl, out descriptor);
      if (result != 0) throw Error("ACL_READ");
      try {
        uint length = GetSecurityDescriptorLength(descriptor);
        if (length < 20 || length > 65536) throw Error("ACL_SIZE");
        byte[] bytes = new byte[(int)length]; Marshal.Copy(descriptor, bytes, 0, bytes.Length);
        return new RawSecurityDescriptor(bytes, 0);
      } finally { LocalFree(descriptor); }
    }

    private void ValidateAcl(SafeFileHandle handle, bool requireProtected) {
      var security = ReadSecurityDescriptor(handle);
      if (security.Owner == null || security.Owner.Value != currentSid || security.DiscretionaryAcl == null ||
          (security.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
          (requireProtected && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)) throw Error("ACL_OWNER");
      // Match the diagnostic installation policy through the retained handle, not a second path lookup.
      // Unlabeled objects keep Windows' implicit medium/no-write-up policy; explicit low labels fail closed.
      if (security.SystemAcl != null) foreach (GenericAce ace in security.SystemAcl) {
        if ((int)ace.AceType != 0x11) continue;
        var label = new byte[ace.BinaryLength]; ace.GetBinaryForm(label, 0);
        if (label.Length < 20) throw Error("INTEGRITY_LABEL");
        var sid = new SecurityIdentifier(label, 8);
        var sidBytes = new byte[sid.BinaryLength]; sid.GetBinaryForm(sidBytes, 0);
        if (sidBytes.Length != 12 || !sid.Value.StartsWith("S-1-16-", StringComparison.Ordinal) ||
            BitConverter.ToUInt32(sidBytes, 8) < 0x2000 || (BitConverter.ToUInt32(label, 4) & 1) == 0)
          throw Error("INTEGRITY_LABEL");
      }
      foreach (GenericAce ace in security.DiscretionaryAcl) {
        var qualified = ace as QualifiedAce;
        if (qualified == null || qualified.IsCallback) throw Error("ACL_UNKNOWN");
        if (qualified.AceQualifier != AceQualifier.AccessAllowed) continue;
        string sid = qualified.SecurityIdentifier.Value;
        // Conservative allow list covers generic write/all as well as every specific write/delete/owner mask.
        if (sid != currentSid && sid != "S-1-5-18" && sid != "S-1-5-32-544") throw Error("ACL_FOREIGN_ALLOW");
      }
    }

    private void CreateDirectoryAtomic(string path) {
      string sddl = "O:" + currentSid + "D:P(A;OICI;FA;;;" + currentSid + ")(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";
      IntPtr descriptor; uint size;
      if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out descriptor, out size)) throw NativeError("ACL_CREATE");
      try {
        var attributes = new SecurityAttributes { Length = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = descriptor, Inherit = false };
        if (!CreateDirectory(path, ref attributes)) throw NativeError("DIRECTORY_CREATE");
      } finally { LocalFree(descriptor); }
    }

    private FileStream NewPrivateFile(string path) {
      // CreateNew cannot open a pre-existing object; the pinned protected parent supplies the private DACL atomically.
      var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
      try { ValidateHandle(stream.SafeFileHandle, path, false); ValidateAcl(stream.SafeFileHandle, false); return stream; }
      catch { stream.Dispose(); throw; }
    }

    private static void ValidateId(string id) {
      if (id == null || !Regex.IsMatch(id, @"\A[a-f0-9]{32}\z")) throw Error("RUN_ID");
    }
    private void Check() { if (disposed) throw new ObjectDisposedException("PublisherTestRootAdmission"); }
    private static InvalidDataException Error(string code) { return PublisherTestRootGuard.Fail(code); }
    private static IOException NativeError(string code) { return new IOException("PUBLISHER_TEST_" + code, new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error())); }
    private static bool TryAttributes(string path, out uint attributes) {
      attributes = GetFileAttributes(path);
      if (attributes != uint.MaxValue) return true;
      int error = Marshal.GetLastWin32Error();
      if (error == 2 || error == 3) return false;
      throw NativeError("ATTRIBUTES");
    }
    private static bool SameIdentity(FileInformation first, FileInformation second) {
      return first.Volume == second.Volume && first.IndexHigh == second.IndexHigh && first.IndexLow == second.IndexLow;
    }
    private static void VerifyPinned(Pinned pinned) {
      if (!SameIdentity(pinned.Identity, ValidateHandle(pinned.Handle, pinned.Path, (pinned.Identity.Attributes & 0x10) != 0)))
        throw Error("IDENTITY_CHANGED");
    }
    private static FileInformation ValidateHandle(SafeFileHandle handle, string expected, bool directory) {
      FileInformation info;
      if (GetFileType(handle) != 1 || !GetFileInformationByHandle(handle, out info) ||
          (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory || (!directory && info.Links != 1))
        throw Error("OBJECT_IDENTITY");
      var path = new StringBuilder(32768);
      uint count = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
      if (count == 0 || count >= path.Capacity) throw Error("FINAL_PATH");
      string actual = path.ToString();
      if (!actual.StartsWith(@"\\?\", StringComparison.Ordinal) || actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw Error("FINAL_PATH");
      actual = actual.Substring(4);
      if (!string.Equals(PublisherTestRootGuard.Canonical(actual), expected, StringComparison.OrdinalIgnoreCase)) throw Error("FINAL_PATH");
      return info;
    }

    public void Dispose() {
      if (disposed) return;
      disposed = true;
      foreach (var input in inputs.Values) input.Dispose(); inputs.Clear();
      foreach (var pin in leasePins.Values) pin.Handle.Dispose(); leasePins.Clear();
      foreach (var pin in directories.Values.OrderByDescending(p => p.Path.Length)) pin.Handle.Dispose(); directories.Clear();
      // The lifecycle owner, not Host/diagnostic admission, owns the exclusive run lease.
    }

    private sealed class Pinned {
      internal readonly string Path;
      internal readonly SafeFileHandle Handle;
      internal readonly FileInformation Identity;
      internal Pinned(string path, SafeFileHandle handle, FileInformation identity) { Path = path; Handle = handle; Identity = identity; }
    }
    [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes {
      internal int Length; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit;
    }
    [StructLayout(LayoutKind.Sequential)] private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] internal bool Delete; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation {
      internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
      internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFileAttributes(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetDriveType(string root);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(SafeFileHandle handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint info, out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr value);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref FileDisposition information, uint size);
  }
}
