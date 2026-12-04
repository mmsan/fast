using fast.cmds;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using fast.utils;
using System.Text.RegularExpressions;
using System.Net;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Windows.Markup;
using System.Threading;
using System.Windows.Forms;
using System.Windows.Input;
using ServiceStack.Common;
using InputKeys = fast.utils.InputKeys;
using Keyboard = fast.utils.Keyboard;
using YamlDotNet.Core.Tokens;

namespace fast.tools {
  [Tool(Name = "拼音修改 添加拼音", NameTranslations = nameof(PinyinEdit.CommandNames))]
  public class PinyinEdit : ITool {
    internal static readonly Dictionary<string, string> CommandNames = new Dictionary<string, string> { ["ko"] = "병음 편집 병음 추가",
      ["en"] = "Edit pinyin add pinyin",
      ["zh-CN"] = "拼音修改 添加拼音",
      ["zh-TW"] = "拼音修改 新增拼音",
      ["es"] = "Editar pinyin añadir pinyin",
      ["ja"] = "ピンイン編集 ピンイン追加",
      ["de"] = "Pinyin bearbeiten Pinyin hinzufügen",
      ["fr"] = "Modifier pinyin ajouter pinyin",
    };

    public void Main() {
      var dictFile = new FileInfo(App.appPath + "dictionary.txt");
      if (dictFile.Exists) {
        var file = dictFile.FullName;


        CodeEdit.Edit(
          file,
          "",
          (h, ee) => { }
        );
      }
    }
  }
}
