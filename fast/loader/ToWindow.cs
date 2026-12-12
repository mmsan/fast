using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ServiceStack.Common;
using YamlDotNet.RepresentationModel;
using WindowApi = fast.utils.WindowApi;

namespace fast.loader {

  public class ToWindow {
    private static readonly ConditionalWeakTable<CmdBean, WindowTarget> targets = new ConditionalWeakTable<CmdBean, WindowTarget>();

    private sealed class WindowTarget {
      internal IntPtr Handle;
      internal int ProcessId;
      internal long Started;
      internal string ClassName;
      internal string Title;
    }

    /// <summary>Revalidates a broker-owned window identity immediately before activation.</summary>
    public static bool TryGetTarget(CmdBean command, out IntPtr handle) {
      handle = IntPtr.Zero;
      WindowTarget target;
      if (!targets.TryGetValue(command, out target) || WindowApi.IsWindow(target.Handle) == 0) return false;
      try {
        using (var process = WindowApi.GetProcess(target.Handle)) {
          if (process.Id != target.ProcessId || process.StartTime.ToUniversalTime().Ticks != target.Started ||
              WindowApi.GetClassName(target.Handle) != target.ClassName ||
              WindowApi.GetTitle(target.Handle) != target.Title) return false;
        }
        handle = target.Handle;
        return true;
      } catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception) {
        return false;
      }
    }

    static List<CmdBean> mCmds = new List<CmdBean>();
    /// <summary>
    /// key：cmd.Name   value：cmd
    /// </summary>
    public static Dictionary<string, CmdBean> titleCmds = new Dictionary<string, CmdBean>();

    private static void Init(IReadOnlyCollection<TaskThread.WindowInfo> windows) {
      // The scanner has already read each title and owner identity. Do not query them twice again.
      var titles = new HashSet<string>(windows.Select(window => window.windowName));
      var byHandle = windows.ToDictionary(window => window.hwnd);
      var removes = new List<string>();
      foreach (var entry in titleCmds) {
        var cmd = entry.Value;
        if (!titles.Contains(entry.Key) || Regex.IsMatch(cmd.Executor, @"^\d+$") &&
            (!targets.TryGetValue(cmd, out var target) || !byHandle.TryGetValue(target.Handle, out var window) ||
             !Matches(target, window))) {
          cmd.isInvalid = true;
          removes.Add(entry.Key);
          mCmds.Remove(cmd);
        }
      }
      foreach (var name in removes) titleCmds.Remove(name);
      foreach (var window in windows) {
        if (!titleCmds.ContainsKey(window.windowName)) AddSnapshot(window);
      }
    }

    private static bool Matches(WindowTarget target, TaskThread.WindowInfo window) {
      return target.Handle == window.hwnd && target.ProcessId == window.processId &&
        target.Started == window.processStarted && target.ClassName == window.className &&
        target.Title == window.windowName;
    }

    private static void AddSnapshot(TaskThread.WindowInfo window) {
      if (string.IsNullOrEmpty(window.windowName) || window.hwnd == App.mainWindow.Hwnd ||
          window.processId == 0 || window.processStarted == 0) return;
      var cmd = new CmdBean {
        Name = window.windowName, WhatEnum = CmdWhatEnum.ToWindow,
        Executor = window.hwnd.ToString(), IcoString = IconFont.windowsLogo
      };
      targets.Add(cmd, new WindowTarget {
        Handle = window.hwnd, ProcessId = window.processId, Started = window.processStarted,
        ClassName = window.className, Title = window.windowName
      });
      cmd.IsVisible = IsVisible(cmd);
      titleCmds[cmd.Name] = cmd;
      mCmds.Add(cmd);
      Search.Default().Add(new List<CmdBean> { cmd });
    }


    public static void Add(TaskThread.WindowInfo windowInfo) {

      var name = windowInfo.windowName;
      if (name == "") { return; }
      if (windowInfo.hwnd == App.mainWindow.Hwnd) return;


      if (titleCmds.TryGetValue(name, out var existing)) {
        if (!Regex.IsMatch(existing.Executor, @"^\d+$") || TryGetTarget(existing, out _)) return;
        existing.isInvalid = true;
        titleCmds.Remove(name);
        mCmds.Remove(existing);
      }

      var cmd = new CmdBean {
        Name = name,
        WhatEnum = CmdWhatEnum.ToWindow,
        Executor = windowInfo.hwnd.ToString(),
        IcoString = IconFont.windowsLogo
      };
      try {
        using (var owner = WindowApi.GetProcess(windowInfo.hwnd)) {
          targets.Add(cmd, new WindowTarget {
            Handle = windowInfo.hwnd, ProcessId = owner.Id,
            Started = owner.StartTime.ToUniversalTime().Ticks,
            ClassName = WindowApi.GetClassName(windowInfo.hwnd), Title = windowInfo.windowName
          });
        }
      } catch (Exception e) when (e is ArgumentException || e is InvalidOperationException || e is System.ComponentModel.Win32Exception) {
        return;
      }
      cmd.IsVisible = IsVisible(cmd);
      titleCmds[cmd.Name] = cmd;
      mCmds.Add(cmd);

      Search.Default().Add(new List<CmdBean> { cmd });

    }


    public static int Count() {
      return mCmds.Count;
    }

    private static Func<bool> IsVisible(CmdBean cmdBean) {
      // Window identity is an open execution binding, not remote business metadata.
      var targetName = cmdBean.Name;

      return () => {

        if (Regex.IsMatch(cmdBean.Executor, @"^\d+$") && !TryGetTarget(cmdBean, out _)) return false;

        if (Regex.IsMatch(cmdBean.Executor, @"^\d+$") &&
            App.LastWindowHwnd == new IntPtr(long.Parse(cmdBean.Executor))) {
          return false;
        }
        var isExiste = WindowApi.FindWindow(null, targetName) != IntPtr.Zero;
        if (!isExiste && Regex.IsMatch(cmdBean.Executor, @"^\d+$")) {
          var titleNew = WindowApi.GetTitle(new IntPtr(long.Parse(cmdBean.Executor)));
          if (!titleNew.IsNullOrEmpty() && !titleCmds.ContainsKey(titleNew)) {
            isExiste = true;
          }
        }
        var isVisible = isExiste || !Regex.IsMatch(cmdBean.Executor, @"^\d+$");
        return isVisible;
      };
    }



    internal static void Refresh(IReadOnlyCollection<TaskThread.WindowInfo> windows) {
      Init(windows);
    }

    public static void Refresh() {
      var windows = new List<TaskThread.WindowInfo>(TaskThread.WindowInfos.Values);
      var titles = windows.Select(window => WindowApi.GetTitle(window.hwnd)).ToList();
      foreach (var name in titleCmds.Keys.Except(titles).ToList()) {
        var command = titleCmds[name];
        command.isInvalid = true;
        mCmds.Remove(command);
        titleCmds.Remove(name);
      }
      for (var index = 0; index < windows.Count; index++) {
        if (!titleCmds.ContainsKey(titles[index])) Add(windows[index]);
      }
    }


  }


}
