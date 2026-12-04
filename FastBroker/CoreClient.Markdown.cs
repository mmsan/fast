using System;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Returns bounded display content only after checking its open-side capabilities.</summary>
    public static MarkdownResponse Markdown(MarkdownRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid Markdown request.");
      var original = MarkdownOutput.Prepare(request);
      var formulas = new MarkdownFormulaInput(original);
      var prepared = formulas.Request;
      var response = CallIndependent<MarkdownRequest, MarkdownResponse>(ProtocolOperation.Markdown, prepared);
      if (response == null || !response.Validate(prepared)) throw new InvalidDataException("Invalid Markdown response.");
      MarkdownOutput.Validate(prepared, response);
      if (formulas.HasFormulas) {
        formulas.Restore(response);
        if (!response.Validate(original)) throw new InvalidDataException("Invalid Markdown response.");
        MarkdownOutput.Validate(original, response);
      }
      return response;
    }
  }
}
