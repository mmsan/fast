using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace fast.controls {
  /// <summary>Shared label, help, content and validation layout for a form field.</summary>
  public sealed class FieldShell : StackPanel {
    private readonly TextBox error;
    private readonly TextBox warning;
    private readonly Run requiredMarker;
    public bool IsRequired { get => requiredMarker.Text == " *"; set => requiredMarker.Text = value ? " *" : ""; }
    /// <summary>Creates a field without owning validation or storage.</summary>
    public FieldShell(string label, UIElement input, string description = null) {
      Margin = new Thickness(0, 0, 0, 25);
      var heading = new RichTextBox {
        IsReadOnly = true, IsTabStop = false, BorderThickness = new Thickness(0), Padding = new Thickness(0),
        Background = Brushes.Transparent, Margin = new Thickness(0, 0, 0, 6),
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
      };
      heading.SetResourceReference(StyleProperty, "SettingsHeadingStyle");
      var paragraph = new Paragraph { Margin = new Thickness(0), LineStackingStrategy = LineStackingStrategy.BlockLineHeight };
      heading.Loaded += (_, __) => paragraph.LineHeight = heading.FontSize * 1.2;
      if (input is FrameworkElement element) {
        var margin = element.Margin;
        element.Margin = new Thickness(margin.Left + 5, margin.Top, margin.Right, margin.Bottom);
      }
      var labelText = new Run(label ?? "");
      labelText.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
      paragraph.Inlines.Add(labelText);
      requiredMarker = new Run();
      requiredMarker.SetResourceReference(TextElement.ForegroundProperty, "ErrorBrush");
      paragraph.Inlines.Add(requiredMarker);
      System.Windows.Automation.AutomationProperties.SetLabeledBy(input, heading);
      if (!string.IsNullOrEmpty(description)) {
        if (!string.IsNullOrEmpty(label)) paragraph.Inlines.Add(new Run(" "));
        var help = new Run(description);
        help.SetResourceReference(TextElement.FontSizeProperty, "UiFontSizeSmall");
        help.SetResourceReference(TextElement.ForegroundProperty, "HelpTextBrush");
        paragraph.Inlines.Add(help);
      }
      heading.Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0), ColumnWidth = double.PositiveInfinity };
      if (!string.IsNullOrEmpty(label) || !string.IsNullOrEmpty(description)) Children.Add(heading);
      Children.Add(input);
      warning = SelectableText("");
      warning.Margin = new Thickness(0, 5, 0, 0);
      warning.Visibility = Visibility.Collapsed;
      warning.SetResourceReference(TextBox.ForegroundProperty, "AccentBrush");
      warning.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
      Children.Add(warning);
      error = SelectableText("");
      error.Margin = new Thickness(0, 5, 0, 0);
      error.Visibility = Visibility.Collapsed;
      error.SetResourceReference(TextBox.ForegroundProperty, "ErrorBrush");
      error.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall");
      Children.Add(error);
    }
    /// <summary>Creates selectable form text without an input border.</summary>
    public static TextBox SelectableText(string value) {
      var text = new TextBox { Text = value ?? "" };
      text.SetResourceReference(FrameworkElement.StyleProperty, "SelectableTextStyle");
      return text;
    }
    /// <summary>Displays validation supplied by the owner.</summary>
    public string Error {
      get => error.Text;
      set { error.Text = value ?? ""; error.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible; }
    }
    public string Warning {
      get => warning.Text;
      set { warning.Text = value ?? ""; warning.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible; }
    }
  }
  /// <summary>Displays one mutually exclusive choice using the shared radio style.</summary>
  public sealed class RadioChoiceGroup : WrapPanel {
    public event EventHandler SelectionChanged;
    public string Value {
      get => Children.OfType<RadioButton>().FirstOrDefault(button => button.IsChecked == true)?.Tag as string;
      set {
        var selected = Children.OfType<RadioButton>().FirstOrDefault(button => (string)button.Tag == value)
          ?? Children.OfType<RadioButton>().FirstOrDefault();
        if (selected != null) selected.IsChecked = true;
      }
    }

    /// <summary>Creates a compact group whose values are independent of its labels.</summary>
    public RadioChoiceGroup(IEnumerable<KeyValuePair<string, string>> options, string value) {
      var group = Guid.NewGuid().ToString("N");
      foreach (var option in options) {
        var button = new RadioButton { GroupName = group, Tag = option.Key, Content = option.Value };
        button.SetResourceReference(FrameworkElement.StyleProperty, "SettingsRadioButtonStyle");
        System.Windows.Automation.AutomationProperties.SetName(button, option.Value);
        button.Checked += (_, __) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        Children.Add(button);
      }
      Value = value;
    }
  }
  /// <summary>Picker-only file or directory input independent of application settings.</summary>
  public sealed class PathInput : Grid {
    private readonly TextBox display;
    public event EventHandler ValueChanged;
    public bool SelectDirectory { get; set; }
    public string PickerTitle { get; set; }
    public string FileFilter { get; set; }
    public string Value { get => display.Text; set => display.Text = value ?? ""; }
    /// <summary>Builds the common picker layout.</summary>
    public PathInput(bool directory = false) {
      MinWidth = 260; MaxWidth = 400; HorizontalAlignment = HorizontalAlignment.Left;
      SelectDirectory = directory;
      FileFilter = FormActions.T("All files", "所有文件", "所有檔案", "Todos los archivos", "すべてのファイル", "Alle Dateien", "Tous les fichiers", "모든 파일") + " (*.*)|*.*";
      display = new TextBox { IsReadOnly = true, Background = Brushes.Transparent, MinHeight = 33, Padding = new Thickness(8, 0, 70, 0), VerticalContentAlignment = VerticalAlignment.Center };
      display.SetResourceReference(Control.BorderBrushProperty, "SettingsInputBorderBrush");
      display.SetResourceReference(StyleProperty, "TextInputStyle"); Children.Add(display);
      display.TextChanged += (_, __) => ValueChanged?.Invoke(this, EventArgs.Empty);
      display.MouseDoubleClick += (_, e) => { Browse(); e.Handled = true; };
      var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
      var browse = FormActions.IconButton(IconFont.directory,
        FormActions.T("Browse…", "浏览…", "瀏覽…", "Examinar…", "参照…", "Durchsuchen…", "Parcourir…", "찾아보기…"), Browse);
      var clear = FormActions.IconButton(IconFont.clear,
        FormActions.T("Clear", "清空", "清除", "Borrar", "クリア", "Leeren", "Effacer", "지우기"), () => Value = "");
      actions.Children.Add(clear); actions.Children.Add(browse); Children.Add(actions);
    }
    /// <summary>Collects a path through the native picker.</summary>
    private void Browse() {
      Value = (SelectDirectory ? NativePathPicker.PickFolder(Window.GetWindow(this), PickerTitle, Value)
        : NativePathPicker.PickFile(Window.GetWindow(this), PickerTitle, FileFilter, Value)) ?? Value;
    }
  }
  /// <summary>Edits ordered text values with one unsaved empty row and configurable row actions.</summary>
  public sealed class MultiValueEditor : StackPanel {
    private readonly List<Row> entries = new List<Row>();
    private readonly Panel rows;
    private readonly double itemWidth;
    private readonly bool validationIsWarning;
    public string Placeholder { get; set; }
    public Func<string, string> Validator { get; set; }
    public Func<string, string> RowAction { get; set; }
    public string ActionIcon { get; set; }
    public string ActionTooltip { get; set; }
    public string RemoveIcon { get; set; }
    public string RemoveTooltip { get; set; }
    public bool AllowReorder { get; set; } = true;
    public bool AutoTrailingRow { get; set; } = true;
    public event EventHandler ValuesChanged;
    public event EventHandler ValuesCommitted;
    public List<string> Values => entries.Where(row => !string.IsNullOrWhiteSpace(row.Input.Text)).Select(row => row.Input.Text).ToList();

    /// <summary>Creates an editor whose policy and actions are supplied by its caller.</summary>
    public MultiValueEditor(IEnumerable<string> values, Func<string, string> validator = null, Func<string, string> rowAction = null,
      string actionIcon = null, string removeIcon = null, string actionTooltip = null, string removeTooltip = null, string placeholder = null,
      bool allowReorder = true, bool autoTrailingRow = true, double itemWidth = 0, bool validationIsWarning = false) {
      Validator = validator; RowAction = rowAction; ActionIcon = actionIcon; RemoveIcon = removeIcon;
      ActionTooltip = actionTooltip; RemoveTooltip = removeTooltip; Placeholder = placeholder;
      AllowReorder = allowReorder; AutoTrailingRow = autoTrailingRow;
      this.validationIsWarning = validationIsWarning;
      this.itemWidth = itemWidth;
      rows = itemWidth > 0 ? (Panel)new WrapPanel() : new StackPanel();
      // Row spacing belongs between inputs, not below the last visual row.
      rows.Margin = new Thickness(0, 0, 0, -6);
      Children.Add(rows);
      foreach (var value in values ?? Enumerable.Empty<string>()) if (!string.IsNullOrWhiteSpace(value)) AddRow(value);
      if (AutoTrailingRow) AddRow("");
    }
    /// <summary>Refreshes row validation after configuration changes.</summary>
    public void ValidateRows() { foreach (var row in entries) Validate(row); }
    /// <summary>Adds an unsaved empty input and optionally focuses it after layout.</summary>
    public void AddEmptyRow(bool focus = true) {
      AddRow("");
      var input = entries.Last().Input;
      if (focus) Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { input.Focus(); input.BringIntoView(); }));
      ValuesChanged?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>Places a save-time error beneath its indexed row.</summary>
    public void SetError(int index, string message) {
      if (index < 0 || index >= entries.Count) return;
      entries[index].Error.SetResourceReference(TextBox.ForegroundProperty, "ErrorBrush");
      ShowError(entries[index], message);
    }
    private sealed class Row {
      internal StackPanel Shell;
      internal Border DropMark;
      internal TextBox Input;
      internal TextBox Error;
    }
    /// <summary>Creates a row with editable or picker-only text, embedded actions and its own error.</summary>
    private void AddRow(string value) {
      var row = new Row { Shell = new StackPanel { Width = itemWidth > 0 ? itemWidth : double.NaN,
        Margin = new Thickness(0, 0, itemWidth > 0 ? 8 : 0, 6) } };
      var reorderTooltip = FormActions.T("Hold and drag to reorder", "按住并拖动以排序", "按住並拖曳以排序", "Mantén pulsado y arrastra para reordenar", "長押ししてドラッグすると並べ替え", "Zum Sortieren halten und ziehen", "Maintenez puis faites glisser pour réorganiser", "길게 누른 채 끌어서 순서 변경");
      row.DropMark = new Border { Height = 2, Visibility = Visibility.Collapsed };
      row.DropMark.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); row.Shell.Children.Add(row.DropMark);
      var grid = new Grid();
      var rightPadding = RowAction == null ? 38 : 70;
      row.Input = new TextBox { Text = value ?? "", Background = Brushes.Transparent, MinHeight = 33, Padding = new Thickness(8, 0, rightPadding, 0) };
      row.Input.ToolTip = AllowReorder && !string.IsNullOrWhiteSpace(value) ? reorderTooltip : null;
      row.Input.SetResourceReference(Control.BorderBrushProperty, "SettingsInputBorderBrush");
      row.Input.SetResourceReference(FrameworkElement.StyleProperty, "TextInputStyle");
      Action browse = null;
      if (RowAction != null) {
        row.Input.IsReadOnly = true;
        browse = () => { var selected = RowAction(row.Input.Text); if (selected != null) { row.Input.Text = selected; ValuesCommitted?.Invoke(this, EventArgs.Empty); } };
        row.Input.MouseDoubleClick += (_, e) => { browse(); e.Handled = true; };
      }
      row.Input.TextChanged += (_, __) => {
        Validate(row);
        row.Input.ToolTip = AllowReorder && !string.IsNullOrWhiteSpace(row.Input.Text) ? reorderTooltip : null;
        MaintainTrailingRow(); ValuesChanged?.Invoke(this, EventArgs.Empty);
      };
      row.Input.LostKeyboardFocus += (_, __) => MaintainTrailingRow();
      var hold = new Stopwatch();
      Point dragStart = default(Point);
      row.Input.PreviewMouseLeftButtonDown += (_, e) => { dragStart = e.GetPosition(row.Input); hold.Restart(); };
      row.Input.PreviewMouseLeftButtonUp += (_, __) => hold.Reset();
      row.Input.PreviewMouseMove += (_, e) => {
        if (!hold.IsRunning || e.LeftButton != MouseButtonState.Pressed || !AllowReorder || string.IsNullOrWhiteSpace(row.Input.Text)) return;
        var current = e.GetPosition(row.Input);
        if (Math.Abs(current.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var ready = hold.ElapsedMilliseconds >= 500;
        hold.Reset();
        if (!ready) return;
        e.Handled = true;
        row.Input.ReleaseMouseCapture();
        DragDrop.DoDragDrop(row.Input, row, DragDropEffects.Move);
      };
      grid.Children.Add(row.Input);
      if (!string.IsNullOrEmpty(Placeholder)) {
        var hint = new TextBlock { Text = Placeholder, Margin = new Thickness(9, 0, rightPadding, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false, Opacity = 0.6,
          Visibility = string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush"); grid.Children.Add(hint);
        row.Input.TextChanged += (_, __) => hint.Visibility = row.Input.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
      }
      var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
      actions.Children.Add(FormActions.IconButton(RemoveIcon ?? "×", RemoveTooltip, () => { Remove(row); ValuesCommitted?.Invoke(this, EventArgs.Empty); }));
      if (browse != null) actions.Children.Add(FormActions.IconButton(ActionIcon, ActionTooltip, browse));
      grid.Children.Add(actions); row.Shell.Children.Add(grid);
      row.Error = FieldShell.SelectableText(""); row.Error.Visibility = Visibility.Collapsed;
      row.Error.Margin = new Thickness(8, 3, 0, 0); row.Error.SetResourceReference(TextBox.ForegroundProperty, "ErrorBrush"); row.Error.SetResourceReference(TextBox.FontSizeProperty, "UiFontSizeSmall"); row.Shell.Children.Add(row.Error);
      row.Shell.AllowDrop = true;
      row.Shell.PreviewDragOver += (_, e) => { if (!e.Data.GetDataPresent(typeof(Row))) return; e.Effects = AllowReorder ? DragDropEffects.Move : DragDropEffects.None; row.DropMark.Visibility = e.Effects == DragDropEffects.Move ? Visibility.Visible : Visibility.Collapsed; e.Handled = true; };
      row.Shell.PreviewDragLeave += (_, __) => row.DropMark.Visibility = Visibility.Collapsed;
      row.Shell.PreviewDrop += (_, e) => { if (!e.Data.GetDataPresent(typeof(Row))) return; row.DropMark.Visibility = Visibility.Collapsed; Move((Row)e.Data.GetData(typeof(Row)), row); e.Handled = true; };
      entries.Add(row); rows.Children.Add(row.Shell); Validate(row);
    }
    /// <summary>Keeps a trailing empty row without removing one being edited.</summary>
    private void MaintainTrailingRow() {
      if (!AutoTrailingRow) return;
      for (var i = entries.Count - 2; i >= 0; i--)
        if (string.IsNullOrWhiteSpace(entries[i].Input.Text) && !entries[i].Input.IsKeyboardFocusWithin) Remove(entries[i]);
      if (entries.Count == 0 || !string.IsNullOrWhiteSpace(entries[entries.Count - 1].Input.Text)) AddRow("");
    }
    /// <summary>Removes a row and its attached validation state.</summary>
    private void Remove(Row row) {
      entries.Remove(row); rows.Children.Remove(row.Shell);
      if (AutoTrailingRow && (entries.Count == 0 || !string.IsNullOrWhiteSpace(entries[entries.Count - 1].Input.Text))) AddRow("");
      ValuesChanged?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>Moves the complete row and updates the serialized value order.</summary>
    private void Move(Row source, Row target) {
      if (!AllowReorder || source == target || !entries.Contains(source) || !entries.Contains(target) || string.IsNullOrWhiteSpace(source.Input.Text)) return;
      entries.Remove(source); rows.Children.Remove(source.Shell);
      var index = entries.IndexOf(target); entries.Insert(index, source); rows.Children.Insert(index, source.Shell);
      MaintainTrailingRow(); ValuesChanged?.Invoke(this, EventArgs.Empty);
      ValuesCommitted?.Invoke(this, EventArgs.Empty);
    }
    /// <summary>Validates a meaningful row without marking the UI-only empty row.</summary>
    private void Validate(Row row) {
      row.Error.SetResourceReference(TextBox.ForegroundProperty, validationIsWarning ? "AccentBrush" : "ErrorBrush");
      ShowError(row, string.IsNullOrWhiteSpace(row.Input.Text) ? null : Validator?.Invoke(row.Input.Text));
    }
    private static void ShowError(Row row, string message) { row.Error.Text = message ?? ""; row.Error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible; }
  }
  /// <summary>Shared presentation helpers for form actions.</summary>
  internal static class FormActions {
    /// <summary>Creates a selectable key tag using the inline-code palette and font.</summary>
    internal static Border KeyTag(string text) {
      var label = FieldShell.SelectableText(text);
      label.SetResourceReference(Control.FontFamilyProperty, "CodeFontFamily");
      var tag = new Border { Child = label, VerticalAlignment = VerticalAlignment.Center };
      tag.SetResourceReference(FrameworkElement.StyleProperty, "KeyboardKeyTagStyle");
      return tag;
    }

    /// <summary>Adds a shadow behind a settings card without rasterizing its text.</summary>
    internal static Grid ValueCard(Border card, bool reserveLeft = true) {
      card.SetResourceReference(Border.BackgroundProperty, "SettingsValueCardBrush");
      var shadow = new Border { CornerRadius = card.CornerRadius, IsHitTestVisible = false };
      shadow.SetResourceReference(Border.BackgroundProperty, "SettingsValueCardBrush");
      shadow.SetResourceReference(UIElement.EffectProperty, "SettingsValueCardShadowEffect");
      var surface = new Grid { Margin = new Thickness(reserveLeft ? 6 : 0, 6, 6, 6) };
      surface.Children.Add(shadow);
      surface.Children.Add(card);
      return surface;
    }
    private static readonly FontFamily IconFamily = new FontFamily(new Uri("pack://application:,,,/FastGoTo;component/Resources/"), "./#iconfont");
    /// <summary>Creates a themed icon button backed by the embedded application font.</summary>
    internal static Button IconButton(string icon, string tooltip, Action click) {
      var glyph = IconGlyph(icon);
      var button = new Button { Width = 28, Height = 28, Margin = new Thickness(1, 0, 0, 0), ToolTip = tooltip,
        Background = Brushes.Transparent, BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(0),
        Content = glyph };
      FadeIconOnHover(button, glyph);
      button.SetResourceReference(FrameworkElement.StyleProperty, "IconActionButtonStyle"); button.Click += (_, __) => click(); return button;
    }
    /// <summary>Creates a centered glyph using the embedded icon font.</summary>
    internal static TextBlock IconGlyph(string icon) {
      return new TextBlock { Text = icon ?? "", FontFamily = IconFamily, FontSize = 15,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    }
    /// <summary>Fades an inline icon until its button is hovered.</summary>
    internal static void FadeIconOnHover(Button button, UIElement icon) {
      icon.Opacity = 0.5;
      button.MouseEnter += (_, __) => icon.Opacity = 1;
      button.MouseLeave += (_, __) => icon.Opacity = 0.5;
    }
    /// <summary>Creates a themed secondary action.</summary>
    internal static Button Button(string text) {
      var button = new Button { Content = text, MinHeight = 34, MinWidth = 34, Margin = new Thickness(5, 0, 0, 0), Padding = new Thickness(8, 4, 8, 4) };
      button.SetResourceReference(FrameworkElement.StyleProperty, "SecondaryActionButtonStyle"); return button;
    }
    /// <summary>Resolves a complete localized label.</summary>
    internal static string T(string en, string zhCN, string zhTW, string es, string ja, string de, string fr, string ko = null) {
      return new I18nText(en, zhCN, zhTW, es, ja, de, fr, ko).Get(Settings.Locale);
    }
  }
}
