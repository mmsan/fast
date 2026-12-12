using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace fast {
  /// <summary>Backs up machine keyboard mappings in local SQLite before each authorized change.</summary>
  internal static class KeyboardMappingService {
    private const string BackupKey = "keyboard-mapping.backup.v1";
    private const string HookSettingsKey = "keyboard-mapping.hooks.v1";
    private static readonly object Sync = new object();
    private static bool hooksInitialized;
    internal static long RegistryChangeVersion { get; private set; }

    /// <summary>Durable original bytes and per-key restore points; never included in portable settings.</summary>
    private sealed class Backup {
      public byte[] Original { get; set; }
      public Dictionary<ushort, ushort?> Restore { get; set; } = new Dictionary<ushort, ushort?>();
    }

    /// <summary>Returns the Caps Lock registry state and the four persisted live hook choices.</summary>
    internal static bool[] ReadSelection() {
      lock (Sync) {
        var map = KeyboardScancodeMap.Decode(KeyboardScancodeMap.Read());
        var selected = ReadHookSelection() ?? KeyboardScancodeMap.Sources.Select((source, index) =>
          map.TryGetValue(source, out var target) && KeyboardScancodeMap.IsManagedTarget(index, target)).ToArray();
        selected[0] = map.TryGetValue(KeyboardScancodeMap.Sources[0], out var caps) && KeyboardScancodeMap.IsManagedTarget(0, caps);
        return selected;
      }
    }

    /// <summary>Loads live mappings before installing the hook without changing system settings.</summary>
    internal static void InitializeHooks() {
      lock (Sync) {
        if (hooksInitialized) return;
        try { KeyboardHookMapping.Configure(ReadSelection()); }
        catch (Exception ex) { KeyboardHookMapping.Configure(new bool[5]); Log.ErrorOnlyLog(ex); }
        hooksInitialized = true;
      }
    }

    /// <summary>Persists live mappings and applies Caps Lock, migrating any old preset registry entries.</summary>
    internal static bool Apply(bool[] selected) {
      if (selected == null || selected.Length != KeyboardScancodeMap.Sources.Length) throw new ArgumentException("Invalid keyboard selection.");
      lock (Sync) {
        var registrySelection = new bool[5];
        registrySelection[0] = selected[0];
        // Restore the old four registry presets once; all future non-Caps choices stay in the hook.
        var restartRequired = ApplyRegistry(registrySelection);
        var hooks = (bool[])selected.Clone();
        hooks[0] = false;
        var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(hooks));
        SqliteStore.ProtectedTransaction((db, transaction) => {
          SqliteStore.WriteProtectedBlob(db, transaction, HookSettingsKey, bytes);
          return true;
        });
        KeyboardHookMapping.Configure(hooks);
        hooksInitialized = true;
        return restartRequired;
      }
    }

    /// <summary>Reads validated hook preferences from the existing local SQLite database.</summary>
    private static bool[] ReadHookSelection() {
      var bytes = SqliteStore.ProtectedTransaction((db, transaction) => SqliteStore.ReadProtectedBlob(db, transaction, HookSettingsKey));
      if (bytes == null) return null;
      if (bytes.Length > 128) throw new InvalidDataException("Keyboard hook settings are invalid.");
      var selected = JsonConvert.DeserializeObject<bool[]>(Encoding.UTF8.GetString(bytes));
      if (selected == null || selected.Length != 5 || selected[0]) throw new InvalidDataException("Keyboard hook settings are invalid.");
      return selected;
    }

    /// <summary>Backs up and applies only Caps Lock and restoration of legacy preset registry entries.</summary>
    private static bool ApplyRegistry(bool[] selected) {
      var before = KeyboardScancodeMap.Read();
      var current = KeyboardScancodeMap.Decode(before);
      if (KeyboardScancodeMap.Sources.Select((source, index) =>
          selected[index] ? current.TryGetValue(source, out var target) && target == KeyboardScancodeMap.Targets[index]
            : !current.TryGetValue(source, out var existing) || !KeyboardScancodeMap.IsManagedTarget(index, existing)).All(value => value))
        return false;
      var previous = ReadBackup();
      var backup = previous == null ? null : JsonConvert.DeserializeObject<Backup>(JsonConvert.SerializeObject(previous));
      if (!Prepare(before, selected, ref backup, out var desired, out var restored)) return false;
      // Commit restore points before UAC or registry effects; retain them if the outcome is uncertain.
      WriteBackup(backup);
      Process helper;
      try {
        helper = Process.Start(new ProcessStartInfo {
          FileName = Path.Combine(App.appPath, "fastHelper.exe"),
          Arguments = "--keyboard-map " + (before == null ? "-" : Convert.ToBase64String(before)) + " " +
            (desired == null ? "-" : Convert.ToBase64String(desired)),
          UseShellExecute = true,
          Verb = "runas",
          WindowStyle = ProcessWindowStyle.Hidden
        });
        if (helper == null) throw new IOException("Keyboard mapping helper did not start.");
      } catch {
        // No helper started, so the attempted restore points must not remain active.
        WriteBackup(previous ?? new Backup { Original = before });
        throw;
      }
      using (helper) {
        helper.WaitForExit();
        if (helper.ExitCode == 3) {
          WriteBackup(previous ?? new Backup { Original = before });
          throw new InvalidOperationException("Keyboard mappings changed in another program. Reopen settings and try again.");
        }
        if (helper.ExitCode != 0) {
          if (KeyboardScancodeMap.Equal(KeyboardScancodeMap.Read(), desired)) RegistryChangeVersion++;
          throw new IOException("Keyboard mapping registry update failed (" + helper.ExitCode + ").");
        }
      }
      if (!KeyboardScancodeMap.Equal(KeyboardScancodeMap.Read(), desired)) throw new IOException("Keyboard mapping verification failed.");
      RegistryChangeVersion++;
      foreach (var source in restored) backup.Restore.Remove(source);
      WriteBackup(backup);
      return true;
    }

    /// <summary>Builds a reversible change from the current map without performing storage or registry effects.</summary>
    private static bool Prepare(byte[] before, bool[] selected, ref Backup backup, out byte[] desired, out List<ushort> restored) {
      var map = KeyboardScancodeMap.Decode(before);
      if (backup == null || backup.Restore.Count == 0) backup = new Backup { Original = before };
      restored = new List<ushort>();
      var changed = false;
      for (var index = 0; index < selected.Length; index++) {
        var source = KeyboardScancodeMap.Sources[index];
        var exists = map.TryGetValue(source, out var target);
        var managed = exists && KeyboardScancodeMap.IsManagedTarget(index, target);
        var currentTarget = exists && target == KeyboardScancodeMap.Targets[index];
        if (selected[index] ? currentTarget : !managed) continue;
        changed = true;
        if (selected[index]) {
          if (!backup.Restore.ContainsKey(source)) backup.Restore[source] = managed ? null : exists ? (ushort?)target : null;
          map[source] = KeyboardScancodeMap.Targets[index];
        } else {
          // A pre-existing preset has no known prior mapping: restore the physical key.
          if (backup.Restore.TryGetValue(source, out var original) && original.HasValue) map[source] = original.Value;
          else map.Remove(source);
          restored.Add(source);
        }
      }
      desired = changed ? KeyboardScancodeMap.Encode(map) : before;
      var originalMap = KeyboardScancodeMap.Decode(backup.Original);
      if (changed && backup.Restore.Keys.All(restored.Contains) && map.Count == originalMap.Count &&
          map.All(pair => originalMap.TryGetValue(pair.Key, out var target) && target == pair.Value))
        desired = backup.Original;
      return changed;
    }

    /// <summary>Reads validated backup bytes without lossy string-store conversion.</summary>
    private static Backup ReadBackup() {
      var bytes = SqliteStore.ProtectedTransaction((db, transaction) => SqliteStore.ReadProtectedBlob(db, transaction, BackupKey));
      if (bytes == null) return null;
      if (bytes.Length > 32768) throw new InvalidDataException("Keyboard mapping backup is invalid.");
      var backup = JsonConvert.DeserializeObject<Backup>(Encoding.UTF8.GetString(bytes));
      if (backup == null || backup.Restore == null || backup.Restore.Keys.Except(KeyboardScancodeMap.Sources).Any())
        throw new InvalidDataException("Keyboard mapping backup is invalid.");
      KeyboardScancodeMap.Decode(backup.Original);
      return backup;
    }

    /// <summary>Atomically persists the original map and restore points in the existing local database.</summary>
    private static void WriteBackup(Backup backup) {
      var bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(backup));
      SqliteStore.ProtectedTransaction((db, transaction) => {
        SqliteStore.WriteProtectedBlob(db, transaction, BackupKey, bytes);
        return true;
      });
    }
  }
}
