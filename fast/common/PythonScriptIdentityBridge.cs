using System;
using Grpc.Core;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Fixed authenticated RPC; ordinary message-bus publication cannot enter this path.</summary>
  internal static class PythonScriptIdentityBridge {
    internal const string Topic = "pythonScriptIdentity";
    internal static JObject Handle(string json, ServerCallContext context) {
      try {
        var body = ConfigurationRuntimeBridge.Parse(json, 4 * 1024 * 1024);
        ConfigurationScriptTrust.Exact(body, "version", "operation", "requestId", "credential", "generation", "authorizationExpiresAt", "target", "edit");
        ConfigurationScriptTrust.Require((int?)body["version"] == 1 && body["requestId"]?.Type == JTokenType.String &&
          System.Text.RegularExpressions.Regex.IsMatch((string)body["requestId"], "^[0-9a-f]{32}$") && ConfigurationScriptTrust.Integer(body["authorizationExpiresAt"]), "IDENTITY_REPAIR_REQUEST_INVALID");
        var operation = (string)body["operation"];
        ConfigurationScriptTrust.Require(operation == "assignMissingPythonScriptIdentity" || operation == "verifyPythonScriptIdentity", "IDENTITY_REPAIR_REQUEST_INVALID");
        var target = body["target"] as JObject; ConfigurationScriptTrust.Exact(target, "relativePath", "sourceSha256", "sourceBase64", "sourceFileId");
        ConfigurationScriptTrust.Require(target["sourceFileId"]?.Type == JTokenType.String &&
          System.Text.RegularExpressions.Regex.IsMatch((string)target["sourceFileId"], "^[1-9][0-9]{0,19}$"), "IDENTITY_REPAIR_REQUEST_INVALID");
        using (var session = NodeServiceSession.AcquirePythonIdentitySession(context, (string)body["credential"], (string)body["generation"], (long)body["authorizationExpiresAt"]))
        using (var sources = new ConfigurationScriptTrustSources(session.Root, session.Revalidate))
        using (CredentialVault.AcquireExistingWriteLock()) {
          var file = sources.PythonTarget((string)target["relativePath"]); JObject result;
          if (operation == "assignMissingPythonScriptIdentity") {
            var edit = body["edit"] as JObject; ConfigurationScriptTrust.Exact(edit, "offset", "text", "newId", "newToken");
            ConfigurationRuntimeBridge.RequireUnownedPythonIdentity((string)edit["newId"]);
            result = sources.InsertMissingPythonIdentity(file, target, edit, session.Interpreter, session.Revalidate);
          } else {
            ConfigurationScriptTrust.Require(body["edit"]?.Type == JTokenType.Null, "IDENTITY_REPAIR_REQUEST_INVALID");
            result = sources.VerifyPythonIdentity(file, target, session.Interpreter, session.Revalidate);
            ConfigurationRuntimeBridge.RequireUnownedPythonIdentity((string)result["id"]);
          }
          session.Revalidate();
          return new JObject { ["ok"] = true, ["version"] = 1, ["requestId"] = body["requestId"].DeepClone(), ["generation"] = session.Generation, ["result"] = result };
        }
      } catch (ConfigurationScriptTrust.TrustException error) {
        return Failure(error.Code);
      } catch (RpcException) { return Failure("IDENTITY_SESSION_UNAVAILABLE"); }
      catch (OperationCanceledException) { return Failure("IDENTITY_SESSION_UNAVAILABLE"); }
      catch { return Failure("IDENTITY_REPAIR_WRITER_UNAVAILABLE"); }
    }
    private static JObject Failure(string code) => new JObject { ["ok"] = false, ["error"] = new JObject { ["code"] = code } };
  }
}
