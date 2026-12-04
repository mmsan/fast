using System;
using System.Collections.Generic;

namespace FastContracts {
  /// <summary>Only the named Pinyin calculations and dictionary maintenance operations cross the Core boundary.</summary>
  public enum PinyinAction {
    Initial = 1, NotAllZh, Array, Indexes, Synonym, AddWord, PinyinIndex, PinyinCode,
    Codes, ToneMetadata, ToneWords, ResetToneWords, Diagnostics, AllMaybe, AllMaybeGC,
    Convert, ConvertRaw, WithTone, AddWords
  }

  /// <summary>One authorized user dictionary entry.</summary>
  public sealed class PinyinWord {
    public char Character { get; set; }
    public string Word { get; set; }
    public string Pronunciation { get; set; }
  }

  /// <summary>Caller-supplied authorized text and pure configuration; no paths or executable work.</summary>
  public sealed class PinyinRequest {
    public PinyinAction Action { get; set; }
    /// <summary>Canonical UI search locale; omitted legacy requests retain Simplified Chinese behavior.</summary>
    public string SearchLocale { get; set; } = "zh-CN";
    public int SearchRuleVersion { get; set; } = SearchLocaleRules.CurrentVersion;
    public string Text { get; set; }
    public string Pronunciation { get; set; }
    public char Character { get; set; }
    public int Code { get; set; }
    public int StartIndex { get; set; }
    public bool Flag { get; set; }
    public bool HasSynonym { get; set; } = true;
    public int PinyinType { get; set; }
    public string[] WordsWithNum { get; set; }
    public PinyinWord[] Words { get; set; }
    public Dictionary<string, List<string>> Synonyms { get; set; }

    /// <summary>Rejects unbounded requests before Core performs Pinyin work.</summary>
    public bool Validate() {
      if (!SearchLocaleRules.IsValid(SearchLocale, SearchRuleVersion) ||
          Action < PinyinAction.Initial || Action > PinyinAction.AddWords ||
          Text != null && Text.Length > 16384 || Pronunciation != null && Pronunciation.Length > 64 ||
          StartIndex < 0 || StartIndex > 16384 ||
          PinyinType < 0 || PinyinType > 2 || WordsWithNum != null && WordsWithNum.Length > 256 ||
          Synonyms != null && Synonyms.Count > 2048 || Words != null && Words.Length > 256) return false;
      if (Words != null) foreach (var entry in Words)
        if (entry == null || string.IsNullOrEmpty(entry.Word) || entry.Word.Length > 256 ||
            string.IsNullOrEmpty(entry.Pronunciation) || entry.Pronunciation.Length > 64) return false;
      if (WordsWithNum != null) foreach (var word in WordsWithNum)
        if (word == null || word.Length > 64) return false;
      if (Synonyms != null) foreach (var pair in Synonyms) {
        if (pair.Key == null || pair.Key.Length > 128 || pair.Value == null || pair.Value.Count > 128) return false;
        foreach (var word in pair.Value) if (word == null || word.Length > 128) return false;
      }
      return true;
    }
  }

  /// <summary>Named Pinyin calculation result or an explicit dictionary snapshot for the open tool.</summary>
  public sealed class PinyinResponse {
    public string Text { get; set; }
    public string[] Values { get; set; }
    public string[][] Matrix { get; set; }
    public int Code { get; set; }
    public int[] Codes { get; set; }
    public Dictionary<char, string[]> Tones { get; set; }
    public Dictionary<char, string[]> OtherTones { get; set; }
    public Dictionary<char, Dictionary<int, HashSet<string>>> ToneWords { get; set; }
    public Dictionary<string, string[]> MaybeErrors { get; set; }
    public Dictionary<string, int> MaybeErrorCounts { get; set; }

    /// <summary>Checks the result shape and sizes for the exact requested operation.</summary>
    public bool Validate(PinyinRequest request) {
      if (request == null || !request.Validate() || Code < 0 || Code > 10000) return false;
      var shape = (Text != null ? 1 : 0) | (Values != null ? 2 : 0) |
        (Matrix != null ? 4 : 0) | (Code != 0 ? 8 : 0) | (Codes != null ? 16 : 0) |
        (Tones != null ? 32 : 0) | (OtherTones != null ? 64 : 0) |
        (ToneWords != null ? 128 : 0) | (MaybeErrors != null ? 256 : 0) |
        (MaybeErrorCounts != null ? 512 : 0);
      if (Text != null && Text.Length > 4 * 1024 * 1024 || Values != null && !ValidValues(Values, 100000) ||
          Matrix != null && (Matrix.Length > 16384 || Array.Exists(Matrix, row => row != null && !ValidValues(row, 64))) ||
          Codes != null && Codes.Length > 1024 ||
          !ValidTones(Tones) || !ValidTones(OtherTones) || !ValidToneWords(ToneWords) ||
          !ValidDiagnostics(MaybeErrors, MaybeErrorCounts)) return false;

      switch (request.Action) {
        case PinyinAction.Initial:
        case PinyinAction.NotAllZh:
        case PinyinAction.PinyinCode:
        case PinyinAction.AllMaybe:
        case PinyinAction.AllMaybeGC:
          return shape == 1;
        case PinyinAction.Indexes:
        case PinyinAction.Convert:
        case PinyinAction.ConvertRaw:
        case PinyinAction.WithTone:
          return shape == 2;
        case PinyinAction.Array:
          return shape == 4 && Matrix.Length == (request.Text ?? "").Length;
        case PinyinAction.Synonym:
          return shape == 3;
        case PinyinAction.AddWord:
        case PinyinAction.AddWords:
        case PinyinAction.ResetToneWords:
          return shape == 0;
        case PinyinAction.PinyinIndex:
          return shape == 0 || shape == 8;
        case PinyinAction.Codes:
          return shape == 16;
        case PinyinAction.ToneMetadata:
          return shape == (32 | 64);
        case PinyinAction.ToneWords:
          return shape == 128;
        case PinyinAction.Diagnostics:
          return shape == (256 | 512);
        default:
          return false;
      }
    }

    /// <summary>Bounds returned candidate strings.</summary>
    private static bool ValidValues(string[] values, int maxCount) {
      if (values == null || values.Length > maxCount) return false;
      foreach (var value in values) if (value == null || value.Length > 65536) return false;
      return true;
    }

    /// <summary>Bounds the static character tables without changing their contents.</summary>
    private static bool ValidTones(Dictionary<char, string[]> tones) {
      if (tones == null) return true;
      if (tones.Count > 10000) return false;
      foreach (var pair in tones) if (!ValidValues(pair.Value, 32)) return false;
      return true;
    }

    /// <summary>Bounds the explicit dictionary export used by the open tool.</summary>
    private static bool ValidToneWords(Dictionary<char, Dictionary<int, HashSet<string>>> words) {
      if (words == null) return true;
      if (words.Count > 10000) return false;
      long total = 0;
      foreach (var pair in words) {
        if (pair.Value == null || pair.Value.Count > 1000) return false;
        foreach (var codes in pair.Value) {
          if (codes.Value == null || codes.Value.Count > 100000) return false;
          total += codes.Value.Count;
          if (total > 500000) return false;
          foreach (var word in codes.Value) if (word == null || word.Length > 256) return false;
        }
      }
      return true;
    }

    /// <summary>Bounds uncertain-pronunciation diagnostics.</summary>
    private static bool ValidDiagnostics(Dictionary<string, string[]> words, Dictionary<string, int> counts) {
      if (words != null && words.Count > 100000 || counts != null && counts.Count > 100000) return false;
      if (words != null) foreach (var pair in words)
        if (pair.Key == null || pair.Key.Length > 16384 || !ValidValues(pair.Value, 16384)) return false;
      if (counts != null) foreach (var pair in counts)
        if (pair.Key == null || pair.Key.Length > 16384 || pair.Value < 0) return false;
      return true;
    }
  }
}
