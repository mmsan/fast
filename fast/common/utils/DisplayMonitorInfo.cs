using System;
using System.Collections.Generic;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using fast;
using ServiceStack.Text;

public class DisplayMonitorInfo {
  // --- P/Invoke 结构体和函数定义 ---

  // DISPLAY_DEVICE 结构体
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
  public struct DISPLAY_DEVICE {
    public int cb;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string DeviceName;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string DeviceString;

    public int StateFlags;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string DeviceID;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string DeviceKey;

    public DISPLAY_DEVICE() {
      cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
      DeviceName = new string(new char[32]);
      DeviceString = new string(new char[128]);
      DeviceID = new string(new char[128]);
      DeviceKey = new string(new char[128]);
    }
  }

  // EnumDisplayDevices 函数
  [DllImport("user32.dll", CharSet = CharSet.Auto)]
  public static extern bool EnumDisplayDevices(
    string lpDevice,
    uint iDevNum,
    ref DISPLAY_DEVICE lpDisplayDevice,
    uint dwFlags
  );

  // RECT 结构体
  [StructLayout(LayoutKind.Sequential)]
  public struct RECT {
    public int left;
    public int top;
    public int right;
    public int bottom;
  }

  // MONITORINFOEX 结构体
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
  public struct MONITORINFOEX {
    public int cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public uint dwFlags;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
    public string szDevice; // 设备名称

    public MONITORINFOEX() {
      cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));
      rcMonitor = new RECT();
      rcWork = new RECT();
      dwFlags = 0;
      szDevice = new string(new char[32]);
    }
  };

  // GetMonitorInfo 函数
  // 明确使用 CharSet.Unicode
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

  // MonitorEnumProc 委托
  public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

  // EnumDisplayMonitors 函数
  [DllImport("user32.dll")]
  public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

  // --- 实际逻辑 ---

  public static List<MonitorInfo> GetConnectedMonitors() {
    List<MonitorInfo> monitors = new List<MonitorInfo>();
    // 回调函数

    bool MonitorEnum(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData) {
      MONITORINFOEX monitorInfoEx = new MONITORINFOEX();
      monitorInfoEx.cbSize = Marshal.SizeOf(typeof(MONITORINFOEX));

      if (GetMonitorInfo(hMonitor, ref monitorInfoEx)) {
        string deviceName = monitorInfoEx.szDevice;
        

        MonitorInfo currentMonitor = new MonitorInfo {
          DeviceName = deviceName,
          MonitorArea = monitorInfoEx.rcMonitor,
          WorkArea = monitorInfoEx.rcWork,
          IsPrimary = (monitorInfoEx.dwFlags & 1) == 1,
          HMonitor = hMonitor
        };

        Match match = Regex.Match(deviceName, @"DISPLAY(\d+)");
        if (match.Success && int.TryParse(match.Groups[1].Value, out int displayNum)) {
          currentMonitor.Number = displayNum;
        }



        // 获取显示设备信息
        DISPLAY_DEVICE d = new DISPLAY_DEVICE();
        d.cb = Marshal.SizeOf(d);
        if (EnumDisplayDevices(deviceName, 0, ref d, 0))
        {
          string deviceId = d.DeviceID; // e.g., DISPLAY\BNQ801B\...

          // 提取硬件 ID，例如 BNQ801B
          string[] parts = deviceId.Split('\\');
          if (parts.Length > 1)
          {
            string hwid = parts[1]; // BNQ801B
            currentMonitor.Model = GetMonitorModelFromWmi(hwid);
          }
        }

        monitors.Add(currentMonitor);
      }

      return true; // 继续枚举
    }

    EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, MonitorEnum, IntPtr.Zero);

    // 按照 WindowsDisplayNumber 排序，如果存在的话
    monitors.Sort((a, b) => { return a.Number.CompareTo(b.Number); });
    return monitors;
  }


  static string GetMonitorModelFromWmi(string hardwareId)
  {
    try
    {
      using (var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorID"))
      {
        foreach (ManagementObject mo in searcher.Get())
        {
          string instanceName = (string)mo["InstanceName"];
          if (instanceName.Contains(hardwareId))
          {
            ushort[] nameArray = (ushort[])mo["UserFriendlyName"];
            var sb = new StringBuilder();
            foreach (ushort ch in nameArray)
            {
              if (ch == 0) break;
              sb.Append((char)ch);
            }
            return Regex.Replace(sb.ToString(), @"^.*\s", "");
          }
        }
      }
    }
    catch (Exception ex)
    {
      return $"Error: {ex.Message}";
    }

    return "Unknown";
  } 
  static string DecodeUInt16Array(UInt16[] data)
  {
    if (data == null)
      return string.Empty;

    return new string(data
      .TakeWhile(v => v != 0)  // 去除填充的0
      .Select(v => (char)v)
      .ToArray());
  }

  static string GetWmiString(ushort[] chars) {
    if (chars == null) return "";
    StringBuilder sb = new StringBuilder();
    foreach (ushort c in chars) {
      if (c == 0) break;
      sb.Append((char)c);
    }

    return sb.ToString();
  }
}

public class MonitorInfo {
  public int Number { get; set; } // 使用可空类型，以防解析失败
  public string Model { get; set; } // 型号
  public string DeviceName { get; set; } // \\.\DISPLAY1 这样的名称
  public string DeviceString { get; set; } // 友好名称，例如 "通用即插即用监视器"
  public DisplayMonitorInfo.RECT MonitorArea { get; set; }
  public DisplayMonitorInfo.RECT WorkArea { get; set; }
  public bool IsPrimary { get; set; }
  public IntPtr HMonitor { get; set; } // HMONITOR handle
}