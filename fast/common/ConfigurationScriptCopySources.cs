using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using Newtonsoft.Json.Linq;

namespace fast {
  // Constrained source edits: existing copy repair, and atomic insertion of one missing identity.
  internal sealed partial class ConfigurationScriptTrustSources {
    internal sealed class CopyInventory {
      internal string Token, Session, Generation;
      internal JArray Entries;
      internal HashSet<string> KnownObjects, KnownPaths, EligibleIds;
    }
    internal sealed class CopyEdit {
      internal Entry Owner, Candidate, Package;
      internal byte[] Before, After;
      internal int Offset;
      internal JObject Barrier;
    }
    internal static string CopyPathKey(JObject row) => (string)row["libraryId"] + "/" + (string)row["relativePath"];
    internal static string CopyObjectKey(JObject row) => (string)row["rootIdentity"] + ":" + (string)row["fileIdentity"];
    private static string NativeIdentity(FileInformation info) => info.VolumeSerialNumber.ToString("x8") + ":" + info.FileIndexHigh.ToString("x8") + info.FileIndexLow.ToString("x8");
    private static string NativeIdentity(FileStream stream) {
      ConfigurationScriptTrust.Require(GetFileInformationByHandle(stream.SafeFileHandle, out var info) && info.NumberOfLinks == 1 &&
        (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) == 0, "IDENTITY_REPAIR_SOURCE_CHANGED");
      return NativeIdentity(info);
    }
    private static byte[] ReadBytes(Entry entry, int maximum) {
      ConfigurationScriptTrust.Require(entry.Stream.Length >= 0 && entry.Stream.Length <= maximum, "IDENTITY_REPAIR_SOURCE_CHANGED");
      var result = new byte[(int)entry.Stream.Length]; entry.Stream.Position = 0; var read = 0;
      while (read < result.Length) { var count = entry.Stream.Read(result, read, result.Length - read); ConfigurationScriptTrust.Require(count > 0, "IDENTITY_REPAIR_SOURCE_CHANGED"); read += count; }
      ConfigurationScriptTrust.Require(entry.Stream.ReadByte() == -1 && Hex(result) == entry.Hash, "IDENTITY_REPAIR_SOURCE_CHANGED"); return result;
    }
    internal static byte[] ExpectedBytes(JObject row, int maximum) {
      ConfigurationScriptTrust.Require(ConfigurationScriptTrust.SourceHash(row["sourceSha256"]) && row["sourceBase64"]?.Type == JTokenType.String &&
        ((string)row["sourceBase64"]).Length <= ((maximum + 2) / 3) * 4, "IDENTITY_REPAIR_REQUEST_INVALID");
      byte[] result; try { result = Convert.FromBase64String((string)row["sourceBase64"]); } catch (FormatException) { throw new ConfigurationScriptTrust.TrustException("IDENTITY_REPAIR_REQUEST_INVALID"); }
      ConfigurationScriptTrust.Require(result.Length <= maximum && Convert.ToBase64String(result) == (string)row["sourceBase64"] && Hex(result) == (string)row["sourceSha256"], "IDENTITY_REPAIR_REQUEST_INVALID");
      return result;
    }
    private static void CopyDescriptor(JObject row, bool nullableId) {
      ConfigurationScriptTrust.Require(row != null && (nullableId && row["id"]?.Type == JTokenType.Null || ConfigurationScriptTrust.Text(row["id"]) && ConfigurationRuntimeBridge.Uuid((string)row["id"])), "IDENTITY_REPAIR_REQUEST_INVALID");
      var check = new JObject { ["id"] = row["id"]?.Type == JTokenType.Null ? "00000000-0000-0000-0000-000000000001" : row["id"].DeepClone(),
        ["libraryId"] = row["libraryId"]?.DeepClone(), ["relativePath"] = row["relativePath"]?.DeepClone(), ["permissionBinding"] = PermissionBinding };
      ConfigurationScriptTrust.ValidateIdentity(check);
      ConfigurationScriptTrust.Require(ConfigurationScriptTrust.SourceHash(row["sourceSha256"]), "IDENTITY_REPAIR_REQUEST_INVALID");
    }
    private string CopyFile(JObject row, bool projectOnly) {
      ConfigurationScriptTrust.Require(roots.TryGetValue((string)row["libraryId"], out var root) && (!projectOnly || projectPaths.Contains(root)), "IDENTITY_REPAIR_ROOT_CHANGED");
      var relative = (string)row["relativePath"]; var file = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
      ConfigurationScriptTrust.Require(Contains(root, file) && ScriptFeatureMetadata.Categories.Contains(relative.Split('/')[0], StringComparer.Ordinal) &&
        new[] { ".js", ".mjs", ".cjs" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase), "IDENTITY_REPAIR_SOURCE_CHANGED");
      return file;
    }
    private JObject CopyEvidence(JObject declaration, Entry entry) {
      var root = roots[(string)declaration["libraryId"]];
      return new JObject { ["id"] = declaration["id"].DeepClone(), ["libraryId"] = declaration["libraryId"].DeepClone(),
        ["relativePath"] = declaration["relativePath"].DeepClone(), ["sourceSha256"] = entry.Hash,
        ["canonicalRoot"] = root, ["rootIdentity"] = RootIdentity(root), ["fileIdentity"] = NativeIdentity(entry.Stream),
        ["packageSha256"] = entries.Single(item => string.Equals(item.Path, Path.Combine(root, "package.json"), StringComparison.OrdinalIgnoreCase)).Hash };
    }
    private HashSet<string> EnumerateCopyPaths() {
      var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var visited = 0;
      var runtime = string.IsNullOrWhiteSpace(Settings.NodeRuntimePackageRoot) ? null : ScriptConfigurationService.PhysicalPath(Settings.NodeRuntimePackageRoot);
      foreach (var root in roots) foreach (var category in ScriptFeatureMetadata.Categories) {
        var top = Path.Combine(root.Value, category); if (!Directory.Exists(top)) continue;
        var pending = new Stack<string>(); pending.Push(top);
        while (pending.Count > 0) {
          var directory = pending.Pop(); ConfigurationScriptTrust.Require(++visited <= 50000, "IDENTITY_REPAIR_INVENTORY_CHANGED"); LockAncestors(directory, true);
          foreach (var file in Directory.EnumerateFiles(directory)) {
            if (Path.GetFileName(file).StartsWith(".", StringComparison.Ordinal)) continue;
            var relative = file.Substring(root.Value.Length + 1).Replace(Path.DirectorySeparatorChar, '/');
            if (string.Equals(root.Value, runtime, StringComparison.OrdinalIgnoreCase) && new[] { "watch/fast-watch.js", "node-init/full-screen-bridge.js" }.Contains(relative, StringComparer.OrdinalIgnoreCase)) continue;
            if (!new[] { ".js", ".mjs", ".cjs" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
            ConfigurationScriptTrust.Require((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 && actual.Count < ConfigurationScriptTrust.MaxRows && actual.Add(root.Key + "/" + relative), "IDENTITY_REPAIR_INVENTORY_CHANGED");
          }
          foreach (var child in Directory.EnumerateDirectories(directory)) if (!Path.GetFileName(child).StartsWith(".", StringComparison.Ordinal)) pending.Push(child);
        }
      }
      return actual;
    }
    internal JArray CaptureCopyInventory(JArray declared) {
      ConfigurationScriptTrust.Require(declared != null && declared.Count <= ConfigurationScriptTrust.MaxRows, "IDENTITY_REPAIR_REQUEST_INVALID");
      var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var objects = new HashSet<string>(StringComparer.Ordinal); var captured = new JArray();
      foreach (var value in declared) {
        var row = value as JObject; ConfigurationScriptTrust.Exact(row, "id", "libraryId", "relativePath", "sourceSha256"); CopyDescriptor(row, true);
        ConfigurationScriptTrust.Require(paths.Add(CopyPathKey(row)), "IDENTITY_REPAIR_INVENTORY_CHANGED");
      }
      ConfigurationScriptTrust.Require(paths.SetEquals(EnumerateCopyPaths()), "IDENTITY_REPAIR_INVENTORY_CHANGED");
      foreach (JObject row in declared) {
        var file = CopyFile(row, false); LockAncestors(file, false); var entry = LockFile(file, 2 * 1024 * 1024);
        ConfigurationScriptTrust.Require(entry.Hash == (string)row["sourceSha256"], "IDENTITY_REPAIR_SOURCE_CHANGED");
        var evidence = CopyEvidence(row, entry); ConfigurationScriptTrust.Require(objects.Add(CopyObjectKey(evidence)), "IDENTITY_REPAIR_SOURCE_CHANGED"); captured.Add(evidence);
      }
      Revalidate(); ConfigurationScriptTrust.Require(paths.SetEquals(EnumerateCopyPaths()), "IDENTITY_REPAIR_INVENTORY_CHANGED"); return captured;
    }
    internal CopyEdit PrepareCopyEdit(CopyInventory prior, JObject owner, JObject candidate, JObject package, JObject edit) {
      ConfigurationScriptTrust.Exact(owner, "id", "libraryId", "relativePath", "sourceSha256", "sourceBase64"); CopyDescriptor(owner, false);
      ConfigurationScriptTrust.Exact(candidate, "id", "libraryId", "relativePath", "sourceSha256", "sourceBase64"); CopyDescriptor(candidate, false);
      ConfigurationScriptTrust.Exact(package, "libraryId", "sourceSha256", "sourceBase64");
      ConfigurationScriptTrust.Exact(edit, "offset", "oldToken", "newToken", "newId");
      ConfigurationScriptTrust.Require((string)owner["id"] == (string)candidate["id"] && (string)owner["libraryId"] == (string)candidate["libraryId"] &&
        (string)package["libraryId"] == (string)owner["libraryId"] && !string.Equals(CopyPathKey(owner), CopyPathKey(candidate), StringComparison.OrdinalIgnoreCase), "IDENTITY_REPAIR_OWNER_CHANGED");
      var oldRows = prior.Entries.OfType<JObject>().Where(row => (string)row["id"] == (string)owner["id"]).ToArray();
      ConfigurationScriptTrust.Require(oldRows.Length == 1 && CopyPathKey(oldRows[0]) == CopyPathKey(owner) && (string)oldRows[0]["sourceSha256"] == (string)owner["sourceSha256"], "IDENTITY_REPAIR_OWNER_CHANGED");
      var old = oldRows[0]; var ownerFile = CopyFile(owner, true); var candidateFile = CopyFile(candidate, true);
      LockAncestors(ownerFile, false); LockAncestors(candidateFile, false);
      var ownerEntry = LockFile(ownerFile, 2 * 1024 * 1024); var root = roots[(string)owner["libraryId"]];
      var packageEntry = entries.Single(item => string.Equals(item.Path, Path.Combine(root, "package.json"), StringComparison.OrdinalIgnoreCase));
      ConfigurationScriptTrust.Require((string)old["canonicalRoot"] == root && (string)old["rootIdentity"] == RootIdentity(root) &&
        (string)old["fileIdentity"] == NativeIdentity(ownerEntry.Stream) && (string)old["packageSha256"] == packageEntry.Hash, "IDENTITY_REPAIR_OWNER_CHANGED");
      var ownerBytes = ExpectedBytes(owner, 2 * 1024 * 1024); var candidateBytes = ExpectedBytes(candidate, 2 * 1024 * 1024); var packageBytes = ExpectedBytes(package, 1024 * 1024);
      ConfigurationScriptTrust.Require(ReadBytes(ownerEntry, 2 * 1024 * 1024).SequenceEqual(ownerBytes) && ReadBytes(packageEntry, 1024 * 1024).SequenceEqual(packageBytes), "IDENTITY_REPAIR_SOURCE_CHANGED");
      ConfigurationScriptTrust.Require((File.GetAttributes(candidateFile) & FileAttributes.ReparsePoint) == 0, "IDENTITY_REPAIR_SOURCE_CHANGED");
      var stream = new FileStream(candidateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.WriteThrough);
      Entry candidateEntry;
      try {
        var identity = NativeIdentity(stream);
        ConfigurationScriptTrust.Require(string.Equals(FinalPath(stream.SafeFileHandle), candidateFile, StringComparison.OrdinalIgnoreCase) && stream.Length == candidateBytes.Length &&
          !prior.KnownObjects.Contains((string)old["rootIdentity"] + ":" + identity), "IDENTITY_REPAIR_NOT_NEW_COPY");
        candidateEntry = new Entry { Path = candidateFile, Stream = stream, Hash = (string)candidate["sourceSha256"], Identity = identity }; entries.Add(candidateEntry); stream = null;
      } finally { stream?.Dispose(); }
      ConfigurationScriptTrust.Require(ReadBytes(candidateEntry, 2 * 1024 * 1024).SequenceEqual(candidateBytes), "IDENTITY_REPAIR_SOURCE_CHANGED");
      ConfigurationScriptTrust.Require(ConfigurationScriptTrust.Integer(edit["offset"]) && (long)edit["offset"] <= candidateBytes.Length - 22 &&
        ConfigurationScriptTrust.Text(edit["oldToken"]) && ConfigurationScriptTrust.Text(edit["newToken"]) &&
        Base62Uuid((string)edit["oldToken"]) == (string)candidate["id"] && Base62Uuid((string)edit["newToken"]) == (string)edit["newId"] &&
        ConfigurationRuntimeBridge.Uuid((string)edit["newId"]) && (string)edit["newId"] != (string)candidate["id"] &&
        !prior.Entries.OfType<JObject>().Any(row => (string)row["id"] == (string)edit["newId"]), "IDENTITY_REPAIR_EDIT_INVALID");
      var offset = (int)edit["offset"]; var oldToken = Encoding.ASCII.GetBytes((string)edit["oldToken"]); var newToken = Encoding.ASCII.GetBytes((string)edit["newToken"]);
      ConfigurationScriptTrust.Require(candidateBytes.Skip(offset).Take(22).SequenceEqual(oldToken), "IDENTITY_REPAIR_EDIT_INVALID");
      var after = (byte[])candidateBytes.Clone(); Buffer.BlockCopy(newToken, 0, after, offset, 22);
      var barrier = new JObject { ["operationId"] = Guid.NewGuid().ToString("D"), ["id"] = owner["id"].DeepClone(), ["newId"] = edit["newId"].DeepClone(),
        ["libraryId"] = owner["libraryId"].DeepClone(), ["ownerPath"] = owner["relativePath"].DeepClone(), ["candidatePath"] = candidate["relativePath"].DeepClone(),
        ["canonicalRoot"] = root, ["rootIdentity"] = RootIdentity(root), ["ownerIdentity"] = NativeIdentity(ownerEntry.Stream), ["candidateIdentity"] = NativeIdentity(candidateEntry.Stream),
        ["ownerHash"] = ownerEntry.Hash, ["beforeHash"] = candidateEntry.Hash, ["afterHash"] = Hex(after), ["packageHash"] = packageEntry.Hash, ["offset"] = offset };
      Revalidate(); return new CopyEdit { Owner = ownerEntry, Candidate = candidateEntry, Package = packageEntry, Before = candidateBytes, After = after, Offset = offset, Barrier = barrier };
    }
    // The single invalid sentinel remains until every other replacement byte is durably verified.
    // Before sentinel durability the protected barrier is already committed. No rollback write exists.
    internal void WriteCopyToken(CopyEdit edit, Action assert) {
      assert(); Revalidate(); var stream = edit.Candidate.Stream;
      var sentinel = (byte)'!'; var invalid = (byte[])edit.Before.Clone(); invalid[edit.Offset] = sentinel;
      WritePhase(stream, edit.Offset, new[] { sentinel }, invalid, edit.Candidate, assert);
      var middle = (byte[])edit.After.Clone(); middle[edit.Offset] = sentinel;
      WritePhase(stream, edit.Offset + 1, edit.After.Skip(edit.Offset + 1).Take(21).ToArray(), middle, edit.Candidate, assert);
      WritePhase(stream, edit.Offset, new[] { edit.After[edit.Offset] }, edit.After, edit.Candidate, assert);
      Revalidate(); assert();
    }
    private void WritePhase(FileStream stream, int offset, byte[] bytesToWrite, byte[] expected, Entry candidate, Action assert) {
      assert(); Revalidate(); stream.Position = offset; stream.Write(bytesToWrite, 0, bytesToWrite.Length); stream.Flush(true);
      candidate.Hash = Hex(expected); ConfigurationScriptTrust.Require(ReadBytes(candidate, 2 * 1024 * 1024).SequenceEqual(expected), "IDENTITY_REPAIR_OUTCOME_UNKNOWN");
      Revalidate(); assert();
    }
    internal string ClassifyCopyBarrier(JObject barrier) {
      ConfigurationScriptCopyBarrier.Validate(barrier);
      var library = (string)barrier["libraryId"];
      ConfigurationScriptTrust.Require(roots.TryGetValue(library, out var root) && projectPaths.Contains(root) && root == (string)barrier["canonicalRoot"] && RootIdentity(root) == (string)barrier["rootIdentity"], "IDENTITY_REPAIR_ROOT_CHANGED");
      var owner = new JObject { ["libraryId"] = library, ["relativePath"] = barrier["ownerPath"].DeepClone() };
      var candidate = new JObject { ["libraryId"] = library, ["relativePath"] = barrier["candidatePath"].DeepClone() };
      var ownerFile = CopyFile(owner, true); var candidateFile = CopyFile(candidate, true);
      LockAncestors(ownerFile, false); LockAncestors(candidateFile, false);
      var ownerEntry = LockFile(ownerFile, 2 * 1024 * 1024); var candidateEntry = LockFile(candidateFile, 2 * 1024 * 1024);
      var packageEntry = entries.Single(item => string.Equals(item.Path, Path.Combine(root, "package.json"), StringComparison.OrdinalIgnoreCase));
      ConfigurationScriptTrust.Require(NativeIdentity(ownerEntry.Stream) == (string)barrier["ownerIdentity"] && NativeIdentity(candidateEntry.Stream) == (string)barrier["candidateIdentity"] && ownerEntry.Hash == (string)barrier["ownerHash"] && packageEntry.Hash == (string)barrier["packageHash"], "IDENTITY_REPAIR_SOURCE_CHANGED");
      Revalidate();
      return candidateEntry.Hash == (string)barrier["afterHash"] ? "source-repaired" : candidateEntry.Hash == (string)barrier["beforeHash"] ? "source-unchanged" : "unknown";
    }
    private sealed class IdentityInsertion { internal int Offset; internal byte[] After; internal JObject Receipt; }
    internal JObject InsertMissingIdentity(JObject target, JObject edit, Action assert) {
      ConfigurationScriptTrust.Exact(target, "libraryId", "relativePath", "sourceSha256", "sourceBase64", "sourceFileId");
      ConfigurationScriptTrust.Exact(edit, "offset", "text", "newId", "newToken");
      var descriptor = (JObject)target.DeepClone(); descriptor["id"] = JValue.CreateNull(); CopyDescriptor(descriptor, true);
      var file = CopyFile(descriptor, true); LockAncestors(file, false);
      var before = ExpectedBytes(target, 2 * 1024 * 1024);
      return InsertIdentityBytes(file, before, (string)target["sourceFileId"], () => {
        var utf8 = new UTF8Encoding(false, true); var source = utf8.GetString(before);
        ConfigurationScriptTrust.Require(!ScriptFeatureMetadata.HasIdentityAnnotation(source), "IDENTITY_CONFLICT");
        var id = (string)edit["newId"]; var token = (string)edit["newToken"]; var text = (string)edit["text"];
        ConfigurationScriptTrust.Require(ConfigurationRuntimeBridge.Uuid(id) && Base62Uuid(token) == id && ConfigurationScriptTrust.Integer(edit["offset"]) && (long)edit["offset"] <= before.Length &&
          System.Text.RegularExpressions.Regex.IsMatch(text ?? "", @"^(?:\r\n|\r|\n)?// @id [0-9A-Za-z]{22}(?:\r\n|\r|\n)$") &&
          text.Contains("// @id " + token), "IDENTITY_REPAIR_EDIT_INVALID");
        var offset = (int)edit["offset"]; var inserted = utf8.GetBytes(text);
        ConfigurationScriptTrust.Require(offset >= 0 && offset <= before.Length && before.Length + inserted.Length <= 2 * 1024 * 1024, "IDENTITY_REPAIR_EDIT_INVALID");
        var after = before.Take(offset).Concat(inserted).Concat(before.Skip(offset)).ToArray();
        var parsed = ScriptFeatureMetadata.Read(roots[(string)target["libraryId"]], (string)target["libraryId"], file,
          ((string)target["relativePath"]).Split('/')[0], utf8.GetString(after).TrimStart('\uFEFF'));
        ConfigurationScriptTrust.Require(parsed.Error == null && parsed.Id == id, "IDENTITY_REPAIR_EDIT_INVALID");
        return new IdentityInsertion { Offset = offset, After = after, Receipt = new JObject {
          ["id"] = id, ["sourceFileId"] = target["sourceFileId"].DeepClone(),
          ["libraryId"] = target["libraryId"].DeepClone(), ["relativePath"] = target["relativePath"].DeepClone() } };
      }, assert);
    }
    // Both languages retain the same verified-original-object TxF primitive and native sharing guards.
    private JObject InsertIdentityBytes(string file, byte[] before, string fileId, Func<IdentityInsertion> validateEdit, Action assert) {
      ConfigurationScriptTrust.Require((File.GetAttributes(file) & FileAttributes.ReadOnly) == 0, "IDENTITY_SOURCE_READ_ONLY");
      using (var transaction = BeginIdentityTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 10000, null)) {
        ConfigurationScriptTrust.Require(!transaction.IsInvalid, "IDENTITY_REPAIR_WRITER_UNAVAILABLE");
        var committed = false; Entry original = null;
        try {
          var handle = OpenIdentityTransactionFile(file, 0xC0000000, 1, IntPtr.Zero, 3, 0x80200000, IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero);
          ConfigurationScriptTrust.Require(!handle.IsInvalid, "IDENTITY_REPAIR_REJECTED");
          using (var stream = new FileStream(handle, FileAccess.ReadWrite)) {
            ConfigurationScriptTrust.Require(GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks == 1 &&
              (info.Attributes & ((uint)FileAttributes.ReadOnly | (uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory)) == 0 &&
              (((ulong)info.FileIndexHigh << 32) | info.FileIndexLow).ToString(System.Globalization.CultureInfo.InvariantCulture) == fileId &&
              string.Equals(FinalPath(handle), file, StringComparison.OrdinalIgnoreCase) && stream.Length == before.Length,
              "IDENTITY_REPAIR_SOURCE_CHANGED");
            original = new Entry { Path = file, Stream = stream, Hash = Hex(before), Identity = NativeIdentity(stream) }; entries.Add(original);
            ConfigurationScriptTrust.Require(ReadBytes(original, 2 * 1024 * 1024).SequenceEqual(before), "IDENTITY_REPAIR_SOURCE_CHANGED");
            var insertion = validateEdit(); var after = insertion.After; var offset = insertion.Offset;
            assert(); Revalidate();
            // Leave the original prefix untouched; the suffix shift and length are one TxF commit.
            stream.Position = offset; stream.Write(after, offset, after.Length - offset); stream.SetLength(after.Length); stream.Flush(true);
            original.Hash = Hex(after);
            ConfigurationScriptTrust.Require(ReadBytes(original, 2 * 1024 * 1024).SequenceEqual(after), "IDENTITY_WRITE_OUTCOME_UNKNOWN");
            assert(); Revalidate(); assert();
            ConfigurationScriptTrust.Require(CommitIdentityTransaction(transaction), "IDENTITY_WRITE_OUTCOME_UNKNOWN"); committed = true;
            // Keep the TxF handle's deny-write/delete lease through published-object readback.
            using (var verified = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
              var receiptEntry = new Entry { Path = file, Stream = verified, Hash = Hex(after), Identity = original.Identity };
              ConfigurationScriptTrust.Require(NativeIdentity(verified) == original.Identity && string.Equals(FinalPath(verified.SafeFileHandle), file, StringComparison.OrdinalIgnoreCase) &&
                ReadBytes(receiptEntry, 2 * 1024 * 1024).SequenceEqual(after), "IDENTITY_WRITE_OUTCOME_UNKNOWN");
              assert(); var receipt = (JObject)insertion.Receipt.DeepClone(); receipt["committed"] = true; receipt["sourceSha256"] = Hex(after); return receipt;
            }
          }
        } catch {
          if (!committed && !RollbackIdentityTransaction(transaction)) throw new ConfigurationScriptTrust.TrustException("IDENTITY_WRITE_OUTCOME_UNKNOWN");
          throw;
        } finally { if (original != null) entries.Remove(original); }
      }
    }
    [System.Runtime.InteropServices.DllImport("KtmW32.dll", EntryPoint = "CreateTransaction", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle BeginIdentityTransaction(IntPtr security, IntPtr guid, uint options, uint isolation, uint isolationFlags, uint timeout, string description);
    [System.Runtime.InteropServices.DllImport("KtmW32.dll", EntryPoint = "CommitTransaction", SetLastError = true)]
    private static extern bool CommitIdentityTransaction(Microsoft.Win32.SafeHandles.SafeFileHandle transaction);
    [System.Runtime.InteropServices.DllImport("KtmW32.dll", EntryPoint = "RollbackTransaction", SetLastError = true)]
    private static extern bool RollbackIdentityTransaction(Microsoft.Win32.SafeHandles.SafeFileHandle transaction);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateFileTransactedW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle OpenIdentityTransactionFile(string file, uint access, uint share, IntPtr security, uint creation,
      uint flags, IntPtr template, Microsoft.Win32.SafeHandles.SafeFileHandle transaction, IntPtr version, IntPtr reserved);
    private static string Base62Uuid(string token) {
      if (token == null || token.Length != 22) return null; var alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"; var value = BigInteger.Zero;
      foreach (var c in token) { var digit = alphabet.IndexOf(c); if (digit < 0) return null; value = value * 62 + digit; }
      if (value <= BigInteger.Zero || value >= (BigInteger.One << 128)) return null;
      var hex = value.ToString("x").TrimStart('0').PadLeft(32, '0'); if (hex.Length != 32) return null;
      return hex.Substring(0, 8) + "-" + hex.Substring(8, 4) + "-" + hex.Substring(12, 4) + "-" + hex.Substring(16, 4) + "-" + hex.Substring(20);
    }
  }
}
