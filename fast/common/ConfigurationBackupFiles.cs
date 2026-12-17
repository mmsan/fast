using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace fast {
  /// <summary>Fixed local backup storage. Every final file is immutable; handle-relative rename publishes atomically.
  /// No caller filename, remote volume, reparse point, hard link or arbitrary write operation is accepted.</summary>
  internal static class ConfigurationBackupFiles {
    internal const int MaxBytes = 16 * 1024 * 1024 + 65536;
    private const uint Read = 0x80000000, Write = 0x40000000, Delete = 0x10000;
    /// <summary>Latches any directory mutation during the first-identity history decision.</summary>
    internal sealed class DirectoryChangeLease : IDisposable {
      private IntPtr notification = new IntPtr(-1);

      /// <summary>Arms before enumeration while the existing lease pins the directory pathname.</summary>
      internal DirectoryChangeLease(DirectoryLease directory) {
        directory.Revalidate();
        notification = FindFirstChangeNotification(@"\\?\" + directory.Path, false, 0x11f);
        if (notification == new IntPtr(-1)) throw new IOException("API_TLS_HISTORY_UNVERIFIABLE");
        try { directory.Revalidate(); RequireUnchanged(); }
        catch { Dispose(); throw; }
      }

      /// <summary>Never rearms: even a transient add/remove permanently invalidates this proof.</summary>
      internal void RequireUnchanged() {
        if (notification == new IntPtr(-1) || WaitForSingleObject(notification, 0) != 258)
          throw new IOException("API_TLS_HISTORY_CHANGED");
      }

      /// <summary>Ends observation only after commit or an aborted first-use attempt.</summary>
      public void Dispose() {
        if (notification == new IntPtr(-1)) return;
        FindCloseChangeNotification(notification);
        notification = new IntPtr(-1);
      }
    }
    internal sealed class DirectoryLease : IDisposable {
      internal string Path, Identity;
      internal SafeFileHandle Handle;
      private readonly List<SafeFileHandle> parents = new List<SafeFileHandle>();
      private readonly List<string> parentPaths = new List<string>();
      internal DirectoryLease(string path, string expectedIdentity = null) {
        try {
          Path = System.IO.Path.GetFullPath(path);
          var root = System.IO.Path.GetPathRoot(Path);
          if (!string.Equals(Path, root, StringComparison.OrdinalIgnoreCase)) Path = Path.TrimEnd(System.IO.Path.DirectorySeparatorChar);
          if (Path.StartsWith(@"\\", StringComparison.Ordinal) || string.IsNullOrEmpty(root) || Path.Length > 32000 ||
              !System.IO.Path.IsPathRooted(Path)) throw new IOException();
          var type = new DriveInfo(root).DriveType;
          if (type != DriveType.Fixed && type != DriveType.Removable) throw new IOException();
          // Lock every ancestor against rename/deletion; OPEN_REPARSE_POINT plus handle identity closes path substitutions.
          var chain = new List<string>();
          for (var at = Path; !string.IsNullOrEmpty(at); at = System.IO.Path.GetDirectoryName(at)) chain.Add(at);
          chain.Reverse();
          foreach (var at in chain) {
            // Zero desired access is metadata-only and does not enforce delete sharing on Windows.
            // FILE_LIST_DIRECTORY makes this a read lease; no FILE_SHARE_DELETE pins each ancestor.
            // Share ordinary directory reads/writes so atomic publication can open its destination parent.
            var handle = CreateFile(at, 1, 3, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);
            if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
            parents.Add(handle); parentPaths.Add(at);
            var info = Inspect(handle); if ((info.Attributes & 0x400) != 0 || (info.Attributes & 0x10) == 0 || !SamePath(FinalPath(handle), at)) throw new IOException();
            if (SamePath(at, Path)) { Handle = handle; Identity = Fingerprint(info); }
          }
          if (Handle == null || expectedIdentity != null && Identity != expectedIdentity) throw new IOException();
        } catch { Dispose(); throw; }
      }
      internal void Revalidate() {
        if (Handle == null || parents.Count != parentPaths.Count) throw new IOException();
        for (var index = 0; index < parents.Count; index++) {
          var info = Inspect(parents[index]);
          if ((info.Attributes & 0x400) != 0 || (info.Attributes & 0x10) == 0 || !SamePath(FinalPath(parents[index]), parentPaths[index])) throw new IOException();
        }
        if (Fingerprint(Inspect(Handle)) != Identity) throw new IOException();
      }
      internal string Child(string name) {
        Revalidate();
        if (string.IsNullOrEmpty(name) || name.Length > 160 || name != System.IO.Path.GetFileName(name) || name.IndexOfAny(new[] { ':', '/', '\\', '\0' }) >= 0) throw new IOException();
        return System.IO.Path.Combine(Path, name);
      }
      public void Dispose() { foreach (var handle in parents) handle.Dispose(); parents.Clear(); parentPaths.Clear(); Handle = null; }
    }
    internal sealed class FileLease : IDisposable {
      internal DirectoryLease Directory;
      internal FileStream Stream;
      internal string Hash;
      internal byte[] Bytes;
      private bool ownDirectory;
      internal FileLease(string path) {
        ownDirectory = true;
        try { Directory = new DirectoryLease(System.IO.Path.GetDirectoryName(path)); Open(System.IO.Path.GetFileName(path), false); }
        catch { Dispose(); throw; }
      }
      internal FileLease(DirectoryLease directory, string name, bool deleteAccess) {
        Directory = directory;
        try { Open(name, deleteAccess); } catch { Dispose(); throw; }
      }
      private void Open(string name, bool deleteAccess) {
        var path = Directory.Child(name);
        var handle = CreateFile(path, Read | (deleteAccess ? Delete : 0), 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
        try {
          var info = Inspect(handle);
          if ((info.Attributes & (0x400 | 0x10)) != 0 || info.NumberOfLinks != 1 || !SamePath(FinalPath(handle), path)) throw new IOException();
          Stream = new FileStream(handle, FileAccess.Read); handle = null;
          if (Stream.Length < 64 || Stream.Length > MaxBytes) throw new IOException();
          Bytes = new byte[checked((int)Stream.Length)]; var offset = 0;
          while (offset < Bytes.Length) { var count = Stream.Read(Bytes, offset, Bytes.Length - offset); if (count == 0) throw new EndOfStreamException(); offset += count; }
          Hash = Digest(Bytes);
        } finally { handle?.Dispose(); }
      }
      internal void Revalidate() {
        if (Stream == null || Stream.Length != Bytes.Length || Inspect(Stream.SafeFileHandle).NumberOfLinks != 1) throw new IOException();
        Stream.Position = 0; using (var sha = SHA256.Create())
          if (Hex(sha.ComputeHash(Stream)) != Hash) throw new IOException();
      }
      internal void DeleteExact() {
        Revalidate(); var data = Marshal.AllocHGlobal(1);
        try { Marshal.WriteByte(data, 1); if (!SetFileInformationByHandle(Stream.SafeFileHandle, 4, data, 1)) throw new IOException(); }
        finally { Marshal.FreeHGlobal(data); }
      }
      public void Dispose() { Stream?.Dispose(); Stream = null; HostDataProtection.Clear(Bytes); Bytes = null; if (ownDirectory) Directory?.Dispose(); }
    }

    /// <summary>Retires only the locked legacy shortcut whose published copy has identical bytes.</summary>
    internal static void RetireShortcutCopy(DirectoryLease source, DirectoryLease destination, string name) {
      if (!string.Equals(Path.GetExtension(name), ".scs", StringComparison.OrdinalIgnoreCase)) return;
      using (var target = File.OpenRead(destination.Child(name)))
      using (var handle = CreateFile(source.Child(name), Read | Delete, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero)) {
        if (handle.IsInvalid) return;
        var original = Inspect(handle);
        var copy = Inspect(target.SafeFileHandle);
        if (original.NumberOfLinks != 1 || copy.NumberOfLinks != 1 ||
            ((original.Attributes | copy.Attributes) & 0x400) != 0 ||
            !SamePath(FinalPath(handle), source.Child(name)) ||
            !SamePath(FinalPath(target.SafeFileHandle), destination.Child(name))) return;
        using (var input = new FileStream(handle, FileAccess.Read))
        using (var sha = SHA256.Create()) {
          if (input.Length != target.Length || Hex(sha.ComputeHash(input)) != Hex(sha.ComputeHash(target))) return;
          var data = Marshal.AllocHGlobal(1);
          try {
            Marshal.WriteByte(data, 1);
            if (!SetFileInformationByHandle(handle, 4, data, 1)) throw new IOException();
          } finally { Marshal.FreeHGlobal(data); }
        }
      }
    }

    internal static string Publish(DirectoryLease directory, string owner, string backupId, byte[] bytes) {
      if (!ConfigurationRuntimeBridge.Uuid(owner) || !ConfigurationRuntimeBridge.Uuid(backupId) || bytes == null || bytes.Length > MaxBytes) throw new IOException();
      var finalName = "fastgoto-config-v2-" + owner + "-" + backupId + ".fgbackup";
      var tempName = ".fastgoto-config-" + backupId + ".tmp";
      // Stable journal-owned name prevents repeated crashes from creating unbounded orphan temps.
      // An interrupted partial temp is left intact and fails closed for explicit maintenance.
      var resume = File.Exists(directory.Child(tempName));
      var handle = CreateFile(directory.Child(tempName), Read | Write | Delete, 0, IntPtr.Zero, resume ? 3u : 1u,
        0x00200000 | 0x80000000, IntPtr.Zero); // CREATE_NEW; OPEN_REPARSE_POINT; FILE_FLAG_WRITE_THROUGH.
      if (handle.IsInvalid) { handle.Dispose(); throw new IOException(); }
      var published = false;
      using (var stream = new FileStream(handle, FileAccess.ReadWrite)) {
        try {
          var info = Inspect(handle);
          if (info.NumberOfLinks != 1 || (info.Attributes & (0x400 | 0x10)) != 0 || !SamePath(FinalPath(handle), directory.Child(tempName))) throw new IOException();
          if (resume) {
            if (stream.Length != bytes.Length) throw new IOException();
            using (var sha = SHA256.Create()) if (Hex(sha.ComputeHash(stream)) != Digest(bytes)) throw new IOException();
          } else { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
          stream.Position = 0;
          using (var sha = SHA256.Create()) if (Hex(sha.ComputeHash(stream)) != Digest(bytes)) throw new IOException();
          RenameExact(handle, directory.Handle, finalName); // Source handle, never a reopened temporary pathname.
          published = true;
          if (!SamePath(FinalPath(handle), directory.Child(finalName)) || stream.Length != bytes.Length) throw new IOException();
          stream.Flush(true); return finalName;
        } finally {
          if (!published && !resume) {
            // Delete only our still-open temp handle. A path swap cannot redirect cleanup to another file.
            var data = Marshal.AllocHGlobal(1);
            try { Marshal.WriteByte(data, 1); SetFileInformationByHandle(handle, 4, data, 1); } finally { Marshal.FreeHGlobal(data); }
          }
        }
      }
    }
    private static void RenameExact(SafeFileHandle file, SafeFileHandle parent, string name) {
      var nameBytes = Encoding.Unicode.GetBytes(name);
      var offset = checked((int)Marshal.OffsetOf(typeof(RenameInfo), nameof(RenameInfo.FirstCharacter)));
      var size = checked(offset + nameBytes.Length); var pointer = Marshal.AllocHGlobal(size);
      try {
        for (var index = 0; index < size; index++) Marshal.WriteByte(pointer, index, 0);
        var info = new RenameInfo { ReplaceIfExists = 0, RootDirectory = parent.DangerousGetHandle(), FileNameLength = (uint)nameBytes.Length };
        Marshal.StructureToPtr(info, pointer, false); Marshal.Copy(nameBytes, 0, IntPtr.Add(pointer, offset), nameBytes.Length);
        // Never replace an existing file; publish a complete immutable generation atomically. Own-file rotation follows DB acknowledgement.
        // The Win32 wrapper rejects this non-null RootDirectory on supported Windows hosts.
        // Native FileRenameInformation preserves the exact held parent; never fall back to a path-based rename.
        if (NtSetInformationFile(file, out var status, pointer, (uint)size, 10) != 0) throw new IOException();
      } finally { Marshal.FreeHGlobal(pointer); }
    }
    internal static string Digest(byte[] bytes) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes)); }
    private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    private static bool SamePath(string a, string b) => string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    private static string Fingerprint(FileInfo value) => value.VolumeSerialNumber.ToString("x8") + ":" + value.FileIndexHigh.ToString("x8") + value.FileIndexLow.ToString("x8");
    private static FileInfo Inspect(SafeFileHandle handle) { if (!GetFileInformationByHandle(handle, out var info)) throw new IOException(); return info; }
    private static string FinalPath(SafeFileHandle handle) {
      var buffer = new StringBuilder(32768); var count = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
      if (count == 0 || count >= buffer.Capacity) throw new IOException();
      var path = buffer.ToString(); if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + path.Substring(8);
      return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Substring(4) : path;
    }
    [StructLayout(LayoutKind.Sequential)] private struct IoStatusBlock { internal IntPtr Status; internal UIntPtr Information; }
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status, IntPtr information, uint length, int informationClass);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct RenameInfo { internal byte ReplaceIfExists; internal IntPtr RootDirectory; internal uint FileNameLength; internal char FirstCharacter; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInfo {
      internal uint Attributes; internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
      internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, IntPtr information, uint length);
    [DllImport("kernel32.dll", EntryPoint = "FindFirstChangeNotificationW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstChangeNotification(string path, [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindCloseChangeNotification(IntPtr handle);
  }
}
