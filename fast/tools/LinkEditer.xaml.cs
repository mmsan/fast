using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Emgu.CV.Rapid;
using fast.loader;
using fast.utils;
using ServiceStack.Common;
using ServiceStack.Text;
using DataFormats = System.Windows.DataFormats;
using Keyboard = System.Windows.Input.Keyboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using RichTextBox = System.Windows.Controls.RichTextBox;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast.tools {
  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class LinkEditer : Window {
    private readonly Screen targetScreen;

    public LinkEditer(string title = "", string text = "") {
      InitializeComponent();
      var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      targetScreen = Screen.FromHandle(targetHwnd);
      var size = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.FixedWindowScale,
        Ratio = MainWindow.ratio, SystemScale = MonitorDpiHelper.GetEffectiveScaleForScreen(targetScreen),
        DesignWidth = 850, DesignHeight = 310
      });
      SizeToContent = SizeToContent.Manual;
      MinWidth = MaxWidth = Width = size.ScaledWidth;
      MinHeight = MaxHeight = Height = size.ScaledHeight;

      Loaded += Loaded_;


      oldKey = Note.NormalizeTitle(title, out _);
      TitleNote.Text = Note.DisplayTitle(oldKey);
      ContentText.Text = text;
      Delete.Text = IconFont.delete;

      MouseLeftButtonDown += delegate {
        try {
          DragMove();
        } catch (Exception) {
        }
      };

      Runner.aThread = () => { toTop(); };
    }


    private void Loaded_(object sender, RoutedEventArgs e) {
      Visibility=Visibility.Hidden;

      if (ContentControl.ActualHeight > 800) {
        ContentControl.Height = 800;
        UpdateLayout();
      }
      F.toMidOfScreen(this, targetScreen);
      Dispatcher.BeginInvoke(new Action(() => { toMid(); }), DispatcherPriority.ApplicationIdle);
    }


    void toMid() {
      F.RunUI(() => {
        F.toMidOfScreen(this, targetScreen);
        Visibility=Visibility.Visible;
        TitleNote.Focus();
        TitleNote.Select(TitleNote.Text.Length, 0);
      });
    }

    private void Title_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      InitSize();
    }

    private void NoteEditer_OnSizeChanged(object sender, SizeChangedEventArgs e) {
      InitSize();

      if (Top + ActualHeight + 50 > App.mainWindow.CurrentScreenTop + App.mainWindow.CurrentScreenHight)
        Runner.ThreadUI(this, () => {
          Top = App.mainWindow.CurrentScreenTop;
          Loaded_(null, null);
        });
    }


    private void InitSize() {
      ContentControl.MaxHeight = MainBorder.MaxHeight - TitleNote.ActualHeight - TitleNote.Margin.Top -
                                 ContentText.Margin.Bottom;
      ContentControl.MaxWidth = MainBorder.MaxHeight - ContentControl.Margin.Left - ContentControl.Margin.Right;
      if (ContentControl.MaxWidth > 900) {
        ContentControl.MaxWidth = 900;
      }

      //      ContentText.MaxWidth = ContentControl.MaxWidth;
      if (ContentControl.MaxHeight > App.mainWindow.CurrentScreenHight - 36)
        ContentControl.MaxHeight = App.mainWindow.CurrentScreenHight - 36;
    }


    private void Button_Click(object sender, RoutedEventArgs e) {
      Close();
    }

    private string oldKey = "";

    private CmdBean cmd = null;


    private void Save() {
      Runner.ThreadUI(this, () => { Save_(); });
    }

    private bool Save_() {
      var title = Note.NormalizeTitle(TitleNote.Text, out var titleChanged);
      if (titleChanged) TitleNote.Text = Note.DisplayTitle(title);

      return Save_(title, ContentText.Text);
    }


    /// <summary>
    /// 保存成功关闭窗口  否则不关闭
    /// </summary>
    /// <param name="key"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    private bool Save_(string key, string value) {
      if (key.IsNullOrEmpty()) {
        F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "제목은 비워 둘 수 없습니다",
          ["en"] = "The title cannot be empty", ["zh-CN"] = "标题不能为空",
          ["zh-TW"] = "標題不能為空", ["es"] = "El título no puede estar vacío",
          ["ja"] = "タイトルは空にできません", ["de"] = "Der Titel darf nicht leer sein",
          ["fr"] = "Le titre ne peut pas être vide"
        }));
        Runner.aThread = () => { toTop(); };

        return true;
      }

      var text = (value ?? "").TrimEnd();
      var k = key.Trim();
      var renamed = !oldKey.IsNullOrEmpty() && !k.Equals(oldKey);
      if (!(renamed ? Link.Rename(oldKey, k, text) : Link.Write(k, text))) {
        F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "링크를 저장하지 못했습니다. 제목 또는 파일 권한을 확인하세요.",
          ["en"] = "Could not save the link. Check the title or file permissions.",
          ["zh-CN"] = "链接保存失败，请检查标题或文件权限",
          ["zh-TW"] = "連結儲存失敗，請檢查標題或檔案權限",
          ["es"] = "No se pudo guardar el enlace. Comprueba el título o los permisos del archivo.",
          ["ja"] = "リンクを保存できません。タイトルまたはファイルのアクセス許可を確認してください。",
          ["de"] = "Der Link konnte nicht gespeichert werden. Prüfen Sie den Titel oder die Dateiberechtigungen.",
          ["fr"] = "Impossible d’enregistrer le lien. Vérifiez le titre ou les autorisations du fichier."
        }));
        return true;
      }
      if (renamed) {
        var link = Link.list.Find(v => v.Name == oldKey);
        if (link != null) link.isInvalid = true;
        if (cmd != null) cmd.isInvalid = true;
      }
      oldKey = k;
      Link.Add(k);

      return false;
    }

    private void toTop() {
      Thread.Sleep(100);
      Runner.ThreadUI(this, () => {
        Activate();
        Focus();
        Activate();
        TitleNote.Focus();
      });
    }

    private void Remove(string key, bool isForChange = false) {
      Runner.aThread = () => {
        Link.Delete(key);
        if (isForChange) {
          var link = Link.list.Find(v => v.Name == key);
          if(link != null) {
            link.isInvalid = true;
          }
        } else {
          Link.Init();
        }
      };
    }


    private void NoteEditer_OnKeyDown(object sender, KeyEventArgs e) {
      // ctrl + s
      if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.S) {
        Hide();
        if (!Save_()) {
          Close();
        } else {
          Show();
        }
      }
      // ctrl + shift + del
      else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
               (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift && e.Key == Key.Delete) {
        Remove(oldKey);
        if (cmd != null) cmd.isInvalid = true;
        Close();
      }
    }


    private void NoteEditer_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      if (!isMouseDoubleClickOnMsg) Close();
      isMouseDoubleClickOnMsg = false;
    }

    private bool isMouseDoubleClickOnMsg;


    private void Title_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      isMouseDoubleClickOnMsg = true;
    }

    private void ContentText_OnMouseDoubleClick(object sender, MouseButtonEventArgs e) {
      isMouseDoubleClickOnMsg = true;
    }
  }
}
