using System;
using System.Collections.Generic;
using System.Linq;

namespace FastContracts {
  /// <summary>Bounded command metadata owned by Core; no execution binding or path is included.</summary>
  public sealed class CommandState : SearchCommand {
    public List<string>[] Keys { get; set; } = new List<string>[30];
    public string NameSimple { get; set; }
    public string Tip { get; set; }
    public string Tips { get; set; }
    public string Doc { get; set; }
    public string IcoString { get; set; }

    /// <summary>Checks the complete metadata shape before storage or after retrieval.</summary>
    public bool IsValid() {
      if (!SearchLocaleRules.IsValid(SearchLocale, SearchRuleVersion) ||
          SearchAliases != null && (SearchAliases.Length > 16 ||
            SearchAliases.Any(value => value == null || value.Length > 8192)) ||
          Token < 0 || Keys == null || Keys.Length != 30 ||
          !ValidText(Name, 8192) || !ValidText(NameLower, 8192) ||
          !ValidText(NameOrigin, 8192) || !ValidText(NameNonHide, 8192) ||
          !ValidText(Name1, 8192) || !ValidText(NameSimple, 8192) ||
          !ValidText(ChildName, 8192) || !ValidText(ChildName1, 8192) ||
          !ValidText(Tip, 1024 * 1024) || !ValidText(Tips, 1024 * 1024) ||
          !ValidText(Doc, 1024 * 1024) || !ValidText(IcoString, 1024 * 1024) ||
          !ValidText(TipSearch, 1024 * 1024) || !ValidText(TipSearchInfo, 1024 * 1024) ||
          !ValidText(Lang, 8192) || !ValidText(argRegexp, 8192) ||
          !ValidText(argRegexpNot, 8192) || !ValidText(argRegexpMust, 8192) ||
          !ValidText(argRegexpMustNot, 8192) ||
          !ValidItems(Words) || !ValidItems(Indexes) ||
          !ValidItems(KeysWithoutProp) || !ValidItems(MustWords) || !ValidItems(KeywordsMatch)) return false;
      return Keys.All(ValidItems);
    }

    /// <summary>Bounds one optional metadata string.</summary>
    private static bool ValidText(string value, int limit) {
      return value == null || value.Length <= limit;
    }

    /// <summary>Bounds an optional collection and each entry.</summary>
    private static bool ValidItems(IEnumerable<string> items) {
      if (items == null) return true;
      int count = 0;
      foreach (var item in items) if (++count > 4096 || item == null || item.Length > 8192) return false;
      return true;
    }
  }

  /// <summary>Caller-supplied argument match facts for one registered command.</summary>
  public sealed class CommandArgumentFact {
    public int Token { get; set; }
    public bool? ArgRegexpMatch { get; set; }
    public bool? ArgRegexpNotMatch { get; set; }
    public bool? ArgRegexpMustMatch { get; set; }
    public bool? ArgRegexpMustNotMatch { get; set; }
  }

  /// <summary>One bounded catalog mutation or token-only search request.</summary>
  public sealed class CommandCatalogRequest {
    public string Operation { get; set; }
    public string PreparedId { get; set; }
    public CommandState State { get; set; }
    public CommandState[] Batch { get; set; }
    public int Token { get; set; }
    public int CatalogId { get; set; }
    public int[] Members { get; set; }
    public SearchRequest Search { get; set; }
    public CommandArgumentFact[] Arguments { get; set; }
    public SearchResult[] AcceptedResults { get; set; }
    public PinyinRequest IndexConfiguration { get; set; }
    public bool ClearResults { get; set; }
    public string[] ChildNameKeys { get; set; }
    public string ChildNameCulture { get; set; }
  }

  /// <summary>Core's bounded response to a catalog operation.</summary>
  public sealed class CommandCatalogResponse {
    public CommandState State { get; set; }
    public CommandState[] States { get; set; }
    public SearchResponse Search { get; set; }
    public bool Applied { get; set; }
    public string PreparedId { get; set; }
    public int PreparedCatalogVersion { get; set; }
    public int[] ChildNameTokens { get; set; }
  }
}
