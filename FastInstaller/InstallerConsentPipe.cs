using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FastBroker
{
    /// <summary>Restricts a one-use installer handoff to the actual Windows pipe peers.</summary>
    public static class InstallerConsentPipe
    {
        private const string Prefix = "FastGoTo-setup-";
        private const int ConnectMilliseconds = 15000;
        private const uint QueryProcess = 0x1000;
        private const uint Synchronize = 0x100000;
        private const uint WaitTimeout = 258;

        /// <summary>Reports the launched process's exit before an authenticated handoff was ready.</summary>
        public sealed class ChildExitedException : IOException
        {
            public int ExitCode { get; }

            /// <summary>Retains only the numeric process exit code.</summary>
            internal ChildExitedException(int exitCode) : base("InstallerPipeChildExited")
            {
                ExitCode = exitCode;
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int length);

        /// <summary>Retains the exact live pipe server process during authentication and the request read.</summary>
        public sealed class ServerProcess : IDisposable
        {
            internal SafeProcessHandle Handle { get; }
            public int Id { get; }

            /// <summary>Owns the query and synchronization handle for the OS-reported server.</summary>
            internal ServerProcess(int id, SafeProcessHandle handle)
            {
                Id = id;
                Handle = handle;
            }

            /// <summary>Rejects a handoff whose initiating process has already terminated.</summary>
            public void DemandAlive()
            {
                if (WaitForSingleObject(Handle, 0) != WaitTimeout)
                    throw new UnauthorizedAccessException("InstallerPipeServerRejected");
            }

            /// <summary>Releases the process handle after the handoff completes.</summary>
            public void Dispose() => Handle.Dispose();
        }

        /// <summary>Creates a random local handoff name containing no decision data.</summary>
        public static string NewNonce() => Guid.NewGuid().ToString("N");

        /// <summary>Creates a single connection accessible only to the initiating user and, for UAC, administrators.</summary>
        public static NamedPipeServerStream Create(string nonce, bool allowAdministrators)
        {
            using var identity = WindowsIdentity.GetCurrent();
            var acl = new PipeSecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            acl.AddAccessRule(new PipeAccessRule(identity.User, PipeAccessRights.FullControl, AccessControlType.Allow));
            if (allowAdministrators)
                acl.AddAccessRule(new PipeAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    PipeAccessRights.ReadWrite, AccessControlType.Allow));
            return new NamedPipeServerStream(Name(nonce), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous, 0, 0, acl);
        }

        /// <summary>Connects only to the supplied local one-use channel and prohibits impersonation.</summary>
        public static NamedPipeClientStream Connect(string nonce)
        {
            var pipe = new NamedPipeClientStream(".", Name(nonce), PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            try { pipe.Connect(ConnectMilliseconds); return pipe; }
            catch { pipe.Dispose(); throw; }
        }

        /// <summary>Waits for the exact launched child and rejects an unsolicited or remote connection.</summary>
        public static async Task WaitForChildAsync(NamedPipeServerStream pipe, Process child, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(ConnectMilliseconds);
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnExited(object sender, EventArgs args)
            {
                exited.TrySetResult(true);
            }

            var wasWatching = child.EnableRaisingEvents;
            child.Exited += OnExited;
            try
            {
                child.EnableRaisingEvents = true;
                token.ThrowIfCancellationRequested();
                if (child.HasExited) throw new ChildExitedException(child.ExitCode);
                var connected = pipe.WaitForConnectionAsync(deadline.Token);
                if (await Task.WhenAny(connected, exited.Task).ConfigureAwait(false) == exited.Task)
                    deadline.Cancel();
                try { await connected.ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && child.HasExited)
                {
                    throw new ChildExitedException(child.ExitCode);
                }

                token.ThrowIfCancellationRequested();
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != (uint)child.Id)
                    throw new UnauthorizedAccessException("InstallerPipeClientRejected");
                if (child.HasExited) throw new ChildExitedException(child.ExitCode);
            }
            finally
            {
                child.Exited -= OnExited;
                child.EnableRaisingEvents = wasWatching;
            }
        }

        /// <summary>Gets a live local server process and retains its OS process handle until the caller is done.</summary>
        public static ServerProcess GetServer(NamedPipeClientStream pipe)
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid == 0 || pid > int.MaxValue)
                throw new UnauthorizedAccessException("InstallerPipeServerRejected");
            var server = new ServerProcess((int)pid, OpenProcess(QueryProcess | Synchronize, false, (int)pid));
            try
            {
                using var self = Process.GetCurrentProcess();
                using var process = Process.GetProcessById(server.Id);
                server.DemandAlive();
                if (process.SessionId != self.SessionId ||
                    !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var current) || current != pid)
                    throw new UnauthorizedAccessException("InstallerPipeServerRejected");
                return server;
            }
            catch { server.Dispose(); throw; }
        }

        /// <summary>Checks that the retained Setup server uses the same owner and token class as the authorized Host.</summary>
        public static void DemandSameConsentUser(ServerProcess server, bool fullAdministrator)
        {
            server.DemandAlive();
            if (!OpenProcessToken(server.Handle.DangerousGetHandle(), 8, out var token))
                throw new UnauthorizedAccessException("InstallerPipeOwnerRejected");
            using (token)
            using (var self = WindowsIdentity.GetCurrent())
            {
                if (fullAdministrator)
                    InstallationScope.DemandSameFullAdministratorToken(token.DangerousGetHandle(), self.User);
                else
                    InstallationScope.DemandSameNormalUserToken(token.DangerousGetHandle(), self.User);
            }
        }

        /// <summary>Authenticates the executing image against the signed release's fixed Setup digest.</summary>
        public static void DemandImage(Process process, string expectedHash)
        {
            DemandImageHash(ImagePath(process), expectedHash);
        }

        /// <summary>Authenticates the image of the same process used to establish the pipe identity.</summary>
        public static void DemandImage(ServerProcess process, string expectedHash)
        {
            DemandImageHash(ImagePath(process), expectedHash);
        }

        /// <summary>Checks a bounded executable against the publisher's exact signed digest.</summary>
        private static void DemandImageHash(string path, string expectedHash)
        {
            if (expectedHash == null)
                throw new UnauthorizedAccessException("InstallerImageRejected");
            using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (image.Length <= 0 || image.Length > 64 * 1024 * 1024 ||
                !string.Equals(Hash(image), expectedHash, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("InstallerImageRejected");
        }

        /// <summary>Queries the OS image path with limited process rights, including after an account change at UAC.</summary>
        public static string ImagePath(Process process)
        {
            using var handle = OpenProcess(QueryProcess, false, process.Id);
            return ImagePath(handle);
        }

        /// <summary>Queries the retained pipe server identity rather than reopening a process by PID.</summary>
        public static string ImagePath(ServerProcess process)
        {
            process.DemandAlive();
            return ImagePath(process.Handle);
        }

        /// <summary>Reads the OS image path from the already opened process handle.</summary>
        private static string ImagePath(SafeProcessHandle handle)
        {
            var length = 32768;
            var path = new StringBuilder(length);
            if (handle.IsInvalid || !QueryFullProcessImageName(handle, 0, path, ref length))
                throw new UnauthorizedAccessException("InstallerImageRejected");
            return path.ToString();
        }

        /// <summary>Computes the lowercase signed release digest.</summary>
        public static string Hash(Stream stream)
        {
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Reads bounded length-prefixed UTF-8 without allocating an unchecked pipe-supplied length.</summary>
        public static string ReadString(BinaryReader reader, int maximumBytes)
        {
            int length = 0;
            for (int shift = 0; shift <= 14; shift += 7)
            {
                var b = reader.ReadByte();
                length |= (b & 0x7f) << shift;
                if (length > maximumBytes) break;
                if ((b & 0x80) == 0)
                {
                    var bytes = reader.ReadBytes(length);
                    if (bytes.Length != length) throw new EndOfStreamException();
                    return new UTF8Encoding(false, true).GetString(bytes);
                }
            }
            throw new InvalidDataException("InstallerPipeStringRejected");
        }

        /// <summary>Bounds the only value transferred via command-line arguments.</summary>
        private static string Name(string nonce)
        {
            if (!Guid.TryParseExact(nonce, "N", out var parsed) || parsed.ToString("N") != nonce)
                throw new ArgumentException("InstallerPipeNameRejected");
            return Prefix + nonce;
        }
    }
}
