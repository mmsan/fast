using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace fast {
  /// <summary>Reads and updates only the five supported Windows keyboard scan-code mappings.</summary>
  internal static class KeyboardScancodeMap {
    internal const string RegistryPath = @"SYSTEM\CurrentControlSet\Control\Keyboard Layout";
    internal const string ValueName = "Scancode Map";
    internal static readonly ushort[] Sources = { 0x003A, 0xE038, 0xE01D, 0xE05D, 0xE05C };
    internal static readonly ushort[] Targets = { 0x0076, 0x006E, 0x006D, 0x006B, 0x006A };
    internal static readonly ushort[] LegacyTargets = { 0x0064, 0x0065, 0x0066, 0x0068, 0x0069 };

    internal static bool IsManagedTarget(int index, ushort target) => target == Targets[index] || target == LegacyTargets[index];

    /// <summary>Reads the machine-wide value without changing the registry.</summary>
    internal static byte[] Read() {
      using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
      using (var key = root.OpenSubKey(RegistryPath)) {
        var value = key?.GetValue(ValueName);
        if (value == null) return null;
        if (key.GetValueKind(ValueName) != RegistryValueKind.Binary || !(value is byte[] bytes))
          throw new InvalidDataException("Scancode Map must be REG_BINARY.");
        Decode(bytes);
        return bytes;
      }
    }

    /// <summary>Validates a scan-code map, including the known legacy preset's incorrect count.</summary>
    internal static Dictionary<ushort, ushort> Decode(byte[] bytes) {
      var result = new Dictionary<ushort, ushort>();
      if (bytes == null) return result;
      if (bytes.Length < 16 || bytes.Length > 4096 || bytes.Length % 4 != 0 ||
          bytes.Take(8).Any(value => value != 0) || BitConverter.ToUInt32(bytes, bytes.Length - 4) != 0)
        throw new InvalidDataException("Invalid Scancode Map.");
      for (var offset = 12; offset < bytes.Length - 4; offset += 4) {
        var source = BitConverter.ToUInt16(bytes, offset + 2);
        if (source == 0 || result.ContainsKey(source)) throw new InvalidDataException("Duplicate or empty scan code.");
        result.Add(source, BitConverter.ToUInt16(bytes, offset));
      }
      var count = BitConverter.ToUInt32(bytes, 8);
      var legacyPreset = count == 5 && result.Count == Sources.Length &&
        Sources.Select((source, index) => result.TryGetValue(source, out var target) && target == LegacyTargets[index]).All(value => value);
      if (count != result.Count + 1 && !legacyPreset) throw new InvalidDataException("Invalid Scancode Map count.");
      return result;
    }

    /// <summary>Encodes the complete map with a count that includes the terminating entry.</summary>
    internal static byte[] Encode(Dictionary<ushort, ushort> values) {
      if (values.Count == 0) return null;
      var bytes = new byte[16 + values.Count * 4];
      Array.Copy(BitConverter.GetBytes(values.Count + 1), 0, bytes, 8, 4);
      var offset = 12;
      foreach (var pair in values) {
        Array.Copy(BitConverter.GetBytes(pair.Value), 0, bytes, offset, 2);
        Array.Copy(BitConverter.GetBytes(pair.Key), 0, bytes, offset + 2, 2);
        offset += 4;
      }
      Decode(bytes);
      return bytes;
    }

    /// <summary>Compares raw values, distinguishing an absent value from an empty map.</summary>
    internal static bool Equal(byte[] left, byte[] right) {
      return left == null ? right == null : right != null && left.SequenceEqual(right);
    }

    /// <summary>Compares supported mappings regardless of entry order or unrelated registry edits.</summary>
    internal static bool ManagedEqual(byte[] left, byte[] right) {
      var before = Decode(left);
      var after = Decode(right);
      return Sources.All(source => {
        var hadSource = before.TryGetValue(source, out var oldTarget);
        var hasSource = after.TryGetValue(source, out var newTarget);
        return hadSource == hasSource && (!hadSource || oldTarget == newTarget);
      });
    }

    /// <summary>Writes a bounded keyboard-only change after checking for concurrent registry edits.</summary>
    internal static void Apply(byte[] expected, byte[] desired) {
      var before = Decode(expected);
      var after = Decode(desired);
      foreach (var source in before.Keys.Union(after.Keys).Except(Sources)) {
        if (!before.TryGetValue(source, out var oldTarget) || !after.TryGetValue(source, out var newTarget) || oldTarget != newTarget)
          throw new InvalidDataException("Only supported keyboard mappings may change.");
      }
      using (var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
      using (var key = root.OpenSubKey(RegistryPath, true)) {
        if (key == null) throw new IOException("Keyboard Layout registry key is unavailable.");
        if (!Equal(Read(), expected)) throw new InvalidOperationException("Keyboard mappings changed in another program.");
        if (desired == null) key.DeleteValue(ValueName, false);
        else key.SetValue(ValueName, desired, RegistryValueKind.Binary);
        key.Flush();
      }
    }
  }
}
