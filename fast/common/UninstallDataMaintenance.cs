using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.SQLite;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using FastBroker;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace fast {
  /// <summary>Performs one explicitly confirmed uninstall cleanup as the original normal user.</summary>
  internal static class UninstallDataMaintenance {
    /// <summary>Gets the fixed shared user-data root independently of installation or portable source paths.</summary>
    internal static string DataRoot => Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FastGoTo");

    /// <summary>Shares the database lease across deployments and enforces private data for elevated machine startup.</summary>
    internal static IDisposable AcquireDataLease(bool requireNormalToken = true, bool strict = false,
        bool validatePrivateData = false) {
      var directories = new StableFiles();
      try {
        directories.Lease = OpenDataLease(DataRoot, requireNormalToken, strict, validatePrivateData, directories);
        return directories;
      } catch { directories.Dispose(); throw; }
    }

    /// <summary>Opens the exclusive lock while the caller retains its verified directory chain.</summary>
    private static FileStream OpenDataLease(string root, bool requireNormalToken, bool strict, bool validatePrivateData, StableFiles directories) {
      if (strict) InstallationScope.CurrentUser.CreateDirectory(root, false);
      else {
        if (requireNormalToken) InstallationScope.CurrentUser.DemandToken();
        directories.LockDirectory(Path.GetDirectoryName(root));
        try {
          if (!Exists(root)) Directory.CreateDirectory(root, ProtectedDataAccess(new DirectorySecurity(), directory: true, setOwner: true));
          directories.LockDirectory(root, false);
          if (validatePrivateData) {
            try { InstallationScope.CurrentUser.ValidateDirectory(root); }
            catch (Exception error) when (InstallationPathIssue.FromException(error) is InstallationPathIssue issue &&
                issue.Code == "ACCESS_DENIED" && string.Equals(issue.GetAbsoluteDirectory(), root, StringComparison.OrdinalIgnoreCase)) {
              InstallationScope.CurrentUser.ValidateDirectory(Path.GetDirectoryName(root));
              RepairPrivateDataDirectory(root);
            }
          }
        } catch (Exception error) when (InstallationPathIssue.FromException(error, root) != null) {
          NoteSharedDataFailure(error, root, "shared-data-directory");
          throw;
        }
      }
      var path = Path.Combine(root, "host.lock");
      try {
        try { return OpenDataLock(path, strict || validatePrivateData); }
        catch (Exception error) when ((validatePrivateData || requireNormalToken && !strict) &&
            IsDataLockRepairCandidate(error, root)) {
          InstallationScope.CurrentUser.ValidateDirectory(root);
          if (Exists(path)) RepairPrivateDataLock(path);
          else if (validatePrivateData) RepairPrivateDataDirectory(root);
          else throw;
          return OpenDataLock(path, true);
        }
      } catch (Exception error) when (InstallationPathIssue.FromException(error, root) != null) {
        NoteSharedDataFailure(error, root, "shared-data-host-lock");
        throw;
      }
    }

    /// <summary>Sets the protected default ACL for a private data object owned by this Windows account.</summary>
    private static T ProtectedDataAccess<T>(T acl, bool directory, bool setOwner = false) where T : FileSystemSecurity {
      using var identity = WindowsIdentity.GetCurrent();
      if (setOwner) acl.SetOwner(identity.User);
      acl.SetAccessRuleProtection(true, false);
      var inheritance = directory ? InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit : InheritanceFlags.None;
      foreach (var sid in new[] { identity.User, new SecurityIdentifier("S-1-5-18"), new SecurityIdentifier("S-1-5-32-544") })
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
          inheritance, PropagationFlags.None, AccessControlType.Allow));
      return acl;
    }

    /// <summary>Retains the shared-data lock and verifies the exact file under the already retained directory.</summary>
    private static FileStream OpenDataLock(string path, bool validatePrivateData) {
      RejectReparse(path);
      var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      try {
        StableFiles.ValidateHandle(stream.SafeFileHandle, path, false);
        if (validatePrivateData) InstallationScope.CurrentUser.ValidateFile(path);
        return stream;
      } catch { stream.Dispose(); throw; }
    }

    /// <summary>Limits lock recovery to access failures and lock-file writer ACL rejection.</summary>
    private static bool IsDataLockRepairCandidate(Exception error, string root) {
      var code = InstallationPathIssue.FromException(error, root)?.Code;
      return code == "ACCESS_DENIED" || code == "PATH_WRITERS_REJECTED";
    }

    /// <summary>Restores the current user's rights on the retained directory while rejecting outsider write grants.</summary>
    private static void RepairPrivateDataDirectory(string root) {
      try {
        var acl = Directory.GetAccessControl(root, AccessControlSections.Access | AccessControlSections.Owner);
        using var identity = WindowsIdentity.GetCurrent();
        DemandDataOwner(acl, identity.User);
        InstallationScope.ValidateAccess(acl, root, user: identity.User);
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, false, typeof(SecurityIdentifier)))
          if (rule.AccessControlType == AccessControlType.Deny && rule.InheritanceFlags == InheritanceFlags.None &&
              identity.User.Equals(rule.IdentityReference)) acl.RemoveAccessRuleSpecific(rule);
        // Change access to this directory only, preserving any inherited policy on its existing files.
        acl.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));
        Directory.SetAccessControl(root, acl);
        InstallationScope.CurrentUser.ValidateDirectory(root);
        AppUpdates.StartupDiagnostic("shared-data-directory", 0, "acl-repaired");
      } catch (Exception error) when (InstallationPathIssue.FromException(error, root) != null) {
        NoteSharedDataFailure(error, root, "shared-data-directory");
        throw;
      }
    }

    /// <summary>Repairs the exclusive, empty lease file without moving user data or following an invalid object.</summary>
    private static void RepairPrivateDataLock(string path) {
      const uint deleteAccess = 0x10000, readAttributes = 0x80, openExisting = 3, noReparse = 0x00200000;
      using var handle = OpenFile(path, deleteAccess | readAttributes, 0, IntPtr.Zero, openExisting, noReparse, IntPtr.Zero);
      if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
      StableFiles.ValidateHandle(handle, path, false);
      if (!GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
      if (info.SizeHigh != 0 || info.SizeLow != 0)
        throw new UnauthorizedAccessException("The existing data lease is not an empty lock file.");
      using var identity = WindowsIdentity.GetCurrent();
      DemandDataOwner(File.GetAccessControl(path, AccessControlSections.Owner), identity.User);
      try {
        File.SetAccessControl(path, ProtectedDataAccess(new FileSecurity(), directory: false));
        InstallationScope.CurrentUser.ValidateFile(path);
        AppUpdates.StartupDiagnostic("shared-data-host-lock", 0, "acl-repaired");
      } catch (Exception error) when (IsDataLockRepairCandidate(error, Path.GetDirectoryName(path))) {
        var disposition = new Disposition { Delete = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        AppUpdates.StartupDiagnostic("shared-data-host-lock", 0, "recreate-empty-lock");
      }
    }

    /// <summary>Rejects automatic repair for objects owned by a different Windows account.</summary>
    private static void DemandDataOwner(FileSystemSecurity acl, SecurityIdentifier user) {
      var owner = acl.GetOwner(typeof(SecurityIdentifier));
      if (!user.Equals(owner) && !new SecurityIdentifier("S-1-5-32-544").Equals(owner))
        throw new UnauthorizedAccessException("The shared data object has an unexpected owner.") {
          Data = { ["FastGoTo.StartupCode"] = "PATH_OWNER_REJECTED" }
        };
    }

    /// <summary>Records the failing part of the lease without exposing account, path or database contents in the log.</summary>
    private static void NoteSharedDataFailure(Exception error, string root, string operation) {
      InstallationPathIssue.AtDirectory(error, root);
      if (error.Data["FastGoTo.SharedDataOperation"] != null) return;
      error.Data["FastGoTo.SharedDataOperation"] = operation;
      AppUpdates.StartupDiagnostic(operation, 0, "failed", InstallationPathIssue.FromException(error)?.Code ?? "STARTUP_FAILED");
    }

    /// <summary>Accepts only the fixed action from the exact live setup copy and never opens the application UI.</summary>
    internal static int Run(string[] args) {
      var stage = "arguments";
      string scratch = null;
      var reset = false;
      try {
        if (args.Length != 3 || !int.TryParse(args[1], out var parentId) || parentId <= 0 ||
          !long.TryParse(args[2], out var parentTicks) || parentTicks <= 0) throw new InvalidDataException();
        InstallationScope.CurrentUser.DemandToken();
        using var parent = Process.GetProcessById(parentId);
        var root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd('\\');
        stage = "package";
        using var package = AppUpdates.LockInstalledPackage();
        if (package == null) throw new InvalidDataException();
        ValidateParent(parent, parentTicks, root);
        stage = "other-installation";
        DemandOnlyInstallation(root);
        stage = "writers";
        using var instance = new Mutex(true, "ElectronicNeedleTherapySystem", out var acquired);
        if (!acquired) throw new IOException();
        using var files = new StableFiles();
        stage = "data-path";
        InstallationScope.CurrentUser.CreateDirectory(DataRoot, false);
        files.LockDirectory(DataRoot);
        using var dataLease = AcquireDataLease(strict: true);
        stage = "writers";
        EnsureWritersStopped();
        var database = Path.Combine(DataRoot, "FastGoTo.db");
        SettingsModel settings = null;
        stage = "settings";
        if (!Exists(database) && Exists(Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "Fast", "fast.db")))
          throw new InvalidDataException("UninstallLegacySettingsRequireReview");
        if (Exists(database)) {
          files.GuardDatabase(database);
          ValidateSidecars(database);
          stage = "writers";
          EnsureServiceWritersStopped(database, null, root);
          stage = "settings";
          scratch = Path.Combine(DataRoot, ".FastGoTo-uninstall-" + Guid.NewGuid().ToString("N"));
          InstallationScope.CurrentUser.CreateDirectory(scratch, false);
          CoreClient.PrepareDesktop();
          CoreClient.Initialize(CoreDeployment.Prepare(Path.Combine(root, "core")), scratch);
          LicenseRuntime.Configure();
          settings = SettingsService.ReadForUninstall();
          stage = "writers";
          EnsureServiceWritersStopped(database, settings, root);
        }
        if (settings == null && Exists(Path.Combine(DataRoot, "config.yml")))
          throw new InvalidDataException("UninstallLegacySettingsRequireReview");
        var retained = RetainedDirectories(settings, database);
        stage = "files";
        foreach (var name in new[] { "bin", "fast-notes", "bat", "Logs", "Temp" }) {
          var path = Path.Combine(DataRoot, name);
          if (!retained.Any(value => Overlaps(path, value))) files.PlanDirectory(path);
        }
        var legacySettings = Path.Combine(DataRoot, "config.yml");
        if (!retained.Any(value => Overlaps(legacySettings, value))) files.PlanFile(legacySettings);
        var localeHint = Path.Combine(DataRoot, "InstallPreferences", "search-locale.txt");
        if (!retained.Any(value => Overlaps(localeHint, value))) files.PlanFile(localeHint);
        ValidateParent(parent, parentTicks, root);
        stage = "other-installation";
        DemandOnlyInstallation(root);
        stage = "settings";
        SettingsService.ResetForUninstall(settings);
        reset = settings != null;
        if (!CoreClient.Shutdown()) throw new IOException("UninstallCoreCleanupFailed");
        stage = "writers";
        EnsureWritersStopped();
        if (Exists(database)) EnsureServiceWritersStopped(database, settings, root);
        ValidateParent(parent, parentTicks, root);
        stage = "other-installation";
        DemandOnlyInstallation(root);
        stage = "files";
        files.DeletePlannedFiles();
        return 0;
      } catch (Exception error) {
        // No paths, plaintext, credentials or Core-controlled messages enter installer diagnostics.
        Console.Error.WriteLine("UNINSTALL-DATA stage=" + stage + " settingsReset=" + reset + " code=" + error.GetType().Name);
        if (reset) return 7;
        if (stage == "data-path") {
          if (error is IOException && ((error.HResult & 0xffff) == 32 || (error.HResult & 0xffff) == 33)) return 5;
          return 8;
        }
        return stage == "writers" ? 5 : stage == "other-installation" && error is InvalidOperationException &&
          error.Message == "UninstallOtherInstallationPresent" ? 6 : 7;
      } finally {
        CoreClient.Shutdown();
        if (scratch != null) {
          try {
            RejectReparse(scratch);
            var engine = Path.Combine(scratch, "fast-engine");
            if (Directory.Exists(engine)) { RejectReparse(engine); Directory.Delete(engine, false); }
            Directory.Delete(scratch, false);
          } catch { /* Retain an unexpected or nonempty scratch directory instead of recursively deleting it. */ }
        }
      }
    }

    /// <summary>Verifies the initiating setup's user, lifetime and exact installed bytes before any data effect.</summary>
    private static void ValidateParent(Process parent, long ticks, string root) {
      if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != ticks) throw new InvalidDataException();
      using var identity = ProcessIdentity(parent);
      using var current = WindowsIdentity.GetCurrent();
      if (!identity.User.Equals(current.User) || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
        throw new UnauthorizedAccessException();
      var path = parent.MainModule.FileName;
      RejectReparse(path);
      using var actual = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
      using var expected = new FileStream(Path.Combine(root, "FastGoToSetup.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
      if (actual.Length != expected.Length || actual.Length > 64 * 1024 * 1024) throw new InvalidDataException();
      var left = new byte[65536]; var right = new byte[65536];
      int count;
      while ((count = actual.Read(left, 0, left.Length)) != 0) {
        var offset = 0;
        while (offset < count) {
          var read = expected.Read(right, offset, count - offset);
          if (read == 0) throw new EndOfStreamException();
          offset += read;
        }
        for (var i = 0; i < count; i++) if (left[i] != right[i]) throw new InvalidDataException();
      }
    }

    /// <summary>Refuses shared-data deletion while either installation scope still has another registered deployment.</summary>
    private static void DemandOnlyInstallation(string root) {
      foreach (var candidate in new[] { InstallationScope.CurrentUserRoot, InstallationScope.LegacyCurrentUserRoot, InstallationScope.SystemCurrentUserRoot,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FastGoTo") })
        if (!SamePath(root, candidate) && Exists(Path.Combine(candidate, "FastGoTo.install.json")))
          throw new InvalidOperationException("UninstallOtherInstallationPresent");
      foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        foreach (var suffix in new[] { "", ".CurrentUser" }) {
          using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\FastGoTo" + suffix);
          var path = key?.GetValue("InstallLocation") as string;
          if (!string.IsNullOrWhiteSpace(path) && !SamePath(path, root) && Exists(path))
            throw new InvalidOperationException("UninstallOtherInstallationPresent");
        }
    }

    /// <summary>Excludes every deployment's Host and helper without classifying unrelated interpreters as FastGoTo services.</summary>
    private static void EnsureWritersStopped() {
      var self = Process.GetCurrentProcess().Id;
      using var current = WindowsIdentity.GetCurrent();
      foreach (var name in new[] { "FastGoTo", "fast", "FastGoToCore", "FastCore", "fastHelper" })
        foreach (var process in Process.GetProcessesByName(name)) using (process) {
          if (process.Id == self) continue;
          try {
            using var identity = ProcessIdentity(process);
            if (identity.User.Equals(current.User)) throw new IOException("UninstallSharedDataWriterRunning");
          } catch (Win32Exception error) when (error.NativeErrorCode == 87 || error.NativeErrorCode == 1168) { }
        }
    }

    /// <summary>Checks bounded remembered runtime identities and configured entry scripts without mutating service state.</summary>
    private static void EnsureServiceWritersStopped(string database, SettingsModel settings, string root) {
      var options = new SQLiteConnectionStringBuilder { DataSource = database, ReadOnly = true, FailIfMissing = true, Pooling = false };
      using (var db = new SQLiteConnection(options.ToString())) {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT name,typeof(value),length(CAST(value AS BLOB)),value FROM store_strings " +
          "WHERE name IN ('__fastJsPidIdentity','__fastPyPidIdentity') LIMIT 3";
        using var reader = command.ExecuteReader();
        var count = 0;
        while (reader.Read()) {
          if (++count > 2 || reader.IsDBNull(2) || reader.GetInt64(2) > 32768 ||
            reader.GetString(1) != "text" && reader.GetString(1) != "blob") throw new InvalidDataException();
          var value = reader[3] is byte[] bytes ? new UTF8Encoding(false, true).GetString(bytes) : reader.GetString(3);
          DemandRememberedServiceStopped(value, reader.GetString(0) == "__fastPyPidIdentity");
        }
      }
      if (settings == null) return;
      var nodeEntries = new[] { settings.Project.Nodejs, Path.Combine(DataRoot, "fastjs"), Path.Combine(root, "fastjs") }
        .Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => Path.Combine(value, "fast.js")).ToArray();
      var pythonEntry = string.IsNullOrWhiteSpace(settings.Project.Python) ? null : Path.Combine(settings.Project.Python, "fast.py");
      using var current = WindowsIdentity.GetCurrent();
      foreach (var name in new[] { "node", "python", "pythonw" })
        foreach (var process in Process.GetProcessesByName(name)) using (process) {
          string entry;
          try {
            using var owner = ProcessIdentity(process);
            if (!owner.User.Equals(current.User)) continue;
            entry = name == "node" ? NodeProcessIdentity.RetirementEntryScript(process) : NodeProcessIdentity.PythonEntryScript(process);
          } catch { continue; } // Unrelated code/eval/browser interpreters are outside FastGoTo's service identity protocol.
          if (name == "node" ? nodeEntries.Any(value => SamePath(value, entry)) : pythonEntry != null && SamePath(pythonEntry, entry))
            throw new IOException("UninstallSharedDataWriterRunning");
        }
    }

    /// <summary>Rejects a live exact remembered process, or ambiguous ownership of that same PID and creation time.</summary>
    private static void DemandRememberedServiceStopped(string value, bool python) {
      var identity = value.Split('|');
      if ((identity.Length != 2 && identity.Length != 4) || !int.TryParse(identity[0], out var pid) || pid <= 0 ||
        !long.TryParse(identity[1], out var ticks) || ticks <= 0) throw new InvalidDataException();
      Process process;
      try { process = Process.GetProcessById(pid); }
      catch (ArgumentException) { return; }
      using (process) {
        if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != ticks) return;
        using var owner = ProcessIdentity(process);
        using var current = WindowsIdentity.GetCurrent();
        if (!owner.User.Equals(current.User)) throw new InvalidDataException();
        var executable = NodeProcessIdentity.ExecutablePath(process);
        var entry = python ? NodeProcessIdentity.PythonEntryScript(process) : NodeProcessIdentity.RetirementEntryScript(process);
        if (identity.Length != 4 || !SamePath(identity[2], executable) || !SamePath(identity[3], entry))
          throw new InvalidDataException("UninstallServiceIdentityAmbiguous");
        throw new IOException("UninstallSharedDataWriterRunning");
      }
    }

    /// <summary>Rejects existing redirected SQLite sidecars while leaving their creation, sharing and deletion to SQLite.</summary>
    private static void ValidateSidecars(string database) {
      foreach (var suffix in new[] { "-wal", "-shm", "-journal" }) {
        var path = database + suffix;
        if (!Exists(path)) continue;
        RejectReparse(path);
        InstallationScope.CurrentUser.ValidateFile(path);
        using var handle = OpenFile(path, 0, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        StableFiles.ValidateHandle(handle, path, false);
      }
      // The shared lease coordinates normal Hosts/services; arbitrary malicious same-user SQLite writers are not isolated.
    }

    /// <summary>Reads a process user's token with query-only rights; an uninspectable potential writer fails closed.</summary>
    private static WindowsIdentity ProcessIdentity(Process process) {
      var handle = OpenProcess(0x1000, false, process.Id);
      if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
      try {
        if (!OpenProcessToken(handle, 8, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return new WindowsIdentity(token); }
        finally { CloseHandle(token); }
      } finally { CloseHandle(handle); }
    }

    /// <summary>Preserves user-selected project, note and backup locations even when they overlap a default data directory.</summary>
    private static List<string> RetainedDirectories(SettingsModel settings, string database) {
      var project = settings?.Project;
      var paths = new[] { project?.Nodejs, project?.Python, project?.Note, project?.Bat, project?.HexoNote,
        settings?.EditerPath, Path.Combine(DataRoot, "fastjs") }.Where(value => !string.IsNullOrWhiteSpace(value)).ToList();
      if (Exists(database)) {
        var options = new SQLiteConnectionStringBuilder { DataSource = database, ReadOnly = true, FailIfMissing = true, Pooling = false };
        using var db = new SQLiteConnection(options.ToString()); db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='config_backup_state'";
        if (Convert.ToInt64(command.ExecuteScalar()) != 0) {
          command.CommandText = "SELECT directory FROM config_backup_state LIMIT 2";
          using var reader = command.ExecuteReader();
          if (reader.Read() && !reader.IsDBNull(0) && !string.IsNullOrWhiteSpace(reader.GetString(0))) paths.Add(reader.GetString(0));
          if (reader.Read()) throw new InvalidDataException("UninstallBackupStateInvalid");
        }
      }
      return paths.Select(Path.GetFullPath).ToList();
    }

    /// <summary>Compares local paths using Windows directory-boundary semantics.</summary>
    private static bool SamePath(string left, string right) {
      return string.Equals(Path.GetFullPath(left).TrimEnd('\\'), Path.GetFullPath(right).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Recognizes containment in either direction so cleanup never traverses a selected content root.</summary>
    private static bool Overlaps(string left, string right) {
      return SamePath(left, right) || Path.GetFullPath(left).StartsWith(Path.GetFullPath(right).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFullPath(right).StartsWith(Path.GetFullPath(left).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Distinguishes absence from access failures and includes dangling filesystem links.</summary>
    private static bool Exists(string path) {
      try { File.GetAttributes(path); return true; }
      catch (FileNotFoundException) { return false; }
      catch (DirectoryNotFoundException) { return false; }
    }

    /// <summary>Rejects every redirected existing component before opening a fixed local data path.</summary>
    private static void RejectReparse(string path) {
      for (var item = new DirectoryInfo(Path.GetFullPath(path)); item != null; item = item.Parent)
        if (Exists(item.FullName) && (File.GetAttributes(item.FullName) & FileAttributes.ReparsePoint) != 0)
          throw new InvalidDataException("UninstallRedirectedDataPath");
    }

    /// <summary>Retains plain directory/file objects and deletes only preflighted files by their exact Windows handles.</summary>
    private sealed class StableFiles : IDisposable {
      internal FileStream Lease;
      private readonly Dictionary<string, SafeFileHandle> directories = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
      private readonly List<SafeFileHandle> guards = new List<SafeFileHandle>();
      private readonly Dictionary<string, SafeFileHandle> files = new Dictionary<string, SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
      private readonly HashSet<string> plannedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

      /// <summary>Locks ancestors first, preventing rename or junction replacement throughout the operation.</summary>
      internal void LockDirectory(string path, bool strict = true) {
        path = Path.GetFullPath(path);
        if (directories.ContainsKey(path)) return;
        var parent = Directory.GetParent(path);
        if (parent != null) LockDirectory(parent.FullName);
        var handle = OpenFile(path, 0, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try {
          if (handle.IsInvalid) throw new InvalidDataException("UninstallDataObjectInvalid",
            new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
          ValidateHandle(handle, path, true);
          if (strict && (SamePath(DataRoot, path) || path.StartsWith(DataRoot + "\\", StringComparison.OrdinalIgnoreCase)))
            InstallationScope.CurrentUser.ValidateDirectory(path);
          directories.Add(path, handle);
        } catch (Exception error) {
          handle.Dispose();
          InstallationPathIssue.AtDirectory(error, path);
          throw;
        }
      }

      /// <summary>Retains the existing database object without creating sidecars or restricting SQLite's sidecar lifecycle.</summary>
      internal void GuardDatabase(string path) {
        LockDirectory(Path.GetDirectoryName(path));
        var handle = OpenFile(path, 0, 3, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        try {
          ValidateHandle(handle, path, false);
          InstallationScope.CurrentUser.ValidateFile(path);
          guards.Add(handle);
        } catch { handle.Dispose(); throw; }
      }

      /// <summary>Preflights an allowlisted subtree without changing files, attributes or ACLs.</summary>
      internal void PlanDirectory(string path) {
        if (!Exists(path)) return;
        if (directories.Count + files.Count > 100000 || path.Length > 240) throw new InvalidDataException("UninstallDataLimit");
        LockDirectory(path);
        plannedDirectories.Add(Path.GetFullPath(path));
        foreach (var entry in Directory.GetFileSystemEntries(path)) {
          var attributes = File.GetAttributes(entry);
          if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
          if ((attributes & FileAttributes.Directory) != 0) PlanDirectory(entry);
          else PlanFile(entry);
        }
      }

      /// <summary>Reserves deletion of one plain file while excluding concurrent writers and pathname replacement.</summary>
      internal void PlanFile(string path) {
        if (!Exists(path)) return;
        if (files.Count >= 100000 || path.Length > 240) throw new InvalidDataException("UninstallDataLimit");
        LockDirectory(Path.GetDirectoryName(path));
        var handle = OpenFile(path, 0x00010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        try {
          ValidateHandle(handle, path, false);
          InstallationScope.CurrentUser.ValidateFile(path);
          if ((File.GetAttributes(path) & FileAttributes.ReadOnly) != 0) throw new IOException("UninstallReadOnlyData");
          files.Add(path, handle);
        } catch { handle.Dispose(); throw; }
      }

      /// <summary>Deletes only retained file objects and reports newly appearing data instead of chasing it.</summary>
      internal void DeletePlannedFiles() {
        var names = files.Keys.ToArray();
        foreach (var handle in files.Values) {
          var information = new Disposition { Delete = 1 };
          if (!SetFileInformationByHandle(handle, 4, ref information, 1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        foreach (var handle in files.Values) handle.Dispose();
        files.Clear();
        foreach (var path in names) if (Exists(path)) throw new IOException("UninstallConcurrentDataChange");
        foreach (var path in plannedDirectories)
          foreach (var entry in Directory.GetFileSystemEntries(path))
            if (!plannedDirectories.Contains(entry)) throw new IOException("UninstallConcurrentDataChange");
        // Empty directory skeletons remain; deleting paths after releasing their handles would reopen a rename race.
      }

      /// <summary>Validates the actual opened object, rejecting reparse points, hardlinks and aliased paths.</summary>
      internal static void ValidateHandle(SafeFileHandle handle, string expected, bool directory) {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
          (info.Attributes & 0x400) != 0 || ((info.Attributes & 0x10) != 0) != directory || !directory && info.Links != 1)
          throw new InvalidDataException("UninstallDataObjectInvalid");
        var name = new StringBuilder(32768);
        var length = GetFinalPathNameByHandle(handle, name, (uint)name.Capacity, 0);
        if (length == 0 || length >= name.Capacity || !name.ToString().StartsWith(@"\\?\", StringComparison.Ordinal) ||
          !SamePath(name.ToString().Substring(4), expected)) throw new InvalidDataException("UninstallDataObjectChanged");
      }

      /// <summary>Releases all retained files and ancestors, including after a partially failed cleanup.</summary>
      public void Dispose() {
        Lease?.Dispose();
        foreach (var handle in files.Values) handle.Dispose();
        foreach (var handle in guards) handle.Dispose();
        foreach (var handle in directories.Values.Reverse()) handle.Dispose();
      }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation {
      internal uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
      internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Disposition { internal byte Delete; }

    /// <summary>Opens a Windows object without following a final reparse point.</summary>
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    /// <summary>Reads the opened object's type and hardlink count.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
    /// <summary>Resolves the opened object's exact local path.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
    /// <summary>Marks only the retained file object for deletion.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref Disposition information, uint size);
    /// <summary>Reads a potential writer's process identity without memory access.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    /// <summary>Reads only token identity information.</summary>
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    /// <summary>Closes a process or token query handle.</summary>
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
  }
}
