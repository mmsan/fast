using System;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;

namespace fast {
  public partial class MainWindow {
    internal const string TemporaryInfoTag = "__temp";
    private DockPanel temporaryInfoPanel;
    private RichTextBox temporaryInfoText;
    private string temporaryInfoContent;
    private Hyperlink temporaryInfoCopy;
    private readonly Stopwatch temporaryInfoAge = new Stopwatch();

    /// <summary>Checks age only on the next wake, leaving the current viewing session uninterrupted.</summary>
    private void InitializeTemporaryInfo() {
      IsVisibleChanged += (sender, args) => {
        if (IsVisible && temporaryInfoAge.Elapsed >= TimeSpan.FromSeconds(10)) ClearTemporaryInfo();
      };
      Closed += (sender, args) => ClearTemporaryInfo();
    }

    /// <summary>Displays literal text with the existing copy glyph, bypassing persistent Markdown payloads.</summary>
    private void ShowTemporaryInfo(string text) {
      ClearTemporaryInfo();
      if (text == null || text.Length > 65536) return;
      temporaryInfoText = CopyView<RichTextBox>(RichBox);
      temporaryInfoText.Document = (FlowDocument)System.Windows.Markup.XamlReader.Parse(MarkdownRenderer.TemporaryCodeFrame());
      var content = findVisualChildren<Run>(temporaryInfoText.Document)
        .Single(run => run.Text.Contains(MarkdownRenderer.TemporaryCodeMarker));
      content.Text = text;
      // Search can split the original Run. Keep the exact copy payload for this preview only.
      temporaryInfoContent = text;
      temporaryInfoCopy = findVisualChildren<Hyperlink>(temporaryInfoText.Document).Single();
      temporaryInfoCopy.Tag = null;
      temporaryInfoCopy.NavigateUri = null;
      temporaryInfoCopy.Click += CopyTemporaryInfo_OnClick;
      temporaryInfoText.ContextMenu = null;
      temporaryInfoText.MaxHeight = 320;
      temporaryInfoText.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
      temporaryInfoText.SetResourceReference(Control.ForegroundProperty, "ConsoleTextBrush");
      temporaryInfoText.Document.LineHeight = Math.Max(MarkdownRenderer.lineHeight, CmdTextBox.FontSize * 1.4);
      temporaryInfoText.Document.LineStackingStrategy = LineStackingStrategy.MaxHeight;
      // Let the standard code frame size to the literal content instead of the harmless template marker.
      var font = (System.Windows.Media.FontFamily)FindResource("CodeFontFamily");
      double width = 0;
      foreach (var line in text.Split('\n')) {
        var measured = new System.Windows.Media.FormattedText(line, System.Globalization.CultureInfo.CurrentCulture,
          FlowDirection.LeftToRight, new System.Windows.Media.Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
          CmdTextBox.FontSize, System.Windows.Media.Brushes.Black, System.Windows.Media.VisualTreeHelper.GetDpi(this).PixelsPerDip);
        width = Math.Max(width, measured.WidthIncludingTrailingWhitespace + 30);
      }
      findVisualChildren<Table>(temporaryInfoText.Document).Single().Columns[1].Width =
        new GridLength(Math.Min(MarkdownRenderer.maxWidthMd - 40, Math.Max(30, width)));
      temporaryInfoText.CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy,
        (sender, args) => { CopyTemporaryInfo(); args.Handled = true; },
        (sender, args) => { args.CanExecute = TemporaryInfoIsLive(); args.Handled = true; }));
      temporaryInfoPanel = new DockPanel { LastChildFill = true, Tag = TemporaryInfoTag };
      temporaryInfoPanel.Children.Add(temporaryInfoText);
      InfoPanel.Children.Insert(0, temporaryInfoPanel);
      if (!isCtrlF) lastDoc = temporaryInfoText;
      temporaryInfoAge.Restart();
      ResizeResultView(isShow: true);
    }

    /// <summary>Allows copying throughout the current visible session, regardless of age.</summary>
    private bool TemporaryInfoIsLive() {
      return temporaryInfoText != null && IsVisible;
    }

    /// <summary>Copies a live preview without retaining it in the manual clipboard replay cache.</summary>
    private void CopyTemporaryInfo() {
      if (!TemporaryInfoIsLive()) { ClearTemporaryInfo(); return; }
      fast.utils.WindowApi.copy(temporaryInfoContent);
    }

    /// <summary>Handles the button without embedding text in command links.</summary>
    private void CopyTemporaryInfo_OnClick(object sender, RoutedEventArgs args) {
      CopyTemporaryInfo();
      args.Handled = true;
    }

    /// <summary>Discards controls without sending their content to logs or persistent stores.</summary>
    private void ClearTemporaryInfo() {
      temporaryInfoAge.Reset();
      if (temporaryInfoText != null && lastDoc == temporaryInfoText) {
        if (isCtrlF) ExitRichSearch();
        lastDoc = null;
      }
      if (temporaryInfoText != null) temporaryInfoText.Document.Blocks.Clear();
      if (temporaryInfoCopy != null) { temporaryInfoCopy.IsEnabled = false; temporaryInfoCopy.Click -= CopyTemporaryInfo_OnClick; }
      if (temporaryInfoPanel != null) { InfoPanel.Children.Remove(temporaryInfoPanel); infosRead.Remove(temporaryInfoPanel); temporaryInfoPanel.Children.Clear(); }
      temporaryInfoText = null;
      temporaryInfoContent = null;
      temporaryInfoCopy = null;
      temporaryInfoPanel = null;
    }
  }
}
