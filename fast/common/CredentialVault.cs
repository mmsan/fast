using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security;
using System.Text;
using System.Linq;
using System.Threading;

namespace fast {
  internal sealed class CredentialInfo {
    public string AppId { get; set; }
    public string Id { get; set; }
    public string Description { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string DisplayAppId => DisplayScopeId(AppId);

    internal static string DisplayScopeId(string appId) =>
      appId != null && (appId.Length == 36 || appId.Length == 32) &&
      FastContracts.FeatureIdentity.TryCanonical(appId, out var canonical)
        ? FastContracts.FeatureIdentity.ToBase62(canonical) : appId;

    internal bool MatchesSearch(string search) =>
      Id.IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
      (AppId ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0 ||
      (DisplayAppId ?? "").IndexOf(search, StringComparison.Ordinal) >= 0 ||
      (Description ?? "").IndexOf(search, StringComparison.CurrentCultureIgnoreCase) >= 0;
  }

  internal sealed class CredentialImportEntry {
    public string AppId { get; set; }
    public string Id { get; set; }
    public string Description { get; set; }
    public byte[] Encrypted { get; set; }
    public bool Exists { get; set; }
    public bool IsSelected { get; set; }
    public string DisplayName => string.IsNullOrEmpty(AppId) ? Id : Id + "  [" + AppId.Substring(0, Math.Min(8, AppId.Length)) + "]";
  }

  internal sealed class CredentialImportPlan {
    public List<CredentialImportEntry> Entries { get; } = new List<CredentialImportEntry>();
    internal byte[] MetadataStamp;
    internal string DatabasePath;

    /// <summary>Clears prepared encrypted material when the preview is closed.</summary>
    public void Clear() {
      foreach (var item in Entries) if (item.Encrypted != null) Array.Clear(item.Encrypted, 0, item.Encrypted.Length);
      if (MetadataStamp != null) Array.Clear(MetadataStamp, 0, MetadataStamp.Length);
      DatabasePath = null;
    }
  }

  internal sealed partial class CredentialVault {
    public const string Unavailable = "CredentialUnavailable";
    private static CredentialVault instance;
    public static CredentialVault Instance {
      get { lock (Sync) return instance ?? (instance = new CredentialVault()); }
    }
    private static readonly object Sync = new object();
    private const int RecoveryIterations = 600000;
    private const int PortableFormatVersion = 3;
    private const int MaxPortableFileBytes = 16 * 1024 * 1024;
    private static readonly byte[] PortableMagic = Encoding.ASCII.GetBytes("FASTVAULT");
    private static readonly byte[] PortableAad = Encoding.ASCII.GetBytes("Fast.CredentialVault.Portable.v2");

    private sealed class PortableCredential {
      public string AppId;
      public string Id;
      public string Description;
      public string Secret;
    }

    private bool legacyArchiveNoticePending;
    internal const string LegacyArchiveNotice = "Previous passwords were preserved for recovery. A new password store is ready. Restore a configuration backup or enter required script passwords again.";

    /// <summary>Initializes storage through the same singleton used by credential management.</summary>
    private CredentialVault() : this(true) { }

    /// <summary>Allows explicit recovery to repair current custody before ordinary schema admission.</summary>
    private CredentialVault(bool initializeSchema) {
      if (initializeSchema) lock (Sync) legacyArchiveNoticePending = EnsureSchema();
    }

    /// <summary>Archives legacy storage before startup admission and reports its notice once after commit.</summary>
    internal static bool InitializeForStartup() {
      var vault = Instance;
      lock (Sync) {
        var archived = vault.legacyArchiveNoticePending;
        vault.legacyArchiveNoticePending = false;
        return archived;
      }
    }

    public bool HasRecoveryPassword {
      get { lock (Sync) using (var db = Open()) return Meta(db, "domain_recovery_salt") != null && Meta(db, "domain_recovery_master") != null; }
    }

    public bool IsAutomaticUnlockAvailable {
      get {
        try {
          NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, LocalKey(),
            Encoding.ASCII.GetBytes("Fast.CredentialVault.UnlockCheck.v1"), Array.Empty<byte>());
          return true;
        }
        catch { return false; }
      }
    }

    public List<CredentialInfo> List(string appId = "") {
      appId = NormalizeAppId(appId);
      lock (Sync) using (var db = Open()) {
        var result = new List<CredentialInfo>();
        using (var command = db.CreateCommand()) {
          command.CommandText = "SELECT app_id,id,description,updated_at FROM credentials WHERE app_id=@app_id ORDER BY id COLLATE NOCASE";
          command.Parameters.AddWithValue("@app_id", appId);
          using (var reader = command.ExecuteReader()) while (reader.Read()) result.Add(new CredentialInfo {
            AppId = reader.GetString(0), Id = reader.GetString(1), Description = reader.IsDBNull(2) ? "" : reader.GetString(2),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime
          });
        }
        return result;
      }
    }

    /// <summary>Host-native management and export metadata only; never includes secret material.</summary>
    internal List<CredentialInfo> ListAll() {
      lock (Sync) using (var db = Open()) using (var command = db.CreateCommand()) {
        command.CommandText = "SELECT app_id,id,description,updated_at FROM credentials ORDER BY app_id,id COLLATE NOCASE";
        var result = new List<CredentialInfo>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) result.Add(new CredentialInfo {
          AppId = reader.GetString(0), Id = reader.GetString(1), Description = reader.IsDBNull(2) ? "" : reader.GetString(2),
          UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(3)).LocalDateTime
        });
        return result;
      }
    }

    public bool Exists(string id, string appId = "") {
      ValidateId(id); appId = NormalizeAppId(appId);
      lock (Sync) using (var db = Open()) using (var command = db.CreateCommand()) {
        command.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app_id AND id=@id";
        command.Parameters.AddWithValue("@app_id", appId);
        command.Parameters.AddWithValue("@id", id.Trim());
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
      }
    }

    public void Save(string id, string description, string secret, string appId = "") {
      ValidateId(id);
      if (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) > 4 * 1024 * 1024)
        throw new ArgumentException("Invalid credential value.", nameof(secret));
      id = id.Trim(); appId = NormalizeAppId(appId); description = (description ?? "").Trim();
      if (Encoding.UTF8.GetByteCount(description) > 1024 * 1024) throw new ArgumentException("Invalid description.", nameof(description));
      var encrypted = Encrypt(appId, id, description, secret);
      lock (Sync) using (var db = Open()) using (var command = db.CreateCommand()) {
        command.CommandText = "INSERT INTO credentials(app_id,id,description,secret,created_at,updated_at) " +
          "VALUES(@app_id,@id,@description,@secret,@now,@now) ON CONFLICT(app_id,id) DO UPDATE SET " +
          "description=excluded.description,secret=excluded.secret,updated_at=excluded.updated_at";
        command.Parameters.AddWithValue("@app_id", appId);
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@description", description);
        command.Parameters.Add("@secret", System.Data.DbType.Binary).Value = encrypted;
        command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.ExecuteNonQuery();
      }
    }

    public string Get(string id, string appId = "") {
      ValidateId(id); appId = NormalizeAppId(appId);
      byte[] encrypted; string description;
      lock (Sync) using (var db = Open()) using (var command = db.CreateCommand()) {
        command.CommandText = "SELECT description,secret FROM credentials WHERE app_id=@app_id AND id=@id";
        command.Parameters.AddWithValue("@app_id", appId);
        command.Parameters.AddWithValue("@id", id.Trim());
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) throw new InvalidOperationException(Unavailable);
          description = reader.IsDBNull(0) ? "" : reader.GetString(0);
          encrypted = (byte[])reader[1];
        }
      }
      return Decrypt(appId, id.Trim(), description, encrypted);
    }

    public void Delete(string id, string appId = "") {
      ValidateId(id); appId = NormalizeAppId(appId);
      lock (Sync) using (var db = Open()) using (var command = db.CreateCommand()) {
        command.CommandText = "DELETE FROM credentials WHERE app_id=@app_id AND id=@id";
        command.Parameters.AddWithValue("@app_id", appId);
        command.Parameters.AddWithValue("@id", id.Trim());
        command.ExecuteNonQuery();
      }
    }

    internal const string MaintenanceRequired = "CredentialVaultMaintenanceRequired: Open the credential manager to initialize, migrate, or recover the vault, then retry.";

    internal sealed class VaultMaintenanceException : InvalidOperationException {
      internal VaultMaintenanceException() : base(MaintenanceRequired) { }
    }

    /// <summary>Prepared ciphertext and the exact existing custody revision, without plaintext or newly-created keys.</summary>
    internal sealed class PreparedWrite {
      internal string AppId, Id, Description, DatabasePath;
      internal byte[] Encrypted, MetadataStamp;
      internal bool Delete, NoOp, ContentChanged;
      internal void Clear() {
        if (Encrypted != null) Array.Clear(Encrypted, 0, Encrypted.Length);
        if (MetadataStamp != null) Array.Clear(MetadataStamp, 0, MetadataStamp.Length);
      }
    }

    private sealed class ExistingState : IDisposable {
      internal byte[] Local, Stamp;
      public void Dispose() {
        if (Local != null) Array.Clear(Local, 0, Local.Length);
        if (Stamp != null) Array.Clear(Stamp, 0, Stamp.Length);
      }
    }

    /// <summary>Acquire before SqliteStore.ProtectedTransaction, never from inside an already-open write transaction.</summary>
    internal static IDisposable AcquireExistingWriteLock() { return new ExistingWriteLock(); }

    private sealed class ExistingWriteLock : IDisposable {
      private bool held = true;
      internal ExistingWriteLock() { Monitor.Enter(Sync); }
      public void Dispose() { if (held) { held = false; Monitor.Exit(Sync); } }
    }

    /// <summary>Resolves only the current database path without triggering SqliteStore initialization or legacy migration.</summary>
    internal static string ExistingDatabasePath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo", "FastGoTo.db");

    /// <summary>Opens an existing database read-only; this does not create a directory, database, table, format, or protector.</summary>
    private static SQLiteConnection OpenExistingReadOnly() {
      var path = ExistingDatabasePath;
      if (!File.Exists(path)) return null;
      var options = new SQLiteConnectionStringBuilder { DataSource = path, ReadOnly = true, FailIfMissing = true, Pooling = false };
      var db = new SQLiteConnection(options.ToString());
      try { db.Open(); return db; }
      catch (Exception error) when (IsStorageError(error)) { db.Dispose(); throw new VaultMaintenanceException(); }
      catch { db.Dispose(); throw; }
    }

    private static bool IsStorageError(Exception error) => error is SQLiteException || error is IOException ||
      error is UnauthorizedAccessException || error is InvalidCastException || error is FormatException || error is OverflowException;

    /// <summary>A short-lived read-only vault snapshot. No implicit recovery, key creation, or schema migration is permitted.</summary>
    internal sealed class ExistingReader : IDisposable {
      private readonly SQLiteConnection db;
      private readonly SQLiteTransaction transaction;
      private readonly ExistingState state;
      private bool disposed;
      internal ExistingReader(SQLiteConnection db) {
        this.db = db;
        if (db == null) return;
        try {
#pragma warning disable 618
          transaction = db.BeginTransaction(true); // Deferred read lock; never request a write transaction on this connection.
#pragma warning restore 618
          state = ReadExistingState(db, transaction);
        } catch { transaction?.Dispose(); db.Dispose(); throw; }
      }
      internal bool CanWriteExisting {
        get {
          if (disposed) throw new ObjectDisposedException(nameof(ExistingReader));
          if (state?.Local == null) return false;
          byte[] probe = null;
          try {
            probe = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, state.Local,
              Encoding.ASCII.GetBytes("Fast.CredentialVault.UnlockCheck.v1"), Array.Empty<byte>());
            return true;
          } catch { return false; }
          finally { if (probe != null) Array.Clear(probe, 0, probe.Length); }
        }
      }
      internal bool Exists(string id, string appId) {
        if (disposed) throw new ObjectDisposedException(nameof(ExistingReader));
        ValidateId(id); appId = NormalizeAppId(appId);
        if (state == null) return false;
        try {
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app AND id=@id";
            command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id.Trim());
            return Convert.ToInt64(command.ExecuteScalar()) > 0;
          }
        } catch (Exception error) when (IsStorageError(error)) { throw new VaultMaintenanceException(); }
      }
      internal bool TryGet(string id, string appId, out string secret) {
        secret = null;
        if (disposed) throw new ObjectDisposedException(nameof(ExistingReader));
        ValidateId(id); appId = NormalizeAppId(appId); id = id.Trim();
        if (state == null) return false;
        string description; byte[] encrypted;
        try {
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction;
            command.CommandText = "SELECT description,secret FROM credentials WHERE app_id=@app AND id=@id";
            command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id);
            using (var reader = command.ExecuteReader()) {
              if (!reader.Read()) return false;
              if (!(reader[0] is string text) || !(reader[1] is byte[] bytes) || bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
                throw new VaultMaintenanceException();
              description = text; encrypted = bytes;
            }
          }
        } catch (Exception error) when (IsStorageError(error)) { throw new VaultMaintenanceException(); }
        if (state.Local == null) throw new VaultMaintenanceException();
        byte[] plain = null;
        try {
          plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local, Aad(appId, id, description), encrypted);
          secret = new UTF8Encoding(false, true).GetString(plain); return true;
        } catch { throw new VaultMaintenanceException(); }
        finally { if (plain != null) Array.Clear(plain, 0, plain.Length); Array.Clear(encrypted, 0, encrypted.Length); }
      }
      internal PreparedWrite Prepare(string appId, string id, string description, string secret, bool replaceOnly = false) {
        if (disposed) throw new ObjectDisposedException(nameof(ExistingReader));
        if (replaceOnly && (secret == null || !Exists(id, appId))) throw new VaultMaintenanceException();
        // An explicitly absent deletion is a read-only no-op, including first use with no vault at all.
        if (secret == null && !Exists(id, appId)) return new PreparedWrite {
          AppId = appId, Id = id, Description = description, Delete = true, NoOp = true,
          DatabasePath = Path.GetFullPath(ExistingDatabasePath), MetadataStamp = state?.Stamp == null ? null : (byte[])state.Stamp.Clone()
        };
        if (state?.Local == null) throw new VaultMaintenanceException();
        byte[] encrypted = null;
        try {
          // A confirmed native replacement never decrypts the previous value for equality checking.
          var contentChanged = replaceOnly || secret == null || !TryGet(id, appId, out var previous) || !string.Equals(previous, secret, StringComparison.Ordinal);
          if (secret != null) encrypted = Encrypt(appId, id, description, secret, state.Local);
          return new PreparedWrite { AppId = appId, Id = id, Description = description, Delete = secret == null, ContentChanged = contentChanged,
            DatabasePath = Path.GetFullPath(ExistingDatabasePath), Encrypted = encrypted, MetadataStamp = (byte[])state.Stamp.Clone() };
        } catch { if (encrypted != null) Array.Clear(encrypted, 0, encrypted.Length); throw new VaultMaintenanceException(); }
      }
      public void Dispose() {
        if (disposed) return;
        disposed = true;
        try { state?.Dispose(); } finally { try { transaction?.Dispose(); } finally { db?.Dispose(); } }
      }
    }

    /// <summary>Reads a stable existing vault under its lock. An absent vault is empty; a partial/legacy vault needs explicit maintenance.</summary>
    internal static T ReadExisting<T>(Func<ExistingReader, T> read) {
      if (read == null) throw new ArgumentNullException(nameof(read));
      lock (Sync) {
        ExistingReader reader;
        try { reader = new ExistingReader(OpenExistingReadOnly()); }
        catch (Exception error) when (IsStorageError(error)) { throw new VaultMaintenanceException(); }
        // Deliberate callback errors propagate unchanged; only storage-owned operations normalize storage failures.
        using (reader) return read(reader);
      }
    }

    /// <summary>Capability inspection with existing custody only; never initializes, repairs or stores a protector.</summary>
    internal static bool CanWriteExistingCredentials() {
      try { return ReadExisting(reader => reader.CanWriteExisting); } catch { return false; }
    }

    /// <summary>Checks for a saved field without instantiating the legacy vault singleton.</summary>
    internal static bool ExistsExisting(string id, string appId = "") => ReadExisting(reader => reader.Exists(id, appId));

    /// <summary>Uses existing custody only; a proven absent deletion is a no-op. Hold the vault lock through DB commit.</summary>
    internal static PreparedWrite PrepareExistingWrite(string appId, string id, string description, string secret, bool replaceOnly = false) {
      if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("Acquire the vault lock before preparing script credentials.");
      ValidateId(id); appId = NormalizeAppId(appId); id = id.Trim(); description = (description ?? "").Trim();
      if (Encoding.UTF8.GetByteCount(description) > 1024 * 1024 || secret != null &&
          (string.IsNullOrWhiteSpace(secret) || Encoding.UTF8.GetByteCount(secret) > 4 * 1024 * 1024))
        throw new ArgumentException("Invalid credential value.");
      return ReadExisting(reader => reader.Prepare(appId, id, description, secret, replaceOnly));
    }

    /// <summary>Checks custody against the caller's current SQLite snapshot before the Core trust operation or any row write.</summary>
    internal static void ValidatePrepared(SQLiteConnection db, SQLiteTransaction transaction, IEnumerable<PreparedWrite> values) {
      if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("The vault lock must precede the SQLite transaction.");
      var prepared = values.ToArray();
      if (prepared.Length == 0) return; // A no-secret save never inspects or initializes the vault.
      using (var state = ReadExistingState(db, transaction)) {
        var path = Path.GetFullPath(new SQLiteConnectionStringBuilder(db.ConnectionString).DataSource);
        foreach (var value in prepared) {
          if (value == null || !string.Equals(path, value.DatabasePath, StringComparison.OrdinalIgnoreCase) ||
              (value.MetadataStamp == null ? state != null : state == null || !SameBytes(state.Stamp, value.MetadataStamp)) ||
              !value.NoOp && state?.Local == null) throw new VaultMaintenanceException();
          if (!value.NoOp) continue;
          if (!value.Delete) throw new VaultMaintenanceException();
          if (state == null) continue;
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction;
            command.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app AND id=@id";
            command.Parameters.AddWithValue("@app", value.AppId); command.Parameters.AddWithValue("@id", value.Id);
            if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new VaultMaintenanceException();
          }
        }
      }
    }

    /// <summary>Writes prepared ciphertext in the caller's transaction; metadata changes invalidate even a prepared deletion.</summary>
    internal static void WritePrepared(SQLiteConnection db, SQLiteTransaction transaction, PreparedWrite value) {
      if (db == null || transaction == null || value == null) throw new ArgumentNullException();
      ValidatePrepared(db, transaction, new[] { value });
      if (value.NoOp) return;
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = value.Delete ? "DELETE FROM credentials WHERE app_id=@app AND id=@id" :
          "INSERT INTO credentials(app_id,id,description,secret,created_at,updated_at) VALUES(@app,@id,@description,@secret,@now,@now) " +
          "ON CONFLICT(app_id,id) DO UPDATE SET description=excluded.description,secret=excluded.secret,updated_at=excluded.updated_at";
        command.Parameters.AddWithValue("@app", value.AppId); command.Parameters.AddWithValue("@id", value.Id);
        if (!value.Delete) {
          command.Parameters.AddWithValue("@description", value.Description);
          command.Parameters.Add("@secret", System.Data.DbType.Binary).Value = value.Encrypted;
          command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        command.ExecuteNonQuery();
      }
    }

    /// <summary>Read-only CAS evidence for the runtime-selected, bounded feature credential targets.</summary>
    internal static byte[] SnapshotExistingInTransaction(SQLiteConnection db, SQLiteTransaction transaction,
      Newtonsoft.Json.Linq.JArray targets, Newtonsoft.Json.Linq.JArray presence) {
      if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("Acquire the vault lock first.");
      using (var state = ReadExistingState(db, transaction))
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
        writer.Write("Fast.ConfigurationRuntime.CredentialSnapshot.v1");
        writer.Write(state?.Stamp?.Length ?? 0);
        if (state?.Stamp != null) writer.Write(state.Stamp);
        foreach (Newtonsoft.Json.Linq.JObject target in targets) {
          var appId = (string)target["id"]; var found = new Newtonsoft.Json.Linq.JArray();
          foreach (var field in (Newtonsoft.Json.Linq.JArray)target["fields"]) {
            var id = (string)field; writer.Write(appId); writer.Write(id);
            if (state == null) { writer.Write(false); continue; }
            using (var command = db.CreateCommand()) {
              command.Transaction = transaction;
              command.CommandText = "SELECT description,secret,created_at,updated_at FROM credentials WHERE app_id=@app AND id=@id";
              command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id);
              using (var reader = command.ExecuteReader()) {
                var exists = reader.Read(); writer.Write(exists); if (!exists) continue;
                if (!(reader[0] is string description) || !(reader[1] is byte[] cipher) || cipher.Length == 0 || cipher.Length > 8 * 1024 * 1024)
                  throw new VaultMaintenanceException();
                try {
                  if (Encoding.UTF8.GetByteCount(description) > 1024 * 1024 || stream.Length + Encoding.UTF8.GetByteCount(description) > 2 * 1024 * 1024) throw new VaultMaintenanceException();
                  writer.Write(description); writer.Write(reader.GetInt64(2)); writer.Write(reader.GetInt64(3));
                  // Do not expose ciphertext or a per-secret hash outside Host; only aggregate CAS evidence leaves it.
                  using (var sha = SHA256.Create()) writer.Write(sha.ComputeHash(cipher));
                  found.Add(id);
                } finally { Array.Clear(cipher, 0, cipher.Length); }
              }
            }
          }
          presence.Add(new Newtonsoft.Json.Linq.JObject { ["id"] = appId, ["fields"] = found });
        }
        writer.Flush(); using (var sha = SHA256.Create()) return sha.ComputeHash(stream.ToArray());
      }
    }

    internal static bool ExistsExistingInTransaction(SQLiteConnection db, SQLiteTransaction transaction, string appId, string id) {
      if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("Acquire the vault lock first.");
      using (var state = ReadExistingState(db, transaction)) {
        if (state == null) return false;
        using (var command = db.CreateCommand()) {
          command.Transaction = transaction; command.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app AND id=@id";
          command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id);
          return Convert.ToInt64(command.ExecuteScalar()) == 1;
        }
      }
    }

    /// <summary>Reads only the exact enabled feature field authorized by the caller's verified snapshot.</summary>
    internal static bool TryReadExistingInTransaction(SQLiteConnection db, SQLiteTransaction transaction,
      string appId, string id, out string secret) {
      secret = null;
      if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("Acquire the vault lock first.");
      using (var state = ReadExistingState(db, transaction)) {
        if (state == null) return false;
        string description; byte[] cipher;
        using (var command = db.CreateCommand()) {
          command.Transaction = transaction; command.CommandText = "SELECT description,secret FROM credentials WHERE app_id=@app AND id=@id";
          command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id);
          using (var reader = command.ExecuteReader()) {
            if (!reader.Read()) return false;
            if (!(reader[0] is string text) || !(reader[1] is byte[] bytes) || bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024)
              throw new VaultMaintenanceException();
            description = text; cipher = bytes;
          }
        }
        byte[] plain = null;
        try {
          if (state.Local == null) throw new VaultMaintenanceException();
          plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, state.Local, Aad(appId, id, description), cipher);
          secret = new UTF8Encoding(false, true).GetString(plain); return true;
        } catch { throw new VaultMaintenanceException(); }
        finally { if (plain != null) Array.Clear(plain, 0, plain.Length); Array.Clear(cipher, 0, cipher.Length); }
      }
    }

    /// <summary>Legacy emit for a known feature can update a field without implicitly initializing a vault.</summary>
    internal static void WriteExisting(string id, string description, string secret, string appId) {
      using (AcquireExistingWriteLock()) {
        var prepared = PrepareExistingWrite(appId, id, description, secret);
        try {
          SqliteStore.ProtectedTransaction((db, transaction) => { WritePrepared(db, transaction, prepared); return true; });
        } finally { prepared.Clear(); }
      }
    }

    /// <summary>Validates current schema and snapshots all protection/recovery metadata without changing it.</summary>
    private static ExistingState ReadExistingState(SQLiteConnection db, SQLiteTransaction transaction, bool allowMissingRecoveryLocal = false) {
      if (db == null || transaction == null) throw new ArgumentNullException();
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT name,type FROM sqlite_master WHERE name IN ('credentials','credential_meta')";
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0), reader.GetString(1));
        if (tables.Count == 0) return null;
        if (tables.Count != 2 || tables.Values.Any(value => value != "table")) throw new VaultMaintenanceException();
      }
      RequireColumns(db, transaction, "credentials", new[] { "app_id", "id", "description", "secret", "created_at", "updated_at" }, new[] { "app_id", "id" });
      RequireColumns(db, transaction, "credential_meta", new[] { "name", "value" }, new[] { "name" });
      var metadata = new Dictionary<string, byte[]>(StringComparer.Ordinal);
      byte[] local = null, stamp = null;
      try {
        using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
          writer.Write("Fast.CredentialVault.ExistingRevision.v1");
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction; command.CommandText = "SELECT name,value FROM credential_meta ORDER BY name COLLATE BINARY";
            using (var reader = command.ExecuteReader()) while (reader.Read()) {
              if (!(reader[0] is string name) || name.Length == 0 || name.Length > 200 || metadata.Count >= 64 ||
                  !(reader[1] is byte[] value) || value.Length > 65536) throw new VaultMaintenanceException();
              metadata.Add(name, value); writer.Write(name); writer.Write(value.Length); writer.Write(value);
            }
          }
          writer.Flush(); using (var sha = SHA256.Create()) stamp = sha.ComputeHash(stream.ToArray());
        }
        if (!metadata.TryGetValue("domain_format", out var format) || !SameBytes(format, new byte[] { 2 })) throw new VaultMaintenanceException();
        var hasSalt = metadata.TryGetValue("domain_recovery_salt", out var salt);
        var hasRecovery = metadata.TryGetValue("domain_recovery_master", out var recovery);
        if (hasSalt != hasRecovery || hasSalt && (salt.Length != 16 || recovery.Length == 0)) throw new VaultMaintenanceException();
        if (metadata.TryGetValue("domain_local_key", out var protector)) {
          if (protector.Length == 0) throw new VaultMaintenanceException();
          local = (byte[])protector.Clone();
        } else {
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction; command.CommandText = "SELECT COUNT(*) FROM credentials";
            if ((hasRecovery || Convert.ToInt64(command.ExecuteScalar()) != 0) && !(allowMissingRecoveryLocal && hasRecovery)) throw new VaultMaintenanceException();
          }
        }
        var state = new ExistingState { Local = local, Stamp = stamp }; local = stamp = null; return state;
      } finally {
        if (local != null) Array.Clear(local, 0, local.Length);
        if (stamp != null) Array.Clear(stamp, 0, stamp.Length);
        foreach (var value in metadata.Values) Array.Clear(value, 0, value.Length);
      }
    }

    private static void RequireColumns(SQLiteConnection db, SQLiteTransaction transaction, string table, string[] required, string[] primaryKey) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction; command.CommandText = "PRAGMA table_info(" + table + ")";
        var columns = new HashSet<string>(StringComparer.Ordinal); var keys = new SortedDictionary<int, string>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) {
          var name = reader.GetString(1); columns.Add(name); var ordinal = Convert.ToInt32(reader[5]);
          if (ordinal > 0) keys.Add(ordinal, name);
        }
        if (required.Any(name => !columns.Contains(name)) || !keys.Values.SequenceEqual(primaryKey)) throw new VaultMaintenanceException();
      }
    }

    public void Reinitialize() {
      lock (Sync) using (var db = Open()) using (var transaction = db.BeginTransaction()) using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM credentials; DELETE FROM credential_meta";
        command.ExecuteNonQuery();
        SetMeta(db, "domain_format", new byte[] { 1 });
        transaction.Commit();
      }
    }

    /// <summary>Encrypts one credential using the native vault domain.</summary>
    private byte[] Encrypt(string appId, string id, string description, string secret) {
      try {
        return Encrypt(appId, id, description, secret, LocalKey());
      } catch { throw new InvalidOperationException(Unavailable); }
    }

    /// <summary>Passes plaintext and an opaque local protector to native code, then clears the plaintext buffer.</summary>
    private static byte[] Encrypt(string appId, string id, string description, string secret, byte[] local) {
      LocalContentEncryption.ValidateStored(appId, id, secret);
      var plain = Encoding.UTF8.GetBytes(secret);
      try { return NativeDomainCrypto.Transform(ProtectionDomain.Credentials, true, local, Aad(appId, id, description), plain); }
      finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Authenticates credential identity and metadata before exposing a password.</summary>
    private string Decrypt(string appId, string id, string description, byte[] value) {
      try {
        var plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, LocalKey(), Aad(appId, id, description), value);
        try { return new UTF8Encoding(false, true).GetString(plain); }
        finally { Array.Clear(plain, 0, plain.Length); }
      } catch { throw new InvalidOperationException(Unavailable); }
    }

    /// <summary>Returns the layered protector; host-key access remains inside the open protection adapter.</summary>
    private byte[] LocalKey() {
      lock (Sync) using (var db = Open()) {
        var local = Meta(db, "domain_local_key");
        if (local == null) {
          using (var command = db.CreateCommand()) {
            command.CommandText = "SELECT COUNT(*) FROM credentials";
            if (Convert.ToInt64(command.ExecuteScalar()) != 0 || Meta(db, "domain_recovery_master") != null)
              throw new InvalidOperationException(Unavailable);
          }
          local = NativeDomainCrypto.Create(ProtectionDomain.Credentials);
          try { SetMeta(db, "domain_local_key", local); }
          catch {
            NativeDomainCrypto.Discard(ProtectionDomain.Credentials, local);
            throw;
          }
        }
        return local;
      }
    }

    /// <summary>Replaces recovery wraps using authenticated local custody without requiring the previous password.</summary>
    /// <param name="currentPassword">Ignored; retained for existing Host and test callers.</param>
    public void SetRecoveryPassword(SecureString newPassword, SecureString currentPassword = null, Action assertAuthorized = null) {
      if (newPassword == null || newPassword.Length == 0) throw new ArgumentException("恢复主密码不能为空", nameof(newPassword));
      lock (Sync) {
        assertAuthorized?.Invoke();
        var local = LocalKey();
        using (var db = Open()) using (var transaction = db.BeginTransaction())
        using (var state = ReadExistingState(db, transaction))
        using (var backup = PrepareConfigurationBackupKey(db, transaction)) {
          byte[] token = null;
          try {
            ConfigurationRuntimeBridge.RequireMasterPasswordChangeReady(db, transaction);
            if (state?.Local == null || SettingsService.RecoveryRequired && Meta(db, "domain_recovery_master") != null)
              throw new InvalidOperationException(Unavailable);
            var salt = RandomBytes(16);
            token = RecoveryKey(newPassword, salt);
            var wrapped = NativeDomainCrypto.WrapRecovery(local, token);
            SetMeta(db, "domain_recovery_salt", salt);
            SetMeta(db, "domain_recovery_master", wrapped);
            // One SQLite transaction updates both wrappers; cache authenticates the about-to-be-committed master epoch.
            SaveConfigurationBackupEnvelope(db, transaction, local, backup, newPassword);
            if (!SettingsService.RecoveryRequired) {
              var settings = ProtectedSettingsStore.ReadTransaction(db, transaction);
              try { ConfigurationRuntimeBridge.WriteAutomaticSettingsBackup(db, transaction, settings); }
              finally { HostDataProtection.Clear(settings); }
            }
            ConfigurationRuntimeBridge.MarkUnifiedBackupPending(db, transaction);
            assertAuthorized?.Invoke();
            transaction.Commit();
            ConfigurationRuntimeBridge.ScheduleUnifiedBackup();
          } catch { throw new InvalidOperationException(Unavailable); }
          finally {
            if (token != null) Array.Clear(token, 0, token.Length);
          }
        }
      }
    }

    /// <summary>Restores both local protection records without disclosing the host key to Core.</summary>
    public void Recover(SecureString password, Action assertAuthorized = null) {
      lock (Sync) using (var db = Open()) using (var transaction = db.BeginTransaction()) {
        byte[] token = null, restored = null;
        var committed = false;
        try {
          assertAuthorized?.Invoke();
          var salt = Meta(db, "domain_recovery_salt");
          var recovery = Meta(db, "domain_recovery_master");
          if (salt == null || recovery == null) throw new InvalidOperationException(Unavailable);
          token = RecoveryKey(password, salt);
          var local = restored = NativeDomainCrypto.Recover(recovery, token);
          // Verify one existing ciphertext before replacing the unlock record.
          using (var command = db.CreateCommand()) {
            command.Transaction = transaction;
            command.CommandText = "SELECT app_id,id,description,secret FROM credentials LIMIT 1";
            using (var reader = command.ExecuteReader()) if (reader.Read()) {
              var plain = NativeDomainCrypto.Transform(ProtectionDomain.Credentials, false, local,
                Aad(reader.GetString(0), reader.GetString(1), reader.GetString(2)), (byte[])reader[3]);
              Array.Clear(plain, 0, plain.Length);
            }
          }
          RestoreConfigurationBackupCache(db, transaction, local, password);
          SetMeta(db, "domain_local_key", local);
          assertAuthorized?.Invoke();
          transaction.Commit();
          committed = true;
        } catch { throw new InvalidOperationException(Unavailable); }
        finally {
          if (token != null) Array.Clear(token, 0, token.Length);
          if (!committed) NativeDomainCrypto.Discard(ProtectionDomain.Credentials, restored);
        }
      }
    }

    /// <summary>Exports the vault through both authenticated layers using a separate migration password.</summary>
    public int ExportPortable(string path, SecureString password) {
      byte[] payload = null, key = null;
      try {
        var items = ListAll();
        using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
          writer.Write(items.Count);
          foreach (var item in items) {
            WritePortableString(writer, item.AppId);
            WritePortableString(writer, item.Id);
            WritePortableString(writer, item.Description ?? "");
            WritePortableString(writer, Get(item.Id, item.AppId));
          }
          writer.Flush(); payload = stream.ToArray();
        }
        var salt = RandomBytes(16); key = RecoveryKey(password, salt);
        var encrypted = EncryptValue(key, payload, PortableAad);
        using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
          writer.Write(PortableMagic); writer.Write(PortableFormatVersion); writer.Write(salt);
          writer.Write(encrypted.Length); writer.Write(encrypted); writer.Flush();
          File.WriteAllBytes(path, stream.ToArray());
        }
        return items.Count;
      } catch { throw new InvalidOperationException(Unavailable); }
      finally {
        if (payload != null) Array.Clear(payload, 0, payload.Length);
        if (key != null) Array.Clear(key, 0, key.Length);
      }
    }

    /// <summary>Validates and prepares an import without changing the local vault.</summary>
    public CredentialImportPlan PreparePortableImport(string path, SecureString password) {
      byte[] package = null, payload = null, key = null, material = null;
      var items = new List<PortableCredential>();
      CredentialImportPlan plan = null;
      try {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length < PortableMagic.Length + 52 || file.Length > MaxPortableFileBytes)
          throw new InvalidOperationException();
        package = File.ReadAllBytes(path);
        byte[] salt, encrypted;
        using (var stream = new MemoryStream(package, false)) using (var reader = new BinaryReader(stream, Encoding.UTF8, true)) {
          if (!SameBytes(reader.ReadBytes(PortableMagic.Length), PortableMagic) || reader.ReadInt32() != PortableFormatVersion)
            throw new InvalidOperationException();
          salt = reader.ReadBytes(16);
          var encryptedLength = reader.ReadInt32();
          if (salt.Length != 16 || encryptedLength < 28 || encryptedLength != stream.Length - stream.Position)
            throw new InvalidOperationException();
          encrypted = reader.ReadBytes(encryptedLength);
        }
        key = RecoveryKey(password, salt); payload = DecryptValue(key, encrypted, PortableAad);
        using (var stream = new MemoryStream(payload, false)) using (var reader = new BinaryReader(stream, Encoding.UTF8, true)) {
          var count = reader.ReadInt32();
          if (count < 0 || count > 10000) throw new InvalidOperationException();
          var keys = new HashSet<Tuple<string, string>>();
          for (var i = 0; i < count; i++) {
            var item = new PortableCredential {
              AppId = ReadPortableString(reader, 800),
              Id = ReadPortableString(reader, 800),
              Description = ReadPortableString(reader, 1024 * 1024),
              Secret = ReadPortableString(reader, 4 * 1024 * 1024)
            };
            item.AppId = NormalizeAppId(item.AppId); ValidateId(item.Id);
            if (string.IsNullOrWhiteSpace(item.Secret) || !keys.Add(Tuple.Create(item.AppId, item.Id))) throw new InvalidOperationException();
            items.Add(item);
          }
          if (stream.Position != stream.Length) throw new InvalidOperationException();
        }
        lock (Sync) {
          material = LocalKey(); // Retain the existing first-use custody initialization path.
          using (var db = Open())
#pragma warning disable 618
          using (var transaction = db.BeginTransaction(true))
#pragma warning restore 618
          using (var state = ReadExistingState(db, transaction)) {
            if (state?.Local == null) throw new InvalidOperationException(Unavailable);
            plan = new CredentialImportPlan {
              DatabasePath = Path.GetFullPath(SqliteStore.DatabasePath),
              MetadataStamp = (byte[])state.Stamp.Clone()
            };
            foreach (var item in items) {
              plan.Entries.Add(new CredentialImportEntry {
                AppId = item.AppId, Id = item.Id, Description = item.Description,
                Encrypted = Encrypt(item.AppId, item.Id, item.Description, item.Secret, state.Local),
                Exists = ImportEntryExists(db, transaction, item.AppId, item.Id.Trim())
              });
            }
            transaction.Commit();
          }
        }
        return plan;
      } catch { plan?.Clear(); throw new InvalidOperationException(Unavailable); }
      finally {
        if (package != null) Array.Clear(package, 0, package.Length);
        if (payload != null) Array.Clear(payload, 0, payload.Length);
        if (key != null) Array.Clear(key, 0, key.Length);
        if (material != null) Array.Clear(material, 0, material.Length);
      }
    }

    internal sealed class ImportPreviewChangedException : InvalidOperationException {
      internal ImportPreviewChangedException() : base("The credential vault changed after the import preview. Reopen the import and review conflicts again.") { }
    }

    private static bool ImportEntryExists(SQLiteConnection db, SQLiteTransaction transaction, string appId, string id) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM credentials WHERE app_id=@app AND id=@id";
        command.Parameters.AddWithValue("@app", appId); command.Parameters.AddWithValue("@id", id);
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
      }
    }

    /// <summary>Revalidates the preview and custody in the same transaction as the entire import.</summary>
    public int CommitPortableImport(CredentialImportPlan plan, bool includeSelectedDuplicates) {
      if (plan == null) throw new ArgumentNullException(nameof(plan));
      try {
        var selected = plan.Entries.FindAll(item => !item.Exists || includeSelectedDuplicates && item.IsSelected);
        lock (Sync) using (var db = Open()) using (var transaction = db.BeginTransaction()) {
          using (var state = ReadExistingState(db, transaction)) {
            if (!string.Equals(Path.GetFullPath(SqliteStore.DatabasePath), plan.DatabasePath, StringComparison.OrdinalIgnoreCase) ||
                state?.Local == null || !SameBytes(state.Stamp, plan.MetadataStamp)) throw new ImportPreviewChangedException();
          }
          // A previewed new entry never gains implicit overwrite permission. Explicitly selected
          // duplicates retain the original UPSERT/last-writer-wins behavior, even if later deleted.
          foreach (var item in selected)
            if (!item.Exists && (ImportEntryExists(db, transaction, item.AppId, item.Id) ||
                ImportEntryExists(db, transaction, item.AppId, item.Id.Trim())))
              throw new ImportPreviewChangedException();
          foreach (var item in selected) using (var command = db.CreateCommand()) {
            command.Transaction = transaction;
            command.CommandText = item.Exists
              ? "INSERT INTO credentials(app_id,id,description,secret,created_at,updated_at) VALUES(@app_id,@id,@description,@secret,@now,@now) " +
                "ON CONFLICT(app_id,id) DO UPDATE SET description=excluded.description,secret=excluded.secret,updated_at=excluded.updated_at"
              : "INSERT INTO credentials(app_id,id,description,secret,created_at,updated_at) VALUES(@app_id,@id,@description,@secret,@now,@now)";
            command.Parameters.AddWithValue("@app_id", item.AppId);
            command.Parameters.AddWithValue("@id", item.Id);
            command.Parameters.AddWithValue("@description", item.Description);
            command.Parameters.Add("@secret", System.Data.DbType.Binary).Value = item.Encrypted;
            command.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (command.ExecuteNonQuery() != 1) throw new ImportPreviewChangedException();
          }
          transaction.Commit();
        }
        return selected.Count;
      } catch (ImportPreviewChangedException) { throw; }
      catch { throw new InvalidOperationException(Unavailable); }
    }

    /// <summary>Preprocesses a password openly; the adapter separates host and native uses of this root token.</summary>
    internal static byte[] RecoveryKey(SecureString password, byte[] salt) {
      if (password == null || password.Length == 0 || salt == null || salt.Length != 16)
        throw new InvalidOperationException(Unavailable);
      var pointer = IntPtr.Zero; byte[] bytes = null;
      try {
        pointer = Marshal.SecureStringToGlobalAllocUnicode(password);
        var chars = new char[password.Length];
        try {
          Marshal.Copy(pointer, chars, 0, chars.Length); bytes = Encoding.UTF8.GetBytes(chars);
        } finally { Array.Clear(chars, 0, chars.Length); }
        using (var kdf = new Rfc2898DeriveBytes(bytes, salt, RecoveryIterations, HashAlgorithmName.SHA256)) return kdf.GetBytes(32);
      } finally {
        if (bytes != null) Array.Clear(bytes, 0, bytes.Length);
        if (pointer != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(pointer);
      }
    }

    /// <summary>Encrypts a portable vault locally before requesting native outer protection.</summary>
    internal static byte[] EncryptValue(byte[] token, byte[] plain, byte[] aad) {
      return NativeDomainCrypto.Portable(true, token, aad, plain);
    }

    /// <summary>Authenticates both portable layers before parsing any entries.</summary>
    internal static byte[] DecryptValue(byte[] token, byte[] value, byte[] aad) {
      return NativeDomainCrypto.Portable(false, token, aad, value);
    }

    private static void WritePortableString(BinaryWriter writer, string value) {
      var bytes = Encoding.UTF8.GetBytes(value ?? "");
      writer.Write(bytes.Length); writer.Write(bytes);
    }

    private static string ReadPortableString(BinaryReader reader, int maxBytes) {
      var length = reader.ReadInt32();
      if (length < 0 || length > maxBytes || length > reader.BaseStream.Length - reader.BaseStream.Position)
        throw new InvalidOperationException();
      return Encoding.UTF8.GetString(reader.ReadBytes(length));
    }

    private static bool SameBytes(byte[] left, byte[] right) {
      if (left == null || right == null || left.Length != right.Length) return false;
      var difference = 0;
      for (var i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
      return difference == 0;
    }

    /// <summary>Preserves legacy tables atomically before creating an empty current-format vault.</summary>
    private static bool EnsureSchema() {
      Directory.CreateDirectory(Path.GetDirectoryName(SqliteStore.DatabasePath));
      using (var db = Open()) using (var transaction = db.BeginTransaction()) using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT name,type FROM sqlite_master WHERE name IN ('credentials','credential_meta')";
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader()) while (reader.Read()) tables.Add(reader.GetString(0), reader.GetString(1));
        if (tables.Count != 0 && (tables.Count != 2 || tables.Values.Any(value => value != "table")))
          throw new VaultMaintenanceException();
        var archived = false;
        if (tables.Count == 2) {
          command.CommandText = "SELECT value FROM credential_meta WHERE name='domain_format'";
          var storedFormat = command.ExecuteScalar();
          var format = storedFormat as byte[];
          if (SameBytes(format, new byte[] { 2 })) {
            // Existing current-format protection is never replaced during startup recovery.
            using (var state = ReadExistingState(db, transaction)) { }
            transaction.Commit();
            return false;
          }
          if (storedFormat != null && !SameBytes(format, new byte[] { 1 })) throw new VaultMaintenanceException();
          if (storedFormat == null) {
            command.CommandText = "SELECT COUNT(*) FROM credential_meta WHERE name NOT IN ('master_key_dpapi','recovery_salt','recovery_master')";
            if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new VaultMaintenanceException();
          }
          command.CommandText = "SELECT (SELECT COUNT(*) FROM credentials)+(SELECT COUNT(*) FROM credential_meta)";
          if (Convert.ToInt64(command.ExecuteScalar()) != 0) {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'credential*_legacy_archive*'";
            if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new VaultMaintenanceException();
            // Renaming preserves original columns, constraints and every stored byte before any migration.
            command.CommandText = "ALTER TABLE credentials RENAME TO credentials_legacy_archive;" +
              "ALTER TABLE credential_meta RENAME TO credential_meta_legacy_archive;";
            command.ExecuteNonQuery();
            archived = true;
          } else {
            command.CommandText = "DROP TABLE credentials; DROP TABLE credential_meta;";
            command.ExecuteNonQuery();
          }
        }
        command.CommandText = "CREATE TABLE credentials(" +
          "app_id TEXT NOT NULL,id TEXT NOT NULL,description TEXT NOT NULL,secret BLOB NOT NULL," +
          "created_at INTEGER NOT NULL,updated_at INTEGER NOT NULL,PRIMARY KEY(app_id,id));" +
          "CREATE TABLE credential_meta(name TEXT PRIMARY KEY,value BLOB NOT NULL);" +
          "INSERT INTO credential_meta(name,value) VALUES('domain_format',x'02');";
        command.ExecuteNonQuery();
        transaction.Commit();
        return archived;
      }
    }

    private static SQLiteConnection Open() {
      var db = new SQLiteConnection("Data Source=" + SqliteStore.DatabasePath + ";Version=3;Pooling=True;Journal Mode=WAL;");
      db.Open(); using (var command = db.CreateCommand()) { command.CommandText = "PRAGMA busy_timeout=5000"; command.ExecuteNonQuery(); }
      return db;
    }
    private static byte[] Meta(SQLiteConnection db, string name) { using (var c=db.CreateCommand()) { c.CommandText="SELECT value FROM credential_meta WHERE name=@name"; c.Parameters.AddWithValue("@name",name); return c.ExecuteScalar() as byte[]; } }
    private static void SetMeta(SQLiteConnection db,string name,byte[] value) { using(var c=db.CreateCommand()){c.CommandText="INSERT INTO credential_meta(name,value) VALUES(@name,@value) ON CONFLICT(name) DO UPDATE SET value=excluded.value";c.Parameters.AddWithValue("@name",name);c.Parameters.Add("@value",System.Data.DbType.Binary).Value=value;c.ExecuteNonQuery();} }
    /// <summary>Binds the native ciphertext to unambiguous credential metadata in a bounded context.</summary>
    private static byte[] Aad(string appId, string id, string description) {
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8, true)) {
        writer.Write("Fast.CredentialVault.Record.v6");
        writer.Write(appId ?? "");
        writer.Write(id ?? "");
        writer.Write(description ?? "");
        writer.Flush();
        using (var sha = SHA256.Create()) return sha.ComputeHash(stream.ToArray());
      }
    }
    private static byte[] RandomBytes(int count) { var bytes=new byte[count]; using(var rng=RandomNumberGenerator.Create()) rng.GetBytes(bytes); return bytes; }
    private static void ValidateId(string id) { if(string.IsNullOrWhiteSpace(id)||id.Trim().Length>200) throw new ArgumentException("id 不能为空且不能超过 200 个字符"); }
    internal static string NormalizeAppId(string appId) {
      appId = (appId ?? "").Trim();
      if (appId.Length > 200) throw new ArgumentException("appId 不能超过 200 个字符", nameof(appId));
      return FastContracts.FeatureIdentity.TryCanonical(appId, out var canonical) ? canonical : appId;
    }
  }

}
