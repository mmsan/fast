using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using fast.tools;
using fast.utils;
using ResultBean = fast.utils.ResultBean;

namespace fast.loader {
  /// <summary>Named clipboard values stored in the configured note directory's clips folder.</summary>
  [Loader]
  public class Clip {
    public static List<CmdBean> list = new List<CmdBean>();
    private static readonly object gate = new object();
    // Bind commands to Host-owned keys, never to parsed display names or cached values.
    private static readonly Dictionary<CmdBean, string> keys = new Dictionary<CmdBean, string>();
    private static ClipFileStore store;
    private static string loadedDirectory;
    private static string DirectoryPath => Path.GetFullPath(Path.Combine(Settings.NotePath, "clips"));

    public static void Init() {
      lock (gate) {
        var replacements = new List<CmdBean>();
        var published = false;
        try {
          var directory = DirectoryPath;
          var next = new ClipFileStore(directory);
          // Copy only the legacy local store. Retain its bytes as recovery data.
          var legacy = DB.GetHashKeys(Channels.KeyFastClip).Select(key =>
            new KeyValuePair<string, string>(key, DB.GetValueFromHash(Channels.KeyFastClip, key)));
          var migration = next.ImportLegacy(legacy, title => Note.NormalizeTitle(title, out _));
          foreach (var issue in migration.Issues)
            Log.Error("Clipboard migration: " + issue.Message);
          var nextKeys = next.ListKeys();
          foreach (var key in nextKeys) replacements.Add(GetCmd(key, directory));
          // Preserve the last usable bindings if storage or model preparation fails.
          Search.Default().Add(replacements);
          foreach (var previous in list) previous.isInvalid = true;
          list.Clear();
          keys.Clear();
          store = next;
          loadedDirectory = directory;
          for (var i = 0; i < replacements.Count; i++) {
            list.Add(replacements[i]);
            keys[replacements[i]] = nextKeys[i];
          }
          published = true;
          Search.Default().Refresh();
          if (!Search.DeferIndexWarmup) Search.Default().ScheduleIndexWarmup();
        } catch (Exception e) {
          if (!published) foreach (var replacement in replacements) replacement.isInvalid = true;
          Log.Error(e, "Clipboard files could not be loaded; legacy data was retained.");
          throw;
        }
      }
    }

    public static int Count() { lock (gate) return list.Count; }

    public static bool HasExactTitle(string title) {
      lock (gate) return !string.IsNullOrWhiteSpace(title) && keys.Any(binding =>
        !binding.Key.isInvalid &&
        string.Equals(Note.DisplayTitle(binding.Value), title, StringComparison.OrdinalIgnoreCase));
    }

    private static ClipFileStore CurrentStore() {
      if (store == null || !string.Equals(loadedDirectory, DirectoryPath, StringComparison.OrdinalIgnoreCase))
        throw new IOException("The clipboard directory changed or is unavailable. Reload commands before saving.");
      return store;
    }

    public static bool TryRead(CmdBean cmd, out string value) {
      lock (gate) {
        value = null;
        try {
          return cmd != null && !cmd.isInvalid && keys.TryGetValue(cmd, out var key) &&
            CurrentStore().TryRead(key, out value);
        } catch (Exception e) {
          Log.Error(e, "Clipboard value could not be read.");
          return false;
        }
      }
    }

    public static string GetTitle(CmdBean cmd) {
      lock (gate) return cmd != null && keys.TryGetValue(cmd, out var key) ? Note.DisplayTitle(key) : "";
    }

    /// <summary>Save from an editor. New titles never silently replace an existing entry.</summary>
    public static bool Save(CmdBean cmd, string title, string value, string expectedValue) {
      lock (gate) {
        try {
          var target = Note.NormalizeTitle(title, out _);
          var current = CurrentStore();
          if (cmd == null) {
            current.Create(target, value ?? "");
          } else {
            if (cmd.isInvalid || !keys.TryGetValue(cmd, out var oldKey))
              throw new IOException("This clipboard command has changed. Reopen it before saving.");
            // DisplayTitle is intentionally lossy; unchanged display text keeps its exact file identity.
            if (string.Equals(title, Note.DisplayTitle(oldKey), StringComparison.Ordinal)) target = oldKey;
            if (string.Equals(target, oldKey, StringComparison.Ordinal))
              current.Update(oldKey, value ?? "", expectedValue);
            else
              current.Rename(oldKey, target, value ?? "", expectedValue);
            cmd.isInvalid = true;
            keys.Remove(cmd);
            list.Remove(cmd);
          }
          Add(target);
          return true;
        } catch (Exception e) {
          Log.Error(e, "Clipboard value could not be saved. Check for a duplicate title, changed content or file permissions.");
          return false;
        }
      }
    }

    /// <summary>The explicit named selection command retains its existing replace behavior.</summary>
    public static bool SaveSelection(string title, string value) {
      lock (gate) {
        try {
          var key = Note.NormalizeTitle(title, out _);
          var current = CurrentStore();
          if (current.TryRead(key, out var previous)) current.Update(key, value, previous);
          else current.Create(key, value);
          Add(key);
          return true;
        } catch (Exception e) {
          Log.Error(e, "Selected content could not be saved to the clipboard command.");
          return false;
        }
      }
    }

    public static bool ReplaceSelection(CmdBean cmd, string value, string expectedValue) {
      lock (gate) {
        try {
          if (cmd == null || cmd.isInvalid || !keys.TryGetValue(cmd, out var key)) return false;
          CurrentStore().Update(key, value, expectedValue);
          Add(key);
          return true;
        } catch (Exception e) {
          Log.Error(e, "Selected content could not replace the clipboard value.");
          return false;
        }
      }
    }

    public static bool Delete(CmdBean cmd, string expectedValue) {
      lock (gate) {
        try {
          if (cmd == null || cmd.isInvalid || !keys.TryGetValue(cmd, out var key)) return false;
          CurrentStore().Delete(key, expectedValue);
          cmd.isInvalid = true;
          keys.Remove(cmd);
          list.Remove(cmd);
          Search.Default().Refresh();
          return true;
        } catch (Exception e) {
          Log.Error(e, "Clipboard value could not be deleted; reopen it if the file changed.");
          return false;
        }
      }
    }

    public static void Add(string key) {
      lock (gate) {
        var cmd = GetCmd(key);
        try { Search.Default().Add(new List<CmdBean> { cmd }); }
        catch { cmd.isInvalid = true; throw; }
        foreach (var old in list.Where(candidate => keys.TryGetValue(candidate, out var oldKey) &&
            string.Equals(key, oldKey, StringComparison.OrdinalIgnoreCase)).ToArray()) {
          old.isInvalid = true;
          list.Remove(old);
          keys.Remove(old);
        }
        keys[cmd] = key;
        list.Add(cmd);
        Search.Default().Refresh();
        if (!Search.DeferIndexWarmup) Search.Default().ScheduleIndexWarmup();
      }
    }

    private static void Cmd_EditEven(object sender, EventArgs e) {
      if (!(sender is CmdBean cmd) || !TryRead(cmd, out var value)) return;
      F.RunUI(() => {
        var editor = new ClipEditer();
        editor.SetValue(cmd, value);
        editor.Show();
      });
    }

    private static CmdBean GetCmd(string key, string directory = null) {
      var cmd = new CmdBean {
        IcoString = IconFont.code,
        WhatEnum = CmdWhatEnum.Clip,
        Name = Note.DisplayTitle(key),
        FilePath = Path.Combine(directory ?? loadedDirectory, key + ".md")
      };
      cmd.OnSelected += OnSelected;
      cmd.EditEven += Cmd_EditEven;
      cmd.Tip = I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "F2로 편집 · 제목 입력 후 Shift+Space로 붙여 넣기; 이미지는 지원 앱에서 사용",
        ["en"] = "F2: edit · Type title, Shift+Space: paste; images need a compatible app",
        ["zh-CN"] = "F2 编辑 · 输入标题后按 Shift+Space 粘贴；图片需目标应用支持",
        ["zh-TW"] = "F2 編輯 · 輸入標題後按 Shift+Space 貼上；圖片需目標應用支援",
        ["es"] = "F2: editar · Título y Shift+Space para pegar; las imágenes requieren una app compatible",
        ["ja"] = "F2 で編集 · タイトルを入力して Shift+Space で貼り付け。画像は対応アプリで利用可",
        ["de"] = "F2: bearbeiten · Titel eingeben, Shift+Space zum Einfügen; Bilder nur in kompatiblen Apps",
        ["fr"] = "F2 : modifier · Titre puis Shift+Space pour coller ; images dans les applis compatibles"
      });
      return cmd;
    }

    private static void OnSelected(object sender, EventArgs e) {
      Runner.aThread = () => {
        if (!(sender is CmdBean cmd) || !TryRead(cmd, out var value)) return;
        App.mainWindow.ResultHandler(new ResultBean {
          Title = $"{cmd.IcoString} {cmd.Name}", IsLaterDisplay = true,
          Info = value, Tag = "clip"
        });
      };
    }
  }
}
