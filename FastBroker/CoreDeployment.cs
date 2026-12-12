using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Collections.Generic;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace FastBroker {
  /// <summary>Identifies a rejected Core path without exposing filesystem paths or ACL principals.</summary>
  public sealed class CoreDeploymentException : InvalidOperationException {
    public string Code { get; }
    public string PathSource { get; }
    public int AncestorDepth { get; }
    public string PrincipalType { get; }
    public long RightsMask { get; }
    public bool Inherited { get; }

    /// <summary>Retains only publisher-defined diagnostic identifiers.</summary>
    internal CoreDeploymentException(string code, string pathSource, int ancestorDepth = -1,
      string principalType = "none", long rightsMask = 0, bool inherited = false) : base(code) {
      Code = code;
      PathSource = pathSource;
      AncestorDepth = ancestorDepth;
      PrincipalType = principalType;
      RightsMask = rightsMask;
      Inherited = inherited;
    }
  }

  public static class CoreDeployment {
    /// <summary>Holds the physical profile chain while an installer transaction uses protected children.</summary>
    private sealed class InstallationProfileLease : IDisposable {
      private readonly List<SafeFileHandle> handles;

      internal InstallationProfileLease(List<SafeFileHandle> handles) { this.handles = handles; }

      public void Dispose() {
        for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        handles.Clear();
      }
    }

    /// <summary>Pins the fixed profile and repairs its idle update anchor before installer writes.</summary>
    public static IDisposable RetainCurrentUserInstallationProfile() {
      return RetainCurrentUserInstallationProfile(false);
    }

    /// <summary>Allows explicit uninstall to retire writable update check state while retaining the profile.</summary>
    internal static IDisposable RetainCurrentUserInstallationProfile(bool retiringInstallation) {
      InstallationScope.CurrentUser.DemandToken();
      var root = InstallationScope.CurrentUserRoot;
      var profile = Path.GetDirectoryName(root);
      var anchor = Path.Combine(profile, ".fastgoto-updates");
      var handles = new List<SafeFileHandle>();
      try {
        PhysicalAssetHandles.RetainWorkspaceChain(profile, handles);
        PhysicalAssetHandles.ValidateHandle(handles[handles.Count - 1], profile, true);
        InstallationScope.CurrentUser.ValidateProfileParentPermissions();
        RepairIdleUpdateWorkspace(anchor, Path.Combine(profile, ".FastGoTo.update.json"),
          () => !IsFreshProfileInstallation(root), retiringInstallation);
        if (MissingPath(anchor)) CreateProtectedDirectoryEntry(anchor);
        PhysicalAssetHandles.RetainWorkspaceDirectory(anchor, handles);
        InstallationScope.CurrentUser.ValidateProfileParentEntry();
        return new InstallationProfileLease(handles);
      } catch {
        for (var i = handles.Count - 1; i >= 0; i--) handles[i].Dispose();
        throw;
      }
    }

    /// <summary>Preserves registered installations, existing program files and interrupted promotions.</summary>
    private static bool IsFreshProfileInstallation(string root) {
      using (var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FastGoTo.CurrentUser")) {
        return key == null && !InstallationScope.PathExists(root);
      }
    }

    /// <summary>Repairs an idle update anchor while preserving trusted scheduling and failed-version state.</summary>
    internal static void RepairIdleUpdateWorkspace(string path, string legacyJournal, Func<bool> preserveCheckState,
      bool retiringInstallation = false) {
      var state = Path.Combine(path, "state.json");
      void DemandIdle() {
        DemandNoPendingInstallationUpdate(legacyJournal, Path.Combine(path, ".FastGoTo.update.json"), Path.Combine(path, "ready.json"));
      }
      RepairUnusedInstallationWorkspace(path, "update.lock", DemandIdle, () => {
        if (!InstallationScope.PathExists(state) || !preserveCheckState()) return null;
        return retiringInstallation ? GetTrustedUpdateStatePath(state) : state;
      });
      RepairIdleUpdateLock(path, state, DemandIdle);
    }

    /// <summary>Repairs only an empty, user-owned update lock while its protected workspace and state are retained.</summary>
    private static void RepairIdleUpdateLock(string path, string state, Action demandIdle) {
      const uint genericRead = 0x80000000, writeDacl = 0x40000;
      var scope = InstallationScope.CurrentUser;
      var lockPath = Path.Combine(path, "update.lock");
      try {
        if (MissingPath(lockPath)) return;
        using var directory = OpenInstallationWorkspace(path, false);
        try { scope.ValidateFileEntry(lockPath); return; }
        catch (InvalidDataException error) when (Equals(error.Data["FastGoTo.StartupCode"], "PATH_WRITERS_REJECTED")) { }

        if (!HasProtectedInstallationAccess(path))
          throw new InvalidDataException("Update lock recovery requires a protected workspace.");
        DemandOwnedInstallationWorkspace(path);
        using var file = OpenPlainWorkspaceFile(lockPath, genericRead | writeDacl, 0);
        using var stream = new FileStream(file, FileAccess.Read);
        var acl = stream.GetAccessControl();
        if (!scope.OwnerSid.Equals(acl.GetOwner(typeof(SecurityIdentifier))))
          throw InstallationPathIssue.AtDirectory(new InvalidDataException("The installing user does not own the update lock."),
            path, "PATH_OWNER_REJECTED");
        const FileSystemRights ownershipRights = FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
          (FileSystemRights)0x10000000; // GENERIC_ALL
        var descriptor = new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0);
        if (descriptor.DiscretionaryAcl == null || acl.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
              (rule.FileSystemRights & ownershipRights) != 0 &&
              !InstallationScope.IsTrusted((SecurityIdentifier)rule.IdentityReference, scope.OwnerSid)))
          throw new InvalidDataException("Update lock ownership and permissions must remain under trusted control.");
        InstallationScope.ValidateIntegrity(lockPath, true);
        DemandEmptyUpdateLock(file);
        using var stateHandle = MissingPath(state) ? null : OpenPlainWorkspaceFile(state, genericRead, 1);
        if (stateHandle != null) scope.ValidateFileEntry(state);
        demandIdle();

        var protectedAcl = new FileSecurity();
        SetProtectedUserAccess(protectedAcl, InheritanceFlags.None);
        stream.SetAccessControl(protectedAcl);
        PhysicalAssetHandles.ValidateHandle(file, lockPath, false);
        DemandEmptyUpdateLock(file);
        scope.ValidateFileEntry(lockPath);
      } catch (Exception error) when (error is InvalidDataException || error is IOException ||
        error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception ||
        error is System.Security.SecurityException) {
        throw InstallationScope.WorkspaceFailure(path, error);
      }
    }

    /// <summary>Requires the retained lock to contain only its empty unnamed data stream.</summary>
    private static void DemandEmptyUpdateLock(SafeFileHandle file) {
      const int fileStreamInfo = 7;
      var data = new byte[64];
      if (!GetFileInformationByHandleEx(file, fileStreamInfo, data, (uint)data.Length) ||
          BitConverter.ToUInt32(data, 0) != 0 || BitConverter.ToUInt32(data, 4) != 14 ||
          BitConverter.ToInt64(data, 8) != 0 || System.Text.Encoding.Unicode.GetString(data, 24, 14) != "::$DATA")
        throw new InvalidDataException("Update lock recovery requires an empty file without alternate streams.");
    }

    /// <summary>Reuses only regular, trusted check state and leaves writable state in the retired workspace.</summary>
    private static string GetTrustedUpdateStatePath(string state) {
      using var handle = PhysicalAssetHandles.OpenDirectory(state, 0, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
      if (handle.IsInvalid) throw InstallationPathIssue.AtDirectory(
        new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()), Path.GetDirectoryName(state));
      PhysicalAssetHandles.ValidateHandle(handle, state, false);
      try {
        InstallationScope.CurrentUser.ValidateFileEntry(state);
        return state;
      } catch (InvalidDataException error) when (Equals(error.Data["FastGoTo.StartupCode"], "PATH_WRITERS_REJECTED")) {
        return null;
      }
    }

    /// <summary>Refuses to move a workspace while any exact pending update record is present, including an invalid entry.</summary>
    internal static void DemandNoPendingInstallationUpdate(params string[] markers) {
      if (markers.Any(InstallationScope.PathExists))
        throw new InvalidDataException("A pending installation transaction owns the workspace.")
          { Data = { ["FastGoTo.SetupWorkspacePending"] = true } };
    }

    /// <summary>Repairs an empty owned workspace or replaces a populated one without reusing untrusted files.</summary>
    internal static string RepairUnusedInstallationWorkspace(string path, string lockName, Action demandIdle = null,
      Func<string> retainedStateFile = null, bool requireProtectedDacl = true) {
      try {
        if (MissingPath(path)) return null;
        using (var directory = OpenInstallationWorkspace(path, false)) {
          if (HasProtectedInstallationAccess(path, requireProtectedDacl)) return null;
          DemandOwnedInstallationWorkspace(path);
          demandIdle?.Invoke();
          var retained = retainedStateFile?.Invoke();
          if (retained != null) {
            using var idle = OpenIdleWorkspaceLock(path, lockName);
            RepairWorkspaceWithState(path, retained);
            return null;
          }
          if (!Directory.EnumerateFileSystemEntries(path).Any()) {
            try {
              Directory.SetAccessControl(path, ProtectedUserDirectoryAccess());
              if (HasProtectedInstallationAccess(path) && !Directory.EnumerateFileSystemEntries(path).Any()) return null;
            } catch (UnauthorizedAccessException) { }
              catch (IOException) { }
          }
        }

        using (var directory = OpenInstallationWorkspace(path, true)) {
          DemandOwnedInstallationWorkspace(path);
          demandIdle?.Invoke();
          if (retainedStateFile?.Invoke() != null)
            throw new InvalidDataException("Existing update state cannot be moved.");
          using (OpenIdleWorkspaceLock(path, lockName)) { }
          // Windows rejects a directory rename while a child handle is open.
          var retired = path + ".previous-" + Guid.NewGuid().ToString("N");
          RenameRetainedDirectory(directory, retired);
          CreateProtectedDirectoryEntry(path);
          if (!HasProtectedInstallationAccess(path))
            throw new InvalidDataException("The replacement workspace did not retain protected access.");
          return retired;
        }
      } catch (Exception error) when (error is InvalidDataException || error is IOException ||
        error is UnauthorizedAccessException || error is System.ComponentModel.Win32Exception ||
        error is System.Security.SecurityException) {
        throw InstallationScope.WorkspaceFailure(path, error);
      }
    }

    /// <summary>Pins a present lock file and rejects any process already reading or writing it.</summary>
    private static SafeFileHandle OpenIdleWorkspaceLock(string path, string lockName) {
      if (lockName == null) return null;
      var lockPath = Path.Combine(path, lockName);
      if (MissingPath(lockPath)) return null;
      return OpenPlainWorkspaceFile(lockPath, 0x80000000, 4);
    }

    /// <summary>Validates the physical file before returning the requested handle and sharing mode.</summary>
    private static SafeFileHandle OpenPlainWorkspaceFile(string path, uint access, uint share) {
      var handle = PhysicalAssetHandles.OpenDirectory(path, access, share, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
      try {
        if (handle.IsInvalid) throw InstallationPathIssue.AtDirectory(
          new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()), Path.GetDirectoryName(path));
        PhysicalAssetHandles.ValidateHandle(handle, path, false);
        return handle;
      } catch { handle.Dispose(); throw; }
    }

    /// <summary>Reprotects the exact anchor without moving or rewriting a trusted existing update state file.</summary>
    private static void RepairWorkspaceWithState(string path, string state) {
      var scope = InstallationScope.CurrentUser;
      scope.ValidateWorkspaceReplacementRights(path);
      using var held = PhysicalAssetHandles.OpenDirectory(state, 0x80000000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
      if (held.IsInvalid) throw InstallationPathIssue.AtDirectory(
        new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()), path);
      PhysicalAssetHandles.ValidateHandle(held, state, false);
      scope.ValidateFileEntry(state);
      Directory.SetAccessControl(path, ProtectedUserDirectoryAccess());
      if (!HasProtectedInstallationAccess(path))
        throw new InvalidDataException("Update state storage did not retain protected access.");
      scope.ValidateFileEntry(state);
    }

    /// <summary>Retains an exact plain directory for ACL inspection or rename without following links.</summary>
    private static SafeFileHandle OpenInstallationWorkspace(string path, bool rename) {
      var handle = PhysicalAssetHandles.OpenDirectory(path, rename ? 0x10080u : 0u, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
      try {
        if (handle.IsInvalid) throw InstallationPathIssue.AtDirectory(
          new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()), path);
        PhysicalAssetHandles.ValidateHandle(handle, path, true);
        return handle;
      }
      catch { handle.Dispose(); throw; }
    }

    /// <summary>Checks that the workspace itself has trusted writers and is protected against inheritance.</summary>
    private static bool HasProtectedInstallationAccess(string path, bool requireProtectedDacl = true) {
      try {
        InstallationScope.CurrentUser.ValidateDirectoryEntry(path, false);
        return !requireProtectedDacl || Directory.GetAccessControl(path, AccessControlSections.Access).AreAccessRulesProtected;
      } catch (InvalidDataException) { return false; }
    }

    /// <summary>Restricts automatic recovery to a workspace owned by the installing user.</summary>
    private static void DemandOwnedInstallationWorkspace(string path) {
      var owner = Directory.GetAccessControl(path, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
      if (!InstallationScope.CurrentUser.OwnerSid.Equals(owner))
        throw InstallationPathIssue.AtDirectory(new InvalidDataException("The installing user does not own the workspace."),
          path, "PATH_OWNER_REJECTED");
    }

    private static FileStream lease;
    private static FileStream installedAdmission;
    private static FileStream stagingLease;
    private static readonly List<Microsoft.Win32.SafeHandles.SafeFileHandle> workspaceHandles =
      new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
    private static string retainedWorkspace;
    private static string retainedState;
    private static readonly string[] Assets = LoadAssets();
    private const string OptionalJapaneseAsset = "FastGoTo.Japanese.Kuromoji.dll";
    private static readonly HashSet<string> LargeAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
      "cvextern.dll", "mklml.dll", "opencv_world470.dll", "paddle_inference.dll", "paddle_yt_phi.dll"
    };

    /// <summary>Reads the exact build and deployment asset list embedded in the open Broker.</summary>
    private static string[] LoadAssets() {
      using (var stream = typeof(CoreDeployment).Assembly.GetManifestResourceStream("FastBroker.CoreAssets.txt")) {
        if (stream == null) throw new InvalidDataException("Core asset manifest is missing.");
        using (var reader = new StreamReader(stream)) {
          var assets = new List<string>();
          var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
          string line;
          while ((line = reader.ReadLine()) != null) {
            if (string.IsNullOrWhiteSpace(line) || Path.IsPathRooted(line) ||
                line.Split('\\').Any(part => part.Length == 0 || part == "." || part == "..") ||
                !seen.Add(line)) throw new InvalidDataException("Invalid Core asset manifest.");
            assets.Add(line);
          }
          return assets.ToArray();
        }
      }
    }

    /// <summary>Validates the installed package in place without copying or changing its contents.</summary>
    public static string Prepare(string sourceRoot) {
      return PrepareChecked(sourceRoot, null);
    }

    /// <summary>Keeps the repair interlock until the admitted Core and its executable lease have stopped.</summary>
    internal static string PrepareInstalledUserCore(string sourceRoot, Action<string, bool> checkEntry) {
      var admission = InstallationScope.LockIdleCore(Path.GetDirectoryName(sourceRoot));
      try {
        var result = PrepareChecked(sourceRoot, checkEntry);
        installedAdmission = admission;
        return result;
      } catch { admission.Dispose(); throw; }
    }

    /// <summary>Checks installed-user ACLs during the existing inventory walk, before entering each Core directory.</summary>
    internal static string PrepareChecked(string sourceRoot, Action<string, bool> checkEntry) {
      if (lease != null) throw new CoreDeploymentException("CORE_DEPLOYMENT_OWNED", "application-core");
      checkEntry?.Invoke(sourceRoot, true);
      var root = ValidateRuntimeRoot(sourceRoot);
      CheckExactAssets(root, checkEntry);
      foreach (var relative in Assets) {
        var path = Path.Combine(root, relative);
        if (IsOptionalAsset(relative) && !File.Exists(path)) continue;
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Missing or redirected Core asset: " + relative);
        if (new FileInfo(path).Length > (LargeAssets.Contains(relative) ? 128L : 32L) * 1024 * 1024)
          throw new InvalidDataException("Core asset exceeds its package size limit.");
      }
      // Keep the installed executable readable by Core but unavailable for replacement until shutdown.
      lease = new FileStream(Path.Combine(root, "FastGoToCore.exe"),
        FileMode.Open, FileAccess.Read, FileShare.Read);
      return root;
    }

    /// <summary>Stages the normal Debug Core in the fixed private workspace for this Windows user.</summary>
    public static string PrepareDebug(string sourceRoot) {
      if (lease != null) throw new CoreDeploymentException("CORE_DEPLOYMENT_OWNED", "user-staging-root");
      try {
        var state = PrepareProfileWorkspace();
        var workspace = Path.Combine(Path.GetDirectoryName(state), "Core");
        return PrepareStaged(sourceRoot, state, workspace);
      } catch {
        ReleaseWorkspace();
        throw;
      }
    }

    /// <summary>Retains a protected child and checks the owner and DACL before touching its contents.</summary>
    private static void RetainPrivateDirectory(string path) {
      if (MissingPath(path)) CreateProtectedDirectoryEntry(path);
      PhysicalAssetHandles.RetainWorkspaceDirectory(path, workspaceHandles);
      var acl = Directory.GetAccessControl(path, AccessControlSections.Access | AccessControlSections.Owner);
      if (!acl.AreAccessRulesProtected) throw InstallationPathIssue.AtDirectory(
        new CoreDeploymentException("CORE_DIRECTORY_ACL_REJECTED", "user-staging-root"), path, "PATH_WORKSPACE_REJECTED");
      InstallationScope.ValidateAccess(acl, path, false, InstallationScope.CurrentUser.OwnerSid);
      SecureAssets.ValidateRetainedDirectory(path);
    }

    /// <summary>Restages a user-owned Debug Core with inherited permissions without traversing its old contents.</summary>
    private static string RetainDebugCore(string path, out SafeFileHandle retiredHandle) {
      retiredHandle = null;
      string previous = null;
      if (!MissingPath(path)) {
        bool inherited;
        using (var handle = PhysicalAssetHandles.OpenDirectory(path, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
          PhysicalAssetHandles.ValidateHandle(handle, path, true);
          inherited = IsInheritedUserDirectory(path);
        }
        if (inherited) {
          retiredHandle = PhysicalAssetHandles.OpenDirectory(path, 0x10080, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
          PhysicalAssetHandles.ValidateHandle(retiredHandle, path, true);
          if (!IsInheritedUserDirectory(path))
            throw new CoreDeploymentException("CORE_DIRECTORY_ACL_REJECTED", "user-staging-root");
          previous = path + ".previous-" + Guid.NewGuid().ToString("N");
          RenameRetainedDirectory(retiredHandle, previous);
        }
      }
      RetainPrivateDirectory(path);
      retainedWorkspace = path;
      return previous;
    }

    /// <summary>Checks the inherited DACL and owner while the directory entry is pinned.</summary>
    private static bool IsInheritedUserDirectory(string path) {
      var acl = Directory.GetAccessControl(path, AccessControlSections.Owner | AccessControlSections.Access);
      return !acl.AreAccessRulesProtected && WindowsIdentity.GetCurrent().User.Equals(acl.GetOwner(typeof(SecurityIdentifier)));
    }

    /// <summary>Moves the validated directory handle to a fresh absolute sibling name without replacing an entry.</summary>
    internal static void RenameRetainedDirectory(SafeFileHandle directory, string destination) {
      var name = System.Text.Encoding.Unicode.GetBytes(destination);
      var lengthOffset = 2 * IntPtr.Size;
      var data = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
      Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, data, lengthOffset, sizeof(int));
      Buffer.BlockCopy(name, 0, data, lengthOffset + sizeof(int), name.Length);
      if (!SetFileInformationByHandle(directory, 3, data, (uint)data.Length))
        throw new IOException("Cannot retire the protected workspace.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    /// <summary>Applies native FileRenameInfo to the already open directory.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] data, uint size);

    /// <summary>Reads the streams of the file opened for exclusive update-lock recovery.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int informationClass, [Out] byte[] data, uint size);

    /// <summary>Stages reviewed assets for the explicitly selected local development installation.</summary>
    public static string Prepare(string sourceRoot, string applicationRoot) {
      var original = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo");
      if (string.Equals(Path.GetFullPath(applicationRoot).TrimEnd(Path.DirectorySeparatorChar), original, StringComparison.OrdinalIgnoreCase))
        return PrepareDebug(sourceRoot);
      return PrepareStaged(sourceRoot, applicationRoot, null);
    }

    /// <summary>Copies reviewed Core assets while holding the workspace staging lock.</summary>
    private static string PrepareStaged(string sourceRoot, string applicationRoot, string coreRoot) {
      if (lease != null) throw new CoreDeploymentException("CORE_DEPLOYMENT_OWNED", "user-staging-root");
      sourceRoot = Path.GetFullPath(sourceRoot);
      for (var directory = new DirectoryInfo(sourceRoot); directory != null; directory = directory.Parent)
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Missing or redirected Core package directory.");
      applicationRoot = Path.GetFullPath(applicationRoot);
      if (!string.Equals(applicationRoot, retainedState, StringComparison.OrdinalIgnoreCase))
        SecureAssets.ValidateRoot(Path.GetDirectoryName(applicationRoot));
      CreateProtectedDirectory(applicationRoot);
      var lockPath = Path.Combine(applicationRoot, "core-owner.lock");
      if (File.Exists(lockPath) && (File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
        throw new InvalidDataException("Redirected Core ownership file.");
      stagingLease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      SafeFileHandle retiredHandle = null;
      try {
        var root = coreRoot ?? Path.Combine(applicationRoot, "Core");
        string previous = coreRoot == null ? null : RetainDebugCore(root, out retiredHandle);
        CreateProtectedDirectory(root);
        foreach (var oldName in new[] { "FastCore.exe", "FastCore.exe.config" }) {
          var oldPath = Path.Combine(root, oldName);
          if (!File.Exists(oldPath)) continue;
          if ((File.GetAttributes(oldPath) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Redirected Core asset.");
          File.Delete(oldPath);
        }
        CheckExactAssets(root);
        bool sourceHasOptionalJapaneseAsset = Directory.GetFileSystemEntries(sourceRoot).Any(path =>
          string.Equals(Path.GetFileName(path), OptionalJapaneseAsset, StringComparison.OrdinalIgnoreCase));
        string stagedJapaneseAsset = Path.Combine(root, OptionalJapaneseAsset);
        if (!sourceHasOptionalJapaneseAsset && File.Exists(stagedJapaneseAsset)) File.Delete(stagedJapaneseAsset);
        foreach (var relative in Assets) {
          var source = Path.Combine(sourceRoot, relative);
          if (IsOptionalAsset(relative) && !sourceHasOptionalJapaneseAsset) continue;
          for (var directory = new DirectoryInfo(Path.GetDirectoryName(source)); directory != null; directory = directory.Parent)
            if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
              throw new InvalidDataException("Missing or redirected Core package directory.");
          if (!File.Exists(source) || (File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Missing or redirected Core asset: " + relative);
          if (new FileInfo(source).Length > (LargeAssets.Contains(relative) ? 128L : 32L) * 1024 * 1024)
            throw new InvalidDataException("Core asset exceeds its package size limit.");
          var destination = Path.Combine(root, relative);
          var current = root;
          foreach (var part in relative.Split('\\').Take(relative.Split('\\').Length - 1)) {
            current = Path.Combine(current, part);
            CreateProtectedDirectory(current);
          }
          if (File.Exists(destination)) {
            using (var left = File.OpenRead(source))
            using (var right = File.OpenRead(destination))
              if (SameContents(left, right)) continue;
          }
          File.Copy(source, destination, true);
        }
        var prepared = Prepare(root);
        if (previous != null)
          PhysicalAssetHandles.TryDeleteRetiredFiles(previous, Assets.Concat(new[] { "FastCore.exe", "FastCore.exe.config" }), retiredHandle);
        return prepared;
      } catch {
        Release();
        throw;
      } finally {
        retiredHandle?.Dispose();
      }
    }

    /// <summary>Identifies the one legacy Japanese assembly that may be supplied by its signed language cache.</summary>
    private static bool IsOptionalAsset(string relative) {
      return string.Equals(relative, OptionalJapaneseAsset, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares every byte of staged assets using bounded buffers instead of hashing both copies.</summary>
    private static bool SameContents(Stream left, Stream right) {
      if (left.Length != right.Length) return false;
      var leftBuffer = new byte[64 * 1024];
      var rightBuffer = new byte[leftBuffer.Length];
      int count;
      while ((count = left.Read(leftBuffer, 0, leftBuffer.Length)) != 0) {
        var received = 0;
        while (received < count) {
          var read = right.Read(rightBuffer, received, count - received);
          if (read == 0) return false;
          received += read;
        }
        for (var i = 0; i < count; i++) {
          if (leftBuffer[i] != rightBuffer[i]) return false;
        }
      }
      return right.ReadByte() == -1;
    }

    /// <summary>Creates installed Host temp under a validated parent, separate from static Core assets.</summary>
    public static string CreateInstalledTemp(string path) {
      var directory = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
      try {
        ValidateRuntimeRoot(Path.GetDirectoryName(directory));
      } catch (CoreDeploymentException error) when (error.Code == "CORE_DIRECTORY_ACL_REJECTED" &&
          directory.Equals(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FastGoTo", "Temp"), StringComparison.OrdinalIgnoreCase)) {
        directory = Path.Combine(PrepareProfileWorkspace(), "HostTemp");
      }
      if (retainedState != null && string.Equals(Path.GetDirectoryName(directory), retainedState, StringComparison.OrdinalIgnoreCase))
        CreateProtectedDirectory(directory);
      else InstallationScope.CurrentUser.CreateDirectory(directory, false);
      return directory + Path.DirectorySeparatorChar;
    }

    /// <summary>Pins the user's local data path and retains one protected directory for Core session state.</summary>
    public static string PrepareProfileWorkspace() {
      if (retainedState != null) return ValidateRuntimeRoot(retainedState);
      var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
      var data = Path.Combine(local, "FastGoTo");
      try {
        PhysicalAssetHandles.RetainWorkspaceChain(local, workspaceHandles);
        if (MissingPath(data)) CreateProtectedDirectoryEntry(data);
        PhysicalAssetHandles.RetainWorkspaceDirectory(data, workspaceHandles);
        var state = Path.Combine(data, "CoreRuntimeState");
        RepairUnusedInstallationWorkspace(state, "core-owner.lock",
          () => InstallationScope.CurrentUser.ValidateWorkspaceReplacementRights(data));
        RetainPrivateDirectory(state);
        retainedState = state;
        return state;
      } catch {
        ReleaseWorkspace();
        throw;
      }
    }

    /// <summary>Creates the separate current-user installation parent on a validated fixed system volume.</summary>
    public static void PrepareInstallationWorkspace() {
      if (!TryPrepareInstallationWorkspace()) throw new UnauthorizedAccessException("Cannot create the installation workspace.");
    }

    /// <summary>Reports access denied only when creation of the absent installation parent fails.</summary>
    public static bool TryPrepareInstallationWorkspace() {
      var parent = Path.GetDirectoryName(InstallationScope.SystemCurrentUserRoot);
      InstallationScope.CurrentUser.DemandToken();
      InstallationScope.CurrentUser.ValidateWorkspaceVolume(Path.GetPathRoot(parent));
      if (MissingPath(parent)) {
        try { CreateProtectedDirectoryEntry(parent); }
        catch (UnauthorizedAccessException) when (MissingPath(parent)) { return false; }
      }
      InstallationScope.CurrentUser.ValidateDirectory(parent);
      return true;
    }

    /// <summary>Checks absence without confusing an inaccessible path with a missing one.</summary>
    private static bool MissingPath(string path) {
      try { File.GetAttributes(path); return false; }
      catch (FileNotFoundException) { return true; }
      catch (DirectoryNotFoundException) { return true; }
    }

    /// <summary>Creates a staging directory without inherited broad write grants.</summary>
    private static void CreateProtectedDirectory(string path) {
      if (Directory.Exists(path)) {
        ValidateRuntimeRoot(path);
        return;
      }
      CreateProtectedDirectoryEntry(path);
    }

    /// <summary>Creates a workspace child with the protected current-user access policy.</summary>
    private static void CreateProtectedDirectoryEntry(string path) {
      try { Directory.CreateDirectory(path, ProtectedUserDirectoryAccess()); }
      catch (UnauthorizedAccessException error) { InstallationPathIssue.AtDirectory(error, path); throw; }
    }

    /// <summary>Defines the protected permissions for a workspace owned by the current user.</summary>
    private static DirectorySecurity ProtectedUserDirectoryAccess() {
      var acl = new DirectorySecurity();
      SetProtectedUserAccess(acl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
      return acl;
    }

    /// <summary>Grants full access to the owning user and Windows installation authorities.</summary>
    private static void SetProtectedUserAccess(FileSystemSecurity acl, InheritanceFlags inheritance) {
      acl.SetAccessRuleProtection(true, false);
      foreach (var sid in new[] { WindowsIdentity.GetCurrent().User,
          new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
          inheritance, PropagationFlags.None, AccessControlType.Allow));
    }
    private static string retainedInstalledCore;

    /// <summary>Binds the single startup lease only after the complete installed inventory has been retained.</summary>
    internal static void BindInstalledCore(string core) {
      if (System.Threading.Interlocked.CompareExchange(ref retainedInstalledCore, core, null) != null)
        throw new InvalidOperationException("An installed Core lease is already active.");
    }

    /// <summary>Releases only the Core directory published by the disposing startup lease.</summary>
    internal static void UnbindInstalledCore(string core) {
      System.Threading.Interlocked.CompareExchange(ref retainedInstalledCore, null, core);
    }

    /// <summary>Checks each runtime component through its protected, physically retained per-user workspace.</summary>
    internal static string ValidateRuntimeRoot(string path) {
      var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
      var workspace = retainedWorkspace;
      if (UnderRetainedRoot(full, retainedState)) workspace = retainedState;
      var installed = System.Threading.Volatile.Read(ref retainedInstalledCore);
      if (UnderRetainedRoot(full, installed)) workspace = installed;
      if (!UnderRetainedRoot(full, workspace)) return SecureAssets.ValidateRoot(path);
      for (var part = full; ; part = Path.GetDirectoryName(part)) {
        SecureAssets.ValidateRetainedDirectory(part);
        if (part.Equals(workspace, StringComparison.OrdinalIgnoreCase)) return full;
      }
    }

    /// <summary>Matches the exact retained root or one of its path components.</summary>
    private static bool UnderRetainedRoot(string path, string root) {
      return root != null && (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Closes the retained workspace handles after Core staging or the complete Core session.</summary>
    private static void ReleaseWorkspace() {
      retainedWorkspace = null;
      retainedState = null;
      for (int i = workspaceHandles.Count - 1; i >= 0; i--) workspaceHandles[i].Dispose();
      workspaceHandles.Clear();
    }

    /// <summary>Releases the installed executable after Core has stopped.</summary>
    public static void Release() {
      lease?.Dispose();
      lease = null;
      installedAdmission?.Dispose();
      installedAdmission = null;
      stagingLease?.Dispose();
      stagingLease = null;
      ReleaseWorkspace();
    }
    /// <summary>Rejects stale, injected or redirected files anywhere in the reviewed Core package.</summary>
    private static void CheckExactAssets(string root, Action<string, bool> checkEntry = null) {
      var directories = new HashSet<string>(Assets.SelectMany(asset => {
        var parts = asset.Split('\\');
        return Enumerable.Range(1, parts.Length - 1).Select(count => string.Join(@"\", parts.Take(count)));
      }), StringComparer.OrdinalIgnoreCase);
      CheckExactAssets(root, root, directories, checkEntry);
    }

    /// <summary>Validates each nested package entry against the embedded path manifest.</summary>
    private static void CheckExactAssets(string root, string current, HashSet<string> directories, Action<string, bool> checkEntry) {
      foreach (var path in Directory.GetFileSystemEntries(current)) {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Redirected Core asset.");
        var directory = (attributes & FileAttributes.Directory) != 0;
        checkEntry?.Invoke(path, directory);
        var relative = path.Substring(root.Length + 1);
        if (directory) {
          if (relative.Equals("fast-engine", StringComparison.OrdinalIgnoreCase)) continue;
          if (!directories.Contains(relative))
            throw new InvalidDataException("Unknown Core directory: " + path);
          CheckExactAssets(root, path, directories, checkEntry);
        } else if (!Assets.Contains(relative, StringComparer.OrdinalIgnoreCase))
          throw new InvalidDataException("Unknown Core asset: " + path);
      }
    }
  }
}
