using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using FastInstaller;
using Microsoft.Win32.SafeHandles;

namespace FastBroker {
  /// <summary>Retains signed installed paths and sizes, authenticating only the fixed maintenance and updater entry points.</summary>
  public sealed class InstalledPackageLease : IDisposable {
    private readonly Dictionary<string, SafeFileHandle> directories =
      new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> files = new List<FileStream>();
    private readonly InstallationScope scope;
    private readonly string assetRoot;
    private bool retainedStartup;
    private string boundCore;

    /// <summary>Gets the optional legal policy authenticated by the retained installed manifest.</summary>
    public InstallLegal Legal { get; private set; }

    /// <summary>Gets the lowercase SHA-256 of the exact authenticated installed manifest bytes.</summary>
    public string ManifestSha256 { get; private set; }

    /// <summary>Selects the explicit filesystem trust policy for this installed root.</summary>
    private InstalledPackageLease(string root) {
      assetRoot = root;
      scope = InstallationScope.FromRoot(root);
      scope.DemandRoot(root);
    }

    /// <summary>Retains only the validated installation root and ancestors without rescanning installed file contents.</summary>
    public static InstalledPackageLease LockRoot(string root) {
      root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
      var lease = new InstalledPackageLease(root);
      try { lease.LockDirectory(root); return lease; }
      catch { lease.Dispose(); throw; }
    }

    /// <summary>Uses a protected, fully retained signed installation if only a parent permits creation of siblings.</summary>
    public static InstalledPackageLease LockStartupRoot(string root, Func<string> readPublicKey) {
      try { return LockStartupRootCore(root, readPublicKey); }
      catch (InvalidDataException error) when (Equals(error.Data["FastGoTo.StartupCode"], "PATH_WORKSPACE_REJECTED") &&
          string.Equals(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar),
            InstallationScope.CurrentUserRoot, StringComparison.OrdinalIgnoreCase)) {
        using (CoreDeployment.RetainCurrentUserInstallationProfile()) return LockStartupRootCore(root, readPublicKey);
      }
    }

    /// <summary>Admits a signed installed root without altering its static assets.</summary>
    private static InstalledPackageLease LockStartupRootCore(string root, Func<string> readPublicKey) {
      try { return LockRoot(root); }
      catch (InvalidDataException error) when (InstallationScope.FromRoot(root).IsCurrentUser &&
          string.Equals(error.Data["FastGoTo.StartupCode"] as string, "PATH_WRITERS_REJECTED", StringComparison.Ordinal)) {
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        return RetryAfterCoreRepair(() => RetainStartupInventory(root, readPublicKey),
          () => RepairInstalledCore(root, readPublicKey, true));
      }
    }

    /// <summary>Publishes the retained Core only after a complete authenticated startup inventory succeeds.</summary>
    private static InstalledPackageLease RetainStartupInventory(string root, Func<string> readPublicKey) {
      var lease = new InstalledPackageLease(root) { retainedStartup = true };
      try {
        lease.LockDirectory(root);
        lease.files.Add(InstallationScope.LockIdleCore(root));
        lease.LockInventory(readPublicKey());
        var core = Path.Combine(root, "core");
        CoreDeployment.BindInstalledCore(core);
        lease.boundCore = core;
        return lease;
      } catch { lease.Dispose(); throw; }
    }

    /// <summary>Uses existing retained inventory checks, or checks each installed-user Core entry before startup.</summary>
    public string PrepareInstalledCore(Func<string> readPublicKey) {
      var core = Path.Combine(assetRoot, "core");
      if (!scope.IsCurrentUser || retainedStartup) return CoreDeployment.Prepare(core);
      return PrepareCurrentUserCore(core, () => RepairInstalledCore(assetRoot, readPublicKey, false));
    }

    /// <summary>Uses protected profile scratch for the supported built-in Administrator installation.</summary>
    public string SelectHostTemporaryDirectory(string defaultPath) {
      if (!InstallationScope.IsFullAdministratorMachineInstallation(assetRoot)) return defaultPath;
      var profileWorkspace = CoreDeployment.PrepareProfileWorkspace();
      return CoreDeployment.CreateInstalledTemp(Path.Combine(profileWorkspace, "HostTemp"));
    }

    /// <summary>Checks the current-user Core tree and retries the exact original path after one repair.</summary>
    internal static string PrepareCurrentUserCore(string core, Action repair) {
      return RetryAfterCoreRepair(() => CoreDeployment.PrepareInstalledUserCore(core, ValidateCurrentUserCoreEntry), repair);
    }

    /// <summary>Retries only a classified Core permission failure after all failed-attempt handles have closed.</summary>
    private static T RetryAfterCoreRepair<T>(Func<T> prepare, Action repair) {
      try { return prepare(); }
      catch (CoreDeploymentException error) when (error.Code == "CORE_REPAIRABLE_WRITES" || error.Code == "CORE_REPAIR_PENDING") {
        repair();
        return prepare();
      }
    }

    /// <summary>Authenticates and pins the installation outside the rejected Core before launching its updater.</summary>
    private static void RepairInstalledCore(string root, Func<string> readPublicKey, bool retainedRoot) {
      using (var maintenance = new InstalledPackageLease(root) { retainedStartup = retainedRoot }) {
        if (!maintenance.scope.IsCurrentUser) throw Failure("repair-scope");
        maintenance.scope.DemandToken();
        maintenance.LockInventory(readPublicKey(), true);
        var start = new ProcessStartInfo(Path.Combine(root, "FastGoToUpdater.exe"), "--repair-installed-core") {
          WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        using (var worker = Process.Start(start)) {
          if (worker == null || !worker.WaitForExit(300000)) throw Failure("core-repair-timeout");
          if (worker.ExitCode == 5) throw new CoreDeploymentException("ACCESS_DENIED", "application-core");
          if (worker.ExitCode != 0) throw new CoreDeploymentException("CORE_REPAIR_FAILED", "application-core");
        }
      }
    }

    /// <summary>Classifies a rejected regular Core object while its physical identity and owner remain pinned.</summary>
    private static void ValidateCurrentUserCoreEntry(string path, bool directory) {
      var policy = InstallationScope.CurrentUser;
      try {
        if (directory) policy.ValidateDirectoryEntry(path, false);
        else policy.ValidateFileEntry(path);
      } catch (InvalidDataException error) when (Equals(error.Data["FastGoTo.StartupCode"], "PATH_WRITERS_REJECTED")) {
        using (var handle = PhysicalAssetHandles.OpenDirectory(path, 0, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero)) {
          PhysicalAssetHandles.ValidateHandle(handle, path, directory);
          const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
          FileSystemSecurity acl = directory ? (FileSystemSecurity)Directory.GetAccessControl(path, sections) :
            File.GetAccessControl(path, sections);
          if (!HasRepairableCoreWrites(acl, policy.OwnerSid)) throw;
          InstallationScope.ValidateIntegrity(path, !directory);
          throw new CoreDeploymentException("CORE_REPAIRABLE_WRITES", "application-core");
        }
      }
    }

    /// <summary>Allows quarantine of owner-controlled Core objects with effective Modify-or-narrower grants.</summary>
    internal static bool HasRepairableCoreWrites(FileSystemSecurity acl, SecurityIdentifier owner) {
      if (owner == null || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))) ||
          new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl == null) return false;
      const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
      bool effectiveWrite = false;
      foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
        var sid = (SecurityIdentifier)rule.IdentityReference;
        if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & writes) == 0 ||
            InstallationScope.IsTrusted(sid, owner)) continue;
        if ((rule.FileSystemRights & ~(FileSystemRights.Modify | FileSystemRights.Synchronize)) != 0) return false;
        if ((rule.PropagationFlags & PropagationFlags.InheritOnly) == 0) effectiveWrite = true;
      }
      return effectiveWrite;
    }

    /// <summary>Checks signed ownership and physical objects for explicit cleanup without hashing the complete installed tree.</summary>
    public static InstalledPackageLease Acquire(string root, string publicKey) {
      root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
      var lease = new InstalledPackageLease(root);
      try { lease.LockInventory(publicKey); return lease; }
      catch { lease.Dispose(); throw; }
    }

    /// <summary>Reads consent from the signed marker under the existing startup root lease.</summary>
    public InstallLegal ReadLegal(Func<string> readPublicKey) {
      if (ManifestSha256 != null) return Legal;
      ReadManifest(readPublicKey());
      return Legal;
    }

    /// <summary>Pins the signed marker, signature, and exact Host executing the authenticated Setup handoff.</summary>
    public static InstalledPackageLease LockSetupConsent(string root, string publicKey, bool fullAdministrator) {
      var lease = LockRoot(root);
      try {
        var manifest = lease.ReadManifest(publicKey);
        if (fullAdministrator) DemandMachineManifest(manifest);
        lease.AuthenticateHost(manifest);
        return lease;
      } catch { lease.Dispose(); throw; }
    }

    /// <summary>Authenticates the fixed machine Host before admitting an elevated-only desktop to its own data.</summary>
    public bool AuthorizeFullAdministratorData(string executable, Func<string> readPublicKey) {
      if (!string.Equals(executable, Path.Combine(assetRoot, "FastGoTo.exe"), StringComparison.OrdinalIgnoreCase) ||
          !InstallationScope.IsFullAdministratorMachineInstallation(assetRoot)) return false;
      try {
        var manifest = ReadManifest(readPublicKey());
        DemandMachineManifest(manifest);
        AuthenticateHost(manifest);
        return true;
      } catch (Exception error) {
        InstallationPathIssue.AtDirectory(error, assetRoot);
        throw;
      }
    }

    /// <summary>Requires a signed release compatible with a machine installation.</summary>
    private static void DemandMachineManifest(InstallManifest manifest) {
      if (!manifest.AllowsMachineInstallation) throw Failure("host-scope");
    }

    /// <summary>Pins and verifies the fixed Host binary against the authenticated installed manifest.</summary>
    private void AuthenticateHost(InstallManifest manifest) {
      var entry = manifest.Files.SingleOrDefault(file => file.Path == "FastGoTo.exe");
      if (entry == null) throw Failure("host-image");
      var image = LockFile(Path.Combine(assetRoot, entry.Path));
      if (image.Length != entry.Size || InstallerConsentPipe.Hash(image) != entry.Sha256) throw Failure("host-image");
    }

    /// <summary>Binds the legal policy and exact manifest digest to the same retained, signature-verified bytes.</summary>
    private InstallManifest ReadManifest(string publicKey) {
      var marker = LockFile(Path.Combine(assetRoot, "FastGoTo.install.json"));
      var signature = LockFile(Path.Combine(assetRoot, "FastGoTo.install.sig"));
      var bytes = ReadBounded(marker, InstallManifest.MaximumBytes);
      var manifest = InstallManifest.VerifyInstalled(bytes, Encoding.ASCII.GetString(ReadBounded(signature, 2048)), publicKey);
      using (var stream = new MemoryStream(bytes, false)) ManifestSha256 = InstallerConsentPipe.Hash(stream);
      Legal = manifest.Legal;
      return manifest;
    }

    /// <summary>Retains the authenticated inventory and checks all accessible installation objects before exposing the lease.</summary>
    private void LockInventory(string publicKey, bool excludeCoreForRepair = false) {
      var root = assetRoot;
      LockDirectory(root);
      var manifest = ReadManifest(publicKey);
      var owned = new HashSet<string>(manifest.Files.Select(file => file.Path), StringComparer.OrdinalIgnoreCase);
      owned.UnionWith(NotoFontPackage.ManagedRelativeFiles);
      owned.UnionWith(JapaneseSearchPackage.ManagedRelativeFiles(manifest));
      foreach (var name in new[] { "FastGoTo.install.json", "FastGoTo.install.sig", "FastGoToSetup.exe", "FastGoToSetup.sources.json" })
        owned.Add(name);
      foreach (var entry in manifest.Files) {
        if (excludeCoreForRepair && entry.Path.StartsWith("core/", StringComparison.OrdinalIgnoreCase)) continue;
        var stream = LockFile(Path.Combine(root, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
        if (stream.Length != entry.Size) throw Failure("size");
        if (InstallManifest.RequiresFileAuthentication(entry.Path))
          using (var sha = SHA256.Create())
            if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() != entry.Sha256)
              throw Failure("hash");
      }
      foreach (var name in new[] { "FastGoToSetup.exe", "FastGoToSetup.sources.json" })
        LockFile(Path.Combine(root, name));
      foreach (var relative in NotoFontPackage.ManagedRelativeFiles) {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(path)) LockFile(path);
      }
      if (manifest.JapaneseSearch != null) {
        foreach (var relative in JapaneseSearchPackage.ManagedRelativeFiles(manifest)) {
          var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
          if (!File.Exists(path)) continue;
          var stream = LockFile(path);
          if (stream.Length != manifest.JapaneseSearch.Archive.Size) throw Failure("japanese-seed");
          using (var hash = SHA256.Create())
            if (BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() !=
                manifest.JapaneseSearch.Archive.Sha256) throw Failure("japanese-seed");
        }
      }
      CheckTree(root, root, owned, excludeCoreForRepair ? Path.Combine(root, "core") : null);
    }

    /// <summary>Locks ancestors before inspecting descendants so path components cannot be renamed during use.</summary>
    private void LockDirectory(string path) {
      path = Path.GetFullPath(path);
      if (directories.ContainsKey(path)) return;
      var parent = Directory.GetParent(path);
      if (parent != null) LockDirectory(parent.FullName);
      var handle = PhysicalAssetHandles.OpenDirectory(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
      if (handle.IsInvalid) {
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw InstallationPathIssue.AtDirectory(Failure("directory-lock"), path, InstallationPathIssue.NativeCode(error));
      }
      try {
        PhysicalAssetHandles.ValidateHandle(handle, path, true);
        bool isRoot = string.Equals(path.TrimEnd('\\'), assetRoot, StringComparison.OrdinalIgnoreCase);
        if (isRoot || path.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
          if (!retainedStartup) scope.ValidateDirectory(path);
          else if (isRoot) scope.ValidateRetainedStartupRoot(assetRoot);
          else if (IsRetainedCoreEntry(path)) ValidateCurrentUserCoreEntry(path, true);
          else scope.ValidateDirectoryEntry(path, false);
        }
        directories.Add(path, handle);
      } catch (Exception error) {
        handle.Dispose();
        InstallationPathIssue.AtDirectory(error, path);
        throw;
      }
    }

    /// <summary>Opens the entry without following a final link and pins the verified regular file against writes or deletion.</summary>
    private FileStream LockFile(string path) {
      LockDirectory(Path.GetDirectoryName(path));
      const uint genericRead = 0x80000000, shareRead = 1, openExisting = 3, openReparseSequential = 0x08200000;
      var handle = PhysicalAssetHandles.OpenDirectory(path, genericRead, shareRead, IntPtr.Zero, openExisting,
        openReparseSequential, IntPtr.Zero);
      try {
        if (handle.IsInvalid) throw InstallationPathIssue.AtDirectory(Failure("object-identity"),
          Path.GetDirectoryName(path), InstallationPathIssue.NativeCode(Marshal.GetLastWin32Error()));
        PhysicalAssetHandles.ValidateHandle(handle, path, false);
        if (IsRetainedCoreEntry(path)) ValidateCurrentUserCoreEntry(path, false);
        else if (retainedStartup) scope.ValidateFileEntry(path);
        else scope.ValidateFile(path);
        var stream = new FileStream(handle, FileAccess.Read, 1, false);
        files.Add(stream);
        return stream;
      } catch { handle.Dispose(); throw; }
    }

    /// <summary>Limits recoverable inventory failures to Core inside a retained current-user startup.</summary>
    private bool IsRetainedCoreEntry(string path) {
      var core = Path.Combine(assetRoot, "core");
      return retainedStartup && scope.IsCurrentUser && (path.Equals(core, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(core + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Rejects unexpected files and redirected directories in the complete installed static tree.</summary>
    private void CheckTree(string root, string current, HashSet<string> owned, string excludedCore) {
      LockDirectory(current);
      foreach (var entry in Directory.GetFileSystemEntries(current)) {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw Failure("reparse");
        if (excludedCore != null && string.Equals(entry, Path.Combine(root, InstallationScope.CoreRepairPendingName),
            StringComparison.OrdinalIgnoreCase)) {
          if ((attributes & FileAttributes.Directory) != 0) throw Failure("repair-marker");
          scope.ValidateFileEntry(entry);
          continue;
        }
        if (string.Equals(entry, excludedCore, StringComparison.OrdinalIgnoreCase)) {
          if ((attributes & FileAttributes.Directory) == 0) throw Failure("core-directory");
          continue;
        }
        if ((attributes & FileAttributes.Directory) != 0) CheckTree(root, entry, owned, excludedCore);
        else if (!owned.Contains(entry.Substring(root.Length + 1).Replace('\\', '/'))) throw Failure("extra-file");
      }
    }

    /// <summary>Reads exact bounded metadata from its retained read-only object handle.</summary>
    private static byte[] ReadBounded(FileStream stream, int maximum) {
      if (stream.Length < 1 || stream.Length > maximum) throw Failure("metadata-size");
      var result = new byte[(int)stream.Length];
      for (var offset = 0; offset < result.Length;) {
        var count = stream.Read(result, offset, result.Length - offset);
        if (count == 0) throw Failure("metadata-read");
        offset += count;
      }
      return result;
    }

    /// <summary>Creates bounded diagnostics without recording configuration, token or content values.</summary>
    private static InvalidDataException Failure(string code) {
      return new InvalidDataException("PACKAGE-VERIFY stage=installed-assets code=" + code);
    }

    /// <summary>Releases static files only after the owning Host has stopped its restricted Core.</summary>
    public void Dispose() {
      if (boundCore != null) { CoreDeployment.UnbindInstalledCore(boundCore); boundCore = null; }
      foreach (var stream in files) stream.Dispose();
      files.Clear();
      foreach (var handle in directories.Values.Reverse()) handle.Dispose();
      directories.Clear();
    }

  }
}
