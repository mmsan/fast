using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace fast.controls {
  /// <summary>Edits an ordered font fallback chain without owning its persistence.</summary>
  public partial class FontChainPicker : UserControl {
    private FontOption[] availableFonts;
    private FontOption[] AvailableFonts => availableFonts ?? (availableFonts = LoadAvailableFonts());
    private readonly ObservableCollection<string> selectedFonts = new ObservableCollection<string>();
    public event EventHandler ValueChanged;
    private readonly string missingLabel;
    private readonly string removeLabel;
    private Point dragStart;
    private string draggedFont;
    private Grid dropTarget;
    private readonly Grid addCard;
    private int dropIndex = -1;

    public IReadOnlyList<string> SelectedFonts => selectedFonts;
    public string Value {
      get => string.Join(", ", selectedFonts);
      set {
        selectedFonts.Clear();
        foreach (var name in (value ?? "").Split(',').Select(part => part.Trim()).Where(part => part.Length != 0))
          if (!ContainsFont(name)) selectedFonts.Add(name);
      }
    }

    /// <summary>Creates an empty reusable picker.</summary>
    public FontChainPicker() {
      InitializeComponent();
      Chips.Children.Remove(AddButton);
      addCard = FormActions.ValueCard(new Border {
        CornerRadius = new CornerRadius(4), Child = AddButton
      });
      addCard.Margin = new Thickness(6, 6, 12, 7);
      var addGlyph = FormActions.IconGlyph(IconFont.add);
      AddButton.Content = addGlyph;
      FormActions.FadeIconOnHover(AddButton, addGlyph);
      missingLabel = FormActions.T("Unavailable", "不可用", "無法使用", "No disponible", "利用不可", "Nicht verfügbar", "Indisponible", "사용할 수 없음");
      removeLabel = FormActions.T("Remove {0}", "移除 {0}", "移除 {0}", "Quitar {0}", "{0} を削除", "{0} entfernen", "Supprimer {0}", "{0} 제거");
      var addLabel = FormActions.T("Add font", "添加字体", "新增字型", "Añadir fuente", "フォントを追加", "Schrift hinzufügen", "Ajouter une police", "글꼴 추가");
      AddButton.ToolTip = addLabel;
      AutomationProperties.SetName(AddButton, addLabel);
      SearchHint.Text = FormActions.T("Search available fonts", "搜索可用字体", "搜尋可用字型", "Buscar fuentes disponibles", "利用可能なフォントを検索", "Verfügbare Schriften suchen", "Rechercher les polices disponibles", "사용 가능한 글꼴 검색");
      AutomationProperties.SetName(SearchText, SearchHint.Text);
      selectedFonts.CollectionChanged += SelectedFonts_OnCollectionChanged;
      Loaded += Picker_OnLoaded;
      Unloaded += Picker_OnUnloaded;
      RebuildChips();
    }

    /// <summary>Creates a picker from an existing comma-separated fallback chain.</summary>
    public FontChainPicker(string value) : this() {
      Value = value;
    }

    /// <summary>Enumerates installed families and adds the verified application font when available.</summary>
    private static FontOption[] LoadAvailableFonts() {
      var fonts = Fonts.SystemFontFamilies
        .Where(family => !string.IsNullOrWhiteSpace(family.Source) && family.Source.IndexOf(',') < 0)
        .GroupBy(family => family.Source.Trim(), StringComparer.OrdinalIgnoreCase)
        .Select(group => new FontOption(group.Key, group.First())).ToList();
      foreach (var family in FontManager.AvailableFallbackFonts)
        if (!fonts.Any(option => option.MatchesName(family.Key)))
          fonts.Add(new FontOption(family.Key, family.Value));
      return fonts.ToArray();
    }

    /// <summary>Observes availability only while the picker is attached and refreshes stale options.</summary>
    private void Picker_OnLoaded(object sender, RoutedEventArgs e) {
      FontManager.FontAvailabilityChanged -= Fonts_OnAvailabilityChanged;
      FontManager.FontAvailabilityChanged += Fonts_OnAvailabilityChanged;
      Fonts_OnAvailabilityChanged(sender, EventArgs.Empty);
    }

    /// <summary>Releases the static event subscription when the picker leaves the visual tree.</summary>
    private void Picker_OnUnloaded(object sender, RoutedEventArgs e) {
      FontManager.FontAvailabilityChanged -= Fonts_OnAvailabilityChanged;
    }

    /// <summary>Refreshes availability and previews without changing the saved font chain.</summary>
    private void Fonts_OnAvailabilityChanged(object sender, EventArgs e) {
      availableFonts = null;
      RebuildChips();
      RefreshOptions();
    }

    /// <summary>Checks names and localized aliases so old configurations are not mistaken for missing fonts.</summary>
    private bool ContainsFont(string name) {
      return selectedFonts.Any(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase) ||
        AvailableFonts.Any(option => option.MatchesName(existing) && option.MatchesName(name)));
    }

    /// <summary>Rebuilds the chip visuals after an ordered collection change.</summary>
    private void SelectedFonts_OnCollectionChanged(object sender, NotifyCollectionChangedEventArgs e) {
      RebuildChips();
      RefreshOptions();
      ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shows selected fonts, including missing entries, without changing their saved names.</summary>
    private void RebuildChips() {
      ClearDropIndicator();
      Chips.Children.Clear();
      foreach (var name in selectedFonts) {
        var grid = new Grid { Tag = name, Margin = new Thickness(0, 0, -3, 1) };
        var reorderTooltip = FormActions.T("Drag to reorder", "拖动排序", "拖曳排序", "Arrastra para ordenar", "ドラッグして並べ替え", "Zum Sortieren ziehen", "Faites glisser pour réorganiser", "끌어서 순서 변경");
        grid.ToolTip = reorderTooltip;
        var chip = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 4, 5, 4) };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var handle = new TextBlock { Text = "⋮", Opacity = 0.5, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = reorderTooltip };
        handle.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
        row.Children.Add(handle);
        var option = AvailableFonts.FirstOrDefault(font => font.MatchesName(name));
        row.Children.Add(new TextBlock { Text = option?.DisplayName ?? name, MaxWidth = 190, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (option == null) {
          var missing = new TextBlock { Text = " · " + missingLabel, Margin = new Thickness(4, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Opacity = 0.8 };
          missing.SetResourceReference(TextBlock.ForegroundProperty, "ErrorBrush");
          row.Children.Add(missing);
        }
        var glyph = new TextBlock { Text = "×", VerticalAlignment = VerticalAlignment.Center };
        var remove = new Button { Content = glyph, Width = 19, Height = 19, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Tag = name };
        glyph.RenderTransform = new TranslateTransform(0, -2);
        FormActions.FadeIconOnHover(remove, glyph);
        remove.SetResourceReference(StyleProperty, "FontChipRemoveStyle");
        AutomationProperties.SetName(remove, string.Format(removeLabel, name));
        remove.ToolTip = string.Format(removeLabel, name);
        remove.Click += Remove_OnClick;
        row.Children.Add(remove);
        chip.Child = row;
        grid.Children.Add(FormActions.ValueCard(chip));
        var marker = new Border { Width = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
          HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-2, 0, 0, 0) };
        marker.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        grid.Children.Add(marker);
        grid.PreviewMouseLeftButtonDown += Chip_OnPreviewMouseLeftButtonDown;
        grid.PreviewMouseMove += Chip_OnPreviewMouseMove;
        Chips.Children.Add(grid);
      }
      Chips.Children.Add(addCard);
    }

    /// <summary>Removes exactly the clicked font from this picker.</summary>
    private void Remove_OnClick(object sender, RoutedEventArgs e) {
      selectedFonts.Remove((string)((Button)sender).Tag);
    }

    /// <summary>Starts dragging only from a chip body, leaving remove buttons clickable.</summary>
    private void Chip_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (FindAncestor<Button>(e.OriginalSource as DependencyObject) != null) return;
      draggedFont = (string)((Grid)sender).Tag;
      dragStart = e.GetPosition(this);
    }

    /// <summary>Begins a native move drag after the normal pointer threshold.</summary>
    private void Chip_OnPreviewMouseMove(object sender, MouseEventArgs e) {
      if (draggedFont != (string)((Grid)sender).Tag || e.LeftButton != MouseButtonState.Pressed) return;
      var current = e.GetPosition(this);
      if (Math.Abs(current.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
          Math.Abs(current.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
      var font = draggedFont;
      draggedFont = null;
      DragDrop.DoDragDrop((Grid)sender, new DataObject(typeof(FontDrag), new FontDrag(this, font)), DragDropEffects.Move);
      ClearDropIndicator();
    }

    /// <summary>Marks the exact before or after insertion point under the pointer.</summary>
    private void Chips_OnDragOver(object sender, DragEventArgs e) {
      var drag = e.Data.GetData(typeof(FontDrag)) as FontDrag;
      if (drag == null || drag.Owner != this) { e.Effects = DragDropEffects.None; return; }
      var source = e.OriginalSource as DependencyObject;
      var target = Chips.Children.OfType<Grid>().Where(chip => chip.Tag is string).FirstOrDefault(chip => source != null && chip.IsAncestorOf(source))
        ?? Chips.Children.OfType<Grid>().LastOrDefault(chip => chip.Tag is string);
      if (target == null) return;
      var after = e.GetPosition(target).X >= target.ActualWidth / 2;
      var index = Chips.Children.IndexOf(target) + (after ? 1 : 0);
      if (target != dropTarget || index != dropIndex) {
        ClearDropIndicator();
        dropTarget = target; dropIndex = index;
        var marker = (Border)target.Children[1];
        marker.HorizontalAlignment = after ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        marker.Margin = after ? new Thickness(0, 0, -2, 0) : new Thickness(-2, 0, 0, 0);
        marker.Visibility = Visibility.Visible;
      }
      e.Effects = DragDropEffects.Move;
      e.Handled = true;
    }

    /// <summary>Moves the existing collection item to the marked fallback position.</summary>
    private void Chips_OnDrop(object sender, DragEventArgs e) {
      var drag = e.Data.GetData(typeof(FontDrag)) as FontDrag;
      if (drag != null && drag.Owner == this && dropIndex >= 0) MoveFont(drag.Name, dropIndex);
      ClearDropIndicator();
      e.Handled = true;
    }

    /// <summary>Clears insertion feedback after the pointer leaves the chips.</summary>
    private void Chips_OnDragLeave(object sender, DragEventArgs e) {
      ClearDropIndicator();
    }

    /// <summary>Moves one existing font while preserving every other relative priority.</summary>
    private void MoveFont(string name, int insertionIndex) {
      var source = selectedFonts.IndexOf(name);
      if (source < 0) return;
      var destination = Math.Max(0, Math.Min(insertionIndex, selectedFonts.Count));
      if (destination > source) destination--;
      if (source != destination) selectedFonts.Move(source, destination);
    }

    /// <summary>Removes any visible insertion marker.</summary>
    private void ClearDropIndicator() {
      if (dropTarget != null) ((Border)dropTarget.Children[1]).Visibility = Visibility.Collapsed;
      dropTarget = null; dropIndex = -1;
    }

    /// <summary>Opens a screen-overlay picker and searches only available, unselected fonts.</summary>
    private void AddButton_OnClick(object sender, RoutedEventArgs e) {
      PopupPanel.Width = PickerSurface.ActualWidth;
      SearchText.Clear();
      RefreshOptions();
      PickerPopup.IsOpen = true;
    }

    /// <summary>Keeps the overlay aligned with the field when its layout width changes.</summary>
    private void PickerSurface_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      if (PopupPanel != null) PopupPanel.Width = e.NewSize.Width;
    }

    /// <summary>Places keyboard focus in search after the native popup opens.</summary>
    private void PickerPopup_OnOpened(object sender, EventArgs e) {
      Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => {
        if (PickerPopup.IsOpen) { SearchText.Focus(); SearchText.SelectAll(); }
      }));
    }

    /// <summary>Filters available families as the user types.</summary>
    private void SearchText_OnTextChanged(object sender, TextChangedEventArgs e) {
      if (FontList == null || SearchHint == null) return;
      SearchHint.Visibility = SearchText.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
      RefreshOptions();
    }

    /// <summary>Excludes selected families and matches source or localized names.</summary>
    private void RefreshOptions() {
      if (FontList == null) return;
      var query = SearchText?.Text.Trim() ?? "";
      FontList.ItemsSource = AvailableFonts.Where(option => option.MatchesSearch(query) &&
        !selectedFonts.Any(option.MatchesName))
        .OrderByDescending(option => option.DisplayName.Any(c => c >= '\u4e00' && c <= '\u9fff'))
        .ThenBy(option => option.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
      FontList.SelectedIndex = FontList.Items.Count == 0 ? -1 : 0;
    }

    /// <summary>Lets search keep focus while arrow keys move the result highlight.</summary>
    private void SearchText_OnPreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Escape) PickerPopup.IsOpen = false;
      else if (e.Key == Key.Enter) AddHighlighted();
      else if (e.Key == Key.Down && FontList.Items.Count > 0) FontList.SelectedIndex = Math.Min(FontList.SelectedIndex + 1, FontList.Items.Count - 1);
      else if (e.Key == Key.Up && FontList.Items.Count > 0) FontList.SelectedIndex = Math.Max(FontList.SelectedIndex - 1, 0);
      else return;
      if (FontList.SelectedItem != null) FontList.ScrollIntoView(FontList.SelectedItem);
      e.Handled = true;
    }

    /// <summary>Accepts Enter or Escape when focus has moved to the result list.</summary>
    private void FontList_OnPreviewKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.Escape) PickerPopup.IsOpen = false;
      else if (e.Key == Key.Enter) AddHighlighted();
      else return;
      e.Handled = true;
    }

    /// <summary>Adds the clicked result with a single pointer action.</summary>
    private void FontList_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      var item = FindAncestor<ListBoxItem>(e.OriginalSource as DependencyObject);
      if (item == null) return;
      FontList.SelectedItem = item.Content;
      AddHighlighted();
      e.Handled = true;
    }

    /// <summary>Appends a new available font and returns focus to the field.</summary>
    private void AddHighlighted() {
      var option = FontList.SelectedItem as FontOption;
      if (option == null || ContainsFont(option.Name)) return;
      selectedFonts.Add(option.Name);
      PickerPopup.IsOpen = false;
      AddButton.Focus();
    }

    /// <summary>Finds a visual ancestor without depending on a specific item template.</summary>
    private static T FindAncestor<T>(DependencyObject source) where T : DependencyObject {
      while (source != null) {
        if (source is T found) return found;
        source = VisualTreeHelper.GetParent(source);
      }
      return null;
    }

    private sealed class FontDrag {
      public readonly FontChainPicker Owner;
      public readonly string Name;
      /// <summary>Identifies the source picker and font for one in-process drag.</summary>
      public FontDrag(FontChainPicker owner, string name) {
        Owner = owner; Name = name;
      }
    }

    private sealed class FontOption {
      public string Name { get; }
      public string DisplayName {
        get {
          var language = XmlLanguage.GetLanguage(Settings.Locale == "zh-TW" ? "zh-tw" : Settings.Locale == "zh-CN" ? "zh-cn" : "en-us");
          return PreviewFont.FamilyNames.TryGetValue(language, out var localized) ? localized : Name;
        }
      }
      public FontFamily PreviewFont { get; }
      private readonly string[] aliases;
      /// <summary>Keeps the stable system name and its localized aliases together.</summary>
      public FontOption(string name, FontFamily family) {
        Name = name; PreviewFont = family;
        aliases = family.FamilyNames.Values.Where(alias => !string.IsNullOrWhiteSpace(alias)).ToArray();
      }
      /// <summary>Matches a saved source name or one of the platform's localized names.</summary>
      public bool MatchesName(string name) {
        return string.Equals(Name, name, StringComparison.OrdinalIgnoreCase) ||
          aliases.Any(alias => string.Equals(alias, name, StringComparison.OrdinalIgnoreCase));
      }
      /// <summary>Finds partial text in the source name or localized aliases.</summary>
      public bool MatchesSearch(string query) {
        return query.Length == 0 || Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
          aliases.Any(alias => alias.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
      }
    }
  }
}
