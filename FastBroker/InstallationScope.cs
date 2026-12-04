using System;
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
    /// <summary>Separates administrator-protected installations from installations owned by the current medium-integrity user.</summary>
    public sealed class InstallationScope
    {
        private const string SystemSid = "S-1-5-18";
        private const string AdministratorsSid = "S-1-5-32-544";
        private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        private const uint MediumIntegrity = 0x2000;
        private const FileSystemRights DangerousWrites = FileSystemRights.WriteData | FileSystemRights.AppendData |
            FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions |
            FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes |
            (FileSystemRights)0x50000000;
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
                if (!string.Equals(root, registered, StringComparison.OrdinalIgnoreCase) && !PathExists(root) && !PathExists(journal)) continue;
                if (selected != null) throw new InvalidDataException("Multiple current-user installation locations exist.");
                selected = root;
            }
            if (selected != null) return selected;
            CurrentUser.ValidateDirectory(Path.GetDirectoryName(CurrentUserRoot));
            return CurrentUserRoot;
        }

        /// <summary>Distinguishes a missing path from one whose attributes cannot be inspected.</summary>
        private static bool PathExists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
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
                ValidateDirectoryEntry(directory.FullName, !string.Equals(directory.FullName, full, StringComparison.OrdinalIgnoreCase));
            SecureAssets.ValidateRoot(full);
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
                throw new InvalidDataException("Installed startup requires an explicitly protected current-user directory.");
            for (var directory = new DirectoryInfo(root); directory != null; directory = directory.Parent)
            {
                bool ancestor = !string.Equals(directory.FullName, root, StringComparison.OrdinalIgnoreCase);
                ValidateDirectoryEntry(directory.FullName, ancestor, ancestor);
            }
        }

        /// <summary>Checks one concrete directory after the caller has retained and validated its ancestors.</summary>
        internal void ValidateDirectoryEntry(string path, bool ancestor, bool allowSiblingFiles = false)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                throw new InvalidDataException("Installation directory is redirected or invalid: " + path);
            ValidateAccess(Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner),
                path, ancestor, OwnerSid, allowSiblingFiles);
            if (IsCurrentUser) ValidateIntegrity(path);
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
            var attributes = File.GetAttributes(full);
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new InvalidDataException("Installation file is redirected or invalid: " + full);
            ValidateAccess(File.GetAccessControl(full, AccessControlSections.Access | AccessControlSections.Owner), full, false, OwnerSid);
            if (IsCurrentUser) ValidateIntegrity(full);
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
            Directory.CreateDirectory(full, acl);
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
            if (acl == null) throw new ArgumentNullException("acl");
            var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
            if (descriptor.DiscretionaryAcl == null)
                throw new InvalidDataException("Installation path has an unrestricted DACL: " + path);
            var owner = acl.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (owner == null || !IsTrusted(owner, user))
                throw new InvalidDataException("Installation path has an untrusted owner: " + path)
                    { Data = { ["FastGoTo.StartupCode"] = "PATH_OWNER_REJECTED" } };
            // Match SecureAssets: root-local writes cannot replace an existing protected child on a fixed volume.
            bool volumeAncestor = allowSiblingDirectories && acl is DirectorySecurity &&
                path.Length == 3 && path[1] == ':' && path[2] == Path.DirectorySeparatorChar &&
                new DriveInfo(path).DriveType == DriveType.Fixed;
            var dangerous = volumeAncestor ? FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
                (FileSystemRights)0x50000000 : DangerousWrites;
            var siblingRights = FileSystemRights.CreateDirectories;
            if (allowSiblingFiles) siblingRights |= FileSystemRights.CreateFiles;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                var rights = rule.FileSystemRights & dangerous;
                if (rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                    rights == 0 || (allowSiblingDirectories && acl is DirectorySecurity && (rights & ~siblingRights) == 0))
                    continue;
                if (!IsTrusted((SecurityIdentifier)rule.IdentityReference, user))
                    throw new InvalidDataException("Installation path is writable by another identity: " + path)
                        { Data = { ["FastGoTo.StartupCode"] = "PATH_WRITERS_REJECTED" } };
            }
        }

        /// <summary>Recognizes only Windows installation authorities and the explicitly selected owning user.</summary>
        private static bool IsTrusted(SecurityIdentifier sid, SecurityIdentifier user)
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
        private static void ValidateIntegrity(string path)
        {
            IntPtr owner, group, dacl, sacl, descriptor;
            uint error = GetNamedSecurityInfo(path, 1, 0x10, out owner, out group, out dacl, out sacl, out descriptor);
            if (error != 0) throw new Win32Exception((int)error, "Cannot read installation integrity policy: " + path);
            try
            {
                uint length = GetSecurityDescriptorLength(descriptor);
                if (length < 20 || length > 65536) throw new InvalidDataException("Installation integrity descriptor is invalid.");
                var bytes = new byte[length];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                ValidateIntegrityDescriptor(new RawSecurityDescriptor(bytes, 0), path);
            }
            finally { LocalFree(descriptor); }
        }

        /// <summary>Checks mandatory-label ACEs while retaining Windows' implicit medium/no-write-up policy for unlabeled objects.</summary>
        private static void ValidateIntegrityDescriptor(RawSecurityDescriptor security, string path)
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
}
