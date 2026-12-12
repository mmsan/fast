using System;
using System.Security.Cryptography;

namespace fast {
  /// <summary>Owns the current-user account signing key, separately from entitlement recipient keys.</summary>
  internal sealed class AccountDeviceKey : IDisposable {
    private const string Prefix = "FastGoTo.Account.Device.";
    private static readonly CngProvider Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
    private bool preserved;

    /// <summary>Identifies a device credential whose local signing key can no longer be reopened.</summary>
    internal sealed class UnavailableException : CryptographicException {
      internal UnavailableException(Exception cause) : base("AccountDeviceKeyUnavailable", cause) { }
    }

    internal string Name { get; }
    internal string Modulus { get; }

    private AccountDeviceKey(string name, string modulus) {
      Name = name;
      Modulus = modulus;
    }

    /// <summary>Creates a non-exportable signing-only RSA key with the Windows software provider.</summary>
    internal static AccountDeviceKey Create() {
      var name = Prefix + Guid.NewGuid().ToString("N");
      var options = new CngKeyCreationParameters {
        Provider = Provider, ExportPolicy = CngExportPolicies.None, KeyUsage = CngKeyUsages.Signing
      };
      options.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
      using (var key = CngKey.Create(CngAlgorithm.Rsa, name, options)) {
        try {
          using (var rsa = new RSACng(key))
            return new AccountDeviceKey(name, Convert.ToBase64String(rsa.ExportParameters(false).Modulus));
        } catch {
          Delete(name);
          throw;
        }
      }
    }

    /// <summary>Limits persisted references to this application's account keys.</summary>
    internal static bool ValidName(string name) {
      return name != null && name.StartsWith(Prefix, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.Substring(Prefix.Length), "N", out _);
    }

    /// <summary>Distinguishes a deleted key from a store that temporarily cannot open it.</summary>
    internal static bool IsMissing(string name) {
      if (!ValidName(name)) return false;
      try {
        using (CngKey.Open(name, Provider, CngKeyOpenOptions.Silent)) return false;
      } catch (CryptographicException error) when (KeyMissing(error)) {
        return true;
      }
    }

    /// <summary>Recognizes the Windows software provider's missing-key errors.</summary>
    private static bool KeyMissing(CryptographicException error) {
      return error.HResult == unchecked((int)0x80090016) || error.HResult == unchecked((int)0x80090011);
    }

    /// <summary>Reopens and signs with the account key without exporting its private material.</summary>
    internal static string Sign(string name, byte[] transcript) {
      if (!ValidName(name)) throw new CryptographicException("AccountDeviceKeyUnavailable");
      try {
        using (var key = CngKey.Open(name, Provider, CngKeyOpenOptions.Silent))
        using (var rsa = new RSACng(key)) {
          if (key.ExportPolicy != CngExportPolicies.None || rsa.KeySize != 2048 || key.KeyUsage != CngKeyUsages.Signing)
            throw new UnavailableException(null);
          return Convert.ToBase64String(rsa.SignData(transcript, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }
      } catch (Exception error) when (error is PlatformNotSupportedException || error is CryptographicException crypto && KeyMissing(crypto)) {
        throw new UnavailableException(error);
      }
    }

    /// <summary>Preserves the key when the reference may have been committed to protected storage.</summary>
    internal void Keep() {
      preserved = true;
    }

    /// <summary>Retires an account key after its durable reference is superseded or removed.</summary>
    internal static void Delete(string name) {
      if (!ValidName(name)) return;
      try {
        using (var key = CngKey.Open(name, Provider, CngKeyOpenOptions.Silent)) key.Delete();
      } catch (Exception error) when (error is CryptographicException || error is PlatformNotSupportedException ||
          error is UnauthorizedAccessException) {
        Log.log.Warn("AccountDeviceKeyCleanupUnavailable");
      }
    }

    /// <summary>Removes an unused key when login did not hand it to protected storage.</summary>
    public void Dispose() {
      if (!preserved) Delete(Name);
    }
  }
}
