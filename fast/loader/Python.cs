using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Formatters.Binary;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using fast.cmds;
using fast.common.utils;
using fast.utils;
using ServiceStack.Common;
using Json = fast.utils.Json;

namespace fast.loader {
  [Loader]
  public class Python {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static Dictionary<string, List<CmdBean>> cmdsOfFile = new Dictionary<string, List<CmdBean>>();
    static string pyDir => Settings.PythonProjectRoot;

    /// <summary>Retains bundled Python presence at startup; an omitted portable or installed service stays disabled.</summary>
    private static readonly Lazy<bool> DefaultServiceEnabled = new Lazy<bool>(() =>
      Directory.Exists(Path.Combine(App.appPath, "fastpy")));

    /// <summary>Honors explicit projects and test profiles even after the installed default was disabled.</summary>
    private static bool ServiceEnabled => !string.IsNullOrWhiteSpace(SettingsService.Snapshot().Project.Python) || DefaultServiceEnabled.Value;

    /// <summary>Resolves the configured project-local venv interpreter without shell activation.</summary>
    public static string ExecutablePath {
      get {
        if (string.IsNullOrWhiteSpace(pyDir)) return "";
        var devFile = Path.Combine(pyDir, "dev.yml");
        var env = File.Exists(devFile) ? new Yml(devFile, true).Get("env") as string : null;
        return ResolveExecutablePath(pyDir, env);
      }
    }

    /// <summary>Preserves an explicit project environment; otherwise uses that project's local .venv.</summary>
    internal static string ResolveExecutablePath(string projectRoot, string environmentName) {
      if (string.IsNullOrWhiteSpace(projectRoot)) return "";
      var environment = string.IsNullOrWhiteSpace(environmentName) ? ".venv" : environmentName;
      return Path.Combine(Path.GetFullPath(Path.Combine(projectRoot, environment)), "Scripts", "python.exe");
    }

    /// <summary>Builds a direct local interpreter launch and reports missing files without a system fallback.</summary>
    internal static ProcessStartInfo CreatePythonStartInfo(string projectRoot, string executable) {
      if (!Path.IsPathRooted(executable) || !File.Exists(executable))
        throw new FileNotFoundException("Python runtime is missing; verify the project-local environment. No system Python fallback is permitted.", executable);
      var entry = Path.Combine(projectRoot, "fast.py");
      if (!File.Exists(entry))
        throw new FileNotFoundException("Python service entry is missing; preserve and verify the existing local fastpy service directory.", entry);
      return new ProcessStartInfo(executable) {
        CreateNoWindow = true, Arguments = "-u fast.py", WorkingDirectory = Path.GetFullPath(projectRoot),
        UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true,
        StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8
      };
    }

    /// <summary>Reports the actual interpreter without importing service code or user site initialization.</summary>
    internal static string CheckPythonRuntime(string executable) {
      var start = new ProcessStartInfo(executable) {
        Arguments = "-I -S -B -c \"import sys;print(sys.version.split()[0]);print(sys.executable);print(64 if sys.maxsize > 2**32 else 32)\"",
        CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
      };
      using (var process = Process.Start(start)) {
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000)) {
          process.Kill(); process.WaitForExit(1000);
          throw new InvalidOperationException("Python runtime inspection timed out.");
        }
        var text = output.GetAwaiter().GetResult(); error.GetAwaiter().GetResult();
        var lines = text.TrimEnd('\r', '\n').Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        Version version;
        if (process.ExitCode != 0 || text.Length > 4096 || lines.Length != 3 ||
            !Version.TryParse(lines[0], out version) || !Path.IsPathRooted(lines[1]) || (lines[2] != "32" && lines[2] != "64"))
          throw new InvalidOperationException("Python runtime inspection returned invalid version/path information.");
        return "version=" + lines[0] + ";arch=" + lines[2] + ";executable=" + lines[1];
      }
    }

    public static void Init() {
      if (!ServiceEnabled || string.IsNullOrWhiteSpace(pyDir) || !Directory.Exists(Path.Combine(pyDir, "cmd"))) {
        return;
      }


      InitPyFiles();
      TaskInit.Init();
    }

    public static int Count() {
      return mCmds.Count;
    }


    #region init

    public static void Refresh() {
      foreach (var cmdBean in mCmds) cmdBean.isInvalid = true;

      mCmds.Clear();
      cmdsOfFile.Clear();
      if (ServiceEnabled && !string.IsNullOrWhiteSpace(pyDir) && Directory.Exists(Path.Combine(pyDir, "cmd"))) {
        InitPyFiles();
        TaskInit.Init();
      }
    }


    private static void InitPyFiles() {
      //读取文件信息
      var directory = new DirectoryInfo(Path.Combine(pyDir, "cmd"));
      var dataDir = App.binDirectory + "\\data\\python\\";
      Directory.CreateDirectory(dataDir);
      var olds = new System.Collections.Generic.HashSet<string>(
        new DirectoryInfo(dataDir).GetFiles().Select(v => v.Name));


      foreach (var file in directory.GetFiles("*.py", SearchOption.AllDirectories)) {
        if (file.Name == "__init__.py") {
          continue;
        }

        // data/python ➞ 反序列号
        var md5 = LoaderFileIdentity.PythonCacheKey(typeof(CmdBean).Assembly.GetName().Name,
          file.FullName, MD5Code.GetMD5HashFromFile(file.FullName));
        var dataFilePath = dataDir + md5;
        if (new FileInfo(dataFilePath).Exists) {
          olds.Remove(md5);
          try {
            using (FileStream fs = File.Open(dataFilePath, FileMode.Open)) {
              BinaryFormatter bf = new BinaryFormatter();
              var ls = (List<CmdBean>)bf.Deserialize(fs);
              // Validate every binding before publishing any cached commands.
              if (ls == null || ls.Exists(cmd => cmd == null || !LoaderFileIdentity.SameFile(cmd.FilePath, file.FullName)))
                throw new System.Runtime.Serialization.SerializationException("Python cache source path mismatch.");

              foreach (var cmd in ls) {
                mCmds.Add(cmd);
                if (!cmdsOfFile.ContainsKey(cmd.FilePath)) {
                  cmdsOfFile[cmd.FilePath] = new List<CmdBean>();
                }

                cmd.EditEven += Cmd_EditEven;
              }
            }

            continue;
          } catch (Exception e) {
            Log.Error(I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "python 역직렬화 실패", ["en"] = "python deserialization failed", ["zh-CN"] = "python 反序列化失败",
              ["zh-TW"] = "python 反序列化失敗", ["es"] = "Error de deserialización de python",
              ["ja"] = "python の逆シリアル化に失敗しました", ["de"] = "python-Deserialisierung fehlgeschlagen",
              ["fr"] = "Échec de la désérialisation de python"
            }) + ":\n" + e);
          }
        }


        var cmds = GetCmd(file);

        // 序列号 ➞ data/python
        using (FileStream fs = File.Create(dataFilePath)) {
          BinaryFormatter bf = new BinaryFormatter();
          bf.Serialize(fs, cmds);
        }
      }

      foreach (var v in olds) {
        new FileInfo(dataDir + v).Delete();
      }

      Search.Default().Add(mCmds);
    }

    private static List<CmdBean> GetCmd(FileInfo file) {
      var cmds = new List<CmdBean>();
      var cmd = new CmdBean {
        WhatEnum = CmdWhatEnum.Python,
        Name = file.Name,
        FilePath = file.FullName,
        IcoString = IconFont.python,
        Executor = file.FullName,
      };
      cmd.EditEven += Cmd_EditEven;

      var tipBuilder = new StringBuilder();

      var encode = Encoding.UTF8;
      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        encode = EncodingType.GetType(file.FullName);
      }

      using (var fs = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) {
        using (var streamReader = new StreamReader(fs, encode)) {
          string input;

          //cmd.Name  cmd.tips  只从批处理文件最上面注释读取（中间不出现命令）
          var isStartReadCmd = false;
          var isEmptyStart = true;
          var argStrCount = 0; // argStr 出现 2 次 → 命令可输入参数
          bool isStartMain = false;

          StringBuilder body = new StringBuilder();


          while ((input = streamReader.ReadLine()) != null) {
            if (isEmptyStart && input.IsNullOrEmpty()) continue;

            isEmptyStart = false;

            var isComment = Regex.IsMatch(input, "^\\s*(#|''').*");
            var isHeadComment = !isStartReadCmd && isComment;
            if (isHeadComment)
              if (Regex.IsMatch(input, "^\\s*(###|''')\\s*")) { // ::●name
                cmd.Name = Regex.Replace(input, "^\\s*###|'''\\s*", "");
              } else if (Regex.IsMatch(input, "^\\s*#\\s*>>(?!>)\\s*")) { //:: → process
                cmd.OnlyForProcessName = Regex.Replace(input, "^\\s*#\\s*>>\\s*", "");
                cmd.IsUseForLastWindow = true;
              } else if (Regex.IsMatch(input, "^\\s*#\\s*!>>>\\s*")) { //:: → title
                cmd.titleRegexpNot = Regex.Replace(input, "^\\s*#\\s*!>>>\\s*", "").Trim();
              }else if (Regex.IsMatch(input, "^\\s*#\\s*>>>\\s*")) { //:: → title
                cmd.titleRegexp = Regex.Replace(input, "^\\s*#\\s*>>>\\s*", "").Trim();
                cmd.IsUseForLastWindow = true;
              } else if (Regex.IsMatch(input, "^\\s*#\\s*@(id|idEncoding)(?:\\s+|$)")) {
                // Persistent identity metadata is not a command title or user-facing tip.
              } else if (Regex.IsMatch(input, "^\\s*#\\s*@cron\\s+")) { // @cron * 12 * * *
                // 定时任务
                var cron = Regex.Replace(input, "^\\s*#\\s*@cron\\s+", "").Trim();
                cmd.Crontab = cron;
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*#\\s*", ""));
              } else if (Regex.IsMatch(input, "^\\s*#\\s*@tip(?:\\s+|$)")) {
                // @tip 输入提示
                cmd.Tip = Regex.Replace(input, "^\\s*#\\s*@tip(?:\\s+|$)", "").Trim();
              } else {
                tipBuilder.AppendLine(Regex.Replace(input, "^\\s*#\\s?", ""));
              }
            else
              isStartReadCmd = true;

            if (Regex.IsMatch(input, @"\barg\b")) argStrCount++;
            if (Regex.IsMatch(input, @"\bdef\s+main\b")) isStartMain = true;
            if (!isComment && isStartMain) {
              body.Append(input);
              body.Append('\n');
            }
          }

          if (body.Length > 0) {
            var hasD1Main = false;
            var hasD2Main = false;
            F.addDigitalSignToMain(body, cmd, ref hasD1Main, ref hasD2Main);
          }

          cmd.Tips = tipBuilder.ToString();
          cmds.Insert(0, cmd);
          if (argStrCount > 1)
            foreach (var e in cmds)
              e.canArgs = true;


          mCmds.Add(cmd);
          if (!cmdsOfFile.ContainsKey(cmd.FilePath)) cmdsOfFile[cmd.FilePath] = new List<CmdBean>();

          cmdsOfFile[cmd.FilePath].Add(cmd);
        }
      }

      return cmds;
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmd = (CmdBean)sender;
      var file = cmd.Executor;
      if (F.isOpenIdeaPyfast) {
        var map = new Dictionary<string, string>();
        map["process"] = F.ideaProcess;
        map["file"] = file;
        map["title"] = "pyfast";
        PublishRequest.of("gotoFile", map.ToJson());
        return;
      }


      CodeEdit.Edit(file, (h, ee) => {
        // 向 Python 服务发送清理对应文件缓存
        GrpcMessageBus.Publish(Channels.ToRefreshPyServer, file);
        cmd.isInvalid = true;
        var list = cmdsOfFile[file];
        foreach (var cmd2 in list) cmd2.isInvalid = true;

        list.Clear();

        Search.Default().Refresh();
        Search.Default().Add(GetCmd(new FileInfo(file)));
      });
    }

    #endregion


    public static bool isPyServerStart;

    public static void StartPyServer() {
      if (!ServiceEnabled) {
        Log.log.Info("PYTHON-SERVICE stage=startup code=disabled-unconfigured-excluded");
        return;
      }
      if (string.IsNullOrWhiteSpace(pyDir)) return;
      NodeServiceSession.StartPython();
      Runner.aThread = () => { CreateSubscription(); };
      EnsureFastPyRun();
    }

    /// <summary>
    /// 订阅
    /// </summary>
    private static void CreateSubscription() {
      // 订阅模式  要使用新的客户端
      var sub = GrpcMessageBus.CreateSubscription();

      sub.OnMessage += (channel, msg) => {
        switch (channel) {
          case Channels.ListenIsPyServerStartResult:
            if (msg == "true") {
              isPyServerStart = true;
            } else {
              isPyServerStart = false;
              EnsureFastPyRun();
            }


            break;
        }
      };
      sub.SubscribeToChannels(
        Channels.ListenIsPyServerStartResult
      );
    }


    private static bool isStarting;

    /// <summary>Synchronizes the current UI locale with the connected Python runtime.</summary>
    internal static void PublishHandshake() {
      GrpcMessageBus.Publish(Channels.ToIsPyServerStart, Json.ToJson(new {locale = Settings.Locale}));
    }

    public static void EnsureFastPyRun() {
      if (ServiceEndpoints.HostPort <= 0 || !ServiceEnabled || string.IsNullOrWhiteSpace(pyDir)) return;
      if (isStarting) return;
      isStarting = true;
      isPyServerStart = false;
      Runner.aThread = () => {
        // fast.py正在运行, reStart 不会重启fast.py
        for (var i = 0; i < 10; i++) {
          // 发广播看jsServer有没有打开
          PublishHandshake();
          Thread.Sleep(500);

          if (isPyServerStart) break;
        }

        Runner.aThreadInPool = EnsureFastPyRun_;
        isStarting = false;
      };
    }


    static DateTime lastStartPy = DateTime.MinValue;

    private static void EnsureFastPyRun_() {
      if (!ServiceEnabled || string.IsNullOrWhiteSpace(pyDir)) return;
      if (!isPyServerStart) {
        try {
          if (App.pythonProcess != null && !App.pythonProcess.HasExited) {
            return;
          }
        } catch (InvalidOperationException) {
        }

        if (DateTime.Now.Subtract(lastStartPy).TotalMilliseconds < 5000) {
          return;
        }

        lastStartPy = DateTime.Now;
        ProcessStartInfo start;
        try {
          start = CreatePythonStartInfo(pyDir, ExecutablePath);
          var runtime = CheckPythonRuntime(start.FileName);
          if (AppUpdates.DiagnosticTimingEnabled) Log.log.Info("PYTHON-RUNTIME " + runtime);
        } catch (Exception error) { Log.Error(error); return; }
        var proc = new Process { StartInfo = start };
        proc.StartInfo.EnvironmentVariables.Remove(OpenServiceAuth.EnvironmentKey);
        proc.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
        var outPutStream = new StringBuilder();
        DataReceivedEventHandler capture = (sender, line) => {
          if (line.Data == null) return;
          lock (outPutStream) {
            if (outPutStream.Length < 60000) outPutStream.AppendLine(line.Data);
          }
        };
        proc.OutputDataReceived += (sender, line) => { };
        proc.ErrorDataReceived += capture;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        App.pythonProcess = proc;
        {
          try {
            using var db = F.GetDbClient();
            db.Set("__fastPyPidIdentity", proc.Id + "|" + proc.StartTime.ToUniversalTime().Ticks + "|" +
              NodeProcessIdentity.ExecutablePath(proc) + "|" + NodeProcessIdentity.PythonEntryScript(proc));
          } catch (Exception error) { Log.ErrorOnlyLog("PYTHON-IDENTITY stage=remember code=" + error.GetType().Name); }
        }
        Runner.aThread = () => {
          Thread.Sleep(3000);
          string info;
          lock (outPutStream) info = outPutStream.ToString();
          if (!string.IsNullOrWhiteSpace(info)) {
            Log.Error(info, "", IconFont.python + " " + I18n.TLong(new Dictionary<string, string> {
              ["ko"] = "Python 서비스 시작:", ["en"] = "Start Python service:", ["zh-CN"] = "启动 Python 服务:",
              ["zh-TW"] = "啟動 Python 服務:", ["es"] = "Iniciar el servicio de Python:",
              ["ja"] = "Python サービスを起動:", ["de"] = "Python-Dienst starten:",
              ["fr"] = "Démarrer le service Python :"
            }), true);
          } else if (ReferenceEquals(App.pythonProcess, proc) && proc.HasExited && proc.ExitCode != 0) {
            Log.Error("Python service exited during startup with code " + proc.ExitCode + ".");
          }
        };
      }
    }
  }
}
