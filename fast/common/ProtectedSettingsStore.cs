using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FastBroker;
using Newtonsoft.Json;

namespace fast {
  /// <summary>Stores configuration and its local authorization commitment atomically, entirely offline.</summary>
  internal static class ProtectedSettingsStore {
    internal const string SettingsKey = "settings:protected:v1";
    internal const string AuthorizationKey = "authorization:local:v1";
    internal const string SettingsProtectorKey = "protection:settings:local:v1";
    internal const string AuthorizationProtectorKey = "protection:authorization:local:v1";
    private static readonly byte[] SettingsContext = Encoding.UTF8.GetBytes("Fast.Settings.Document.v1");
    private static readonly byte[] AuthorizationContext = Encoding.UTF8.GetBytes("Fast.Authorization.Local.v1");

    /// <summary>Contains local protection metadata only; this record never grants a subscription.</summary>
    private sealed class LocalAuthorization {
      [JsonProperty(Required = Required.Always)]
      public int SchemaVersion { get; set; } = 1;
      [JsonProperty(Required = Required.Always)]
      public string State { get; set; } = "LocalOnly";
      [JsonProperty(Required = Required.Always)]
      public string AuthId { get; set; }
      [JsonProperty(Required = Required.Always)]
      public string ConfigurationHash { get; set; }
    }

    /// <summary>Returns authenticated configuration bytes; only an absent record returns null.</summary>
    internal static byte[] Read() {
      return SqliteStore.ProtectedTransaction((db, transaction) =>
        ReadProtected(name => SqliteStore.ReadProtectedBlob(db, transaction, name)));
    }
    internal static byte[] ReadTransaction(SQLiteConnection db, SQLiteTransaction transaction) =>
      ReadProtected(name => SqliteStore.ReadProtectedBlob(db, transaction, name));

    /// <summary>Opens only authenticated settings ciphertext for an explicit paid recovery with a separate new commitment.</summary>
    internal static byte[] ReadPaidRecoverySettings(SQLiteConnection db, SQLiteTransaction transaction) {
      var cipher = LicenseRuntime.ReadExistingBlob(db, transaction, SettingsKey, 65 * 1024 * 1024);
      var protector = LicenseRuntime.ReadExistingBlob(db, transaction, SettingsProtectorKey, 8500);
      if (cipher == null && protector == null) return Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(SettingsModel.CreateDefaults()));
      if (cipher == null || protector == null) throw new InvalidDataException("RecoverySettingsUnavailable");
      return NativeDomainCrypto.Transform(ProtectionDomain.Settings, false, protector, SettingsContext, cipher);
    }

    /// <summary>Reads the normal database without invoking SqliteStore initialization or issuing writes.</summary>
    internal static byte[] ReadNormalDatabase() {
      var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      var path = Path.Combine(local, "FastGoTo", "FastGoTo.db");
      var options = new SQLiteConnectionStringBuilder { DataSource = path, ReadOnly = true, FailIfMissing = true, Pooling = false };
      using (var db = new SQLiteConnection(options.ToString())) {
        db.Open();
        using (var transaction = db.BeginTransaction())
          return ReadProtected(name => ReadOnlyBlob(db, transaction, name));
      }
    }

    /// <summary>Reads and validates one protected BLOB from a read-only SQLite connection.</summary>
    private static byte[] ReadOnlyBlob(SQLiteConnection db, SQLiteTransaction transaction, string name) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT k.type,k.expires_at,s.value FROM store_strings s LEFT JOIN store_keys k ON k.name=s.name WHERE s.name=@name";
        command.Parameters.AddWithValue("@name", name);
        using (var reader = command.ExecuteReader()) if (reader.Read()) {
          if (reader.IsDBNull(0) || reader.GetString(0) != "string" || !reader.IsDBNull(1) ||
              !(reader[2] is byte[] bytes) || bytes.Length > 65 * 1024 * 1024)
            throw new InvalidDataException("ProtectedRecordInvalid");
          return bytes;
        }
        command.CommandText = "SELECT COUNT(*) FROM store_keys WHERE name=@name";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidDataException("ProtectedRecordInvalid");
        return null;
      }
    }

    /// <summary>Authenticates configuration and authorization with one caller-owned record reader.</summary>
    internal static byte[] ReadProtected(Func<string, byte[]> read) {
      var cipher = read(SettingsKey);
      if (cipher == null) {
        if (read(SettingsProtectorKey) != null || read(AuthorizationProtectorKey) != null || read(AuthorizationKey) != null)
          throw new InvalidDataException("ConfigurationUnavailable");
        return null;
      }
      var local = read(SettingsProtectorKey);
      var plain = NativeDomainCrypto.Transform(ProtectionDomain.Settings, false, local, SettingsContext, cipher);
      try {
        var authorization = ReadAuthorization(read);
        if (!SameHash(authorization.ConfigurationHash, Hash(cipher))) throw new InvalidDataException("ConfigurationUnavailable");
        return plain;
      } catch {
        Array.Clear(plain, 0, plain.Length);
        throw;
      }
    }

    /// <summary>Commits one fully encrypted configuration and its matching encrypted local commitment.</summary>
    internal static void Write(byte[] plain, Action<SQLiteConnection, SQLiteTransaction> beforeWrite = null,
      bool allowReconfiguration = false, Action<SQLiteConnection, SQLiteTransaction> afterWrite = null) {
      if (plain == null || plain.Length == 0 || plain.Length > HostDataProtection.MaxPlaintext)
        throw new InvalidDataException("ConfigurationUnavailable");
      var created = new List<Tuple<ProtectionDomain, byte[]>>();
      var committed = false;
      try {
        SqliteStore.ProtectedTransaction((db, transaction) => {
          beforeWrite?.Invoke(db, transaction);
          var names = new[] { SettingsKey, AuthorizationKey, SettingsProtectorKey, AuthorizationProtectorKey };
          var previous = new byte[names.Length][];
          for (var i = 0; i < names.Length; i++) previous[i] = SqliteStore.ReadProtectedBlob(db, transaction, names[i]);
          var hasPrevious = Array.Exists(previous, value => value != null);
          var archived = false;
          Action archive = () => {
            if (hasPrevious && !archived) {
              ArchivePrevious(db, transaction, previous);
              archived = true;
            }
          };
          var settingsLocal = previous[2];
          var authLocal = previous[3];
          LocalAuthorization authorization = null;
          if (hasPrevious) {
            try {
              var existing = ReadProtected(name => previous[Array.IndexOf(names, name)]);
              if (existing == null) throw new InvalidDataException("ConfigurationUnavailable");
              Array.Clear(existing, 0, existing.Length);
              authorization = ReadAuthorization(name => previous[Array.IndexOf(names, name)]);
            } catch (Exception error) when (allowReconfiguration && !(error is CoreRequestException) &&
                (error is InvalidDataException || error is InvalidOperationException || error is JsonException)) {
              archive();
              settingsLocal = null;
              authLocal = null;
            }
          }
          if (allowReconfiguration) archive();
          if (authorization == null) authorization = CreateLocalAuthorization();
          var cipher = SettingsService.MeasureCommit("protect-settings", () =>
            EncryptOrReconfigure(ProtectionDomain.Settings, ref settingsLocal, SettingsContext, plain, created,
              allowReconfiguration, archive));

          authorization.ConfigurationHash = Convert.ToBase64String(Hash(cipher));
          var authPlain = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(authorization));
          byte[] authCipher;
          try {
            authCipher = SettingsService.MeasureCommit("protect-authorization", () =>
              EncryptOrReconfigure(ProtectionDomain.Authorization, ref authLocal, AuthorizationContext, authPlain, created,
                allowReconfiguration, archive));
          }
          finally { Array.Clear(authPlain, 0, authPlain.Length); }

          LicenseRuntime.ChangeConfiguration(db, transaction, cipher);

          SettingsService.MeasureCommit("write-records", () => {
            SqliteStore.WriteProtectedBlob(db, transaction, SettingsProtectorKey, settingsLocal);
            SqliteStore.WriteProtectedBlob(db, transaction, AuthorizationProtectorKey, authLocal);
            SqliteStore.WriteProtectedBlob(db, transaction, SettingsKey, cipher);
            SqliteStore.WriteProtectedBlob(db, transaction, AuthorizationKey, authCipher);
          });

          var written = SqliteStore.ReadProtectedBlob(db, transaction, SettingsKey);
          var accepted = SettingsService.MeasureCommit("readback-settings", () =>
            NativeDomainCrypto.Transform(ProtectionDomain.Settings, false,
              SqliteStore.ReadProtectedBlob(db, transaction, SettingsProtectorKey), SettingsContext, written));
          try {
            SettingsService.MeasureCommit("readback-authorization", () => {
              if (!SameBytes(plain, accepted) || !SameHash(ReadAuthorization(db, transaction).ConfigurationHash, Hash(written)))
                throw new InvalidDataException("ConfigurationUnavailable");
            });
          } finally { Array.Clear(accepted, 0, accepted.Length); }
          ConfigurationRuntimeBridge.WriteAutomaticSettingsBackup(db, transaction, plain);
          ConfigurationRuntimeBridge.MarkMainSettingsBackupPending(db, transaction, plain);
          afterWrite?.Invoke(db, transaction);
          return true;
        });
        committed = true;
        ConfigurationRuntimeBridge.ScheduleUnifiedBackup();
      } finally {
        if (!committed) foreach (var item in created) NativeDomainCrypto.Discard(item.Item1, item.Item2);
      }
    }

    /// <summary>Preserves the exact prior opaque records before an explicit replacement.</summary>
    private static void ArchivePrevious(SQLiteConnection db, SQLiteTransaction transaction, byte[][] previous) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "CREATE TABLE IF NOT EXISTS settings_reconfiguration_archive (" +
          "id INTEGER PRIMARY KEY, settings BLOB, authorization BLOB, settings_protector BLOB, authorization_protector BLOB)";
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM settings_reconfiguration_archive";
        if (Convert.ToInt64(command.ExecuteScalar()) >= 16) throw new InvalidDataException("ConfigurationArchiveFull");
        command.CommandText = "INSERT INTO settings_reconfiguration_archive " +
          "(settings, authorization, settings_protector, authorization_protector) VALUES (@s,@a,@sp,@ap)";
        var parameters = new[] { "@s", "@a", "@sp", "@ap" };
        for (var i = 0; i < parameters.Length; i++)
          command.Parameters.Add(parameters[i], System.Data.DbType.Binary).Value = (object)previous[i] ?? DBNull.Value;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT settings, authorization, settings_protector, authorization_protector " +
          "FROM settings_reconfiguration_archive WHERE id=last_insert_rowid()";
        using (var reader = command.ExecuteReader()) {
          if (!reader.Read()) throw new InvalidDataException("ConfigurationArchiveInvalid");
          for (var i = 0; i < previous.Length; i++) {
            if (previous[i] == null ? !reader.IsDBNull(i) : !(reader[i] is byte[] value) || !SameBytes(previous[i], value))
              throw new InvalidDataException("ConfigurationArchiveInvalid");
          }
        }
      }
    }

    /// <summary>Reuses a working protector or replaces it only after explicit archival.</summary>
    private static byte[] EncryptOrReconfigure(ProtectionDomain domain, ref byte[] local, byte[] context, byte[] plain,
      List<Tuple<ProtectionDomain, byte[]>> created, bool allowReconfiguration, Action archive) {
      if (local != null) {
        try { return NativeDomainCrypto.Transform(domain, true, local, context, plain); }
        catch (CoreRequestException) { throw; }
        catch (InvalidOperationException) when (allowReconfiguration) { archive(); }
      }
      local = NativeDomainCrypto.Create(domain);
      created.Add(Tuple.Create(domain, local));
      return NativeDomainCrypto.Transform(domain, true, local, context, plain);
    }

    /// <summary>Authenticates the local-only envelope and rejects unsupported or malformed state.</summary>
    private static LocalAuthorization ReadAuthorization(SQLiteConnection db, SQLiteTransaction transaction) {
      return ReadAuthorization(name => SqliteStore.ReadProtectedBlob(db, transaction, name));
    }

    /// <summary>Authenticates authorization through the supplied transaction-bound record reader.</summary>
    private static LocalAuthorization ReadAuthorization(Func<string, byte[]> read) {
      var local = read(AuthorizationProtectorKey);
      var cipher = read(AuthorizationKey);
      var plain = NativeDomainCrypto.Transform(ProtectionDomain.Authorization, false, local, AuthorizationContext, cipher);
      try {
        var value = JsonConvert.DeserializeObject<LocalAuthorization>(Encoding.UTF8.GetString(plain),
          new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 8 });
        if (value == null || value.SchemaVersion != 1 || value.State != "LocalOnly" ||
            string.IsNullOrEmpty(value.AuthId) || Convert.FromBase64String(value.AuthId).Length != 32 ||
            string.IsNullOrEmpty(value.ConfigurationHash) || Convert.FromBase64String(value.ConfigurationHash).Length != 32)
          throw new InvalidDataException("AuthorizationUnavailable");
        return value;
      } catch (FormatException) { throw new InvalidDataException("AuthorizationUnavailable"); }
      finally { Array.Clear(plain, 0, plain.Length); }
    }

    /// <summary>Generates an independent opaque identifier without issuing an authorization grant.</summary>
    private static LocalAuthorization CreateLocalAuthorization() {
      var id = new byte[32];
      using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(id);
      try { return new LocalAuthorization { AuthId = Convert.ToBase64String(id) }; }
      finally { Array.Clear(id, 0, id.Length); }
    }

    /// <summary>Hashes the complete versioned native ciphertext without interpreting its envelope.</summary>
    private static byte[] Hash(byte[] cipher) {
      using (var sha = SHA256.Create()) return sha.ComputeHash(cipher);
    }

    /// <summary>Compares the saved commitment without exposing comparison values.</summary>
    private static bool SameHash(string saved, byte[] actual) {
      try { return SameBytes(Convert.FromBase64String(saved ?? ""), actual); }
      catch (FormatException) { return false; }
    }

    /// <summary>Compares equal-sized buffers without an early exit on differing bytes.</summary>
    private static bool SameBytes(byte[] left, byte[] right) {
      if (left == null || right == null || left.Length != right.Length) return false;
      var difference = 0;
      for (var i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
      return difference == 0;
    }
  }
}
