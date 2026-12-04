using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text;
using fast.cmds;
using fast.utils;

namespace fast {
  /// <summary>Bounded, in-memory clipboard transport on the authenticated open message bus.</summary>
  internal static class ClipboardTransfer {
    internal const int MaxMessageBytes = 24 * 1024 * 1024;
    internal const int MaxPngBytes = 16 * 1024 * 1024;
    private const long MaxPixels = 50_000_000;
    private static readonly object publishLock = new object();

    /// <summary>Encodes an authorized clipboard bitmap without writing an intermediate file.</summary>
    internal static ClipbaordContent FromImage(Image image) {
      if (image == null) throw new ArgumentNullException(nameof(image));
      if (image.Width <= 0 || image.Height <= 0 || (long)image.Width * image.Height > MaxPixels)
        throw new InvalidDataException("Clipboard image dimensions exceed the limit.");
      using (var stream = new BoundedPngStream()) {
        image.Save(stream, ImageFormat.Png);
        return new ClipbaordContent {
          type = "image",
          imageName = "clipboard.png",
          imagePngBase64 = Convert.ToBase64String(stream.ToArray())
        };
      }
    }

    /// <summary>Serializes clipboard sends to the single receiver within the fixed byte cap.</summary>
    internal static void Publish(string topic, ClipbaordContent content) {
      if (content == null) throw new ArgumentNullException(nameof(content));
      var json = Json.ToJson(content);
      if (Encoding.UTF8.GetByteCount(json) > MaxMessageBytes)
        throw new InvalidDataException("Clipboard message exceeds 24 MiB.");
      lock (publishLock) {
        // Background changes are best effort; the bus already reports non-transport failures.
        if (GrpcMessageBus.Publish(topic, json) != 1 && topic != "onClipboardChange")
          throw new IOException("Clipboard receiver is unavailable.");
      }
    }

    private sealed class BoundedPngStream : MemoryStream {
      /// <summary>Refuses PNG encoding past the byte cap before the stream grows.</summary>
      public override void Write(byte[] buffer, int offset, int count) {
        if (Length + count > MaxPngBytes) throw new InvalidDataException("Clipboard PNG exceeds 16 MiB.");
        base.Write(buffer, offset, count);
      }

      /// <summary>Refuses single-byte PNG writes past the byte cap.</summary>
      public override void WriteByte(byte value) {
        if (Length >= MaxPngBytes) throw new InvalidDataException("Clipboard PNG exceeds 16 MiB.");
        base.WriteByte(value);
      }

      /// <summary>Refuses explicit stream growth past the PNG byte cap.</summary>
      public override void SetLength(long value) {
        if (value > MaxPngBytes) throw new InvalidDataException("Clipboard PNG exceeds 16 MiB.");
        base.SetLength(value);
      }
    }
  }
}
