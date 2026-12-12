using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Input;
using fast.utils;
using JiebaNet.Segmenter.Common;
using Microsoft.Win32;
using Keyboard = fast.utils.Keyboard;

namespace fast.cmds {
  public static class CodeEdit {
    public static Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>();

    /// <summary>
    /// 编辑文件
    /// </summary>
    /// <param name="file"></param>
    public static void Edit(string file) {
      if (string.IsNullOrEmpty(file)) return;
      file = Regex.Replace(file, @"(?<=[/\\].*?):.*$", "");
      if (!File.Exists(file)) return;

      Runner.aThread = () => { Open(file); };
    }

    public static void Edit(string file, EventHandler exitEventHandler) {
      Runner.aThread = () => { Edit_(file, exitEventHandler); };
    }

    public static void Edit_(string file, EventHandler exitEventHandler) {
      if (string.IsNullOrEmpty(file)) return;
      file = Regex.Replace(file, @"(?<=[/\\].*?):.*$", "");
      if (!File.Exists(file)) return;

      if (exitEventHandler != null) {
        onFileChanged(file, exitEventHandler);
      }

      Edit(file);
    }

    private static void onFileChanged(string file, EventHandler exitEventHandler) {
      if (!watchers.ContainsKey(file) && exitEventHandler != null) {
        var watcher = new FileSystemWatcher();
        watcher.Filter = Path.GetFileName(file);
        watcher.Path = Path.GetDirectoryName(file);
        watcher.NotifyFilter = NotifyFilters.Size; //文件大小改变

        var lastChangeTime = DateTime.MinValue;
        //文件改变事件
        watcher.Changed += (s, e) => {
          if (DateTime.Now.Subtract(lastChangeTime).TotalMilliseconds < 3000) {
            return;
          }

          lastChangeTime = DateTime.Now;
          Thread.Sleep(1000);
          exitEventHandler.Invoke(s, e);
        };

        watchers.Add(file, watcher);
        watcher.EnableRaisingEvents = true;
      }
    }


    public static void Edit(string file, string findstring, EventHandler exitEventHandler) {
      Runner.aThread = () => { Edit_(file, findstring, exitEventHandler); };
    }

    public static void Edit_(string file, string findstring, EventHandler exitEventHandler) {
      if (string.IsNullOrEmpty(file)) return;
      file = Regex.Replace(file, @"(?<=[/\\].*?):.*$", "");
      if (!File.Exists(file)) return;

      var processName = Open(file);
      if (string.IsNullOrEmpty(processName)) return;

      //等待查找对话框弹出
      var maxDelay = 80;
      var fileName = new FileInfo(file).Name;
      while (true) {
        var hwnd = WindowApi.GetForegroundWindow();
        if (string.Equals(WindowApi.GetProcessName(hwnd), processName, StringComparison.OrdinalIgnoreCase) &&
            WindowApi.GetTitle(hwnd).Contains(fileName)) break;
        maxDelay--;
        if (maxDelay == 0) {
          return;
        }

        Thread.Sleep(100);
      }

      if(!string.IsNullOrWhiteSpace(findstring)) {
        Thread.Sleep(300);
        InputKeys.Input("ctrl f");
        InputKeys.Input("\"" + findstring + "\"");
        InputKeys.Input("return");
        Thread.Sleep(200);
        InputKeys.Input("Escape");
      }

      onFileChanged(file, exitEventHandler);
    }

    /// <summary>Owns a bounded save watcher for an editor document, including atomic replacements and same-size saves.</summary>
    internal static IDisposable WatchDocument(string file, Action<string> onSaved, Action<string> onError) =>
      new DocumentWatch(file, onSaved, onError);

    private sealed class DocumentWatch : IDisposable {
      private readonly object gate = new object();
      private readonly string file;
      private readonly Action<string> onSaved, onError;
      private readonly FileSystemWatcher watcher;
      private readonly Timer timer;
      private string delivered, sampled;
      private bool disposed;
      internal DocumentWatch(string file, Action<string> onSaved, Action<string> onError) {
        this.file = Path.GetFullPath(file);
        this.onSaved = onSaved ?? throw new ArgumentNullException(nameof(onSaved));
        this.onError = onError;
        delivered = ReadDocument();
        timer = new Timer(_ => ReadSave(), null, Timeout.Infinite, Timeout.Infinite);
        watcher = new FileSystemWatcher(Path.GetDirectoryName(this.file), Path.GetFileName(this.file)) {
          NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime
        };
        watcher.Changed += (_, __) => Changed();
        watcher.Created += (_, __) => Changed();
        watcher.Renamed += (_, __) => Changed();
        watcher.Error += (_, __) => { onError?.Invoke("The editor save watcher is unavailable. Reopen the configuration editor."); };
        watcher.EnableRaisingEvents = true;
      }

      private void Changed() { lock (gate) { if (!disposed) { sampled = null; timer.Change(250, Timeout.Infinite); } } }
      private void ReadSave() {
        string text = null, error = null;
        lock (gate) {
          if (disposed) return;
          try {
            text = ReadDocument();
            if (text == delivered) return;
            if (text != sampled) { sampled = text; timer.Change(150, Timeout.Infinite); return; }
            delivered = text; sampled = null;
          } catch (Exception problem) when (problem is IOException || problem is UnauthorizedAccessException ||
              problem is System.Text.DecoderFallbackException || problem is InvalidDataException) {
            error = "The editor file could not be read within the storage safety limits.";
          }
        }
        if (error != null) onError?.Invoke(error); else onSaved(text);
      }

      private string ReadDocument() {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Editor documents must be ordinary files.");
        using (var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var output = new MemoryStream()) {
          var buffer = new byte[4096]; int count;
          while ((count = input.Read(buffer, 0, buffer.Length)) > 0) {
            if (output.Length + count > ScriptYamlConfiguration.MaxBytes) throw new InvalidDataException("Editor document exceeds the storage limit.");
            output.Write(buffer, 0, count);
          }
          return new System.Text.UTF8Encoding(false, true).GetString(output.ToArray()).TrimStart('\ufeff');
        }
      }

      public void Dispose() {
        lock (gate) { if (disposed) return; disposed = true; watcher.Dispose(); timer.Dispose(); }
      }
    }

    /// <summary>Try the configured editor before probing installed VS Code; never rewrite preferences.</summary>
    private static IEnumerable<string> EditorCandidates() {
      if (!string.IsNullOrWhiteSpace(Settings.EditerPath)) yield return Settings.EditerPath;
      foreach (var editor in VsCodeCandidates()) yield return editor;
    }

    /// <summary>Finds VS Code executables visible to the current Windows profile.</summary>
    private static IEnumerable<string> VsCodeCandidates() {
      foreach (var folder in new[] { Environment.SpecialFolder.LocalApplicationData,
          Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }) {
        var root = Environment.GetFolderPath(folder);
        if (string.IsNullOrWhiteSpace(root)) continue;
        yield return folder == Environment.SpecialFolder.LocalApplicationData
          ? Path.Combine(root, "Programs", "Microsoft VS Code", "Code.exe")
          : Path.Combine(root, "Microsoft VS Code", "Code.exe");
      }
      foreach (var item in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) {
        var directory = item.Trim().Trim('"');
        if (!Path.IsPathRooted(directory)) continue;
        yield return Path.Combine(directory, "Code.exe");
        // Official PATH entries point at bin/code.cmd; launch its sibling executable without a shell.
        if (File.Exists(Path.Combine(directory, "code.cmd"))) {
          var parent = Path.GetDirectoryName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
          if (!string.IsNullOrEmpty(parent)) yield return Path.Combine(parent, "Code.exe");
        }
      }
    }

    internal static string Open(string file) => OpenAvailableEditor(file, EditorCandidates(), showUnavailable: true);

    /// <summary>Opens a log directly in VS Code when available, otherwise in Windows Notepad.</summary>
    internal static bool TryOpenLog(string file) {
      return OpenAvailableEditor(file, VsCodeCandidates(), showUnavailable: false) != null ||
        OpenAvailableEditor(file, new[] { Path.Combine(Environment.SystemDirectory, "notepad.exe") }, showUnavailable: false) != null;
    }

    /// <summary>Launches the first available editor with the file as a single argument.</summary>
    private static string OpenAvailableEditor(string file, IEnumerable<string> candidates, bool showUnavailable) {
      var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var editor in candidates) {
        if (!attempted.Add(editor) || !File.Exists(editor)) continue;
        try {
          var args = "\"" + file + "\"";
          using (var process = Process.Start(new ProcessStartInfo {
            FileName = editor,
            Arguments = args,
            UseShellExecute = false
          })) {
            if (process != null) return Path.GetFileNameWithoutExtension(editor);
          }
        } catch (Exception error) {
          Log.ErrorOnlyLog(error);
        }
      }
      if (!showUnavailable) return null;
      Log.Error(I18n.TLong(new Dictionary<string, string> {
        ["ko"] = "설정된 편집기와 설치된 VS Code를 사용할 수 없습니다.", ["en"] = "The configured editor and installed VS Code are unavailable.",
        ["zh-CN"] = "配置的外部编辑器及本机 VS Code 均不可用，请检查编辑器安装。",
        ["zh-TW"] = "設定的外部編輯器及本機 VS Code 均無法使用，請檢查編輯器安裝。",
        ["es"] = "El editor configurado y VS Code instalado no están disponibles.",
        ["ja"] = "設定した外部エディターとインストール済みの VS Code は利用できません。",
        ["de"] = "Der konfigurierte Editor und das installierte VS Code sind nicht verfügbar.",
        ["fr"] = "L'éditeur configuré et VS Code installé sont indisponibles."
      }), isShow: true);
      return null;
    }
  }
}
