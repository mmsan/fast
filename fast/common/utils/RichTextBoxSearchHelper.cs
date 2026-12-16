using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using fast;

public sealed class RichTextBoxSearchHelper : IDisposable {
  private readonly RichTextBox _box;
  private readonly List<MatchItem> _matches = new List<MatchItem>();
  private readonly List<TextEffectTarget> _matchTextEffects = new List<TextEffectTarget>();
  private MatchItem _current;
  private int _currentIndex = -1;
  private bool _disposed;

  private static readonly DependencyProperty ActiveSearchProperty = DependencyProperty.RegisterAttached(
    "ActiveSearch", typeof(RichTextBoxSearchHelper), typeof(RichTextBoxSearchHelper));
  private static readonly DependencyProperty HighlightProperty = DependencyProperty.RegisterAttached(
    "Highlight", typeof(Brush), typeof(RichTextBoxSearchHelper), new PropertyMetadata(null, OnPaletteChanged));
  private static readonly DependencyProperty CurrentHighlightProperty = DependencyProperty.RegisterAttached(
    "CurrentHighlight", typeof(Brush), typeof(RichTextBoxSearchHelper), new PropertyMetadata(null, OnPaletteChanged));
  private static readonly DependencyProperty MatchTextProperty = DependencyProperty.RegisterAttached(
    "MatchText", typeof(Brush), typeof(RichTextBoxSearchHelper), new PropertyMetadata(null, OnPaletteChanged));

  private Brush HighlightBrush => (Brush)_box.GetValue(HighlightProperty);
  private Brush CurrentHighlightBrush => (Brush)_box.GetValue(CurrentHighlightProperty);

  /// <summary>Repaint the affected matches without moving the current search position.</summary>
  private static void OnPaletteChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) {
    if (!(sender.GetValue(ActiveSearchProperty) is RichTextBoxSearchHelper search) ||
        !(args.NewValue is Brush brush))
      return;

    if (args.Property == MatchTextProperty) {
      foreach (var target in search._matchTextEffects)
        target.TextEffect.Foreground = brush;
    } else if (args.Property == CurrentHighlightProperty) {
      search.ApplyBackground(search._current, brush);
    } else {
      foreach (var match in search._matches)
        if (match != search._current)
          search.ApplyBackground(match, brush);
    }
  }

  public int MatchCount {
    get { return _matches.Count; }
  }

  public int CurrentIndex {
    get { return _currentIndex; }
  }

  public RichTextBoxSearchHelper(RichTextBox box) {
    if (box == null)
      throw new ArgumentNullException("box");

    _box = box;
    _box.SetResourceReference(HighlightProperty, "SearchHighlightBrush");
    _box.SetResourceReference(CurrentHighlightProperty, "SearchCurrentHighlightBrush");
    _box.SetResourceReference(MatchTextProperty, "SearchMatchTextBrush");
    _box.SetValue(ActiveSearchProperty, this);
  }

  public int Search(string keyword, bool ignoreCase = true) {
    if (_disposed)
      throw new ObjectDisposedException("RichTextBoxSearchHelper");

    Clear();

    if (string.IsNullOrEmpty(keyword))
      return 0;

    StringComparison comparison = ignoreCase
      ? StringComparison.OrdinalIgnoreCase
      : StringComparison.Ordinal;

    List<TextFragment> fragments = BuildTextFragments();
    string fullText = BuildFullText(fragments);

    int searchIndex = 0;
    while (searchIndex <= fullText.Length - keyword.Length) {
      int foundIndex = fullText.IndexOf(keyword, searchIndex, comparison);
      if (foundIndex < 0)
        break;

      MatchItem match = CreateMatchItem(fragments, foundIndex, keyword.Length);
      bool isInNoFind = match != null && IsMatchInsideNoFind(match);
      if (match != null && !isInNoFind && !IsDuplicateMatch(match)) {
        // `CreateMatchItem` now captures per-segment original backgrounds,
        // so no single OriginalBackground assignment is needed here.
        _matches.Add(match);
      }

      searchIndex = foundIndex + keyword.Length;
    }

    if (_matches.Count > 0) {
      _matches.Sort((a, b) => {
        int compare = a.StartOffset.CompareTo(b.StartOffset);
        if (compare != 0)
          return compare;

        compare = a.EndOffset.CompareTo(b.EndOffset);
        if (compare != 0)
          return compare;

        compare = a.Start.CompareTo(b.Start);
        if (compare != 0)
          return compare;

        return a.End.CompareTo(b.End);
      });

      foreach (MatchItem match in _matches)
        ApplyBackground(match, HighlightBrush);

      _currentIndex = 0;
      _current = _matches[_currentIndex];
      ApplyBackground(_current, CurrentHighlightBrush);
      ApplyMatchText();
      SelectCurrentMatch();
      ScrollTo(_current);
    }

    return _matches.Count;
  }

  public bool Next() {
    if (_disposed)
      throw new ObjectDisposedException("RichTextBoxSearchHelper");

    if (_matches.Count == 0)
      return false;

    // Use StartOffset/EndOffset to locate the current match instead of IndexOf (reference equality is unreliable).
    int currentIndex = -1;
    if (_current != null) {
      currentIndex =
        _matches.FindIndex(m => m.StartOffset == _current.StartOffset && m.EndOffset == _current.EndOffset);
    }

    if (currentIndex < 0)
      currentIndex = (_currentIndex >= 0 && _currentIndex < _matches.Count) ? _currentIndex : 0;

    int targetIndex = (currentIndex + 1) % _matches.Count;
    MoveTo(targetIndex);
    return true;
  }

  public bool Previous() {
    if (_disposed)
      throw new ObjectDisposedException("RichTextBoxSearchHelper");

    if (_matches.Count == 0)
      return false;

    // Use StartOffset/EndOffset to locate the current match instead of IndexOf (reference equality is unreliable).
    int currentIdx = -1;
    if (_current != null) {
      currentIdx = _matches.FindIndex(m => m.StartOffset == _current.StartOffset && m.EndOffset == _current.EndOffset);
    }

    if (currentIdx < 0)
      currentIdx = (_currentIndex >= 0 && _currentIndex < _matches.Count) ? _currentIndex : 0;

    int prevIndex = (currentIdx - 1 + _matches.Count) % _matches.Count;
    MoveTo(prevIndex);
    return true;
  }

  public void Clear() {
    if (_disposed)
      return;

    RestoreAllMatches();
    ClearSearchHighlightFallback();

    _matches.Clear();
    _current = null;
    _currentIndex = -1;
    // Remove any selection so selection-based highlight doesn't remain visible
    try {
      _box.Selection.Select(_box.CaretPosition, _box.CaretPosition);
    } catch {
    }
  }


  public void Dispose() {
    if (_disposed)
      return;

    _disposed = true;
    if (_box.GetValue(ActiveSearchProperty) == this)
      _box.ClearValue(ActiveSearchProperty);
    RestoreAllMatches();
    _matches.Clear();
    _current = null;
    _currentIndex = -1;
  }

  private void MoveTo(int index) {
    if (index < 0 || index >= _matches.Count)
      return;

    if (_current != null)
      ApplyBackground(_current, HighlightBrush);

    _currentIndex = index;
    _current = _matches[index];
    ApplyBackground(_current, CurrentHighlightBrush);
    SelectCurrentMatch();
    ScrollTo(_current);
  }

  private void ApplyBackground(MatchItem item, Brush brush) {
    if (item == null)
      return;

    if (item.Segments != null) {
      foreach (var seg in item.Segments) {
        if (seg.IsTooltip && seg.EmbeddedObject is Span tooltipSpan) {
          tooltipSpan.Background = brush;
        } else if (seg.EmbeddedObject != null) {
          bool contains = EmbeddedContainsText(seg.EmbeddedObject, seg.Text);
          if (contains)
            ApplyEmbeddedBackground(seg.EmbeddedObject, brush, seg.Text);
        } else {
          var range = new TextRange(seg.Start, seg.End);
          range.ApplyPropertyValue(TextElement.BackgroundProperty, brush);
        }
      }
    } else if (item.Start != null && item.End != null) {
      TextRange range = new TextRange(item.Start, item.End);
      range.ApplyPropertyValue(TextElement.BackgroundProperty, brush);
    }
  }

  /// <summary>Overlay match text without replacing the document's link, syntax or theme brushes.</summary>
  private void ApplyMatchText() {
    if (!(_box.GetValue(MatchTextProperty) is Brush brush)) return;
    var effect = new TextEffect { Foreground = brush };
    foreach (var match in _matches) {
      foreach (var segment in match.Segments) {
        var start = segment.Start;
        var end = segment.End;
        if (segment.IsTooltip && segment.EmbeddedObject is Span span) {
          start = span.ContentStart;
          end = span.ContentEnd;
        } else if (segment.EmbeddedObject != null) {
          if (!(FindHighlightTarget(segment.EmbeddedObject, segment.Text) is TextBlock text)) continue;
          start = text.ContentStart;
          end = text.ContentEnd;
        }
        foreach (var target in TextEffectResolver.Resolve(start, end, effect)) {
          target.Enable();
          _matchTextEffects.Add(target);
        }
      }
    }
  }

  private void RestoreAllMatches() {
    foreach (var target in _matchTextEffects) target.Disable();
    _matchTextEffects.Clear();
    foreach (MatchItem item in _matches) {
      RestoreBackground(item);
    }
  }

  private void RestoreBackground(MatchItem item) {
    if (item == null)
      return;

    if (item.Segments != null) {
      foreach (var seg in item.Segments) {
        if (seg.IsTooltip && seg.EmbeddedObject is Span tooltipSpan) {
          if (seg.EmbeddedObjectBackground is Brush origBrush)
            tooltipSpan.Background = origBrush;
          else
            tooltipSpan.ClearValue(TextElement.BackgroundProperty);
        } else if (seg.EmbeddedObject != null)
          RestoreEmbeddedBackground(seg.EmbeddedObject, seg.EmbeddedObjectBackground, seg.Text);
        else {
          var value = seg.Background as Brush;
          var range = new TextRange(seg.Start, seg.End);
          range.ApplyPropertyValue(TextElement.BackgroundProperty, value);
        }
      }
    }
  }

  private void ClearSearchHighlightFallback() {
    try {
      foreach (Block block in _box.Document.Blocks) {
        ClearBlockHighlights(block);
      }

      TextPointer pointer = _box.Document.ContentStart;
      while (pointer != null && pointer.CompareTo(_box.Document.ContentEnd) < 0) {
        TextPointerContext context = pointer.GetPointerContext(LogicalDirection.Forward);
        if (context == TextPointerContext.ElementStart || context == TextPointerContext.EmbeddedElement) {
          object adjacent = pointer.GetAdjacentElement(LogicalDirection.Forward) ??
                            pointer.GetAdjacentElement(LogicalDirection.Backward);
          if (adjacent is DependencyObject embedded)
            ClearEmbeddedHighlights(embedded);
        }

        TextPointer next = pointer.GetNextContextPosition(LogicalDirection.Forward);
        if (next == null || next.CompareTo(pointer) <= 0)
          break;

        pointer = next;
      }
    } catch {
    }
  }

  private void ClearBlockHighlights(Block block) {
    switch (block) {
      case Paragraph paragraph:
        foreach (Inline inline in paragraph.Inlines)
          ClearInlineHighlights(inline);
        break;
      case Section section:
        foreach (Block child in section.Blocks)
          ClearBlockHighlights(child);
        break;
      case List list:
        foreach (ListItem item in list.ListItems) {
          foreach (Block child in item.Blocks)
            ClearBlockHighlights(child);
        }

        break;
      case Table table:
        foreach (TableRowGroup rowGroup in table.RowGroups) {
          foreach (TableRow row in rowGroup.Rows) {
            foreach (TableCell cell in row.Cells) {
              foreach (Block child in cell.Blocks)
                ClearBlockHighlights(child);
            }
          }
        }

        break;
      case BlockUIContainer uiContainer:
        if (uiContainer.Child != null)
          ClearEmbeddedHighlights(uiContainer.Child);
        break;
      default:
        break;
    }
  }

  private void ClearInlineHighlights(Inline inline) {
    if (inline == null)
      return;

    if (MatchesSearchBrush(inline.Background))
      inline.ClearValue(TextElement.BackgroundProperty);

    if (inline is InlineUIContainer uiContainer)
      ClearEmbeddedHighlights(uiContainer.Child);

    if (inline is Span span) {
      foreach (Inline child in span.Inlines)
        ClearInlineHighlights(child);
    }
  }

  private bool MatchesSearchBrush(object background) {
    if (background == null || background == DependencyProperty.UnsetValue)
      return false;

    if (!(background is Brush brush))
      return false;

    return BrushEquals(brush, HighlightBrush) || BrushEquals(brush, CurrentHighlightBrush);
  }

  private static bool BrushEquals(Brush a, Brush b) {
    if (a == null || b == null)
      return false;

    if (ReferenceEquals(a, b))
      return true;

    if (a is SolidColorBrush sa && b is SolidColorBrush sb)
      return sa.Color == sb.Color;

    return false;
  }


  private void SelectCurrentMatch() {
    if (_current == null)
      return;

    _box.Selection.Select(_current.Start, _current.End);
    // _box.Focus();
  }


  private void ScrollTo(MatchItem item) {
    if (item == null || item.Start == null)
      return;

    Paragraph paragraph = item.Start.Paragraph;
    if (paragraph != null)
      paragraph.BringIntoView();

    _box.CaretPosition = item.End;

    EnsureMatchContextVisibility(item, 50.0, 2);

    // RichTextBox may auto-adjust scroll after caret changes; run a second pass later.
    _box.Dispatcher.BeginInvoke(new Action(() => {
      if (_disposed)
        return;

      EnsureMatchContextVisibility(item, 50.0, 2);
    }), DispatcherPriority.Background);

    _box.Dispatcher.BeginInvoke(new Action(() => {
      if (_disposed)
        return;

      EnsureMatchContextVisibility(item, 50.0, 2);
    }), DispatcherPriority.Render);
  }

  private void EnsureMatchContextVisibility(MatchItem item, double bottomPadding, int contextLines) {
    if (item == null || item.Start == null)
      return;

    contextLines = Math.Max(0, contextLines);
    ScrollViewer viewer = GetActiveScrollViewer();
    if (viewer == null)
      return;

    TextPointer anchor = item.End ?? item.Start;

    // First pass: line-based movement is usually more stable in RichTextBox than raw offsets.
    for (int i = 0; i < 60; i++) {
      _box.UpdateLayout();

      Rect startRect = item.Start.GetCharacterRect(LogicalDirection.Forward);
      Rect endRect = anchor.GetCharacterRect(LogicalDirection.Forward);

      var mapped = GetMatchRectInViewer(viewer, startRect, endRect);
      double matchTop = mapped.top;
      double matchBottom = mapped.bottom;
      double lineHeight = Math.Max(Math.Max(startRect.Height, endRect.Height), 16.0);

      double viewportHeight = viewer.ViewportHeight;
      if (viewportHeight <= 0)
        break;

      // Keep some context above, some below, and reserve at least bottomPadding from window bottom.
      double desiredTop = contextLines * lineHeight;
      double desiredBottom =
        Math.Max(desiredTop + lineHeight, viewportHeight - bottomPadding - contextLines * lineHeight);

      if (matchBottom > desiredBottom + 1.0) {
        viewer.LineDown();
        continue;
      }

      if (matchTop < desiredTop - 1.0) {
        viewer.LineUp();
        continue;
      }

      break;
    }

    // Second pass: pixel-level fine tuning.
    for (int i = 0; i < 6; i++) {
      _box.UpdateLayout();

      Rect startRect = item.Start.GetCharacterRect(LogicalDirection.Forward);
      Rect endRect = anchor.GetCharacterRect(LogicalDirection.Forward);
      var mapped = GetMatchRectInViewer(viewer, startRect, endRect);
      double matchTop = mapped.top;
      double matchBottom = mapped.bottom;
      double lineHeight = Math.Max(Math.Max(startRect.Height, endRect.Height), 16.0);

      double viewportHeight = viewer.ViewportHeight;
      if (viewportHeight <= 0)
        break;

      double desiredTop = contextLines * lineHeight;
      double desiredBottom =
        Math.Max(desiredTop + lineHeight, viewportHeight - bottomPadding - contextLines * lineHeight);

      double delta = 0.0;
      if (matchBottom > desiredBottom + 0.5) {
        delta = matchBottom - desiredBottom;
      } else if (matchTop < desiredTop - 0.5) {
        delta = matchTop - desiredTop;
      }

      if (Math.Abs(delta) <= 0.5)
        break;

      double targetOffset = Math.Max(0.0, viewer.VerticalOffset + delta);
      viewer.ScrollToVerticalOffset(targetOffset);
    }
  }

  private (double top, double bottom)
    GetMatchRectInViewer(ScrollViewer viewer, Rect startRectInBox, Rect endRectInBox) {
    Point startTopInViewer = _box.TranslatePoint(new Point(startRectInBox.Left, startRectInBox.Top), viewer);
    Point startBottomInViewer = _box.TranslatePoint(new Point(startRectInBox.Left, startRectInBox.Bottom), viewer);
    Point endTopInViewer = _box.TranslatePoint(new Point(endRectInBox.Left, endRectInBox.Top), viewer);
    Point endBottomInViewer = _box.TranslatePoint(new Point(endRectInBox.Left, endRectInBox.Bottom), viewer);

    double top = Math.Min(startTopInViewer.Y, endTopInViewer.Y);
    double bottom = Math.Max(startBottomInViewer.Y, endBottomInViewer.Y);
    return (top, bottom);
  }

  private ScrollViewer GetActiveScrollViewer() {
    ScrollViewer inner = FindDescendant<ScrollViewer>(_box);
    if (inner != null && inner.ScrollableHeight > 0.5)
      return inner;

    ScrollViewer ancestor = FindAncestor<ScrollViewer>(_box);
    if (ancestor != null && ancestor.ScrollableHeight > 0.5)
      return ancestor;

    return inner ?? ancestor;
  }

  private static T FindAncestor<T>(DependencyObject start) where T : DependencyObject {
    DependencyObject current = start;
    while (current != null) {
      current = VisualTreeHelper.GetParent(current);
      if (current is T typed)
        return typed;
    }

    return null;
  }

  private static T FindDescendant<T>(DependencyObject root) where T : DependencyObject {
    if (root == null)
      return null;

    int childCount = VisualTreeHelper.GetChildrenCount(root);
    for (int i = 0; i < childCount; i++) {
      DependencyObject child = VisualTreeHelper.GetChild(root, i);
      if (child is T typed)
        return typed;

      T nested = FindDescendant<T>(child);
      if (nested != null)
        return nested;
    }

    return null;
  }

  private MatchItem CreateMatchItem(List<TextFragment> fragments, int startIndex, int length) {
    if (startIndex < 0 || length <= 0)
      return null;
    int fullLen = 0;
    if (fragments != null)
      foreach (var f in fragments)
        if (f != null) fullLen += f.Length;
    if (startIndex + length > fullLen)
      return null;

    int endIndex = startIndex + length;
    TextPointer startPointer = GetPointerAtDocumentOffset(startIndex, fragments);
    TextPointer endPointer = GetPointerAtDocumentOffset(endIndex, fragments);

    if (startPointer == null || endPointer == null)
      return null;

    if (startPointer.CompareTo(endPointer) > 0)
      return null;

    // Use the same fragments that built fullText. TextPointer traversal crosses Run boundaries
    // differently after highlighting splits a Run, which can otherwise shift the colored range.
    List<Segment> segments = BuildSegmentsFromFragments(fragments, startIndex, endIndex);
    if (segments.Count == 0)
      segments = BuildSegments(startPointer, endPointer);

    var match = new MatchItem {
      Start = startPointer,
      End = endPointer,
      StartOffset = startIndex,
      EndOffset = endIndex,
      Segments = segments
    };

    return match;
  }

  private List<Segment> BuildSegments(TextPointer startPointer, TextPointer endPointer) {
    var segments = new List<Segment>();
    if (startPointer == null || endPointer == null)
      return segments;

    TextPointer pos = startPointer;
    while (pos != null && pos.CompareTo(endPointer) < 0) {
      TextPointerContext context = pos.GetPointerContext(LogicalDirection.Forward);
      TextPointer next = pos.GetNextContextPosition(LogicalDirection.Forward);
      if (next == null)
        break;

      TextPointer segEnd = next.CompareTo(endPointer) > 0 ? endPointer : next;
      var segRange = new TextRange(pos, segEnd);
      object bg = segRange.GetPropertyValue(TextElement.BackgroundProperty);

      DependencyObject embeddedObject = null;
      object embeddedBackground = DependencyProperty.UnsetValue;
      string segText = segRange.Text;

      if (context == TextPointerContext.ElementStart || context == TextPointerContext.EmbeddedElement) {
        object adjacent = pos.GetAdjacentElement(LogicalDirection.Forward) ??
                          pos.GetAdjacentElement(LogicalDirection.Backward);
        if (adjacent is DependencyObject dep) {
          string embeddedText = GetEmbeddedText(dep);
          if (!string.IsNullOrEmpty(embeddedText) &&
              (string.IsNullOrEmpty(segText) ||
               embeddedText.IndexOf(segText, StringComparison.CurrentCulture) >= 0)) {
            if (FindHighlightTarget(dep, segText) != null) {
              embeddedObject = dep;
              embeddedBackground = GetEmbeddedBackground(dep, segText);
            }
          }
        }
      }

      // Skip segments that have no text and no embedded object (zero-length or structural-only ranges).
      if (string.IsNullOrEmpty(segText) && embeddedObject == null) {
        pos = segEnd;
        continue;
      }

      // Skip degenerate segments where start == end with no embedded object.
      if (segEnd != null && pos != null && pos.CompareTo(segEnd) == 0 && embeddedObject == null) {
        pos = segEnd;
        continue;
      }

      segments.Add(new Segment {
        Start = pos,
        End = segEnd,
        Background = bg,
        EmbeddedObject = embeddedObject,
        EmbeddedObjectBackground = embeddedBackground,
        Text = segText
      });

      pos = segEnd;
    }

    return segments;
  }

  private List<Segment> BuildSegmentsFromFragments(List<TextFragment> fragments, int startIndex, int endIndex) {
    var segments = new List<Segment>();
    if (fragments == null || fragments.Count == 0)
      return segments;

    int cursor = 0;
    foreach (var fragment in fragments) {
      if (fragment == null || fragment.Length <= 0)
        continue;

      int fragmentStart = cursor;
      int fragmentEnd = cursor + fragment.Length;
      cursor = fragmentEnd;

      int overlapStart = Math.Max(startIndex, fragmentStart);
      int overlapEnd = Math.Min(endIndex, fragmentEnd);
      if (overlapEnd <= overlapStart)
        continue;

      int localStart = overlapStart - fragmentStart;
      int localLength = overlapEnd - overlapStart;
      string overlapText =
        (fragment.Text != null && localStart >= 0 && localStart + localLength <= fragment.Text.Length)
          ? fragment.Text.Substring(localStart, localLength)
          : null;

      if (fragment.IsTooltip && fragment.EmbeddedObject is Span tooltipSpan) {
        segments.Add(new Segment {
          Start = fragment.StartPointer,
          End = fragment.EndPointer,
          Background = DependencyProperty.UnsetValue,
          EmbeddedObject = fragment.EmbeddedObject,
          EmbeddedObjectBackground = tooltipSpan.Background ?? DependencyProperty.UnsetValue,
          Text = overlapText,
          IsTooltip = true
        });
        continue;
      }

      if (fragment.IsEmbedded && fragment.EmbeddedObject != null) {
        segments.Add(new Segment {
          Start = fragment.StartPointer,
          End = fragment.EndPointer,
          Background = DependencyProperty.UnsetValue,
          EmbeddedObject = fragment.EmbeddedObject,
          EmbeddedObjectBackground = GetEmbeddedBackground(fragment.EmbeddedObject, overlapText),
          Text = overlapText
        });
        continue;
      }

      if (fragment.StartPointer == null)
        continue;

      var segStart = fragment.StartPointer.GetPositionAtOffset(localStart, LogicalDirection.Forward);
      var segEnd = segStart != null ? segStart.GetPositionAtOffset(localLength, LogicalDirection.Forward) : null;
      if (segStart == null || segEnd == null)
        continue;

      var range = new TextRange(segStart, segEnd);
      segments.Add(new Segment {
        Start = segStart,
        End = segEnd,
        Background = range.GetPropertyValue(TextElement.BackgroundProperty),
        EmbeddedObject = null,
        EmbeddedObjectBackground = DependencyProperty.UnsetValue,
        Text = overlapText
      });
    }

    return segments;
  }

  private List<TextFragment> BuildTextFragments() {
    List<TextFragment> fragments = new List<TextFragment>();
    TextPointer navigator = _box.Document.ContentStart;
    int index = 0;

    while (navigator != null) {
      TextPointerContext context = navigator.GetPointerContext(LogicalDirection.Forward);

      if (IsInNoFindSpan(navigator)) {
        navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
        continue;
      }

      if (context == TextPointerContext.Text) {
        string runText = navigator.GetTextInRun(LogicalDirection.Forward);
        if (!string.IsNullOrEmpty(runText)) {
          fragments.Add(new TextFragment {
            StartPointer = navigator,
            EndPointer = navigator.GetPositionAtOffset(runText.Length, LogicalDirection.Forward),
            Length = runText.Length,
            Text = runText
          });
          index += runText.Length;
        }
      } else if (context == TextPointerContext.ElementStart || context == TextPointerContext.EmbeddedElement) {
        object adjacent = navigator.GetAdjacentElement(LogicalDirection.Forward);
        if (adjacent == null)
          adjacent = navigator.GetAdjacentElement(LogicalDirection.Backward);

        // Skip Span elements that are themselves tagged as noFind (not just inside noFind).
        if (adjacent is Span noFindSpan && IsTaggedNoFind(noFindSpan)) {
          navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
          continue;
        }

        if (adjacent is DependencyObject adjacentDep && IsInNoFindSpan(adjacentDep)) {
          navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
          continue;
        }

        if (adjacent is LineBreak) {
          fragments.Add(new TextFragment {
            StartPointer = navigator,
            EndPointer = navigator.GetNextContextPosition(LogicalDirection.Forward),
            Length = 1,
            Text = "\n"
          });
          index += 1;
        } else if (IsEmbeddedObjectFragment(adjacent)) {
          string embeddedText = GetEmbeddedText(adjacent);
          if (!string.IsNullOrEmpty(embeddedText)) {
            fragments.Add(new TextFragment {
              StartPointer = navigator,
              EndPointer = navigator.GetNextContextPosition(LogicalDirection.Forward),
              Length = embeddedText.Length,
              Text = embeddedText,
              IsEmbedded = true,
              EmbeddedObject = adjacent as DependencyObject
            });
            index += embeddedText.Length;
          }
          // Scan nested Spans with ToolTip inside this embedded object.
          if (adjacent is DependencyObject adjDep)
            ScanTooltipSpans(adjDep, navigator, fragments, ref index);
        } else if (adjacent is Span spanEl) {
          bool isTaggedNoFind = IsTaggedNoFind(spanEl);
          bool isInNoFind = IsInNoFindSpan(spanEl);
          string tooltip = spanEl.ToolTip as string;
          if (!isTaggedNoFind && !isInNoFind && !string.IsNullOrEmpty(tooltip) &&
              !HasTooltipFragmentForSpan(fragments, spanEl)) {
            fragments.Add(new TextFragment {
              StartPointer = navigator,
              EndPointer = navigator.GetNextContextPosition(LogicalDirection.Forward),
              Length = tooltip.Length,
              Text = tooltip,
              IsEmbedded = true,
              IsTooltip = true,
              EmbeddedObject = spanEl
            });
            index += tooltip.Length;
          }
        }
      }

      navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
    }

    return fragments;
  }

  private string BuildFullText(List<TextFragment> fragments) {
    if (fragments == null || fragments.Count == 0)
      return string.Empty;

    System.Text.StringBuilder builder = new System.Text.StringBuilder();
    foreach (TextFragment fragment in fragments) {
      if (fragment.Text != null)
        builder.Append(fragment.Text);
    }

    return builder.ToString();
  }

  private static bool HasTooltipFragmentForSpan(List<TextFragment> fragments, Span span) {
    if (fragments == null || span == null)
      return false;

    foreach (TextFragment fragment in fragments) {
      if (fragment != null && fragment.IsTooltip && ReferenceEquals(fragment.EmbeddedObject, span))
        return true;
    }

    return false;
  }

  private static string GetMatchXaml(MatchItem match, string keyword) {
    if (match?.Start == null || match.End == null)
      return $"keyword={keyword} (no pointers)";
    try {
      var range = new TextRange(match.Start, match.End);
      using (var ms = new System.IO.MemoryStream()) {
        range.Save(ms, System.Windows.DataFormats.Xaml);
        ms.Position = 0;
        string xaml = new System.IO.StreamReader(ms, System.Text.Encoding.UTF8).ReadToEnd();
        return $"keyword=\"{System.Security.SecurityElement.Escape(keyword)}\" xaml={xaml}";
      }
    } catch (Exception ex) {
      return $"keyword={keyword} xaml-err={ex.Message}";
    }
  }

  private TextPointer GetPointerAtDocumentOffset(int offset, List<TextFragment> fragments) {
    if (offset < 0)
      return null;

    // Use pre-built fragments for consistent offset calculation —
    // this ensures alignment with BuildFullText / BuildTextFragments.
    if (fragments != null && fragments.Count > 0) {
      int cursor = 0;
      foreach (var fragment in fragments) {
        if (fragment == null || fragment.Length <= 0)
          continue;

        int fragEnd = cursor + fragment.Length;
        if (offset <= fragEnd) {
          int localOffset = offset - cursor;
          if (fragment.IsEmbedded || fragment.StartPointer == null)
            return localOffset == 0 ? fragment.StartPointer : fragment.EndPointer;
          var ptr = fragment.StartPointer.GetPositionAtOffset(localOffset, LogicalDirection.Forward);
          return ptr ?? fragment.EndPointer;
        }

        cursor = fragEnd;
      }

      return _box.Document.ContentEnd;
    }

    // Fallback: traverse document directly (used when fragments unavailable).
    TextPointer navigator = _box.Document.ContentStart;
    int current = 0;

    while (navigator != null) {
      TextPointerContext context = navigator.GetPointerContext(LogicalDirection.Forward);

      if (context == TextPointerContext.Text) {
        if (IsInNoFindSpan(navigator)) {
          navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
          continue;
        }

        string runText = navigator.GetTextInRun(LogicalDirection.Forward);
        if (!string.IsNullOrEmpty(runText)) {
          if (current + runText.Length >= offset)
            return navigator.GetPositionAtOffset(offset - current, LogicalDirection.Forward);

          current += runText.Length;
          navigator = navigator.GetPositionAtOffset(runText.Length, LogicalDirection.Forward);
          continue;
        }
      } else if (context == TextPointerContext.ElementStart || context == TextPointerContext.EmbeddedElement) {
        object adjacent = navigator.GetAdjacentElement(LogicalDirection.Forward) ??
                          navigator.GetAdjacentElement(LogicalDirection.Backward);
        if (IsEmbeddedObjectFragment(adjacent)) {
          string embeddedText = GetEmbeddedText(adjacent);
          if (!string.IsNullOrEmpty(embeddedText)) {
            if (current + embeddedText.Length > offset)
              return navigator;

            current += embeddedText.Length;
          }
        }
      }

      navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
    }

    return _box.Document.ContentEnd;
  }

  private int GetDocumentOffset(TextPointer pointer) {
    if (pointer == null)
      return -1;

    TextPointer navigator = _box.Document.ContentStart;
    int current = 0;

    while (navigator != null) {
      if (navigator.CompareTo(pointer) == 0)
        return current;

      TextPointerContext context = navigator.GetPointerContext(LogicalDirection.Forward);

      if (context == TextPointerContext.Text) {
        if (IsInNoFindSpan(navigator)) {
          navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
          continue;
        }

        string runText = navigator.GetTextInRun(LogicalDirection.Forward);
        if (!string.IsNullOrEmpty(runText)) {
          TextPointer runEnd = navigator.GetPositionAtOffset(runText.Length, LogicalDirection.Forward);
          if (pointer.CompareTo(runEnd) <= 0) {
            int local = navigator.GetOffsetToPosition(pointer);
            return current + local;
          }

          current += runText.Length;
          navigator = runEnd;
          continue;
        }
      } else if (context == TextPointerContext.ElementStart || context == TextPointerContext.EmbeddedElement) {
        object adjacent = navigator.GetAdjacentElement(LogicalDirection.Forward) ??
                          navigator.GetAdjacentElement(LogicalDirection.Backward);
        if (IsEmbeddedObjectFragment(adjacent)) {
          string embeddedText = GetEmbeddedText(adjacent);
          if (!string.IsNullOrEmpty(embeddedText)) {
            if (pointer.CompareTo(navigator) <= 0)
              return current;

            current += embeddedText.Length;
          }
        }
      }

      navigator = navigator.GetNextContextPosition(LogicalDirection.Forward);
    }

    return current;
  }

  private static bool IsEmbeddedObjectFragment(object obj) {
    if (obj == null)
      return false;

    return obj is TextBlock
           || obj is TextBox
           || obj is RichTextBox
           || obj is ContentControl
           || obj is Decorator
           || obj is Panel
           || obj is ItemsControl
           || obj is InlineUIContainer;
  }

  private string GetEmbeddedText(object embedded) {
    if (embedded == null)
      return null;

    switch (embedded) {
      case InlineUIContainer inlineUi:
        return GetEmbeddedText(inlineUi.Child);
      case Span span:
        return IsTaggedNoFind(span) ? null : GetInlineText(span.Inlines);
      case TextBlock textBlock:
        return GetInlineText(textBlock.Inlines);
      case Run run:
        return run.Text;
      case TextBox textBox:
        return textBox.Text;
      case RichTextBox richTextBox:
        return new TextRange(richTextBox.Document.ContentStart, richTextBox.Document.ContentEnd).Text;
      case ContentControl contentControl:
        return GetEmbeddedText(contentControl.Content);
      case Decorator decorator:
        return GetEmbeddedText(decorator.Child);
      case Panel panel:
        return GetEmbeddedTextFromChildren(panel.Children);
      case ItemsControl itemsControl:
        return GetEmbeddedTextFromItems(itemsControl.Items);
      case DependencyObject dependencyObject:
        return GetEmbeddedTextFromLogicalChildren(dependencyObject);
      default:
        return null;
    }
  }

  private string GetInlineText(InlineCollection inlines) {
    if (inlines == null || inlines.Count == 0)
      return null;

    System.Text.StringBuilder builder = new System.Text.StringBuilder();
    foreach (Inline inline in inlines) {
      if (inline is LineBreak) {
        builder.Append('\n');
        continue;
      }

      string text = GetEmbeddedText(inline);
      if (!string.IsNullOrEmpty(text))
        builder.Append(text);
    }

    return builder.Length == 0 ? null : builder.ToString();
  }

  private string GetEmbeddedTextFromLogicalChildren(DependencyObject obj) {
    if (obj == null)
      return null;

    System.Text.StringBuilder builder = new System.Text.StringBuilder();
    foreach (object child in LogicalTreeHelper.GetChildren(obj)) {
      string text = GetEmbeddedText(child);
      if (!string.IsNullOrEmpty(text))
        builder.Append(text);
    }

    return builder.Length == 0 ? null : builder.ToString();
  }

  private string GetEmbeddedTextFromChildren(UIElementCollection children) {
    if (children == null || children.Count == 0)
      return null;

    System.Text.StringBuilder builder = new System.Text.StringBuilder();
    foreach (UIElement child in children) {
      string text = GetEmbeddedText(child);
      if (!string.IsNullOrEmpty(text))
        builder.Append(text);
    }

    return builder.Length == 0 ? null : builder.ToString();
  }

  private string GetEmbeddedTextFromItems(ItemCollection items) {
    if (items == null || items.Count == 0)
      return null;

    System.Text.StringBuilder builder = new System.Text.StringBuilder();
    foreach (object item in items) {
      string text = GetEmbeddedText(item);
      if (!string.IsNullOrEmpty(text))
        builder.Append(text);
    }

    return builder.Length == 0 ? null : builder.ToString();
  }

  private static bool IsTaggedNoFind(Span span) {
    if (span == null)
      return false;

    return string.Equals(Convert.ToString(span.Tag), "noFind", StringComparison.OrdinalIgnoreCase);
  }

  private bool IsInNoFindSpan(TextPointer pointer) {
    if (pointer == null)
      return false;

    if (IsInNoFindSpan(pointer.Parent))
      return true;

    foreach (Span span in GetNoFindSpans(_box.Document.Blocks)) {
      if (pointer.CompareTo(span.ContentStart) >= 0 && pointer.CompareTo(span.ContentEnd) <= 0)
        return true;
    }

    return false;
  }

  private IEnumerable<Span> GetNoFindSpans(BlockCollection blocks) {
    foreach (Block block in blocks) {
      if (block is Paragraph paragraph) {
        foreach (Span span in GetNoFindSpans(paragraph.Inlines))
          yield return span;
      } else if (block is Section section) {
        foreach (Span span in GetNoFindSpans(section.Blocks))
          yield return span;
      }
    }
  }

  private IEnumerable<Span> GetNoFindSpans(InlineCollection inlines) {
    foreach (Inline inline in inlines) {
      if (inline is Span span) {
        if (IsTaggedNoFind(span))
          yield return span;

        foreach (Span nestedSpan in GetNoFindSpans(span.Inlines))
          yield return nestedSpan;
      }
    }
  }

  private bool IsInNoFindSpan(DependencyObject start) {
    if (start == null)
      return false;

    DependencyObject parent = start;
    while (parent != null) {
      if (parent is Span span && IsTaggedNoFind(span))
        return true;

      if (parent is TextElement textElement && textElement.Parent != null) {
        parent = textElement.Parent;
        continue;
      }

      parent = LogicalTreeHelper.GetParent(parent);
    }

    return false;
  }

  private bool IsUnderBorder(DependencyObject element) {
    if (element == null)
      return false;

    DependencyObject parent = LogicalTreeHelper.GetParent(element);
    while (parent != null) {
      if (parent is Border)
        return true;
      parent = LogicalTreeHelper.GetParent(parent);
    }

    return false;
  }

  private DependencyObject FindHighlightTarget(DependencyObject embedded, string expectedText = null) {
    if (embedded == null)
      return null;

    switch (embedded) {
      case TextBlock textBlock: {
        string text = GetEmbeddedText(textBlock);
        if (string.IsNullOrEmpty(expectedText) || TextMatches(text, expectedText))
          return textBlock;
        return null;
      }
      case Border border: {
        var target = FindHighlightTarget(border.Child, expectedText);
        return target ?? (expectedText == null ? border : null);
      }
      case ContentControl contentControl: {
        var target = FindHighlightTarget(contentControl.Content as DependencyObject, expectedText);
        return target ?? (expectedText == null ? contentControl : null);
      }
      case Control _ when expectedText == null:
        return embedded;
      case InlineUIContainer inlineUi: {
        var target = FindHighlightTarget(inlineUi.Child, expectedText);
        return target ?? (expectedText == null ? inlineUi : null);
      }
      case Decorator decorator: {
        var target = FindHighlightTarget(decorator.Child, expectedText);
        return target ?? (expectedText == null ? decorator : null);
      }
      case Panel panel:
        foreach (UIElement child in panel.Children) {
          var target = FindHighlightTarget(child, expectedText);
          if (target != null)
            return target;
        }

        break;
      default:
        foreach (object child in LogicalTreeHelper.GetChildren(embedded)) {
          if (child is DependencyObject dep) {
            var target = FindHighlightTarget(dep, expectedText);
            if (target != null)
              return target;
          }
        }

        break;
    }

    return null;
  }

  private static bool TextMatches(string text, string expectedText) {
    if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(expectedText))
      return false;

    return text.IndexOf(expectedText, StringComparison.CurrentCulture) >= 0;
  }

  private object GetEmbeddedBackground(DependencyObject embedded, string expectedText = null) {
    var target = FindHighlightTarget(embedded, expectedText);
    switch (target) {
      case TextBlock textBlock:
        return textBlock.Background;
      case Border border:
        return border.Background;
      case Control control:
        return control.Background;
      default:
        return DependencyProperty.UnsetValue;
    }
  }

  private void ApplyEmbeddedBackground(DependencyObject embedded, Brush brush, string expectedText = null) {
    var target = FindHighlightTarget(embedded, expectedText);
    if (target == null)
      return;

    SetBackground(target, brush);
  }

  private void RestoreEmbeddedBackground(DependencyObject embedded, object originalBackground,
    string expectedText = null) {
    var target = FindHighlightTarget(embedded, expectedText);
    if (target == null)
      return;

    if (originalBackground == DependencyProperty.UnsetValue)
      ClearBackground(target);
    else
      SetBackground(target, originalBackground as Brush);
  }

  private void ClearEmbeddedHighlights(DependencyObject embedded) {
    if (embedded == null)
      return;

    var target = FindHighlightTarget(embedded);
    if (target != null && MatchesSearchBrush(GetEmbeddedBackground(target)))
      ClearBackground(target);

    switch (embedded) {
      case InlineUIContainer inlineUi:
        ClearEmbeddedHighlights(inlineUi.Child);
        break;
      case ContentControl contentControl:
        ClearEmbeddedHighlights(contentControl.Content as DependencyObject);
        break;
      case Decorator decorator:
        ClearEmbeddedHighlights(decorator.Child);
        break;
      case Panel panel:
        foreach (UIElement child in panel.Children)
          ClearEmbeddedHighlights(child);
        break;
      default:
        foreach (object child in LogicalTreeHelper.GetChildren(embedded)) {
          if (child is DependencyObject dep)
            ClearEmbeddedHighlights(dep);
        }

        break;
    }
  }

  private void SetBackground(DependencyObject target, Brush brush) {
    switch (target) {
      case Span span:
        span.Background = brush;
        break;
      case TextBlock textBlock:
        textBlock.Background = brush;
        break;
      case Border border:
        border.Background = brush;
        break;
      case Control control:
        control.Background = brush;
        break;
    }
  }

  private void ClearBackground(DependencyObject target) {
    switch (target) {
      case Span span:
        span.ClearValue(TextElement.BackgroundProperty);
        break;
      case TextBlock textBlock:
        textBlock.ClearValue(TextBlock.BackgroundProperty);
        break;
      case Border border:
        border.ClearValue(Border.BackgroundProperty);
        break;
      case Control control:
        control.ClearValue(Control.BackgroundProperty);
        break;
    }
  }

  private void ScanTooltipSpans(DependencyObject obj, TextPointer contextPointer, List<TextFragment> fragments, ref int index) {
    if (obj == null)
      return;

    foreach (object child in LogicalTreeHelper.GetChildren(obj)) {
      if (!(child is DependencyObject dep))
        continue;

      if (dep is Span span) {
        bool isTaggedNoFind = IsTaggedNoFind(span);
        bool isInNoFind = IsInNoFindSpan(span);
        string tooltip = span.ToolTip as string;

        // Skip noFind spans completely - don't process or recurse into them
        if (isTaggedNoFind || isInNoFind)
          continue;

        if (!string.IsNullOrEmpty(tooltip) && !HasTooltipFragmentForSpan(fragments, span)) {
          TextPointer endPtr = contextPointer?.GetNextContextPosition(LogicalDirection.Forward);
          fragments.Add(new TextFragment {
            StartPointer = contextPointer,
            EndPointer = endPtr,
            Length = tooltip.Length,
            Text = tooltip,
            IsEmbedded = true,
            IsTooltip = true,
            EmbeddedObject = span
          });
          index += tooltip.Length;
        }

        ScanTooltipSpans(span, contextPointer, fragments, ref index);
      } else {
        ScanTooltipSpans(dep, contextPointer, fragments, ref index);
      }
    }
  }

  private bool HasTooltipFragment(List<TextFragment> fragments, int startIndex, int endIndex) {
    if (fragments == null)
      return false;
    int cursor = 0;
    foreach (var fragment in fragments) {
      if (fragment == null || fragment.Length <= 0)
        continue;
      int fragEnd = cursor + fragment.Length;
      if (fragment.IsTooltip && Math.Max(startIndex, cursor) < Math.Min(endIndex, fragEnd))
        return true;
      cursor = fragEnd;
    }
    return false;
  }

  private bool EmbeddedContainsText(DependencyObject embedded, string expectedText) {
    if (embedded == null)
      return false;

    try {
      string text = GetEmbeddedText(embedded);
      if (string.IsNullOrEmpty(text))
        return false;

      if (string.IsNullOrEmpty(expectedText))
        return true;

      return text.IndexOf(expectedText, StringComparison.CurrentCulture) >= 0;
    } catch {
      return false;
    }
  }

  private bool IsMatchInsideNoFind(MatchItem match) {
    if (match == null)
      return false;

    if (IsInNoFindSpan(match.Start) || IsInNoFindSpan(match.End))
      return true;

    if (match.Segments != null) {
      foreach (var seg in match.Segments) {
        if (seg == null)
          continue;

        // Check if this segment is a ToolTip from a noFind Span
        if (seg.IsTooltip && seg.EmbeddedObject is Span tooltipSpan) {
          if (IsTaggedNoFind(tooltipSpan) || IsInNoFindSpan(tooltipSpan))
            return true;
        }

        if (seg.EmbeddedObject != null && IsInNoFindSpan(seg.EmbeddedObject))
          return true;

        if (IsInNoFindSpan(seg.Start) || IsInNoFindSpan(seg.End))
          return true;
      }
    }

    TextPointer pos = match.Start;
    while (pos != null && match.End != null && pos.CompareTo(match.End) < 0) {
      if (IsInNoFindSpan(pos))
        return true;

      TextPointer next = pos.GetNextContextPosition(LogicalDirection.Forward);
      if (next == null || next.CompareTo(pos) <= 0)
        break;

      pos = next;
    }

    return false;
  }

  private bool IsDuplicateMatch(MatchItem incoming) {
    if (incoming == null)
      return false;

    if (TryGetEmbeddedMatchKey(incoming, out var incomingTarget, out var incomingText)) {
      foreach (var existing in _matches) {
        if (TryGetEmbeddedMatchKey(existing, out var existingTarget, out var existingText)
            && ReferenceEquals(incomingTarget, existingTarget)
            && string.Equals(incomingText, existingText, StringComparison.CurrentCulture)) {
          return true;
        }
      }

      return false;
    }

    foreach (var existing in _matches) {
      if (existing != null
          && existing.StartOffset == incoming.StartOffset
          && existing.EndOffset == incoming.EndOffset) {
        return true;
      }
    }

    return false;
  }

  private bool TryGetEmbeddedMatchKey(MatchItem match, out DependencyObject target, out string text) {
    target = null;
    text = null;

    if (match == null || match.Segments == null)
      return false;

    foreach (var seg in match.Segments) {
      if (seg == null || seg.EmbeddedObject == null)
        continue;

      target = FindHighlightTarget(seg.EmbeddedObject, seg.Text);
      if (target == null)
        continue;

      text = seg.Text ?? string.Empty;
      return true;
    }

    return false;
  }

  private sealed class MatchItem {
    public TextPointer Start;
    public TextPointer End;
    public int StartOffset;
    public int EndOffset;
    public List<Segment> Segments;
  }

  private sealed class TextFragment {
    public TextPointer StartPointer;
    public TextPointer EndPointer;
    public bool IsEmbedded;
    public bool IsTooltip;
    public DependencyObject EmbeddedObject;
    public int Length;
    public string Text;
  }

  private sealed class Segment {
    public TextPointer Start;
    public TextPointer End;
    public object Background;
    public DependencyObject EmbeddedObject;
    public object EmbeddedObjectBackground;
    public string Text;
    public bool IsTooltip;
  }
}
