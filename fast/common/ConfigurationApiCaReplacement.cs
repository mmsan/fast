using System;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    private const string CaReplacementStorage = "api:ca-replacement:v1";
    private static readonly byte[] CaReplacementEntropy = Encoding.ASCII.GetBytes("Fast.Host.ApiCaReplacement.v1");

    /// <summary>Authenticates a bounded local rollback record containing only the previous sealed protected rows.</summary>
    private static JObject ReadCaReplacement(SQLiteConnection db, SQLiteTransaction tx) {
      var blob = SqliteStore.ReadProtectedBlob(db, tx, CaReplacementStorage);
      if (blob == null) return null;
      byte[] plain = null;
      try {
        Require(blob.Length <= 1024 * 1024, "API_CA_REPLACEMENT_INVALID");
        plain = ProtectedData.Unprotect(blob, CaReplacementEntropy, DataProtectionScope.CurrentUser);
        var journal = Parse(new UTF8Encoding(false, true).GetString(plain), 1024 * 1024);
        Shape(journal, "version", "phase", "old", "next", "owner", "directory", "backup", "identity", "trust", "preparation", "original");
        Require(journal.Count == 11 && (int?)journal["version"] == 1 &&
          new[] { "newDisabled", "newVerify", "ready", "oldDisabled", "oldVerify", "stopped", "oldStopped" }.Contains((string)journal["phase"]) &&
          IsHash(Text(journal, "old", 64).ToLowerInvariant()) && IsHash(Text(journal, "next", 64).ToLowerInvariant()) &&
          (string)journal["old"] != (string)journal["next"] && Uuid(Text(journal, "owner", 36)) &&
          IsHash(Text(journal, "backup", 64)) && !string.IsNullOrEmpty(Text(journal, "directory", 1024)) &&
          journal["identity"].Type == JTokenType.String && journal["trust"].Type == JTokenType.String &&
          (journal["preparation"].Type == JTokenType.Null || journal["preparation"].Type == JTokenType.String), "API_CA_REPLACEMENT_INVALID");
        var original = journal["original"] as JObject;
        ValidateApiTlsTrust(original);
        Require(!(bool)original["revoked"] && (string)original["fingerprint"] == (string)journal["old"], "API_CA_REPLACEMENT_INVALID");
        return journal;
      } finally { HostDataProtection.Clear(blob); HostDataProtection.Clear(plain); }
    }

    /// <summary>Keeps the rollback marker and the protected CA rows in one SQLite commit.</summary>
    private static void WriteCaReplacement(SQLiteConnection db, SQLiteTransaction tx, JObject journal) {
      var plain = Encoding.UTF8.GetBytes(journal.ToString(Formatting.None));
      byte[] blob = null;
      try {
        blob = ProtectedData.Protect(plain, CaReplacementEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, tx, CaReplacementStorage, blob);
        Require(JToken.DeepEquals(journal, ReadCaReplacement(db, tx)), "API_CA_REPLACEMENT_INVALID");
      } finally { HostDataProtection.Clear(plain); HostDataProtection.Clear(blob); }
    }

    /// <summary>Copies existing DPAPI ciphertext without exporting a key or changing its protection.</summary>
    private static JToken CaptureCaRow(SQLiteConnection db, SQLiteTransaction tx, string key) {
      var blob = SqliteStore.ReadProtectedBlob(db, tx, key);
      try { return blob == null ? JValue.CreateNull() : new JValue(Convert.ToBase64String(blob)); }
      finally { HostDataProtection.Clear(blob); }
    }

    /// <summary>Restores the exact sealed bytes or the authenticated prior absence of a preparation row.</summary>
    private static void RestoreCaRow(SQLiteConnection db, SQLiteTransaction tx, string key, JToken value) {
      if (value == null || value.Type == JTokenType.Null) {
        using (var c = db.CreateCommand()) {
          c.Transaction = tx;
          c.CommandText = "DELETE FROM store_strings WHERE name=@key; DELETE FROM store_keys WHERE name=@key";
          c.Parameters.AddWithValue("@key", key); c.ExecuteNonQuery();
        }
      } else {
        var blob = Convert.FromBase64String((string)value);
        try { SqliteStore.WriteProtectedBlob(db, tx, key, blob); }
        finally { HostDataProtection.Clear(blob); }
      }
    }

    /// <summary>Exposes only the transition phase and rejects disagreement with the currently protected identity.</summary>
    internal static string CaReplacementPhase(string current) {
      lock (Gate) using (var db = OpenExisting(true)) using (var tx = ReadTransaction(db))
        return ReadCaReplacementPhase(db, tx, current);
    }

    /// <summary>Checks identity, journal and protected preparation on one SQLite snapshot.</summary>
    private static string ReadCaReplacementPhase(SQLiteConnection db, SQLiteTransaction tx, string current) {
      var journal = ReadCaReplacement(db, tx);
      if (current != null) ReadApiPreparationPending(db, tx, current);
      if (journal == null) return null;
      var phase = (string)journal["phase"];
      Require(current == (string)journal[phase.StartsWith("old", StringComparison.Ordinal) ? "old" : "next"], "API_CA_REPLACEMENT_CONFLICT");
      return phase;
    }

    /// <summary>Suppresses issuer and pairing admission while a restored or replaced trust row awaits backup verification.</summary>
    internal static bool CaReplacementPending(string phase) {
      return phase != null && phase != "ready" && phase != "stopped" && phase != "oldStopped";
    }

    /// <summary>Compares the newest independently decrypted identity and trust with the protected SQLite readback.</summary>
    private static void MatchCaBackup(ApiIdentityHistoryLease history, JObject identity, JObject trust, JObject previous = null) {
      Require(history.LatestFingerprint == (string)identity["fingerprint"] && history.LatestBackup != null, "API_CA_BACKUP_MISMATCH");
      var payload = ReadUnifiedBackupFile(history.LatestBackup, null);
      try {
        Require(payload != null && JToken.DeepEquals(payload["apiIdentity"], identity) &&
          (JToken.DeepEquals(payload["apiTlsState"], trust) || previous != null && JToken.DeepEquals(payload["apiTlsState"], previous)), "API_CA_BACKUP_MISMATCH");
      } finally { (payload?["apiIdentity"] as JObject)?.Remove("pfx"); (payload?["secrets"] as JArray)?.Clear(); }
    }

    /// <summary>Runs one compare-and-swap with current backup custody, immutable history, original approval and grant fence held.</summary>
    private static void ChangeCaState(string expected, Action assert, Action<Action> guard,
        Action<SQLiteConnection, SQLiteTransaction, ApiIdentityHistoryLease, JObject, JObject, JObject> change,
        Action<ApiIdentityHistoryLease> committed = null) {
      guard(() => {
        assert();
        lock (Gate) using (CredentialVault.AcquireExistingWriteLock())
        using (var history = ProveApiIdentityHistory(assert, false, expected)) {
          SqliteStore.ProtectedTransaction((db, tx) => {
            assert(); history.Revalidate();
            var destination = ReadBackupDirectory(db, tx);
            Require(destination.Owner == history.Owner && destination.Identity == history.Directory.Identity &&
              destination.Path == history.Directory.Path && !HasPendingPublication(db, tx), "API_TLS_HISTORY_CHANGED");
            var journal = ReadCaReplacement(db, tx);
            if (journal != null) Require((string)journal["owner"] == destination.Owner && (string)journal["directory"] == destination.Identity &&
              history.Files.Any(file => file.Hash == (string)journal["backup"]), "API_CA_OLD_BACKUP_MISSING");
            var identity = ReadApiIdentity(db, tx);
            try {
              var trust = ReadApiTlsTrust(db, tx);
              Require(identity != null && trust != null && (string)identity["fingerprint"] == expected &&
                (string)trust["fingerprint"] == expected && !(bool)trust["revoked"] && !ReadApiPreparationPending(db, tx, expected),
                "API_CA_REPLACEMENT_CONFLICT");
              change(db, tx, history, identity, trust, journal);
              assert(); history.Revalidate();
            } finally { identity?.Remove("pfx"); }
            return true;
          });
          assert(); history.Revalidate(); committed?.Invoke(history); history.CompleteProof();
        }
      });
    }

    /// <summary>Requires the replacement journal even when both a damaged journal and disabled trust could otherwise look ordinary.</summary>
    private static void MarkReplacementPreparation(SQLiteConnection db, SQLiteTransaction tx, string fingerprint) {
      var value = Encoding.ASCII.GetBytes("R:" + fingerprint);
      byte[] sealedValue = null;
      try {
        sealedValue = ProtectedData.Protect(value, ApiPreparationEntropy, DataProtectionScope.CurrentUser);
        SqliteStore.WriteProtectedBlob(db, tx, ApiPreparationStorage, sealedValue);
      } finally { HostDataProtection.Clear(value); HostDataProtection.Clear(sealedValue); }
    }

    /// <summary>Honors a later explicit disable or revocation without restoring earlier authorization on a retry.</summary>
    private static void StopCaReplacement(SQLiteConnection db, SQLiteTransaction tx, string fingerprint) {
      var journal = ReadCaReplacement(db, tx);
      if (journal == null) return;
      var old = ((string)journal["phase"]).StartsWith("old", StringComparison.Ordinal);
      Require((string)journal[old ? "old" : "next"] == fingerprint, "API_CA_REPLACEMENT_CONFLICT");
      WriteApiPreparation(db, tx, fingerprint, false);
      journal["phase"] = old ? "oldStopped" : "stopped"; WriteCaReplacement(db, tx, journal);
    }

    /// <summary>Creates one replacement only after authenticating the current CA and its independent backup.</summary>
    internal static void StartCaReplacement(string original, ConfigurationApiCertificateLifecycle candidate, Action assert, Action<Action> guard) {
      candidate.WithNewIdentity(next => ChangeCaState(original, assert, guard, (db, tx, history, identity, trust, journal) => {
        Require(journal == null && (string)next["fingerprint"] != original, "API_CA_REPLACEMENT_CONFLICT");
        MatchCaBackup(history, identity, trust);
        journal = new JObject { ["version"] = 1, ["phase"] = "newDisabled", ["old"] = original, ["next"] = next["fingerprint"],
          ["owner"] = history.Owner, ["directory"] = history.Directory.Identity, ["backup"] = ConfigurationBackupFiles.Digest(history.LatestBackup),
          ["identity"] = CaptureCaRow(db, tx, ApiIdentityStorage), ["trust"] = CaptureCaRow(db, tx, ApiTlsTrustStorage),
          ["preparation"] = CaptureCaRow(db, tx, ApiPreparationStorage), ["original"] = trust.DeepClone() };
        var disabled = (JObject)trust.DeepClone(); disabled["fingerprint"] = next["fingerprint"]; disabled["enabled"] = false;
        WriteCaReplacement(db, tx, journal); WriteApiIdentity(db, tx, next); WriteApiTlsTrust(db, tx, disabled);
        MarkReplacementPreparation(db, tx, (string)next["fingerprint"]);
      }));
    }

    /// <summary>Stages the original identity with inactive transport before restoring its exact previous trust.</summary>
    internal static void StartCaRollback(string current, Action assert, Action<Action> guard) {
      ChangeCaState(current, assert, guard, (db, tx, history, identity, trust, journal) => {
        Require(journal != null && (string)journal["next"] == current &&
          new[] { "ready", "newDisabled", "newVerify" }.Contains((string)journal["phase"]), "API_CA_REPLACEMENT_CONFLICT");
        var original = (JObject)journal["original"];
        var expected = (JObject)original.DeepClone(); expected["fingerprint"] = current;
        if ((string)journal["phase"] == "newDisabled") expected["enabled"] = false;
        Require(JToken.DeepEquals(trust, expected), "API_CA_REPLACEMENT_CONFLICT");
        var disabledProof = (JObject)expected.DeepClone(); disabledProof["enabled"] = false;
        if (history.LatestFingerprint == current) MatchCaBackup(history, identity, trust, (string)journal["phase"] == "newVerify" ? disabledProof : null);
        else Require(history.LatestFingerprint == (string)journal["old"] &&
          ConfigurationBackupFiles.Digest(history.LatestBackup) == (string)journal["backup"], "API_CA_BACKUP_MISMATCH");
        RestoreCaRow(db, tx, ApiIdentityStorage, journal["identity"]);
        var restored = ReadApiIdentity(db, tx);
        try { Require((string)restored?["fingerprint"] == (string)journal["old"], "API_CA_REPLACEMENT_INVALID"); }
        finally { restored?.Remove("pfx"); }
        var disabled = (JObject)original.DeepClone(); disabled["enabled"] = false;
        journal["phase"] = "oldDisabled"; WriteCaReplacement(db, tx, journal); WriteApiTlsTrust(db, tx, disabled);
        MarkReplacementPreparation(db, tx, (string)journal["old"]);
      });
    }

    /// <summary>Publishes only the pending protected identity and verifies both disabled and final trust before admitting TLS.</summary>
    internal static void CompleteCaReplacement(string current, Action assert, Action<Action> guard,
        Action<ApiIdentityHistoryLease, JObject> prepare, Action<JObject> admit) {
      var phase = CaReplacementPhase(current);
      Require(CaReplacementPending(phase), "API_CA_REPLACEMENT_CONFLICT");
      var rollback = phase.StartsWith("old", StringComparison.Ordinal);
      if (phase.EndsWith("Disabled", StringComparison.Ordinal)) {
        assert(); PublishUnifiedBackupNow(); assert();
        ChangeCaState(current, assert, guard, (db, tx, history, identity, trust, journal) => {
          Require((string)journal?["phase"] == phase && !(bool)trust["enabled"], "API_CA_REPLACEMENT_CONFLICT");
          MatchCaBackup(history, identity, trust);
          var desired = (JObject)journal["original"].DeepClone(); desired["fingerprint"] = current;
          journal["phase"] = rollback ? "oldVerify" : "newVerify"; WriteCaReplacement(db, tx, journal);
          WriteCaTrustRow(db, tx, desired, true); MarkUniqueUnifiedBackupPending(db, tx);
        });
      }
      assert(); PublishUnifiedBackupNow(); assert();
      JObject verified = null;
      ChangeCaState(current, assert, guard, (db, tx, history, identity, trust, journal) => {
        Require((string)journal?["phase"] == (rollback ? "oldVerify" : "newVerify"), "API_CA_REPLACEMENT_CONFLICT");
        var desired = (JObject)journal["original"].DeepClone(); desired["fingerprint"] = current;
        Require(JToken.DeepEquals(desired, trust), "API_CA_REPLACEMENT_CONFLICT");
        MatchCaBackup(history, identity, trust); verified = (JObject)trust.DeepClone();
        prepare(history, verified);
        if (rollback) {
          RestoreCaRow(db, tx, ApiTlsTrustStorage, journal["trust"]);
          Require(JToken.DeepEquals(ReadApiTlsTrust(db, tx), desired), "API_CA_REPLACEMENT_INVALID");
          RestoreCaRow(db, tx, ApiPreparationStorage, journal["preparation"]);
          RestoreCaRow(db, tx, CaReplacementStorage, null);
          Require(!ReadApiPreparationPending(db, tx, current), "API_CA_REPLACEMENT_INVALID");
        } else {
          WriteCaTrustRow(db, tx, desired, false);
          WriteApiPreparation(db, tx, current, false);
          journal["phase"] = "ready"; WriteCaReplacement(db, tx, journal);
        }
      }, history => admit(verified));
    }
  }
}
