namespace FastContracts {
  /// <summary>Requests OCR for one broker-owned image; monitor dimensions are zero outside screen capture.</summary>
  public sealed class OcrRequest {
    public ImageBuffer Image { get; set; }
    public int ScalePercent { get; set; }
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
  }

  /// <summary>Returns recognized text boxes in the source image coordinate system.</summary>
  public sealed class OcrResponse {
    public OcrBox[] Boxes { get; set; }
  }

  /// <summary>One recognized text box centered at X and Y.</summary>
  public sealed class OcrBox {
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string Text { get; set; }
    public float Score { get; set; }
  }
}
