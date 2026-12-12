using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Host-read, non-executed feature metadata. Node inventory never supplies authority.</summary>
  internal sealed class ScriptFeature {
    internal string Id, LibraryId, Root, File, RelativePath, Category, Title, Description, Error, StateError;
    internal string MetadataError;
    internal ScriptOrigin Origin; // Host-local observation only; never script-authored or an authorization input.
    internal string CronField;
    internal bool StoredEnabled;
    internal bool DevelopmentApprovalBypassed;
    internal readonly List<string> Subcommands = new List<string>();
    internal readonly List<ScriptConfigField> Config = new List<ScriptConfigField>();
    internal string State = "enabled";
    internal JObject Overrides = new JObject();
    internal JObject Aliases = new JObject();
    internal string FileName => Path.GetFileName(File ?? "");
    internal string NavigationTitle {
      get {
        var fileName = FileName;
        return string.IsNullOrEmpty(Title) || string.Equals(Title, fileName, StringComparison.OrdinalIgnoreCase) ||
          string.Equals(Title, Path.GetFileNameWithoutExtension(fileName), StringComparison.OrdinalIgnoreCase)
          ? fileName : Title + " · " + fileName;
      }
    }
    internal bool MatchesQuery(string query, string canonicalId) =>
      canonicalId != null ? Id == canonicalId : FastContracts.FeatureIdentity.MatchesCompactQuery(Id, query) || string.IsNullOrEmpty(query) ||
      (Title ?? "").IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
      FileName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
  }

  internal sealed class ScriptConfigField {
    internal string Field, Type, Label, Description;
    internal bool HasDefault;
    internal JToken DefaultValue;
    internal bool IsSecret => Type == "password";
    internal bool IsYaml => Type == "yaml";
    internal bool IsList => Type.StartsWith("list<", StringComparison.Ordinal);
    internal string ElementType => IsList ? Type.Substring(5, Type.Length - 6) : Type;

    internal bool Accepts(JToken value) {
      if (IsYaml) return ScriptYamlConfiguration.Accepts(value);
      if (IsList) return value is JArray array && array.Count <= 1000 && array.All(item => Scalar(ElementType, item));
      return Scalar(Type, value);
    }

    private static bool Scalar(string type, JToken value) {
      if (value == null || value.Type == JTokenType.Null) return false;
      if (type == "boolean") return value.Type == JTokenType.Boolean;
      if (type == "number") return (value.Type == JTokenType.Integer || value.Type == JTokenType.Float) &&
        !double.IsInfinity(value.Value<double>()) && !double.IsNaN(value.Value<double>());
      if (value.Type != JTokenType.String || value.Value<string>().Length > 32768) return false;
      var text = value.Value<string>();
      if (text.Length == 0) return true;
      if (type == "date") return DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
      if (type == "datetime") return Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(?::\d{2}(?:\.\d{1,3})?)?(?:Z|[+-]\d{2}:\d{2})?$") && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
      if (type == "time") return Regex.IsMatch(text, @"^(?:[01]\d|2[0-3]):[0-5]\d(?::[0-5]\d(?:\.\d{1,3})?)?$");
      return text.IndexOf('\0') < 0;
    }
  }

  /// <summary>Security metadata lexer: recognizes comments and static literals without evaluating JavaScript.</summary>
  internal static class ScriptFeatureMetadata {
    internal static readonly string[] Categories = {
      "cmd", "input", "clipboard-cmd", "hotkey", "copy", "code", "request", "api", "timer", "watch",
      "focus-cmd", "on-input", "node-init", "host-init", "system-init", "socket-browser"
    };
    private static readonly HashSet<string> Types = new HashSet<string>(new[] {
      "string", "number", "boolean", "dir", "file", "date", "datetime", "time", "password", "yaml"
    }, StringComparer.Ordinal);

    internal static bool HasIdentityAnnotation(string source) => Lex(source).Any(t =>
      (t.Kind == 'c' || t.Kind == 'b') && Regex.IsMatch(t.Text, @"(?:^|\n)\s*\*?\s*@id(?:\s|$)", RegexOptions.IgnoreCase));
    // Preview metadata only. The synthetic parser identity never leaves this method or reaches storage.
    internal static ScriptFeature ReadConfigurationCandidate(string root, string libraryId, string file, string category, string staticSource = null) {
      if (staticSource == null && new FileInfo(file).Length > 2 * 1024 * 1024) return Read(root, libraryId, file, category);
      var source = staticSource ?? System.IO.File.ReadAllText(file, new UTF8Encoding(false, true));
      if (HasIdentityAnnotation(source)) return Read(root, libraryId, file, category, source);
      var feature = Read(root, libraryId, file, category, "// @id 0000000000000000000001\n" + source.TrimStart('\uFEFF'));
      feature.Id = null; return feature;
    }
    internal static ScriptFeature Read(string root, string libraryId, string file, string category, string staticSource = null) {
      var feature = new ScriptFeature { Root = root, LibraryId = libraryId, File = file, Category = category,
        RelativePath = file.Substring(root.TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace('\\', '/'),
        Title = Path.GetFileNameWithoutExtension(file), Description = "" };
      try {
        if (staticSource == null && new FileInfo(file).Length > 2 * 1024 * 1024 || staticSource != null && Encoding.UTF8.GetByteCount(staticSource) > 2 * 1024 * 1024) throw new InvalidDataException("Script exceeds metadata limit.");
        var source = staticSource ?? System.IO.File.ReadAllText(file, Encoding.UTF8);
        var tokens = Lex(source);
        var leading = tokens.TakeWhile(t => t.Kind == 'c' || t.Kind == 'b').ToArray();
        var header = Array.FindIndex(leading, t => t.Text.StartsWith("/", StringComparison.Ordinal));
        if (header >= 0) feature.Title = leading[header].Text.Substring(1).Trim();
        var identities = leading.Where(t => t.Kind == 'c' && Regex.IsMatch(t.Text, @"^\s*@id\s+")).ToArray();
        if (identities.Length != 1) throw new InvalidDataException("Place exactly one @id UUID in the leading script comments.");
        var identity = identities[0];
        var id = Regex.Replace(identity.Text.Trim(), @"^@id\s+", "");
        var encodings = tokens.Where(t => t.Kind == 'c' && Regex.IsMatch(t.Text, @"^\s*@idEncoding(?:\s|$)", RegexOptions.IgnoreCase)).ToArray();
        if (encodings.Length > 1 || encodings.Any(t => !leading.Contains(t)))
          throw new InvalidDataException("Place at most one ID encoding annotation in the leading script comments.");
        if (encodings.Length == 1 && Regex.Replace(encodings[0].Text.Trim(), @"^@idEncoding(?:\s+|$)", "", RegexOptions.IgnoreCase) != "base62")
          throw new InvalidDataException("Unsupported feature ID encoding.");
        string canonicalId;
        if (!(id.Length == 22 ? FastContracts.FeatureIdentity.TryCanonicalBase62(id, out canonicalId) : FastContracts.FeatureIdentity.TryCanonical(id, out canonicalId)))
          throw new InvalidDataException("Invalid feature UUID.");
        feature.Id = canonicalId;
        if (tokens.Count(t => t.Kind == 'c' && Regex.IsMatch(t.Text, @"^\s*@id(?:\s|$)")) != 1)
          throw new InvalidDataException("A feature must declare exactly one @id.");
        var headerComments = leading.TakeWhile(t => !Regex.IsMatch(t.Text, @"^\s*@config(?:\s|$)")).ToArray();
        var cronComment = headerComments.FirstOrDefault(t => t.Kind == 'c' && Regex.IsMatch(t.Text, @"^\s*@cron\s+"));
        if (cronComment != null) {
          var cron = Regex.Replace(cronComment.Text, @"^\s*@cron\s+", "").Trim();
          var reference = Regex.Match(cron, @"^\$\{([^{}\s]+)\}$");
          if (reference.Success) feature.CronField = reference.Groups[1].Value;
          else if (cron.Contains("${")) throw new InvalidDataException("@cron permits only one whole-value configuration reference.");
        }
        var descriptions = headerComments.Where(t => t.Kind == 'c' && Regex.IsMatch(t.Text, @"^\s*@desc(?:\s|$)")).ToArray();
        feature.Description = descriptions.Length > 0 ? string.Join("\n", descriptions.Select(t => Regex.Replace(t.Text, @"^\s*@desc(?:\s+|$)", "").Trim()))
          : string.Join("\n", headerComments.Where(t => t.Kind == 'c' && !t.Text.TrimStart().StartsWith("@", StringComparison.Ordinal) && !t.Text.StartsWith("/", StringComparison.Ordinal)).Select(t => t.Text.Trim()));
        if (staticSource == null) feature.Description = I18nResources.ScriptFeatureDescription(file, feature.Title, feature.Description, Settings.Locale);
        var configNames = new HashSet<string>(StringComparer.Ordinal);
        var mainDepth = -1; var childSwitchDepth = -1; var mainBodyIndex = -1;
        for (var i = 0; i < tokens.Count; i++) {
          var token = tokens[i];
          if (token.Text == "function" && i + 1 < tokens.Count && tokens[i + 1].Text == "main") {
            var parameters = tokens.FindIndex(i + 2, t => t.Text == "(");
            if (parameters >= 0) {
              var closing = tokens.FindIndex(parameters + 1, t => t.Text == ")" && t.Depth == tokens[parameters].Depth + 1);
              if (closing >= 0) {
                var opening = closing + 1; while (opening < tokens.Count && (tokens[opening].Kind == 'c' || tokens[opening].Kind == 'b')) opening++;
                if (opening < tokens.Count && tokens[opening].Text == "{") { mainDepth = tokens[opening].Depth + 1; mainBodyIndex = opening; }
              }
            }
          }
          if (mainDepth >= 0 && token.Depth == mainDepth && token.Text == "}") { mainDepth = -1; childSwitchDepth = -1; }
          if (childSwitchDepth >= 0 && token.Depth == childSwitchDepth && token.Text == "}") childSwitchDepth = -1;
          if (mainDepth >= 0 && i > mainBodyIndex && token.Depth == mainDepth && token.Text == "switch" && i + 5 < tokens.Count) {
            var opening = tokens.FindIndex(i + 1, t => t.Text == "{");
            if (opening > i && opening - i < 10) {
              var expression = string.Concat(tokens.Skip(i + 1).Take(opening - i - 1).Select(t => t.Text));
              if (expression == "(child)" || expression == "(f.child)") childSwitchDepth = tokens[opening].Depth + 1;
            }
          }
          if (token.Text == "case" && token.Depth == childSwitchDepth && i + 2 < tokens.Count && tokens[i + 1].Kind == 's' && tokens[i + 2].Text == ":") {
            var name = tokens[i + 1].Value;
            if (!feature.Subcommands.Contains(name)) feature.Subcommands.Add(name);
          }
          if (token.Kind != 'c' || !Regex.IsMatch(token.Text, @"^\s*@config(?:\s|$)")) continue;
          var annotation = Regex.Match(token.Text.Trim(), @"^@config\s+([\p{L}\p{Nl}_$][\p{L}\p{Nl}\p{Mn}\p{Mc}\p{Nd}\p{Pc}\u200c\u200d$]*)\s+(\S+)\s*$");
          if (!annotation.Success) throw new InvalidDataException("Invalid @config annotation.");
          var field = new ScriptConfigField { Field = annotation.Groups[1].Value, Type = annotation.Groups[2].Value };
          if (field.Type == "bool") field.Type = "boolean";
          else if (field.Type == "list<bool>") field.Type = "list<boolean>";
          else if (field.Type == "text") field.Type = "string";
          else if (field.Type == "list<text>") field.Type = "list<string>";
          if (!ValidType(field.Type) || !configNames.Add(field.Field) || configNames.Count > 128 ||
              field.Field == "__proto__" || field.Field == "constructor" || field.Field == "prototype")
            throw new InvalidDataException("Invalid or duplicate configuration field.");
          // List declarations become one YAML value; element business validation belongs to the script.
          if (field.IsList) field.Type = "yaml";
          var next = i + 1;
          while (next < tokens.Count && tokens[next].Kind == 'c') {
            var comment = tokens[next++].Text.Trim();
            if (comment.StartsWith("@label ", StringComparison.Ordinal)) field.Label = comment.Substring(7).Trim();
            else if (comment.StartsWith("@desc ", StringComparison.Ordinal)) field.Description = comment.Substring(6).Trim();
            else if (comment != "language=yaml") throw new InvalidDataException("Only @label, @desc and language=yaml may follow @config.");
          }
          if (next < tokens.Count && tokens[next].Text == "export") next++;
          if (next + 1 >= tokens.Count || !(tokens[next].Text == "const" || tokens[next].Text == "let" || tokens[next].Text == "var") ||
              tokens[next + 1].Text != field.Field || next + 2 < tokens.Count && tokens[next + 2].Text != "=" && tokens[next + 2].Text != ";" && tokens[next + 2].Line <= tokens[next + 1].Line)
            throw new InvalidDataException("@config must immediately precede its simple declaration.");
          for (var end = next + 2; end < tokens.Count; end++) {
            if (tokens[end].Depth < tokens[next].Depth || tokens[end].Depth == tokens[next].Depth && tokens[end].Text == ";") break;
            if (tokens[end].Depth == tokens[next].Depth && tokens[end].Text == ",") throw new InvalidDataException("@config does not support multiple bindings.");
            if (end > next + 2 && tokens[end].Depth == tokens[next].Depth && tokens[end].Line > tokens[end - 1].Line && new[] { "const", "let", "var", "function", "export" }.Contains(tokens[end].Text)) break;
          }
          var literal = next + 3;
          try {
            if (next + 2 >= tokens.Count || tokens[next + 2].Text != "=") throw new InvalidDataException();
            var value = ReadLiteral(tokens, ref literal, 0);
            var endsDeclaration = literal >= tokens.Count || tokens[literal].Text == ";" ||
              (tokens[literal].Line > tokens[literal - 1].Line && (tokens[literal].Kind == 'c' || tokens[literal].Text == "const" || tokens[literal].Text == "let" || tokens[literal].Text == "export" || tokens[literal].Text == "function"));
            if (endsDeclaration && !field.IsSecret && field.Accepts(value)) { field.HasDefault = true; field.DefaultValue = value; }
          } catch (InvalidDataException) { /* A dynamic initializer is not evaluated; execution retains its original fallback. */ }
          if (staticSource == null) field.Label = I18nResources.ScriptConfigText(file, field.Field, "label", field.Label ?? field.Field, Settings.Locale);
          if (staticSource == null) field.Description = I18nResources.ScriptConfigText(file, field.Field, "desc", field.Description ?? "", Settings.Locale);
          feature.Config.Add(field);
        }
        if (feature.CronField != null && !feature.Config.Any(f => f.Field == feature.CronField && f.Type == "string"))
          throw new InvalidDataException("@cron must reference one declared string configuration field.");
        if (staticSource == null) feature.Title = I18nResources.CommandName(file, feature.Title, Settings.Locale);
        if (string.IsNullOrEmpty(libraryId)) throw new InvalidDataException("Missing package.json fastgoto.libraryId UUID.");
      } catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is InvalidDataException || error is JsonException) {
        feature.Error = feature.MetadataError = error.Message;
      }
      return feature;
    }

    private static bool ValidType(string type) {
      if (Types.Contains(type)) return true;
      var match = Regex.Match(type, @"^list<([a-z]+)>$");
      return match.Success && Types.Contains(match.Groups[1].Value) &&
        match.Groups[1].Value != "password" && match.Groups[1].Value != "yaml";
    }

    internal sealed class DependencyReference {
      internal string Kind, Specifier;
      internal int Line;
      internal bool Dynamic;
    }

    /// <summary>Inspects bounded literal module references with the existing lexer; never evaluates JavaScript.</summary>
    internal static List<DependencyReference> InspectDependencies(string source, bool includePackageCalls = false) {
      if (Encoding.UTF8.GetByteCount(source) > 2 * 1024 * 1024)
        throw new InvalidDataException("Dependency source exceeds the static inspection limit.");
      var result = new List<DependencyReference>();
      var declarationTokens = 0; var totalTokens = 0;
      void Inspect(string input, int lineOffset, int nesting) {
        if (nesting > 32) throw new InvalidDataException("Dependency interpolation nesting exceeds limit.");
        var tokens = Lex(input, (expression, line) => Inspect(expression, lineOffset + line - 1, nesting + 1))
          .Where(t => t.Kind != 'c' && t.Kind != 'b').ToArray();
        totalTokens += tokens.Length;
        if (totalTokens > 250000) throw new InvalidDataException("Static dependency token limit exceeded.");
        for (var i = 0; i < tokens.Length; i++) {
          var token = tokens[i];
          if (includePackageCalls && token.Kind == 'i' && token.Text == "f" &&
              (i == 0 || tokens[i - 1].Text != "." && tokens[i - 1].Text != "?.")) {
            var member = i + 1; string name = null;
            if (member + 1 < tokens.Length && (tokens[member].Text == "." || tokens[member].Text == "?.") && tokens[member + 1].Kind == 'i') {
              name = tokens[member + 1].Text; member += 2;
            } else if (member + 2 < tokens.Length && tokens[member].Text == "[" && tokens[member + 1].Kind == 's' && tokens[member + 2].Text == "]") {
              name = tokens[member + 1].Value; member += 3;
            }
            if (name != null) {
              result.Add(new DependencyReference { Kind = "facade", Specifier = name, Line = token.Line + lineOffset });
              if (name == "loadFeatureById" && member + 2 < tokens.Length && tokens[member].Text == "(" &&
                  tokens[member + 1].Kind == 's' && (tokens[member + 2].Text == ")" || tokens[member + 2].Text == ","))
                result.Add(new DependencyReference { Kind = "feature", Specifier = tokens[member + 1].Value, Line = token.Line + lineOffset });
            }
          }
          if (token.Kind == 'i' && (token.Text == "require" || token.Text == "import" || token.Text == "export")) {
            var next = i + 1;
            var member = i > 0 && (tokens[i - 1].Text == "." || tokens[i - 1].Text == "?.");
            if (token.Text == "require" && next + 2 < tokens.Length && tokens[next].Text == "." &&
                tokens[next + 1].Text == "resolve") next += 2;
            if (next >= tokens.Length || token.Text == "import" && (tokens[next].Text == "." || tokens[next].Text == "?.")) continue;
            if (tokens[next].Text == "(" && token.Text != "export") {
              var supportedMember = !member || token.Text == "require" && i >= 2 && tokens[i - 2].Text == "module";
              var literal = supportedMember && next + 2 < tokens.Length && tokens[next + 1].Kind == 's' &&
                (tokens[next + 2].Text == ")" || token.Text == "import" && tokens[next + 2].Text == ",");
              result.Add(new DependencyReference { Kind = token.Text, Line = token.Line + lineOffset,
                Specifier = literal ? tokens[next + 1].Value : null, Dynamic = !literal });
            } else if (!member && token.Text == "import" && tokens[next].Kind == 's') {
              result.Add(new DependencyReference { Kind = "import", Line = token.Line + lineOffset, Specifier = tokens[next].Value });
            } else if (!member && (token.Text == "import" || token.Text == "export" &&
                (tokens[next].Text == "*" || tokens[next].Text == "{"))) {
              var found = false;
              for (var end = next; end < tokens.Length && end - next < 512; end++) {
                if (++declarationTokens > 65536) throw new InvalidDataException("Static module declaration scan limit exceeded.");
                if (tokens[end].Depth < token.Depth || tokens[end].Depth == token.Depth && tokens[end].Text == ";") break;
                if (tokens[end].Depth != token.Depth || tokens[end].Kind != 'i' || tokens[end].Text != "from") continue;
                var literal = end + 1 < tokens.Length && tokens[end + 1].Kind == 's';
                result.Add(new DependencyReference { Kind = token.Text, Line = token.Line + lineOffset,
                  Specifier = literal ? tokens[end + 1].Value : null, Dynamic = !literal });
                found = true; break;
              }
              if (!found && token.Text == "import") result.Add(new DependencyReference { Kind = "import", Line = token.Line + lineOffset });
            } else if (token.Text == "require" && tokens[next].Text == "?.") {
              result.Add(new DependencyReference { Kind = "require", Line = token.Line + lineOffset, Dynamic = true });
            }
          }
          if (result.Count > 1024) throw new InvalidDataException("Static dependency reference limit exceeded.");
        }
      }
      Inspect(source, 0, 0);
      return result;
    }

    internal sealed class PackageExport {
      internal string Name, Export, Specifier;
    }

    /// <summary>Reads named module exports without evaluating initializers or importing the module.</summary>
    internal static List<PackageExport> ReadPackageExports(string source) {
      if (Encoding.UTF8.GetByteCount(source) > 2 * 1024 * 1024) throw new InvalidDataException("Utility source exceeds the static inspection limit.");
      var tokens = Lex(source).Where(token => token.Kind != 'c' && token.Kind != 'b').ToArray();
      var result = new List<PackageExport>();
      for (var i = 0; i + 1 < tokens.Length; i++) {
        if (tokens[i].Depth != 0 || tokens[i].Kind != 'i' || tokens[i].Text != "export") continue;
        var next = i + 1;
        if (tokens[next].Text == "async") next++;
        if (next + 1 >= tokens.Length) continue;
        if (new[] { "function", "class", "const", "let", "var" }.Contains(tokens[next].Text)) {
          next++;
          if (tokens[next].Text == "*") next++;
          if (next < tokens.Length && tokens[next].Kind == 'i') result.Add(new PackageExport { Name = tokens[next].Text, Export = tokens[next].Text });
        } else if (tokens[next].Text == "{") {
          var close = Array.FindIndex(tokens, next + 1, token => token.Text == "}" && token.Depth == 1);
          if (close < 0 || close - next > 4096) throw new InvalidDataException("Utility export declaration exceeds limit.");
          var specifier = close + 2 < tokens.Length && tokens[close + 1].Text == "from" && tokens[close + 2].Kind == 's' ? tokens[close + 2].Value : null;
          for (var item = next + 1; item < close; item++) {
            if (tokens[item].Text == ",") continue;
            if (tokens[item].Kind != 'i' && tokens[item].Kind != 's') break;
            var original = tokens[item].Value ?? tokens[item].Text;
            var name = original;
            if (item + 2 < close && tokens[item + 1].Text == "as") { item += 2; name = tokens[item].Value ?? tokens[item].Text; }
            result.Add(new PackageExport { Name = name, Export = original, Specifier = specifier });
          }
        } else if (next + 2 < tokens.Length && tokens[next].Text == "*" && tokens[next + 1].Text == "from" && tokens[next + 2].Kind == 's') {
          result.Add(new PackageExport { Name = "*", Export = "*", Specifier = tokens[next + 2].Value });
        }
        if (result.Count > 1024) throw new InvalidDataException("Utility export count exceeds limit.");
      }
      return result;
    }

    /// <summary>Command labels may precede main across declarations; prose remains a contiguous block after a label.</summary>
    internal sealed class CommandHeader {
      internal readonly HashSet<int> MetadataLines = new HashSet<int>();
      internal readonly HashSet<int> DescriptionLines = new HashSet<int>();
      internal int MainLine;
      internal bool Contains(int line) => MetadataLines.Contains(line) || DescriptionLines.Contains(line);
    }

    internal static CommandHeader ReadCommandHeader(string source) {
      try {
        if (Encoding.UTF8.GetByteCount(source) > 2 * 1024 * 1024)
          throw new InvalidDataException("Command header exceeds metadata limit.");
        source = source.Replace("\r\n", "\n").Replace('\r', '\n').TrimStart('\uFEFF');
        var lines = source.Split('\n');
        var tokens = Lex(source);
        var code = tokens.Where(t => t.Kind != 'c' && t.Kind != 'b').ToArray();
        var mainLine = -1;
        for (var i = 0; i + 2 < code.Length; i++) {
          if (code[i].Depth != 0 || code[i].Kind != 'i' || code[i].Text != "function" ||
              code[i + 1].Kind != 'i' || code[i + 1].Text != "main" || code[i + 2].Text != "(") continue;
          var first = i;
          if (first > 0 && code[first - 1].Text == "async") first--;
          if (first > 0 && code[first - 1].Text == "export") first--;
          // Match declarations, not named function expressions or methods. A declaration starts its own line.
          if (!Regex.IsMatch(lines[code[first].Line - 1], @"^\s*(?:export\s+)?(?:async\s+)?function\b") &&
              !Regex.IsMatch(lines[code[first].Line - 1], @"^\s*(?:export|async)\s*(?://.*)?$")) continue;
          if (first > 0) {
            var previous = code[first - 1];
            if (previous.Line == code[first].Line || previous.Text == "=>" || previous.Text == "export" ||
                previous.Text == "default" || previous.Text == "," || previous.Text == ":" ||
                previous.Text == "?" || previous.Text == "=" ||
                previous.Kind == 'p' && previous.Text != ";" && previous.Text != "}" &&
                previous.Text != ")" && previous.Text != "]" && previous.Text != "++" && previous.Text != "--") continue;
          }
          var closing = Array.FindIndex(code, i + 3, t => t.Text == ")" && t.Depth == 1);
          if (closing < 0 || closing + 1 >= code.Length || code[closing + 1].Text != "{") continue;
          mainLine = code[first].Line; break;
        }
        if (mainLine < 0) {
          System.Diagnostics.Trace.TraceInformation("Command header has no supported top-level main; retaining legacy behavior.");
          return null;
        }
        var header = new CommandHeader { MainLine = mainLine };
        var comments = tokens.Where(t => t.Kind == 'c' && t.Depth == 0 && t.Line < mainLine &&
          Regex.IsMatch(lines[t.Line - 1], @"^\s*//")).ToDictionary(t => t.Line);
        var descriptionOpen = false;
        for (var line = 1; line < mainLine; line++) {
          Token comment;
          if (!comments.TryGetValue(line, out comment)) { descriptionOpen = false; continue; }
          var name = comment.Text.StartsWith("/", StringComparison.Ordinal);
          var configuration = Regex.IsMatch(comment.Text, @"^\s*@(id(?:Encoding)?|i18n|config\w*|label|desc)(?:\s|$)");
          var special = name || Regex.IsMatch(comment.Text,
            @"^\s*(?:!?[<>]{2,3}|@(?:noArg|canArgOld|cmd|notCmd|cron|[Tt]ip)(?:\s|$))");
          if (special) header.MetadataLines.Add(line);
          if (name) { descriptionOpen = true; continue; }
          // Configuration declaration documentation belongs to that declaration, not the command prose.
          if (Regex.IsMatch(comment.Text, @"^\s*@config(?:\s|$)")) descriptionOpen = false;
          if (descriptionOpen && !configuration) header.DescriptionLines.Add(line);
        }
        return header;
      } catch (InvalidDataException error) {
        System.Diagnostics.Trace.TraceWarning("Command header scan retained legacy behavior: " + error.Message);
        return null;
      }
    }

    /// <summary>Reads translation IDs before each source command's first statement without evaluating scripts.</summary>
    internal static Dictionary<string, string> ReadCommandI18nIds(string source) {
      if (Encoding.UTF8.GetByteCount(source) > 2 * 1024 * 1024)
        throw new InvalidDataException("Command translation metadata exceeds limit.");
      var result = new Dictionary<string, string>(StringComparer.Ordinal);
      if (!source.Contains("@i18n")) return result;
      var lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
      var tokens = Lex(source);
      for (var i = 0; i < tokens.Count; i++) {
        var token = tokens[i];
        string title = null;
        var end = i;
        if (token.Kind == 'c' && token.Depth == 0 && token.Text.StartsWith("/", StringComparison.Ordinal) &&
            !token.Text.StartsWith("//", StringComparison.Ordinal)) {
          title = token.Text.Substring(1).Trim();
        } else if (token.Kind == 'i' && token.Text == "case" && i + 2 < tokens.Count && tokens[i + 2].Text == ":") {
          var literal = tokens[i + 1];
          if (literal.Kind == 's') title = literal.Value;
          else if (literal.Kind == 'x' && literal.Text.StartsWith("`", StringComparison.Ordinal))
            title = literal.Text.Substring(1, literal.Text.Length - 2);
          end = i + 2;
        }
        if (string.IsNullOrEmpty(title)) continue;
        string id = null;
        for (var next = end + 1; next < tokens.Count && (tokens[next].Kind == 'c' || tokens[next].Kind == 'b'); next++) {
          var comment = tokens[next];
          if (comment.Kind == 'b') continue;
          if (!Regex.IsMatch(lines[comment.Line - 1], @"^\s*//")) continue;
          if (comment.Text.StartsWith("/", StringComparison.Ordinal)) break;
          if (!Regex.IsMatch(comment.Text, @"^\s*@i18n(?:\s|$)")) continue;
          var match = Regex.Match(comment.Text, @"^\s*@i18n\s+(\S+)\s*$");
          if (!match.Success || id != null || new[] { "__proto__", "prototype", "constructor" }.Contains(match.Groups[1].Value))
            throw new InvalidDataException("Expected one safe command translation ID per label.");
          id = match.Groups[1].Value;
        }
        if (id == null) continue;
        if (result.TryGetValue(title, out var previous) && previous != id)
          throw new InvalidDataException("Conflicting command translation IDs for one source label.");
        result[title] = id;
      }
      return result;
    }

    private sealed class Token {
      internal string Text, Value;
      internal char Kind;
      internal int Line, Depth;
    }

    private static List<Token> Lex(string source, Action<string, int> inspectInterpolation = null) {
      // Normalize only the scanner view; original bytes and source hashes stay unchanged.
      source = source.Replace("\r\n", "\n").Replace('\r', '\n');
      var result = new List<Token>(); var line = 1; var depth = 0;
      Token previousCode = null;
      // Equivalent to the old last-opening/previous-noncomment searches, without rescanning token prefixes.
      var roundOpeningPrevious = new Dictionary<int, Token>();
      var braceOpeningPrevious = new Dictionary<int, Token>();
      for (var i = 0; i < source.Length;) {
        var c = source[i];
        if (char.IsWhiteSpace(c)) { if (c == '\n') line++; i++; continue; }
        if (i == 0 && c == '#' && i + 1 < source.Length && source[i + 1] == '!') { while (i < source.Length && source[i] != '\n') i++; continue; }
        var start = i; var token = new Token { Line = line, Depth = depth };
        if (c == '/' && i + 1 < source.Length && source[i + 1] == '/') {
          i += 2; var text = i; while (i < source.Length && source[i] != '\n') i++;
          token.Kind = 'c'; token.Text = source.Substring(text, i - text).TrimEnd('\r');
        } else if (c == '/' && i + 1 < source.Length && source[i + 1] == '*') {
          i += 2; while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) { if (source[i++] == '\n') line++; }
          if (i + 1 >= source.Length) throw new InvalidDataException("Unterminated JavaScript comment.");
          i += 2; token.Kind = 'b'; token.Text = "comment";
        } else if (c == '\'' || c == '"' || c == '`') {
          var quote = c; i++; var text = new StringBuilder(); var dynamic = false; var closed = false;
          while (i < source.Length) {
            c = source[i++]; if (c == quote) { closed = true; break; }
            if (c == '\n') line++;
            if (quote == '`' && c == '$' && i < source.Length && source[i] == '{') {
              dynamic = true; i++; var expressionStart = i; var expressionLine = line;
              SkipInterpolation(source, ref i, ref line);
              inspectInterpolation?.Invoke(source.Substring(expressionStart, i - expressionStart - 1), expressionLine);
              continue;
            }
            if (c == '\\') {
              if (i >= source.Length) break; c = source[i++];
              switch (c) { case 'n': c = '\n'; break; case 'r': c = '\r'; break; case 't': c = '\t'; break;
                case 'b': c = '\b'; break; case 'f': c = '\f'; break; case 'v': c = '\v'; break; case '0': c = '\0'; break;
                case '\n': line++; continue;
                case '\r': if (i < source.Length && source[i] == '\n') i++; line++; continue;
                case 'u': case 'x':
                  if (c == 'u' && i < source.Length && source[i] == '{') {
                    var close = source.IndexOf('}', i + 1);
                    if (close < 0 || close - i < 2 || close - i > 7 || !int.TryParse(source.Substring(i + 1, close - i - 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var point) || point > 0x10ffff)
                      throw new InvalidDataException("Invalid Unicode literal escape.");
                    text.Append(point <= 0xffff ? ((char)point).ToString() : char.ConvertFromUtf32(point)); i = close + 1; continue;
                  }
                  var count = c == 'u' ? 4 : 2;
                  if (i + count > source.Length || !int.TryParse(source.Substring(i, count), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                    throw new InvalidDataException("Unsupported literal escape.");
                  c = (char)code; i += count; break;
              }
            }
            text.Append(c);
          }
          if (!closed) throw new InvalidDataException("Unterminated JavaScript literal.");
          token.Kind = dynamic ? 'x' : 's'; token.Value = text.ToString(); token.Text = source.Substring(start, i - start);
        } else if (c == '/' && IsRegexPosition(previousCode, roundOpeningPrevious, braceOpeningPrevious)) {
          i++; var bracket = false; var closed = false;
          while (i < source.Length) {
            c = source[i++]; if (c == '\\') { i++; continue; }
            if (c == '\n') throw new InvalidDataException("Invalid regular expression literal.");
            if (c == '[') bracket = true; if (c == ']') bracket = false;
            if (c == '/' && !bracket) { closed = true; break; }
          }
          if (!closed) throw new InvalidDataException("Unterminated regular expression literal.");
          while (i < source.Length && char.IsLetter(source[i])) i++;
          token.Kind = 'x'; token.Text = "regexp";
        } else if (IdentifierStart(c)) {
          i++; while (i < source.Length && IdentifierPart(source[i])) i++;
          token.Kind = 'i'; token.Text = source.Substring(start, i - start);
        } else if (char.IsDigit(c) || c == '.' && i + 1 < source.Length && char.IsDigit(source[i + 1])) {
          i++; while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '.' || source[i] == '_' ||
            (source[i] == '+' || source[i] == '-') && i > start && (source[i - 1] == 'e' || source[i - 1] == 'E'))) i++;
          token.Kind = 'n'; token.Text = source.Substring(start, i - start);
        } else {
          var compound = new[] { "===", "!==", ">>>", "**=", "&&=", "||=", "??=", "=>", "==", "!=", "<=", ">=", "++", "--", "&&", "||", "??", "?.", "+=", "-=", "*=", "/=", "%=", "**", "<<", ">>" }
            .FirstOrDefault(value => i + value.Length <= source.Length && string.CompareOrdinal(source, i, value, 0, value.Length) == 0);
          if (compound != null) {
            i += compound.Length; token.Kind = 'p'; token.Text = compound; result.Add(token); previousCode = token;
            if (result.Count > 250000) throw new InvalidDataException("Script metadata token limit exceeded.");
            continue;
          }
          i++; token.Kind = 'p'; token.Text = c.ToString();
          if (c == '{' || c == '[' || c == '(') depth++;
          if (c == '}' || c == ']' || c == ')') depth--;
        }
        // Keep the old Text/Depth lookup semantics even for comment text equal to an opening delimiter.
        if (token.Text == "(") roundOpeningPrevious[token.Depth] = previousCode;
        else if (token.Text == "{") braceOpeningPrevious[token.Depth] = previousCode;
        if (token.Kind != 'c' && token.Kind != 'b') previousCode = token;
        result.Add(token); if (result.Count > 250000) throw new InvalidDataException("Script metadata token limit exceeded.");
      }
      return result;
    }

    private static bool IsRegexPosition(Token previous, Dictionary<int, Token> roundOpenings, Dictionary<int, Token> braceOpenings) {
      if (previous == null || RegexPrefix(previous.Text)) return true;
      Token openingPrevious;
      if (previous.Text == ")") {
        roundOpenings.TryGetValue(previous.Depth - 1, out openingPrevious);
        return new[] { "if", "while", "for", "with", "switch", "catch" }.Contains(openingPrevious?.Text);
      }
      if (previous.Text == "}") {
        braceOpenings.TryGetValue(previous.Depth - 1, out openingPrevious);
        var before = openingPrevious?.Text;
        return before == ")" || before == "else" || before == "try" || before == "finally" || before == "do";
      }
      return false;
    }

    private static bool RegexPrefix(string previous) => previous == null || new[] {
      "=", "(", "[", "{", ",", ":", ";", "!", "?", "return", "throw", "yield", "await", "case", "delete", "void", "typeof", "=>",
      "|", "&", "+", "-", "*", "%", "~", "&&", "||", "??", "==", "===", "!=", "!==", "+=", "-=", "*=", "%=", "**", "<", ">", "<=", ">="
    }.Contains(previous);

    private static bool IdentifierStart(char value) => char.IsLetter(value) || char.GetUnicodeCategory(value) == UnicodeCategory.LetterNumber || value == '_' || value == '$';
    private static bool IdentifierPart(char value) => IdentifierStart(value) || char.IsDigit(value) || value == '\u200c' || value == '\u200d' ||
      char.GetUnicodeCategory(value) == UnicodeCategory.NonSpacingMark || char.GetUnicodeCategory(value) == UnicodeCategory.SpacingCombiningMark || char.GetUnicodeCategory(value) == UnicodeCategory.ConnectorPunctuation;

    /// <summary>Skips template expression bodies, including nested templates, without treating their text as metadata.</summary>
    private static void SkipInterpolation(string source, ref int index, ref int line, int nesting = 0) {
      if (nesting > 64) throw new InvalidDataException("Template interpolation nesting exceeds metadata limit.");
      var depth = 1; string previous = null;
      while (index < source.Length && depth > 0) {
        var c = source[index++];
        if (char.IsWhiteSpace(c)) { if (c == '\n') line++; continue; }
        if (c == '\n') line++;
        if (c == '{') { depth++; previous = "{"; continue; }
        if (c == '}') { depth--; previous = "}"; continue; }
        if (c == '/' && index < source.Length && source[index] == '/') { while (index < source.Length && source[index] != '\n') index++; continue; }
        if (c == '/' && index < source.Length && source[index] == '*') {
          index++; while (index + 1 < source.Length && !(source[index] == '*' && source[index + 1] == '/')) { if (source[index++] == '\n') line++; }
          if (index + 1 >= source.Length) throw new InvalidDataException("Unterminated template expression."); index += 2; continue;
        }
        if (c == '/' && RegexPrefix(previous)) {
          var bracket = false; var closedRegex = false;
          while (index < source.Length) {
            c = source[index++]; if (c == '\\') { index++; continue; }
            if (c == '\n') throw new InvalidDataException("Invalid template regular expression.");
            if (c == '[') bracket = true; if (c == ']') bracket = false;
            if (c == '/' && !bracket) { closedRegex = true; break; }
          }
          if (!closedRegex) throw new InvalidDataException("Unterminated template regular expression.");
          while (index < source.Length && char.IsLetter(source[index])) index++;
          previous = "literal"; continue;
        }
        if (IdentifierStart(c)) {
          var start = index - 1; while (index < source.Length && IdentifierPart(source[index])) index++;
          previous = source.Substring(start, index - start); continue;
        }
        if (c != '\'' && c != '"' && c != '`') {
          if (c == '=' && index < source.Length && source[index] == '>') { index++; previous = "=>"; } else previous = c.ToString();
          continue;
        }
        var quote = c; var closed = false;
        while (index < source.Length) {
          c = source[index++]; if (c == '\\') { if (index < source.Length && source[index] == '\n') line++; index++; continue; }
          if (c == quote) { closed = true; break; }
          if (c == '\n') line++;
          if (quote == '`' && c == '$' && index < source.Length && source[index] == '{') { index++; SkipInterpolation(source, ref index, ref line, nesting + 1); }
        }
        if (!closed) throw new InvalidDataException("Unterminated template expression.");
        previous = "literal";
      }
      if (depth != 0) throw new InvalidDataException("Unterminated template expression.");
    }

    private static JToken ReadLiteral(List<Token> tokens, ref int index, int depth) {
      if (index >= tokens.Count || depth > 3) throw new InvalidDataException();
      var token = tokens[index++];
      if (token.Kind == 's') return new JValue(token.Value);
      if (token.Text == "true" || token.Text == "false") return new JValue(token.Text == "true");
      if (token.Text == "null") return JValue.CreateNull();
      if (token.Kind == 'n' || token.Text == "-") {
        var number = token.Text;
        if (number == "-" && index < tokens.Count && tokens[index].Kind == 'n') number += tokens[index++].Text;
        number = number.Replace("_", "");
        try {
          var negative = number.StartsWith("-", StringComparison.Ordinal); var unsigned = negative ? number.Substring(1) : number;
          if (unsigned.Length > 2 && unsigned[0] == '0') {
            var radix = unsigned[1] == 'x' || unsigned[1] == 'X' ? 16 : unsigned[1] == 'b' || unsigned[1] == 'B' ? 2 : unsigned[1] == 'o' || unsigned[1] == 'O' ? 8 : 0;
            if (radix != 0) return new JValue((negative ? -1d : 1d) * Convert.ToInt64(unsigned.Substring(2), radix));
          }
        } catch (Exception error) when (error is FormatException || error is OverflowException || error is ArgumentException) { throw new InvalidDataException(); }
        if (double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && !double.IsInfinity(value) && !double.IsNaN(value)) return new JValue(value);
        throw new InvalidDataException();
      }
      if (token.Text == "[") {
        var array = new JArray();
        while (index < tokens.Count && tokens[index].Text != "]") {
          if (array.Count >= 1000) throw new InvalidDataException();
          array.Add(ReadLiteral(tokens, ref index, depth + 1));
          if (index < tokens.Count && tokens[index].Text == ",") index++; else break;
        }
        if (index >= tokens.Count || tokens[index++].Text != "]") throw new InvalidDataException(); return array;
      }
      if (token.Text == "{") {
        var map = new JObject();
        while (index < tokens.Count && tokens[index].Text != "}") {
          var key = tokens[index++]; if (key.Kind != 's' && key.Kind != 'i') throw new InvalidDataException();
          var name = key.Kind == 's' ? key.Value : key.Text;
          if (map.Count >= 1000 || map.Property(name) != null || index >= tokens.Count || tokens[index++].Text != ":") throw new InvalidDataException();
          map.Add(name, ReadLiteral(tokens, ref index, depth + 1));
          if (index < tokens.Count && tokens[index].Text == ",") index++; else break;
        }
        if (index >= tokens.Count || tokens[index++].Text != "}") throw new InvalidDataException(); return map;
      }
      throw new InvalidDataException();
    }
  }
}
