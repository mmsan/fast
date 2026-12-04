using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace fast.utils
{
  public class PrimaryScreen
  {
    #region Win32 API  

    [DllImport("user32.dll")]
    static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindowDC(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    static extern int GetDeviceCaps(
      IntPtr hdc, // handle to DC  
      int nIndex // index of capability  
    );

    [DllImport("user32.dll", EntryPoint = "ReleaseDC")]
    static extern IntPtr ReleaseDC(IntPtr hWnd, IntPtr hDc);

    #endregion

    #region DeviceCaps常量  

    const int HORZRES = 8;
    const int VERTRES = 10;
    const int LOGPIXELSX = 88;
    const int LOGPIXELSY = 90;
    const int DESKTOPVERTRES = 117;
    const int DESKTOPHORZRES = 118;

    #endregion

    #region 属性  

    /// <summary>  
    /// 获取屏幕分辨率当前物理大小  
    /// </summary>  
    public static Size WorkingArea(IntPtr hwnd)
    {
      IntPtr hdc = GetDC(hwnd);
      Size size = new Size();
      size.Width = GetDeviceCaps(hdc, HORZRES);
      size.Height = GetDeviceCaps(hdc, VERTRES);
      ReleaseDC(IntPtr.Zero, hdc);
      return size;
    }

    /// <summary>  
    /// 获取屏幕分辨率当前物理大小  主显示器
    /// </summary>  
    public static Size WorkingArea()
    {
      return WorkingArea(IntPtr.Zero);
    }

    /// <summary>  
    /// 当前系统DPI_X 大小 一般为96  
    /// </summary>  
    public static int DpiX(IntPtr hwnd)
    {
      IntPtr hdc = GetWindowDC(hwnd);
      int DpiX = GetDeviceCaps(hdc, LOGPIXELSX);
      ReleaseDC(hwnd, hdc);
      return DpiX;
    }

    /// <summary>  
    /// 当前系统DPI_X 大小 一般为96  主显示器
    /// </summary>  
    public static int DpiX()
    {
      return DpiX(IntPtr.Zero);
    }

    /// <summary>  
    /// 当前系统DPI_Y 大小 一般为96  
    /// </summary>  
    public static int DpiY(IntPtr hwnd)
    {
      IntPtr hdc = GetDC(hwnd);
      int DpiX = GetDeviceCaps(hdc, LOGPIXELSY);
      ReleaseDC(IntPtr.Zero, hdc);
      return DpiX;
    }

    /// <summary>  
    /// 当前系统DPI_Y 大小 一般为96  主显示器
    /// </summary>  
    public static int DpiY()
    {
      return DpiY(IntPtr.Zero);
    }

    /// <summary>  
    /// 获取真实设置的桌面分辨率大小  
    /// </summary>  
    public static Size DESKTOP(IntPtr hwnd)
    {
      IntPtr hdc = GetDC(hwnd);
      Size size = new Size();
      size.Width = GetDeviceCaps(hdc, DESKTOPHORZRES);
      size.Height = GetDeviceCaps(hdc, DESKTOPVERTRES);
      ReleaseDC(IntPtr.Zero, hdc);
      return size;
    }

    /// <summary>  
    /// 获取真实设置的桌面分辨率大小  主显示器
    /// </summary>  
    public static Size DESKTOP()
    {
      return DESKTOP(IntPtr.Zero);
    }

    /// <summary>  
    /// 获取宽度缩放百分比  
    /// </summary>  
    public static float ScaleX(IntPtr hwnd)
    {
      IntPtr hdc = GetDC(hwnd);
      int t = GetDeviceCaps(hdc, DESKTOPHORZRES);
      int d = GetDeviceCaps(hdc, HORZRES);
      float ScaleX = (float) GetDeviceCaps(hdc, DESKTOPHORZRES) / (float) GetDeviceCaps(hdc, HORZRES);
      ReleaseDC(IntPtr.Zero, hdc);
      return ScaleX;
    }

    /// <summary>  
    /// 获取宽度缩放百分比  主显示器
    /// </summary>  
    public static float ScaleX()
    {
      return ScaleX(IntPtr.Zero);
    }

    /// <summary>  
    /// 获取高度缩放百分比  
    /// </summary>  
    public static float ScaleY(IntPtr hwnd)
    {
      IntPtr hdc = GetDC(hwnd);
      float ScaleY = (float) (float) GetDeviceCaps(hdc, DESKTOPVERTRES) / (float) GetDeviceCaps(hdc, VERTRES);
      ReleaseDC(IntPtr.Zero, hdc);
      return ScaleY;
    }

    /// <summary>  
    /// 获取高度缩放百分比  主显示器
    /// </summary>  
    public static float ScaleY()
    {
      return ScaleY(IntPtr.Zero);
    }

    #endregion






    [DllImport("user32.dll")]
    internal static extern bool SetProcessDPIAware();



    private static double m_dipCcale = 1.0;

    /// <summary>
    /// 得到dpi的比率
    /// </summary>
    /// <returns></returns>
    public static double GetDipScale() {
      if (m_dipCcale == -1.0) {
        m_dipCcale = 1.0;
        try {
          SetProcessDPIAware();  //重要
          IntPtr screenDC = GetDC(IntPtr.Zero);
          int dpi_x = GetDeviceCaps(screenDC, /*DeviceCap.*/LOGPIXELSX);
          m_dipCcale = dpi_x / 96.0;//横向系数
          ReleaseDC(IntPtr.Zero, screenDC);
        } catch (Exception) {
          //throw;
          //没有管理员权限就获取不到了
        }
      }
      return m_dipCcale;
    }
  }
}