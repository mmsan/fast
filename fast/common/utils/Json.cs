using System;
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;

namespace fast.utils {
  public static class Json {
    /// <summary>
    /// 将对象序列化为JSON格式
    /// </summary>
    /// <param name="obj"></param>
    /// <returns>json字符串</returns>
    public static string ToJson(object obj) {
      var json = JsonConvert.SerializeObject(obj);
      return json;
    }


    /// <summary>
    /// 解析JSON字符串生成对象实体
    /// </summary>
    /// <typeparam name="T">对象类型</typeparam>
    /// <param name="json">json</param>
    /// <returns>对象实体</returns>
    public static T ToObject<T>(string json) where T : class {
      var serializer = new JsonSerializer();
      var sr = new StringReader(json);
      try {
        var o = serializer.Deserialize(new JsonTextReader(sr), typeof(T));
        T t = o as T;
        return t;
      } catch (Exception) {
        
      }
      return null; 
    }

    public static Dictionary<string, object> ToDict(string json) {
      var dictionary = ToObject<Dictionary<string, object>>(json);
      if(dictionary==null) {
        return new Dictionary<string, object>(); 
      }
      return dictionary;
    }

    /// <summary>
    /// 解析JSON数组生成对象实体集合
    /// </summary>
    /// <typeparam name="T">对象类型</typeparam>
    /// <param name="json">json数组字符串</param>
    /// <returns>对象实体集合</returns>
    public static List<T> ToList<T>(string json) where T : class {
      var serializer = new JsonSerializer();
      var sr = new StringReader(json);
      var o = serializer.Deserialize(new JsonTextReader(sr), typeof(List<T>));
      var list = o as List<T>;
      return list;
    }

    /// <summary>
    /// 反序列化JSON到给定的匿名对象.
    /// </summary>
    /// <typeparam name="T">匿名对象类型</typeparam>
    /// <param name="json">json字符串</param>
    /// <param name="anonymousTypeObject">匿名对象</param>
    /// <returns>匿名对象</returns>
    public static T DeserializeAnonymousType<T>(string json, T anonymousTypeObject) {
      var t = JsonConvert.DeserializeAnonymousType(json, anonymousTypeObject);
      return t;
    }
  }

  public class BeanBase {
    public string BeanTypeName;

    public BeanBase() {
      BeanTypeName = this.GetType().Name;
    }
  }
}
