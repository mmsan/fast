using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using FastBroker;
using Microsoft.Win32.SafeHandles;

namespace FastInstaller
{
    /// <summary>Retains a candidate installed tree while comparing it with authenticated private staging and repairing its DACLs.</summary>
    internal sealed class CoreRepairTree : IDisposable
    {
        private const uint Read = 0x80000000, WriteDacl = 0x40000;
        private const uint OpenPhysical = 0x02200000;
        private const uint OwnerDaclLabel = 0x15, ProtectedDacl = 0x80000004;
        private readonly SecurityIdentifier owner;
        private readonly List<Entry> entries = new List<Entry>();

        private sealed class Entry
        {
            internal string Path;
            internal string Signed;
            internal bool Directory;
            internal SafeFileHandle Handle;
            internal bool Repair;
        }

        /// <summary>Accepts the trusted user owning this current-user installation.</summary>
        internal CoreRepairTree(SecurityIdentifier owner)
        {
            this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        }

        /// <summary>Requests verified replacement for mismatched contents, inventory, or an ACL Windows cannot update.</summary>
        internal bool RepairIfMatching(string verified, string actual, bool pending, Action markPending)
        {
            if (!Capture(verified, actual, true, null) || !entries.All(e => e.Directory ? SameChildren(e.Signed, e.Path) : Matches(e)))
                return false;
            bool hardening = pending || entries.Any(e => e.Repair);
            if (hardening)
            {
                markPending();
                foreach (var entry in entries.Where(e => e.Repair))
                    if (!TryProtect(entry)) return false;
                // A prior interrupted repair may have already removed every visible writable ACE.
                foreach (var entry in entries.Where(e => !e.Directory)) DemandSoleFileHandle(entry.Handle);
            }
            foreach (var entry in entries)
            {
                PhysicalAssetHandles.ValidateHandle(entry.Handle, entry.Path, entry.Directory);
                if (ProposedDacl(entry.Handle, entry.Path) != null)
                    throw new InvalidDataException("Core permissions changed during repair.");
                if (!HasOnlyPackageStream(entry) || entry.Directory && !SameChildren(entry.Signed, entry.Path)) return false;
                if (!entry.Directory && hardening && !Matches(entry)) return false;
            }
            return true;
        }

        /// <summary>Opens only names from private signed staging and holds every ancestor and regular child against replacement.</summary>
        private bool Capture(string signed, string path, bool directory, SafeFileHandle parent)
        {
            SafeFileHandle handle;
            if (parent == null)
            {
                handle = PhysicalAssetHandles.OpenDirectory(path, Read | WriteDacl, 1, IntPtr.Zero, 3, OpenPhysical, IntPtr.Zero);
                if (handle.IsInvalid && Marshal.GetLastWin32Error() == 5)
                {
                    handle.Dispose();
                    handle = PhysicalAssetHandles.OpenDirectory(path, Read, 1, IntPtr.Zero, 3, OpenPhysical, IntPtr.Zero);
                }
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    if (error == 2 || error == 3) return false;
                    throw new Win32Exception(error, "Cannot pin installed Core root.");
                }
            }
            else handle = OpenChild(parent, System.IO.Path.GetFileName(path));
            if (handle == null) return false;
            var entry = new Entry { Path = path, Signed = signed, Handle = handle, Directory = directory };
            entries.Add(entry);
            PhysicalAssetHandles.ValidateHandle(handle, path, directory);
            entry.Repair = ProposedDacl(handle, path) != null;
            if (!HasOnlyPackageStream(entry)) return false;
            if (!directory) return true;
            // Pin an actual child before enumerating by path. Windows rejects reparse conversion on nonempty directories.
            if (!Directory.EnumerateFileSystemEntries(signed).Any()) return false;
            foreach (var child in Directory.EnumerateFileSystemEntries(signed))
                if (!Capture(child, System.IO.Path.Combine(path, System.IO.Path.GetFileName(child)), Directory.Exists(child), handle))
                    return false;
            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct UnicodeName { internal ushort Length, MaximumLength; internal IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)]
        private struct ObjectAttributes
        {
            internal int Length;
            internal IntPtr Root, Name;
            internal uint Attributes;
            internal IntPtr Security, QualityOfService;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct IoStatus { internal IntPtr Status, Information; }

        /// <summary>Accepts the unnamed package file data only, since a file oplock covers a single NTFS stream.</summary>
        private static bool HasOnlyPackageStream(Entry entry)
        {
            const int fileStreamInfo = 7;
            var buffer = new byte[64];
            if (!GetFileInformationByHandleEx(entry.Handle, fileStreamInfo, buffer, (uint)buffer.Length))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 38) return entry.Directory; // Directories have no unnamed data stream.
                if (error == 234 || error == 122) return false; // Extra stream data cannot fit the sole allowed entry.
                throw new Win32Exception(error, "Cannot inspect installed Core data streams.");
            }
            return !entry.Directory && BitConverter.ToUInt32(buffer, 0) == 0 && BitConverter.ToUInt32(buffer, 4) == 14 &&
                Encoding.Unicode.GetString(buffer, 24, 14) == "::$DATA";
        }

        /// <summary>Opens one exact signed child relative to its retained directory without traversing a reparse target.</summary>
        private static SafeFileHandle OpenChild(SafeFileHandle parent, string name)
        {
            var length = checked((ushort)(name.Length * 2));
            var text = Marshal.StringToHGlobalUni(name);
            var unicode = IntPtr.Zero;
            try
            {
                unicode = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeName)));
                Marshal.StructureToPtr(new UnicodeName { Length = length, MaximumLength = length, Buffer = text }, unicode, false);
                var attributes = new ObjectAttributes { Length = Marshal.SizeOf(typeof(ObjectAttributes)),
                    Root = parent.DangerousGetHandle(), Name = unicode, Attributes = 0x1040 }; // OBJ_DONT_REPARSE | OBJ_CASE_INSENSITIVE
                var status = NtOpenFile(out var handle, Read | WriteDacl, ref attributes, out _, 1, 0x00204000);
                if (status == unchecked((int)0xc0000022))
                {
                    handle?.Dispose();
                    status = NtOpenFile(out handle, Read, ref attributes, out _, 1, 0x00204000);
                }
                if (status == 0) return handle;
                handle?.Dispose();
                var error = unchecked((int)RtlNtStatusToDosError(status));
                if (error == 2 || error == 3) return null;
                throw new Win32Exception(error, "Cannot pin installed Core child.");
            }
            finally
            {
                Marshal.FreeHGlobal(unicode);
                Marshal.FreeHGlobal(text);
                GC.KeepAlive(parent);
            }
        }

        /// <summary>Requires exact direct names and a nonempty signed child set in every retained directory.</summary>
        private static bool SameChildren(string signed, string actual)
        {
            var names = new HashSet<string>(Directory.EnumerateFileSystemEntries(signed).Select(System.IO.Path.GetFileName),
                StringComparer.Ordinal);
            if (names.Count == 0) return false;
            foreach (var path in Directory.EnumerateFileSystemEntries(actual))
                if (!names.Remove(System.IO.Path.GetFileName(path))) return false;
            return names.Count == 0;
        }

        /// <summary>Hashes the verified extraction and the locked physical single-link input, including schema-4 hashless members.</summary>
        private static bool Matches(Entry entry)
        {
            using (var signed = File.OpenRead(entry.Signed))
            using (var handle = ReOpenFile(entry.Handle, Read, 1, OpenPhysical))
            using (var sha = SHA256.Create())
            {
                PhysicalAssetHandles.ValidateHandle(handle, entry.Path, false);
                using (var actual = new FileStream(handle, FileAccess.Read))
                    return actual.Length == signed.Length && sha.ComputeHash(actual).SequenceEqual(sha.ComputeHash(signed));
            }
        }

        /// <summary>Sets the pinned object's discretionary ACL, requesting replacement if the write fails.</summary>
        private bool TryProtect(Entry entry)
        {
            PhysicalAssetHandles.ValidateHandle(entry.Handle, entry.Path, entry.Directory);
            var descriptor = ProposedDacl(entry.Handle, entry.Path);
            if (descriptor == null) return true;
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            return SetKernelObjectSecurity(entry.Handle, ProtectedDacl, bytes);
        }

        /// <summary>Validates owner, label and plain ACEs and removes only untrusted Modify-or-narrower write rights.</summary>
        private RawSecurityDescriptor ProposedDacl(SafeFileHandle handle, string path)
        {
            IntPtr descriptor;
            uint error = GetSecurityInfo(handle, 1, OwnerDaclLabel, out _, out _, out _, out _, out descriptor);
            if (error != 0) throw new Win32Exception((int)error, "Cannot inspect installed Core security.");
            RawSecurityDescriptor security;
            try
            {
                uint length = GetSecurityDescriptorLength(descriptor);
                if (length < 20 || length > 262144) throw new InvalidDataException("Invalid Core security descriptor.");
                var bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                security = new RawSecurityDescriptor(bytes, 0);
            }
            finally { LocalFree(descriptor); }
            InstallationScope.ValidateIntegrityDescriptor(security, path);
            var acl = security.DiscretionaryAcl;
            if (acl == null || security.Owner == null || !InstallationScope.IsTrusted(security.Owner, owner))
                throw new InvalidDataException("Untrusted Core ownership or missing DACL.");
            const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete |
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
            bool changed = false;
            for (int index = acl.Count - 1; index >= 0; index--)
            {
                var ace = acl[index] as CommonAce;
                if (ace == null || ace.IsCallback ||
                    (ace.AceQualifier != AceQualifier.AccessAllowed && ace.AceQualifier != AceQualifier.AccessDenied))
                    throw new InvalidDataException("Unsupported Core access rule.");
                var mask = (FileSystemRights)ace.AccessMask;
                if (ace.AceQualifier != AceQualifier.AccessAllowed || (mask & writes) == 0 ||
                    InstallationScope.IsTrusted(ace.SecurityIdentifier, owner)) continue;
                if (!security.Owner.Equals(owner) || (mask & ~(FileSystemRights.Modify | FileSystemRights.Synchronize)) != 0)
                    throw new InvalidDataException("Untrusted Core access exceeds recoverable rights.");
                ace.AccessMask = (int)(mask & ~writes);
                if (ace.AccessMask == 0) acl.RemoveAce(index);
                changed = true;
            }
            if (!changed) return null;
            foreach (GenericAce ace in acl) ace.AceFlags &= ~AceFlags.Inherited;
            security.SetFlags(security.ControlFlags | ControlFlags.DiscretionaryAclProtected);
            return security;
        }

        /// <summary>After hardening, excludes outstanding metadata-only handles that Windows share-mode checks do not count.</summary>
        private static void DemandSoleFileHandle(SafeFileHandle file)
        {
            const int pending = 997, notGranted = 300, notFound = 1168, aborted = 995;
            const uint requestLevelOne = 0x00090000;
            using (var done = new EventWaitHandle(false, EventResetMode.ManualReset))
            {
                var state = new NativeOverlapped { EventHandle = done.SafeWaitHandle.DangerousGetHandle() };
                var memory = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                try
                {
                    for (int attempt = 0; ; attempt++)
                    {
                        Marshal.StructureToPtr(state, memory, false);
                        bool immediate = DeviceIoControl(file, requestLevelOne, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, memory);
                        if (immediate) throw new IOException("Exclusive Core handle check completed without granting a lock.");
                        int error = Marshal.GetLastWin32Error();
                        if (error == pending) break;
                        if (error != notGranted || attempt == 2)
                            throw new Win32Exception(error, "Cannot exclude outstanding handles on the installed Core.");
                        Thread.Sleep(40);
                    }
                    // The asynchronous request remains live until cancellation or a benign post-hardening opener.
                    bool cancelled = CancelIoEx(file, memory);
                    int cancelError = cancelled ? 0 : Marshal.GetLastWin32Error();
                    if (!GetOverlappedResult(file, memory, out _, true))
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error != aborted) throw new Win32Exception(error);
                    }
                    if (cancelError != 0 && cancelError != notFound) throw new Win32Exception(cancelError);
                }
                finally { Marshal.FreeHGlobal(memory); }
            }
        }

        /// <summary>Releases the exact tree in reverse order after admission or before a verified replacement.</summary>
        public void Dispose()
        {
            for (int i = entries.Count - 1; i >= 0; i--) entries[i].Handle.Dispose();
        }

        [DllImport("advapi32.dll")]
        private static extern uint GetSecurityInfo(SafeFileHandle handle, uint objectType, uint information,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
        [DllImport("advapi32.dll")]
        private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte[] descriptor);
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr value);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeFileHandle ReOpenFile(SafeFileHandle original, uint access, uint share, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int information, [Out] byte[] value, uint length);
        [DllImport("ntdll.dll")]
        private static extern int NtOpenFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
            out IoStatus status, uint share, uint options);
        [DllImport("ntdll.dll")]
        private static extern uint RtlNtStatusToDosError(int status);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle file, uint code, IntPtr input, uint inputLength,
            IntPtr output, uint outputLength, out uint returned, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetOverlappedResult(SafeFileHandle file, IntPtr overlapped, out uint transferred, bool wait);
    }
}
