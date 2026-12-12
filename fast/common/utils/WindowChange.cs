using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using fast.proto;
using FastGrpc;
using Grpc.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ChangedRegionOverlay = fast.tools.ChangedRegionOverlay;

namespace fast.utils {
  /// <summary>Compares snapshots of one foreground window using Host-owned pixels.</summary>
  internal static class WindowChange {
    internal const string Topic = "windowChange";
    private const int MaxPixels = 32_000_000;
    private const long SnapshotBudget = 128L * 1024 * 1024;
    private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(2);
    private static readonly LinkedList<Baseline> Baselines = new();
    private static readonly System.Threading.Timer Cleanup = new System.Threading.Timer(_ => {
      lock (Baselines) PruneExpired();
    }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));

    private sealed class Frame {
      internal EmitHandler.ClickTarget Target;
      internal uint Dpi;
      internal Rectangle Bounds;
      internal byte[] Pixels;
    }

    private sealed class Baseline {
      internal Guid Id;
      internal string Session;
      internal DateTime Expires;
      internal Frame Frame;
    }

    /// <summary>Captures a baseline or compares it using the authenticated caller's current window.</summary>
    internal static async Task<Response> HandleAsync(string request, ServerCallContext context) {
      try {
        OpenServiceAuth.Require(context);
        var cancellation = context.CancellationToken;
        if (request == null || request.Length > 2048) throw new ArgumentException();
        var body = JObject.Parse(request);
        var session = context.RequestHeaders.Single(entry => entry.Key == OpenServiceAuth.HeaderKey).Value;
        if ((string)body["operation"] == "capture") {
          var id = SaveBaseline(session, context);
          return Reply(new { snapshot = id?.ToString("N") });
        }
        if ((string)body["operation"] != "compare" || body["snapshot"]?.Type != JTokenType.String ||
            !Guid.TryParseExact((string)body["snapshot"], "N", out var idToCompare)) throw new ArgumentException();

        var jitter = (int)Math.Ceiling(Number(body["jitter"], 3, 0, 12));
        var tolerance = (int)Number(body["colorTolerance"], 18, 0, 255);
        var padding = Number(body["padding"], 12, 0, double.MaxValue);
        var near = ReadPoint(body["near"]);
        var show = body["isShow"]?.Type == JTokenType.Boolean && (bool)body["isShow"];
        Frame current;
        Rectangle? region;
        lock (Baselines) {
          cancellation.ThrowIfCancellationRequested();
          OpenServiceAuth.Require(context);
          PruneExpired();
          var baseline = Baselines.FirstOrDefault(item => item.Id == idToCompare && item.Session == session);
          if (baseline == null) return Reply(new { range = (string)null });
          current = Capture(cancellation);
          region = Compare(baseline.Frame, current, jitter, tolerance, padding, near, cancellation);
        }
        if (region == null) return Reply(new { range = (string)null });
        current.Pixels = null;
        OpenServiceAuth.Require(context);
        cancellation.ThrowIfCancellationRequested();
        if (show && !await ChangedRegionOverlay.ShowAsync(region.Value, () => {
          OpenServiceAuth.Require(context);
          return IsCurrent(current);
        }, cancellation)) return Reply(new { range = (string)null });
        OpenServiceAuth.Require(context);
        return Reply(new { range = FormatRange(region.Value) });
      } catch (Exception error) when (error is ArgumentException || error is JsonException || error is OverflowException) {
        throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid window change request"));
      } catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested) {
        throw new RpcException(new Status(StatusCode.Cancelled, "Window change request cancelled"));
      }
    }

    /// <summary>Retains a bounded recent snapshot, without returning pixels or paths to the caller.</summary>
    private static Guid? SaveBaseline(string session, ServerCallContext context) {
      lock (Baselines) {
        context.CancellationToken.ThrowIfCancellationRequested();
        OpenServiceAuth.Require(context);
        PruneExpired();
        var frame = Capture(context.CancellationToken);
        if (frame == null) return null;
        OpenServiceAuth.Require(context);
        var bytes = Baselines.Sum(entry => entry.Frame.Pixels.LongLength) + frame.Pixels.LongLength;
        while (bytes > SnapshotBudget || Baselines.Count >= 8) {
          bytes -= Baselines.First.Value.Frame.Pixels.LongLength;
          Baselines.RemoveFirst();
        }
        var id = Guid.NewGuid();
        Baselines.AddLast(new Baseline {
          Id = id, Session = session, Frame = frame, Expires = DateTime.UtcNow + SnapshotLifetime
        });
        return id;
      }
    }

    /// <summary>Evicts expired pixel buffers while holding the baseline lock.</summary>
    private static void PruneExpired() {
      var now = DateTime.UtcNow;
      while (Baselines.First != null && Baselines.First.Value.Expires <= now) Baselines.RemoveFirst();
    }

    /// <summary>Captures the selected monitor's visible portion of a stable foreground window.</summary>
    private static Frame Capture(CancellationToken cancellation) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      var target = EmitHandler.ReadClickTarget(WindowApi.GetForegroundWindow());
      if (target == null || target.ClassName is "Progman" or "WorkerW" or "#32769" ||
          WindowApi.GetGuiThreadInfo(target.Hwnd).GetValueOrDefault().hwndMoveSize != IntPtr.Zero) return null;

      var rect = ToRectangle(target.Bounds);
      var screen = Screen.FromPoint(new Point(rect.Left + rect.Width / 2, rect.Top + rect.Height / 2));
      var clipped = Rectangle.Intersect(screen.Bounds, rect);
      if (clipped.Width <= 0 || clipped.Height <= 0 || (long)clipped.Width * clipped.Height > MaxPixels) return null;

      var frame = new Frame { Target = target, Dpi = MainWindow.GetDpiForWindow(target.Hwnd), Bounds = clipped };
      using var image = new Images().ScreenShot(clipped.Left, clipped.Top, clipped.Right, clipped.Bottom);
      if (!IsCurrent(frame)) return null;
      cancellation.ThrowIfCancellationRequested();
      var data = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
      try {
        int rowBytes = image.Width * 4;
        frame.Pixels = new byte[rowBytes * image.Height];
        if (data.Stride == rowBytes) Marshal.Copy(data.Scan0, frame.Pixels, 0, frame.Pixels.Length);
        else for (int row = 0; row < image.Height; row++)
          Marshal.Copy(IntPtr.Add(data.Scan0, row * data.Stride), frame.Pixels, row * rowBytes, rowBytes);
      } finally {
        image.UnlockBits(data);
      }
      return frame;
    }

    /// <summary>Verifies that the coordinates still belong to the captured foreground window.</summary>
    private static bool IsCurrent(Frame frame) {
      var target = frame.Target;
      var bounds = target.Bounds;
      var actual = EmitHandler.ReadClickTarget(WindowApi.GetForegroundWindow());
      return EmitHandler.SameClickTarget(actual, target.Hwnd, target.Pid, target.StartTicks, target.ClassName,
          bounds.Left, bounds.Top, bounds.Right, bounds.Bottom) &&
        MainWindow.GetDpiForWindow(target.Hwnd) == frame.Dpi &&
        WindowApi.GetGuiThreadInfo(target.Hwnd).GetValueOrDefault().hwndMoveSize == IntPtr.Zero;
    }

    /// <summary>Compares window-relative pixels, allowing small motion and RGB differences.</summary>
    private static Rectangle? Compare(Frame before, Frame after, int jitter, int tolerance, double padding,
      (double X, double Y)? near, CancellationToken cancellation) {
      if (after == null || before.Dpi != after.Dpi ||
          !EmitHandler.SameClickIdentity(after.Target, before.Target.Hwnd, before.Target.Pid,
            before.Target.StartTicks, before.Target.ClassName) ||
          before.Bounds.Size != after.Bounds.Size) return null;
      var priorWindow = ToRectangle(before.Target.Bounds);
      var window = ToRectangle(after.Target.Bounds);
      if (priorWindow.Size != window.Size ||
          before.Bounds.Left - priorWindow.Left != after.Bounds.Left - window.Left ||
          before.Bounds.Top - priorWindow.Top != after.Bounds.Top - window.Top) return null;

      var box = FindChange(before.Pixels, after.Pixels, after.Bounds, jitter, tolerance, near, cancellation);
      if (box == null) return null;
      return Rectangle.FromLTRB(
        after.Bounds.Left + (int)Math.Max(0, Math.Floor(box.Value.Left - padding)),
        after.Bounds.Top + (int)Math.Max(0, Math.Floor(box.Value.Top - padding)),
        after.Bounds.Left + (int)Math.Min(after.Bounds.Width, Math.Ceiling(box.Value.Right + padding)),
        after.Bounds.Top + (int)Math.Min(after.Bounds.Height, Math.Ceiling(box.Value.Bottom + padding)));
    }

    /// <summary>Finds the strongest change or the one closest to the optional screen point.</summary>
    internal static Rectangle? FindChange(byte[] before, byte[] after, Rectangle bounds, int jitter, int tolerance,
      (double X, double Y)? near, CancellationToken cancellation) {
      int width = bounds.Width, height = bounds.Height, stride = width * 4;
      int step = (int)Math.Ceiling(Math.Sqrt((long)width * height / 2_500_000d));
      int tile = (16 + step - 1) / step * step;
      int columns = (width + tile - 1) / tile, rows = (height + tile - 1) / tile;
      var changes = new int[columns * rows];
      for (int y = 0; y < height; y += step) {
        cancellation.ThrowIfCancellationRequested();
        int top = Math.Max(0, y - jitter), bottom = Math.Min(height - 1, y + jitter);
        int tileRow = y / tile * columns;
        for (int x = 0, i = y * stride; x < width; x += step, i += step * 4) {
          if (Similar(before, i, after, i, tolerance)) continue;
          int left = Math.Max(0, x - jitter), right = Math.Min(width - 1, x + jitter);
          if (jitter != 0 && MatchesNearby(before, after, i, left, top, right, bottom, stride, tolerance) &&
              MatchesNearby(after, before, i, left, top, right, bottom, stride, tolerance)) continue;
          changes[tileRow + x / tile]++;
        }
      }
      for (int row = 0; row < rows; row++) {
        for (int col = 0; col < columns; col++) {
          int samples = (Math.Min(tile, width - col * tile) + step - 1) / step *
            ((Math.Min(tile, height - row * tile) + step - 1) / step);
          int index = row * columns + col;
          if (changes[index] < Math.Max(2, (samples * 7 + 99) / 100)) changes[index] = 0;
        }
      }
      return FindCluster(changes, columns, rows, tile, bounds, near);
    }

    /// <summary>Looks for the source color within the requested physical jitter radius.</summary>
    private static bool MatchesNearby(byte[] source, byte[] target, int offset, int left, int top, int right, int bottom,
      int stride, int tolerance) {
      for (int y = top; y <= bottom; y++)
        for (int i = y * stride + left * 4, end = y * stride + right * 4; i <= end; i += 4)
          if (Similar(source, offset, target, i, tolerance)) return true;
      return false;
    }

    /// <summary>Checks color closeness in a 32-bit screenshot, ignoring the alpha channel.</summary>
    private static bool Similar(byte[] source, int a, byte[] target, int b, int tolerance) =>
      Math.Abs(source[a] - target[b]) <= tolerance && Math.Abs(source[a + 1] - target[b + 1]) <= tolerance &&
      Math.Abs(source[a + 2] - target[b + 2]) <= tolerance;

    /// <summary>Groups nearby changed tiles, bridging one quiet tile between menu rows.</summary>
    private static Rectangle? FindCluster(int[] changes, int columns, int rows, int tile, Rectangle bounds,
      (double X, double Y)? near) {
      Rectangle? best = null;
      double bestDistance = double.PositiveInfinity;
      int bestWeight = 0;
      var pending = new List<int>();
      for (int start = 0; start < changes.Length; start++) {
        if (changes[start] == 0) continue;
        pending.Clear();
        pending.Add(start);
        int left = columns, top = rows, right = 0, bottom = 0, weight = changes[start];
        changes[start] = 0;
        for (int i = 0; i < pending.Count; i++) {
          int col = pending[i] % columns, row = pending[i] / columns;
          left = Math.Min(left, col);
          top = Math.Min(top, row);
          right = Math.Max(right, col + 1);
          bottom = Math.Max(bottom, row + 1);
          for (int ny = Math.Max(0, row - 2); ny <= Math.Min(rows - 1, row + 2); ny++) {
            for (int nx = Math.Max(0, col - 2); nx <= Math.Min(columns - 1, col + 2); nx++) {
              int neighbor = ny * columns + nx;
              if (changes[neighbor] == 0) continue;
              weight += changes[neighbor];
              changes[neighbor] = 0;
              pending.Add(neighbor);
            }
          }
        }
        if (pending.Count < 2) continue;
        var box = Rectangle.FromLTRB(left * tile, top * tile,
          Math.Min(bounds.Width, right * tile), Math.Min(bounds.Height, bottom * tile));
        double distance = 0;
        if (near is { } point) {
          double dx = Math.Max(0, Math.Max(box.Left + bounds.Left - point.X, point.X - box.Right - bounds.Left));
          double dy = Math.Max(0, Math.Max(box.Top + bounds.Top - point.Y, point.Y - box.Bottom - bounds.Top));
          distance = dx * dx + dy * dy;
        }
        if (distance < bestDistance || distance == bestDistance && weight > bestWeight) {
          best = box;
          bestDistance = distance;
          bestWeight = weight;
        }
      }
      return best;
    }

    /// <summary>Reads a bounded numeric option without accepting string coercion.</summary>
    private static double Number(JToken token, double defaultValue, double min, double max) {
      if (token == null) return defaultValue;
      if (token.Type is not (JTokenType.Integer or JTokenType.Float)) throw new ArgumentException();
      double value = (double)token;
      if (double.IsNaN(value) || value < min || value > max) throw new ArgumentException();
      return value;
    }

    /// <summary>Reads an optional absolute screen point used to disambiguate several changes.</summary>
    private static (double X, double Y)? ReadPoint(JToken token) {
      if (token == null || token.Type == JTokenType.Null) return null;
      if (token is not JObject point || point["x"] == null || point["y"] == null) throw new ArgumentException();
      return (Number(point["x"], 0, int.MinValue, int.MaxValue), Number(point["y"], 0, int.MinValue, int.MaxValue));
    }

    /// <summary>Preserves the existing coordinate-range grammar for small or negative coordinates.</summary>
    private static string FormatRange(Rectangle bounds) {
      var fields = new[] { bounds.Left, bounds.Top, bounds.Right, bounds.Bottom }
        .Select(value => value.ToString(CultureInfo.InvariantCulture)).ToArray();
      if (fields.All(field => field.Length <= 2)) fields[0] = bounds.Left.ToString("D3", CultureInfo.InvariantCulture);
      return string.Join(",", fields);
    }

    /// <summary>Converts the physical window rectangle returned by Win32.</summary>
    private static Rectangle ToRectangle(WindowApi.RECT bounds) =>
      Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom);

    /// <summary>Returns only an opaque snapshot ID or coordinate string.</summary>
    private static Response Reply(object payload) =>
      new Response { Ok = true, Data = JsonConvert.SerializeObject(payload) };
  }
}
