using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using FastContracts;

namespace FastBroker {
  /// <summary>Owns one unnamed image section and revokes its read-only Core handle after the request.</summary>
  internal sealed class SharedImageTransfer : IDisposable {
    private MemoryMappedFile mapping;
    private MemoryMappedViewAccessor writer;
    private CoreSession owner;
    internal ImageBuffer Buffer { get; private set; }

    /// <summary>Copies only the authorized bitmap into a bounded, request-owned pixel section.</summary>
    internal SharedImageTransfer(Bitmap image) {
      if (image == null) throw new ArgumentNullException(nameof(image));
      Buffer = new ImageBuffer { Width = image.Width, Height = image.Height };
      Buffer.Stride = checked(Buffer.Width * 4);
      Buffer.Length = checked(Buffer.Stride * Buffer.Height);
      Buffer.Validate();
      try {
        mapping = MemoryMappedFile.CreateNew(null, Buffer.Length, MemoryMappedFileAccess.ReadWrite);
        writer = mapping.CreateViewAccessor(0, Buffer.Length, MemoryMappedFileAccess.ReadWrite);
        using (var normalized = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb)) {
          using (var graphics = Graphics.FromImage(normalized)) {
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.DrawImageUnscaled(image, 0, 0);
          }
          var pixels = normalized.LockBits(new Rectangle(0, 0, normalized.Width, normalized.Height),
            ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
          var row = new byte[Buffer.Stride];
          try {
            for (int y = 0; y < Buffer.Height; y++) {
              Marshal.Copy(IntPtr.Add(pixels.Scan0, y * pixels.Stride), row, 0, row.Length);
              writer.WriteArray((long)y * Buffer.Stride, row, 0, row.Length);
            }
          } finally {
            Array.Clear(row, 0, row.Length);
            normalized.UnlockBits(pixels);
          }
        }
      } catch { Dispose(); throw; }
    }

    /// <summary>Grants only section-read access to the already sandboxed Core process.</summary>
    internal void Share(CoreSession session) {
      if (owner != null) throw new InvalidOperationException("Image section is already shared.");
      Buffer.Handle = session.ShareReadOnlyImage(mapping.SafeMemoryMappedFileHandle.DangerousGetHandle()).ToInt64();
      owner = session;
    }

    /// <summary>Revokes the exact remote handle while the session is still serialized.</summary>
    internal void Revoke() {
      if (owner == null) return;
      owner.ReleaseImageHandle(new IntPtr(Buffer.Handle));
      owner = null;
      Buffer.Handle = 0;
    }

    /// <summary>Clears image bytes and closes all local section resources, including failed calls.</summary>
    public void Dispose() {
      try { Revoke(); }
      finally {
        try {
          if (writer != null) {
            var zero = new byte[Math.Min(65536, Buffer.Length)];
            for (long offset = 0; offset < Buffer.Length; offset += zero.Length)
              writer.WriteArray(offset, zero, 0, (int)Math.Min(zero.Length, Buffer.Length - offset));
          }
        } finally {
          writer?.Dispose(); writer = null;
          mapping?.Dispose(); mapping = null;
        }
      }
    }
  }
}
