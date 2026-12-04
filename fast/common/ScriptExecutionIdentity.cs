using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FastContracts;

namespace fast {
  /// <summary>Execution metadata, never a source approval or an authorization capability.</summary>
  public sealed class ScriptIdentity {
    private readonly object gate = new object();
    private string scriptId, sourceId;
    public string ScriptId { get { lock (gate) return scriptId; } }
    /// <summary>Preserves case-sensitive Base62 source spelling; falls back to the equivalent Base62 display only.</summary>
    public string SourceId { get { lock (gate) return sourceId ?? (scriptId == null ? null : FeatureIdentity.ToBase62(scriptId)); } }
    public string EntryFile { get; }
    public string Language { get; }
    public string Kind { get; }

    private ScriptIdentity(string id, string sourceId, string entryFile, string language, string kind) {
      if (string.IsNullOrWhiteSpace(entryFile)) throw new ArgumentException("Script entry file is required.", nameof(entryFile));
      if (language != "csharp" && language != "javascript" && language != "python")
        throw new ArgumentException("Unknown script language.", nameof(language));
      EntryFile = Path.GetFullPath(entryFile); Language = language; Kind = kind; scriptId = id; this.sourceId = sourceId;
    }

    /// <summary>A missing ID is pending durable Host assignment, never a global or temporary identity.</summary>
    public static ScriptIdentity ForScript(string id, string entryFile, string language = "csharp", string sourceId = null) {
      string canonical = null;
      if (id != null && !TrySourceIdentity(id, out canonical))
        throw new ArgumentException("Script ID must be a UUID or a case-sensitive Base62 source ID.", nameof(id));
      if (sourceId != null && (canonical == null || !TrySourceIdentity(sourceId, out var sourceCanonical) || sourceCanonical != canonical))
        throw new ArgumentException("Source ID must decode to the same script UUID.", nameof(sourceId));
      return new ScriptIdentity(canonical, sourceId ?? (id?.Length == 22 ? id : null), entryFile, language, "script");
    }

    private static bool TrySourceIdentity(string id, out string canonical) => id != null && id.Length == 22
      ? FeatureIdentity.TryCanonicalBase62(id, out canonical) : FeatureIdentity.TryCanonical(id, out canonical);

    /// <summary>Only the verified runtime entry adapter may create the null-ID project entry context.</summary>
    internal static ScriptIdentity ForProjectEntry(string entryFile, string language) =>
      new ScriptIdentity(null, null, entryFile, language, "project");

    internal string RequireStorageScope() {
      lock (gate) {
        if (Kind == "project") return "";
        if (scriptId != null) return scriptId;
        var resolver = ScriptExecutionIdentity.ResolveMissingScriptId;
        if (resolver == null) throw new InvalidOperationException("SCRIPT_ID_REQUIRED: durable Host identity assignment is unavailable.");
        // This adapter must call the existing guarded Host source writer and verify its persisted receipt.
        // No UUID is generated here; assignment errors propagate before opening storage.
        var assigned = resolver(this);
        if (!TrySourceIdentity(assigned, out var canonical))
          throw new InvalidDataException("SCRIPT_ID_ASSIGNMENT_FAILED: Host did not return a valid persisted ID.");
        sourceId = assigned.Length == 22 ? assigned : null;
        scriptId = canonical;
        return scriptId;
      }
    }
  }

  /// <summary>Caller context flows through await and captured callbacks; child execution restores its caller.</summary>
  public static class ScriptExecutionIdentity {
    private static readonly AsyncLocal<ScriptIdentity> Ambient = new AsyncLocal<ScriptIdentity>();
    internal static Func<ScriptIdentity, string> ResolveMissingScriptId;
    public static ScriptIdentity Current => Ambient.Value;

    internal static string RequireStorageScope() {
      var identity = Current;
      if (identity == null) throw new InvalidOperationException("SCRIPT_CONTEXT_REQUIRED: storage requires an explicit script or project-entry context.");
      return identity.RequireStorageScope();
    }

    public static void RunWithScriptIdentity(ScriptIdentity identity, Action action) {
      if (identity == null) throw new ArgumentNullException(nameof(identity));
      if (action == null) throw new ArgumentNullException(nameof(action));
      var previous = Ambient.Value;
      Ambient.Value = identity;
      try { action(); } finally { Ambient.Value = previous; }
    }

    public static T RunWithScriptIdentity<T>(ScriptIdentity identity, Func<T> action) {
      if (identity == null) throw new ArgumentNullException(nameof(identity));
      if (action == null) throw new ArgumentNullException(nameof(action));
      var previous = Ambient.Value;
      Ambient.Value = identity;
      try { return action(); } finally { Ambient.Value = previous; }
    }

    public static async Task RunWithScriptIdentityAsync(ScriptIdentity identity, Func<Task> action) {
      if (identity == null) throw new ArgumentNullException(nameof(identity));
      if (action == null) throw new ArgumentNullException(nameof(action));
      var previous = Ambient.Value;
      Ambient.Value = identity;
      try { await action().ConfigureAwait(false); } finally { Ambient.Value = previous; }
    }

    public static async Task<T> RunWithScriptIdentityAsync<T>(ScriptIdentity identity, Func<Task<T>> action) {
      if (identity == null) throw new ArgumentNullException(nameof(identity));
      if (action == null) throw new ArgumentNullException(nameof(action));
      var previous = Ambient.Value;
      Ambient.Value = identity;
      try { return await action().ConfigureAwait(false); } finally { Ambient.Value = previous; }
    }

    /// <summary>Capture at registration, not delivery. Unknown registration context stays unknown.</summary>
    public static Action BindScriptCallback(Action callback) {
      if (callback == null) throw new ArgumentNullException(nameof(callback));
      var identity = Current;
      return () => WithCapturedIdentity(identity, callback);
    }

    public static Action<T> BindScriptCallback<T>(Action<T> callback) {
      if (callback == null) throw new ArgumentNullException(nameof(callback));
      var identity = Current;
      return value => WithCapturedIdentity(identity, () => callback(value));
    }

    public static Func<Task> BindScriptCallback(Func<Task> callback) {
      if (callback == null) throw new ArgumentNullException(nameof(callback));
      var identity = Current;
      return async () => {
        var previous = Ambient.Value; Ambient.Value = identity;
        try { await callback().ConfigureAwait(false); } finally { Ambient.Value = previous; }
      };
    }

    private static void WithCapturedIdentity(ScriptIdentity identity, Action callback) {
      var previous = Ambient.Value; Ambient.Value = identity;
      try { callback(); } finally { Ambient.Value = previous; }
    }
  }
}
