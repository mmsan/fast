using System;

namespace FastContracts {
  /// <summary>Bounded logging arguments attached to the current Core request.</summary>
  public sealed class CoreDiagnostic {
    public string Title { get; set; }
    public string Message { get; set; }
    public string Tag { get; set; }
    public bool IsError { get; set; }
    public bool OnlyLog { get; set; }
    public string FromFile { get; set; }
    public int FromLine { get; set; }

    /// <summary>Rejects oversized or malformed diagnostic values before display.</summary>
    public bool Validate() {
      return Title != null && Title.Length <= 1024 && Message != null && Message.Length <= 8192 &&
        (Tag == null || Tag.Length <= 256) && FromFile != null && FromFile.Length <= 1024 && FromLine >= 0;
    }

  }
}
