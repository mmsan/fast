using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace fast {
  internal enum WindowsTerminalShell { Unknown, Cmd, PowerShell }

  /// <summary>Pure, deliberately narrow policy. Titles never establish shell identity.</summary>
  internal static class WindowsTerminalPolicy {
    internal sealed class ProcessNode {
      internal uint Id, ParentId;
      internal string Name;
    }

    /// <summary>Resolves only an unambiguous supported shell in the captured host process tree.</summary>
    internal static WindowsTerminalShell ResolveShell(uint host, IEnumerable<ProcessNode> processes,
        out uint shellPid) {
      shellPid = 0;
      if (host == 0 || processes == null) return WindowsTerminalShell.Unknown;
      var nodes = processes.ToArray();
      if (nodes.Length > 16384 || nodes.GroupBy(p => p.Id).Any(g => g.Count() != 1))
        return WindowsTerminalShell.Unknown;
      var descendants = new HashSet<uint> { host };
      for (var i = 0; i < nodes.Length; i++) {
        var added = false;
        foreach (var p in nodes)
          if (p.Id != 0 && descendants.Contains(p.ParentId)) added |= descendants.Add(p.Id);
        if (!added) break;
      }
      var shell = WindowsTerminalShell.Unknown;
      foreach (var p in nodes.Where(p => p.Id != host && descendants.Contains(p.Id))) {
        var name = (p.Name ?? "").ToLowerInvariant();
        if (name == "openconsole.exe" || name == "conhost.exe") continue;
        var kind = name == "cmd.exe" ? WindowsTerminalShell.Cmd :
          name == "powershell.exe" || name == "pwsh.exe" ? WindowsTerminalShell.PowerShell :
          WindowsTerminalShell.Unknown;
        // Multiple shells, nested programs, WSL, ssh, and unknown children are ambiguous.
        if (kind == WindowsTerminalShell.Unknown || shellPid != 0) {
          shellPid = 0;
          return WindowsTerminalShell.Unknown;
        }
        shell = kind;
        shellPid = p.Id;
      }
      return shell;
    }

    /// <summary>Parses supported default prompts while preserving command whitespace.</summary>
    internal static bool TryReadCommand(WindowsTerminalShell shell, string beforeCaret,
        string afterCaret, out string prompt, out string command) {
      prompt = command = null;
      if (shell == WindowsTerminalShell.Unknown || beforeCaret == null || afterCaret == null ||
          beforeCaret.Length > 4096 || afterCaret.Length > 4096 ||
          beforeCaret.Any(c => char.IsControl(c) || char.IsSurrogate(c)) ||
          afterCaret.Any(c => c != ' ')) return false;
      // Only the default single physical line and a caret at its end are supported.
      // Do not Trim(): the user's leading/trailing command spaces are significant.
      var pattern = shell == WindowsTerminalShell.Cmd ?
        @"\A(?<prompt>[A-Za-z]:\\[^<>\r\n]*>)(?<command>.*)\z" :
        @"\A(?<prompt>PS [A-Za-z]:\\[^<>\r\n]*> )(?<command>.*)\z";
      var match = Regex.Match(beforeCaret, pattern);
      if (!match.Success) return false;
      prompt = match.Groups["prompt"].Value;
      command = match.Groups["command"].Value;
      return true;
    }

    /// <summary>Rejects control characters, surrogate input and oversized replacements.</summary>
    internal static bool IsSingleLine(string text) {
      return text != null && text.Length <= 4096 &&
        !text.Any(c => char.IsControl(c) || char.IsSurrogate(c));
    }

    /// <summary>Allows only bounded completion text and caret operations without execution.</summary>
    internal static bool IsSafeInputStep(string step) {
      if (string.IsNullOrWhiteSpace(step)) return true;
      // Completion may insert text or move the caret; it must not implicitly execute a command.
      return Regex.IsMatch(step.Trim(), @"\A(?:ctrl\s+v|(?:left|right|home|end)(?:\s*\(\d+\))?|copy\([\s\S]*\)|'[^\r\n]*'|""[^\r\n]*"")\z", RegexOptions.IgnoreCase);
    }
  }
}
