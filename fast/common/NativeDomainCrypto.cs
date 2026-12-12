using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using FastBroker;
using FastContracts;

namespace fast {
  internal enum ProtectionDomain { Settings = 1, Credentials = 2, Authorization = 3, NodeSession = 4 }

  /// <summary>Protects host-owned data before passing only inner ciphertext to restricted Core/native.</summary>
  internal static class NativeDomainCrypto {
    internal const string Unavailable = "ProtectedDataUnavailable";
    private static readonly byte[] RecoveryContext = Encoding.UTF8.GetBytes("Fast.Host.Recovery.v2");

    /// <summary>Keeps the reconnect secret open-side using the standard protocol HMAC.</summary>
    internal static byte[] NodeSessionMac(byte[] secret, byte[] transcript) {
      if (secret == null || secret.Length != 32 || transcript == null || transcript.Length > 4096)
        throw new InvalidOperationException(Unavailable);
      using (var hmac = new HMACSHA256(secret)) return hmac.ComputeHash(transcript);
    }

    /// <summary>Creates independent host and native keys; only the native protector crosses IPC.</summary>
    internal static byte[] Create(ProtectionDomain domain) {
      byte[] native = null, key = null;
      var committed = false;
      try {
        native = Request(domain, ProtectedDataAction.Create);
        key = HostDataProtection.NewKey();
        var result = HostDataProtection.Pack("FHL2", domain, native, HostDataProtection.LocalKey(domain, key, true));
        committed = true;
        return result;
      } finally {
        HostDataProtection.Clear(key);
        if (!committed && native != null) DiscardNative(domain, native);
      }
    }

    /// <summary>Verifies and decrypts the host envelope only after Core removes its outer layer.</summary>
    internal static byte[] Transform(ProtectionDomain domain, bool encrypt, byte[] local, byte[] context, byte[] input) {
      byte[] key = null, inner = null;
      context = context ?? Array.Empty<byte>();
      try {
        HostDataProtection.Unpack("FHL2", domain, local, out var native, out var host);
        key = HostDataProtection.LocalKey(domain, host, false);
        if (encrypt) {
          inner = HostDataProtection.Transform(true, domain, key, context, input);
          return Request(domain, ProtectedDataAction.Encrypt, native, context, inner);
        }
        inner = Request(domain, ProtectedDataAction.Decrypt, native, context, input);
        return HostDataProtection.Transform(false, domain, key, context, inner);
      } catch (CoreRequestException) { throw; }
      catch { throw new InvalidOperationException(Unavailable); }
      finally { HostDataProtection.Clear(key); HostDataProtection.Clear(inner); }
    }

    /// <summary>Wraps both vault protectors without sharing the host recovery key with Core.</summary>
    internal static byte[] WrapRecovery(byte[] local, byte[] token) {
      return WrapRecoveryCore(local, null, null, token);
    }

    /// <summary>Verifies the old host recovery wrap before replacing both password wraps.</summary>
    internal static byte[] ChangeRecovery(byte[] local, byte[] recovery, byte[] oldToken, byte[] newToken) {
      if (recovery == null || oldToken == null) throw new InvalidOperationException(Unavailable);
      return WrapRecoveryCore(local, recovery, oldToken, newToken);
    }

    /// <summary>Maintains host and native recovery material in a single versioned record.</summary>
    private static byte[] WrapRecoveryCore(byte[] local, byte[] recovery, byte[] oldToken, byte[] token) {
      byte[] key = null, hostToken = null, privateToken = null, oldPrivateToken = null, oldHostToken = null, checkedKey = null;
      try {
        HostDataProtection.Unpack("FHL2", ProtectionDomain.Credentials, local, out var native, out var host);
        key = HostDataProtection.LocalKey(ProtectionDomain.Credentials, host, false);
        byte[] nativeRecovery = null;
        if (recovery != null) {
          HostDataProtection.Unpack("FHR2", ProtectionDomain.Credentials, recovery, out nativeRecovery, out var hostRecovery);
          oldHostToken = HostDataProtection.PasswordKey(oldToken, "recovery-host", true);
          checkedKey = HostDataProtection.Transform(false, ProtectionDomain.Credentials, oldHostToken, RecoveryContext, hostRecovery);
          if (!Same(key, checkedKey)) throw new InvalidDataException(Unavailable);
          oldPrivateToken = HostDataProtection.PasswordKey(oldToken, "recovery-native");
        }
        hostToken = HostDataProtection.PasswordKey(token, "recovery-host", true);
        privateToken = HostDataProtection.PasswordKey(token, "recovery-native");
        var wrapped = Request(ProtectionDomain.Credentials,
          recovery == null ? ProtectedDataAction.WrapRecovery : ProtectedDataAction.ChangeRecovery,
          local: native, token: privateToken, recovery: nativeRecovery, oldToken: oldPrivateToken);
        var hostWrap = HostDataProtection.Transform(true, ProtectionDomain.Credentials, hostToken, RecoveryContext, key);
        return HostDataProtection.Pack("FHR2", ProtectionDomain.Credentials, wrapped, hostWrap);
      } catch { throw new InvalidOperationException(Unavailable); }
      finally {
        HostDataProtection.Clear(key); HostDataProtection.Clear(hostToken); HostDataProtection.Clear(privateToken);
        HostDataProtection.Clear(oldPrivateToken); HostDataProtection.Clear(oldHostToken); HostDataProtection.Clear(checkedKey);
      }
    }

    /// <summary>Recovers the host key locally and requests only native outer-key recovery from Core.</summary>
    internal static byte[] Recover(byte[] recovery, byte[] token) {
      byte[] key = null, hostToken = null, privateToken = null, native = null;
      var committed = false;
      try {
        HostDataProtection.Unpack("FHR2", ProtectionDomain.Credentials, recovery, out var nativeRecovery, out var hostRecovery);
        hostToken = HostDataProtection.PasswordKey(token, "recovery-host", true);
        key = HostDataProtection.Transform(false, ProtectionDomain.Credentials, hostToken, RecoveryContext, hostRecovery);
        if (key.Length != 64) throw new InvalidDataException(Unavailable);
        privateToken = HostDataProtection.PasswordKey(token, "recovery-native");
        native = Request(ProtectionDomain.Credentials, ProtectedDataAction.Recover, token: privateToken, recovery: nativeRecovery);
        var result = HostDataProtection.Pack("FHL2", ProtectionDomain.Credentials, native,
          HostDataProtection.LocalKey(ProtectionDomain.Credentials, key, true));
        committed = true;
        return result;
      } catch { throw new InvalidOperationException(Unavailable); }
      finally {
        HostDataProtection.Clear(key); HostDataProtection.Clear(hostToken); HostDataProtection.Clear(privateToken);
        if (!committed && native != null) DiscardNative(ProtectionDomain.Credentials, native);
      }
    }

    /// <summary>Discards an opaque native protector after its owning transaction fails.</summary>
    internal static void Discard(ProtectionDomain domain, byte[] local) {
      if (local == null) return;
      try {
        HostDataProtection.Unpack("FHL2", domain, local, out var native, out _);
        DiscardNative(domain, native);
      } catch { Log.Error("ProtectedKeyCleanupUnavailable"); }
    }

    /// <summary>Requests cleanup without loading private code in the host.</summary>
    private static void DiscardNative(ProtectionDomain domain, byte[] native) {
      try { Request(domain, ProtectedDataAction.Discard, native); }
      catch { Log.Error("ProtectedKeyCleanupUnavailable"); }
    }

    /// <summary>Separates portable host authentication from native password protection.</summary>
    internal static byte[] Portable(bool encrypt, byte[] token, byte[] context, byte[] input) {
      byte[] key = null, nativeToken = null, inner = null;
      context = context ?? Array.Empty<byte>();
      try {
        key = HostDataProtection.PasswordKey(token, "portable-host", true);
        nativeToken = HostDataProtection.PasswordKey(token, "portable-native");
        if (encrypt) {
          inner = HostDataProtection.Transform(true, ProtectionDomain.Credentials, key, context, input);
          return Request(ProtectionDomain.Credentials, ProtectedDataAction.PortableEncrypt, context: context, input: inner, token: nativeToken);
        }
        inner = Request(ProtectionDomain.Credentials, ProtectedDataAction.PortableDecrypt, context: context, input: input, token: nativeToken);
        return HostDataProtection.Transform(false, ProtectionDomain.Credentials, key, context, inner);
      } catch { throw new InvalidOperationException(Unavailable); }
      finally { HostDataProtection.Clear(key); HostDataProtection.Clear(nativeToken); HostDataProtection.Clear(inner); }
    }

    /// <summary>Sends only caller-selected opaque native fields over the bounded private protocol.</summary>
    private static byte[] Request(ProtectionDomain domain, ProtectedDataAction action, byte[] local = null,
      byte[] context = null, byte[] input = null, byte[] token = null, byte[] recovery = null, byte[] oldToken = null) {
      try {
        return CoreClient.ProtectData(new ProtectedDataRequest {
          Domain = (int)domain, Action = action, Local = Encode(local), Context = Encode(context), Input = Encode(input),
          Token = Encode(token), Recovery = Encode(recovery), OldToken = Encode(oldToken)
        });
      } catch (CoreRequestException) { throw; }
      catch { throw new CoreRequestException(Unavailable, null); }
    }

    /// <summary>Encodes binary IPC without JSON byte-array expansion.</summary>
    private static string Encode(byte[] value) {
      return value == null ? null : Convert.ToBase64String(value);
    }

    /// <summary>Compares recovered material without early content-dependent exit.</summary>
    private static bool Same(byte[] left, byte[] right) {
      if (left == null || right == null || left.Length != right.Length) return false;
      var difference = 0;
      for (var i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
      return difference == 0;
    }
  }
}
