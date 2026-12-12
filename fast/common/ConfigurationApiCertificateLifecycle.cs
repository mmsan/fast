using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Newtonsoft.Json.Linq;

namespace fast {
  // Native-only issuer. Never register these methods as a script/browser RPC.
  // CA keys stay in Host DPAPI storage; only an admitted runtime receives a leaf key.
  internal sealed class ConfigurationApiCertificateLifecycle : IDisposable {
    private readonly object gate = new object();
    private Leaf currentLeaf;
    private string currentSanSet;
    private readonly Func<IEnumerable<IPAddress>> readLocalAddresses;
    private readonly Action<string> requireActiveIdentity;
    private readonly Func<DateTimeOffset> clock;
    private readonly Func<IPAddress, bool> isAssignedLocalAddress;
    private bool disposed;
    private string backupVerifiedFingerprint;
    internal ConfigurationApiCertificateLifecycle(Action<string> requireActiveIdentity,
        Func<DateTimeOffset> clock = null, Func<IPAddress, bool> isAssignedLocalAddress = null,
        Func<IEnumerable<IPAddress>> readLocalAddresses = null) {
      this.requireActiveIdentity = requireActiveIdentity ?? throw new ArgumentNullException(nameof(requireActiveIdentity));
      this.clock = clock ?? (() => DateTimeOffset.UtcNow);
      this.readLocalAddresses = readLocalAddresses ?? (() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address));
      this.isAssignedLocalAddress = isAssignedLocalAddress ?? (ip => IPAddress.IsLoopback(ip) ||
        NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
          .Any(n => n.GetIPProperties().UnicastAddresses.Any(a => a.Address.Equals(ip))));
    }

    // Explicit native setup only. A missing/unreadable CA during startup NEVER calls this.
    // Native setup must distinguish a new installation from lost/rolled-back user data.
    internal void CreateNewIdentity(Action authorizeFreshInstallation, Action<Action> guardedChange) {
      lock (gate) {
        ThrowIfDisposed();
        if (authorizeFreshInstallation == null || guardedChange == null) throw new InvalidOperationException("API_CA_SETUP_CONFIRMATION_REQUIRED");
        authorizeFreshInstallation();
        var existing = ConfigurationRuntimeBridge.ReadApiIdentityForNativeIssuer();
        if (existing != null) { existing.Remove("pfx"); throw new InvalidOperationException("API_IDENTITY_EXISTS"); }
        ConfigurationRuntimeBridge.ApiIdentityHistoryLease history = null;
        try { guardedChange(() => { history = ConfigurationRuntimeBridge.ProveFreshApiIdentityHistory(authorizeFreshInstallation); }); }
        catch { history?.Dispose(); throw; }
        if (history == null) throw new InvalidOperationException("API_TLS_HISTORY_UNVERIFIABLE");
        using (history) WithNewIdentity(identity => {
          guardedChange(() => ConfigurationRuntimeBridge.CommitNewApiIdentity(identity, history, authorizeFreshInstallation));
          backupVerifiedFingerprint = (string)identity["fingerprint"];
        });
      }
    }

    /// <summary>Generates one independent CA and keeps its transient PFX within the synchronous protected write.</summary>
    internal void WithNewIdentity(Action<JObject> write) {
      var now = clock();
      using (var rsa = new RSACng(3072)) {
        if (rsa.KeySize != 3072) throw new CryptographicException("API_CA_KEY_SIZE_INVALID");
        var request = new CertificateRequest("CN=FastGoTo Local CA", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        using (var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(10))) {
          var pfx = certificate.Export(X509ContentType.Pfx);
          var identity = new JObject { ["format"] = 1, ["fingerprint"] = Fingerprint(certificate), ["pfx"] = Convert.ToBase64String(pfx) };
          try { write(identity); }
          finally { identity.Remove("pfx"); Array.Clear(pfx, 0, pfx.Length); }
        }
      }
    }

    /// <summary>Admits only the currently leased, authenticated snapshot verified by native CA setup.</summary>
    internal void PrepareReplacementLeaf(ConfigurationRuntimeBridge.ApiIdentityHistoryLease proof, string address) {
      proof.Revalidate();
      backupVerifiedFingerprint = proof.LatestFingerprint ?? throw new InvalidOperationException("API_CA_VERIFIED_BACKUP_REQUIRED");
      using (var leaf = GetLeaf(address, fingerprint => {
        if (fingerprint != proof.LatestFingerprint) throw new InvalidOperationException("API_CA_VERIFIED_BACKUP_REQUIRED");
        proof.Revalidate();
      })) { }
    }

    // Call on enable/startup before admitting TLS. Never marks backup complete on a timer.
    internal void VerifyProtectedBackup() {
      lock (gate) {
        ThrowIfDisposed(); backupVerifiedFingerprint = null;
        var identity = ConfigurationRuntimeBridge.ReadApiIdentityForNativeIssuer();
        if (identity == null) throw new InvalidOperationException("API_CA_MISSING_RECOVERY_REQUIRED");
        try {
          requireActiveIdentity((string)identity["fingerprint"]);
          ConfigurationRuntimeBridge.RetryApiIdentityBackup();
          backupVerifiedFingerprint = (string)identity["fingerprint"];
        } finally { identity.Remove("pfx"); }
      }
    }

    // Call at listener startup, actual local-address changes, and a daily renewal timer.
    // Return value owns copied leaf-only buffers; caller disposes after setSecureContext.
    // One in-memory server certificate covers the current local address set; the listener address remains separately authorized.
    internal LeafMaterial GetLeaf(string localAddress) {
      return GetLeaf(localAddress, requireActiveIdentity);
    }

    /// <summary>Issues for the active local grant or the privately verified transition, before listener admission.</summary>
    private LeafMaterial GetLeaf(string localAddress, Action<string> requireActive) {
      lock (gate) {
        ThrowIfDisposed();
        var ip = ParseAddress(localAddress);
        if (!isAssignedLocalAddress(ip)) throw new InvalidOperationException("API_TLS_ADDRESS_NOT_ASSIGNED");
        var address = ip.ToString();
        var addresses = SnapshotAddresses(ip, readLocalAddresses());
        var sanSet = string.Join(",", addresses.Select(item => item.ToString()));
        var identity = ConfigurationRuntimeBridge.ReadApiIdentityForNativeIssuer();
        if (identity == null) throw new InvalidOperationException("API_CA_MISSING_RECOVERY_REQUIRED");
        byte[] pfx = null;
        try {
          var fingerprint = (string)identity["fingerprint"];
          if (fingerprint != backupVerifiedFingerprint) throw new InvalidOperationException("API_CA_VERIFIED_BACKUP_REQUIRED");
          requireActive(fingerprint); // Unknown/revoked history must reject, including cached leaves.
          pfx = Convert.FromBase64String((string)identity["pfx"]);
          identity.Remove("pfx");
          using (var ca = new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.EphemeralKeySet)) {
            var now = clock();
            if (ca.NotBefore.ToUniversalTime() > now.UtcDateTime || ca.NotAfter.ToUniversalTime() <= now.AddDays(31).UtcDateTime)
              throw new InvalidOperationException("API_CA_REENROLLMENT_REQUIRED");
            if (currentLeaf != null && currentLeaf.Address == address && currentLeaf.Fingerprint == fingerprint &&
                currentSanSet == sanSet && currentLeaf.NotBefore <= now &&
                currentLeaf.NotAfter > now.AddDays(30)) return currentLeaf.Copy();
            var replacement = Issue(ca, ip, addresses, fingerprint, now);
            // Swap only after issuance. Keep at most one cached server key, never write a leaf to disk.
            currentLeaf?.Dispose();
            currentLeaf = replacement;
            currentSanSet = sanSet;
            return replacement.Copy();
          }
        } finally { identity.Remove("pfx"); if (pfx != null) Array.Clear(pfx, 0, pfx.Length); }
      }
    }

    // Native prepares the public download artifact. No private material returned and no issuance.
    internal byte[] GetPublicCaDer() {
      lock (gate) {
        ThrowIfDisposed();
        var identity = ConfigurationRuntimeBridge.ReadApiIdentityForNativeIssuer();
        if (identity == null) throw new InvalidOperationException("API_CA_MISSING_RECOVERY_REQUIRED");
        byte[] pfx = null;
        try {
          var fingerprint = (string)identity["fingerprint"];
          if (fingerprint != backupVerifiedFingerprint) throw new InvalidOperationException("API_CA_VERIFIED_BACKUP_REQUIRED");
          requireActiveIdentity(fingerprint);
          pfx = Convert.FromBase64String((string)identity["pfx"]); identity.Remove("pfx");
          using (var ca = new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.EphemeralKeySet))
            return ca.Export(X509ContentType.Cert);
        } finally { identity.Remove("pfx"); if (pfx != null) Array.Clear(pfx, 0, pfx.Length); }
      }
    }

    private static IPAddress ParseAddress(string text) {
      IPAddress ip;
      if (string.IsNullOrWhiteSpace(text) || text.Contains("%") || !IPAddress.TryParse(text, out ip))
        throw new ArgumentException("API_TLS_IP_REQUIRED");
      if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
      if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.Broadcast) ||
          ip.IsIPv6Multicast || (ip.AddressFamily == AddressFamily.InterNetwork && ip.GetAddressBytes()[0] >= 224))
        throw new ArgumentException("API_TLS_UNICAST_IP_REQUIRED");
      return ip;
    }

    private static IPAddress[] SnapshotAddresses(IPAddress bound, IEnumerable<IPAddress> local) {
      var addresses = new HashSet<IPAddress> { bound };
      foreach (var raw in local) {
        if (raw == null || raw.AddressFamily == AddressFamily.InterNetworkV6 && raw.ScopeId != 0) continue;
        try { addresses.Add(ParseAddress(raw.ToString())); }
        catch (ArgumentException) { /* Skip non-unicast interface addresses. */ }
        // Preserve the existing pipe frame ceiling: never silently omit valid addresses.
        if (addresses.Count > 128) throw new InvalidOperationException("API_TLS_SAN_LIMIT");
      }
      return addresses.OrderBy(a => a.ToString(), StringComparer.Ordinal).ToArray();
    }

    private static Leaf Issue(X509Certificate2 ca, IPAddress ip, IPAddress[] addresses, string fingerprint, DateTimeOffset now) {
      using (var rsa = new RSACng(2048)) {
        if (rsa.KeySize != 2048) throw new CryptographicException("API_TLS_KEY_SIZE_INVALID");
        var request = new CertificateRequest("CN=FastGoTo Local API", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        // GeneralNames SEQUENCE with iPAddress context-specific tag 7, actual 4/16 address bytes.
        request.CertificateExtensions.Add(new X509Extension("2.5.29.17", Der(0x30, addresses.SelectMany(item => Der(0x87, item.GetAddressBytes())).ToArray()), false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var start = now.AddMinutes(-5);
        if (start.UtcDateTime < ca.NotBefore.ToUniversalTime()) start = new DateTimeOffset(ca.NotBefore.ToUniversalTime());
        var end = start.AddDays(397); // Entire encoded validity, including clock skew, <=397 days.
        if (end.UtcDateTime > ca.NotAfter.ToUniversalTime()) end = new DateTimeOffset(ca.NotAfter.ToUniversalTime());
        var serial = new byte[16]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(serial);
        serial[0] = (byte)((serial[0] & 0x7f) | 1);
        using (var certificate = request.Create(ca, start, end, serial)) {
          return new Leaf { Fingerprint = fingerprint, NotBefore = start, NotAfter = end,
            Certificate = Pem("CERTIFICATE", certificate.RawData), Key = ExportRsaPem(rsa),
            PublicCa = Pem("CERTIFICATE", ca.RawData), Address = ip.ToString() };
        }
      }
    }

    // .NET Framework 4.8 has no ExportRSAPrivateKey/ExportPkcs8PrivateKey helpers.
    private static byte[] ExportRsaPem(RSA rsa) {
      var p = rsa.ExportParameters(true);
      byte[][] values = { new byte[] { 0 }, p.Modulus, p.Exponent, p.D, p.P, p.Q, p.DP, p.DQ, p.InverseQ };
      byte[] body = null, encoded = null;
      var integers = new List<byte[]>();
      try {
        foreach (var value in values) {
          var stripped = value.SkipWhile(b => b == 0).ToArray();
          if (stripped.Length == 0) stripped = new byte[] { 0 };
          if ((stripped[0] & 0x80) != 0) stripped = new byte[] { 0 }.Concat(stripped).ToArray();
          integers.Add(Der(0x02, stripped)); Array.Clear(stripped, 0, stripped.Length);
        }
        body = integers.SelectMany(b => b).ToArray(); encoded = Der(0x30, body);
        return Pem("RSA PRIVATE KEY", encoded);
      } finally {
        foreach (var value in values) if (value != null) Array.Clear(value, 0, value.Length);
        foreach (var value in integers) Array.Clear(value, 0, value.Length);
        if (body != null) Array.Clear(body, 0, body.Length);
        if (encoded != null) Array.Clear(encoded, 0, encoded.Length);
      }
    }
    private static byte[] Der(byte tag, byte[] bytes) {
      using (var output = new MemoryStream()) {
        output.WriteByte(tag);
        if (bytes.Length < 128) output.WriteByte((byte)bytes.Length);
        else {
          var length = BitConverter.GetBytes(bytes.Length).Reverse().SkipWhile(b => b == 0).ToArray();
          output.WriteByte((byte)(0x80 | length.Length)); output.Write(length, 0, length.Length);
        }
        output.Write(bytes, 0, bytes.Length); return output.ToArray();
      }
    }
    private static byte[] Pem(string label, byte[] der) {
      // Managed strings cannot be wiped; keep lifetime local and never log.
      return Encoding.ASCII.GetBytes("-----BEGIN " + label + "-----\n" +
        Convert.ToBase64String(der, Base64FormattingOptions.InsertLineBreaks) + "\n-----END " + label + "-----\n");
    }
    private static string Fingerprint(X509Certificate2 certificate) {
      using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(certificate.RawData)).Replace("-", "");
    }
    private void ThrowIfDisposed() { if (disposed) throw new ObjectDisposedException(nameof(ConfigurationApiCertificateLifecycle)); }
    public void Dispose() { lock (gate) { currentLeaf?.Dispose(); currentLeaf = null; currentSanSet = null; disposed = true; } }
    private sealed class Leaf : LeafMaterial {
      internal LeafMaterial Copy() => new LeafMaterial { Address = Address, Fingerprint = Fingerprint,
        NotBefore = NotBefore, NotAfter = NotAfter, Certificate = (byte[])Certificate.Clone(), Key = (byte[])Key.Clone(), PublicCa = (byte[])PublicCa.Clone() };
    }
    internal class LeafMaterial : IDisposable {
      internal string Address, Fingerprint;
      internal DateTimeOffset NotBefore, NotAfter;
      internal byte[] Certificate, Key, PublicCa;
      public void Dispose() { if (Key != null) Array.Clear(Key, 0, Key.Length); Key = null; }
    }
  }
}
