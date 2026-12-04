using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Emgu.CV;
using Emgu.CV.CvEnum;
using Emgu.CV.Structure;
using fast.tools;
using cv = Emgu.CV.CvInvoke;

// CvInvoke.UseOpenCL = true;

namespace fast.utils {
  internal class Images {
    #region common

    Bitmap findTempl;
    private static readonly SemaphoreSlim MatchingSlots = new SemaphoreSlim(4, 4);

    /// <summary>Reads the foreground capture target, preserving the command window's previous target.</summary>
    public static IntPtr GetCaptureHwnd() {
      var hwnd = WindowApi.GetForegroundWindow();
      return hwnd == App.mainWindow.Hwnd ? App.LastWindowHwnd : hwnd;
    }

    /// <summary>Resolves the initiating monitor using physical coordinates, including desktop commands.</summary>
    public static Screen GetCaptureScreen() {
      return GetCaptureScreen(out _);
    }

    /// <summary>Resolves the monitor and window bounds from the same foreground snapshot.</summary>
    public static Screen GetCaptureScreen(out Rectangle windowBounds) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      var foreground = WindowApi.GetForegroundWindow();
      var hwnd = foreground == App.mainWindow.Hwnd ? App.LastWindowHwnd : foreground;
      if (hwnd == IntPtr.Zero) throw new InvalidOperationException("未找到截图窗口句柄");

      var className = WindowApi.GetClassName(hwnd);
      if (className == "Progman" || className == "WorkerW" || className == "#32769") {
        var desktopScreen = foreground == App.mainWindow.Hwnd
          ? Screen.FromHandle(App.mainWindow.Hwnd)
          : Screen.FromPoint(Cursor.Position);
        windowBounds = desktopScreen.Bounds;
        return desktopScreen;
      }

      var rect = new WindowApi.RECT();
      if (!WindowApi.GetWindowRect(hwnd, ref rect)) throw new InvalidOperationException("未找到截图窗口范围");
      windowBounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
      return Screen.FromPoint(new Point((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2));
    }

    /// <summary>Checks the selected screen for a bundled icon through Core.</summary>
    private bool FindImg(Bitmap templ, out Point point, bool withColor = false) {
      // Bound allocations before capture, not only the later Core request.
      MatchingSlots.Wait();
      try {
        if (templ == null) throw new Exception("查找图标文件未找到");
        point = Point.Empty;
        var selectedScreen = GetCaptureScreen();
        var origin = new Point();
        using var captured = ScreenShot("0,1,2,3,4", selectedScreen, 10, ref origin);
        var match = FastBroker.CoreClient.MatchImage(captured, templ,
          FastContracts.ImageRecognitionMode.Icon, withColor).Matches.FirstOrDefault();
        if (match == null) return false;
        point = new Point(match.X + origin.X, match.Y + origin.Y);
        return true;
      } finally {
        MatchingSlots.Release();
      }
    }

    private int xStart = 0;
    private int width = 0;
    private int height = 0;
    private int yStart = 0;


    /// <summary>Finds one image using a captured screen and a caller-owned template file.</summary>
    public Dictionary<string, double> FindImage(string filePath, string range, bool withColor, bool isShow) {
      return FindImage_(filePath, range, withColor, isShow);
    }

    /// <summary>Adapts the existing single-result API to the closed pixel matcher.</summary>
    public Dictionary<string, double> FindImage_(string filePath, string range, bool withColor, bool isShow) {
      // Bound allocations before capture, not only the later Core request.
      MatchingSlots.Wait();
      try {
        using var template = LoadTemplate(filePath, withColor);
        var selectedScreen = GetCaptureScreen();
        var map = new Dictionary<string, double>();
        try {
          var origin = new Point();
          using var captured = ScreenShot(range, selectedScreen, 10, ref origin);
          var response = FastBroker.CoreClient.MatchImage(captured, template,
            FastContracts.ImageRecognitionMode.Single, withColor);
          var match = response.Matches.FirstOrDefault();
          if (isShow) {
            using var image = ToUMat(captured);
            showImage(image, match == null ? new List<(int, int, int, int, float)>() :
              new List<(int, int, int, int, float)> {
                (match.X - match.Width / 2, match.Y - match.Height / 2,
                  match.Width, match.Height, match.Rate)
              });
          }
          if (match != null) map = ToMap(match, origin);
        } catch (Exception e) when (!(e is FastBroker.LicenseAccessException)) {
          Log.Error(e);
        }
        return map;
      } finally {
        MatchingSlots.Release();
      }
    }

    /// <summary>Finds all exact image matches in the selected screen range.</summary>
    public List<Dictionary<string, double>> FindImages(
      string filePath, bool isShow, string range = null, bool withColor = false
    ) {
      return FindMatches(filePath, isShow, range, withColor, FastContracts.ImageRecognitionMode.Multiple);
    }

    /// <summary>Finds exact matches, then falls back to fuzzy image matching.</summary>
    public List<Dictionary<string, double>> FindLikeImages(
      string filePath, bool isShow, string range = null, bool withColor = false
    ) {
      return FindMatches(filePath, isShow, range, withColor, FastContracts.ImageRecognitionMode.Fuzzy);
    }

    /// <summary>Captures and displays locally while Core processes only the supplied pixels.</summary>
    private List<Dictionary<string, double>> FindMatches(
      string filePath, bool isShow, string range, bool withColor, FastContracts.ImageRecognitionMode mode
    ) {
      // Bound allocations before capture, not only the later Core request.
      MatchingSlots.Wait();
      try {
        var selectedScreen = GetCaptureScreen();
        var maps = new List<Dictionary<string, double>>();
        try {
          using var template = LoadTemplate(filePath, withColor);
          var origin = new Point();
          using var captured = ScreenShot(range, selectedScreen, 10, ref origin);
          var response = FastBroker.CoreClient.MatchImage(captured, template, mode, withColor);
          if (isShow) {
            using var image = ToUMat(captured);
            showImage(image, response.Matches.Select(e =>
              (e.X - e.Width / 2, e.Y - e.Height / 2, e.Width, e.Height, e.Rate)).ToList());
          }
          maps.AddRange(response.Matches.Select(e => ToMap(e, origin)));
        } catch (Exception e) when (!(e is FastBroker.LicenseAccessException)) {
          Log.Show(e);
        }
        return maps;
      } finally {
        MatchingSlots.Release();
      }
    }

    /// <summary>Decodes an authorized file locally with the previous OpenCV color mode.</summary>
    private static Bitmap LoadTemplate(string filePath, bool withColor) {
      using var mat = new Mat();
      CvInvoke.Imdecode(File.ReadAllBytes(filePath),
        withColor ? ImreadModes.Color : ImreadModes.Grayscale, mat);
      return mat.ToBitmap();
    }

    /// <summary>Converts an image-relative match center to existing absolute result fields.</summary>
    private static Dictionary<string, double> ToMap(FastContracts.ImageMatch match, Point origin) {
      return new Dictionary<string, double> {
        ["left"] = match.X - match.Width / 2 + origin.X,
        ["x"] = match.X + origin.X,
        ["top"] = match.Y - match.Height / 2 + origin.Y,
        ["y"] = match.Y + origin.Y,
        ["width"] = match.Width,
        ["height"] = match.Height,
        ["rate"] = match.Rate
      };
    }

    /// <summary>Displays OCR boxes in the original capture region using the image matching preview.</summary>
    public void ShowOcrResult(Bitmap image, IEnumerable<object[]> items) {
      using var preview = ToUMat(image);
      showImage(preview, items.Select(item => {
        var box = (int[])item[0];
        return (box[0] - box[2] / 2, box[1] - box[3] / 2, box[2], box[3], Convert.ToSingle(item[2]));
      }).ToList());
    }

    public void showImage(
      UMat img,
      List<(int j, int i, int Width, int Height, float rate)> ranges
    ) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      index++;
      string name = "[Down|Right Close|Next]   img" + index;

      var vis = new UMat();
      if (img.NumberOfChannels == 1) CvInvoke.CvtColor(img, vis, ColorConversion.Gray2Bgr);
      else img.CopyTo(vis);

      var imgRect = new Rectangle(0, 0, vis.Cols, vis.Rows);
      var ordered = (ranges ?? new()).OrderByDescending(r => r.rate).ToList();
      for (int idx = 0; idx < ordered.Count; idx++) {
        var r = ordered[idx];
        var rect = Rectangle.Intersect(new Rectangle(r.j, r.i, r.Width, r.Height), imgRect);
        if (rect.Width <= 0 || rect.Height <= 0) continue;
        var color = (idx == 0) ? new MCvScalar(0, 0, 255) : new MCvScalar(0, 255, 0);
        CvInvoke.Rectangle(vis, rect, color, 1);
        CvInvoke.PutText(vis, r.rate.ToString("F3"),
          new Point(rect.X, Math.Max(0, rect.Y - 4)),
          FontFace.HersheySimplex, 0.7, color, 1);
      }

      CvInvoke.Rectangle(
        vis,
        new Rectangle(0, 0, vis.Cols - 1, vis.Rows - 1), // 边框贴合图像
        new MCvScalar(0, 0, 201), // 红色 (BGR)
        1 // 边框粗细，单位像素
      );

      CvInvoke.NamedWindow(name, WindowFlags.Normal);
      CvInvoke.Imshow(name, vis);
      CvInvoke.WaitKey(1);

      var hwnd = IntPtr.Zero;
      for (int t = 0; t < 50 && hwnd == IntPtr.Zero; t++) { // 等句柄
        hwnd = WindowApi.FindWindow(null, name);
        Thread.Sleep(10);
      }

      if (hwnd != IntPtr.Zero) {
        int style = GetWindowLong(hwnd, GWL_STYLE);
        style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU); // 去标题栏与边框
        SetWindowLong(hwnd, GWL_STYLE, style);
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
          SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_FRAMECHANGED | SWP_SHOWWINDOW);

        if (width == 0) WindowApi.MaxWindow(hwnd);
        else WindowApi.MoveWindow(hwnd, xStart, yStart, width, height, true);
        WindowApi.SetForeground(hwnd);
      }

      var last = InputHook.lastInputTime;
      try {
        while (true) {
          int k = CvInvoke.WaitKey(100);
          if (hwnd != IntPtr.Zero && !IsWindow(hwnd)) break;
          if (InputHook.lastInputTime > last) {
            CvInvoke.WaitKey(300);
            break;
          }
        }
      } finally {
        try {
          CvInvoke.DestroyWindow(name);
        } catch {
        }

        CvInvoke.WaitKey(1);
        vis.Dispose();
      }
    }


    [DllImport("user32.dll")]
    static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    const int GWL_STYLE = -16;
    const int WS_CAPTION = 0x00C00000;
    const int WS_THICKFRAME = 0x00040000;
    const int WS_MINIMIZEBOX = 0x00020000;
    const int WS_MAXIMIZEBOX = 0x00010000;
    const int WS_SYSMENU = 0x00080000;

    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOZORDER = 0x0004;
    const uint SWP_FRAMECHANGED = 0x0020;
    const uint SWP_SHOWWINDOW = 0x0040;


    public void Partition(string filePath, bool isShow) {
      var img = new Image<Bgr, byte>(filePath);
      Image<Gray, byte> gray = img.Convert<Gray, byte>();
      Image<Gray, byte> thresh = gray.CopyBlank();
      cv.Threshold(gray, thresh, 0, 255, Emgu.CV.CvEnum.ThresholdType.BinaryInv | Emgu.CV.CvEnum.ThresholdType.Otsu);
      Matrix<byte>
        kernel = new Matrix<byte>(new Byte[3, 3]
          { { 1, 1, 1 }, { 1, 1, 1 }, { 1, 1, 1 } });
      Image<Gray, Byte> opening = thresh.MorphologyEx(Emgu.CV.CvEnum.MorphOp.Open, kernel, new Point(-1, -1), 2,
        Emgu.CV.CvEnum.BorderType.Default, new MCvScalar());
      Image<Gray, Byte> sureBg = opening.Dilate(3);
      UMat distanceTransform = new UMat();
      cv.DistanceTransform(opening, distanceTransform, null, Emgu.CV.CvEnum.DistType.L2, 5);
      double minVal = 0, maxVal = 0;
      Point minLoc = new Point(), maxLoc = new Point();
      cv.MinMaxLoc(distanceTransform, ref minVal, ref maxVal, ref minLoc, ref maxLoc); //Find distanceTransform.max()
      UMat sureFg0 = new UMat();
      cv.Threshold(distanceTransform, sureFg0, 0.7 * maxVal, 255, Emgu.CV.CvEnum.ThresholdType.Binary);
      UMat sureFg = new UMat();
      sureFg0.ConvertTo(sureFg, Emgu.CV.CvEnum.DepthType.Cv8U); //Convert from float to Byte
      UMat unknown = new UMat();
      cv.Subtract(sureBg, sureFg, unknown);
      UMat markers = new UMat();
      cv.ConnectedComponents(sureFg, markers);
      markers = markers + 1;
      UMat zeros = markers - markers; //Create a matrix of zeros (with same type as markers).
      zeros.CopyTo(markers, unknown); //markers[unknown==255] = 0  //Copy zeros to elements where unknown != 0.
      UMat finalMarkers = new UMat();
      cv.Watershed(img, markers);
      UMat mask = new UMat();
      zeros.SetTo(new MCvScalar(-1)); //Reuse zeros matrix - fill with (-1) values.
      cv.Compare(markers, zeros, mask, CmpType.Equal);
      mask.ConvertTo(mask, Emgu.CV.CvEnum.DepthType.Cv8U); //Convert from mask to Byte
      UMat blue = new UMat(img.Rows, img.Cols, Emgu.CV.CvEnum.DepthType.Cv8U, 3);
      blue.SetTo(new MCvScalar(255, 0, 0)); // Make blue image
      blue.CopyTo(img, mask);
      if (isShow) {
        cv.Imshow("mask", mask);
        cv.Imshow("img", img);
        cv.WaitKey();
      }
      // cv.Imwrite("mask.png", mask); //Save output for testing
      // cv.Imwrite("img.png", img);
    }

    // 生成新的 UMat
    public static UMat ToUMat(Bitmap bmp) {
      var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
      var pf = NormalizePixelFormat(bmp); // 保证是 24/32bpp
      var bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, pf);
      try {
        int ch = (pf == PixelFormat.Format24bppRgb) ? 3 : 4;
        using var hdr = new Mat(bmp.Height, bmp.Width, DepthType.Cv8U, ch, bd.Scan0, bd.Stride);
        var u = new UMat();
        hdr.CopyTo(u);
        return u;
      } finally {
        bmp.UnlockBits(bd);
      }
    }

    static PixelFormat NormalizePixelFormat(Bitmap bmp) {
      if (bmp.PixelFormat == PixelFormat.Format24bppRgb ||
          bmp.PixelFormat == PixelFormat.Format32bppArgb ||
          bmp.PixelFormat == PixelFormat.Format32bppPArgb ||
          bmp.PixelFormat == PixelFormat.Format32bppRgb) return bmp.PixelFormat;
      using var tmp = new Bitmap(bmp.Width, bmp.Height, PixelFormat.Format32bppArgb);
      using (var g = Graphics.FromImage(tmp)) g.DrawImageUnscaled(bmp, 0, 0);
      bmp.Dispose();
      return tmp.PixelFormat; // 注意: 若不想 Dispose 原图, 可以改为返回固定的 32bpp 并用 DrawImage 路径
    }


    /// <summary>Captures an existing range, rejecting a caller-specified pixel limit before image allocation.</summary>
    public Bitmap ScreenShot(string range, Screen screen, int grid, ref Point p, long maxPixels = long.MaxValue,
      Rectangle? windowBounds = null) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      xStart = Int32.MaxValue;
      yStart = Int32.MaxValue;
      width = 0;
      height = 0;
      int xEnd = screen.Bounds.Left;
      int yEnd = screen.Bounds.Top;
      if (string.IsNullOrEmpty(range)) {
        var bounds = screen.Bounds;
        if (windowBounds.HasValue) {
          bounds = Rectangle.Intersect(bounds, windowBounds.Value);
        } else {
          var hwnd = GetCaptureHwnd();
          var className = WindowApi.GetClassName(hwnd);
          // Desktop shell rectangles need not cover the monitor selected for capture.
          if (className != "Progman" && className != "WorkerW" && className != "#32769") {
            var topRect = new WindowApi.RECT();
            if (!WindowApi.GetWindowRect(hwnd, ref topRect))
              throw new InvalidOperationException("未找到截图窗口范围");
            bounds = Rectangle.Intersect(bounds,
              Rectangle.FromLTRB(topRect.Left, topRect.Top, topRect.Right, topRect.Bottom));
          }
        }
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidOperationException("截图窗口不在目标屏幕内");
        xStart = bounds.Left;
        yStart = bounds.Top;
        xEnd = bounds.Right;
        yEnd = bounds.Bottom;
        width = bounds.Width;
        height = bounds.Height;
      } else if (Regex.IsMatch(range, @"(\d+[,-]?)+")) {
        var rangeOld = range;
        range = range.Trim(',');
        range = Regex.Replace(range, @"\s+", "");

        var ss = range.Split(',');

        if (ss.Any(v => v.Length > 2)) { // 坐标区域
          if (ss.Length != 4) {
            throw new Exception($"无法识别截图区域 [{rangeOld}]");
          }
          xStart = Convert.ToInt32(ss[0]);
          yStart = Convert.ToInt32(ss[1]);
          xEnd = Convert.ToInt32(ss[2]);
          yEnd = Convert.ToInt32(ss[3]);
        } else {
          List<int> ranges = new List<int>();

          foreach (var s in ss) {
            // 11-23 (矩形 左上-右下)
            // 11, 12, 13,
            // 21, 22, 23
            if (s.Contains("-")) {
              var arr = Regex.Split(s, @"-");
              var ab = Convert.ToInt32(arr[0]);
              var b = ab % 10;
              var a = ab / 10 % 10;
              var cd = Convert.ToInt32(arr[1]);
              var d = cd % 10;
              var c = cd / 10 % 10;
              var rowCount = c - a + 1;
              for (var i = 0; i < rowCount; i++) {
                var colCount = d - b + 1;
                for (var j = 0; j < colCount; j++) {
                  ranges.Add((a + i) * 10 + b + j);
                }
              }
            } else {
              ranges.Add(int.Parse(s.Trim()));
            }
          }

          foreach (var i in ranges) {
            int xs = screen.Bounds.X + i % grid * screen.Bounds.Width / grid;
            int xe = screen.Bounds.X + (i % grid + 1) * screen.Bounds.Width / grid;
            int ys = screen.Bounds.Y + i / grid * screen.Bounds.Height / grid;
            int ye = screen.Bounds.Y + (i / grid + 1) * screen.Bounds.Height / grid;
            if (xs < xStart) {
              xStart = xs;
            }

            if (xe > xEnd) {
              xEnd = xe;
            }

            if (ys < yStart) {
              yStart = ys;
            }

            if (ye > yEnd) {
              yEnd = ye;
            }
          }
        }


        width = xEnd - xStart;
        height = yEnd - yStart;
      } else {
        xStart = screen.Bounds.X;
        yStart = screen.Bounds.Y;
        xEnd = screen.Bounds.Right;
        yEnd = screen.Bounds.Bottom;
      }

      var w = Math.Abs(xEnd - xStart);
      if (w == 0) {
        w = 1;
      }

      var h = Math.Abs(yEnd - yStart);
      if (h == 0) {
        h = 1;
      }

      if ((long)w * h > maxPixels) throw new ArgumentOutOfRangeException(nameof(range), "Capture exceeds pixel limit.");

      try {
        p.X = xStart;
        p.Y = yStart;
        return ScreenShot(xStart, yStart, xStart + w, yStart + h);
      } catch (Exception) {
      }

      {
        p.X = xStart;
        p.Y = yStart;
        return ScreenShot(xStart, yStart, xStart + w, yStart + h);
      }
    }

    /// <summary>Copies physical desktop pixels regardless of the calling thread's DPI awareness.</summary>
    public Bitmap ScreenShot(int xStart, int yStart, int xEnd, int yEnd) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      Bitmap printscreen = new Bitmap(xEnd - xStart, yEnd - yStart);
      using (Graphics graphics = Graphics.FromImage(printscreen)) {
        graphics.CopyFromScreen(xStart, yStart, 0, 0, printscreen.Size);
      }

      return printscreen;
    }




    static int index = 0;

    #endregion

    #region idea

    public bool IsFindShow(bool withColor = false) {
      if (findTempl == null) {
        var findImage = @"./image/find-idea.png";
        if (File.Exists(findImage)) {
          findTempl = new Bitmap(findImage);
        }
      }

      var rr = FindImg(findTempl, out _, withColor);
      return rr;
    }

    Bitmap findRegTempl;

    public bool IsFindRegShow(out Point point, bool withColor = false) {
      if (findRegTempl == null) {
        var findRegImage = @"./image/find-reg-on-idea.png";
        if (File.Exists(findRegImage)) {
          findRegTempl = new Bitmap(findRegImage);
        }
      }

      var rr = FindImg(findRegTempl, out point, withColor);
      return rr;
    }

    #endregion
  }
}
