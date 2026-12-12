using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace fast {
  /// <summary>Only these exact local commands may open built-in windows without Node command transport.</summary>
  internal static class FixedOpenCommands {
    private static readonly Dictionary<string, Func<bool>> Commands = new Dictionary<string, Func<bool>>(StringComparer.Ordinal) {
      { "--open main", MainWindow.QueueShowMainForAutomation },
      { "--open script-config", () => QueueWindow(() => new tools.ScriptConfigurationWindow()) },
      { "--open api-devices", () => QueueWindow(() => new tools.ApiDeviceAuthorizationWindow()) },
    };

    /// <summary>Dispatches an exact registered command and reports whether its target accepted it.</summary>
    internal static bool TryDispatch(string name, out bool accepted) {
      if (name == null) { accepted = false; return false; }
      if (!Commands.TryGetValue(name, out var action)) { accepted = false; return false; }
      accepted = action();
      return true;
    }

    /// <summary>Queues an existing launcher once the primary dispatcher is available.</summary>
    private static bool QueueWindow(Func<System.Windows.Window> create) {
      var main = App.mainWindow;
      if (main == null || main.Dispatcher.HasShutdownStarted || main.Dispatcher.HasShutdownFinished) return false;
      main.Dispatcher.BeginInvoke(new Action(() => { var window = create(); window.Show(); }));
      return true;
    }
  }

  /// <summary>Forwards bounded DefaultOpen commands or typed package-preview requests from another Fast executable instance.</summary>
  internal static class InstanceHandoff {
    private static readonly string PipeName = "FastGoTo-DefaultOpen-v1-" +
      WindowsIdentity.GetCurrent().User.Value + "-" + Process.GetCurrentProcess().SessionId;
    private const int MaxBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    private static readonly object Sync = new object();
    private static NamedPipeServerStream current;
    private static bool stopped;
    private static bool started;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    /// <summary>Starts a current-user-only command handoff listener for the primary process.</summary>
    internal static void Start() {
      lock (Sync) {
        if (started) return;
        started = true;
      }
      Task.Run(() => {
        while (true) {
          NamedPipeServerStream pipe = null;
          try {
            var user = WindowsIdentity.GetCurrent().User;
            var security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(user);
            security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
            pipe = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
              PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            lock (Sync) {
              if (stopped) return;
              current = pipe;
            }
            pipe.WaitForConnection();
            try {
              Handle(pipe);
            } catch (IOException) {
            } catch (AggregateException) {
            } catch (DecoderFallbackException) {
            }
          } catch (IOException) {
            if (pipe == null) return;
          } catch (ObjectDisposedException) {
          } catch (Exception error) {
            if (!stopped) Log.Error("DefaultOpen handoff failed: " + error.Message);
            return;
          } finally {
            lock (Sync) {
              if (ReferenceEquals(current, pipe)) current = null;
            }
            pipe?.Dispose();
          }
          if (stopped) return;
        }
      });
    }

    /// <summary>Stops the listener and releases its waiting pipe on application exit.</summary>
    internal static void Stop() {
      lock (Sync) {
        stopped = true;
        current?.Dispose();
        current = null;
      }
    }

    /// <summary>Attempts to forward a bounded command to the verified primary executable.</summary>
    internal static bool Forward(string args) { return ForwardFrame(args, false); }

    /// <summary>Checks the existing authenticated pipe peer without forwarding actions to another installation.</summary>
    internal static bool IsCurrentExecutableRunning() {
      try {
        using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
          pipe.Connect(500);
          return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) && IsSameExecutable(serverPid);
        }
      } catch (IOException) { return false; }
      catch (TimeoutException) { return false; }
      catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Uses a negative-length typed frame; older hosts reject it without generic command fallback.</summary>
    internal static bool ForwardPackage(string path) {
      if (!ScriptPackageOpenRequest.TryNormalizePath(path, true, out var normalized)) return false;
      return ForwardFrame(normalized, true);
    }

    private static bool ForwardFrame(string args, bool package) {
      byte[] bytes;
      try { bytes = Utf8.GetBytes(args ?? ""); }
      catch (EncoderFallbackException) { return false; }
      if (bytes.Length == 0 || bytes.Length > MaxBytes) return false;
      try {
        using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous)) {
          pipe.Connect(500);
          if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || !IsSameExecutable(serverPid)) return false;
          var length = BitConverter.GetBytes(package ? -bytes.Length : bytes.Length);
          if (!pipe.WriteAsync(length, 0, length.Length).Wait(2000)) return false;
          if (!pipe.WriteAsync(bytes, 0, bytes.Length).Wait(2000)) return false;
          var result = new byte[1];
          return ReadExactly(pipe, result, 4000) && result[0] == 1;
        }
      } catch (IOException) {
        return false;
      } catch (TimeoutException) {
        return false;
      } catch (UnauthorizedAccessException) {
        return false;
      } catch (AggregateException) {
        return false;
      }
    }

    /// <summary>Validates the peer and dispatches one bounded frame to its fixed command or package-preview target.</summary>
    private static void Handle(NamedPipeServerStream pipe) {
      if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var clientPid) || !IsSameExecutable(clientPid)) return;
      var lengthBytes = new byte[4];
      if (!ReadExactly(pipe, lengthBytes)) return;
      var length = BitConverter.ToInt32(lengthBytes, 0);
      var package = length < 0;
      if (length == int.MinValue) return;
      if (package) length = -length;
      if (length <= 0 || length > MaxBytes) return;
      var bytes = new byte[length];
      if (!ReadExactly(pipe, bytes)) return;
      var args = Utf8.GetString(bytes);
      // Typed package requests must never fall through to DefaultOpen, including invalid paths.
      bool delivered;
      var recovery = UsageRecoveryWindow.CurrentRecovery;
      if (recovery != null) {
        recovery.QueueActivation();
        delivered = true;
      } else if (args == "--activate-recovery-only") delivered = false;
      else if (package) delivered = ScriptPackageStartup.QueueInstall(args);
      else if (FixedOpenCommands.TryDispatch(args, out var fixedAccepted)) delivered = fixedAccepted;
      else {
        // An older sender can still forward a bare .fast path as a legacy positive frame.
        // Recognize that exact path without splitting on spaces or treating it as executable code.
        var legacyPackage = ScriptPackageOpenRequest.Parse(new[] { args }, out var packagePath);
        delivered = legacyPackage == ScriptPackageOpenRequest.Kind.Package ? ScriptPackageStartup.QueueInstall(packagePath) :
          legacyPackage == ScriptPackageOpenRequest.Kind.NotPackage && GrpcMessageBus.Publish(Channels.DefaultOpen, args) > 0;
      }
      var accepted = new[] { (byte)(delivered ? 1 : 0) };
      pipe.WriteAsync(accepted, 0, 1).Wait(2000);
    }

    /// <summary>Reads one complete frame without accepting a partial command.</summary>
    private static bool ReadExactly(Stream stream, byte[] bytes, int timeoutMs = 2000) {
      var offset = 0;
      var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
      while (offset < bytes.Length) {
        var remaining = deadline - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero) return false;
        var read = stream.ReadAsync(bytes, offset, bytes.Length - offset);
        if (!read.Wait(remaining)) return false;
        var count = read.Result;
        if (count == 0) return false;
        offset += count;
      }
      return true;
    }

    /// <summary>Compares a pipe peer's opened process image with this executable.</summary>
    private static bool IsSameExecutable(uint processId) {
      var handle = OpenProcess(0x1000, false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
      if (handle == IntPtr.Zero) return false;
      try { return IsSameExecutable(handle); }
      finally { CloseHandle(handle); }
    }

    /// <summary>Waits on the retained prior Host handle without enumerating its process modules.</summary>
    internal static string WaitForPreviousExecutable(uint processId, long createdUtcTicks) {
      var handle = OpenProcess(0x101000, false, processId); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
      if (handle == IntPtr.Zero) {
        var error = Marshal.GetLastWin32Error();
        return error == 87 || error == 1168 ? null : "RESTART_OPEN_WIN32_" + error;
      }
      try {
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _)) {
          var error = Marshal.GetLastWin32Error();
          return WaitForSingleObject(handle, 0) == 0 ? null : "RESTART_TIME_WIN32_" + error;
        }
        // A reused process ID cannot hold any resources from the preceding Host.
        if (DateTime.FromFileTimeUtc(creation).Ticks != createdUtcTicks) return null;
        if (!IsSameExecutable(handle))
          return WaitForSingleObject(handle, 0) == 0 ? null : "RESTART_IMAGE_UNVERIFIED";
        var result = WaitForSingleObject(handle, 30000);
        if (result == 0) return null;
        return result == 258 ? "RESTART_TIMEOUT" : "RESTART_WAIT_WIN32_" + Marshal.GetLastWin32Error();
      } finally { CloseHandle(handle); }
    }

    /// <summary>Checks the current executable path through a previously opened process handle.</summary>
    private static bool IsSameExecutable(IntPtr handle) {
      try {
        var path = new StringBuilder(32768);
        var length = path.Capacity;
        return QueryFullProcessImageName(handle, 0, path, ref length) &&
          string.Equals(Path.GetFullPath(path.ToString()), Path.GetFullPath(typeof(App).Assembly.Location),
            StringComparison.OrdinalIgnoreCase);
      } catch (Exception) {
        return false;
      }
    }
  }
}
