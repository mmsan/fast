using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Emgu.CV.Rapid;
using fast.loader;
using fast.utils;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;
using ServiceStack.Text;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using InputKeys = fast.utils.InputKeys;
using Keyboard = System.Windows.Input.Keyboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Point = System.Windows.Point;
using RichTextBox = System.Windows.Controls.RichTextBox;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  /// <summary>
  /// MsgBox.xaml 的交互逻辑
  /// </summary>
  public partial class NoteEditer : Window {
    private readonly Screen targetScreen;

    public NoteEditer() {
      InitializeComponent();
      var targetHwnd = App.LastWindowHwnd != IntPtr.Zero ? App.LastWindowHwnd : WindowApi.GetForegroundWindow();
      targetScreen = Screen.FromHandle(targetHwnd);

      Loaded += NoteEditer_Loaded;

      MouseLeftButtonDown += delegate {
        try {
          DragMove();
        } catch (Exception) {
        }
      };
      Delete.Text = IconFont.delete;
      TextBlock.SetLineHeight(ContentText, MarkdownRenderer.lineHeight);
      Runner.aThread = () => {
        Thread.Sleep(1000);
        isF2Up = true;
      };
    }

    bool isInited = false;

    /// <summary>Measures the opening content once and freezes the editor viewport before centering.</summary>
    private void NoteEditer_Loaded(object sender, RoutedEventArgs e) {
      if (isInited) return;
      Visibility = Visibility.Hidden;
      MainBorder.Width = 1016;
      MainBorder.Measure(new System.Windows.Size(1040, double.PositiveInfinity));
      var area = targetScreen.Bounds;
      var size = FastBroker.CoreClient.Layout(new FastContracts.LayoutState {
        Operation = FastContracts.LayoutOperation.NoteEditorSize,
        CurrentScreen = new FastContracts.LayoutRect {
          Left = area.Left, Top = area.Top, Right = area.Right, Bottom = area.Bottom
        },
        Ratio = MainWindow.ratio, SystemScale = MonitorDpiHelper.GetEffectiveScaleForScreen(targetScreen),
        DesignWidth = 1040, DesignHeight = MainBorder.DesiredSize.Height,
        PanelActualHeight = ContentControl.DesiredSize.Height
      });
      ContentControl.Height = size.ResultMaxHeight;
      MainBorder.Height = size.DesignHeight - MainBorder.Margin.Top - MainBorder.Margin.Bottom;
      SizeToContent = SizeToContent.Manual;
      Width = size.ScaledWidth;
      Height = size.ScaledHeight;
      UpdateLayout();
      Left = size.WindowLeft;
      Top = size.WindowTop;
      Dispatcher.BeginInvoke(new Action(() => { toMid(); }), DispatcherPriority.ApplicationIdle);
    }

    
    void toMid() {
      F.RunUI(() => {
        Visibility=Visibility.Visible;
        if (!isInited) {
          isInited = true;
          Thread.Sleep(350);
          Activate();
          if (TitleNote.Text.IsEmpty()) {
            TitleNote.Focus();
          } else {
            TitleNote.Select(TitleNote.Text.Length, 0);
            ContentText.Focus();
            ContentText.AppendText(""); // 光标 → 末尾
          }
        }
      });
    }


    
    private void Button_Click(object sender, RoutedEventArgs e) {
      this.Close();
    }

    string oldTitle = "";
    string oldContent = "";
    string oldKey = "";

    private CmdBean cmd;

    Dictionary<string, string> imagePaths = new Dictionary<string, string>();

    public void SetValue(CmdBean cmdBean) {
      cmd = cmdBean;
      try {
        oldKey = cmdBean.Executor;
        oldTitle = cmdBean.Executor;
        TitleNote.Text = Note.DisplayTitle(oldTitle);
        oldContent = Note.Read(cmdBean.Executor);

        oldContent = F.handleImage(oldContent, images, imagePaths);

        if (oldContent.StartsWith(F.ImageStreamStarts)) {
          TextRange documentTextRange = new TextRange(ContentText.Document.ContentStart,
            ContentText.Document.ContentEnd);
          using (MemoryStream ms =
            new MemoryStream(Convert.FromBase64String(oldContent.Substring(F.ImageStreamStarts.Length)))) {
            ms.Position = 0;
            documentTextRange.Load(ms, DataFormats.XamlPackage);
          }


          var xml = XamlWriter.Save(ContentText.Document);
          ContentText.Document = XamlReader.Parse(MarkdownRenderer.FormatImageXml(xml)) as FlowDocument;
          ContentText.UpdateDefaultStyle();
        } else {
          var isToXml = oldContent.StartsWith("<FlowDocument");
          if (isToXml) {
            try {
              var xml = XamlReader.Parse(oldContent) as FlowDocument;
              ContentText.Document = xml;
            } catch (Exception) {
            }
          } else {
            var content = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd) {
              Text = oldContent
            };
          }
        }
      } catch (Exception e) {
        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트 로드 실패: ",
          ["en"] = "Failed to load note: ", ["zh-CN"] = "笔记加载错误:",
          ["zh-TW"] = "筆記載入錯誤:", ["es"] = "Error al cargar la nota: ",
          ["ja"] = "ノートの読み込みに失敗しました: ", ["de"] = "Notiz konnte nicht geladen werden: ",
          ["fr"] = "Impossible de charger la note : "
        }) + e.StackTrace);
      }
    }


    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e) {
    }

    private void Save() {
      Runner.ThreadUI(this, () => { Save_(); });
    }

    private bool Save_() {
      var title = Note.NormalizeTitle(TitleNote.Text, out var titleChanged);
      if (titleChanged) TitleNote.Text = Note.DisplayTitle(title);
      if (title.IsNullOrEmpty()) {
        F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "제목은 비워 둘 수 없습니다",
          ["en"] = "The title cannot be empty", ["zh-CN"] = "标题不能为空",
          ["zh-TW"] = "標題不能為空", ["es"] = "El título no puede estar vacío",
          ["ja"] = "タイトルは空にできません", ["de"] = "Der Titel darf nicht leer sein",
          ["fr"] = "Le titre ne peut pas être vide"
        }));
        return true;
      }

      var xml = XamlWriter.Save(ContentText.Document);

      // {} → ''
      xml = Regex.Replace(xml,
        "(\\{})+{",
        "{");

      var hasIamge = false;
      ContentText.Document = XamlReader.Parse(xml) as FlowDocument;
      ContentText.UpdateDefaultStyle();

      foreach (var match in Regex.Matches(xml, "<[\\w]+")) {
        if ("<Image".Equals(match.ToString())) {
          hasIamge = true;
        }

        if (hasIamge) break;
      }

      var isToXml = xml.Contains("Foreground=");
      if (!isToXml && !hasIamge) { // 没必要存 xaml
        var content = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd);
        xml = content.Text;
      }

      if (hasIamge) {
        // 保存stream
        // TextRange documentTextRange = new TextRange(ContentText.Document.ContentStart, ContentText.Document.ContentEnd);
        // using (MemoryStream ms = new MemoryStream()) {
        //   documentTextRange.Save(ms, DataFormats.XamlPackage);
        //   ms.Position = 0;
        //   xml = $"{F.ImageStreamStarts}{Convert.ToBase64String(ms.ToArray())}";
        // }


        foreach (var k in imagePaths.Keys) {
          xml = xml.Replace(k, imagePaths[k]);
        }

        foreach (var replacesKey in replaces.Keys) {
          xml = xml.Replace(replacesKey, replaces[replacesKey]);
        }


        List<string> remves = new List<string>();
        foreach (var imagesKey in images.Keys) {
          if (!xml.Contains(imagesKey)) {
            remves.Add(imagesKey);
          }
        }

        foreach (var remve in remves) {
          images.Remove(remve);
        }

        xml += '\uffff' + images.ToJson();
      }

      if (!oldTitle.IsNullOrEmpty() && !title.Equals(oldTitle)) {
        if (!Note.Rename(oldTitle, title, xml.TrimEnd())) {
          F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트 이름을 변경하지 못했습니다. 제목 또는 파일 권한을 확인하세요.",
            ["en"] = "Could not rename the note. Check the title or file permissions.",
            ["zh-CN"] = "笔记重命名失败，请检查标题或文件权限",
            ["zh-TW"] = "筆記重新命名失敗，請檢查標題或檔案權限",
            ["es"] = "No se pudo cambiar el nombre de la nota. Comprueba el título o los permisos del archivo.",
            ["ja"] = "ノートの名前を変更できません。タイトルまたはファイルのアクセス許可を確認してください。",
            ["de"] = "Die Notiz konnte nicht umbenannt werden. Prüfen Sie den Titel oder die Dateiberechtigungen.",
            ["fr"] = "Impossible de renommer la note. Vérifiez le titre ou les autorisations du fichier."
          }));
          return true;
        }
        if (cmd != null) cmd.isInvalid = true;
        oldTitle = title;
        oldKey = title;
        Note.Add(title);
        return false;
      }

      if (Save_(title, xml)) return true;
      if (oldTitle.IsNullOrEmpty() && !title.IsNullOrEmpty()) Note.Add(title);
      oldTitle = title;
      oldKey = title;
      return false;
    }


    /// <summary>
    /// 保存成功关闭窗口  否则不关闭
    /// </summary>
    /// <param name="key"></param>
    /// <param name="value"></param>
    /// <returns></returns>
    private bool Save_(string key, string value) {
      if (key.IsNullOrEmpty()) {
        if (Regex.IsMatch(value, @"^\s*$")) {
          return false;
        }

        F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "제목은 비워 둘 수 없습니다",
          ["en"] = "The title cannot be empty", ["zh-CN"] = "标题不能为空",
          ["zh-TW"] = "標題不能為空", ["es"] = "El título no puede estar vacío",
          ["ja"] = "タイトルは空にできません", ["de"] = "Der Titel darf nicht leer sein",
          ["fr"] = "Le titre ne peut pas être vide"
        }));

        Runner.aThread = () => {
          Thread.Sleep(100);
          Dispatcher.Invoke(() => {
            Activate();
            Focus();
            Activate();
            TitleNote.Focus();
          });
        };
        return true;
      }

      if (!Note.Write(key.Trim(), (value ?? "").TrimEnd())) {
        F.Show(IconFont.edit, I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트를 저장하지 못했습니다. 파일 권한을 확인하세요.",
          ["en"] = "Could not save the note. Check the file permissions.",
          ["zh-CN"] = "笔记保存失败，请检查文件权限",
          ["zh-TW"] = "筆記儲存失敗，請檢查檔案權限",
          ["es"] = "No se pudo guardar la nota. Comprueba los permisos del archivo.",
          ["ja"] = "ノートを保存できません。ファイルのアクセス許可を確認してください。",
          ["de"] = "Die Notiz konnte nicht gespeichert werden. Prüfen Sie die Dateiberechtigungen.",
          ["fr"] = "Impossible d’enregistrer la note. Vérifiez les autorisations du fichier."
        }));
        return true;
      }
      return false;
    }

    private void Remove(string title) {
      Runner.aThread = () => {
        Note.Delete(title);
      };
    }


    private void NoteEditer_OnPreviewKeyDown(object sender, KeyEventArgs e) {
      Key key = e.Key == Key.System ? e.SystemKey : e.Key;
      if (key == Key.Tab && ContentText.IsFocused) {
        e.Handled = true;
        CmdBeanHandler.BackupClip();
        InputKeys.Input("copy(\t)");
        InputKeys.Input("ctrl v");
        CmdBeanHandler.RebackClip();
      }
    }

    DateTime showTime = DateTime.Now;

    bool isF2Up = false;

    private void NoteEditer_OnKeyDown(object sender, KeyEventArgs e) {
      if (e.Key == Key.F2) {
        if (!isF2Up) return;
        // F2 ➞ vsCode
        if (!Save_()) {
          if (string.IsNullOrWhiteSpace(oldTitle)) oldTitle = TitleNote.Text;
          Runner.aThread = () => {
            Thread.Sleep(500);
            cmds.CodeEdit.Edit(Note.GetFile(oldTitle));
          };
          Close();
        }
      } else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && e.Key == Key.S) {
        // ctrl + s
        if (!Save_()) {
          Close();
        }
      } else if (DateTime.Now.Subtract(GlobalHook.lastShiftTabTime).TotalMilliseconds < 200) {
        // shift + tab
        TitleNote.Focus();
      } else if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control &&
                 (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift && e.Key == Key.Delete) {
        // ctrl + shift + del
        Remove(oldTitle);
        if (cmd != null) cmd.isInvalid = true;
        Close();
      }
    }

    private void NoteEditer_OnPreviewKeyUp(object sender, KeyEventArgs e) {
      if (e.Key == Key.F2) {
        isF2Up = true;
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

    private bool isAutoChange = false;


    private const string poiStr = "　 　";


    private int poi = 0;
    private string oldXml = string.Empty;
    Stopwatch watch = Stopwatch.StartNew();
    private DateTime openTime = DateTime.Now;
    private DateTime lastPasteTime = DateTime.Now;


    DateTime lastChangedTime = DateTime.MinValue;

    private void ContentText_OnTextChanged(object sender, TextChangedEventArgs e) {
      if (isAutoChange) {
        return;
      }
      // DateTime now = DateTime.MinValue;
      // lastChangedTime = now;
      // Thread.Sleep(20);
      // if (lastChangedTime>now) return;

      if (InputHook.isPaste()) {
        if (lastPasteTime == InputHook.pasteTime) return;
        lastPasteTime = InputHook.pasteTime;

        bool has = false;
        foreach (var c in e.Changes) {
          if (c.AddedLength - c.RemovedLength < 0) {
            break;
          }

          has = true;
          poi = c.Offset + c.AddedLength - c.RemovedLength;
        }

        if (has) {
          if (DateTime.Now.Subtract(openTime).TotalMilliseconds > 1500) {
            ContentText.Selection.Text = poiStr;
          }

          try {
            ContentText.CaretPosition = ContentText.Document.ContentStart.GetPositionAtOffset(poi - 1);
          } catch (Exception) {
          }
        }

        HandleXml();
      }
    }


    DateTime lastHandleXml = DateTime.MinValue;

    private void HandleXml() {
      Runner.aThread = () => {
        lastHandleXml = DateTime.Now;
        Thread.Sleep(88);
        Dispatcher.Invoke(() => {
          if (DateTime.Now.Subtract(lastHandleXml).TotalMilliseconds >= 88) {
            lastHandleXml = DateTime.Now;
            // 不重复执行
            HandleXml_();
          }
        });
      };
    }

    Dictionary<string, string> images = new Dictionary<string, string>();
    Dictionary<string, string> replaces = new Dictionary<string, string>();
    List<string> urls = new List<string>();

    private void HandleXml_() {
      var xml = XamlWriter.Save(ContentText.Document);
      // image ➞ left
      if (xml.Contains("<Image ")) {
        xml = MarkdownRenderer.FormatImageXml(xml);
        if (xml.Contains("UriSource=\"./Image")) {
          var url = Regex.Matches(xml, "UriSource=\".+?\"")[0].Value;
          bool has = false;
          foreach (Match match in Regex.Matches(xml, "UriSource=\".+?\"")) {
            if (!urls.Contains(match.Value)) {
              urls.Add(match.Value);
              has = true;
            }
          }

          if (has) {
            PublishRequest.of("compressClipImage", null, r => {
              replaces[url] = $"UriSource=\"{r["name"]}\"";
              images[r["name"].ToString()] = r["data"].ToString();
            });
          }
        }

        xml = Regex.Replace(xml, "RenderOptions\\.BitmapScalingMode=\"NearestNeighbor\"", "");
        xml = Regex.Replace(xml, "UseLayoutRounding=\"True\"", "");


        {
          var offset = 0;
          var regex = new Regex(@"(?<=<Image [^<>]+ )Width=""(?<width>\d+)""(?<height> Height=""\d+"")(?=[^<>]*>)");
          var match = regex.Match(xml);
          while (match.Success) {
            var width = Convert.ToDouble(match.Groups["width"].Value);

            if(MainWindow.dpiSysLastClipImage>0) {
              width = width / MainWindow.dpiSysLastClipImage * 96.0;

            }
            var from = match.Value;
            var to = "";

            if(width>MarkdownRenderer.maxWidthMd) {
              to = $"MaxWidth=\"{MarkdownRenderer.maxWidthMd}\"";
            } else {
              to = $"Width=\"{Math.Round(width)}\" Tag=\"highDpi\"";
            }
            var index = match.Index + offset;
            xml = xml.Sub(0, index) + xml.Substring(index).ReplaceFirst(from, to);
            offset += to.Length - from.Length;
          
            match = match.NextMatch();
          }
        }
      }


      if (oldXml.IsNullOrEmpty()) {
        oldXml = "<";
      } else {
        if (oldXml.Equals(xml)) {
          return;
        }
      }

      var xmlStart = string.Empty;
      var xmlEnd = string.Empty;

      GetChangedXml(ref xml, ref xmlStart, ref xmlEnd);


      HandleSpaceStartLine(ref xml);

      if (MainWindow.LastClipbaordContent != null &&
          F.isIdea(MainWindow.LastClipbaordContent.fromWindowProcess)) {
        HandleColor(ref xml);
      }

      // border → 细
      xml = Regex.Replace(xml,
        "BorderThickness=\"[\\d\\.]+,[\\d\\.]+,[\\d\\.]+,[\\d\\.]+\"",
        "BorderThickness=\"0.2,0.2,0.2,0.2\"");

      // black background ✘
      xml = Regex.Replace(xml,
        "Background=\"#..[0-2].[0-2].[0-2].\"",
        "");

      // border → mid color
      xml = Regex.Replace(xml,
        "BorderBrush=\"#.{6,8}\"",
        "BorderBrush=\"#FF888888\"");


      ImageHandle(ref xml);

      xml = $"{xmlStart}{xml}{xmlEnd}"; // 组合
      // {} → ''
      xml = Regex.Replace(xml,
        "({" + "})+{",
        "{");


      // 统一字体
      xml = Regex.Replace(xml,
        "FontFamily=\"[^\"]+\"",
        "");

      // 统一字体大小
      xml = Regex.Replace(xml,
        "FontSize=\"[\\d\\.]+\"",
        "");


      try {
        HanleView(xml);
      } catch (Exception e) {
        Log.Error(I18n.TLong(new Dictionary<string, string> { ["ko"] = "노트 서식 오류: ",
          ["en"] = "Note formatting error: ", ["zh-CN"] = "note 格式化异常: ",
          ["zh-TW"] = "note 格式化異常: ", ["es"] = "Error al dar formato a la nota: ",
          ["ja"] = "ノートの書式設定エラー: ", ["de"] = "Fehler beim Formatieren der Notiz: ",
          ["fr"] = "Erreur de mise en forme de la note : "
        }) + e);
      }
    }


    private void GetChangedXml(ref string xml, ref string xmlStart, ref string xmlEnd) {
      var isXmlStartWithOld = xml.StartsWith(oldXml);
      var isXmlEndWithOld = xml.EndsWith(oldXml);
      var isOldStartWithXml = oldXml.StartsWith(xml);
      var isOldEndWithXml = oldXml.EndsWith(xml);


      if (isXmlStartWithOld && !isXmlEndWithOld) // 结尾追加
      {
        xmlStart = oldXml;
        xml = xml.Substring(oldXml.Length);
      } else if (isXmlEndWithOld && !isXmlStartWithOld) { // 结尾追加
        xmlEnd = oldXml;
        xml = xml.Substring(0, xml.Length - oldXml.Length);
      } else if ((isXmlStartWithOld) || // 不变
                 (isOldEndWithXml && isOldStartWithXml) ||
                 isOldStartWithXml ||
                 isOldEndWithXml) {
        xmlStart = oldXml;
        xmlEnd = "";
        xml = "";
      } else {
        var changeStart = -1;
        var changeEnd = -1;
        if (xml.Length > oldXml.Length) {
          for (var i = 0; i < oldXml.Length; i++) {
            if (xml.ElementAt(i) != oldXml.ElementAt(i)) {
              changeStart = i;

              break;
            }
          }


          oldXml = oldXml.Substring(changeStart);


          for (var i = 0; i < oldXml.Length; i++) {
            if (xml.ElementAt(xml.Length - i - 1) != oldXml.ElementAt(oldXml.Length - i - 1)) {
              changeEnd = xml.Length - i - 1;
              break;
            }
          }

          if (changeEnd == -1) {
            changeEnd = xml.Length - oldXml.Length - 1;
          }
        } else {
          for (var i = 0; i < xml.Length; i++) {
            if (xml.ElementAt(i) != oldXml.ElementAt(i)) {
              changeStart = i;

              break;
            }
          }


          var xml_ = xml.Substring(changeStart);

          for (var i = 0; i < xml_.Length; i++) {
            if (xml.ElementAt(xml.Length - i - 1) != oldXml.ElementAt(oldXml.Length - i - 1)) {
              changeEnd = xml.Length - i - 1;
              break;
            }
          }

          if (changeEnd == -1) {
            changeEnd = xml.Length - xml_.Length - 1;
          }
        }


        if (changeEnd == -1 && changeStart == -1) {
          xmlStart = xml;
          xmlEnd = "";
          xml = "";
        } else {
          xmlStart = xml.Substring(0, changeStart);
          if (xml.Length > changeEnd + 1) {
            xmlEnd = xml.Substring(changeEnd + 1);
          }

          xml = xml.Substring(changeStart, changeEnd + 1 - changeStart);
        }
      }
    }

    /// <summary>
    /// 颜色替换
    /// </summary>
    /// <param name="xml"></param>
    private void HandleColor(ref string xml) {
      var oldStringColor = GetStringColor(xml);
      var oldAnotationColors = GetAnnotationColor(xml);

      xml = oldAnotationColors.Aggregate(xml,
        (current, oldAnotationColor) => current.ReplaceAll(oldAnotationColor, "$oldAnotationColor$"));


      // 颜色最多的字体 → 默认颜色
      var fcs = Regex.Matches(xml,
        "Foreground=\"#........\"");

      var fontColorDic = new Dictionary<string, int>();


      foreach (var fcStr in from object fc in fcs select fc.ToString()) {
        if (!fontColorDic.ContainsKey(fcStr)) {
          fontColorDic[fcStr] = 1;
        } else {
          fontColorDic[fcStr]++;
        }
      }


      var sorteDic = (from fc in fontColorDic orderby fc.Value descending select fc)
        .ToDictionary(fc => fc.Key, fc => fc.Value);

      var colorQue = new Queue<string>();

      string[] colorsNew;


      if (!oldStringColor.IsNullOrEmpty()) {
        colorsNew = new[] {
          "", // "Foreground=\"#FFBB5500\"",
          "Foreground=\"#FFBB2200\"",
          "Foreground=\"#FF999900\"",
        };
        xml = xml.ReplaceAll(oldStringColor, "Foreground=\"#FF339900\"");
      } else {
        colorsNew = new[] {
          "", // "Foreground=\"#FFBB5500\"",
          "Foreground=\"#FFBB2200\"",
          "Foreground=\"#FF33AA00\"",
          "Foreground=\"#FF999900\"",
        };
      }


      foreach (var s in colorsNew) {
        colorQue.Enqueue(s);
      }

      string otherColor = null;
      foreach (var key in sorteDic.Keys) {
        if (oldStringColor != null && key.Equals(oldStringColor)) {
          continue;
        }

        if (colorQue.Count > 1) {
          var c = colorQue.Dequeue();
          xml = xml.ReplaceAll(key, c);
          continue;
        } else if (colorQue.Count == 1) {
          otherColor = colorQue.Dequeue();
        }

        xml = xml.ReplaceAll(key, otherColor);
      }


      xml = xml.ReplaceAll("$oldAnotationColor$", "Foreground=\"#FF337700\"");
    }

    private void HanleView(string xml) {
      if (xml.IsNullOrEmpty()) {
        return;
      }

      Runner.aThread = () => {
        isAutoChange = true;
        Runner.ThreadUI(App.mainWindow, () => {
          try {
            ContentText.Document = XamlReader.Parse(xml) as FlowDocument;
            MovePositionAndSave(xml);
          } catch (Exception e) {
            Log.Error(e);
          }
        });
      };
    }

    private void MovePositionAndSave(string xml) {
      Runner.aThread = () => {
        Runner.ThreadUI(App.mainWindow, () => {
          // 获取鼠标位置
          TextPointer position = ContentText.Document.ContentStart;
          while (position != null) {
            //向前搜索,需要内容为Text
            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text) {
              //拿出Run的Text
              string text = position.GetTextInRun(LogicalDirection.Forward);
              //可能包含多个keyword,做遍历查找
              int index = 0;
              while (index < text.Length) {
                index = text.IndexOf(poiStr, index, StringComparison.Ordinal);
                if (index == -1) {
                  break;
                } else {
                  //添加为新的Range
                  TextPointer start = position.GetPositionAtOffset(index);
                  poi = ContentText.Document.ContentStart.GetOffsetToPosition(start);
                  break;
                }
              }
            }

            //文字指针向前偏移
            position = position.GetNextContextPosition(LogicalDirection.Forward);
          }

          if (!MainWindow.LastClipbaordText.IsNullOrEmpty()) {
            var lastCharIndex = 0;

            foreach (var e in MainWindow.LastClipbaordText.ToCharArray().Reverse()) {
              if (new Regex("\\S").IsMatch(e.ToString())) {
                break;
              }

              lastCharIndex++;
            }

            if (MainWindow.LastClipbaordText.Length - lastCharIndex - 1 > -1) {
              var lastClipChar = MainWindow.LastClipbaordText.Substring(
                MainWindow.LastClipbaordText.Length - lastCharIndex - 1, 1);


              if (xml.Contains(poiStr)) {
                var indexLastCharInXml = xml.Substring(0, xml.IndexOf(poiStr)).LastIndexOf(lastClipChar);
                var lastCharUnicode = String2Unicode(lastClipChar);
                var replaceRegexp =
                  new Regex($"(?<={lastCharUnicode}[^{lastCharUnicode}]*>)[^<>{lastCharUnicode}]*?(?=(<.*)?{poiStr}<)");
                xml = replaceRegexp.Replace(xml, "", 100, indexLastCharInXml);
              }
            }
          }

          xml = xml.Replace(poiStr, "");

          ContentText.Document = XamlReader.Parse(xml) as FlowDocument;

          if (ContentText?.Document != null) {
            try {
              ContentText.CaretPosition = ContentText.Document.ContentStart.GetPositionAtOffset(poi);
            } catch (Exception) {
              ContentText.CaretPosition = ContentText.Document.ContentEnd;
            }
          }


          // 保存
          Runner.ThreadUI(App.mainWindow, () => { oldXml = XamlWriter.Save(ContentText.Document); });
        });
        isAutoChange = false;
      };
      return;
    }

    /// <summary>
    /// 字符串转Unicode
    /// </summary>
    /// <param name="source">源字符串</param>
    /// <returns>Unicode编码后的字符串</returns>
    internal static string String2Unicode(string source) {
      var bytes = Encoding.Unicode.GetBytes(source);
      var stringBuilder = new StringBuilder();
      for (var i = 0; i < bytes.Length; i += 2) {
        stringBuilder.AppendFormat("\\u{0}{1}", bytes[i + 1].ToString("x").PadLeft(2, '0'),
          bytes[i].ToString("x").PadLeft(2, '0'));
      }

      return stringBuilder.ToString();
    }


    private List<TextRange> FindAllMatchedTextRanges(RichTextBox richBox, string keyword) {
      List<TextRange> trList = new List<TextRange>();
      //设置文字指针为Document初始位置
      TextPointer position = richBox.Document.ContentStart;
      while (position != null) {
        //向前搜索,需要内容为Text
        if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text) {
          //拿出Run的Text
          string text = position.GetTextInRun(LogicalDirection.Forward);
          //可能包含多个keyword,做遍历查找
          int index = 0;
          while (index < text.Length) {
            index = text.IndexOf(keyword, index);
            if (index == -1) {
              break;
            } else {
              //添加为新的Range
              TextPointer start = position.GetPositionAtOffset(index);
              TextPointer end = start.GetPositionAtOffset(keyword.Length);

              trList.Add(new TextRange(start, end));
              index += keyword.Length;
            }
          }
        }

        //文字指针向前偏移
        position = position.GetNextContextPosition(LogicalDirection.Forward);
      }

      return trList;
    }


    private string GetStringColor(string xml) {
      string oldStringColor = null;

      var fcs = Regex.Matches(xml,
        "<[^<>]+>[^<>]*[\"\']+[^<>]*<");


      foreach (var fcStr in from object fc in fcs select fc.ToString()) {
        var cs = Regex.Matches(fcStr,
          "Foreground=\"#........\"");
        foreach (var cStr in from object c in cs select c.ToString()) {
          oldStringColor = cStr;
          break;
        }

        break;
      }

      return oldStringColor;
    }


    private HashSet<string> GetAnnotationColor(string xml) {
      var oldAnotationColors = new HashSet<string>();

      var fcs = Regex.Matches(xml,
        "<[^<>]+>[^<>\\S]*((//)|(/\\*))+[^<>]*<");


      foreach (var fcStr in from object fc in fcs select fc.ToString()) {
        var cs = Regex.Matches(fcStr,
          "Foreground=\"#........\"");
        foreach (var cStr in from object c in cs select c.ToString()) {
          oldAnotationColors.Add(cStr);
        }

        break;
      }

      return oldAnotationColors;
    }

    private void HandleSpaceStartLine(ref string xml) {
      var firstLine = Regex.Match(xml,
        "<Span[^<>]+>[^<>]*[\\S]{2,}[^<>]*<");

      var space = Regex.Match(firstLine.ToString(),
        ">[\\s]{2,}");

      xml = xml.ReplaceAll(space.ToString(), "$fastTemp$");
      xml = xml.ReplaceAll("$fastTemp$", ">");
    }


    const string toImageStr = "RenderOptions.BitmapScalingMode=\"NearestNeighbor\" UseLayoutRounding=\"True\"";

    /// <summary>
    /// 防止图片模糊
    /// </summary>
    /// <param name="xml"></param>
    private void ImageHandle(ref string xml) {
      var images = Regex.Matches(xml,
        "<Image [^<>]+>");


      foreach (var image in images) {
        var iStr = image.ToString();
        if (!iStr.Contains(toImageStr)) {
          var iStr_ = $"<Image {toImageStr} {iStr.Substring(7)}";
          xml = xml.ReplaceAll(iStr, iStr_);
        }
      }
    }


    private void NoteEditer_OnActivated(object sender, EventArgs e) {
      var image = Clipboard.GetImage();
      if (image != null) return;
      var text = Clipboard.GetText();
      if (text == null) return;
      WindowApi.copy(text);
    }
  }
}
