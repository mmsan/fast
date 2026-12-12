using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows;
using System.Windows.Input;
using fast;
using fast.cmds;
using fast.sys;
using fast.utils;
using WindowApi = fast.utils.WindowApi;

namespace fast.tools {
  /// <summary>
  /// GetMousePoint.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "鼠标 坐标 (全局) .sb .↓↓↓", NameTranslations = nameof(GetMousePoint.CommandNames))]
  public partial class GetMousePoint : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "마우스 좌표 (전체 화면) .sb .↓↓↓",
      ["en"] = "Mouse coordinates (global) .sb .↓↓↓",
      ["zh-CN"] = "鼠标 坐标 (全局) .sb .↓↓↓",
      ["zh-TW"] = "滑鼠 座標 (全域) .sb .↓↓↓",
      ["es"] = "Ratón coordenadas (globales) .sb .↓↓↓",
      ["ja"] = "マウス 座標 (グローバル) .sb .↓↓↓",
      ["de"] = "Maus Koordinaten (global) .sb .↓↓↓",
      ["fr"] = "Souris coordonnées (globales) .sb .↓↓↓",
    };

    public GetMousePoint() {
      InitializeComponent();


      Closed += _Closed;
      Loaded += _Load;
    }


    private void _Closed(object sender, EventArgs e) {
      mh.UnHook();
    }

    MouseHook mh;

    private void _Load(object sender, EventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;
      Left = (point.X / App.screenScaleSys - Width / 2.0);
      Top = (point.Y / App.screenScaleSys - Height / 2.0);
      mh = new MouseHook();
      mh.SetHook();
      mh.MouseMoveEvent += Mh_MouseMoveEvent;
    }

    private void Mh_MouseMoveEvent(object sender, System.Windows.Forms.MouseEventArgs e) {
      F.Throttle(() => {
        F.RunUI(() => {
          Left = (e.Location.X / App.screenScaleSys - Width / 2.0);
          Top = (e.Location.Y / App.screenScaleSys - Height / 2.0);
        });
      }, 20);

    }


    private void GetMousePoint_OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;

      WindowApi.RECT topWindowRect = new WindowApi.RECT();
      WindowApi.GetWindowRect(WindowApi.WindowFromPoint(point), ref topWindowRect);

      Runner.ThreadPoolUI(App.mainWindow, () => {
        var obj = $"{{x: {point.X}, y: {point.Y}}}";
        var p = "(" + point.X + "," + point.Y + ")";
        var msg = p + " //" + I18n.TLong(new Dictionary<string, string> { ["ko"] = "복사됨",
          ["en"] = "Copied", ["zh-CN"] = "已复制", ["zh-TW"] = "已複製",
          ["es"] = "Copiado", ["ja"] = "コピーしました", ["de"] = "Kopiert",
          ["fr"] = "Copié"
        }) + "//\n  " + obj + MarkdownRenderer.copyUi(obj);

        Log.Info(I18n.TLong(new Dictionary<string, string> { ["ko"] = "좌표: ",
          ["en"] = "Coordinates: ", ["zh-CN"] = "坐标: ", ["zh-TW"] = "座標: ",
          ["es"] = "Coordenadas: ", ["ja"] = "座標: ", ["de"] = "Koordinaten: ",
          ["fr"] = "Coordonnées: "
        }) + msg, "mousePosition");
        WindowApi.copy(p, true);
      });

      Close();
    }
  }
}
