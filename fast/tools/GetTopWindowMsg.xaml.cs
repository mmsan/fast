using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using fast;
using fast.cmds;
using App = fast.App;
using ResultBean = fast.utils.ResultBean;
using WindowApi = fast.utils.WindowApi;

namespace getMousePoint {
  /// <summary>
  /// GetMousePoint.xaml 的交互逻辑
  /// </summary>
  [Tool(Name = "顶部 窗口(标题 句柄 进程名) <获取句柄>", NameTranslations = nameof(GetTopWindowMsg.CommandNames), IsUseForTopWindow = true)]
  public partial class GetTopWindowMsg : Window {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "맨 위 창(제목 핸들 프로세스이름) <핸들가져오기>",
      ["en"] = "Top window(title handle processName) <GetHandle>",
      ["zh-CN"] = "顶部 窗口(标题 句柄 进程名) <获取句柄>",
      ["zh-TW"] = "頂部 視窗(標題 控制代碼 處理程序名) <取得控制代碼>",
      ["es"] = "Superior ventana(título identificador nombreProceso) <ObtenerIdentificador>",
      ["ja"] = "最前面 ウィンドウ(タイトル ハンドル プロセス名) <ハンドル取得>",
      ["de"] = "Vordergrund Fenster(Titel Handle Prozessname) <HandleErmitteln>",
      ["fr"] = "Premier plan fenêtre(titre identifiant nomProcessus) <ObtenirIdentifiant>",
    };

    public GetTopWindowMsg() {
      InitializeComponent();
      Loaded += _Load;

      var point = System.Windows.Forms.Control.MousePosition;
      Left = point.X/App.screenScaleSys - Width / 2.0;
      Top = point.Y/App.screenScaleSys - Height / 2.0;
    }

    private void _Load(object sender, EventArgs e) {

      this.Hide();


      var lastHwnd = IntPtr.Zero;




      // 最多等5秒
      for (int i = 0; i < 100; i++) {
        var hWnd = WindowApi.GetForegroundWindow();
        if (lastHwnd != hWnd) {
          lastHwnd = hWnd;

          hwnds.Clear();
          titles.Clear();


          GetTopParentTitle(hWnd);

          var ti = "";
          foreach (var t in titles) {
            if (ti == "") {
              ti += t;
            }
            else {
              ti += '→' + t;
            }

          }

          if (ti.Equals("MsgBox")) {
            continue;
          }

          var hw = "";
          foreach (var hwnd in hwnds) {
            if (hw == "") {
              hw += hwnd;
            }
            else {
              hw += '→' + hwnd;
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
          }), ti, hw, className, process.ProcessName + " " + MarkdownRenderer.copyUi(process.ProcessName)),
            IsLaterDisplay = false
          });


          break;


        }
        Thread.Sleep(50);

      }

      Close();


    }



    List<string> titles = new List<string>();
    List<string> hwnds = new List<string>();

    public void GetTopParentTitle(IntPtr hWnd) {
      var t = WindowApi.GetTitle(hWnd);
      if (t != "") {
        titles.Add(t);
      }
      hwnds.Add(hWnd.ToString());

      var parent = WindowApi.GetParent(hWnd);


      if (parent != IntPtr.Zero) {

        GetTopParentTitle(parent);

      }

    }
  }
}
