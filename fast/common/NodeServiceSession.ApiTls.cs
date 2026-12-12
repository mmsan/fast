using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class NodeServiceSession {
    // Trusted native setup only. No script RPC and no browser method can install an issuer.
    private static Func<ConfigurationApiCertificateLifecycle.LeafMaterial> apiTlsIssuer;
    private static long apiTlsEpoch;
    private static bool apiTlsSuspended;

    /// <summary>Expires the existing pipe lease when Windows suspends or resumes.</summary>
    internal static void ObserveApiTlsPowerChanges() {
      try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnApiTlsPowerModeChanged; }
      catch (Exception) { Log.ErrorOnlyLog("API_TLS_POWER_EVENTS_UNAVAILABLE"); }
    }

    /// <summary>Rejects issuance during suspend and forces a fresh network classification after resume.</summary>
    private static void OnApiTlsPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs args) {
      if (args.Mode != Microsoft.Win32.PowerModes.Suspend && args.Mode != Microsoft.Win32.PowerModes.Resume) return;
      Session session;
      long epoch;
      lock (Sync) {
        apiTlsSuspended = args.Mode == Microsoft.Win32.PowerModes.Suspend;
        if (apiTlsIssuer == null) return;
        epoch = ++apiTlsEpoch; session = active;
      }
      if (session != null && session.TlsSubscribed) _ = InvalidateApiTls(session, epoch);
    }

    internal static void SetApiTlsIssuer(Func<ConfigurationApiCertificateLifecycle.LeafMaterial> issuer) {
      Session session;
      long epoch;
      lock (Sync) {
        apiTlsIssuer = issuer; epoch = ++apiTlsEpoch; session = active;
      }
      if (session != null && session.TlsSubscribed) _ = InvalidateApiTls(session, epoch);
    }

    private static async Task InvalidateApiTls(Session session, long epoch) {
      try { await WriteSessionFrame(session, new { version = 1, type = "apiTlsInvalidate", epoch }).ConfigureAwait(false); }
      catch { try { session.Pipe.Dispose(); } catch { } }
    }

    /// <summary>Accepts only the pending typed acknowledgment from the exact admitted pipe.</summary>
    private static void AcceptCaHoldReply(Session session, JObject frame) {
      if (frame.Count != 4 || (int?)frame["version"] != 1 || frame["held"]?.Type != JTokenType.Boolean ||
          frame["id"]?.Type != JTokenType.String) throw new InvalidDataException("API_CA_HOLD_INVALID");
      lock (Sync) {
        if (ReferenceEquals(session, active) && (string)frame["id"] == session.CaHoldId)
          session.CaHoldReply?.TrySetResult((bool)frame["held"]);
      }
    }

    /// <summary>Quiesces phone pairing on the originally admitted Node before entering native mutation gates.</summary>
    internal static void WithCaPairingHold(Action<Action> guard, Action<Action> operation) {
      Session captured = null;
      var id = Guid.NewGuid().ToString("N");
      var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      var clock = System.Diagnostics.Stopwatch.StartNew();
      guard(() => {
        captured = active;
        if (captured == null || !captured.TlsSubscribed || captured.CaHoldId != null)
          throw new InvalidOperationException("API_CA_RUNTIME_UNAVAILABLE");
        captured.CaHoldReply = reply;
        captured.CaHoldId = id;
      });
      try {
        WriteSessionFrame(captured, new { version = 1, type = "apiCaHold", id }).GetAwaiter().GetResult();
        if (!reply.Task.Wait(4000) || !reply.Task.Result) throw new InvalidOperationException("API_CA_PAIRING_BUSY");
        operation(() => guard(() => {
          if (!ReferenceEquals(active, captured) || captured.CaHoldId != id || !captured.Pipe.IsConnected ||
              captured.PairApproval != null && !captured.PairApproval.IsCompleted || clock.ElapsedMilliseconds >= 90000)
            throw new InvalidOperationException("API_CA_HOLD_EXPIRED");
        }));
      } finally {
        lock (Sync) {
          if (captured.CaHoldId == id) { captured.CaHoldId = null; captured.CaHoldReply = null; }
        }
        try { WriteSessionFrame(captured, new { version = 1, type = "apiCaRelease", id }).GetAwaiter().GetResult(); }
        catch { try { captured.Pipe.Dispose(); } catch { } }
      }
    }

    // One writer owns a complete frame. Timeout disconnects instead of queuing secrets indefinitely.
    private static async Task WriteSessionFrame(Session session, object value) {
      if (!await session.Writes.WaitAsync(2000).ConfigureAwait(false)) throw new IOException("API_TLS_PIPE_TIMEOUT");
      byte[] bytes = null;
      try {
        bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value) + "\n");
        if (bytes.Length > 32768) throw new InvalidDataException("API_TLS_FRAME_LIMIT");
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2)))
        using (timeout.Token.Register(() => session.Pipe.Dispose())) {
          await session.Pipe.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
          await session.Pipe.FlushAsync().ConfigureAwait(false);
        }
      } finally { if (bytes != null) Array.Clear(bytes, 0, bytes.Length); session.Writes.Release(); }
    }

    private static async Task SendApiTlsMaterial(Session session, JObject request) {
      if (request.Count != 3 || (int?)request["version"] != 1 ||
          request["id"]?.Type != JTokenType.Integer || (long)request["id"] <= session.TlsRequest ||
          (long)request["id"] > 1000000000) throw new InvalidDataException("API_TLS_REQUEST_INVALID");
      Func<ConfigurationApiCertificateLifecycle.LeafMaterial> issuer;
      long epoch;
      bool suspended;
      lock (Sync) {
        if (!ReferenceEquals(active, session) || !IsAlive(session.Identity)) throw new InvalidDataException("API_TLS_SESSION_EXPIRED");
        session.TlsRequest = (long)request["id"]; session.TlsSubscribed = true;
        issuer = apiTlsIssuer; epoch = apiTlsEpoch; suspended = apiTlsSuspended;
      }
      // No caller-selected path/address/key. Native setup owns the selected local address.
      // Nothing from this method is routed through gRPC/logging/general script dispatch.
      JObject frame = null;
      try {
        using (var leaf = suspended ? null : issuer?.Invoke()) {
          lock (Sync) {
            if (!ReferenceEquals(active, session) || !ReferenceEquals(apiTlsIssuer, issuer) || epoch != apiTlsEpoch || !IsAlive(session.Identity))
              throw new InvalidDataException("API_TLS_SESSION_EXPIRED");
          }
          if (leaf == null) frame = new JObject { ["version"] = 1, ["type"] = "apiTlsUnavailable", ["id"] = session.TlsRequest, ["epoch"] = epoch };
          else {
            if (leaf.Key == null || leaf.Key.Length > 8192 || leaf.Certificate == null || leaf.Certificate.Length > 8192 || leaf.PublicCa == null || leaf.PublicCa.Length > 8192)
              throw new InvalidDataException("API_TLS_LEAF_INVALID");
            frame = new JObject { ["version"] = 1, ["type"] = "apiTlsMaterial", ["id"] = session.TlsRequest,
              ["epoch"] = epoch, ["leaseMs"] = 10000, ["address"] = leaf.Address,
              ["cert"] = Encoding.ASCII.GetString(leaf.Certificate), ["ca"] = Encoding.ASCII.GetString(leaf.PublicCa), ["key"] = Encoding.ASCII.GetString(leaf.Key) };
          }
          await WriteSessionFrame(session, frame).ConfigureAwait(false);
        }
      } catch {
        // Fixed failure code only; never serialize exception/payload into diagnostics.
        await WriteSessionFrame(session, new { version = 1, type = "apiTlsUnavailable", id = session.TlsRequest, epoch }).ConfigureAwait(false);
      } finally { frame?.Remove("key"); }
    }
  }
}
