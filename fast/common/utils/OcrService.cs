using FastContracts;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media.Imaging;

namespace fast.utils {
  internal static class OcrService {
    private const long MaxPixels = 32_000_000;

    /// <summary>Recognizes a file while keeping file access and display on the open side.</summary>
    public static List<object[]> Recognize(string imagePath, bool show) {
      if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return null;
      var match = Regex.Match(imagePath, @"_(\d+)(?=\.[^.]+$)");
      var percent = match.Success ? int.Parse(match.Groups[1].Value) : 100;
      List<object[]> items;
      using (FastBroker.CoreClient.ReserveOcr())
      using (var image = new Bitmap(imagePath)) items = Recognize(image, percent, false);
      if (show) ShowResult(imagePath, items);
      else if (IsOwnedScreenshot(imagePath)) DeleteFile(imagePath);
      return items;
    }

    /// <summary>Copies a caller-owned bitmap to Core as a bounded read-only image buffer.</summary>
    public static List<object[]> Recognize(Bitmap image, int scalePercent, bool show, int screenWidth = 0, int screenHeight = 0) {
      if (image == null) throw new ArgumentNullException(nameof(image));
      if (image.Width <= 0 || image.Height <= 0 || image.Width > 12000 || image.Height > 12000 ||
          (long)image.Width * image.Height > MaxPixels) throw new ArgumentOutOfRangeException(nameof(image), "OCR image exceeds limit");
      if (scalePercent <= 0 || scalePercent > 1000) throw new ArgumentOutOfRangeException(nameof(scalePercent));

      var response = FastBroker.CoreClient.Ocr(image, scalePercent, screenWidth, screenHeight);
      var items = ToItems(response);
      if (show) ShowResult(image, items);
      return items;
    }

    /// <summary>Decodes a bounded PNG in memory for open-side clipboard OCR.</summary>
    public static List<object[]> Recognize(byte[] png, bool show) {
      if (png == null || png.Length < 24 || png.Length > 16 * 1024 * 1024 ||
          png[0] != 137 || png[1] != 80 || png[2] != 78 || png[3] != 71 ||
          png[4] != 13 || png[5] != 10 || png[6] != 26 || png[7] != 10)
        throw new ArgumentException("OCR PNG input is invalid or exceeds limit", nameof(png));
      var width = ReadBigEndian(png, 16);
      var height = ReadBigEndian(png, 20);
      if (width <= 0 || height <= 0 || width > 12000 || height > 12000 || (long)width * height > MaxPixels)
        throw new ArgumentException("OCR PNG dimensions exceed limit", nameof(png));
      using (FastBroker.CoreClient.ReserveOcr())
      using (var stream = new MemoryStream(png, false))
      using (var image = new Bitmap(stream)) return Recognize(image, 100, show);
    }

    /// <summary>Reads PNG dimensions from its IHDR without decoding image pixels.</summary>
    private static uint ReadBigEndian(byte[] bytes, int offset) {
      return (uint)bytes[offset] << 24 | (uint)bytes[offset + 1] << 16 |
        (uint)bytes[offset + 2] << 8 | bytes[offset + 3];
    }

    /// <summary>Converts the typed Core result to the legacy open-side result shape.</summary>
    private static List<object[]> ToItems(OcrResponse response) {
      var items = new List<object[]>();
      if (response?.Boxes == null) return items;
      foreach (var box in response.Boxes)
        items.Add(new object[] { new[] { box.X, box.Y, box.Width, box.Height }, box.Text, box.Score });
      return items;
    }

    /// <summary>Identifies screenshots generated in Fast's own temporary directory.</summary>
    private static bool IsOwnedScreenshot(string path) {
      var fullPath = Path.GetFullPath(path);
      return string.Equals(Path.GetDirectoryName(fullPath), Path.GetFullPath(App.tempDir.TrimEnd('\\')),
        StringComparison.OrdinalIgnoreCase) &&
        Regex.IsMatch(Path.GetFileName(fullPath), @"^[0-9a-z]+_\d+\.png$", RegexOptions.IgnoreCase);
    }

    /// <summary>Displays annotated in-memory OCR output without creating a preview file.</summary>
    private static void ShowResult(Bitmap image, IEnumerable<object[]> items) {
      using (var annotated = new Bitmap(image))
      using (var graphics = Graphics.FromImage(annotated))
      using (var pen = new Pen(Color.Red, 2))
      using (var stream = new MemoryStream()) {
        foreach (var item in items) {
          var box = (int[])item[0];
          graphics.DrawRectangle(pen, box[0] - box[2] / 2, box[1] - box[3] / 2, box[2], box[3]);
        }
        annotated.Save(stream, ImageFormat.Png);
        stream.Position = 0;
        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.StreamSource = stream;
        source.EndInit();
        source.Freeze();
        var windowWidth = Math.Min(1000, image.Width + 32);
        var windowHeight = Math.Min(800, image.Height + 56);
        Application.Current?.Dispatcher.BeginInvoke(new Action(() => new Window {
          Title = "OCR",
          Content = new System.Windows.Controls.Image { Source = source },
          Width = windowWidth,
          Height = windowHeight
        }.Show()));
      }
    }

    /// <summary>Writes and opens the annotated result for the existing file-based workflow.</summary>
    private static void ShowResult(string imagePath, IEnumerable<object[]> items) {
      var outputDirectory = Path.Combine(Path.GetTempPath(), "FastGoTo", "ocr");
      Directory.CreateDirectory(outputDirectory);
      var output = Path.Combine(outputDirectory, Path.GetFileNameWithoutExtension(imagePath) + ".png");
      using (var bitmap = new Bitmap(imagePath))
      using (var graphics = Graphics.FromImage(bitmap))
      using (var pen = new Pen(Color.Red, 2)) {
        foreach (var item in items) {
          var box = (int[])item[0];
          graphics.DrawRectangle(pen, box[0] - box[2] / 2, box[1] - box[3] / 2, box[2], box[3]);
        }
        bitmap.Save(output, ImageFormat.Png);
      }
      Process.Start(new ProcessStartInfo(output) { UseShellExecute = true });
    }

    /// <summary>Deletes an owned temporary screenshot and records failures.</summary>
    private static void DeleteFile(string path) {
      try { File.Delete(path); }
      catch (Exception error) { Log.Error(error); }
    }
  }
}
