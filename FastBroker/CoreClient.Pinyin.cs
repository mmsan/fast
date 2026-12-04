using System;
using System.Collections.Generic;
using System.IO;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    private static readonly List<byte[]> pinyinReplay = new List<byte[]>();
    private static int pinyinReplayBytes;
    private static int pinyinCacheRevision;

    /// <summary>Calls one bounded, named Core Pinyin operation.</summary>
    public static PinyinResponse Pinyin(PinyinRequest request) {
      if (request == null || !request.Validate()) throw new ArgumentException("Invalid Pinyin request", nameof(request));
      var mutates = request.Action == PinyinAction.AddWord || request.Action == PinyinAction.AddWords ||
        request.Action == PinyinAction.ResetToneWords;
      if (mutates) lock (OcrGate) return PinyinLocked(request, true);
      return PinyinLocked(request, false);
    }

    /// <summary>Preserves dictionary acknowledgements and replay while mutations share the background index lease.</summary>
    private static PinyinResponse PinyinLocked(PinyinRequest request, bool mutates) {
      lock (Gate) {
        var payload = mutates ? ContractJson.Encode(request) : null;
        var wireRequest = mutates ? ContractJson.Decode<PinyinRequest>(payload) : request;
        var previousBytes = request.Action == PinyinAction.ResetToneWords ? 0 : pinyinReplayBytes;
        if (mutates && payload.Length > 32 * 1024 * 1024 - previousBytes)
          throw new InvalidDataException("Pinyin replay journal is full.");
        var response = Call<PinyinRequest, PinyinResponse>(ProtocolOperation.Pinyin, wireRequest);
        if (response == null || !response.Validate(wireRequest)) {
          if (mutates) {
            session?.Dispose();
            if (session != null && !session.ScratchCleaned) cleanupFailed = true;
            session = null;
          }
          throw new InvalidDataException("Invalid Pinyin result");
        }
        if (mutates) {
          if (request.Action == PinyinAction.ResetToneWords) {
            pinyinReplay.Clear();
            pinyinReplayBytes = 0;
          }
          System.Threading.Interlocked.Increment(ref pinyinCacheRevision);
          pinyinReplay.Add(payload);
          pinyinReplayBytes += payload.Length;
        }
        return response;
      }
    }

    /// <summary>Replays only successful original dictionary mutations into a new Core session.</summary>
    private static void ReplayPinyinMutations() {
      foreach (var payload in pinyinReplay) {
        var request = ContractJson.Decode<PinyinRequest>(payload);
        var reply = session.Call(ProtocolOperation.Pinyin, payload, 5000);
        var response = ContractJson.Decode<PinyinResponse>(reply);
        if (response == null || !response.Validate(request))
          throw new InvalidDataException("Invalid Core Pinyin replay result.");
      }
    }

    /// <summary>Discards authorized dictionary recovery data at normal broker shutdown.</summary>
    private static void ClearPinyinReplay() {
      System.Threading.Interlocked.Increment(ref pinyinCacheRevision);
      pinyinReplay.Clear();
      pinyinReplayBytes = 0;
    }
  }
}
