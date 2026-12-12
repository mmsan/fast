using System;
using FastGrpc;
using Grpc.Core;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static class JsGrpcClient {
    private const int BridgeCommandTimeoutMs = 900;

    /// <summary>Reads bounded local editor diagnostics through the current authenticated Node channel only.</summary>
    internal static JArray TryEditorServiceStatus() => TryEditorServiceStatus(out _);

    /// <summary>Reuses that one request to report its outcome; never confuses an idle channel with failure.</summary>
    internal static JArray TryEditorServiceStatus(out NodeServiceSession.RpcDiagnostics diagnostics) {
      NodeServiceSession.RpcSnapshot rpc = null;
      var state = NodeServiceSession.RpcRequestState.NotChecked;
      JArray services = null;
      try {
        rpc = NodeServiceSession.GetRpc();
        state = NodeServiceSession.RpcRequestState.Failed;
        var response = rpc.Invoker.BlockingUnaryCall(ConfigurationRuntimeEffects.RuntimeMethod.Value, null,
          new CallOptions(headers: rpc.Headers, deadline: DateTime.UtcNow.AddSeconds(10)),
          new Request { Data = "{\"protocol\":1,\"operation\":\"localServiceStatus\"}" });
        if (response.Ok && response.Data != null && response.Data.Length <= 8192) {
          var result = JObject.Parse(response.Data);
          services = result["services"] as JArray;
          if ((int?)result["protocol"] == 1 && services?.Count == 3) state = NodeServiceSession.RpcRequestState.Succeeded;
          else services = null;
        }
      } catch (RpcException error) {
        state = error.StatusCode == StatusCode.DeadlineExceeded ? NodeServiceSession.RpcRequestState.TimedOut : NodeServiceSession.RpcRequestState.Failed;
      } catch { state = NodeServiceSession.RpcRequestState.Failed; }
      diagnostics = NodeServiceSession.CaptureRpcDiagnostics(rpc, state);
      return diagnostics.NodeRequest == NodeServiceSession.RpcRequestState.Succeeded ? services : null;
    }

    /// <summary>Obtains an opaque native Input undo checkpoint without reading document contents.</summary>
    public static bool TryBeginInputUndo(out string token) {
      var inputTimingPhase = InputTiming.Point("idea-begin-undo-rpc-begin");
      var succeeded = false;
      token = null;
      try {
        var rpc = NodeServiceSession.GetRpc();
        var response = rpc.Client.BeginInputUndo(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs));
        if (!response.Ok || !Guid.TryParse(response.Data, out _)) return false;
        token = response.Data;
        succeeded = true;
        return true;
      } catch (Exception) {
        return false;
      } finally {
        InputTiming.Point("idea-begin-undo-rpc-end", inputTimingPhase, succeeded ? 1 : 0);
      }
    }

    /// <summary>Restores the captured native Input checkpoint; callers must not retry with physical undo on failure.</summary>
    public static bool TryUndoInput(string token) {
      if (!Guid.TryParse(token, out _)) return false;
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.UndoInput(new Request { Data = token }, headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(16_000)).Ok;
      } catch (Exception) {
        return false;
      }
    }

    /// <summary>Reads editor text, optionally requiring a real selection instead of the current-line fallback.</summary>
    public static bool TryGetSelectedText(out string text, bool selectionOnly = false) {
      var inputTimingPhase = InputTiming.Point("idea-selection-rpc-begin");
      var succeeded = false;
      text = null;
      try {
        var rpc = NodeServiceSession.GetRpc();
        var response = rpc.Client.GetSelectedText(new Request {Data = selectionOnly ? "selectionOnly" : ""}, headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs));
        if (!response.Ok) return false;

        text = response.Data;
        succeeded = true;
        return true;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      } finally {
        InputTiming.Point("idea-selection-rpc-end", inputTimingPhase, succeeded ? 1 : 0);
      }
    }

    public static bool TryGetCurrentLineContent(out string text) {
      var inputTimingPhase = InputTiming.Point("idea-get-line-rpc-begin");
      var succeeded = false;
      text = null;
      try {
        var rpc = NodeServiceSession.GetRpc();
        var response = rpc.Client.GetCurrentLineContent(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs));
        if (!response.Ok) return false;

        text = response.Data;
        succeeded = true;
        return true;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      } finally {
        InputTiming.Point("idea-get-line-rpc-end", inputTimingPhase, succeeded ? 1 : 0);
      }
    }

    /// <summary>Confirms editor focus within the caller's bounded wait budget.</summary>
    public static bool TryIsEditorFocused(out bool focused, int timeoutMs = BridgeCommandTimeoutMs) {
      focused = false;
      try {
        var rpc = NodeServiceSession.GetRpc();
        var response = rpc.Client.IsEditorFocused(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(timeoutMs));
        return response.Ok && bool.TryParse(response.Data, out focused);
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }

    public static bool TryInput(string text) {
      var inputTimingPhase = InputTiming.Point("idea-input-rpc-begin");
      if (text == null) return false;
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.Input(new Request { Data = text }, headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      } finally {
        InputTiming.Point("idea-input-rpc-end", inputTimingPhase);
      }
    }

    public static bool TryFind(string text) {
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.Find(new Request { Data = text }, headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }

    public static bool TryDeleteSelection(string expectedText) {
      if (expectedText == null) return false;
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.DeleteSelection(new Request { Data = expectedText }, headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }

    public static bool TryCtrlW() {
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.CtrlW(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }

    
    
    public static bool TryCtrlShiftW() {
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.CtrlShiftW(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }

    public static bool TryShiftHome() {
      var inputTimingPhase = InputTiming.Point("idea-shift-home-rpc-begin");
      var succeeded = false;
      try {
        var rpc = NodeServiceSession.GetRpc();
        succeeded = rpc.Client.ShiftHome(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
        return succeeded;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      } finally {
        InputTiming.Point("idea-shift-home-rpc-end", inputTimingPhase, succeeded ? 1 : 0);
      }
    }

    public static bool TryMoveUpIfLastLine() {
      try {
        var rpc = NodeServiceSession.GetRpc();
        return rpc.Client.MoveUpIfLastLine(new Request(), headers: rpc.Headers, deadline: DateTime.UtcNow.AddMilliseconds(BridgeCommandTimeoutMs)).Ok;
      } catch (RpcException) {
        return false;
      } catch (Exception) {
        return false;
      }
    }
  }
}
