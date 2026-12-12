using Emgu.CV;
using Emgu.CV.CvEnum;
using Emgu.CV.Flann;
using Emgu.CV.Rapid;
using Emgu.CV.Reg;
using Emgu.CV.Structure;
using Emgu.CV.XFeatures2D;
using fast.loader;
using fast.tools;
using fast.utils;
using Google.Protobuf.Collections;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using JiebaNet.Segmenter.Common;
using log4net;
using ServiceStack.Common;
using ShimSkiaSharp;
using SkiaSharp;
using Svg;
using Svg.Skia;
using System;
using System.CodeDom.Compiler;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ConstrainedExecution;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.UI.WebControls;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Forms;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using WpfMath.Fonts;
using WpfMath.Parsers;
using WpfMath.Rendering;
using XamlMath;
using XamlMath.Fonts;
using XTSoft.Util;
using YamlDotNet.Core.Tokens;
using static log4net.Appender.ColoredConsoleAppender;
using static System.Net.Mime.MediaTypeNames;
using static System.Windows.Forms.VisualStyles.VisualStyleElement.Tab;
using Cmd = fast.utils.Cmd;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Control = System.Windows.Forms.Control;
using Guid = System.Guid;
using Image = System.Windows.Controls.Image;
using InputKeys = fast.utils.InputKeys;
using Json = fast.utils.Json;
using Key = System.Windows.Input.Key;
using Keyboard = fast.utils.Keyboard;
using Point = System.Drawing.Point;
using SKCanvas = SkiaSharp.SKCanvas;
using SKFilterQuality = SkiaSharp.SKFilterQuality;
using SKPaint = SkiaSharp.SKPaint;
using SKRect = SkiaSharp.SKRect;
using StringExtensions = ServiceStack.Common.StringExtensions;
using Timer = System.Timers.Timer;
using WindowApi = fast.utils.WindowApi;
using WindowHelper = fast.utils.WindowHelper;

namespace fast {
  public partial class F {
    #region input

    private static readonly System.Runtime.Caching.MemoryCache cache =
      System.Runtime.Caching.MemoryCache.Default;

    /// <summary>
    /// 将值写入内存缓存，并设置过期时间。
    /// </summary>
    /// <param name="key">缓存键</param>
    /// <param name="value">要缓存的值</param>
    /// <param name="seconds">缓存有效秒数</param>
    public static void SetCache(string key, object value, int seconds = 180) {
      cache.Set(
        key,
        value,
        DateTimeOffset.Now.AddSeconds(seconds));
    }

    /// <summary>
    /// 读取指定键的缓存值。
    /// </summary>
    /// <typeparam name="T">缓存值类型。</typeparam>
    /// <param name="key">缓存键</param>
    /// <returns>转换为指定类型的缓存值</returns>
    public static T GetCache<T>(string key) {
      return (T)cache.Get(key);
    }

    /// <summary>
    /// 移除指定键的缓存值。
    /// </summary>
    /// <param name="key">缓存键</param>
    public static void RemoveCache(string key) {
      cache.Remove(key);
    }

    static DateTime timeSetTimeInputManual = DateTime.MinValue;

    /// <summary>
    /// 记录最近一次手动输入时间。
    /// </summary>
    public static void setTimeManualInput() {
      F.Throttle(80, () => {
        manualPressTime = DateTime.Now;
        if (DateTime.Now.Subtract(timeSetTimeInputManual).TotalMilliseconds > 1300) {
          timeSetTimeInputManual = DateTime.Now;
          Debounce(() => { PublishRequest.of("onInputManual", null); });
        }
      });
    }

    /// <summary>
    /// 记录最近一次自动输入时间。
    /// </summary>
    public static void setTimeAutoInput() {
      F.Throttle(80, () => {
        autoPressTime = DateTime.Now;
        manualPressTime = DateTime.MinValue;
      });
    }

    public static DateTime timeReleaseCtrl = DateTime.MinValue;


    /// <summary>
    /// 释放当前可能按下的 Ctrl、Alt 和 Shift 修饰键。
    /// </summary>
    public static void ReleaseCtrl() {
      // if (manualPressTime < autoPressTime) return;
      timeReleaseCtrl = DateTime.Now;
      Keyboard.Release(Key.LeftCtrl);
      Keyboard.Release(Key.LeftShift);
      Keyboard.Release(Key.LeftAlt);

      Keyboard.Release(Key.RightShift);
      Keyboard.Release(Key.RightCtrl);
      Keyboard.Release(Key.RightAlt);
    }

    static string shiftSpace = "shift space";

    /// <summary>
    /// 解析并执行输入脚本命令。
    /// </summary>
    /// <param name="cmd">要执行的脚本文本</param>
    /// <param name="fromFile">脚本来源文件路径</param>
    /// <returns>脚本成功执行时返回 true</returns>
    public static bool script(string cmd, string fromFile = null, long autoDotToken = 0) {
      return RunScriptCore(cmd, fromFile, autoDotToken);
    }

    /// <summary>Executes the existing input plan under the caller's diagnostic context.</summary>
    private static bool RunScriptCore(string cmd, string fromFile, long autoDotToken) {
      var inputTimingPhase = InputTiming.Point("script-sync-enter");
      bool ok = false;

      if (isIdea()) {
        cmd = "sleep 20\uffff" + cmd; // hotkey idea ctrl shift f 有时不能弹出
      }

      var ss = Regex.Split(cmd, @"(\s*\uffff\s*)+");
      if (!HotkeyCmd.names.Contains(shiftSpace)) HotkeyCmd.names.Add(shiftSpace);
      FastContracts.ScriptGroupResponse plan;
      try {
        var request = new FastContracts.ScriptGroupRequest { Steps = ss.Select(GetScriptStepFact).ToArray() };
        inputTimingPhase = InputTiming.Point("script-group-policy-begin", inputTimingPhase);
        plan = FastBroker.CoreClient.PrepareScriptGroups(request);
        InputTiming.Point("script-group-policy-end", inputTimingPhase);
      } catch (FastBroker.LicenseAccessException e) {
        LicenseRuntime.ShowRestriction(e.Status, e.PreviouslySubscribed);
        return false;
      } catch (Exception e) {
        Log.Error(e);
        return false;
      }
      ReleaseCtrl();
      var isRunningInputOld = CmdBeanHandler.isRunningInput;
      if (!isRunningInputOld) {
        CmdBeanHandler.isRunningInput = true;
      }

      try
      {
        foreach (var group in plan.Groups) {
          var sleep = group.Delay;
          bool ok_ = false;
          bool completed = false;
          var executor = string.Join("\uffff", group.Indices.Select(index => ss[index]));
          if (group.NeedsEnglish) CmdBeanHandler.switchToEnInput();
          inputTimingPhase = InputTiming.Point("script-group-language-end");

          var cmdBean = new CmdBean {
            Executor = executor,
            WhatEnum = CmdWhatEnum.Input,
            IcoString = IconFont.teaCup,
            Name = CmdBeanHandler.scriptSync,
            FilePath = fromFile,
          };
          CmdBeanHandler.WithAutoDotToken(autoDotToken, () => CmdBeanHandler.RunInput(cmdBean, isWait: false, completedCallback: succeeded => {
            ok_ = succeeded;
            completed = true;
          }));

          DateTime t__ = DateTime.Now;
          while (!completed) {
            if (DateTime.Now.Subtract(t__).TotalMilliseconds > 60_000) break;
            Thread.Sleep(5);
          }
          inputTimingPhase = InputTiming.Point("script-group-input-complete", inputTimingPhase);
          if (!ok_) {
            ok = false;
            break;
          }

          DateTime t = DateTime.Now;
          if (sleep > 0) {
            var wait = sleep - DateTime.Now.Subtract(t).TotalMilliseconds;
            if (wait > 0) {
              Thread.Sleep((int)wait);
            }
          }

          ok = ok_;
          InputTiming.Point("script-group-delay-end", inputTimingPhase);
        }
      }
      catch (Exception e)
      {
        ok = false;
        Log.Error(e);
      }

      if (!isRunningInputOld) {
        CmdBeanHandler.isRunningInput = false;
      }


      CmdBeanHandler.RebackInputLanguageToChinese();

      return ok;
    }

    /// <summary>Measures syntax facts locally without passing script bodies or source paths to Core.</summary>
    private static FastContracts.ScriptStepFact GetScriptStepFact(string step) {
      var ignored = string.IsNullOrEmpty(step) || step.Contains("\uffff") || step.StartsWith("//");
      var sleep = step.StartsWith("sleep");
      var number = sleep ? Regex.Match(step, @"\d+").Value : "";
      var validDelay = int.TryParse(number, out var delay);
      var normalized = Regex.Replace(step, @"\s+", " ").ToLower();
      return new FastContracts.ScriptStepFact {
        Ignored = ignored, Sleep = sleep, Move = step.TrimStart().StartsWith("move"),
        ValidDelay = validDelay, Delay = validDelay ? delay : 0,
        HotkeyDelay = HotkeyCmd.names.Contains(normalized) ? normalized == shiftSpace ? 100 : 88 : 0,
        SingleKey = CmdBeanHandler.hasOneKeyInput(step)
      };
    }

    /// <summary>
    /// 恢复全局钩子记录为按下状态的修饰键。
    /// </summary>
    public static void reBackCtrl() {
      if (GlobalHook.isCtrlDown) Keyboard.Press(Key.LeftCtrl);
      if (GlobalHook.isShiftDown) Keyboard.Press(Key.LeftShift);
      if (GlobalHook.isAltDown) Keyboard.Press(Key.LeftAlt);
    }

    #endregion
  }
}
