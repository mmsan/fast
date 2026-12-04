using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace fast {
  /// <summary>Authenticates caller-owned data with keys that never enter the private process.</summary>
  internal static class HostDataProtection {
    internal const int MaxPlaintext = 16 * 1024 * 1024 - 1024;

    /// <summary>Generates independent encryption and authentication material.</summary>
    internal static byte[] NewKey() {
      var key = new byte[64];
      using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
      return key;
    }

    /// <summary>Protects or opens only the host key; this blob is never sent to Core.</summary>
    internal static byte[] LocalKey(ProtectionDomain domain, byte[] value, bool protect) {
      var entropy = Encoding.UTF8.GetBytes("Fast.Host.Key.v2/" + (int)domain);
      var result = protect ? ProtectedData.Protect(value, entropy, DataProtectionScope.CurrentUser) :
        ProtectedData.Unprotect(value, entropy, DataProtectionScope.CurrentUser);
      if (!protect && result.Length != 64) {
        Clear(result);
        throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      }
      return result;
    }

    /// <summary>Separates host and private password uses before any token crosses IPC.</summary>
    internal static byte[] PasswordKey(byte[] token, string purpose, bool pair = false) {
      if (token == null || token.Length != 32) throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      using (var hmac = new HMACSHA256(token)) {
        var first = hmac.ComputeHash(Encoding.UTF8.GetBytes("Fast.Host.Password.v2/" + purpose + "/0"));
        if (!pair) return first;
        var second = hmac.ComputeHash(Encoding.UTF8.GetBytes("Fast.Host.Password.v2/" + purpose + "/1"));
        var result = new byte[64];
        Buffer.BlockCopy(first, 0, result, 0, 32);
        Buffer.BlockCopy(second, 0, result, 32, 32);
        Clear(first); Clear(second);
        return result;
      }
    }

    /// <summary>Encrypts then authenticates, or verifies the complete envelope before decrypting.</summary>
    internal static byte[] Transform(bool encrypt, ProtectionDomain domain, byte[] key, byte[] context, byte[] input) {
      if ((int)domain < 1 || (int)domain > 4 || key == null || key.Length != 64 || input == null ||
          context == null || context.Length > 256 || input.Length > MaxPlaintext + (encrypt ? 0 : 128))
        throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      var encryptionKey = new byte[32];
      var authenticationKey = new byte[32];
      Buffer.BlockCopy(key, 0, encryptionKey, 0, 32);
      Buffer.BlockCopy(key, 32, authenticationKey, 0, 32);
      try {
        using (var aes = Aes.Create()) {
          aes.Key = encryptionKey;
          aes.Mode = CipherMode.CBC;
          aes.Padding = PaddingMode.PKCS7;
          if (encrypt) {
            aes.GenerateIV();
            byte[] cipher;
            using (var transform = aes.CreateEncryptor()) cipher = transform.TransformFinalBlock(input, 0, input.Length);
            var body = new byte[5 + 16 + cipher.Length];
            Buffer.BlockCopy(Encoding.ASCII.GetBytes("FHI2"), 0, body, 0, 4);
            body[4] = (byte)domain;
            Buffer.BlockCopy(aes.IV, 0, body, 5, 16);
            Buffer.BlockCopy(cipher, 0, body, 21, cipher.Length);
            var tag = Tag(authenticationKey, context, body);
            var result = new byte[body.Length + tag.Length];
            Buffer.BlockCopy(body, 0, result, 0, body.Length);
            Buffer.BlockCopy(tag, 0, result, body.Length, tag.Length);
            return result;
          }
          if (input.Length < 69 || Encoding.ASCII.GetString(input, 0, 4) != "FHI2" || input[4] != (byte)domain ||
              (input.Length - 53) % 16 != 0) throw new InvalidDataException(NativeDomainCrypto.Unavailable);
          var authenticated = new byte[input.Length - 32];
          Buffer.BlockCopy(input, 0, authenticated, 0, authenticated.Length);
          var expected = Tag(authenticationKey, context, authenticated);
          var difference = 0;
          for (var i = 0; i < 32; i++) difference |= expected[i] ^ input[authenticated.Length + i];
          if (difference != 0) throw new InvalidDataException(NativeDomainCrypto.Unavailable);
          var iv = new byte[16];
          Buffer.BlockCopy(input, 5, iv, 0, 16);
          aes.IV = iv;
          using (var transform = aes.CreateDecryptor()) return transform.TransformFinalBlock(input, 21, input.Length - 53);
        }
      } finally { Clear(encryptionKey); Clear(authenticationKey); }
    }

    /// <summary>Binds the caller's context length and bytes to the entire encrypted body.</summary>
    private static byte[] Tag(byte[] key, byte[] context, byte[] body) {
      using (var hmac = new HMACSHA256(key)) {
        var length = BitConverter.GetBytes(context.Length);
        hmac.TransformBlock(length, 0, length.Length, null, 0);
        if (context.Length != 0) hmac.TransformBlock(context, 0, context.Length, null, 0);
        hmac.TransformFinalBlock(body, 0, body.Length);
        return hmac.Hash;
      }
    }

    /// <summary>Packs two bounded opaque records without accepting trailing or ambiguous fields.</summary>
    internal static byte[] Pack(string magic, ProtectionDomain domain, byte[] first, byte[] second) {
      if (first == null || second == null || first.Length > 16384 || second.Length > 16384)
        throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream)) {
        writer.Write(Encoding.ASCII.GetBytes(magic)); writer.Write((byte)domain);
        writer.Write(first.Length); writer.Write(first); writer.Write(second.Length); writer.Write(second);
        return stream.ToArray();
      }
    }

    /// <summary>Rejects old unlayered protectors instead of exposing their plaintext to Core.</summary>
    internal static void Unpack(string magic, ProtectionDomain domain, byte[] value, out byte[] first, out byte[] second) {
      first = second = null;
      if (value == null || value.Length > 32781) throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      using (var stream = new MemoryStream(value, false)) using (var reader = new BinaryReader(stream)) {
        if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != magic || reader.ReadByte() != (byte)domain)
          throw new InvalidDataException(NativeDomainCrypto.Unavailable);
        first = ReadPart(reader); second = ReadPart(reader);
        if (stream.Position != stream.Length) throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      }
    }

    /// <summary>Checks serialized lengths before allocating protection metadata.</summary>
    private static byte[] ReadPart(BinaryReader reader) {
      var count = reader.ReadInt32();
      if (count <= 0 || count > 16384 || count > reader.BaseStream.Length - reader.BaseStream.Position)
        throw new InvalidDataException(NativeDomainCrypto.Unavailable);
      return reader.ReadBytes(count);
    }

    /// <summary>Clears a temporary secret buffer after use.</summary>
    internal static void Clear(byte[] value) {
      if (value != null) Array.Clear(value, 0, value.Length);
    }
  }
}
