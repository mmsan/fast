using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using FastContracts;

namespace fast {
  /// <summary>Identifies a current-user CNG recipient key, or private XML from a legacy transport.</summary>
  internal sealed class LicenseTransportKey {
    public string Modulus { get; set; }
    public string KeyName { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public string PrivateKeyXml { get; set; }
  }

  /// <summary>Fields exposed only after authenticating the complete issuer receipt and any embedded grant.</summary>
  internal sealed class LicenseReceipt {
    internal byte[] Bytes { get; set; }
    internal int Kind { get; set; }
    internal long ServerTime { get; set; }
    internal string AuthId { get; set; }
    internal string Token { get; set; }
    internal string GrantIdentity { get; set; }
    internal long SubscriptionExpiresAt { get; set; }
    internal LicenseRegion RegisteredRegion { get; set; }
    internal bool PreviouslySubscribed { get; set; }
  }

  /// <summary>Owns fixed licensing transport cryptography without exposing host private keys to Core.</summary>
  internal static class LicenseTransportCodec {
    private const int Maximum = 4096;
    private const long MaximumTime = 253402300799L;
    private const string InvalidResponse = "LicenseServiceInvalidResponse";

    private const string KeyPrefix = "FastGoTo.License.Recipient.";
    private static readonly CngProvider KeyProvider = CngProvider.MicrosoftSoftwareKeyStorageProvider;

    /// <summary>Owns a freshly generated recipient until its reference is handed to durable storage.</summary>
    internal sealed class NewRecipient : IDisposable {
      private LicenseTransportKey pending;

      /// <summary>Creates a recipient only when the operation actually needs a fresh key.</summary>
      internal LicenseTransportKey Create() {
        if (pending != null) throw new InvalidOperationException();
        return pending = CreateKey();
      }

      /// <summary>Preserves the key once commit is possible, including an uncertain commit outcome.</summary>
      internal void Keep() {
        pending = null;
      }

      /// <summary>Removes only this operation's new, unpublished private key.</summary>
      public void Dispose() {
        if (pending == null) return;
        using (var stored = CngKey.Open(pending.KeyName, KeyProvider, CngKeyOpenOptions.Silent)) stored.Delete();
        pending = null;
      }
    }

    /// <summary>Creates a fresh non-exportable current-user key for a login or cross-region exchange.</summary>
    internal static LicenseTransportKey CreateKey() {
      var options = new CngKeyCreationParameters { Provider = KeyProvider, ExportPolicy = CngExportPolicies.None,
        KeyUsage = CngKeyUsages.Decryption | CngKeyUsages.Signing };
      options.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
      using (var stored = CngKey.Create(CngAlgorithm.Rsa, KeyPrefix + Guid.NewGuid().ToString("N"), options))
      using (var rsa = new RSACng(stored)) {
        return new LicenseTransportKey { KeyName = stored.KeyName, Modulus = Convert.ToBase64String(rsa.ExportParameters(false).Modulus) };
      }
    }

    /// <summary>Imports a validated legacy private key once under a name bound to its public modulus.</summary>
    internal static LicenseTransportKey MigrateKey(LicenseTransportKey key) {
      using (var rsa = ImportKey(key)) {
        if (key.PrivateKeyXml == null) return key;
        var digest = Hash(Convert.FromBase64String(key.Modulus));
        var name = KeyPrefix + BitConverter.ToString(digest).Replace("-", "").ToLowerInvariant();
        var result = new LicenseTransportKey { KeyName = name, Modulus = key.Modulus };
        if (!CngKey.Exists(name, KeyProvider)) {
          var blob = rsa.Key.Export(CngKeyBlobFormat.GenericPrivateBlob);
          try { PersistImportedKey(name, blob); }
          finally { Clear(blob); }
        }
        using (ImportKey(result)) return result;
      }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyNameBuffer { internal int Size, Type; internal IntPtr Data; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyBufferList { internal int Version, Count; internal IntPtr Buffers; }

    /// <summary>Requests a named current-user software KSP import without allowing overwrite or UI.</summary>
    private static void PersistImportedKey(string name, byte[] blob) {
      IntPtr provider = IntPtr.Zero, key = IntPtr.Zero, text = IntPtr.Zero, buffer = IntPtr.Zero;
      try {
        var status = NCryptOpenStorageProvider(out provider, KeyProvider.Provider, 0);
        if (status != 0) throw new CryptographicException(status);
        text = Marshal.StringToHGlobalUni(name);
        var entry = new KeyNameBuffer { Size = (name.Length + 1) * 2, Type = 45, Data = text };
        buffer = Marshal.AllocHGlobal(Marshal.SizeOf(entry));
        Marshal.StructureToPtr(entry, buffer, false);
        var list = new KeyBufferList { Count = 1, Buffers = buffer };
        var blobType = BitConverter.ToUInt32(blob, 0) == 0x33415352 ? "RSAFULLPRIVATEBLOB" : "RSAPRIVATEBLOB";
        status = NCryptImportKey(provider, IntPtr.Zero, blobType, ref list, out key, blob, blob.Length, 0x40);
        if (status != 0 && status != unchecked((int)0x8009000F)) throw new CryptographicException(status);
      } finally {
        if (key != IntPtr.Zero) NCryptFreeObject(key);
        if (provider != IntPtr.Zero) NCryptFreeObject(provider);
        Marshal.FreeHGlobal(buffer);
        Marshal.FreeHGlobal(text);
      }
    }

    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptOpenStorageProvider(out IntPtr provider, string name, int flags);
    [DllImport("ncrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int NCryptImportKey(IntPtr provider, IntPtr wrappingKey, string type, ref KeyBufferList parameters,
      out IntPtr key, byte[] data, int size, int flags);
    [DllImport("ncrypt.dll")]
    private static extern int NCryptFreeObject(IntPtr handle);

    /// <summary>Checks the complete private key and its canonical RSA-2048 modulus and fixed exponent.</summary>
    internal static bool ValidateKey(LicenseTransportKey key) {
      try {
        using (ImportKey(key)) return true;
      } catch (Exception error) when (error is InvalidDataException || error is CryptographicException ||
          error is XmlException || error is ArgumentException || error is FormatException) {
        return false;
      }
    }

    /// <summary>Recognizes only the provider's missing-key result for a well-formed Host recipient.</summary>
    internal static bool IsMissingKey(LicenseTransportKey key) {
      try {
        using (ImportKey(key)) return false;
      } catch (CryptographicException error) when (key?.KeyName != null && error.HResult == unchecked((int)0x80090016)) {
        return true;
      }
    }

    /// <summary>Decrypts bounded FGE1 with platform OAEP/GCM and authenticates its signed FGS1 content.</summary>
    internal static LicenseReceipt Decode(byte[] response, LicenseTransportKey key, LicenseRegion region,
      IList<LicensePublicKey> publicKeys) {
      if (response == null || response.Length < 605 || response.Length > Maximum ||
          !Magic(response, 0, "FGE1") || UInt16(response, 4) != 256) throw new InvalidDataException(InvalidResponse);
      var length = UInt16(response, 274);
      if (length < 313 || response.Length != 276 + length + 16) throw new InvalidDataException(InvalidResponse);
      byte[] secret = null, content = null, wrapped = null, nonce = null, cipher = null, tag = null, aad = null;
      try {
        wrapped = Slice(response, 6, 256);
        using (var rsa = ImportKey(key)) secret = rsa.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
        if (secret.Length != 32) throw new InvalidDataException(InvalidResponse);
        nonce = Slice(response, 262, 12);
        cipher = Slice(response, 276, length);
        tag = Slice(response, 276 + length, 16);
        var prefix = Encoding.ASCII.GetBytes("Fast.License.Response.v1");
        aad = new byte[prefix.Length + 276];
        Buffer.BlockCopy(prefix, 0, aad, 0, prefix.Length);
        Buffer.BlockCopy(response, 0, aad, prefix.Length, 276);
        content = DecryptGcm(secret, nonce, cipher, tag, aad);
        return ParseReceipt(content, key, region, publicKeys);
      } finally {
        Clear(secret); Clear(content); Clear(wrapped); Clear(nonce); Clear(cipher); Clear(tag); Clear(aad);
      }
    }

    /// <summary>Reauthenticates a canonical stored FGS1 receipt against its host-owned recipient key.</summary>
    internal static LicenseReceipt ReadReceipt(string response, LicenseTransportKey key, LicenseRegion region,
      IList<LicensePublicKey> publicKeys) {
      var bytes = Base64(response, 313, Maximum);
      try {
        // An issuer-signed receipt can still be authenticated after moving a DB without its private key.
        if (key?.KeyName != null) IsMissingKey(key);
        else using (ImportKey(key)) { }
        return ParseReceipt(bytes, key, region, publicKeys);
      } finally { Clear(bytes); }
    }

    /// <summary>Signs only the fixed fallback transcript bound to a challenge, grant, new key and region.</summary>
    internal static string Proof(LicenseTransportKey source, string challenge, string token,
      LicenseTransportKey target, LicenseRegion region) {
      CheckRegion(region);
      byte[] challengeBytes = null, tokenBytes = null, sourceModulus = null, targetModulus = null;
      byte[] sourceHash = null, tokenHash = null, targetHash = null, message = null, signature = null;
      try {
        challengeBytes = Base64(challenge, 32, 32);
        tokenBytes = Base64(token, 1, 1024);
        sourceModulus = Base64(source == null ? null : source.Modulus, 256, 256);
        targetModulus = Base64(target == null ? null : target.Modulus, 256, 256);
        sourceHash = Hash(sourceModulus);
        LicenseRegion registered, writer;
        long expiry;
        ReadGrant(tokenBytes, SignedLength(tokenBytes, "FGL2", 1024), null, sourceHash, null,
          out registered, out writer, out expiry);
        if (writer == region) throw new InvalidDataException(InvalidResponse);
        using (ImportKey(target)) { }
        using (var rsa = ImportKey(source)) {
          tokenHash = Hash(tokenBytes);
          targetHash = Hash(targetModulus);
          var prefix = Encoding.ASCII.GetBytes("Fast.License.Transfer.v1");
          message = new byte[prefix.Length + 32 + 32 + 32 + 1];
          Buffer.BlockCopy(prefix, 0, message, 0, prefix.Length);
          Buffer.BlockCopy(challengeBytes, 0, message, prefix.Length, 32);
          Buffer.BlockCopy(tokenHash, 0, message, prefix.Length + 32, 32);
          Buffer.BlockCopy(targetHash, 0, message, prefix.Length + 64, 32);
          message[message.Length - 1] = (byte)region;
          signature = rsa.SignData(message, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
          if (signature.Length != 256) throw new CryptographicException(InvalidResponse);
          return Convert.ToBase64String(signature);
        }
      } finally {
        Clear(challengeBytes); Clear(tokenBytes); Clear(sourceModulus); Clear(targetModulus); Clear(sourceHash);
        Clear(tokenHash); Clear(targetHash); Clear(message); Clear(signature);
      }
    }

    /// <summary>Imports only complete standard private XML, then verifies its public/private agreement.</summary>
    private static RSACng ImportKey(LicenseTransportKey key) {
      if (key?.KeyName != null) {
        var name = key.KeyName;
        if (key.PrivateKeyXml != null || !name.StartsWith(KeyPrefix, StringComparison.Ordinal) ||
            (name.Length != KeyPrefix.Length + 32 && name.Length != KeyPrefix.Length + 64) ||
            !System.Text.RegularExpressions.Regex.IsMatch(name.Substring(KeyPrefix.Length), @"\A[0-9a-f]+\z"))
          throw new InvalidDataException(InvalidResponse);
        using (var stored = CngKey.Open(name, KeyProvider, CngKeyOpenOptions.Silent)) {
          if (stored.IsMachineKey || stored.ExportPolicy != CngExportPolicies.None || stored.AlgorithmGroup != CngAlgorithmGroup.Rsa)
            throw new InvalidDataException(InvalidResponse);
          var owned = new RSACng(stored);
          try {
            var pub = owned.ExportParameters(false);
            if (owned.KeySize != 2048 || Convert.ToBase64String(pub.Modulus) != key.Modulus ||
                Convert.ToBase64String(pub.Exponent) != "AQAB") throw new InvalidDataException(InvalidResponse);
            return owned;
          } catch { owned.Dispose(); throw; }
        }
      }
      if (key == null || key.PrivateKeyXml == null || key.PrivateKeyXml.Length > 4096)
        throw new InvalidDataException(InvalidResponse);
      byte[] modulus = null, signature = null, probe = null;
      var parameters = new RSAParameters();
      RSACng rsa = null;
      try {
        modulus = Base64(key.Modulus, 256, 256);
        CheckModulus(modulus);
        using (var reader = XmlReader.Create(new StringReader(key.PrivateKeyXml), new XmlReaderSettings {
          DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 4096
        })) {
          if (!reader.Read() || reader.NodeType != XmlNodeType.Element || reader.Name != "RSAKeyValue" ||
              reader.HasAttributes || reader.IsEmptyElement) throw new InvalidDataException(InvalidResponse);
          reader.ReadStartElement("RSAKeyValue");
          parameters.Modulus = KeyPart(reader, "Modulus", 256);
          parameters.Exponent = KeyPart(reader, "Exponent", 3);
          parameters.P = KeyPart(reader, "P", 128);
          parameters.Q = KeyPart(reader, "Q", 128);
          parameters.DP = KeyPart(reader, "DP", 128);
          parameters.DQ = KeyPart(reader, "DQ", 128);
          parameters.InverseQ = KeyPart(reader, "InverseQ", 128);
          parameters.D = KeyPart(reader, "D", 256);
          if (reader.NodeType != XmlNodeType.EndElement || reader.Name != "RSAKeyValue")
            throw new InvalidDataException(InvalidResponse);
          reader.ReadEndElement();
          if (!reader.EOF) throw new InvalidDataException(InvalidResponse);
        }
        if (!Equal(modulus, parameters.Modulus) || parameters.Exponent[0] != 1 ||
            parameters.Exponent[1] != 0 || parameters.Exponent[2] != 1) throw new InvalidDataException(InvalidResponse);
        rsa = new RSACng();
        rsa.ImportParameters(parameters);
        if (rsa.KeySize != 2048) throw new InvalidDataException(InvalidResponse);
        probe = new byte[32];
        signature = rsa.SignHash(probe, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (signature.Length != 256 || !rsa.VerifyHash(probe, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
          throw new InvalidDataException(InvalidResponse);
        var result = rsa;
        rsa = null;
        return result;
      } finally {
        if (rsa != null) rsa.Dispose();
        Clear(modulus); Clear(signature); Clear(probe);
        Clear(parameters.Modulus); Clear(parameters.Exponent); Clear(parameters.P); Clear(parameters.Q);
        Clear(parameters.DP); Clear(parameters.DQ); Clear(parameters.InverseQ); Clear(parameters.D);
      }
    }

    /// <summary>Reads exactly one canonical fixed-size XML RSA component without attributes or nested data.</summary>
    private static byte[] KeyPart(XmlReader reader, string name, int length) {
      if (reader.NodeType != XmlNodeType.Element || reader.Name != name || reader.HasAttributes || reader.IsEmptyElement)
        throw new InvalidDataException(InvalidResponse);
      return Base64(reader.ReadElementContentAsString(), length, length);
    }

    /// <summary>Verifies the receipt before exposing kind, signed time or authorization fields.</summary>
    private static LicenseReceipt ParseReceipt(byte[] bytes, LicenseTransportKey key, LicenseRegion region,
      IList<LicensePublicKey> publicKeys) {
      CheckRegion(region);
      if (bytes == null || bytes.Length < 313) throw new InvalidDataException(InvalidResponse);
      var length = VerifySigned(bytes, "FGS1", Maximum, publicKeys);
      var currentFormat = Magic(bytes, 41, "FGR2");
      if (length < 47 || bytes[8] != (byte)region || !(currentFormat || Magic(bytes, 41, "FGR1")))
        throw new InvalidDataException(InvalidResponse);
      byte[] modulus = null, keyHash = null, receiptHash = null, auth = null, token = null;
      try {
        modulus = Base64(key == null ? null : key.Modulus, 256, 256);
        CheckModulus(modulus);
        keyHash = Hash(modulus);
        receiptHash = Slice(bytes, 9, 32);
        if (!Equal(keyHash, receiptHash)) throw new InvalidDataException(InvalidResponse);
        var kind = bytes[45];
        if (currentFormat && kind != 1 && kind != 2) throw new InvalidDataException(InvalidResponse);
        var time = BitConverter.ToInt64(bytes, 46);
        if (time < 0 || time > MaximumTime) throw new InvalidDataException(InvalidResponse);
        long expiry = 0;
        string grantIdentity = null;
        var registered = region;
        var previous = false;
        if (kind == 1 || kind == 2) {
          if (length < 96) throw new InvalidDataException(InvalidResponse);
          var tokenLength = UInt16(bytes, 102);
          if (tokenLength < 1 || tokenLength > 1024 || length != 96 + tokenLength)
            throw new InvalidDataException(InvalidResponse);
          auth = Slice(bytes, 54, 32);
          token = Slice(bytes, 104, tokenLength);
          LicenseRegion writer;
          grantIdentity = ReadGrant(token, VerifySigned(token, "FGL2", 1024, publicKeys), auth, keyHash, region,
            out registered, out writer, out expiry);
        } else if (kind == 3 || kind == 4 || kind == 6) {
          if (length != 78) throw new InvalidDataException(InvalidResponse);
          auth = Slice(bytes, 54, 32);
        } else if (kind == 5) {
          if (length != 47 || bytes[54] > 1) throw new InvalidDataException(InvalidResponse);
          previous = bytes[54] != 0;
        } else throw new InvalidDataException(InvalidResponse);
        return new LicenseReceipt {
          Bytes = (byte[])bytes.Clone(), Kind = kind, ServerTime = time,
          AuthId = auth == null ? null : Convert.ToBase64String(auth),
          Token = token == null ? null : Convert.ToBase64String(token), GrantIdentity = grantIdentity,
          SubscriptionExpiresAt = expiry, RegisteredRegion = registered, PreviouslySubscribed = previous
        };
      } finally {
        Clear(modulus); Clear(keyHash); Clear(receiptHash); Clear(auth); Clear(token);
      }
    }

    /// <summary>Checks the independently signed grant's exact identity, expiry and regional/key bindings.</summary>
    private static string ReadGrant(byte[] token, int length, byte[] expectedAuth, byte[] expectedKey,
      LicenseRegion? expectedWriter, out LicenseRegion registered, out LicenseRegion writer, out long expiry) {
      if (length < 78 || token[8] != 2) throw new InvalidDataException(InvalidResponse);
      var identityLength = UInt16(token, 9);
      if (identityLength < 1 || identityLength > 128 || length != 77 + identityLength)
        throw new InvalidDataException(InvalidResponse);
      for (var i = 11; i < 11 + identityLength; i++) {
        var c = token[i];
        if (!(c >= 'A' && c <= 'Z') && !(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '_' && c != '-')
          throw new InvalidDataException(InvalidResponse);
      }
      var offset = 11 + identityLength;
      var auth = Slice(token, offset, 32);
      var hash = Slice(token, offset + 40, 32);
      try {
        expiry = BitConverter.ToInt64(token, offset + 32);
        if (expiry < 0 || expiry > MaximumTime || token[offset + 72] > 1 || token[offset + 73] > 1 ||
            expectedAuth != null && !Equal(auth, expectedAuth) || !Equal(hash, expectedKey))
          throw new InvalidDataException(InvalidResponse);
        registered = (LicenseRegion)token[offset + 72];
        writer = (LicenseRegion)token[offset + 73];
        if (expectedWriter.HasValue && writer != expectedWriter.Value) throw new InvalidDataException(InvalidResponse);
        return Encoding.ASCII.GetString(token, 11, identityLength);
      } finally { Clear(auth); Clear(hash); }
    }

    /// <summary>Verifies the complete annual header/payload with only explicitly supplied RSA-2048 anchors.</summary>
    private static int VerifySigned(byte[] bytes, string magic, int maximum, IList<LicensePublicKey> publicKeys) {
      var length = SignedLength(bytes, magic, maximum);
      var year = UInt16(bytes, 4);
      if (publicKeys == null || publicKeys.Count < 1 || publicKeys.Count > 2) throw new InvalidDataException(InvalidResponse);
      LicensePublicKey selected = null;
      for (var i = 0; i < publicKeys.Count; i++) {
        var key = publicKeys[i];
        if (key == null || !key.Validate() || !LicenseVerificationRequest.ValidBase64(key.Modulus, 256, 256))
          throw new InvalidDataException(InvalidResponse);
        for (var j = 0; j < i; j++) if (publicKeys[j].KeyId == key.KeyId) throw new InvalidDataException(InvalidResponse);
        if (key.KeyId == year) selected = key;
      }
      if (selected == null) throw new InvalidDataException(InvalidResponse);
      byte[] modulus = null, message = null, signature = null;
      try {
        modulus = Base64(selected.Modulus, 256, 256);
        CheckModulus(modulus);
        message = Slice(bytes, 0, 8 + length);
        signature = Slice(bytes, 10 + length, 256);
        using (var rsa = new RSACng()) {
          rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = new byte[] { 1, 0, 1 } });
          if (rsa.KeySize != 2048 || !rsa.VerifyData(message, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException(InvalidResponse);
        }
        return length;
      } finally { Clear(modulus); Clear(message); Clear(signature); }
    }

    /// <summary>Rejects truncated, oversized, unknown-year and noncanonical signed containers.</summary>
    private static int SignedLength(byte[] bytes, string magic, int maximum) {
      if (bytes == null || bytes.Length < 266 || bytes.Length > maximum || !Magic(bytes, 0, magic))
        throw new InvalidDataException(InvalidResponse);
      var year = UInt16(bytes, 4);
      var length = UInt16(bytes, 6);
      if (year < 2000 || year > 9999 || bytes.Length != 8 + length + 258 || UInt16(bytes, 8 + length) != 256)
        throw new InvalidDataException(InvalidResponse);
      return length;
    }

    /// <summary>Decrypts one AES-256-GCM response with Windows CNG and clears every native buffer.</summary>
    private static byte[] DecryptGcm(byte[] secret, byte[] nonce, byte[] cipher, byte[] tag, byte[] aad) {
      IntPtr algorithm = IntPtr.Zero, key = IntPtr.Zero, keyObject = IntPtr.Zero;
      IntPtr nonceBuffer = IntPtr.Zero, tagBuffer = IntPtr.Zero, aadBuffer = IntPtr.Zero;
      var keyObjectLength = 0;
      var output = new byte[cipher.Length];
      var success = false;
      try {
        CheckStatus(BCryptOpenAlgorithmProvider(out algorithm, "AES", null, 0));
        var mode = Encoding.Unicode.GetBytes("ChainingModeGCM\0");
        CheckStatus(BCryptSetProperty(algorithm, "ChainingMode", mode, mode.Length, 0));
        var size = new byte[4];
        int written;
        CheckStatus(BCryptGetProperty(algorithm, "ObjectLength", size, size.Length, out written, 0));
        keyObjectLength = BitConverter.ToInt32(size, 0);
        if (written != 4 || keyObjectLength <= 0 || keyObjectLength > 65536) throw new CryptographicException(InvalidResponse);
        keyObject = Marshal.AllocHGlobal(keyObjectLength);
        CheckStatus(BCryptGenerateSymmetricKey(algorithm, out key, keyObject, keyObjectLength, secret, secret.Length, 0));
        nonceBuffer = NativeBuffer(nonce);
        tagBuffer = NativeBuffer(tag);
        aadBuffer = NativeBuffer(aad);
        var info = new AuthenticatedCipherInfo {
          Size = (uint)Marshal.SizeOf(typeof(AuthenticatedCipherInfo)), Version = 1,
          Nonce = nonceBuffer, NonceLength = (uint)nonce.Length, Tag = tagBuffer, TagLength = (uint)tag.Length,
          AuthData = aadBuffer, AuthDataLength = (uint)aad.Length
        };
        CheckStatus(BCryptDecrypt(key, cipher, cipher.Length, ref info, IntPtr.Zero, 0, output, output.Length, out written, 0));
        if (written != output.Length) throw new CryptographicException(InvalidResponse);
        success = true;
        return output;
      } finally {
        if (key != IntPtr.Zero) BCryptDestroyKey(key);
        ClearNative(keyObject, keyObjectLength);
        ClearNative(nonceBuffer, nonce.Length); ClearNative(tagBuffer, tag.Length); ClearNative(aadBuffer, aad.Length);
        if (algorithm != IntPtr.Zero) BCryptCloseAlgorithmProvider(algorithm, 0);
        if (!success) Clear(output);
      }
    }

    /// <summary>Copies bounded GCM metadata to an explicitly owned native buffer.</summary>
    private static IntPtr NativeBuffer(byte[] bytes) {
      var pointer = Marshal.AllocHGlobal(bytes.Length);
      try { Marshal.Copy(bytes, 0, pointer, bytes.Length); return pointer; }
      catch { ClearNative(pointer, bytes.Length); throw; }
    }

    /// <summary>Zeroes native key/GCM storage before freeing it, including after provider failures.</summary>
    private static void ClearNative(IntPtr pointer, int length) {
      if (pointer == IntPtr.Zero) return;
      try { for (var i = 0; i < length; i++) Marshal.WriteByte(pointer, i, 0); }
      finally { Marshal.FreeHGlobal(pointer); }
    }

    /// <summary>Converts native failures to a fixed error without exposing cryptographic material.</summary>
    private static void CheckStatus(int status) {
      if (status != 0) throw new CryptographicException(InvalidResponse);
    }

    /// <summary>Decodes only bounded canonical standard base64 and clears rejected buffers.</summary>
    private static byte[] Base64(string text, int minimum, int maximum) {
      if (text == null || text.Length > ((maximum + 2) / 3) * 4) throw new InvalidDataException(InvalidResponse);
      byte[] bytes = null;
      try {
        bytes = Convert.FromBase64String(text);
        if (bytes.Length < minimum || bytes.Length > maximum || Convert.ToBase64String(bytes) != text)
          throw new InvalidDataException(InvalidResponse);
        return bytes;
      } catch { Clear(bytes); throw; }
    }

    /// <summary>Requires a full unsigned 2048-bit odd RSA modulus.</summary>
    private static void CheckModulus(byte[] modulus) {
      if (modulus == null || modulus.Length != 256 || (modulus[0] & 128) == 0 || (modulus[255] & 1) == 0)
        throw new InvalidDataException(InvalidResponse);
    }

    /// <summary>Rejects unnamed regional values before cryptographic or transcript operations.</summary>
    private static void CheckRegion(LicenseRegion region) {
      if (region != LicenseRegion.China && region != LicenseRegion.Global) throw new InvalidDataException(InvalidResponse);
    }

    /// <summary>Computes the protocol's standard SHA-256 recipient/token commitments.</summary>
    private static byte[] Hash(byte[] bytes) {
      using (var sha = SHA256.Create()) return sha.ComputeHash(bytes);
    }

    /// <summary>Compares exact commitments without stopping at the first differing byte.</summary>
    private static bool Equal(byte[] first, byte[] second) {
      if (first == null || second == null || first.Length != second.Length) return false;
      var difference = 0;
      for (var i = 0; i < first.Length; i++) difference |= first[i] ^ second[i];
      return difference == 0;
    }

    /// <summary>Copies only a previously bounded binary field.</summary>
    private static byte[] Slice(byte[] bytes, int offset, int length) {
      if (bytes == null || offset < 0 || length < 0 || offset > bytes.Length - length) throw new InvalidDataException(InvalidResponse);
      var result = new byte[length];
      Buffer.BlockCopy(bytes, offset, result, 0, length);
      return result;
    }

    /// <summary>Checks a fixed ASCII wire marker without decoding arbitrary server text.</summary>
    private static bool Magic(byte[] bytes, int offset, string text) {
      if (bytes == null || offset < 0 || offset > bytes.Length - text.Length) return false;
      for (var i = 0; i < text.Length; i++) if (bytes[offset + i] != text[i]) return false;
      return true;
    }

    /// <summary>Reads the protocol's bounded little-endian unsigned length or annual key identifier.</summary>
    private static int UInt16(byte[] bytes, int offset) {
      if (offset < 0 || offset > bytes.Length - 2) throw new InvalidDataException(InvalidResponse);
      return bytes[offset] | bytes[offset + 1] << 8;
    }

    /// <summary>Erases a transient managed cryptographic or decrypted-content buffer.</summary>
    private static void Clear(byte[] bytes) {
      if (bytes != null) Array.Clear(bytes, 0, bytes.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AuthenticatedCipherInfo {
      internal uint Size, Version;
      internal IntPtr Nonce;
      internal uint NonceLength;
      internal IntPtr AuthData;
      internal uint AuthDataLength;
      internal IntPtr Tag;
      internal uint TagLength;
      internal IntPtr MacContext;
      internal uint MacContextLength, AadLength;
      internal ulong DataLength;
      internal uint Flags;
    }

    /// <summary>Opens the Windows AES algorithm provider.</summary>
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptOpenAlgorithmProvider(out IntPtr algorithm, string name, string implementation, int flags);

    /// <summary>Selects the provider's native GCM chaining mode.</summary>
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptSetProperty(IntPtr handle, string property, byte[] value, int length, int flags);

    /// <summary>Reads the native symmetric-key object size.</summary>
    [DllImport("bcrypt.dll", CharSet = CharSet.Unicode)]
    private static extern int BCryptGetProperty(IntPtr handle, string property, byte[] value, int length, out int written, int flags);

    /// <summary>Imports the transient AES key into an explicitly owned Windows key object.</summary>
    [DllImport("bcrypt.dll")]
    private static extern int BCryptGenerateSymmetricKey(IntPtr algorithm, out IntPtr key, IntPtr keyObject,
      int keyObjectLength, byte[] secret, int secretLength, int flags);

    /// <summary>Authenticates and decrypts one complete GCM ciphertext using Windows CNG.</summary>
    [DllImport("bcrypt.dll")]
    private static extern int BCryptDecrypt(IntPtr key, byte[] input, int inputLength, ref AuthenticatedCipherInfo info,
      IntPtr iv, int ivLength, [Out] byte[] output, int outputLength, out int written, int flags);

    /// <summary>Releases the platform AES key before its native backing storage is erased.</summary>
    [DllImport("bcrypt.dll")]
    private static extern int BCryptDestroyKey(IntPtr key);

    /// <summary>Closes the AES algorithm provider after all native key resources are released.</summary>
    [DllImport("bcrypt.dll")]
    private static extern int BCryptCloseAlgorithmProvider(IntPtr algorithm, int flags);
  }
}
