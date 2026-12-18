using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FastGrpc;
using Grpc.Core;
using fast;

namespace fastGrpc {
  public class MessageBusImpl : MessageBus.MessageBusBase {
    internal static Action<BusMessage, string, string, int> Diagnostic = null;

    /// <summary>Observes only opted-in local timing without changing delivery when the diagnostic sink fails.</summary>
    private static void TraceDiagnostic(BusMessage message, string phase, string status = "none", int targets = -1) {
      try { Diagnostic?.Invoke(message, phase, status, targets); } catch { }
    }
    private readonly ConcurrentDictionary<string, Subscription> subscriptions =
      new ConcurrentDictionary<string, Subscription>();

    public override async Task<BusReply> Publish(BusMessage request, ServerCallContext context) {
      if (string.IsNullOrWhiteSpace(request.Topic)) {
        return new BusReply {Ok = false, Error = "topic 不能为空"};
      }
      var isClipboard = request.Topic == "clipboardContent" || request.Topic == "onClipboardChange";
      var limit = isClipboard ? ClipboardTransfer.MaxMessageBytes : 4 * 1024 * 1024;
      if (Encoding.UTF8.GetByteCount(request.Data ?? "") > limit)
        return new BusReply {Ok = false, Error = "Message exceeds topic limit."};
      var targets = subscriptions.Values.Where(subscription =>
        subscription.Topics.Contains(request.Topic) &&
        (!isClipboard || subscription.ClientId.StartsWith("node-"))).ToArray();
      TraceDiagnostic(request, "server-begin", targets: targets.Length);
      // ponytail: drop transient notifications without a listener; add replay if missed events cause stale state.
      if (request.Topic == "onClipboardChange" && targets.Length == 0)
        return new BusReply {Ok = true};
      if (isClipboard && targets.Length != 1)
        return new BusReply {Ok = false, Error = "Clipboard requires exactly one receiver."};
      if (isClipboard) return await PublishClipboard(request, targets[0], context).ConfigureAwait(false);
      try {
        var message = request.Clone();
        await Task.WhenAll(targets.Select(subscription => subscription.Write(message))).ConfigureAwait(false);
        TraceDiagnostic(request, "server-end", "ok", targets.Length);
        return new BusReply {Ok = true};
      } catch (Exception) {
        TraceDiagnostic(request, "server-end", "failed", targets.Length);
        return new BusReply {Ok = false, Error = "Receiver write failed."};
      }
    }

    /// <summary>Allows one bounded clipboard write per subscriber; stalled old streams cannot block replacements.</summary>
    private async Task<BusReply> PublishClipboard(BusMessage request, Subscription target, ServerCallContext context) {
      var clipboardPublish = target.ClipboardPublish;
      if (!clipboardPublish.Wait(0))
        return new BusReply {Ok = false, Error = "Clipboard transport is busy."};
      Task write;
      try {
        write = target.Write(request.Clone());
      } catch (Exception error) {
        clipboardPublish.Release();
        return new BusReply {Ok = false, Error = "Clipboard receiver write failed: " + error.GetType().Name +
          (error is RpcException rpc ? " (" + rpc.Status.StatusCode + ")" : "")};
      }
      var timeout = Task.Delay(TimeSpan.FromSeconds(8), context.CancellationToken);
      if (await Task.WhenAny(write, timeout).ConfigureAwait(false) != write) {
        StopSubscription(target);
        _ = write.ContinueWith(completed => {
          var ignored = completed.Exception;
          clipboardPublish.Release();
        }, TaskContinuationOptions.ExecuteSynchronously);
        return new BusReply {Ok = false, Error = "Clipboard receiver timed out."};
      }
      try {
        await write.ConfigureAwait(false);
        return new BusReply {Ok = true};
      } catch (Exception error) {
        StopSubscription(target);
        return new BusReply {Ok = false, Error = "Clipboard receiver write failed: " + error.GetType().Name +
          (error is RpcException rpc ? " (" + rpc.Status.StatusCode + ")" : "")};
      } finally {
        clipboardPublish.Release();
      }
    }

    /// <summary>Removes one exact subscriber and closes its server stream.</summary>
    private void StopSubscription(Subscription target) {
      ((ICollection<KeyValuePair<string, Subscription>>)subscriptions).Remove(
        new KeyValuePair<string, Subscription>(target.ClientId, target));
      target.Stop();
    }

    public override async Task Subscribe(SubscribeRequest request, IServerStreamWriter<BusMessage> responseStream,
      ServerCallContext context) {
      IEnumerable<string> topics=request.Topics;
      var id = string.IsNullOrWhiteSpace(request.ClientId) ? Guid.NewGuid().ToString("N") : request.ClientId;
      var responseHeaders = context.WriteResponseHeadersAsync(new Metadata());
      var subscription = new Subscription(id, responseStream, responseHeaders, topics, context.CancellationToken);
      if (subscriptions.TryGetValue(id, out var previous)) previous.Stop();
      subscriptions[id] = subscription;
      var diagnostic = NodeServiceSession.ObserveSubscription(context, subscription.Cancellation);
      try {
        await responseHeaders.ConfigureAwait(false);
        await Task.Delay(Timeout.Infinite, subscription.Cancellation).ConfigureAwait(false);
      } catch (OperationCanceledException) {
      } finally {
        diagnostic?.Dispose();
        ((ICollection<KeyValuePair<string, Subscription>>)subscriptions).Remove(
          new KeyValuePair<string, Subscription>(id, subscription));
        subscription.Dispose();
      }
    }

    private sealed class Subscription {
      private readonly IServerStreamWriter<BusMessage> responseStream;
      private readonly Task responseHeaders;
      private readonly SemaphoreSlim writeLock = new SemaphoreSlim(1, 1);
      private readonly CancellationToken cancellation;
      private readonly CancellationTokenSource lifetime;

      public HashSet<string> Topics { get; }
      public string ClientId { get; }
      public SemaphoreSlim ClipboardPublish { get; } = new SemaphoreSlim(1, 1);

      public Subscription(string clientId, IServerStreamWriter<BusMessage> responseStream, Task responseHeaders, IEnumerable<string> topics,
        CancellationToken cancellation) {
        ClientId = clientId;
        this.responseStream = responseStream;
        this.responseHeaders = responseHeaders;
        lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        this.cancellation = lifetime.Token;
        Topics = new HashSet<string>(topics ?? Enumerable.Empty<string>());
      }

      public CancellationToken Cancellation => cancellation;

      /// <summary>Stops the subscriber stream after a timeout or replacement.</summary>
      public void Stop() {
        try {
          lifetime.Cancel();
        } catch (ObjectDisposedException) {
          // The stream already ended.
        }
      }

      /// <summary>Releases the subscriber's cancellation registration.</summary>
      public void Dispose() {
        lifetime.Dispose();
      }

      /// <summary>Serializes writes and ends a failed stream so its client can reconnect.</summary>
      public async Task Write(BusMessage message) {
        TraceDiagnostic(message, "stream-wait");
        await writeLock.WaitAsync(cancellation).ConfigureAwait(false);
        TraceDiagnostic(message, "stream-write");
        try {
          await responseHeaders.ConfigureAwait(false);
          await responseStream.WriteAsync(message).ConfigureAwait(false);
          TraceDiagnostic(message, "stream-end", "ok");
        } catch (Exception) {
          Stop();
          throw;
        } finally {
          writeLock.Release();
        }
      }
    }
  }
}
