using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using static FastInstaller.InstallerText;

namespace FastInstaller
{
    /// <summary>Expands only authenticated, bounded archive members into a fresh protected staging tree.</summary>
    internal static class ZipPayload
    {
        // Count completed files as work so tiny and empty members also advance extraction progress.
        internal const long ProgressFileWeight = 64 * 1024;

        /// <summary>Returns a locked authenticated archive, or null when its bytes are missing or changed.</summary>
        internal static FileStream OpenVerified(string source, InstallFile archive, CancellationToken cancellation)
        {
            InstallerEngine.CheckPlainAncestors(source);
            if (!File.Exists(source)) return null;
            var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                using (var hash = SHA256.Create())
                    if (input.Length != archive.Size ||
                        BitConverter.ToString(hash.ComputeHash(input)).Replace("-", "").ToLowerInvariant() != archive.Sha256)
                    {
                        input.Dispose();
                        return null;
                    }
                cancellation.ThrowIfCancellationRequested();
                input.Position = 0;
                return input;
            }
            catch { input.Dispose(); throw; }
        }

        /// <summary>Retains bytes from the verified locked archive without hashing the same input a second time.</summary>
        internal static void CopyVerified(FileStream input, string destination, InstallFile archive, CancellationToken cancellation,
            Action<long> copied = null)
        {
            var partial = destination + ".part";
            InstallerEngine.CheckPlainAncestors(destination);
            InstallerEngine.CheckPlainAncestors(partial);
            input.Position = 0;
            using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[64 * 1024];
                long received = 0;
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellation.ThrowIfCancellationRequested();
                    received = checked(received + count);
                    if (received > archive.Size) throw new InvalidDataException(T("暂存文件校验失败: {0}", archive.Path));
                    output.Write(buffer, 0, count);
                    copied?.Invoke(count);
                }
                if (received != archive.Size) throw new InvalidDataException(T("暂存文件校验失败: {0}", archive.Path));
                output.Flush(true);
            }
            InstallerEngine.CheckPlainAncestors(destination);
            if (File.Exists(destination)) File.Replace(partial, destination, null);
            else File.Move(partial, destination);
            input.Position = 0;
        }

        /// <summary>Authenticates the locked transport object before checking and expanding its exact entry inventory.</summary>
        internal static void Extract(string source, InstallFile archive, InstallFile[] members, string root,
            CancellationToken cancellation, bool deduplicate = false, Action<long> copied = null)
        {
            using (var input = OpenVerified(source, archive, cancellation))
            {
                if (input == null) throw new InvalidDataException(T("暂存文件校验失败: {0}", archive.Path));
                ExtractVerified(input, archive, members, root, cancellation, deduplicate, copied);
            }
        }

        /// <summary>Expands the authenticated handle while preserving exact member paths, types and byte bounds.</summary>
        internal static void ExtractVerified(FileStream input, InstallFile archive, InstallFile[] members, string root,
            CancellationToken cancellation, bool deduplicate = false, Action<long> copied = null)
        {
            using (var zip = new ZipArchive(input, ZipArchiveMode.Read, true))
            {
                var paths = members.ToDictionary(file => file.Path, StringComparer.OrdinalIgnoreCase);
                var signedSources = members.Any(file => file.Source != null);
                var groups = signedSources
                    ? paths.Values.GroupBy(file => file.Source, StringComparer.Ordinal)
                        .Select(group => group.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray())
                    : deduplicate
                    ? paths.Values.GroupBy(file => file.Sha256, StringComparer.Ordinal)
                        .Select(group => group.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray())
                    : paths.Values.Select(file => new[] { file });
                var expected = groups.ToDictionary(group => group[0].Path, StringComparer.OrdinalIgnoreCase);
                if (expected.Values.Any(group => group.Any(file => file.Archive != archive.Path || file.Size != group[0].Size ||
                    signedSources && (file.Source != group[0].Path || !deduplicate && file.Source != file.Path))))
                    throw new InvalidDataException(T("安装文件条目无效: {0}", archive.Path));
                if (zip.Entries.Count != expected.Count)
                    throw new InvalidDataException(T("安装文件条目无效: {0}", archive.Path));
                var entries = zip.Entries.ToArray();
                var plans = new InstallFile[entries.Length][];
                for (var index = 0; index < entries.Length; index++)
                {
                    var entry = entries[index];
                    cancellation.ThrowIfCancellationRequested();
                    InstallManifest.ValidatePath(entry.FullName, true);
                    InstallFile[] copies;
                    var unixType = (entry.ExternalAttributes >> 16) & 0xf000;
                    if (!expected.TryGetValue(entry.FullName, out copies) || entry.FullName != copies[0].Path ||
                        entry.Length != copies[0].Size ||
                        (unixType != 0 && unixType != 0x8000) || (entry.ExternalAttributes & 0x400) != 0)
                        throw new InvalidDataException(T("安装文件条目无效: {0}", entry.FullName));
                    expected.Remove(entry.FullName);
                    plans[index] = copies;
                }
                var workers = Math.Min(entries.Length, Math.Min(4, Environment.ProcessorCount));
                if (workers < 2)
                {
                    var buffer = new byte[64 * 1024];
                    for (var index = 0; index < entries.Length; index++)
                        ExtractMember(entries[index], plans[index], root, buffer, cancellation, copied);
                    return;
                }
                var next = -1;
                ExceptionDispatchInfo failure = null;
                var progressLock = new object();
                Action<long> report = copied == null ? (Action<long>)null : count =>
                {
                    lock (progressLock) copied(count);
                };
                using (var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
                    Parallel.For(0, workers, worker =>
                    {
                        try
                        {
                            using (var view = new ArchiveReadView(input))
                            using (var reader = new ZipArchive(view, ZipArchiveMode.Read))
                            {
                                var workerEntries = reader.Entries;
                                var buffer = new byte[64 * 1024];
                                int index;
                                while (!stopped.IsCancellationRequested && (index = Interlocked.Increment(ref next)) < plans.Length)
                                    ExtractMember(workerEntries[index], plans[index], root, buffer, stopped.Token, report);
                            }
                        }
                        catch (Exception error)
                        {
                            Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
                            stopped.Cancel();
                        }
                    });
                failure?.Throw();
                cancellation.ThrowIfCancellationRequested();
            }
        }

        /// <summary>Expands one authenticated source before restoring its independent deduplicated copies.</summary>
        private static void ExtractMember(ZipArchiveEntry entry, InstallFile[] copies, string root, byte[] buffer,
            CancellationToken cancellation, Action<long> copied)
        {
            cancellation.ThrowIfCancellationRequested();
            using (var content = entry.Open())
            using (var output = CreateMemberFile(root, copies[0]))
            {
                CopyMember(content, output, copies[0], buffer, cancellation, copied);
                for (var index = 1; index < copies.Length; index++)
                {
                    cancellation.ThrowIfCancellationRequested();
                    output.Position = 0;
                    using (var copy = CreateMemberFile(root, copies[index]))
                        CopyMember(output, copy, copies[index], buffer, cancellation, copied);
                }
            }
        }

        /// <summary>Gives each ZIP reader its own cursor over the same locked authenticated transport bytes.</summary>
        private sealed class ArchiveReadView : Stream
        {
            private readonly FileStream input;
            private readonly long length;
            private long position;

            /// <summary>Retains the caller-owned archive handle without reopening its path.</summary>
            internal ArchiveReadView(FileStream input)
            {
                this.input = input;
                lock (input) length = input.Length;
            }

            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position
            {
                get { return position; }
                set { Seek(value, SeekOrigin.Begin); }
            }

            /// <summary>Moves only this reader's cursor, leaving the shared handle untouched until an atomic read.</summary>
            public override long Seek(long offset, SeekOrigin origin)
            {
                if (origin < SeekOrigin.Begin || origin > SeekOrigin.End) throw new ArgumentOutOfRangeException(nameof(origin));
                var next = checked(offset + (origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? position : Length));
                if (next < 0) throw new IOException();
                return position = next;
            }

            /// <summary>Serializes each seek and read pair while decompression and staged writes run independently.</summary>
            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (input)
                {
                    input.Position = position;
                    var read = input.Read(buffer, offset, count);
                    position += read;
                    return read;
                }
            }

            /// <summary>Provides the required no-op flush for the read-only view.</summary>
            public override void Flush()
            {
            }

            /// <summary>Rejects mutation of authenticated archive bytes.</summary>
            public override void SetLength(long value)
            {
                throw new NotSupportedException();
            }

            /// <summary>Rejects writes to authenticated archive bytes.</summary>
            public override void Write(byte[] buffer, int offset, int count)
            {
                throw new NotSupportedException();
            }
        }

        /// <summary>Creates an independent staged file while retaining its handle against replacement during copying.</summary>
        private static FileStream CreateMemberFile(string root, InstallFile member)
        {
            InstallManifest.ValidatePath(member.Path, true);
            var target = Path.Combine(root, member.Path.Replace('/', Path.DirectorySeparatorChar));
            InstallerEngine.CheckPlainAncestors(target);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            InstallerEngine.CheckPlainAncestors(target);
            return new FileStream(target, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        }

        /// <summary>Copies authenticated content within signed byte bounds without rehashing expanded files.</summary>
        private static void CopyMember(Stream content, Stream output, InstallFile member, byte[] buffer,
            CancellationToken cancellation, Action<long> copied)
        {
            long received = 0;
            int count;
            while ((count = content.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                received = checked(received + count);
                if (received > member.Size)
                    throw new InvalidDataException(T("暂存文件校验失败: {0}", member.Path));
                output.Write(buffer, 0, count);
                copied?.Invoke(count);
            }
            if (received != member.Size) throw new InvalidDataException(T("暂存文件校验失败: {0}", member.Path));
            if (InstallManifest.RequiresFileAuthentication(member.Path))
            {
                output.Position = 0;
                using (var hash = SHA256.Create())
                    if (BitConverter.ToString(hash.ComputeHash(output)).Replace("-", "").ToLowerInvariant() != member.Sha256)
                        throw new InvalidDataException(T("暂存文件校验失败: {0}", member.Path));
            }
            copied?.Invoke(ProgressFileWeight);
        }
    }
}
