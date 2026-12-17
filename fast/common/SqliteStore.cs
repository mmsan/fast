using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace fast {
  /// <summary>Serializes protected snapshots and Core revisions without initializing the application's SQLite schema.</summary>
  internal static class ProtectedStoreGate {
    internal static readonly object Sync = new object();

    /// <summary>Retains the gate for an existing synchronous connection's complete transaction lifetime.</summary>
    internal sealed class Lease : IDisposable {
      private bool held = true;

      /// <summary>Joins the same reentrant gate used by ordinary protected writes.</summary>
      internal Lease() {
        Monitor.Enter(Sync);
      }

      /// <summary>Releases the lease once on the connection's owning thread.</summary>
      public void Dispose() {
        if (!held) return;
        Monitor.Exit(Sync);
        held = false;
      }
    }
  }

  /// <summary>
  /// 其以 Redis 风格操作本应用 SQLite 数据库
  /// </summary>
  internal static class SqliteStore {
    public static readonly string DatabasePath = NormalDatabasePath();
    private static readonly object Sync = ProtectedStoreGate.Sync;
    // Protected readers must see damaged licensing metadata and its original bytes to fail closed.
    private const string NonLicenseKeys = "name NOT IN ('" + LicenseRuntime.StateKey + "','" +
      LicenseRuntime.CreatedKey + "','" + LicenseTransportStore.StoreKey + "')";

    /// <summary>Returns the database path for the current Windows user.</summary>
    private static string NormalDatabasePath() {
      return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo", "FastGoTo.db");
    }

    static SqliteStore() {
      Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath));
      using (var db = Open()) {
        Execute(db, null,
          "CREATE TABLE IF NOT EXISTS store_keys(name TEXT PRIMARY KEY,type TEXT NOT NULL,expires_at INTEGER);" +
          "CREATE TABLE IF NOT EXISTS store_strings(name TEXT PRIMARY KEY,value BLOB);" +
          "CREATE TABLE IF NOT EXISTS store_hashes(name TEXT NOT NULL,field TEXT NOT NULL,value TEXT,PRIMARY KEY(name,field));" +
          "CREATE TABLE IF NOT EXISTS store_lists(name TEXT NOT NULL,position INTEGER NOT NULL,value TEXT,PRIMARY KEY(name,position));" +
          "CREATE TABLE IF NOT EXISTS store_sets(name TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(name,value));" +
          "CREATE TABLE IF NOT EXISTS store_sorted_sets(name TEXT NOT NULL,value TEXT NOT NULL,score REAL NOT NULL,PRIMARY KEY(name,value));");
        CleanupInconsistentData(db, null);
      }
    }

    /// <summary>Opens the shared database with a busy timeout in effect during WAL setup.</summary>
    internal static SQLiteConnection Open() {
      var options = new SQLiteConnectionStringBuilder {
        DataSource = DatabasePath, Version = 3, Pooling = true, JournalMode = SQLiteJournalModeEnum.Wal, BusyTimeout = 5000
      };
      var db = new SQLiteConnection(options.ToString());
      try {
        db.Open();
        return db;
      } catch {
        db.Dispose();
        throw;
      }
    }

    private static void Execute(SQLiteConnection db, SQLiteTransaction transaction, string sql, params object[] args) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++) command.Parameters.AddWithValue("@p" + i, args[i] ?? DBNull.Value);
        command.ExecuteNonQuery();
      }
    }

    private static object Scalar(SQLiteConnection db, SQLiteTransaction transaction, string sql, params object[] args) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++) command.Parameters.AddWithValue("@p" + i, args[i] ?? DBNull.Value);
        return command.ExecuteScalar();
      }
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static void Cleanup(SQLiteConnection db, SQLiteTransaction transaction, string name = null) {
      var names = new List<string>();
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT name FROM store_keys WHERE " + NonLicenseKeys + " AND expires_at IS NOT NULL AND expires_at<=@now" +
                              (name == null ? "" : " AND name=@name");
        command.Parameters.AddWithValue("@now", Now());
        if (name != null) command.Parameters.AddWithValue("@name", name);
        using (var reader = command.ExecuteReader()) while (reader.Read()) names.Add(reader.GetString(0));
      }
      foreach (var key in names) RemoveInternal(db, transaction, key);
    }

    private static void CleanupInconsistentData(SQLiteConnection db, SQLiteTransaction transaction) {
      foreach (var item in new[] {
        new[] { "store_strings", "string" }, new[] { "store_hashes", "hash" }, new[] { "store_lists", "list" },
        new[] { "store_sets", "set" }, new[] { "store_sorted_sets", "zset" }
      }) Execute(db, transaction, "DELETE FROM " + item[0] + " WHERE " + NonLicenseKeys +
        " AND NOT EXISTS (SELECT 1 FROM store_keys WHERE name=" + item[0] + ".name AND type=@p0)", item[1]);
    }

    private static string KeyType(SQLiteConnection db, SQLiteTransaction transaction, string name) {
      Cleanup(db, transaction, name);
      return Convert.ToString(Scalar(db, transaction, "SELECT type FROM store_keys WHERE name=@p0", name));
    }

    private static void EnsureType(SQLiteConnection db, SQLiteTransaction transaction, string name, string type, bool overwrite = false) {
      var previous = KeyType(db, transaction, name);
      if (!string.IsNullOrEmpty(previous) && previous != type) {
        if (!overwrite) throw new InvalidOperationException("WRONGTYPE Operation against a key holding the wrong kind of value: " + name);
        RemoveInternal(db, transaction, name);
      }
      TouchType(db, transaction, name, type);
    }

    private static void AssertType(SQLiteConnection db, SQLiteTransaction transaction, string name, string type) {
      var previous = KeyType(db, transaction, name);
      if (!string.IsNullOrEmpty(previous) && previous != type)
        throw new InvalidOperationException("WRONGTYPE Operation against a key holding the wrong kind of value: " + name);
    }

    /// <summary>Process identities and initialization checkpoints follow the owning session's lifetime.</summary>
    private static long? DefaultExpiry(string name) {
      if (!name.StartsWith("__", StringComparison.Ordinal) || name == "__fastJsPidIdentity" ||
          name == "__fastPyPidIdentity" || name.StartsWith("__systemInitState:", StringComparison.Ordinal)) return null;
      return Now() + (long)TimeSpan.FromDays(1).TotalMilliseconds;
    }

    /// <summary>Expire idle keys under the same write transaction as their payload removal.</summary>
    internal static void SweepExpired() {
      ProtectedTransaction((db, transaction) => {
        Cleanup(db, transaction);
        return true;
      });
    }

    private static void TouchType(SQLiteConnection db, SQLiteTransaction transaction, string name, string type) {
      Execute(db, transaction, "INSERT INTO store_keys(name,type,expires_at) VALUES(@p0,@p1,@p2) " +
                  "ON CONFLICT(name) DO UPDATE SET type=excluded.type,expires_at=COALESCE(store_keys.expires_at,excluded.expires_at)", name, type, DefaultExpiry(name));
    }

    internal static void RemoveInternal(SQLiteConnection db, SQLiteTransaction transaction, string name) {
      foreach (var table in new[] {"store_strings", "store_hashes", "store_lists", "store_sets", "store_sorted_sets"})
        Execute(db, transaction, "DELETE FROM " + table + " WHERE name=@p0", name);
      Execute(db, transaction, "DELETE FROM store_keys WHERE name=@p0", name);
    }

    private static string ToText(object value) {
      if (value == null) return "";
      if (value is string text) return text;
      if (value is byte[] bytes) return Encoding.UTF8.GetString(bytes);
      if (value is bool boolean) return boolean ? "true" : "false";
      if (value is IFormattable formattable) return formattable.ToString(null, CultureInfo.InvariantCulture);
      return JsonConvert.SerializeObject(value);
    }

    /// <summary>Serializes protected record changes on one connection with a single commit point.</summary>
    internal static T ProtectedTransaction<T>(Func<SQLiteConnection, SQLiteTransaction, T> operation) {
      return ProtectedTransaction(operation, null);
    }

    /// <summary>Serializes memory publication and failure cleanup with the database commit boundary.</summary>
    internal static T ProtectedTransaction<T>(Func<SQLiteConnection, SQLiteTransaction, T> operation,
      Action<T> committed, Action failed = null) {
      var started = Stopwatch.GetTimestamp();
      lock (Sync) {
        SettingsService.CommitPoint("database-lock", started);
        using (var db = SettingsService.MeasureCommit("database-open", Open))
        using (var transaction = SettingsService.MeasureCommit("database-begin", () => db.BeginTransaction())) {
          T result;
          try {
            result = operation(db, transaction);
            SettingsService.MeasureCommit("database-commit", () => transaction.Commit());
          } catch {
            failed?.Invoke();
            throw;
          }
          committed?.Invoke(result);
          return result;
        }
      }
    }

    /// <summary>Reads opaque protection bytes without text conversion, cleanup, or value logging.</summary>
    internal static byte[] ReadProtectedBlob(SQLiteConnection db, SQLiteTransaction transaction, string name) {
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "SELECT k.type,k.expires_at,s.value FROM store_strings s LEFT JOIN store_keys k ON k.name=s.name WHERE s.name=@name";
        command.Parameters.AddWithValue("@name", name);
        using (var reader = command.ExecuteReader()) {
          if (reader.Read()) {
            if (reader.IsDBNull(0) || reader.GetString(0) != "string" || !reader.IsDBNull(1) || !(reader[2] is byte[] bytes) || bytes.Length > 65 * 1024 * 1024)
              throw new InvalidDataException("ProtectedRecordInvalid");
            return bytes;
          }
        }
        command.CommandText = "SELECT COUNT(*) FROM store_keys WHERE name=@name";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) throw new InvalidDataException("ProtectedRecordInvalid");
        return null;
      }
    }

    /// <summary>Writes opaque bytes and their type metadata within the caller's transaction.</summary>
    internal static void WriteProtectedBlob(SQLiteConnection db, SQLiteTransaction transaction, string name, byte[] value) {
      if (value == null || value.Length > 65 * 1024 * 1024) throw new InvalidDataException("ProtectedRecordInvalid");
      using (var command = db.CreateCommand()) {
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO store_keys(name,type,expires_at) VALUES(@name,'string',NULL) " +
          "ON CONFLICT(name) DO UPDATE SET type='string',expires_at=NULL;" +
          "INSERT INTO store_strings(name,value) VALUES(@name,@value) ON CONFLICT(name) DO UPDATE SET value=excluded.value";
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.Add("@value", System.Data.DbType.Binary).Value = value;
        command.ExecuteNonQuery();
      }
    }

    public static bool Set<T>(string key, T value, TimeSpan? expires = null) {
      var text = ToText(value); // Complete caller-controlled conversion before deleting anything.
      return ProtectedTransaction((db, transaction) => {
        Cleanup(db, transaction, key); RemoveInternal(db, transaction, key); TouchType(db, transaction, key, "string");
        Execute(db, transaction, "INSERT INTO store_strings(name,value) VALUES(@p0,@p1)", key, text);
        if (expires.HasValue) Execute(db, transaction, "UPDATE store_keys SET expires_at=@p1 WHERE name=@p0", key, Now() + (long)expires.Value.TotalMilliseconds);
        return true;
      });
    }

    public static T Get<T>(string key) {
      lock (Sync) using (var db = Open()) {
        AssertType(db, null, key, "string"); var value = Scalar(db, null, "SELECT value FROM store_strings WHERE name=@p0", key);
        if (value == null || value == DBNull.Value) return default(T);
        var text = value is byte[] bytes
          ? Encoding.UTF8.GetString(bytes)
          : Convert.ToString(value, CultureInfo.InvariantCulture);
        if (typeof(T) == typeof(string)) return (T)(object)text;
        if (typeof(T) == typeof(byte[])) return (T)(object)Encoding.UTF8.GetBytes(text);
        try {
          return JsonConvert.DeserializeObject<T>(text);
        } catch {
          try {
            var targetType = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            var normalized = text.Trim().Trim('"');
            return (T)Convert.ChangeType(normalized, targetType, CultureInfo.InvariantCulture);
          } catch (Exception ex) {
            Log.ErrorOnlyLog($"SQLite 读取键值失败: {key}, 类型: {typeof(T).Name}, 值: {text}, 错误: {ex.Message}");
            return default(T);
          }
        }
      }
    }

    public static bool SetHash(string name, string field, string value) => ProtectedTransaction((db, transaction) => {
      EnsureType(db, transaction, name, "hash");
      Execute(db, transaction, "INSERT INTO store_hashes(name,field,value) VALUES(@p0,@p1,@p2) ON CONFLICT(name,field) DO UPDATE SET value=excluded.value", name, field, value ?? "");
      return true;
    });
    public static string GetHash(string name, string field) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "hash"); return Convert.ToString(Scalar(db, null, "SELECT value FROM store_hashes WHERE name=@p0 AND field=@p1", name, field)) ?? ""; } }
    public static bool HashContains(string name, string field) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "hash"); return Convert.ToInt64(Scalar(db, null, "SELECT COUNT(*) FROM store_hashes WHERE name=@p0 AND field=@p1", name, field)) > 0; } }
    public static bool RemoveHash(string name, string field) => ProtectedTransaction((db, transaction) => { AssertType(db, transaction, name, "hash"); Execute(db, transaction, "DELETE FROM store_hashes WHERE name=@p0 AND field=@p1", name, field); if (Convert.ToInt64(Scalar(db, transaction, "SELECT COUNT(*) FROM store_hashes WHERE name=@p0", name)) == 0) RemoveInternal(db, transaction, name); return true; });
    public static List<string> HashKeys(string name) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "hash"); return QueryStringsInternal(db, null, "SELECT field FROM store_hashes WHERE name=@p0 ORDER BY field", name); } }
    public static List<string> HashValues(string name) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "hash"); return QueryStringsInternal(db, null, "SELECT value FROM store_hashes WHERE name=@p0 ORDER BY field", name); } }

    public static void AddSorted(string name, string value, double score) { ProtectedTransaction((db, transaction) => { EnsureType(db, transaction, name, "zset"); Execute(db, transaction, "INSERT INTO store_sorted_sets(name,value,score) VALUES(@p0,@p1,@p2) ON CONFLICT(name,value) DO UPDATE SET score=excluded.score", name, value, score); return true; }); }
    public static double SortedScore(string name, string value) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "zset"); var result = Scalar(db, null, "SELECT score FROM store_sorted_sets WHERE name=@p0 AND value=@p1", name, value); return result == null ? 0 : Convert.ToDouble(result, CultureInfo.InvariantCulture); } }
    public static List<string> Sorted(string name, double minimum = double.MinValue) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "zset"); return QueryStringsInternal(db, null, "SELECT value FROM store_sorted_sets WHERE name=@p0 AND score>=@p1 ORDER BY score,value", name, minimum); } }
    public static bool RemoveSorted(string name, string value) => ProtectedTransaction((db, transaction) => { AssertType(db, transaction, name, "zset"); Execute(db, transaction, "DELETE FROM store_sorted_sets WHERE name=@p0 AND value=@p1", name, value); if (Convert.ToInt64(Scalar(db, transaction, "SELECT COUNT(*) FROM store_sorted_sets WHERE name=@p0", name)) == 0) RemoveInternal(db, transaction, name); return true; });

    public static List<string> List(string name) { lock (Sync) using (var db = Open()) { AssertType(db, null, name, "list"); return QueryStringsInternal(db, null, "SELECT value FROM store_lists WHERE name=@p0 ORDER BY position", name); } }
    public static void ReplaceList(string name, IEnumerable<string> values) {
      var items = values.ToList(); // Enumeration may throw; it must not remove the old list.
      ProtectedTransaction((db, transaction) => {
        if (items.Count == 0) { RemoveInternal(db, transaction, name); return true; }
        EnsureType(db, transaction, name, "list");
        Execute(db, transaction, "DELETE FROM store_lists WHERE name=@p0", name);
        var index = 0;
        foreach (var value in items) Execute(db, transaction, "INSERT INTO store_lists(name,position,value) VALUES(@p0,@p1,@p2)", name, index++, value);
        return true;
      });
    }
    public static void AddList(string name, string value) { AddList(name, new[] { value }); }
    public static void AddList(string name, IEnumerable<string> values) {
      var items = values.ToList();
      if (items.Count == 0) return;
      ProtectedTransaction((db, transaction) => {
        EnsureType(db, transaction, name, "list");
        var next = Convert.ToInt64(Scalar(db, transaction, "SELECT COALESCE(MAX(position),-1)+1 FROM store_lists WHERE name=@p0", name));
        for (var index = 0; index < items.Count; index++) Execute(db, transaction, "INSERT INTO store_lists(name,position,value) VALUES(@p0,@p1,@p2)", name, checked(next + index), items[index]);
        return true;
      });
    }

    /// <summary>Commits an editor save/rename and local pending-notice records at one database commit point.</summary>
    internal static void SaveHashEntryWithRename(string name, string oldField, string field, string value, string notificationName, double score) {
      if (string.IsNullOrWhiteSpace(field)) throw new ArgumentException("The title cannot be empty.", nameof(field));
      ProtectedTransaction((db, transaction) => {
        EnsureType(db, transaction, name, "hash");
        var renamed = !string.Equals(oldField, field, StringComparison.Ordinal);
        EnsureType(db, transaction, notificationName, "zset");
        Execute(db, transaction, "INSERT INTO store_hashes(name,field,value) VALUES(@p0,@p1,@p2) ON CONFLICT(name,field) DO UPDATE SET value=excluded.value", name, field, value ?? "");
        if (renamed && !string.IsNullOrEmpty(oldField)) {
          Execute(db, transaction, "DELETE FROM store_hashes WHERE name=@p0 AND field=@p1", name, oldField);
          Execute(db, transaction, "INSERT INTO store_sorted_sets(name,value,score) VALUES(@p0,@p1,@p2) ON CONFLICT(name,value) DO UPDATE SET score=excluded.score", notificationName, oldField, score);
        }
        Execute(db, transaction, "INSERT INTO store_sorted_sets(name,value,score) VALUES(@p0,@p1,@p2) ON CONFLICT(name,value) DO UPDATE SET score=excluded.score", notificationName, field, score);
        return true;
      });
    }

    private static List<string> QueryStringsInternal(SQLiteConnection db, SQLiteTransaction transaction, string sql, params object[] args) { var result = new List<string>(); using (var command = db.CreateCommand()) { command.Transaction = transaction; command.CommandText = sql; for (var i=0;i<args.Length;i++) command.Parameters.AddWithValue("@p"+i,args[i] ?? DBNull.Value); using (var reader=command.ExecuteReader()) while(reader.Read()) result.Add(reader.IsDBNull(0) ? "" : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)); } return result; }
    private static List<string> QueryStrings(string sql, params object[] args) { lock (Sync) using (var db = Open()) { Cleanup(db, null); return QueryStringsInternal(db, null, sql, args); } }
    public static bool Remove(string name) => ProtectedTransaction((db, transaction) => { RemoveInternal(db, transaction, name); return true; });
    public static bool Expire(string name, TimeSpan duration) { lock (Sync) using (var db = Open()) { Execute(db, null, "UPDATE store_keys SET expires_at=@p1 WHERE name=@p0", name, Now()+(long)duration.TotalMilliseconds); return true; } }
    /// <summary>Enumerate Host keys only, including databases predating script-owned fields.</summary>
    public static List<string> Search(string pattern) {
      var like = (pattern ?? "*").Replace("%", "\\%").Replace("_", "\\_").Replace("*", "%").Replace("?", "_");
      lock (Sync) using (var db = Open()) {
        Cleanup(db, null);
        var scoped = Scalar(db, null, "SELECT 1 FROM pragma_table_info('store_keys') WHERE name='script_id'") != null;
        var filter = scoped ? "script_id IS NULL AND " : "";
        return QueryStringsInternal(db, null, "SELECT name FROM store_keys WHERE " + filter + "name LIKE @p0 ESCAPE '\\' ORDER BY name", like);
      }
    }
  }

  public sealed class DbStoreClient : IDisposable {
    public bool Set<T>(string key,T value)=>SqliteStore.Set(key,value);
    public bool Set<T>(string key,T value,TimeSpan expires)=>SqliteStore.Set(key,value,expires);
    public T Get<T>(string key)=>SqliteStore.Get<T>(key);
    /// <summary>返回匹配通配符模式的键。</summary>
    public List<string> SearchKeys(string pattern)=>SqliteStore.Search(pattern);
    public bool Remove(string key)=>SqliteStore.Remove(key);
    public bool HashContainsEntry(string hash,string key)=>SqliteStore.HashContains(hash,key);
    public bool SetEntryInHash(string hash,string key,string value)=>SqliteStore.SetHash(hash,key,value);
    public string GetValueFromHash(string hash,string key)=>SqliteStore.GetHash(hash,key);
    public void Dispose() { }
  }
}
