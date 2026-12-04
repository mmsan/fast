using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using YamlDotNet.RepresentationModel;

namespace fast {
  /// <summary>Reads optional source-adjacent translations copied beside the executable.</summary>
  internal static class I18nResources {
    private sealed class CommandText {
      internal readonly Dictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      internal readonly Dictionary<string, string> Tip = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      internal readonly Dictionary<string, string> Tips = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      internal readonly Dictionary<string, string> Description = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    private sealed class Resource {
      internal string DefaultLocale = "en";
      internal readonly Dictionary<string, Dictionary<string, string>> Text = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
      internal readonly Dictionary<string, CommandText> Cmd = new Dictionary<string, CommandText>(StringComparer.Ordinal);
      internal readonly Dictionary<string, CommandText> Config = new Dictionary<string, CommandText>(StringComparer.Ordinal);
    }

    private sealed class CachedResource {
      internal DateTime Modified;
      internal long Length;
      internal bool Exists;
      internal Resource Value = new Resource();
      internal string Error;
    }

    private static readonly object Sync = new object();
    private static readonly Dictionary<string, CachedResource> Cache = new Dictionary<string, CachedResource>(StringComparer.OrdinalIgnoreCase);
    private sealed class CachedCommandIds {
      internal DateTime Modified;
      internal long Length;
      internal Dictionary<string, string> Ids;
    }
    private static readonly Dictionary<string, CachedCommandIds> CommandIds = new Dictionary<string, CachedCommandIds>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Translates a short literal using the source file's companion resource.</summary>
    internal static string Text(string sourceFile, string source, string locale) {
      var resource = Load(SourceResourcePath(sourceFile));
      resource.Text.TryGetValue(source ?? "", out var translations);
      return Select(source, resource.DefaultLocale, translations, locale);
    }

    /// <summary>Selects a script configuration label or description from its adjacent config namespace.</summary>
    internal static string ScriptConfigText(string scriptPath, string field, string part, string source, string locale) {
      var resource = Load(Path.ChangeExtension(scriptPath, ".i18n.yml"));
      resource.Config.TryGetValue(field, out var entry);
      return Select(source, resource.DefaultLocale, part == "label" ? entry?.Names : entry?.Tips, locale);
    }

    /// <summary>Translates the optional feature-level @desc with the ordinary source-adjacent text fallback.</summary>
    internal static string ScriptFeatureDescription(string scriptPath, string sourceName, string source, string locale) {
      var resource = Load(Path.ChangeExtension(scriptPath, ".i18n.yml"));
      resource.Cmd.TryGetValue(ScriptCommandId(scriptPath, sourceName), out var entry);
      return Select(source, resource.DefaultLocale, entry?.Description, locale);
    }

    /// <summary>Selects a long inline translation using the same locale fallback.</summary>
    internal static string LongText(IDictionary<string, string> translations, string locale) {
      if (translations == null) return "";
      var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
      foreach (var pair in translations) normalized[NormalizeResourceLocale(pair.Key)] = pair.Value;
      return Select(null, "", normalized, locale);
    }

    /// <summary>Translates a Tool command name without changing its source definition.</summary>
    internal static string CommandName(Type type, string source, string locale) {
      var attribute = type.GetCustomAttribute<cmds.ToolAttribute>();
      if (!string.IsNullOrEmpty(attribute?.NameTranslations)) {
        var field = type.GetField(attribute.NameTranslations, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (!(field?.GetValue(null) is IDictionary<string, string> translations))
          throw new InvalidOperationException($"Tool {type.FullName}.{attribute.NameTranslations} must be a static locale dictionary.");
        var name = LongText(translations, locale);
        return string.IsNullOrWhiteSpace(name) ? source : name;
      }
      return CommandName(Load(TypeResourcePath(type)), source, locale);
    }

    /// <summary>Translates a script command name from its adjacent resource.</summary>
    internal static string CommandName(string scriptPath, string source, string locale) {
      return CommandName(Load(Path.ChangeExtension(scriptPath, ".i18n.yml")), source, locale, ScriptCommandId(scriptPath, source));
    }

    /// <summary>Builds a child display name from separately translated child and parent titles.</summary>
    internal static string ScriptCommandName(string scriptPath, string source, string child, string locale) {
      var separator = (source ?? "").LastIndexOf("] ", StringComparison.Ordinal);
      if (string.IsNullOrEmpty(child) || separator < 1 || !source.StartsWith("[", StringComparison.Ordinal))
        return CommandName(scriptPath, source, locale);
      var parent = source.Substring(separator + 2);
      return "[" + CommandName(scriptPath, child, locale) + "] " + CommandName(scriptPath, parent, locale);
    }

    /// <summary>Applies source-adjacent script translations to commands after scanning.</summary>
    internal static void LocalizeScriptCommands(string scriptPath, string parent, string parentTip, string parentTips, IEnumerable<CmdBean> commands, string locale) {
      var translatedParentTip = CommandTip(scriptPath, parent, parentTip, locale);
      var translatedParentTips = CommandTips(scriptPath, parent, parentTips, locale);
      foreach (var command in commands) {
        var name = string.IsNullOrEmpty(command.ExecutionChild) ? command.SourceName : command.ExecutionChild;
        var sourceTip = command.Tip;
        if (!string.IsNullOrEmpty(command.ExecutionChild) && sourceTip == parentTip) sourceTip = translatedParentTip;
        command.Tip = CommandTip(scriptPath, name, sourceTip, locale);
        var sourceTips = command.Tips;
        if (!string.IsNullOrEmpty(command.ExecutionChild) && !string.IsNullOrEmpty(parentTips) &&
            sourceTips != null && sourceTips.StartsWith(parentTips, StringComparison.Ordinal))
          sourceTips = translatedParentTips + sourceTips.Substring(parentTips.Length);
        command.Tips = CommandTips(scriptPath, name, sourceTips, locale);
        command.SetLocalizedName(ScriptCommandName(scriptPath, command.SourceName, command.ExecutionChild, locale),
          ScriptCommandName(scriptPath, command.SourceName, command.ExecutionChild, "en"));
      }
    }

    /// <summary>Chooses an available localized command name, retaining the ordinary English/source fallback.</summary>
    private static string CommandName(Resource resource, string source, string locale, string id = null) {
      resource.Cmd.TryGetValue(id ?? FirstToken(source), out var command);
      var commandLocale = I18n.NormalizeLocale(locale);
      return Select(source, resource.DefaultLocale, command?.Names, commandLocale);
    }

    /// <summary>Translates a command's short tip independently of CMD parser support.</summary>
    internal static string CommandTip(Type type, string name, string source, string locale) {
      return CommandTip(Load(TypeResourcePath(type)), name, source, locale);
    }

    /// <summary>Translates a script command's short tip from its adjacent resource.</summary>
    internal static string CommandTip(string scriptPath, string name, string source, string locale) {
      return CommandTip(Load(Path.ChangeExtension(scriptPath, ".i18n.yml")), name, source, locale, ScriptCommandId(scriptPath, name));
    }

    /// <summary>Looks up @tip without restricting it to CMD parser languages.</summary>
    private static string CommandTip(Resource resource, string name, string source, string locale, string id = null) {
      resource.Cmd.TryGetValue(id ?? FirstToken(name), out var command);
      return Select(source, resource.DefaultLocale, command?.Tip, locale);
    }

    /// <summary>Translates a Tool command's longer display help.</summary>
    internal static string CommandTips(Type type, string name, string source, string locale) {
      return CommandTips(Load(TypeResourcePath(type)), name, source, locale);
    }

    /// <summary>Translates a script command's longer display help from its adjacent resource.</summary>
    internal static string CommandTips(string scriptPath, string name, string source, string locale) {
      return CommandTips(Load(Path.ChangeExtension(scriptPath, ".i18n.yml")), name, source, locale, ScriptCommandId(scriptPath, name));
    }

    /// <summary>Looks up @tips with the ordinary text fallback sequence.</summary>
    private static string CommandTips(Resource resource, string name, string source, string locale, string id = null) {
      resource.Cmd.TryGetValue(id ?? FirstToken(name), out var command);
      return Select(source, resource.DefaultLocale, command?.Tips, locale);
    }

    /// <summary>Gets the first source token used as a file-local command ID.</summary>
    internal static string FirstToken(string name) {
      return (name ?? "").TrimStart().Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
    }

    /// <summary>Resolves source-local translation metadata; old unannotated scripts retain their first-token lookup.</summary>
    private static string ScriptCommandId(string scriptPath, string name) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      var title = name ?? "";
      lock (Sync) {
        var file = new FileInfo(scriptPath);
        if (!file.Exists) return FirstToken(name);
        if (file.Length > 2 * 1024 * 1024) throw new InvalidDataException("Command translation source exceeds limit.");
        if (!CommandIds.TryGetValue(scriptPath, out var cached) || cached.Modified != file.LastWriteTimeUtc || cached.Length != file.Length) {
          var ids = ScriptFeatureMetadata.ReadCommandI18nIds(File.ReadAllText(scriptPath));
          cached = new CachedCommandIds { Modified = file.LastWriteTimeUtc, Length = file.Length, Ids = ids };
          CommandIds[scriptPath] = cached;
        }
        if (cached.Ids.TryGetValue(title, out var id)) return id;
        foreach (var pair in cached.Ids)
          if (pair.Key.Contains(F.ftypesStr) && pair.Key.Replace(F.ftypesStr, F.GetTypes()) == title) return pair.Value;
        var matching = cached.Ids.Where(pair => pair.Key.Trim() == title.Trim()).Select(pair => pair.Value).Distinct().ToArray();
        if (matching.Length == 1) return matching[0];
        if (matching.Length > 1) return "";
      }
      return FirstToken(name);
    }

    /// <summary>Chooses requested text, the one-way Traditional Chinese fallback, English, then source.</summary>
    private static string Select(string source, string defaultLocale, IDictionary<string, string> translations, string locale) {
      var requested = I18n.NormalizeLocale(locale);
      if (TryText(translations, requested, out var value)) return value;
      if (requested == defaultLocale && !string.IsNullOrWhiteSpace(source)) return source;
      if (requested == "zh-TW") {
        if (TryText(translations, "zh-CN", out value)) return value;
        if (defaultLocale == "zh-CN" && !string.IsNullOrWhiteSpace(source)) return source;
      }
      if (TryText(translations, "en", out value)) return value;
      if (defaultLocale == "en" && !string.IsNullOrWhiteSpace(source)) return source;
      return source ?? "";
    }

    /// <summary>Reads one usable translation from a locale map.</summary>
    private static bool TryText(IDictionary<string, string> translations, string locale, out string value) {
      value = null;
      return translations != null && translations.TryGetValue(locale, out value) && !string.IsNullOrWhiteSpace(value);
    }

    /// <summary>Maps a compiler caller path to the copied resource beside the executable.</summary>
    private static string SourceResourcePath(string sourceFile) {
      var source = (sourceFile ?? "").Replace('\\', '/');
      var marker = "/fast/";
      var index = source.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
      if (index < 0) return "";
      var relative = source.Substring(index + marker.Length);
      var suffix = relative.EndsWith(".xaml.cs", StringComparison.OrdinalIgnoreCase) ? ".xaml.cs" : ".cs";
      if (!relative.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return "";
      relative = relative.Substring(0, relative.Length - suffix.Length) + ".i18n.yml";
      return Path.Combine(App.appPath, relative.Replace('/', Path.DirectorySeparatorChar));
    }

    /// <summary>Maps a Tool type to its source-adjacent companion resource, including legacy filenames.</summary>
    private static string TypeResourcePath(Type type) {
      // These legacy type names/namespaces differ from their source file locations.
      switch (type.FullName) {
        case "fast.CreateShortcut":
        case "getMousePoint.GetMousePointWindowMsg":
        case "getMousePoint.GetTopWindowMsg":
          return Path.Combine(App.appPath, "tools", type.Name + ".i18n.yml");
        case "fast.tools.PinyinEdit":
          return Path.Combine(App.appPath, "tools", "PinyinIEdit.i18n.yml");
        case "fast.tools.CountDown":
        case "fast.tools.CountDown5m":
        case "fast.tools.CountDown10m":
        case "fast.tools.CountDown15m":
        case "fast.tools.CountDown20m":
        case "fast.tools.CountDown30m":
          return Path.Combine(App.appPath, "tools", type.Name.Replace("CountDown", "CountDwon") + ".i18n.yml");
      }
      var relative = (type.Namespace ?? "").Replace('.', Path.DirectorySeparatorChar);
      if (relative == "fast") relative = "";
      else if (relative.StartsWith("fast" + Path.DirectorySeparatorChar, StringComparison.Ordinal)) relative = relative.Substring(5);
      return Path.Combine(App.appPath, relative, type.Name + ".i18n.yml");
    }

    /// <summary>Committed package resources invalidate even when size and timestamps match the old file.</summary>
    internal static void InvalidatePackageResources(IEnumerable<string> paths) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      lock (Sync) foreach (var path in paths) {
        Cache.Remove(path);
        CommandIds.Remove(path);
      }
    }
    /// <summary>Loads changed resources and retains the last valid parse during interrupted updates.</summary>
    private static Resource Load(string path) {
      using var packageRead = ScriptPackageHostBarrier.Read();
      if (path.Length == 0) return new Resource();
      string error = null;
      Resource result;
      lock (Sync) {
        var file = new FileInfo(path);
        var exists = file.Exists;
        var modified = exists ? file.LastWriteTimeUtc : DateTime.MinValue;
        var length = exists ? file.Length : 0;
        if (Cache.TryGetValue(path, out var cached) && cached.Exists == exists && cached.Modified == modified && cached.Length == length)
          return cached.Value;
        var next = new CachedResource { Exists = exists, Modified = modified, Length = length, Value = cached?.Value ?? new Resource() };
        if (exists) {
          try { next.Value = Parse(path); }
          catch (Exception ex) {
            next.Value = cached?.Value ?? new Resource();
            next.Error = $"i18n resource {path}: {ex.Message}";
          }
        }
        Cache[path] = next;
        error = next.Error;
        result = next.Value;
      }
      if (error != null) Log.Error(error);
      return result;
    }

    /// <summary>Parses text and command namespaces without requiring either one.</summary>
    private static Resource Parse(string path) {
      var yaml = new YamlStream();
      using (var reader = File.OpenText(path)) yaml.Load(reader);
      if (yaml.Documents.Count != 1 || !(yaml.Documents[0].RootNode is YamlMappingNode root))
        throw new InvalidDataException("Expected one YAML mapping.");
      var resource = new Resource();
      if (Get(root, "defaultLocale") is YamlScalarNode locale && !string.IsNullOrWhiteSpace(locale.Value))
        resource.DefaultLocale = NormalizeResourceLocale(locale.Value);
      ReadNamespace(Get(root, "text"), resource.Text);
      if (Get(root, "config") is YamlMappingNode config) {
        foreach (var pair in config.Children) {
          var field = Scalar(pair.Key);
          if (!(pair.Value is YamlMappingNode values)) throw new InvalidDataException("config field must be a mapping.");
          var entry = new CommandText();
          foreach (var value in values.Children) {
            var part = Scalar(value.Key);
            if (part == "label") ReadTranslations(value.Value, entry.Names);
            else if (part == "desc") ReadTranslations(value.Value, entry.Tips);
            else throw new InvalidDataException("Unknown config resource field.");
          }
          if (resource.Config.ContainsKey(field)) throw new InvalidDataException("Duplicate config resource field.");
          resource.Config.Add(field, entry);
        }
      } else if (Get(root, "config") != null) throw new InvalidDataException("config must be a mapping.");
      if (Get(root, "cmd") is YamlMappingNode commands) {
        foreach (var pair in commands.Children) {
          var id = Scalar(pair.Key);
          if (!(pair.Value is YamlMappingNode values)) throw new InvalidDataException($"cmd.{id} must be a mapping.");
          var command = new CommandText();
          foreach (var translation in values.Children) {
            var key = Scalar(translation.Key);
            if (key == "@tip") ReadTranslations(translation.Value, command.Tip);
            else if (key == "@tips") ReadTranslations(translation.Value, command.Tips);
            else if (key == "@desc") ReadTranslations(translation.Value, command.Description);
            else {
              var language = NormalizeResourceLocale(key);
              if (command.Names.ContainsKey(language)) throw new InvalidDataException($"Duplicate cmd locale: {id}.{key}.");
              command.Names.Add(language, Scalar(translation.Value));
            }
          }
          if (resource.Cmd.ContainsKey(id)) throw new InvalidDataException($"Duplicate cmd ID: {id}.");
          resource.Cmd.Add(id, command);
        }
      } else if (Get(root, "cmd") != null) throw new InvalidDataException("cmd must be a mapping.");
      if (resource.Cmd.Count > 0 && !I18n.IsSupportedLocale(resource.DefaultLocale))
        throw new InvalidDataException($"CMD defaultLocale {resource.DefaultLocale} is not supported.");
      return resource;
    }

    /// <summary>Reads one optional resource namespace.</summary>
    private static void ReadNamespace(YamlNode node, Dictionary<string, Dictionary<string, string>> target) {
      if (node == null) return;
      if (!(node is YamlMappingNode mapping)) throw new InvalidDataException("text must be a mapping.");
      foreach (var pair in mapping.Children) {
        var key = Scalar(pair.Key);
        var translations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        ReadTranslations(pair.Value, translations);
        if (target.ContainsKey(key)) throw new InvalidDataException($"Duplicate text key: {key}.");
        target.Add(key, translations);
      }
    }

    /// <summary>Reads locale values from a YAML mapping.</summary>
    private static void ReadTranslations(YamlNode node, Dictionary<string, string> target) {
      if (!(node is YamlMappingNode mapping)) throw new InvalidDataException("Translations must be a mapping.");
      foreach (var pair in mapping.Children) {
        var locale = NormalizeResourceLocale(Scalar(pair.Key));
        if (target.ContainsKey(locale)) throw new InvalidDataException($"Duplicate locale: {locale}.");
        target.Add(locale, Scalar(pair.Value));
      }
    }

    /// <summary>Gets a named child from a YAML mapping.</summary>
    private static YamlNode Get(YamlMappingNode mapping, string key) {
      mapping.Children.TryGetValue(new YamlScalarNode(key), out var value);
      return value;
    }

    /// <summary>Reads a scalar, preserving null as unavailable translation.</summary>
    private static string Scalar(YamlNode node) {
      if (!(node is YamlScalarNode value)) throw new InvalidDataException("Expected a YAML scalar.");
      return value.Value;
    }

    /// <summary>Canonicalizes declared resource locales without rejecting future languages.</summary>
    private static string NormalizeResourceLocale(string locale) {
      var value = (locale ?? "").Trim().Replace('_', '-');
      if (value.Length == 0) throw new InvalidDataException("Locale cannot be empty.");
      if (value.Equals("zh-CN", StringComparison.OrdinalIgnoreCase) || value.Equals("zh-SG", StringComparison.OrdinalIgnoreCase) || value.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
      if (value.Equals("zh-TW", StringComparison.OrdinalIgnoreCase) || value.Equals("zh-HK", StringComparison.OrdinalIgnoreCase) || value.Equals("zh-MO", StringComparison.OrdinalIgnoreCase) || value.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)) return "zh-TW";
      return value.Split('-')[0].ToLowerInvariant();
    }
  }
}
