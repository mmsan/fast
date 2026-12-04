using System.Collections.Generic;

namespace FastContracts {
  public enum ImageRecognitionMode { Single, Multiple, Fuzzy, Icon }

  /// <summary>Authorized, request-scoped images and one matching operation.</summary>
  public sealed class ImageRecognitionRequest {
    public ImageBuffer Screen { get; set; }
    public ImageBuffer Template { get; set; }
    public ImageRecognitionMode Mode { get; set; }
    public bool WithColor { get; set; }
  }

  /// <summary>Image-relative match centers and dimensions, with no image content.</summary>
  public sealed class ImageRecognitionResponse {
    public List<ImageMatch> Matches { get; set; }
  }

  public sealed class ImageMatch {
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public float Rate { get; set; }
  }
}
