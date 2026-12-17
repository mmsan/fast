using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using FastBroker;
using FastContracts;
using fast.cmds;
using fast.controls;
using fast.utils;
using Microsoft.Win32;

namespace fast.tools {
  /// <summary>Host-owned selection and static preview. Only an explicit native confirmation writes a package.</summary>
  [Tool(Name = "Package scripts", IsUseForTopWindow = false)]
  public sealed partial class ScriptPackageWindow : Window {
    private readonly TextBox search = new TextBox();
    private readonly CheckBox overwriteData = new CheckBox();
    private readonly HashSet<string> chosen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private readonly List<ScriptFeature> candidates = new List<ScriptFeature>();
    private readonly Dictionary<string, bool> dataChoices = new Dictionary<string, bool>(StringComparer.Ordinal);
    private ScriptPackageDependencies graph;
    private ScriptPackageSelection graphSelection;
    private readonly Action assertAuthorized;
    private readonly bool closeAfterSave;
    private string savedPath;
    private string primaryFile;
    private int selectionRevision;
    private bool previewWorking, closed;
    private ScriptPackageExportPreview exportPreview;
    private ScriptPackageInstallPreview installPreview;
    private ScriptPackageEntry selectedFile;
    private ScriptPackageEntry displayedFile;
    private Point? headerDragStart;
    private double collapsedWidth = 540;
    private double collapsedLeft;
    private bool buildingFileTree;
    private bool fittingWindow;
    private string screenDeviceName;
    private bool busy;
    private bool installing;
    private bool installationCompleted;

    public ScriptPackageWindow() : this(null, false) { }

    private ScriptPackageWindow(string file, bool install, Action authorization = null) {
      var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      var screen = System.Windows.Forms.Screen.FromHandle(targetHwnd);
      InitializeComponent();
      installing = install;
      assertAuthorized = authorization; closeAfterSave = authorization != null;
      Title = I18n.T(install ? "Install package" : "Package scripts");
      WindowStartupLocation = WindowStartupLocation.CenterScreen;
      if (!install) InputHook.RequireManualInput(this);
      Confirmations.Visibility = install ? Visibility.Visible : Visibility.Collapsed;
      reviewed.Checked += (_, __) => RefreshCommit(); reviewed.Unchecked += (_, __) => RefreshCommit();
      CancelAction.Content = I18n.T("Cancel"); CancelAction.Click += (_, __) => { if (!busy) Close(); };
      status.TextChanged += (_, __) => StatusPanel.Visibility = string.IsNullOrEmpty(status.Text) ? Visibility.Collapsed : Visibility.Visible;
      commit.Content = install ? I18n.T("Install package") : IconFont.exportIcon + " " + I18n.T("Save");
      commit.IsEnabled = false; commit.Click += (_, __) => Commit();
      TitleActions.CloseRequested += (_, __) => { if (!busy) Close(); };
      Header.LostMouseCapture += (_, __) => headerDragStart = null;
      StateChanged += (_, __) => UpdateWindowState();
      Loaded += (_, __) => {
        FitInstallWindow(PreviewSurface.Visibility == Visibility.Visible);
        F.toMidOfScreen(this, screen);
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => F.toMidOfScreen(this, screen)));
      };
      LocationChanged += (_, __) => {
        if (fittingWindow || !IsLoaded || WindowState != WindowState.Normal) return;
        var current = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle);
        if (current.DeviceName != screenDeviceName) {
          screenDeviceName = current.DeviceName;
          Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => FitInstallWindow(PreviewSurface.Visibility == Visibility.Visible)));
        }
      };
      PreviewKeyDown += (_, args) => { if (args.Key == Key.Escape && !busy) { Close(); args.Handled = true; } };
      Closing += (_, args) => { if (busy) args.Cancel = true; };
      Closed += (_, __) => { closed = true; selectionRevision++; selectedFile = null; ScriptPackageData.ReleaseImport(installPreview); if (!installing) { ScriptPackageData.ReleaseExport(exportPreview); exportPreview = null; } };
      if (install) BuildInstallControls(file);
      else BuildExportControls(file);
    }

    /// <summary>Keeps the shared settings shell aligned when maximizing or restoring.</summary>
    private void UpdateWindowState() {
      var maximized = WindowState == WindowState.Maximized;
      WindowShadow.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
      WindowSurface.Margin = maximized ? new Thickness(0) : new Thickness(12);
      WindowSurface.CornerRadius = maximized ? new CornerRadius(0) : new CornerRadius(8);
      TitleActions.Margin = maximized ? new Thickness(0) : new Thickness(0, 12, 12, 0);
      ResizeHandles.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Resizes the transparent shell using the same handles as settings.</summary>
    private void Resize_DragDelta(object sender, DragDeltaEventArgs e) {
      if (WindowState != WindowState.Normal) return;
      var edge = (string)((Thumb)sender).Tag;
      if (edge.Contains("L")) {
        var delta = Math.Min(e.HorizontalChange, ActualWidth - MinWidth);
        Left += delta; Width = ActualWidth - delta;
      } else if (edge.Contains("R")) Width = Math.Max(MinWidth, ActualWidth + e.HorizontalChange);
      if (edge.Contains("T")) {
        var delta = Math.Min(e.VerticalChange, ActualHeight - MinHeight);
        Top += delta; Height = ActualHeight - delta;
      } else if (edge.Contains("B")) Height = Math.Max(MinHeight, ActualHeight + e.VerticalChange);
    }

    /// <summary>Records title clicks and supports the shared maximize gesture.</summary>
    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
      if (e.ClickCount == 2) {
        headerDragStart = null; Header.ReleaseMouseCapture();
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
      } else if (e.LeftButton == MouseButtonState.Pressed) {
        headerDragStart = e.GetPosition(Header); Header.CaptureMouse();
      }
      e.Handled = true;
    }

    /// <summary>Starts dragging only after deliberate pointer movement.</summary>
    private void Header_MouseMove(object sender, MouseEventArgs e) {
      if (headerDragStart == null || e.LeftButton != MouseButtonState.Pressed || WindowState != WindowState.Normal) return;
      var point = e.GetPosition(Header);
      if (Math.Abs(point.X - headerDragStart.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
          Math.Abs(point.Y - headerDragStart.Value.Y) < SystemParameters.MinimumVerticalDragDistance) return;
      headerDragStart = null; Header.ReleaseMouseCapture(); DragMove(); e.Handled = true;
    }

    /// <summary>Releases a title click without moving the window.</summary>
    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      headerDragStart = null; Header.ReleaseMouseCapture(); e.Handled = true;
    }

    internal static void OpenExport(string preselectedFile = null) {
      try { F.RunUI(() => new ScriptPackageWindow(preselectedFile, false).Show()); }
      catch (Exception error) {
        // Keep the existing reply contract; never log paths, request data, exception messages or stacks.
        try { Log.ErrorOnlyLog(new InvalidOperationException("Script package preview open failed: " + error.GetBaseException().GetType().Name)); }
        catch { /* Diagnostics must not replace the original failure. */ }
        throw;
      }
    }

    /// <summary>Shows the complete selection and returns the saved package for an authorized direct export.</summary>
    internal static string ExportWithSelection(string file, Action assertAuthorized) {
      if (assertAuthorized == null) throw new ArgumentNullException(nameof(assertAuthorized));
      string result = null;
      F.RunUI(() => {
        var window = new ScriptPackageWindow(file, false, assertAuthorized);
        if (App.mainWindow != null && App.mainWindow.IsVisible) window.Owner = App.mainWindow;
        window.ShowDialog(); result = window.savedPath;
      });
      return result;
    }

    /// <summary>The consent belongs only to this host preview and is never inferred from an ordinary warning acknowledgement.</summary>
    internal static ScriptPackageService.SensitiveExportConsent ConfirmSensitiveExport(ScriptPackageExportPreview preview) {
      if (preview == null || !ScriptPackageService.HasSensitiveIssues(preview) || ScriptPackageService.HasBlockingReview(preview)) return null;
      ScriptPackageService.SensitiveExportConsent consent = null;
      F.RunUI(() => {
        // Recheck when entering the UI dispatcher; source freshness is enforced again by WritePackage.
        if (ScriptPackageService.HasBlockingReview(preview)) return;
        var dialog = new Window {
          Title = Localized("Review sensitive source before export", "导出前审核敏感源码", "匯出前審核敏感原始碼", "Revisar el código sensible antes de exportar", "エクスポート前に機密情報を含むソースを確認", "Vertraulichen Quelltext vor dem Export prüfen", "Vérifier le code sensible avant l’exportation", "내보내기 전에 민감한 정보가 포함된 소스 검토"),
          Width = 860, Height = 720, MinWidth = 640, MinHeight = 500, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        if (App.mainWindow != null && App.mainWindow.IsVisible) { dialog.Owner = App.mainWindow; dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        dialog.SetResourceReference(BackgroundProperty, "WindowSurfaceBrush");
        dialog.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
        dialog.SetResourceReference(FontFamilyProperty, "AppFontFamily");
        dialog.SetResourceReference(FontSizeProperty, "UiFontSizeNormal");
        dialog.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/FastGoTo;component/themes/Input.xaml", UriKind.Relative) });
        InputHook.RequireManualInput(dialog);
        var layout = new DockPanel { Margin = new Thickness(20) };
        var footer = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        var acknowledged = new CheckBox { IsChecked = false, Content = WrappedText(SensitiveConsentText()), HorizontalContentAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, 0, 10) };
        footer.Children.Add(acknowledged);
        var failure = WrappedText(""); footer.Children.Add(failure);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = FormActions.Button(I18n.T("Cancel")); cancel.MinWidth = 95; cancel.Margin = new Thickness(4); cancel.IsCancel = true;
        cancel.Click += (_, __) => { dialog.DialogResult = false; };
        var proceed = FormActions.Button(Localized("Continue", "继续", "繼續", "Continuar", "続行", "Weiter", "Continuer", "계속"));
        proceed.MinWidth = 95; proceed.Margin = new Thickness(4); proceed.IsEnabled = false;
        bool failed = false;
        Action refresh = () => { proceed.IsEnabled = !failed && acknowledged.IsChecked == true && !ScriptPackageService.HasBlockingReview(preview); };
        acknowledged.Checked += (_, __) => refresh(); acknowledged.Unchecked += (_, __) => refresh();
        proceed.Click += (_, __) => {
          if (failed || acknowledged.IsChecked != true || ScriptPackageService.HasBlockingReview(preview)) return;
          try {
            consent = ScriptPackageService.CreateSensitiveConsent(preview);
            if (consent == null) throw new InvalidOperationException();
            dialog.DialogResult = true;
          } catch {
            consent = null; failed = true; acknowledged.IsChecked = false; acknowledged.IsEnabled = false;
            failure.Text = ExportFailureText(); refresh();
          }
        };
        actions.Children.Add(cancel); actions.Children.Add(proceed); footer.Children.Add(actions);
        var body = new StackPanel();
        foreach (var text in new[] { SensitiveReviewText(), SensitiveDisclosureText(), PreviewFreshnessText(), IssueHeadingText() }.Concat(DescribeIssues(preview))) {
          var item = WrappedText(text); item.Margin = new Thickness(0, 0, 0, 12); body.Children.Add(item);
        }
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        dialog.Content = layout;
        dialog.Closed += (_, __) => { acknowledged.IsChecked = false; if (dialog.DialogResult != true) consent = null; };
        if (dialog.ShowDialog() != true) consent = null;
      });
      return consent;
    }

    internal static void OpenInstall(string packagePath) {
      F.RunUI(() => new ScriptPackageWindow(packagePath, true).Show());
    }

    /// <summary>Uses the installer's compact file tree and optional source pane for export selection.</summary>
    private void BuildExportControls(string preselectedFile) {
      FilesLabel.Text = I18n.T("Included files");
      search.MinHeight = 32;
      search.ToolTip = I18n.T("Search script, subcommand, path or UUID");
      search.SetResourceReference(StyleProperty, "TextInputStyle");
      search.TextChanged += (_, __) => BuildChoices(); ExportSearchHost.Children.Add(search);
      ExportSearchHost.Visibility = string.IsNullOrEmpty(preselectedFile) ? Visibility.Visible : Visibility.Collapsed;
      exportData.Content = WrappedText(Localized("Export data", "导出数据", "匯出資料", "Exportar datos", "データをエクスポート", "Daten exportieren", "Exporter les données", "데이터 내보내기"));
      exportData.ToolTip = DataDisclosure();
      exportData.Checked += (_, __) => ApplyExportDataSelection(); exportData.Unchecked += (_, __) => ApplyExportDataSelection();
      status.Text = Localized("Loading scripts...", "正在加载脚本...", "正在載入指令碼...", "Cargando scripts...", "スクリプトを読み込み中...", "Skripte werden geladen...", "Chargement des scripts...", "스크립트 로드 중...");
      LoadSelectionGraph(preselectedFile);
    }

    /// <summary>Loads private candidates and relationships without blocking the picker.</summary>
    private async void LoadSelectionGraph(string preselectedFile) {
      previewWorking = true; RefreshCommit();
      try {
        assertAuthorized?.Invoke();
        var loaded = await System.Threading.Tasks.Task.Run(() => ScriptPackageService.SelectionGraphFor(
          string.IsNullOrEmpty(preselectedFile) ? Array.Empty<string>() : new[] { preselectedFile }));
        if (closed) return;
        graph = loaded; candidates.AddRange(loaded.Candidates);
        var match = candidates.Where(candidate => string.Equals(candidate.File, preselectedFile, StringComparison.OrdinalIgnoreCase) && candidate.Error == null).ToArray();
        if (match.Length == 1) { primaryFile = match[0].File; chosen.Add(primaryFile); }
        else if (!string.IsNullOrEmpty(preselectedFile)) status.Text = I18n.T("The current file is not an eligible script. Select a script below.");
        else status.Text = I18n.T("Select at least one script.");
        ExportSearchHost.Visibility = primaryFile == null ? Visibility.Visible : Visibility.Collapsed;
      } catch { if (!closed) status.Text = ExportFailureText(); }
      finally { previewWorking = false; if (!closed) { BuildChoices(); if (graph != null && chosen.Count > 0) SelectionChanged(); else RefreshCommit(); } }
    }

    private IEnumerable<ScriptFeature> Filtered() {
      var query = search.Text.Trim();
      return candidates.Where(feature => query.Length == 0 ||
        (feature.Title + " " + feature.RelativePath + " " + feature.Id + " " + string.Join(" ", feature.Subcommands))
          .IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    /// <summary>Shows only the current selection and suggested callers when opened from a script.</summary>
    private void BuildChoices() {
      buildingFileTree = true;
      try {
        var selectedPath = selectedFile?.RelativePath;
        FileTree.Items.Clear();
        if (graph == null) return;
        InstallMapping.Text = graph.Root;
        var visible = primaryFile == null ? Filtered() : candidates.Where(feature => chosen.Contains(feature.File) ||
          graphSelection != null && (graphSelection.Files.Contains(feature.File, StringComparer.OrdinalIgnoreCase) ||
            graphSelection.RelatedFiles.Contains(feature.File, StringComparer.OrdinalIgnoreCase)));
        var features = visible.ToDictionary(feature => feature.RelativePath, StringComparer.OrdinalIgnoreCase);
        var entries = exportPreview?.Entries.ToDictionary(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
          ?? new Dictionary<string, ScriptPackageEntry>(StringComparer.OrdinalIgnoreCase);
        var paths = features.Keys.Concat(entries.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
        var directories = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        TreeViewItem selected = null;
        foreach (var path in paths) {
          features.TryGetValue(path, out var feature);
          if (!entries.TryGetValue(path, out var entry)) entry = new ScriptPackageEntry { RelativePath = path, Kind = ScriptPackageService.IsFeature(path) ? "script" : "dependency" };
          ItemsControl parent = FileTree;
          var parts = path.Split('/'); var relative = "";
          for (var i = 0; i < parts.Length - 1; i++) {
            relative += (i == 0 ? "" : "/") + parts[i];
            if (!directories.TryGetValue(relative, out var directory)) {
              directory = new TreeViewItem { Header = TreeHeader(IconFont.directory, parts[i]), IsExpanded = true };
              directory.SetResourceReference(StyleProperty, "PackageTreeItemStyle");
              parent.Items.Add(directory); directories.Add(relative, directory);
            }
            parent = directory;
          }
          var header = TreeHeader(FileIcon(path), parts.Last());
          header.ColumnDefinitions.Insert(0, new ColumnDefinition { Width = GridLength.Auto });
          foreach (UIElement child in header.Children) Grid.SetColumn(child, Grid.GetColumn(child) + 1);
          header.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star); header.ColumnDefinitions[3].Width = new GridLength(0);
          var required = feature == null || string.Equals(feature.File, primaryFile, StringComparison.OrdinalIgnoreCase) ||
            graphSelection != null && graphSelection.RequiredFiles.Contains(feature.File, StringComparer.OrdinalIgnoreCase);
          if (!required) {
            var choice = new CheckBox { IsChecked = chosen.Contains(feature.File), IsEnabled = feature.Error == null, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
            choice.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
            System.Windows.Automation.AutomationProperties.SetName(choice, feature.RelativePath);
            choice.Checked += (_, __) => { chosen.Add(feature.File); SelectionChanged(); };
            choice.Unchecked += (_, __) => { chosen.Remove(feature.File); SelectionChanged(); };
            header.Children.Add(choice);
          }
          var note = graphSelection != null && feature != null && graphSelection.DataRelatedFiles.Contains(feature.File, StringComparer.OrdinalIgnoreCase)
            ? Localized("Uses the same dictionary data", "使用同一词库数据", "使用同一詞庫資料", "Usa los mismos datos del diccionario", "同じ辞書データを使用", "Verwendet dieselben Wörterbuchdaten", "Utilise les mêmes données du dictionnaire", "같은 사전 데이터를 사용합니다") : "";
          var utilities = graphSelection?.Utilities.Where(binding => binding.RelativePath == path).Select(binding => "f." + binding.Name).ToArray() ?? Array.Empty<string>();
          if (utilities.Length != 0) note = string.Join(", ", utilities);
          var file = new TreeViewItem { Header = header, Tag = entry, ToolTip = feature?.Error ?? path + (note.Length == 0 ? "" : "\n" + note) };
          file.SetResourceReference(StyleProperty, "PackageTreeItemStyle");
          parent.Items.Add(file);
          if (path == selectedPath) selected = file;
        }
        FileCount.Text = string.Format(CultureInfo.CurrentCulture, I18n.T("({0} files)"), entries.Count);
        if (paths.Length == 0) FileTree.Items.Add(new TreeViewItem { Header = I18n.T("No matching scripts."), IsEnabled = false });
        if (selected != null) {
          selected.IsSelected = true; selectedFile = (ScriptPackageEntry)selected.Tag;
          if (PreviewSurface.Visibility == Visibility.Visible) ShowInstallSource();
        }
      } finally { buildingFileTree = false; }
    }

    /// <summary>Displays the file type using the same glyphs in both package trees.</summary>
    private static string FileIcon(string path) {
      var extension = Path.GetExtension(path).ToLowerInvariant();
      return extension == ".js" || extension == ".mjs" || extension == ".cjs" || extension == ".ts" ? IconFont.js :
        extension == ".py" ? IconFont.python : extension == ".json" || extension == ".yml" || extension == ".yaml" ? IconFont.code : IconFont.file;
    }

    private void InvalidatePreview() {
      ScriptPackageData.ReleaseExport(exportPreview);
      ScriptPackageData.ReleaseImport(installPreview);
      exportPreview = null; installPreview = null; reviewed.IsChecked = false;
      if (installing) {
        selectedFile = null; displayedFile = null; OverwriteGroup.Visibility = Visibility.Collapsed;
        SourceHeading.Text = ""; SourcePreview.Document = new FlowDocument(); SourceLineNumbers.Text = "";
        FileTree.Items.Clear(); FileCount.Text = ""; InstallMapping.Text = "";
      }
      RefreshCommit();
      status.Text = I18n.T("Preview again after changing the selection or destination.");
      if (!installing) { ExportDataGroup.Visibility = Visibility.Collapsed; BuildChoices(); }
    }

    /// <summary>Retains the fixed entry and schedules a fresh selection and data snapshot.</summary>
    private void SelectionChanged() {
      if (primaryFile != null) chosen.Add(primaryFile);
      selectionRevision++;
      BuildChoices(); PreviewExport();
    }

    /// <summary>Serializes preview refreshes and discards results superseded by another selection.</summary>
    private async void PreviewExport() {
      if (graph == null || previewWorking || closed) return;
      previewWorking = true; RefreshCommit();
      try {
        while (!closed) {
          var revision = selectionRevision; var files = chosen.ToArray(); var currentGraph = graph; var currentCandidates = candidates.ToArray();
          var old = exportPreview; exportPreview = null;
          ScriptPackageSelection selected = null; ScriptPackageExportPreview loaded = null;
          try {
            assertAuthorized?.Invoke();
            await System.Threading.Tasks.Task.Run(() => {
              ScriptPackageData.ReleaseExportNow(old);
              assertAuthorized?.Invoke();
              selected = currentGraph.Select(files);
              if (selected.Files.Any(path => currentCandidates.Any(candidate => string.Equals(candidate.File, path, StringComparison.OrdinalIgnoreCase) && ScriptPackageService.IsFeature(candidate.RelativePath)))) {
                loaded = ScriptPackageService.PreviewExport(files);
                assertAuthorized?.Invoke();
                ScriptPackageData.LoadExport(loaded);
              }
            });
          } catch {
            if (old != null) await System.Threading.Tasks.Task.Run(() => ScriptPackageData.ReleaseExportNow(old));
            if (loaded != null) await System.Threading.Tasks.Task.Run(() => ScriptPackageData.ReleaseExportNow(loaded));
            if (!closed && revision == selectionRevision) { graphSelection = selected; BuildChoices(); ShowExportData(); status.Text = ExportFailureText(); break; }
            continue;
          }
          if (closed || revision != selectionRevision) {
            if (loaded != null) await System.Threading.Tasks.Task.Run(() => ScriptPackageData.ReleaseExportNow(loaded));
            continue;
          }
          graphSelection = loaded?.Selection ?? selected; exportPreview = loaded; BuildChoices(); ShowExportData();
          if (loaded == null) { status.Text = I18n.T("Select at least one script."); break; }
          // Routine packaging guidance stays in documentation; show only findings about these files.
          status.Text = string.Join("\n", DescribeIssues(loaded));
          if (ScriptPackageService.HasSensitiveIssues(loaded)) status.Text = SensitiveExportText() + "\n" + status.Text;
          else if (ScriptPackageService.HasBlockingReview(loaded) && status.Text.Length == 0) status.Text = BlockingReviewText();
          break;
        }
      } finally { previewWorking = false; if (!closed) RefreshCommit(); }
    }

    /// <summary>Offers one data switch with optional per-key choices and no value preview.</summary>
    private void ShowExportData() {
      ExportDataChoices.Children.Clear();
      var entries = exportPreview?.Data;
      ExportDataGroup.Visibility = entries != null && entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
      if (entries == null) return;
      foreach (var entry in entries) {
        var key = entry.ScriptId + "\n" + entry.Name;
        var choice = new CheckBox { Content = WrappedText(entry.Name), ToolTip = DataLabel(entry),
          IsChecked = !dataChoices.TryGetValue(key, out var included) || included, Margin = new Thickness(0, 4, 0, 4) };
        choice.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
        choice.Checked += (_, __) => { dataChoices[key] = true; ApplyExportDataSelection(); };
        choice.Unchecked += (_, __) => { dataChoices[key] = false; ApplyExportDataSelection(); };
        ExportDataChoices.Children.Add(choice);
      }
      ApplyExportDataSelection();
    }

    /// <summary>Keeps individual exclusions when data is disabled or the selected script set changes.</summary>
    private void ApplyExportDataSelection() {
      ExportDataDetails.IsEnabled = exportData.IsChecked == true;
      if (exportPreview == null) return;
      foreach (var entry in exportPreview.Data) entry.Selected = exportData.IsChecked == true &&
        (!dataChoices.TryGetValue(entry.ScriptId + "\n" + entry.Name, out var included) || included);
      exportData.Content = WrappedText(Localized("Export data", "导出数据", "匯出資料", "Exportar datos", "データをエクスポート", "Daten exportieren", "Exporter les données", "데이터 내보내기") +
        string.Format(CultureInfo.CurrentCulture, " ({0})", exportPreview.Data.Count(entry => entry.Selected)));
    }

    private void BuildInstallControls(string packagePath) {
      var destination = Settings.NodeProjectRoot;
      FilesLabel.Text = I18n.T("Included files");
      overwrite.Content = WrappedText(I18n.T("I confirm replacing conflicting files"));
      overwrite.Checked += (_, __) => RefreshCommit(); overwrite.Unchecked += (_, __) => RefreshCommit();
      overwriteData.Content = WrappedText(Localized("Replace conflicting script data", "替换冲突的脚本数据", "取代衝突的指令碼資料", "Reemplazar datos de script en conflicto", "競合するスクリプトデータを置き換える", "Konfliktierende Skriptdaten ersetzen", "Remplacer les données de script en conflit", "충돌하는 스크립트 데이터 교체"));
      overwriteData.SetResourceReference(StyleProperty, "AppCheckBoxStyle");
      overwriteData.Margin = new Thickness(0, 0, 0, 10); overwriteData.Visibility = Visibility.Collapsed;
      Confirmations.Children.Insert(0, overwriteData);
      reviewed.Content = WrappedText(I18n.T("I understand the risks of running scripts"));
      RiskDescription.Text = I18n.T("Untrusted scripts may steal files or account credentials, modify or delete data, or perform malicious actions. Verify the source and inspect the contents.");
      RiskDescription.Visibility = Visibility.Visible;
      Loaded += (_, __) => PreviewInstall(packagePath, destination);
    }

    /// <summary>Automatically previews the configured application library without blocking the UI or granting installation.</summary>
    private async void PreviewInstall(string packagePath, string destination) {
      if (busy || installationCompleted) return;
      InvalidatePreview(); overwrite.IsChecked = false; overwriteData.IsChecked = false;
      if (string.IsNullOrEmpty(destination)) { status.Text = I18n.T("Choose a destination library."); return; }
      busy = true; RefreshCommit();
      status.Text = Localized("Loading package preview...", "正在加载脚本包预览...", "正在載入腳本包預覽...", "Cargando vista previa...", "パッケージのプレビューを読み込み中...", "Paketvorschau wird geladen...", "Chargement de l’aperçu...", "패키지 미리 보기 로드 중...");
      try {
        installPreview = await System.Threading.Tasks.Task.Run(() => ScriptPackageInstaller.Preview(packagePath, destination));
        OverwriteGroup.Visibility = installPreview.Conflicts.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        OverwriteDescription.Text = string.Format(CultureInfo.CurrentCulture, I18n.T("Installation will replace {0} existing files. Their original contents may not be recoverable."), installPreview.Conflicts.Count);
        AddInstallFiles(installPreview);
        status.Text = installPreview.Blockers.Count > 0
          ? I18n.T("Installation blockers") + ": " + string.Join("\n", installPreview.Blockers.Select(InstallBlockerText)) : "";
      } catch (Exception error) {
        InvalidatePreview(); status.Text = error.Message;
      } finally { busy = false; RefreshCommit(); }
    }

    /// <summary>Translates known blocker reasons at the display boundary, preserving diagnostic IDs and paths.</summary>
    private static string InstallBlockerText(string blocker) {
      var reasons = new[] {
        new[] { "Retained script identity conflict: ", Localized("Retained script identity conflict: ", "保留的脚本身份存在冲突: ", "保留的指令碼身分存在衝突: ", "Conflicto de identidad de script conservada: ", "保持されたスクリプト ID が競合しています: ", "Konflikt mit gespeicherter Skriptidentität: ", "Conflit d’identité de script conservée: ", "보관된 스크립트 식별 정보 충돌: ") },
        new[] { "Persisted UUID bindings could not be authenticated without initialization. Existing authorization is required.", Localized("Persisted UUID bindings could not be authenticated without initialization. Existing authorization is required.", "无法在不初始化的情况下验证已保存的脚本 ID 绑定. 需要现有授权.", "無法在不初始化的情況下驗證已儲存的指令碼 ID 綁定. 需要現有授權.", "No se pudieron verificar los vínculos UUID guardados sin inicialización. Se requiere la autorización existente.", "初期化せずに保存済み UUID の関連付けを検証できません。既存の認証が必要です。", "Gespeicherte UUID-Zuordnungen konnten ohne Initialisierung nicht geprüft werden. Eine bestehende Autorisierung ist erforderlich.", "Impossible de vérifier les associations UUID enregistrées sans initialisation. L’autorisation existante est requise.", "초기화 없이 저장된 UUID 바인딩을 인증할 수 없습니다. 기존 승인이 필요합니다.") },
        new[] { "UUID is already bound elsewhere or duplicated: ", Localized("UUID is already bound elsewhere or duplicated: ", "脚本 ID 已绑定到其他位置或存在重复: ", "指令碼 ID 已綁定至其他位置或重複: ", "UUID ya vinculado en otra ubicación o duplicado: ", "UUID が別の場所に関連付けられているか重複しています: ", "UUID ist bereits anderweitig zugeordnet oder doppelt vorhanden: ", "UUID déjà associé ailleurs ou dupliqué: ", "UUID가 이미 다른 곳에 연결되어 있거나 중복됩니다: ") },
        new[] { "). Explicit migration is required.", Localized("). Explicit migration is required.", "). 需要明确执行迁移.", "). 需要明確執行移轉.", "). Se requiere una migración explícita.", "). 明示的な移行が必要です。", "). Eine explizite Migration ist erforderlich.", "). Une migration explicite est requise.", "). 명시적인 마이그레이션이 필요합니다.") },
        new[] { "A directory occupies the target: ", Localized("A directory occupies the target: ", "目标位置已被文件夹占用: ", "目標位置已被資料夾占用: ", "Una carpeta ocupa el destino: ", "インストール先がフォルダーに占有されています: ", "Ein Ordner belegt das Ziel: ", "Un dossier occupe la destination: ", "대상 위치에 디렉터리가 있습니다: ") },
        new[] { "Shared dependency/resource ownership is unverified or other owners are not included; cannot safely overwrite: ", Localized("Shared dependency/resource ownership is unverified or other owners are not included; cannot safely overwrite: ", "共享依赖或资源的归属尚未验证, 或本次未包含其他使用它的脚本, 无法安全覆盖: ", "共用相依項目或資源的歸屬尚未驗證, 或本次未包含其他使用它的指令碼, 無法安全覆寫: ", "No se ha verificado la propiedad del recurso compartido o faltan otros propietarios; no se puede sobrescribir de forma segura: ", "共有依存関係やリソースの所有元が未確認か、他の所有元が含まれていないため、安全に上書きできません: ", "Die Zuordnung gemeinsam genutzter Abhängigkeiten oder Ressourcen ist ungeprüft oder weitere Eigentümer fehlen; sicheres Überschreiben ist nicht möglich: ", "L’appartenance des dépendances ou ressources partagées n’est pas vérifiée, ou d’autres propriétaires manquent; écrasement impossible en toute sécurité: ", "공유 종속성/리소스의 소유권이 확인되지 않았거나 다른 소유자가 포함되지 않아 안전하게 덮어쓸 수 없습니다: ") },
        new[] { "Existing script identity could not be safely established: ", Localized("Existing script identity could not be safely established: ", "无法安全确认现有脚本的身份: ", "無法安全確認現有指令碼的身分: ", "No se pudo verificar con seguridad la identidad del script existente: ", "既存スクリプトの ID を安全に確認できません: ", "Die Identität des vorhandenen Skripts konnte nicht sicher bestätigt werden: ", "Impossible de confirmer l’identité du script existant en toute sécurité: ", "기존 스크립트의 식별 정보를 안전하게 확인할 수 없습니다: ") },
        new[] { "Another package installation is pending. Wait for completion or authenticated recovery.", Localized("Another package installation is pending. Wait for completion or authenticated recovery.", "另一个脚本包安装尚未完成. 请等待安装完成或经过验证的恢复处理.", "另一個指令碼套件安裝尚未完成. 請等待安裝完成或經過驗證的復原處理.", "Hay otra instalación pendiente. Espere a que termine o a una recuperación autenticada.", "別のパッケージのインストールが保留中です。完了または認証済みの復旧をお待ちください。", "Eine andere Paketinstallation steht aus. Warten Sie auf Abschluss oder authentifizierte Wiederherstellung.", "Une autre installation est en attente. Attendez sa fin ou une récupération authentifiée.", "다른 패키지 설치가 대기 중입니다. 완료되거나 인증된 복구가 이루어질 때까지 기다리세요.") },
        new[] { "The running Node runtime does not support coordinated atomic installation and recovery.", Localized("The running Node runtime does not support coordinated atomic installation and recovery.", "当前运行的 Node 运行时不支持协调式原子安装与恢复.", "目前執行的 Node 執行階段不支援協調式不可分割安裝與復原.", "El entorno Node actual no admite instalación atómica coordinada ni recuperación.", "実行中の Node ランタイムは協調的なアトミックインストールと復旧に対応していません。", "Die laufende Node-Laufzeit unterstützt keine koordinierte atomare Installation und Wiederherstellung.", "Le runtime Node actuel ne prend pas en charge l’installation atomique coordonnée et la récupération.", "실행 중인 Node 런타임은 조정된 원자적 설치 및 복구를 지원하지 않습니다.") },
        new[] { "The running Node runtime does not support package utility bindings.", Localized("The running Node runtime does not support package utility bindings.", "当前运行的 Node 运行时不支持脚本包工具绑定.", "目前執行的 Node 執行階段不支援指令碼套件工具綁定.", "El entorno Node actual no admite vínculos de utilidades de paquetes.", "実行中の Node ランタイムはパッケージのユーティリティ関連付けに対応していません。", "Die laufende Node-Laufzeit unterstützt keine Paket-Werkzeugzuordnungen.", "Le runtime Node actuel ne prend pas en charge les associations d’utilitaires de paquets.", "실행 중인 Node 런타임은 패키지 유틸리티 바인딩을 지원하지 않습니다.") },
        new[] { "script data could not be compared with the receiving runtime. No installation is allowed.", Localized("script data could not be compared with the receiving runtime. No installation is allowed.", "无法与接收端运行时比较脚本数据. 已阻止安装.", "無法與接收端執行階段比較指令碼資料. 已阻止安裝.", "No se pudieron comparar los datos con el entorno receptor. Instalación bloqueada.", "受信側ランタイムとスクリプトデータを比較できません。インストールは許可されません。", "Skriptdaten konnten nicht mit der empfangenden Laufzeit verglichen werden. Installation gesperrt.", "Impossible de comparer les données avec le runtime destinataire. Installation bloquée.", "수신 런타임과 스크립트 데이터를 비교할 수 없습니다. 설치가 허용되지 않습니다.") }
      };
      foreach (var reason in reasons) blocker = blocker.Replace(reason[0], reason[1]);
      return blocker;
    }

    /// <summary>Lists every validated file and its installation effect without opening the source pane.</summary>
    private void AddInstallFiles(ScriptPackageInstallPreview preview) {
      buildingFileTree = true;
      try {
        FileTree.Items.Clear();
        InstallMapping.Text = Path.GetFileName(preview.PackagePath) + " → " + preview.DestinationRoot;
        FileCount.Text = string.Format(CultureInfo.CurrentCulture, I18n.T("({0} files)"), preview.Entries.Count(entry => entry.Kind != "data"));
        var directories = new Dictionary<string, TreeViewItem>(StringComparer.OrdinalIgnoreCase);
        var changed = new HashSet<string>(preview.ChangedFiles, StringComparer.OrdinalIgnoreCase);
        TreeViewItem first = null;
        foreach (var entry in preview.Entries.Where(item => item.Kind != "data").OrderBy(item => item.RelativePath, StringComparer.OrdinalIgnoreCase)) {
          var target = ScriptPackageService.Resolve(preview.DestinationRoot, entry.RelativePath, false);
          var parts = entry.RelativePath.Split('/');
          var targetFolders = new string[parts.Length - 1];
          var parentPath = Path.GetDirectoryName(target);
          for (var i = targetFolders.Length - 1; i >= 0; i--) { targetFolders[i] = parentPath; parentPath = Path.GetDirectoryName(parentPath); }
          ItemsControl parent = FileTree;
          var relative = "";
          for (var i = 0; i < parts.Length - 1; i++) {
            relative += (i == 0 ? "" : "/") + parts[i];
            if (!directories.TryGetValue(relative, out var directory)) {
              directory = InstallDirectory(parts[i], relative, targetFolders[i]);
              parent.Items.Add(directory); directories.Add(relative, directory);
            }
            parent = directory;
          }
          if (parts.Length == 1) {
            if (!directories.TryGetValue("", out var root)) {
              root = InstallDirectory(new DirectoryInfo(preview.DestinationRoot).Name, "", preview.DestinationRoot);
              FileTree.Items.Add(root); directories.Add("", root);
            }
            parent = root;
          }
          var fileHeader = TreeHeader(FileIcon(entry.RelativePath), parts.Last());
          fileHeader.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
          fileHeader.ColumnDefinitions[2].Width = new GridLength(0);
          var file = new TreeViewItem { Header = fileHeader, Tag = entry,
            ToolTip = entry.RelativePath + " → " + target + "\n" + entry.Length.ToString(CultureInfo.InvariantCulture) + " bytes\nSHA-256: " + entry.Sha256 };
          file.SetResourceReference(StyleProperty, "PackageTreeItemStyle");
          file.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, args) => { SelectInstallFile(file); args.Handled = true; }), true);
          if (changed.Contains(entry.RelativePath)) {
            var replace = new TextBlock { Text = I18n.T("Overwrite"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 6, 0) };
            replace.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarningBrush"); replace.SetResourceReference(TextBlock.FontSizeProperty, "UiFontSizeSmall");
            Grid.SetColumn(replace, 3); fileHeader.Children.Add(replace);
          }
          var previewButton = FormActions.IconButton(IconFont.visible, I18n.T("Script preview"), () => { file.IsSelected = true; SelectInstallFile(file); });
          Grid.SetColumn(previewButton, 4); fileHeader.Children.Add(previewButton);
          parent.Items.Add(file);
          if (first == null || entry.Kind == "script" && ((ScriptPackageEntry)first.Tag).Kind != "script") first = file;
        }
        if (first != null) { selectedFile = (ScriptPackageEntry)first.Tag; first.IsSelected = true; }
        if (preview.Data.Count > 0) {
          var data = new TreeViewItem { Header = DataHeading(), IsExpanded = true };
          data.SetResourceReference(StyleProperty, "PackageTreeItemStyle");
          foreach (var entry in preview.Data) {
            var label = DataLabel(entry) + " · " + DataStatus(entry.Status);
            var item = new TreeViewItem { Header = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap }, ToolTip = label };
            item.SetResourceReference(StyleProperty, "PackageTreeItemStyle"); data.Items.Add(item);
          }
          FileTree.Items.Add(data);
        }
      } finally { buildingFileTree = false; }
    }

    /// <summary>Builds an aligned folder or file header using the existing icon font.</summary>
    private static Grid TreeHeader(string icon, string name) {
      var header = new Grid();
      foreach (var width in new[] { GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
      var glyph = FormActions.IconGlyph(icon); glyph.Margin = new Thickness(0, 0, 8, 0); header.Children.Add(glyph);
      var title = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
      Grid.SetColumn(title, 1); header.Children.Add(title);
      return header;
    }

    /// <summary>Displays a destination relative to the root above the tree, retaining the full path as a tooltip.</summary>
    private static TreeViewItem InstallDirectory(string name, string relative, string target) {
      var header = TreeHeader(IconFont.directory, name);
      ((TextBlock)header.Children[1]).MaxWidth = 160;
      var mapping = new TextBlock { Text = "→ " + (relative.Length == 0 ? "." : ".\\" + relative.Replace('/', '\\')), ToolTip = target, TextTrimming = TextTrimming.CharacterEllipsis,
        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
      mapping.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush"); mapping.SetResourceReference(TextBlock.FontSizeProperty, "UiFontSizeSmall");
      Grid.SetColumn(mapping, 2); header.Children.Add(mapping);
      var directory = new TreeViewItem { Header = header, IsExpanded = true };
      directory.SetResourceReference(StyleProperty, "PackageTreeItemStyle");
      return directory;
    }

    /// <summary>Opens file previews without changing folder expansion or package choices.</summary>
    private void FileTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e) {
      if (!buildingFileTree && e.NewValue is TreeViewItem file && file.Tag is ScriptPackageEntry) SelectInstallFile(file);
    }

    /// <summary>Changes only the selected source and opens the independent preview pane.</summary>
    private void SelectInstallFile(TreeViewItem file) {
      if (!(file.Tag is ScriptPackageEntry entry)) return;
      selectedFile = entry; SourceHeading.Text = entry.RelativePath; SourceHeading.ToolTip = entry.RelativePath;
      if (PreviewSurface.Visibility != Visibility.Visible) ToggleInstallPreview();
      else if (!ReferenceEquals(displayedFile, entry)) ShowInstallSource();
    }

    /// <summary>Expands to the right while retaining the measured left layout and all review state.</summary>
    private void ToggleInstallPreview() {
      var visible = PreviewSurface.Visibility != Visibility.Visible;
      if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
      if (visible) {
        collapsedWidth = Width; collapsedLeft = Left;
        SideColumn.Width = new GridLength(SideColumn.ActualWidth);
      }
      PreviewSurface.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
      PreviewColumn.Width = visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
      if (!visible) { MinWidth = Math.Min(480, collapsedWidth); Width = collapsedWidth; Left = collapsedLeft; SideColumn.Width = new GridLength(1, GridUnitType.Star); }
      FitInstallWindow(visible);
      if (visible && !ReferenceEquals(displayedFile, selectedFile)) ShowInstallSource();
    }

    /// <summary>Applies Core-owned work-area fitting using measured physical pixels and current WPF DPI.</summary>
    private void FitInstallWindow(bool preview) {
      if (fittingWindow || WindowState != WindowState.Normal) return;
      fittingWindow = true;
      try {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var screen = System.Windows.Forms.Screen.FromHandle(hwnd);
        var area = screen.WorkingArea;
        var rect = new WindowApi.RECT(); WindowApi.GetWindowRect(hwnd, ref rect);
        var chromeWidth = WindowSurface.Margin.Left + WindowSurface.Margin.Right + BodyGrid.Margin.Left + BodyGrid.Margin.Right;
        var fit = CoreClient.Layout(new LayoutState {
          Operation = LayoutOperation.FitWindowPane,
          CurrentScreen = new LayoutRect { Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom },
          Own = new LayoutRect { Left = rect.Left, Top = rect.Top, Right = rect.Right, Bottom = rect.Bottom },
          WindowLeft = Left, WindowTop = Top, SystemScale = VisualTreeHelper.GetDpi(this).DpiScaleX,
          DesignWidth = preview ? collapsedWidth : Width, DesignHeight = Height, GridWidth = preview ? 600 : 0
        });
        collapsedWidth = fit.DesignWidth;
        MinWidth = Math.Min(preview ? collapsedWidth + 240 : 480, fit.ScaledWidth);
        MinHeight = Math.Min(540, fit.ScaledHeight);
        Width = fit.ScaledWidth; Height = fit.ScaledHeight; Left = fit.WindowLeft; Top = fit.WindowTop;
        SideColumn.Width = preview ? new GridLength(Math.Max(0, collapsedWidth - chromeWidth)) : new GridLength(1, GridUnitType.Star);
        PreviewColumn.Width = preview ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        screenDeviceName = screen.DeviceName;
      } finally { fittingWindow = false; }
    }

    /// <summary>Highlights the selected file asynchronously, retaining literal text if rendering is unavailable.</summary>
    private async void ShowInstallSource() {
      var entry = selectedFile;
      if (entry == null) return;
      displayedFile = entry;
      if (!installing && entry.Bytes == null) {
        SourcePreview.Document = new FlowDocument(); SourceLineNumbers.Text = "";
        try {
          var currentGraph = graph;
          var loaded = await System.Threading.Tasks.Task.Run(() => currentGraph.PreviewFile(entry.RelativePath));
          if (closed || !ReferenceEquals(selectedFile, entry)) return;
          entry.Bytes = loaded.Bytes; entry.Length = loaded.Length; entry.Sha256 = loaded.Sha256;
        } catch {
          if (!closed && ReferenceEquals(selectedFile, entry)) SourcePreview.Document = new FlowDocument(new Paragraph(new Run(ExportFailureText())));
          return;
        }
      }
      var text = InstallFileText(entry);
      SourceHeading.Text = entry.RelativePath; SourceHeading.ToolTip = entry.RelativePath;
      var font = (FontFamily)FindResource("CodeFontFamily");
      var size = SourcePreview.FontSize;
      var typeface = new Typeface(font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
      var pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
      var measured = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, size, Brushes.Black, pixelsPerDip);
      var width = Math.Max(1, measured.WidthIncludingTrailingWhitespace + 16);
      var document = new FlowDocument(new Paragraph(new Run(text)) { Margin = new Thickness(0) });
      FormatSourceDocument(document, width); SourcePreview.Document = document; SourcePreview.ScrollToHome();
      var count = text.Replace("\r\n", "\n").Replace('\r', '\n').Count(character => character == '\n') + 1;
      var numbers = string.Join("\n", Enumerable.Range(1, count).Select(line => line.ToString(CultureInfo.InvariantCulture)));
      SourceLineNumbers.Text = numbers; SourceLineNumbers.LineHeight = size * 1.5;
      SourceLineScroll.Width = new FormattedText(count.ToString(CultureInfo.InvariantCulture), CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, typeface, size, Brushes.Black, pixelsPerDip).WidthIncludingTrailingWhitespace + 18;
      SourceLineScroll.ScrollToHome();
      try {
        var xml = await System.Threading.Tasks.Task.Run(() => InstallFileMarkup(text, entry.RelativePath));
        if (closed || !ReferenceEquals(selectedFile, entry)) return;
        var highlighted = (FlowDocument)XamlReader.Parse(xml);
        var rendered = new TextRange(highlighted.ContentStart, highlighted.ContentEnd).Text.Replace("\r\n", "\n").TrimEnd('\n');
        if (rendered != text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n')) return;
        var vertical = SourcePreview.VerticalOffset; var horizontal = SourcePreview.HorizontalOffset;
        FormatSourceDocument(highlighted, width); SourcePreview.Document = highlighted;
        SourcePreview.ScrollToVerticalOffset(vertical); SourcePreview.ScrollToHorizontalOffset(horizontal);
      } catch {
        // Highlighting is optional; package contents always remain available as inert text.
      }
    }

    /// <summary>Keeps source and gutter on the same unwrapped code-font line grid.</summary>
    private void FormatSourceDocument(FlowDocument document, double width) {
      document.PagePadding = new Thickness(0); document.PageWidth = width;
      document.SetResourceReference(FlowDocument.FontFamilyProperty, "CodeFontFamily");
      document.SetResourceReference(FlowDocument.FontSizeProperty, "UiFontSizeNormal");
      document.LineHeight = SourcePreview.FontSize * 1.5; document.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
      foreach (var paragraph in document.Blocks.OfType<Paragraph>()) { paragraph.Margin = new Thickness(0); paragraph.Padding = new Thickness(0); }
    }

    /// <summary>Synchronizes the inert line-number gutter with the source's own scroll viewer.</summary>
    private void SourcePreview_ScrollChanged(object sender, ScrollChangedEventArgs e) {
      if (SourcePreview.ViewportHeight > 0) SourceLineScroll.Height = SourcePreview.ViewportHeight;
      SourceLineScroll.ScrollToVerticalOffset(e.VerticalOffset);
    }

    /// <summary>Uses the existing code highlighter while admitting only literal paragraphs and syntax spans.</summary>
    private static string InstallFileMarkup(string text, string path) {
      var language = "xx";
      switch (Path.GetExtension(path).ToLowerInvariant()) {
        case ".js": case ".mjs": case ".cjs": case ".json": language = "js"; break;
        case ".ts": language = "ts"; break;
        case ".py": language = "py"; break;
        case ".yaml": case ".yml": language = "yml"; break;
      }
      string marker;
      do { marker = "__fast_preview_" + System.Guid.NewGuid().ToString("N") + "__"; } while (text.Contains(marker));
      // The custom apostrophe fence has no escape syntax; protect source lines before parsing.
      var literal = Regex.Replace(text.Replace("\r\n", "\n").Replace('\r', '\n'), @"(?m)^([^\S\n]*')(?=[^\S\n]*$)", "$1" + marker);
      var result = CoreClient.Markdown(new MarkdownRequest {
        Operation = MarkdownOperation.Render, Text = "'" + language + "\n" + marker + ";" + literal + "\n'",
        FontSize = MarkdownRenderer.fontSize, MarginLeft = 0, ImagePrefix = "__md_" + System.Guid.NewGuid().ToString("N") + "_"
      });
      if (result.Images.Count != 0 || result.Formulas.Count != 0 || result.HasLoading) throw new InvalidDataException("Invalid source preview.");
      var xml = XDocument.Parse(result.DisplayText.Replace(marker + ";", "").Replace(marker, ""));
      XNamespace ns = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
      var table = xml.Descendants(ns + "Table").Single();
      var cells = table.Descendants(ns + "TableCell").ToArray();
      if (cells.Length != 2 || cells[1].Elements().Any(element => element.Name != ns + "Paragraph") ||
          cells[1].Descendants().Any(element => element.Name != ns + "Paragraph" && element.Name != ns + "Span" && element.Name != ns + "LineBreak"))
        throw new InvalidDataException("Invalid source preview.");
      xml.Root.ReplaceNodes(cells[1].Elements().ToArray());
      xml.Root.Attribute("PageWidth")?.Remove(); xml.Root.SetAttributeValue("PagePadding", "0");
      return xml.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Displays bounded UTF-8 source as inert text; binary resources are never rendered or executed.</summary>
    private static string InstallFileText(ScriptPackageEntry entry) {
      var unavailable = Localized("Binary file or invalid UTF-8. Content is not rendered.", "二进制文件或非 UTF-8 文本, 不显示内容.", "二進位檔案或非 UTF-8 文字, 不顯示內容.", "Archivo binario o UTF-8 no válido. No se muestra el contenido.", "バイナリファイルまたは無効な UTF-8 のため、内容を表示しません。", "Binärdatei oder ungültiges UTF-8. Der Inhalt wird nicht angezeigt.", "Fichier binaire ou UTF-8 non valide. Le contenu n’est pas affiché.", "바이너리 파일이거나 올바른 UTF-8이 아닙니다. 내용을 표시하지 않습니다.");
      var extension = Path.GetExtension(entry.RelativePath);
      if (new[] { ".png", ".jpg", ".jpeg", ".gif", ".webp" }.Contains(extension, StringComparer.OrdinalIgnoreCase)) return unavailable;
      string text;
      try { text = ScriptPackageService.DecodeText(entry.Bytes); }
      catch (DecoderFallbackException) { return unavailable; }
      if (text.IndexOf('\0') >= 0) return unavailable;
      const int limit = 262144;
      if (text.Length <= limit) return text;
      var length = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
      return text.Substring(0, length) + "\n\n" + Localized("Preview truncated. The package uses the complete file.", "预览内容已截断. 脚本包使用完整文件.", "預覽內容已截斷. 指令碼套件使用完整檔案.", "Vista previa truncada. El paquete usa el archivo completo.", "プレビューは省略されています。パッケージには完全なファイルを使用します。", "Vorschau gekürzt. Das Paket verwendet die vollständige Datei.", "Aperçu tronqué. Le paquet utilise le fichier complet.", "미리 보기가 잘렸습니다. 패키지에는 전체 파일이 사용됩니다.");
    }

    /// <summary>Describes a SQLite script-data record without exposing its value.</summary>
    private static string DataLabel(ScriptPackageDataEntry entry) {
      return FeatureIdentity.ToBase62(entry.ScriptId) + " · " + entry.Name + " · " + entry.Type + " · " + entry.Length.ToString(CultureInfo.InvariantCulture) + " bytes";
    }

    /// <summary>Labels the list of SQLite script-data records.</summary>
    private static string DataHeading() => Localized("Script data", "脚本数据", "指令碼資料", "Datos del script", "スクリプトデータ", "Skriptdaten", "Données de script", "스크립트 데이터");

    /// <summary>Explains that selected records will be shared with the recipient.</summary>
    private static string DataDisclosure() => Localized(
      "Selected local script data will be included in the package and readable by its recipient. Select only data you intend to share.",
      "选中的本地脚本数据将包含在脚本包中, 接收者可以读取. 请只选择打算分享的数据.",
      "選取的本機指令碼資料將包含在腳本包中, 接收者可以讀取. 請只選擇打算分享的資料.",
      "Los datos locales seleccionados del script se incluirán en el paquete y su destinatario podrá leerlos. Seleccione solo los datos que desee compartir.",
      "選択したローカルスクリプトデータはパッケージに含まれ、受信者が読むことができます。共有するデータだけを選択してください。",
      "Ausgewählte lokale Skriptdaten werden im Paket enthalten und für Empfänger lesbar sein. Wählen Sie nur Daten aus, die Sie teilen möchten.",
      "Les données locales de script sélectionnées seront incluses dans le paquet et lisibles par son destinataire. Sélectionnez uniquement les données à partager.", "선택한 로컬 스크립트 데이터가 패키지에 포함되며 받는 사람이 읽을 수 있습니다. 공유하려는 데이터만 선택하세요.");

    /// <summary>Translates the installation effect of a SQLite script-data record.</summary>
    private static string DataStatus(string status) {
      if (status == "added") return Localized("New", "新增", "新增", "Nuevo", "新規", "Neu", "Nouveau", "새 항목");
      if (status == "unchanged") return Localized("Unchanged", "相同", "相同", "Sin cambios", "変更なし", "Unverändert", "Inchangé", "변경 없음");
      return Localized("Conflict (kept unless replaced)", "冲突 (默认保留)", "衝突 (預設保留)", "Conflicto (se conserva por defecto)", "競合 (既定では保持)", "Konflikt (standardmäßig beibehalten)", "Conflit (conservé par défaut)", "충돌 (교체하지 않으면 유지)");
    }

    /// <summary>Lets the parent checkbox handle clicks on its wrapped label.</summary>
    private static TextBlock WrappedText(string text) {
      return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsHitTestVisible = false };
    }

    private static string Localized(string en, string zhCn, string zhTw, string es, string ja, string de, string fr, string ko) =>
      I18n.TLong(new Dictionary<string, string> { ["ko"] = ko, ["en"] = en, ["zh-CN"] = zhCn, ["zh-TW"] = zhTw, ["es"] = es, ["ja"] = ja, ["de"] = de, ["fr"] = fr });

    private static string IssueHeadingText() => Localized(
      "Detected issues: file, line, category and suggested fix",
      "检测结果：文件、行号、类别和修改建议",
      "檢測結果：檔案、行號、類別和修改建議",
      "Problemas detectados: archivo, línea, categoría y solución sugerida",
      "検出結果：ファイル、行、種類、修正案",
      "Erkannte Probleme: Datei, Zeile, Kategorie und Lösungsvorschlag",
      "Problèmes détectés : fichier, ligne, catégorie et correction suggérée", "발견된 문제: 파일, 줄, 분류 및 권장 수정 방법");

    private static IEnumerable<string> DescribeIssues(ScriptPackageExportPreview preview) {
      const int limit = 500;
      foreach (var issue in preview.Issues.Take(limit)) yield return ScriptPackageService.DescribeIssue(issue);
      if (preview.Issues.Count > limit) yield return string.Format(CultureInfo.CurrentCulture, Localized(
        "Showing the first {0} of {1} issues. Review all included files; fixing these issues and previewing again may reveal more.",
        "共 {1} 项问题，当前显示前 {0} 项。请审核所有包含的文件；修复后重新预览，可查看其余问题。",
        "共 {1} 項問題，目前顯示前 {0} 項。請審核所有包含的檔案；修復後重新預覽，可查看其餘問題。",
        "Se muestran los primeros {0} de {1} problemas. Revise todos los archivos incluidos; al corregirlos y repetir la vista previa pueden aparecer más.",
        "全 {1} 件のうち最初の {0} 件を表示しています。すべての対象ファイルを確認してください。修正して再度プレビューすると、残りの問題が表示される場合があります。",
        "Die ersten {0} von {1} Problemen werden angezeigt. Prüfen Sie alle enthaltenen Dateien. Nach Korrekturen und einer neuen Vorschau können weitere Probleme erscheinen.",
        "Les {0} premiers problèmes sur {1} sont affichés. Vérifiez tous les fichiers inclus. Après correction et un nouvel aperçu, d’autres problèmes peuvent apparaître.", "전체 {1}개 문제 중 처음 {0}개를 표시합니다. 포함된 모든 파일을 검토하세요. 이 문제를 수정한 후 다시 미리 보기를 실행하면 추가 문제가 발견될 수 있습니다."), limit, preview.Issues.Count);
    }

    private static string SensitiveReviewText() => Localized(
      "Possible passwords or other private data were found. Use the file, line and suggested fix to review them. Prefer removing hard-coded sensitive values from the source and supplying them through configuration or the credential vault. Save your changes and preview again, or explicitly choose to export this source as-is.",
      "检测到可能的密码或其他私密数据。请根据文件、行号和修改建议检查。建议从源码中移除写死的敏感值，改用配置项或凭据保险库提供，保存修改后重新预览；也可以明确勾选，允许按原样导出这些源码。",
      "檢測到可能的密碼或其他私密資料。請依檔案、行號和修改建議檢查。建議從原始碼中移除寫死的敏感值，改用設定項或憑證保險庫提供，儲存修改後重新預覽；也可以明確勾選，允許按原樣匯出這些原始碼。",
      "Se han detectado posibles contraseñas u otros datos privados. Revise el archivo, la línea y la solución sugerida. Se recomienda quitar los valores sensibles del código y proporcionarlos mediante la configuración o la bóveda de credenciales. Guarde los cambios y repita la vista previa, o autorice explícitamente exportar este código tal cual.",
      "パスワードなどの非公開データの可能性がある内容が見つかりました。ファイル、行、修正案を確認してください。機密値をソースに直接記述せず、設定や認証情報の保管庫から取得する方法を推奨します。変更を保存して再度プレビューするか、チェックボックスでこのソースをそのままエクスポートすることを明示的に許可してください。",
      "Mögliche Passwörter oder andere private Daten wurden gefunden. Prüfen Sie Datei, Zeile und Lösungsvorschlag. Entfernen Sie möglichst fest codierte vertrauliche Werte aus dem Quelltext und verwenden Sie Konfiguration oder Zugangsdaten-Tresor. Speichern Sie Änderungen und öffnen Sie die Vorschau erneut, oder erlauben Sie ausdrücklich den unveränderten Export.",
      "Des mots de passe ou d’autres données privées ont peut-être été détectés. Vérifiez le fichier, la ligne et la correction suggérée. Il est préférable de retirer les valeurs sensibles du code et de les fournir par la configuration ou le coffre d’identifiants. Enregistrez les modifications puis relancez l’aperçu, ou autorisez explicitement l’exportation de ce code tel quel.", "비밀번호 또는 기타 개인 데이터로 추정되는 값이 발견되었습니다. 파일, 줄 및 권장 수정 방법을 참고하여 검토하세요. 소스에 하드코딩된 민감한 값을 제거하고 구성 또는 자격 증명 보관함을 통해 제공하는 것이 좋습니다. 변경 사항을 저장한 후 다시 미리 보기를 실행하거나, 이 소스를 그대로 내보내도록 명시적으로 선택하세요.");

    private static string SensitiveDisclosureText() => Localized(
      "Exporting these files includes their original contents. Anyone receiving the package can read sensitive values in that source. Personal configuration overrides, stored vault secrets and authorization records are not included in this export.",
      "导出这些文件会包含其原始内容。收到脚本包的人可以读取源码中的敏感值。个人配置覆盖值、保险库中保存的秘密和授权记录不包含在本次导出中。",
      "匯出這些檔案會包含其原始內容。收到腳本包的人可以讀取原始碼中的敏感值。個人設定覆寫值、保險庫中儲存的秘密和授權記錄不包含在本次匯出中。",
      "La exportación incluye el contenido original de estos archivos. Quien reciba el paquete podrá leer los valores sensibles del código. Las personalizaciones de configuración, los secretos almacenados en la bóveda y los registros de autorización no se incluyen en esta exportación.",
      "これらのファイルは元の内容のままエクスポートされます。パッケージの受信者は、ソース内の機密値を読むことができます。個人用の設定上書き値、保管庫に保存された秘密情報、認可記録は今回のエクスポートに含まれません。",
      "Der Export enthält den ursprünglichen Dateiinhalt. Wer das Paket erhält, kann vertrauliche Werte im Quelltext lesen. Persönliche Konfigurationsüberschreibungen, gespeicherte Tresorgeheimnisse und Autorisierungsdaten sind in diesem Export nicht enthalten.",
      "L’exportation inclut le contenu original de ces fichiers. Toute personne recevant le paquet peut lire les valeurs sensibles du code. Les personnalisations de configuration, les secrets conservés dans le coffre et les données d’autorisation ne sont pas inclus dans cet export.", "이 파일을 내보내면 원래 내용이 포함됩니다. 패키지를 받는 누구나 해당 소스의 민감한 값을 읽을 수 있습니다. 개인 구성 재정의 값, 보관함에 저장된 비밀 정보 및 인증 기록은 이번 내보내기에 포함되지 않습니다.");

    /// <summary>Labels the explicit export action only when this source contains sensitive findings.</summary>
    private static string SensitiveExportActionText() {
      return Localized("Export including sensitive source", "仍然导出敏感源码", "仍然匯出敏感原始碼", "Exportar código sensible", "機密情報を含むソースをエクスポート", "Vertraulichen Quelltext exportieren", "Exporter le code sensible", "민감한 정보가 포함된 소스 내보내기");
    }

    /// <summary>Discloses the actual source finding without a separate confirmation checkbox.</summary>
    private static string SensitiveExportText() {
      return Localized("Possible private values were found in source. Recipients can read them.", "源码中检测到可能的私密值, 接收者可以读取.", "原始碼中偵測到可能的私密值, 接收者可以讀取.", "Se han detectado posibles valores privados en el código. Los destinatarios podrán leerlos.", "ソースに非公開の値が含まれる可能性があります。受信者はその値を読めます。", "Im Quelltext wurden möglicherweise private Werte gefunden. Empfänger können sie lesen.", "Le code contient peut-être des valeurs privées. Les destinataires pourront les lire.", "소스에서 개인 정보로 추정되는 값이 발견되었습니다. 받는 사람이 해당 값을 읽을 수 있습니다.");
    }

    private static string SensitiveConsentText() => Localized(
      "I understand that recipients can read sensitive values in these files, and I explicitly allow exporting this reviewed source as-is.",
      "我了解接收者可以读取这些文件中的敏感值，并明确同意按原样导出本次已审核的源码。",
      "我了解接收者可以讀取這些檔案中的敏感值，並明確同意按原樣匯出本次已審核的原始碼。",
      "Entiendo que los destinatarios podrán leer los valores sensibles de estos archivos y autorizo explícitamente exportar este código revisado tal cual.",
      "受信者がこれらのファイル内の機密値を読めることを理解し、今回確認したソースをそのままエクスポートすることを明示的に許可します。",
      "Ich verstehe, dass Empfänger vertrauliche Werte in diesen Dateien lesen können, und erlaube ausdrücklich, diesen geprüften Quelltext unverändert zu exportieren.",
      "Je comprends que les destinataires peuvent lire les valeurs sensibles de ces fichiers et j’autorise explicitement l’exportation de ce code vérifié tel quel.", "받는 사람이 이 파일의 민감한 값을 읽을 수 있음을 이해하며, 검토한 소스를 그대로 내보내는 데 명시적으로 동의합니다.");

    private static string PreviewFreshnessText() => Localized(
      "The static scan may not find every private value. Review all included files. After editing files outside this window, preview again; saving checks the previewed files for changes.",
      "静态扫描不保证找出所有私密值，请审核所有包含的文件。在此窗口外编辑文件后，请重新预览；保存脚本包前会检查已预览的文件是否发生变化。",
      "靜態掃描不保證找出所有私密值，請審核所有包含的檔案。在此視窗外編輯檔案後，請重新預覽；儲存腳本包前會檢查已預覽的檔案是否發生變化。",
      "El análisis estático puede no detectar todos los valores privados. Revise todos los archivos incluidos. Si los edita fuera de esta ventana, repita la vista previa; al guardar se comprueba si han cambiado.",
      "静的スキャンですべての非公開の値を検出できるとは限りません。対象ファイルをすべて確認してください。この画面の外で編集した場合は、再度プレビューしてください。保存時にはプレビュー済みのファイルの変更を確認します。",
      "Die statische Prüfung findet möglicherweise nicht alle privaten Werte. Prüfen Sie alle enthaltenen Dateien. Nach Änderungen außerhalb dieses Fensters ist eine neue Vorschau nötig. Beim Speichern werden die angezeigten Dateien auf Änderungen geprüft.",
      "L’analyse statique peut ne pas détecter toutes les valeurs privées. Vérifiez tous les fichiers inclus. Après une modification hors de cette fenêtre, relancez l’aperçu. L’enregistrement vérifie si les fichiers examinés ont changé.", "정적 검사로 모든 개인 정보를 찾지 못할 수 있습니다. 포함된 모든 파일을 검토하세요. 이 창 밖에서 파일을 편집한 후에는 다시 미리 보기를 실행하세요. 저장 시 미리 본 파일의 변경 여부를 확인합니다.");

    private static string BlockingReviewText() => Localized(
      "Resolve the file or dependency issues before exporting.",
      "请先解决文件或依赖问题, 再导出.",
      "請先解決檔案或依賴問題, 再匯出.",
      "Resuelva los problemas de archivos o dependencias antes de exportar.",
      "エクスポートする前にファイルまたは依存関係の問題を解決してください。",
      "Beheben Sie vor dem Export die Datei- oder Abhängigkeitsprobleme.",
      "Résolvez les problèmes de fichiers ou de dépendances avant l’exportation.", "내보내기 전에 파일 또는 종속성 문제를 해결하세요.");

    private static string ExportFailureText() => Localized(
      "Could not prepare the package. Check the files and reopen this window to retry.",
      "无法准备脚本包. 请检查文件, 重新打开打包窗口后再试.",
      "無法準備指令碼套件. 請檢查檔案, 重新開啟打包視窗後再試.",
      "No se pudo preparar el paquete. Revise los archivos y vuelva a abrir esta ventana.",
      "パッケージを準備できませんでした。ファイルを確認して、このウィンドウを開き直してください。",
      "Das Paket konnte nicht vorbereitet werden. Prüfen Sie die Dateien und öffnen Sie dieses Fenster erneut.",
      "Impossible de préparer le paquet. Vérifiez les fichiers puis rouvrez cette fenêtre.", "패키지를 준비하지 못했습니다. 파일을 확인하고 이 창을 다시 열어 시도하세요.");

    private void RefreshCommit() {
      if (commit == null) return;
      reviewed.IsEnabled = !busy && !previewWorking;
      if (installing) {
        FileTree.IsEnabled = !busy; overwrite.IsEnabled = !busy; overwriteData.IsEnabled = !busy;
        OverwriteGroup.Visibility = installPreview != null && installPreview.Conflicts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        overwriteData.Visibility = installPreview != null && installPreview.Data.Any(entry => entry.Status == "conflict") ? Visibility.Visible : Visibility.Collapsed;
      }
      if (!installing) {
        FileTree.IsEnabled = !busy; search.IsEnabled = !busy;
        exportData.IsEnabled = !busy && !previewWorking;
        ExportDataChoices.IsEnabled = !busy && !previewWorking;
        var sensitive = exportPreview != null && ScriptPackageService.HasSensitiveIssues(exportPreview);
        commit.Content = IconFont.exportIcon + " " + (sensitive ? SensitiveExportActionText() : I18n.T("Save"));
      }
      commit.IsEnabled = installationCompleted ? !busy : CanCommit();
    }

    /// <summary>Checks current consent and validated preview state independently of button appearance.</summary>
    private bool CanCommit() {
      return !busy && !previewWorking && !installationCompleted && (installing
        ? reviewed.IsChecked == true && installPreview != null && installPreview.Blockers.Count == 0 && (installPreview.Conflicts.Count == 0 || overwrite?.IsChecked == true)
        : exportPreview != null && !ScriptPackageService.HasBlockingReview(exportPreview));
    }

    private async void Commit() {
      if (installationCompleted) { if (!busy) Close(); return; }
      if (!CanCommit()) return;
      string outputToReveal = null;
      busy = true; RefreshCommit();
      try {
        if (installing) {
          var preview = installPreview; var confirmed = overwrite?.IsChecked == true; var replaceData = overwriteData.IsChecked == true;
          var result = await System.Threading.Tasks.Task.Run(() => ScriptPackageInstaller.InstallData(preview, confirmed, replaceData));
          CompleteInstallation(result);
        } else {
          var preview = exportPreview;
          assertAuthorized?.Invoke();
          // This click uses a separately labelled action for actual sensitive findings, bound to this snapshot only.
          var consent = ScriptPackageService.HasSensitiveIssues(preview) ? ScriptPackageService.CreateSensitiveConsent(preview) : null;
          var picker = new SaveFileDialog { Title = I18n.T("Save .fast package"), Filter = "FastGoTo script package (*.fast)|*.fast",
            AddExtension = true, DefaultExt = ".fast", FileName = ScriptPackageService.DefaultPackageFileName(preview.Scripts.Count == 1 ? preview.Scripts[0].RelativePath : null), OverwritePrompt = !closeAfterSave };
          if (picker.ShowDialog(this) != true) return;
          assertAuthorized?.Invoke();
          if (!ReferenceEquals(preview, exportPreview) || ScriptPackageService.HasBlockingReview(preview)) { InvalidatePreview(); return; }
          var output = closeAfterSave ? ScriptPackageService.AvailableOutputPath(picker.FileName) : picker.FileName;
          await System.Threading.Tasks.Task.Run(() => { assertAuthorized?.Invoke(); ScriptPackageService.WritePackage(preview, output, true, sensitiveConsent: consent); });
          exportPreview = null;
          status.Text = "";
          savedPath = outputToReveal = output;
        }
      } catch (Exception error) {
        if (installing) {
          installPreview = null; reviewed.IsChecked = false; overwrite.IsChecked = false;
          status.Text = error.Message + "\n" + I18n.T("Close and reopen the package to review the current files before retrying.");
        }
        else { InvalidatePreview(); status.Text = ExportFailureText(); }
      } finally { busy = false; RefreshCommit(); }
      if (outputToReveal == null) return;
      if (closeAfterSave) Close();
      await RevealSavedPackage(outputToReveal);
    }

    /// <summary>Opens Explorer at the saved package and shows its path if Explorer cannot be started.</summary>
    private async System.Threading.Tasks.Task RevealSavedPackage(string output) {
      try {
        await System.Threading.Tasks.Task.Run(() => InputKeys.RevealInExplorer(output));
      } catch (Exception error) when (error is System.ComponentModel.Win32Exception || error is IOException ||
                                      error is ArgumentException || error is UnauthorizedAccessException) {
        var message = I18n.T("Package saved:") + " " + output;
        if (closeAfterSave) MessageBox.Show(message, Title);
        else status.Text = message;
      }
    }

    /// <summary>Ends the install flow after the installer returns, preserving warnings and the accepted confirmations.</summary>
    private void CompleteInstallation(string result) {
      installationCompleted = true; installPreview = null;
      Confirmations.Visibility = Visibility.Collapsed; CancelAction.Visibility = Visibility.Collapsed;
      commit.Content = I18n.T("Close");
      var success = result == "Package installed and reloaded." || result == "Package contents already match the destination. No files were changed.";
      var brush = success ? "NotificationSuccessBrush" : "StatusWarningBrush";
      CompletionBackground.SetResourceReference(Border.BackgroundProperty, brush); CompletionBackground.Visibility = Visibility.Visible;
      status.SetResourceReference(ForegroundProperty, brush); status.Margin = new Thickness(12, 10, 12, 10);
      status.Text = string.Join("\n", result.Split('\n').Select(line => I18n.T(line)));
    }
  }
}
