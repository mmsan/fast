using System;
using System.Collections.Generic;
using System.IO;
using fast.db;
using FastBroker;
using static System.Net.Mime.MediaTypeNames;

namespace fast {
  static class TaskBeanHander {
    public const string TaskKey = "●fastTask";


    /// <summary>
    /// 开始任务
    /// </summary>
    /// <param name="taskBean"></param>
    public static void Start(TaskBean taskBean) {

      var now = DateTime.Now;

      switch (taskBean.Interval) {
        case intervalEnum.Everyday:
          // 针对今天
          var timeToday = new DateTime(
              now.Year, now.Month,
              now.Day, taskBean.Time.Hour,
              taskBean.Time.Minute,
              taskBean.Time.Second
              );
          RunTask(taskBean, timeToday, now);
          break;

        case intervalEnum.OnlyOne:
          RunTask(taskBean, taskBean.Time, now);
          break;
        default:
          Log.Error(taskBean.Interval + I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "[이 예약 간격은 처리할 수 없습니다]", ["en"] = "[This scheduled interval cannot be handled]",
            ["zh-CN"] = "[该定时间隔无法被响应]",
            ["zh-TW"] = "[該定時間隔無法被處理]",
            ["es"] = "[No se puede atender este intervalo programado]",
            ["ja"] = "[このスケジュール間隔は処理できません]",
            ["de"] = "[Dieses geplante Intervall kann nicht verarbeitet werden]",
            ["fr"] = "[Cet intervalle planifié ne peut pas être traité]"
          }));
          break;
      }
    }

    /// <summary>
    /// 运行任务
    /// </summary>
    /// <param name="taskBean"></param>
    /// <param name="timeToday"></param>
    /// <param name="startTime"></param>
    private static void RunTask(TaskBean taskBean, DateTime timeToday, DateTime startTime) {
      if (timeToday.CompareTo(startTime) > 0) // 没有过期
      {
        taskBean.IsDone = false;

        AddTaskThread(taskBean, timeToday);

        // 一次性新任务 要没有过期才添加
        if (taskBean.IsNewTask && taskBean.Interval == intervalEnum.OnlyOne) {
          SaveTaskBean(taskBean);
        }
      } else {
        // 一次性任务 过期删除
        RemovePastOnlyOneTask(taskBean);
      }

      // 非一次性新任务 保存
      if (taskBean.IsNewTask && taskBean.Interval != intervalEnum.OnlyOne) {
        SaveTaskBean(taskBean);
      }
    }


    /// <summary>
    /// 加入任务队列
    /// </summary>
    /// <param name="taskBean"></param>
    /// <param name="timeToday"></param>
    private static void AddTaskThread(TaskBean taskBean, DateTime timeToday) {
      TaskThread.Tasks[taskBean.Id] = (h, e) => {
        if (DateTime.Now <= timeToday) return;

        CmdBean command;
        try {
          command = taskBean.Cmd;
        } catch (CoreRequestException error) {
          // Keep this task queued for the next tick. Its command has not started.
          Log.ErrorOnlyLog(error);
          return;
        }
        if (!TaskThread.Tasks.TryRemove(taskBean.Id, out _)) return;
        taskBean.IsDone = true;
        if (command != null) {
          command.IsNotChangeUI = true;
          command.IsAuto = true;
          command.Run();
        }

        RemovePastOnlyOneTask(taskBean); // 从本地 DB 中删除
      };
    }


    /// <summary>
    /// 任务 → 本地 DB
    /// </summary>
    /// <param name="taskBean"></param>
    private static void SaveTaskBean(TaskBean taskBean) {
      using (var operators = new DbHashOperator()) {
        operators.Set(TaskKey, taskBean.Id, taskBean);
        operators.Dispose();
      }
    }


    /// <summary>
    /// 从本地 DB 删除任务
    /// </summary>
    /// <param name="taskBean"></param>
    private static void RemovePastOnlyOneTask(TaskBean taskBean) {
      if (taskBean.Interval == intervalEnum.OnlyOne) {
        using (var operators = new DbHashOperator()) {
          operators.Remove(TaskKey, taskBean.Id);
          operators.Dispose();
        }
      }
    }
  }
  public enum intervalEnum {
    /// <summary>
    /// 只做一次  [默认]
    /// </summary>
    OnlyOne,
    /// <summary>
    /// 每天
    /// </summary>
    Everyday,
    /// <summary>
    /// 每月
    /// </summary>
    Everymonth,
    /// <summary>
    /// 每星期
    /// </summary>
    EveryWeek,
    /// <summary>
    /// 每次开机
    /// </summary>
    PowerOn
  }
}
