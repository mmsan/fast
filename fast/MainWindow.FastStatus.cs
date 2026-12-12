using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using fast.utils;
using Mouse = System.Windows.Input.Mouse;

namespace fast {
  public partial class MainWindow {
    // Snapshot only: unlike isOffHotkey, this must never open the settings store.
    internal static bool? CachedHotkeyDisabledForStatus => _isOffHotkey;

    // Unlike the ordinary lazy getter, a display worker must not write the global cache:
    // a late read could otherwise undo a newer user toggle even after F12 was canceled.
    internal static bool ReadHotkeyDisabledForStatus() {
      var cached = _isOffHotkey;
      if (cached.HasValue) return cached.Value;
      bool disabled;
      using (var db = F.GetDbClient()) disabled = db.GetValueFromHash("fast", "isOffHotkey") == "true";
      return _isOffHotkey ?? disabled; // Prefer a setting populated/changed while the read was in flight.
    }


    private const string FastStatusTag = "fastStates";
    internal const string FastStatusUsageRecoveryLink = "@fast-status/recheck-usage";
    private long fastStatusGeneration;
    private FastStatusDisplay fastStatusDisplay;
    private bool fastStatusHooksInstalled;
    private FastStatusDisplay fastStatusAfterShow;

    /// <summary>F12 alone has a bounded lifetime. Ordinary result/tag behavior is unchanged.</summary>
    internal FastStatusRequest BeginFastStatus(string overview, string commands, string endpoints,
        string licensePending, string editorsPending, string licenseUnavailable, string editorsUnavailable,
        string title, Action firstDisplayCompleted, Action<FastStatusRequest> afterFirstDisplay = null) {
      Dispatcher.VerifyAccess();
      if (!fastStatusHooksInstalled) {
        fastStatusHooksInstalled = true;
        IsVisibleChanged += (sender, args) => { if (!IsVisible && !ReferenceEquals(fastStatusAfterShow, fastStatusDisplay)) CancelFastStatus(); };
        Closed += (sender, args) => CancelFastStatus();
      }
      var previous = fastStatusDisplay;
      var display = new FastStatusDisplay { Generation = ++fastStatusGeneration, Title = title, Completed = firstDisplayCompleted, ReadSlow = afterFirstDisplay };
      display.Request = new FastStatusRequest(overview, commands, endpoints, licensePending, editorsPending,
        licenseUnavailable, editorsUnavailable, () => QueueFastStatus(display, () => PumpFastStatus(display)));
      display.Retry = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
      display.Retry.Tick += (sender, args) => RunFastStatus(display, () => CommitFastStatus(display));
      fastStatusDisplay = display;
      CancelFastStatus(previous); // A completion callback may synchronously start a newer F12.
      RunFastStatus(display, () => PumpFastStatus(display)); // Queue the local snapshot before starting either slow read.
      return display.Request;
    }

    private sealed class FastStatusDisplay {
      internal long Generation;
      internal string Title;
      internal Action Completed;
      internal Action<FastStatusRequest> ReadSlow;
      internal FastStatusRequest Request;
      internal DispatcherTimer Retry;
      internal TextBoxBase View, Pending;
      internal int PendingRevision;
      internal int AppliedRevision = -1;
      internal bool Rendering, Shown, FrameObserved;
      internal EventHandler FirstRendering;
    }

    private bool FastStatusIsCurrent(FastStatusDisplay display) =>
      ReferenceEquals(fastStatusDisplay, display) && display.Generation == fastStatusGeneration && !display.Request.IsCanceled;

    /// <summary>Allows the current F12 view to restart into the existing startup recovery check.</summary>
    private bool TryOpenFastStatusUsageRecovery(TextBoxBase view, string target) {
      if (target != FastStatusUsageRecoveryLink) return false;
      var display = fastStatusDisplay;
      if (display != null && FastStatusIsCurrent(display) && ReferenceEquals(display.View, view) &&
          IsVisible && InfoPanel.Children.Contains(view)) F.Restart();
      return true;
    }

    private void CompleteFastStatusLaunch(FastStatusDisplay display) {
      var callback = display.Completed;
      display.Completed = null; // Reentrant close/new F12 cannot invoke this launcher's callback twice.
      try { callback?.Invoke(); }
      catch (Exception) { Log.ErrorOnlyLog(new InvalidOperationException("F12 launcher completion unavailable.")); }
    }

    private void CancelFastStatus() {
      var display = fastStatusDisplay;
      fastStatusDisplay = null;
      CancelFastStatus(display);
    }

    private void CancelFastStatus(FastStatusDisplay display) {
      if (display == null) return;
      display.Request.Cancel();
      DetachFastStatusRendering(display);
      display.Retry.Stop();
      display.Pending = null;
      display.ReadSlow = null;
      CompleteFastStatusLaunch(display);
    }

    private void RunFastStatus(FastStatusDisplay display, Action action) {
      if (!FastStatusIsCurrent(display)) return;
      try { action(); }
      catch (Exception) {
        Log.ErrorOnlyLog(new InvalidOperationException("F12 status display unavailable."));
        if (FastStatusIsCurrent(display)) CancelFastStatus();
      }
    }

    private void QueueFastStatus(FastStatusDisplay display, Action action, DispatcherPriority priority = DispatcherPriority.Normal) {
      try {
        if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
          Dispatcher.BeginInvoke(priority, new Action(() => RunFastStatus(display, action)));
        else display.Request.Cancel();
      } catch (InvalidOperationException) { display.Request.Cancel(); }
    }

    private void PumpFastStatus(FastStatusDisplay display) {
      if (!FastStatusIsCurrent(display) || display.Rendering || (display.View != null && !display.Shown)) return;
      if (display.Pending != null) { CommitFastStatus(display); return; }
      if (display.View != null && (!IsVisible || !InfoPanel.Children.Contains(display.View))) {
        CancelFastStatus(); return;
      }
      if (display.View != null && display.AppliedRevision == display.Request.Revision) return;
      var markdown = display.Request.Snapshot(out var revision);
      display.Rendering = true;
      Runner.aThread = () => {
        TextBoxBase prepared = null;
        try {
          // The actual native Markdown entry, not generated/concatenated XAML.
          // Use the inner overload: staging must not replace the global lastBox.
          var isXml = false;
          prepared = GetResultBox(I18n.Resolve(display.Title), I18n.Resolve(markdown), false, ref isXml);
          F.RunUI(() => {
            if (prepared != null) {
              TextBlock.SetLineHeight(prepared, MarkdownRenderer.lineHeight);
              prepared.SetResourceReference(Control.ForegroundProperty, "ConsoleTextBrush");
              ApplyResultPadding(prepared, isXml);
            }
          });
        } catch (Exception) {
          prepared = null;
          Log.ErrorOnlyLog(new InvalidOperationException("F12 status rendering unavailable."));
        }
        QueueFastStatus(display, () => {
          display.Rendering = false;
          if (prepared == null) { CancelFastStatus(); return; }
          display.Pending = prepared;
          display.PendingRevision = revision;
          CommitFastStatus(display);
        });
      };
    }

    private void DetachFastStatusRendering(FastStatusDisplay display) {
      if (display.FirstRendering == null) return;
      CompositionTarget.Rendering -= display.FirstRendering;
      display.FirstRendering = null;
    }

    private void ObserveFastStatusRendering(FastStatusDisplay display) {
      if (display.ReadSlow == null) return;
      display.FirstRendering = (sender, args) => {
        if (!FastStatusIsCurrent(display)) { DetachFastStatusRendering(display); return; }
        RunFastStatus(display, () => {
        // An unrelated document/window Rendering event is not this generation's first frame.
        if (!IsVisible || display.View == null || !InfoPanel.Children.Contains(display.View) ||
            !display.View.IsVisible || display.View.ActualHeight <= 0 || display.AppliedRevision < 0) return;
        display.FrameObserved = true;
        DetachFastStatusRendering(display);
        StartFastStatusReadsAfterFrame(display);
        });
      };
      CompositionTarget.Rendering += display.FirstRendering;
    }

    private void StartFastStatusReadsAfterFrame(FastStatusDisplay display) {
      if (!display.Shown || !display.FrameObserved || display.ReadSlow == null) return;
      var readSlow = display.ReadSlow;
      display.ReadSlow = null;
      QueueFastStatus(display, () => {
        if (!IsVisible || !InfoPanel.Children.Contains(display.View)) { CancelFastStatus(); return; }
        readSlow(display.Request);
        if (FastStatusIsCurrent(display)) PumpFastStatus(display);
      }, DispatcherPriority.ContextIdle);
    }

    private bool FastStatusInteractionBusy() {
      // Protect visible user interaction. A selection retained in a hidden result must not
      // prevent a new explicit F12 from opening: the user cannot clear it while hidden.
      return MsgBox.IsSelectingScreenArea || Mouse.LeftButton == MouseButtonState.Pressed ||
        Mouse.RightButton == MouseButtonState.Pressed || (IsVisible && (isCtrlF ||
          InfoPanel.Children.OfType<TextBoxBase>().Any(box => box is RichTextBox rich
            ? !rich.Selection.IsEmpty : box is TextBox text && text.SelectionLength != 0)));
    }

    private void CommitFastStatus(FastStatusDisplay display) {
      display.Retry.Stop();
      if (!FastStatusIsCurrent(display) || display.Pending == null) return;
      if (display.View != null && (!IsVisible || !InfoPanel.Children.Contains(display.View))) {
        CancelFastStatus(); return;
      }
      if (FastStatusInteractionBusy()) { display.Retry.Start(); return; }
      // Never install an older slow snapshot after a newer one, including selection-deferred commits.
      if (display.View != null && display.PendingRevision != display.Request.Revision) {
        display.Pending = null; PumpFastStatus(display); return;
      }
      var prepared = display.Pending;
      display.Pending = null;
      if (display.View == null) {
        // Never attach the staging RichTextBox: the native renderer has its own delayed lastDoc hint.
        if (prepared is RichTextBox stagedInitial) {
          var live = CopyView<RichTextBox>(RichBox);
          var document = stagedInitial.Document;
          stagedInitial.Document = new FlowDocument();
          live.Document = document;
          live.Background = stagedInitial.Background;
          live.BorderThickness = stagedInitial.BorderThickness;
          live.MaxWidth = stagedInitial.MaxWidth;
          live.IsReadOnly = true;
          live.Cursor = stagedInitial.Cursor;
          live.Padding = stagedInitial.Padding;
          TextBlock.SetLineHeight(live, MarkdownRenderer.lineHeight);
          live.SetResourceReference(Control.ForegroundProperty, "ConsoleTextBrush");
          prepared = live;
        } else if (prepared is TextBox literal) literal.TextWrapping = TextWrapping.Wrap;
        CompleteFastStatusLaunch(display);
        if (!FastStatusIsCurrent(display)) return;
        var wasHidden = !IsVisible;
        if (wasHidden) BeforeShow();
        if (!FastStatusIsCurrent(display)) return;
        foreach (var old in InfoPanel.Children.OfType<TextBoxBase>().Where(box => Equals(box.Tag, FastStatusTag)).ToArray())
          removeResult(old);
        prepared.Tag = FastStatusTag;
        prepared.PreviewMouseLeftButtonUp += RichBox_OnLeftUp;
        prepared.MouseMove += RichBox_OnMouseMove;
        prepared.PreviewMouseDoubleClick += RichBox_OnPreviewMouseDoubleClick;
        prepared.SelectionChanged += RichBox_OnSelectionChanged;
        prepared.Unloaded += (sender, args) => {
          if (FastStatusIsCurrent(display) && !InfoPanel.Children.Contains(prepared)) CancelFastStatus();
        };
        display.View = prepared;
        var result = new ResultBean { Title = display.Title, Info = "", Tag = FastStatusTag };
        showResults[result] = prepared;
        InfoPanel.Children.Insert(0, prepared);
        var divider = CopyView<Border>(Line);
        dividsResult[prepared] = divider;
        InfoPanel.Children.Insert(0, divider);
        lastBox = prepared;
        if (prepared is RichTextBox liveDocument) lastDoc = liveDocument;
        HideDoubleLine();
        if (reusltScrollViewer == null) reusltScrollViewer = FindVisualChildItem<ScrollViewer>(ResultPanel, "ResultScorll");
        reusltScrollViewer?.ScrollToVerticalOffset(0);
        isOpenPassive = true;
        // Use the existing placement/resize/Show/Focus/AfterShow lifecycle, guarded at every
        // reentrant boundary. The normal result scheduler and its state are untouched.
        ObserveFastStatusRendering(display);
        ResizeResultView(display, () => {
          display.Shown = true;
          StartFastStatusReadsAfterFrame(display);
          QueueFastStatus(display, () => PumpFastStatus(display), DispatcherPriority.ContextIdle);
        });
      } else {
        var outer = reusltScrollViewer;
        var outerX = outer?.HorizontalOffset ?? 0;
        var outerY = outer?.VerticalOffset ?? 0;
        var innerX = display.View.HorizontalOffset;
        var innerY = display.View.VerticalOffset;
        // Programmatic replacement must not enter the normal double-click auto-selection path.
        display.View.SelectionChanged -= RichBox_OnSelectionChanged;
        try {
          if (display.View is RichTextBox live && prepared is RichTextBox staged) {
            var document = staged.Document;
            staged.Document = new FlowDocument(); // A document may have only one RichTextBox owner.
            live.Document = document;
          } else if (display.View is TextBox liveText && prepared is TextBox stagedText) {
            liveText.Text = stagedText.Text;
          } else {
            // A renderer changing its output kind must not replace a selected/focused live control.
            CancelFastStatus(); return;
          }
        } finally { display.View.SelectionChanged += RichBox_OnSelectionChanged; }
        display.View.MaxWidth = prepared.MaxWidth;
        display.View.Padding = prepared.Padding;
        display.View.UpdateLayout();
        RefreshResultHeight(display.View);
        display.View.ScrollToHorizontalOffset(innerX);
        display.View.ScrollToVerticalOffset(innerY);
        outer?.ScrollToHorizontalOffset(outerX);
        outer?.ScrollToVerticalOffset(outerY);
      }
      display.AppliedRevision = display.PendingRevision;
      if (FastStatusIsCurrent(display) && display.PendingRevision != display.Request.Revision) PumpFastStatus(display);
    }
  }
}
