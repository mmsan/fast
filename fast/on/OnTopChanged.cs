using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using fast.cmds;
using fast.utils;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast.on {
  /// <summary>
  /// 焦点窗口发生改变
  /// </summary>
  static class OnTopChanged {
    private static FocusCmdContentBean top;
    public static IntPtr topHwnd;


    public static DateTime changedInputLanguageTimeLast = DateTime.MinValue;


    public static void On() {
      top = App.topWindow;

      topHwnd = new IntPtr(int.Parse(top.hwnd));


      if (App.isPc) {
        idea();
      }


      //      勾选允许每个窗口使用不同输入法
      //      backInputLanguage();
    }

    /// <summary>
    /// 恢复输入法
    /// </summary>
    public static void backInputLanguage() {
      if (App.windowChineseInput.ContainsKey(topHwnd)) {
        if (App.windowChineseInput[topHwnd] != F.IsTopChineseInput()) {
          ChangInput();
        }
      } else if (F.IsTopChineseInput()) {
        ChangInput();
      }
    }

    private static void ChangInput() {
      if (
        !top.className.Equals("MultitaskingViewFrame") &&
        !top.className.Equals("ForegroundStaging") &&
        !top.className.StartsWith("HwndWrapper[DefaultDomain")) // alt tab 切换窗口
      {
        changedInputLanguageTimeLast = DateTime.Now;
        if (App.windowChineseInput.ContainsKey(topHwnd) && App.windowChineseInput[topHwnd]) {

          WindowHelper.ChangeInputLanguageToChinese(App.topHwnd);
        } else {
          WindowHelper.ChangeInputLanguageToEnglish(App.topHwnd);
        }
      }
    }

    /// <summary>
    /// idea  ➞ 自动全屏
    /// </summary>
    static void idea() {
      if (top.process == "idea64") {
        var parentHwnd = WindowApi.GetParent(new IntPtr(int.Parse(top.hwnd)));

        if (parentHwnd != IntPtr.Zero) return;

        var isEditWindow = top.title.Contains(".") && top.title.Contains(" - ");
        if (!isEditWindow) return;


        WindowApi.RECT rect = new WindowApi.RECT();
        WindowApi.GetWindowRect(new IntPtr(int.Parse(top.hwnd)), ref rect);


        var isFull = false;

        foreach (var e in App.screenRects) {
          if (Math.Abs(rect.Top - e.Top) < 2 && Math.Abs(rect.Left - e.Left) < 2) {
            isFull = true;
            break;
          }
        }

        if (!isFull) {
          Runner.aThread = () => {
            //            Thread.Sleep(300);
            //            InputKeys.Input("f11");
          };

        }

      }
    }



    static string GetTitle(IntPtr hWnd) {
      var t = WindowApi.GetTitle(hWnd);
      if (t != "") {
        return t;
      }

      var parent = WindowApi.GetParent(hWnd);

      if (parent != IntPtr.Zero) {

        return GetTitle(parent);

      }

      return "";
    }
  }
}
