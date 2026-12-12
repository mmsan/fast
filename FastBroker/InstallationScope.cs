using System;
using System.Globalization;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace FastBroker
{
    /// <summary>Identifies why Windows did not supply the current user's normal installation token.</summary>
    internal enum CurrentUserTokenRejection
    {
        DifferentAccount,
        Elevated,
        NoLinkedToken,
        BelowMedium,
        Unknown
    }

    /// <summary>Separates administrator-protected installations from installations owned by the current medium-integrity user.</summary>
    public sealed class InstallationScope
    {
        private const string SystemSid = "S-1-5-18";
        private const string AdministratorsSid = "S-1-5-32-544";
        private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        private const uint MediumIntegrity = 0x2000;
        private const uint HighIntegrity = 0x3000;
        private const int TokenElevationType = 18;
        private const int ElevationTypeDefault = 1;
        internal const string CoreRepairPendingName = ".core-repair.pending";
        private const FileSystemRights DangerousWrites = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
            (FileSystemRights)0x50000000;
        private const FileSystemRights ProfileReplacementRights = FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
        private static readonly InstallationScope machine = new InstallationScope(false);
        private static readonly InstallationScope currentUser = new InstallationScope(true);
        private static readonly string currentUserRoot = Canonical(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "FastGoTo"));
        private static readonly string legacyCurrentUserRoot = Canonical(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "FastGoTo"));
        private static readonly string systemCurrentUserRoot = Canonical(Path.Combine(
            Path.GetPathRoot(Environment.SystemDirectory), ".fastgoto-install-" + UserPathId(), "FastGoTo"));

        /// <summary>Derives a bounded stable directory identifier from the current account SID.</summary>
        private static string UserPathId()
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(currentUser.OwnerSid.Value)), 0, 16)
                    .Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Gets the strict machine installation policy.</summary>
        public static InstallationScope Machine { get { return machine; } }

        /// <summary>Gets the fixed destination used by automatic machine installation.</summary>
        public static string MachineRoot => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FastGoTo");

        /// <summary>Gets the current-user policy, which cannot protect the verifier from another medium-integrity process owned by that user.</summary>
        public static InstallationScope CurrentUser { get { return currentUser; } }

        /// <summary>Gets the fixed destination for new current-user installations, outside AppData.</summary>
        public static string CurrentUserRoot { get { return currentUserRoot; } }

        /// <summary>Gets the exact historical installation path for in-place update, uninstall and overlap checks.</summary>
        public static string LegacyCurrentUserRoot { get { return legacyCurrentUserRoot; } }

        /// <summary>Gets the historical system-volume destination for existing current-user installations.</summary>
        public static string SystemCurrentUserRoot { get { return systemCurrentUserRoot; } }

        /// <summary>Reuses a sole existing user installation or its pending transaction before selecting the new destination.</summary>
        public static string SelectCurrentUserRoot()
        {
            return FindExistingCurrentUserRoot() ?? CurrentUserRoot;
        }

        /// <summary>Finds the owning user's existing installation or promotion journal, if present.</summary>
        internal static string FindExistingCurrentUserRoot()
        {
            string selected = null;
            string registered;
            using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FastGoTo.CurrentUser"))
                registered = key?.GetValue("InstallLocation") as string;
            if (!string.IsNullOrWhiteSpace(registered))
            {
                registered = Canonical(registered);
                if (!FromRoot(registered).IsCurrentUser)
                    throw new InvalidDataException("Registered current-user installation location is invalid.");
            }
            foreach (var root in new[] { CurrentUserRoot, LegacyCurrentUserRoot, SystemCurrentUserRoot })
            {
                var journal = Path.Combine(Path.GetDirectoryName(root), "." + Path.GetFileName(root) + ".update.json");
                var currentUserJournal = string.Equals(root, CurrentUserRoot, StringComparison.OrdinalIgnoreCase) &&
                    PathExists(Path.Combine(UpdateStateRoot(root, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
                        "." + Path.GetFileName(root) + ".update.json"));
                if (!string.Equals(root, registered, StringComparison.OrdinalIgnoreCase) && !PathExists(root) &&
                    !PathExists(journal) && !currentUserJournal) continue;
                if (selected != null) throw new InvalidDataException("Multiple current-user installation locations exist.");
                selected = root;
            }
            return selected;
        }

        /// <summary>Locates only this installation's sibling download cache.</summary>
        internal static string DownloadCachePath(string root)
        {
            return Path.Combine(Path.GetDirectoryName(root), "." + Path.GetFileName(root) + ".download-cache");
        }

        /// <summary>Distinguishes a missing path from one whose attributes cannot be inspected.</summary>
        internal static bool PathExists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Distinguishes an interrupted repair from an absent marker while the admission lock is held.</summary>
        internal static bool HasPendingCoreRepair(string root)
        {
            return PathExists(Path.Combine(root, CoreRepairPendingName));
        }

        /// <summary>Admits startup only outside a repair transaction and releases the lock before recovery.</summary>
        internal static FileStream LockIdleCore(string root)
        {
            var admission = LockCoreRepairAdmission(root);
            try
            {
                if (HasPendingCoreRepair(root))
                    throw new CoreDeploymentException("CORE_REPAIR_PENDING", "application-core");
                return admission;
            }
            catch { admission.Dispose(); throw; }
        }

        /// <summary>Serializes Core use and repair on the pinned signature without changing any signed bytes.</summary>
        internal static FileStream LockCoreRepairAdmission(string root)
        {
            var path = Path.Combine(root, "FastGoTo.install.sig");
            var handle = PhysicalAssetHandles.OpenDirectory(path, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
            try
            {
                PhysicalAssetHandles.ValidateHandle(handle, path, false);
                var stream = new FileStream(handle, FileAccess.Read, 1, false);
                try
                {
                    // Keep the range beyond both the signature and any buffered read extending past its EOF.
                    stream.Lock(1L << 40, 1);
                    return stream;
                }
                catch { stream.Dispose(); throw; }
            }
            catch { handle.Dispose(); throw; }
        }

        /// <summary>Gets whether the current user's SID is an additional trusted owner and writer.</summary>
        public bool IsCurrentUser { get { return OwnerSid != null; } }

        /// <summary>Gets the owning user SID for user mode, or null for strict machine mode.</summary>
        public SecurityIdentifier OwnerSid { get; private set; }

        /// <summary>Gets the update-state path relative to the existing per-user FastGoTo data directory.</summary>
        public string UpdateStateRelativePath { get { return IsCurrentUser ? @"Updates\CurrentUser" : "Updates"; } }

        /// <summary>Creates an immutable policy with only the selected user's additional trust.</summary>
        private InstallationScope(bool isCurrentUser)
        {
            if (isCurrentUser)
                using (var identity = WindowsIdentity.GetCurrent()) OwnerSid = identity.User;
        }

        /// <summary>Selects user mode only for the fixed user roots; custom roots retain machine policy.</summary>
        public static InstallationScope FromRoot(string root)
        {
            string full = Canonical(root);
            return string.Equals(full, CurrentUserRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, LegacyCurrentUserRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(full, SystemCurrentUserRoot, StringComparison.OrdinalIgnoreCase) ? CurrentUser : Machine;
        }

        /// <summary>Keeps new user update transactions under the protected profile and retains existing state for old roots.</summary>
        public static string UpdateStateRoot(string installRoot, string localApplicationData)
        {
            if (string.Equals(Canonical(installRoot), CurrentUserRoot, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(Path.GetDirectoryName(CurrentUserRoot), ".fastgoto-updates");
            if (string.Equals(Canonical(installRoot), SystemCurrentUserRoot, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(Path.GetDirectoryName(SystemCurrentUserRoot), ".fastgoto-updates");
            return Path.Combine(localApplicationData, "FastGoTo", FromRoot(installRoot).UpdateStateRelativePath);
        }

        /// <summary>Requires an elevated administrator for machine effects and a non-elevated medium token for user effects.</summary>
        public void DemandToken()
        {
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (IsCurrentUser)
                {
                    if (!OwnerSid.Equals(identity.User) || ReadTokenInteger(identity.Token, 20) != 0 ||
                        ReadTokenIntegrity(identity.Token) != MediumIntegrity)
                        throw new UnauthorizedAccessException("Current-user installation requires the owning user's normal medium-integrity token.");
                    return;
                }
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                    ReadTokenInteger(identity.Token, 20) == 0)
                    throw new UnauthorizedAccessException("Machine installation requires Windows elevation.");
            }
        }

        /// <summary>Identifies the reason for a rejected current-user token so Setup can explain how to retry.</summary>
        internal CurrentUserTokenRejection InspectRejectedCurrentUserToken()
        {
            try
            {
                using (var identity = WindowsIdentity.GetCurrent())
                {
                    if (!OwnerSid.Equals(identity.User)) return CurrentUserTokenRejection.DifferentAccount;
                    if (ReadTokenInteger(identity.Token, 20) != 0)
                    {
                        try
                        {
                            if (ReadTokenInteger(identity.Token, TokenElevationType) == ElevationTypeDefault)
                                return CurrentUserTokenRejection.NoLinkedToken;
                        }
                        catch (Win32Exception) { } // Windows already confirmed elevation.
                        return CurrentUserTokenRejection.Elevated;
                    }
                    if (ReadTokenIntegrity(identity.Token) < MediumIntegrity)
                        return CurrentUserTokenRejection.BelowMedium;
                }
            }
            catch (Win32Exception) { } // Keep the original rejection when diagnostics are unavailable.
            return CurrentUserTokenRejection.Unknown;
        }

        /// <summary>Recognizes the local built-in administrator in its own interactive desktop, with no normal token.</summary>
        public static bool IsInteractiveFullAdministrator()
        {
            if (!Environment.UserInteractive) return false;
            var reason = CurrentUser.InspectRejectedCurrentUserToken();
            if (reason != CurrentUserTokenRejection.NoLinkedToken) return false;
            var computer = Environment.MachineName;
            var domain = ReadSessionText(7); // WTSDomainName
            if (!string.Equals(domain, computer, StringComparison.OrdinalIgnoreCase)) return false;
            var name = ReadSessionText(5); // WTSUserName
            if (string.IsNullOrWhiteSpace(name)) return false;
            try
            {
                var sessionUser = (SecurityIdentifier)new NTAccount(domain, name).Translate(typeof(SecurityIdentifier));
                using (var identity = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) &&
                        IsFullAdministratorSession(reason, identity.User, sessionUser, domain, computer);
            }
            catch (IdentityNotMappedException) { return false; }
        }

        /// <summary>Limits the elevated-only desktop policy to the fixed Program Files installation.</summary>
        public static bool IsFullAdministratorMachineInstallation(string root)
        {
            return string.Equals(Canonical(root), MachineRoot, StringComparison.OrdinalIgnoreCase) &&
                IsInteractiveFullAdministrator();
        }

        /// <summary>Compares token and desktop identity without relying on the administrator's account name.</summary>
        internal static bool IsFullAdministratorSession(CurrentUserTokenRejection reason, SecurityIdentifier processUser,
            SecurityIdentifier sessionUser, string sessionDomain, string computerName)
        {
            return reason == CurrentUserTokenRejection.NoLinkedToken &&
                processUser?.AccountDomainSid != null && processUser.Value.EndsWith("-500", StringComparison.Ordinal) &&
                processUser.Equals(sessionUser) && !string.IsNullOrEmpty(computerName) &&
                string.Equals(sessionDomain, computerName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Reads a bounded Unicode account field from the calling process's Windows session.</summary>
        private static string ReadSessionText(int informationClass)
        {
            var queried = WTSQuerySessionInformation(IntPtr.Zero, -1, informationClass, out var buffer, out var bytes);
            if (buffer == IntPtr.Zero) return null;
            try
            {
                if (!queried || bytes < sizeof(char) || bytes > 1024 || bytes % sizeof(char) != 0) return null;
                return Marshal.PtrToStringUni(buffer, (int)bytes / sizeof(char)).TrimEnd('\0');
            }
            finally { WTSFreeMemory(buffer); }
        }

        [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int informationClass,
            out IntPtr buffer, out uint bytes);

        [DllImport("wtsapi32.dll")]
        private static extern void WTSFreeMemory(IntPtr buffer);

        /// <summary>Rejects a scope/root mismatch without adopting a portable or custom path as a user installation.</summary>
        public void DemandRoot(string root)
        {
            bool userRoot = FromRoot(root).IsCurrentUser;
            if (IsCurrentUser != userRoot)
                throw new InvalidDataException("Installation root does not match the selected scope.");
        }

        /// <summary>Checks the concrete directory and every ancestor without following reparse points or trusting another ordinary user.</summary>
        public void ValidateDirectory(string path)
        {
            string full = Canonical(path);
            for (var directory = new DirectoryInfo(full); directory != null; directory = directory.Parent)
                if (IsCurrentUser && IsProfileParent(directory.FullName) && IsProfileInstallationPath(full))
                {
                    try { ValidateDirectoryEntry(directory.FullName, !string.Equals(directory.FullName, full, StringComparison.OrdinalIgnoreCase)); }
                    catch (InvalidDataException error) when (string.Equals(error.Data["FastGoTo.StartupCode"] as string,
                        "PATH_WRITERS_REJECTED", StringComparison.Ordinal)) { ValidateProfileParentEntry(); }
                }
                else ValidateDirectoryEntry(directory.FullName, !string.Equals(directory.FullName, full, StringComparison.OrdinalIgnoreCase));
            SecureAssets.ValidateRoot(full);
        }

        /// <summary>Identifies only the account profile that contains the fixed new current-user installation.</summary>
        internal static bool IsProfileParent(string path)
        {
            return string.Equals(Canonical(path), Path.GetDirectoryName(CurrentUserRoot), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Limits relaxed profile validation to the fixed installation and its bounded sibling workspaces.</summary>
        internal static bool IsProfileInstallationPath(string path)
        {
            var full = Canonical(path);
            var profile = Path.GetDirectoryName(CurrentUserRoot);
            if (string.Equals(full, profile, StringComparison.OrdinalIgnoreCase)) return true;
            if (!full.StartsWith(profile + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            var relative = full.Substring(profile.Length + 1);
            var first = relative.Split(Path.DirectorySeparatorChar)[0];
            return string.Equals(first, "FastGoTo", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(first, ".fastgoto-updates", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(first, ".fastgoto-setup", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(first, ".FastGoTo.download-cache", StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith(".FastGoTo.install-", StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith(".FastGoTo.repair-", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Checks the physical profile's bounded rights before a protected anchor can be created.</summary>
        internal void ValidateProfileParentPermissions()
        {
            if (!IsCurrentUser) throw new InvalidDataException("Profile policy requires the current-user scope.");
            var profile = Path.GetDirectoryName(CurrentUserRoot);
            var parent = Path.GetDirectoryName(profile);
            ValidateWorkspaceVolume(Path.GetPathRoot(profile));
            ValidateDirectoryEntry(parent, false);
            try
            {
                var attributes = File.GetAttributes(profile);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation profile is redirected or invalid."),
                        profile, "PATH_REPARSE_REJECTED");
                ValidateWorkspaceReplacementRights(profile);
            }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, profile); throw; }
        }

        /// <summary>Checks that outsiders could not replace a protected state file through its parent.</summary>
        internal void ValidateWorkspaceReplacementRights(string path)
        {
            try
            {
                var acl = Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner);
                ValidateAccess(acl, path, false, OwnerSid, false, ProfileReplacementRights);
                ValidateIntegrity(path);
            }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, path); throw; }
        }

        /// <summary>Allows bounded profile Modify only while its protected anchor prevents redirection.</summary>
        internal void ValidateProfileParentEntry()
        {
            ValidateProfileParentPermissions();
            var profile = Path.GetDirectoryName(CurrentUserRoot);
            var anchor = Path.Combine(profile, ".fastgoto-updates");
            try
            {
                var anchorAcl = Directory.GetAccessControl(anchor, AccessControlSections.Access | AccessControlSections.Owner);
                if (!anchorAcl.AreAccessRulesProtected)
                    throw new InvalidDataException("Installation profile anchor is not protected.");
                ValidateDirectoryEntry(anchor, false);
                using (var handle = PhysicalAssetHandles.OpenDirectory(anchor, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero))
                {
                    if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
                    PhysicalAssetHandles.ValidateHandle(handle, anchor, true);
                }
            }
            catch (Exception error) when (error is InvalidDataException || error is IOException ||
                error is UnauthorizedAccessException || error is Win32Exception || error is System.Security.SecurityException)
            { throw WorkspaceFailure(anchor, error); }
        }

        /// <summary>Identifies an exact product workspace without replacing details of a pending update.</summary>
        internal static InvalidDataException WorkspaceFailure(string path, Exception error)
        {
            return InstallationPathIssue.AtDirectory(new InvalidDataException("Cannot secure the setup workspace: " + path, error)
            {
                Data = {
                    ["FastGoTo.SetupWorkspace"] = path,
                    ["FastGoTo.StartupCode"] = "PATH_WORKSPACE_REJECTED",
                    ["FastGoTo.SetupWorkspacePending"] = Equals(error.Data["FastGoTo.SetupWorkspacePending"], true)
                }
            }, path);
        }

        /// <summary>Validates a fixed volume as an ancestor before creating a protected workspace child.</summary>
        internal void ValidateWorkspaceVolume(string path)
        {
            string full = Canonical(path);
            if (!string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(full).DriveType != DriveType.Fixed)
                throw new InvalidDataException("Workspace volume must be fixed.");
            ValidateDirectoryEntry(full, true);
            SecureAssets.ValidateVolumeAncestor(full);
        }

        /// <summary>Validates a physically retained user installation, admitting only sibling creation above its protected root.</summary>
        internal void ValidateRetainedStartupRoot(string root)
        {
            if (!IsCurrentUser || !FromRoot(root).IsCurrentUser ||
                !Directory.GetAccessControl(root).AreAccessRulesProtected)
                throw InstallationPathIssue.AtDirectory(new InvalidDataException(
                    "Installed startup requires an explicitly protected current-user directory."), root, "PATH_WORKSPACE_REJECTED");
            for (var directory = new DirectoryInfo(root); directory != null; directory = directory.Parent)
            {
                bool ancestor = !string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase);
                if (IsProfileParent(directory.FullName) && IsProfileInstallationPath(root))
                {
                    try { ValidateDirectoryEntry(directory.FullName, ancestor, ancestor); }
                    catch (InvalidDataException error) when (string.Equals(error.Data["FastGoTo.StartupCode"] as string,
                        "PATH_WRITERS_REJECTED", StringComparison.Ordinal)) { ValidateProfileParentEntry(); }
                }
                else ValidateDirectoryEntry(directory.FullName, ancestor, ancestor);
            }
        }

        /// <summary>Checks one concrete directory after the caller has retained and validated its ancestors.</summary>
        internal void ValidateDirectoryEntry(string path, bool ancestor, bool allowSiblingFiles = false)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation directory is redirected or invalid: " + path),
                        path, (attributes & FileAttributes.ReparsePoint) != 0 ? "PATH_REPARSE_REJECTED" : "PATH_WORKSPACE_REJECTED");
                ValidateAccess(Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner),
                    path, ancestor, OwnerSid, allowSiblingFiles);
                if (IsCurrentUser) ValidateIntegrity(path);
            }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, path); throw; }
        }

        /// <summary>Checks a regular file, its required parent and all ancestors, never treating file AppendData as harmless.</summary>
        public void ValidateFile(string path)
        {
            string full = Canonical(path);
            ValidateDirectory(Path.GetDirectoryName(full));
            ValidateFileEntry(full);
        }

        /// <summary>Checks the file itself after its retained parent has passed the same scope's directory checks.</summary>
        internal void ValidateFileEntry(string full)
        {
            try
            {
                var attributes = File.GetAttributes(full);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                    throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation file is redirected or invalid: " + full),
                        Path.GetDirectoryName(full), (attributes & FileAttributes.ReparsePoint) != 0 ? "PATH_REPARSE_REJECTED" : "PATH_WORKSPACE_REJECTED");
                ValidateAccess(File.GetAccessControl(full, AccessControlSections.Access | AccessControlSections.Owner), full, false, OwnerSid);
                if (IsCurrentUser) ValidateIntegrity(full, true);
            }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, Path.GetDirectoryName(full)); throw; }
        }

        /// <summary>Reuses directory validation only within one caller-retained physical tree walk.</summary>
        internal sealed class TreeValidation
        {
            private readonly InstallationScope scope;
            private readonly HashSet<string> directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            /// <summary>Starts an empty validation context without trusting any caller-supplied directory results.</summary>
            internal TreeValidation(InstallationScope scope)
            {
                this.scope = scope;
            }

            /// <summary>Checks a retained child once, reusing only its already checked physical parent chain.</summary>
            internal void ValidateDirectory(string path)
            {
                var full = Canonical(path);
                if (directories.Contains(full)) return;
                if (directories.Contains(Path.GetDirectoryName(full)))
                {
                    scope.ValidateDirectoryEntry(full, false);
                    SecureAssets.ValidateRetainedDirectory(full);
                }
                else scope.ValidateDirectory(full);
                directories.Add(full);
            }

            /// <summary>Creates a private child under the caller-retained parent without repeating its ancestor checks.</summary>
            internal void CreateDirectory(string path)
            {
                scope.DemandToken();
                var full = Canonical(path);
                if (!Exists(full))
                {
                    ValidateDirectory(Path.GetDirectoryName(full));
                    scope.CreateDirectoryEntry(full, false);
                }
                ValidateDirectory(full);
            }

            /// <summary>Retains per-file ACL, ownership and integrity checks while reusing only its checked parent.</summary>
            internal void ValidateFile(string path)
            {
                var full = Canonical(path);
                ValidateDirectory(Path.GetDirectoryName(full));
                scope.ValidateFileEntry(full);
            }
        }

        /// <summary>Creates only missing directories with a private protected DACL, validating existing directories without changing their ACLs.</summary>
        public void CreateDirectory(string path, bool readable)
        {
            DemandToken();
            string full = Canonical(path);
            if (Exists(full))
            {
                ValidateDirectory(full);
                return;
            }
            string parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)) throw new InvalidDataException("Installation directory has no existing local parent.");
            if (!Exists(parent)) CreateDirectory(parent, readable);
            ValidateDirectory(parent);
            CreateDirectoryEntry(full, readable);
            ValidateDirectory(full);
        }

        /// <summary>Creates a private directory with the existing scope policy after its parent has passed validation.</summary>
        private void CreateDirectoryEntry(string full, bool readable)
        {
            var acl = new DirectorySecurity();
            acl.SetOwner(OwnerSid ?? new SecurityIdentifier(AdministratorsSid));
            acl.SetAccessRuleProtection(true, false);
            var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { new SecurityIdentifier(SystemSid), new SecurityIdentifier(AdministratorsSid), OwnerSid })
                if (sid != null) acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
            if (readable && !IsCurrentUser)
                acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-545"), FileSystemRights.ReadAndExecute,
                    inheritance, PropagationFlags.None, AccessControlType.Allow));
            try { Directory.CreateDirectory(full, acl); }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, full); throw; }
        }

        /// <summary>Checks trusted ownership and applicable writes, distinguishing fixed-volume root operations from protected-child replacement.</summary>
        public static void ValidateAccess(FileSystemSecurity acl, string path, bool allowSiblingDirectories = false, SecurityIdentifier user = null)
        {
            ValidateAccess(acl, path, allowSiblingDirectories, user, false);
        }

        /// <summary>Distinguishes an existing retained child from new children created alongside it.</summary>
        internal static void ValidateAccess(FileSystemSecurity acl, string path, bool allowSiblingDirectories,
            SecurityIdentifier user, bool allowSiblingFiles)
        {
            ValidateAccess(acl, path, allowSiblingDirectories, user, allowSiblingFiles, DangerousWrites);
        }

        /// <summary>Checks a single directory with a caller-selected bounded set of forbidden rights.</summary>
        private static void ValidateAccess(FileSystemSecurity acl, string path, bool allowSiblingDirectories,
            SecurityIdentifier user, bool allowSiblingFiles, FileSystemRights forbiddenRights)
        {
            if (acl == null) throw new ArgumentNullException("acl");
            var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
            if (descriptor.DiscretionaryAcl == null)
                throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation path has an unrestricted DACL: " + path),
                    acl is DirectorySecurity ? path : Path.GetDirectoryName(path), "PATH_WRITERS_REJECTED");
            var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || !IsTrusted(owner, user))
                throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation path has an untrusted owner: " + path)
                    { Data = { ["FastGoTo.StartupCode"] = "PATH_OWNER_REJECTED" } }, acl is DirectorySecurity ? path : Path.GetDirectoryName(path));
            // Match SecureAssets: root-local writes cannot replace an existing protected child on a fixed volume.
            bool volumeAncestor = allowSiblingDirectories && acl is DirectorySecurity &&
                path.Length == 3 && path[1] == ':' && path[2] == Path.DirectorySeparatorChar &&
                new DriveInfo(path).DriveType == DriveType.Fixed;
            var dangerous = volumeAncestor ? FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                (FileSystemRights)0x50000000 : forbiddenRights;
            var siblingRights = FileSystemRights.CreateDirectories;
            if (allowSiblingFiles) siblingRights |= FileSystemRights.CreateFiles;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var rights = rule.FileSystemRights & dangerous;
                if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                    rights == 0 || (allowSiblingDirectories && acl is DirectorySecurity && (rights & ~siblingRights) == 0))
                    continue;
                if (!IsTrusted((SecurityIdentifier)rule.IdentityReference, user))
                    throw InstallationPathIssue.AtDirectory(new InvalidDataException("Installation path is writable by another identity: " + path)
                        { Data = { ["FastGoTo.StartupCode"] = "PATH_WRITERS_REJECTED" } }, acl is DirectorySecurity ? path : Path.GetDirectoryName(path));
            }
        }

        /// <summary>Recognizes only Windows installation authorities and the explicitly selected owning user.</summary>
        internal static bool IsTrusted(SecurityIdentifier sid, SecurityIdentifier user)
        {
            return sid.Equals(user) || sid.Value == SystemSid || sid.Value == AdministratorsSid || sid.Value == TrustedInstallerSid;
        }

        /// <summary>Returns a full local path without changing a volume root into a drive-relative path.</summary>
        private static string Canonical(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' ||
                (path[2] != Path.DirectorySeparatorChar && path[2] != Path.AltDirectorySeparatorChar))
                throw new ArgumentException("An absolute local installation path is required.", "path");
            string full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length < 3 || full[1] != ':' || full[2] != Path.DirectorySeparatorChar)
                throw new ArgumentException("An absolute local installation path is required.", "path");
            return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        /// <summary>Detects an existing filesystem entry, including a dangling reparse point, without treating access failures as absence.</summary>
        private static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Requires explicit mandatory labels to retain medium-or-higher integrity and no-write-up; unlabeled objects use Windows defaults.</summary>
        internal static void ValidateIntegrity(string path, bool file = false)
        {
            IntPtr owner, group, dacl, sacl, descriptor;
            uint error = GetNamedSecurityInfo(path, 1, 0x10, out owner, out group, out dacl, out sacl, out descriptor);
            if (error != 0) throw InstallationPathIssue.AtDirectory(new Win32Exception((int)error,
                "Cannot read installation integrity policy: " + path), file ? Path.GetDirectoryName(path) : path);
            try
            {
                uint length = GetSecurityDescriptorLength(descriptor);
                if (length < 20 || length > 65536) throw new InvalidDataException("Installation integrity descriptor is invalid.");
                var bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                ValidateIntegrityDescriptor(new RawSecurityDescriptor(bytes, 0), path);
            }
            catch (InvalidDataException invalid)
            { throw InstallationPathIssue.AtDirectory(invalid, file ? Path.GetDirectoryName(path) : path, "PATH_INTEGRITY_REJECTED"); }
            finally { LocalFree(descriptor); }
        }

        /// <summary>Checks mandatory-label ACEs while retaining Windows' implicit medium/no-write-up policy for unlabeled objects.</summary>
        internal static void ValidateIntegrityDescriptor(RawSecurityDescriptor security, string path)
        {
            if (security.SystemAcl == null) return;
            foreach (GenericAce ace in security.SystemAcl)
            {
                if ((int)ace.AceType != 0x11) continue;
                var label = new byte[ace.BinaryLength];
                ace.GetBinaryForm(label, 0);
                if (label.Length < 20 || ReadIntegritySid(new SecurityIdentifier(label, 8)) < MediumIntegrity ||
                    (BitConverter.ToUInt32(label, 4) & 1) == 0)
                    throw new InvalidDataException("Installation path permits low-integrity writes: " + path);
            }
        }

        /// <summary>Reads an integer token property without requesting additional privileges.</summary>
        private static int ReadTokenInteger(IntPtr token, int informationClass)
        {
            int value, length;
            if (!GetTokenInteger(token, informationClass, out value, sizeof(int), out length))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect installation token.");
            return value;
        }

        /// <summary>Reads the effective token's mandatory integrity SID using query access alone.</summary>
        private static uint ReadTokenIntegrity(IntPtr token)
        {
            return ReadIntegritySid(ReadTokenSid(token, 25));
        }

        /// <summary>Checks the initiating account and Medium token using only token-query rights.</summary>
        internal static void DemandSameNormalUserToken(IntPtr token, SecurityIdentifier user)
        {
            if (!user.Equals(ReadTokenSid(token, 1)) || ReadTokenInteger(token, 20) != 0 ||
                ReadTokenIntegrity(token) != MediumIntegrity)
                throw new UnauthorizedAccessException("InstallerPipeOwnerRejected");
        }

        /// <summary>Matches the authenticated desktop owner and requires the peer's unfiltered high token.</summary>
        internal static void DemandSameFullAdministratorToken(IntPtr token, SecurityIdentifier user)
        {
            if (!user.Equals(ReadTokenSid(token, 1)) || ReadTokenInteger(token, 20) == 0 ||
                ReadTokenInteger(token, TokenElevationType) != ElevationTypeDefault ||
                ReadTokenIntegrity(token) != HighIntegrity)
                throw new UnauthorizedAccessException("InstallerPipeOwnerRejected");
        }

        /// <summary>Reads a token user or integrity SID without duplicating or impersonating the token.</summary>
        private static SecurityIdentifier ReadTokenSid(IntPtr token, int informationClass)
        {
            int length;
            GetTokenBuffer(token, informationClass, IntPtr.Zero, 0, out length);
            if (length < IntPtr.Size || length > 65536)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect installation token SID.");
            IntPtr buffer = Marshal.AllocHGlobal(length);
            try
            {
                if (!GetTokenBuffer(token, informationClass, buffer, length, out length))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot inspect installation token SID.");
                return new SecurityIdentifier(Marshal.ReadIntPtr(buffer));
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        /// <summary>Accepts only a single-subauthority mandatory integrity SID before reading its level.</summary>
        private static uint ReadIntegritySid(SecurityIdentifier sid)
        {
            var bytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(bytes, 0);
            if (bytes.Length != 12 || !sid.Value.StartsWith("S-1-16-", StringComparison.Ordinal))
                throw new InvalidDataException("Installation integrity SID is invalid.");
            return BitConverter.ToUInt32(bytes, 8);
        }

        /// <summary>Reads only the requested label security information with READ_CONTROL access.</summary>
        [DllImport("advapi32.dll", EntryPoint = "GetNamedSecurityInfoW", CharSet = CharSet.Unicode)]
        private static extern uint GetNamedSecurityInfo(string name, int objectType, uint information,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);

        /// <summary>Gets the size of the native self-relative security descriptor.</summary>
        [DllImport("advapi32.dll")]
        private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);

        /// <summary>Releases the descriptor allocated by GetNamedSecurityInfo.</summary>
        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        /// <summary>Reads a fixed-size token property using TOKEN_QUERY access.</summary>
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenInteger(IntPtr token, int informationClass, out int information, int length, out int required);

        /// <summary>Reads a variable-size token property using TOKEN_QUERY access.</summary>
        [DllImport("advapi32.dll", EntryPoint = "GetTokenInformation", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetTokenBuffer(IntPtr token, int informationClass, IntPtr information, int length, out int required);
    }

    /// <summary>Describes a filesystem rejection using a bounded directory, reason and recovery action.</summary>
    public sealed partial class InstallationPathIssue
    {
        private const string DirectoryKey = "FastGoTo.DiagnosticDirectory";
        private const string CodeKey = "FastGoTo.DiagnosticPathCode";
        private const string UpdatePrefix = "FASTGOTO-UPDATE-PATH";
        private const int DirectoryLimit = 512;
        private static readonly (Environment.SpecialFolder Folder, string Alias)[] DiagnosticFolders =
        {
            (Environment.SpecialFolder.LocalApplicationData, "%LOCALAPPDATA%"),
            (Environment.SpecialFolder.UserProfile, "%USERPROFILE%"),
            (Environment.SpecialFolder.ProgramFiles, "%PROGRAMFILES%")
        };
        public const int UpdateRecordLimit = 640;
        public string Directory { get; }
        public string Code { get; }

        private InstallationPathIssue(string directory, string code)
        {
            Directory = directory;
            Code = code;
        }

        /// <summary>Resolves the directory for the local window without expanding variables in file names.</summary>
        public string GetAbsoluteDirectory()
        {
            if (IsPlainLocalPath(Directory)) return Directory;
            foreach (var folder in DiagnosticFolders)
            {
                if (!UsesFolderAlias(Directory, folder.Alias)) continue;
                var root = Environment.GetFolderPath(folder.Folder);
                if (!IsPlainLocalPath(root)) return null;
                var path = Directory == folder.Alias ? root : root.TrimEnd('\\') + Directory.Substring(folder.Alias.Length);
                return IsPlainLocalPath(path) ? path : null;
            }
            return null;
        }

        /// <summary>Associates an exception with the directory being checked while preserving any more precise information.</summary>
        public static T AtDirectory<T>(T error, string directory, string code = null) where T : Exception
        {
            if (error.Data[DirectoryKey] == null && DisplayDirectory(directory) is string display)
                error.Data[DirectoryKey] = display;
            if (error.Data[CodeKey] == null && ReasonKey(code) != null)
                error.Data[CodeKey] = code;
            return error;
        }

        /// <summary>Finds the most specific tagged directory and filesystem cause without using exception messages.</summary>
        public static InstallationPathIssue FromException(Exception error, string fallbackDirectory = null)
        {
            string directory = null;
            string code = null;
            for (var current = error; current != null; current = current.InnerException)
            {
                if (current.Data[DirectoryKey] is string tagged && IsDisplayDirectory(tagged))
                    directory = tagged;
                var reason = Classify(current);
                if (reason != null && (code == null || code == "PATH_WORKSPACE_REJECTED"))
                    code = reason;
            }
            directory = directory ?? DisplayDirectory(fallbackDirectory);
            return directory == null || code == null ? null : new InstallationPathIssue(directory, code);
        }

        /// <summary>Returns a fixed path error code for Windows errors that can explain a blocked directory operation.</summary>
        internal static string NativeCode(int error)
        {
            switch (error)
            {
                case 5: return "ACCESS_DENIED";
                case 32:
                case 33: return "PATH_IN_USE";
                default: return null;
            }
        }

        /// <summary>Classifies existing policy and Windows exceptions without treating arbitrary I/O failures as permission errors.</summary>
        private static string Classify(Exception error)
        {
            if (Equals(error.Data["FastGoTo.SetupWorkspacePending"], true)) return "PATH_UPDATE_PENDING";
            var code = (error.Data[CodeKey] ?? error.Data["FastGoTo.StartupCode"]) as string;
            if (ReasonKey(code) != null) return code;
            if (error is CoreDeploymentException deployment)
            {
                switch (deployment.Code)
                {
                    case "CORE_DIRECTORY_ACL_REJECTED":
                    case "CORE_FILE_ACL_REJECTED": return "PATH_WRITERS_REJECTED";
                    case "CORE_DIRECTORY_REPARSE": return "PATH_REPARSE_REJECTED";
                    case "CORE_DEPLOYMENT_OWNED": return "PATH_IN_USE";
                    case "CORE_REPAIR_PENDING": return "PATH_UPDATE_PENDING";
                    case "ACCESS_DENIED": return "ACCESS_DENIED";
                }
            }
            if (error is UnauthorizedAccessException || error is System.Security.SecurityException) return "ACCESS_DENIED";
            if (error is Win32Exception native) return NativeCode(native.NativeErrorCode);
            if (error is IOException && (error.HResult & unchecked((int)0xffff0000)) == unchecked((int)0x80070000))
                return NativeCode(error.HResult & 0xffff);
            return null;
        }

        /// <summary>Uses well-known folder names for local diagnostics and excludes control characters and remote paths.</summary>
        private static string DisplayDirectory(string path)
        {
            if (!IsPlainLocalPath(path)) return null;
            try
            {
                var full = Path.GetFullPath(path);
                foreach (var folder in DiagnosticFolders)
                {
                    var root = Environment.GetFolderPath(folder.Folder).TrimEnd('\\');
                    if (root.Length == 0) continue;
                    if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase)) return folder.Alias;
                    if (full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
                    {
                        var aliased = folder.Alias + full.Substring(root.Length);
                        return IsDisplayDirectory(aliased) ? aliased : null;
                    }
                }
                return IsDisplayDirectory(full) ? full : null;
            }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (PathTooLongException) { return null; }
        }

        /// <summary>Restricts recorded directories to printable drive paths and the known per-user or system folder aliases.</summary>
        private static bool IsDisplayDirectory(string value)
        {
            if (IsPlainLocalPath(value)) return true;
            if (!IsPrintable(value)) return false;
            foreach (var folder in DiagnosticFolders)
                if (UsesFolderAlias(value, folder.Alias)) return true;
            return false;
        }

        /// <summary>Matches a known folder alias only at a whole path boundary.</summary>
        private static bool UsesFolderAlias(string value, string alias)
        {
            return value == alias || value.StartsWith(alias + "\\", StringComparison.Ordinal);
        }

        /// <summary>Recognizes qualified local Windows paths with no alternate data stream.</summary>
        private static bool IsPlainLocalPath(string value)
        {
            return IsPrintable(value) && value.Length >= 3 && char.IsLetter(value[0]) && value[1] == ':' &&
                (value[2] == '\\' || value[2] == '/') && value.IndexOf(':', 2) < 0;
        }

        /// <summary>Prevents embedded line and display control characters in diagnostics.</summary>
        private static bool IsPrintable(string value)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > DirectoryLimit) return false;
            foreach (var character in value)
                if (char.IsControl(character) || char.GetUnicodeCategory(character) == UnicodeCategory.Format ||
                    character == '\u2028' || character == '\u2029') return false;
            return true;
        }

        /// <summary>Accepts only bounded lowercase phase identifiers in records from the updater.</summary>
        private static bool IsStep(string step)
        {
            if (step == null || step.Length == 0 || step.Length > 48) return false;
            foreach (var character in step)
                if ((character < 'a' || character > 'z') && character != '-') return false;
            return true;
        }

        /// <summary>Serializes only known cause and directory fields to the authenticated updater's diagnostic pipe.</summary>
        public string ToUpdateRecord(string step)
        {
            return IsStep(step) ? string.Join("\t", UpdatePrefix, step, Code, Directory) : null;
        }

        /// <summary>Reads one complete bounded updater diagnostic. Other process output is discarded.</summary>
        public static bool TryReadUpdateRecord(string record, out string step, out InstallationPathIssue issue)
        {
            step = null;
            issue = null;
            if (record == null || record.Length > UpdateRecordLimit) return false;
            var fields = record.Split('\t');
            if (fields.Length != 4 || fields[0] != UpdatePrefix || !IsStep(fields[1]) ||
                ReasonKey(fields[2]) == null || !IsDisplayDirectory(fields[3])) return false;
            step = fields[1];
            issue = new InstallationPathIssue(fields[3], fields[2]);
            return true;
        }

        /// <summary>Maps an accepted cause to a message key and rejects unknown values.</summary>
        private static string ReasonKey(string code)
        {
            switch (code)
            {
                case "PATH_WRITERS_REJECTED": return "其他身份可以写入这个受保护的目录或文件。";
                case "PATH_OWNER_REJECTED": return "目录或文件的所有者不符合要求。";
                case "ACCESS_DENIED": return "Windows 拒绝访问这个目录或其中的文件。";
                case "PATH_IN_USE": return "这个目录或其中的文件正在被占用。";
                case "PATH_UPDATE_PENDING": return "安装或更新尚待恢复，工作目录需要保留。";
                case "PATH_REPARSE_REJECTED": return "目录或其上级路径包含重定向链接。";
                case "PATH_INTEGRITY_REJECTED": return "目录或文件允许低完整性进程写入，权限未通过检查。";
                case "PATH_WORKSPACE_REJECTED": return "无法验证或安全修复这个目录的权限。";
                default: return null;
            }
        }

    }
}
