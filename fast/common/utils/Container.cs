using System;
using System.Collections.Generic;

namespace fast.common.utils
{
  public static class Container
  {
    /// <summary>
    /// 根据cpu数量 → list:dic
    /// 并行后处理的值可以放各自的dic中
    /// </summary>
    /// <param name="sourceList"></param>
    /// <returns></returns>
    public static Dictionary<List<T>, Dictionary<T, TValue>> cutListWithCpus<T, TValue>(List<T> sourceList)
    {
      if (sourceList == null) return null;

      var tempList = new List<List<T>>();
      var countCpus = Environment.ProcessorCount;
      Dictionary<List<T>, Dictionary<T, TValue>> resultList = new Dictionary<List<T>, Dictionary<T, TValue>>(countCpus);
      for (int i = 0; i < countCpus; i++)
      {
        var ls = new List<T>();
        tempList.Add(ls);
        resultList[ls] = new Dictionary<T, TValue>();
      }

      for (var i = 0; i < sourceList.Count; i++)
      {
        tempList[i % countCpus].Add(sourceList[i]);
      }
      return resultList;
    }
  }
}