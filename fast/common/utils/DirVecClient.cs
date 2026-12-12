using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Newtonsoft.Json.Linq;
using Emgu.CV;
using Emgu.CV.Dnn;
using Emgu.CV.Structure;
using Emgu.CV.CvEnum;
using Emgu.CV.Util;
using System.ComponentModel;
using System.Linq;
using fast;
using fast.tools;

public sealed class DirVecClient : IDisposable {
  readonly object _lockObj = new object();
  Net _net;
  bool _disposed;

  int _size = 256;

  // float[] _uiMask = new float[] { 0.50f, 0.83f, 0.50f, 0.17f }; // x,y,w,h(比例)
  float[] _uiMask = new float[] { 1f, 1f, 0f, 0f }; // x,y,w,h(比例)
  static readonly float MEAN_R = 0.485f, MEAN_G = 0.456f, MEAN_B = 0.406f;
  static readonly float STD_R = 0.229f, STD_G = 0.224f, STD_B = 0.225f;

  public DirVecClient(string onnxPath, string cfgPath = null, double? tau = null, double? dir0Deg = null,
    bool useCuda = false, float[] uiMask = null) {
    if (uiMask != null && uiMask.Length == 4) _uiMask = uiMask;
    Load(onnxPath, cfgPath, tau, dir0Deg, useCuda);
  }

  public void Load(string onnxPath, string cfgPath = null, double? tau = null, double? dir0Deg = null,
    bool useCuda = false) {
    if (string.IsNullOrWhiteSpace(onnxPath) || !File.Exists(onnxPath)) throw new FileNotFoundException(onnxPath);

    if (cfgPath == null) {
      var dir = Path.GetDirectoryName(onnxPath) ?? "";
      var baseName = Path.GetFileNameWithoutExtension(onnxPath);
      var cands = new[] {
        Path.Combine(dir, "dirvec18.config.json"),
        Path.ChangeExtension(onnxPath, ".config.json"),
        Path.Combine(dir, baseName + ".json")
      };
      foreach (var c in cands)
        if (File.Exists(c)) {
          cfgPath = c;
          break;
        }
    }

    if (!string.IsNullOrEmpty(cfgPath) && File.Exists(cfgPath)) {
      try {
        var jo = JObject.Parse(File.ReadAllText(cfgPath));
        _size = jo["size"]?.Value<int?>() ?? _size;
        var m = jo["ui_mask"]?.ToObject<float[]>();
        if (m != null && m.Length == 4) _uiMask = m;
      } catch {
      }
    }

    var net = DnnInvoke.ReadNetFromONNX(onnxPath);
    if (useCuda) {
      try {
        net.SetPreferableBackend(Emgu.CV.Dnn.Backend.Cuda);
        net.SetPreferableTarget(Target.Cuda);
      } catch {
        net.SetPreferableBackend(Emgu.CV.Dnn.Backend.Default);
        net.SetPreferableTarget(Target.Cpu);
      }
    } else {
      net.SetPreferableBackend(Emgu.CV.Dnn.Backend.Default);
      net.SetPreferableTarget(Target.Cpu);
    }

    lock (_lockObj) {
      _net?.Dispose();
      _net = net;
    }
  }

  public int PredictFromScreen(int xStart, int yStart, int xEnd, int yEnd, out bool hasEnemy, out string color,
    out Dictionary<int, float> matchs, bool withEnemy = true) {
    if (xEnd < xStart) {
      var t = xEnd;
      xEnd = xStart;
      xStart = t;
    }

    if (yEnd < yStart) {
      var t = yEnd;
      yEnd = yStart;
      yStart = t;
    }

    using var bmp = ScreenShot(xStart, yStart, xEnd, yEnd);
    return Predict(bmp, out hasEnemy, out color, out matchs, withEnemy);
  }

  public int PredictFromImage(string imagePath, out bool hasEnemy, out string color, out Dictionary<int, float> matchs,
    bool withEnemy = true) {
    using Bitmap bmp = new Bitmap(imagePath);
    return Predict(bmp, out hasEnemy, out color, out matchs, withEnemy);
  }

  // public int Predict(Bitmap bmp, out bool hasEnemy, out string color, out Dictionary<int, float> matchs)
  // {
  //   if (_net == null) throw new InvalidOperationException("model not loaded");
  //
  //   using var b24 = bmp.PixelFormat == PixelFormat.Format24bppRgb
  //     ? (Bitmap)bmp.Clone()
  //     : bmp.Clone(new Rectangle(0,0,bmp.Width,bmp.Height), PixelFormat.Format24bppRgb);
  //
  //   hasEnemy = HasCenterColor(b24, 75, out _);
  //
  //   if (HasCenterColor(b24, 25, out color)) return 0;
  //
  //
  //     using var masked = ApplyUiMask(b24, _uiMask);
  //     using var blob = BuildBlobNormalized(masked, _size);
  //     _net.SetInput(blob);
  //
  //     Mat m=null;
  //     try { m=_net.Forward("logits"); } catch { m=_net.Forward(); }
  //     if (m == null) throw new InvalidOperationException("no output");
  //
  //     var arr = m.GetData() as Array;
  //     if (arr == null) throw new InvalidOperationException("bad output");
  //     var flat = new float[arr.Length];
  //     Buffer.BlockCopy(arr, 0, flat, 0, Buffer.ByteLength(arr));
  //     if (flat.Length < 8) throw new InvalidOperationException("expect 8 values");
  //
  //     int best = 0; float bestv = flat[0];
  //     for (int i=1;i<8;i++) if (flat[i] > bestv) { bestv = flat[i]; best = i; }
  //
  //     // 这里把准确率前2个 放到 matchs 里  如: {1:0.4, 3:0.3}
  //     return best + 1; // 1..8
  // }
  //
  //

  public int Predict(Bitmap bmp, out bool hasEnemy, out string color, out Dictionary<int, float> matchs,
    bool withEnemy = true) {
    if (_net == null) throw new InvalidOperationException("model not loaded");
    matchs = new Dictionary<int, float>();

    using var b24 = bmp.PixelFormat == PixelFormat.Format24bppRgb
      ? (Bitmap)bmp.Clone()
      : bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), PixelFormat.Format24bppRgb);
    hasEnemy = false;
    color = null;
    hasEnemy = HasCenterColor(b24, 75, out _);


    if (HasCenterColor(b24, 25, out color)) {
      if (withEnemy) {
        return 0;
      }
    }

    using var masked = ApplyUiMask(b24, _uiMask);
    using var blob = BuildBlobNormalized(masked, _size);
    _net.SetInput(blob);

    Mat m = null;
    try {
      m = _net.Forward("logits");
    } catch {
      m = _net.Forward();
    }

    if (m == null) throw new InvalidOperationException("no output");

    var arr = m.GetData() as Array;
    if (arr == null) throw new InvalidOperationException("bad output");
    var flat = new float[arr.Length];
    Buffer.BlockCopy(arr, 0, flat, 0, Buffer.ByteLength(arr));
    if (flat.Length < 8) throw new InvalidOperationException("expect 8 values");

    int best = 0;
    float bestv = flat[0];
    for (int i = 1; i < 8; i++)
      if (flat[i] > bestv) {
        bestv = flat[i];
        best = i;
      }

    // top2 准确率写入 matchs  (1..8)
    var top2 = flat
      .Select((v, i) => new { cls = i + 1, prob = v })
      .OrderByDescending(x => x.prob)
      .Take(2);

    foreach (var item in top2)
      matchs[item.cls] = item.prob;

    return best + 1;
  }


  static Mat BuildBlobNormalized(Bitmap bmp, int size) {
    using var imgBgr = bmp.ToImage<Bgr, byte>();
    using var rgb = new Mat();
    CvInvoke.CvtColor(imgBgr, rgb, ColorConversion.Bgr2Rgb);

    using var resized = new Mat();
    CvInvoke.Resize(rgb, resized, new Size(size, size), 0, 0, Inter.Linear);

    using var f32 = new Mat();
    resized.ConvertTo(f32, DepthType.Cv32F, 1.0 / 255.0);

    var r = new Mat();
    var g = new Mat();
    var b = new Mat();
    CvInvoke.ExtractChannel(f32, r, 0);
    CvInvoke.ExtractChannel(f32, g, 1);
    CvInvoke.ExtractChannel(f32, b, 2);

    CvInvoke.Subtract(r, new ScalarArray(new MCvScalar(MEAN_R)), r);
    CvInvoke.Subtract(g, new ScalarArray(new MCvScalar(MEAN_G)), g);
    CvInvoke.Subtract(b, new ScalarArray(new MCvScalar(MEAN_B)), b);

    CvInvoke.Divide(r, new ScalarArray(new MCvScalar(STD_R)), r);
    CvInvoke.Divide(g, new ScalarArray(new MCvScalar(STD_G)), g);
    CvInvoke.Divide(b, new ScalarArray(new MCvScalar(STD_B)), b);

    using var merged = new Mat();
    using (var v = new Emgu.CV.Util.VectorOfMat()) {
      v.Push(r);
      v.Push(g);
      v.Push(b);
      CvInvoke.Merge(v, merged);
    }

    return DnnInvoke.BlobFromImage(merged, 1.0, new Size(size, size), new MCvScalar(), false, false);
  }

  static Mat ChannelNorm(Mat ch, float mean, float std) {
    var m = new Mat(ch.Size, DepthType.Cv32F, 1);
    var s = new Mat(ch.Size, DepthType.Cv32F, 1);
    m.SetTo(new MCvScalar(mean));
    s.SetTo(new MCvScalar(std));
    var t = new Mat();
    CvInvoke.Subtract(ch, m, t);
    var y = new Mat();
    CvInvoke.Divide(t, s, y);
    m.Dispose();
    s.Dispose();
    t.Dispose();
    return y;
  }

  static Bitmap ApplyUiMask(Bitmap src, float[] uiMask) {
    var bmp = (Bitmap)src.Clone();
    if (uiMask == null || uiMask.Length != 4) return bmp;
    int w = bmp.Width, h = bmp.Height;
    int x0 = (int)(w * uiMask[0]);
    int y0 = (int)(h * uiMask[1]);
    int ww = (int)(w * uiMask[2]);
    int hh = (int)(h * uiMask[3]);
    int x1 = Math.Min(w, x0 + ww);
    int y1 = Math.Min(h, y0 + hh);
    if (ww > 0 && hh > 0) {
      using var g = Graphics.FromImage(bmp);
      g.FillRectangle(Brushes.Black, x0, y0, x1 - x0, y1 - y0);
    }

    return bmp;
  }

  static bool HasCenterColor(Bitmap bmp, int radius, out string color) {
    using var img = bmp.ToImage<Bgr, byte>();
    using var hsv = new Mat();
    CvInvoke.CvtColor(img, hsv, ColorConversion.Bgr2Hsv);

    int cx = bmp.Width / 2, cy = bmp.Height / 2;
    using var circle = new Mat(bmp.Height, bmp.Width, DepthType.Cv8U, 1);
    circle.SetTo(new MCvScalar(0));
    CvInvoke.Circle(circle, new Point(cx, cy), radius, new MCvScalar(255), -1);

    bool Hit(int hLoDeg, int hHiDeg, double sMin01, double vMin01, int minPix) {
      byte hLo = (byte)(hLoDeg / 2);
      byte hHi = (byte)(hHiDeg / 2);
      byte sMin = (byte)Math.Round(sMin01 * 255.0);
      byte vMin = (byte)Math.Round(vMin01 * 255.0);
      using var mask = new Mat();
      CvInvoke.InRange(
        hsv,
        new ScalarArray(new MCvScalar(hLo, sMin, vMin)),
        new ScalarArray(new MCvScalar(hHi, 255, 255)),
        mask
      );
      using var m2 = new Mat();
      CvInvoke.BitwiseAnd(mask, circle, m2);
      return CvInvoke.CountNonZero(m2) >= minPix;
    }

    color = null;
    // 蓝: 200..235°, S>=0.65, V>=0.55
    bool blue = Hit(200, 235, 0.55, 0.45, 25);
    if (blue) {
      color = "blue";
    }

    // 黄: 38..62°, S>=0.70, V>=0.75
    bool yellow = Hit(38, 62, 0.60, 0.65, 20);
    if (yellow) {
      color = "yellow";
    }

    // 紫: 285..315°, S>=0.65, V>=0.60
    bool purple = Hit(285, 315, 0.55, 0.50, 18);
    bool purpleSoft = Hit(270, 300, 0.40, 0.65, 18);
    if (purple || purpleSoft) {
      color = "purple";
    }

    // 橙: 10..35°, S>=0.70, V>=0.75
    bool orange = Hit(10, 35, 0.70, 0.75, 20);
    if (orange) {
      color = "orange";
    }

    return blue || yellow || purple;
  }

  static bool InHue(float h, float lo, float hi) => (h >= lo && h <= hi);

  static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v) {
    float max = Math.Max(r, Math.Max(g, b));
    float min = Math.Min(r, Math.Min(g, b));
    v = max;
    float d = max - min;
    s = max <= 0 ? 0 : d / max;
    if (d == 0) {
      h = 0;
      return;
    }

    if (max == r) h = 60f * (((g - b) / d) % 6f);
    else if (max == g) h = 60f * (((b - r) / d) + 2f);
    else h = 60f * (((r - g) / d) + 4f);
    if (h < 0) h += 360f;
  }

  public void Dispose() {
    if (_disposed) return;
    _disposed = true;
    lock (_lockObj) {
      _net?.Dispose();
      _net = null;
    }
  }

  static Bitmap ScreenShot(int xStart, int yStart, int xEnd, int yEnd) {
    var bmp = new Bitmap(xEnd - xStart, yEnd - yStart);
    using var g = Graphics.FromImage(bmp);
    g.CopyFromScreen(xStart, yStart, 0, 0, bmp.Size);
    return bmp;
  }
}
