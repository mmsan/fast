using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System;
using System.IO;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;

namespace FastBroker
{
    /// <summary>Checks the dedicated asset tree and grants only the exact Core SID its needed filesystem rights.</summary>
    internal static class SecureAssets
    {
        private static readonly HashSet<string> addedGrants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private const FileSystemRights Dangerous = FileSystemRights.WriteData | FileSystemRights.CreateDirectories |
            FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
            FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes |
            FileSystemRights.WriteExtendedAttributes;

        /// <summary>Rejects a reparse component or broadly writable ancestor before touching Core files.</summary>
        internal static string ValidateRoot(string assetRoot)
        {
            if (string.IsNullOrWhiteSpace(assetRoot)) throw new ArgumentException("Asset root is required", "assetRoot");
            string root = Path.GetFullPath(assetRoot).TrimEnd(Path.DirectorySeparatorChar);
            try
            {
                if ((File.GetAttributes(root) & FileAttributes.Directory) == 0)
                    throw new CoreDeploymentException("CORE_DIRECTORY_MISSING", "requested-root");
            }
            catch (FileNotFoundException) { throw new CoreDeploymentException("CORE_DIRECTORY_MISSING", "requested-root"); }
            catch (DirectoryNotFoundException) { throw new CoreDeploymentException("CORE_DIRECTORY_MISSING", "requested-root"); }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, root); throw; }
            int depth = 0;
            for (string part = root; part != null; part = Parent(part), depth++)
            {
                try
                {
                    try { CheckDirectory(part, depth != 0); }
                    catch (CoreDeploymentException error) when (error.Code == "CORE_DIRECTORY_ACL_REJECTED" &&
                        InstallationScope.IsProfileParent(part) && InstallationScope.IsProfileInstallationPath(root))
                    {
                        InstallationScope.CurrentUser.ValidateProfileParentEntry();
                    }
                }
                catch (CoreDeploymentException error)
                {
                    string source = part == root ? "requested-root" :
                        string.Equals(part, Path.GetPathRoot(part), StringComparison.OrdinalIgnoreCase) ? "volume-root" : "ancestor-directory";
                    throw InstallationPathIssue.AtDirectory(new CoreDeploymentException(error.Code, source, depth,
                        error.PrincipalType, error.RightsMask, error.Inherited), part);
                }
            }
            return root;
        }

        /// <summary>Checks a fixed volume root under the existing ancestor policy.</summary>
        internal static void ValidateVolumeAncestor(string path)
        {
            CheckDirectory(path, true);
        }

        /// <summary>Grants read and execute on a dedicated asset tree, rejecting links and writable descendants.</summary>
        internal static void GrantReadOnly(string root, SecurityIdentifier sid)
        {
            ValidateAssetTree(root);
            GrantDirectory(root, sid);
            foreach (string entry in Directory.GetFileSystemEntries(root, "*", SearchOption.TopDirectoryOnly))
                GrantEntry(entry, sid);
        }

        /// <summary>Removes this broker's exact-SID static asset grants after its final Core session exits.</summary>
        internal static void RevokeReadOnly(string root, SecurityIdentifier sid)
        {
            ValidateAssetTree(root);
            RevokeEntry(root, sid);
        }

        /// <summary>Removes one transient Core SID from regular static assets without following links.</summary>
        private static void RevokeEntry(string path, SecurityIdentifier sid)
        {
            if (Directory.Exists(path))
            {
                if (Path.GetFileName(path).Equals("fast-engine", StringComparison.OrdinalIgnoreCase)) return;
                foreach (string child in Directory.GetFileSystemEntries(path)) RevokeEntry(child, sid);
                if (!addedGrants.Contains(sid.Value + "|" + path)) return;
                var acl = Directory.GetAccessControl(path, AccessControlSections.Access);
                acl.PurgeAccessRules(sid);
                Directory.SetAccessControl(path, acl);
                addedGrants.Remove(sid.Value + "|" + path);
            }
            else
            {
                if (!addedGrants.Contains(sid.Value + "|" + path)) return;
                var acl = File.GetAccessControl(path, AccessControlSections.Access);
                acl.PurgeAccessRules(sid);
                File.SetAccessControl(path, acl);
                addedGrants.Remove(sid.Value + "|" + path);
            }
        }

        /// <summary>Creates the sole Core writable directory under the secure root and clears stale regular files.</summary>
        internal static string PrepareScratch(string root, SecurityIdentifier sid)
        {
            string scratch = Path.Combine(root, "fast-engine");
            if (Directory.Exists(scratch))
            {
                if ((File.GetAttributes(scratch) & FileAttributes.ReparsePoint) != 0)
                    throw InstallationPathIssue.AtDirectory(new InvalidOperationException("Core scratch is a reparse point"),
                        scratch, "PATH_REPARSE_REJECTED");
                ClearScratch(scratch);
            }
            else Directory.CreateDirectory(scratch);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User,
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-18"),
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier("S-1-5-32-544"),
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            Directory.SetAccessControl(scratch, acl);
            return scratch;
        }

        /// <summary>Removes only regular children after Core has exited, rejecting redirected scratch paths.</summary>
        internal static void ClearScratch(string scratch)
        {
            if (!Directory.Exists(scratch) || (File.GetAttributes(scratch) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Core scratch is missing or redirected");
            foreach (string entry in Directory.GetFileSystemEntries(scratch)) RemoveRegular(entry);
        }

        /// <summary>Checks one directory component for link redirection and broad write grants.</summary>
        private static void CheckDirectory(string path, bool ancestor = false)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw InstallationPathIssue.AtDirectory(new CoreDeploymentException("CORE_DIRECTORY_REPARSE", "core-directory"), path);
                CheckAcl(Directory.GetAccessControl(path, AccessControlSections.Access), path,
                    ancestor && path.Length == 3 && path[1] == ':' && path[2] == Path.DirectorySeparatorChar &&
                    new DriveInfo(path).DriveType == DriveType.Fixed);
            }
            catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, path); throw; }
        }

        /// <summary>Applies the unchanged concrete-directory policy beneath a caller-retained, validated parent chain.</summary>
        internal static void ValidateRetainedDirectory(string path)
        {
            CheckDirectory(path);
        }

        /// <summary>Rejects write grants outside system and administrator identities.</summary>
        private static void CheckAcl(FileSystemSecurity acl, string path, bool volumeAncestor = false)
        {
            // Root-local writes/delete cannot replace its protected children; DELETE_CHILD and ACL/owner changes can.
            var dangerous = volumeAncestor ? FileSystemRights.DeleteSubdirectoriesAndFiles |
                FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership : Dangerous;
            string currentUser;
            using (var identity = WindowsIdentity.GetCurrent()) currentUser = identity.User.Value;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
                    (rule.FileSystemRights & dangerous) == 0)
                    continue;
                // Directory creation alone cannot replace an existing child.
                if (acl is DirectorySecurity && (rule.FileSystemRights & dangerous & ~FileSystemRights.CreateDirectories) == 0)
                    continue;
                string sid = ((SecurityIdentifier)rule.IdentityReference).Value;
                if (sid != currentUser && sid != "S-1-5-18" &&
                    sid != "S-1-5-32-544" && sid != "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464")
                    throw InstallationPathIssue.AtDirectory(new CoreDeploymentException(
                        acl is DirectorySecurity ? "CORE_DIRECTORY_ACL_REJECTED" : "CORE_FILE_ACL_REJECTED",
                        acl is DirectorySecurity ? "core-directory" : "core-file", 0,
                        PrincipalType(sid), (long)(rule.FileSystemRights & Dangerous), rule.IsInherited),
                        acl is DirectorySecurity ? path : Path.GetDirectoryName(path));
            }
        }

        /// <summary>Classifies an untrusted write principal without exporting its SID or account name.</summary>
        private static string PrincipalType(string sid)
        {
            if (sid == "S-1-15-2-1") return "all-application-packages";
            if (sid == "S-1-15-2-2") return "all-restricted-application-packages";
            if (sid.StartsWith("S-1-15-3-", StringComparison.Ordinal)) return "capability";
            if (sid.StartsWith("S-1-15-2-", StringComparison.Ordinal)) return "appcontainer";
            if (sid == "S-1-5-11") return "authenticated-users";
            if (sid == "S-1-5-32-545") return "users";
            if (sid == "S-1-1-0") return "everyone";
            return "other-principal";
        }

        /// <summary>Preflights the entire static tree so unsafe entries cause no partial ACL changes.</summary>
        private static void ValidateAssetTree(string path)
        {
            CheckDirectory(path);
            foreach (string child in Directory.GetFileSystemEntries(path))
            {
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Reparse point in Core assets: " + child);
                if (Directory.Exists(child))
                {
                    if (!Path.GetFileName(child).Equals("fast-engine", StringComparison.OrdinalIgnoreCase))
                        ValidateAssetTree(child);
                }
                else CheckAcl(File.GetAccessControl(child, AccessControlSections.Access), child);
            }
        }

        /// <summary>Gets the containing directory without revisiting a volume root.</summary>
        private static string Parent(string path)
        {
            string parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar));
            return string.IsNullOrEmpty(parent) || parent == path ? null : parent;
        }

        /// <summary>Recursively inspects each asset before adding exact-SID read access.</summary>
        private static void GrantEntry(string path, SecurityIdentifier sid)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Reparse point in Core assets: " + path);
            if (Directory.Exists(path))
            {
                if (Path.GetFileName(path).Equals("fast-engine", StringComparison.OrdinalIgnoreCase)) return;
                CheckDirectory(path);
                GrantDirectory(path, sid);
                foreach (string child in Directory.GetFileSystemEntries(path)) GrantEntry(child, sid);
            }
            else
            {
                var acl = File.GetAccessControl(path, AccessControlSections.Access);
                if (HasReadOnlyGrant(acl, sid)) return;
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
                File.SetAccessControl(path, acl);
                addedGrants.Add(sid.Value + "|" + path);
            }
        }

        /// <summary>Adds exact-SID directory traversal and read rights without broad AppContainer ACLs.</summary>
        private static void GrantDirectory(string path, SecurityIdentifier sid)
        {
            CheckDirectory(path);
            var acl = Directory.GetAccessControl(path, AccessControlSections.Access);
            if (HasReadOnlyGrant(acl, sid)) return;
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.ReadAndExecute, AccessControlType.Allow));
            Directory.SetAccessControl(path, acl);
            addedGrants.Add(sid.Value + "|" + path);
        }

        /// <summary>Reuses installer-provisioned exact-SID access without requiring runtime ACL writes.</summary>
        private static bool HasReadOnlyGrant(FileSystemSecurity acl, SecurityIdentifier sid)
        {
            FileSystemRights allowed = 0;
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (sid.Equals(rule.IdentityReference) && rule.AccessControlType == AccessControlType.Allow &&
                    (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
                    allowed |= rule.FileSystemRights;
            return (allowed & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute;
        }
        /// <summary>Deletes only regular files and directories inside the validated scratch tree.</summary>
        private static void RemoveRegular(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Reparse point in Core scratch: " + path);
            if (Directory.Exists(path))
            {
                foreach (string child in Directory.GetFileSystemEntries(path)) RemoveRegular(child);
                Directory.Delete(path);
            }
            else File.Delete(path);
        }
    }
  /// <summary>Verifies physical Windows file identities and pins paths during Core preparation.</summary>
  internal static class PhysicalAssetHandles {
    /// <summary>Retires only the listed Core names below one detached tree, preserving unknown or busy objects.</summary>
    internal static bool TryDeleteRetiredFiles(string retiredRoot, IEnumerable<string> ownedRelativeFiles,
        SafeFileHandle retainedRoot = null) {
      var pins = new List<SafeFileHandle>();
      try {
        var root = Path.GetFullPath(retiredRoot);
        var contents = new Dictionary<string, Dictionary<string, bool>>(StringComparer.OrdinalIgnoreCase);
        contents.Add(root, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));
        foreach (var relative in ownedRelativeFiles) {
          var name = relative.Replace('\\', '/');
          var parts = name.Split('/');
          foreach (var part in parts)
            if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ") ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                System.Text.RegularExpressions.Regex.IsMatch(part, @"\A(?:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|\z)",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return false;
          var directory = root;
          for (var i = 0; i < parts.Length; i++) {
            var child = Path.Combine(directory, parts[i]);
            var isDirectory = i < parts.Length - 1;
            bool existing;
            if (contents[directory].TryGetValue(child, out existing) && existing != isDirectory) return false;
            contents[directory][child] = isDirectory;
            if (isDirectory && !contents.ContainsKey(child))
              contents.Add(child, new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase));
            directory = child;
          }
        }
        RetainWorkspaceChain(Path.GetDirectoryName(root), pins);
        if (retainedRoot != null)
          return DeleteRetainedEntry(retainedRoot, root, true, contents);
        return TryDeleteRetiredEntry(root, true, contents);
      } catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (InvalidDataException) { return false; }
      finally { for (var i = pins.Count - 1; i >= 0; i--) pins[i].Dispose(); }
    }

    /// <summary>Pins each physical parent through child disposition; Windows refuses to remove nonempty directories.</summary>
    private static bool TryDeleteRetiredEntry(string path, bool directory,
        Dictionary<string, Dictionary<string, bool>> contents) {
      const uint deleteAndReadAttributes = 0x10080, shareRead = 1, openExisting = 3, openReparseWithBackupSemantics = 0x02200000;
      using (var handle = OpenDirectory(path, deleteAndReadAttributes, shareRead, IntPtr.Zero, openExisting,
          openReparseWithBackupSemantics, IntPtr.Zero)) {
        if (handle.IsInvalid) return false;
        return DeleteRetainedEntry(handle, path, directory, contents);
      }
    }

    /// <summary>Uses the retained physical object for both identity validation and disposition.</summary>
    private static bool DeleteRetainedEntry(SafeFileHandle handle, string path, bool directory,
        Dictionary<string, Dictionary<string, bool>> contents) {
      try { ValidateHandle(handle, path, directory); }
      catch (InvalidDataException) { return false; }
      if (directory)
        foreach (var child in contents[path]) TryDeleteRetiredEntry(child.Key, child.Value, contents);
      var remove = 1;
      return SetFileInformationByHandle(handle, 4, ref remove, sizeof(int));
    }

    /// <summary>Checks and disposes one exact previously retained regular file.</summary>
    internal static void DeleteRetainedFile(SafeFileHandle handle, string path) {
      ValidateHandle(handle, path, false);
      var remove = 1;
      if (!SetFileInformationByHandle(handle, 4, ref remove, sizeof(int)))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    /// <summary>Marks only the opened and validated object for deletion on handle close.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, ref int value, int length);

    /// <summary>Pins a local directory and its physical ancestors while a protected per-user workspace is in use.</summary>
    internal static void RetainWorkspaceChain(string path, List<SafeFileHandle> handles) {
      var parent = Directory.GetParent(path);
      if (parent != null) RetainWorkspaceChain(parent.FullName, handles);
      RetainWorkspaceDirectory(path, handles);
    }

    /// <summary>Retains the concrete object under its already pinned parent without permitting replacement.</summary>
    internal static void RetainWorkspaceDirectory(string path, List<SafeFileHandle> handles) {
      var handle = OpenDirectory(path, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
      if (handle.IsInvalid) {
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw InstallationPathIssue.AtDirectory(Failure("workspace-directory-lock"), path, InstallationPathIssue.NativeCode(error));
      }
      try { ValidateHandle(handle, path, true); handles.Add(handle); }
      catch { handle.Dispose(); throw; }
    }

    /// <summary>Rejects links and aliases using the opened Windows object rather than a prior pathname observation.</summary>
    internal static void ValidateHandle(SafeFileHandle handle, string expected, bool directory) {
      FileInformation information;
      if (!GetFileInformationByHandle(handle, out information) ||
          ((information.Attributes & 0x10) != 0) != directory ||
          (!directory && information.Links != 1)) throw Failure("object-identity");
      if ((information.Attributes & 0x400) != 0)
        throw InstallationPathIssue.AtDirectory(Failure("object-identity"),
          directory ? expected : Path.GetDirectoryName(expected), "PATH_REPARSE_REJECTED");
      var name = new StringBuilder(32768);
      var length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
      if (length == 0 || length >= name.Capacity) throw Failure("object-path");
      var actual = name.ToString();
      if (actual.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) throw Failure("remote-path");
      if (actual.StartsWith(@"\\?\", StringComparison.Ordinal)) actual = actual.Substring(4);
      if (!string.Equals(Path.GetFullPath(actual).TrimEnd('\\'), Path.GetFullPath(expected).TrimEnd('\\'),
          StringComparison.OrdinalIgnoreCase)) throw Failure("object-path");
    }

    /// <summary>Creates a bounded error for an invalid physical file or directory.</summary>
    private static InvalidDataException Failure(string code) {
      return new InvalidDataException("PACKAGE-VERIFY stage=installed-assets code=" + code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation {
      internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
      internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    /// <summary>Opens the directory object without following a final reparse point or permitting its deletion.</summary>
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle OpenDirectory(string path, uint access, uint share, IntPtr security,
      uint creation, uint flags, IntPtr template);

    /// <summary>Reads the opened object's physical identity and hardlink count.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    /// <summary>Resolves a retained object handle to its actual DOS path.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
  }
}
