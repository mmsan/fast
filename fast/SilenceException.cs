using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using fast.utils;

namespace fast {
  internal class SilenceException : Exception {
    public SilenceException(string message = null, string tag = null,
      [CallerFilePath] string fromFile = "",
      [CallerLineNumber] int fromLine = 0) : base(message) {
      if(message != null) {
        if (!string.IsNullOrWhiteSpace(fromFile) && fromLine > 0 && !message.Contains("__from__")) {
          message = $"{message}\n__from__{fromFile.Replace('\\', '/')}:{fromLine}__";
        }
        App.mainWindow.ResultHandler(new ResultBean() {
          Title = IconFont.fastLogo + " " + I18n.TLong(new Dictionary<string, string> {
            ["ko"] = "디버그 정보:", ["en"] = "Debug information:", ["zh-CN"] = "调试信息:", ["zh-TW"] = "偵錯資訊:",
            ["es"] = "Información de depuración:", ["ja"] = "デバッグ情報:",
            ["de"] = "Debuginformationen:", ["fr"] = "Informations de débogage :"
          }),
          Error = Regex.Replace("   " + message, @"(\r?\n|\r(?!\n))", "\n   "),
          IsLaterDisplay = true,
          Tag = tag,
        });
      }
    }
  }
}
