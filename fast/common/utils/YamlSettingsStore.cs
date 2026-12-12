using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System;

public sealed class YamlSettingStore : IDisposable
{
    public Setting Current { get { _rw.EnterReadLock(); try { return _cur; } finally { _rw.ExitReadLock(); } } }
    public event Action<Setting> Changed;

    readonly string _path;
    readonly FileSystemWatcher _w;
    readonly Timer _debounce;
    readonly ReaderWriterLockSlim _rw = new();
    readonly IDeserializer _des;
    readonly ISerializer _ser;

    Setting _cur = new();
    byte[] _lastFile = Array.Empty<byte>();
    byte[] _lastWrite = Array.Empty<byte>();

    public YamlSettingStore(string path)
    {
        _path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);

        _des = new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).IgnoreUnmatchedProperties().Build();
        _ser = new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance).Build();

        Load();

        _debounce = new Timer(_ => SafeReload(), null, Timeout.Infinite, Timeout.Infinite);
        _w = new FileSystemWatcher(Path.GetDirectoryName(_path)!, Path.GetFileName(_path))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
        };
        _w.Changed += OnFs;
        _w.Created += OnFs;
        _w.Renamed += OnFs;
        _w.EnableRaisingEvents = true;
    }

    void OnFs(object s, FileSystemEventArgs e) => _debounce.Change(300, Timeout.Infinite);

    void SafeReload() { try { Load(); } catch { } }

    void Load()
    {
        if (!File.Exists(_path)) { Save(_cur); return; }
        var (text, hash) = ReadWithShare(_path);
        if (hash.SequenceEqual(_lastWrite) || hash.SequenceEqual(_lastFile)) return;

        var model = _des.Deserialize<Setting>(Regex.Replace(text, "\r\n|\r|\n", "\n")) ?? new Setting();
        _rw.EnterWriteLock();
        try { _cur = model; _lastFile = hash; } finally { _rw.ExitWriteLock(); }
        Changed?.Invoke(Current);
    }

    public void Update(Action<Setting> mut)
    {
        _rw.EnterWriteLock();
        try { var s = _cur; mut(s); _cur = s; Save(_cur); } finally { _rw.ExitWriteLock(); }
        Changed?.Invoke(Current);
    }

    void Save(Setting s)
    {
        var yaml = _ser.Serialize(s);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, yaml, new UTF8Encoding(false));
        ReplaceFile(tmp, _path);
        _lastWrite = HashFile(_path);
        _lastFile = _lastWrite.ToArray();
    }

    static (string, byte[]) ReadWithShare(string p)
    {
        using var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs, Encoding.UTF8, true);
        var t = sr.ReadToEnd();
        fs.Position = 0;
        var h = SHA256.Create().ComputeHash(fs);
        return (t, h);
    }

    static void ReplaceFile(string src, string dst)
    {
        var bak = dst + ".bak";
#if NETFRAMEWORK
        if (File.Exists(dst)) File.Delete(dst);
        File.Move(src, dst);
#else
        if (File.Exists(dst)) { File.Replace(src, dst, bak, true); try { File.Delete(bak); } catch { } }
        else {
          if (File.Exists(dst))
          {
            File.Delete(dst);
          }
          File.Move(src, dst);
        }
#endif
        try { if (File.Exists(src)) File.Delete(src); } catch { }
    }

    static byte[] HashFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return SHA256.Create().ComputeHash(fs);
    }

    public void Dispose() { _w.EnableRaisingEvents = false; _w.Dispose(); _debounce.Dispose(); _rw.Dispose(); }
}

