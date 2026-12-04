using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace fast.utils {

  /// <summary>
  /// Cmd 的摘要说明。
  /// </summary>
  public static class Cmd {
    /// <summary>
    /// 执行 CMD 语句并返回输出；start 命令启动后立即返回。
    /// </summary>
    /// <param name="cmd">要执行的CMD命令</param>
    /// <param name="workingDirectory">可选的命令工作目录，默认使用当前进程目录。</param>
    public static ResultBean RunCmd(string cmd, EventHandler beforeHandler = null, EventHandler afterHandler = null,
      string workingDirectory = null) {
      var result = new ResultBean();
      if (beforeHandler == null && afterHandler == null &&
          Regex.IsMatch(cmd, @"^\s*start(?:\s|$)", RegexOptions.IgnoreCase)) {
        Process.Start(new ProcessStartInfo("cmd.exe", "/c " + cmd) {
          CreateNoWindow = true,
          UseShellExecute = false,
          WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory
        });
        return result;
      }

      var isClosed = false;
      var isStopRead = false;

      var proc = new Process();

      var thread = new Thread(() => {
        proc.StartInfo.FileName = "cmd.exe";
        proc.StartInfo.CreateNoWindow = true;
        proc.StartInfo.UseShellExecute = false;
        proc.StartInfo.RedirectStandardError = true;
        proc.StartInfo.RedirectStandardInput = true;
        proc.StartInfo.RedirectStandardOutput = true;
        proc.Start();
        proc.StandardInput.WriteLine("setlocal enabledelayedexpansion");
          var cmdSrc = "cd /d \"" + (workingDirectory ?? Environment.CurrentDirectory) + "\"";
          proc.StandardInput.WriteLine(cmdSrc);

        beforeHandler?.Invoke(proc, null);
        proc.StandardInput.WriteLine(cmd);
        afterHandler?.Invoke(proc, null);

        proc.StandardInput.WriteLine("exit");

        var outPutStream = new StringBuilder();
        var lineIndex = 0;

        var bracketsCount = 0;// 小括号嵌套层数
        while (!isClosed) {
          var line = proc.StandardOutput.ReadLineAsync().Result;
          if (line == null) {
            Thread.Sleep(20);
            continue;
          }


          if (lineIndex++ < 2)//过滤掉命令行 版本信息
          {

            continue;
          }

          // 如: d:\>
          var isInputCmdInfo = line.Contains(">") &&
                               Directory.Exists(line.Split('>')[0]);


          if (isInputCmdInfo) {
            if (line.EndsWith(">exit")) {
              isClosed = true;
            }
          }


          var frontBracketsCount = Regex.Matches(line, "\\(").Count;
          bracketsCount += frontBracketsCount;

          var backBracketsCount = Regex.Matches(line, "\\)").Count;
          bracketsCount -= backBracketsCount;
          bracketsCount = bracketsCount < 0 ? 0 : bracketsCount; // 嵌套数不能为负



          if (!string.IsNullOrEmpty(line) &&
          !isInputCmdInfo &&
          bracketsCount == 0 &&
          backBracketsCount == frontBracketsCount) {
            outPutStream.Append(line + '\r');
          }





          // 内容太多
          if (outPutStream.Length > 60000) {
            outPutStream.Append("\r.\r.\r.\r");
            outPutStream.Append("[超出60000字]");
            isClosed = true;
          }


        }
        proc.StandardOutput.ReadLineAsync();
        result.Info = outPutStream.ToString();

        result.Error = proc.StandardError.ReadToEnd();

        proc.Close();
        isClosed = true;
        isStopRead = true;
      });
      thread.Start();


      var t = 0;

      // 等待执行
      while (!isClosed) {
        Thread.Sleep(20);
        t += 50;
        if (t > 20000) // 上限20s
        {
          break;
        }
      }
      isClosed = true;

      t = 0;
      // 等待读取完毕
      while (!isStopRead) {
        Thread.Sleep(20);
        t += 50;
        if (t > 1000) // 上限1s
        {
          break;
        }
      }


      return result;
    }





    /// <summary>
    /// 打开软件并执行命令
    /// </summary>
    /// <param name="programName">软件路径加名称（.exe文件）</param>
    /// <param name="cmd">要执行的命令</param>
    public static void RunProgram(string programName, string cmd) {
      Process proc = new Process();
      proc.StartInfo.CreateNoWindow = true;
      proc.StartInfo.FileName = programName;
      //proc.StartInfo.UseShellExecute = false;
      //proc.StartInfo.RedirectStandardError = true;
      //proc.StartInfo.RedirectStandardInput = true;
      //proc.StartInfo.RedirectStandardOutput = true;
      proc.Start();
      if (cmd.Length != 0) {
        proc.StandardInput.WriteLine(cmd);
      }
      //proc.Close();
    }
    /// <summary>
    /// 打开软件
    /// </summary>
    /// <param name="programName">软件路径加名称（.exe文件）</param>
    public static void RunProgram(string programName) {
      RunProgram(programName, "");
    }
  }

  public class ResultBean {
    public bool IsPlainText { get; set; }
    public string Title { get; set; }
    public string Error { get; set; }
    public string Info { get; set; }
    public string Type { get; set; }
    public string Tag { get; set; }
    public bool IsReaded { get; set; }
    public Dictionary<string, object> result { get; set; }
    public bool IsLaterDisplay { get; set; } = true;

  }


  /// <summary>
  /// 用于实时接受没命令行返回的消息
  /// </summary>
  public class ResultFomCmdEven {
    public delegate void MHandler(string msg);

    public void DoError(String msg) {
      ErrorEven?.Invoke(msg);
    }
    public void DoInfo(String msg) {
      InfoEvern?.Invoke(msg);
    }

    public event MHandler ErrorEven;
    public event MHandler InfoEvern;
  }
}
