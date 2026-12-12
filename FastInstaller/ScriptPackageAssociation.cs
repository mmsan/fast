using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using FastBroker;

namespace FastInstaller
{
    /// <summary>Advertises a package-preview handler while leaving the Windows user's default choice intact.</summary>
    internal static class ScriptPackageAssociation
    {
        internal const string ProgId = "FastGoTo.ScriptPackage";
        private const string ClassesPath = @"SOFTWARE\Classes";
        private const string CapabilitiesPath = @"SOFTWARE\FastGoTo\Capabilities";
        private const string RegisteredApplicationsPath = @"SOFTWARE\RegisteredApplications";
        private const string OwnerValue = "FastGoToInstallRoot";
        private const string PackageTypeName = "FastGoTo Script Package";
        private const string ApplicationDescription = "Preview FastGoTo script packages";
        private const string ApplicationName = "FastGoTo";
        private const string LegacyUserApplicationName = "FastGoTo (current user)";

        /// <summary>Builds the one-file command; both executable and file argument stay quoted.</summary>
        internal static string BuildOpenCommand(string root)
        {
            var executable = Path.Combine(Path.GetFullPath(root), "FastGoTo.exe");
            if (executable.IndexOf('"') >= 0 || executable.IndexOf('\r') >= 0 || executable.IndexOf('\n') >= 0)
                throw new InvalidDataException("Invalid package handler executable path.");
            return "\"" + executable + "\" --install-script-package \"%1\"";
        }

        /// <summary>Registers scope-owned metadata without changing .fast's default value or Windows user choices.</summary>
        internal static void Register(string root)
        {
            var installation = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            var currentUser = InstallationScope.FromRoot(installation).IsCurrentUser;
            var progId = currentUser ? "FastGoTo.User.ScriptPackage" : ProgId;
            var capabilitiesPath = currentUser ? @"SOFTWARE\FastGoTo\UserCapabilities" : CapabilitiesPath;
            var programPath = ClassesPath + "\\" + progId;
            var command = BuildOpenCommand(installation);
            var icon = "\"" + Path.Combine(installation, "FastGoTo.exe") + "\",0";
            using (var registry = RegistryKey.OpenBaseKey(currentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                // Check both private branches before modifying shared registration values.
                CheckOwnedBranch(registry, programPath, installation);
                CheckOwnedBranch(registry, capabilitiesPath, installation);
                using (var registered = registry.OpenSubKey(RegisteredApplicationsPath))
                {
                    var previous = registered?.GetValue(ApplicationName) as string;
                    if (previous != null && !string.Equals(previous, capabilitiesPath, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("A different FastGoTo application registration exists.");
                }
                using (var program = registry.CreateSubKey(programPath))
                {
                    program.SetValue(OwnerValue, installation, RegistryValueKind.String);
                    program.SetValue("", PackageTypeName, RegistryValueKind.String);
                    using (var key = program.CreateSubKey("DefaultIcon")) key.SetValue("", icon, RegistryValueKind.String);
                    using (var key = program.CreateSubKey(@"shell\open"))
                    {
                        key.SetValue("", ApplicationDescription, RegistryValueKind.String);
                        key.SetValue("MultiSelectModel", "Single", RegistryValueKind.String);
                    }
                    using (var key = program.CreateSubKey(@"shell\open\command")) key.SetValue("", command, RegistryValueKind.String);
                }
                using (var openWith = registry.CreateSubKey(ClassesPath + @"\.fast\OpenWithProgids"))
                    openWith.SetValue(progId, "", RegistryValueKind.String);
                using (var capabilities = registry.CreateSubKey(capabilitiesPath))
                {
                    capabilities.SetValue(OwnerValue, installation, RegistryValueKind.String);
                    capabilities.SetValue("ApplicationName", ApplicationName, RegistryValueKind.String);
                    capabilities.SetValue("ApplicationDescription", ApplicationDescription, RegistryValueKind.String);
                    capabilities.SetValue("ApplicationIcon", icon, RegistryValueKind.String);
                    using (var types = capabilities.CreateSubKey("FileAssociations"))
                        types.SetValue(".fast", progId, RegistryValueKind.String);
                }
                using (var registered = registry.CreateSubKey(RegisteredApplicationsPath))
                    registered.SetValue(ApplicationName, capabilitiesPath, RegistryValueKind.String);
                if (currentUser)
                    RemoveMatchingValue(registry, RegisteredApplicationsPath, LegacyUserApplicationName, capabilitiesPath, false);
            }
            NotifyShell();
        }

        /// <summary>Removes matching installer-owned values only; unrelated values, keys and user defaults survive.</summary>
        internal static void Unregister(string root)
        {
            var installation = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            var currentUser = InstallationScope.FromRoot(installation).IsCurrentUser;
            var progId = currentUser ? "FastGoTo.User.ScriptPackage" : ProgId;
            var capabilitiesPath = currentUser ? @"SOFTWARE\FastGoTo\UserCapabilities" : CapabilitiesPath;
            var programPath = ClassesPath + "\\" + progId;
            var command = BuildOpenCommand(installation);
            var icon = "\"" + Path.Combine(installation, "FastGoTo.exe") + "\",0";
            using (var registry = RegistryKey.OpenBaseKey(currentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64))
            {
                if (Matches(registry, programPath, OwnerValue, installation) &&
                    Matches(registry, programPath + @"\shell\open\command", "", command))
                {
                    RemoveMatchingValue(registry, ClassesPath + @"\.fast\OpenWithProgids", progId, "");
                    RemoveMatchingValue(registry, programPath + @"\shell\open\command", "", command);
                    RemoveMatchingValue(registry, programPath + @"\shell\open", "MultiSelectModel", "Single");
                    RemoveMatchingValue(registry, programPath + @"\shell\open", "", ApplicationDescription);
                    RemoveMatchingValue(registry, programPath + @"\DefaultIcon", "", icon);
                    RemoveMatchingValue(registry, programPath, "", PackageTypeName);
                    RemoveMatchingValue(registry, programPath, OwnerValue, installation);
                    RemoveEmptyKey(registry, programPath + @"\shell\open");
                    RemoveEmptyKey(registry, programPath + @"\shell");
                    RemoveEmptyKey(registry, programPath);
                }
                if (Matches(registry, capabilitiesPath, OwnerValue, installation))
                {
                    RemoveMatchingValue(registry, RegisteredApplicationsPath, ApplicationName, capabilitiesPath, false);
                    if (currentUser)
                    {
                        RemoveMatchingValue(registry, RegisteredApplicationsPath, LegacyUserApplicationName, capabilitiesPath, false);
                        RemoveMatchingValue(registry, capabilitiesPath, "ApplicationName", LegacyUserApplicationName);
                    }
                    RemoveMatchingValue(registry, capabilitiesPath + @"\FileAssociations", ".fast", progId);
                    RemoveMatchingValue(registry, capabilitiesPath, "ApplicationName", ApplicationName);
                    RemoveMatchingValue(registry, capabilitiesPath, "ApplicationDescription", ApplicationDescription);
                    RemoveMatchingValue(registry, capabilitiesPath, "ApplicationIcon", icon);
                    RemoveMatchingValue(registry, capabilitiesPath, OwnerValue, installation);
                    RemoveEmptyKey(registry, capabilitiesPath);
                }
                // Do not remove the shared .fast extension key or Windows user choices.
            }
            NotifyShell();
        }

        private static void CheckOwnedBranch(RegistryKey machine, string path, string installation)
        {
            using (var key = machine.OpenSubKey(path))
                if (key != null && (key.ValueCount != 0 || key.SubKeyCount != 0) &&
                    !string.Equals(key.GetValue(OwnerValue) as string, installation, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("A different package association registration exists.");
        }

        private static bool Matches(RegistryKey machine, string path, string name, string expected)
        {
            using (var key = machine.OpenSubKey(path))
                return key != null && string.Equals(key.GetValue(name) as string, expected, StringComparison.Ordinal);
        }

        private static void RemoveMatchingValue(RegistryKey machine, string path, string name, string expected, bool removeEmpty = true)
        {
            using (var key = machine.OpenSubKey(path, true))
                if (key != null && string.Equals(key.GetValue(name) as string, expected, StringComparison.Ordinal))
                    key.DeleteValue(name, false);
            if (removeEmpty) RemoveEmptyKey(machine, path);
        }

        private static void RemoveEmptyKey(RegistryKey machine, string path)
        {
            using (var key = machine.OpenSubKey(path))
                if (key == null || key.ValueCount != 0 || key.SubKeyCount != 0) return;
            // DeleteSubKey refuses a nonempty child; no recursive deletion touches other registrations.
            machine.DeleteSubKey(path, false);
        }

        private static void NotifyShell() { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); }

        [DllImport("shell32.dll")]
        private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr first, IntPtr second);
    }
}
