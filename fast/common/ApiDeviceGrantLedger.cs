using System;
using System.IO;
using System.Data.SQLite;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  // Encrypted SQLite authority; the legacy path remains only a DPAPI purpose and writer fence.
  internal sealed class ApiDeviceGrantLedger {
    private const int MaxLedgerBytes = 1024 * 1024;
    private readonly object gate = new object();
    private readonly string path, databasePath, sid;
    private readonly byte[] entropy;
    private FileStream writerLease;
    private byte[] observedCipher;
    private bool failed, observed;
    internal static readonly ApiDeviceGrantLedger Shared = new ApiDeviceGrantLedger(Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo", "ApiDeviceAuthorization", "grants-v1.bin"),
      CredentialVault.ExistingDatabasePath);

    /// <summary>Uses the existing database while retaining the original DPAPI purpose for compatibility.</summary>
    internal ApiDeviceGrantLedger(string path, string databasePath) {
      this.path = Path.GetFullPath(path); this.databasePath = Path.GetFullPath(databasePath);
      sid = WindowsIdentity.GetCurrent().User.Value;
      entropy = Encoding.UTF8.GetBytes("Fast.ApiDeviceAuthorization.v1\n" + sid + "\n" + this.path.ToUpperInvariant());
    }

    /// <summary>Rejects unavailable or unauthenticated ledger storage without falling back.</summary>
    private static void Check(bool ok) {
      if (!ok) throw new InvalidDataException("API_DEVICE_LEDGER_UNAVAILABLE");
    }

    /// <summary>Refuses filesystem redirects before opening a known storage path.</summary>
    private static void RejectLink(string target) {
      if ((File.Exists(target) || Directory.Exists(target)) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        throw new UnauthorizedAccessException();
    }

    /// <summary>Retains the existing empty lock file solely to exclude old and new Host writers.</summary>
    private void Open() {
      Check(!failed && File.Exists(databasePath));
      if (writerLease != null) return;
      var directory = Path.GetDirectoryName(path);
      for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent) RejectLink(parent.FullName);
      var user = new SecurityIdentifier(sid);
      if (!Directory.Exists(directory)) {
        var acl = new DirectorySecurity(); acl.SetOwner(user); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
          InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(directory, acl);
      }
      var security = Directory.GetAccessControl(directory);
      Check(user.Equals(security.GetOwner(typeof(SecurityIdentifier))) && security.AreAccessRulesProtected);
      foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        Check(rule.AccessControlType != AccessControlType.Allow || user.Equals(rule.IdentityReference));
      RejectLink(path); RejectLink(path + ".lock");
      writerLease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>Opens only an existing database without invoking the general schema or vault initializer.</summary>
    private SQLiteConnection OpenDatabase(bool readOnly) {
      Check(File.Exists(databasePath));
      for (var parent = new DirectoryInfo(Path.GetDirectoryName(databasePath)); parent != null; parent = parent.Parent)
        RejectLink(parent.FullName);
      RejectLink(databasePath);
      var options = new SQLiteConnectionStringBuilder {
        DataSource = databasePath, ReadOnly = readOnly, FailIfMissing = true, Pooling = false, DefaultTimeout = 5
      };
      var db = new SQLiteConnection(options.ToString());
      try { db.Open(); return db; }
      catch { db.Dispose(); throw; }
    }

    /// <summary>Acquires SQLite's immediate writer transaction before checking the encrypted compare-and-swap.</summary>
    private static SQLiteTransaction BeginWrite(SQLiteConnection db) {
#pragma warning disable 618
      return db.BeginTransaction(false);
#pragma warning restore 618
    }

    /// <summary>Reads committed database and WAL contents through one deferred SQLite snapshot.</summary>
    private static SQLiteTransaction BeginRead(SQLiteConnection db) {
#pragma warning disable 618
      return db.BeginTransaction(true);
#pragma warning restore 618
    }

    /// <summary>Recognizes committed feature authority independently of the presence of its single record.</summary>
    private static bool HasStore(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='api_device_grants'";
        return Convert.ToInt64(command.ExecuteScalar()) == 1;
      }
    }

    private sealed class StoredLedger {
      internal byte[] Cipher;
      internal string LegacyDigest;
      internal bool Retired;
    }

    /// <summary>Reads one bounded opaque record, rejecting missing, malformed or contradictory authority.</summary>
    private static StoredLedger ReadStored(SQLiteConnection db, SQLiteTransaction tx) {
      using (var command = db.CreateCommand()) {
        command.Transaction = tx;
        command.CommandText = "SELECT singleton,storage_version,typeof(cipher),length(cipher),cipher,legacy_sha256,legacy_retired FROM api_device_grants ORDER BY singleton LIMIT 2";
        using (var reader = command.ExecuteReader()) {
          Check(reader.Read() && reader.GetInt64(0) == 1 && reader.GetInt64(1) == 1 && reader.GetString(2) == "blob" &&
            reader.GetInt64(3) > 0 && reader.GetInt64(3) <= MaxLedgerBytes);
          var stored = new StoredLedger { Cipher = (byte[])reader[4], LegacyDigest = reader.IsDBNull(5) ? null : reader.GetString(5) };
          try {
            var retired = reader.GetInt64(6); Check(retired == 0 || retired == 1); stored.Retired = retired == 1;
            Check(stored.LegacyDigest == null ? stored.Retired : System.Text.RegularExpressions.Regex.IsMatch(stored.LegacyDigest, "^[a-f0-9]{64}$"));
            Check(stored.Retired || Digest((byte[])stored.Cipher.Clone()) == stored.LegacyDigest);
            Check(!reader.Read());
            return stored;
          } catch { Clear(stored.Cipher); throw; }
        }
      }
    }

    /// <summary>Authenticates the original CurrentUser envelope without changing its SID/path entropy.</summary>
    private JObject Decode(byte[] cipher) {
      byte[] plain = null;
      try {
        Check(cipher != null && cipher.Length > 0 && cipher.Length <= MaxLedgerBytes);
        plain = ProtectedData.Unprotect(cipher, entropy, DataProtectionScope.CurrentUser);
        Check(plain.Length <= MaxLedgerBytes);
        var result = JObject.Parse(new UTF8Encoding(false, true).GetString(plain));
        Validate(result); return result;
      } finally { Clear(plain); }
    }

    /// <summary>Seals the unchanged full local schema with the existing DPAPI contract.</summary>
    private byte[] Encode(JObject state) {
      byte[] plain = null;
      try {
        Validate(state); plain = Encoding.UTF8.GetBytes(state.ToString(Formatting.None)); Check(plain.Length <= MaxLedgerBytes);
        var cipher = ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
        Check(cipher.Length <= MaxLedgerBytes); return cipher;
      } finally { Clear(plain); }
    }

    /// <summary>Reads only the captured legacy source or its retained archive, without rewriting either.</summary>
    private byte[] ReadLegacy(string source) {
      Check(source == path || source == path + ".migrated"); RejectLink(source);
      byte[] cipher = null;
      try {
        using (var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read)) {
          Check(stream.Length > 0 && stream.Length <= MaxLedgerBytes);
          cipher = new byte[(int)stream.Length]; var offset = 0;
          while (offset < cipher.Length) { var count = stream.Read(cipher, offset, cipher.Length - offset); Check(count > 0); offset += count; }
        }
        Decode(cipher); return cipher;
      } catch { Clear(cipher); throw; }
    }

    /// <summary>Commits the exact old envelope or a fresh empty ledger before retiring any legacy file.</summary>
    private void InitializeStore() {
      using (var db = OpenDatabase(false)) using (var tx = BeginWrite(db)) {
        if (HasStore(db, tx)) return;
        Check(!observed && !File.Exists(path + ".migrated"));
        byte[] cipher = null;
        try {
          var legacy = File.Exists(path);
          cipher = legacy ? ReadLegacy(path) : Encode(new JObject {
            ["version"] = 1, ["revision"] = 0L, ["devices"] = new JArray(), ["receipts"] = new JArray()
          });
          using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = "CREATE TABLE api_device_grants(singleton INTEGER PRIMARY KEY CHECK(singleton=1),storage_version INTEGER NOT NULL CHECK(storage_version=1),cipher BLOB NOT NULL,legacy_sha256 TEXT,legacy_retired INTEGER NOT NULL CHECK(legacy_retired IN (0,1)));" +
              "INSERT INTO api_device_grants(singleton,storage_version,cipher,legacy_sha256,legacy_retired) VALUES(1,1,@cipher,@legacy,@retired)";
            command.Parameters.Add("@cipher", System.Data.DbType.Binary).Value = cipher;
            command.Parameters.AddWithValue("@legacy", legacy ? (object)Digest((byte[])cipher.Clone()) : DBNull.Value);
            command.Parameters.AddWithValue("@retired", legacy ? 0 : 1); command.ExecuteNonQuery();
          }
          var written = ReadStored(db, tx);
          try { Check(written.Cipher.SequenceEqual(cipher)); Decode(written.Cipher); }
          finally { Clear(written.Cipher); }
          ConfigurationRuntimeBridge.MarkUnifiedBackupPending(db, tx);
          tx.Commit();
        } finally { Clear(cipher); }
      }
    }

    /// <summary>Resumes only the proven source-to-archive move; unknown or conflicting source state stays blocked.</summary>
    private void RetireLegacy() {
      using (var db = OpenDatabase(false)) using (var tx = BeginWrite(db)) {
        var stored = ReadStored(db, tx);
        try {
          if (stored.Retired) return;
          var archive = path + ".migrated";
          Check(Path.GetDirectoryName(archive) == Path.GetDirectoryName(path)); RejectLink(path); RejectLink(archive);
          if (File.Exists(archive)) Check(!File.Exists(path));
          else {
            Check(File.Exists(path) && Digest(ReadLegacy(path)) == stored.LegacyDigest);
            File.Move(path, archive);
          }
          Check(Digest(ReadLegacy(archive)) == stored.LegacyDigest);
          using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = "UPDATE api_device_grants SET legacy_retired=1 WHERE singleton=1 AND legacy_retired=0 AND legacy_sha256=@hash AND cipher=@cipher";
            command.Parameters.AddWithValue("@hash", stored.LegacyDigest);
            command.Parameters.Add("@cipher", System.Data.DbType.Binary).Value = stored.Cipher;
            Check(command.ExecuteNonQuery() == 1);
          }
          tx.Commit();
        } finally { Clear(stored.Cipher); }
      }
    }

    /// <summary>Loads SQLite as the sole authority and resolves only a recorded incomplete migration.</summary>
    private JObject Load() {
      Open();
      using (new ProtectedStoreGate.Lease()) {
        StoredLedger stored = null;
        using (var db = OpenDatabase(true)) using (var tx = BeginRead(db)) if (HasStore(db, tx)) stored = ReadStored(db, tx);
        if (stored == null) {
          Check(!observed); InitializeStore();
          using (var db = OpenDatabase(true)) using (var tx = BeginRead(db)) stored = ReadStored(db, tx);
        }
        try {
          if (!stored.Retired) {
            Clear(stored.Cipher); RetireLegacy();
            using (var db = OpenDatabase(true)) using (var tx = BeginRead(db)) stored = ReadStored(db, tx);
          }
          var state = Decode(stored.Cipher);
          Clear(observedCipher); observedCipher = (byte[])stored.Cipher.Clone(); observed = true;
          return state;
        } finally { Clear(stored.Cipher); }
      }
    }

    private static void Validate(JObject state) {
      Check(state["version"]?.Type == JTokenType.Integer && (int)state["version"] >= 1 && (int)state["version"] <= 3 && state["revision"]?.Type == JTokenType.Integer && (long)state["revision"] >= 0);
      Check(state["devices"] is JArray && state["receipts"] is JArray && ((JArray)state["devices"]).Count <= 100 && ((JArray)state["receipts"]).Count <= 2048);
      foreach (var d in (JArray)state["devices"]) {
        Check((int)state["version"] == 1 ? d["paused"] == null : d["paused"]?.Type == JTokenType.Boolean);
        Check(Guid.TryParseExact((string)d["id"], "D", out _) && d["revision"]?.Type == JTokenType.Integer && (long)d["revision"] > 0);
        ValidateCredentials(d, (int)state["version"] == 3);
        Check(d["name"]?.Type == JTokenType.String && ((string)d["name"]).Length > 0 && ((string)d["name"]).Length <= 80);
        Check(d["category"] == null || (d["category"].Type == JTokenType.String && System.Text.RegularExpressions.Regex.IsMatch((string)d["category"], "^(iphone|ipad|android|windows|macos|linux|unknown)$")));
        Check(IsOptionalConnectedAt(d["connectedAt"]));
        Check(d["apis"] is JArray && ((JArray)d["apis"]).Count <= 100);
        foreach (var a in (JArray)d["apis"]) Check(a.Type == JTokenType.String && Guid.TryParseExact((string)a, "D", out _));
      }
      Check(state["devices"].Select(x => (string)x["id"]).Distinct(StringComparer.Ordinal).Count() == ((JArray)state["devices"]).Count);
      foreach (var r in (JArray)state["receipts"]) Check(Guid.TryParseExact((string)r["id"], "D", out _) &&
        r["fingerprint"]?.Type == JTokenType.String && System.Text.RegularExpressions.Regex.IsMatch((string)r["fingerprint"], "^[a-f0-9]{64}$"));
      Check(state["receipts"].Select(x => (string)x["id"]).Distinct(StringComparer.Ordinal).Count() == ((JArray)state["receipts"]).Count);
    }

    /// <summary>Validates one legacy digest or a bounded list of independently revocable credentials.</summary>
    private static void ValidateCredentials(JToken device, bool multiple) {
      if (device["tokens"] == null) {
        Check(IsDigest(device["digest"]) && IsOptionalConnectedAt(device["tokenCreatedAt"]));
        return;
      }
      var tokens = device["tokens"] as JArray;
      Check(multiple && device["digest"] == null && device["tokenCreatedAt"] == null && tokens != null && tokens.Count <= 32);
      foreach (var token in tokens) {
        Check(token is JObject item && (item.Count == 2 || item.Count == 3) &&
          IsCanonicalGuid(item["id"]) && IsDigest(item["digest"]) && IsOptionalConnectedAt(item["createdAt"]) &&
          item.Properties().All(p => p.Name == "id" || p.Name == "digest" || p.Name == "createdAt"));
      }
      Check(tokens.Select(t => (string)t["id"]).Distinct(StringComparer.Ordinal).Count() == tokens.Count);
      Check(tokens.Select(t => (string)t["digest"]).Distinct(StringComparer.Ordinal).Count() == tokens.Count);
    }

    /// <summary>Checks the exact persisted token digest representation.</summary>
    private static bool IsDigest(JToken token) {
      return token?.Type == JTokenType.String && System.Text.RegularExpressions.Regex.IsMatch((string)token, "^[a-f0-9]{64}$");
    }

    /// <summary>Uses the stable device ID for its original credential and preserves any verified creation time.</summary>
    private static JArray UpgradeCredentials(JObject device) {
      if (device["tokens"] is JArray tokens) return tokens;
      var legacy = new JObject { ["id"] = device["id"].DeepClone(), ["digest"] = device["digest"].DeepClone() };
      if (device["tokenCreatedAt"] != null) legacy["createdAt"] = device["tokenCreatedAt"].DeepClone();
      device.Remove("digest"); device.Remove("tokenCreatedAt");
      device["tokens"] = new JArray(legacy);
      return (JArray)device["tokens"];
    }
    /// <summary>Commits the encrypted CAS, backup marker and authenticated readback in one SQLite transaction.</summary>
    private void Save(JObject state) {
      byte[] cipher = null;
      try {
        Check(observedCipher != null); cipher = Encode(state);
        using (new ProtectedStoreGate.Lease()) using (var db = OpenDatabase(false)) using (var tx = BeginWrite(db)) {
          Check(HasStore(db, tx)); var current = ReadStored(db, tx);
          try {
            Check(current.Retired && current.Cipher.SequenceEqual(observedCipher));
            using (var command = db.CreateCommand()) {
              command.Transaction = tx;
              command.CommandText = "UPDATE api_device_grants SET cipher=@cipher WHERE singleton=1 AND legacy_retired=1 AND cipher=@previous";
              command.Parameters.Add("@cipher", System.Data.DbType.Binary).Value = cipher;
              command.Parameters.Add("@previous", System.Data.DbType.Binary).Value = observedCipher;
              Check(command.ExecuteNonQuery() == 1);
            }
            ConfigurationRuntimeBridge.MarkUnifiedBackupPending(db, tx);
            var written = ReadStored(db, tx);
            try { Check(written.Cipher.SequenceEqual(cipher) && JToken.DeepEquals(Decode(written.Cipher), state)); }
            finally { Clear(written.Cipher); }
            tx.Commit();
            Clear(observedCipher); observedCipher = (byte[])cipher.Clone(); observed = true;
          } finally { Clear(current.Cipher); }
        }
      } finally { Clear(cipher); }
    }

    /// <summary>Validates the bounded portable device projection.</summary>
    internal static void ValidateBackup(JObject snapshot) {
      Check(snapshot != null && snapshot.Count == 3 && snapshot.Properties().All(p => new[] { "format", "revision", "devices" }.Contains(p.Name, StringComparer.Ordinal)));
      Check(snapshot["format"]?.Type == JTokenType.Integer && ((long)snapshot["format"] == 1 || (long)snapshot["format"] == 2) &&
        snapshot["revision"]?.Type == JTokenType.Integer && (long)snapshot["revision"] >= 0 && snapshot["devices"] is JArray);
      var devices = (JArray)snapshot["devices"];
      Check(devices.Count <= 100 && Encoding.UTF8.GetByteCount(snapshot.ToString(Formatting.None)) <= 1024 * 1024);
      foreach (var token in devices) {
        var d = token as JObject;
        var multiple = (long)snapshot["format"] == 2;
        Check(d != null && d.Properties().All(p => new[] { "id", "name", "category", "digest", "apis", "paused", "revision" }.Contains(p.Name, StringComparer.Ordinal) ||
          multiple && (p.Name == "tokens" || p.Name == "tokenCreatedAt")));
        ValidateCredentials(d, multiple);
        Check(IsCanonicalGuid(d["id"]) && d["name"]?.Type == JTokenType.String &&
          ((string)d["name"]).Length > 0 && ((string)d["name"]).Length <= 80 && !((string)d["name"]).Any(char.IsControl));
        Check(d["category"] == null || (d["category"].Type == JTokenType.String &&
          System.Text.RegularExpressions.Regex.IsMatch((string)d["category"], "^(iphone|ipad|android|windows|macos|linux|unknown)$")));
        Check(d["paused"]?.Type == JTokenType.Boolean && d["revision"]?.Type == JTokenType.Integer && (long)d["revision"] > 0);
        Check(d["apis"] is JArray && ((JArray)d["apis"]).Count <= 100);
        var apis = (JArray)d["apis"];
        Check(apis.All(IsCanonicalGuid) && apis.Select(x => (string)x).Distinct(StringComparer.Ordinal).Count() == apis.Count);
      }
      Check(devices.Select(x => (string)x["id"]).Distinct(StringComparer.Ordinal).Count() == devices.Count);
    }

    // UTC Unix milliseconds. No value means the device predates this metadata.
    private static bool IsOptionalConnectedAt(JToken value) {
      return value == null || (value.Type == JTokenType.Integer && (long)value > 0 && (long)value <= 253402300799999L);
    }

    /// <summary>Checks the canonical nonempty UUID representation used by backups.</summary>
    private static bool IsCanonicalGuid(JToken token) {
      Guid id;
      return token?.Type == JTokenType.String && Guid.TryParseExact((string)token, "D", out id) &&
        id != Guid.Empty && id.ToString("D") == (string)token;
    }

    /// <summary>Builds a detached allowlisted device projection.</summary>
    private static JObject ProjectBackup(JObject state) {
      var devices = new JArray();
      var multiple = (int?)state["version"] == 3 || (int?)state["format"] == 2;
      foreach (JObject d in (JArray)state["devices"]) {
        var copy = new JObject { ["id"] = d["id"].DeepClone(), ["name"] = d["name"].DeepClone() };
        if (d["category"] != null) copy["category"] = d["category"].DeepClone();
        if (d["tokens"] is JArray tokens) {
          copy["tokens"] = new JArray(tokens.Select(t => {
            var credential = new JObject { ["id"] = t["id"].DeepClone(), ["digest"] = t["digest"].DeepClone() };
            if (t["createdAt"] != null) credential["createdAt"] = t["createdAt"].DeepClone();
            return credential;
          }));
        } else {
          copy["digest"] = d["digest"].DeepClone();
          if (multiple && d["tokenCreatedAt"] != null) copy["tokenCreatedAt"] = d["tokenCreatedAt"].DeepClone();
        }
        copy["apis"] = d["apis"].DeepClone();
        copy["paused"] = (bool?)d["paused"] == true;
        copy["revision"] = d["revision"].DeepClone();
        devices.Add(copy);
      }
      var result = new JObject { ["format"] = multiple ? 2 : 1, ["revision"] = state["revision"].DeepClone(), ["devices"] = devices };
      ValidateBackup(result);
      return result;
    }

    /// <summary>Captures the current logical ledger without local receipts or custody details.</summary>
    internal JObject CaptureBackup() {
      lock (gate) {
        JObject state;
        try { state = Load(); } catch { failed = true; throw; }
        return ProjectBackup(state);
      }
    }

    /// <summary>Projects devices from the same caller-owned SQLite snapshot as the settings backup.</summary>
    internal JObject CaptureBackup(SQLiteConnection db, SQLiteTransaction tx) {
      lock (gate) {
        Open();
        Check(db != null && tx != null && ReferenceEquals(tx.Connection, db) &&
          string.Equals(Path.GetFullPath(new SQLiteConnectionStringBuilder(db.ConnectionString).DataSource), databasePath, StringComparison.OrdinalIgnoreCase));
        Check(HasStore(db, tx));
        var stored = ReadStored(db, tx);
        try {
          Check(stored.Retired); observed = true;
          return ProjectBackup(Decode(stored.Cipher));
        } finally { Clear(stored.Cipher); }
      }
    }

    /// <summary>Holds one immutable ledger generation across synchronous Host backup work, refusing contention to avoid publisher and CA lock inversions.</summary>
    internal void WithBackupSnapshot(Action<JObject> action) {
      if (!System.Threading.Monitor.TryEnter(gate, 0)) throw new InvalidOperationException("BACKUP_DEVICES_BUSY");
      try {
        action(CaptureBackup());
      } finally {
        System.Threading.Monitor.Exit(gate);
      }
    }

    /// <summary>Produces a stable property order for comparison and restore fingerprints.</summary>
    private static JObject CanonicalBackup(JObject snapshot) {
      return ProjectBackup(snapshot);
    }

    /// <summary>Restores a backup into a pristine ledger with every device paused.</summary>
    internal void RestoreBackup(JObject snapshot, string operationId, Action validateSession, Action<Action> guardedCommit) {
      ValidateBackup(snapshot);
      Check(IsCanonicalGuid(new JValue(operationId)));
      var canonical = CanonicalBackup(snapshot);
      var fingerprint = Digest(Encoding.UTF8.GetBytes(new JObject { ["purpose"] = "api-device-restore", ["snapshot"] = canonical.DeepClone() }.ToString(Formatting.None)));
      var restored = new JObject { ["version"] = (int)canonical["format"] == 2 ? 3 : 2, ["revision"] = checked((long)canonical["revision"] + 1),
        ["devices"] = canonical["devices"].DeepClone(), ["receipts"] = new JArray(new JObject { ["id"] = operationId, ["fingerprint"] = fingerprint }) };
      foreach (JObject device in (JArray)restored["devices"]) {
        device["paused"] = true;
        device["revision"] = checked((long)device["revision"] + 1);
      }
      var committed = false;
      try {
        lock (gate) {
          validateSession();
          JObject current;
          try { current = Load(); } catch { failed = true; throw; }
          var receipt = ((JArray)current["receipts"]).FirstOrDefault(r => (string)r["id"] == operationId);
          if (receipt != null) {
            Check(JToken.DeepEquals(current, restored));
            return;
          }
          Check((long)current["revision"] == 0 && ((JArray)current["devices"]).Count == 0 && ((JArray)current["receipts"]).Count == 0);
          validateSession();
          try {
            guardedCommit(() => {
              Save(restored);
              committed = true;
              Check(JToken.DeepEquals(Load(), restored));
            });
            Check(committed);
          } catch { failed = true; throw; }
        }
      } finally {
        if (committed) ConfigurationRuntimeBridge.NotifyApiDeviceLedgerChanged();
      }
    }

    /// <summary>Preserves paused-version checks and omits powerless devices only from legacy read projections.</summary>
    internal JObject Read(int supportedVersion = 1, bool supportsZeroScope = false) {
      lock (gate) {
        JObject state; try { state = Load(); } catch { failed = true; throw; }
        Check(supportedVersion >= 1 && supportedVersion <= 3 && (int)state["version"] <= supportedVersion);
        // Load validated the complete authoritative state. Filter only this detached response; never save it.
        if (!supportsZeroScope) {
          foreach (var device in ((JArray)state["devices"]).Where(d => ((JArray)d["apis"]).Count == 0).ToArray()) device.Remove();
        }
        state.Remove("receipts"); state.Remove("version"); return state;
      }
    }
    /// <summary>Reads the exact scope operation receipt and current device state from one ledger snapshot.</summary>
    internal JObject ReadScopeSave(JObject request, out bool committed) {
      lock (gate) {
        JObject state; try { state = Load(); } catch { failed = true; throw; }
        var operation = (string)request["operationId"];
        var fingerprint = RequestFingerprint(request);
        committed = ((JArray)state["receipts"]).Any(row => (string)row["id"] == operation &&
          (string)row["fingerprint"] == fingerprint);
        state.Remove("receipts"); state.Remove("version");
        return state;
      }
    }

    /// <summary>Holds the authoritative ledger across a CA transition without changing its ciphertext or revision.</summary>
    internal void WithEmptyCaLedger(Action action) {
      if (!System.Threading.Monitor.TryEnter(gate)) throw new InvalidOperationException("API_CA_DEVICE_BUSY");
      try {
        JObject state;
        try { state = Load(); } catch { failed = true; throw; }
        Check(!failed);
        if (((JArray)state["devices"]).Count != 0) throw new InvalidOperationException("API_CA_DEVICES_PRESENT");
        action();
      } finally { System.Threading.Monitor.Exit(gate); }
    }

    internal JObject Change(JObject request, Func<JObject, bool> confirm, Action<string, string> reveal, Action validateSession, Action<Action> guardedCommit, string preparedBearer = null, bool allowEmptyPairing = false, bool allowScopeName = false) {
      // Gate is feature-local, never the Host session gate. UI dispatch must happen outside that session gate.
      var committed = false;
      try {
        lock (gate) {
          validateSession(); var state = Load();
          var action = (string)request["action"];
          var addToken = action == "addToken";
          var dropToken = action == "dropToken";
          var changeTokens = addToken || dropToken;
          Check(action == "create" || action == "rotate" || action == "revoke" || action == "rename" || action == "scopes" || action == "pause" || action == "resume" || changeTokens);
          if (changeTokens) {
            Check(request.Count == (dropToken ? 5 : 4) && IsCanonicalGuid(request["id"]) && IsCanonicalGuid(request["operationId"]) &&
              request["revision"]?.Type == JTokenType.String &&
              (!dropToken || IsCanonicalGuid(request["tokenId"])) && (preparedBearer != null) == addToken);
          }
          var inlineName = action == "scopes" && request["name"] != null;
          Check(!inlineName || allowScopeName);
          if (action == "scopes" || action == "pause" || action == "resume") {
            var fields = action == "scopes" ? new[] { "action", "id", "apis", "revision", "operationId" }.Concat(request["zeroScope"] == null ? new string[0] : new[] { "zeroScope" }).Concat(request["name"] == null ? new string[0] : new[] { "name" }).ToArray() : new[] { "action", "id", "revision", "operationId" };
            Check(request.Count == fields.Length && request.Properties().All(p => fields.Contains(p.Name, StringComparer.Ordinal)) &&
              request["id"]?.Type == JTokenType.String && request["revision"]?.Type == JTokenType.String && request["operationId"]?.Type == JTokenType.String);
          }
          Check(request["zeroScope"] == null || action == "scopes" && request["zeroScope"].Type == JTokenType.Boolean && (bool)request["zeroScope"]);
          Check(!allowEmptyPairing || (action == "create" || addToken) && preparedBearer != null);
          var op = (string)request["operationId"]; Check(Guid.TryParseExact(op, "D", out _));
          var fingerprint = RequestFingerprint(request);
          var receipts = (JArray)state["receipts"];
          var devices = (JArray)state["devices"];
          var record = devices.FirstOrDefault(x => (string)x["id"] == (string)request["id"]);
          var existing = receipts.FirstOrDefault(x => (string)x["id"] == op);
          if (existing != null) {
            Check((string)existing["fingerprint"] == fingerprint);
            if (action == "pause" || action == "resume") Check(record != null && (string)request["revision"] == ((long)record["revision"] - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) &&
              ((bool?)record["paused"] == true) == (action == "pause"));
            return new JObject { ["committed"] = true, ["replayed"] = true };
          }
          // Old receipts may be compacted: mandatory monotonic CAS below rejects historical replays.
          Check(action == "create" ? (string)request["revision"] == ((long)state["revision"]).ToString(System.Globalization.CultureInfo.InvariantCulture) : record != null && (string)request["revision"] == ((long)record["revision"]).ToString(System.Globalization.CultureInfo.InvariantCulture));
          var paused = (bool?)record?["paused"] == true;
          Check((action != "pause" || !paused) && (action != "resume" || paused));
          var credentials = changeTokens ? UpgradeCredentials((JObject)record) : null;
          var credentialToRemove = dropToken ? credentials.SingleOrDefault(token => (string)token["id"] == (string)request["tokenId"]) : null;
          Check(!dropToken || credentialToRemove != null);
          Check(!addToken || credentials.Count < 32);
          Check(action != "rotate" || record["tokens"] == null);
          Check(!inlineName || request["name"].Type == JTokenType.String && !((string)request["name"]).Any(char.IsControl));
          var name = action == "create" || action == "rename" || inlineName ? ((string)request["name"] ?? "").Trim() : (string)record["name"];
          Check(name.Length > 0 && name.Length <= 80 && !name.Any(char.IsControl));
          var apis = (action == "create" || action == "scopes" ? request["apis"] : record["apis"])?.DeepClone() as JArray;
          Check(apis != null && apis.Count <= 100 && apis.Select(x => (string)x).Distinct(StringComparer.Ordinal).Count() == apis.Count);
          Check(apis.Count > 0 || (action == "create" ? allowEmptyPairing : action != "scopes" || (bool?)request["zeroScope"] == true));
          foreach (var api in apis) Check(api.Type == JTokenType.String && Guid.TryParseExact((string)api, "D", out _));
          Check(action != "create" || devices.Count < 100);
          var category = action == "create" ? (string)request["category"] : (string)record["category"];
          Check(category == null || (preparedBearer != null && action == "create" || action != "create") && System.Text.RegularExpressions.Regex.IsMatch(category, "^(iphone|ipad|android|windows|macos|linux|unknown)$"));
          var summary = new JObject { ["action"] = action, ["name"] = name, ["apis"] = apis.DeepClone() };
          if (action == "scopes" || action == "pause" || action == "resume" || action == "revoke" || changeTokens) summary["id"] = record["id"].DeepClone();
          if (dropToken && credentialToRemove["createdAt"] != null) summary["createdAt"] = credentialToRemove["createdAt"].DeepClone();
          if (action == "scopes") summary["oldApis"] = record["apis"].DeepClone();
          var accepted = confirm(summary); validateSession();
          if (!accepted) return new JObject { ["committed"] = false, ["replayed"] = false };
          Check(preparedBearer == null || ((action == "create" || addToken) && System.Text.RegularExpressions.Regex.IsMatch(preparedBearer,"^[A-Za-z0-9_-]{43}$")));
          string bearer = null;
          // Upgrade only at an approved pause; the same file/DPAPI binding makes old Hosts reject v2.
          if ((action == "pause" || changeTokens) && (int)state["version"] == 1) {
            state["version"] = 2; foreach (JObject device in devices) device["paused"] = false;
          }
          if (changeTokens) state["version"] = 3;
          if (record != null) devices.Remove(record);
          if (changeTokens) {
            if (dropToken) credentialToRemove.Remove();
            record["revision"] = checked((long)record["revision"] + 1);
            devices.Add(record);
          } else if (action == "rename" || action == "scopes" || action == "pause" || action == "resume") {
            if (action == "rename") record["name"] = name;
            else if (action == "scopes") { if (inlineName) record["name"] = name; record["apis"] = apis; }
            else record["paused"] = action == "pause";
            record["revision"] = checked((long)record["revision"] + 1); devices.Add(record);
          } else if (action != "revoke") {
            if(preparedBearer!=null)bearer=preparedBearer;
            else {
              var bytes = new byte[32]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
              bearer = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); Clear(bytes);
            }
            devices.Add(new JObject { ["id"] = (string)record?["id"] ?? Guid.NewGuid().ToString("D"), ["name"] = name,
              ["apis"] = apis, ["digest"] = Digest(Encoding.UTF8.GetBytes(bearer)), ["revision"] = record == null ? 1L : checked((long)record["revision"] + 1) });
          }
          if (action != "revoke" && category != null) ((JObject)devices.Last)["category"] = category;
          if (action != "revoke" && (int)state["version"] >= 2 && action != "pause" && action != "resume") ((JObject)devices.Last)["paused"] = paused;
          state["revision"] = checked((long)state["revision"] + 1);
          receipts.Add(new JObject { ["id"] = op, ["fingerprint"] = fingerprint });
          while (receipts.Count > 2048) receipts.RemoveAt(0);
          validateSession();
          try {
            guardedCommit(() => {
              var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
              if (action == "create") devices.Last["connectedAt"] = issuedAt;
              else if (action == "rotate" && record["connectedAt"] != null) devices.Last["connectedAt"] = record["connectedAt"].DeepClone();
              if (action == "create" || action == "rotate") devices.Last["tokenCreatedAt"] = issuedAt;
              if (addToken) {
                var digest = Digest(Encoding.UTF8.GetBytes(preparedBearer));
                Check(!credentials.Any(token => (string)token["digest"] == digest));
                credentials.Add(new JObject { ["id"] = Guid.NewGuid().ToString("D"), ["digest"] = digest, ["createdAt"] = issuedAt });
              }
              Save(state);
              committed = true;
            });
          } catch { failed = true; throw; }
          if (!committed) return new JObject { ["committed"] = false, ["replayed"] = false };
          // Commit is authoritative even if native display/session fails. Never return bearer over RPC.
          if (bearer != null) { validateSession(); reveal(name, bearer); bearer = null; }
          return new JObject { ["committed"] = true, ["replayed"] = false };
        }
      } finally {
        if (committed) ConfigurationRuntimeBridge.NotifyApiDeviceLedgerChanged();
      }
    }
    /// <summary>Hashes the exact operation fields recorded in a ledger receipt.</summary>
    private static string RequestFingerprint(JObject request) {
      var canonical = (JObject)request.DeepClone();
      canonical.Remove("operationId");
      return Digest(Encoding.UTF8.GetBytes(canonical.ToString(Formatting.None)));
    }

    private static string Digest(byte[] bytes) { try { using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); } finally { Clear(bytes); } }
    private static void Clear(byte[] bytes) { if (bytes != null) Array.Clear(bytes, 0, bytes.Length); }
  }
}
