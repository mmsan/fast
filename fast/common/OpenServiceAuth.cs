using System;
using System.Security.Cryptography;
using System.Linq;
using FastGrpc;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static class OpenServiceAuth {
    internal const string EnvironmentKey = "FAST_OPEN_SERVICE_TOKEN";
    internal const string HeaderKey = "x-fast-open-token";
    private static readonly string token = CreateToken();

    internal static string Token => token;

    /// <summary>Creates metadata for calls between the open services.</summary>
    internal static Metadata Headers() {
      return new Metadata { { HeaderKey, token } };
    }

    /// <summary>Requires an internal host capability or a live path-admitted interpreter session.</summary>
    internal static void Require(ServerCallContext context) {
      var entries = context.RequestHeaders.Where(entry => entry.Key == HeaderKey).ToArray();
      var supplied = entries.Length == 1 ? entries[0].Value : null;
      if (!Matches(supplied, token) && !NodeServiceSession.MatchesToken(supplied) &&
          !NodeServiceSession.MatchesPythonToken(supplied)) {
        // Older Node clients exit on UNAUTHENTICATED from Subscribe. Reject without killing their work during upgrade.
        var code = context.Method == "/fastGrpc.MessageBus/Subscribe" ? StatusCode.Unavailable : StatusCode.Unauthenticated;
        throw new RpcException(new Status(code, "Open service authentication required"));
      }
    }

    /// <summary>Compares capabilities without exiting on the first different character.</summary>
    private static bool Matches(string supplied, string expected) {
      if (supplied == null || supplied.Length != expected.Length) return false;
      var difference = 0;
      for (var i = 0; i < expected.Length; i++) difference |= supplied[i] ^ expected[i];
      return difference == 0;
    }

    /// <summary>Creates a new unpredictable capability for each Fast process.</summary>
    private static string CreateToken() {
      var bytes = new byte[32];
      using (var random = RandomNumberGenerator.Create()) random.GetBytes(bytes);
      return Convert.ToBase64String(bytes);
    }
  }

  internal sealed class OpenServiceInterceptor : Interceptor {

    /// <summary>Authenticates every unary request before its handler runs.</summary>
    public override System.Threading.Tasks.Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
      TRequest request, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation) {
      OpenServiceAuth.Require(context);
      return continuation(request, context);
    }

    /// <summary>Authenticates every subscription before its handler runs.</summary>
    public override System.Threading.Tasks.Task ServerStreamingServerHandler<TRequest, TResponse>(
      TRequest request, IServerStreamWriter<TResponse> responseStream, ServerCallContext context,
      ServerStreamingServerMethod<TRequest, TResponse> continuation) {
      OpenServiceAuth.Require(context);
      return continuation(request, new AuthorizedStream<TResponse>(responseStream, context), context);
    }

    /// <summary>Rechecks a stream capability before each write after a Node session rotates or disconnects.</summary>
    private sealed class AuthorizedStream<T> : IServerStreamWriter<T> {
      private readonly IServerStreamWriter<T> inner;
      private readonly ServerCallContext context;

      internal AuthorizedStream(IServerStreamWriter<T> inner, ServerCallContext context) {
        this.inner = inner;
        this.context = context;
      }

      public WriteOptions WriteOptions { get => inner.WriteOptions; set => inner.WriteOptions = value; }

      /// <summary>Prevents a previously authorized stale subscription from receiving new data.</summary>
      public System.Threading.Tasks.Task WriteAsync(T message) {
        OpenServiceAuth.Require(context);
        return inner.WriteAsync(message);
      }
    }
  }
}
