using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace fast {
  // File effects only. This primitive does not establish runtime quiescence, identity ownership or protected receipts.
  // TxF keeps the original objects/ACLs and makes all source writes and new directories one recoverable commit.
  internal sealed class ScriptPackageFileTransaction : IDisposable {
    private readonly Dictionary<string, SafeFileHandle> directories = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> streams = new List<FileStream>();
    private SafeFileHandle transaction;
    private bool committed;
    internal sealed class OutcomeUnknownException : IOException {
      internal OutcomeUnknownException() : base("Package transaction outcome is unknown. Keep installation blocked until reconciled.") { }
    }

    internal static void VerifyUnchanged(ScriptPackageInstallPreview preview) {
      using (var lease = new ScriptPackageFileTransaction()) {
        lease.LockDirectory(preview.DestinationRoot, false);
        using (var package = lease.OpenPackage(preview)) {
          lease.LockLibrary(preview);
          if (preview.ReceiptSha256 != null) {
            lease.LockDirectory(Path.Combine(preview.DestinationRoot, ScriptPackageReceipts.DirectoryName), false);
            var receipt = lease.OpenFile(ScriptPackageReceipts.PathFor(preview.DestinationRoot), false, false, false);
            RequireHash(receipt, preview.ReceiptSha256, ScriptPackageReceipts.MaxBytes);
          }
          foreach (var entry in preview.Entries.Where(e => e.Kind != "data")) {
            if (!preview.BeforeHashes.TryGetValue(entry.RelativePath, out var before) || before != entry.Sha256)
              throw new IOException("Destination changed after preview.");
            var file = ScriptPackageService.Resolve(preview.DestinationRoot, entry.RelativePath);
            lease.LockDirectory(Path.GetDirectoryName(file), false);
            var stream = lease.OpenFile(file, false, false, false);
            RequireHash(stream, before);
          }
        }
      }
    }

    internal static void VerifyBefore(ScriptPackageInstallPreview preview) {
      using (var lease = new ScriptPackageFileTransaction()) {
        lease.LockDirectory(preview.DestinationRoot, false); lease.LockLibrary(preview);
        if (preview.ReceiptSha256 != null) {
          lease.LockDirectory(Path.Combine(preview.DestinationRoot, ScriptPackageReceipts.DirectoryName), false);
          RequireHash(lease.OpenFile(ScriptPackageReceipts.PathFor(preview.DestinationRoot), false, false, false), preview.ReceiptSha256, ScriptPackageReceipts.MaxBytes);
        }
        foreach (var item in preview.BeforeHashes) {
          var file = ScriptPackageService.Resolve(preview.DestinationRoot, item.Key, false);
          if (item.Value == null) {
            try { File.GetAttributes(file); throw new IOException("Interrupted installation target changed."); }
            catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
          } else {
            lease.LockDirectory(Path.GetDirectoryName(file), false);
            RequireHash(lease.OpenFile(file, false, false, false), item.Value);
          }
        }
      }
    }

    internal static int Apply(ScriptPackageInstallPreview preview, Action revalidate, Action<int> afterStage = null) => ApplyCore(preview, revalidate, afterStage, null);
    internal static int ApplyWithReceipt(ScriptPackageInstallPreview preview, byte[] receipt, Action revalidate, Action<int> afterStage = null) {
      if (receipt == null || receipt.Length == 0 || receipt.Length > ScriptPackageReceipts.MaxBytes) throw new InvalidDataException("Invalid completed-install receipt.");
      return ApplyCore(preview, revalidate, afterStage, receipt);
    }
    // Source files, new directories and the authenticated acquisition record are ONE kernel commit.
    private static int ApplyCore(ScriptPackageInstallPreview preview, Action revalidate, Action<int> afterStage, byte[] completedReceipt) {
      using (var lease = new ScriptPackageFileTransaction()) {
        lease.LockDirectory(preview.DestinationRoot, false);
        using (var package = lease.OpenPackage(preview)) {
          lease.LockLibrary(preview);
          lease.transaction = BeginTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 30000, "FastGoTo script package files");
          Check(!lease.transaction.IsInvalid, "Transactional package installation is unavailable on this filesystem.");
          try {
            var pending = new List<Tuple<ScriptPackageEntry, FileStream>>();
            // Acquire every object before staging any write. Missing targets use CREATE_NEW, never OPEN_ALWAYS.
            foreach (var entry in preview.Entries.Where(e => e.Kind != "data")) {
              ScriptPackageService.ValidatePath(entry.RelativePath);
              if (entry.Bytes == null || entry.Bytes.LongLength != entry.Length || ScriptPackageService.Hash(entry.Bytes) != entry.Sha256 ||
                  !preview.BeforeHashes.TryGetValue(entry.RelativePath, out var before)) throw new InvalidDataException("Invalid installation snapshot.");
              var file = Path.Combine(preview.DestinationRoot, entry.RelativePath.Replace('/', Path.DirectorySeparatorChar));
              lease.LockDirectory(Path.GetDirectoryName(file), true);
              var changed = before != entry.Sha256;
              var stream = lease.OpenFile(file, changed, before == null, true);
              if (before != null) RequireHash(stream, before);
              if (changed) pending.Add(Tuple.Create(entry, stream));
            }
            FileStream receipt = null;
            if (completedReceipt != null) {
              lease.LockDirectory(Path.Combine(preview.DestinationRoot, ScriptPackageReceipts.DirectoryName), true);
              receipt = lease.OpenFile(ScriptPackageReceipts.PathFor(preview.DestinationRoot), true, preview.ReceiptSha256 == null, true);
              if (preview.ReceiptSha256 != null) RequireHash(receipt, preview.ReceiptSha256, ScriptPackageReceipts.MaxBytes);
            }
            revalidate();
            var count = 0;
            foreach (var item in pending) {
              var stream = item.Item2; var entry = item.Item1;
              stream.Position = 0; stream.Write(entry.Bytes, 0, entry.Bytes.Length); stream.SetLength(entry.Bytes.Length); stream.Flush(true);
              RequireHash(stream, entry.Sha256);
              count++; afterStage?.Invoke(count);
            }
            if (receipt != null) {
              receipt.Position = 0; receipt.Write(completedReceipt, 0, completedReceipt.Length); receipt.SetLength(completedReceipt.Length); receipt.Flush(true);
              RequireHash(receipt, ScriptPackageService.Hash(completedReceipt), ScriptPackageReceipts.MaxBytes);
            }
            // The package and all destination objects remain deny-write/delete leased at this point.
            revalidate();
            Check(CommitTransaction(lease.transaction), "Package transaction commit failed; recovery is required if rollback cannot be confirmed.");
            lease.committed = true;
            return count;
          } catch {
            if (!lease.committed && !RollbackTransaction(lease.transaction))
              throw new OutcomeUnknownException();
            throw;
          }
        }
      }
    }

    private void LockLibrary(ScriptPackageInstallPreview preview) {
      var stream = OpenFile(Path.Combine(preview.DestinationRoot, "package.json"), false, false, false);
      if (preview.LibraryManifestSha256 != null) RequireHash(stream, preview.LibraryManifestSha256, 1024 * 1024);
      stream.Position = 0;
      var metadata = ConfigurationRuntimeBridge.Parse(ScriptPackageService.Utf8.GetString(ScriptPackageService.ReadBounded(stream, 1024 * 1024)), 1024 * 1024);
      if ((string)metadata["fastgoto"]?["libraryId"] != preview.LibraryId) throw new IOException("Destination library changed after preview.");
    }

    private FileStream OpenPackage(ScriptPackageInstallPreview preview) {
      LockDirectory(Path.GetDirectoryName(preview.PackagePath), false);
      var stream = OpenFile(preview.PackagePath, false, false, false);
      stream.Position = 0;
      if (ScriptPackageService.Hash(ScriptPackageService.ReadBounded(stream, ScriptPackageService.MaxArchiveBytes)) != preview.PackageSha256)
        throw new IOException("Package changed after preview.");
      return stream;
    }

    private void LockDirectory(string directory, bool allowCreate) {
      directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
      if (directory.EndsWith(":", StringComparison.Ordinal)) directory += Path.DirectorySeparatorChar;
      if (directories.ContainsKey(directory)) return;
      var parent = Path.GetDirectoryName(directory);
      if (!string.IsNullOrEmpty(parent) && !string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase)) LockDirectory(parent, allowCreate);
      SafeFileHandle handle;
      if (allowCreate) {
        handle = OpenTransacted(directory, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero);
        if (handle.IsInvalid) {
          var error = Marshal.GetLastWin32Error(); handle.Dispose();
          if (error != 2 && error != 3) throw new Win32Exception(error, "Cannot lease package directory.");
          Check(CreateDirectoryTransacted(null, directory, IntPtr.Zero, transaction), "Cannot stage package directory.");
          handle = OpenTransacted(directory, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero);
        }
      } else handle = OpenNative(directory, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
      try {
        Check(!handle.IsInvalid, "Cannot lease package directory.");
        Check(GetFileInformationByHandle(handle, out var info) && (info.Attributes & (uint)FileAttributes.ReparsePoint) == 0 &&
          (info.Attributes & (uint)FileAttributes.Directory) != 0 && SamePath(handle, directory), "Package directory changed or is linked.");
        directories.Add(directory, handle); handle = null;
      } finally { handle?.Dispose(); }
    }

    private FileStream OpenFile(string file, bool writable, bool create, bool transacted) {
      var access = writable ? 0xC0000000u : 0x80000000u;
      var flags = writable ? 0x80200000u : 0x00200000u;
      var handle = transacted ? OpenTransacted(file, access, 1, IntPtr.Zero, create ? 1u : 3u, flags, IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero)
        : OpenNative(file, access, 1, IntPtr.Zero, 3, flags, IntPtr.Zero);
      try {
        Check(!handle.IsInvalid, "Cannot lease package file.");
        Check(GetFileInformationByHandle(handle, out var info) && info.NumberOfLinks == 1 &&
          (info.Attributes & ((uint)FileAttributes.ReparsePoint | (uint)FileAttributes.Directory | (writable ? (uint)FileAttributes.ReadOnly : 0))) == 0 && SamePath(handle, file),
          "Package file changed, is linked, or cannot be written.");
        var stream = new FileStream(handle, writable ? FileAccess.ReadWrite : FileAccess.Read); handle = null;
        streams.Add(stream); return stream;
      } finally { handle?.Dispose(); }
    }

    private static void RequireHash(FileStream stream, string expected, int maximum = ScriptPackageService.MaxFileBytes) {
      stream.Position = 0;
      if (ScriptPackageService.Hash(ScriptPackageService.ReadBounded(stream, maximum)) != expected)
        throw new IOException("Destination changed after preview.");
    }
    private static bool SamePath(SafeFileHandle handle, string file) {
      var buffer = new StringBuilder(32768); var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
      if (length == 0 || length >= buffer.Capacity) return false;
      var path = buffer.ToString();
      if (path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) path = @"\\" + path.Substring(8);
      else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path.Substring(4);
      return string.Equals(path.TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(file).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new IOException(message, new Win32Exception(Marshal.GetLastWin32Error())); }
    public void Dispose() {
      foreach (var stream in streams) stream.Dispose();
      transaction?.Dispose();
      foreach (var handle in directories.Values.Reverse()) handle.Dispose();
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation {
      internal uint Attributes;
      internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, AccessTime, WriteTime;
      internal uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }
    [DllImport("KtmW32.dll", EntryPoint = "CreateTransaction", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle BeginTransaction(IntPtr security, IntPtr guid, uint options, uint isolation, uint isolationFlags, uint timeout, string description);
    [DllImport("KtmW32.dll", SetLastError = true)] private static extern bool CommitTransaction(SafeFileHandle transaction);
    [DllImport("KtmW32.dll", SetLastError = true)] private static extern bool RollbackTransaction(SafeFileHandle transaction);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenTransacted(string file, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template, SafeFileHandle transaction, IntPtr version, IntPtr reserved);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryTransacted(string template, string directory, IntPtr security, SafeFileHandle transaction);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenNative(string file, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
  }
}
