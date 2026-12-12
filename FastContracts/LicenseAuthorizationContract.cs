using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace FastContracts {
  public enum LicenseVerificationStatus { Invalid = 0, KeysNotConfigured, Expired, ValidToken }

  /// <summary>One locally configured issuer key; never populated from an HTTP response.</summary>
  [DataContract]
  public sealed class LicensePublicKey {
    [DataMember] public int KeyId { get; set; }
    [DataMember] public string Modulus { get; set; }
    [DataMember] public string Exponent { get; set; }

    /// <summary>Accepts only a year identifier and a canonical RSA public key of at least 2048 bits.</summary>
    public bool Validate() {
      return KeyId >= 2000 && KeyId <= 9999 &&
        (LicenseVerificationRequest.ValidBase64(Modulus, 256, 256) ||
         LicenseVerificationRequest.ValidBase64(Modulus, 384, 384) ||
         LicenseVerificationRequest.ValidBase64(Modulus, 512, 512)) && Exponent == "AQAB";
    }
  }

  /// <summary>Bounded server bytes and caller-owned verification context, with no network authority.</summary>
  [DataContract]
  public sealed class LicenseVerificationRequest {
    public const int MaxResponseBytes = 4096;
    [DataMember] public string Response { get; set; }
    [DataMember] public string AuthIdHash { get; set; }
    [DataMember] public long NowUnixSeconds { get; set; }
    [DataMember] public List<LicensePublicKey> PublicKeys { get; set; } = new List<LicensePublicKey>();

    /// <summary>Checks response bounds, the expected secret commitment and current/previous issuer keys.</summary>
    public bool Validate() {
      if (!ValidBase64(Response, 1, MaxResponseBytes) || !ValidBase64(AuthIdHash, 32, 32) ||
          NowUnixSeconds < 0 || NowUnixSeconds > 253402300799L || PublicKeys == null || PublicKeys.Count > 2) return false;
      foreach (var key in PublicKeys) if (key == null || !key.Validate()) return false;
      return PublicKeys.Count != 2 || PublicKeys[0].KeyId != PublicKeys[1].KeyId;
    }

    /// <summary>Checks bounded canonical base64 and clears the temporary decoded buffer.</summary>
    public static bool ValidBase64(string value, int minimum, int maximum) {
      if (value == null || value.Length > ((maximum + 2) / 3) * 4) return false;
      byte[] bytes = null;
      try {
        bytes = Convert.FromBase64String(value);
        return bytes.Length >= minimum && bytes.Length <= maximum && Convert.ToBase64String(bytes) == value;
      } catch (FormatException) { return false; }
      finally { if (bytes != null) Array.Clear(bytes, 0, bytes.Length); }
    }
  }

  /// <summary>Signature verdict only; periodic rolling state and paid-feature activation remain separate.</summary>
  [DataContract]
  public sealed class LicenseVerificationResponse {
    [DataMember] public LicenseVerificationStatus Status { get; set; }
    [DataMember(EmitDefaultValue = false)] public string LicenseId { get; set; }
    [DataMember] public long SubscriptionExpiresAt { get; set; }

    /// <summary>Rejects invented status values and grant fields on every unsuccessful verification.</summary>
    public bool Validate(LicenseVerificationRequest request) {
      if (request == null || !Enum.IsDefined(typeof(LicenseVerificationStatus), Status)) return false;
      if (Status != LicenseVerificationStatus.ValidToken) return LicenseId == null && SubscriptionExpiresAt == 0;
      return request.PublicKeys.Count > 0 && ValidLicenseId(LicenseId) &&
        SubscriptionExpiresAt > request.NowUnixSeconds && SubscriptionExpiresAt <= 253402300799L;
    }

    /// <summary>Bounds the signed opaque license identifier without accepting display or execution text.</summary>
    public static bool ValidLicenseId(string value) {
      if (string.IsNullOrEmpty(value) || value.Length > 128) return false;
      foreach (var c in value) if (!(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z') &&
          !(c >= '0' && c <= '9') && c != '-' && c != '_') return false;
      return true;
    }
  }
}
