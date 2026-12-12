using System;
using System.IO;
using System.Text.RegularExpressions;
using Grpc.Core;
using Grpc.Core.Logging;

namespace fast {
  /// <summary>Binds the fixed IPv4 loopback endpoint and classifies proven native port conflicts.</summary>
  internal static class GrpcPortBinding {
    private static readonly object Gate = new object();
    private static BindLogger current;

    /// <summary>Identifies a retryable conflict without treating other startup failures as occupied ports.</summary>
    internal sealed class PortInUseException : IOException {
      internal PortInUseException(IOException inner) : base("Host RPC port is already in use.", inner) { }
    }

    /// <summary>Starts one listener attempt; isolated callers retain the original fail-fast error.</summary>
    internal static Server Start(Func<Server> create, int preferred, bool allowRetry, out int actual) {
      lock (Gate) {
        var original = GrpcEnvironment.Logger;
        var capture = new BindLogger(original, preferred);
        current = capture;
        GrpcEnvironment.SetLogger(capture);
        try {
          var server = create();
          try {
            actual = server.Ports.Add(new ServerPort("127.0.0.1", preferred, ServerCredentials.Insecure));
            server.Start();
            return server;
          } catch (IOException error) when (allowRetry && capture.Conflict) {
            server.KillAsync().GetAwaiter().GetResult();
            throw new PortInUseException(error);
          } catch {
            server.KillAsync().GetAwaiter().GetResult();
            throw;
          }
        } finally {
          current = null;
          GrpcEnvironment.SetLogger(original);
        }
      }
    }

    // Grpc.Core 2.46 drops WinSock errors from IOException; preserve only the native bind classification.
    private sealed class BindLogger : ILogger {
      private readonly ILogger next;
      private readonly string description;
      internal bool Conflict;
      internal BindLogger(ILogger next, int port) {
        this.next = next;
        description = "No address added out of total 1 resolved for '127.0.0.1:" + port + "'";
      }
      private void Inspect(string message) {
        if (!message.Contains("\"description\":\"" + description + "\"")) return;
        var codes = Regex.Matches(message, "\"wsa_error\":([0-9]+)");
        var calls = Regex.Matches(message, "\"syscall\":\"([^\"]+)\"");
        Conflict = codes.Count == 1 && calls.Count == 1 && codes[0].Groups[1].Value == "10048" &&
          calls[0].Groups[1].Value == "bind";
      }
      public ILogger ForType<T>() => new BindLogger(next.ForType<T>(), 0);
      public void Debug(string message) { next.Debug(message); }
      public void Debug(string format, params object[] args) { next.Debug(format, args); }
      public void Info(string message) { next.Info(message); }
      public void Info(string format, params object[] args) { next.Info(format, args); }
      public void Warning(string message) { next.Warning(message); }
      public void Warning(string format, params object[] args) { next.Warning(format, args); }
      public void Warning(Exception error, string message) { next.Warning(error, message); }
      public void Error(string message) { current?.Inspect(message); next.Error(message); }
      public void Error(string format, params object[] args) { current?.Inspect(string.Format(format, args)); next.Error(format, args); }
      public void Error(Exception error, string message) { next.Error(error, message); }
    }
  }
}
