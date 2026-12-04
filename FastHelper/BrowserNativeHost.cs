using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FastLocalBridge;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace fastHelper {
  /// <summary>Relays approved native-browser bootstrap to the live Host without storing connection keys.</summary>
  internal static class BrowserNativeHost {
    private const string HostName = "com.fastgoto.browser";
    private static readonly string ManifestPath = Path.Combine(LocalBridgePipe.DirectoryPath, HostName + ".json");

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr handle);

    /// <summary>Publishes a public manifest only after Host admission verifies the actual Node parent.</summary>
    internal static int Register() {
      try {
        var request = LocalBridgePipe.Decode(ReadInput(false));
        if (!LocalBridgePipe.HasKeys(request, "version", "application", "origins") || !Version(request) ||
            !(request["application"] is string application) || !Regex.IsMatch(application, @"\A[0-9a-f]{64}\z") ||
            !(request["origins"] is object[] entries) || entries.Length > 64) throw new InvalidDataException();
        var origins = entries.Select(entry => entry as string).ToArray();
        if (origins.Any(origin => !IsOrigin(origin)) || origins.Distinct(StringComparer.Ordinal).Count() != origins.Length)
          throw new InvalidDataException();
        var reply = LocalBridgePipe.Exchange(new { version = 2, type = "registerBrowsers", application, origins });
        if (!LocalBridgePipe.HasKeys(reply, "version", "ok") || !Version(reply) || !Equals(reply["ok"], true))
          throw new UnauthorizedAccessException();
        LocalBridgePipe.PrepareDirectory();
        using (var gate = OpenRegistrationGate()) {
          // Replace the old key snapshot with public metadata; protocol 2 never accepts those old keys.
          LocalBridgePipe.AtomicWrite(Path.Combine(LocalBridgePipe.DirectoryPath, "registration.bin"),
            LocalBridgePipe.Encode(new { version = 2, application, origins }));
          LocalBridgePipe.AtomicWrite(ManifestPath, LocalBridgePipe.Encode(new {
            name = HostName, description = "FastGoTo browser connection", path = LocalBridgePipe.ProcessImage((uint)Process.GetCurrentProcess().Id),
            type = "stdio", allowed_origins = origins
          }));
          foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 }) {
            using (var root = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, view)) {
              foreach (var browser in new[] { @"Software\Google\Chrome", @"Software\Microsoft\Edge" }) {
                using (var key = root.CreateSubKey(browser + @"\NativeMessagingHosts\" + HostName)) {
                  if (key == null) throw new IOException();
                  key.SetValue("", ManifestPath, RegistryValueKind.String);
                }
              }
            }
          }
        }
        WriteReply(new { ok = true }, false);
        return 0;
      } catch {
        TryWriteFailure(false);
        return 1;
      }
    }

    /// <summary>Obtains one in-memory bootstrap only when real browser-owned stdio and Host admission agree.</summary>
    internal static int Connect(string[] args) {
      try {
        if (args.Length < 1 || args.Length > 2 || !IsOrigin(args[0]) ||
            args.Length == 2 && !Regex.IsMatch(args[1], @"\A--parent-window=[0-9]{1,20}\z"))
          throw new InvalidDataException();
        var nativePeerPid = NativePipePeer();
        var request = LocalBridgePipe.Decode(ReadInput(true));
        if (!LocalBridgePipe.HasKeys(request, "version", "type") || !Version(request) ||
            !string.Equals(request["type"] as string, "connect", StringComparison.Ordinal)) throw new InvalidDataException();
        var nonce = new byte[32];
        using (var random = RandomNumberGenerator.Create()) random.GetBytes(nonce);
        var clientNonce = BitConverter.ToString(nonce).Replace("-", "").ToLowerInvariant();
        Array.Clear(nonce, 0, nonce.Length);
        var client = "browser:" + args[0].Substring("chrome-extension://".Length, 32);
        var reply = LocalBridgePipe.Exchange(new { version = 2, type = "connect", client, clientNonce, nativePeerPid });
        if (!LocalBridgePipe.HasKeys(reply, "version", "ok", "client", "clientNonce", "peerPid", "ticket", "key", "expires", "port") ||
            !Version(reply) || !Equals(reply["ok"], true) || !Equals(reply["client"], client) ||
            !Equals(reply["clientNonce"], clientNonce) || !Equals(reply["peerPid"], nativePeerPid)) throw new UnauthorizedAccessException();
        WriteReply(reply, true);
        return 0;
      } catch {
        TryWriteFailure(true);
        return 1;
      }
    }

    /// <summary>Checks native pipe ownership so a forged command line or parent PID cannot request a key.</summary>
    private static int NativePipePeer() {
      uint peer = 0;
      var own = (uint)Process.GetCurrentProcess().Id;
      foreach (var standard in new[] { -10, -11 }) {
        var handle = GetStdHandle(standard);
        if (handle == IntPtr.Zero || handle == new IntPtr(-1) || GetFileType(handle) != 3) throw new UnauthorizedAccessException();
        using (var pipe = new SafePipeHandle(handle, false)) {
          if (!LocalBridgePipe.GetNamedPipeServerProcessId(pipe, out var server) || server == own || server == 0 ||
              peer != 0 && peer != server) throw new UnauthorizedAccessException();
          peer = server;
        }
      }
      if (peer > int.MaxValue) throw new UnauthorizedAccessException();
      return (int)peer;
    }

    /// <summary>Serializes registration updates using the existing private per-user file lock.</summary>
    private static FileStream OpenRegistrationGate() {
      var path = Path.Combine(LocalBridgePipe.DirectoryPath, "registration.lock");
      LocalBridgePipe.AssertNoReparse(path);
      var stream = new FileStream(path, FileMode.OpenOrCreate,
        FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership,
        FileShare.None, 4096, FileOptions.None, LocalBridgePipe.PrivateFileSecurity());
      try { stream.SetAccessControl(LocalBridgePipe.PrivateFileSecurity()); return stream; }
      catch { stream.Dispose(); throw; }
    }

    /// <summary>Accepts only exact Chromium extension origins without wildcard identities.</summary>
    private static bool IsOrigin(string value) {
      return value != null && Regex.IsMatch(value, @"\Achrome-extension://[a-p]{32}/\z");
    }

    /// <summary>Rejects legacy version coercion rather than weakening the new bootstrap.</summary>
    private static bool Version(Dictionary<string, object> value) {
      return value.TryGetValue("version", out var version) && version is int && (int)version == 2;
    }

    /// <summary>Reads bounded binary stdin on a short deadline without opening a console window.</summary>
    private static byte[] ReadInput(bool framed) {
      var read = Task.Run(() => {
        using (var input = Console.OpenStandardInput()) {
          if (framed) {
            var header = ReadExactly(input, 4);
            var length = (uint)header[0] | (uint)header[1] << 8 | (uint)header[2] << 16 | (uint)header[3] << 24;
            if (length == 0 || length > LocalBridgePipe.Limit) throw new InvalidDataException();
            return ReadExactly(input, (int)length);
          }
          using (var output = new MemoryStream()) {
            var buffer = new byte[4096];
            int count;
            while ((count = input.Read(buffer, 0, buffer.Length)) != 0) {
              if (output.Length + count > LocalBridgePipe.Limit) throw new InvalidDataException();
              output.Write(buffer, 0, count);
            }
            if (output.Length == 0) throw new InvalidDataException();
            return output.ToArray();
          }
        }
      });
      if (!read.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
      return read.GetAwaiter().GetResult();
    }

    /// <summary>Rejects incomplete native frames rather than interpreting partial reads as complete messages.</summary>
    private static byte[] ReadExactly(Stream input, int length) {
      var bytes = new byte[length];
      var offset = 0;
      while (offset < bytes.Length) {
        var count = input.Read(bytes, offset, bytes.Length - offset);
        if (count == 0) throw new EndOfStreamException();
        offset += count;
      }
      return bytes;
    }

    /// <summary>Writes bounded protocol JSON, with little-endian native framing when required.</summary>
    private static void WriteReply(object value, bool framed) {
      var bytes = LocalBridgePipe.Encode(value);
      try {
        using (var output = Console.OpenStandardOutput()) {
          if (framed) {
            var header = new[] { (byte)bytes.Length, (byte)(bytes.Length >> 8), (byte)(bytes.Length >> 16), (byte)(bytes.Length >> 24) };
            output.Write(header, 0, header.Length);
          }
          output.Write(bytes, 0, bytes.Length);
          output.Flush();
        }
      } finally { Array.Clear(bytes, 0, bytes.Length); }
    }

    /// <summary>Reports only a generic failure, never keys, paths, request data or exception details.</summary>
    private static void TryWriteFailure(bool framed) {
      try { WriteReply(new { ok = false }, framed); }
      catch { }
    }
  }
}
