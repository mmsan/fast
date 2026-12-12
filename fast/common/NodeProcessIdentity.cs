using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace fast {
  /// <summary>Reads and validates the entry script of a native 64-bit Node process.</summary>
  internal static class NodeProcessIdentity {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
      uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);

    /// <summary>Resolves filesystem aliases so both peers use the same absolute entry path.</summary>
    internal static string CanonicalPath(string path) {
      using (var file = CreateFile(Path.GetFullPath(path), 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero)) {
        if (file.IsInvalid) throw Win32Failure("CreateFile");
        var result = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(file, result, (uint)result.Capacity, 0);
        if (length == 0 || length >= result.Capacity) throw Win32Failure("GetFinalPathNameByHandle");
        var value = result.ToString();
        return value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + value.Substring(8) :
          value.StartsWith(@"\\?\", StringComparison.Ordinal) ? value.Substring(4) : value;
      }
    }
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminate = 0x0001;
    private const uint Synchronize = 0x00100000;
    private const uint ProcessVmRead = 0x0010;
    private const uint WaitSignaled = 0;
    private const uint WaitTimeout = 258;
    private const uint StillActive = 259;
    private const int ProcessBasicInformationClass = 0;
    private const int PebProcessParametersOffset = 0x20;
    // RTL_USER_PROCESS_PARAMETERS x64 offsets for CURDIR and CommandLine.
    private const int ParametersCurrentDirectoryOffset = 0x38;
    private const int ParametersCommandLineOffset = 0x70;
    private const int MaximumRemoteStringBytes = 65534;

    private static readonly HashSet<string> ValueOptions = new HashSet<string>(StringComparer.Ordinal) {
      "--conditions", "-C", "--diagnostic-dir", "--dns-result-order", "--env-file", "--env-file-if-exists",
      "--experimental-loader", "--heapsnapshot-signal", "--icu-data-dir", "--import", "--inspect-port",
      "--inspect-publish-uid", "--loader", "--max-http-header-size", "--openssl-config", "--redirect-warnings",
      "--require", "-r", "--title", "--trace-event-categories", "--trace-event-file-pattern", "--watch-path",
      "--v8-pool-size", "--stack-size", "--tls-cipher-list", "--disable-proto", "--disable-warning",
      "--experimental-default-type", "--experimental-specifier-resolution", "--snapshot-blob",
      "--experimental-policy", "--policy-integrity", "--max-old-space-size", "--max-semi-space-size",
      "--max-heap-size"
    };

    private static readonly HashSet<string> BooleanOptions = new HashSet<string>(StringComparer.Ordinal) {
      "--abort-on-uncaught-exception", "--completion-bash", "--enable-source-maps", "--experimental-global-customevent",
      "--experimental-network-inspection", "--experimental-strip-types", "--experimental-transform-types",
      "--force-context-aware", "--frozen-intrinsics", "--heapsnapshot-near-heap-limit", "--heap-prof",
      "--inspect", "--inspect-brk", "--no-deprecation", "--no-experimental-fetch", "--no-warnings",
      "--openssl-shared-config", "--pending-deprecation", "--preserve-symlinks", "--preserve-symlinks-main",
      "--prof", "--prof-process", "--report-compact", "--report-on-fatalerror", "--report-uncaught-exception",
      "--test-only", "--throw-deprecation", "--trace-deprecation", "--trace-sync-io", "--trace-warnings",
      "--trace-events-enabled", "--trace-gc", "--trace-gc-nvp", "--trace-gc-verbose", "--trace-gc-ignore-scavenger",
      "--trace-opt", "--trace-deopt", "--trace-turbo", "--trace-turbo-inlining", "--trace-ic", "--trace-migration",
      "--trace-generalization", "--trace-uncaught", "--trace-sigint", "--trace-exit", "--trace-atomics-wait",
      "--watch", "--watch-preserve-output", "--zero-fill-buffers", "--no-addons", "--no-global-search-paths",
      "--experimental-require-module", "--experimental-detect-module", "--harmony", "--harmony-shipping"
    };

    private static readonly HashSet<string> RejectedOptions = new HashSet<string>(StringComparer.Ordinal) {
      "-c", "--check", "-e", "--eval", "-p", "--print", "--input-type", "--run", "--test", "--test-only",
      "--test-reporter", "--test-reporter-destination", "--test-name-pattern", "--test-skip-pattern"
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation {
      internal int ExitStatus;
      internal IntPtr PebBaseAddress;
      internal UIntPtr AffinityMask;
      internal int BasePriority;
      internal UIntPtr UniqueProcessId;
      internal UIntPtr InheritedFromUniqueProcessId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime {
      internal uint Low;
      internal uint High;
    }

    private sealed class ProcessCommandLine {
      internal string Executable;
      internal string CurrentDirectory;
      internal string CommandLine;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(IntPtr process, out bool wow64);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out FileTime creation, out FileTime exit,
      out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, UIntPtr size,
      out UIntPtr bytesRead);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int informationClass,
      ref ProcessBasicInformation information, uint informationLength, out uint returnLength);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int argumentCount);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>Proves that the recorded process is live or gone without requiring access to its memory.</summary>
    /// <returns>Null when Windows does not provide enough information to classify the recorded process.</returns>
    internal static bool? IsRecordedProcessRunning(int pid, long created, out int nativeError) {
      nativeError = 0;
      var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize, false, pid);
      if (handle == IntPtr.Zero) {
        nativeError = Marshal.GetLastWin32Error();
        // Even with no wait access, a different creation time proves that the PID was recycled.
        handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle != IntPtr.Zero) {
          try {
            if (GetProcessTimes(handle, out var creation, out _, out _, out _) && CreationTicks(creation) != created)
              return false;
            if (GetExitCodeProcess(handle, out var exitCode) && exitCode != StillActive) return false;
          } finally { CloseHandle(handle); }
        }
        return ClassifyUnverifiedNodeProcess(pid);
      }
      try {
        var state = WaitForSingleObject(handle, 0);
        var waitError = state == WaitSignaled || state == WaitTimeout ? 0 : Marshal.GetLastWin32Error();
        if (state == WaitSignaled) return false;
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _)) {
          nativeError = Marshal.GetLastWin32Error();
          return ClassifyUnverifiedNodeProcess(pid);
        }
        if (CreationTicks(creation) != created) return false;
        if (state == WaitTimeout) return true;
        nativeError = waitError;
        return ClassifyUnverifiedNodeProcess(pid);
      } finally { CloseHandle(handle); }
    }

    /// <summary>Uses the process list to rule out an old Node PID when its creation time is unavailable.</summary>
    private static bool? ClassifyUnverifiedNodeProcess(int pid) {
      try {
        using var process = Process.GetProcessById(pid);
        var name = process.ProcessName;
        // A name can rule out Node, but cannot authorize admission or termination.
        return !string.IsNullOrEmpty(name) && !name.Equals("node", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null;
      } catch (ArgumentException) { return false; }
      catch (Exception error) when (error is System.ComponentModel.Win32Exception || error is InvalidOperationException) {
        return null;
      }
    }

    /// <summary>Terminates and waits on the same handle after rechecking the previously verified creation time.</summary>
    internal static bool TerminateRecordedProcess(int pid, long created, uint milliseconds) {
      var handle = OpenProcess(ProcessQueryLimitedInformation | Synchronize | ProcessTerminate, false, pid);
      if (handle == IntPtr.Zero) {
        var error = Win32Failure("OpenProcess");
        if (IsRecordedProcessRunning(pid, created, out _) == false) return true;
        throw error;
      }
      try {
        if (!GetProcessTimes(handle, out var creation, out _, out _, out _)) throw Win32Failure("GetProcessTimes");
        if (CreationTicks(creation) != created) return true;
        var state = WaitForSingleObject(handle, 0);
        if (state == WaitSignaled) return true;
        if (state != WaitTimeout) throw Win32Failure("WaitForSingleObject");
        if (!TerminateProcess(handle, 1)) {
          var error = Win32Failure("TerminateProcess");
          if (WaitForSingleObject(handle, 0) == WaitSignaled) return true;
          throw error;
        }
        switch (WaitForSingleObject(handle, milliseconds)) {
          case WaitSignaled: return true;
          case WaitTimeout: return false;
          default: throw Win32Failure("WaitForSingleObject");
        }
      } finally { CloseHandle(handle); }
    }

    /// <summary>Converts a kernel creation time to the UTC ticks used in the stored process identity.</summary>
    private static long CreationTicks(FileTime creation) {
      return DateTime.FromFileTimeUtc(((long)creation.High << 32) | creation.Low).Ticks;
    }

    /// <summary>Reads the executable path without depending on initialized process modules.</summary>
    internal static string ExecutablePath(Process process) {
      if (process == null) throw new ArgumentNullException(nameof(process));
      var handle = OpenProcess(ProcessQueryLimitedInformation, false, process.Id);
      if (handle == IntPtr.Zero) throw Win32Failure("OpenProcess");
      try {
        VerifySameProcess(process, handle);
        return ReadImagePath(handle);
      } finally {
        CloseHandle(handle);
      }
    }

    /// <summary>Reads the real parent PID from the same creation-time-verified process handle.</summary>
    internal static int ParentProcessId(Process process) {
      var handle = OpenProcess(ProcessQueryInformation, false, process.Id);
      if (handle == IntPtr.Zero) throw Win32Failure("OpenProcess");
      try {
        VerifySameProcess(process, handle);
        var information = new ProcessBasicInformation();
        if (NtQueryInformationProcess(handle, ProcessBasicInformationClass, ref information,
            (uint)Marshal.SizeOf(typeof(ProcessBasicInformation)), out _) != 0 ||
            information.UniqueProcessId.ToUInt64() != (ulong)process.Id ||
            information.InheritedFromUniqueProcessId.ToUInt64() > int.MaxValue)
          throw new InvalidOperationException("Parent process identity is unavailable.");
        return (int)information.InheritedFromUniqueProcessId.ToUInt64();
      } finally { CloseHandle(handle); }
    }

    /// <summary>Reads bounded native process arguments for bridge admission without accepting a claimed invocation.</summary>
    internal static string BridgeCommandLine(Process process, params string[] executableNames) {
      return ReadProcessCommandLine(process, executableNames).CommandLine;
    }

    /// <summary>Returns the OS-observed absolute Node entry script for a live process.</summary>
    /// <param name="process">The process instance whose named-pipe identity is being checked.</param>
    /// <returns>The absolute filesystem path of the Node entry script, resolved against its current PEB directory.</returns>
    /// <exception cref="InvalidOperationException">The process is not a supported Node invocation.</exception>
    internal static string EntryScript(Process process) {
      var processInfo = ReadProcessCommandLine(process, "node.exe");
      return CanonicalPath(ParseEntryScript(processInfo.CommandLine, processInfo.CurrentDirectory,
        processInfo.Executable));
    }

    /// <summary>Reads an owned Node entry for retirement even if its original script was moved or deleted.</summary>
    internal static string RetirementEntryScript(Process process) {
      var processInfo = ReadProcessCommandLine(process, "node.exe");
      var entry = ParseEntryScript(processInfo.CommandLine, processInfo.CurrentDirectory, processInfo.Executable);
      return File.Exists(entry) ? CanonicalPath(entry) : Path.GetFullPath(entry);
    }

    /// <summary>Returns the OS-observed absolute Python entry script for a live interpreter process.</summary>
    /// <param name="process">The Python process instance whose named-pipe identity is being checked.</param>
    /// <returns>The canonical absolute filesystem path of the Python entry script.</returns>
    /// <exception cref="InvalidOperationException">The process is not a supported Python invocation.</exception>
    internal static string PythonEntryScript(Process process) {
      var processInfo = ReadProcessCommandLine(process, "python.exe", "pythonw.exe");
      return CanonicalPath(ParsePythonEntryScript(processInfo.CommandLine, processInfo.CurrentDirectory,
        processInfo.Executable));
    }

    /// <summary>Reads command line and current directory from one creation-time-verified 64-bit process handle.</summary>
    private static ProcessCommandLine ReadProcessCommandLine(Process process, params string[] executableNames) {
      if (process == null) throw new ArgumentNullException(nameof(process));
      if (IntPtr.Size != 8) throw new InvalidOperationException("Only a 64-bit host can inspect process parameters.");

      IntPtr handle = OpenProcess(ProcessQueryInformation | ProcessQueryLimitedInformation | ProcessVmRead,
        false, process.Id);
      if (handle == IntPtr.Zero) throw Win32Failure("OpenProcess");
      try {
        VerifySameProcess(process, handle);
        string executable = ReadImagePath(handle);
        bool expectedExecutable = false;
        foreach (string name in executableNames) {
          if (string.Equals(Path.GetFileName(executable), name, StringComparison.OrdinalIgnoreCase)) {
            expectedExecutable = true;
            break;
          }
        }
        if (!expectedExecutable) throw new InvalidOperationException("Process executable is not supported.");
        if (!IsWow64Process(handle, out var wow64)) throw Win32Failure("IsWow64Process");
        if (wow64) throw new InvalidOperationException("32-bit process inspection is unsupported.");

        var information = new ProcessBasicInformation();
        int status = NtQueryInformationProcess(handle, ProcessBasicInformationClass, ref information,
          (uint)Marshal.SizeOf(typeof(ProcessBasicInformation)), out _);
        if (status != 0 || information.PebBaseAddress == IntPtr.Zero ||
            information.UniqueProcessId.ToUInt64() != (ulong)process.Id)
          throw new InvalidOperationException("Could not read process information.");

        IntPtr parameters = ReadPointer(handle, Add(information.PebBaseAddress, PebProcessParametersOffset));
        if (parameters == IntPtr.Zero) throw new InvalidOperationException("Process parameters are unavailable.");
        return new ProcessCommandLine {
          Executable = executable,
          CurrentDirectory = ReadUnicodeString(handle, Add(parameters, ParametersCurrentDirectoryOffset)),
          CommandLine = ReadUnicodeString(handle, Add(parameters, ParametersCommandLineOffset))
        };
      } finally {
        CloseHandle(handle);
      }
    }

    /// <summary>Checks that opening the process by PID did not race a process exit and PID reuse.</summary>
    private static void VerifySameProcess(Process process, IntPtr handle) {
      if (process.HasExited) throw new InvalidOperationException("Node process identity is unavailable.");
      if (!GetProcessTimes(handle, out var creation, out _, out _, out _)) throw Win32Failure("GetProcessTimes");
      if (CreationTicks(creation) != process.StartTime.ToUniversalTime().Ticks)
        throw new InvalidOperationException("Node process identity changed.");
    }

    /// <summary>Reads the executable path from the opened process handle.</summary>
    private static string ReadImagePath(IntPtr handle) {
      var path = new StringBuilder(32768);
      int length = path.Capacity;
      if (!QueryFullProcessImageName(handle, 0, path, ref length) || length <= 0)
        throw Win32Failure("QueryFullProcessImageName");
      return path.ToString(0, length);
    }

    /// <summary>Reads a pointer-sized value from the remote process.</summary>
    private static IntPtr ReadPointer(IntPtr process, IntPtr address) {
      byte[] bytes = ReadMemory(process, address, IntPtr.Size);
      return new IntPtr(BitConverter.ToInt64(bytes, 0));
    }

    /// <summary>Reads and validates a remote UNICODE_STRING descriptor and its contents.</summary>
    private static string ReadUnicodeString(IntPtr process, IntPtr address) {
      byte[] descriptor = ReadMemory(process, address, 16);
      ushort length = BitConverter.ToUInt16(descriptor, 0);
      ushort maximumLength = BitConverter.ToUInt16(descriptor, 2);
      var buffer = new IntPtr(BitConverter.ToInt64(descriptor, 8));
      if (length == 0 || (length & 1) != 0 || length > maximumLength ||
          length > MaximumRemoteStringBytes || buffer == IntPtr.Zero)
        throw new InvalidOperationException("Node process string is invalid.");
      return Encoding.Unicode.GetString(ReadMemory(process, buffer, length));
    }

    /// <summary>Reads exactly the requested bounded number of bytes from the remote process.</summary>
    private static byte[] ReadMemory(IntPtr process, IntPtr address, int length) {
      var bytes = new byte[length];
      if (!ReadProcessMemory(process, address, bytes, new UIntPtr((uint)length), out var read) ||
          read.ToUInt64() != (ulong)length)
        throw Win32Failure("ReadProcessMemory");
      return bytes;
    }

    /// <summary>Parses only Node options before the first positional argument.</summary>
    private static string ParseEntryScript(string commandLine, string currentDirectory, string executable) {
      IntPtr argv = CommandLineToArgvW(commandLine, out int argc);
      if (argv == IntPtr.Zero) throw Win32Failure("CommandLineToArgvW");
      try {
        if (argc < 2 || argc > 4096) throw new InvalidOperationException("Node has no file entry script.");
        var arguments = new string[argc];
        for (int i = 0; i < argc; i++) arguments[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
        if (!string.Equals(Path.GetFileName(arguments[0]), Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase))
          throw new InvalidOperationException("Node command line does not match its executable.");

        for (int i = 1; i < argc; i++) {
          string argument = arguments[i];
          if (argument == "--") {
            if (++i >= argc) throw new InvalidOperationException("Node has no file entry script.");
            return ResolveEntryPath(arguments[i], currentDirectory);
          }
          if (argument == "-" || IsRejectedMode(argument))
            throw new InvalidOperationException("Node invocation does not have a file entry script.");

          if (!argument.StartsWith("-", StringComparison.Ordinal))
            return ResolveEntryPath(argument, currentDirectory);

          int equals = argument.IndexOf('=');
          string name = equals < 0 ? argument : argument.Substring(0, equals);
          if (RejectedOptions.Contains(name) || IsCompactRejectedMode(argument))
            throw new InvalidOperationException("Node invocation does not have a file entry script.");
          if (ValueOptions.Contains(name)) {
            if (equals < 0 && ++i >= argc) throw new InvalidOperationException("Node option value is missing.");
            continue;
          }
          if (BooleanOptions.Contains(name))
            continue;
          throw new InvalidOperationException("Unsupported Node option before the entry script.");
        }
        throw new InvalidOperationException("Node has no file entry script.");
      } finally {
        LocalFree(argv);
      }
    }

    /// <summary>Parses Python options and returns only the first actual file argument.</summary>
    private static string ParsePythonEntryScript(string commandLine, string currentDirectory, string executable) {
      IntPtr argv = CommandLineToArgvW(commandLine, out int argc);
      if (argv == IntPtr.Zero) throw Win32Failure("CommandLineToArgvW");
      try {
        if (argc < 2 || argc > 4096) throw new InvalidOperationException("Python has no file entry script.");
        var arguments = new string[argc];
        for (int i = 0; i < argc; i++) arguments[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size));
        if (!string.Equals(Path.GetFileName(arguments[0]), Path.GetFileName(executable), StringComparison.OrdinalIgnoreCase))
          throw new InvalidOperationException("Python command line does not match its executable.");

        for (int i = 1; i < argc; i++) {
          string argument = arguments[i];
          if (argument == "--") {
            if (++i >= argc) throw new InvalidOperationException("Python has no file entry script.");
            return ResolveEntryPath(arguments[i], currentDirectory);
          }
          if (argument == "-" || IsPythonCodeMode(argument))
            throw new InvalidOperationException("Python invocation does not have a file entry script.");
          if (!argument.StartsWith("-", StringComparison.Ordinal))
            return ResolveEntryPath(argument, currentDirectory);

          if (argument == "-W" || argument == "-X") {
            if (++i >= argc) throw new InvalidOperationException("Python option value is missing.");
            continue;
          }
          if (argument.StartsWith("-W", StringComparison.Ordinal) ||
              argument.StartsWith("-X", StringComparison.Ordinal)) continue;
          if (!IsPythonBooleanOptions(argument))
            throw new InvalidOperationException("Unsupported Python option before the entry script.");
        }
        throw new InvalidOperationException("Python has no file entry script.");
      } finally {
        LocalFree(argv);
      }
    }

    /// <summary>Rejects code and module execution, including compact short-option forms.</summary>
    private static bool IsPythonCodeMode(string argument) {
      return argument.Length >= 2 && argument[0] == '-' && argument[1] != '-' &&
        (argument[1] == 'c' || argument[1] == 'm');
    }

    /// <summary>Accepts only Python's known boolean switches, including combinations and repetitions.</summary>
    private static bool IsPythonBooleanOptions(string argument) {
      if (argument.Length < 2 || argument[0] != '-' || argument[1] == '-') return false;
      for (int i = 1; i < argument.Length; i++) {
        switch (argument[i]) {
          case 'u': case 'B': case 'E': case 'I': case 's': case 'S': case 'q': case 'v': case 'O':
            break;
          default:
            return false;
        }
      }
      return true;
    }

    /// <summary>Recognizes Node modes that execute code or select an alternate runner.</summary>
    private static bool IsRejectedMode(string argument) {
      if (RejectedOptions.Contains(argument)) return true;
      return argument.StartsWith("--eval=", StringComparison.Ordinal) ||
        argument.StartsWith("--print=", StringComparison.Ordinal) ||
        argument.StartsWith("--check=", StringComparison.Ordinal) ||
        argument.StartsWith("--input-type=", StringComparison.Ordinal) ||
        argument.StartsWith("--run=", StringComparison.Ordinal);
    }

    /// <summary>Recognizes compact short forms of Node eval, print and check modes.</summary>
    private static bool IsCompactRejectedMode(string argument) {
      return argument.Length > 2 && argument[0] == '-' && argument[1] != '-' &&
        (argument[1] == 'e' || argument[1] == 'p' || argument[1] == 'c');
    }

    /// <summary>Resolves a relative entry path against the Node process current directory.</summary>
    private static string ResolveEntryPath(string entry, string currentDirectory) {
      if (string.IsNullOrWhiteSpace(entry) || entry == "-" || entry.IndexOf('\0') >= 0 ||
          entry.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Node entry script is not a filesystem path.");
      if (IsDriveRelative(entry)) throw new InvalidOperationException("Drive-relative Node entry paths are unsupported.");

      string path;
      if (entry.Length >= 3 && char.IsLetter(entry[0]) && entry[1] == ':' && IsSeparator(entry[2])) {
        path = Path.GetFullPath(entry);
      } else if (entry.StartsWith("\\\\", StringComparison.Ordinal)) {
        path = Path.GetFullPath(entry);
      } else if (IsSeparator(entry[0])) {
        path = Path.GetFullPath(Path.Combine(Path.GetPathRoot(currentDirectory), entry.TrimStart('/', '\\')));
      } else {
        path = Path.GetFullPath(Path.Combine(currentDirectory, entry));
      }
      return path;
    }

    /// <summary>Recognizes drive-relative forms whose per-drive current directory is not in the PEB field.</summary>
    private static bool IsDriveRelative(string path) {
      return path.Length >= 2 && char.IsLetter(path[0]) && path[1] == ':' &&
        (path.Length == 2 || !IsSeparator(path[2]));
    }

    /// <summary>Checks either Windows path separator.</summary>
    private static bool IsSeparator(char value) {
      return value == '\\' || value == '/';
    }

    /// <summary>Creates a bounded pointer addition for a remote structure field.</summary>
    private static IntPtr Add(IntPtr address, int offset) {
      return new IntPtr(checked(address.ToInt64() + offset));
    }

    /// <summary>Creates an exception carrying the last Win32 error without exposing process data.</summary>
    private static InvalidOperationException Win32Failure(string operation) {
      var code = Marshal.GetLastWin32Error();
      return new InvalidOperationException(operation + " failed with Win32 error " + code, new System.ComponentModel.Win32Exception(code));
    }
  }
}
