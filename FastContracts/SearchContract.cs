using System;
using System.Collections.Generic;

namespace FastContracts
{
    /// <summary>Versioned allowlist for pure search metadata, not operating-system culture or execution.</summary>
    public static class SearchLocaleRules
    {
        public const int CurrentVersion = 1;

        /// <summary>Missing locale keeps the legacy protocol default; unknown values fail closed.</summary>
        public static bool IsValid(string locale, int version)
        {
            return version == CurrentVersion && (locale == null || locale == "zh-CN" ||
                locale == "en" || locale == "zh-TW" || locale == "ja" || locale == "es" ||
                locale == "de" || locale == "fr" || locale == "ko");
        }
    }

    // Values match the existing public CmdWhatEnum; command execution remains in the broker.
    public enum SearchCommandKind
    {
        Default, Clipboard, Focus, Shortcut, Tool, ToWindow, TopPathCmd,
        Python, Js, Bat, Note, Notes, Link, In, Copy, Clip, PathCmd,
        Input, ShowMsgBox, StatusBarTool, HotkeyToJs
    }

    /// <summary>Only search metadata crosses to Core; Token is an opaque broker catalog index.</summary>
    public class SearchCommand
    {
        public int Token { get; set; }
        /// <summary>Canonical UI search locale; omitted legacy requests retain Simplified Chinese behavior.</summary>
        public string SearchLocale { get; set; } = "zh-CN";
        public int SearchRuleVersion { get; set; } = SearchLocaleRules.CurrentVersion;
        /// <summary>Caller-owned alternate names used only to build indexes, never for display or execution.</summary>
        public string[] SearchAliases { get; set; }
        public int Id { get; set; }
        public string Name { get; set; }
        public string NameLower { get; set; }
        public string NameOrigin { get; set; }
        public string NameNonHide { get; set; }
        public string Name1 { get; set; }
        public string ChildName { get; set; }
        public string ChildName1 { get; set; }
        public string[] Words { get; set; }
        public string[] Indexes { get; set; }
        public short Priority { get; set; }
        public bool isOneZhWord { get; set; }
        public bool IsUseForLastWindow { get; set; }
        public SearchCommandKind WhatEnum { get; set; }
        public string Lang { get; set; }
        public List<string> KeysWithoutProp { get; set; }
        public List<string> MustWords { get; set; }
        public HashSet<string> KeywordsMatch { get; set; }
        public string argRegexp { get; set; }
        public string argRegexpNot { get; set; }
        public string argRegexpMust { get; set; }
        public string argRegexpMustNot { get; set; }
        public bool? ArgRegexpMatch { get; set; }
        public bool? ArgRegexpNotMatch { get; set; }
        public bool? ArgRegexpMustMatch { get; set; }
        public bool? ArgRegexpMustNotMatch { get; set; }
        public bool HasTitleRule { get; set; }
        public bool HasContextRule { get; set; }
        public bool canArgs { get; set; }
        public bool hasSearchArg { get; set; }
        public ushort addIndex { get; set; }
        public string TipSearch { get; set; }
        public string TipSearchInfo { get; set; }
        public bool IsRegexpChild { get; set; }
    }

    /// <summary>One bounded query and either a complete command catalog or its revisioned changes.</summary>
    public sealed class SearchRequest
    {
        public LicenseContext License { get; set; }
        /// <summary>Opts this request into fixed numeric performance diagnostics without changing search behavior.</summary>
        public bool MeasureTimings { get; set; }
        /// <summary>Canonical UI search locale; omitted legacy requests retain Simplified Chinese behavior.</summary>
        public string SearchLocale { get; set; } = "zh-CN";
        public int SearchRuleVersion { get; set; } = SearchLocaleRules.CurrentVersion;
        public string Query { get; set; }
        public string Mode { get; set; }
        public bool OnlyIntersect { get; set; }
        public bool OpenByAltF13 { get; set; }
        public int MaxResult { get; set; }
        public bool HasSearchArg { get; set; }
        public string OkIcon { get; set; }
        public List<SearchCommand> Commands { get; set; }
        public Dictionary<string, string[]> KeyIndexes { get; set; }
        /// <summary>Positive current revision for a cached catalog; zero keeps legacy stateless behavior.</summary>
        public long CatalogRevision { get; set; }
        /// <summary>Required current base revision when applying a catalog delta.</summary>
        public long BaseCatalogRevision { get; set; }
        /// <summary>Tokens removed by a delta; null is equivalent to an empty list.</summary>
        public int[] RemovedTokens { get; set; }
        /// <summary>Applies Commands and RemovedTokens as changes to the session catalog.</summary>
        public bool IsCatalogDelta { get; set; }
    }

    /// <summary>Ordered opaque tokens plus mutable search tips for the broker-owned commands.</summary>
    public sealed class SearchResponse
    {
        public LicenseSessionResponse License { get; set; }
        public List<SearchResult> Results { get; set; }
    }

    public sealed class SearchResult
    {
        public int Token { get; set; }
        public string TipSearch { get; set; }
        public string TipSearchInfo { get; set; }
        public string[] KeywordsMatch { get; set; }
    }
}
