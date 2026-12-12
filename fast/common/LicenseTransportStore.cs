using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FastBroker;
using FastContracts;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Open-owned transport custody; its documented JSON contains no values produced by Core.</summary>
  internal sealed class LicenseTransportState {
    public int Version { get; set; } = 3;
    public long LastClock { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public FirstUseConsentReceipt FirstUseConsent { get; set; }
    public List<LicenseTransportSession> Sessions { get; set; } = new List<LicenseTransportSession>();
    public List<LicenseTransportRequest> Requests { get; set; } = new List<LicenseTransportRequest>();
  }

  /// <summary>Local receipt of an explicit action, authenticated inside the existing usage seal.</summary>
  internal sealed class FirstUseConsentReceipt {
    public string DocumentSet { get; set; }
    public string Locale { get; set; }
    public long AcceptedAtUtc { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public int? Generation { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string Region { get; set; }
    [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
    public string DocumentDigest { get; set; }

    /// <summary>Maps the original authenticated receipt format to the first consent generation.</summary>
    internal bool Covers(int generation) => (Generation ?? 1) >= generation;

    /// <summary>Rejects malformed receipts while preserving the original wire shape for generation one.</summary>
    internal bool Valid() {
      const string prefix = "privacy:v", separator = ";terms:v";
      if (DocumentSet == null || DocumentSet.Length > 64 || !DocumentSet.StartsWith(prefix, StringComparison.Ordinal) ||
          !I18n.SupportedLocales.Contains(Locale, StringComparer.Ordinal) || AcceptedAtUtc <= 0 || AcceptedAtUtc > 253402300799L ||
          Generation.HasValue && Generation.Value <= 1 ||
          (Region == null ? DocumentDigest != null : !FastInstaller.InstallLegal.IsKnownRegion(Region) ||
            DocumentDigest == null || DocumentDigest.Length != 64 || DocumentDigest.Any(c => !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f'))))
        return false;
      var split = DocumentSet.IndexOf(separator, StringComparison.Ordinal);
      if (split < prefix.Length) return false;
      return IsVersion(DocumentSet.Substring(prefix.Length, split - prefix.Length)) &&
        IsVersion(DocumentSet.Substring(split + separator.Length));
    }

    private static bool IsVersion(string value) {
      var parts = value.Split('.');
      return parts.Length == 3 && parts.All(p => p.Length > 0 && p.Length <= 6 &&
        (p.Length == 1 || p[0] != '0') && p.All(c => c >= '0' && c <= '9'));
    }
  }

  /// <summary>A host-generated recipient key and its unchanged, issuer-signed regional receipt.</summary>
  internal sealed class LicenseTransportSession {
    public LicenseRegion Region { get; set; }
    public LicenseTransportKey Key { get; set; }
    public string Receipt { get; set; }
    public long VerifiedAt { get; set; }
    public long RetryAt { get; set; }
  }

  /// <summary>One host-initiated request, retained separately until both response states have committed.</summary>
  internal sealed class LicenseTransportRequest {
    public LicenseRegion Region { get; set; }
    public LicenseTransportKey Key { get; set; }
    public int Kind { get; set; }
    public string Challenge { get; set; }
    public string SourceTokenHash { get; set; }
    public string StagedReceipt { get; set; }
  }

  /// <summary>Stores Host-authored transport metadata in the license seal and reads historical DPAPI custody during migration.</summary>
  internal static class LicenseTransportStore {
    /// <summary>Identifies only failure to unprotect an existing, bounded Windows transport envelope.</summary>
    internal sealed class UnprotectException : CryptographicException {
      /// <summary>Preserves the DPAPI failure without attaching ciphertext or keys.</summary>
      internal UnprotectException(CryptographicException cause) : base("LicenseTransportUnavailable", cause) { }
    }
    /// <summary>Identifies a missing or mismatched Host commitment independently of IPC and SQLite failures.</summary>
    internal sealed class CommitmentException : CryptographicException {
      /// <summary>Reports the failed commitment without exposing its contents.</summary>
      internal CommitmentException() : base("LicenseTransportCommitmentInvalid") { }
    }

    internal const string StoreKey = "license:open:transport:v2";
    private const int MaximumBytes = 32768;
    private static readonly byte[] Entropy = Encoding.ASCII.GetBytes("Fast.License.OpenTransport.v2");
    /// <summary>Reads old DPAPI custody only while migrating or diagnosing a pre-migration database.</summary>
    internal static LicenseTransportState ReadExisting(SQLiteConnection db, SQLiteTransaction transaction) {
      var envelope = LicenseRuntime.ReadExistingBlob(db, transaction, StoreKey, MaximumBytes + 1024);
      if (envelope == null) return null;
      byte[] plaintext = null;
      try {
        try { plaintext = ProtectedData.Unprotect(envelope, Entropy, DataProtectionScope.CurrentUser); }
        catch (CryptographicException error) { throw new UnprotectException(error); }
        return Parse(plaintext, true);
      } finally {
        Array.Clear(envelope, 0, envelope.Length);
        if (plaintext != null) Array.Clear(plaintext, 0, plaintext.Length);
      }
    }

    /// <summary>Checks exact Host-authored bytes before interpreting any recovered metadata.</summary>
    internal static LicenseTransportState Read(LicenseContext context, string expectedHash) {
      var reply = CoreClient.LicenseSession(new LicenseSessionRequest {
        Context = context, Operation = LicenseSessionOperation.ReadHostTransport
      });
      if (reply.Context.State != context.State || reply.Context.Protector != context.Protector ||
          reply.Context.ConfigurationHash != context.ConfigurationHash)
        throw new InvalidDataException("LicenseTransportUnavailable");
      if (reply.HostTransportAuthenticated == false) throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
      if (expectedHash == null && reply.HostTransport == null) return null;
      if (expectedHash == null || reply.HostTransport == null) throw new CommitmentException();
      if (!LicenseVerificationRequest.ValidBase64(reply.HostTransport, 1, MaximumBytes))
        throw new InvalidDataException("LicenseTransportUnavailable");
      var bytes = Convert.FromBase64String(reply.HostTransport);
      try {
        if (Hash(bytes) != expectedHash) throw new CommitmentException();
        return Parse(bytes, false);
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    /// <summary>Checks bounded JSON, including the distinction between historical private keys and CNG references.</summary>
    private static LicenseTransportState Parse(byte[] bytes, bool legacy) {
      if (bytes.Length == 0 || bytes.Length > MaximumBytes) throw new InvalidDataException("LicenseTransportUnavailable");
      var json = LicenseServiceClient.ParseJson(new UTF8Encoding(false, true).GetString(bytes));
      var state = json.ToObject<LicenseTransportState>(JsonSerializer.Create(new JsonSerializerSettings {
        MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 8
      }));
      if (state == null || state.Version != (legacy ? 2 : 3) || json["Version"]?.Type != JTokenType.Integer ||
          json["Sessions"]?.Type != JTokenType.Array || json["Requests"]?.Type != JTokenType.Array ||
          json["LastClock"]?.Type != JTokenType.Integer) throw new InvalidDataException("LicenseTransportUnavailable");
      var canonical = JObject.FromObject(state);
      if (legacy) {
        foreach (var keyName in canonical.SelectTokens("$..Key.KeyName").ToList()) keyName.Parent.Remove();
      }
      if (!JToken.DeepEquals(json, canonical)) throw new InvalidDataException("LicenseTransportUnavailable");
      Validate(state, legacy);
      return state;
    }

    /// <summary>Converts all old recipient keys before placing the Host metadata in the license seal.</summary>
    internal static void MigrateKeys(LicenseTransportState state) {
      foreach (var session in state.Sessions) session.Key = LicenseTransportCodec.MigrateKey(session.Key);
      foreach (var request in state.Requests) request.Key = LicenseTransportCodec.MigrateKey(request.Key);
      state.Version = 3;
    }

    /// <summary>Seals Host-authored bytes and returns their independent commitment to the same SQLite row.</summary>
    internal static LicenseContext Seal(LicenseContext context, LicenseTransportState state, out string expectedHash) {
      var encoded = Encode(state, out expectedHash);
      var reply = CoreClient.LicenseSession(new LicenseSessionRequest {
        Operation = LicenseSessionOperation.WriteHostTransport, Context = context, HostTransport = encoded
      });
      if (reply.HostTransportAuthenticated == false) throw new LicenseAccessException(LicenseAccessStatus.LoginRequired);
      if (reply.Context.Protector != context.Protector || reply.Context.ConfigurationHash != context.ConfigurationHash)
        throw new InvalidDataException("LicenseTransportUnavailable");
      // Require an authenticated round trip before retiring the previous custody.
      Read(reply.Context, expectedHash);
      return reply.Context;
    }

    /// <summary>Encodes the exact Host metadata and commitment for both current and staged recovery protectors.</summary>
    internal static string Encode(LicenseTransportState state, out string expectedHash) {
      Validate(state, false);
      var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(state));
      try {
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("LicenseTransportUnavailable");
        expectedHash = Hash(bytes);
        return Convert.ToBase64String(bytes);
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    /// <summary>Computes the public commitment that prevents a Core reply from substituting network inputs.</summary>
    private static string Hash(byte[] bytes) {
      using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(bytes));
    }

    /// <summary>Retires both halves of the historical SQLite record within the migration transaction.</summary>
    internal static void DeleteLegacy(SQLiteConnection db, SQLiteTransaction tx) {
      using (var cmd = db.CreateCommand()) {
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM store_strings WHERE name=@key;DELETE FROM store_keys WHERE name=@key";
        cmd.Parameters.AddWithValue("@key", StoreKey);
        cmd.ExecuteNonQuery();
      }
    }

    /// <summary>Rejects unknown regions, duplicate slots and malformed host keys before they can reach a request.</summary>
    private static void Validate(LicenseTransportState state, bool legacy) {
      if (state == null || state.Version != (legacy ? 2 : 3) || !ValidTime(state.LastClock) || state.Sessions == null ||
          state.Requests == null || state.Sessions.Count > 2 || state.Requests.Count > 2 ||
          (state.FirstUseConsent != null && (legacy || state.FirstUseConsent.Region != null || !state.FirstUseConsent.Valid())) ||
          state.Requests.Count(value => value != null && value.StagedReceipt != null) > 1 ||
          state.Sessions.Select(value => value?.Region).Distinct().Count() != state.Sessions.Count ||
          state.Requests.Select(value => value?.Region).Distinct().Count() != state.Requests.Count)
        throw new InvalidDataException("LicenseTransportUnavailable");
      foreach (var session in state.Sessions) {
        if (session == null || !Enum.IsDefined(typeof(LicenseRegion), session.Region) || !ValidTime(session.VerifiedAt) ||
            !ValidTime(session.RetryAt) || !LicenseVerificationRequest.ValidBase64(session.Receipt, 1, 4096))
          throw new InvalidDataException("LicenseTransportUnavailable");
        if (!ValidKey(session.Key, legacy)) throw new InvalidDataException("LicenseTransportUnavailable");
      }
      foreach (var request in state.Requests) {
        if (request == null || !Enum.IsDefined(typeof(LicenseRegion), request.Region) || request.Kind < 1 || request.Kind > 3 ||
            (request.Kind == 3 ? !LicenseVerificationRequest.ValidBase64(request.Challenge, 32, 32) : request.Challenge != null) ||
            (request.Kind == 3 ? !LicenseVerificationRequest.ValidBase64(request.SourceTokenHash, 32, 32) : request.SourceTokenHash != null) ||
            (request.StagedReceipt != null && !LicenseVerificationRequest.ValidBase64(request.StagedReceipt, 1, 4096)))
          throw new InvalidDataException("LicenseTransportUnavailable");
        if (!ValidKey(request.Key, legacy)) throw new InvalidDataException("LicenseTransportUnavailable");
      }
    }

    /// <summary>Distinguishes private XML permitted only in the old envelope from a current-user CNG reference.</summary>
    private static bool ValidKey(LicenseTransportKey key, bool legacy) {
      if (key == null || (legacy ? key.KeyName != null || key.PrivateKeyXml == null : key.PrivateKeyXml != null || key.KeyName == null))
        return false;
      if (legacy) return LicenseTransportCodec.ValidateKey(key);
      if (!LicenseVerificationRequest.ValidBase64(key.Modulus, 256, 256)) return false;
      // A restored database retains its verified references even if this user lacks the CNG key.
      LicenseTransportCodec.IsMissingKey(key);
      return true;
    }

    /// <summary>Bounds timestamps without accepting overflow or an invented negative schedule.</summary>
    private static bool ValidTime(long value) {
      return value >= 0 && value <= 253402300799L;
    }
  }
}
