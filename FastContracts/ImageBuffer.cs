namespace FastContracts {
  /// <summary>A request-scoped read-only section containing tightly packed BGRA pixels, never a mapping name or path.</summary>
  public sealed class ImageBuffer {
    public long Handle { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Stride { get; set; }
    public int Length { get; set; }

    /// <summary>Checks dimensions and byte bounds before allocating or mapping image memory.</summary>
    public void Validate() {
      if (Width <= 0 || Height <= 0 || Width > 12000 || Height > 12000 ||
          (long)Width * Height > 32000000 || Stride != (long)Width * 4 || Length != (long)Stride * Height)
        throw new System.ArgumentException("Invalid shared image dimensions.");
    }
  }
}
