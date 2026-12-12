using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Requires the closed rollback envelope to authenticate the exact current trust commitment.</summary>
    public static ScriptAuthorizationResponse ScriptAuthorization(ScriptAuthorizationRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid script authorization request.");
      var response = CallCore<ScriptAuthorizationRequest, ScriptAuthorizationResponse>(
        ProtocolOperation.ScriptAuthorization, request, timeoutMilliseconds: 30000);
      if (response == null || !response.Validate(request)) throw new InvalidDataException("ScriptAuthorizationUnavailable");
      return response;
    }
  }
}
