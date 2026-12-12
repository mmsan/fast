using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using fast.cmds;
using fast.utils;
using JiebaNet.Segmenter.Common;
using Keyboard = fast.utils.Keyboard;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  [Tool(Name = "收藏", NameTranslations = nameof(LinkWww.CommandNames), IsUseForTopWindow = true, OnlyForProcessName = "(chrome|msedge)")]
  public partial class LinkWww : Window, IArgs {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "북마크",
      ["en"] = "Bookmark",
      ["zh-CN"] = "收藏",
      ["zh-TW"] = "收藏",
      ["es"] = "Marcador",
      ["ja"] = "ブックマーク",
      ["de"] = "Lesezeichen",
      ["fr"] = "Favori",
    };

    private readonly IntPtr browserHwnd;
    private string browserTitle;

    public LinkWww() {
      // Capture the browser before WPF shows or hides the temporary tool window.
      browserHwnd = WindowApi.GetForegroundWindow();
      browserTitle = WindowApi.GetTitle(browserHwnd);
      InitializeComponent();
      // This hidden launcher must not steal the browser's foreground context.
      ShowActivated = false;
      Loaded += MLoaded;
    }

    private async void MLoaded(object sender, RoutedEventArgs e) {
      Hide();
      MainWindow.LastClipTime = DateTime.MinValue;
      try {
        var url = F.currentUrl;
        if (string.IsNullOrEmpty(url)) url = await F.RefreshCurrentUrl();
        if (!IsBrowserCurrent()) {
          ShowEditor("");
          return;
        }
        if (url.IsNotEmpty() && WindowApi.GetTitle(browserHwnd) == browserTitle) {
          ShowEditor(url);
          return;
        }

        Runner.aThread = ToClipboard;
      } catch (Exception error) {
        Log.ErrorOnlyLog(error);
        ShowEditor("");
      }
    }

    /// <summary>Checks browser identity without treating a loading page's title changes as a different window.</summary>
    private bool IsBrowserCurrent() {
      if (browserHwnd == IntPtr.Zero || WindowApi.GetForegroundWindow() != browserHwnd) return false;
      using (var process = WindowApi.GetProcess(browserHwnd)) {
        var name = process?.ProcessName;
        return string.Equals(name, "chrome", StringComparison.OrdinalIgnoreCase) ||
          string.Equals(name, "msedge", StringComparison.OrdinalIgnoreCase);
      }
    }

    /// <summary>Always opens an editable bookmark, leaving the URL empty when it could not be confirmed.</summary>
    private void ShowEditor(string url) {
      var title = browserTitle;
      if (title.Contains(" - ")) title = title.Substring(0, title.LastIndexOf(" - "));
      new LinkEditer(title, url).Show();
      Close();
    }

    /// <summary>Uses the existing clipboard fallback only while the original browser remains current.</summary>
    private void ToClipboard() {
      var url = "";
      try {
        if (IsBrowserCurrent()) {
          browserTitle = WindowApi.GetTitle(browserHwnd);
          Keyboard.Press(Key.RightAlt);
          Keyboard.Press(Key.D);
          Keyboard.Release(Key.D);
          Keyboard.Release(Key.RightAlt);
          Thread.Sleep(180);
          if (IsBrowserCurrent() && WindowApi.GetTitle(browserHwnd) == browserTitle) {
            var text = App.mainWindow.ctrlC();
            if (IsBrowserCurrent() && WindowApi.GetTitle(browserHwnd) == browserTitle && !string.IsNullOrWhiteSpace(text) &&
                !text.Any(char.IsControl) && Uri.TryCreate(text, UriKind.Absolute, out _)) url = text;
          }
        }
      } catch (Exception error) {
        Log.ErrorOnlyLog(error);
      } finally {
        F.RunUI(() => ShowEditor(url));
      }
    }


    public void SetArgs(string[] args) {
      Hide();

      try {
        var key = "args[0]";

        var value = args[1];
        DbNote.Set(key, value);
      } catch (Exception e) {
        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트 저장 실패: ",
          ["en"] = "Failed to save note: ", ["zh-CN"] = "笔记保存失败:",
          ["zh-TW"] = "筆記儲存失敗:", ["es"] = "Error al guardar la nota: ",
          ["ja"] = "ノートの保存に失敗しました: ", ["de"] = "Notiz konnte nicht gespeichert werden: ",
          ["fr"] = "Impossible d’enregistrer la note : "
        }) + e.StackTrace);
      }
    }
  }
}
