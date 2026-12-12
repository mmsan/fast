using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Shares path admission and reconnect transport for the local Node and Python services.</summary>
  internal static partial class NodeServiceSession {
    private static readonly object Sync = new object();
    private static readonly Dictionary<int, Identity> Known = new Dictionary<int, Identity>();
    private static readonly SemaphoreSlim Connections = new SemaphoreSlim(4);
    private static Session active;
    private static Session pythonActive;
    private static Identity latestPython;
    private static bool started;
    private static bool pythonStarted;
    private static bool warned;
    private static int retiringPid;
    private static int startupTimingAttempts;
    internal const int NodeProtocolVersion = 5;
    private static ProtocolFailure nodeProtocolFailure;
    private sealed class ProtocolFailure {
      internal string Entry;
      internal int NodeVersion;
    }

    /// <summary>A failed managed launch stays blocked after its process exits; a new entry or Host restart clears it.</summary>
    internal static bool IsNodeProtocolBlocked() {
      lock (Sync) {
        if (nodeProtocolFailure == null) return false;
        string entry;
        try { entry = NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js")); }
        catch (InvalidOperationException error) when (error.InnerException is System.ComponentModel.Win32Exception native &&
          (native.NativeErrorCode == 2 || native.NativeErrorCode == 3)) { return true; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        if (string.Equals(nodeProtocolFailure.Entry, entry, StringComparison.OrdinalIgnoreCase)) return true;
        nodeProtocolFailure = null;
        return false;
      }
    }

    /// <summary>Unmanaged peers may receive public diagnostics but cannot suppress a serving or managed process.</summary>
    private static void RecordNodeProtocolMismatch(Identity identity, int version) {
      if (!fast.loader.Js.IsManagedNodeInstance(identity.Pid, identity.Created)) return;
      lock (Sync) {
        if (active != null && active.Identity.Pid != identity.Pid && IsAlive(active.Identity)) return;
        if (nodeProtocolFailure != null && nodeProtocolFailure.Entry == identity.Script && nodeProtocolFailure.NodeVersion == version) return;
        nodeProtocolFailure = new ProtocolFailure { Entry = identity.Script, NodeVersion = version };
      }
      F.RunUIAsync(() => Log.Error(string.Format(I18n.T("Node protocol mismatch: Host {0}, Node {1}. Recompile or update the main program and Node runtime, then restart the main program. Automatic replacement is paused."), NodeProtocolVersion, version)));
    }
    private static string reconnectFailure = "No reconnect hello received";
    private static string pythonReconnectFailure = "No reconnect hello received";

    private sealed class Identity {
      internal int Pid;
      internal long Created;
      internal string Executable;
      internal string Script;
      internal bool Registered;
    }

    private sealed class Session {
      internal Identity Identity;
      internal string Token;
      internal string Credential;
      internal NamedPipeServerStream Pipe;
      internal readonly SemaphoreSlim Writes = new SemaphoreSlim(1, 1);
      internal long PairRequest;
      internal Task PairApproval;
      internal string PairApprovalBinding;
      internal PairApprovalCancellation PairCancellation;
      internal long TlsRequest;
      internal bool TlsSubscribed;
      internal string CaHoldId;
      internal TaskCompletionSource<bool> CaHoldReply;
      internal int Protocol = 2, NodePort, EditorPort, HttpPort, Revision;
      internal Channel Channel;
      internal readonly HashSet<DiagnosticSubscription> DiagnosticSubscriptions = new HashSet<DiagnosticSubscription>();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint pid);

    /// <summary>Starts the bounded per-user reconnect listener.</summary>
    internal static void Start() {
      lock (Sync) {
        if (started) return;
        started = true;
        LocalBridgeBootstrap.Start();
        _ = Task.Run(() => Listen(false));
      }
      _ = Task.Run(() => ConfigurationRuntimeBridge.ResumeApiTlsNative());
    }

    /// <summary>Starts Python path admission independently of the Node session.</summary>
    internal static void StartPython() {
      lock (Sync) {
        if (pythonStarted) return;
        pythonStarted = true;
        _ = Task.Run(() => Listen(true));
      }
    }

    /// <summary>Names each interpreter's endpoint using its configured entry and OS user.</summary>
    private static string ServicePipeName(bool python) {
      var name = EntryPipeName(python, NodeProcessIdentity.CanonicalPath(Path.Combine(
        python ? Settings.PythonProjectRoot : Settings.NodeProjectRoot, python ? "fast.py" : "fast.js")));
      return name;
    }

    /// <summary>Names a stop-only endpoint using the previously observed canonical entry.</summary>
    private static string EntryPipeName(bool python, string entry) {
      var user = WindowsIdentity.GetCurrent().Name.Split('\\').Last();
      using (var hash = SHA256.Create()) {
        var bytes = hash.ComputeHash(Encoding.UTF8.GetBytes(entry.ToLowerInvariant() + "\n" + user.ToLowerInvariant()));
        return (python ? "FastGoTo.PythonPath.v2." : "FastGoTo.NodePath.v2.") +
          BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
      }
    }

    /// <summary>Starts path admission without injecting a bootstrap credential into the child.</summary>
    internal static void PrepareLaunch(ProcessStartInfo start) {
      Start();
      start.EnvironmentVariables.Remove("FAST_NODE_RESUME_PIPE");
      start.EnvironmentVariables.Remove("FAST_NODE_RESUME_INSTANCE");
      start.EnvironmentVariables.Remove("FAST_NODE_RESUME_SECRET");
    }

    /// <summary>Remembers the exact launched process for safe replacement before registration.</summary>
    internal static void RememberLaunch(Process process, string script) {
      var identity = ObserveIdentity(process);
      if (!string.Equals(identity.Script, NodeProcessIdentity.CanonicalPath(script), StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException();
      lock (Sync) Known[identity.Pid] = identity;
    }

    /// <summary>Checks the OS-observed interpreter entry against its configured application entry.</summary>
    private static Identity ObserveIdentity(Process process, bool python = false, string expected = null) {
      var retirement = expected != null;
      expected = expected ?? NodeProcessIdentity.CanonicalPath(Path.Combine(
        python ? Settings.PythonProjectRoot : Settings.NodeProjectRoot, python ? "fast.py" : "fast.js"));
      Identity known;
      lock (Sync) Known.TryGetValue(process.Id, out known);
      if (known != null && IsAlive(process, known) && string.Equals(known.Script,
            expected, StringComparison.OrdinalIgnoreCase)) return known;
      var identity = new Identity {
        Pid = process.Id, Created = process.StartTime.ToUniversalTime().Ticks,
        Executable = Path.GetFullPath(NodeProcessIdentity.ExecutablePath(process)),
        Script = python ? NodeProcessIdentity.PythonEntryScript(process) :
          retirement ? NodeProcessIdentity.RetirementEntryScript(process) : NodeProcessIdentity.EntryScript(process)
      };
      if (!string.Equals(identity.Script, expected,
            StringComparison.OrdinalIgnoreCase) || !IsAlive(process, identity)) throw new InvalidDataException();
      return identity;
    }

    /// <summary>Returns only the current Node channel capability; other services keep their separate launch token.</summary>
    internal static Metadata Headers() {
      var session = Volatile.Read(ref active);
      if (session == null) throw new InvalidOperationException("NodeServiceUnavailable");
      return new Metadata { { OpenServiceAuth.HeaderKey, session.Token } };
    }

    internal sealed class RpcSnapshot {
      internal readonly FastGrpc.Js.JsClient Client;
      internal readonly CallInvoker Invoker;
      internal readonly Metadata Headers;
      internal RpcSnapshot(Channel channel, string token) {
        Client = new FastGrpc.Js.JsClient(channel);
        Invoker = channel.CreateCallInvoker();
        Headers = new Metadata { { OpenServiceAuth.HeaderKey, token } };
      }
    }

    /// <summary>Captures the endpoint and its capability from the same live admission.</summary>
    internal static RpcSnapshot GetRpc() {
      lock (Sync) {
        var session = active;
        if (session == null || session.Protocol < 3 || session.NodePort == 0) throw new InvalidOperationException("NodeServiceUnavailable");
        if (session.Channel == null) session.Channel = new Channel("127.0.0.1:" + session.NodePort,
          ChannelCredentials.Insecure, new[] {
            new ChannelOption("grpc.max_receive_message_length", 16 * 1024 * 1024),
            new ChannelOption("grpc.max_send_message_length", 16 * 1024 * 1024)
          });
        return new RpcSnapshot(session.Channel, session.Token);
      }
    }

    /// <summary>Never presents legacy configured ports as verified bound listeners.</summary>
    internal static int ConfigurationHttpPort() {
      lock (Sync) {
        var port = active?.Protocol >= 3 ? active.HttpPort : 0;
        if (port == 0) throw new InvalidOperationException("NodeServiceUnavailable");
        return port;
      }
    }

    internal static int[] CurrentPorts() {
      return DiagnosticPorts(out _);
    }

    /// <summary>Exposes only the current admitted Node session to the fixed local bridge bootstrap.</summary>
    internal sealed class BridgeSession {
      internal string Credential, Script;
      internal int NodePid, EditorPort, HttpPort;
      internal long NodeCreated;
    }

    /// <summary>Captures native-command admission without blocking the UI or admitting a replacement session.</summary>
    internal static BridgeSession TryCaptureNativeBridgeSession() {
      if (!Monitor.TryEnter(Sync)) return null;
      try { return WithBridgeSession(session => session); }
      catch (InvalidOperationException) { return null; }
      finally { Monitor.Exit(Sync); }
    }

    /// <summary>Holds the admission lease while deriving a bounded bridge bootstrap or replacing its browser allowlist.</summary>
    internal static T WithBridgeSession<T>(Func<BridgeSession, T> action) {
      lock (Sync) {
        var session = active;
        if (session == null || session.Protocol < 3 || !IsAlive(session.Identity))
          throw new InvalidOperationException("NodeServiceUnavailable");
        return action(new BridgeSession {
          Credential = session.Credential, Script = session.Identity.Script, NodePid = session.Identity.Pid,
          NodeCreated = session.Identity.Created, EditorPort = session.EditorPort, HttpPort = session.HttpPort
        });
      }
    }

    /// <summary>Checks the captured embedded renderer admission without taking locks under the browser store.</summary>
    internal static bool IsCurrentEmbeddedBrowser(BridgeSession expected) {
      var current = System.Threading.Volatile.Read(ref active);
      return current != null && expected != null && current.Credential == expected.Credential &&
        current.Identity.Pid == expected.NodePid && current.Identity.Created == expected.NodeCreated &&
        current.Identity.Script == expected.Script && current.HttpPort == expected.HttpPort && IsAlive(current.Identity);
    }

    /// <summary>Returns transport only for the admission captured by this native selection.</summary>
    internal static RpcSnapshot GetRpcForNative(BridgeSession expected) {
      lock (Sync) {
        var session = active;
        if (expected == null || session == null || session.Credential != expected.Credential ||
            session.Identity.Pid != expected.NodePid || session.Identity.Created != expected.NodeCreated ||
            session.Identity.Script != expected.Script || session.HttpPort != expected.HttpPort || !IsAlive(session.Identity))
          throw new InvalidOperationException("API_TLS_SESSION_EXPIRED");
        return GetRpc();
      }
    }

    /// <summary>Capture endpoint and observed connection state from one current admitted session without probing the network.</summary>
    internal static int[] DiagnosticPorts(out bool connected) {
      lock (Sync) {
        var session = active;
        connected = session?.Protocol >= 3 && session.Identity != null && session.Identity.Registered &&
          session.Channel?.State == ChannelState.Ready;
        return session?.Protocol >= 3
          ? new[] { session.NodePort, session.EditorPort, session.HttpPort } : new int[3];
      }
    }

    internal enum RpcRequestState { NotChecked, Succeeded, Failed, TimedOut }

    /// <summary>A local evidence snapshot, not a capability or an assertion that every RPC works.</summary>
    internal sealed class RpcDiagnostics {
      internal int[] Ports;
      internal bool NodeSessionAvailable, PythonSessionAvailable, NodeSubscribed, PythonSubscribed;
      internal RpcRequestState NodeRequest;
    }

    /// <summary>Observes only an already-authorized subscription. Never admits or starts a service.</summary>
    internal static IDisposable ObserveSubscription(ServerCallContext context, CancellationToken cancellation) {
      if (context == null || cancellation.IsCancellationRequested) return null;
      var headers = context.RequestHeaders.Where(entry => entry.Key == OpenServiceAuth.HeaderKey).ToArray();
      if (headers.Length != 1) return null;
      lock (Sync) {
        var token = headers[0].Value;
        var session = active != null && Same(token, active.Token) ? active :
          pythonActive != null && Same(token, pythonActive.Token) ? pythonActive : null;
        if (session == null || cancellation.IsCancellationRequested) return null;
        var observation = new DiagnosticSubscription(session, cancellation);
        session.DiagnosticSubscriptions.Add(observation);
        return observation;
      }
    }

    private sealed class DiagnosticSubscription : IDisposable {
      private readonly Session session;
      internal readonly CancellationToken Cancellation;
      internal DiagnosticSubscription(Session session, CancellationToken cancellation) {
        this.session = session; Cancellation = cancellation;
      }
      public void Dispose() { lock (Sync) session.DiagnosticSubscriptions.Remove(this); }
    }

    /// <summary>Uses only current session identity and live subscription lifetime; no RPC, process probe or launch.</summary>
    internal static RpcDiagnostics CaptureRpcDiagnostics(RpcSnapshot request = null, RpcRequestState state = RpcRequestState.NotChecked) {
      lock (Sync) {
        var node = active;
        var python = pythonActive;
        var available = node != null && node.Protocol >= 3;
        var sameRequest = available && request != null && request.Headers.Count == 1 &&
          Same(request.Headers[0].Value, node.Token);
        return new RpcDiagnostics {
          Ports = available ? new[] { node.NodePort, node.EditorPort, node.HttpPort } : new int[3],
          NodeSessionAvailable = available,
          PythonSessionAvailable = python != null,
          NodeSubscribed = available && node.DiagnosticSubscriptions.Any(item => !item.Cancellation.IsCancellationRequested),
          PythonSubscribed = python != null && python.DiagnosticSubscriptions.Any(item => !item.Cancellation.IsCancellationRequested),
          NodeRequest = sameRequest ? state : RpcRequestState.NotChecked
        };
      }
    }

    /// <summary>Validates one complete, monotonic endpoint report on the admitted pipe.</summary>
    private static void SetPorts(Session session, JObject message) {
      var names = new[] { "node", "editor", "http" };
      if (message.Count != 6 || (int?)message["version"] != 3 || (string)message["type"] != "endpoints" ||
          message["revision"]?.Type != JTokenType.Integer || (int)message["revision"] <= session.Revision)
        throw new InvalidDataException("Invalid service endpoints");
      var ports = names.Select(name => {
        if (message[name]?.Type != JTokenType.Integer) throw new InvalidDataException("Invalid service endpoint");
        var port = (int)message[name];
        if (port < 0 || port > 65535 || port == ServiceEndpoints.HostPort) throw new InvalidDataException("Invalid service endpoint");
        return port;
      }).ToArray();
      if (ports.Where(port => port != 0).Distinct().Count() != ports.Count(port => port != 0))
        throw new InvalidDataException("Invalid service endpoint set");
      lock (Sync) {
        if (!ReferenceEquals(active, session)) throw new InvalidDataException("Expired service endpoints");
        if (session.NodePort != ports[0] && session.Channel != null) { _ = session.Channel.ShutdownAsync(); session.Channel = null; }
        session.NodePort = ports[0]; session.EditorPort = ports[1]; session.HttpPort = ports[2];
        session.Revision = (int)message["revision"];
      }
    }

    /// <summary>Accepts only the active, freshly negotiated Node capability.</summary>
    internal static bool MatchesToken(string value) {
      var session = Volatile.Read(ref active);
      return session != null && Same(value, session.Token);
    }

    /// <summary>Accepts only Python's independently admitted live RPC session.</summary>
    internal static bool MatchesPythonToken(string value) {
      var session = Volatile.Read(ref pythonActive);
      return session != null && Same(value, session.Token);
    }

    /// <summary>Freezes one live, authenticated Node admission during a bounded host configuration effect.</summary>
    internal static IDisposable AcquireConfigurationSession(ServerCallContext context, string credential) {
      Monitor.Enter(Sync);
      try {
        var session = active;
        var headers = context.RequestHeaders.Where(entry => entry.Key == OpenServiceAuth.HeaderKey).ToArray();
        if (session == null || headers.Length != 1 || !Same(headers[0].Value, session.Token) ||
            !Same(credential, session.Credential) || !IsAlive(session.Identity))
          throw new RpcException(new Status(StatusCode.Unauthenticated, "Configuration session unavailable"));
        return new ConfigurationSessionLease();
      } catch { Monitor.Exit(Sync); throw; }
    }
    /// <summary>Freezes one independently admitted Python process for at most ten seconds.</summary>
    internal static PythonIdentitySessionLease AcquirePythonIdentitySession(ServerCallContext context, string credential, string generation, long expiresAt) {
      var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      if (expiresAt <= now || expiresAt > now + 10000 || context.CancellationToken.IsCancellationRequested)
        throw new RpcException(new Status(StatusCode.Unauthenticated, "Python identity session unavailable"));
      var deadline = Math.Min(expiresAt, new DateTimeOffset(context.Deadline.ToUniversalTime()).ToUnixTimeMilliseconds());
      if (deadline <= now || !Monitor.TryEnter(Sync, (int)Math.Min(10000, deadline - now)))
        throw new RpcException(new Status(StatusCode.Unavailable, "Python identity session unavailable"));
      try {
        var session = pythonActive; var headers = context.RequestHeaders.Where(entry => entry.Key == OpenServiceAuth.HeaderKey).ToArray();
        if (session == null || headers.Length != 1 || !Same(headers[0].Value, session.Token) || !Same(credential, session.Credential) ||
            !Same(generation, PythonGeneration(session.Credential)))
          throw new RpcException(new Status(StatusCode.Unauthenticated, "Python identity session unavailable"));
        var lease = new PythonIdentitySessionLease(context, deadline); lease.Revalidate(); return lease;
      } catch { Monitor.Exit(Sync); throw; }
    }
    private static string PythonGeneration(string credential) {
      using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(credential))).Replace("-", "").ToLowerInvariant();
    }
    internal sealed class PythonIdentitySessionLease : IDisposable {
      private readonly Session admitted; private readonly ServerCallContext context; private readonly long deadline; private bool held = true;
      internal readonly string Root, Interpreter, Generation;
      internal PythonIdentitySessionLease(ServerCallContext call, long expires) {
        if (!Monitor.IsEntered(Sync)) throw new InvalidOperationException("Python identity lease unavailable");
        var session = pythonActive; admitted = session; context = call; deadline = expires;
        Root = ScriptConfigurationService.PhysicalPath(Path.GetDirectoryName(session.Identity.Script));
        Interpreter = session.Identity.Executable; Generation = PythonGeneration(session.Credential);
      }
      internal void Revalidate() {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (!held || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline || !ReferenceEquals(pythonActive, admitted) ||
          !IsAlive(admitted.Identity) || !string.Equals(ScriptConfigurationService.PhysicalPath(Settings.PythonProjectRoot), Root, StringComparison.OrdinalIgnoreCase) ||
          !string.Equals(admitted.Identity.Script, NodeProcessIdentity.CanonicalPath(Path.Combine(Root, "fast.py")), StringComparison.OrdinalIgnoreCase))
          throw new RpcException(new Status(StatusCode.Unauthenticated, "Python identity session unavailable"));
      }
      public void Dispose() { if (held) { held = false; Monitor.Exit(Sync); } }
    }

    /// <summary>Uses the existing strong admission and freezes its Host-derived application scope.</summary>
    internal static IDisposable AcquireBrowserSessionScope(ServerCallContext context, string credential, out string scope) {
      var lease = AcquireConfigurationSession(context, credential);
      try {
        var entry = NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js"));
        if (!string.Equals(active.Identity.Script, entry, StringComparison.OrdinalIgnoreCase))
          throw new RpcException(new Status(StatusCode.Unauthenticated, "Configuration session unavailable"));
        // The registry binds the current OS user; the verified entry is stable across Node restarts.
        scope = entry.ToUpperInvariant();
        return lease;
      } catch { lease.Dispose(); throw; }
    }

    /// <summary>Prepares only a native Host new-open action; no RPC exposes recovery/reset.</summary>
    internal static void PrepareBrowserSessionLaunch(ConfigurationBrowserSessionBridge recovery = null, bool waitForAdmission = true) {
      var wait = Stopwatch.StartNew();
      string preparedEntry = null;
      while (true) {
        lock (Sync) {
          var entry = NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js"));
          if (preparedEntry != entry) {
            // The local Host action may invalidate unusable cache before Node is ready; it grants no session.
            (recovery ?? ConfigurationBrowserSessionBridge.Shared).PrepareTrustedLaunch(entry.ToUpperInvariant());
            preparedEntry = entry;
          }
          if (!waitForAdmission) return;
          if (active != null && IsAlive(active.Identity) && string.Equals(active.Identity.Script, entry, StringComparison.OrdinalIgnoreCase)) return;
        }
        // Admission can proceed after repair. Never wait with Sync held or issue a ticket on a stale entry.
        if (wait.ElapsedMilliseconds >= 2000) throw new RpcException(new Status(StatusCode.Unavailable, "Configuration session unavailable"));
        Thread.Sleep(50);
      }
    }

    /// <summary>UI revalidation may decline a busy lease without changing the ordinary strong admission path.</summary>
    internal static IDisposable AcquireConfigurationSessionIfAvailable(ServerCallContext context, string credential) {
      if (!Monitor.TryEnter(Sync, 0)) throw new RpcException(new Status(StatusCode.Unavailable, "Configuration session busy"));
      try { return AcquireConfigurationSession(context, credential); }
      finally { Monitor.Exit(Sync); } // Release the probe layer; the returned original lease retains its own layer.
    }
    private sealed class ConfigurationSessionLease : IDisposable {
      private bool held = true;
      public void Dispose() { if (held) { held = false; Monitor.Exit(Sync); } }
    }

    /// <summary>Checks the separate credential privilege for this Node session.</summary>
    internal static bool MatchesCredential(string value) {
      var session = Volatile.Read(ref active);
      return session != null && Same(value, session.Credential);
    }

    /// <summary>Binds a requested process registration to the authenticated pipe peer.</summary>
    internal static bool IsCaller(ServerCallContext context, int pid) {
      var session = Volatile.Read(ref active);
      var entries = context.RequestHeaders.Where(entry => entry.Key == OpenServiceAuth.HeaderKey).ToArray();
      return session != null && session.Identity.Pid == pid && entries.Length == 1 &&
        Same(entries[0].Value, session.Token) && IsAlive(session.Identity);
    }

    /// <summary>Permits replacement only for a previously verified exact process instance.</summary>
    internal static bool IsKnownProcess(int pid) {
      lock (Sync) return Known.TryGetValue(pid, out var identity) && IsAlive(identity);
    }

    /// <summary>Revalidates the previous process for retirement independently of the new configured entry.</summary>
    internal static Process OpenRememberedProcess(int pid, out bool entryChanged, out long created) {
      entryChanged = false;
      created = 0;
      Process process = null;
      try {
        process = Process.GetProcessById(pid);
        Identity identity;
        lock (Sync) Known.TryGetValue(pid, out identity);
        if (identity == null) {
          // The ownership record authorizes retirement only, never admission to the new entry.
          using (var db = F.GetDbClient()) {
            var remembered = (db.Get<string>("__fastJsPidIdentity") ?? "").Split('|');
            if ((remembered.Length != 2 && remembered.Length != 4) ||
                remembered[0] + "|" + remembered[1] != pid + "|" + process.StartTime.ToUniversalTime().Ticks)
              throw new InvalidDataException();
            if (remembered.Length == 4 && !string.Equals(remembered[2], NodeProcessIdentity.ExecutablePath(process),
                  StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
            // Legacy records already own this exact PID/creation time; inspect its actual Node file entry.
            identity = ObserveIdentity(process, expected: remembered.Length == 4 ? remembered[3] : NodeProcessIdentity.RetirementEntryScript(process));
          }
          lock (Sync) Known[pid] = identity;
        }
        if (!IsAlive(process, identity)) throw new InvalidDataException();
        entryChanged = !string.Equals(identity.Script,
          NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js")), StringComparison.OrdinalIgnoreCase);
        created = identity.Created;
        return process;
      } catch (Exception error) {
        process?.Dispose();
        RecordRememberedProcessFailure(error);
        return null;
      }
    }

    /// <summary>Records the latest Windows diagnostic from the remembered process lookup.</summary>
    internal static void RecordRememberedProcessFailure(Exception error) {
      RecordFailure("process identity", error);
    }

    /// <summary>Requests a stop-only reply on the process's next reconnect attempt.</summary>
    internal static void RequestRetirement(int pid) {
      Session current;
      Identity identity;
      lock (Sync) {
        retiringPid = pid;
        current = active;
        Known.TryGetValue(pid, out identity);
      }
      if (current?.Identity.Pid == pid) current.Pipe.Dispose();
      if (identity != null && !string.Equals(identity.Script,
            NodeProcessIdentity.CanonicalPath(Path.Combine(Settings.NodeProjectRoot, "fast.js")), StringComparison.OrdinalIgnoreCase))
        _ = Task.Run(() => RetirePreviousEntry(identity));
    }

    /// <summary>Receives the previous entry's reconnect and replies only with stop after exact peer validation.</summary>
    private static async Task RetirePreviousEntry(Identity identity) {
      try {
        using (var pipe = CreateServicePipe(false, identity.Script))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
        using (deadline.Token.Register(() => pipe.Dispose())) {
          while (!deadline.IsCancellationRequested) {
            await pipe.WaitForConnectionAsync().ConfigureAwait(false);
            var hello = await ReadLine(pipe).ConfigureAwait(false);
            if (hello.Count == 4 && (int?)hello["version"] == NodeProtocolVersion && IsHex((string)hello["clientNonce"], 64) &&
                hello["resumed"]?.Type == JTokenType.Boolean &&
                GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) && peer == (uint)identity.Pid &&
                (int?)hello["pid"] == identity.Pid && IsAlive(identity)) {
              using (var process = Process.GetProcessById(identity.Pid))
                ObserveIdentity(process, expected: identity.Script);
              await WriteLine(pipe, new { version = NodeProtocolVersion, action = "stop", pid = identity.Pid,
                clientNonce = (string)hello["clientNonce"] }).ConfigureAwait(false);
              return;
            }
            pipe.Disconnect();
          }
        }
      } catch (Exception error) {
        RecordFailure("process retirement", error);
      }
    }

    /// <summary>Creates a bounded reconnect pipe accessible only to the current local user.</summary>
    private static NamedPipeServerStream CreateServicePipe(bool python, string entry = null) {
      var security = new PipeSecurity();
      security.SetAccessRuleProtection(true, false);
      security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
        PipeAccessRights.FullControl, AccessControlType.Deny));
      security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
        PipeAccessRights.FullControl, AccessControlType.Allow));
      return new NamedPipeServerStream(entry == null ? ServicePipeName(python) : EntryPipeName(python, entry), PipeDirection.InOut, 4, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous, 8192, 8192, security);
    }

    /// <summary>Reports the last non-secret reconnect stage in the current locale.</summary>
    internal static string ReconnectStatus(int pid) {
      string status;
      lock (Sync) status = active?.Identity.Pid == pid
        ? "Authenticated; message-bus readiness response missing"
        : reconnectFailure;
      if (string.IsNullOrEmpty(status)) return "";
      var separator = status.IndexOf(": ", StringComparison.Ordinal);
      return separator < 0 ? I18n.T(status) : I18n.T(status.Substring(0, separator)) + status.Substring(separator);
    }

    /// <summary>Records completed initial registration so host reconnect does not repeat startup commands.</summary>
    internal static void MarkRegistered(int pid) {
      var session = Volatile.Read(ref active);
      if (session == null || session.Identity.Pid != pid) throw new InvalidOperationException("NodeServiceUnavailable");
      session.Identity.Registered = true;
    }

    /// <summary>Accepts connections with a per-user ACL and a small fixed concurrency limit.</summary>
    private static async Task Listen(bool python) {
      while (true) {
        await Connections.WaitAsync().ConfigureAwait(false);
        NamedPipeServerStream pipe = null;
        try {
          pipe = CreateServicePipe(python);
          await pipe.WaitForConnectionAsync().ConfigureAwait(false);
          var connected = pipe;
          _ = Task.Run(async () => {
            try { await Authenticate(connected, python).ConfigureAwait(false); }
            catch { }
            finally { connected.Dispose(); Connections.Release(); }
          });
        } catch (Exception error) {
          pipe?.Dispose();
          Connections.Release();
          RecordFailure("pipe listener", error, python);
          await Task.Delay(1000).ConfigureAwait(false);
        }
      }
    }

    /// <summary>Admits the real pipe peer by entry path and issues capabilities for this connection only.</summary>
    private static async Task Authenticate(NamedPipeServerStream pipe, bool python) {
      Session accepted = null;
      var timing = !python && AppUpdates.DiagnosticTimingEnabled && Program.StartupClock.ElapsedMilliseconds < 120000 &&
        Interlocked.Increment(ref startupTimingAttempts) <= 16;
      var stage = "hello";
      try {
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (deadline.Token.Register(() => pipe.Dispose())) {
          var hello = await ReadLine(pipe).ConfigureAwait(false);
          var protocol = (int?)hello["version"];
          if (hello.Count != 4 || hello["version"]?.Type != JTokenType.Integer || protocol < 1 || protocol > 1000000 || !IsHex((string)hello["clientNonce"], 64) ||
              hello["resumed"]?.Type != JTokenType.Boolean ||
              !GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var peer) || peer > int.MaxValue ||
              (int?)hello["pid"] != (int)peer) throw new InvalidDataException();
          lock (Sync) {
            if (python) pythonReconnectFailure = "Reconnect hello received";
            else reconnectFailure = "Reconnect hello received";
          }
          stage = "Windows process identity";
          Identity identity;
          using (var process = Process.GetProcessById((int)peer))
            identity = timing ? AppUpdates.MeasureStartup("node-identity", () => ObserveIdentity(process, python)) : ObserveIdentity(process, python);
          lock (Sync) {
            if (python && latestPython != null && IsAlive(latestPython) && latestPython.Created > identity.Created)
              throw new InvalidDataException();
          }
          if (!python && protocol != NodeProtocolVersion) {
            // No capability or session is issued. Identity is checked before an error can block managed recovery.
            RecordNodeProtocolMismatch(identity, protocol.Value);
            await WriteLine(pipe, new { type = "protocolMismatch", hostVersion = NodeProtocolVersion,
              nodeVersion = protocol.Value, pid = identity.Pid, clientNonce = (string)hello["clientNonce"] }).ConfigureAwait(false);
            stage = "connected";
            return;
          }
          if (python && protocol != 2 && protocol != 3 && protocol != 4) throw new InvalidDataException();
          if (protocol == 2 && ServiceEndpoints.HostPort != 0 && ServiceEndpoints.HostPort != 9070)
            throw new InvalidDataException("Service endpoint negotiation requires an updated client");
          var nonce = (string)hello["clientNonce"];
          bool retire;
          lock (Sync) retire = !python && retiringPid == identity.Pid && Known.TryGetValue(identity.Pid, out var retiring) &&
            retiring.Created == identity.Created;
          if (retire) {
            await WriteLine(pipe, new { version = NodeProtocolVersion, action = "stop", pid = identity.Pid, clientNonce = nonce }).ConfigureAwait(false);
            lock (Sync) if (retiringPid == identity.Pid) retiringPid = 0;
            return;
          }
          accepted = new Session { Identity = identity, Token = Convert.ToBase64String(RandomBytes()),
            Credential = Convert.ToBase64String(RandomBytes()), Pipe = pipe, Protocol = protocol.Value,
            NodePort = 0 };
          if (python && protocol != 4) {
            stage = "challenge";
            if (protocol == 3) await WriteLine(pipe, new { version = 3, pid = identity.Pid, clientNonce = nonce,
              token = accepted.Token, credential = accepted.Credential, hostPort = ServiceEndpoints.HostPort }).ConfigureAwait(false);
            else await WriteLine(pipe, new { version = 2, pid = identity.Pid, clientNonce = nonce,
              token = accepted.Token, credential = accepted.Credential }).ConfigureAwait(false);
            stage = "legacy session acknowledgement";
            var answer = await ReadLine(pipe).ConfigureAwait(false);
            if (answer.Count != 2 || (int?)answer["version"] != protocol || (string)answer["clientNonce"] != nonce ||
                !IsAlive(identity)) throw new InvalidDataException();
          }
          stage = "session activation";
          var previous = timing ? AppUpdates.MeasureStartup("node-session-activate", () => ActivateSession(accepted, python)) : ActivateSession(accepted, python);
          previous?.Pipe.Dispose();
          if (previous?.Channel != null) _ = previous.Channel.ShutdownAsync();
          if (!python && ((bool)hello["resumed"] || identity.Registered)) fast.loader.Js.AcceptResumedProcess(identity.Pid);
          stage = "session delivery";
          // Path admission is authority; v4 delivers the activated session without a nonce roundtrip.
          if (!python || protocol == 4) await WriteLine(pipe, new { version = protocol.Value, pid = identity.Pid, clientNonce = nonce,
            token = accepted.Token, credential = accepted.Credential, hostPort = ServiceEndpoints.HostPort }).ConfigureAwait(false);
          else await WriteLine(pipe, new { version = protocol.Value, clientNonce = nonce }).ConfigureAwait(false);
          stage = "connected";
          lock (Sync) {
            if (python) pythonReconnectFailure = "Authenticated";
            else reconnectFailure = "Authenticated";
          }
        }
        // Pipe disconnect revokes the session, without stopping the interpreter or replaying work.
        if (accepted.Protocol >= 3 && !python) {
          var timeEndpoint = timing;
          while (true) {
            var report = await ReadLine(pipe).ConfigureAwait(false);
            if ((string)report["type"] == "apiPairLinkRequest" || (string)report["type"] == "apiPairRedeem") { await DispatchApiPairLink(accepted, report).ConfigureAwait(false); continue; }
            if ((string)report["type"] == "apiPairCommit" || (string)report["type"] == "apiPairLease" || (string)report["type"] == "apiPairCancel") { await SendApiPairResult(accepted, report).ConfigureAwait(false); continue; }
            if ((string)report["type"] == "apiCaHeld") { AcceptCaHoldReply(accepted, report); continue; }
            if ((string)report["type"] == "apiTlsRequest") {
              await SendApiTlsMaterial(accepted, report).ConfigureAwait(false);
              continue;
            }
            if (timeEndpoint) {
              timeEndpoint = false;
              AppUpdates.MeasureStartup("node-endpoints", () => SetPorts(accepted, report));
            } else SetPorts(accepted, report);
            await WriteSessionFrame(accepted, new { version = 3, type = "endpointsReady", revision = accepted.Revision }).ConfigureAwait(false);
          }
        }
        var buffer = new byte[1];
        while (await pipe.ReadAsync(buffer, 0, 1).ConfigureAwait(false) != 0) throw new InvalidDataException();
      } catch (Exception error) {
        if (stage != "connected") RecordFailure(stage, error, python);
        throw;
      } finally {
        string pairBinding=null;
        if(accepted!=null)lock(Sync){if(accepted.PairCancellation!=null)accepted.PairCancellation.Cancelled=true;pairBinding=accepted.PairApprovalBinding;}
        if(pairBinding!=null)ApiDevicePairBroker.CancelSession(pairBinding);
        if (accepted?.Channel != null) _ = accepted.Channel.ShutdownAsync();
        if (accepted != null) lock (Sync) {
          // Admission and revocation share the configuration-effect lease.
          if (python) Interlocked.CompareExchange(ref pythonActive, null, accepted);
          else { Interlocked.CompareExchange(ref active, null, accepted); NodeContentSources.RevokeSession(accepted.Credential); }
        }
      }
    }

    /// <summary>Commits browser-scope revocation before publishing an OS-verified Node capability.</summary>
    private static Session ActivateSession(Session accepted, bool python, ConfigurationBrowserSessionBridge recovery = null) {
      lock (Sync) {
        var identity = accepted.Identity;
        if (python && latestPython != null && IsAlive(latestPython) && latestPython.Created > identity.Created)
          throw new InvalidDataException();
        if (Known.TryGetValue(identity.Pid, out var known) && known.Created == identity.Created)
          identity.Registered = known.Registered;
        if (!python) {
          var browserRecovery = recovery;
          (browserRecovery ?? ConfigurationBrowserSessionBridge.Shared).OnNodeAdmitted(identity.Script.ToUpperInvariant());
        }
        Known[identity.Pid] = identity;
        Session previous;
        if (python) {
          latestPython = identity;
          previous = Interlocked.Exchange(ref pythonActive, accepted);
        } else { nodeProtocolFailure = null; previous = Interlocked.Exchange(ref active, accepted); }
        warned = false;
        return previous;
      }
    }

    /// <summary>Reads one bounded UTF-8 frame without retaining application payloads.</summary>
    private static async Task<JObject> ReadLine(Stream stream) {
      var bytes = new List<byte>();
      var one = new byte[1];
      while (bytes.Count < 8192) {
        if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0) throw new EndOfStreamException();
        if (one[0] == 10) return JObject.Parse(new UTF8Encoding(false, true).GetString(bytes.ToArray()));
        bytes.Add(one[0]);
      }
      throw new InvalidDataException();
    }

    /// <summary>Writes bounded session frames on the same-user, path-validated pipe.</summary>
    private static async Task WriteLine(Stream stream, object value) {
      var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(value) + "\n");
      await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
      await stream.FlushAsync().ConfigureAwait(false);
    }

    /// <summary>Checks Windows process creation time and executable; PID alone is never authority.</summary>
    private static bool IsAlive(Identity identity) {
      try {
        using (var process = Process.GetProcessById(identity.Pid)) return IsAlive(process, identity);
      } catch { return false; }
    }

    /// <summary>Checks the identity on the same process handle that the caller may stop.</summary>
    private static bool IsAlive(Process process, Identity identity) {
      return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == identity.Created &&
        string.Equals(Path.GetFullPath(NodeProcessIdentity.ExecutablePath(process)), identity.Executable, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares equal-length proof strings without early exit.</summary>
    private static bool Same(string left, string right) {
      if (string.IsNullOrEmpty(left) || right == null || left.Length != right.Length) return false;
      var difference = 0;
      for (var i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
      return difference == 0;
    }

    /// <summary>Restricts protocol identifiers to their canonical encoding.</summary>
    private static bool IsHex(string value, int length) {
      return value != null && value.Length == length && Regex.IsMatch(value, "\\A[0-9a-f]+\\z");
    }

    /// <summary>Uses the operating-system-backed cryptographic random generator.</summary>
    private static byte[] RandomBytes() {
      var value = new byte[32];
      using (var random = System.Security.Cryptography.RandomNumberGenerator.Create()) random.GetBytes(value);
      return value;
    }

    /// <summary>Stores only a failure stage and fixed error information, never the reconnect capability.</summary>
    private static void RecordFailure(string stage, Exception error, bool python = false) {
      var detail = error.GetType().Name;
      for (var cause = error; cause != null; cause = cause.InnerException) {
        if (!(cause is System.ComponentModel.Win32Exception native)) continue;
        detail = "Win32 " + native.NativeErrorCode;
        break;
      }
      lock (Sync) {
        if (python) pythonReconnectFailure = stage + ": " + detail;
        else reconnectFailure = stage + ": " + detail;
      }
    }

    /// <summary>Reports that an unverified existing process cannot be replaced automatically.</summary>
    internal static void WarnReplacementBlocked(int pid) {
      lock (Sync) {
        if (warned) return;
        warned = true;
      }
      var details = ReconnectStatus(pid);
      F.RunUIAsync(() => Log.Error(string.Format(new I18nText(
          "Node could not reconnect or verify its previous process (PID {0}). If its Windows session is still signed in, sign out of that session. If this recurs, report the code. {1}",
          "Node 无法重连，也无法核实旧进程（PID {0}）。若启动旧服务的 Windows 会话仍登录，请注销那个会话。若问题再出现，请报告错误码。{1}",
          "Node 無法重新連線，也無法核實舊處理程序（PID {0}）。若啟動舊服務的 Windows 工作階段仍登入，請登出該工作階段。若再次發生，請回報錯誤碼。{1}",
          "Node no pudo reconectarse ni verificar el proceso anterior (PID {0}). Si la sesión de Windows que inició el servicio sigue abierta, ciérrala. Si vuelve a ocurrir, informa del código. {1}",
          "Node の再接続と旧プロセス（PID {0}）の確認ができませんでした。旧サービスを起動した Windows セッションがまだ有効ならサインアウトしてください。再発した場合はエラーコードをお知らせください。{1}",
          "Node konnte sich nicht erneut verbinden oder den früheren Prozess (PID {0}) überprüfen. Ist dessen Windows-Sitzung noch aktiv, melden Sie diese ab. Melden Sie bei erneutem Auftreten den Fehlercode. {1}",
          "Node n’a pas pu se reconnecter ni vérifier le processus précédent (PID {0}). Si sa session Windows est encore ouverte, fermez-la. Si le problème se reproduit, communiquez le code d’erreur. {1}",
          ko: "Node에 다시 연결하거나 이전 프로세스(PID {0})를 확인할 수 없습니다. 이전 서비스를 시작한 Windows 세션이 아직 로그인되어 있다면 로그아웃하세요. 문제가 반복되면 오류 코드를 알려주세요. {1}")
          .Get(Settings.Locale), pid, details), isShow: true));
    }
  }
}
