using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace fast.controls {
  /// <summary>Compact theme-aware HSV picker anchored to an existing color field.</summary>
  public sealed class ColorSpectrumPicker : Popup {
    private const double SpectrumWidth = 232;
    private const double AreaHeight = 152;
    private readonly Grid area;
    private readonly Grid hueBar;
    private readonly Border hueSurface;
    private readonly Ellipse areaMarker;
    private readonly Border hueMarker;
    private readonly Border preview;
    private readonly TextBlock hexText;
    private readonly byte alpha;
    private double hue;
    private double saturation;
    private double brightness;

    public event Action<Color> ColorChanged;

    /// <summary>Creates a popover that preserves an existing color's alpha channel.</summary>
    public ColorSpectrumPicker(UIElement anchor, Color initial, string doneLabel, string shadeName, string hueName) {
      PlacementTarget = anchor;
      Placement = PlacementMode.Bottom;
      VerticalOffset = 5;
      AllowsTransparency = true;
      StaysOpen = false;
      PopupAnimation = PopupAnimation.Fade;
      alpha = initial.A;
      ToHsv(initial, out hue, out saturation, out brightness);

      var surface = new Border { Width = 262, Padding = new Thickness(14), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Focusable = true };
      surface.SetResourceReference(Border.BackgroundProperty, "WindowSurfaceBrush");
      surface.SetResourceReference(Border.BorderBrushProperty, "InputSurfaceBorderBrush");
      surface.SetResourceReference(Border.EffectProperty, "FloatingWindowShadowEffect");
      surface.SetResourceReference(TextElement.FontFamilyProperty, "AppFontFamily");
      surface.SetResourceReference(TextElement.FontSizeProperty, "UiFontSizeNormal");
      surface.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { IsOpen = false; e.Handled = true; } };
      Child = surface;
      Opened += (_, __) => surface.Focus();

      var content = new StackPanel();
      surface.Child = content;
      area = new Grid { Width = SpectrumWidth, Height = AreaHeight, Cursor = Cursors.Cross };
      area.Clip = new RectangleGeometry(new Rect(0, 0, SpectrumWidth, AreaHeight), 6, 6);
      AutomationProperties.SetName(area, shadeName);
      var white = new Border { Background = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0), GradientStops = new GradientStopCollection { new GradientStop(Colors.White, 0), new GradientStop(Color.FromArgb(0, 255, 255, 255), 1) } } };
      var black = new Border { Background = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1), GradientStops = new GradientStopCollection { new GradientStop(Color.FromArgb(0, 0, 0, 0), 0), new GradientStop(Colors.Black, 1) } } };
      area.Children.Add(white);
      area.Children.Add(black);
      var areaOverlay = new Canvas { IsHitTestVisible = false };
      areaMarker = new Ellipse { Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2, Fill = Brushes.Transparent, Effect = new System.Windows.Media.Effects.DropShadowEffect { Color = Colors.Black, BlurRadius = 3, ShadowDepth = 0 } };
      areaOverlay.Children.Add(areaMarker);
      area.Children.Add(areaOverlay);
      area.MouseLeftButtonDown += (_, e) => { area.CaptureMouse(); PickShade(e.GetPosition(area)); };
      area.MouseMove += (_, e) => { if (area.IsMouseCaptured) PickShade(e.GetPosition(area)); };
      area.MouseLeftButtonUp += (_, e) => { if (area.IsMouseCaptured) { PickShade(e.GetPosition(area)); area.ReleaseMouseCapture(); } };
      content.Children.Add(area);

      hueBar = new Grid { Width = SpectrumWidth, Height = 16, Margin = new Thickness(0, 12, 0, 12), Cursor = Cursors.Hand };
      hueBar.Clip = new RectangleGeometry(new Rect(0, 0, SpectrumWidth, 16), 8, 8);
      AutomationProperties.SetName(hueBar, hueName);
      var spectrum = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
      foreach (var stop in new[] { Colors.Red, Colors.Yellow, Colors.Lime, Colors.Cyan, Colors.Blue, Colors.Magenta, Colors.Red })
        spectrum.GradientStops.Add(new GradientStop(stop, spectrum.GradientStops.Count / 6.0));
      hueBar.Background = spectrum;
      var hueOverlay = new Canvas { IsHitTestVisible = false };
      hueMarker = new Border { Width = 6, Height = 16, BorderBrush = Brushes.White, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(3) };
      hueOverlay.Children.Add(hueMarker);
      hueBar.Children.Add(hueOverlay);
      hueBar.MouseLeftButtonDown += (_, e) => { hueBar.CaptureMouse(); PickHue(e.GetPosition(hueBar)); };
      hueBar.MouseMove += (_, e) => { if (hueBar.IsMouseCaptured) PickHue(e.GetPosition(hueBar)); };
      hueBar.MouseLeftButtonUp += (_, e) => { if (hueBar.IsMouseCaptured) { PickHue(e.GetPosition(hueBar)); hueBar.ReleaseMouseCapture(); } };
      content.Children.Add(hueBar);

      var footer = new DockPanel { LastChildFill = true };
      var done = new Button { Content = doneLabel, MinWidth = 58, Height = 30, Padding = new Thickness(10, 3, 10, 3) };
      done.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryActionButtonStyle");
      done.Click += (_, __) => IsOpen = false;
      DockPanel.SetDock(done, Dock.Right);
      footer.Children.Add(done);
      preview = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0) };
      preview.SetResourceReference(Border.BorderBrushProperty, "InputSurfaceBorderBrush");
      DockPanel.SetDock(preview, Dock.Left);
      footer.Children.Add(preview);
      hexText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
      hexText.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
      footer.Children.Add(hexText);
      content.Children.Add(footer);
      Refresh();
    }

    /// <summary>Changes saturation and brightness from the square's pointer location.</summary>
    private void PickShade(Point point) {
      saturation = Math.Max(0, Math.Min(1, point.X / SpectrumWidth));
      brightness = 1 - Math.Max(0, Math.Min(1, point.Y / AreaHeight));
      Refresh();
      ColorChanged?.Invoke(FromHsv(hue, saturation, brightness, alpha));
    }

    /// <summary>Changes hue from the horizontal spectrum position.</summary>
    private void PickHue(Point point) {
      hue = Math.Max(0, Math.Min(1, point.X / SpectrumWidth));
      Refresh();
      ColorChanged?.Invoke(FromHsv(hue, saturation, brightness, alpha));
    }

    /// <summary>Updates the current color sample and both selection markers.</summary>
    private void Refresh() {
      area.Background = new SolidColorBrush(FromHsv(hue, 1, 1, 255));
      var color = FromHsv(hue, saturation, brightness, alpha);
      preview.Background = new SolidColorBrush(color);
      hexText.Text = color.A == 255 ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : $"#{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}";
      Canvas.SetLeft(areaMarker, saturation * SpectrumWidth - areaMarker.Width / 2);
      Canvas.SetTop(areaMarker, (1 - brightness) * AreaHeight - areaMarker.Height / 2);
      Canvas.SetLeft(hueMarker, hue * SpectrumWidth - hueMarker.Width / 2);
    }

    /// <summary>Converts the field's RGB color to unit-range HSV coordinates.</summary>
    private static void ToHsv(Color color, out double hue, out double saturation, out double brightness) {
      var r = color.R / 255.0; var g = color.G / 255.0; var b = color.B / 255.0;
      var max = Math.Max(r, Math.Max(g, b));
      var min = Math.Min(r, Math.Min(g, b));
      var delta = max - min;
      brightness = max;
      saturation = max == 0 ? 0 : delta / max;
      if (delta == 0) hue = 0;
      else if (max == r) hue = ((g - b) / delta + 6) % 6 / 6;
      else if (max == g) hue = ((b - r) / delta + 2) / 6;
      else hue = ((r - g) / delta + 4) / 6;
    }

    /// <summary>Converts unit-range HSV coordinates back to a WPF color.</summary>
    private static Color FromHsv(double hue, double saturation, double brightness, byte alpha) {
      var scaled = hue * 6;
      var chroma = brightness * saturation;
      var x = chroma * (1 - Math.Abs(scaled % 2 - 1));
      var offset = brightness - chroma;
      double r, g, b;
      if (scaled < 1) { r = chroma; g = x; b = 0; }
      else if (scaled < 2) { r = x; g = chroma; b = 0; }
      else if (scaled < 3) { r = 0; g = chroma; b = x; }
      else if (scaled < 4) { r = 0; g = x; b = chroma; }
      else if (scaled < 5) { r = x; g = 0; b = chroma; }
      else { r = chroma; g = 0; b = x; }
      return Color.FromArgb(alpha, (byte)Math.Round((r + offset) * 255), (byte)Math.Round((g + offset) * 255), (byte)Math.Round((b + offset) * 255));
    }
  }
}
