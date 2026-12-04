using System;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Windows.Forms;
using Newtonsoft.Json.Linq;

namespace fast {
  /// <summary>Copies one immutable public CA file from fixed owner-protected persistent storage.</summary>
  internal static class ApiDeviceCertificateFiles {
    private static readonly object Gate = new object();
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
      "FastGoTo-PublicCertificates-" + WindowsIdentity.GetCurrent().User.Value);

    /// <summary>Returns the same public X.509 DER certificate for the CER and CRT filenames.</summary>
    internal static byte[] Content(byte[] der, string format) {
      Check(format == "crt" || format == "cer");
      Check(der != null && der.Length >= 64 && der.Length <= 65536);
      using (var certificate = new X509Certificate2(der)) {
        Check(!certificate.HasPrivateKey && certificate.RawData.SequenceEqual(der) &&
          certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow && certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
          certificate.Extensions.OfType<X509BasicConstraintsExtension>().Count(extension => extension.CertificateAuthority) == 1);
      }
      return (byte[])der.Clone();
    }

    /// <summary>Recognizes only the owner and Windows identities that already control local machine storage.</summary>
    private static bool Trusted(SecurityIdentifier identity, SecurityIdentifier user) {
      return user.Equals(identity) || identity.Value == "S-1-5-18" || identity.Value == "S-1-5-32-544" ||
        identity.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    }

    /// <summary>Rejects mutable ancestors while allowing shared storage to grant create-new-child rights.</summary>
    private static void ValidateAncestors(string path) {
      var user = WindowsIdentity.GetCurrent().User;
      const FileSystemRights replace = FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
      for (var parent = new DirectoryInfo(path); parent != null; parent = parent.Parent) {
        var security = parent.GetAccessControl();
        Check(Trusted((SecurityIdentifier)security.GetOwner(typeof(SecurityIdentifier)), user));
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
          Check(rule.AccessControlType != AccessControlType.Allow || (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0 ||
            (rule.FileSystemRights & replace) == 0 || Trusted((SecurityIdentifier)rule.IdentityReference, user));
      }
    }

    /// <summary>Requires protected current-owner storage and refuses unrelated writers without changing existing ACLs.</summary>
    private static void Owned(string path, bool directory) {
      var user = WindowsIdentity.GetCurrent().User;
      FileSystemSecurity security = directory ? (FileSystemSecurity)Directory.GetAccessControl(path) : File.GetAccessControl(path);
      Check(user.Equals(security.GetOwner(typeof(SecurityIdentifier))) && security.AreAccessRulesProtected);
      const FileSystemRights writes = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles |
        FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
      foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        Check(rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & writes) == 0 || user.Equals(rule.IdentityReference));
    }

    /// <summary>Creates only a fixed descendant while its validated parent pathname is pinned.</summary>
    private static void EnsureDirectory(string parent, string name) {
      using (var lease = new ConfigurationBackupFiles.DirectoryLease(parent)) {
        ValidateAncestors(parent);
        var path = lease.Child(name);
        if (!Directory.Exists(path)) {
          var user = WindowsIdentity.GetCurrent().User;
          var acl = new DirectorySecurity(); acl.SetOwner(user); acl.SetAccessRuleProtection(true, false);
          acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
          Directory.CreateDirectory(path, acl);
        }
        using (var child = new ConfigurationBackupFiles.DirectoryLease(path)) { Owned(path, true); ValidateAncestors(path); child.Revalidate(); }
        lease.Revalidate();
      }
    }

    /// <summary>Reuses only byte-identical safe files; never overwrites or deletes any existing source.</summary>
    internal static ConfigurationBackupFiles.FileLease Prepare(string root, byte[] der, string format) {
      var bytes = Content(der, format);
      var fingerprint = ConfigurationBackupFiles.Digest(der);
      using (var parent = new ConfigurationBackupFiles.DirectoryLease(root)) {
        ValidateAncestors(root); Owned(root, true); EnsureDirectory(root, fingerprint);
        using (var directory = new ConfigurationBackupFiles.DirectoryLease(parent.Child(fingerprint))) {
          Owned(directory.Path, true);
          var path = directory.Child("FastGoTo-CA." + format);
          if (!File.Exists(path)) {
            var user = WindowsIdentity.GetCurrent().User;
            var acl = new FileSecurity(); acl.SetOwner(user); acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            using (var stream = new FileStream(path, FileMode.CreateNew, FileSystemRights.ReadData | FileSystemRights.WriteData,
              FileShare.None, 4096, FileOptions.WriteThrough, acl)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
          }
          var file = new ConfigurationBackupFiles.FileLease(path);
          try {
            Owned(path, false); Check(file.Bytes.SequenceEqual(bytes)); file.Revalidate(); parent.Revalidate();
            return file;
          } catch { file.Dispose(); throw; }
        }
      }
    }

    /// <summary>Constructs an actual one-file Windows FileDrop object from the still-pinned immutable file.</summary>
    internal static DataObject FileDrop(ConfigurationBackupFiles.FileLease file, string format) {
      file.Directory.Revalidate(); ValidateAncestors(file.Directory.Path); file.Revalidate();
      Check(format == "crt" || format == "cer");
      var path = file.Directory.Child("FastGoTo-CA." + format);
      Check(File.Exists(path)); Owned(path, false);
      var data = new DataObject(); data.SetFileDropList(new StringCollection { path }); return data;
    }

    /// <summary>Writes FileDrop durably on the existing clipboard thread, retaining authority through the effect.</summary>
    internal static JObject Copy(byte[] der, string format, Action<Action> guardedEffect, Action clipboardEffectStarting) {
      lock (Gate) {
        ConfigurationBackupFiles.FileLease prepared = null;
        try {
          guardedEffect(() => {
            EnsureDirectory(Path.GetDirectoryName(Root), Path.GetFileName(Root));
            prepared = Prepare(Root, der, format);
          });
          var file = prepared;
          F.ClipThread(() => guardedEffect(() => {
            var data = FileDrop(file, format);
            ManualClipboard.MarkAutomaticWrite();
            try { clipboardEffectStarting(); Clipboard.SetDataObject(data, true); }
            finally { ManualClipboard.MarkAutomaticWrite(); }
            file.Revalidate();
          }));
          file.Revalidate();
          return new JObject { ["copied"] = true, ["fileName"] = "FastGoTo-CA." + format };
        } finally { prepared?.Dispose(); }
      }
    }

    /// <summary>Fails closed with a fixed error, without exposing certificate paths or content.</summary>
    private static void Check(bool value) {
      if (!value) throw new InvalidDataException("API_CERTIFICATE_FILE_UNAVAILABLE");
    }
  }
}