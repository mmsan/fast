using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;

namespace fast {
  /// <summary>YAML whole values use bounded JSON-compatible storage, without a business schema.</summary>
  internal static class ScriptYamlConfiguration {
    internal const int MaxBytes = 128 * 1024, MaxDepth = 32, MaxNodes = 10000, MaxString = 32768;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly HashSet<string> UnsafeKeys = new HashSet<string>(new[] { "__proto__", "constructor", "prototype" }, StringComparer.Ordinal);

    internal static JToken Parse(string text) {
      if (text == null || Utf8.GetByteCount(text) > MaxBytes || text.IndexOf('\0') >= 0)
        throw new InvalidDataException("YAML exceeds the storage limit.");
      try {
        var parser = new Parser(new StringReader(text));
        var documents = 0; var depth = 0; var nodes = 0;
        while (parser.MoveNext()) {
          if (parser.Current is DocumentStart && ++documents > 1) throw new InvalidDataException("Use one YAML document.");
          if (parser.Current is AnchorAlias) throw new InvalidDataException("YAML aliases are outside the storage safety limits.");
          if (parser.Current is MappingStart || parser.Current is SequenceStart) {
            if (++depth > MaxDepth) throw new InvalidDataException("YAML nesting exceeds the storage limit.");
          } else if (parser.Current is MappingEnd || parser.Current is SequenceEnd) depth--;
          if (++nodes > MaxNodes * 3) throw new InvalidDataException("YAML exceeds the storage limit.");
        }
        var parsed = new DeserializerBuilder().WithDuplicateKeyChecking()
          .WithAttemptingUnquotedStringTypeDeserialization().Build().Deserialize<object>(text);
        var count = 0;
        var value = JsonValue(parsed, 0, ref count);
        if (!Accepts(value)) throw new InvalidDataException("YAML exceeds the JSON storage safety limits.");
        return value;
      } catch (YamlException error) {
        throw new InvalidDataException("Invalid YAML at line " + (error.Start.Line + 1).ToString(CultureInfo.InvariantCulture) +
          ", column " + (error.Start.Column + 1).ToString(CultureInfo.InvariantCulture) + ".");
      } catch (Exception error) when (error is ArgumentException || error is OverflowException || error is JsonException) {
        throw new InvalidDataException("YAML cannot be represented safely in JSON storage.");
      }
    }

    internal static bool Accepts(JToken value) {
      try {
        var nodes = 0;
        return Valid(value, 0, ref nodes) && Utf8.GetByteCount(value.ToString(Formatting.None)) <= MaxBytes;
      } catch (Exception error) when (error is ArgumentException || error is OverflowException || error is JsonException) { return false; }
    }

    internal static string Format(JToken value) {
      value = value ?? JValue.CreateNull();
      if (!Accepts(value)) throw new InvalidDataException("YAML exceeds the storage limit.");
      return new SerializerBuilder().Build().Serialize(Plain(value));
    }

    private static bool Valid(JToken value, int depth, ref int nodes) {
      if (value == null || depth > MaxDepth || ++nodes > MaxNodes) return false;
      if (value is JObject map) {
        foreach (var p in map.Properties()) {
          if (p.Name.Length > MaxString || p.Name.IndexOf('\0') >= 0 || UnsafeKeys.Contains(p.Name) || !Valid(p.Value, depth + 1, ref nodes)) return false;
        }
        return true;
      }
      if (value is JArray array) { foreach (var item in array) if (!Valid(item, depth + 1, ref nodes)) return false; return true; }
      if (value.Type == JTokenType.Null || value.Type == JTokenType.Boolean) return true;
      if (value.Type == JTokenType.String) return value.Value<string>().Length <= MaxString && value.Value<string>().IndexOf('\0') < 0;
      if (value.Type == JTokenType.Integer || value.Type == JTokenType.Float) {
        var number = value.Value<double>(); return !double.IsNaN(number) && !double.IsInfinity(number);
      }
      return false;
    }

    private static JToken JsonValue(object value, int depth, ref int nodes) {
      if (depth > MaxDepth || ++nodes > MaxNodes) throw new InvalidDataException("YAML exceeds the storage limit.");
      if (value == null) return JValue.CreateNull();
      if (value is string text) return new JValue(text);
      if (value is bool boolean) return new JValue(boolean);
      if (value is IDictionary mapping) {
        var result = new JObject();
        foreach (DictionaryEntry pair in mapping) {
          if (!(pair.Key is string key) || result.Property(key) != null) throw new InvalidDataException("JSON storage requires distinct string mapping keys.");
          result.Add(key, JsonValue(pair.Value, depth + 1, ref nodes));
        }
        return result;
      }
      if (value is IEnumerable sequence) {
        var result = new JArray(); foreach (var item in sequence) result.Add(JsonValue(item, depth + 1, ref nodes)); return result;
      }
      var type = Type.GetTypeCode(value.GetType());
      if (type >= TypeCode.SByte && type <= TypeCode.Decimal) return new JValue(value);
      throw new InvalidDataException("YAML value is outside JSON storage limits.");
    }

    private static object Plain(JToken value) {
      if (value is JObject map) return map.Properties().ToDictionary(p => p.Name, p => Plain(p.Value), StringComparer.Ordinal);
      if (value is JArray array) return array.Select(Plain).ToArray();
      return value.Type == JTokenType.Null ? null : ((JValue)value).Value;
    }
  }
}
