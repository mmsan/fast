using fast.cmds;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace fast.tools {
  [Tool(Name = "清理-缓存文件 .清空-缓存文件 ", Tip = @"清空 temp/FastGoTo/*")]
  public partial class ClearCacheFiles : ITool{
    public void Main() { ClearFiles(); }

    internal static void ClearFiles() {
      var root = Path.GetFullPath(App.tempDir);
      var boundary = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
      var drafts = Path.Combine(root, ConfigurationRuntimeEffects.EditorDraftDirectoryName);
      var pending = new Stack<DirectoryInfo>();
      pending.Push(new DirectoryInfo(root));
      while (pending.Count != 0) {
        var directory = pending.Pop();
        if (!SafeCachePath(directory.FullName, root, boundary, drafts)) continue;
        foreach (var file in directory.GetFiles()) {
          if (SafeCachePath(file.FullName, root, boundary, drafts)) file.Delete();
        }
        foreach (var child in directory.GetDirectories()) {
          if (SafeCachePath(child.FullName, root, boundary, drafts)) pending.Push(child);
        }
      }
    }

    private static bool SafeCachePath(string path, string root, string boundary, string drafts) {
      path = Path.GetFullPath(path);
      if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(boundary, StringComparison.OrdinalIgnoreCase)) return false;
      // An expired editor session does not prove that its external unsaved buffer is closed.
      if (string.Equals(path, drafts, StringComparison.OrdinalIgnoreCase) || path.StartsWith(drafts + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
      for (var current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) {
        if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
      }
      return true;
    }
  }
}
