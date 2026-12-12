using System;
using System.IO;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Linq;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    /// <summary>Parses caller-owned command names into bounded search metadata.</summary>
    public static CommandModelResponse ParseCommandName(CommandModelRequest request) {
      if (request == null || !request.IsValid())
        throw new ArgumentException("Invalid command model request.", nameof(request));
      lock (Gate) {
        var cache = nameParseCache;
        var key = cache?.Key(request);
        var response = cache?.Read(request, key);
        if (response != null) return response;
        response = Call<CommandModelRequest, CommandModelResponse>(ProtocolOperation.CommandModel, request);
        ValidateParsedName(request, response);
        cache?.Write(key, response);
        return response;
      }
    }

    /// <summary>Binds live and cached display names, child selectors and keys to the original request.</summary>
    private static void ValidateParsedName(CommandModelRequest request, CommandModelResponse response) {
      if (response == null || !response.IsValid())
        throw new InvalidDataException("Invalid Core command model result.");
      var start = request.Name.IndexOf('[');
      var end = request.Name.IndexOf(']');
      if (start >= 0 && end >= 0 && end <= start)
        throw new InvalidDataException("Invalid command child source.");
      var child = start < 0 || end < 0 ? "" : request.Name.Substring(start + 1, end - start - 1).Trim().ToLower();
      if (response.NameOrigin != request.Name || response.Name != SourceNameForProof(request) || response.ChildName != child)
        throw new InvalidDataException("Core command name is not source-bound.");
      var sourceKeys = SourceKeys(request);
      for (var i = 0; i < response.Keys.Length; i++) {
        var originals = request.ExistingKeys[i];
        if (response.Keys[i] != null && response.Keys[i].Any(key =>
            !(originals?.Contains(key, StringComparer.Ordinal) ?? false) &&
            !sourceKeys[i].Contains(key)))
          throw new InvalidDataException("Core parsed key is not source-bound.");
      }
    }

    /// <summary>Allows only the existing source-derived auto-hidden suffix, never a Core-authored name.</summary>
    private static string SourceNameForProof(CommandModelRequest request) {
      var source = request.Name;
      if (request.Kind == (int)SearchCommandKind.Js || request.Kind == (int)SearchCommandKind.Python ||
          request.Kind == (int)SearchCommandKind.PathCmd || request.Kind == (int)SearchCommandKind.Note ||
          request.Kind == (int)SearchCommandKind.Notes || request.Kind == (int)SearchCommandKind.Link) {
        if (source.Length > 2 && source.Length < 10 && Regex.IsMatch(source, @"^[A-Za-z0-9]+$")) {
          for (var length = 3; length < request.Name.Length; length++)
            source += " ." + request.Name.Substring(0, length);
        }
      }
      return source;
    }

    /// <summary>Reconstructs every indexed key permitted by the caller's original name grammar.</summary>
    private static HashSet<string>[] SourceKeys(CommandModelRequest request) {
      var choices = Enumerable.Range(0, 30).Select(_ => new HashSet<string>(StringComparer.Ordinal)).ToArray();
      var source = ExpandNameForSourceProof(SourceNameForProof(request));
      ExpandSynonymsForSourceProof(ref source, true, request.Synonyms);
      var wordsWithNum = new HashSet<string>(request.WordsWithNum);
      foreach (Match match in Regex.Matches(source,
          @"(?<key>([a-zA-Z]{2,}|[\u4E00-\u9FA5]+))(?<index>\d{1,2})\b")) {
        var index = Convert.ToInt32(match.Groups["index"].Value);
        var key = match.Groups["key"].Value;
        if (index < choices.Length && !wordsWithNum.Contains(key + index) &&
            (!request.Name.Contains(request.Types ?? "") || !(request.Types ?? "").Contains(key)))
          choices[index].Add(key);
      }
      return choices;
    }

    /// <summary>Expands grouped names exactly as the command parser does before indexing.</summary>
    private static string ExpandNameForSourceProof(string name) {
      if (name.Contains('(') && Regex.IsMatch(name, @"[\/|]")) {
        var regex = new Regex(@"(\((?<arr1>.*?)\)\((?<arr2>.*?)\)|(?<prefix>[\u4e00-\u9fa5]+)\((?<children>.*?)\)|\((?<children2>.*?)\)(?<suffix>[\u4e00-\u9fa5]+))");
        var match = regex.Match(name);
        while (match.Success) {
          var ss = new List<string>();
          var arr1 = match.Groups["arr1"].Value;
          if (!string.IsNullOrEmpty(arr1)) {
            foreach (var s1 in Regex.Split(arr1, @"[\/|]")) {
              var hasIndex1 = Regex.IsMatch(s1, @"([a-zA-Z]{2,}|[\u4E00-\u9FA5]+)\d{1,2}$");
              var i1 = "";
              var ss1 = s1;
              if (hasIndex1) {
                i1 = Regex.Matches(s1, @"\d+$")[0].Value;
                ss1 = Regex.Replace(s1, @"\d+$", "");
              }
              foreach (var s2 in Regex.Split(match.Groups["arr2"].Value, @"[\/|]")) {
                var hasIndex2 = Regex.IsMatch(s2, @"([a-zA-Z]{2,}|[\u4E00-\u9FA5]+)\d{1,2}$");
                var i2 = "";
                var ss2 = s2;
                if (hasIndex2) {
                  i2 = Regex.Matches(s2, @"\d+$")[0].Value;
                  ss2 = Regex.Replace(s2, @"\d+$", "");
                }
                if (hasIndex1 && hasIndex2) {
                  ss.Add(ss1 + "-" + ss2 + i1);
                  ss.Add(ss1 + "-" + ss2 + i2);
                } else if (hasIndex1) ss.Add(ss1 + "-" + s2 + i1);
                else if (hasIndex2) ss.Add(s1 + "-" + ss2 + i2);
                else ss.Add(s1 + "-" + s2);
              }
            }
          } else {
            var children = match.Groups["children"].Value;
            if (string.IsNullOrEmpty(children)) {
              children = match.Groups["children2"].Value;
              var suffix = match.Groups["suffix"].Value;
              foreach (var s in Regex.Split(children, @"[\/|]")) {
                var hasIndex1 = Regex.IsMatch(s, @"([a-zA-Z]{2,}|[\u4E00-\u9FA5]+)\d{1,2}$");
                var i1 = "";
                var ss1 = s;
                if (hasIndex1) {
                  i1 = Regex.Matches(s, @"\d+$")[0].Value;
                  ss1 = Regex.Replace(s, @"\d+$", "");
                }
                if (hasIndex1) ss.Add(ss1 + "-" + suffix + i1);
                else ss.Add(s + "-" + suffix);
              }
            } else {
              var prefix = match.Groups["prefix"].Value;
              foreach (var s in Regex.Split(children, @"[\/|]")) ss.Add(prefix + "-" + s);
            }
          }
          name = ReplaceFirst(name, match.Groups["0"].Value, string.Join(" ", ss));
          match = match.NextMatch();
        }
      }
      if (name.Contains("-")) {
        var regex = new Regex(@"[\u4e00-\u9fa5]+\-[\*\(]?[\u4e00-\u9fa5]+\)?");
        var match = regex.Match(name);
        while (match.Success) {
          var value = match.Groups[0].Value;
          var withoutStar = Regex.Replace(value, @"\*", "");
          name = ReplaceFirst(name, value, withoutStar.Replace("-", "") + " " + withoutStar.Replace("-", " "));
          match = match.NextMatch();
        }
      }
      return name;
    }

    /// <summary>Replaces the first source fragment in a grouped name.</summary>
    private static string ReplaceFirst(string source, string oldValue, string newValue) {
      var index = source.IndexOf(oldValue, StringComparison.Ordinal);
      return index < 0 ? source : source.Substring(0, index) + newValue + source.Substring(index + oldValue.Length);
    }

    /// <summary>Expands synonym alternatives exactly as the command parser does before indexing.</summary>
    private static string[] ExpandSynonymsForSourceProof(ref string input, bool hasSynonym = true,
      Dictionary<string, List<string>> synonyms = null) {
      var ms = Regex.Split(input, @"\s+");
      HashSet<string> wordsSynnonym = null;
      var inputLower = input.ToLower();
      // 同义词
      bool has = false;
      if (hasSynonym && synonyms != null) {
        foreach (var key in synonyms.Keys) {
          if (input.Contains(key)) {
            if (wordsSynnonym == null) wordsSynnonym = new HashSet<string>();
            // 有手动匹配
            bool isManual = false;
            int n = 0;
            foreach (var k in synonyms[key]) {
              if (inputLower.Contains(k)) {
                n++;
              }

              if (n > 1) {
                isManual = true;
                break;
              }
            }


            if (!isManual) {
              foreach (var s in ms) {
                if (s.Contains(key)) {
                  foreach (var other in synonyms[key]) {
                    if (other == key) continue;
                    has = true;
                    wordsSynnonym.Add(s);
                    wordsSynnonym.Add(s.Replace(key, other));
                  }
                } else {
                  wordsSynnonym.Add(s);
                }
              }
            }
          }
        }

        if (has) {
          ms = wordsSynnonym.ToArray();
          input = string.Join(" ", ms);
        }
      }

      return ms;
    }

    /// <summary>Gets one display-only name from the closed command model.</summary>
    public static string GetSimpleCommandName(CommandModelRequest request) {
      if (request == null || request.Operation != CommandModelOperation.SimpleName || !request.IsValid())
        throw new ArgumentException("Invalid display name request.", nameof(request));
      var response = Call<CommandModelRequest, CommandModelResponse>(ProtocolOperation.CommandModel, request);
      if (response == null || !response.IsSimpleNameValid() || !IsSourceSimpleName(request, response.SimpleName))
        throw new InvalidDataException("Invalid Core display name result.");
      return response.SimpleName;
    }

    /// <summary>Validates the existing label edits before a Core name can become host Markdown source.</summary>
    private static bool IsSourceSimpleName(CommandModelRequest request, string name) {
      var source = request.Name;
      if (request.Kind == (int)SearchCommandKind.Js || request.Kind == (int)SearchCommandKind.In) {
        if (string.IsNullOrEmpty(request.Types)) return false;
        source = source.Replace(request.Types, "<types>");
      }
      if (request.Kind == (int)SearchCommandKind.Js || request.Kind == (int)SearchCommandKind.In ||
          request.Kind == (int)SearchCommandKind.Shortcut || request.Kind == (int)SearchCommandKind.Python) {
        source = Regex.Replace(source, @"(?<=(?<name>([a-zA-Z]{2,}|[\u4E00-\u9FA5]+)))\d{1,2}\b",
          match => request.WordsWithNum.Contains(match.Groups["name"].Value + match.Value) ? match.Value : "");
      }
      if (source.Contains(" ")) {
        source = Regex.Replace(source, @"(\s+\.[^\s\]]+|^\.[^\s\]]+\s*)", "");
        source = Regex.Replace(source, @"\s+]", "]");
      }
      return name == Regex.Replace(source, @"\.(?=(\s+|$))", "");
    }

    /// <summary>Matches indexed command keys without returning executable text.</summary>
    public static CommandModelResponse MatchCommandKeys(CommandModelRequest request) {
      if (request == null || request.Operation != CommandModelOperation.MatchHas || !request.IsValid())
        throw new ArgumentException("Invalid command key request. " + DescribeKeyRequest(request), nameof(request));
      var response = Call<CommandModelRequest, CommandModelResponse>(ProtocolOperation.CommandModel, request);
      return ValidateMatchResponse(request, response);
    }

    /// <summary>Rejects Core match values that do not come from the original request.</summary>
    internal static CommandModelResponse ValidateMatchResponse(CommandModelRequest request,
        CommandModelResponse response) {
      if (response == null || !response.IsMatchValid())
        throw new InvalidDataException("Invalid Core key match result.");
      // Reconstruct execution-facing values only from this request's original slots.
      var input = request.Kind == (int)SearchCommandKind.In ? request.Search : request.CurrentInput;
      var words = System.Text.RegularExpressions.Regex.Split((input ?? "").Trim(), @"\s+");
      if (response.HasIndex.Any(index => index >= words.Length) ||
          response.IndexMatchBySearch.Any(pair => !words.Contains(pair.Key, StringComparer.Ordinal) ||
            response.Has[pair.Value] == null))
        throw new InvalidDataException("Core key positions are not source-bound.");
      for (var i = 0; i < response.Has.Length; i++) {
        var value = response.Has[i];
        if (value == null) continue;
        if (value == request.ExistingHas[i]) {
          response.Has[i] = request.ExistingHas[i];
          continue;
        }
        var source = request.ExistingKeys[i];
        if (source == null || !source.Contains(value, StringComparer.Ordinal))
          throw new InvalidDataException("Core key match is not source-bound.");
        response.Has[i] = source.First(item => string.Equals(item, value, StringComparison.Ordinal));
      }
      if (response.KeysNoIndex != null) {
        var names = System.Text.RegularExpressions.Regex.Split(
          System.Text.RegularExpressions.Regex.Replace(request.NameLower,
            @"[^A-Za-z0-9\u4e00-\u9fa5_\-\.]+", " "), @"\s+");
        if (response.KeysNoIndex.Any(value =>
            request.KeysNoIndex?.Contains(value, StringComparer.Ordinal) != true &&
            !names.Contains(value, StringComparer.Ordinal)))
          throw new InvalidDataException("Core index-free keys are not source-bound.");
      }
      return response;
    }

    /// <summary>Reports only invalid field names, never query, selection, or command contents.</summary>
    private static string DescribeKeyRequest(CommandModelRequest request) {
      if (request == null) return "request=null";
      var fields = new System.Collections.Generic.List<string>();
      bool Text(string value, int limit) => value != null && value.Length <= limit;
      bool Items(System.Collections.Generic.IEnumerable<string> values, int count, bool nullItems = false) =>
        values != null && values.Count() <= count && values.All(value => nullItems && value == null || Text(value, 256));
      if (request.Operation != CommandModelOperation.MatchHas) fields.Add("Operation");
      if (!Text(request.Name, 8192)) fields.Add("Name");
      if (request.Kind < 0 || request.Kind > 255) fields.Add("Kind");
      if (!Items(request.WordsWithNum, 4096)) fields.Add("WordsWithNum");
      if (request.Synonyms == null || request.Synonyms.Count > 4096 ||
          request.Synonyms.Any(pair => !Text(pair.Key, 256) || !Items(pair.Value, 256))) fields.Add("Synonyms");
      if (request.ExistingKeys == null || request.ExistingKeys.Length != 30 ||
          request.ExistingKeys.Any(items => items != null && !Items(items, 4096))) fields.Add("ExistingKeys");
      if (request.Search != null && !Text(request.Search, 8192)) fields.Add("Search");
      if (!Text(request.CurrentInput, 8192)) fields.Add("CurrentInput");
      if (!Text(request.NameLower, 8192)) fields.Add("NameLower");
      if (request.ExistingHas == null || request.ExistingHas.Length != 30 ||
          !Items(request.ExistingHas, 30, true)) fields.Add("ExistingHas");
      if (request.KeysNoIndex != null && !Items(request.KeysNoIndex, 4096)) fields.Add("KeysNoIndex");
      return "Invalid fields: " + string.Join(", ", fields);
    }

    /// <summary>Normalizes one caller-provided command name for search indexing.</summary>
    public static string NormalizeCommandName(string name, string searchLocale = "zh-CN") {
      var request = new CommandModelRequest { Operation = CommandModelOperation.NormalizeName, Name = name,
        SearchLocale = searchLocale, SearchRuleVersion = SearchLocaleRules.CurrentVersion };
      if (!request.IsValid()) throw new ArgumentException("Invalid command name.", nameof(name));
      var response = Call<CommandModelRequest, CommandModelResponse>(ProtocolOperation.CommandModel, request);
      if (response == null || !response.IsNormalizedNameValid() || response.NormalizedName != ExpandNameForSourceProof(name))
        throw new InvalidDataException("Invalid Core normalized name.");
      return response.NormalizedName;
    }
  }
}
