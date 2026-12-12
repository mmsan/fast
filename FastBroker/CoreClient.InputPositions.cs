using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Requests one bounded batch of input-position decisions.</summary>
    public static InputPositionResponse InputPositions(InputPositionRequest request) {
      if (request == null || !request.IsValid()) throw new ArgumentException("Invalid input positions request.", nameof(request));
      var response = Call<InputPositionRequest, InputPositionResponse>(ProtocolOperation.InputPositions, request);
      if (response == null || !response.IsValid(request)) throw new InvalidDataException("Invalid Core input positions result.");
      return response;
    }
  }
}
