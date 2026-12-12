using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;

namespace fast {
  /// <summary>Separates the built-in content password input from its portable stored encryption key.</summary>
  internal static class LocalContentEncryption {
    // COMPATIBILITY WARNING: FGC1 credentials and format-1 ciphertext are persistent user data.
    // NFC, strict UTF-8 (no BOM), preserved case/whitespace and the KDF parameters are frozen together.
    // Changing them can make the SAME password unable to recover existing content on another computer.
    // Future changes require a new format, retained old derivation/decryption and an explicit migration plan.
    // Keep runtime password-cipher.js and docs/local-content-encryption.md aligned; storage protection is separate.
    internal const string FeatureId = "194e5d26-c8d7-4241-a503-bd7ccf25712e";
    internal const string Field = "contentPassword";
    private const string Prefix = "FGC1:";

    /// <summary>Identifies only the built-in content-encryption credential.</summary>
    internal static bool IsCredential(string appId, string field) {
      return appId == FeatureId && field == Field;
    }

    /// <summary>Derives a portable key from NFC UTF-8 without retaining the input password.</summary>
    internal static byte[] DeriveKey(string password) {
      if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("Content encryption password is required.");
      byte[] input = null;
      try {
        input = new UTF8Encoding(false, true).GetBytes(password.Normalize(NormalizationForm.FormC));
        if (input.Length == 0 || input.Length > 4096) throw new ArgumentException("Invalid content encryption password length.");
        // This public format-1 KDF is independent of Core, Windows identity and credential-vault protection.
        using (var derivation = new Rfc2898DeriveBytes(input, Encoding.ASCII.GetBytes("FastGoTo.LocalContent.v1"),
          600000, HashAlgorithmName.SHA256)) {
          return derivation.GetBytes(32);
        }
      } finally { if (input != null) Array.Clear(input, 0, input.Length); }
    }

    /// <summary>Transforms user input before credential encryption, history or backup preparation.</summary>
    internal static string PreparePassword(string password) {
      if (password == null) return null;
      var key = DeriveKey(password);
      try { return Prefix + Convert.ToBase64String(key); }
      finally { Array.Clear(key, 0, key.Length); }
    }

    /// <summary>Rejects raw passwords at generic storage and import boundaries for this reserved credential.</summary>
    internal static void ValidateStored(string appId, string field, string value) {
      if (!IsCredential(appId, field) || value == null) return;
      byte[] key = null;
      try {
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) throw new FormatException();
        var encoded = value.Substring(Prefix.Length);
        key = Convert.FromBase64String(encoded);
        if (key.Length != 32 || Convert.ToBase64String(key) != encoded) throw new FormatException();
      } catch (FormatException) { throw new InvalidDataException("Invalid content encryption credential. Set the content password in configuration."); }
      finally { if (key != null) Array.Clear(key, 0, key.Length); }
    }
  }
}
