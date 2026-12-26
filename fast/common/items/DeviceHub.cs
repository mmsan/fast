using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

namespace fast {
  /// <summary>UI-safe metadata. Unpaired candidates have a link but are never operational.</summary>
  internal sealed class DeviceInfo {
    public string Id { get; internal set; }
    public string Name { get; internal set; }
    public string Link { get; internal set; }
    public bool Online { get; internal set; }
    public bool Paired { get; internal set; }
    internal long Epoch { get; set; }
  }

  /// <summary>Persists the exact pairing key before trying enrollment. Lost acknowledgments never rotate it.</summary>
  internal sealed class DeviceBinding {
    private const string StoreKey = "items:device-bindings:v1";
    private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("FastGoTo.Inventory.PairedDevices.v1");
    public string Id, Name;
    public byte[] ProtectedKey;
    public bool Paired;

    /// <summary>Open a validated, short-lived signing key on the Host only.</summary>
    internal byte[] OpenKey() {
      return ProtectedData.Unprotect(ProtectedKey, Encoding.ASCII.GetBytes("FGI1:" + Id), DataProtectionScope.CurrentUser);
    }

    /// <summary>Read the protected binding set or reserve/confirm a single binding in the same transaction.</summary>
    internal static DeviceBinding[] Load(DeviceProtocol peer = null, DeviceBinding confirmed = null) {
      return SqliteStore.ProtectedTransaction((db, tx) => {
        var bytes = SqliteStore.ReadProtectedBlob(db, tx, StoreKey);
        var bindings = new List<DeviceBinding>();
        if (bytes != null) {
          if (bytes.Length > 128 * 1024) throw new InvalidDataException();
          var plain = ProtectedData.Unprotect(bytes, Purpose, DataProtectionScope.CurrentUser);
          try {
            bindings = JsonConvert.DeserializeObject<List<DeviceBinding>>(Encoding.UTF8.GetString(plain),
              new JsonSerializerSettings { MissingMemberHandling = MissingMemberHandling.Error, MaxDepth = 4 });
          } finally { Array.Clear(plain, 0, plain.Length); }
          if (bindings == null || bindings.Count > 64 || bindings.Any(x => x == null || x.Id == null ||
            !Regex.IsMatch(x.Id, @"\AFGT-[0-9a-f]{24}\z") || string.IsNullOrEmpty(x.Name) || x.Name.Length > 32 ||
            x.ProtectedKey == null || x.ProtectedKey.Length == 0 || x.ProtectedKey.Length > 1024) ||
            bindings.Select(x => x.Id).Distinct().Count() != bindings.Count) throw new InvalidDataException();
        }
        if (peer == null) return bindings.ToArray();
        var binding = bindings.SingleOrDefault(x => x.Id == peer.Id);
        if (confirmed != null) {
          if (binding == null || !binding.ProtectedKey.SequenceEqual(confirmed.ProtectedKey)) throw new InvalidDataException();
          binding.Paired = true;
          binding.Name = peer.Name;
        } else {
          if (binding != null) return bindings.ToArray();
          if (bindings.Count >= 64) throw new InvalidDataException();
          byte[] key = DeviceProtocol.NewHostKey();
          try {
            bindings.Add(new DeviceBinding {
              Id = peer.Id, Name = peer.Name, ProtectedKey = ProtectedData.Protect(key, Encoding.ASCII.GetBytes("FGI1:" + peer.Id),
                DataProtectionScope.CurrentUser)
            });
          } finally { Array.Clear(key, 0, key.Length); }
        }
        var encoded = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(bindings));
        try {
          SqliteStore.WriteProtectedBlob(db, tx, StoreKey, ProtectedData.Protect(encoded, Purpose, DataProtectionScope.CurrentUser));
        } finally { Array.Clear(encoded, 0, encoded.Length); }
        return bindings.ToArray();
      });
    }
  }

  /// <summary>Coordinates product-specific discovery, session lifetime and bounded non-replayed operations.</summary>
  internal static class DeviceHub {
    private static readonly object Lifecycle = new object();
    private static volatile Session current;
    private static long nextEpoch = DateTime.UtcNow.Ticks;

    /// <summary>Begin listening for paired devices. The receiver must return only after durable, idempotent storage.</summary>
    internal static void Start(Action<string, string> received) {
      if (received == null) throw new ArgumentNullException(nameof(received));
      lock (Lifecycle) {
        if (current != null) return;
        var session = new Session(received);
        current = session;
        Task.Run(session.Poll);
      }
    }

    /// <summary>Request a bounded window for finding nearby unpaired devices.</summary>
    internal static void Discover() {
      current?.Discover();
    }

    /// <summary>Stop discovery and suppress late completions without blocking shutdown on a native driver.</summary>
    internal static void Stop() {
      lock (Lifecycle) {
        var old = current;
        current = null;
        old?.Shutdown();
      }
    }

    /// <summary>Read only cached state, never opening a connection from an inventory rendering path.</summary>
    internal static IEnumerable<DeviceInfo> Snapshot() {
      return current?.Snapshot() ?? Array.Empty<DeviceInfo>();
    }

    /// <summary>Enroll the selected candidate only after the controller accepts the physical pairing gesture.</summary>
    internal static bool Pair(string deviceId) {
      return current?.Dispatch(deviceId, "pair", "") == true;
    }

    /// <summary>Return true only for a verified acceptance. False can mean an uncertain outcome, not permission to retry.</summary>
    internal static bool Send(string deviceId, string code, string action) {
      if (action == "store") {
        if (!string.IsNullOrEmpty(code)) return false;
      } else if ((action != "locate" && action != "flash" && action != "stop") || !DeviceProtocol.ValidCode(code)) {
        return false;
      }
      return current?.Dispatch(deviceId, action, code ?? "") == true;
    }

    /// <summary>Owns discovery and all in-flight operations for one Host lifetime.</summary>
    private sealed class Session {
      private sealed class Seen {
        internal DeviceLink Link;
        internal string Id, Name;
        internal long SeenAt, Epoch;
      }

      private readonly object gate = new object();
      private readonly Dictionary<string, Seen> routes = new Dictionary<string, Seen>();
      private readonly Dictionary<string, DeviceBinding> paired = new Dictionary<string, DeviceBinding>();
      private readonly HashSet<string> active = new HashSet<string>();
      private readonly HashSet<string> delivering = new HashSet<string>();
      private readonly Stopwatch clock = Stopwatch.StartNew();
      private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
      private readonly SemaphoreSlim wake = new SemaphoreSlim(0, 1);
      private readonly Action<string, string> callback;
      private long discoveryUntil;

      /// <summary>Bind this generation to the inventory receiver supplied by the Host.</summary>
      internal Session(Action<string, string> received) {
        callback = received;
      }

      /// <summary>Wake the discovery loop for an authorized pairing view.</summary>
      internal void Discover() {
        lock (gate) {
          if (clock.ElapsedMilliseconds >= discoveryUntil && wake.CurrentCount == 0) wake.Release();
          discoveryUntil = clock.ElapsedMilliseconds + 45000;
        }
      }

      /// <summary>Cancel all active transport requests.</summary>
      internal void Shutdown() {
        lifetime.Cancel();
      }

      /// <summary>Load paired keys off the UI and poll with one bounded task per transport scan.</summary>
      internal async Task Poll() {
        try {
          var records = DeviceBinding.Load();
          lock (gate) foreach (var binding in records.Where(x => x.Paired)) paired.Add(binding.Id, binding);
          while (!lifetime.IsCancellationRequested) {
            bool enabled;
            lock (gate) {
              Purge();
              enabled = paired.Count != 0 || clock.ElapsedMilliseconds < discoveryUntil;
            }
            if (enabled) {
              Scan("usb", DeviceLinks.Usb);
              Scan("wifi", DeviceLinks.Wifi);
              Scan("ble", DeviceBluetooth.Scan);
            }
            await wake.WaitAsync(enabled ? 3500 : Timeout.Infinite, lifetime.Token).ConfigureAwait(false);
          }
        } catch (OperationCanceledException) {
          // Shutdown.
        } catch (Exception) {
          // A damaged or unreadable protected store must not become an empty writable binding set.
          lifetime.Cancel();
        }
      }

      /// <summary>Do not queue additional work behind a slow or unavailable native interface.</summary>
      private void Scan(string source, Action<Action<DeviceLink>, CancellationToken> enumerate) {
        lock (gate) if (!active.Add(source)) return;
        Task.Run(() => {
          try { enumerate(Probe, lifetime.Token); }
          catch (Exception) { /* Driver or adapter unavailable. Other transports remain independent. */ }
          finally { Release(source); }
        });
      }

      /// <summary>Restrict simultaneous probes and ignore unbound identities outside discovery.</summary>
      private void Probe(DeviceLink link) {
        lock (gate) {
          if (lifetime.IsCancellationRequested || active.Count >= 35 ||
            link.Identity != null && !paired.ContainsKey(link.Identity) && clock.ElapsedMilliseconds >= discoveryUntil ||
            !active.Add(link.Key)) return;
        }
        Task.Run(() => {
          using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
          timeout.CancelAfter(1900);
          Action deliver;
          try { deliver = Exchange(link, link.Identity, "status", "", "", timeout.Token); }
          catch (Exception) { Forget(link); return; }
          finally { Release(link.Key); }
          // The inventory transaction can itself be waiting to send on this endpoint.
          try { deliver?.Invoke(); }
          catch (Exception) { /* Leave the receipt pending on the controller for the next status poll. */ }
        });
      }

      /// <summary>Drop an unavailable route immediately so only subsequent requests can choose another route.</summary>
      private void Forget(DeviceLink link) {
        lock (gate) routes.Remove(link.Key);
      }

      /// <summary>Release the endpoint even if expiry or a failed challenge aborted the operation.</summary>
      private void Release(string key) {
        lock (gate) {
          active.Remove(key);
          Monitor.PulseAll(gate);
        }
      }

      /// <summary>Bound discovery state and expire links even when Windows stops enumerating a removed peripheral.</summary>
      private void Purge() {
        var now = clock.ElapsedMilliseconds;
        foreach (var key in routes.Where(x => now - x.Value.SeenAt > 9500 ||
            !paired.ContainsKey(x.Value.Id) && now >= discoveryUntil).Select(x => x.Key).ToArray()) routes.Remove(key);
      }

      /// <summary>Select a currently verified USB, Wi-Fi, or BLE endpoint, in that order.</summary>
      private Seen Best(string id) {
        return routes.Values.Where(x => x.Id == id).OrderBy(x => x.Link.Priority).ThenByDescending(x => x.SeenAt).FirstOrDefault();
      }

      /// <summary>Expose no port, URL, peer key or pairing credentials to callers.</summary>
      internal DeviceInfo[] Snapshot() {
        lock (gate) {
          if (lifetime.IsCancellationRequested) return Array.Empty<DeviceInfo>();
          Purge();
          return paired.Keys.Concat(routes.Values.Select(x => x.Id)).Distinct().Select(id => {
            var live = Best(id);
            var known = paired.TryGetValue(id, out var binding);
            return new DeviceInfo { Id = id, Name = binding?.Name ?? live.Name, Link = live?.Link.Kind ?? "",
              Paired = known, Online = known && live != null, Epoch = known ? live?.Epoch ?? 0 : 0 };
          }).ToArray();
        }
      }

      /// <summary>Only one explicit action can own a device at a time. A failed write never moves onto another link.</summary>
      internal bool Dispatch(string id, string action, string code) {
        if (string.IsNullOrEmpty(id) || id.Length != 28) return false;
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(1900);
        var task = Task.Run(() => {
          string device = "device:" + id;
          DeviceLink selected = null;
          try {
            lock (gate) {
              Purge();
              if (timeout.IsCancellationRequested || active.Contains(device) ||
                  action != "pair" && !paired.ContainsKey(id)) return false;
              if (action == "pair" && paired.ContainsKey(id)) return true;
              var link = Best(id)?.Link;
              if (link == null) return false;
              while (active.Contains(link.Key) && !timeout.IsCancellationRequested) Monitor.Wait(gate, 50);
              if (timeout.IsCancellationRequested || active.Contains(device) ||
                  !routes.TryGetValue(link.Key, out var latest) || latest.Id != id) return false;
              active.Add(device);
              active.Add(link.Key);
              selected = link;
            }
            Exchange(selected, id, action, code, "", timeout.Token);
            return true;
          } catch (Exception) {
            if (selected != null) Forget(selected);
            return false;
          } finally {
            if (selected != null) { Release(selected.Key); Release(device); }
            timeout.Dispose();
          }
        });
        return task.Wait(2000) && task.Result;
      }

      /// <summary>Reverify the peer before each operation. Return any receipt work for after transport release.</summary>
      private Action Exchange(DeviceLink link, string id, string action, string code, string receipt, CancellationToken cancellation) {
        cancellation.ThrowIfCancellationRequested();
        DeviceProtocol peer;
        DeviceBinding binding;
        (string Code, string Receipt) result = ("", "");
        using (var channel = link.Open(cancellation)) {
          peer = new DeviceProtocol(channel, id, cancellation);
          lock (gate) {
            paired.TryGetValue(peer.Id, out binding);
            if (binding == null && (action == "status" && clock.ElapsedMilliseconds >= discoveryUntil ||
                action != "pair" && action != "status")) return null;
          }
          cancellation.ThrowIfCancellationRequested();
          if (action == "pair") binding = DeviceBinding.Load(peer).Single(x => x.Id == peer.Id);
          if (binding != null) {
            var privateKey = binding.OpenKey();
            try { result = peer.Execute(channel, privateKey, action, code, receipt, cancellation); }
            finally { Array.Clear(privateKey, 0, privateKey.Length); }
          }
        }
        cancellation.ThrowIfCancellationRequested();
        if (action == "pair") binding = DeviceBinding.Load(peer, binding).Single(x => x.Id == peer.Id);
        lock (gate) {
          cancellation.ThrowIfCancellationRequested();
          if (action == "pair") paired[peer.Id] = binding;
          Purge();
          if (!routes.ContainsKey(link.Key) && routes.Count >= 96) return null;
          long epoch = Best(peer.Id)?.Epoch ?? Interlocked.Increment(ref nextEpoch);
          routes[link.Key] = new Seen { Link = link, Id = peer.Id, Name = peer.Name, SeenAt = clock.ElapsedMilliseconds, Epoch = epoch };
          if (action != "status" || result.Receipt.Length == 0 || Best(peer.Id).Link.Key != link.Key || !delivering.Add(peer.Id)) return null;
          return () => Deliver(link, peer.Id, result.Code, result.Receipt);
        }
      }

      /// <summary>Commit without owning a transport. A lost or deferred acknowledgement can repeat only the idempotent receipt.</summary>
      private void Deliver(DeviceLink link, string id, string code, string receipt) {
        try {
          lifetime.Token.ThrowIfCancellationRequested();
          callback(id, code);
          lock (gate) {
            Purge();
            if (!routes.TryGetValue(link.Key, out var live) || live.Id != id || !active.Add(link.Key)) return;
          }
          try {
            using var ack = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            ack.CancelAfter(1900);
            Exchange(link, id, "received", code, receipt, ack.Token);
          } finally { Release(link.Key); }
        } finally { lock (gate) delivering.Remove(id); }
      }
    }
  }
}
