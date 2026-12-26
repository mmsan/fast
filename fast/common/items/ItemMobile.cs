using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>One time-limited inventory-only phone session. All methods run under the configuration admission gate.</summary>
  internal sealed class ItemMobile {
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly string generation, owner, origin, mode;
    private string code, peer, tokenHash;
    private int attempts;
    private long deadline, expiresAt;

    /// <summary>Identify the original enrolled window without retaining its bearer or CSRF.</summary>
    internal static string Digest(string value) {
      using var hash = SHA256.Create();
      return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>Accept only canonical private IPv4 addresses reported by the listener itself.</summary>
    private static bool Private(string value) {
      if (!IPAddress.TryParse(value, out var address) || address.ToString() != value) return false;
      var b = address.GetAddressBytes();
      return b.Length == 4 && (b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168);
    }

    /// <summary>Bind both the protocol and the exact LAN origin chosen on the PC.</summary>
    internal static bool ValidOrigin(string mode, string origin) {
      return (mode == "https" || mode == "http") && Uri.TryCreate(origin, UriKind.Absolute, out var url) &&
        url.Scheme == mode && Private(url.Host) && url.Port > 0 && url.UserInfo == "" &&
        url.GetLeftPart(UriPartial.Authority) == origin;
    }

    /// <summary>Create a new single-use code with no bias from the fixed digit range.</summary>
    internal ItemMobile(string generation, string owner, string mode, string origin) {
      if (!ValidOrigin(mode, origin)) throw new ArgumentException();
      this.generation = generation;
      this.owner = owner;
      this.mode = mode;
      this.origin = origin;
      using var random = RandomNumberGenerator.Create();
      var bytes = new byte[4];
      uint n;
      do { random.GetBytes(bytes); n = BitConverter.ToUInt32(bytes, 0); } while (n >= 4200000000U);
      code = (n % 100000000).ToString("D8", CultureInfo.InvariantCulture);
      ExpireAfter(300000);
    }

    /// <summary>Use both elapsed time and UTC so a clock rollback never extends a grant.</summary>
    private void ExpireAfter(long milliseconds) {
      deadline = clock.ElapsedMilliseconds + milliseconds;
      expiresAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + milliseconds;
    }

    /// <summary>Reject expired grants, exhausted codes and replaced or closed native windows.</summary>
    internal bool Active(string currentGeneration, Func<string, bool> owns) {
      return attempts < 5 && generation == currentGeneration && clock.ElapsedMilliseconds < deadline &&
        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < expiresAt && owns(owner);
    }

    /// <summary>Never return a login code or bearer to a different desktop session.</summary>
    internal JObject Status(string requester) {
      return requester != owner ? Disabled() : new JObject { ["mode"] = mode, ["code"] = code,
        ["connected"] = tokenHash != null, ["expiresAt"] = expiresAt, ["mobileOrigin"] = origin };
    }

    /// <summary>Return a closed state without leaking prior access details.</summary>
    internal static JObject Disabled() {
      return new JObject { ["mode"] = "off", ["code"] = "", ["connected"] = false,
        ["expiresAt"] = 0, ["mobileOrigin"] = "" };
    }

    /// <summary>Let the listener stop advertising without a browser renewal or a grant.</summary>
    internal JObject Probe(string target) {
      return new JObject { ["active"] = target == origin, ["expiresAt"] = target == origin ? expiresAt : 0 };
    }

    /// <summary>Compare fixed-width code or token digests without prefix-dependent exits.</summary>
    private static bool Match(string a, string b) {
      if (a == null || b == null || a.Length != b.Length) return false;
      var different = 0;
      for (var i = 0; i < a.Length; i++) different |= a[i] ^ b[i];
      return different == 0;
    }

    /// <summary>Consume the code once and disclose the new token to that peer only.</summary>
    internal JObject Login(string target, string remote, string supplied) {
      if (origin != target || !Private(remote) || tokenHash != null || attempts >= 5) return Denied();
      if (!Match(code, supplied)) {
        attempts++;
        return Denied();
      }
      var bytes = new byte[32];
      using var random = RandomNumberGenerator.Create();
      random.GetBytes(bytes);
      var token = Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
      tokenHash = Digest(token);
      code = "";
      peer = remote;
      ExpireAfter(3600000);
      return new JObject { ["token"] = token, ["expiresAt"] = expiresAt };
    }

    /// <summary>Never accept a PC/API credential or an HTTP downgrade of an HTTPS login.</summary>
    internal bool Allows(string target, string remote, string token) {
      return origin == target && peer == remote && tokenHash != null &&
        Regex.IsMatch(token, @"\A[A-Za-z0-9_-]{43}\z") && Match(tokenHash, Digest(token));
    }

    /// <summary>Return one failure shape for a wrong code, expired grant or wrong peer.</summary>
    internal static JObject Denied() {
      return new JObject { ["rejected"] = "UNAUTHENTICATED" };
    }
  }
}
