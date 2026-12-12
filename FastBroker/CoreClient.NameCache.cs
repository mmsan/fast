using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using FastContracts;

namespace FastBroker {
  public static partial class CoreClient {
    [ThreadStatic] private static NameParseCache nameParseCache;

    /// <summary>Enables a bounded, load-scoped cache; failures leave ordinary parsing available.</summary>
    public static NameParseCache BeginNameParseCache(string path, string searchLocale = "zh-CN") {
      if (nameParseCache != null) throw new InvalidOperationException("Name cache is already active.");
      var cache = new NameParseCache(path, searchLocale);
      nameParseCache = cache;
      return cache;
    }

    /// <summary>Caches validated name metadata only, never expanded Pinyin indexes or execution data.</summary>
    public sealed class NameParseCache : IDisposable {
      private const int MaxBytes = 8 * 1024 * 1024;
      private const int MaxEntryBytes = 64 * 1024;
      private readonly string path;
      private readonly Dictionary<string, byte[]> saved = new Dictionary<string, byte[]>();
      private readonly Dictionary<string, byte[]> used = new Dictionary<string, byte[]>();
      private string identity;
      private readonly string searchLocale;
      private int dictionaryRevision;
      private int retainedBytes;
      private bool disposed;
      public int Hits { get; private set; }
      public int Misses { get; private set; }
      public int Failures { get; private set; }
      public long FileBytes { get; private set; }

      /// <summary>Binds the file to the actual parser binary, validation code and dictionary state.</summary>
      internal NameParseCache(string path, string searchLocale) {
        if (!SearchLocaleRules.IsValid(searchLocale, SearchLocaleRules.CurrentVersion))
          throw new ArgumentException("Invalid search locale.", nameof(searchLocale));
        this.path = path;
        this.searchLocale = searchLocale ?? "zh-CN";
        bool identityReady = false;
        try {
          lock (Gate) {
            using (var hash = SHA256.Create())
            using (var stream = File.OpenRead(Path.Combine(root, "FastGoToCore.exe"))) {
              identity = Convert.ToBase64String(hash.ComputeHash(stream)) + ":" +
                typeof(CoreClient).Module.ModuleVersionId + ":" + typeof(CommandModelRequest).Module.ModuleVersionId;
            }
            identity += ":" + this.searchLocale + ":" + SearchLocaleRules.CurrentVersion;
            var chineseAssets = this.searchLocale == "zh-CN" || this.searchLocale == "zh-TW";
            // File hashes cover both resource content and implementation versions without loading assemblies.
            var localeAssets = chineseAssets ? new[] { "ChnCharInfo.dll", "pinyin/first-level.data", "pinyin/other-level.data", "pinyin/tone-words-default.data" } :
              this.searchLocale == "ja" ? new[] {
                "FastGoTo.Japanese.Kuromoji.dll", "J2N.dll", "Lucene.Net.Analysis.Common.dll", "Lucene.Net.dll",
                "Microsoft.Extensions.Configuration.Abstractions.dll", "Microsoft.Extensions.Primitives.dll",
                "System.Buffers.dll", "System.Memory.dll", "System.Numerics.Vectors.dll", "System.Runtime.CompilerServices.Unsafe.dll"
              } : Array.Empty<string>();
            foreach (var asset in localeAssets) {
              var assetRoot = string.Equals(asset, "FastGoTo.Japanese.Kuromoji.dll", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(japaneseSearchRoot) &&
                File.Exists(Path.Combine(japaneseSearchRoot, asset)) ? japaneseSearchRoot : root;
              using (var hash = SHA256.Create())
              using (var stream = File.OpenRead(Path.Combine(assetRoot, asset)))
                identity += ":" + Convert.ToBase64String(hash.ComputeHash(stream));
            }
            identity += ":" + System.Globalization.CultureInfo.CurrentCulture.Name;
            using (var hash = SHA256.Create()) {
              foreach (var bytes in pinyinReplay) hash.TransformBlock(bytes, 0, bytes.Length, null, 0);
              hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
              identity += ":" + Convert.ToBase64String(hash.Hash);
            }
            dictionaryRevision = pinyinCacheRevision;
          }
          identityReady = true;
          if (!File.Exists(path)) return;
          FileBytes = new FileInfo(path).Length;
          if (FileBytes > MaxBytes) throw new InvalidDataException();
          using (var file = File.OpenRead(path))
          using (var gzip = new GZipStream(file, CompressionMode.Decompress))
          using (var reader = new BinaryReader(gzip)) {
            if (reader.ReadInt32() != 1) return;
            // Fixed-size fingerprints prevent unbounded string allocation from a damaged file.
            var expected = Fingerprint(System.Text.Encoding.UTF8.GetBytes(identity));
            if (!ReadExact(reader, 32).SequenceEqual(expected)) return;
            var count = reader.ReadInt32();
            if (count < 0 || count > 10000) throw new InvalidDataException();
            int total = 0;
            for (int i = 0; i < count; i++) {
              var key = Convert.ToBase64String(ReadExact(reader, 32));
              var length = reader.ReadInt32();
              if (length < 0 || length > MaxEntryBytes || (total += length + 36) > MaxBytes)
                throw new InvalidDataException();
              saved.Add(key, ReadExact(reader, length));
            }
            if (gzip.ReadByte() != -1) throw new InvalidDataException();
          }
        } catch {
          Failures++;
          saved.Clear();
          if (!identityReady) identity = null;
        }
      }

      /// <summary>Hashes every parsing input; dictionary edits during this scope disable reuse.</summary>
      internal string Key(CommandModelRequest request) {
        if (identity == null || dictionaryRevision != pinyinCacheRevision ||
            (request.SearchLocale ?? "zh-CN") != searchLocale || request.SearchRuleVersion != SearchLocaleRules.CurrentVersion) return null;
        return Convert.ToBase64String(Fingerprint(ContractJson.Encode(request)));
      }

      /// <summary>Returns a fresh DTO and revalidates its provenance as for a live Core response.</summary>
      internal CommandModelResponse Read(CommandModelRequest request, string key) {
        if (key != null && saved.TryGetValue(key, out var bytes)) {
          try {
            var value = ContractJson.Decode<CommandModelResponse>(bytes);
            ValidateParsedName(request, value);
            Keep(key, bytes);
            Hits++;
            return value;
          } catch {
            Failures++;
            saved.Remove(key);
          }
        }
        Misses++;
        return null;
      }

      /// <summary>Retains bounded serialized snapshots, so subsequent command edits cannot alter them.</summary>
      internal void Write(string key, CommandModelResponse response) {
        if (key == null) return;
        try { Keep(key, ContractJson.Encode(response)); }
        catch { Failures++; }
      }

      /// <summary>Keeps only entries used in this load and drops stale definitions on the next save.</summary>
      private void Keep(string key, byte[] bytes) {
        if (used.ContainsKey(key) || bytes.Length > MaxEntryBytes || used.Count >= 10000 ||
            retainedBytes + bytes.Length + 36 > MaxBytes) return;
        used.Add(key, bytes);
        retainedBytes += bytes.Length + 36;
      }

      /// <summary>Atomically replaces derived cache data and always releases the thread-local scope.</summary>
      public void Dispose() {
        if (disposed) return;
        disposed = true;
        nameParseCache = null;
        string temporary = null;
        try {
          if (identity == null || dictionaryRevision != pinyinCacheRevision) return;
          Directory.CreateDirectory(Path.GetDirectoryName(path));
          temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
          using (var file = File.Create(temporary))
          using (var gzip = new GZipStream(file, CompressionMode.Compress))
          using (var writer = new BinaryWriter(gzip)) {
            writer.Write(1);
            writer.Write(Fingerprint(System.Text.Encoding.UTF8.GetBytes(identity)));
            writer.Write(used.Count);
            foreach (var pair in used) {
              writer.Write(Convert.FromBase64String(pair.Key));
              writer.Write(pair.Value.Length);
              writer.Write(pair.Value);
            }
          }
          if (new FileInfo(temporary).Length > MaxBytes) throw new InvalidDataException();
          if (File.Exists(path)) File.Replace(temporary, path, null);
          else File.Move(temporary, path);
          FileBytes = new FileInfo(path).Length;
        } catch { Failures++; }
        finally {
          saved.Clear();
          used.Clear();
          if (temporary != null) {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch { Failures++; }
          }
        }
      }

      /// <summary>Reads one explicitly bounded binary field without accepting truncated data.</summary>
      private static byte[] ReadExact(BinaryReader reader, int length) {
        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        return bytes;
      }

      /// <summary>Computes a fixed-size identity for source inputs or parser versions.</summary>
      private static byte[] Fingerprint(byte[] bytes) {
        using (var hash = SHA256.Create()) return hash.ComputeHash(bytes);
      }
    }
  }
}
