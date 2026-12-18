using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FastLocalBridge;
using Newtonsoft.Json;

namespace fast {
  /// <summary>Issues process-admitted, ephemeral bridge credentials from the current Node session.</summary>
  internal static class LocalBridgeBootstrap {
    private static readonly object Sync = new object();
    private static readonly HashSet<NamedPipeServerStream> Pipes = new HashSet<NamedPipeServerStream>();
    private static readonly HashSet<string> BrowserOrigins = new HashSet<string>(StringComparer.Ordinal);
    private static string browserGeneration;
    private static bool started, stopped;
    private static int startupTimingAttempts;

    /// <summary>Starts a bounded per-user listener without mutating discovery during isolated regression runs.</summary>
    internal static void Start() {
      // Publisher acceptance starts a private Host with command-line isolation instead of the test environment variables.
      if (Environment.GetCommandLineArgs().Contains("--test-config")) return;
      using (var process = Process.GetCurrentProcess()) {
        if (!string.Equals(Path.GetFileName(process.MainModule.FileName), "FastGoTo.exe", StringComparison.OrdinalIgnoreCase)) return;
      }
      if (new[] { "FAST_TEST_RUN_ID", "FAST_TEST_ROOT", "FAST_DB_PATH", "FAST_OPEN_SERVICE_TOKEN",
        "FAST_PORT_CSHARP", "FAST_PORT_NODE", "FAST_PORT_EDITOR", "FAST_PORT_HTTP" }
          .Any(name => Environment.GetEnvironmentVariable(name) != null)) return;
      lock (Sync) {
        if (started || stopped) return;
        started = true;
      }
      _ = Task.Run(async () => {
        var publicationFailed = false;
        var publicationFailure = new Stopwatch();
        while (!stopped) {
          try {
            LocalBridgePipe.Publish();
            break;
          } catch (Exception error) {
            publicationFailure.Start();
            if (!stopped && !publicationFailed && publicationFailure.Elapsed >= GrpcMessageBus.RecoveryGrace) {
              publicationFailed = true;
              Log.ErrorOnlyLog("Local bridge discovery still unavailable: " + error.GetType().Name);
            }
            await Task.Delay(1000).ConfigureAwait(false);
          }
        }
        if (stopped) return;
        try {
          await Task.WhenAll(Enumerable.Range(0, 4).Select(index => Listen())).ConfigureAwait(false);
        } catch (Exception error) {
          if (!stopped) Log.ErrorOnlyLog("Local bridge admission unavailable: " + error.GetType().Name);
        }
      });
    }

    /// <summary>Stops all owned bootstrap handles without retaining a credential or reusable key file.</summary>
    internal static void Stop() {
      lock (Sync) {
        stopped = true;
        foreach (var pipe in Pipes.ToArray()) pipe.Dispose();
        Pipes.Clear();
        BrowserOrigins.Clear();
        browserGeneration = null;
      }
    }

    /// <summary>Keeps one bounded admission slot alive, with a short retry only for listener failures.</summary>
    private static async Task Listen() {
      while (!stopped) {
        NamedPipeServerStream pipe = null;
        var connected = false;
        try {
          var security = new PipeSecurity();
          security.SetOwner(WindowsIdentity.GetCurrent().User);
          security.SetAccessRuleProtection(true, false);
          security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
          security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User,
            PipeAccessRights.FullControl, AccessControlType.Allow));
          pipe = new NamedPipeServerStream(LocalBridgePipe.PipeName, PipeDirection.InOut, 4,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, LocalBridgePipe.Limit, LocalBridgePipe.Limit, security);
          lock (Sync) {
            if (stopped) { pipe.Dispose(); return; }
            Pipes.Add(pipe);
          }
          await pipe.WaitForConnectionAsync().ConfigureAwait(false);
          connected = true;
          using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
          using (deadline.Token.Register(() => pipe.Dispose())) {
            await Handle(pipe).ConfigureAwait(false);
          }
        } catch {
          // Invalid peers receive no capability, private paths, payloads or exception details.
        } finally {
          lock (Sync) if (pipe != null) Pipes.Remove(pipe);
          pipe?.Dispose();
        }
        if (!connected && !stopped) await Task.Delay(1000).ConfigureAwait(false);
      }
    }

    /// <summary>Identifies the real pipe peer before issuing one narrowly scoped bootstrap.</summary>
    private static async Task Handle(NamedPipeServerStream pipe) {
      var timing = AppUpdates.DiagnosticTimingEnabled && Program.StartupClock.ElapsedMilliseconds < 120000 &&
        Interlocked.Increment(ref startupTimingAttempts) <= 16;
      if (!LocalBridgePipe.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid > int.MaxValue)
        throw new UnauthorizedAccessException();
      using (var peer = Process.GetProcessById((int)pid)) {
        var request = await LocalBridgePipe.ReadLine(pipe).ConfigureAwait(false);
        if (!(request.TryGetValue("version", out var version) && version is int && (int)version == 2)) throw new InvalidDataException();
        object reply;
        if (request.TryGetValue("type", out var type) && (string)type == "registerBrowsers") {
          if (!LocalBridgePipe.HasKeys(request, "version", "type", "application", "origins")) throw new InvalidDataException();
          using (var parent = LocalBridgeProcess.HelperParent(peer)) {
            reply = NodeServiceSession.WithBridgeSession(session => Register(request, parent, session));
          }
        } else {
          var client = request.TryGetValue("client", out var value) ? value as string : null;
          var browser = client != null && Regex.IsMatch(client, @"\Abrowser:[a-p]{32}\z");
          if ((string)type != "connect" || !LocalBridgePipe.HasKeys(request, browser
              ? new[] { "version", "type", "client", "clientNonce", "nativePeerPid" }
              : new[] { "version", "type", "client", "clientNonce" }) ||
              !(request["clientNonce"] is string nonce) || !IsHex(nonce) ||
              !browser && client != "idea" && client != "vscode" && client != "visualstudio") throw new InvalidDataException();
          if (browser) {
            if (!(request["nativePeerPid"] is int nativePid) || nativePid <= 0) throw new UnauthorizedAccessException();
            using (var parent = LocalBridgeProcess.BrowserParent(peer, nativePid)) {
              reply = NodeServiceSession.WithBridgeSession(session => Issue(client, nonce, parent.Id, session));
            }
          } else {
            var editorPid = timing ? AppUpdates.MeasureStartup("bridge-editor-identity", () => LocalBridgeProcess.Editor(peer, client)) : LocalBridgeProcess.Editor(peer, client);
            reply = timing
              ? AppUpdates.MeasureStartup("bridge-session-issue", () => NodeServiceSession.WithBridgeSession(session => Issue(client, nonce, editorPid, session)))
              : NodeServiceSession.WithBridgeSession(session => Issue(client, nonce, editorPid, session));
          }
        }
        if (peer.HasExited) throw new UnauthorizedAccessException();
        await LocalBridgePipe.WriteLine(pipe, reply).ConfigureAwait(false);
      }
    }

    /// <summary>Accepts only the currently admitted Node parent's complete extension allowlist.</summary>
    private static object Register(Dictionary<string, object> request, Process parent, NodeServiceSession.BridgeSession session) {
      if (parent.Id != session.NodePid || parent.StartTime.ToUniversalTime().Ticks != session.NodeCreated ||
          !(request["application"] is string application) || !IsHex(application) ||
          !(request["origins"] is object[] origins) || origins.Length > 64) throw new UnauthorizedAccessException();
      using (var hash = SHA256.Create()) {
        if (application != Hex(hash.ComputeHash(Encoding.UTF8.GetBytes(session.Script.ToLowerInvariant()))))
          throw new UnauthorizedAccessException();
      }
      var accepted = new HashSet<string>(StringComparer.Ordinal);
      foreach (var origin in origins) {
        if (!(origin is string value) || !Regex.IsMatch(value, @"\Achrome-extension://[a-p]{32}/\z") ||
            !accepted.Add(value)) throw new InvalidDataException();
      }
      lock (Sync) {
        BrowserOrigins.Clear();
        foreach (var origin in accepted) BrowserOrigins.Add(origin);
        browserGeneration = session.Credential;
      }
      return new { version = 2, ok = true };
    }

    /// <summary>Derives a short-lived, process-bound key without releasing the Node capability or persisting the key.</summary>
    private static object Issue(string client, string nonce, int peerPid, NodeServiceSession.BridgeSession session) {
      if (session.EditorPort <= 0) throw new InvalidOperationException("Bridge unavailable");
      if (client.StartsWith("browser:", StringComparison.Ordinal)) lock (Sync) {
        if (browserGeneration != session.Credential || !BrowserOrigins.Contains("chrome-extension://" + client.Substring(8) + "/"))
          throw new UnauthorizedAccessException();
      }
      var random = new byte[32];
      using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(random);
      var ticket = Hex(random);
      Array.Clear(random, 0, random.Length);
      var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 30000;
      var capability = Convert.FromBase64String(session.Credential);
      string key;
      try {
        using (var hmac = new HMACSHA256(capability)) {
          var transcript = JsonConvert.SerializeObject(new object[] { "fast-local-bridge-v2", client, peerPid, ticket, expires }, Formatting.None);
          key = Hex(hmac.ComputeHash(Encoding.UTF8.GetBytes(transcript)));
        }
      } finally { Array.Clear(capability, 0, capability.Length); }
      return new { version = 2, ok = true, client, clientNonce = nonce, peerPid, ticket, key, expires, port = session.EditorPort };
    }

    /// <summary>Restricts application hashes and nonces to the protocol's fixed canonical encoding.</summary>
    private static bool IsHex(string value) {
      return value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
    }

    /// <summary>Produces lowercase hexadecimal without culture-dependent formatting.</summary>
    private static string Hex(byte[] value) {
      return BitConverter.ToString(value).Replace("-", "").ToLowerInvariant();
    }
  }
}
