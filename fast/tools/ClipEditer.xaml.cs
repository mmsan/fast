using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Threading;
using Screen = System.Windows.Forms.Screen;
using fast.loader;
using fast.utils;
using DataFormats = System.Windows.DataFormats;
using Keyboard = System.Windows.Input.Keyboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace fast.tools {
  /// <summary>
  /// Named clipboard editor with the note editor's width and the existing fixed-window scale.
  /// </summary>
  public partial class ClipEditer : Window {


    private static ClipEditer newEditor;

    public static void OpenNew(string title = "", string text = "") {
      if (newEditor != null &&
          ((string.IsNullOrEmpty(title) && string.IsNullOrEmpty(text)) ||
           (!newEditor.contentEdited && string.Equals(newEditor.TitleNote.Text, title, StringComparison.Ordinal) &&
            string.Equals(newEditor.oldContent, text, StringComparison.Ordinal)))) {
        if (newEditor.WindowState == WindowState.Minimized) newEditor.WindowState = WindowState.Normal;
        newEditor.Show();
        newEditor.Activate();
        F.bringToFrontOnce(newEditor);
        return;
      }
      var editor = new ClipEditer(title, text);
      newEditor = editor;
      editor.Closed += (sender, args) => {
        if (ReferenceEquals(newEditor, editor)) newEditor = null;
      };
      editor.Show();
    }

    private readonly Screen targetScreen;
    private bool loadingValue;
    private bool contentEdited;

    public ClipEditer() : this("", "") { }

    public ClipEditer(string title, string text = "") {
      loadingValue = true;
      InitializeComponent();
      DataObject.AddPastingHandler(ContentText, ContentText_OnPaste);
      var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      targetScreen = Screen.FromHandle(targetHwnd);
      var size = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.FixedWindowScale,
        Ratio = MainWindow.ratio, SystemScale = MonitorDpiHelper.GetEffectiveScaleForScreen(targetScreen),
        DesignWidth = 1040, DesignHeight = 310
      });
      SizeToContent = SizeToContent.Manual;
      MinWidth = MaxWidth = Width = size.ScaledWidth;
      MinHeight = MaxHeight = Height = size.ScaledHeight;
      Delete.Text = IconFont.delete;
      Loaded += NoteEditer_Loaded;
      SetContent(title, text);
      MouseLeftButtonDown += delegate {
        try { DragMove(); } catch (InvalidOperationException) { }
      };
    }

    private void NoteEditer_Loaded(object sender, RoutedEventArgs e) {
      Visibility = Visibility.Hidden;
      F.toMidOfScreen(this, targetScreen);
      Dispatcher.BeginInvoke(new Action(() => {
        F.toMidOfScreen(this, targetScreen);
        Visibility = Visibility.Visible;
        Activate();
        if (cmd == null) {
          TitleNote.Focus();
          TitleNote.Select(TitleNote.Text.Length, 0);
        } else {
          ContentText.Focus();
          ContentText.CaretPosition = ContentText.Document.ContentEnd;
        }
      }), DispatcherPriority.ApplicationIdle);
    }

    private void Title_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      InitSize();
    }
    private void NoteEditer_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      InitSize();
    }

    private void InitSize() {

      ContentControl.MaxHeight = MainBorder.MaxHeight - TitleNote.ActualHeight - TitleNote.Margin.Top -
                                 ContentText.Margin.Bottom;
      ContentControl.MaxWidth = MainBorder.Width - ContentControl.Margin.Left - ContentControl.Margin.Right;

      //      ContentText.MaxWidth = ContentControl.MaxWidth;
      if (ContentControl.MaxHeight > App.mainWindow.CurrentScreenHight - 36) {
        ContentControl.MaxHeight = App.mainWindow.CurrentScreenHight - 36;
      }


    }


    private void Button_Click(object sender, RoutedEventArgs e) {
      this.Close();
    }

    private string oldContent = "";
    private CmdBean cmd;

    public void SetValue(CmdBean cmdBean, string value) {
      cmd = cmdBean;
      SetContent(fast.loader.Clip.GetTitle(cmdBean), value);
    }

    // The unchanged value is retained byte-for-byte, including legacy rich/image payloads.
    private void SetContent(string title, string text) {
      loadingValue = true;
      try {
        TitleNote.Text = title ?? "";
        oldContent = text ?? "";
        if (oldContent.StartsWith(F.ImageStreamStarts, StringComparison.Ordinal)) {
          var range = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd);
          using (var stream = new MemoryStream(Convert.FromBase64String(oldContent.Substring(F.ImageStreamStarts.Length))))
            range.Load(stream, DataFormats.XamlPackage);
        } else if (oldContent.StartsWith("<FlowDocument", StringComparison.Ordinal)) {
          ContentText.Document = XamlReader.Parse(oldContent) as FlowDocument;
        } else {
          // Keep user newlines inside the paragraph, separate from WPF's final terminator.
          ContentText.Document = new FlowDocument(new Paragraph(new Run(oldContent)));
        }
        ContentText.Document.PagePadding = new Thickness(0);
        var displayRange = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd);
        displayRange.ApplyPropertyValue(TextElement.FontFamilyProperty, ContentText.FontFamily);
        displayRange.ApplyPropertyValue(TextElement.FontSizeProperty, ContentText.FontSize);
      } catch (Exception e) {
        // Never replace an unreadable legacy value with an empty document.
        ContentText.IsReadOnly = true;
        Log.Error(e, "Clipboard value could not be displayed; the original value is retained.");
      } finally {
        contentEdited = false;
        loadingValue = false;
      }
    }

    private bool Save_() {
      var key = Note.NormalizeTitle(TitleNote.Text, out var titleChanged);
      if (titleChanged) TitleNote.Text = Note.DisplayTitle(key);
      if (string.IsNullOrWhiteSpace(key)) {
        ShowSaveError();
        TitleNote.Focus();
        return true;
      }

      var value = oldContent;
      if (contentEdited) {
        var range = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd);
        var xml = XamlWriter.Save(ContentText.Document);
        if (Regex.IsMatch(xml, @"<Image\b")) {
          using (var stream = new MemoryStream()) {
            range.Save(stream, DataFormats.XamlPackage);
            value = F.ImageStreamStarts + Convert.ToBase64String(stream.ToArray());
          }
        } else {
          value = range.Text;
          // WPF appends one paragraph terminator; preserve intentional whitespace/newlines.
          if (value.EndsWith("\r\n", StringComparison.Ordinal)) value = value.Substring(0, value.Length - 2);
        }
      }
      if (!fast.loader.Clip.Save(cmd, TitleNote.Text, value, oldContent)) {
        ShowSaveError();
        return true;
      }
      return false;
    }

    private void ShowSaveError() {
      F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> {
        ["en"] = "Could not save. Use a nonempty, unique title and reopen the command if its file changed.",
        ["zh-CN"] = "保存失败：请填写不重复的标题；文件若已改变，请重新打开后编辑。",
        ["zh-TW"] = "儲存失敗：請填寫不重複的標題；檔案若已變更，請重新開啟後編輯。",
        ["ko"] = "저장할 수 없습니다. 비어 있지 않은 고유한 제목을 사용하고 파일이 바뀌었다면 다시 여세요.",
        ["ja"] = "保存できません。空でない一意のタイトルを入力し、ファイルが変更された場合は開き直してください。",
        ["es"] = "No se pudo guardar. Usa un título único y no vacío; si el archivo cambió, vuelve a abrirlo.",
        ["de"] = "Speichern fehlgeschlagen. Verwenden Sie einen eindeutigen Titel und öffnen Sie geänderte Dateien erneut.",
        ["fr"] = "Enregistrement impossible. Utilisez un titre unique non vide et rouvrez le fichier s’il a changé."
      }));
    }

    private void NoteEditer_OnKeyDown(object sender, KeyEventArgs e) {
      if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.S) {
        e.Handled = true;
        if (!Save_()) Close();
      } else if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) ==
                 (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Delete) {
        e.Handled = true;
        if (cmd == null) { Close(); return; }
        if (fast.loader.Clip.Delete(cmd, oldContent)) Close();
        else ShowSaveError();
      } else if (e.Key == Key.Escape) {
        e.Handled = true;
        Close();
      }
    }

    private void NoteEditer_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      if (!isMouseDoubleClickOnMsg) {
        Close();
      }
      isMouseDoubleClickOnMsg = false;
    }

    private bool isMouseDoubleClickOnMsg;


    private void Title_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      isMouseDoubleClickOnMsg = true;
    }

    private void ContentText_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      isMouseDoubleClickOnMsg = true;
    }

    private void ContentText_OnTextChanged(object sender, TextChangedEventArgs e) {
      if (!loadingValue) contentEdited = true;
    }

    private void ContentText_OnPaste(object sender, DataObjectPastingEventArgs e) {
      // Like the link editor, text pastes inherit the application's font and size.
      if (e.SourceDataObject.GetDataPresent(DataFormats.UnicodeText)) e.FormatToApply = DataFormats.UnicodeText;
    }
  }
}
