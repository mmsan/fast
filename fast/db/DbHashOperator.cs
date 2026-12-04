using System;
using System.Collections.Generic;
using ServiceStack.Text;

namespace fast.db {
  // 保留旧调用接口，底层已改为 SQLite。
  public sealed class DbHashOperator : IDisposable {
    public bool Exist<T>(string hashId,string key)=>SqliteStore.HashContains(hashId,key);
    public bool Set<T>(string hashId,string key,T value)=>SqliteStore.SetHash(hashId,key,JsonSerializer.SerializeToString(value));
    public bool Remove(string hashId,string key)=>SqliteStore.RemoveHash(hashId,key);
    public bool Remove(string key)=>SqliteStore.Remove(key);
    public T Get<T>(string hashId,string key)=>JsonSerializer.DeserializeFromString<T>(SqliteStore.GetHash(hashId,key));
    public List<T> GetAll<T>(string hashId) {
      var result=new List<T>();
      foreach(var value in SqliteStore.HashValues(hashId)) result.Add(JsonSerializer.DeserializeFromString<T>(value));
      return result;
    }
    public void SetExpire(string key,DateTime datetime)=>SqliteStore.Expire(key,datetime-DateTime.Now);
    public void Save() { }
    public void SaveAsync() { }
    public void Dispose() { }
  }
}
