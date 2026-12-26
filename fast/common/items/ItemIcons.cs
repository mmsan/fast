using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Newtonsoft.Json;

namespace fast {
  /// <summary>Only the bundled Element Plus geometry or bounded PNG thumbnails reach WPF.</summary>
  internal static class ItemIcons {
    internal const string Default = "Box", DefaultColor = "#b56327";
    private const string Png = "data:image/png;base64,";
    private static readonly Dictionary<string, string[]> Glyphs = Load();

    /// <summary>Loads trusted geometry exported from the web UI's pinned icon package.</summary>
    private static Dictionary<string, string[]> Load() {
      using var stream = typeof(ItemIcons).Assembly.GetManifestResourceStream("fast.ItemGlyphs.json");
      using var reader = new StreamReader(stream);
      return JsonConvert.DeserializeObject<Dictionary<string, string[]>>(reader.ReadToEnd());
    }

    /// <summary>Checks a draft without ever parsing a user-provided vector or URL.</summary>
    internal static bool Valid(string icon, string color, IEnumerable<string> ids) {
      return Regex.IsMatch(color, @"\A#[a-fA-F0-9]{6}\z") &&
        (Glyphs.ContainsKey(icon) || ids.Any(id => icon == "custom:" + id));
    }

    /// <summary>Checks IHDR dimensions before decoding and detaches the image from its input stream.</summary>
    internal static BitmapSource Thumbnail(string src) {
      try {
        if (src == null || !src.StartsWith(Png, StringComparison.Ordinal) || src.Length > 137000)
          throw new InvalidDataException();
        var data = Convert.FromBase64String(src.Substring(Png.Length));
        if (data.Length < 33 || data.Length > 102400 ||
            !data.Take(16).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10,0,0,0,13,73,72,68,82}) ||
            data[16] + data[17] + data[18] + data[20] + data[21] + data[22] != 0 ||
            data[19] == 0 || data[19] > 144 || data[23] == 0 || data[23] > 144)
          throw new InvalidDataException();
        using var input = new MemoryStream(data);
        var bitmap = new PngBitmapDecoder(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        if (bitmap.PixelWidth != data[19] || bitmap.PixelHeight != data[23]) throw new InvalidDataException();
        bitmap.Freeze();
        return bitmap;
      } catch (Exception) {
        throw new InvalidOperationException("INVALID_ICON");
      }
    }

    /// <summary>Normalizes a thumbnail to a single raster frame without file metadata or trailing content.</summary>
    internal static string Normalize(string src) {
      var frame = Thumbnail(src);
      var encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(new WriteableBitmap(frame)));
      using var output = new MemoryStream();
      encoder.Save(output);
      if (output.Length > 102400) throw new InvalidOperationException("INVALID_ICON");
      return Png + Convert.ToBase64String(output.ToArray());
    }

    /// <summary>Renders individual paths independently, preserving nonzero winding and internal cutouts.</summary>
    internal static ImageSource Render(string icon, string color, string src) {
      if (src != null) return Thumbnail(src);
      if (!Glyphs.TryGetValue(icon, out var paths)) paths = Glyphs[Default];
      var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
      var drawing = new DrawingGroup();
      foreach (var path in paths) {
        drawing.Children.Add(new GeometryDrawing(brush, null, Geometry.Parse("F1 " + path)));
      }
      var image = new DrawingImage(drawing);
      image.Freeze();
      return image;
    }
  }
}
