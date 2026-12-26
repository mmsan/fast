using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace fast {
  // Scope MUST come from Host's admitted configured entry, never from browser/RPC identity fields.
  internal sealed class ConfigurationBrowserSessions {
    private readonly ConfigurationBrowserSessionStore store;
    private readonly Func<long> utc, monotonic;
    private readonly Func<string, string, bool> ownedWindow, embeddedWindow;
    private const long Ttl = 300000;
    private readonly object manualSaveGate = new object();
    private readonly Dictionary<string, string[]> manualSaveWindows = new Dictionary<string, string[]>(StringComparer.Ordinal);

    private static string ManualSaveKey(string scope, string origin, string windowId) =>
      scope + "\n" + origin + "\n" + windowId;
    internal void MarkManualApiSaveWindow(string scope, string origin, string windowId) {
      if (!ValidOrigin(origin) || !Regex.IsMatch(windowId ?? "", "^[a-f0-9]{64}$") ||
          !ownedWindow(WindowScope(scope, "apiDevices"), windowId))
        throw new InvalidOperationException("Invalid manual browser window");
      lock (manualSaveGate) {
        var closed = new List<string>();
        foreach (var item in manualSaveWindows)
          if (!ownedWindow(WindowScope(item.Value[0], "apiDevices"), item.Value[1])) closed.Add(item.Key);
        foreach (var key in closed) manualSaveWindows.Remove(key);
        if (manualSaveWindows.Count >= 32) throw new InvalidOperationException("Manual browser limit");
        manualSaveWindows[ManualSaveKey(scope, origin, windowId)] = new[] { scope, windowId };
      }
    }

    internal bool IsManualApiSaveWindow(string scope, string origin, string token, string csrf) {
      return store.Transaction<bool>(false, state => {
        var now = utc(); var ticks = monotonic();
        ConfigurationBrowserSessionStore.Record record;
        if (!Token(token) || !Token(csrf) || !Prepare(state, scope, now, ticks) ||
            !state.Records.TryGetValue(Digest(token), out record) ||
            record.Epoch != state.Epoch || !record.Active || record.Entry != "apiDevices" ||
            record.Origin != origin || record.WindowId == "" || record.ExpiresAt <= now || record.Deadline <= ticks ||
            !Equal(record.CsrfHash, Digest(csrf)) || !ownedWindow(WindowScope(scope, "apiDevices"), record.WindowId)) return false;
        lock (manualSaveGate)
          return manualSaveWindows.ContainsKey(ManualSaveKey(scope, origin, record.WindowId));
      });
    }
    [DllImport("kernel32.dll")] private static extern ulong GetTickCount64();
    internal ConfigurationBrowserSessions(ConfigurationBrowserSessionStore store, Func<long> utc = null, Func<long> monotonic = null)
      : this(store, utc, monotonic, null) { }
    internal ConfigurationBrowserSessions(ConfigurationBrowserSessionStore store, Func<long> utc, Func<long> monotonic, Func<string, string, bool> ownedWindow,
        Func<string, string, bool> embeddedWindow = null) {
      this.store = store ?? throw new ArgumentNullException(nameof(store));
      this.utc = utc ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
      // OS uptime survives Host/Node process replacement; a decrease fails closed.
      this.monotonic = monotonic ?? (() => checked((long)GetTickCount64()));
      this.ownedWindow = ownedWindow ?? ((scope, id) => false);
      this.embeddedWindow = embeddedWindow ?? ((scope, id) => false);
    }
    internal ConfigurationBrowserSessions() : this(ConfigurationBrowserSessionStore.CreateDefault(), null, null,
      ConfigurationBrowserLauncher.IsOwnedLeaseWindow, EmbeddedApiDeviceLease.IsRegistered) { }
    private static bool Token(string value) { return value != null && Regex.IsMatch(value, "^[A-Za-z0-9_-]{43}$"); }
    private static string Digest(string value) { using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(value))); }
    private static bool Equal(string a, string b) {
      if (a == null || b == null || a.Length != b.Length) return false;
      var different = 0; for (int i = 0; i < a.Length; i++) different |= a[i] ^ b[i]; return different == 0;
    }
    internal static bool ValidOrigin(string origin) {
      Uri address;
      return Uri.TryCreate(origin, UriKind.Absolute, out address) && address.IsLoopback &&
        (address.Scheme == "http" || address.Scheme == "https") && address.GetLeftPart(UriPartial.Authority) == origin;
    }
    // Called only by the Host's native new-open action before it requests a bootstrap ticket.
    // Ordinary browser RPCs cannot reach this recovery path.
    internal void PrepareTrustedLaunch(string scope) {
      store.Transaction(true, state => {
        var now = utc(); var ticks = monotonic();
        if (string.IsNullOrEmpty(scope)) throw new InvalidOperationException("Invalid browser scope");
        if (!state.Rejected && (state.Scope == "" || state.Scope == scope) && now >= state.ObservedUtc && ticks >= state.ObservedUptime) return false;
        state.Records.Clear(); state.Scope = scope; state.Epoch = FreshEpoch(); state.Revision = 0;
        state.ObservedUtc = now; state.ObservedUptime = ticks; state.Rejected = false; state.Dirty = true;
        return true;
      });
    }
    // Runs under Node admission's Sync lock BEFORE activating the new capability.
    // It persists a scope transition even when the new Node never sends a browser RPC.
    internal void OnNodeAdmitted(string scope) {
      store.Transaction(false, state => {
        if (string.IsNullOrEmpty(scope)) throw new InvalidOperationException("Invalid browser scope");
        // Do not activate another entry on unreadable state: later decryption must not revive an old scope.
        if (state.Rejected) throw new IOException("Browser recovery state unavailable");
        if (state.Scope == "" || state.Scope == scope) return false;
        state.Records.Clear(); state.Scope = scope; state.Epoch = FreshEpoch();
        state.ObservedUtc = utc(); state.ObservedUptime = monotonic(); state.Dirty = true;
        return true;
      });
    }
    private static long FreshEpoch() {
      var bytes = new byte[8];
      try {
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
        // A fresh positive namespace with counter headroom; no untrusted old epoch is reused.
        return (BitConverter.ToInt64(bytes, 0) & 0x3fffffffffffffffL) + 1;
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }
    private bool Prepare(ConfigurationBrowserSessionStore.State state, string scope, long now, long ticks) {
      if (state.Rejected || string.IsNullOrEmpty(scope) || (state.Scope != "" && state.Scope != scope) ||
          now < state.ObservedUtc || ticks < state.ObservedUptime) return false;
      var expired = new List<string>();
      foreach (var pair in state.Records) {
        var record = pair.Value;
        if (record.WindowId != "" ? !ownedWindow(WindowScope(scope, record.Entry), record.WindowId) : record.ExpiresAt <= now || record.Deadline <= ticks) expired.Add(pair.Key);
      }
      foreach (var key in expired) { state.Records.Remove(key); state.Dirty = true; }
      if (state.Dirty) { state.Scope = scope; state.ObservedUtc = now; state.ObservedUptime = ticks; }
      return true;
    }
    /// <summary>Maps a fixed browser entry to its native window marker, retaining the admitted base scope.</summary>
    private static string WindowScope(string scope, string entry) {
      if (entry != "" && entry != "apiDevices" && entry != "items") throw new InvalidOperationException("Invalid browser entry");
      return entry == "" ? scope : scope + "\n" + entry;
    }
    /// <summary>Returns only one live API window with a current protected enrollment; old unmanaged windows are ignored.</summary>
    internal string ActiveApiWindow(string scope, string origin) {
      return store.Transaction<string>(false, state => {
        if (!Prepare(state, scope, utc(), monotonic()) || state.Scope != scope) return null;
        string id = null;
        foreach (var record in state.Records.Values) {
          if (record.Entry != "apiDevices" || record.Origin != origin || embeddedWindow(WindowScope(scope, record.Entry), record.WindowId)) continue;
          // Do not launch a second bootstrap while the first may still set the shared cookie.
          if (!record.Active) throw new InvalidOperationException("The API device page is still opening. If it failed, close that page and open API device authorization from FastGoTo again.");
          if (id != null) throw new InvalidOperationException("API window identity is ambiguous");
          id = record.WindowId;
        }
        return id;
      });
    }
    /// <summary>Checks an enrolled native API window without renewing its short configuration data lease.</summary>
    internal bool IsActiveApiOwner(string scope, string owner) => ActiveApiOwnerWindow(scope, owner) != null;

    /// <summary>Returns the exact live window bound to a protected API browser owner.</summary>
    internal string ActiveApiOwnerWindow(string scope, string owner) {
      if(!Regex.IsMatch(owner??"","^[a-f0-9]{64}$"))return null;
      var digest=new byte[32];
      for(var i=0;i<digest.Length;i++)digest[i]=Convert.ToByte(owner.Substring(i*2,2),16);
      var key=Convert.ToBase64String(digest);
      return store.Transaction<string>(false,state=>{
        ConfigurationBrowserSessionStore.Record record;
        return Prepare(state,scope,utc(),monotonic()) && state.Scope==scope &&
          state.Records.TryGetValue(key,out record) && record.Epoch==state.Epoch &&
          record.Active && record.Entry=="apiDevices" && record.WindowId!="" ? record.WindowId : null;
      });
    }
    /// <summary>Check the exact items window enrollment without extending its short PC data lease.</summary>
    internal bool OwnsItems(string scope, string digest) {
      return store.Transaction<bool>(false, state =>
        Prepare(state, scope, utc(), monotonic()) && state.Scope == scope &&
        state.Records.TryGetValue(digest, out var record) && record.Epoch == state.Epoch &&
        record.Entry == "items" && !string.IsNullOrEmpty(record.WindowId));
    }

    // Only the existing successful one-use bootstrap path enrolls; recovery never does.
    internal void Enroll(string scope, string origin, string token, string csrf, long expiresAt) { EnrollWindow(scope, origin, token, csrf, expiresAt, ""); }
    internal void EnrollWindow(string scope, string origin, string token, string csrf, long expiresAt, string windowId, string entry = "") {
      var windowScope = WindowScope(scope, entry);
      if (entry != "" && windowId == "") throw new InvalidOperationException("Managed window proof required");
      if (windowId != "" && Regex.IsMatch(windowId, "^[a-f0-9]{64}$")) {
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!ownedWindow(windowScope, windowId) && wait.ElapsedMilliseconds < 2000) System.Threading.Thread.Sleep(25);
      }
      store.Transaction(true, state => {
        var now = utc(); var ticks = monotonic(); var remaining = expiresAt - now;
        if (!Prepare(state, scope, now, ticks) || !Token(token) || !Token(csrf) || !ValidOrigin(origin) || remaining <= 0 || remaining > Ttl ||
            windowId != "" && (!Regex.IsMatch(windowId, "^[a-f0-9]{64}$") || !ownedWindow(windowScope, windowId)))
          throw new InvalidOperationException("Browser session enrollment rejected");
        var key = Digest(token);
        if (state.Records.Count >= 32 || state.Records.ContainsKey(key)) throw new InvalidOperationException("Browser session limit or duplicate");
        state.Scope = scope; state.ObservedUtc = now; state.ObservedUptime = ticks; state.Dirty = true;
        state.Records.Add(key, new ConfigurationBrowserSessionStore.Record { TokenHash = key, Origin = origin, CsrfHash = Digest(csrf),
          ExpiresAt = expiresAt, Deadline = checked(ticks + remaining), Epoch = state.Epoch, WindowId = windowId, Entry = entry });
        return true;
      });
    }
    private long? Use(string scope, string origin, string token, string csrf, bool renew, bool revoke, Action<bool> windowState = null, string entry = "") {
      return store.Transaction<long?>(false, state => {
        var now = utc(); var ticks = monotonic(); ConfigurationBrowserSessionStore.Record record;
        if (!Prepare(state, scope, now, ticks) || state.Scope != scope || !Token(token) || !Token(csrf) ||
            !state.Records.TryGetValue(Digest(token), out record) || record.Epoch != state.Epoch ||
            record.Entry != entry || record.Origin != origin || !Equal(record.CsrfHash, Digest(csrf))) return null;
        // Expiry grants no data access. Only continuation of the still-owned native window can authorize a fresh short lease.
        if (!renew && (record.ExpiresAt <= now || record.Deadline <= ticks)) return null;
        windowState?.Invoke(record.WindowId != "");
        var activated = record.Entry == "apiDevices" && !record.Active && !revoke;
        if (activated) record.Active = true;
        if (revoke) { state.Records.Clear(); state.Epoch = checked(state.Epoch + 1); }
        if (renew) { record.ExpiresAt = checked(now + Ttl); record.Deadline = checked(ticks + Ttl); }
        if (revoke || renew || activated) { state.ObservedUtc = now; state.ObservedUptime = ticks; state.Dirty = true; }
        // Validation cannot renew, including after a restart or wall-clock change.
        return Math.Min(record.ExpiresAt, checked(now + Math.Max(0, record.Deadline - ticks)));
      });
    }
    internal long? Continue(string scope, string origin, string token, string csrf) { return Use(scope, origin, token, csrf, true, false); }
    internal long? ContinueWindow(string scope, string origin, string token, string csrf, out bool windowManaged, string entry = "") {
      var managed = false; var result = Use(scope, origin, token, csrf, true, false, value => managed = value, entry);
      windowManaged = managed; return result;
    }
    internal long? Validate(string scope, string origin, string token, string csrf, string entry = "") { return Use(scope, origin, token, csrf, false, false, null, entry); }
    internal bool Revoke(string scope, string origin, string token, string csrf, string entry = "") { return Use(scope, origin, token, csrf, false, true, null, entry).HasValue; }
  }
}
