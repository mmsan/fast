using System;
using System.Collections.Generic;
using FastBroker;
using FastContracts;

namespace fast {
  public static class PinyinConvert {
    /// <summary>Gets the full search index set using caller-supplied synonym configuration.</summary>
    public static HashSet<string> GetIndexes(string input, bool isSep = true, bool hasSynonym = true,
        string searchLocale = null) {
      var locale = searchLocale ?? Settings.Locale;
      if (locale == "zh-CN" || locale == "zh-TW") TaskThread.EnsureChineseSearchDictionary();
      var result = CoreClient.Pinyin(new PinyinRequest {
        Action = PinyinAction.Indexes, Text = input, Flag = isSep, HasSynonym = hasSynonym,
        SearchLocale = locale, SearchRuleVersion = SearchLocaleRules.CurrentVersion,
        WordsWithNum = new List<string>(F.WordsWithNum).ToArray(), Synonyms = F.synonym
      });
      return new HashSet<string>(result.Values ?? new string[0]);
    }

    /// <summary>Expands synonyms and updates the caller's normalized input.</summary>
    public static string[] handleSynonym(ref string input, bool hasSynonym = true) {
      var result = CoreClient.Pinyin(new PinyinRequest {
        Action = PinyinAction.Synonym, Text = input, HasSynonym = hasSynonym, Synonyms = F.synonym,
        SearchLocale = Settings.Locale, SearchRuleVersion = SearchLocaleRules.CurrentVersion
      });
      input = result.Text;
      return result.Values;
    }

    /// <summary>Gets possible Pinyin pronunciations with tone for one character.</summary>
    public static HashSet<string> GetPinYinWithTone(char inputChar) {
      return new HashSet<string>(CoreClient.Pinyin(new PinyinRequest {
        Action = PinyinAction.WithTone, Character = inputChar
      }).Values ?? new string[0]);
    }

    /// <summary>Gets all possible Pinyin with Jieba segmentation.</summary>
    public static string GetAllMaybePinyinGC(string input) {
      return CoreClient.Pinyin(new PinyinRequest { Action = PinyinAction.AllMaybeGC, Text = input }).Text;
    }

    /// <summary>Gets the cached Pinyin sequence for the complete input.</summary>
    public static LinkedList<string> GetPinyin(string input, PinyinType pinyinType = PinyinType.All) {
      return new LinkedList<string>(CoreClient.Pinyin(new PinyinRequest {
        Action = PinyinAction.Convert, Text = input, PinyinType = (int)pinyinType
      }).Values ?? new string[0]);
    }

    /// <summary>Gets the uncached Pinyin sequence for the complete input.</summary>
    public static LinkedList<string> GetPinyin_(string input, PinyinType pinyinType = PinyinType.All) {
      return new LinkedList<string>(CoreClient.Pinyin(new PinyinRequest {
        Action = PinyinAction.ConvertRaw, Text = input, PinyinType = (int)pinyinType
      }).Values ?? new string[0]);
    }

    /// <summary>Gets all possible Pinyin strings for the input.</summary>
    public static string GetAllMaybePinyin(string input) {
      return CoreClient.Pinyin(new PinyinRequest { Action = PinyinAction.AllMaybe, Text = input }).Text;
    }
  }

  public enum PinyinType { Abbr, Full, All }
}
