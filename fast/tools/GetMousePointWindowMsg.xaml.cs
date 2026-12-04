using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using fast;
using fast.cmds;
using fast.tools;
using App = fast.App;
using MouseHook = fast.sys.MouseHook;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;

namespace getMousePoint {
  /// <summary>
  /// GetMousePoint.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "鼠标 窗口(标题 句柄 进程名)", NameTranslations = nameof(GetMousePointWindowMsg.CommandNames), IsUseForTopWindow = true)]
  public partial class GetMousePointWindowMsg : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "마우스 창(제목 핸들 프로세스이름)",
      ["en"] = "Mouse window(title handle processName)",
      ["zh-CN"] = "鼠标 窗口(标题 句柄 进程名)",
      ["zh-TW"] = "滑鼠 視窗(標題 控制代碼 處理程序名)",
      ["es"] = "Ratón ventana(título identificador nombreProceso)",
      ["ja"] = "マウス ウィンドウ(タイトル ハンドル プロセス名)",
      ["de"] = "Maus Fenster(Titel Handle Prozessname)",
      ["fr"] = "Souris fenêtre(titre identifiant nomProcessus)",
    };

    public GetMousePointWindowMsg() {
      InitializeComponent();
      Closed += _Closed;
      Loaded += _Load;

      var point = System.Windows.Forms.Control.MousePosition;
      Left = point.X/App.screenScaleSys - Width / 2.0;
      Top = point.Y/App.screenScaleSys - Height / 2.0;

    }


    private void _Closed(object sender, EventArgs e) {
      mh.UnHook();
    }
    MouseHook mh;
    private void _Load(object sender, EventArgs e) {
      mh = new MouseHook();
      mh.SetHook();
      mh.MouseMoveEvent += Mh_MouseMoveEvent; ;

    }

    private void Mh_MouseMoveEvent(object sender, System.Windows.Forms.MouseEventArgs e) {
      Left = e.Location.X/App.screenScaleSys - Width / 2.0;
      Top = e.Location.Y/App.screenScaleSys - Height / 2.0;
    }

    List<string> title = new List<string>();
    List<string> hwnds = new List<string>();

    public void GetTopParentTitle(IntPtr hWnd) {
      var t = WindowApi.GetTitle(hWnd);
      if (t != "") {
        title.Add(t);
      }
      hwnds.Add(hWnd.ToString());

      var parent = WindowApi.GetParent(hWnd);


      if (parent != IntPtr.Zero) {

        GetTopParentTitle(parent);

      }

    }


    private void _OnMouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
      var point = System.Windows.Forms.Control.MousePosition;
      Hide();

      var hWnd = WindowApi.WindowFromPoint(point);


      GetTopParentTitle(hWnd);

      var ti = "";
      foreach (var t in title) {
        if (ti == "") {
          ti += t;
        } else {
          ti += " ➞ " + t;
        }

      }

      var hw = "";
      foreach (var hwnd in hwnds) {
        if (hw == "") {
          hw += hwnd;
        } else {
          hw += " ➞ " + hwnd;
        }

      }

      var process = WindowApi.GetProcess(hWnd);
      var className = WindowApi.GetClassName(hWnd);



      App.mainWindow.ResultHandler(new ResultBean() {
          Info = string.Format(I18n.TLong(new Dictionary<string, string> { ["ko"] = "제목: {0}\n핸들: {1}\n클래스 이름: {2}\n프로세스: {3}",
            ["en"] = "Title: {0}\nHandle: {1}\nClass name: {2}\nProcess: {3}",
            ["zh-CN"] = "标题: {0}\n句柄: {1}\n类名: {2}\n进程: {3}",
            ["zh-TW"] = "標題: {0}\n句柄: {1}\n類別名稱: {2}\n處理程序: {3}",
            ["es"] = "Título: {0}\nIdentificador: {1}\nNombre de clase: {2}\nProceso: {3}",
            ["ja"] = "タイトル: {0}\nハンドル: {1}\nクラス名: {2}\nプロセス: {3}",
            ["de"] = "Titel: {0}\nHandle: {1}\nKlassenname: {2}\nProzess: {3}",
            ["fr"] = "Titre: {0}\nHandle: {1}\nNom de classe: {2}\nProcessus: {3}"
          }), ti, hw, className, process.ProcessName),
        IsLaterDisplay = false
      });


      Close();
    }
  }
}
