using System;
using System.Collections.Generic;

namespace fast.loader {
  /// <summary>Tracks only active imports; completed branches may import the same file again.</summary>
  internal sealed class ShortcutImportStack {
    private readonly List<string> chain = new List<string>();
    private readonly HashSet<string> active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    internal bool Failed { get; private set; }

    internal bool TryEnter(string path, out string error) {
      path = LoaderFileIdentity.CanonicalPath(path);
      if (active.Contains(path)) {
        Failed = true;
        error = "Shortcut import cycle: " + string.Join(" -> ", chain) + " -> " + path;
        return false;
      }
      chain.Add(path);
      active.Add(path);
      error = null;
      return true;
    }

    internal void Exit(string path) {
      path = LoaderFileIdentity.CanonicalPath(path);
      if (chain.Count == 0 || !string.Equals(chain[chain.Count - 1], path, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Shortcut import scopes must close in reverse order.");
      active.Remove(path);
      chain.RemoveAt(chain.Count - 1);
    }
  }
}
