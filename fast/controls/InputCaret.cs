using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace fast.controls {
  /// <summary>Widens the insertion caret and aligns it to physical screen pixels.</summary>
  public static class InputCaret {
    public static readonly DependencyProperty IsWideProperty = DependencyProperty.RegisterAttached(
      "IsWide", typeof(bool), typeof(InputCaret), new PropertyMetadata(false, OnIsWideChanged));

    private static readonly ConditionalWeakTable<Control, CaretTracker> Trackers =
      new ConditionalWeakTable<Control, CaretTracker>();

    /// <summary>Returns whether the input draws a wider caret.</summary>
    public static bool GetIsWide(DependencyObject input) {
      return (bool)input.GetValue(IsWideProperty);
    }

    /// <summary>Sets whether the input draws a wider caret.</summary>
    public static void SetIsWide(DependencyObject input, bool value) {
      input.SetValue(IsWideProperty, value);
    }

    /// <summary>Tracks the native caret while the input style requests a wider caret.</summary>
    private static void OnIsWideChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e) {
      if (!(sender is Control input)) return;
      if ((bool)e.NewValue) {
        Trackers.Add(input, new CaretTracker(input));
      } else if (Trackers.TryGetValue(input, out var tracker)) {
        tracker.Dispose();
        Trackers.Remove(input);
      }
    }

    /// <summary>Finds the native drawing child without modifying the selection adorner.</summary>
    private static UIElement FindCaret(Control input) {
      if (!(input.Template?.FindName("PART_ContentHost", input) is ScrollViewer host) ||
          !(host.Content is UIElement textView)) return null;
      var adorners = AdornerLayer.GetAdornerLayer(textView)?.GetAdorners(textView);
      if (adorners == null) return null;
      foreach (var adorner in adorners) {
        // .NET Framework WPF draws the caret in a dedicated child of the selection adorner.
        if (adorner.GetType().FullName == "System.Windows.Documents.CaretElement" &&
            VisualTreeHelper.GetChildrenCount(adorner) == 1 &&
            VisualTreeHelper.GetChild(adorner, 0) is UIElement caret &&
            caret.GetType().Name == "CaretSubElement") return caret;
      }
      return null;
    }

    /// <summary>Rounds the target width once and rounds the position separately.</summary>
    private static Matrix AlignToPixels(double center, double pixelsPerUnit, double nativeWidth) {
      const double widthMultiplier = 1.2;
      double originalPixels = nativeWidth * Math.Abs(pixelsPerUnit);
      double width = Math.Max(1, Math.Round(originalPixels * widthMultiplier, MidpointRounding.AwayFromZero));
      double left = center - width / 2;
      double shift = (Math.Round(left) - left) / pixelsPerUnit;
      return new Matrix(width / originalPixels, 0, 0, 1, shift, 0);
    }

    /// <summary>Updates the focused input after layout without drawing a replacement caret.</summary>
    private sealed class CaretTracker : IDisposable {
      private readonly Control input;
      private UIElement caret;
      private MatrixTransform transform;
      private bool tracking;
      private bool composing;

      /// <summary>Listens for input focus and composition transitions.</summary>
      internal CaretTracker(Control input) {
        this.input = input;
        input.GotKeyboardFocus += OnFocus;
        input.LostKeyboardFocus += OnLostFocus;
        input.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(OnCompositionStart), true);
        input.AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(OnCompositionEnd), true);
        Start();
      }

      /// <summary>Starts tracking after the native text control handles keyboard focus.</summary>
      private void OnFocus(object sender, KeyboardFocusChangedEventArgs e) {
        Start();
      }

      /// <summary>Releases the caret when another control takes focus.</summary>
      private void OnLostFocus(object sender, KeyboardFocusChangedEventArgs e) {
        Stop();
      }

      /// <summary>Lets WPF render the interim caret during text composition.</summary>
      private void OnCompositionStart(object sender, TextCompositionEventArgs e) {
        if (tracking && e.TextComposition.AutoComplete == TextCompositionAutoComplete.Off) {
          composing = true;
          RestoreCaret();
        }
      }

      /// <summary>Resumes pixel alignment after WPF commits the composition.</summary>
      private void OnCompositionEnd(object sender, TextCompositionEventArgs e) {
        if (!composing || e.TextComposition.AutoComplete != TextCompositionAutoComplete.Off) return;
        composing = false;
        UpdateAfterInput();
      }

      /// <summary>Updates the caret when its position, zoom, or monitor DPI changes.</summary>
      private void Start() {
        if (tracking || !input.IsKeyboardFocused || (input is TextBoxBase text && text.IsReadOnly)) return;
        tracking = true;
        input.LayoutUpdated += OnLayoutUpdated;
        UpdateAfterInput();
      }

      /// <summary>Waits for WPF to create or update the caret after processing input.</summary>
      private void UpdateAfterInput() {
        input.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(UpdateCaret));
      }

      /// <summary>Realigns the caret after WPF positions the text and its adorners.</summary>
      private void OnLayoutUpdated(object sender, EventArgs e) {
        UpdateCaret();
      }

      /// <summary>Changes only the native caret visual, leaving its drawing and blink to WPF.</summary>
      private void UpdateCaret() {
        if (!tracking || composing || !input.IsKeyboardFocused) return;
        if (caret == null || PresentationSource.FromVisual(caret) == null) {
          RestoreCaret();
          caret = FindCaret(input);
        }
        if (caret == null || (transform == null && caret.RenderTransform != Transform.Identity) ||
            !(VisualTreeHelper.GetParent(caret) is Visual adorner)) return;
        var source = PresentationSource.FromVisual(adorner);
        if (source?.RootVisual == null || source.CompositionTarget == null) return;
        if (!(adorner.TransformToAncestor(source.RootVisual) is Transform toRoot)) {
          RestoreCaret();
          return;
        }
        var toDevice = source.CompositionTarget.TransformToDevice;
        var position = (Point)VisualTreeHelper.GetOffset(caret);
        var center = toDevice.Transform(toRoot.Transform(position));
        var xUnit = toDevice.Transform(toRoot.Value.Transform(new Vector(1, 0)));
        if (Math.Abs(xUnit.Y) > 0.0001 || Math.Abs(xUnit.X) < 0.0001) {
          RestoreCaret();
          return;
        }
        var matrix = AlignToPixels(center.X, xUnit.X, SystemParameters.CaretWidth);
        if (transform == null) {
          transform = new MatrixTransform(matrix);
          caret.RenderTransform = transform;
        } else if (transform.Matrix != matrix) {
          transform.Matrix = matrix;
        }
      }

      /// <summary>Restores the WPF transform without changing a transform set by another owner.</summary>
      private void RestoreCaret() {
        if (transform != null && caret?.RenderTransform == transform) caret.ClearValue(UIElement.RenderTransformProperty);
        transform = null;
        caret = null;
      }

      /// <summary>Stops layout callbacks when the control is no longer editing.</summary>
      private void Stop() {
        tracking = false;
        composing = false;
        input.LayoutUpdated -= OnLayoutUpdated;
        RestoreCaret();
      }

      /// <summary>Detaches event handlers when the style no longer requests caret adjustment.</summary>
      public void Dispose() {
        Stop();
        input.GotKeyboardFocus -= OnFocus;
        input.LostKeyboardFocus -= OnLostFocus;
        input.RemoveHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler(OnCompositionStart));
        input.RemoveHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler(OnCompositionEnd));
      }
    }
  }
}
