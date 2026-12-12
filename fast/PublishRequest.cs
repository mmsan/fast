using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using ServiceStack.Common;
using ServiceStack.Text;

namespace fast {
  [Serializable]
  public class PublishRequest {
    // public static Dictionary<long, PublishRequest> tasks = new Dictionary<long, PublishRequest>();
    public static ConcurrentDictionary<long, PublishRequest> tasks = new();

    // public static void of(string type, string dataStr=null, Action<Dictionary<string, object>> callback = null) {
    //   var max = 100000;
    //   if(i>max) {
    //     i = 1;
    //   }
    //   PublishRequest r = new PublishRequest {
    //     callback_ = callback,
    //     Id = i++,
    //     Type = type,
    //     Data = dataStr
    //   };
    //   GrpcMessageBus.Publish(Channels.RequestCommon, new Dictionary<string, object> {
    //     ["id"] = r.Id,
    //     ["type"] = r.Type,
    //     ["data"] = r.Data
    //   }.ToJson());
    //   tasks[r.Id] = r;
    //
    //  
    //
    //   // 清理
    //   F.Debounce(() => {
    //     List<long> list = new List<long>();
    //
    //     foreach (var e in tasks) {
    //       if (DateTime.Now.Subtract(e.Value.updateTime).TotalMilliseconds > 180_000) {
    //         list.Add(e.Value.Id);
    //       }
    //     }
    //
    //     foreach (var id in list) {
    //       tasks.Remove(id);
    //     }
    //   });
    // }

    public static bool of(string type, string dataStr = null, Action<Dictionary<string, object>> callback = null, long autoDotToken = 0)
    {
      long id = Interlocked.Increment(ref i);
      // Do not recycle IDs while delayed runtime responses may still exist.

      var r = new PublishRequest
      {
        callback_ = callback,
        Id = id,
        Type = type,
        Data = dataStr,
        AutoDotToken = autoDotToken
      };

      tasks[r.Id] = r;
      var isPublished = GrpcMessageBus.Publish(Channels.RequestCommon, new Dictionary<string, object>
      {
        ["id"] = r.Id,
        ["type"] = r.Type,
        ["data"] = r.Data,
        ["inputTimingId"] = InputTiming.Capture()?.Id,
        ["autoDotToken"] = autoDotToken.ToString()
      }.ToJson(), backgroundRequest: type == "isLiveJs") > 0;

      F.Debounce(CleanTasks, 10000); // 每10秒防抖触发清理
      return isPublished;
    }

    public long AutoDotToken { get; private set; }

    public static bool TakeCompletion(long id, string type, long token, out PublishRequest request) {
      request = null;
      if (token <= 0 || !tasks.TryGetValue(id, out var current) || current.Type != type || current.AutoDotToken != token)
        return false;
      if (!((ICollection<KeyValuePair<long, PublishRequest>>)tasks).Remove(new KeyValuePair<long, PublishRequest>(id, current)))
        return false;
      request = current;
      return true;
    }

    public static long RegisterCompletion(long token, Action<Dictionary<string, object>> callback) {
      long id = Interlocked.Increment(ref i);
      var request = new PublishRequest { Id = id, Type = "autoDotCompletion", AutoDotToken = token, callback_ = callback };
      tasks[id] = request;
      System.Threading.Tasks.Task.Delay(60000).ContinueWith(_ => {
        if (((ICollection<KeyValuePair<long, PublishRequest>>)tasks).Remove(new KeyValuePair<long, PublishRequest>(id, request)))
          callback(new Dictionary<string, object> { ["success"] = false });
      });
      return id;
    }

    static void CleanTasks()
    {
      var now = DateTime.Now;
      foreach (var kv in tasks.ToArray())
      {
        if ((now - kv.Value.updateTime).TotalMilliseconds > 180000)
          tasks.TryRemove(kv.Key, out _);
      }
    }

    private PublishRequest() {
    }

    static long i = 1;
    public long Id { get; private set; }

    public string Type { get; private set; }
    public string Data { get; private set; }
    public DateTime updateTime = DateTime.Now;
    Action<Dictionary<string, object>> callback_;

    public Action<Dictionary<string, object>> callback {
      get => callback_;
      private set => callback_ = value;
    }
  }
}
