using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.IO;
using System.Linq;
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
      try { return LockRoot(root); }
      catch (InvalidDataException error) when (InstallationScope.FromRoot(root).IsCurrentUser &&
          string.Equals(error.Data["FastGoTo.StartupCode"] as string, "PATH_WRITERS_REJECTED", StringComparison.Ordinal)) {
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var lease = new InstalledPackageLease(root) { retainedStartup = true };
        try {
          lease.LockInventory(readPublicKey());
          var core = Path.Combine(root, "core");
          CoreDeployment.BindInstalledCore(core);
          lease.boundCore = core;
          return lease;
        } catch { lease.Dispose(); throw; }
      }
    }

    /// <summary>Retries the installed Core once after same-version repair by the adjacent authenticated updater.</summary>
    public string PrepareInstalledCore(Func<string> readPublicKey) {
      var core = Path.Combine(assetRoot, "core");
      try { return CoreDeployment.Prepare(core); }
      catch (CoreDeploymentException error) when (scope.IsCurrentUser && !retainedStartup &&
          error.Code == "CORE_DIRECTORY_ACL_REJECTED" && error.PathSource == "requested-root" &&
          error.AncestorDepth == 0 && error.Inherited) {
        scope.DemandToken();
        scope.ValidateDirectory(assetRoot);
        var handles = new List<SafeFileHandle>();
        try {
          PhysicalAssetHandles.RetainWorkspaceDirectory(core, handles);
          if (!HasRepairableInheritedWrites(Directory.GetAccessControl(core, AccessControlSections.Access | AccessControlSections.Owner),
              scope.OwnerSid)) throw;
        } finally { foreach (var handle in handles) handle.Dispose(); }
        using (var maintenance = new InstalledPackageLease(assetRoot)) {
          maintenance.LockInventory(readPublicKey(), true);
          var start = new ProcessStartInfo(Path.Combine(assetRoot, "FastGoToUpdater.exe"), "--repair-installed-core") {
            WorkingDirectory = assetRoot, UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
          };
          using (var worker = Process.Start(start)) {
            if (worker == null || !worker.WaitForExit(300000)) throw Failure("core-repair-timeout");
            if (worker.ExitCode != 0) throw Failure("core-repair-failed");
          }
        }
        return CoreDeployment.Prepare(core);
      }
    }

    /// <summary>Admits only inherited Modify-or-narrower access on a directory owned by the current user.</summary>
    internal static bool HasRepairableInheritedWrites(DirectorySecurity acl, SecurityIdentifier owner) {
      if (owner == null || !owner.Equals(acl.GetOwner(typeof(SecurityIdentifier))) || acl.AreAccessRulesProtected ||
          new RawSecurityDescriptor(acl.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl == null) return false;
      const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000;
      bool inheritedWrite = false;
      foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier))) {
        var sid = (SecurityIdentifier)rule.IdentityReference;
        if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & writes) == 0 ||
            sid.Equals(owner) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
            sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) ||
            sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464") continue;
        if (!rule.IsInherited || (rule.FileSystemRights & ~(FileSystemRights.Modify | FileSystemRights.Synchronize)) != 0) return false;
        if ((rule.PropagationFlags & PropagationFlags.InheritOnly) == 0) inheritedWrite = true;
      }
      return inheritedWrite;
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
      var marker = LockFile(Path.Combine(assetRoot, "FastGoTo.install.json"));
      var signature = LockFile(Path.Combine(assetRoot, "FastGoTo.install.sig"));
      return InstallManifest.VerifyInstalled(ReadBounded(marker, InstallManifest.MaximumBytes),
        Encoding.ASCII.GetString(ReadBounded(signature, 2048)), readPublicKey()).Legal;
    }

    /// <summary>Retains the authenticated inventory and checks all accessible installation objects before exposing the lease.</summary>
    private void LockInventory(string publicKey, bool excludeCoreForRepair = false) {
      var root = assetRoot;
      LockDirectory(root);
      var manifestStream = LockFile(Path.Combine(root, "FastGoTo.install.json"));
      var signatureStream = LockFile(Path.Combine(root, "FastGoTo.install.sig"));
      var manifestBytes = ReadBounded(manifestStream, InstallManifest.MaximumBytes);
      var manifest = InstallManifest.VerifyInstalled(manifestBytes,
        Encoding.ASCII.GetString(ReadBounded(signatureStream, 2048)), publicKey);
      using (var sha = SHA256.Create())
        ManifestSha256 = BitConverter.ToString(sha.ComputeHash(manifestBytes)).Replace("-", "").ToLowerInvariant();
      Legal = manifest.Legal;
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
      if (handle.IsInvalid) { handle.Dispose(); throw Failure("directory-lock"); }
      try {
        PhysicalAssetHandles.ValidateHandle(handle, path, true);
        bool isRoot = string.Equals(path.TrimEnd('\\'), assetRoot, StringComparison.OrdinalIgnoreCase);
        if (isRoot || path.StartsWith(assetRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
          if (!retainedStartup) scope.ValidateDirectory(path);
          else if (isRoot) scope.ValidateRetainedStartupRoot(assetRoot);
          else scope.ValidateDirectoryEntry(path, false);
        }
        directories.Add(path, handle);
      } catch { handle.Dispose(); throw; }
    }

    /// <summary>Denies content writes/deletion and checks the physical regular single-link file actually opened.</summary>
    private FileStream LockFile(string path) {
      LockDirectory(Path.GetDirectoryName(path));
      var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
      try {
        PhysicalAssetHandles.ValidateHandle(stream.SafeFileHandle, path, false);
        if (retainedStartup) scope.ValidateFileEntry(path);
        else scope.ValidateFile(path);
        files.Add(stream);
        return stream;
      } catch { stream.Dispose(); throw; }
    }

    /// <summary>Rejects unexpected files and redirected directories in the complete installed static tree.</summary>
    private void CheckTree(string root, string current, HashSet<string> owned, string excludedCore) {
      LockDirectory(current);
      foreach (var entry in Directory.GetFileSystemEntries(current)) {
        var attributes = File.GetAttributes(entry);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw Failure("reparse");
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
