using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using fast;
using fast.cmds;
using fast.tools;
using fast.utils;
using JiebaNet.Segmenter.Common;
using ServiceStack.Common;
using ServiceStack.Text;
using ResultBean = fast.utils.ResultBean;

namespace fast.loader {
  /// <summary>
  /// 数据保存在配置的笔记目录中，每篇笔记对应一个 Markdown 文件。
  /// </summary>
  [Loader]
  public class Note {
    static List<CmdBean> list = new List<CmdBean>();
    public static Dictionary<string, CmdBean> cmdsByTitle = new Dictionary<string, CmdBean>();
    public const string signGroup = " ☷ .↑↑↑";

    static int index = 0;

    private static readonly Encoding utf8 = new UTF8Encoding(false);

    /// <summary>将标题转换为可直接用作 Windows 文件名的文本。</summary>
    public static string NormalizeTitle(string title, out bool changed) {
      var original = title ?? "";
      var result = new StringBuilder(original.Length);
      foreach (var c in original.Trim()) {
        switch (c) {
          case '\\': result.Append('＼'); break;
          case '/': result.Append('／'); break;
          case ':': result.Append('：'); break;
          case '*': result.Append('＊'); break;
          case '?': result.Append('？'); break;
          case '"': result.Append('＂'); break;
          case '<': result.Append('＜'); break;
          case '>': result.Append('＞'); break;
          case '|': result.Append('｜'); break;
          default: result.Append(char.IsControl(c) ? '_' : c); break;
        }
      }

      while (result.Length > 0 && result[result.Length - 1] == '.') result[result.Length - 1] = '．';
      var normalized = result.ToString();
      if (Regex.IsMatch(normalized, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\..*)?$", RegexOptions.IgnoreCase))
        normalized = "_" + normalized;
      changed = normalized != original;
      return normalized;
    }

    /// <summary>将文件名中的全角替代字符还原为标题中的英文字符。</summary>
    public static string DisplayTitle(string title) {
      return (title ?? "")
        .Replace('＼', '\\').Replace('／', '/').Replace('：', ':')
        .Replace('＊', '*').Replace('？', '?').Replace('＂', '"')
        .Replace('＜', '<').Replace('＞', '>').Replace('｜', '|').Replace('．', '.');
    }

    /// <summary>读取指定标题的笔记内容。</summary>
    public static string Read(string title) {
      try {
        var file = GetFile(title);
        return File.Exists(file) ? File.ReadAllText(file, utf8) : "";
      } catch (Exception e) {
        Log.Error(e, "笔记读取失败");
        return "";
      }
    }

    /// <summary>保存指定标题的笔记内容。</summary>
    public static bool Write(string title, string content) {
      try {
        Directory.CreateDirectory(Settings.NotePath);
        File.WriteAllText(GetFile(title), content ?? "", utf8);
        return true;
      } catch (Exception e) {
        Log.Error(e, "笔记保存失败");
        return false;
      }
    }

    /// <summary>写入新标题后删除旧笔记，目标已存在时保留两者。</summary>
    public static bool Rename(string oldTitle, string title, string content) {
      var file = GetFile(title);
      var created = false;
      try {
        Directory.CreateDirectory(Settings.NotePath);
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(stream, utf8)) {
          created = true;
          writer.Write(content ?? "");
        }
        if (!Delete(oldTitle)) {
          File.Delete(file);
          return false;
        }
        return true;
      } catch (Exception e) {
        if (created) {
          try { File.Delete(file); } catch (Exception cleanupError) { Log.Error(cleanupError, "笔记重命名清理失败"); }
        }
        Log.Error(e, "笔记重命名失败");
        return false;
      }
    }

    /// <summary>删除指定标题的笔记文件。</summary>
    public static bool Delete(string title) {
      try {
        var file = GetFile(title);
        if (File.Exists(file)) File.Delete(file);
        return true;
      } catch (Exception e) {
        Log.Error(e, "笔记删除失败");
        return false;
      }
    }

    /// <summary>返回指定标题对应的 Markdown 文件路径。</summary>
    public static string GetFile(string title) {
      return Path.Combine(Settings.NotePath, title + ".md");
    }

    private static void MigrateFromDb() {
      foreach (var key in DB.GetHashKeys(Channels.KeyFastNote)) {
        if (!IsValidFileName(key)) continue;
        var file = GetFile(key);
        if (!File.Exists(file)) Write(key, DB.GetValueFromHash(Channels.KeyFastNote, key));
      }
    }

    /// <summary>判断标题能否直接用作 Windows 文件名。</summary>
    private static bool IsValidFileName(string title) {
      NormalizeTitle(title, out var changed);
      return !changed;
    }

    public static void Init() {
      Directory.CreateDirectory(Settings.NotePath);
      MigrateFromDb();
      foreach (var cmdBean in list) {
        cmdBean.isInvalid = true;
      }

      list.Clear();
      cmdsByTitle.Clear();

      var keys = Directory.GetFiles(Settings.NotePath, "*.md")
        .Select(Path.GetFileNameWithoutExtension).ToList();
      List<string> lsGroup = new List<string>();
      List<string> lsNoGroup = new List<string>();
      var regGroup = @"(?<=^\.)[\p{L}\d]+";

      foreach (var e in keys) {
        if (Regex.IsMatch(e, regGroup)) {
          lsGroup.Add(e);
        } else {
          lsNoGroup.Add(e);
        }
      }

      lsGroup.Sort();
      lsGroup.AddRange(lsNoGroup);
      List<CmdBean> groups = new List<CmdBean>();
      string groupName = "";
      CmdBean groupCmd = null;
      foreach (var noteKey in lsGroup) {
        var displayTitle = DisplayTitle(noteKey);
        var name = displayTitle;
        var ms = Regex.Matches(displayTitle, regGroup);
        if (ms.Count > 0) {
          string matchStr = ms[0].Value;
          var surplus = displayTitle.Substring(matchStr.Length + 1).Trim();
          if (!string.IsNullOrWhiteSpace(surplus)) {
            name = surplus + " .Note" + index++ + "x " + matchStr;
            if (groupName != matchStr) {
              if (groups.Count > 0) {
                if (groupCmd != null) {
                  joinGroup(groupCmd, groups, groupName);
                  list.Add(groupCmd);
                }
              }

              groupName = matchStr;
              groupCmd = GetCmd(groupName + signGroup);
            }
          }
        }

        var cmd = GetCmd(noteKey, name);
        if (name != displayTitle) groups.Add(cmd);

        list.Add(cmd);
        cmdsByTitle[cmd.Executor] = cmd;
      }

      if (groups.Count > 0) {
        if (groupCmd != null) {
          joinGroup(groupCmd, groups, groupName);
          list.Add(groupCmd);
        }
      }

      Search.Default().Add(list);
    }

    private static void joinGroup(CmdBean groupCmd, List<CmdBean> groups, string groupName) {
      if (groups.Count == 0) return;

      var note = "";
      var size = F.size(groups);
      if (size == 1) {
        groupCmd.isInvalid = false;
        groupCmd.IsVisible = () => false;
      }

      if (size >= 12) {
        var ceiling = Convert.ToInt32(Math.Ceiling(size / 3.0));
        for (var i = 0; i < ceiling; i++) {
          var e = groups[i];
          var j = ceiling + i;
          var k = ceiling * 2 + i;
          var name = getUrl(groupName, e, out var id);
          note += (note.Length>0 ? "\n" : "")+$"|[{name}](@{id})";
          if (j >= 0 && j < groups.Count) {
            var e2 = groups[j];
            var name2 = getUrl(groupName, e2, out var id2);
            note += $"│[{name2}](@{id2})";
          }

          if (k >= 0 && k < groups.Count) {
            var e2 = groups[k];
            var name2 = getUrl(groupName, e2, out var id2);
            note += $"│[{name2}](@{id2})";
          }
        }
        

      } else if (size > 5) {
        var ceiling = Convert.ToInt32(Math.Ceiling(size / 2.0));
        for (var i = 0; i < ceiling; i++) {
          var e = groups[i];
          var j = ceiling + i;
          var name = getUrl(groupName, e, out var id);
          note += $"|[{name}](@{id})";
          if (j >= 0 && j < groups.Count) {
            var e2 = groups[j];
            var name2 = getUrl(groupName, e2, out var id2);
            note += $"│[{name2}](@{id2})\n";
          }
        }

        if(size % 2 == 1) note += "|";

      } else {
        foreach (var e in groups) {
          var name = getUrl(groupName, e, out var id);
          note += $"[{name}](@{id})\n";
        }
      }


      groups.Clear();
      groupCmd.Executor = note;
    }

    private static string getUrl(string groupName, CmdBean e, out string id) {
      CmdBeanHandler.SetSimpleName(e);

      var name = Regex.Replace(e.NameSimple, $@"\s*{Regex.Escape(groupName)}$", "");
      var ms = Regex.Matches(e.NameOrigin, $@"\.[a-zA-Z$0-9_]+(?=\s*{Regex.Escape(groupName)}$)");

      id = "";
      if (ms.Count > 0) {
        string matchStr = ms[0].Value;
        id = matchStr;
        name = name.Replace(id, "");
        id = id.Trim().Sub(1, id.Length);
      }

      return name;
    }

    public static void updateToRemote() {
      bool hasUpdate = false;
      try {
        try {
          foreach (var key in DB.GetAllItemsFromSortedSet(Channels.updateNoteTask)) {
            var timeNet = DbNote.GetItemScoreInSortedSet(Channels.updateTimeNote, key);
            var timeLocal = DB.GetItemScoreInSortedSet(Channels.updateNoteTask, key);

            if (double.IsNaN(timeNet) || timeNet < timeLocal) {
              var value = DB.GetValueFromHash(Channels.KeyFastNote, key);
              if (value.IsNullOrEmpty()) {
                DbNote.RemoveEntryFromHash(Channels.KeyFastNote, key);
                DbNote.RemoveItemFromSortedSet(Channels.updateTimeNote, key);
              } else {
                DbNote.SetEntryInHash(Channels.KeyFastNote, key,
                  value);
                DbNote.AddItemToSortedSet(Channels.updateTimeNote, key, timeLocal);
              }

              hasUpdate = true;
            }
          }
        } catch (Exception) {
        }
      } catch (Exception) {
        hasUpdate = false;
      }

      if (hasUpdate) {
        DB.Remove(Channels.updateNoteTask);
      }
    }

    public static int Count() {
      return list.Count;
    }

    public static void Add(string noteKey) {
      var cmd = GetCmd(noteKey);
      list.Add(cmd);
      cmdsByTitle[cmd.Executor] = cmd;
      var ls = new List<CmdBean> { cmd };

      Search.Default().Add(ls);
      Search.Default().Refresh();
    }

    private static void Cmd_EditEven(object sender, EventArgs e) {
      var cmdBean = sender as CmdBean;
      if (cmdBean.Executor.Contains("\n") && cmdBean.Name.EndsWith(Note.signGroup)) {
        App.mainWindow.showToast(I18n.TLong(new Dictionary<string, string> {
          ["ko"] = "이 노트 그룹은 편집할 수 없습니다.", ["en"] = "This note group cannot be edited.", ["zh-CN"] = "笔记目录不能编辑。",
          ["zh-TW"] = "筆記目錄無法編輯。", ["es"] = "Este grupo de notas no se puede editar.",
          ["ja"] = "このノートグループは編集できません。", ["de"] = "Diese Notizgruppe kann nicht bearbeitet werden.",
          ["fr"] = "Ce groupe de notes ne peut pas être modifié."
        }));
        return;
      }

      var editer = new NoteEditer();


      if (cmdBean != null) {
        editer.SetValue(cmdBean);
      }

      editer.Show();
    }



    private static CmdBean GetCmd(string noteKey, string name = null) {
      var cmd = new CmdBean {
        IcoString = IconFont.edit,
        WhatEnum = CmdWhatEnum.Note,
        Name = name ?? noteKey,
        Executor = noteKey,
      };

      cmd.OnSelected += OnSelected;

      cmd.EditEven += Cmd_EditEven;
      return cmd;
    }

    private static void OnSelected(object sender, EventArgs e) {
      Runner.aThread = () => {
        var cmd = sender as CmdBean;
        var msg = cmd.Executor.Contains("\n") && cmd.Name.EndsWith(signGroup)
          ? cmd.Executor
          : Read(cmd.Executor);
        if (!msg.IsNullOrEmpty()) {
          if (string.IsNullOrWhiteSpace(cmd.NameSimple)) {
            CmdBeanHandler.SetSimpleName(cmd);
          }

          App.mainWindow.ResultHandler(new ResultBean() {
            Title = $"{IconFont.edit} {cmd.NameSimple}",
            IsLaterDisplay = true,
            Info = msg.TrimEnd(),
            Tag = "fastNote" + cmd.Name,
          });
        }
      };
    }
  }
}


public class NoteEquality : IEqualityComparer<CmdBean> {
  public bool Equals(CmdBean x, CmdBean y) {
    return y != null && x != null && x.Name == y.Name;
  }

  public int GetHashCode(CmdBean obj) {
    return obj != null ? obj.Name.GetHashCode() : 0;
  }
}
