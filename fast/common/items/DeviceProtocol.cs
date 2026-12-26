using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>A single bounded request/response channel. No transport retries a write.</summary>
  internal interface IDeviceChannel : IDisposable {
    byte[] Exchange(byte[] request, CancellationToken cancellation);
  }

  /// <summary>Verifies an ESP32 identity and binds one command to two fresh challenges.</summary>
  internal sealed class DeviceProtocol {
    internal const int MaxFrame = 512;
    private const string Protocol = "FGI1";
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly Regex CodePattern = new Regex(@"\A[A-Za-z0-9_.:-]{1,64}\z", RegexOptions.CultureInvariant);
    internal readonly string Id, Name;
    private readonly string requestId, challenge;
    private readonly byte[] publicKey;

    /// <summary>Recognizes the exact wire alphabet, including the colon allowed in hardware labels.</summary>
    internal static bool ValidCode(string value) {
      return value != null && CodePattern.IsMatch(value);
    }

    /// <summary>Identifies a device by the first 96 bits of its P-256 public key fingerprint.</summary>
    internal static string Fingerprint(byte[] xy) {
      if (xy == null || xy.Length != 64) throw new InvalidDataException();
      using var sha = SHA256.Create();
      return "FGT-" + BitConverter.ToString(sha.ComputeHash(xy), 0, 12).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Creates an exportable ephemeral host identity for the protected pairing record.</summary>
    internal static byte[] NewHostKey() {
      var parameters = new CngKeyCreationParameters { ExportPolicy = CngExportPolicies.AllowPlaintextExport };
      using var key = CngKey.Create(CngAlgorithm.ECDsaP256, null, parameters);
      return key.Export(CngKeyBlobFormat.EccPrivateBlob);
    }

    /// <summary>Produces a fresh random correlation value for each connection or local discovery round.</summary>
    internal static string Nonce() {
      var bytes = new byte[16];
      using var random = RandomNumberGenerator.Create();
      random.GetBytes(bytes);
      return BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    /// <summary>Serializes only bounded string arrays shared by USB, WebSocket and Bluetooth.</summary>
    private static byte[] Encode(params string[] fields) {
      var bytes = Utf8.GetBytes(JsonConvert.SerializeObject(fields, Formatting.None));
      if (bytes.Length > MaxFrame) throw new InvalidDataException();
      return bytes;
    }

    /// <summary>Rejects ambiguous JSON values, field separators, unknown versions and excess data.</summary>
    private static string[] Decode(byte[] bytes, int count) {
      if (bytes == null || bytes.Length == 0 || bytes.Length > MaxFrame) throw new InvalidDataException();
      using var input = new StringReader(Utf8.GetString(bytes));
      using var reader = new JsonTextReader(input) { MaxDepth = 1, DateParseHandling = DateParseHandling.None };
      var array = JArray.Load(reader);
      if (array.Count != count || reader.Read() || array.Any(x => x.Type != JTokenType.String)) throw new InvalidDataException();
      var fields = array.Select(x => (string)x).ToArray();
      if (fields[0] != Protocol || fields.Any(s => s.Any(c => c < '!' || c > '~'))) throw new InvalidDataException();
      return fields;
    }

    /// <summary>Verifies a fixed-width ECDSA signature using CNG's built-in P-256 validation.</summary>
    private static void Verify(byte[] xy, string[] fields, string requestSignature = null) {
      var signature = Convert.FromBase64String(fields[fields.Length - 1]);
      if (xy.Length != 64 || signature.Length != 64) throw new InvalidDataException();
      var blob = new byte[72];
      Buffer.BlockCopy(new byte[] { 69, 67, 83, 49, 32, 0, 0, 0 }, 0, blob, 0, 8);
      Buffer.BlockCopy(xy, 0, blob, 8, xy.Length);
      using var key = CngKey.Import(blob, CngKeyBlobFormat.EccPublicBlob);
      using var ecdsa = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 };
      var body = string.Join("\n", fields, 0, fields.Length - 1);
      if (requestSignature != null) body += "\n" + requestSignature;
      if (!ecdsa.VerifyData(Utf8.GetBytes(body), signature)) throw new InvalidDataException();
    }

    /// <summary>Requests signed local advertisements without transmitting inventory data or credentials.</summary>
    internal static byte[] Discover(string nonce) {
      return Encode(Protocol, "discover", nonce);
    }

    /// <summary>Checks a datagram against its observed sender before allowing any connection.</summary>
    internal static (string Id, string Transport) VerifyAdvertisement(byte[] bytes, string nonce, string address) {
      var fields = Decode(bytes, 6);
      if ((fields[1] != "ws" && fields[1] != "mqtt" && fields[1] != "http") ||
          fields[2] != nonce || fields[4] != address) throw new InvalidDataException();
      var key = Convert.FromBase64String(fields[3]);
      Verify(key, fields);
      return (Fingerprint(key), fields[1]);
    }

    /// <summary>Starts a new handshake and pins the peer before sending a host key or an item code.</summary>
    internal DeviceProtocol(IDeviceChannel channel, string expectedId, CancellationToken cancellation) {
      requestId = Nonce();
      var fields = Decode(channel.Exchange(Encode(Protocol, "hello", requestId), cancellation), 7);
      if (fields[1] != "hello" || fields[2] != requestId || !Regex.IsMatch(fields[5], @"\A[0-9a-f]{32}\z"))
        throw new InvalidDataException();
      publicKey = Convert.FromBase64String(fields[3]);
      Id = Fingerprint(publicKey);
      if (expectedId != null && expectedId != Id) throw new InvalidDataException();
      Verify(publicKey, fields);
      Name = Utf8.GetString(Convert.FromBase64String(fields[4]));
      if (!Regex.IsMatch(Name, @"\A[\p{L}\p{N} ._-]{1,32}\z") || string.IsNullOrWhiteSpace(Name)) throw new InvalidDataException();
      challenge = fields[5];
    }

    /// <summary>Issues a single operation. A successful store is only an acceptance, never a fabricated receipt.</summary>
    internal (string Code, string Receipt) Execute(IDeviceChannel channel, byte[] privateKey, string action,
        string code, string receipt, CancellationToken cancellation) {
      bool item = action == "flash" || action == "locate" || action == "stop" || action == "received";
      if (!item && action != "pair" && action != "status" && action != "store" ||
          (item ? !ValidCode(code) : code != "") || (action == "received" ? !ValidCode(receipt) : receipt != ""))
        throw new InvalidDataException();
      using var key = CngKey.Import(privateKey, CngKeyBlobFormat.EccPrivateBlob);
      using var signer = new ECDsaCng(key) { HashAlgorithm = CngAlgorithm.Sha256 };
      var publicBlob = key.Export(CngKeyBlobFormat.EccPublicBlob);
      if (publicBlob.Length != 72) throw new InvalidDataException();
      var fields = new[] { Protocol, action, requestId, challenge, Id, Convert.ToBase64String(publicBlob, 8, 64),
        code, action == "flash" ? "3000" : "0", receipt };
      var signature = Convert.ToBase64String(signer.SignData(Utf8.GetBytes(string.Join("\n", fields))));
      cancellation.ThrowIfCancellationRequested();
      var reply = Decode(channel.Exchange(Encode(fields.Concat(new[] { signature }).ToArray()), cancellation), 6);
      if (reply[1] != "ok" || reply[2] != requestId ||
          (reply[3] != "" || reply[4] != "") && (action != "status" || !ValidCode(reply[3]) || !ValidCode(reply[4])))
        throw new InvalidDataException();
      Verify(publicKey, reply, signature);
      return (reply[3], reply[4]);
    }
  }
}
