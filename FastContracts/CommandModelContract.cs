using System;
using System.Collections.Generic;
using System.Linq;

namespace FastContracts {
  public enum CommandModelOperation { ParseName, SimpleName, MatchHas, NormalizeName }

  /// <summary>Pure command-name and indexed-key processing requested by the open command owner.</summary>
  public sealed class CommandModelRequest {
    public CommandModelOperation Operation { get; set; }
    /// <summary>Canonical UI search locale; omitted legacy requests retain Simplified Chinese behavior.</summary>
    public string SearchLocale { get; set; } = "zh-CN";
    public int SearchRuleVersion { get; set; } = SearchLocaleRules.CurrentVersion;
    public string Name { get; set; }
    public int Kind { get; set; }
    public string Types { get; set; }
    public string[] WordsWithNum { get; set; }
    public string[] RegexpNames { get; set; }
    public Dictionary<string, List<string>> Synonyms { get; set; }
    public string[] ExistingMustWords { get; set; }
    public string[] ExistingKeysWithoutProp { get; set; }
    public string[][] ExistingKeys { get; set; }
    public bool ExistingIsOneZhWord { get; set; }
    public bool CanEndSpace { get; set; }
    public bool CanEndDoubleSpace { get; set; }
    public string Search { get; set; }
    public string CurrentInput { get; set; }
    public string NameLower { get; set; }
    public string[] ExistingHas { get; set; }
    public string[] KeysNoIndex { get; set; }

    /// <summary>Rejects oversized metadata before parsing or allocating result arrays.</summary>
    public bool IsValid() {
      if (!SearchLocaleRules.IsValid(SearchLocale, SearchRuleVersion) ||
          Operation < CommandModelOperation.ParseName || Operation > CommandModelOperation.NormalizeName ||
          Name == null || Name.Length > 8192 || Kind < 0 || Kind > 255) return false;
      if (Operation == CommandModelOperation.NormalizeName) return true;
      if (WordsWithNum == null || WordsWithNum.Length > 4096 ||
          WordsWithNum.Any(value => value == null || value.Length > 256)) return false;
      if (Operation == CommandModelOperation.SimpleName)
        return Types != null && Types.Length <= 4096;
      if (Synonyms == null || Synonyms.Count > 4096 ||
          Synonyms.Any(pair => pair.Key == null || pair.Key.Length > 256 ||
            pair.Value == null || pair.Value.Count > 256 ||
            pair.Value.Any(value => value == null || value.Length > 256))) return false;
      if (ExistingKeys == null || ExistingKeys.Length != 30 ||
          ExistingKeys.Any(items => items != null && (items.Length > 4096 ||
            items.Any(value => value == null || value.Length > 256)))) return false;
      if (Operation == CommandModelOperation.MatchHas)
        return (Search == null || Search.Length <= 8192) && CurrentInput != null &&
          CurrentInput.Length <= 8192 && NameLower != null && NameLower.Length <= 8192 &&
          ExistingHas != null && ExistingHas.Length == 30 &&
          ExistingHas.All(value => value == null || value.Length <= 256) &&
          (KeysNoIndex == null || KeysNoIndex.Length <= 4096 &&
            KeysNoIndex.All(value => value != null && value.Length <= 256));
      return (Types == null || Types.Length <= 4096) && RegexpNames != null &&
        RegexpNames.Length <= 4096 && RegexpNames.All(value => value != null && value.Length <= 256) &&
        (ExistingMustWords == null || ExistingMustWords.Length <= 4096 &&
          ExistingMustWords.All(value => value != null && value.Length <= 256)) &&
        (ExistingKeysWithoutProp == null || ExistingKeysWithoutProp.Length <= 4096 &&
          ExistingKeysWithoutProp.All(value => value != null && value.Length <= 256));
    }
  }

  /// <summary>Parsed search and display metadata; it contains no command executor or path.</summary>
  public sealed class CommandModelResponse {
    public string NormalizedName { get; set; }
    public string SimpleName { get; set; }
    public string Name { get; set; }
    public string NameOrigin { get; set; }
    public string NameLower { get; set; }
    public string NameNonHide { get; set; }
    public string ChildName { get; set; }
    public string ChildName1 { get; set; }
    public string Name1 { get; set; }
    public bool IsOneZhWord { get; set; }
    public string[] Words { get; set; }
    public string[] KeysWithoutProp { get; set; }
    public string[] MustWords { get; set; }
    public string[][] Keys { get; set; }
    public short Priority { get; set; }
    public string WordsMatch { get; set; }
    public string[] Has { get; set; }
    public int[] HasIndex { get; set; }
    public Dictionary<string, int> IndexMatchBySearch { get; set; }
    public string[] KeysNoIndex { get; set; }

    /// <summary>Checks that Core returned bounded parsing metadata only.</summary>
    public bool IsValid() {
      return Name != null && Name.Length <= 16384 &&
        NameOrigin != null && NameOrigin.Length <= 8192 &&
        NameLower != null && NameLower.Length <= 16384 &&
        NameNonHide != null && NameNonHide.Length <= 16384 &&
        ChildName != null && ChildName.Length <= 8192 &&
        ChildName1 != null && ChildName1.Length <= 8192 &&
        Name1 != null && Name1.Length <= 8192 && Words != null && Words.Length <= 4096 &&
        (MustWords == null || MustWords.Length <= 4096) && Keys != null && Keys.Length == 30 &&
        Words.All(value => value != null && value.Length <= 256) &&
        (MustWords == null || MustWords.All(value => value != null && value.Length <= 256)) &&
        (KeysWithoutProp == null || KeysWithoutProp.Length <= 4096 &&
          KeysWithoutProp.All(value => value != null && value.Length <= 256)) &&
        Keys.All(items => items == null || items.Length <= 4096 &&
          items.All(value => value != null && value.Length <= 256));
    }

    /// <summary>Checks the display-only name returned for one caller-owned command.</summary>
    public bool IsSimpleNameValid() {
      return SimpleName != null && SimpleName.Length <= 16384;
    }

    /// <summary>Checks a bounded normalized command name.</summary>
    public bool IsNormalizedNameValid() {
      return NormalizedName != null && NormalizedName.Length <= 16384;
    }

    /// <summary>Checks bounded indexed-key matching data before applying it to a command.</summary>
    public bool IsMatchValid() {
      return WordsMatch != null && WordsMatch.Length <= 8192 && Has != null && Has.Length == 30 &&
        HasIndex != null && HasIndex.Length == 30 && HasIndex.All(index => index >= -1 && index <= 8192) &&
        Has.All(value => value == null || value.Length <= 256) &&
        IndexMatchBySearch != null && IndexMatchBySearch.Count <= 4096 &&
        IndexMatchBySearch.All(pair => pair.Key != null && pair.Key.Length <= 256 &&
          pair.Value >= 0 && pair.Value < 30) &&
        (KeysNoIndex == null || KeysNoIndex.Length <= 4096 &&
          KeysNoIndex.All(value => value != null && value.Length <= 256));
    }
  }
}
