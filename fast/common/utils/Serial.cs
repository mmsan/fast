using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Management;
using System.Runtime.InteropServices; // 引入串口通信命名空间
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using Emgu.CV.OCR;
using fast; // 用于处理字符串编码

class Serial {
  public static string GetComPortByVidPid(string name) {
    string comPortName = null;
    var regex = new Regex(@"(VID|vid).*(?<vid>[A-Za-z0-9]{4}).*(PID|pid).*(?<pid>[A-Za-z0-9]{4})");
    var match = regex.Match(name);
    var vid = "";
    var pid = "";
    while (match.Success) {
      vid = match.Groups["vid"].Value;
      pid = match.Groups["pid"].Value;
      match = match.NextMatch();
    }

    if (!(!string.IsNullOrWhiteSpace(vid) && !string.IsNullOrWhiteSpace(pid))) {
      return name;
    }


    if (F.size(vid) == 4) vid = "vid_" + vid;
    if (F.size(pid) == 4) pid = "pid_" + pid;
    vid = vid.ToUpper();
    pid = pid.ToUpper();

    string searchString = vid + "&" + pid;

    // WMI 查询 Win32_PnPEntity 类，该类代表即插即用设备
    // 我们查找 DeviceID 包含 VID 和 PID 的设备
    // 并且其 Caption (通常包含设备名称和COM端口) 包含 "(COM"
    string query = $"SELECT * FROM Win32_PnPEntity WHERE DeviceID LIKE '%{searchString}%' AND Caption LIKE '%(COM%)%'";

    try {
      using (var searcher = new ManagementObjectSearcher(query)) {
        foreach (ManagementObject queryObj in searcher.Get()) {
          string caption = queryObj["Caption"]?.ToString();
          string deviceId = queryObj["DeviceID"]?.ToString();

          // 再次确认 DeviceID 包含 VID/PID (WMI LIKE 运算符可能不完全精确)
          if (deviceId != null && deviceId.Contains(searchString)) {
            // 从 Caption 中提取 COM 端口名称
            // Caption 示例: "USB Serial Device (COM3)"
            int comIndex = caption.LastIndexOf("(COM");
            if (comIndex > -1) {
              int endIndex = caption.IndexOf(")", comIndex);
              if (endIndex > -1) {
                comPortName = caption.Substring(comIndex + 1, endIndex - comIndex - 1);
                return comPortName; // 找到并返回第一个匹配项
              }
            }
          }
        }
      }
    } catch (ManagementException ex) {
      Console.WriteLine(string.Format(I18n.T("WMI query failed: {0}"), ex.Message));
      throw;
    } catch (Exception ex) {
      Console.WriteLine(string.Format(I18n.T("An unknown error occurred: {0}"), ex.Message));
      throw;
    }

    return comPortName;
  }


  public static string GetPidByCom(string comName) {
    if (string.IsNullOrWhiteSpace(comName)) return null;

    comName = comName.ToUpper();
    if (!comName.StartsWith("COM")) comName = "COM" + comName;

    string query = $"SELECT * FROM Win32_PnPEntity WHERE Caption LIKE '%({comName})%'";

    try {
      using (var searcher = new ManagementObjectSearcher(query)) {
        foreach (ManagementObject queryObj in searcher.Get()) {
          string deviceId = queryObj["DeviceID"]?.ToString();
          string caption = queryObj["Caption"]?.ToString();

          if (string.IsNullOrEmpty(deviceId)) continue;

          var regex = new Regex(@"VID_([0-9A-F]{4}).*PID_([0-9A-F]{4})", RegexOptions.IgnoreCase);
          var match = regex.Match(deviceId);
          if (match.Success) {
            string vid = match.Groups[1].Value.ToUpper();
            string pid = match.Groups[2].Value.ToUpper();
            return "vid_" + vid + "&pid_" + pid;
          }
        }
      }
    } catch (ManagementException ex) {
      Console.WriteLine(string.Format(I18n.T("WMI query failed: {0}"), ex.Message));
    } catch (Exception ex) {
      Console.WriteLine(string.Format(I18n.T("An unknown error occurred: {0}"), ex.Message));
    }

    return null;
  }

  static string tag = "sendSerial";

  /// <summary>Writes to a serial port, optionally skipping an absent device specified by hardware ID.</summary>
  public static bool send(string port, string data, int baudRate = 115200, int deep = 0, bool ignoreMissingPort = false) {
    if (!Regex.IsMatch(port, @"^(com|COM)")) {
      var port2 = GetComPortByVidPid(port);
      if (string.IsNullOrWhiteSpace(port2)) {
        if (!ignoreMissingPort) {
          Log.Error(string.Format(I18n.T("No matching port found: {0}"), port), tag);
        }
        return false;
      }

      port = port2;
    }

    using var serialPort = new SerialPort();
    try {
      serialPort.PortName = port; // 例如 "COM1", "COM2", "COM_USB" 等
      serialPort.BaudRate = baudRate; // 波特率，常用值如 9600, 115200
      serialPort.Parity = Parity.None; // 校验位，None (无校验), Odd (奇校验), Even (偶校验)
      serialPort.DataBits = 8; // 数据位，常用值 7 或 8
      serialPort.StopBits = StopBits.One; // 停止位，One (1位), OnePointFive (1.5位), Two (2位)

      serialPort.ReadTimeout = 500; // 读取超时，单位毫秒
      serialPort.WriteTimeout = 500; // 写入超时，单位毫秒

      serialPort.Open();

      if (Regex.IsMatch(data, @"([0-9a-fA-F]{2}([ 　]+|$))+")) {
        var ss = Regex.Split(data.Trim(), @"[ 　]+");
        byte[] bytes = new byte[ss.Length]; // 也可以发送字节数组

        for (int i = 0, n = ss.Length; i < n; i++) {
          bytes[i] = Convert.ToByte(ss[i], 16);
        }

        serialPort.Write(bytes, 0, bytes.Length);
      } else {
        serialPort.WriteLine(data);
      }
      return true;
    } catch (UnauthorizedAccessException) {
      string msg = string.Format(I18n.T("Error: serial port {0} may be in use by another program or inaccessible due to insufficient permissions"), serialPort.PortName);
      var ports = GetAvailableSerialPorts();
      if (F.size(ports) > 0) {
        msg += "\n" + string.Format(I18n.T("Available: {0}"), ports.Join(", "));
      }

      Log.Error(msg, tag);
    } catch (IOException) {
      string msg = string.Format(I18n.T("Error: serial port {0} does not exist or is disconnected; use a port name such as COM3 or hardware ID {1}"), serialPort.PortName, @"USB\VID_1A86&PID_7523");
      var ports = GetAvailableSerialPorts();
      if (F.size(ports) > 0) {
        msg += "\n" + string.Format(I18n.T("Available: {0}"), ports.Join(", "));
      }

      if (deep == 0) {
        RestartPort(serialPort);
        return send(port, data, baudRate, deep + 1);
      }

      Log.Error(msg, tag);
    } catch (ArgumentException) {
      string msg = string.Format(I18n.T("Error: serial port {0} does not exist or is disconnected; use a port name such as COM3 or hardware ID {1}"), serialPort.PortName, @"USB\VID_1A86&PID_7523");
      var ports = GetAvailableSerialPorts();
      if (F.size(ports) > 0) {
        msg += "\n" + string.Format(I18n.T("Available: {0}"), ports.Join(", "));
      }

      if (deep == 0) {
        RestartPort(serialPort);
        return send(port, data, baudRate, deep + 1);
      }

      Log.Error(msg, tag);
    } catch (Exception ex) {
      Log.Error(string.Format(I18n.T("Serial send error: {0}"), ex.Message), tag);
    }
    return false;
  }

  public static (string Vid, string Pid) GetVidPid(SerialPort port) {
    return GetVidPid(port.PortName);
  }

  public static (string Vid, string Pid) GetVidPid(string portName) {
    string vid = null, pid = null;

    using (var searcher = new ManagementObjectSearcher(
      "SELECT * FROM Win32_PnPEntity WHERE Name LIKE '%(COM%'")) {
      foreach (ManagementObject obj in searcher.Get()) {
        string name = obj["Name"]?.ToString() ?? "";
        if (name.IndexOf(portName, StringComparison.OrdinalIgnoreCase) < 0)
          continue;

        string[] ids = obj["HardwareID"] as string[];
        if (ids == null) continue;

        foreach (var id in ids) {
          if (id.Contains("VID_") && id.Contains("PID_")) {
            var parts = id.Split('&');
            foreach (var part in parts) {
              if (part.StartsWith("VID_", StringComparison.OrdinalIgnoreCase))
                vid = part.Substring(4);
              if (part.StartsWith("PID_", StringComparison.OrdinalIgnoreCase))
                pid = part.Substring(4);
            }

            return (vid, pid);
          }
        }
      }
    }

    return (vid, pid);
  }

  public static bool RestartPort(SerialPort port, string devconPath = "devcon.exe") {
    var (vid, pid) = GetVidPid(port);
    string pattern = $"*VID_{vid}*PID_{pid}*";
    if (!Run(devconPath, $"disable \"{pattern}\"")) return false;
    Thread.Sleep(1500);
    return Run(devconPath, $"enable \"{pattern}\"");
  }

  static bool Run(string file, string args) {
    try {
      var p = new Process();
      p.StartInfo = new ProcessStartInfo {
        FileName = file,
        Arguments = args,
        CreateNoWindow = true,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true
      };
      p.Start();
      p.WaitForExit();
      return p.ExitCode == 0;
    } catch {
      return false;
    }
  }

  /// <summary>
  /// 获取当前系统上所有可以访问的串口名称。
  /// "可访问" 指的是端口可以被成功打开，即没有被其他程序占用。
  /// </summary>
  /// <returns>一个包含可用串口名称的列表</returns>
  public static List<string> GetAvailableSerialPorts() {
    List<string> availablePorts = new List<string>();

    // 1. 获取系统上所有已知的串口名称
    string[] portNames = SerialPort.GetPortNames();

    if (portNames.Length == 0) {
      return availablePorts; // 返回空列表
    }


    foreach (string portName in portNames) {
      using (SerialPort serialPort = new SerialPort(portName)) {
        try {
          serialPort.Open();
          availablePorts.Add(portName + $" - {GetPidByCom(portName)}");
        } catch (Exception) {
        }
      }
    }

    return availablePorts;
  }
}
