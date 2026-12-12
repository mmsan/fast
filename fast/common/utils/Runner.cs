using System;
using System.Threading;
using System.Windows;

namespace fast.utils {

  /// <summary>
  /// 通过赋值的方式调用(lamda)
  /// </summary>
  public static class Runner {
    public static bool isDebug;

    public delegate void Handler();
    public delegate void UIHandler(Window window);

    /// <summary>
    /// 执行=号右边的lamda 并捕获异常
    /// </summary>
    public static Handler aTry {
      private get { return null; }
      set {
        try {
          value();
        } catch (Exception) {
          if (isDebug) {
            var where =
                value.Target.ToString()
                    .Substring(0,
                        value.Target.ToString().IndexOf("+"))
                + "."
                + value.Method.Name.Substring(
                    value.Method.Name.IndexOf("<") + 1,
                    value.Method.Name.IndexOf(">") - 1
                    );
            throw;
          }
        }
      }
    }


    public static Handler aThreadInPool {
      private get { return null; }
      set {
        // ThreadPool.QueueUserWorkItem((object o) => {
        //   value();
        // });
        new Thread(() => {
          value();
        }) {
          IsBackground = true
        }.Start();
      }
    }
    public static Handler aThread {
      private get { return null; }
      set {
        new Thread(() => {
          try {
            value();
          } catch (Exception e) {
            Log.Error(e,"threadErr",null,true);
          } 
        }) {
          IsBackground = true
        }.Start();
      }
    }
    public static Handler aThreadHigh {
      private get { return null; }
      set {
        new Thread(() => {
          try {
            value();
          } catch (OperationCanceledException) {
          } catch (Exception e) {
            Log.Error(e,"threadErr",null,true);
          } 
        }) {
          Priority = ThreadPriority.Highest,
          IsBackground = true
        }.Start();
      }
    }

    /// <summary>
    /// 开启一个处理界面的线程
    /// </summary>
    /// <param name="window"></param>
    /// <param name="handler"></param>
    public static void ThreadUI(Window window, Handler handler) {
      aThreadHigh = () => {
        window?.Dispatcher.Invoke(() => {
          handler();
        });
      };
    }



    /// <summary>
    /// 线程池界面的线程
    /// </summary>
    /// <param name="window"></param>
    /// <param name="handler"></param>
    public static void ThreadPoolUI(Window window, Handler handler) {
      aThreadInPool = () => {
        window?.Dispatcher.Invoke(() => {
          handler();
        });
      };
    }


    static Runner() {
#if DEBUG
            isDebug = false;
#endif
    }
  }
}
