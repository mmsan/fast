using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using FastBroker;
using Microsoft.Win32.SafeHandles;

namespace FastInstaller
{
    public sealed partial class JapaneseSearchPackage
    {
        private static readonly string[] LocaleHintTokens = { "system", "en", "zh-CN", "zh-TW", "es", "ja", "de", "fr" };

        /// <summary>Reads only a bounded advisory locale token before installer elevation; invalid or unavailable hints are ignored.</summary>
        public static string ReadLocaleHint()
        {
            try
            {
                using (var owner = new JapaneseSearchPackage(LocaleHintRoot()))
                using (var input = owner.OpenFile(Path.Combine(owner.Root, "search-locale.txt")))
                {
                    InstallationScope.CurrentUser.ValidateDirectory(owner.Root);
                    var token = Encoding.ASCII.GetString(ReadBounded(input, 6));
                    return Array.IndexOf(LocaleHintTokens, token) >= 0 ? token : null;
                }
            }
            catch (Exception error) when (Expected(error) || error is System.ComponentModel.Win32Exception) { return null; }
        }

        /// <summary>Atomically replaces one fixed non-sensitive hint without opening settings, authorization or a caller-supplied path.</summary>
        public static void WriteLocaleHint(string rawLocale)
        {
            var token = string.IsNullOrWhiteSpace(rawLocale) ? "system" : rawLocale;
            if (Array.IndexOf(LocaleHintTokens, token) < 0) throw Failure("locale-hint");
            var directory = LocaleHintRoot();
            using (var owner = new JapaneseSearchPackage(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)))
            {
                var parent = Path.GetDirectoryName(directory);
                InstallationScope.CurrentUser.CreateDirectory(parent, false);
                owner.LockDirectory(parent);
                InstallationScope.CurrentUser.CreateDirectory(directory, false);
                owner.LockDirectory(directory);
                InstallationScope.CurrentUser.ValidateDirectory(directory);
                var destination = Path.Combine(directory, "search-locale.txt");
                var pending = destination + ".new";
                if (LocaleHintFileExists(pending)) owner.DeleteFile(pending);
                var bytes = Encoding.ASCII.GetBytes(token);
                using (var input = new MemoryStream(bytes, false)) owner.WriteNew(pending, input, bytes.Length, CancellationToken.None);
                using (var output = owner.OpenFile(pending, 0x80010000, 3, 1))
                using (var previous = LocaleHintFileExists(destination) ? owner.OpenFile(destination, 0x80000000, 3, 5) : null)
                {
                    var renamed = false;
                    try
                    {
                        RenameLocaleHint(output.SafeFileHandle, destination);
                        renamed = true;
                        ValidateHandle(output.SafeFileHandle, destination, false);
                    }
                    finally
                    {
                        if (!renamed)
                        {
                            var delete = 1;
                            SetFileInformationByHandle(output.SafeFileHandle, 4, ref delete, 4);
                        }
                    }
                }
            }
        }

        /// <summary>Uses one private per-user directory independent of the protected settings and installation roots.</summary>
        private static string LocaleHintRoot()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FastGoTo", "InstallPreferences");
        }

        /// <summary>Detects existing hint entries including dangling redirects, leaving no-follow validation to the retained open.</summary>
        private static bool LocaleHintFileExists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        /// <summary>Atomically replaces the fixed hint using FileRenameInfoEx while retaining validated ancestor and previous-file handles.</summary>
        private static void RenameLocaleHint(SafeFileHandle handle, string destination)
        {
            var name = Encoding.Unicode.GetBytes(destination);
            var lengthOffset = IntPtr.Size == 8 ? 16 : 8;
            var nameOffset = lengthOffset + 4;
            var bytes = new byte[nameOffset + name.Length + 2];
            bytes[0] = 0x1 | 0x2; // REPLACE_IF_EXISTS | POSIX_SEMANTICS permits replacing the retained previous file.
            Buffer.BlockCopy(BitConverter.GetBytes(name.Length), 0, bytes, lengthOffset, 4);
            Buffer.BlockCopy(name, 0, bytes, nameOffset, name.Length);
            var buffer = Marshal.AllocHGlobal(bytes.Length);
            try
            {
                Marshal.Copy(bytes, 0, buffer, bytes.Length);
                if (!SetLocaleHintInformation(handle, 22, buffer, (uint)bytes.Length)) throw Failure("locale-hint");
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        private static extern bool SetLocaleHintInformation(SafeFileHandle handle, int informationClass, IntPtr information, uint size);
    }
}
