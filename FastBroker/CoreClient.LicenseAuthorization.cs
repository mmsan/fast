using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Asks the restricted Core to authenticate bounded server bytes using local issuer keys.</summary>
    public static LicenseVerificationResponse VerifyLicense(LicenseVerificationRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid license verification request.", nameof(request));
      var response = Call<LicenseVerificationRequest, LicenseVerificationResponse>(ProtocolOperation.LicenseAuthorization, request);
      if (response == null || !response.Validate(request)) throw new InvalidDataException("Invalid license verification response.");
      return response;
    }
  }
}
