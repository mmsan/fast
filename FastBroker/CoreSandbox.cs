using FastContracts;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;

namespace FastBroker
{
    /// <summary>Starts the closed Core with an AppContainer token and a dedicated restrictive job.</summary>
    public static class CoreSandbox
    {
        private const int ExtendedStartup = 0x00080000, Suspended = 0x00000004, UnicodeEnvironment = 0x00000400;
        private const int KillOnJobClose = 0x00002000;
        private const int UiHandles = 0x00000001, UiReadClipboard = 0x00000002, UiDesktop = 0x00000040;
        private const int ChildProcessRestricted = 1;
        private const int ProcThreadAttributeSecurityCapabilities = 0x00020009;
        private const int ProcThreadAttributeHandleList = 0x00020002;
        private const int ProcThreadAttributeChildProcessPolicy = 0x0002000E;
        private static readonly object StationGate = new object();

        /// <summary>Prepares a private station before WPF exists and retains it across Core restarts.</summary>
        public static CoreDesktop PrepareDesktop(string profileName)
        {
            return PrepareDesktop(profileName, false);
        }

        /// <summary>Creates or reopens one exact recovery-test profile, leaving its lifetime to the admitted controller.</summary>
        internal static CoreDesktop PrepareRecoveryTestDesktop(string profileName, bool createNew)
        {
            return PrepareDesktop(profileName, false, createNew);
        }

        /// <summary>Reuses only the fixed normal singleton profile across crashes and orderly exits.</summary>
        internal static CoreDesktop PrepareNormalDesktop()
        {
            return PrepareDesktop("FastGoTo.Core", true);
        }

        /// <summary>Creates a test-owned profile or derives the fixed persistent normal profile.</summary>
        private static CoreDesktop PrepareDesktop(string profileName, bool persistentNormal, bool? recoveryCreateNew = null)
        {
            if (string.IsNullOrWhiteSpace(profileName) || profileName.Length > 64)
                throw new ArgumentException("Invalid profile name", "profileName");
            IntPtr sid = IntPtr.Zero, station = IntPtr.Zero, desktop = IntPtr.Zero;
            bool createdProfile = false;
            try
            {
                int hr = Native.CreateAppContainerProfile(profileName, profileName, "Fast isolated Core", IntPtr.Zero, 0, out sid);
                if (hr == 0) createdProfile = true;
                if (recoveryCreateNew.HasValue && (recoveryCreateNew.Value ? hr != 0 : hr != unchecked((int)0x800700B7)))
                    throw new InvalidOperationException("Recovery test profile lifecycle mismatch.");
                if ((persistentNormal || recoveryCreateNew == false) && hr == unchecked((int)0x800700B7))
                    hr = Native.DeriveAppContainerSidFromAppContainerName(profileName, out sid);
                if (hr != 0) throw new InvalidOperationException("CreateAppContainerProfile: 0x" + hr.ToString("X8"));
                string startupName;
                desktop = CreatePrivateDesktop(new SecurityIdentifier(sid), out startupName, out station);
                var result = new CoreDesktop(profileName, startupName, new SecurityIdentifier(sid), station, desktop,
                    createdProfile && !persistentNormal && !recoveryCreateNew.HasValue);
                station = desktop = IntPtr.Zero;
                createdProfile = false;
                return result;
            }
            finally
            {
                if (desktop != IntPtr.Zero) Native.CloseDesktop(desktop);
                if (station != IntPtr.Zero) Native.CloseWindowStation(station);
                if (sid != IntPtr.Zero) Native.LocalFree(sid);
                if (createdProfile) Native.DeleteAppContainerProfile(profileName);
            }
        }

        /// <summary>Starts Core on a station prepared before the broker's WPF application was constructed.</summary>
        public static CoreSession Start(string executablePath, string assetRoot, string profileName, string resolvedTempRoot,
            CoreDesktop preparedDesktop, string japaneseSearchRoot = null)
        {
            return Start(executablePath, assetRoot, profileName, resolvedTempRoot, preparedDesktop, japaneseSearchRoot, false);
        }

        /// <summary>Allows a concurrent recovery worker to require its own exact validated scratch directory.</summary>
        internal static CoreSession Start(string executablePath, string assetRoot, string profileName, string resolvedTempRoot,
            CoreDesktop preparedDesktop, string japaneseSearchRoot, bool requireExactScratch)
        {
            if (string.IsNullOrWhiteSpace(profileName) || profileName.Length > 64)
                throw new ArgumentException("Invalid profile name", "profileName");
            if (preparedDesktop == null || preparedDesktop.IsDisposed || preparedDesktop.ProfileName != profileName)
                throw new InvalidOperationException("Core desktop must be prepared before UI startup");
            string root = CoreDeployment.ValidateRuntimeRoot(assetRoot);
            string exe = Path.GetFullPath(executablePath);
            string optionalJapaneseRoot = string.IsNullOrWhiteSpace(japaneseSearchRoot)
                ? null : Path.GetFullPath(japaneseSearchRoot);
            if (!exe.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(exe) || (File.GetAttributes(exe) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Core executable must be a regular file under its dedicated asset root");

            IntPtr sid = IntPtr.Zero, attributes = IntPtr.Zero, caps = IntPtr.Zero, environment = IntPtr.Zero;
            IntPtr handles = IntPtr.Zero, childPolicy = IntPtr.Zero, job = IntPtr.Zero;
            IntPtr childRead = IntPtr.Zero, parentWrite = IntPtr.Zero, parentRead = IntPtr.Zero, childWrite = IntPtr.Zero;
            IntPtr process = IntPtr.Zero, thread = IntPtr.Zero;
            bool initialized = false, createdProfile = false;
            try
            {
                int hr = Native.CreateAppContainerProfile(profileName, profileName, "Fast isolated Core", IntPtr.Zero, 0, out sid);
                if (hr == unchecked((int)0x800700B7)) hr = Native.DeriveAppContainerSidFromAppContainerName(profileName, out sid);
                else if (hr == 0) createdProfile = true;
                if (hr != 0) Marshal.ThrowExceptionForHR(hr);
                var coreSid = new SecurityIdentifier(sid);
                SecureAssets.GrantReadOnly(root, coreSid);
                string scratchParent = root;
                bool fallback = false;
                if (!string.IsNullOrEmpty(resolvedTempRoot))
                {
                    try { scratchParent = CoreDeployment.ValidateRuntimeRoot(resolvedTempRoot); }
                    catch (CoreDeploymentException error) when (!requireExactScratch && profileName == "FastGoTo.Core" &&
                        error.Code == "CORE_DIRECTORY_ACL_REJECTED")
                    {
                        scratchParent = CoreDeployment.PrepareProfileWorkspace();
                        fallback = true;
                    }
                    catch (CoreDeploymentException error) when (error.Code == "CORE_DIRECTORY_REPARSE") { throw; }
                    catch (InvalidOperationException) when (!requireExactScratch && profileName == "FastGoTo.Core") { fallback = true; }
                    catch (IOException) when (!requireExactScratch && profileName == "FastGoTo.Core") { fallback = true; }
                    catch (UnauthorizedAccessException) when (!requireExactScratch && profileName == "FastGoTo.Core") { fallback = true; }
                }
                var applicationRoot = Path.GetDirectoryName(root);
                var installed = File.Exists(Path.Combine(applicationRoot, "FastGoTo.install.json"));
                if (installed && (string.IsNullOrEmpty(resolvedTempRoot) ||
                    scratchParent.Equals(applicationRoot, StringComparison.OrdinalIgnoreCase) ||
                    scratchParent.StartsWith(applicationRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Core scratch must remain outside the installed static package.");
                string scratch;
                try { scratch = SecureAssets.PrepareScratch(scratchParent, coreSid); }
                catch (Exception error) when (error is UnauthorizedAccessException || error is IOException)
                {
                    InstallationPathIssue.AtDirectory(error, Path.Combine(scratchParent, "fast-engine"));
                    throw;
                }
                string desktopName;
                desktopName = preparedDesktop.StartupName;

                var security = new Native.SecurityAttributes { Length = Marshal.SizeOf(typeof(Native.SecurityAttributes)), Inherit = true };
                if (!Native.CreatePipe(out childRead, out parentWrite, ref security, 0) ||
                    !Native.CreatePipe(out parentRead, out childWrite, ref security, 0)) throw Win32("CreatePipe");

                IntPtr size = IntPtr.Zero;
                Native.InitializeProcThreadAttributeList(IntPtr.Zero, 3, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                if (!Native.InitializeProcThreadAttributeList(attributes, 3, 0, ref size)) throw Win32("InitializeProcThreadAttributeList");
                initialized = true;
                caps = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(Native.SecurityCapabilities)));
                Marshal.StructureToPtr(new Native.SecurityCapabilities { Sid = sid }, caps, false);
                Update(attributes, ProcThreadAttributeSecurityCapabilities, caps, Marshal.SizeOf(typeof(Native.SecurityCapabilities)));
                handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
                Marshal.WriteIntPtr(handles, childRead);
                Marshal.WriteIntPtr(handles, IntPtr.Size, childWrite);
                Update(attributes, ProcThreadAttributeHandleList, handles, 2 * IntPtr.Size);
                childPolicy = Marshal.AllocHGlobal(sizeof(int));
                Marshal.WriteInt32(childPolicy, ChildProcessRestricted);
                Update(attributes, ProcThreadAttributeChildProcessPolicy, childPolicy, sizeof(int));

                job = Native.CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) throw Win32("CreateJobObject");
                var limit = new Native.JobExtendedLimitInformation();
                limit.Basic.LimitFlags = KillOnJobClose;
                if (!Native.SetInformationJobObject(job, 9, ref limit, Marshal.SizeOf(typeof(Native.JobExtendedLimitInformation))))
                    throw Win32("SetInformationJobObject: limits");
                var ui = new Native.JobUiRestrictions { Restrictions = UiHandles | UiReadClipboard | UiDesktop };
                if (!Native.SetInformationJobObject(job, 4, ref ui, Marshal.SizeOf(typeof(Native.JobUiRestrictions))))
                    throw Win32("SetInformationJobObject: UI");

                var startup = new Native.StartupInfoEx
                {
                    Info = new Native.StartupInfo { Size = Marshal.SizeOf(typeof(Native.StartupInfoEx)), Desktop = desktopName },
                    Attributes = attributes
                };
                string command = Quote(exe) + " --fast-core-read " + childRead.ToInt64() +
                    " --fast-core-write " + childWrite.ToInt64() + " --fast-core-scratch " + Quote(scratch);
                if (optionalJapaneseRoot != null)
                    command += " --fast-japanese-root " + Quote(optionalJapaneseRoot);
                string systemRoot = Environment.GetEnvironmentVariable("SystemRoot");
                if (string.IsNullOrEmpty(systemRoot)) throw new InvalidOperationException("SystemRoot is required");
                string block = "APPDATA=" + Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) +
                    "\0ComSpec=" + Path.Combine(systemRoot, "System32", "cmd.exe") +
                    "\0LOCALAPPDATA=" + Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) +
                    "\0PATH=" + Path.Combine(systemRoot, "System32") +
                    "\0SystemDrive=" + Path.GetPathRoot(systemRoot).TrimEnd('\\') +
                    "\0SystemRoot=" + systemRoot + "\0TEMP=" + scratch +
                    "\0TMP=" + scratch +
                    "\0USERPROFILE=" + Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) +
                    "\0WINDIR=" + systemRoot + "\0\0";
                environment = Marshal.StringToHGlobalUni(block);
                Native.ProcessInfo created;
                uint previousErrorMode = Native.SetErrorMode(0x0001 | 0x0002);
                try
                {
                    if (!Native.CreateProcess(exe, command, IntPtr.Zero, IntPtr.Zero, true,
                        ExtendedStartup | Suspended | UnicodeEnvironment, environment, root, ref startup, out created))
                        throw Win32("CreateProcess");
                }
                finally { Native.SetErrorMode(previousErrorMode); }
                process = created.Process;
                thread = created.Thread;
                if (!Native.AssignProcessToJobObject(job, process)) throw Win32("AssignProcessToJobObject");
                if (Native.ResumeThread(thread) == uint.MaxValue) throw Win32("ResumeThread");
                Native.CloseHandle(thread); thread = IntPtr.Zero;
                Native.CloseHandle(childRead); childRead = IntPtr.Zero;
                Native.CloseHandle(childWrite); childWrite = IntPtr.Zero;
                var session = new CoreSession(job, process, createdProfile ? profileName : null, scratch, fallback,
                    new FileStream(new SafeFileHandle(parentWrite, true), FileAccess.Write, 4096, false),
                    new FileStream(new SafeFileHandle(parentRead, true), FileAccess.Read, 4096, false));
                job = process = parentWrite = parentRead = IntPtr.Zero;
                createdProfile = false;
                return session;
            }
            finally
            {
                if (thread != IntPtr.Zero) Native.CloseHandle(thread);
                if (process != IntPtr.Zero) { Native.TerminateProcess(process, 1); Native.CloseHandle(process); }
                if (job != IntPtr.Zero) Native.CloseHandle(job);
                if (childRead != IntPtr.Zero) Native.CloseHandle(childRead);
                if (childWrite != IntPtr.Zero) Native.CloseHandle(childWrite);
                if (parentRead != IntPtr.Zero) Native.CloseHandle(parentRead);
                if (parentWrite != IntPtr.Zero) Native.CloseHandle(parentWrite);
                if (initialized) Native.DeleteProcThreadAttributeList(attributes);
                if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
                if (caps != IntPtr.Zero) Marshal.FreeHGlobal(caps);
                if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
                if (childPolicy != IntPtr.Zero) Marshal.FreeHGlobal(childPolicy);
                if (environment != IntPtr.Zero) Marshal.FreeHGlobal(environment);
                if (sid != IntPtr.Zero) Native.LocalFree(sid);
                if (createdProfile) Native.DeleteAppContainerProfile(profileName);
            }
        }

        /// <summary>Adds a required process creation attribute or fails before Core runs.</summary>
        private static void Update(IntPtr list, int attribute, IntPtr value, int size)
        {
            if (!Native.UpdateProcThreadAttribute(list, 0, new IntPtr(attribute), value,
                new IntPtr(size), IntPtr.Zero, IntPtr.Zero)) throw Win32("UpdateProcThreadAttribute:" + attribute);
        }

        /// <summary>Preserves the native failure code and launch stage for broker diagnostics.</summary>
        private static Win32Exception Win32(string stage)
        {
            return new Win32Exception(Marshal.GetLastWin32Error(), stage);
        }

        /// <summary>Creates an exact-SID private desktop on a dedicated thread, without moving the broker UI thread.</summary>
        private static IntPtr CreatePrivateDesktop(SecurityIdentifier coreSid, out string startupName, out IntPtr stationHandle)
        {
            string desktopName = "Core-" + Guid.NewGuid().ToString("N");
            startupName = null;
            string generatedName = null;
            IntPtr station = IntPtr.Zero, desktop = IntPtr.Zero;
            Exception failure = null;
            var thread = new Thread(() =>
            {
                IntPtr descriptor = IntPtr.Zero;
                try
                {
                    string sddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;" +
                        WindowsIdentity.GetCurrent().User.Value + ")(A;;GA;;;" + coreSid.Value + ")";
                    int bytes;
                    if (!Native.ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1,
                        out descriptor, out bytes)) throw Win32("Desktop security descriptor");
                    var security = new Native.SecurityAttributes { Length = Marshal.SizeOf(typeof(Native.SecurityAttributes)),
                        Descriptor = descriptor, Inherit = false };
                    station = Native.CreateWindowStation(null, 0, 0x000F037F, ref security);
                    if (station == IntPtr.Zero) throw Win32("CreateWindowStation");
                    var name = new System.Text.StringBuilder(256);
                    int nameLength;
                    if (!Native.GetUserObjectInformation(station, 2, name, name.Capacity * 2, out nameLength))
                        throw Win32("GetWindowStationName");
                    var originalName = new System.Text.StringBuilder(256);
                    if (!Native.GetUserObjectInformation(Native.GetProcessWindowStation(), 2, originalName,
                        originalName.Capacity * 2, out nameLength)) throw Win32("GetBrokerWindowStationName");
                    if (name.ToString().Equals(originalName.ToString(), StringComparison.OrdinalIgnoreCase) ||
                        name.ToString().Equals("WinSta0", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Core station must be noninteractive and separate from the broker");
                    generatedName = name + "\\" + desktopName;
                    // Caller must prepare this before constructing WPF or any other broker UI.
                    lock (StationGate)
                    {
                        IntPtr original = Native.GetProcessWindowStation();
                        if (!Native.SetProcessWindowStation(station)) throw Win32("SetProcessWindowStation");
                        try
                        {
                            desktop = Native.CreateDesktop(desktopName, IntPtr.Zero, IntPtr.Zero, 0, 0x000F01FF, ref security);
                            if (desktop == IntPtr.Zero) throw Win32("CreateDesktop");
                        }
                        finally
                        {
                            if (!Native.SetProcessWindowStation(original))
                                throw Win32("RestoreProcessWindowStation");
                        }
                    }
                }
                catch (Exception error) { failure = error; }
                finally { if (descriptor != IntPtr.Zero) Native.LocalFree(descriptor); }
            });
            thread.IsBackground = true;
            thread.Start(); thread.Join();
            if (failure != null)
            {
                if (desktop != IntPtr.Zero) Native.CloseDesktop(desktop);
                if (station != IntPtr.Zero) Native.CloseWindowStation(station);
                throw failure;
            }
            stationHandle = station;
            startupName = generatedName;
            return desktop;
        }

        /// <summary>Quotes a fixed executable or scratch path in a Windows command line.</summary>
        private static string Quote(string value)
        {
            if (value.IndexOf('"') >= 0) throw new ArgumentException("Invalid path quote");
            return "\"" + value.TrimEnd('\\') + "\"";
        }
    }

    /// <summary>Owns the Core window station, desktop, and per-broker AppContainer profile.</summary>
    public sealed class CoreDesktop : IDisposable
    {
        private IntPtr station, desktop;
        private readonly bool ownedProfile;
        internal SecurityIdentifier Sid { get; private set; }
        internal IntPtr StationHandle { get { return station; } }
        internal string ProfileName { get; private set; }
        internal string StartupName { get; private set; }
        internal bool IsDisposed { get; private set; }
        // True for a persistent normal profile because no deletion is due at shutdown.
        internal bool ProfileDeleted { get; private set; }

        internal CoreDesktop(string profileName, string startupName, SecurityIdentifier sid, IntPtr station, IntPtr desktop, bool ownedProfile)
        {
            ProfileName = profileName;
            StartupName = startupName;
            Sid = sid;
            this.station = station;
            this.desktop = desktop;
            this.ownedProfile = ownedProfile;
            ProfileDeleted = !ownedProfile;
        }

        /// <summary>Releases only the station, desktop, and profile owned by this broker.</summary>
        public void Dispose()
        {
            if (IsDisposed) return;
            IsDisposed = true;
            if (desktop != IntPtr.Zero) { Native.CloseDesktop(desktop); desktop = IntPtr.Zero; }
            if (station != IntPtr.Zero) { Native.CloseWindowStation(station); station = IntPtr.Zero; }
            if (ownedProfile) ProfileDeleted = Native.DeleteAppContainerProfile(ProfileName) == 0;
        }
    }

    /// <summary>Supervises one Core process and serializes its bounded request and response pipe.</summary>
    public sealed class CoreSession : IDisposable
    {
        private IntPtr job, process;
        private readonly string ownedProfile, scratch;
        private readonly Stream toCore, fromCore;
        private readonly object gate = new object();
        private readonly Dictionary<long, PendingCall> pending = new Dictionary<long, PendingCall>();
        private readonly Queue<ProtocolFrame> outgoing = new Queue<ProtocolFrame>();
        private long nextId;
        private bool disposed;
        // Closing holds gate until the old process and scratch cleanup have settled.
        // Recovery must not reuse the fixed scratch while that cleanup is still running.
        internal bool IsClosed { get { lock (gate) return disposed; } }
        private bool ioStarted;

        internal CoreSession(IntPtr job, IntPtr process, string ownedProfile, string scratch,
            bool usedScratchFallback,
            Stream toCore, Stream fromCore)
        {
            this.job = job; this.process = process;
            this.ownedProfile = ownedProfile; this.scratch = scratch;
            this.toCore = toCore; this.fromCore = fromCore;
            ScratchCleaned = true;
            UsedScratchFallback = usedScratchFallback;
        }

        private sealed class PendingCall
        {
            internal ProtocolOperation Operation;
            internal ProtocolLane Lane;
            internal int CallerThreadId;
            internal int DiagnosticCount;
            internal readonly ManualResetEventSlim Completion = new ManualResetEventSlim(false);
            internal byte[] Reply;
            internal Exception Error;
        }

        /// <summary>Writes bounded requests independently of callers blocked in the host thread pool.</summary>
        private void WriteRequests()
        {
            try
            {
                while (true)
                {
                    ProtocolFrame frame;
                    lock (gate)
                    {
                        while (!disposed && outgoing.Count == 0) Monitor.Wait(gate);
                        if (disposed) return;
                        frame = outgoing.Dequeue();
                    }
                    frame.Write(toCore);
                }
            }
            catch (Exception error) { Close(error); }
        }

        /// <summary>Routes bounded reply frames to their original request even when OCR finishes later.</summary>
        private void ReadReplies()
        {
            try
            {
                while (true)
                {
                    lock (gate)
                    {
                        if (disposed) return;
                    }
                    var reply = ProtocolFrame.Read(fromCore);
                    PendingCall call;
                    lock (gate)
                    {
                        if (disposed) return;
                        if (!pending.TryGetValue(reply.RequestId, out call) || reply.Operation != call.Operation)
                            throw new InvalidDataException("Unexpected Core reply");
                    }
                    if (reply.Kind == ProtocolKind.Diagnostic)
                    {
                        if (reply.Payload.Length > 65536 || ++call.DiagnosticCount > 32)
                            throw new InvalidDataException("Invalid Core diagnostic frame");
                        var diagnostic = ContractJson.Decode<CoreDiagnostic>(reply.Payload);
                        if (diagnostic == null || !diagnostic.Validate())
                            throw new InvalidDataException("Invalid Core diagnostic");
                        CoreClient.ReceiveDiagnostic(diagnostic, call.CallerThreadId);
                        continue;
                    }
                    if (reply.Kind == ProtocolKind.Error && reply.Payload.Length >= 1 &&
                        reply.Payload.Length <= 32769 && reply.Payload[0] == 1)
                    {
                        var failure = new CoreRequestException("Core returned an operation error.",
                            new System.Text.UTF8Encoding(false, true).GetString(reply.Payload, 1, reply.Payload.Length - 1));
                        Close(new CoreRequestException("The shared Core session was closed.", null), call, failure);
                        return;
                    }
                    if (reply.Kind != ProtocolKind.Response)
                        throw new InvalidDataException("Unexpected Core reply");
                    lock (gate)
                    {
                        pending.Remove(reply.RequestId);
                        call.Reply = reply.Payload;
                        call.Completion.Set();
                    }
                }
            }
            catch (Exception error)
            {
                if (error is EndOfStreamException) ReportChildExit();
                Close(error);
            }
        }

        /// <summary>True when a supplied app temp root failed validation and protected asset scratch was used.</summary>
        public bool UsedScratchFallback { get; private set; }

        /// <summary>False if post-exit scratch cleanup failed; callers should report this open-side failure.</summary>
        public bool ScratchCleaned { get; private set; }

        /// <summary>Duplicates only read access to a broker-owned image section into this live Core.</summary>
        internal IntPtr ShareReadOnlyImage(IntPtr section)
        {
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("CoreSession");
                IntPtr remote;
                if (!Native.DuplicateHandle(Native.GetCurrentProcess(), section, process, out remote, 4, false, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                return remote;
            }
        }

        /// <summary>Revokes the transferred section handle after Core has unmapped its request view.</summary>
        internal void ReleaseImageHandle(IntPtr remote)
        {
            lock (gate)
            {
                if (disposed || remote == IntPtr.Zero) return;
                IntPtr local;
                if (!Native.DuplicateHandle(process, remote, Native.GetCurrentProcess(), out local, 0, false, 3))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                Native.CloseHandle(local);
            }
        }

        /// <summary>Sends one allowed request; a timeout or malformed reply terminates this Core session.</summary>
        public byte[] Call(ProtocolOperation operation, byte[] payload, int timeoutMilliseconds)
        {
            return Call(operation, payload, timeoutMilliseconds, CancellationToken.None);
        }

        /// <summary>Cancels an in-flight request by terminating its Core session.</summary>
        public byte[] Call(ProtocolOperation operation, byte[] payload, int timeoutMilliseconds, CancellationToken cancellationToken)
        {
            if (timeoutMilliseconds < 1 || timeoutMilliseconds > (operation == ProtocolOperation.CommandCatalog ? 180000 : 60000))
                throw new ArgumentOutOfRangeException("timeoutMilliseconds");
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("CoreSession");
                if (cancellationToken.IsCancellationRequested)
                {
                    Dispose();
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            var call = new PendingCall { Operation = operation, Lane = ProtocolFrame.GetLane(operation, payload),
                CallerThreadId = Thread.CurrentThread.ManagedThreadId };
            try
            {
                lock (gate)
                {
                    if (disposed) throw new ObjectDisposedException("CoreSession");
                    var lanePending = 0;
                    foreach (var item in pending.Values) if (item.Lane == call.Lane) lanePending++;
                    if (pending.Count >= ProtocolFrame.RequestCapacity ||
                        lanePending >= ProtocolFrame.GetLaneCapacity(call.Lane))
                        throw new InvalidOperationException("Core request lane limit exceeded.");
                    var id = ++nextId;
                    var frame = new ProtocolFrame(ProtocolKind.Request, operation, id, payload);
                    pending.Add(id, call);
                    outgoing.Enqueue(frame);
                    if (!ioStarted)
                    {
                        ioStarted = true;
                        new Thread(ReadReplies) { IsBackground = true, Name = "Fast Core replies" }.Start();
                        new Thread(WriteRequests) { IsBackground = true, Name = "Fast Core requests" }.Start();
                    }
                    Monitor.PulseAll(gate);
                }
                if (!call.Completion.Wait(timeoutMilliseconds, cancellationToken))
                    throw new TimeoutException("Core request timed out");
                if (call.Error != null) throw call.Error;
                return call.Reply;
            }
            catch (Exception error)
            {
                Close(error);
                throw;
            }
            finally { call.Completion.Dispose(); }
        }

        /// <summary>Emits only the native exit code when a Core request fails.</summary>
        private void ReportChildExit()
        {
            if (process == IntPtr.Zero) return;
            uint code;
            if (Native.WaitForSingleObject(process, 0) == 0 && Native.GetExitCodeProcess(process, out code))
                Console.Error.WriteLine("CORE_CHILD_EXIT code=0x" + code.ToString("X8"));
            else Console.Error.WriteLine("CORE_CHILD_EXIT state=running");
        }

        /// <summary>Kills the dedicated job and closes both control pipes.</summary>
        public void Dispose()
        {
            Close(new ObjectDisposedException("CoreSession"));
        }

        /// <summary>Fails all in-flight requests and closes the one sandboxed Core process.</summary>
        private void Close(Exception error, PendingCall failedCall = null, CoreRequestException operationError = null)
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                foreach (var call in pending.Values)
                {
                    call.Error = call == failedCall ? operationError : error;
                    call.Completion.Set();
                }
                pending.Clear();
                outgoing.Clear();
                Monitor.PulseAll(gate);
                if (job != IntPtr.Zero) { Native.CloseHandle(job); job = IntPtr.Zero; }
                toCore.Dispose(); fromCore.Dispose();
                if (process != IntPtr.Zero)
                {
                    bool exited = Native.WaitForSingleObject(process, 5000) == 0;
                    Native.CloseHandle(process); process = IntPtr.Zero;
                    try { if (exited) SecureAssets.ClearScratch(scratch); else ScratchCleaned = false; }
                    catch { ScratchCleaned = false; }
                }
                if (ownedProfile != null) Native.DeleteAppContainerProfile(ownedProfile);
            }
        }
    }

    internal static class Native
    {
        [DllImport("kernel32.dll")] internal static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess, out IntPtr targetHandle, uint access, bool inherit, uint options);
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityAttributes { internal int Length; internal IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] internal bool Inherit; }
        [StructLayout(LayoutKind.Sequential)] internal struct SecurityCapabilities { internal IntPtr Sid, Entries; internal int Count, Reserved; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] internal struct StartupInfo
        {
            internal int Size; internal string Reserved, Desktop, Title;
            internal int X, Y, Width, Height, XChars, YChars, Fill, Flags;
            internal short Show, Reserved2; internal IntPtr Reserved2Ptr, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct StartupInfoEx { internal StartupInfo Info; internal IntPtr Attributes; }
        [StructLayout(LayoutKind.Sequential)] internal struct ProcessInfo { internal IntPtr Process, Thread; internal int ProcessId, ThreadId; }
        [StructLayout(LayoutKind.Sequential)] internal struct JobBasicLimitInformation
        {
            internal long PerProcessUserTimeLimit, PerJobUserTimeLimit;
            internal int LimitFlags; internal UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
            internal int ActiveProcessLimit; internal IntPtr Affinity; internal int PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct IoCounters
        {
            internal ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            internal ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct JobExtendedLimitInformation
        {
            internal JobBasicLimitInformation Basic; internal IoCounters Io;
            internal UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct JobUiRestrictions { internal int Restrictions; }

        [DllImport("userenv.dll", CharSet = CharSet.Unicode)] internal static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr entries, int count, out IntPtr sid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)] internal static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);
        [DllImport("userenv.dll", CharSet = CharSet.Unicode)] internal static extern int DeleteAppContainerProfile(string name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool UpdateProcThreadAttribute(IntPtr list, int flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
        [DllImport("kernel32.dll")] internal static extern void DeleteProcThreadAttributeList(IntPtr list);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] internal static extern bool CreateProcess(string application, string command, IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, int flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes security, int size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern IntPtr CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref JobExtendedLimitInformation info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool SetInformationJobObject(IntPtr job, int informationClass, ref JobUiRestrictions info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")] internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool TerminateProcess(IntPtr process, int exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
        [DllImport("kernel32.dll")] internal static extern uint SetErrorMode(uint mode);
        [DllImport("kernel32.dll")] internal static extern IntPtr LocalFree(IntPtr handle);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr GetProcessWindowStation();
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool SetProcessWindowStation(IntPtr station);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateWindowStationW", SetLastError = true)] internal static extern IntPtr CreateWindowStation(string name, int flags, int access, ref SecurityAttributes security);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetUserObjectInformationW", SetLastError = true)] internal static extern bool GetUserObjectInformation(IntPtr userObject, int index, System.Text.StringBuilder info, int length, out int needed);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool CloseWindowStation(IntPtr station);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateDesktopW", SetLastError = true)] internal static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, int flags, int access, ref SecurityAttributes security);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true)] internal static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, int revision, out IntPtr descriptor, out int size);
    }
}
