using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using fast;
using Microsoft.Win32;

namespace fast.sys {
public abstract class MonitorControl {
  /// <summary>Indicates whether display mutations are allowed in the current runtime mode.</summary>
  internal static bool CanMutateInCurrentMode => true;
  // 导入 Windows API 函数
  [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR")]
  public static extern bool GetPhysicalMonitorsFromHMONITOR(
    IntPtr hMonitor,
    uint dwPhysicalMonitorArraySize,
    [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray
  );

  [DllImport("dxva2.dll", EntryPoint = "DestroyPhysicalMonitors")]
  public static extern bool DestroyPhysicalMonitors(
    uint dwPhysicalMonitorArraySize,
    [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray
  );

  [DllImport("dxva2.dll", EntryPoint = "SetVCPFeature")]
  private static extern bool SetVCPFeatureNative(
    IntPtr hPhysicalMonitor,
    byte bVCPCode,
    uint dwNewValue
  );

  /// <summary>Sets a monitor feature only when display mutations are allowed.</summary>
  public static bool SetVCPFeature(IntPtr hPhysicalMonitor, byte bVCPCode, uint dwNewValue) {
    return CanMutateInCurrentMode && SetVCPFeatureNative(hPhysicalMonitor, bVCPCode, dwNewValue);
  }


  // GetMonitorBrightness: 获取显示器亮度
  [DllImport("dxva2.dll", EntryPoint = "GetMonitorBrightness", SetLastError = true)]
  public static extern bool GetMonitorBrightness(
    IntPtr hMonitor,
    out uint pdwMinimumBrightness,
    out uint pdwCurrentBrightness,
    out uint pdwMaximumBrightness
  );


  // 结构体定义
  [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
  public struct PHYSICAL_MONITOR {
    public IntPtr hPhysicalMonitor;

    [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
    public string szPhysicalMonitorDescription;
  }

  // 亮度 VCP 代码
  private const byte VCP_CODE_BRIGHTNESS = 0x10;
  public static List<MonitorInfo> connectedMonitors = new List<MonitorInfo>();

  public static void SetMonitorBrightness(string number, int brightness) {
    if (!CanMutateInCurrentMode) return;
    var m = getMonitor(number);
    if (m == IntPtr.Zero) return;
    if (brightness < 0) brightness = 0;
    if (brightness > 100) brightness = 100;

    PHYSICAL_MONITOR[] physicalMonitors = new PHYSICAL_MONITOR[1];
    if (!GetPhysicalMonitorsFromHMONITOR(m, 1, physicalMonitors)) {
      return;
    }

    try {
      IntPtr hPhysicalMonitor = physicalMonitors[0].hPhysicalMonitor;

      uint minimumBrightness;
      uint currentBrightness;
      uint maximumBrightness;
      uint targetBrightness = (uint)brightness;

      if (GetMonitorBrightness(hPhysicalMonitor, out minimumBrightness, out currentBrightness, out maximumBrightness) &&
          maximumBrightness > minimumBrightness) {
        targetBrightness = minimumBrightness + (uint)((maximumBrightness - minimumBrightness) * brightness / 100.0);
      }

      for (var i = 0; i < 3; i++) {
        if (SetVCPFeature(hPhysicalMonitor, VCP_CODE_BRIGHTNESS, targetBrightness)) {
          break;
        }

        Thread.Sleep(30);
      }
    } finally {
      DestroyPhysicalMonitors(1, physicalMonitors);
    }
  }


  public static void SetMonitorBrightness(int brightness) {
    if (!CanMutateInCurrentMode) return;
    foreach (var e in allMonitors()) {
      SetMonitorBrightness(e.Model, brightness);
    }
  }

  public static IntPtr getMonitor(string numberOrModel) {
    MonitorInfo m = null;
    if (Regex.IsMatch(numberOrModel, @"^\d+$")) {
      m = allMonitors().Find(v => v.Number == Convert.ToInt32(numberOrModel));
    } else {
      m = allMonitors().Find(v => string.Equals(v.Model, numberOrModel, StringComparison.CurrentCultureIgnoreCase));
    }

    if (m == null) {
      string all = "";
      foreach (var e in allMonitors()) {
        if (!string.IsNullOrEmpty(all)) all += "\n";

        var primary = e.IsPrimary ? " //" + PrimaryMonitorLabel() + "//" : "";
        all +=
          $"**{e.Number}** {e.Model} {MonitorAreaLabel()}: ({e.WorkArea.left}, {e.WorkArea.top}) - ({e.WorkArea.right}, {e.WorkArea.bottom}){primary}";
      }

      var message = string.Format(I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "밝기를 설정할 수 없습니다: 모니터 {0}을(를) 찾을 수 없습니다\n{1}", ["en"] = "Could not set brightness: monitor {0} was not found\n{1}",
        ["zh-CN"] = "亮度设置失败: 未找到编号为 {0} 的显示器\n{1}",
        ["zh-TW"] = "亮度設定失敗: 找不到編號為 {0} 的顯示器\n{1}",
        ["es"] = "No se pudo ajustar el brillo: no se encontró el monitor {0}\n{1}",
        ["ja"] = "明るさを設定できませんでした: モニター {0} が見つかりません\n{1}",
        ["de"] = "Helligkeit konnte nicht eingestellt werden: Monitor {0} wurde nicht gefunden\n{1}",
        ["fr"] = "Impossible de régler la luminosité : moniteur {0} introuvable\n{1}"
      }), numberOrModel, all);
      throw new SilenceException(message, "getMonitor" + numberOrModel);
    }

    return m.HMonitor;
  }

  public static void clear() {
    connectedMonitors?.Clear();
    allMonitors();
  }

  public static List<MonitorInfo> allMonitors() {
    if (connectedMonitors == null || connectedMonitors.Count == 0)
      connectedMonitors = DisplayMonitorInfo.GetConnectedMonitors();
    return connectedMonitors;
  }

  public static uint GetMonitorBrightness(string numberOrModel) {
    var m = getMonitor(numberOrModel);

    PHYSICAL_MONITOR[] physicalMonitors = new PHYSICAL_MONITOR[1];
    uint currentValue = 0;

    uint maximumValue = 0;

    if (GetPhysicalMonitorsFromHMONITOR(m, 1, physicalMonitors)) {
      IntPtr hPhysicalMonitor = physicalMonitors[0].hPhysicalMonitor;
      GetMonitorBrightness(hPhysicalMonitor, out _, out currentValue, out maximumValue);
      if (maximumValue == 0) {
        GetMonitorBrightness(hPhysicalMonitor, out _, out currentValue, out maximumValue);
        if (maximumValue == 0) {
          GetMonitorBrightness(hPhysicalMonitor, out _, out currentValue, out maximumValue);
          if (maximumValue == 0) {
            GetMonitorBrightness(hPhysicalMonitor, out _, out currentValue, out maximumValue);
          }
        }
      } 
   
      DestroyPhysicalMonitors(1, physicalMonitors);
    }

    return currentValue;
  }

  public static string GetMonitorBrightness() {
    string all = "";
    foreach (var e in allMonitors()) {
      if (!string.IsNullOrEmpty(all)) all += "\n";

      var primary = e.IsPrimary ? " //" + PrimaryMonitorLabel() + "//" : "";
      all +=
        $"**{e.Number}** {e.Model} {GetMonitorBrightness(e.Model)} //{MonitorAreaLabel()}: ({e.WorkArea.left}, {e.WorkArea.top}) - ({e.WorkArea.right}, {e.WorkArea.bottom})//{primary}";
    }

    return all;
  }

  /// <summary>Returns the current-locale label for the primary monitor.</summary>
  private static string PrimaryMonitorLabel() {
    return I18n.TLong(new Dictionary<string, string> {
      ["ko"] = "주 모니터", ["en"] = "primary monitor", ["zh-CN"] = "主显示器", ["zh-TW"] = "主要顯示器",
      ["es"] = "monitor principal", ["ja"] = "プライマリモニター",
      ["de"] = "Hauptmonitor", ["fr"] = "moniteur principal"
    });
  }

  /// <summary>Returns the current-locale label for a monitor's screen area.</summary>
  private static string MonitorAreaLabel() {
    return I18n.TLong(new Dictionary<string, string> {
      ["ko"] = "영역", ["en"] = "Area", ["zh-CN"] = "区域", ["zh-TW"] = "區域",
      ["es"] = "Área", ["ja"] = "領域", ["de"] = "Bereich", ["fr"] = "Zone"
    });
  }


  // 导入 user32.dll 的 SendMessage 函数
  [DllImport("user32.dll", SetLastError = true)]
  static extern IntPtr SendMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

  // 广播消息：所有窗口
  static readonly IntPtr HWND_BROADCAST = new IntPtr(0xFFFF);

  // 消息类型：系统命令
  const uint WM_SYSCOMMAND = 0x0112;

  // 指令参数：关闭显示器
  const int SC_MONITORPOWER = 0xF170;

  // 参数值
  // -1：打开显示器
  //  1：节能（关闭）
  //  2：关闭显示器（推荐）
  public static void TurnOffDisplay() {
    if (!CanMutateInCurrentMode) return;
    SendMessage(HWND_BROADCAST, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)2);
  }

  public static void TurnOnDisplay() {
    if (!CanMutateInCurrentMode) return;
    SendMessage(HWND_BROADCAST, WM_SYSCOMMAND, (IntPtr)SC_MONITORPOWER, (IntPtr)(-1));
  }
}
}
