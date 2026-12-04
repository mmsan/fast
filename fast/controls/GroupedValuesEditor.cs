using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace fast.controls {
  /// <summary>Edits ordered groups of ordered text values without owning their storage.</summary>
  public sealed class GroupedValuesEditor : StackPanel {
    private readonly List<Group> entries = new List<Group>();
    private readonly StackPanel groups = new StackPanel();
    private readonly Func<int, string> title;
    private readonly string removeGroupTooltip;
    private readonly string removeValueTooltip;
    private readonly string removeGroupIcon;
    private readonly string removeValueIcon;
    private readonly string placeholder;
    private readonly Func<string, string> validator;
    private readonly double itemWidth;
    private readonly bool allowReorder;
    public event EventHandler ValuesChanged;
    public event EventHandler ValuesCommitted;
    public List<List<string>> Values => entries.Select(group => group.Editor.Values).ToList();

    private sealed class Group {
      internal StackPanel Shell;
      internal Border TopMark;
      internal Border BottomMark;
      internal Border Card;
      internal MultiValueEditor Editor;
    }

    /// <summary>Creates a reusable nested editor with caller-supplied labels and validation.</summary>
    public GroupedValuesEditor(IEnumerable<IEnumerable<string>> values, Func<int, string> title, string addGroupLabel,
      string removeGroupTooltip, string removeValueTooltip, string placeholder = null,
      Func<string, string> validator = null, double itemWidth = 210, bool allowReorder = true,
      string removeGroupIcon = null, string removeValueIcon = null) {
      this.title = title ?? throw new ArgumentNullException(nameof(title));
      this.removeGroupTooltip = removeGroupTooltip;
      this.removeValueTooltip = removeValueTooltip; this.placeholder = placeholder;
      this.removeGroupIcon = removeGroupIcon ?? IconFont.clear;
      this.removeValueIcon = removeValueIcon ?? IconFont.clear;
      this.validator = validator; this.itemWidth = itemWidth; this.allowReorder = allowReorder;
      Children.Add(groups);
      foreach (var group in values ?? Enumerable.Empty<IEnumerable<string>>()) AddGroup(group, false);
      var add = FormActions.Button(addGroupLabel);
      add.HorizontalAlignment = HorizontalAlignment.Left;
      add.Margin = new Thickness(0, 4, 0, 0);
      add.Click += (_, __) => AddGroup(Enumerable.Empty<string>(), true);
      Children.Add(add);
    }

    /// <summary>Places a validation message below one value in one group.</summary>
    public void SetError(int groupIndex, int valueIndex, string message) {
      if (groupIndex >= 0 && groupIndex < entries.Count) entries[groupIndex].Editor.SetError(valueIndex, message);
    }

    /// <summary>Adds one group and optionally focuses its first empty input.</summary>
    private void AddGroup(IEnumerable<string> values, bool focus) {
      var group = new Group { Shell = new StackPanel { Margin = new Thickness(0, 0, 0, 8) } };
      group.TopMark = Marker(); group.BottomMark = Marker(); group.Shell.Children.Add(group.TopMark);
      group.Card = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10) };
      var content = new Grid();
      content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
      content.ColumnDefinitions.Add(new ColumnDefinition());
      content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
      var grip = new TextBlock { Text = "⋮", Opacity = 0.5, Cursor = Cursors.SizeAll, VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 9, 0, 0),
        HorizontalAlignment = HorizontalAlignment.Center, ToolTip = FormActions.T("Drag to reorder", "拖动排序", "拖曳排序", "Arrastra para ordenar", "ドラッグして並べ替え", "Zum Sortieren ziehen", "Faites glisser pour réorganiser", "끌어서 순서 변경") };
      grip.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush"); content.Children.Add(grip);
      var removeGroup = FormActions.IconButton(removeGroupIcon, removeGroupTooltip, () => Remove(group));
      removeGroup.VerticalAlignment = VerticalAlignment.Top;
      Grid.SetColumn(removeGroup, 2); content.Children.Add(removeGroup);
      group.Editor = new MultiValueEditor(values, validator, removeIcon: removeValueIcon,
        removeTooltip: removeValueTooltip, placeholder: placeholder, allowReorder: allowReorder,
        autoTrailingRow: true, itemWidth: itemWidth);
      group.Editor.ValuesChanged += (_, __) => ValuesChanged?.Invoke(this, EventArgs.Empty);
      group.Editor.ValuesCommitted += (_, __) => ValuesCommitted?.Invoke(this, EventArgs.Empty);
      Grid.SetColumn(group.Editor, 1); content.Children.Add(group.Editor); group.Card.Child = content;
      var surface = FormActions.ValueCard(group.Card);
      surface.Margin = new Thickness(0, 0, 6, 0);
      group.Shell.Children.Add(surface); group.Shell.Children.Add(group.BottomMark);
      if (allowReorder) ConfigureDrag(group, grip);
      entries.Add(group); groups.Children.Add(group.Shell); Renumber();
      ValuesChanged?.Invoke(this, EventArgs.Empty);
      if (focus) ValuesCommitted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Creates a subtle insertion marker using the theme accent.</summary>
    private static Border Marker() {
      var marker = new Border { Height = 2, Visibility = Visibility.Collapsed };
      marker.SetResourceReference(Border.BackgroundProperty, "AccentBrush"); return marker;
    }

    /// <summary>Starts group dragging only from its header grip.</summary>
    private void ConfigureDrag(Group group, TextBlock grip) {
      Point start = default(Point);
      grip.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(grip);
      grip.PreviewMouseMove += (_, e) => {
        if (e.LeftButton == MouseButtonState.Pressed &&
            Math.Abs(e.GetPosition(grip).Y - start.Y) >= SystemParameters.MinimumVerticalDragDistance)
          DragDrop.DoDragDrop(grip, group, DragDropEffects.Move);
      };
      group.Shell.AllowDrop = true;
      group.Shell.DragOver += (_, e) => {
        var valid = e.Data.GetDataPresent(typeof(Group)) && entries.Contains(e.Data.GetData(typeof(Group)) as Group);
        e.Effects = valid ? DragDropEffects.Move : DragDropEffects.None;
        ShowMarker(group, valid, e.GetPosition(group.Card).Y >= group.Card.ActualHeight / 2);
        e.Handled = true;
      };
      group.Shell.DragLeave += (_, __) => ShowMarker(group, false, false);
      group.Shell.Drop += (_, e) => {
        ShowMarker(group, false, false);
        if (e.Data.GetDataPresent(typeof(Group))) Move(e.Data.GetData(typeof(Group)) as Group, group,
          e.GetPosition(group.Card).Y >= group.Card.ActualHeight / 2);
        e.Handled = true;
      };
    }

    /// <summary>Shows either the before or after insertion position.</summary>
    private static void ShowMarker(Group group, bool visible, bool after) {
      group.TopMark.Visibility = visible && !after ? Visibility.Visible : Visibility.Collapsed;
      group.BottomMark.Visibility = visible && after ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Removes a complete group and updates accessible names.</summary>
    private void Remove(Group group) {
      entries.Remove(group); groups.Children.Remove(group.Shell); Renumber();
      ValuesChanged?.Invoke(this, EventArgs.Empty);
      ValuesCommitted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves a complete group while retaining its child inputs and validation state.</summary>
    private void Move(Group source, Group target, bool after) {
      if (!allowReorder || source == null || source == target || !entries.Contains(source) || !entries.Contains(target)) return;
      entries.Remove(source); groups.Children.Remove(source.Shell);
      var index = entries.IndexOf(target) + (after ? 1 : 0);
      entries.Insert(index, source); groups.Children.Insert(index, source.Shell);
      Renumber(); ValuesChanged?.Invoke(this, EventArgs.Empty); ValuesCommitted?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Updates accessible group names after an add, removal or move.</summary>
    private void Renumber() {
      for (var i = 0; i < entries.Count; i++)
        System.Windows.Automation.AutomationProperties.SetName(entries[i].Card, title(i + 1));
    }
  }
}
