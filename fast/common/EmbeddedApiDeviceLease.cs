using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace fast {
  /// <summary>Binds one embedded device bootstrap to its native window and captured Node admission.</summary>
  internal sealed class EmbeddedApiDeviceLease : IDisposable {
    private static readonly ConcurrentDictionary<string, EmbeddedApiDeviceLease> Leases =
      new ConcurrentDictionary<string, EmbeddedApiDeviceLease>(StringComparer.Ordinal);
    private static readonly Regex Asset = new Regex(@"^/config/assets/[A-Za-z0-9_.-]{1,128}$", RegexOptions.CultureInvariant);
    private const string Device = "/config/api-device.html";
    private const string Api = "/api/device-authorization";
    private readonly string scope, key;
    private readonly Func<bool> admissionIsCurrent;
    private readonly object lifetime = new object();
    private int disposed;

    /// <summary>Registers a validated one-use bootstrap before the embedded renderer can redeem it.</summary>
    internal EmbeddedApiDeviceLease(string baseScope, string address, int port, Func<bool> admissionIsCurrent) {
      Bootstrap = ConfigurationBrowserLauncher.ValidateBootstrap(address, port);
      Origin = Bootstrap.GetLeftPart(UriPartial.Authority);
      scope = baseScope + "\napiDevices";
      this.admissionIsCurrent = admissionIsCurrent;
      using (var sha = SHA256.Create()) {
        key = BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(Bootstrap.Fragment.Substring(8))))
          .Replace("-", "").ToLowerInvariant();
      }
      if (!IsCurrent || !Leases.TryAdd(key, this)) throw new InvalidOperationException("API_TLS_SESSION_EXPIRED");
    }

    internal Uri Bootstrap { get; }
    internal string Origin { get; }
    internal string ToolsAddress => Origin + Device + "#connection-tools";
    internal bool IsCurrent => Volatile.Read(ref disposed) == 0 && admissionIsCurrent();

    /// <summary>Recognizes only a registered in-process renderer without acquiring the Node or protected-store lock.</summary>
    internal static bool Owns(string scope, string id) =>
      IsRegistered(scope, id) && Leases.TryGetValue(id, out var lease) && lease.IsCurrent;

    /// <summary>Distinguishes embedded windows from independent Chrome and Edge windows.</summary>
    internal static bool IsRegistered(string scope, string id) =>
      id != null && Leases.TryGetValue(id, out var lease) && lease.scope == scope;

    /// <summary>Captures an embedded lease for use by one already authenticated Host effect.</summary>
    internal static EmbeddedApiDeviceLease Find(string scope, string id) =>
      id != null && Leases.TryGetValue(id, out var lease) && lease.scope == scope ? lease : null;

    /// <summary>Serializes an authorized effect with closing the corresponding tools page.</summary>
    internal void WithAuthority(Action effect) {
      lock (lifetime) {
        if (!IsCurrent) throw new InvalidOperationException("API_PAIR_OWNER_CLOSED");
        effect();
      }
    }

    /// <summary>Matches the exact issued bootstrap and clean app page, with no arbitrary query or redirect.</summary>
    internal bool IsBootstrap(string address) => string.Equals(address, Bootstrap.AbsoluteUri, StringComparison.Ordinal);
    internal bool IsDevicePage(string address) => string.Equals(address, Origin + Device, StringComparison.Ordinal);

    /// <summary>Bounds renderer requests to the exact loopback origin and the auxiliary device routes.</summary>
    internal bool AllowsRequest(string address, string method) {
      if (!IsCurrent || address == null || !address.StartsWith(Origin + "/", StringComparison.Ordinal) ||
          !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
          uri.GetLeftPart(UriPartial.Authority) != Origin || uri.UserInfo.Length != 0) return false;
      var path = uri.AbsolutePath;
      if (uri.Query.Length != 0) return false;
      if (method == "GET" || method == "HEAD")
        return path == "/config/bootstrap" || path == "/config/bootstrap.js" || path == "/config/startup.css" ||
          path == Device || Asset.IsMatch(path) || path == Api + "/devices" || path == Api + "/session" || path == Api + "/events";
      if (method != "POST") return false;
      switch (path) {
        case "/api/config/bootstrap":
        case Api + "/session/continue":
        case Api + "/devices/link":
        case Api + "/devices/certificate":
        case Api + "/devices/pair":
        case Api + "/devices/create":
        case Api + "/devices/rename":
        case Api + "/devices/pause":
        case Api + "/devices/resume":
        case Api + "/devices/rotate":
        case Api + "/devices/revoke": return true;
        default: return false;
      }
    }

    /// <summary>Revokes the protected window predicate before disposing the renderer.</summary>
    public void Dispose() {
      lock (lifetime) {
        if (Interlocked.Exchange(ref disposed, 1) == 0) Leases.TryRemove(key, out _);
      }
    }
  }
}

