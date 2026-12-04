using System;
using System.Collections.Generic;
using FastBroker;
using FastContracts;

namespace fast {
  internal class Pinyin {
    private static Dictionary<char, string[]> tones;
    private static Dictionary<char, string[]> otherTones;

    /// <summary>Gets static tone metadata for authorized open dictionary imports.</summary>
    public static Dictionary<char, string[]> cnCharDicTone { get { LoadTones(); return tones; } }
    /// <summary>Gets additional tone metadata for authorized open dictionary imports.</summary>
    public static Dictionary<char, string[]> cnCharDicToneOther { get { LoadTones(); return otherTones; } }
    /// <summary>Gets the word snapshot, or clears it for an explicit import.</summary>
    public static Dictionary<char, Dictionary<int, HashSet<string>>> toneWords {
      get { return Call(PinyinAction.ToneWords).ToneWords; }
      set {
        if (value == null || value.Count != 0) throw new ArgumentException("Only reset is supported", nameof(value));
        Call(PinyinAction.ResetToneWords);
      }
    }
    /// <summary>Gets uncertain pronunciations recorded by Core.</summary>
    public static Dictionary<string, string[]> pinyinMaybeErr { get { return Call(PinyinAction.Diagnostics).MaybeErrors; } }
    /// <summary>Gets uncertainty counts recorded by Core.</summary>
    public static Dictionary<string, int> pinyinCountMaybeErr { get { return Call(PinyinAction.Diagnostics).MaybeErrorCounts; } }

    /// <summary>Loads the static tone metadata once from Core.</summary>
    private static void LoadTones() {
      if (tones != null) return;
      var result = Call(PinyinAction.ToneMetadata);
      tones = result.Tones ?? throw new InvalidOperationException("Missing tone metadata");
      otherTones = result.OtherTones ?? throw new InvalidOperationException("Missing other tone metadata");
    }

    /// <summary>Calls a named Core Pinyin operation.</summary>
    private static PinyinResponse Call(PinyinAction action, string text = null, char character = default(char), int code = 0, bool flag = false) {
      TaskThread.EnsureChineseSearchDictionary();
      return CoreClient.Pinyin(new PinyinRequest { Action = action, Text = text, Character = character, Code = code, Flag = flag });
    }

    /// <summary>Adds an authorized user dictionary word to Core.</summary>
    public static void AddWord(char zh, string word, string pinyin, int startIndex = 0) {
      TaskThread.EnsureChineseSearchDictionary();
      CoreClient.Pinyin(new PinyinRequest { Action = PinyinAction.AddWord, Character = zh, Text = word,
        Pronunciation = pinyin, StartIndex = startIndex });
    }
    /// <summary>Adds a bounded batch of authorized user dictionary words to Core.</summary>
    public static void AddWords(List<PinyinWord> words) {
      TaskThread.EnsureChineseSearchDictionary();
      CoreClient.Pinyin(new PinyinRequest { Action = PinyinAction.AddWords, Words = words.ToArray() });
    }
    /// <summary>Finds a pronunciation index in Core's tone table.</summary>
    public static int GetPinyinIndex(char zh, string pinyin) { return Call(PinyinAction.PinyinIndex, pinyin, zh).Code; }
    /// <summary>Gets an indexed pronunciation from Core.</summary>
    public static string GetPinyin(char zh, int code) { return Call(PinyinAction.PinyinCode, character: zh, code: code).Text; }
    /// <summary>Gets first-letter Pinyin for the whole string.</summary>
    public static string GetInitial(string cnWord) { return Call(PinyinAction.Initial, cnWord).Text; }
    /// <summary>Gets Pinyin for mixed Chinese and other text.</summary>
    public static string getPinyinNotAllZh(string text, bool hasDash = false) { return Call(PinyinAction.NotAllZh, text, flag: hasDash).Text; }
    /// <summary>Gets all candidate pronunciations for the whole word.</summary>
    public static string[][] getPinyinArr(string cnWord, bool hasDash = false) { return Call(PinyinAction.Array, cnWord, flag: hasDash).Matrix; }
    /// <summary>Gets matching word codes from Core's dictionary.</summary>
    public static int[] GetCodes(char zh) { return Call(PinyinAction.Codes, character: zh).Codes; }
    /// <summary>Initializes the packaged Core dictionary.</summary>
    public static void Init() { LoadTones(); }
  }
}
