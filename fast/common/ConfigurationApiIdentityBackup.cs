using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  // Native Host only. Never expose these methods through an HTTP or JavaScript bridge.
  internal static partial class ConfigurationRuntimeBridge {
    private const string ApiIdentityStorage = "api:ca-identity:v1";
    private static readonly byte[] ApiIdentityEntropy = Encoding.UTF8.GetBytes("Fast.Host.ApiIdentity.v1");
    private const string ApiPreparationStorage = "api:tls-preparation:v1";
    private static readonly byte[] ApiPreparationEntropy = Encoding.UTF8.GetBytes("Fast.Host.ApiTlsPreparation.v1");

    /// <summary>Distinguishes interrupted first-use preparation from an intentional disable.</summary>
    private static void WriteApiPreparation(SQLiteConnection db, SQLiteTransaction tx, string fingerprint, bool pending) {
      byte[] plain = null, sealedBytes = null;
      try {
        Require(fingerprint != null && IsHash(fingerprint.ToLowerInvariant()), "API_TLS_PREPARATION_INVALID");
        plain = Encoding.ASCII.GetBytes((pending ? "1:" : "0:") + fingerprint);
        sealedBytes = ProtectedData.Protect(plain, ApiPreparationEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, tx, ApiPreparationStorage, sealedBytes);
      } finally { HostDataProtection.Clear(plain); HostDataProtection.Clear(sealedBytes); }
    }

    /// <summary>Reads only a protected, identity-bound first-use intent, never inferring it from disabled trust.</summary>
    internal static bool IsApiPreparationPending(string fingerprint) {
      lock (Gate) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
        return ReadApiPreparationPending(db, tx, fingerprint);
    }

    /// <summary>Rejects an unreadable or unrelated preparation receipt instead of recreating authority.</summary>
    private static bool ReadApiPreparationPending(SQLiteConnection db, SQLiteTransaction tx, string fingerprint) {
      byte[] bytes = null, plain = null;
      try {
        bytes = SqliteStore.ReadProtectedBlob(db, tx, ApiPreparationStorage);
        var journal = ReadCaReplacement(db, tx);
        if (bytes == null) { Require(journal == null, "API_CA_REPLACEMENT_INVALID"); return false; }
        Require(bytes.Length <= 65536, "API_TLS_PREPARATION_INVALID");
        plain = ProtectedData.Unprotect(bytes, ApiPreparationEntropy, DataProtectionScope.CurrentUser);
        var value = Encoding.ASCII.GetString(plain);
        if (value == "R:" + fingerprint) {
          var phase = (string)journal?["phase"];
          var previous = phase == "oldDisabled" || phase == "oldVerify";
          Require(journal != null && (previous || phase == "newDisabled" || phase == "newVerify") &&
            (string)journal[previous ? "old" : "next"] == fingerprint, "API_CA_REPLACEMENT_INVALID");
          return false;
        }
        if (journal != null) {
          var phase = (string)journal["phase"];
          var old = phase == "oldStopped";
          Require((phase == "ready" || phase == "stopped" || old) &&
            (string)journal[old ? "old" : "next"] == fingerprint && value == "0:" + fingerprint, "API_CA_REPLACEMENT_INVALID");
          return false;
        }
        Require(value == "0:" + fingerprint || value == "1:" + fingerprint, "API_TLS_PREPARATION_INVALID");
        return value[0] == '1';
      } finally { HostDataProtection.Clear(bytes); HostDataProtection.Clear(plain); }
    }

    /// <summary>Completes the first-use intent atomically with enable or an explicit native trust change.</summary>
    private static void CompleteApiPreparation(SQLiteConnection db, SQLiteTransaction tx, string fingerprint) {
      if (ReadApiPreparationPending(db, tx, fingerprint)) WriteApiPreparation(db, tx, fingerprint, false);
    }

    /// <summary>Bounds the portable payload and proves that the supplied CA certificate owns its RSA key.</summary>
    private static void ValidateApiIdentity(JObject identity) {
      Require(identity != null, "API_IDENTITY_INVALID");
      Shape(identity, "format", "fingerprint", "pfx");
      Require(identity["format"]?.Type == JTokenType.Integer && (int)identity["format"] == 1, "API_IDENTITY_INVALID");
      var fingerprint = Text(identity, "fingerprint", 64);
      Require(fingerprint.Length == 64 && fingerprint.All(c => c >= '0' && c <= '9' || c >= 'A' && c <= 'F'), "API_IDENTITY_INVALID");
      byte[] pfx = null, challenge = null, signature = null;
      try {
        pfx = Convert.FromBase64String(Text(identity, "pfx", 256 * 1024));
        Require(pfx.Length > 0 && pfx.Length <= 192 * 1024, "API_IDENTITY_INVALID");
        // Ephemeral import must not persist a plaintext private key in the Windows key store.
        using (var certificate = new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.EphemeralKeySet)) {
          Require(certificate.HasPrivateKey && certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
            certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow, "API_IDENTITY_INVALID");
          var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault();
          var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault();
          Require(constraints != null && constraints.CertificateAuthority && usage != null &&
            (usage.KeyUsages & X509KeyUsageFlags.KeyCertSign) != 0, "API_IDENTITY_INVALID");
          using (var sha = SHA256.Create())
            Require(BitConverter.ToString(sha.ComputeHash(certificate.RawData)).Replace("-", "") == fingerprint, "API_IDENTITY_INVALID");
          using (var privateKey = certificate.GetRSAPrivateKey()) using (var publicKey = certificate.GetRSAPublicKey()) {
            Require(privateKey != null && publicKey != null && publicKey.KeySize >= 2048, "API_IDENTITY_INVALID");
            challenge = new byte[32]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(challenge);
            signature = privateKey.SignData(challenge, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Require(publicKey.VerifyData(challenge, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "API_IDENTITY_INVALID");
          }
        }
      } catch (FormatException) { throw new InvalidDataException("API_IDENTITY_INVALID"); }
      finally { HostDataProtection.Clear(pfx); HostDataProtection.Clear(challenge); HostDataProtection.Clear(signature); }
    }

    private static JObject ReadApiIdentity(SQLiteConnection db, SQLiteTransaction tx) {
      byte[] sealedBytes = null, plain = null;
      try {
        sealedBytes = SqliteStore.ReadProtectedBlob(db, tx, ApiIdentityStorage);
        if (sealedBytes == null) return null;
        Require(sealedBytes.Length <= 512 * 1024, "API_IDENTITY_INVALID");
        // An unreadable identity is an error, not absence; never silently regenerate a CA.
        plain = ProtectedData.Unprotect(sealedBytes, ApiIdentityEntropy, DataProtectionScope.CurrentUser);
        var identity = Parse(new UTF8Encoding(false, true).GetString(plain), 300 * 1024);
        ValidateApiIdentity(identity);
        return identity;
      } finally { HostDataProtection.Clear(sealedBytes); HostDataProtection.Clear(plain); }
    }

    /// <summary>Native-only transient export to the certificate issuer, never to UI/runtime/API.</summary>
    /// <remarks>Caller must remove the PFX field after importing with EphemeralKeySet.</remarks>
    internal static JObject ReadApiIdentityForNativeIssuer() {
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock())
      using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
        return ReadApiIdentity(db, tx);
    }

    private static void WriteApiIdentity(SQLiteConnection db, SQLiteTransaction tx, JObject identity) {
      byte[] plain = null, sealedBytes = null;
      try {
        ValidateApiIdentity(identity);
        plain = Encoding.UTF8.GetBytes(identity.ToString(Formatting.None));
        sealedBytes = ProtectedData.Protect(plain, ApiIdentityEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, tx, ApiIdentityStorage, sealedBytes);
        var readback = ReadApiIdentity(db, tx);
        try { Require(JToken.DeepEquals(readback, identity), "API_IDENTITY_STORAGE_FAILED"); }
        finally { readback?.Remove("pfx"); }
        MarkUniqueUnifiedBackupPending(db, tx);
      } finally { HostDataProtection.Clear(plain); HostDataProtection.Clear(sealedBytes); }
    }

    /// <summary>Commits an initial CA identity then verifies an independent encrypted backup immediately.</summary>
    /// <remarks>Publication failure leaves the identity intact for retry; caller must not report it protected.</remarks>
    internal static void CommitNewApiIdentity(JObject identity, ApiIdentityHistoryLease history, Action validate) {
      ValidateApiIdentity(identity);
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
        RequireUnifiedBackupReady();
        Require(history != null && validate != null, "API_TLS_HISTORY_UNVERIFIABLE");
        SqliteStore.ProtectedTransaction((db, tx) => {
          // Even unreadable local records or changed backup custody block implicit replacement.
          validate(); history.Revalidate();
          var configured = ReadBackupDirectory(db, tx);
          Require(configured.Path == history.Directory.Path && configured.Identity == history.Directory.Identity &&
            configured.Owner == history.Owner, "API_TLS_HISTORY_CHANGED");
          Require(!HasPendingPublication(db, tx), "API_TLS_HISTORY_CHANGED");
          Require(SqliteStore.ReadProtectedBlob(db, tx, ApiIdentityStorage) == null &&
            SqliteStore.ReadProtectedBlob(db, tx, ApiTlsTrustStorage) == null, "API_IDENTITY_EXISTS");
          WriteApiIdentity(db, tx, identity);
          WriteApiPreparation(db, tx, (string)identity["fingerprint"], true);
          validate(); history.Revalidate();
          return true;
        });
        // A change overlapping commit retains the identity but must not reach listener enable.
        validate(); history.Revalidate();
        history.CompleteProof();
      }
      PublishUnifiedBackupNow();
    }

    /// <summary>Pins and authenticates the complete bounded backup inventory before first identity creation.</summary>
    /// <remarks>The native issuer holds admission before Gate; supported publishers share the existing vault lease.</remarks>
    internal static ApiIdentityHistoryLease ProveFreshApiIdentityHistory(Action validate) {
      return ProveApiIdentityHistory(validate, true);
    }

    /// <summary>Recovers only the newest completely authenticated identity under the same native launch scope.</summary>
    internal static bool RecoverApiIdentityAutomatic(Action validate, Action<Action> guardedChange) {
      using (var history = ProveApiIdentityHistory(validate, false)) {
        if (!history.HasIdentityHistory) return false;
        Require(history.LatestFingerprint != null, "API_TLS_HISTORY_RECOVERY_REQUIRED");
        return RestoreApiIdentity(history.LatestBackup, null, history.LatestFingerprint,
          fingerprint => validate(), guardedChange, history);
      }
    }

    /// <summary>Restores missing trust for the same healthy CA without replacing any existing identity or trust record.</summary>
    internal static bool RecoverApiTrustAutomatic(string fingerprint, Action validate, Action<Action> guardedChange) {
      using (var history = ProveApiIdentityHistory(validate, false, fingerprint)) {
        Require(history.LatestFingerprint == fingerprint, "API_TLS_HISTORY_RECOVERY_REQUIRED");
        JObject payload = null;
        try {
          payload = ReadUnifiedBackupFile(history.LatestBackup, null);
          Require(payload != null, "BACKUP_UNLOCK_REQUIRED");
          var trust = payload["apiTlsState"] as JObject;
          if (trust == null) return false;
          guardedChange(() => {
            lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
              SqliteStore.ProtectedTransaction((db, tx) => {
                validate(); history.Revalidate();
                var identity = ReadApiIdentity(db, tx);
                try { Require((string)identity?["fingerprint"] == fingerprint, "API_IDENTITY_MISMATCH"); }
                finally { identity?.Remove("pfx"); }
                Require(ReadApiTlsTrust(db, tx) == null, "API_TLS_TRUST_CONFLICT");
                WriteApiTlsTrust(db, tx, ResolveAutomaticApiTrust(null, trust, fingerprint));
                validate(); history.Revalidate();
                return true;
              });
              validate(); history.Revalidate(); history.CompleteProof();
            }
            PublishUnifiedBackupNow();
          });
          return true;
        } finally {
          (payload?["apiIdentity"] as JObject)?.Remove("pfx");
          (payload?["secrets"] as JArray)?.Clear();
        }
      }
    }

    /// <summary>Retains denial from either authenticated source; recovery never revives a disabled or revoked CA.</summary>
    private static JObject ResolveAutomaticApiTrust(JObject local, JObject backup, string fingerprint) {
      if (local != null) { ValidateApiTlsTrust(local); Require((string)local["fingerprint"] == fingerprint, "API_TLS_TRUST_CONFLICT"); }
      if (backup != null) { ValidateApiTlsTrust(backup); Require((string)backup["fingerprint"] == fingerprint, "API_TLS_TRUST_CONFLICT"); }
      var revoked = local != null && (bool)local["revoked"] || backup != null && (bool)backup["revoked"];
      var enabled = !revoked && backup != null && (bool)backup["enabled"] && (local == null || (bool)local["enabled"]);
      if (enabled && local != null) Require((string)local["address"] == (string)backup["address"], "API_TLS_TRUST_CONFLICT");
      return new JObject { ["version"] = 2, ["fingerprint"] = fingerprint,
        ["revoked"] = revoked, ["enabled"] = enabled, ["address"] = enabled ? (string)backup["address"] : "" };
    }

    /// <summary>Authenticates all history before deciding between a fresh identity and recovery.</summary>
    private static ApiIdentityHistoryLease ProveApiIdentityHistory(Action validate, bool requireFresh, string existingFingerprint = null) {
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
        Require(validate != null, "API_TLS_NATIVE_ACTION_REQUIRED");
        validate(); RequireUnifiedBackupReady();
        BackupDirectory configured;
        var recorded = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db)) {
          var existing = ReadApiIdentity(db, tx);
          try { Require(existingFingerprint == null ? existing == null : (string)existing?["fingerprint"] == existingFingerprint, "API_IDENTITY_EXISTS"); }
          finally { existing?.Remove("pfx"); }
          Require(!requireFresh || SqliteStore.ReadProtectedBlob(db, tx, ApiTlsTrustStorage) == null &&
            SqliteStore.ReadProtectedBlob(db, tx, ApiPreparationStorage) == null, "API_IDENTITY_EXISTS");
          configured = ReadBackupDirectory(db, tx);
          Require(HasTable(db, tx, "config_backup_files") && HasTable(db, tx, "config_backup_publication"), "API_TLS_HISTORY_UNVERIFIABLE");
          Require(!HasPendingPublication(db, tx), "BACKUP_STATE_CHANGED");
          using (var command = db.CreateCommand()) {
            command.Transaction = tx;
            command.CommandText = "SELECT owner_id,name,sha256 FROM config_backup_files LIMIT 129";
            using (var reader = command.ExecuteReader()) while (reader.Read()) {
              Require(recorded.Count < 128 && reader.GetString(0) == configured.Owner, "API_TLS_HISTORY_UNVERIFIABLE");
              recorded.Add(reader.GetString(1), reader.GetString(2));
            }
          }
        }
        Require(configured.Path != null && configured.Identity != null && Uuid(configured.Owner), "BACKUP_NOT_CONFIGURED");
        var history = new ApiIdentityHistoryLease(configured.Path, configured.Identity, configured.Owner, validate);
        try {
          Require(recorded.Keys.All(name => history.Names.Contains(name, StringComparer.Ordinal)), "API_TLS_HISTORY_UNVERIFIABLE");
          long bytes = 0;
          var prefix = "fastgoto-config-v2-" + configured.Owner + "-";
          foreach (var name in history.Names) {
            validate();
            Require(name.StartsWith(prefix, StringComparison.Ordinal), "API_TLS_HISTORY_UNVERIFIABLE");
            var file = new ConfigurationBackupFiles.FileLease(history.Directory, name, false);
            history.Files.Add(file);
            Require(!recorded.TryGetValue(name, out var expectedHash) || expectedHash == file.Hash, "API_TLS_HISTORY_UNVERIFIABLE");
            bytes += file.Bytes.Length;
            Require(bytes <= 64L * 1024 * 1024, "API_TLS_HISTORY_LIMIT");
            JObject payload = null;
            try {
              var backupId = name.Substring(prefix.Length, name.Length - prefix.Length - ".fgbackup".Length);
              Require(Uuid(backupId), "API_TLS_HISTORY_UNVERIFIABLE");
              VerifyOwnedBackup(file.Bytes, configured.Owner, backupId);
              payload = ReadUnifiedBackupFile(file.Bytes, null);
              Require(payload != null, "BACKUP_UNLOCK_REQUIRED");
              history.ObserveSnapshot(file.Bytes, payload);
              if (requireFresh) Require(!history.HasIdentityHistory && !(payload["apiTlsState"] is JObject), "API_TLS_HISTORY_RECOVERY_REQUIRED");
            } finally {
              (payload?["apiIdentity"] as JObject)?.Remove("pfx");
              (payload?["secrets"] as JArray)?.Clear();
            }
          }
          history.Revalidate();
          return history;
        } catch (BridgeException error) when (error.Code.StartsWith("API_TLS_HISTORY_", StringComparison.Ordinal) || error.Code == "BACKUP_UNLOCK_REQUIRED") {
          history.Dispose();
          throw;
        } catch {
          history.Dispose();
          throw new BridgeException("API_TLS_HISTORY_UNVERIFIABLE");
        }
      }
    }

    /// <summary>Rejects added, removed, replaced, locked or unauthenticatable historical snapshots.</summary>
    internal sealed class ApiIdentityHistoryLease : IDisposable {
      internal readonly ConfigurationBackupFiles.DirectoryLease Directory;
      internal readonly List<ConfigurationBackupFiles.FileLease> Files = new List<ConfigurationBackupFiles.FileLease>();
      internal readonly string[] Names;
      internal readonly string Owner;
      private readonly Action validate;
      private ConfigurationBackupFiles.DirectoryChangeLease changes;
      internal bool HasIdentityHistory;
      internal string LatestFingerprint;
      internal byte[] LatestBackup;
      private long latestCreated = -1;
      private JToken latestTrust;

      /// <summary>Orders authenticated snapshots without allowing an older identity to hide a newer removal or conflict.</summary>
      internal void ObserveSnapshot(byte[] bytes, JObject payload) {
        var identity = payload["apiIdentity"] as JObject;
        HasIdentityHistory |= identity != null;
        long created;
        using (var reader = new BinaryReader(new MemoryStream(bytes, false))) {
          reader.ReadBytes(8); reader.ReadInt32(); reader.ReadInt32(); reader.ReadBytes(16); reader.ReadBytes(16);
          var wrapped = reader.ReadInt32(); reader.ReadBytes(wrapped); reader.ReadBytes(16); reader.ReadBytes(16);
          created = reader.ReadInt64();
        }
        if (created < latestCreated) return;
        var fingerprint = (string)identity?["fingerprint"];
        var trust = payload["apiTlsState"] ?? JValue.CreateNull();
        if (created == latestCreated) {
          Require(fingerprint == LatestFingerprint && JToken.DeepEquals(trust, latestTrust), "API_TLS_HISTORY_RECOVERY_REQUIRED");
          return;
        }
        latestCreated = created; LatestFingerprint = fingerprint; LatestBackup = bytes;
        latestTrust = trust.DeepClone();
      }

      /// <summary>Retains the configured owner and exact directory identity for the whole first-use proof.</summary>
      internal ApiIdentityHistoryLease(string path, string identity, string owner, Action validate) {
        this.validate = validate;
        Owner = owner;
        Directory = new ConfigurationBackupFiles.DirectoryLease(path, identity);
        try {
          changes = new ConfigurationBackupFiles.DirectoryChangeLease(Directory);
          Names = Inventory();
          changes.RequireUnchanged();
        } catch { changes?.Dispose(); Directory.Dispose(); throw; }
      }

      /// <summary>Bounds first-use work rather than silently trusting an incomplete history scan.</summary>
      private string[] Inventory() {
        validate(); Directory.Revalidate();
        // shortcut: automatic first creation supports 128 files/64 MiB; larger stores need an authenticated history index.
        var names = System.IO.Directory.EnumerateFiles(Directory.Path, "*.fgbackup")
          .Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal).Take(129).ToArray();
        Require(names.Length <= 128, "API_TLS_HISTORY_LIMIT");
        return names;
      }

      /// <summary>Keeps the proof valid until the initial protected transaction commits.</summary>
      internal void Revalidate() {
        changes.RequireUnchanged();
        Require(Names.SequenceEqual(Inventory(), StringComparer.Ordinal), "API_TLS_HISTORY_CHANGED");
        foreach (var file in Files) { validate(); file.Revalidate(); }
        changes.RequireUnchanged();
      }

      /// <summary>Ends history observation after durable identity commit, before our own backup publication.</summary>
      internal void CompleteProof() {
        // The clean pre-write check orders overlapping external imports; the committed identity prevents regeneration afterward.
        changes.RequireUnchanged();
        changes.Dispose();
        // Publication may rotate old snapshots; no historical file handle may block that authorized rotation.
        foreach (var file in Files) file.Dispose();
        Files.Clear(); LatestBackup = null;
      }

      /// <summary>Releases held files and clears their private ciphertext buffers.</summary>
      public void Dispose() {
        changes?.Dispose();
        foreach (var file in Files) file.Dispose();
        Files.Clear(); Directory.Dispose();
      }
    }

    /// <summary>Retries publication without generating, replacing or exporting any identity.</summary>
    internal static void RetryApiIdentityBackup() {
      lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
        RequireUnifiedBackupReady();
        SqliteStore.ProtectedTransaction((db, tx) => {
          var identity = ReadApiIdentity(db, tx);
          try { Require(identity != null, "API_IDENTITY_MISSING"); }
          finally { identity?.Remove("pfx"); }
          MarkUniqueUnifiedBackupPending(db, tx);
          return true;
        });
      }
      PublishUnifiedBackupNow();
    }

    /// <summary>Selects the latest authenticated identity snapshot, including revoked/disabled state.
    /// Corrupt files are skipped; valid revoked snapshots are never skipped in favour of an active one.</summary>
    internal static bool RestoreLatestApiIdentity(SecureString password, Action<string> authorizeRecovery,
        out int skippedFiles, Action<Action> guardedChange) {
      skippedFiles = 0;
      byte[] selected = null;
      JObject selectedState = null;
      long latest = -1;
      string fingerprint = null;
      bool needsPassword = false;
      try {
        BackupDirectory configured;
        lock (Gate) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
          configured = ReadBackupDirectory(db, tx);
        Require(configured.Path != null && Uuid(configured.Owner), "BACKUP_NOT_CONFIGURED");
        using (var directory = new ConfigurationBackupFiles.DirectoryLease(configured.Path, configured.Identity)) {
          var prefix = "fastgoto-config-v2-" + configured.Owner + "-";
          var names = Directory.EnumerateFiles(directory.Path, prefix + "*.fgbackup")
            .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).Take(1001).ToArray();
          Require(names.Length <= 1000, "BACKUP_LIMIT");
          foreach (var path in names) {
            JObject payload = null;
            byte[] bytes = null;
            try {
              try {
                using (var file = new ConfigurationBackupFiles.FileLease(directory, Path.GetFileName(path), false)) {
                  file.Revalidate(); bytes = (byte[])file.Bytes.Clone();
                }
              } catch (IOException) { skippedFiles++; continue; }
              try { payload = ReadUnifiedBackupFile(bytes, password); }
              catch (Exception error) when (error is BridgeException || error is InvalidDataException ||
                  error is CryptographicException || error is JsonException || error is EndOfStreamException) {
                skippedFiles++; continue;
              }
              if (payload == null) { needsPassword = true; skippedFiles++; continue; }
              var identity = payload["apiIdentity"] as JObject;
              if (identity == null) continue;
              // This header is parsed only AFTER OpenBackupFile authenticated the complete envelope.
              long created;
              using (var reader = new BinaryReader(new MemoryStream(bytes, false))) {
                reader.ReadBytes(8); reader.ReadInt32(); reader.ReadInt32(); reader.ReadBytes(16); reader.ReadBytes(16);
                var wrapped = reader.ReadInt32(); reader.ReadBytes(wrapped);
                var authenticatedOwner = new Guid(reader.ReadBytes(16)).ToString("D");
                if (!string.Equals(authenticatedOwner, configured.Owner, StringComparison.OrdinalIgnoreCase)) {
                  skippedFiles++; continue;
                }
                reader.ReadBytes(16); created = reader.ReadInt64();
              }
              var state = new JObject { ["apiIdentity"] = identity.DeepClone(),
                ["apiTlsState"] = payload["apiTlsState"]?.DeepClone() ?? JValue.CreateNull() };
              try {
                if (created < latest) continue;
                if (created == latest) {
                  Require(JToken.DeepEquals(state, selectedState), "API_BACKUP_TIME_CONFLICT");
                  continue;
                }
                HostDataProtection.Clear(selected);
                (selectedState?["apiIdentity"] as JObject)?.Remove("pfx");
                selected = bytes; bytes = null; selectedState = state; state = null;
                latest = created; fingerprint = (string)identity["fingerprint"];
              } finally { (state?["apiIdentity"] as JObject)?.Remove("pfx"); }
            } finally {
              HostDataProtection.Clear(bytes);
              (payload?["apiIdentity"] as JObject)?.Remove("pfx");
              (payload?["secrets"] as JArray)?.Clear();
            }
          }
        }
        // A different-key candidate may be newer. Do not silently choose an older locally readable file.
        if (password == null && needsPassword) return false;
        if (selected == null) {
          if (password != null) throw new InvalidDataException("API_BACKUP_NO_VALID_IDENTITY");
          return false;
        }
        return RestoreApiIdentity(selected, password, fingerprint, authorizeRecovery, guardedChange);
      } finally {
        HostDataProtection.Clear(selected);
        (selectedState?["apiIdentity"] as JObject)?.Remove("pfx");
      }
    }

    /// <summary>Restores only the CA from an authenticated backup, never settings or device grants.</summary>
    /// <remarks>Caller uses existing native master-password dialog if null-password decode returns false.
    /// authorizeRecovery verifies native approval. Explicit old-backup recovery restores its historical state.</remarks>
    internal static bool RestoreApiIdentity(byte[] backup, SecureString password, string expectedFingerprint,
        Action<string> authorizeRecovery, Action<Action> guardedChange, ApiIdentityHistoryLease history = null) {
      Require(authorizeRecovery != null && guardedChange != null && !string.IsNullOrEmpty(expectedFingerprint), "API_RECOVERY_AUTHORIZATION_REQUIRED");
      JObject payload = null;
      try {
        payload = ReadUnifiedBackupFile(backup, password);
        if (payload == null) return false;
        var identity = payload["apiIdentity"] as JObject;
        Require(identity != null, "API_IDENTITY_NOT_IN_BACKUP");
        ValidateApiIdentity(identity);
        Require((string)identity["fingerprint"] == expectedFingerprint, "API_IDENTITY_MISMATCH");
        authorizeRecovery(expectedFingerprint);
        guardedChange(() => {
        lock (Gate) using (CredentialVault.AcquireExistingWriteLock()) {
          authorizeRecovery(expectedFingerprint);
          try { RequireUnifiedBackupReady(); }
          catch (Exception error) when (error is BridgeException || error is CryptographicException ||
              error is InvalidDataException || error is CredentialVault.VaultMaintenanceException) {
            throw new InvalidDataException("API_RECOVERY_CUSTODY_REQUIRED");
          }
          SqliteStore.ProtectedTransaction((db, tx) => {
            history?.Revalidate();
            Require(SqliteStore.ReadProtectedBlob(db, tx, ApiIdentityStorage) == null, "API_IDENTITY_EXISTS");
            authorizeRecovery(expectedFingerprint);
            var retainedTrust = history == null ? null : ReadApiTlsTrust(db, tx);
            Require(retainedTrust == null || (string)retainedTrust["fingerprint"] == expectedFingerprint, "API_TLS_TRUST_CONFLICT");
            WriteApiIdentity(db, tx, identity);
            var trust = history == null ? payload["apiTlsState"] as JObject :
              ResolveAutomaticApiTrust(retainedTrust, payload["apiTlsState"] as JObject, expectedFingerprint);
            // Legacy backups restore the identity disabled, never inherit an unrelated live trust state.
            WriteApiTlsTrust(db, tx, trust ?? new JObject {
              ["version"] = 2, ["fingerprint"] = expectedFingerprint,
              ["revoked"] = false, ["enabled"] = false, ["address"] = ""
            });
            if (history != null) CompleteApiPreparation(db, tx, expectedFingerprint);
            history?.Revalidate();
            return true;
          });
          authorizeRecovery(expectedFingerprint);
          if (history != null) { history.Revalidate(); history.CompleteProof(); }
        }
        PublishUnifiedBackupNow();
        });
      } finally {
        (payload?["apiIdentity"] as JObject)?.Remove("pfx");
        (payload?["secrets"] as JArray)?.Clear();
      }
      return true;
    }
  }
}
