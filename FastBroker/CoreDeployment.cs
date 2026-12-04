using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Collections.Generic;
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
    private static FileStream lease;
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
      if (lease != null) throw new CoreDeploymentException("CORE_DEPLOYMENT_OWNED", "application-core");
      var root = ValidateRuntimeRoot(sourceRoot);
      CheckExactAssets(root);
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
      if (!acl.AreAccessRulesProtected) throw new CoreDeploymentException("CORE_DIRECTORY_ACL_REJECTED", "user-staging-root");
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
    private static void RenameRetainedDirectory(SafeFileHandle directory, string destination) {
      var name = System.Text.Encoding.Unicode.GetBytes(destination);
      var lengthOffset = 2 * IntPtr.Size;
      var data = new byte[lengthOffset + sizeof(int) + name.Length + sizeof(char)];
      Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, data, lengthOffset, sizeof(int));
      Buffer.BlockCopy(name, 0, data, lengthOffset + sizeof(int), name.Length);
      if (!SetFileInformationByHandle(directory, 3, data, (uint)data.Length))
        throw new IOException("Cannot retire the Debug Core directory.", new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    /// <summary>Applies native FileRenameInfo to the already open directory.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass, byte[] data, uint size);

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
      var acl = new DirectorySecurity();
      acl.SetAccessRuleProtection(true, false);
      foreach (var sid in new[] { WindowsIdentity.GetCurrent().User,
          new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
          InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
          PropagationFlags.None, AccessControlType.Allow));
      Directory.CreateDirectory(path, acl);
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
      stagingLease?.Dispose();
      stagingLease = null;
      ReleaseWorkspace();
    }
    /// <summary>Rejects stale, injected or redirected files anywhere in the reviewed Core package.</summary>
    private static void CheckExactAssets(string root) {
      var directories = new HashSet<string>(Assets.SelectMany(asset => {
        var parts = asset.Split('\\');
        return Enumerable.Range(1, parts.Length - 1).Select(count => string.Join(@"\", parts.Take(count)));
      }), StringComparer.OrdinalIgnoreCase);
      CheckExactAssets(root, root, directories);
    }

    /// <summary>Validates each nested package entry against the embedded path manifest.</summary>
    private static void CheckExactAssets(string root, string current, HashSet<string> directories) {
      foreach (var path in Directory.GetFileSystemEntries(current)) {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("Redirected Core asset.");
        var relative = path.Substring(root.Length + 1);
        if (Directory.Exists(path)) {
          if (relative.Equals("fast-engine", StringComparison.OrdinalIgnoreCase)) continue;
          if (!directories.Contains(relative))
            throw new InvalidDataException("Unknown Core directory: " + path);
          CheckExactAssets(root, path, directories);
        } else if (!Assets.Contains(relative, StringComparer.OrdinalIgnoreCase))
          throw new InvalidDataException("Unknown Core asset: " + path);
      }
    }
  }
}
