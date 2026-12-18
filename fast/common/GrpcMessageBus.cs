using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FastGrpc;
using Grpc.Core;

namespace fast {
  internal static class GrpcMessageBus {
    private static readonly ConcurrentDictionary<string, (int Id, string Kind, long Start)> diagnosticCalls = new();
    private static int diagnosticCallCount, diagnosticRecordCount;
    internal static readonly TimeSpan RecoveryGrace = TimeSpan.FromSeconds(10);
    private static readonly ConcurrentDictionary<string, long> delayedNotifications = new();
    private static int recoveryNotificationPending;

    /// <summary>Checks bus dispatch after a recovery grace period without replaying the failed command.</summary>
    private static async Task ReportPersistentTransportFailure() {
      if (Interlocked.CompareExchange(ref recoveryNotificationPending, 1, 0) != 0) return;
      try {
        await Task.Delay(RecoveryGrace).ConfigureAwait(false);
        // An empty topic is rejected before dispatch to receivers, so this probe has no command effects.
        ClientWhenBound?.Publish(new BusMessage(), headers: OpenServiceAuth.Headers(), deadline: DateTime.UtcNow.AddSeconds(2));
      } catch (RpcException ex) {
        Log.Error(BusUnavailable + ex.Status.ToString(), "gRPC_err");
      } catch (Exception ex) {
        Log.Error(PublishFailed + ex.Message);
      } finally {
        Interlocked.Exchange(ref recoveryNotificationPending, 0);
      }
    }

    /// <summary>Identifies replaceable background state; command delivery failures remain visible and are never replayed.</summary>
    private static bool IsBackgroundNotification(string topic) {
      return topic is Channels.ToIsJsServerStart or Channels.ToIsPyServerStart or Channels.ToContext or
        Channels.ToFocusCmdContent or Channels.ToFocusCmdCancel or Channels.ToWindowLocationChanged or
        "onClipboardChange" or ScriptConfigurationService.ChangedTopic;
    }

    /// <summary>Recognizes temporary transport failures without hiding authentication or protocol errors.</summary>
    internal static bool IsTemporaryTransportFailure(StatusCode code) {
      return code is StatusCode.Unavailable or StatusCode.DeadlineExceeded or StatusCode.Cancelled;
    }

    /// <summary>Logs a background delivery problem only if another failure confirms it after the grace period.</summary>
    private static void ReportBackgroundFailure(string topic, string reason) {
      var key = topic ?? "";
      var now = Stopwatch.GetTimestamp();
      var first = delayedNotifications.GetOrAdd(key, now);
      if (first >= 0 && now - first >= RecoveryGrace.TotalSeconds * Stopwatch.Frequency &&
          delayedNotifications.TryUpdate(key, -1, first))
        Log.ErrorOnlyLog("gRPC background delivery still failing: " + key + "; " + reason);
    }

    /// <summary>Tracks only bounded locally issued calls, without exposing bus payloads or caller-provided identifiers.</summary>
    private static void BeginDiagnostic(string messageId, string topic) {
      if (!AppUpdates.DiagnosticTimingEnabled) return;
      fastGrpc.MessageBusImpl.Diagnostic = (message, phase, status, targets) =>
        TraceDiagnostic(message.MessageId, phase, status, targets);
      var id = Interlocked.Increment(ref diagnosticCallCount);
      if (id > 64) return;
      var kind = topic switch {
        Channels.ToContext => "context", Channels.ToFocusCmdContent => "focus",
        Channels.ToIsJsServerStart => "node-handshake", Channels.ToIsPyServerStart => "python-handshake",
        Channels.DefaultOpen => "open", Channels.RequestCommon => "request",
        Channels.ToStopJsServer => "node-stop", Channels.ToStopPyServer => "python-stop",
        "clipboardContent" => "clipboard", "onClipboardChange" => "clipboard-change",
        ScriptConfigurationService.ChangedTopic => "configuration", _ => "other"
      };
      diagnosticCalls.TryAdd(messageId, (id, kind, Stopwatch.GetTimestamp()));
      TraceDiagnostic(messageId, "client-begin");
    }

    /// <summary>Records opt-in timing for a known local call; all fields are fixed enums or numeric process-local metadata.</summary>
    internal static void TraceDiagnostic(string messageId, string phase, string status = "none", int targets = -1) {
      if (!AppUpdates.DiagnosticTimingEnabled || messageId == null || !diagnosticCalls.TryGetValue(messageId, out var call)) return;
      var sequence = Interlocked.Increment(ref diagnosticRecordCount);
      if (sequence > 512) return;
      ThreadPool.GetAvailableThreads(out var available, out _);
      ThreadPool.GetMaxThreads(out var maximum, out _);
      ThreadPool.GetMinThreads(out var minimum, out _);
      var elapsed = (Stopwatch.GetTimestamp() - call.Start) * 1000 / Stopwatch.Frequency;
      try {
        Log.log.Info("BUS-TIMING runId=" + Program.StartupId + ";sequence=" + sequence + ";call=" + call.Id +
          ";kind=" + call.Kind + ";phase=" + phase + ";elapsedMs=" + elapsed + ";status=" + status + ";targets=" + targets +
          ";busyWorkers=" + (maximum - available) + ";minWorkers=" + minimum +
          ";pool=" + (Thread.CurrentThread.IsThreadPoolThread ? 1 : 0));
      } catch { }
    }
    private static readonly Lazy<MessageBus.MessageBusClient> LazyClient = new Lazy<MessageBus.MessageBusClient>(() =>
      new MessageBus.MessageBusClient(new Channel($"127.0.0.1:{ServiceEndpoints.HostPort}", ChannelCredentials.Insecure,
        new[] {
          new ChannelOption("grpc.max_receive_message_length", 32 * 1024 * 1024),
          new ChannelOption("grpc.max_send_message_length", 32 * 1024 * 1024)
        })));
    /// <summary>Creates the loopback client only after this process has bound and published its own listener.</summary>
    internal static MessageBus.MessageBusClient ClientWhenBound => ServiceEndpoints.HostPort > 0 ? LazyClient.Value : null;
    private static readonly I18nText PublishFailed = new I18nText(
      "gRPC message publication failed: ", "gRPC 消息发布失败: ", "gRPC 訊息傳送失敗: ",
      "Error al publicar el mensaje gRPC: ", "gRPC メッセージの送信に失敗しました: ",
      "gRPC-Nachricht konnte nicht gesendet werden: ", "Échec de l'envoi du message gRPC : ", ko: "gRPC 메시지 발행 실패: ");
    private static readonly I18nText BusUnavailable = new I18nText(
      "gRPC message bus is unavailable: ", "gRPC 消息总线不可用: ", "gRPC 訊息匯流排無法使用: ",
      "El bus de mensajes gRPC no está disponible: ", "gRPC メッセージバスを利用できません: ",
      "gRPC-Nachrichtenbus ist nicht verfügbar: ", "Le bus de messages gRPC est indisponible : ", ko: "gRPC 메시지 버스를 사용할 수 없습니다: ");

    /// <summary>Publishes once; callers mark only replaceable background requests as quiet during transport recovery.</summary>
    public static long Publish(string topic, string data, bool backgroundRequest = false) {
      var background = IsBackgroundNotification(topic) || backgroundRequest;
      if (ServiceEndpoints.HostPort <= 0) return 0;
      var messageId = Guid.NewGuid().ToString("N");
      BeginDiagnostic(messageId, topic);
      try {
        var client = ClientWhenBound;
        if (client == null) return 0;
        var reply = client.Publish(new BusMessage {
          Topic = topic ?? "",
          Data = data ?? "",
          Source = "csharp",
          MessageId = messageId
        }, headers: OpenServiceAuth.Headers(), deadline: DateTime.UtcNow.AddSeconds(
          topic is "clipboardContent" or "onClipboardChange" ? 10 : 2));
        if (!reply.Ok && !string.IsNullOrWhiteSpace(reply.Error)) {
          if (background && (reply.Error == "Receiver write failed." || reply.Error == "Clipboard transport is busy." ||
              reply.Error == "Clipboard receiver timed out.")) {
            ReportBackgroundFailure(topic, reply.Error);
          } else Log.Error(PublishFailed + reply.Error);
        }
        if (reply.Ok && background) delayedNotifications.TryRemove(topic ?? "", out _);
        TraceDiagnostic(messageId, "client-end", reply.Ok ? "ok" : "rejected");
        return reply.Ok ? 1 : 0;
      } catch (RpcException ex) {
        TraceDiagnostic(messageId, "client-end", ex.StatusCode == StatusCode.DeadlineExceeded ? "deadline" : "rpc-failed");
        if (background && IsTemporaryTransportFailure(ex.StatusCode)) {
          ReportBackgroundFailure(topic, "status=" + ex.StatusCode);
        } else if (IsTemporaryTransportFailure(ex.StatusCode)) {
          _ = ReportPersistentTransportFailure();
        } else Log.Error(BusUnavailable + ex.Status.ToString(), "gRPC_err");
        return 0;
      } catch (Exception ex) {
        TraceDiagnostic(messageId, "client-end", "failed");
        Log.Error(PublishFailed + ex.Message);
        return 0;
      }
    }

    /// <summary>Registers a subscription independently of listener readiness, including during catalog initialization.</summary>
    public static GrpcMessageSubscription CreateSubscription() => new GrpcMessageSubscription();
  }

  internal sealed class GrpcMessageSubscription : IDisposable {
    private static readonly I18nText HandlerFailed = new I18nText(
      "gRPC subscription handler failed: ", "gRPC 订阅消息处理失败: ", "gRPC 訂閱訊息處理失敗: ",
      "Error al procesar un mensaje de suscripción gRPC: ", "gRPC サブスクリプションの処理に失敗しました: ",
      "gRPC-Abonnementnachricht konnte nicht verarbeitet werden: ", "Échec du traitement du message d'abonnement gRPC : ", ko: "gRPC 구독 메시지 처리 실패: ");
    private static readonly I18nText SubscriptionInterrupted = new I18nText(
      "gRPC subscription interrupted: ", "gRPC 消息订阅中断: ", "gRPC 訊息訂閱中斷: ",
      "Suscripción de mensajes gRPC interrumpida: ", "gRPC サブスクリプションが中断されました: ",
      "gRPC-Abonnement unterbrochen: ", "Abonnement aux messages gRPC interrompu : ", ko: "gRPC 구독 중단: ");
    private static readonly I18nText SubscriptionFailed = new I18nText(
      "gRPC subscription failed: ", "gRPC 消息订阅失败: ", "gRPC 訊息訂閱失敗: ",
      "Error en la suscripción de mensajes gRPC: ", "gRPC サブスクリプションに失敗しました: ",
      "gRPC-Abonnement fehlgeschlagen: ", "Échec de l'abonnement aux messages gRPC : ", ko: "gRPC 구독 실패: ");
    private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
    private Task listenTask;

    public event Action<string, string> OnMessage;

    public void SubscribeToChannels(params string[] channels) {
      if (listenTask != null) throw new InvalidOperationException("订阅已经启动");
      var topics = new List<string>(channels ?? Array.Empty<string>());
      var token = cancellation.Token;
      listenTask = Task.Run(() => Listen(topics, token));
    }

    private async Task Listen(List<string> topics, CancellationToken token) {
      var transportFailureReported = false;
      var disconnected = new Stopwatch();
      while (!token.IsCancellationRequested) {
        try {
          var client = GrpcMessageBus.ClientWhenBound;
          if (client == null) {
            await Task.Delay(1000, token).ConfigureAwait(false);
            continue;
          }
          var request = new SubscribeRequest {ClientId = "csharp-" + Guid.NewGuid().ToString("N")};
          request.Topics.AddRange(topics);
          using (var call = client.Subscribe(request, headers: OpenServiceAuth.Headers(), cancellationToken: token)) {
            await call.ResponseHeadersAsync.ConfigureAwait(false);
            transportFailureReported = false;
            disconnected.Reset();
            while (await call.ResponseStream.MoveNext(token).ConfigureAwait(false)) {
              var message = call.ResponseStream.Current;
              try {
                OnMessage?.Invoke(message.Topic, message.Data);
              } catch (Exception ex) {
                Log.Error(HandlerFailed.ToString() + ex);
              }
            }
          }
        } catch (RpcException) when (token.IsCancellationRequested) {
          return;
        } catch (RpcException ex) when (GrpcMessageBus.IsTemporaryTransportFailure(ex.StatusCode)) {
          disconnected.Start();
          if (!token.IsCancellationRequested && !transportFailureReported && disconnected.Elapsed >= GrpcMessageBus.RecoveryGrace) {
            transportFailureReported = true;
            Log.ErrorOnlyLog("gRPC subscription still unavailable; status=" + ex.StatusCode);
          }
        } catch (RpcException ex) {
          Log.Error(SubscriptionInterrupted + ex.Status.ToString(), "gRPC_subscription_err");
        } catch (OperationCanceledException) when (token.IsCancellationRequested) {
          return;
        } catch (Exception ex) when (!token.IsCancellationRequested) {
          Log.Error(SubscriptionFailed + ex.Message, "gRPC_subscription_err");
        }

        try {
          await Task.Delay(100, token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
          return;
        }
      }
    }

    public void Dispose() {
      cancellation.Cancel();
      cancellation.Dispose();
    }
  }
}
