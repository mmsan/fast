using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using fast.loader;
using fast.sys;
using fast.tools;
using fast.utils;
using FastGrpc;
using JiebaNet.Segmenter.Common;
using log4net;
using Newtonsoft.Json.Linq;
using ServiceStack.Text;
using InputKeys = fast.utils.InputKeys;
using Js = fast.loader.Js;
using Json = fast.utils.Json;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast.proto {
  internal class EmitHandler {
    /// <summary>Advertises the memory-only temporary info path before Node sends sensitive content.</summary>
    public void temporaryInfoCapabilities(string request, Dictionary<string, object> response) {
      void help() { Log.Info("temporaryInfoCapabilities: returns supported=true for memory-only __temp previews.", "", "", true); }
      if (isHelp(request)) { help(); return; }
      response["supported"] = true;
    }

    /// <summary>Reads verified script configuration over the existing authenticated Node session.</summary>
    public void scriptConfiguration(string request, Dictionary<string, object> response) {
      response["error"] = "ConfigurationRuntimeUpgradeRequired"; // Old metadata/storage authority is intentionally removed.
    }

    /// <summary>Node can request a native picker/preview, never write, install or alter script metadata.</summary>
    public void scriptPackage(string request, Dictionary<string, object> response) {
      try {
        if (request == null || request.Length > 32768) throw new InvalidDataException();
        var body = ScriptConfigurationService.ParseObject(request);
        if (!Js.IsCredentialSession(body["session"]?.Value<string>()) ||
            !new[] { "open", "save", "status" }.Contains(body["operation"]?.Value<string>()) ||
            body.Properties().Any(property => property.Name != "operation" && property.Name != "session" && property.Name != "file" && property.Name != "requestId") ||
            body["file"] != null && body["file"].Type != JTokenType.String && body["file"].Type != JTokenType.Null)
          throw new InvalidDataException();
        var file = body["file"]?.Value<string>();
        if (file != null && (file.Length > 32767 || file.IndexOf('\0') >= 0)) throw new InvalidDataException();
        var operation = body["operation"]?.Value<string>();
        if (operation == "status") {
          if (string.IsNullOrWhiteSpace(file) || body["requestId"]?.Type != JTokenType.String ||
              !Regex.IsMatch(body["requestId"].Value<string>(), @"^[a-f0-9]{32}$")) throw new InvalidDataException();
          var result = ScriptPackageService.SingleExportStatus(file, body["requestId"].Value<string>());
          response["status"] = result["status"].Value<string>();
          response["issues"] = ((JArray)result["issues"]).Select(issue => new Dictionary<string, object> {
            ["kind"] = issue["kind"].Value<string>(), ["path"] = issue["path"].Value<string>(), ["line"] = issue["line"].Value<int>()
          }).ToArray();
          return;
        }
        if (body["requestId"] != null) throw new InvalidDataException();
        if (operation == "save") {
          if (string.IsNullOrWhiteSpace(file)) throw new InvalidDataException();
          var session = body["session"].Value<string>();
          response["reused"] = ScriptPackageService.BeginSingleExport(file, () => Js.IsCredentialSession(session), out var requestId);
          response["requestId"] = requestId;
          response["directSave"] = true;
        } else ScriptPackageWindow.OpenExport(file);
        response["opened"] = true;
      } catch {
        response.Clear(); response["error"] = "ScriptPackagePreviewUnavailable";
      }
    }

    public void getCom(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取串口设备列表
                    无参数
                    返回 names: 串口设备名称列表
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      List<string> ls = new List<string>();
      string query = "SELECT * FROM Win32_PnPEntity WHERE PNPClass = 'Ports'";
      using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(query)) {
        var hardInfos = searcher.Get();
        foreach (var hardInfo in hardInfos) {
          string caption = hardInfo.Properties["Caption"].Value.ToString();
          ls.Add(caption);
        }
      }

      response["names"] = ls;
    }


    public void shiftHome(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  选择光标到当前行首的文本
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      ShiftSpace.ShiftHome();
    }


    public void ctrlJ(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  执行主程序 Ctrl+J / F24 处理
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      App.mainWindow.handleF13(true);
    }

    public void setVoice(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  设置语音文件
                    path: 语音文件路径
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      F.setVoice(get(request, "path"));
    }


    public void ctrlShiftJ(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  打开主窗口并聚焦命令输入框
                    isFromRelease: 是否从 release 调用 (可选，存在该字段即启用被动打开模式)
                    cmd: 需要填入输入框并选中的命令 (可选)
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.RunUI(() => {
        App.mainWindow.Open();
        App.mainWindow.CmdTextBox.Focus();
        if (request.Contains("isFromRelease")) {
          App.mainWindow.isOpenPassive = true;
          var cmd = get(request, "cmd", "");
          if (!string.IsNullOrWhiteSpace(cmd)) {
            F.RunUI(() => {
              App.mainWindow.CmdTextBox.Text = cmd;
              App.mainWindow.CmdTextBox.SelectAll();
            });
          }
        }
      });
    }

    static object toastLock = new object();
    static long lastToastTid = 0;
    public void showToast(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  设置主程序消息
                    tid: 消息顺序编号，较旧的消息会被忽略
                    msg: 消息文本
                    isError: 是否为错误消息
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var tid = getLong(request, "tid");
      lock (toastLock) {
        var text = get(request, "msg");
        if (lastToastTid > tid || (lastToastTid == tid && string.IsNullOrWhiteSpace(text))) return;
        lastToastTid = tid;
        text = F.RemoveFromFileTag(text, out var fromFile);

        App.mainWindow.showToast(text, getBool(request, "isError"), fromFile);
      }
    }

    public void getColor(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取屏幕坐标颜色
                    x: X 坐标；也可以传逗号分隔的多个坐标
                    y: Y 坐标；多坐标时数量需与 x 一致
                    返回 r、g、b: 单个颜色值或颜色值列表
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var req = Json.ToDict(request);
      if (req["x"] is string xStr && xStr.Contains(",")) {
        var xs = Regex.Split(xStr, @"\s*,\s*");
        var ys = Regex.Split(req["y"] as string, @"\s*,\s*");

        List<int> rs = new List<int>();
        List<int> gs = new List<int>();
        List<int> bs = new List<int>();


        for (var i = 0; i < F.size(xs); i++) {
          var x = xs[i];
          var y = ys[i];

          Point pt = new Point(int.Parse(x), int.Parse(y));
          Color cl = WindowApi.GetColor(pt);
          rs.Add(cl.R);
          gs.Add(cl.G);
          bs.Add(cl.B);
        }

        response["r"] = rs;
        response["g"] = gs;
        response["b"] = bs;
        return;
      }

      {
        Point pt = new Point(getInt(req, "x"), getInt(req, "y"));
        Color cl = WindowApi.GetColor(pt);
        response["r"] = cl.R;
        response["g"] = cl.G;
        response["b"] = cl.B;
      }
    }

    static long lastTipTid = 0;
    static object setTipLock = new object();

    public void tip(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  设置命令提示
                    tid: 提示顺序编号，较旧的提示会被忽略
                    text: 提示文本，可以为空
                    isError: 是否为错误提示 (可选，默认 false)
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var tid = getLong(request, "tid");
      lock (setTipLock) {
        var text = get_(request, "text");
        if (lastTipTid > tid || (lastTipTid == tid && string.IsNullOrWhiteSpace(text))) return;
        lastTipTid = tid;
        App.mainWindow.setCmdTip(text, getBool_(request, "isError"));
      }
    }

    static object hidLock = new object();

    public void sendSerial(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  发送串口数据
                    port: 串口名称，例如 COM6
                    data: 十六进制字节或普通字符串，例如 00 01 0A
                    baudRate: 波特率 (可选，默认 115200)
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var req = Json.ToDict(request);
      if (!req.ContainsKey("port") || string.IsNullOrWhiteSpace((string)req["port"])) {
        throw new Exception("port 不能为空");
      }


      if (!req.ContainsKey("data") || string.IsNullOrWhiteSpace((string)req["data"])) {
        throw new Exception("data 不能为空");
      }


      var port = (string)req["port"];
      var data = (string)req["data"];
      bool ignoreMissingPort = req.TryGetValue("ignoreMissingPort", out var ignore) && ignore is true;
      lock (hidLock) {
        req.TryGetValue("baudRate", out object rate);
        int baudRate = rate == null ? 115200 : Convert.ToInt32(rate);
        if (!Serial.send(port, data, baudRate, ignoreMissingPort: ignoreMissingPort)) {
          response["sent"] = false;
        }
      }
    }

    private static bool isHelp(string request, bool treatEmptyAsHelp = false) {
      return request is "?" or "help" || (treatEmptyAsHelp && (string.IsNullOrWhiteSpace(request) || request == "{}"));
    }


    public void updateNoteToRemote(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                    热更新已修改的笔记
                      title: 笔记标题
                    """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      // refresh note tip
        var title = get(request, "title");
        if (!string.IsNullOrWhiteSpace(title)) {
          if (Note.cmdsByTitle.ContainsKey(title)) Note.cmdsByTitle[title].Select();
        }
      }


    static DateTime timeWatchMenory = DateTime.Now;


    // __isFastRunning 不再持久化到 SQLite，以下旧的写入同步状态暂时保留注释。
    // static bool hasInitDb = false;
    // static object initDb = new object();

    static bool isCheckedMemory = false;

    public void isLiveJs(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  更新 JavaScript 服务存活状态
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Js.refreshTimeJsServer = DateTime.Now;
      Js.setJsRunning();
      // __isFastRunning 是临时存活状态，不再随 JavaScript 心跳写入 SQLite。
      // Js.refreshTimeJsServer 已记录内存中的最后心跳时间，足够用于存活判断。
      // lock (initDb) {
      //   if (!hasInitDb) {
      //     hasInitDb = true;
      //     F.RunUI(() => {
      //       using (var db = F.GetDbClient()) {
      //         db.Set("__isFastRunning", 1, TimeSpan.FromSeconds(60));
      //       }
      //     });
      //   } else {
      //     using (var db = F.GetDbClient()) {
      //       db.Set("__isFastRunning", 1, TimeSpan.FromSeconds(60));
      //     }
      //   }
      // }


      // 内存过低 重启
      if (!isCheckedMemory) {
        isCheckedMemory = true;
        var memoryUsageMb = WindowApi.memoryUsageMb(App.ProcessName);
        if (DateTime.Now.Subtract(timeWatchMenory).TotalMilliseconds > 10000 &&
            memoryUsageMb < 100) {
          Runner.aThread = () => { F.Restart(); };
        }
      }
    }

    public void refreshTopWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  重新采集当前顶端窗口信息并发送给 JavaScript 服务
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      var hwnd = TopWindowMsg.GetForegroundWindow();
      App.mainWindow.OnTopHwndChange(new TopWindowMsg(hwnd), true);
    }


    public void clearLog(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  清空当天主程序日志
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      var file = Path.Combine(
        App.LogDirectory,
        DateTime.Now.ToString("yyyy-MM-dd") + ".log"
      );

      LogManager.Shutdown();
      if (File.Exists(file))
        File.WriteAllText(file, "");
    }

    public void systemInitDone(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  记录一项开机 system-init 脚本已经执行完毕
                    runId: string, 必填, 当前 Windows 启动批次标识
                    file: string, 必填, 已执行脚本的绝对路径
                    返回 accepted: bool, 是否接受该完成标记
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var runId = get(request, "runId", "");
      var file = get(request, "file", "");
      if (string.IsNullOrWhiteSpace(runId) || string.IsNullOrWhiteSpace(file)) {
        help();
        return;
      }

      response["accepted"] = TaskThread.SystemInitDone(runId, file);
    }

    public void releaseAll(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  释放所有由主程序保持的按键和输入状态
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.releaseAll();
    }

    public void playSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放普通消息提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.msgSound?.Play();
    }

    public void playErrorSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放错误提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.errorSound?.Play();
    }

    public void playSuccessSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放成功提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.successSound?.Play();
    }

    public void playStartSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放开始提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.startSound?.Play();
    }

    public void playStopSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放停止提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.stopSound?.Play();
    }

    public void playCompleteSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放完成提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.completeSound?.Play();
    }

    public void playCancelSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放取消提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.cancelSound?.Play();
    }


    public void hide(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  隐藏主窗口
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.RunUI(() => { App.mainWindow.Hide(); });
    }

    public void close(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  关闭当前显示的主窗口 (实际执行隐藏)
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      hide(request, response);
    }


    public void exitForPublish(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                 为发布有序退出主程序
                   无参数
                   返回 accepted: 是否已接受退出请求
                 """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      response["accepted"] = true;
      F.RunUIAsync(() => {
        try {
          using (var db = F.GetDbClient()) {
            db.Set("__isFastRunning", 1, TimeSpan.FromSeconds(3600));
          }
        } catch (Exception e) {
          Log.Error(e);
        }

        App.Current.Shutdown();
      });
    }
    public void getInput(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取主窗口最近一次命令输入
                    无参数
                    返回 value: 最近的命令文本
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      response["value"] = App.mainWindow.lastCmdStr;
    }

    /// <summary>
    /// 获取当前剪贴板文本。
    /// </summary>
    public void getClipText(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取当前剪贴板文本
                    无参数
                    返回 value: 剪贴板文本
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      response["value"] = MainWindow.getClipText();
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    /// <summary>Reads a bounded, stable snapshot of the current clipboard through the authenticated Host bridge.</summary>
    public void getClipboardSnapshot(string request, Dictionary<string, object> response) {
      try {
        var snapshot = new Dictionary<string, object>();
        F.ClipThread(() => {
          var sequence = GetClipboardSequenceNumber();
          if (Clipboard.ContainsFileDropList()) {
            var files = Clipboard.GetFileDropList().Cast<string>().ToArray();
            if (files.Length > 32) throw new InvalidDataException();
            snapshot["type"] = "files";
            snapshot["files"] = files;
          } else if (Clipboard.ContainsImage()) {
            using (var image = Clipboard.GetImage()) {
              if (image == null) throw new InvalidDataException();
              var png = ClipboardTransfer.FromImage(image).imagePngBase64;
              var bytes = (long)png.Length / 4 * 3 - (png.EndsWith("==") ? 2 : png.EndsWith("=") ? 1 : 0);
              if (bytes > 8 * 1024 * 1024) throw new InvalidDataException();
              snapshot["type"] = "image";
              snapshot["pngBase64"] = png;
            }
          } else if (Clipboard.ContainsText() || Clipboard.ContainsText(TextDataFormat.Html)) {
            var value = Clipboard.ContainsText() ? Clipboard.GetText() : Clipboard.GetText(TextDataFormat.Html);
            if (Encoding.UTF8.GetByteCount(value) > 1024 * 1024) throw new InvalidDataException();
            snapshot["type"] = "text";
            snapshot["text"] = value;
          } else {
            snapshot["type"] = "empty";
          }
          if (sequence != GetClipboardSequenceNumber()) throw new InvalidOperationException();
          snapshot["sequence"] = sequence;
        });
        response.Clear();
        foreach (var item in snapshot) response[item.Key] = item.Value;
        response["ok"] = true;
      } catch (Exception) {
        response.Clear();
        response["ok"] = false;
        response["error"] = "CLIPBOARD_SNAPSHOT_FAILED";
      }
    }

    /// <summary>Writes bounded text to the clipboard and acknowledges completion.</summary>
    public void copyClipboardText(string request, Dictionary<string, object> response) {
      try {
        var token = JObject.Parse(request)["text"];
        if (token == null || token.Type != JTokenType.String) throw new InvalidDataException();
        var value = token.Value<string>();
        if (Encoding.UTF8.GetByteCount(value) > 1024 * 1024) throw new InvalidDataException();
        F.ClipThread(() => {
          ManualClipboard.MarkAutomaticWrite();
          try {
            if (value.Length == 0) Clipboard.Clear();
            else Clipboard.SetText(value);
          } finally {
            ManualClipboard.MarkAutomaticWrite();
          }
        });
        response.Clear();
        response["ok"] = true;
      } catch (Exception) {
        response.Clear();
        response["ok"] = false;
        response["error"] = "CLIPBOARD_TEXT_WRITE_FAILED";
      }
    }

    /// <summary>Reads one stable clipboard image on explicit request through the authenticated Host bridge.</summary>
    public void getClipboardImage(string request, Dictionary<string, object> response) {
      response["ok"] = false;
      try {
        var options = JObject.Parse(request);
        F.ClipThread(() => {
          var sequence = GetClipboardSequenceNumber();
          response["sequence"] = sequence;
          if (options.Value<bool?>("sequenceOnly") == true) {
            response["ok"] = true;
            return;
          }
          if (options["afterSequence"] != null && options.Value<uint>("afterSequence") == sequence) {
            response["error"] = "CLIPBOARD_UNCHANGED";
            return;
          }
          using (var image = Clipboard.GetImage()) {
            if (image == null) {
              response["error"] = "CLIPBOARD_NOT_IMAGE";
              return;
            }
            var content = ClipboardTransfer.FromImage(image);
            // Leave room for Base64 and JSON in the existing 16 MiB RPC response limit.
            if (content.imagePngBase64.Length > 12 * 1024 * 1024)
              throw new InvalidDataException("Clipboard image exceeds the bridge limit.");
            if (sequence != GetClipboardSequenceNumber()) {
              response["error"] = "CLIPBOARD_CHANGED_DURING_READ";
              return;
            }
            response["pngBase64"] = content.imagePngBase64;
            response["width"] = image.Width;
            response["height"] = image.Height;
            response["ok"] = true;
          }
        });
      } catch (Exception) {
        response["error"] = "CLIPBOARD_IMAGE_READ_FAILED";
      }
    }

    public void demo(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  Emit 调用示例占位方法
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }
    }

    /// <summary>Mutes for screen-off and restores the saved system audio state on wake.</summary>
    public void setScreenOffAudio(string request, Dictionary<string, object> response) {
      if (isHelp(request)) {
        Log.Info("isScreenOff: boolean; 返回 applied: 操作是否完成", "", "", true);
        return;
      }

      var value = JObject.Parse(request)["isScreenOff"];
      if (value == null || value.Type != JTokenType.Boolean) {
        throw new ArgumentException("isScreenOff must be a boolean.");
      }

      SystemAudio.SetScreenOff(value.Value<bool>());
      response["applied"] = true;
    }

    public void getMonitorBrightness(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取显示器亮度
                    model: 显示器型号标识 (可选，不传时使用默认显示器)
                    返回 value: 当前亮度
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      var model = get(request, "model", "empty");
      if (model == "empty") {
        response["value"] = MonitorControl.GetMonitorBrightness();
      } else {
        response["value"] = MonitorControl.GetMonitorBrightness(model);
      }
    }

    public void copyFiles(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  将文件列表写入剪贴板
                    files: 文件绝对路径数组
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      JObject jObj = JObject.Parse(request);
      var files = jObj["files"].ToObject<string[]>();
      if (files?.Length == 1 && jObj["pngBase64"] != null) {
        bool publishing = false;
        try {
          WithClipboardPng(jObj["pngBase64"], (png, image) => {
            publishing = true;
            WindowApi.CopyFilesWithImage(files, png, image);
          });
          return;
        } catch (Exception ex) when (!publishing && (ex is InvalidDataException || ex is FormatException ||
            ex is ArgumentException || ex is OutOfMemoryException || ex is ExternalException)) {
          // Invalid optional preview. Never retry a clipboard write with an unknown outcome.
        }
      }
      WindowApi.copyFiles(files);
    }

    /// <summary>Keep the validated PNG and its backing stream alive until the clipboard has copied both formats.</summary>
    private static void WithClipboardPng(JToken token, Action<byte[], Image> publish) {
      var encoded = token?.Type == JTokenType.String ? token.Value<string>() : null;
      if (string.IsNullOrEmpty(encoded) || encoded.Length > ((ClipboardTransfer.MaxPngBytes + 2) / 3) * 4)
        throw new InvalidDataException("Clipboard PNG exceeds 16 MiB or is missing.");
      byte[] png = Convert.FromBase64String(encoded);
      if (png.Length > ClipboardTransfer.MaxPngBytes || png.Length < 24 ||
          png[0] != 137 || png[1] != 80 || png[2] != 78 || png[3] != 71 ||
          png[4] != 13 || png[5] != 10 || png[6] != 26 || png[7] != 10 ||
          png[12] != 73 || png[13] != 72 || png[14] != 68 || png[15] != 82)
        throw new InvalidDataException("A valid PNG image is required.");
      long width = ((long)png[16] << 24) | ((long)png[17] << 16) | ((long)png[18] << 8) | png[19];
      long height = ((long)png[20] << 24) | ((long)png[21] << 16) | ((long)png[22] << 8) | png[23];
      if (width == 0 || height == 0 || width > 50_000_000 || height > 50_000_000 || width * height > 50_000_000)
        throw new InvalidDataException("Clipboard image dimensions exceed the limit.");
      using (var stream = new MemoryStream(png, false))
      using (var image = Image.FromStream(stream, false, true)) {
        if (image.Width != width || image.Height != height)
          throw new InvalidDataException("Clipboard PNG dimensions are invalid.");
        publish(png, image);
      }
    }

    /// <summary>Copies a bounded PNG supplied by an explicit image command to the clipboard.</summary>
    public void copyClipboardImage(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  将 PNG 图片写入剪贴板
                    pngBase64: string, 必填, PNG 图片的 Base64 内容, 最大 16 MiB
                    返回 ok: bool, 是否成功; error: string, 失败原因
                  """, "", "", true);
      }

      response["ok"] = false;
      if (isHelp(request, true)) {
        help();
        return;
      }

      try {
        var token = JObject.Parse(request)["pngBase64"];
        WithClipboardPng(token, (png, image) => {
          F.ClipThread(() => {
            ManualClipboard.MarkAutomaticWrite();
            try {
              System.Windows.Forms.Clipboard.SetImage(image);
            } finally {
              ManualClipboard.MarkAutomaticWrite();
            }
          });
        });
        response["ok"] = true;
      } catch (Exception error) when (error is Newtonsoft.Json.JsonException || error is FormatException ||
          error is InvalidDataException || error is ArgumentException) {
        response["error"] = "Invalid or oversized clipboard PNG.";
        help();
      } catch (Exception) {
        response["error"] = "Clipboard image could not be copied.";
        Log.Error("Clipboard image write failed.");
      }
    }

    /// <summary>Returns the physical bounds of the monitor nearest the requested window.</summary>
    public void windowMonitor(string request, Dictionary<string, object> response) {
      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      var hwnd = new IntPtr(long.Parse(get(request, "hwnd")));
      if (hwnd == IntPtr.Zero || !WindowApi.ExistWindow(hwnd)) throw new ArgumentException("Invalid window handle.");
      var rect = MainWindow.GetMonitorRect(hwnd);
      if (rect.IsEmpty) throw new InvalidOperationException("Window monitor is unavailable.");
      response["x"] = rect.X;
      response["y"] = rect.Y;
      response["width"] = rect.Width;
      response["height"] = rect.Height;
    }

    /// <summary>Moves a freshly verified foreground window to a connected display selected by its caller.</summary>
    public void moveWindowToScreen(string request, Dictionary<string, object> response) {
      MoveWindowToScreen(request, response, false);
    }

    /// <summary>Applies caller-selected display bounds while preserving the foreground window's maximized state.</summary>
    public void placeWindowOnScreen(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  保持窗口状态并移动到指定屏幕
                    target: object, 必填, captureClickTarget 返回的窗口身份和矩形
                    processName: string, 必填, 目标进程名
                    screenName: string, 必填, 目标屏幕名称
                    bounds: object, 必填, 物理像素 x/y/width/height 整数
                    moveOnly: bool, 可选, 默认 false; true 时只移动普通窗口, 不改变宽高, 窗口中心必须位于目标屏幕
                    preservePixelSize: bool, 可选, 默认 false; 保持移动前物理像素宽高, 与 moveOnly 互斥, 仅普通窗口
                    preDpiSize: object, 可选; preservePixelSize 的预补偿 width/height/sourceDpi/targetDpi 整数, Host 重新核验
                    返回 result: bool, 是否成功; 窗口或屏幕已变化时为 false
                    preservePixelSize 另返回 moved/geometryMatched: bool, 是否已移动、即时读回矩形是否匹配; 不延迟循环纠偏
                  """, "", "", true);
      }
      response["result"] = false;
      if (isHelp(request, true)) { help(); return; }
      try {
        MoveWindowToScreen(request, response, true);
      } catch (Exception error) when (error is ArgumentException || error is Newtonsoft.Json.JsonException || error is OverflowException) {
        help();
      }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr hwnd);

    /// <summary>Validates the selected display, placement and foreground identity immediately before native effects.</summary>
    private static void MoveWindowToScreen(string request, Dictionary<string, object> response, bool preserveState) {
      response["result"] = false;
      if (request == null || request.Length > 8192) throw new ArgumentException("Invalid window move request.");
      var body = ScriptConfigurationService.ParseObject(request);
      if (preserveState && new[] { "moveOnly", "preservePixelSize" }.Any(key =>
          body[key] != null && body[key].Type != JTokenType.Boolean))
        throw new ArgumentException("Invalid window move mode.");
      var moveOnly = preserveState && body.Value<bool?>("moveOnly") == true;
      var preservePixelSize = preserveState && body.Value<bool?>("preservePixelSize") == true;
      if (moveOnly && preservePixelSize) throw new ArgumentException("Conflicting window move modes.");
      var preDpiSize = body["preDpiSize"] as JObject;
      if (body["preDpiSize"] != null && (!preservePixelSize || preDpiSize == null ||
          new[] { "width", "height", "sourceDpi", "targetDpi" }.Any(key => preDpiSize[key]?.Type != JTokenType.Integer)))
        throw new ArgumentException("Invalid DPI preparation.");
      var bounds = body["bounds"] as JObject;
      if (preserveState && (bounds == null ||
          new[] { "x", "y", "width", "height" }.Any(key => bounds[key]?.Type != JTokenType.Integer)))
        throw new ArgumentException("Invalid window placement.");
      var source = body["target"] as JObject;
      if (source == null || body["screenName"]?.Type != JTokenType.String ||
          body["processName"]?.Type != JTokenType.String ||
          new[] { "hwnd", "startTicks", "className" }.Any(key => source[key]?.Type != JTokenType.String) ||
          new[] { "pid", "left", "top", "right", "bottom" }.Any(key => source[key]?.Type != JTokenType.Integer) ||
          !long.TryParse(source.Value<string>("hwnd"), out var handle) || handle == 0 ||
          !long.TryParse(source.Value<string>("startTicks"), out var ticks) || ticks <= 0)
        throw new ArgumentException("Invalid window move target.");
      var hwnd = new IntPtr(handle);
      var pid = source.Value<int>("pid");
      var left = source.Value<int>("left");
      var top = source.Value<int>("top");
      var right = source.Value<int>("right");
      var bottom = source.Value<int>("bottom");
      if (pid <= 0 || left >= right || top >= bottom) throw new ArgumentException("Invalid window move bounds.");
      F.RunUI(() => {
        using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
        var current = ReadClickTarget(WindowApi.GetForegroundWindow());
        if (!SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"), left, top, right, bottom)) return;
        var display = new fast.cmds.FocusCmdContentBean();
        MainWindow.CaptureWindowScreens(display, hwnd);
        var screen = display.screens.FirstOrDefault(item => item.name == body.Value<string>("screenName"));
        if (screen == null || screen.width <= 0 || screen.height <= 0) return;
        using (var process = WindowApi.GetProcess(hwnd)) {
          if (!string.Equals(process.ProcessName, body.Value<string>("processName"), StringComparison.OrdinalIgnoreCase)) return;
        }
        current = ReadClickTarget(WindowApi.GetForegroundWindow());
        if (!SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"), left, top, right, bottom)) return;
        if (!preserveState) {
          response["result"] = WindowApi.MoveWindow(hwnd, screen.x, screen.y, screen.width, screen.height, true);
          return;
        }
        var x = bounds.Value<int>("x");
        var y = bounds.Value<int>("y");
        var width = bounds.Value<int>("width");
        var height = bounds.Value<int>("height");
        if (preservePixelSize) {
          response["moved"] = false;
          response["geometryMatched"] = false;
          if (width <= 0 || height <= 0 || width != (long)right - left || height != (long)bottom - top ||
              (long)x + width > int.MaxValue || (long)y + height > int.MaxValue ||
              (long)x + width / 2 < screen.x || (long)y + height / 2 < screen.y ||
              (long)x + width / 2 >= (long)screen.x + screen.width ||
              (long)y + height / 2 >= (long)screen.y + screen.height || !IsOrdinaryPlacementWindow(hwnd)) return;
          var firstWidth = width;
          var firstHeight = height;
          if (preDpiSize != null) {
            var sourceDpi = preDpiSize.Value<int>("sourceDpi");
            var targetDpi = preDpiSize.Value<int>("targetDpi");
            var targetScreen = Screen.AllScreens.FirstOrDefault(item => item.DeviceName == screen.name);
            if (sourceDpi < 48 || sourceDpi > 960 || targetDpi < 48 || targetDpi > 960 || sourceDpi == targetDpi ||
                display.monitor == null || display.monitor.name == screen.name ||
                MonitorDpiHelper.GetWindowAwareness(hwnd) != 2 || MainWindow.GetDpiForWindow(hwnd) != sourceDpi ||
                !MonitorDpiHelper.TryGetEffectiveDpiForScreen(targetScreen, out var measuredDpi) || measuredDpi != targetDpi) return;
            firstWidth = preDpiSize.Value<int>("width");
            firstHeight = preDpiSize.Value<int>("height");
            // Validate the caller's inverse-DPI proposal; layout policy stays in the originating script.
            if (firstWidth <= 0 || firstHeight <= 0 ||
                firstWidth != ((long)width * sourceDpi + targetDpi / 2) / targetDpi ||
                firstHeight != ((long)height * sourceDpi + targetDpi / 2) / targetDpi ||
                (long)x + firstWidth > int.MaxValue || (long)y + firstHeight > int.MaxValue ||
                (long)x + firstWidth / 2 < screen.x || (long)y + firstHeight / 2 < screen.y ||
                (long)x + firstWidth / 2 >= (long)screen.x + screen.width ||
                (long)y + firstHeight / 2 >= (long)screen.y + screen.height ||
                Screen.FromRectangle(new Rectangle(x, y, firstWidth, firstHeight)).DeviceName != screen.name) return;
          }
          current = ReadClickTarget(WindowApi.GetForegroundWindow());
          if (!SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"), left, top, right, bottom) ||
              !IsOrdinaryPlacementWindow(hwnd)) return;
          if (!WindowApi.PlaceWindowBounds(hwnd, x, y, firstWidth, firstHeight)) return;
          response["moved"] = true;
          current = ReadClickTarget(WindowApi.GetForegroundWindow());
          if (!SameClickIdentity(current, hwnd, pid, ticks, source.Value<string>("className")) ||
              !IsOrdinaryPlacementWindow(hwnd)) return;
          if (!SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"), x, y, x + width, y + height)) {
            // Application-specific DPI handlers may ignore the prediction. Correct once, synchronously,
            // before returning to Node; never schedule a timer that can pull back a subsequent user move.
            var observed = current.Bounds;
            var afterMove = new fast.cmds.FocusCmdContentBean();
            MainWindow.CaptureWindowScreens(afterMove, hwnd);
            var destination = afterMove.screens.FirstOrDefault(item => item.name == screen.name);
            if (afterMove.monitor?.name != screen.name || destination == null ||
                destination.x != screen.x || destination.y != screen.y ||
                destination.width != screen.width || destination.height != screen.height || destination.dpi != screen.dpi ||
                destination.workX != screen.workX || destination.workY != screen.workY ||
                destination.workWidth != screen.workWidth || destination.workHeight != screen.workHeight) return;
            current = ReadClickTarget(WindowApi.GetForegroundWindow());
            if (!SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"),
                observed.Left, observed.Top, observed.Right, observed.Bottom) || !IsOrdinaryPlacementWindow(hwnd)) return;
            if (!WindowApi.PlaceWindowBounds(hwnd, x, y, width, height)) return;
            current = ReadClickTarget(WindowApi.GetForegroundWindow());
            if (!SameClickIdentity(current, hwnd, pid, ticks, source.Value<string>("className")) ||
                !IsOrdinaryPlacementWindow(hwnd)) return;
          }
          response["result"] = true;
          response["geometryMatched"] = SameClickTarget(current, hwnd, pid, ticks, source.Value<string>("className"),
            x, y, x + width, y + height);
          return;
        }
        if (moveOnly) {
          if (width != (long)right - left || height != (long)bottom - top ||
              (long)x + width / 2 < screen.x || (long)y + height / 2 < screen.y ||
              (long)x + width / 2 >= (long)screen.x + screen.width ||
              (long)y + height / 2 >= (long)screen.y + screen.height ||
              IsZoomed(hwnd) || WindowApi.IsIconic(hwnd) ||
              WindowApi.GetGuiThreadInfo(hwnd).GetValueOrDefault().hwndMoveSize != IntPtr.Zero) return;
          response["result"] = WindowApi.MoveWindowOnly(hwnd, x, y);
          return;
        }
        if (width <= 0 || height <= 0 || x < screen.x || y < screen.y ||
            (long)x + width > (long)screen.x + screen.width || (long)y + height > (long)screen.y + screen.height) return;
        var maximized = IsZoomed(hwnd);
        try {
          if (maximized) WindowApi.SetNormal(hwnd);
          current = ReadClickTarget(WindowApi.GetForegroundWindow());
          if (current == null || current.Hwnd != hwnd || current.Pid != pid || current.StartTicks != ticks ||
              current.ClassName != source.Value<string>("className")) return;
          response["result"] = WindowApi.MoveWindow(hwnd, x, y, width, height, true);
        } finally {
          current = ReadClickTarget(hwnd);
          if (maximized && current != null && current.Pid == pid && current.StartTicks == ticks &&
              current.ClassName == source.Value<string>("className")) WindowApi.MaxWindow(hwnd);
        }
      });
    }

    /// <summary>Refuses state changes or user sizing, including an unreadable GUI-thread state.</summary>
    private static bool IsOrdinaryPlacementWindow(IntPtr hwnd) {
      var gui = WindowApi.GetGuiThreadInfo(hwnd);
      return !IsZoomed(hwnd) && !WindowApi.IsIconic(hwnd) && gui.HasValue && gui.Value.hwndMoveSize == IntPtr.Zero;
    }

    /// <summary>Restores the requested window only while it is still in the foreground.</summary>
    public void normalWindow(string request, Dictionary<string, object> response) {
      var hwnd = new IntPtr(long.Parse(get(request, "hwnd")));
      if (hwnd == IntPtr.Zero || !WindowApi.ExistWindow(hwnd)) throw new ArgumentException("Invalid window handle.");
      response["result"] = hwnd == WindowApi.GetForegroundWindow();
      if (!(bool)response["result"]) return;
      WindowApi.SetNormal(hwnd);
    }

    public void maxWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  最大化窗口
                    hwnd: 窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      WindowApi.MaxWindow(new IntPtr(long.Parse(get(request, "hwnd"))));
    }
    public void minWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  最小化窗口
                    hwnd: 窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      WindowApi.MinWindow(new IntPtr(long.Parse(get(request, "hwnd"))));
    }

    public void fullWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  全屏窗口
                    hwnd: 窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      InputKeys.Input(new IntPtr(long.Parse(get(request, "hwnd"))), "f11");
    }

    public void getWindowTitle(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  窗口标题
                    hwnd: 窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      response["title"] = WindowApi.GetTitle(new IntPtr(long.Parse(get(request, "hwnd"))));
    }

    public void isWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  窗口是否存在
                    hwnd: 窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      response["result"] = WindowApi.IsWindow(new IntPtr(long.Parse(get(request, "hwnd"))));
    }

    public void screens(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取所有屏幕信息
                    无参数
                    返回 value: 屏幕名称、主屏标记、坐标和尺寸列表
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      List<Dictionary<string, object>> ss = new();
      foreach (var s in Screen.AllScreens.Select((scr, i) => (scr, i))) {
        Dictionary<string, object> screen = new();
        screen["primary"] = s.scr.Primary;
        screen["name"] = s.scr.DeviceName;
        screen["x"] = s.scr.Bounds.X;
        screen["y"] = s.scr.Bounds.Y;
        screen["width"] = s.scr.Bounds.Width;
        screen["height"] = s.scr.Bounds.Height;
        ss.Add(screen);
      }

      response["value"] = ss;
    }


    public void currentScreen(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取主窗口当前屏幕区域
                    无参数
                    返回 x、y、width、height: 当前屏幕区域
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      response["x"] = App.mainWindow.CurrentScreenTop;
      response["y"] = App.mainWindow.CurrentScreenTop;
      response["width"] = App.mainWindow.CurrentScreenTop;
      response["height"] = App.mainWindow.CurrentScreenTop;
    }


    public void hideProcess(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  最小化窗口
                    process: 进程名
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      try {
        JObject jObj = JObject.Parse(request);
        var process = Regex.Replace(jObj["process"].ToObject<string>(), @"\.exe$", "");
        WindowApi.HideProcess(process);
      } catch (Exception e) {
        help();
        Log.Error(e);
      }
    }

    public void resizeByProcess(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  调整窗口位置与大小
                    process: 进程名
                    x: 位置
                    y: 位置
                    width: width
                    height: height
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      try {
        JObject jObj = JObject.Parse(request);
        var process = Regex.Replace(jObj["process"].ToObject<string>(), @"\.exe$", "");
        var x = jObj["x"].ToObject<int>();
        var y = jObj["y"].ToObject<int>();
        var w = jObj["width"].ToObject<int>();
        var h = jObj["height"].ToObject<int>();

        WindowApi.ResizeByProcess(process, x, y, w, h);
      } catch (Exception e) {
        help();
        Log.Error(e);
      }
    }

    public void setMonitorBrightness(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  设置显示器亮度
                    brightness: 目标亮度数值
                    model: 显示器型号标识 (可选，不传时使用默认显示器)
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var model = get(request, "model", "empty");
      var brightness = get(request, "brightness");
      if (model == "empty") {
        MonitorControl.SetMonitorBrightness(Convert.ToInt32(brightness));
      } else {
        MonitorControl.SetMonitorBrightness(model, Convert.ToInt32(brightness));
      }
    }

    public void predict(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  执行图像分类预测
                    modelPath: 模型或模型目录路径 (可选)
                    image: 待识别图片路径 (可选；传入后优先识别图片)
                    xStart: 屏幕识别区域左上角 X (未传 image 时必填)
                    yStart: 屏幕识别区域左上角 Y (未传 image 时必填)
                    xEnd: 屏幕识别区域右下角 X (未传 image 时必填)
                    yEnd: 屏幕识别区域右下角 Y (未传 image 时必填)
                    withEnemy: 是否同时检测敌人 (可选，默认 true)
                    返回 value、hasEnemy、color、matchs: 预测结果
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var model = get(request, "modelPath", "empty");
      var image = get(request, "image", "");
      var withEnemy = true;
      if (request.Contains("withEnemy")) {
        withEnemy = getBool_(request, "withEnemy");
      }

      if (model != "empty" && !string.IsNullOrWhiteSpace(image)) {
        var client = new DirVecClient(model); // 自动读取同目录 config
        bool hasEnemy = false;
        string color = null;
        Dictionary<int, float> matchs = null;
        response["value"] = client.PredictFromImage(image, out hasEnemy, out color, out matchs, withEnemy); // 0..8
        response["hasEnemy"] = hasEnemy;
        response["color"] = color;
        response["matchs"] = matchs;
        return;
      }


      var xStart = getInt(request, "xStart");
      var yStart = getInt(request, "yStart");
      var xEnd = getInt(request, "xEnd");
      var yEnd = getInt(request, "yEnd");

      if (model != "empty") {
        var client = new DirVecClient(model); // 自动读取同目录 config
        bool hasEnemy = false;
        string color = null;
        Dictionary<int, float> matchs = null;
        response["value"] =
          client.PredictFromScreen(xStart, yStart, xEnd, yEnd, out hasEnemy, out color, out matchs, withEnemy); // 0..8
        response["hasEnemy"] = hasEnemy;
        response["color"] = color;
        response["matchs"] = matchs;
      }
    }


    public void TurnOffDisplay(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  关闭显示器
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      MonitorControl.TurnOffDisplay();
    }

    public void TurnOnDisplay(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  唤醒显示器
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      MonitorControl.TurnOnDisplay();
    }

    public void okSound(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  播放确认提示音
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      Sound.msgSound?.Play();
    }

    /// <summary>Requests a fresh browser observation; notification payloads cannot supply or overwrite URLs.</summary>
    public void refreshBrowserUrl(string request, Dictionary<string, object> response) {
      if (request?.Length < 256 && JObject.Parse(request).Value<bool?>("invalidate") == true)
        F.InvalidateCurrentUrl();
      _ = F.RefreshCurrentUrl();
    }

    public void initCurrentWindow(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  立即刷新当前前台窗口信息
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      //刷新顶端窗口信息
      var topHwnd = TopWindowMsg.GetForegroundWindow();
      var TopWindow = new TopWindowMsg(topHwnd);
      App.mainWindow.OnTopHwndChange(TopWindow, true);
    }

    public void handleDoc(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  处理文档文本
                    doc: 待处理的文档内容，可以为空
                    sep: 内容分隔符
                    返回 r: 处理后的文本
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      response["r"] = F.handleDoc(get_(request, "doc"), get(request, "sep"));
    }


    public void toMainScreen(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  移动窗口到主屏并最大化
                    hwnd: 窗口句柄 (可选，默认当前顶端窗口)
                  """, "", "", true);
      }

      if (isHelp(request, false)) {
        help();
        return;
      }

      var req = Json.ToDict(request);
      var hwnd = req.ContainsKey("hwnd") ? req["hwnd"]?.ToString() : null;
      if (!string.IsNullOrWhiteSpace(hwnd) && !long.TryParse(hwnd, out _)) {
        throw new Exception("hwnd 格式不正确 应该为数值字符串");
      }

      IntPtr h;
      if (string.IsNullOrWhiteSpace(hwnd)) {
        h = TopWindowMsg.GetForegroundWindow();
        var stableCount = 0;
        for (var i = 0; i < 50; i++) {
          Thread.Sleep(20);
          var current = TopWindowMsg.GetForegroundWindow();
          if (current == IntPtr.Zero) continue;
          stableCount = current == h ? stableCount + 1 : 0;
          h = current;
          if (i >= 14 && stableCount >= 9) {
            break;
          }
        }
      } else {
        h = new IntPtr(long.Parse(hwnd));
      }
      if (h == IntPtr.Zero || !WindowApi.ExistWindow(h)) {
        throw new Exception("未找到目标窗口");
      }

      var screen = Screen.FromHandle(h);
      if (!screen.Primary) {
        var r = Screen.PrimaryScreen.Bounds;
        WindowApi.SetNormal(h);
        WindowApi.MoveWindow(h, r.X, r.Y, r.Width, r.Height, true);
      }
      WindowApi.MaxWindow(h);
      response["hwnd"] = h.ToInt64().ToString();
    }


    public void bringExplorerToFront(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  将指定目录的资源管理器窗口置于最前
                    path: 资源管理器中打开的文件夹路径
                    timeout: 等待窗口出现的毫秒数 (可选，默认 3000)
                    open: 未找到时是否自动打开目录 (可选，默认 true)
                    返回 result: 是否成功激活窗口
                    返回 hwnd: 匹配到的资源管理器窗口句柄
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      string targetPath;
      int timeout;
      bool open;
      try {
        var value = JObject.Parse(request);
        targetPath = value.Value<string>("path");
        timeout = value.Value<int?>("timeout") ?? 3000;
        open = value.Value<bool?>("open") ?? true;
        if (string.IsNullOrWhiteSpace(targetPath)) {
          throw new Exception("path 不能为空");
        }

        targetPath = Path.GetFullPath(targetPath);
        if (timeout < 0) {
          throw new Exception("timeout 不能小于 0");
        }
        if (!Directory.Exists(targetPath)) {
          throw new Exception("path 指定的目录不存在");
        }
      } catch (Exception) {
        help();
        return;
      }

      List<IntPtr> explorerWindows() {
        var windows = new List<IntPtr>();
        WindowApi.EnumWindows((hwnd, lParam) => {
          if (WindowApi.IsWindowVisible(hwnd) &&
              string.Equals(WindowApi.GetClassName(hwnd), "CabinetWClass", StringComparison.Ordinal)) {
            windows.Add(hwnd);
          }
          return true;
        }, IntPtr.Zero);
        return windows;
      }

      var oldWindows = new HashSet<IntPtr>(explorerWindows());
      IntPtr explorerHwnd = App.FindExplorerWindow(targetPath);
      var matchedBy = explorerHwnd != IntPtr.Zero ? "path" : string.Empty;
      if (explorerHwnd == IntPtr.Zero && open) {
        // Keep the root separator without placing it directly before the closing quote.
        var launchPath = targetPath.EndsWith("\\", StringComparison.Ordinal) ? targetPath + "." : targetPath;
        Process.Start(new ProcessStartInfo {
          FileName = "explorer.exe",
          Arguments = $"\"{launchPath}\"",
          UseShellExecute = true
        });
      }

      var folderName = new DirectoryInfo(targetPath).Name;
      var started = Environment.TickCount;
      while (explorerHwnd == IntPtr.Zero) {
        explorerHwnd = App.FindExplorerWindow(targetPath);
        if (explorerHwnd != IntPtr.Zero) {
          matchedBy = "path";
          break;
        }

        var windows = explorerWindows();
        explorerHwnd = windows.LastOrDefault(hwnd => !oldWindows.Contains(hwnd));
        if (explorerHwnd != IntPtr.Zero) {
          matchedBy = "newWindow";
          break;
        }

        explorerHwnd = windows.LastOrDefault(hwnd =>
          string.Equals(WindowApi.GetTitle(hwnd), folderName, StringComparison.OrdinalIgnoreCase));
        if (explorerHwnd != IntPtr.Zero) {
          matchedBy = "title";
          break;
        }

        var foreground = WindowApi.GetForegroundWindow();
        try {
          if (windows.Contains(foreground) &&
              string.Equals(WindowApi.GetProcess(foreground).ProcessName, "explorer",
                StringComparison.OrdinalIgnoreCase)) {
            explorerHwnd = foreground;
            matchedBy = "foreground";
            break;
          }
        } catch {
        }

        if (Environment.TickCount - started >= timeout) {
          break;
        }

        Thread.Sleep(50);
      }

      response["result"] = explorerHwnd != IntPtr.Zero && WindowApi.BringToFront(explorerHwnd);
      response["hwnd"] = explorerHwnd.ToInt64().ToString();
      response["matchedBy"] = matchedBy;
    }


    public void getMousePoint(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  获取鼠标当前屏幕坐标
                    无参数
                    返回 x、y: 鼠标屏幕坐标
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      var point = System.Windows.Forms.Control.MousePosition;
      response["x"] = point.X;
      response["y"] = point.Y;
    }


    public void isInputable(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  判断当前前台焦点是否可以输入文本
                    无参数
                    返回 result: 是否可以输入
                    IDEA 已连接 Focus Bridge 时优先使用插件实时状态
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.RunUI(() => {
        var result = InputCheck.IsInputable();
        response["result"] = result;
      });
    }

    public void isVsCodeEditorFocused(string request, Dictionary<string, object> response) {
      response["result"] = InputCheck.IsVSCodeEditorFocused();
    }

    public void setIdeaInputable(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  更新 IDEA 输入状态缓存
                    processId: IDEA 操作系统进程 ID
                    inputable: 当前焦点是否可以输入
                    connected: Focus Bridge 是否已连接；false 时清除该进程状态
                    connectionId: WebSocket 连接 ID，用于避免旧连接清除新状态
                    sequence: 消息递增序号，用于避免旧消息覆盖新状态
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var value = JObject.Parse(request);
      var processId = value.Value<int?>("processId") ?? 0;
      var connectionId = value.Value<string>("connectionId") ?? string.Empty;
      var sequence = value.Value<long?>("sequence") ?? 0;
      if (value.Value<bool?>("connected") == false) {
        InputCheck.RemoveIdeaInputable(processId, connectionId);
        return;
      }

      var inputable = value.Value<bool?>("inputable");
      if (processId > 0 && inputable.HasValue) {
        InputCheck.SetIdeaInputable(processId, inputable.Value, connectionId, sequence);
      }
    }

    public void setVsCodeInputable(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  更新 VS Code 输入状态缓存
                    processId: VS Code 操作系统进程 ID
                    inputable: 当前焦点是否可以输入
                    connected: Focus Bridge 是否已连接；false 时清除该进程状态
                    connectionId: WebSocket 连接 ID，用于避免旧连接清除新状态
                    sequence: 消息递增序号，用于避免旧消息覆盖新状态
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var value = JObject.Parse(request);
      var processId = value.Value<int?>("processId") ?? 0;
      var connectionId = value.Value<string>("connectionId") ?? string.Empty;
      var sequence = value.Value<long?>("sequence") ?? 0;
      if (value.Value<bool?>("connected") == false) {
        InputCheck.RemoveIdeaInputable(processId, connectionId);
        return;
      }

      var inputable = value.Value<bool?>("inputable");
      if (processId > 0 && inputable.HasValue) {
        InputCheck.SetIdeaInputable(processId, inputable.Value, connectionId, sequence);
      }
    }

    public void setVisualStudioInputable(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  更新 Visual Studio 输入状态缓存
                    processId: Visual Studio 操作系统进程 ID
                    inputable: 当前焦点是否可以输入
                    connected: Focus Bridge 是否已连接；false 时清除该进程状态
                    connectionId: WebSocket 连接 ID，用于避免旧连接清除新状态
                    sequence: 消息递增序号，用于避免旧消息覆盖新状态
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      var value = JObject.Parse(request);
      var processId = value.Value<int?>("processId") ?? 0;
      var connectionId = value.Value<string>("connectionId") ?? string.Empty;
      var sequence = value.Value<long?>("sequence") ?? 0;
      if (value.Value<bool?>("connected") == false) {
        InputCheck.RemoveIdeaInputable(processId, connectionId);
        return;
      }

      var inputable = value.Value<bool?>("inputable");
      if (processId > 0 && inputable.HasValue) {
        InputCheck.SetIdeaInputable(processId, inputable.Value, connectionId, sequence);
      }
    }


    public void pauseInput(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  记录暂停输入时间
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.timePauseInput = DateTime.Now;
    }

    public void resumeInput(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  结束暂停输入等待
                    无参数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      F.timePauseInput = DateTime.MinValue;
    }

    /// <summary>Derives a portable content key in the open Host without persisting the password.</summary>
    public void deriveLocalEncryption(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  派生内容加密密钥
                    session: string, 必填, 当前 Node.js 会话令牌
                    password: string, 必填, 密码的 UTF-8 长度为 1 至 4096 字节
                    返回 material: 32 字节派生结果的 Base64 编码
                    返回 error: 失败说明
                  """, "", "", true);
      }
      if (isHelp(request, true)) { help(); return; }
      byte[] material = null;
      try {
        var req = Json.ToDict(request);
        if (!Js.IsCredentialSession(req.TryGetValue("session", out var session) ? session as string : null))
          throw new InvalidOperationException();
        if (!req.TryGetValue("password", out var value) || value is not string text ||
            string.IsNullOrWhiteSpace(text) || System.Text.Encoding.UTF8.GetByteCount(text) > 4096) {
          response["error"] = "加密密码长度无效";
          return;
        }
        material = LocalContentEncryption.DeriveKey(text);
        response["material"] = Convert.ToBase64String(material);
      } catch { response.Clear(); response["error"] = "本地加密密钥派生失败, 请检查密码输入和 Host 版本"; }
      finally {
        if (material != null) Array.Clear(material, 0, material.Length);
      }
    }

    public void credential(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  访问本地加密凭据库
                    operation: 操作，save、get、exists 或 delete
                    session: 当前 Node.js 启动会话令牌
                    id: 凭据名称
                    appId: 应用或脚本 UUID (可选，默认空，空值表示全局凭据)
                    description: 说明 (save 可选，默认空)
                    secret: 明文凭据 (save 必填)
                    返回 secret: get 获取的明文凭据
                    返回 exists: exists 的布尔结果
                  """, "", "", true);
      }
      if (isHelp(request, true)) { help(); return; }
      try {
        var req = Json.ToDict(request);
        if (!Js.IsCredentialSession(req.TryGetValue("session", out var token) ? token as string : null))
          throw new InvalidOperationException();
        var operation = get(req, "operation"); var id = get(req, "id");
        var appId = req.TryGetValue("appId", out var appIdValue) ? Convert.ToString(appIdValue) : "";
        ScriptConfigurationService.WithCredentialAccess(appId, (normalizedAppId, isFeature) => {
          if (LocalContentEncryption.IsCredential(normalizedAppId, id?.Trim()))
            throw new InvalidOperationException("Use the content encryption password setting.");
          if (isFeature) {
            // Source/retained-identity validation remains held through the effect; no implicit vault maintenance.
            switch (operation) {
              case "save": CredentialVault.WriteExisting(id, req.TryGetValue("description", out var description) ? Convert.ToString(description) : "", get(req, "secret"), normalizedAppId); break;
              case "get":
                response["secret"] = CredentialVault.ReadExisting(vault => {
                  if (!vault.TryGet(id, normalizedAppId, out var secret)) throw new InvalidOperationException(CredentialVault.Unavailable);
                  return secret;
                }); break;
              case "exists": response["exists"] = CredentialVault.ExistsExisting(id, normalizedAppId); break;
              case "delete": CredentialVault.WriteExisting(id, "", null, normalizedAppId); break;
              default: help(); return;
            }
          } else {
            // Existing arbitrary and global credential namespaces keep their original behavior.
            switch (operation) {
              case "save": CredentialVault.Instance.Save(id, req.TryGetValue("description", out var description) ? Convert.ToString(description) : "", get(req, "secret"), normalizedAppId); break;
              case "get": response["secret"] = CredentialVault.Instance.Get(id, normalizedAppId); break;
              case "exists": response["exists"] = CredentialVault.Instance.Exists(id, normalizedAppId); break;
              case "delete": CredentialVault.Instance.Delete(id, normalizedAppId); break;
              default: help(); return;
            }
          }
        });
      } catch (CredentialVault.VaultMaintenanceException) { response.Clear(); response["error"] = CredentialVault.MaintenanceRequired; }
      catch { response.Clear(); response["error"] = CredentialVault.Unavailable; }
    }


    //  ---------------------------------------------------------------- 
    string get(string request, string name, string defaultValue = null) {
      var req = Json.ToDict(request);
      if (!req.ContainsKey(name) || string.IsNullOrWhiteSpace(req[name].ToString())) {
        if (defaultValue != null) {
          return defaultValue;
        }

        throw new Exception($"{name} 不能为空");
      }

      return req[name].ToString();
    }

    string get_(string request, string name) {
      var req = Json.ToDict(request);
      if (!req.ContainsKey(name)) {
        throw new Exception($"{name} 未指定");
      }

      return req[name].ToString();
    }

    long getLong(string request, string name) {
      var req = Json.ToDict(request);
      return getLong(req, name);
    }

    long getLong(Dictionary<string, object> req, string name) {
      if (!req.ContainsKey(name)) {
        throw new Exception($"{name} 不能为空");
      }

      return (long)req[name];
    }

    int getInt(string request, string name) {
      return (int)getLong(request, name);
    }

    int getInt(Dictionary<string, object> req, string name) {
      return (int)getLong(req, name);
    }

    bool getBool(string request, string name) {
      var req = Json.ToDict(request);
      if (!req.ContainsKey(name)) {
        throw new Exception($"{name} 不能为空");
      }

      return (bool)req[name];
    }

    bool getBool_(string request, string name) {
      var req = Json.ToDict(request);
      if (req.ContainsKey(name)) {
        return (bool)req[name];
      }

      return false;
    }

    string get(Dictionary<string, object> req, string name) {
      if (!req.ContainsKey(name) || string.IsNullOrWhiteSpace((string)req[name])) {
        throw new Exception($"{name} 不能为空");
      }

      return req[name].ToString();
    }

    bool getBool(Dictionary<string, object> req, string name) {
      if (!req.ContainsKey(name)) {
        throw new Exception($"{name} 不能为空");
      }

      return (bool)req[name];
    }

    internal sealed class ClickTarget {
      internal IntPtr Hwnd;
      internal int Pid;
      internal long StartTicks;
      internal string ClassName;
      internal WindowApi.RECT Bounds;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    /// <summary>Captures the foreground window identity before OCR or image recognition begins.</summary>
    public void captureClickTarget(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  捕获识别点击的当前前台窗口
                    无参数
                    返回 ok: 是否取得有效窗口
                    返回 maximized/moving: 是否最大化、是否正在由用户移动或调整大小
                    返回 pixelSizePlacementVersion: 1, 支持物理像素尺寸保持; windowDpi/dpiAwareness: 当前窗口的 DPI/感知级别
                    返回 target: hwnd 字符串、pid 整数、startTicks 字符串、className 字符串、left/top/right/bottom 整数
                  """, "", "", true);
      }

      if (isHelp(request)) {
        help();
        return;
      }

      response["ok"] = false;
      var target = ReadClickTarget(WindowApi.GetForegroundWindow());
      if (target == null) return;
      response["target"] = new {
        hwnd = target.Hwnd.ToInt64().ToString(), pid = target.Pid,
        startTicks = target.StartTicks.ToString(), className = target.ClassName,
        left = target.Bounds.Left, top = target.Bounds.Top,
        right = target.Bounds.Right, bottom = target.Bounds.Bottom
      };
      response["maximized"] = IsZoomed(target.Hwnd);
      response["moving"] = WindowApi.GetGuiThreadInfo(target.Hwnd).GetValueOrDefault().hwndMoveSize != IntPtr.Zero;
      response["pixelSizePlacementVersion"] = 1;
      response["windowDpi"] = MainWindow.GetDpiForWindow(target.Hwnd);
      response["dpiAwareness"] = MonitorDpiHelper.GetWindowAwareness(target.Hwnd);
      response["ok"] = true;
    }

    /// <summary>Clicks only when the original foreground process, window and point remain valid.</summary>
    public void guardedClick(string request, Dictionary<string, object> response) {
      void help() {
        Log.Info($"""
                  点击识别结果，并重新验证原前台窗口
                    target: captureClickTarget 返回的窗口对象 (必需)
                    x: 屏幕绝对 X 整数坐标 (必需)
                    y: 屏幕绝对 Y 整数坐标 (必需)
                    返回 ok: 点击是否执行；窗口变化或坐标在窗口外时为 false
                  """, "", "", true);
      }

      if (isHelp(request, true)) {
        help();
        return;
      }

      response["ok"] = false;
      JObject data;
      JObject source;
      int x, y, pid, left, top, right, bottom;
      long hwndValue, startTicks;
      string className;
      try {
        data = JObject.Parse(request);
        source = data["target"] as JObject;
        if (source == null || data["x"]?.Type != JTokenType.Integer || data["y"]?.Type != JTokenType.Integer ||
            source["hwnd"]?.Type != JTokenType.String || source["pid"]?.Type != JTokenType.Integer ||
            source["startTicks"]?.Type != JTokenType.String || source["className"]?.Type != JTokenType.String ||
            source["left"]?.Type != JTokenType.Integer || source["top"]?.Type != JTokenType.Integer ||
            source["right"]?.Type != JTokenType.Integer || source["bottom"]?.Type != JTokenType.Integer) {
          help();
          return;
        }
        x = data.Value<int>("x"); y = data.Value<int>("y");
        pid = source.Value<int>("pid");
        left = source.Value<int>("left"); top = source.Value<int>("top");
        right = source.Value<int>("right"); bottom = source.Value<int>("bottom");
        className = source.Value<string>("className");
        if (!long.TryParse(source.Value<string>("hwnd"), out hwndValue) ||
            !long.TryParse(source.Value<string>("startTicks"), out startTicks) ||
            hwndValue == 0 || pid <= 0 || startTicks <= 0 || string.IsNullOrEmpty(className) ||
            className.Length > 256 || left >= right || top >= bottom) {
          help();
          return;
        }
      } catch (Exception e) when (e is Newtonsoft.Json.JsonException || e is FormatException || e is OverflowException || e is ArgumentException) {
        help();
        return;
      }

      using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
      if (x < left || x >= right || y < top || y >= bottom ||
          !SystemInformation.VirtualScreen.Contains(x, y)) {
        return;
      }
      var expected = new IntPtr(hwndValue);
      var current = ReadClickTarget(WindowApi.GetForegroundWindow());
      if (!SameClickTarget(current, expected, pid, startTicks, className, left, top, right, bottom) ||
          GetAncestor(WindowApi.WindowFromPoint(new Point(x, y)), 2) != expected) {
        return;
      }

      CmdBeanHandler.BackupPoint();
      try {
        Mouse.MoveTo(x, y);
        current = ReadClickTarget(WindowApi.GetForegroundWindow());
        if (!SameClickTarget(current, expected, pid, startTicks, className, left, top, right, bottom) ||
            GetAncestor(WindowApi.WindowFromPoint(new Point(x, y)), 2) != expected) {
          return;
        }
        Mouse.Click(System.Windows.Input.MouseButton.Left);
        response["ok"] = true;
      } finally {
        CmdBeanHandler.RebackPoint();
      }
    }

    /// <summary>Reads one window's stable identity and visible bounds without retaining the process object.</summary>
    internal static ClickTarget ReadClickTarget(IntPtr hwnd) {
      if (hwnd == IntPtr.Zero || !WindowApi.ExistWindow(hwnd)) return null;
      try {
        using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
        using (var process = WindowApi.GetProcess(hwnd)) {
          var bounds = new WindowApi.RECT();
          if (!WindowApi.GetWindowRect(hwnd, ref bounds) || bounds.Left >= bounds.Right || bounds.Top >= bounds.Bottom)
            return null;
          var className = WindowApi.GetClassName(hwnd);
          if (string.IsNullOrEmpty(className)) return null;
          return new ClickTarget {
            Hwnd = hwnd, Pid = process.Id, StartTicks = process.StartTime.ToUniversalTime().Ticks,
            ClassName = className, Bounds = bounds
          };
        }
      } catch (Exception e) when (e is Win32Exception || e is InvalidOperationException || e is ArgumentException) {
        return null;
      }
    }

    /// <summary>Requires exact foreground identity and unchanged bounds immediately before a click.</summary>
    internal static bool SameClickTarget(ClickTarget current, IntPtr hwnd, int pid, long ticks, string className,
      int left, int top, int right, int bottom) {
      return SameClickIdentity(current, hwnd, pid, ticks, className) && current.Bounds.Left == left && current.Bounds.Top == top &&
             current.Bounds.Right == right && current.Bounds.Bottom == bottom;
    }

    /// <summary>Rechecks HWND reuse and process replacement after a synchronous native placement.</summary>
    internal static bool SameClickIdentity(ClickTarget current, IntPtr hwnd, int pid, long ticks, string className) {
      return current != null && current.Hwnd == hwnd && current.Pid == pid && current.StartTicks == ticks && current.ClassName == className;
    }
  }
}
