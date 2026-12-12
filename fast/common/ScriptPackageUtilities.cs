using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace fast {
  internal sealed class ScriptPackageUtilityBinding {
    internal string Name, Export, RelativePath;
  }

  /// <summary>Validates the fixed private facade binding inventory.</summary>
  internal static class ScriptPackageUtilities {
    private static readonly HashSet<string> Denied = new HashSet<string>(new[] { "default", "prototype", "constructor", "__proto__" }, StringComparer.Ordinal);

    /// <summary>Rejects unsafe or ambiguous JavaScript property and export identifiers.</summary>
    internal static bool Identifier(string value) {
      return value != null && value.Length <= 128 && Regex.IsMatch(value, @"^[A-Za-z_$][A-Za-z0-9_$]*$", RegexOptions.CultureInvariant) && !Denied.Contains(value);
    }

    /// <summary>Converts a validated binding to its public manifest form.</summary>
    internal static JObject Json(ScriptPackageUtilityBinding binding) {
      return new JObject { ["name"] = binding.Name, ["export"] = binding.Export, ["path"] = binding.RelativePath };
    }

    /// <summary>Parses bounded and exact utility metadata without executing package code.</summary>
    internal static List<ScriptPackageUtilityBinding> Parse(JArray items) {
      if (items == null || items.Count > ScriptPackageService.MaxEntries) throw new InvalidDataException("Invalid package utility inventory.");
      var names = new HashSet<string>(StringComparer.Ordinal);
      var result = new List<ScriptPackageUtilityBinding>();
      foreach (var token in items) {
        var item = token as JObject;
        if (item == null || item.Count != 3 || item.Properties().Any(p => !new[] { "name", "export", "path" }.Contains(p.Name, StringComparer.Ordinal)) ||
            item["name"]?.Type != JTokenType.String || item["export"]?.Type != JTokenType.String || item["path"]?.Type != JTokenType.String)
          throw new InvalidDataException("Invalid package utility binding.");
        var binding = new ScriptPackageUtilityBinding { Name = (string)item["name"], Export = (string)item["export"], RelativePath = (string)item["path"] };
        if (!Identifier(binding.Name) || !Identifier(binding.Export) || !names.Add(binding.Name)) throw new InvalidDataException("Invalid or duplicate package utility binding.");
        ScriptPackageService.ValidatePath(binding.RelativePath);
        if (!ScriptPackageService.IsCode(binding.RelativePath) || ScriptPackageService.IsFeature(binding.RelativePath)) throw new InvalidDataException("Package utility must reference a private helper.");
        result.Add(binding);
      }
      return result;
    }

    /// <summary>Verify every binding identifies a dependency and a statically declared export.</summary>
    internal static void Validate(IEnumerable<ScriptPackageUtilityBinding> bindings, IEnumerable<ScriptPackageEntry> entries) {
      var parsed = Parse(new JArray(bindings.Select(Json)));
      foreach (var binding in parsed) {
        var file = entries.SingleOrDefault(entry => entry.RelativePath == binding.RelativePath && entry.Kind == "dependency");
        if (file == null || ScriptFeatureMetadata.ReadPackageExports(ScriptPackageService.DecodeText(file.Bytes)).Count(export => export.Name == binding.Export && export.Specifier == null) != 1)
          throw new InvalidDataException("Package utility export is missing or invalid.");
      }
    }
  }
}
