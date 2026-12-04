using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace FastLocalBridge {
  /// <summary>Shares nonsecret discovery and bounded, OS-identified pipe transport with the native helper.</summary>
  internal static class LocalBridgePipe {
    internal const int Limit = 16 * 1024;
    internal static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    internal static readonly string DirectoryPath = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo", "BrowserBridge", "Native");
    internal static readonly string DescriptorPath = Path.Combine(DirectoryPath, "bridge-host-v2.json");
    internal static readonly string PipeName = "FastGoTo.Bridge.v2." + WindowsIdentity.GetCurrent().User.Value +
      "." + Process.GetCurrentProcess().SessionId;

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>Publishes only this live Host's public pipe and executable identity.</summary>
    internal static void Publish() {
      PrepareDirectory();
      using (var process = Process.GetCurrentProcess()) {
        AtomicWrite(DescriptorPath, Encode(new {
          version = 2, pipe = PipeName, pid = process.Id, executable = ProcessImage((uint)process.Id)
        }));
      }
    }

    /// <summary>Exchanges one frame only with the Host image identified on this exact pipe handle.</summary>
    internal static Dictionary<string, object> Exchange(object request) {
      AssertNoReparse(DescriptorPath);
      AssertPrivateSecurity(File.GetAccessControl(DescriptorPath, AccessControlSections.Owner | AccessControlSections.Access));
      var info = new FileInfo(DescriptorPath);
      if (info.Length == 0 || info.Length > Limit) throw new InvalidDataException();
      var descriptor = Decode(File.ReadAllBytes(DescriptorPath));
      if (!HasKeys(descriptor, "version", "pipe", "pid", "executable") || !(descriptor["version"] is int version) || version != 2 ||
          !(descriptor["pid"] is int pid) || pid <= 0 || (string)descriptor["pipe"] != PipeName ||
          !(descriptor["executable"] is string executable) || !IsLocalPath(executable) ||
          !string.Equals(Path.GetFileName(executable), "FastGoTo.exe", StringComparison.OrdinalIgnoreCase))
        throw new InvalidDataException();
      AssertNoReparse(executable);
      using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous,
        TokenImpersonationLevel.Identification)) {
        pipe.Connect(1000);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var peer) || peer != (uint)pid ||
            !string.Equals(ProcessImage(peer), Path.GetFullPath(executable), StringComparison.OrdinalIgnoreCase))
          throw new UnauthorizedAccessException();
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        using (deadline.Token.Register(() => pipe.Dispose())) {
          WriteLine(pipe, request).GetAwaiter().GetResult();
          return ReadLine(pipe).GetAwaiter().GetResult();
        }
      }
    }

    /// <summary>Reads a process image from an opened OS handle without trusting a claimed path.</summary>
    internal static string ProcessImage(uint pid) {
      var handle = OpenProcess(0x1000, false, pid);
      if (handle == IntPtr.Zero) throw new UnauthorizedAccessException();
      try {
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref length) || length <= 0) throw new UnauthorizedAccessException();
        var value = Path.GetFullPath(path.ToString());
        if (!IsLocalPath(value)) throw new UnauthorizedAccessException();
        AssertNoReparse(value);
        return value;
      } finally { CloseHandle(handle); }
    }

    /// <summary>Rejects network, device and relative paths at the discovery boundary.</summary>
    internal static bool IsLocalPath(string value) {
      return value != null && value.Length >= 3 && value.Length <= 4096 && char.IsLetter(value[0]) &&
        value[1] == ':' && (value[2] == '\\' || value[2] == '/') && value.IndexOf('\0') < 0;
    }

    /// <summary>Rejects reparse points throughout the existing path before trusting local installation state.</summary>
    internal static void AssertNoReparse(string path) {
      if (!IsLocalPath(path)) throw new InvalidDataException();
      var full = Path.GetFullPath(path);
      var current = Path.GetPathRoot(full);
      foreach (var part in full.Substring(current.Length).Split(Path.DirectorySeparatorChar)) {
        if (part.Length == 0) continue;
        current = Path.Combine(current, part);
        try {
          if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        } catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
      }
    }

    /// <summary>Creates private per-user discovery state without changing parent directory permissions.</summary>
    internal static void PrepareDirectory() {
      AssertNoReparse(DirectoryPath);
      Directory.CreateDirectory(DirectoryPath);
      AssertNoReparse(DirectoryPath);
      var security = new DirectorySecurity();
      security.SetOwner(WindowsIdentity.GetCurrent().User);
      security.SetAccessRuleProtection(true, false);
      foreach (var user in AllowedUsers()) security.AddAccessRule(new FileSystemAccessRule(user,
        FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
        PropagationFlags.None, AccessControlType.Allow));
      Directory.SetAccessControl(DirectoryPath, security);
    }

    /// <summary>Restricts discovery and native manifests to the owning local user and SYSTEM.</summary>
    private static SecurityIdentifier[] AllowedUsers() {
      return new[] { WindowsIdentity.GetCurrent().User, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
    }

    /// <summary>Builds explicit file ACLs without inherited cross-user access.</summary>
    internal static FileSecurity PrivateFileSecurity() {
      var security = new FileSecurity();
      security.SetOwner(WindowsIdentity.GetCurrent().User);
      security.SetAccessRuleProtection(true, false);
      foreach (var user in AllowedUsers()) security.AddAccessRule(new FileSystemAccessRule(user,
        FileSystemRights.FullControl, AccessControlType.Allow));
      return security;
    }

    /// <summary>Checks private installation metadata before accepting it as discovery authority.</summary>
    private static void AssertPrivateSecurity(FileSystemSecurity security) {
      var users = AllowedUsers();
      if (!security.AreAccessRulesProtected || !users[0].Equals(security.GetOwner(typeof(SecurityIdentifier))))
        throw new UnauthorizedAccessException();
      var hasUser = false;
      foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
        if (rule.AccessControlType != AccessControlType.Allow || !users.Any(user => user.Equals(rule.IdentityReference)))
          throw new UnauthorizedAccessException();
        hasUser |= users[0].Equals(rule.IdentityReference);
      }
      if (!hasUser) throw new UnauthorizedAccessException();
    }

    /// <summary>Atomically replaces a bounded public metadata object using private temporary-file ACLs.</summary>
    internal static void AtomicWrite(string path, byte[] bytes) {
      if (bytes.Length == 0 || bytes.Length > Limit) throw new InvalidDataException();
      AssertNoReparse(path);
      var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try {
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileSystemRights.Write,
          FileShare.None, 4096, FileOptions.WriteThrough, PrivateFileSecurity())) {
          stream.Write(bytes, 0, bytes.Length);
          stream.Flush(true);
        }
        AssertNoReparse(path);
        if (File.Exists(path)) File.Replace(temporary, path, null);
        else File.Move(temporary, path);
        File.SetAccessControl(path, PrivateFileSecurity());
      } finally {
        if (File.Exists(temporary)) File.Delete(temporary);
      }
    }

    /// <summary>Serializes only bounded bootstrap metadata, never application payloads.</summary>
    internal static byte[] Encode(object value) {
      var bytes = Utf8.GetBytes(new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 8 }.Serialize(value));
      if (bytes.Length == 0 || bytes.Length > Limit) throw new InvalidDataException();
      return bytes;
    }

    /// <summary>Decodes strict bounded UTF-8 and limits nesting before reading protocol fields.</summary>
    internal static Dictionary<string, object> Decode(byte[] bytes) {
      if (bytes.Length == 0 || bytes.Length > Limit) throw new InvalidDataException();
      var value = new JavaScriptSerializer { MaxJsonLength = Limit, RecursionLimit = 8 }.DeserializeObject(Utf8.GetString(bytes))
        as Dictionary<string, object>;
      if (value == null) throw new InvalidDataException();
      return value;
    }

    /// <summary>Rejects extra or missing fields instead of extending bootstrap authority implicitly.</summary>
    internal static bool HasKeys(Dictionary<string, object> value, params string[] keys) {
      return value != null && value.Count == keys.Length && keys.All(value.ContainsKey);
    }

    /// <summary>Reads exactly one bounded LF-delimited frame; the caller owns its deadline.</summary>
    internal static async Task<Dictionary<string, object>> ReadLine(Stream stream) {
      var bytes = new List<byte>();
      var one = new byte[1];
      while (bytes.Count < Limit) {
        if (await stream.ReadAsync(one, 0, 1).ConfigureAwait(false) == 0) throw new EndOfStreamException();
        if (one[0] == 10) return Decode(bytes.ToArray());
        bytes.Add(one[0]);
      }
      throw new InvalidDataException();
    }

    /// <summary>Writes one bounded frame to the already verified pipe.</summary>
    internal static async Task WriteLine(Stream stream, object value) {
      var bytes = Encode(value).Concat(new byte[] { 10 }).ToArray();
      try {
        await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }
  }
}
