using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Markup;
using Emgu.CV.Util;
using fast;
using fast.cmds;
using fast.loader;
using fast.proto;
using fast.tools;
using fast.utils;
using FastGrpc;
using Grpc.Core;
using JiebaNet.Segmenter.Common;
using ServiceStack.Text;
using static fast.TaskThread;
using Js = fast.loader.Js;
using Keyboard = fast.utils.Keyboard;
using StringExtensions = ServiceStack.Common.StringExtensions;

namespace fastGrpc {
  public class ExeImpl : Exe.ExeBase {
    private static long latestJsServerTimestamp;
    private static int latestJsServerPid;
    private static readonly object jsServerHandoverLock = new object();

    public override Task<Response> emit(RequestCommon request, ServerCallContext context) {
      if (request.Topic == WindowChange.Topic)
        return WindowChange.HandleAsync(request.Data, context);

      // This fixed RPC must receive the real authenticated call context, never reflective dispatch.
      if (request.Topic == ConfigurationRuntimeBridge.Topic) {
        var result = ConfigurationRuntimeBridge.Handle(request.Data, context);
        return Task.FromResult(new Response { Ok = (bool)result["ok"], Data = result.ToString(Newtonsoft.Json.Formatting.None) });
      }
      if (request.Topic == PythonScriptIdentityBridge.Topic) {
        var result = PythonScriptIdentityBridge.Handle(request.Data, context);
        return Task.FromResult(new Response { Ok = (bool)result["ok"], Data = result.ToString(Newtonsoft.Json.Formatting.None) });
      }
      if (string.IsNullOrWhiteSpace(request.Topic)) {
        throw new FastException("topic 不能为空: grpc.emit");
      }

      Dictionary<string, object> res = new Dictionary<string, object>();
      EmitHandler emitHandler = new EmitHandler();
      var ms = emitHandler.GetType().GetMethods();
      bool has = false;
      foreach (var methodInfo in ms) {
        if (methodInfo.Name == request.Topic ||
            methodInfo.Name == request.Topic[0].ToString().ToLower() + request.Topic.Substring(1)) {
          has = true;
          try {
            methodInfo.Invoke(emitHandler, new object[] { request.Data, res });
          } catch (TargetInvocationException e) {
            var exception = e.GetBaseException();
            if (exception is not SilenceException) {
              var origin = exception.TargetSite?.Name ?? "unknown";
              Log.Error($"grpc.emit handler failed: {exception.GetType().Name}; handler={methodInfo.Name}; origin={origin}");
            }
          }

          break;
        }
      }

      if (!has) {
        var title = $"未实现 [{request.Topic}] - grpc.emit";
        Log.Error(title, request.Topic, request.Topic, true);
        throw new FastException(title);
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = request.Topic == "scriptConfiguration" ? Newtonsoft.Json.JsonConvert.SerializeObject(res) : res.ToJson()
      });
    }


    /// <summary>
    /// 使用专用 protobuf 消息执行 OCR
    /// </summary>
    public override Task<OcrReply> Ocr(OcrRequest request, ServerCallContext context) {
      var reply = new OcrReply();
      try {
        if ((request.Capture && (request.Img.Length > 0 || request.ImageBytes.Length > 0)) ||
            (request.ImageBytes.Length > 0 && request.Img.Length > 0))
          throw new ArgumentException("OCR request modes are mutually exclusive");
        List<object[]> items;
        if (request.Capture) {
          using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
          if (request.Range.Length > 64) throw new ArgumentException("OCR capture range exceeds limit");
          var coordinates = request.Range.Split(',');
          if (coordinates.Length == 4 && coordinates.Any(part => part.Trim().Length > 2)) {
            if (!coordinates.All(part => int.TryParse(part, out _)))
              throw new ArgumentException("OCR capture range is invalid");
            var x1 = int.Parse(coordinates[0]);
            var y1 = int.Parse(coordinates[1]);
            var x2 = int.Parse(coordinates[2]);
            var y2 = int.Parse(coordinates[3]);
            var bounds = SystemInformation.VirtualScreen;
            if (x1 < bounds.Left || x2 > bounds.Right || y1 < bounds.Top || y2 > bounds.Bottom ||
                x2 <= x1 || y2 <= y1 || (long)(x2 - x1) * (y2 - y1) > 32_000_000)
              throw new ArgumentException("OCR capture range exceeds screen bounds");
          }
          using var admission = FastBroker.CoreClient.ReserveOcr();
          context.CancellationToken.ThrowIfCancellationRequested();
          var origin = new Point();
          var images = new Images();
          Screen screen;
          Bitmap image;
          try {
            screen = Images.GetCaptureScreen(out var windowBounds);
            image = images.ScreenShot(request.Range, screen, 10, ref origin, 32_000_000, windowBounds);
          } catch (InvalidOperationException) {
            reply.Error = "OCR capture window is unavailable";
            return Task.FromResult(reply);
          }
          using (image) {
            MonitorDpiHelper.GetSysDpiForScreen(screen, out var dpiX, out _);
            var percent = (int)Math.Round(dpiX * 100.0 / 96);
            items = OcrService.Recognize(image, percent, false, screen.Bounds.Width, screen.Bounds.Height);
            admission.Dispose(); // Preview lifetime must not reserve recognition capacity.
            if (request.IsShow) images.ShowOcrResult(image, items);
          }
          reply.X = origin.X;
          reply.Y = origin.Y;
        } else if (request.ImageBytes.Length > 0) {
          if (request.ImageBytes.Length > 16 * 1024 * 1024) throw new ArgumentException("OCR PNG input exceeds limit");
          items = OcrService.Recognize(request.ImageBytes.ToByteArray(), request.IsShow);
        } else {
          items = OcrService.Recognize(request.Img, request.IsShow);
        }
        if (items != null) {
          foreach (var item in items) {
            var box = (int[])item[0];
            reply.Items.Add(new OcrItem {
              CenterX = box[0],
              CenterY = box[1],
              Width = box[2],
              Height = box[3],
              Text = (string)item[1],
              Score = Convert.ToSingle(item[2])
            });
          }
        }
        reply.Ok = true;
      } catch (FastBroker.LicenseAccessException error) {
        throw VisionLicenseError(error);
      } catch (Exception e) {
        if (request.Capture || request.ImageBytes.Length > 0) {
          var failure = e as FastBroker.CoreRequestException;
#if !RELEASE
          if (!string.IsNullOrEmpty(failure?.DisplayDetail)) {
            // Log.Error keeps Core details in the local plain-text view only.
            Log.Error(failure, title: "In-memory OCR failed");
          } else
#endif
          {
            var origin = failure?.FailureOrigin;
            Log.Error("In-memory OCR failed: " + e.GetType().Name + (origin == null ? "" : "; cause=" + origin));
            Log.Error(e.StackTrace ?? "OCR stack unavailable");
          }
          reply.Error = "In-memory OCR failed";
        } else {
          if (e.Message.IndexOf("free community edition", StringComparison.OrdinalIgnoreCase) < 0 ||
              e.Message.IndexOf("box sizes <100", StringComparison.OrdinalIgnoreCase) < 0) Log.Error(e);
          reply.Error = e.Message;
        }
      }
      return Task.FromResult(reply);
    }

    /// <summary>Returns a terminal RPC error rather than a miss that a recognition caller would retry.</summary>
    private static RpcException VisionLicenseError(FastBroker.LicenseAccessException error) {
      var status = error.Status == FastContracts.LicenseAccessStatus.FreeLimitReached
        ? StatusCode.ResourceExhausted : StatusCode.PermissionDenied;
      return new RpcException(new Status(status, error.Status.ToString()));
    }

    public override Task<Response> GetPinyinFull(Request request, ServerCallContext context) {
      var pinyin = Pinyin.getPinyinNotAllZh(request.Data, true);

      return Task.FromResult(new Response {
        Ok = true,
        Data = pinyin
      });
    }


    public override Task<Response> willCtrlShiftW(Request request, ServerCallContext context) {
      CmdBeanHandler.CountCtrlShiftW = Convert.ToInt32(request.Data);

      return Task.FromResult(new Response {
        Ok = true
      });
    }


    public override Task<Response> getCmdForTerminal(Request request, ServerCallContext context) {
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.Snapshot snapshot;
        var ok = WindowsTerminalInput.TryRead(out snapshot);
        return Task.FromResult(new Response { Ok = ok, Data = ok ? snapshot.Command : "" });
      }
      string t = "";
      if (F.isTerminal()) {
        ShiftSpace.ctrlAForTerminal();
        t = App.mainWindow.ctrlC();
        t = ShiftSpace.getCmdForTerminal(t);
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = t,
      });
    }

    public override Task<Response> ctrlAForTerminal(Request request, ServerCallContext context) {
      if (F.isWindowsTerminal()) {
        WindowsTerminalInput.Snapshot snapshot;
        var ok = WindowsTerminalInput.TryRead(out snapshot);
        return Task.FromResult(new Response { Ok = ok, Data = ok ? snapshot.Command : "" });
      }
      string t = "";
      if (F.isTerminal()) {
        ShiftSpace.ctrlAForTerminal();
        t = App.mainWindow.ctrlC();
        ShiftSpace.cancelCtrlAForTerminal();
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = t,
      });
    }

    public override Task<Response> editWithVscode(Request request, ServerCallContext context) {
      var file = request.Data;
      CodeEdit.Edit(file);
      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> isRunningF13(Request request, ServerCallContext context) {
      if (request.Data == "true") {
        App.mainWindow.isRunningF13 = true;
      } else if (request.Data == "perfectMatch") {
        App.mainWindow.lastHasPerfectMatchTime = DateTime.Now;
      } else {
        App.mainWindow.isRunningF13 = false;
      }

      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> GetIdeaState(Request request, ServerCallContext context) {
      string r = "{}";

      try {
        var ideaState = F.getIdeaState();
        if (ideaState.ContainsKey("ok")) {
          r = ideaState.ToJson();
        }
      } catch (Exception) {
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = r
      });
    }

    public override Task<Response> ctrlF(Request request, ServerCallContext context) {
      CmdBeanHandler.BackupClip();
      CmdBeanHandler.RebackClip(); // 紧跟BackupClip 刷新防抖 防止中途影响复制

      return Task.FromResult(new Response {
        Ok = F.WaitRun(ShiftSpace.ctrlF, request.Data),
      });
    }

    public override Task<Response> hasAuto(Request request, ServerCallContext context) {
      App.mainWindow.autoHwnd = WindowApi.GetForegroundWindow();
      F.Debounce(() => {
        F.RunUI(() => {
          App.stateBox.Show();
          App.stateBox.MsgText.Text = "A";
          App.stateBox.MsgText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "SuccessBrush");
          F.Debounce(8000, () => { F.RunUI(() => { App.stateBox.Hide(); }); });
        });
      });


      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> isRunningProcess(Request request, ServerCallContext context) {
      var isRunning = Process.GetProcessesByName(Regex.Replace(request.Data, @"\.exe$", "")).Length > 0;
      return Task.FromResult(new Response {
        Ok = isRunning,
      });
    }

    public override Task<Response> responseCommon(Request request, ServerCallContext context) {
      var type = "responseCallBack";
      try {
        var map = Json.ToDict(request.Data);
        var id = Convert.ToInt64(map["id"]);
        if (!PublishRequest.tasks.TryGetValue(id, out var r)) {
          return Task.FromResult(new Response {
            Ok = true,
          });
        }

        // Execution completions require their token and the ordered command-result channel.
        if (r.AutoDotToken > 0) return Task.FromResult(new Response { Ok = false });
        r.updateTime = DateTime.Now;
        type = $"[{r.Type}] " + type;
        r.callback?.Invoke(map);
      } catch (Exception e) {
        Log.Error(type + " " + I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "실패:", ["en"] = "failed:", ["zh-CN"] = "异常:", ["zh-TW"] = "發生例外:",
          ["es"] = "falló:", ["ja"] = "失敗しました:", ["de"] = "fehlgeschlagen:",
          ["fr"] = "a échoué :"
        }) + " " + e);
      }

      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> winRun(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Ok = F.WinRun(request.Data),
      });
    }


    public override Task<Response> GetClipboard(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Ok = true,
        Data = MainWindow.getClipText(),
      });
    }

    public override Task<Response> SetCurrentUrl(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Ok = F.ConfirmCurrentUrl(request.Data),
      });
    }

    public override Task<Response> GetTopWindowProcess(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Data = WindowApi.GetProcessName(WindowApi.GetForegroundWindow())
      });
    }

    public string GetTopParentTitle(IntPtr hWnd) {
      var t = WindowApi.GetTitle(hWnd);
      if (t != "") {
        return t;
      }

      var parent = WindowApi.GetParent(hWnd);


      if (parent != IntPtr.Zero) {
        return GetTopParentTitle(parent);
      }

      return "";
    }

    public override Task<Response> GetTopWindowTitle(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Data = GetTopParentTitle(WindowApi.GetForegroundWindow())
      });
    }

    public override Task<Response> ShowOk(Request request, ServerCallContext context) {
      F.showOk();

      return Task.FromResult(new Response {
        Ok = true,
      });
    }


    public override Task<Response> FindFunName(Request request, ServerCallContext context) {
      List<string> names = new List<string>();
      foreach (var cmd in Input.GetCommandsSnapshot()) {
        if (cmd.ChildName == null) continue;
        if (Regex.IsMatch(cmd.FilePath, @"[\\/-]" + Regex.Escape(request.Data) + "$")) {
          if (cmd.RegionName != null) {
            names.Add(cmd.Name + "❄" + cmd.RegionName);
          } else {
            names.Add(cmd.Name);
          }
        }
      }


      return Task.FromResult(new Response {
        Ok = true,
        Data = names.ToJson(),
      });
    }

    private static readonly SemaphoreSlim childNameQueryGate = new SemaphoreSlim(1, 1);

    /// <summary>Stops waiting after 15 ms without cancelling Core or queuing overlapping lookups.</summary>
    public override async Task<Response> FindChildName(Request request, ServerCallContext context) {
      var empty = new Response { Ok = true, Data = "[]" };
      if (!childNameQueryGate.Wait(0)) return empty;
      var lookup = Task.Run(() => {
        try { return FindChildNameResponse(request.Data.Split(',')); }
        catch (Exception error) { Log.Error(error); return empty; }
        finally { childNameQueryGate.Release(); }
      });
      return await Task.WhenAny(lookup, Task.Delay(15)).ConfigureAwait(false) == lookup
        ? await lookup.ConfigureAwait(false) : empty;
    }

    /// <summary>Formats indexed candidates with the existing context groups and source order.</summary>
    private static Response FindChildNameResponse(string[] keys) {
      List<Dictionary<string, string>> cmds = new List<Dictionary<string, string>>();
      List<Dictionary<string, string>> cmdsLow = new List<Dictionary<string, string>>();

      var candidates = Input.FindChildNameCommands(keys);
      if (candidates.Length > 15) return new Response { Ok = true, Data = "[]" };
      var matchingProcesses = new Dictionary<string, string>();
      foreach (var cmd in candidates) {
        var name = cmd.NameOrigin.ToLower();
        CmdBeanHandler.SetSimpleName(cmd);
        var name_ = Regex.Matches(cmd.NameOrigin, @"^\[.*?\]")[0].Value +
                    Regex.Replace(cmd.NameSimple, @"^\[.*?\]", "");

        Dictionary<string, string> c = new Dictionary<string, string>();
        c["name"] = name_;
        c["filePath"] = cmd.FilePath;
        c["tips"] = cmd.Tips;
        if (MainWindow.isFromMsgBox) {
          if (name.Contains(MsgBox.nameFunList)) {
            cmds.Add(c);
          } else {
            cmdsLow.Add(c);
          }

          continue;
        }

        if (Search.isProcessMatch(cmd, matchingProcesses) && Search.IsSearchTitleMatch(cmd, matchingProcesses)) {
          cmds.Add(c);
        } else {
          cmdsLow.Add(c);
        }
      }

      if (cmdsLow.Count > 0) {
        cmds.Add(new Dictionary<string, string>());
        cmds.AddRange(cmdsLow);
      }

      if (cmds.Count > 15) cmds.Clear();
      return new Response {
        Ok = true,
        Data = cmds.ToJson(),
      };
    }

    public override Task<Response> GetPinyin(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Ok = true,
        Data = PinyinConvert.GetIndexes(request.Data, false, searchLocale: "zh-CN").ToJson(),
      });
    }


    public override Task<Response> scriptSync(Request request, ServerCallContext context) {
      var req = Json.ToDict(request.Data);
      string cmd = req["script"].ToString().Trim();
      string fromFile = req["fromFile"].ToString();

      return Task.FromResult(new Response {
        Ok = WindowsTerminalInput.RunResponse(req.TryGetValue("inputTimingId", out var timingId) ? timingId?.ToString() : null,
          () => InputTiming.Run(InputTiming.Resolve(timingId?.ToString() ?? ""), () => F.script(cmd, fromFile, req.TryGetValue("autoDotToken", out var token) && long.TryParse(token?.ToString(), out var parsedToken) ? parsedToken : 0))),
      });
    }


    public override Task<Response> ctrlC(Request request, ServerCallContext context) {
      CmdBeanHandler.BackupClip();
      CmdBeanHandler.RebackClip(); // 紧跟BackupClip 刷新防抖 防止中途影响复制
      string t = App.mainWindow.ctrlC(true);
      if (string.IsNullOrWhiteSpace(t)) {
        t = App.mainWindow.ctrlC(true);
      }

      if (string.IsNullOrWhiteSpace(t)) {
        t = App.mainWindow.ctrlC(true);
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = t,
      });
    }

    public override Task<Response> OnJsCmdChanged(Request request, ServerCallContext context) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      string fileName = request.Data;
      FileInfo projectFile = null;
      var projectSeparator = fileName.IndexOf('|');
      if (projectSeparator > 0) {
        var project = fileName.Substring(0, projectSeparator);
        fileName = fileName.Substring(projectSeparator + 1);
        if (project == "runtime" && fileName == "*") {
          ScriptConfigurationService.PrepareBindings();
          Js.Refresh();
          Input.Refresh();
          Copy.Refresh();
          HotkeyCmd.Refresh();
          return Task.FromResult(new Response {Ok = true});
        }

        var projectRoot = project == "runtime" ? Settings.NodeRuntimeProjectRoot :
          project == "application" ? Settings.NodeProjectRoot : null;
        if (string.IsNullOrWhiteSpace(projectRoot)) {
          return Task.FromResult(new Response {Ok = true});
        }

        if (Path.IsPathRooted(fileName) || fileName.Split('/', '\\').Any(part => part == ".." || part == "."))
          return Task.FromResult(new Response { Ok = false });
        projectFile = new FileInfo(Path.Combine(projectRoot, fileName.Replace('/', '\\')));
      }

      if (Path.IsPathRooted(fileName) || fileName.Split('/', '\\').Any(part => part == ".." || part == "."))
        return Task.FromResult(new Response { Ok = false });
      var changedFile = projectFile ?? new FileInfo(Path.Combine(Settings.NodeProjectRoot, fileName.Replace('/', '\\')));
      ScriptConfigurationService.FileChanged(changedFile.FullName);
      if (new[] { "cmd/", "cmd\\", "copy/", "copy\\", "input/", "input\\", "hotkey/", "hotkey\\" }.Any(prefix => fileName.StartsWith(prefix, StringComparison.Ordinal)))
        return Task.FromResult(new Response { Ok = true });

      if (fileName.StartsWith("input")) {
        Input.GetCmd(
          projectFile ?? new FileInfo(Input.inDir.FullName + Regex.Replace(fileName, @"^input", "")),
          out var isChanged);
        if (isChanged) {
          // // todo 刷新一次可能不正常
          // Input.Refresh();
          // Search.Default().Refresh(true);

          Input.Refresh();
          Search.Default().Refresh(true);
        }
      } else if (fileName.StartsWith("copy")) {
        Copy.GetCmd(
          projectFile ?? new FileInfo(Copy.copyDir.FullName + Regex.Replace(fileName, @"^copy", "")),
          out var isChanged);
        if (isChanged) {
          Copy.Refresh();
          Search.Default().Refresh(true);
        }
      } else if (fileName.StartsWith("hotkey")) {
        var fileInfo = projectFile ?? new FileInfo(HotkeyCmd.cmdDir.FullName + fileName.Replace("hotkey", ""));
        try {
          if (!fileInfo.Exists || !HotkeyCmd.cmdsOfFile.ContainsKey(fileInfo.FullName)) {
            HotkeyCmd.Refresh();
          } else {
            HotkeyCmd.GetCmd(fileInfo, out var isChanged);
            if (isChanged) HotkeyCmd.Refresh();
          }
        } catch (Exception e) {
          Log.Error(e);
        }
      }


      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> RestartFastJs(Request request, ServerCallContext context) {
      // Acknowledge the caller without waiting for that same Node process to exit.
      Runner.aThread = () => Js.RestartFastJs();
      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> SetJsPid(Request request, ServerCallContext context) {
      var parts = (request.Data ?? "").Split(':');
      if (!int.TryParse(parts.LastOrDefault(), out var pid) || pid <= 0) {
        return Task.FromResult(new Response { Ok = false, Data = "Node PID 无效" });
      }
      if (!NodeServiceSession.IsCaller(context, pid))
        throw new RpcException(new Status(StatusCode.Unauthenticated, "Node service authentication required"));

      long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      if (parts.Length > 1 && long.TryParse(parts[0], out var parsedTimestamp)) {
        timestamp = parsedTimestamp;
      }

      lock (jsServerHandoverLock) {
        List<int> oldPids;
        lock (App.nodejsPidsLock) {
          if (timestamp < latestJsServerTimestamp ||
              (timestamp == latestJsServerTimestamp && pid < latestJsServerPid)) {
            return Task.FromResult(new Response { Ok = false, Data = "已被更新的 Node 服务接管" });
          }

          if (timestamp == latestJsServerTimestamp && pid == latestJsServerPid) {
            NodeServiceSession.MarkRegistered(pid);
            Js.PublishHandshake();
            return Task.FromResult(new Response { Ok = true });
          }

          oldPids = App.nodejsPids
            .Select(value => int.TryParse(value, out var oldPid) ? oldPid : 0)
            .Where(oldPid => oldPid > 0 && oldPid != pid)
            .Distinct()
            .ToList();
        }

        foreach (var oldPid in oldPids) {
          if (!StopNodeProcess(oldPid, pid))
            return Task.FromResult(new Response { Ok = false, Data = "NODE_PREDECESSOR_EXIT_PENDING" });
        }

        lock (App.nodejsPidsLock) {
          App.nodejsPids.Clear();
          App.nodejsPids.Add(pid.ToString());
          latestJsServerTimestamp = timestamp;
          latestJsServerPid = pid;
        }
        Js.RememberJsPid(pid);
        NodeServiceSession.MarkRegistered(pid);
        // A replacement Node needs Host metadata even while the previous liveness flag is still true.
        Js.PublishHandshake();
        GrpcMessageBus.Publish(Channels.ToFocusCmdContent, Json.ToJson(App.topWindow?.ForStartupSync()));

        return Task.FromResult(new Response { Ok = true });
      }
    }

    /// <summary>Waits for the exact predecessor to flush and exit before admitting its replacement.</summary>
    private static bool StopNodeProcess(int pid, int currentPid) {
      if (pid == currentPid || !NodeServiceSession.IsKnownProcess(pid)) return true;
      try {
        using (var process = NodeServiceSession.OpenRememberedProcess(pid, out _, out _)) {
          if (process == null) return !NodeServiceSession.IsKnownProcess(pid);
          NodeServiceSession.RequestRetirement(pid);
          return process.WaitForExit(15000);
        }
      } catch (Exception) {
        return !NodeServiceSession.IsKnownProcess(pid);
      }
    }

    public override Task<Response> IsRunning(Request request, ServerCallContext context) {
      var title = request.Data;
      IntPtr hwnd = WindowApi.FindWindow(null, title);


      Dictionary<string, string> map = new Dictionary<string, string>();

      map["hwnd"] = hwnd.ToString();
      map["topHwnd"] = WindowApi.GetForegroundWindow().ToString();

      return Task.FromResult(new Response {
        Ok = hwnd != IntPtr.Zero,
        Data = map.ToJson()
      });
    }

    public override Task<Response> CloseWindow(Request request, ServerCallContext context) {
      int count = 0;
      bool has = false;
      var title = request.Data;
      title = title.Trim();
      if (title != "idea64") {
        DateTime closeDeadline = DateTime.Now.AddSeconds(5);
        while (true) {
          if (DateTime.Now >= closeDeadline) break;
          IntPtr hwnd = WindowApi.FindWindow(null, title);
          if (hwnd == IntPtr.Zero) {
            hwnd = WindowApi.FindWindow(title, null);
            if (hwnd == IntPtr.Zero) {
              if (title == "chrome" || title == "chrome.exe") {
                var processName = Regex.Replace(title, @"\.exe$", "");
                var ps = Process.GetProcessesByName(processName);
                foreach (var p in ps) {
                  if (!string.IsNullOrWhiteSpace(p.MainWindowTitle)) {
                    hwnd = p.MainWindowHandle;
                    break;
                  }
                }
              }

              if (hwnd == IntPtr.Zero) break;
            }
          }

          count++;
          has = true;
          WindowApi.CloseWindow(hwnd);
          Thread.Sleep(50);
        }
      }

      if (!has) {
        DateTime t_ = DateTime.Now;
        while (true) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 6000) break;

          var processName = Regex.Replace(title, @"\.exe$", "");
          var ps = Process.GetProcessesByName(processName);
          if (ps.Length == 0) break;

          foreach (var p in ps) {
            if (!F.isCodeEditer(processName)) continue;
            F.setTopWindown(processName);
            Thread.Sleep(500);
            var hwnd = TopWindowMsg.GetForegroundWindow();
            var topWindow = new TopWindowMsg(hwnd);
            if (topWindow.GetProcess().ProcessName == processName) {
              Keyboard.Press(Key.RightAlt);
              Keyboard.Press(Key.F4);
              Keyboard.Release(Key.F4);
              Keyboard.Release(Key.RightAlt);
              Thread.Sleep(500);
              has = true;
            }
          }


          Thread.Sleep(10);
        }
      }

      if (!has) {
        DateTime t_ = DateTime.Now;
        while (true) {
          if (DateTime.Now.Subtract(t_).TotalMilliseconds > 5_000) break;
          var processName = Regex.Replace(title, @"\.exe$", "");
          var ps = Process.GetProcessesByName(processName);
          if (ps.Length == 0) break;

          foreach (var p in ps) {
            processName = Regex.Replace(title, @"\.exe$", "");
            if (processName.Length != 0) {
              Cmd.RunCmd($"taskkill /f /im \"{processName + ".exe"}\"");
              has = true;
            }

            return Task.FromResult(new Response {
              Ok = false,
            });
          }

          Thread.Sleep(10);
        }
      }


      // cmd
      if (!has) {
        var ps = Process.GetProcessesByName("cmd");
        foreach (var p in ps) {
          var t = Regex.Replace(p.MainWindowTitle, @"^(管理员:|选择)\s*", "");
          t = t.Trim();
          if (t != title) continue;
          p.CloseMainWindow();
          Thread.Sleep(50);
        }
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = count.ToString()
      });
    }

    public override Task<Response> GetTopWindow(Request request, ServerCallContext context) {
      return Task.FromResult(new Response {
        Data = WindowApi.GetForegroundWindow().ToString()
      });
    }

    public override Task<Response> SetTopWindow(Request request, ServerCallContext context) {
      bool isForeground = false;
      if (Regex.IsMatch(request.Data, @"^\d+$")) {
        isForeground = WindowApi.SetForeground(new IntPtr(long.Parse(request.Data)));
      } else if (request.Data.StartsWith("{")) {
        var dict = Json.ToDict(request.Data);

        try {
          string process = (string)dict["process"];
          
          string title = null;
          string url = null;
          bool isNotTitle = false;
          if (dict.ContainsKey("title")) {
            title = (string)dict["title"];
            if (dict.ContainsKey("isNotTitle")) {
              isNotTitle = (bool)dict["isNotTitle"];
            }
          }

          if (dict.ContainsKey("url")) {
            url = (string)dict["url"];
          }

          if (!StringExtensions.IsNullOrEmpty(title) && !(title.StartsWith("^") || title.EndsWith("$"))) {
            if (!title.StartsWith(" ")) {
              title = "\\b" + title;
            }

            if (!title.EndsWith(" ")) {
              title += "\\b";
            }
          }

          isForeground = F.setTopWindown(process, title, isNotTitle, url);
        } catch (Exception e) {
          Log.Error("SetTopWindow: " + e);
        }
      }

      return Task.FromResult(new Response {
        Ok = isForeground,
      });
    }


    public override Task<Response> SetStateInfo(Request request, ServerCallContext context) {
      string info = request.Data;
      F.RunUI(() => { App.mainWindow.StateInfo.Text = info; });

      return Task.FromResult(new Response {
        Ok = true,
      });
    }

    public override Task<Response> Play(Request request, ServerCallContext context) {
      string file = request.Data;
      bool isPlaying = true;
      Runner.ThreadUI(App.mainWindow, () => {
        SoundPlayer soundPlayer = new SoundPlayer(
          file,
          () => { isPlaying = false; });

        soundPlayer.Play();
      });

      while (isPlaying) {
        Thread.Sleep(100);
      }

      return Task.FromResult(new Response {
        Ok = true,
      });
    }


    #region image

    public override Task<Response> ScreenShot(Request request, ServerCallContext context) {
      Dictionary<string, object> req = Json.ToDict(request.Data);

      var captureHwnd = Images.GetCaptureHwnd();
      string range = null;
      if (req.ContainsKey("range")) range = (string)req["range"];

      Dictionary<string, object> map = new Dictionary<string, object>();

      var filename = "";
      try {
        using var dpiScope = new MonitorDpiHelper.PhysicalDpiScope();
        if (captureHwnd == IntPtr.Zero) {
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "스크린샷 대상 창의 핸들을 찾을 수 없습니다", ["en"] = "Screenshot window handle not found", ["zh-CN"] = "未找到截图窗口句柄",
            ["zh-TW"] = "找不到截圖視窗控制代碼", ["es"] = "No se encontró el identificador de la ventana para la captura",
            ["ja"] = "スクリーンショット対象のウィンドウハンドルが見つかりません",
            ["de"] = "Fensterhandle für die Bildschirmaufnahme nicht gefunden",
            ["fr"] = "Handle de la fenêtre de capture introuvable"
          }));
          return Task.FromResult(new Response {
            Ok = false,
            Data = "未找到截图窗口"
          });
        }

        var screen = Images.GetCaptureScreen();
        
        // 清理
        var directory = new DirectoryInfo(App.tempDir);
        foreach (var file in directory.GetFiles("*.png")) {
          if (!file.Name.Contains(".t.") &&
              DateTime.Now.Subtract(file.CreationTime).TotalMilliseconds > 120_000) {
            try {
              file.Delete();
            } catch (IOException) { } // 文件仍在使用时留待下次清理
          }
        }

        Point p = new Point();
        using var img = new Images().ScreenShot(range, screen, 10, ref p);
        MonitorDpiHelper.GetSysDpiForScreen(screen, out var dpiX, out _);
        var scalePercent = (int)Math.Round(dpiX * 100.0 / 96);
        filename = Path.Combine(App.tempDir, ToBase36(DateTime.Now.ToFileTimeUtc()) + "_" + scalePercent + ".png");
        map["file"] = filename;
        map["x"] = p.X;
        map["y"] = p.Y;


        img.Save(filename);
      } catch (Exception e) {
        Log.Error("ScreenShot: " + e);
        return Task.FromResult(new Response {
          Ok = false,
          Data = "截图失败: " + e.Message
        });
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = map.ToJson()
      });
    }

    private static string ToBase36(long value) {
      const string chars = "0123456789abcdefghijklmnopqrstuvwxyz";
      var number = (ulong)value;
      var result = "";
      do {
        result = chars[(int)(number % 36)] + result;
        number /= 36;
      } while (number > 0);
      return result;
    }
    public override Task<Response> FindImages(Request request, ServerCallContext context) {
      Dictionary<string, object> req = Json.ToDict(request.Data);
      if (!req.ContainsKey("file")) {
        return Task.FromResult(new Response {
          Ok = false,
          Data = "未找到 file 属性",
        });
      }

      string filePath = (string)req["file"];
      try {
        bool isShow = false;

        try {
          if (req.ContainsKey("isShow")) {
            isShow = (bool)req["isShow"];
          }
        } catch (Exception) {
        }

        string range = null;

        try {
          if (req.ContainsKey("range")) {
            range = (string)req["range"];
          }
        } catch (Exception) {
        }

        bool withColor = true;
        try {
          if (req.ContainsKey("withColor")) {
            withColor = (bool)req["withColor"];
          }
        } catch (Exception) {
        }

        var maps = new Images().FindImages(filePath, isShow, range, withColor);
        return Task.FromResult(new Response {
          Ok = true,
          Data = maps.ToJson()
        });
      } catch (FastBroker.LicenseAccessException error) {
        throw VisionLicenseError(error);
      } catch (Exception) {
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = "{}"
      });
    }


    public override Task<Response> FindLikeImages(Request request, ServerCallContext context) {
      Dictionary<string, object> req = Json.ToDict(request.Data);
      if (!req.ContainsKey("file")) {
        return Task.FromResult(new Response {
          Ok = false,
          Data = "未找到 file 属性",
        });
      }

      string filePath = (string)req["file"];


      bool isShow = false;
      if (req.ContainsKey("isShow")) {
        isShow = (bool)req["isShow"];
      }


      string range = null;
      if (req.ContainsKey("range")) {
        range = (string)req["range"];
      }


      try {
        var maps = new Images().FindLikeImages(filePath, isShow, range);
        return Task.FromResult(new Response { Ok = true, Data = maps.ToJson() });
      } catch (FastBroker.LicenseAccessException error) {
        throw VisionLicenseError(error);
      }
    }


    public override Task<Response> PartitionImage(Request request, ServerCallContext context) {
      Dictionary<string, object> req = Json.ToDict(request.Data);
      if (!req.ContainsKey("file")) {
        return Task.FromResult(new Response {
          Ok = false,
          Data = "未找到 file 属性",
        });
      }

      string filePath = (string)req["file"];
      bool isShow = false;
      if (req.ContainsKey("isShow")) {
        isShow = (bool)req["isShow"];
      }

      new Images().Partition(filePath, isShow);


      string file_ = "";

      return Task.FromResult(new Response {
        Ok = true,
        Data = file_
      });
    }


    public override Task<Response> FindImage(Request request, ServerCallContext context) {
      string filePath = null;
      try {
        Dictionary<string, object> req = Json.ToDict(request.Data);
        if (!req.ContainsKey("file")) {
          return Task.FromResult(new Response {
            Ok = false,
            Data = "未找到 file 属性",
          });
        }

        filePath = (string)req["file"];


        bool withColor = true;
        if (req.ContainsKey("withColor")) {
          withColor = (bool)req["withColor"];
        }

        bool isShow = false;
        if (req.ContainsKey("isShow")) {
          isShow = (bool)req["isShow"];
        }

        string range = null;
        if (req.ContainsKey("range")) {
          range = req["range"].ToString();
        }

        var map = new Images().FindImage(filePath, range, withColor, isShow);
        return Task.FromResult(new Response {
          Ok = true,
          Data = map.ToJson(),
        });
      } catch (CvException ce) {
        if (ce.Message.Contains("!_src.empty()")) {
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "대상 이미지가 너무 흐릴 수 있습니다:", ["en"] = "Target image may be too blurry:", ["zh-CN"] = "目标图片可能太模糊:",
            ["zh-TW"] = "目標圖片可能太模糊:", ["es"] = "La imagen de destino puede estar demasiado borrosa:",
            ["ja"] = "対象画像が不鮮明すぎる可能性があります:", ["de"] = "Zielbild ist möglicherweise zu unscharf:",
            ["fr"] = "L'image cible est peut-être trop floue :"
          }) + " " + filePath);
        }

        Log.Error(ce);
      } catch (FastBroker.LicenseAccessException error) {
        throw VisionLicenseError(error);
      } catch (Exception e) {
        Log.Error(e);
      }

      return Task.FromResult(new Response {
        Ok = true,
        Data = "{}",
      });
    }

    #endregion
  }
}
