using System;
using System.Collections.Generic;
using System.Linq;

namespace fast {
  // 原远端 DB 同步入口暂时映射到本地 SQLite，保留调用方行为，后续可接新的同步服务。
  public static class DbNote {
    public static bool RemoveEntryFromHash(string id,string key)=>DB.RemoveEntryFromHash(id,key);
    public static bool Set<T>(string key,T value)=>DB.Set(key,value);
    public static bool Set<T>(string key,T value,TimeSpan expires)=>DB.Set(key,value,expires);
    public static bool SetEntryInHash(string id,string key,string value)=>DB.SetEntryInHash(id,key,value);
    public static string GetValueFromHash(string id,string key)=>DB.GetValueFromHash(id,key);
    public static T Get<T>(string key)=>DB.Get<T>(key);
    public static List<string> SearchKeys(string pattern)=>DB.SearchKeys(pattern);
    public static List<string> GetHashKeys(string id)=>DB.GetHashKeys(id);
    public static List<string> GetAllItemsFromList(string id)=>DB.GetAllItemsFromList(id);
    public static void RemoveAllFromList(string id)=>DB.RemoveAllFromList(id);
    public static void AddRangeToList(string id,List<string> values)=>DB.AddRangeToList(id,values);
    public static void AddItemToList(string id,string value)=>DB.AddItemToList(id,value);
    public static void AddItemToSortedSet(string id,string value,double score)=>DB.AddItemToSortedSet(id,value,score);
    public static List<string> GetSortedEntryValues(string id,double score)=>DB.GetSortedEntryValues(id,score);
    public static IDictionary<string,double> GetSortedEntryMax(string id) {
      var value=DB.GetAllItemsFromSortedSet(id).LastOrDefault();
      return value==null ? new Dictionary<string,double>() : new Dictionary<string,double>{{value,DB.GetItemScoreInSortedSet(id,value)}};
    }
    public static bool RemoveItemFromSortedSet(string id,string value)=>DB.RemoveItemFromSortedSet(id,value);
    public static double GetItemScoreInSortedSet(string id,string value)=>DB.GetItemScoreInSortedSet(id,value);
    public static bool Remove(string key)=>DB.Remove(key);
  }
}
