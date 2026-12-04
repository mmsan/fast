using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;

namespace fast {
  public static class DB {
    private static readonly object RuntimeWriteGate = new object();
    private static readonly object RuntimeFlushGate = new object();
    private static readonly Dictionary<Tuple<string, string>, RuntimeWrite> RuntimeWrites =
      new Dictionary<Tuple<string, string>, RuntimeWrite>();
    private static readonly Timer RuntimeWriteTimer = new Timer(_ => FlushRuntimeWritesFromTimer(), null, -1, -1);
    private static bool runtimeWritesStopped;
    private static long runtimeWriteStarted;

    /// <summary>Owns one immutable recovery snapshot and its storage action.</summary>
    private sealed class RuntimeWrite {
      internal readonly string Value;
      internal readonly Action Save;

      /// <summary>Retains the captured value independently of later live state changes.</summary>
      internal RuntimeWrite(string value, Action save) {
        Value = value;
        Save = save;
      }
    }

    /// <summary>Coalesces only explicitly selected Host recovery snapshots at a fixed one-minute deadline.</summary>
    private static void QueueRuntimeWrite(string name, string field, string value, Action save) {
      lock (RuntimeWriteGate) {
        if (runtimeWritesStopped) return;
        var first = RuntimeWrites.Count == 0;
        RuntimeWrites[Tuple.Create(name, field)] = new RuntimeWrite(value, save);
        if (first) {
          runtimeWriteStarted = Stopwatch.GetTimestamp();
          RuntimeWriteTimer.Change(60000, Timeout.Infinite);
        }
      }
    }

    /// <summary>Queues the latest noncritical counter with its original absolute expiration.</summary>
    internal static void SaveRuntimeCounter(string key, int value, TimeSpan expires) {
      var until = DateTime.UtcNow.Add(expires);
      QueueRuntimeWrite(key, null, null, () => {
        var remaining = until - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) SqliteStore.Remove(key);
        else SqliteStore.Set(key, value, remaining);
      });
    }

    /// <summary>Queues an owned recovery field while keeping same-process field reads current.</summary>
    internal static void SaveRuntimeHash(string name, string field, string value) {
      QueueRuntimeWrite(name, field, value ?? "", () => SqliteStore.SetHash(name, field, value));
    }

    /// <summary>Flushes completed snapshots once; failed and not-yet-written snapshots remain available for retry.</summary>
    private static void FlushRuntimeWritesFromTimer() {
      lock (RuntimeFlushGate) {
        long started;
        lock (RuntimeWriteGate) {
          if (runtimeWritesStopped) return;
          started = runtimeWriteStarted;
          var remaining = 60000 - (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency;
          if (RuntimeWrites.Count != 0 && remaining > 0) {
            RuntimeWriteTimer.Change((int)remaining, Timeout.Infinite);
            return;
          }
        }
        try { FlushRuntimeWrites(); }
        catch (Exception error) {
          try { Log.ErrorOnlyLog("Runtime state checkpoint failed: " + error.GetType().Name); }
          catch { }
        } finally {
          lock (RuntimeWriteGate) {
            if (runtimeWriteStarted == started) runtimeWriteStarted = Stopwatch.GetTimestamp();
            var remaining = 60000 - (Stopwatch.GetTimestamp() - runtimeWriteStarted) * 1000 / Stopwatch.Frequency;
            RuntimeWriteTimer.Change(RuntimeWrites.Count == 0 ? Timeout.Infinite : (int)Math.Max(1, remaining), Timeout.Infinite);
          }
        }
      }
    }

    /// <summary>Saves captured snapshots without blocking live updates on SQLite; newer values remain pending.</summary>
    private static void FlushRuntimeWrites() {
      KeyValuePair<Tuple<string, string>, RuntimeWrite>[] snapshot;
      lock (RuntimeWriteGate) snapshot = RuntimeWrites.ToArray();
      Exception failure = null;
      foreach (var item in snapshot) {
        try {
          item.Value.Save();
          lock (RuntimeWriteGate) {
            if (RuntimeWrites.TryGetValue(item.Key, out var current) && ReferenceEquals(current, item.Value))
              RuntimeWrites.Remove(item.Key);
          }
        } catch (Exception error) { failure = failure ?? error; }
      }
      if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>Stops new recovery updates and joins the timer before the final shutdown checkpoint.</summary>
    internal static void StopRuntimeWrites() {
      lock (RuntimeFlushGate) {
        lock (RuntimeWriteGate) {
          runtimeWritesStopped = true;
          RuntimeWriteTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }
        FlushRuntimeWrites();
      }
    }

    /// <summary>Keeps explicit writes immediate and retires only snapshots they actually superseded.</summary>
    private static bool WriteImmediately(string name, string field, Func<bool> write) {
      lock (RuntimeFlushGate) {
        KeyValuePair<Tuple<string, string>, RuntimeWrite>[] superseded;
        lock (RuntimeWriteGate) superseded = RuntimeWrites.Where(item => item.Key.Item1 == name &&
          (field == null || item.Key.Item2 == field)).ToArray();
        var result = write();
        lock (RuntimeWriteGate) {
          foreach (var item in superseded)
            if (RuntimeWrites.TryGetValue(item.Key, out var current) && ReferenceEquals(current, item.Value))
              RuntimeWrites.Remove(item.Key);
        }
        return result;
      }
    }

    public static List<string> GetSortedEntryValues(string id,double score)=>SqliteStore.Sorted(id,score);
    public static List<string> GetAllItemsFromSortedSet(string id)=>SqliteStore.Sorted(id);
    public static void AddItemToSortedSet(string id,string value,double score)=>SqliteStore.AddSorted(id,value,score);
    public static double GetItemScoreInSortedSet(string id,string value)=>SqliteStore.SortedScore(id,value);
    public static bool RemoveItemFromSortedSet(string id,string value)=>SqliteStore.RemoveSorted(id,value);
    public static bool RemoveEntryFromHash(string id, string key) {
      return WriteImmediately(id, key, () => SqliteStore.RemoveHash(id, key));
    }
    public static bool SetEntryInHash(string id, string key, string value) {
      return WriteImmediately(id, key, () => SqliteStore.SetHash(id, key, value));
    }
    public static string GetValueFromHash(string id, string key) {
      lock (RuntimeWriteGate) {
        if (RuntimeWrites.TryGetValue(Tuple.Create(id, key), out var pending)) return pending.Value;
      }
      return SqliteStore.GetHash(id, key);
    }
    /// <summary>Restores a bounded manual window scale from local state.</summary>
    public static float GetManualScale(string key) {
      var value = GetValueFromHash(Channels.KeyFastVars, key);
      return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var scale) &&
             scale >= 0.7f && scale <= 2.0f ? scale : 1.0f;
    }
    /// <summary>Keeps window scaling immediate while coalescing its recovery snapshot.</summary>
    public static void SetManualScale(string key, float scale) {
      SaveRuntimeHash(Channels.KeyFastVars, key, scale.ToString(CultureInfo.InvariantCulture));
    }
    public static List<string> GetHashKeys(string id)=>SqliteStore.HashKeys(id);
    public static bool Set<T>(string key, T value) {
      return WriteImmediately(key, null, () => SqliteStore.Set(key, value));
    }
    public static bool Set<T>(string key, T value, TimeSpan expires) {
      return WriteImmediately(key, null, () => SqliteStore.Set(key, value, expires));
    }
    public static T Get<T>(string key)=>SqliteStore.Get<T>(key);
    public static bool ExpireEntryIn(string key,int seconds)=>SqliteStore.Expire(key,TimeSpan.FromSeconds(seconds));
    public static List<string> SearchKeys(string pattern)=>SqliteStore.Search(pattern);
    public static List<string> GetAllItemsFromList(string id)=>SqliteStore.List(id);
    public static void RemoveAllFromList(string id) { Remove(id); }
    public static void AddRangeToList(string id,List<string> values)=>SqliteStore.AddList(id,values);
    public static void AddItemToList(string id,string value)=>SqliteStore.AddList(id,value);
    public static bool Remove(string key) {
      return WriteImmediately(key, null, () => SqliteStore.Remove(key));
    }
  }
}
