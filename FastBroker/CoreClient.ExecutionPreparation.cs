using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Requests execution decisions and accepts only values within the original caller authority.</summary>
    public static ExecutionPreparationResponse PrepareExecution(ExecutionPreparationRequest request) {
      if (request == null || !request.IsValid())
        throw new ArgumentException("Invalid execution preparation request.", nameof(request));
      var response = Call<ExecutionPreparationRequest, ExecutionPreparationResponse>(ProtocolOperation.ExecutionPreparation, request);
      if (response == null || !response.IsValid(request))
        throw new InvalidDataException("Invalid Core execution preparation result.");
      return response;
    }
  }
}
