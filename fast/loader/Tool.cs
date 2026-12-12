using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Windows;
using fast.cmds;

namespace fast.loader {
  [Loader]
  public class Tool {
    /// <summary>
    /// key：pinyin   value：cmd
    /// </summary>
    public static List<CmdBean> mCmds = new List<CmdBean>();

    public static Dictionary<string, Type> MCmdTypes = new Dictionary<string, Type>();
    private static readonly Dictionary<Type, Window> OpenWindows = new Dictionary<Type, Window>();

    /// <summary>Returns a new tool instance, or activates its existing window when the tool is single-instance.</summary>
    public static object CreateInstance(Type type, out bool activatedExistingWindow) {
      return CreateInstance(type, out activatedExistingWindow, null);
    }

    /// <summary>Carries native API-device launch authority without exposing it to generic callers.</summary>
    internal static object CreateInstance(Type type, out bool activatedExistingWindow,
        ConfigurationRuntimeEffects.NativeApiDeviceLaunch nativeApiLaunch) {
      activatedExistingWindow = false;
      var attribute = type.GetCustomAttribute<ToolAttribute>();
      if (typeof(Window).IsAssignableFrom(type) && attribute?.AllowMultiple != true &&
          OpenWindows.TryGetValue(type, out var existing) && existing.IsLoaded) {
        if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
        if (!existing.IsVisible) existing.Show();
        existing.Activate();
        F.bringToFrontOnce(existing);
        activatedExistingWindow = true;
        return existing;
      }

      var instance = type == typeof(fast.tools.ApiDeviceAuthorizationWindow) && nativeApiLaunch != null
        ? new fast.tools.ApiDeviceAuthorizationWindow(nativeApiLaunch) : Activator.CreateInstance(type);
      if (instance is Window window && attribute?.AllowMultiple != true) {
        OpenWindows[type] = window;
        window.Closed += (sender, args) => {
          if (OpenWindows.TryGetValue(type, out var current) && ReferenceEquals(current, window)) OpenWindows.Remove(type);
        };
      }
      return instance;
    }


    public static void Init() {
      //工具拓展接口
      //            Assembly assembly2 = Assembly.LoadFrom("bin/u.dll");
      //            Type[] types2 = assembly2.GetTypes();
      //            foreach (var t in types2)
      //            {
      //                if (t.GetInterface("IUserBll") != null)
      //                {
      //                   
      //                }
      //            }


      Assembly assembly = Assembly.GetExecutingAssembly();
      var types = assembly.GetExportedTypes();

      foreach (var type in types) {
        foreach (var customAttribute in type.GetCustomAttributes(true)) {
          var toolAttribute = customAttribute as ToolAttribute;
          if (toolAttribute != null) {
            var cmd = new CmdBean {
              Name = toolAttribute.Name,
              IsUseForLastWindow = toolAttribute.IsUseForTopWindow,
              OnlyForProcessName = toolAttribute.OnlyForProcessName,
              canArgs = toolAttribute.canArgs,
              Tip = I18nResources.CommandTip(type, toolAttribute.Name, toolAttribute.Tip, Settings.Locale),
              Tips = I18nResources.CommandTips(type, toolAttribute.Name, toolAttribute.Tips, Settings.Locale),
            };
            cmd.SetLocalizedName(I18nResources.CommandName(type, toolAttribute.Name, Settings.Locale),
              I18nResources.CommandName(type, toolAttribute.Name, "en"), toolAttribute.SearchAliases);
            cmd.Executor = type.Name;
   
            cmd.WhatEnum = CmdWhatEnum.Tool;
            cmd.IcoString = IconFont.fastLogo;
            CmdBeanHandler.SetSimpleName(cmd);
            cmd.EditEven += Cmd_EditEven;
            mCmds.Add(cmd);
            MCmdTypes[cmd.SourceName] = type;
            if (type == typeof(fast.tools.AddClip)) MCmdTypes["剪切板"] = type;

            // 生成子帮助命令
            // if (Regex.IsMatch(type.Name, @"\bHelp") && Regex.IsMatch(cmd.Tips, @"(\r?\n|^)\s*### ")) {
            //   var regex = new Regex(@"(?<=(\r?\n|^)\s*)(?<name>### .+\r?\n)(?<body>[\s\S]+?)(?=(\r?\n\s*###? |$))");
            //   var match = regex.Match(cmd.Tips);
            //   while (match.Success) {
            //     var name = match.Groups["name"].Value;
            //     var body = name + match.Groups["body"].Value;
            //     name = Regex.Replace(name, @"^### ", "");
            //     name = name.Trim();
            //     name = Regex.Replace(name, @"(^[•●]\s*|\s*:\s*$)", "");
            //     name = F.clearColor(true, true, true, true,name);
            //     var c = new CmdBean {
            //       Name = $"[{name}] " + toolAttribute.Name,
            //       IsUseForLastWindow = toolAttribute.IsUseForTopWindow,
            //       OnlyForProcessName = toolAttribute.OnlyForProcessName,
            //       canArgs = toolAttribute.canArgs,
            //       Tip = toolAttribute.Tip,
            //       Tips = body,
            //     };
            //     c.Executor = type.Name;
            //     c.WhatEnum = CmdWhatEnum.Tool;
            //     c.IcoString = IconFont.fastLogo;
            //     c.EditEven += Cmd_EditEven;
            //     mCmds.Add(c);
            //     MCmdTypes[c.Name] = type;
            //
            //     match = match.NextMatch();
            //   }
            // }
          }
        }
      }

      Search.Default().Add(mCmds);
    }


    private static void Cmd_EditEven(object sender, EventArgs e) {
      if (!F.isRunning("devenv")) return;

      var cmd = sender as CmdBean;
      if (cmd == null || !MCmdTypes.TryGetValue(cmd.SourceName, out var type)) return;

      var file = GetSourceFile(type);
      if (string.IsNullOrEmpty(file) || !File.Exists(file)) return;

      F.gotoFile(file);
    }


    private static string GetSourceFile(Type type) {
      // A developer build can locate its checkout without embedding a machine-specific path.
      for (var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
           directory != null; directory = directory.Parent) {
        if (!File.Exists(Path.Combine(directory.FullName, "fast-open.sln"))) continue;
        var tools = Path.Combine(directory.FullName, "fast", "tools");
        var xamlSource = Path.Combine(tools, type.Name + ".xaml.cs");
        if (File.Exists(xamlSource)) return xamlSource;
        var codeSource = Path.Combine(tools, type.Name + ".cs");
        return File.Exists(codeSource) ? codeSource : null;
      }
      return null;
    }

    public static int Count() {
      return mCmds.Count;
    }

    /// <summary>
    /// 历史搜索结果
    /// </summary>
    static Dictionary<string, List<CmdBean>> oldFindCmds = new Dictionary<string, List<CmdBean>>();

    //static List<CmdBean> findCmdBeans = new List<CmdBean>();


    /// <summary>Rebuilds localized tool commands for the current settings locale.</summary>
    public static void Refresh() {
      foreach (var command in mCmds) command.isInvalid = true;
      mCmds.Clear();
      oldFindCmds.Clear();
      Init();
    }
  }
}
