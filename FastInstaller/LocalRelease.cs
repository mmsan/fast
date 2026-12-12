using System;
using System.IO;
using System.Text;
using FastBroker;
using static FastInstaller.InstallerText;

namespace FastInstaller
{
    /// <summary>Opens a complete local transport package using only the installer's trusted signing key.</summary>
    internal sealed class LocalRelease
    {
        internal string Root { get; }
        internal ReleaseDownload Release { get; }

        /// <summary>Retains the authenticated metadata and its independent local object directory.</summary>
        private LocalRelease(string root, ReleaseDownload release)
        {
            Root = root;
            Release = release;
        }

        /// <summary>Authenticates bounded metadata and requires every signed transport object before installation.</summary>
        internal static LocalRelease Open(string directory, string publicKey)
        {
            if (string.IsNullOrWhiteSpace(directory) || directory.Length < 3 ||
                !char.IsLetter(directory[0]) || directory[1] != ':' ||
                (directory[2] != Path.DirectorySeparatorChar && directory[2] != Path.AltDirectorySeparatorChar))
                throw new InvalidDataException(T("安装目录必须是本地绝对路径."));
            string root;
            try
            {
                root = Path.GetFullPath(directory);
                if (root.Length > Path.GetPathRoot(root).Length)
                    root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                InstallerEngine.CheckPlainAncestors(root);
                if (new DriveInfo(Path.GetPathRoot(root)).DriveType == DriveType.Network ||
                    (File.GetAttributes(root) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录."));
            }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException ||
                error is IOException && !(error is InvalidDataException) || error is UnauthorizedAccessException)
            {
                throw new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录."), error);
            }
            var machineRoot = Path.GetFullPath(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FastGoTo"));
            if (Overlaps(root, InstallationScope.CurrentUserRoot) || Overlaps(root, InstallationScope.LegacyCurrentUserRoot) ||
                Overlaps(root, InstallationScope.SystemCurrentUserRoot) ||
                Overlaps(root, machineRoot))
                throw new InvalidDataException(T("安装目录无效. 请使用已有父目录下的独立目录."));

            var bytes = ReadMetadata(Path.Combine(root, "manifest.json"), InstallManifest.MaximumBytes);
            var signature = Encoding.ASCII.GetString(ReadMetadata(Path.Combine(root, "manifest.sig"), 2048));
            var manifest = InstallManifest.Verify(bytes, signature, publicKey);
            foreach (var file in manifest.DownloadFiles)
                using (var stream = OpenObject(Path.Combine(root, file.Asset)))
                    if (stream.Length != file.Size)
                        throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", file.Path));
            if (manifest.JapaneseSearch != null)
                using (var stream = OpenObject(Path.Combine(root, manifest.JapaneseSearch.Archive.Asset)))
                    if (stream.Length != manifest.JapaneseSearch.Archive.Size)
                        throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", manifest.JapaneseSearch.Archive.Path));
            return new LocalRelease(root, new ReleaseDownload { Manifest = manifest, Bytes = bytes, Signature = signature });
        }

        /// <summary>Compares canonical directory boundaries without confusing sibling name prefixes.</summary>
        private static bool Overlaps(string first, string second)
        {
            first = first.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            second = second.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return first.Equals(second, StringComparison.OrdinalIgnoreCase) ||
                first.StartsWith(second + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                second.StartsWith(first + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Reads the exact bounded metadata bytes while preventing writes or replacement of the file.</summary>
        internal static byte[] ReadMetadata(string path, int maximum)
        {
            using (var stream = OpenObject(path))
            {
                if (stream.Length == 0 || stream.Length > maximum)
                    throw new InvalidDataException(T("安装清单或签名大小无效."));
                var bytes = new byte[(int)stream.Length];
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var count = stream.Read(bytes, offset, bytes.Length - offset);
                    if (count == 0) throw new InvalidDataException(T("不支持的安装清单."));
                    offset += count;
                }
                return bytes;
            }
        }

        /// <summary>Rejects redirected paths and directories before opening a read-locked regular transport file.</summary>
        private static FileStream OpenObject(string path)
        {
            InstallerEngine.CheckPlainAncestors(path);
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", Path.GetFileName(path)));
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception error) when (error is IOException && !(error is InvalidDataException) ||
                error is UnauthorizedAccessException)
            {
                throw new InvalidDataException(T("待更新文件缺失或已损坏: {0}", Path.GetFileName(path)), error);
            }
        }
    }
}
