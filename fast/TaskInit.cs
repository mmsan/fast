using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using fast.loader;
using fast.db;
using NCrontab;
using ServiceStack.Text;
using static System.Net.Mime.MediaTypeNames;

namespace fast {
  /// <summary>
  /// 任务初始化
  /// </summary>
  public static class TaskInit {
    internal static string LastScheduleError;
    private static readonly object initGate = new object();
    /// <summary>Refreshes schedules after configuration is ready without blocking command discovery.</summary>
    public static void Init() {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (ScriptConfigurationService.DeferUntilReady(Init)) return;
      var scripts = Js.GetScheduleCommands();
      lock (initGate) InitCore(scripts);
    }

    /// <summary>Serializes schedule replacement against asynchronous initial activation.</summary>
    private static void InitCore(CmdBean[] scripts) {
      LastScheduleError = null;
      TaskThread.Tasks.Clear();

      try {
        InitTaskFromDb();
      } catch (Exception e) {
        LastScheduleError = "Scheduled task refresh failed.";
        Log.Error(e.Message + "\n" + e.StackTrace);
      }

      // 加载 bat 定时
      foreach (CmdBean cmd in Bat.mCmds.ToArray()) {
        InitCmdBean(cmd);
      }


      // 加载 js 定时
      foreach (CmdBean cmd in scripts) {
        InitCmdBean(cmd);
      }
    }

    private static void InitCmdBean(CmdBean cmd) {
      if (cmd.isInvalid) return;
      if (!String.IsNullOrEmpty(cmd.Crontab)) {
        var crontab = ScriptConfigurationService.ResolveSchedule(cmd.FilePath, cmd.Crontab);
        if (string.IsNullOrWhiteSpace(crontab)) return;
        crontab = Regex.Replace(crontab, "\\s+", " ");

        // [* * * * * 2017]

        var crons = crontab.Split(' ');
        try {
          if (crons.Length > 5) {
            if (crons[5] == "*") {
              crontab = crontab.Substring(0, crontab.Length - 2);
            } else if (DateTime.Now.Year == int.Parse(crons[5])) {
              crontab = crontab.Replace(" " + crons[5], "");
            } else {
              return;
            }
          }

          var times = GeTimesOfTodayFromCron(crontab, cmd);
          foreach (DateTime dateTime in times) {
            new TaskBean() {
              Id = cmd.FilePath + dateTime,
              Time = dateTime,
              Cmd = cmd
            }.Start();
          }
        } catch (Exception e) {
          LastScheduleError = "Schedule refresh failed: " + cmd.FilePath;
          Log.Error(I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "crontab 구문 분석 오류: ", ["en"] = "crontab parsing error: ",
            ["zh-CN"] = "crontab 解析异常: ",
            ["zh-TW"] = "crontab 解析異常: ",
            ["es"] = "Error al analizar crontab: ",
            ["ja"] = "crontab の解析エラー: ",
            ["de"] = "Fehler beim Parsen von crontab: ",
            ["fr"] = "Erreur d’analyse de crontab : "
          }) + e.Message + "\n" + cmd.FilePath);
        }
      }
    }

    /// <summary>
    /// 得到定时在今天的执行时间
    /// </summary>
    /// <param name="crontabStr"></param>
    /// <returns></returns>
    public static IEnumerable<DateTime> GeTimesOfTodayFromCron(String crontabStr, CmdBean cmd = null) {
      var s = CrontabSchedule.Parse(crontabStr);
      var end = new DateTime(DateTime.Now.Year, DateTime.Now.Month, DateTime.Now.Day).AddDays(1);
      end = end.AddSeconds(-1);

      return s.GetNextOccurrences(DateTime.Now, end);
    }


    /// <summary>
    /// 从本地 DB 加载任务
    /// </summary>
    private static void InitTaskFromDb() {
      using (DbHashOperator operators = new DbHashOperator()) {
        var t = DateTime.Now.AddDays(1);
        operators.SetExpire(TaskBeanHander.TaskKey, new DateTime(t.Year, t.Month, t.Day));
        var tasks = operators.GetAll<TaskBean>(TaskBeanHander.TaskKey);
        foreach (var taskBean in tasks) {
          taskBean.Start();
        }
      }
    }

    /// <summary>
    /// 转换成今天对应的时间
    /// </summary>
    /// <param name="timeStr">11:11 | 11:11:11</param>
    /// <returns></returns>
    public static DateTime ToTimeToday(string timeStr) {
      var firstIndex = timeStr.IndexOf(':');
      var lastIndex = timeStr.LastIndexOf(':');
      try {
        var today = DateTime.Today;
        if (firstIndex == lastIndex) {
          var hour = Convert.ToByte(timeStr.Substring(0, firstIndex));
          var minute = Convert.ToByte(timeStr.Substring(firstIndex + 1));
          return new DateTime(today.Year, today.Month, today.Day, hour, minute, 0);
        } else {
          var hour = Convert.ToByte(timeStr.Substring(0, firstIndex));
          var minute = Convert.ToByte(timeStr.Substring(firstIndex + 1, lastIndex - firstIndex - 1));
          var second = Convert.ToByte(timeStr.Substring(lastIndex + 1));
          return new DateTime(today.Year, today.Month, today.Day, hour, minute, second);
        }
      } catch (Exception) {
        return DateTime.MinValue;
      }
    }
  }
}
