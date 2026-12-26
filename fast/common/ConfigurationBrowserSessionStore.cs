using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace fast {
  /// <summary>Feature-owned CurrentUser DPAPI ledger; never uses settings, vault or Core protectors.</summary>
  internal sealed class ConfigurationBrowserSessionStore {
    internal sealed class Record {
      internal string TokenHash, CsrfHash, Origin;
      internal string WindowId = "", Entry = "";
      internal long ExpiresAt, Deadline, Epoch;
      internal bool Active;
    }
    internal sealed class State {
      internal string Scope = "";
      internal long Epoch = 1, Revision, ObservedUtc, ObservedUptime;
      internal bool Rejected, Dirty;
      internal readonly Dictionary<string, Record> Records = new Dictionary<string, Record>();
    }
    private const int MaxBytes = 65536;
    private const string Purpose = "Fast.ConfigurationBrowserRecovery.v1";
    private readonly object gate = new object();
    private readonly string path, sid;
    private readonly Func<byte[], byte[]> protect, unprotect;
    private readonly Action<string, bool> secureDirectory;

    internal static ConfigurationBrowserSessionStore CreateDefault() {
      var sid = WindowsIdentity.GetCurrent().User.Value;
      var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FastGoTo", "ConfigurationBrowserRecovery", "leases-v1.bin");
      return new ConfigurationBrowserSessionStore(path, sid);
    }
    // Explicit path/protection seams are for isolated synthetic tests only; no RPC can choose them.
    internal ConfigurationBrowserSessionStore(string path, string sid, Func<byte[], byte[]> protect = null,
        Func<byte[], byte[]> unprotect = null, Action<string, bool> secureDirectory = null) {
      this.path = Path.GetFullPath(path); this.sid = sid;
      var entropy = Encoding.UTF8.GetBytes(Purpose + "\n" + sid + "\n" + this.path.ToUpperInvariant());
      this.protect = protect ?? (plain => ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser));
      this.unprotect = unprotect ?? (cipher => ProtectedData.Unprotect(cipher, entropy, DataProtectionScope.CurrentUser));
      this.secureDirectory = secureDirectory ?? SecureDirectory;
    }
    internal T Transaction<T>(bool enrollment, Func<State, T> operation) {
      lock (gate) {
        var directory = Path.GetDirectoryName(path);
        if (!Directory.Exists(directory) && !enrollment) return operation(new State());
        secureDirectory(directory, enrollment);
        RejectLink(path); RejectLink(path + ".lock");
        // Reload under an interprocess lock so a stale Host instance cannot undo logout.
        using (var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) {
          var state = Load();
          var result = operation(state);
          if (state.Dirty && !state.Rejected) Save(state);
          return result;
        }
      }
    }
    private State Load() {
      if (!File.Exists(path)) return new State();
      byte[] cipher = null, plain = null;
      try {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
          if (stream.Length < 1 || stream.Length > MaxBytes) throw new InvalidDataException();
          cipher = new byte[(int)stream.Length];
          var offset = 0;
          while (offset < cipher.Length) { var count = stream.Read(cipher, offset, cipher.Length - offset); if (count == 0) throw new EndOfStreamException(); offset += count; }
        }
        plain = unprotect(cipher);
        if (plain == null || plain.Length > MaxBytes) throw new InvalidDataException();
        using (var stream = new MemoryStream(plain, false)) using (var reader = new BinaryReader(stream, new UTF8Encoding(false, true))) {
          var format = reader.ReadInt32();
          if ((format != 1 && format != 2 && format != 3 && format != 4) || Text(reader, 128) != Purpose || Text(reader, 256) != sid) throw new InvalidDataException();
          var state = new State { Scope = Text(reader, 32768), Epoch = reader.ReadInt64(), Revision = reader.ReadInt64(),
            ObservedUtc = reader.ReadInt64(), ObservedUptime = reader.ReadInt64() };
          var count = reader.ReadInt32();
          if (count < 0 || count > 32 || state.Epoch < 1 || state.Revision < 1 || state.ObservedUtc < 1 || state.ObservedUptime < 0)
            throw new InvalidDataException();
          for (var i = 0; i < count; i++) {
            var record = new Record { TokenHash = Text(reader, 44), CsrfHash = Text(reader, 44), Origin = Text(reader, 256),
              ExpiresAt = reader.ReadInt64(), Deadline = reader.ReadInt64(), Epoch = reader.ReadInt64() };
            if (format >= 2) record.WindowId = Text(reader, 64);
            if (format >= 3) record.Entry = Text(reader, 32);
            if (format >= 4) record.Active = reader.ReadBoolean();
            if ((record.Entry != "" && record.Entry != "apiDevices" && record.Entry != "items") || (record.Entry != "" && record.WindowId == "") || !Hash(record.TokenHash) || !Hash(record.CsrfHash) || !ConfigurationBrowserSessions.ValidOrigin(record.Origin) ||
                string.IsNullOrEmpty(state.Scope) || record.Epoch != state.Epoch || record.ExpiresAt <= 0 || record.Deadline < 0 ||
                record.ExpiresAt - state.ObservedUtc > 300000 || record.Deadline - state.ObservedUptime > 300000 ||
                (record.WindowId != "" && !System.Text.RegularExpressions.Regex.IsMatch(record.WindowId, "^[a-f0-9]{64}$")) || state.Records.ContainsKey(record.TokenHash))
              throw new InvalidDataException();
            state.Records.Add(record.TokenHash, record);
          }
          if (stream.Position != stream.Length) throw new InvalidDataException();
          return state;
        }
      } catch (CryptographicException) { return new State { Rejected = true }; }
        catch (InvalidDataException) { return new State { Rejected = true }; }
        catch (EndOfStreamException) { return new State { Rejected = true }; }
        catch (DecoderFallbackException) { return new State { Rejected = true }; }
        catch (FormatException) { return new State { Rejected = true }; }
      finally { Clear(cipher); Clear(plain); }
    }
    private void Save(State state) {
      byte[] plain = null, cipher = null, check = null;
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        using (var stream = new MemoryStream()) {
          using (var writer = new BinaryWriter(stream, new UTF8Encoding(false, true), true)) {
            writer.Write(4); writer.Write(Purpose); writer.Write(sid); writer.Write(state.Scope); writer.Write(state.Epoch);
            writer.Write(checked(state.Revision + 1)); writer.Write(state.ObservedUtc); writer.Write(state.ObservedUptime); writer.Write(state.Records.Count);
            foreach (var record in state.Records.Values) {
              writer.Write(record.TokenHash); writer.Write(record.CsrfHash); writer.Write(record.Origin);
              writer.Write(record.ExpiresAt); writer.Write(record.Deadline); writer.Write(record.Epoch);
              writer.Write(record.WindowId); writer.Write(record.Entry); writer.Write(record.Active);
            }
          }
          plain = stream.ToArray();
        }
        if (plain.Length > MaxBytes) throw new InvalidDataException();
        cipher = protect(plain);
        if (cipher == null || cipher.Length > MaxBytes) throw new InvalidDataException();
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough)) {
          stream.Write(cipher, 0, cipher.Length); stream.Flush(true);
        }
        check = unprotect(File.ReadAllBytes(temporary));
        if (!Equal(plain, check)) throw new CryptographicException();
        if (File.Exists(path)) File.Replace(temporary, path, null); else File.Move(temporary, path);
      } finally { Clear(plain); Clear(cipher); Clear(check); if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private void SecureDirectory(string directory, bool create) {
      for (var parent = new DirectoryInfo(directory); parent != null; parent = parent.Parent) RejectLink(parent.FullName);
      var user = new SecurityIdentifier(sid);
      if (!Directory.Exists(directory)) {
        if (!create) throw new IOException("Browser recovery store unavailable");
        var acl = new DirectorySecurity(); acl.SetOwner(user); acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
          InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(directory, acl);
      }
      var security = Directory.GetAccessControl(directory);
      if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected) throw new UnauthorizedAccessException();
      foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        if (rule.AccessControlType == AccessControlType.Allow && !user.Equals(rule.IdentityReference)) throw new UnauthorizedAccessException();
    }
    private static void RejectLink(string target) {
      if ((File.Exists(target) || Directory.Exists(target)) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
        throw new UnauthorizedAccessException();
    }
    private static string Text(BinaryReader reader, int max) {
      var value = reader.ReadString(); if (value.Length > max) throw new InvalidDataException(); return value;
    }
    private static bool Hash(string value) {
      try { return value.Length == 44 && Convert.FromBase64String(value).Length == 32; } catch (FormatException) { return false; }
    }
    private static bool Equal(byte[] left, byte[] right) {
      if (right == null || left.Length != right.Length) return false;
      var different = 0; for (var i = 0; i < left.Length; i++) different |= left[i] ^ right[i]; return different == 0;
    }
    private static void Clear(byte[] data) { if (data != null) Array.Clear(data, 0, data.Length); }
  }
}
