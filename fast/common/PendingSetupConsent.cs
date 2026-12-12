using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using FastBroker;
using FastInstaller;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace fast {
  /// <summary>Holds one authenticated installer decision per user and installation scope until its Host owns the database.</summary>
  internal static class PendingSetupConsent {
    private const string KeyPath = @"Software\FastGoTo\PendingSetupConsent";
    private const int MaxBytes = 4096;

    /// <summary>Gets a fixed per-scope slot. The protected value also binds the complete installed root and manifest.</summary>
    private static string Slot => InstallationScope.FromRoot(AppDomain.CurrentDomain.BaseDirectory).IsCurrentUser ? "User" : "Machine";

    /// <summary>Binds this DPAPI purpose to one canonical installation and exact signed manifest.</summary>
    private static byte[] Entropy(string manifestHash) {
      var root = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
      return Encoding.UTF8.GetBytes("FastGoTo.SetupConsent.v1\n" + root + "\n" + manifestHash);
    }

    /// <summary>Atomically stages the already validated decision without touching the shared data lease or database.</summary>
    internal static void Save(string manifestHash, string locale, string region, long acceptedAtUtc) {
      using var plain = new MemoryStream();
      using (var writer = new BinaryWriter(plain, Encoding.UTF8, true)) {
        writer.Write(acceptedAtUtc);
        writer.Write(locale);
        writer.Write(region ?? "");
      }
      var bytes = ProtectedData.Protect(plain.ToArray(), Entropy(manifestHash), DataProtectionScope.CurrentUser);
      WithWriter(() => {
        using var key = Registry.CurrentUser.CreateSubKey(KeyPath);
        key.SetValue(Slot, bytes, RegistryValueKind.Binary);
        key.Flush();
      });
    }

    /// <summary>Commits only an exact matching protected decision, retaining it if database persistence fails.</summary>
    internal static void Apply(InstalledPackageLease installed) {
      using var existing = Registry.CurrentUser.OpenSubKey(KeyPath);
      if (existing == null || ReadBounded(existing) == null) return;
      WithWriter(() => {
        using var key = Registry.CurrentUser.OpenSubKey(KeyPath, true);
        if (key == null) return;
        var bytes = ReadBounded(key);
        if (!TryRead(bytes, installed.ManifestSha256, installed.Legal, out var locale, out var region, out var acceptedAtUtc)) return;
        var status = LicenseRuntime.RecordFirstUseConsent(installed.Legal, locale, region, acceptedAtUtc, exactDecision: true);
        key.DeleteValue(Slot, false);
        AppUpdates.StartupDiagnostic("setup-consent", 0, status);
      });
    }

    /// <summary>Reads only a bounded binary value from the fixed per-user registry slot.</summary>
    private static byte[] ReadBounded(RegistryKey key) {
      var size = MaxBytes;
      var data = new byte[size];
      var result = RegQueryValueEx(key.Handle, Slot, IntPtr.Zero, out var type, data, ref size);
      if (result == 2 || result == 234) return null;
      if (result != 0) throw new System.ComponentModel.Win32Exception(result);
      if (type != (uint)RegistryValueKind.Binary) return null;
      Array.Resize(ref data, size);
      return data;
    }

    /// <summary>Rejects stale, malformed and foreign receipts before issuing any database operation.</summary>
    private static bool TryRead(byte[] bytes, string manifestHash, InstallLegal legal, out string locale, out string region, out long acceptedAtUtc) {
      locale = region = null;
      acceptedAtUtc = 0;
      if (bytes == null || bytes.Length == 0 || bytes.Length > MaxBytes) return false;
      try {
        var plain = ProtectedData.Unprotect(bytes, Entropy(manifestHash), DataProtectionScope.CurrentUser);
        using var stream = new MemoryStream(plain, false);
        using var reader = new BinaryReader(stream);
        acceptedAtUtc = reader.ReadInt64();
        locale = InstallerConsentPipe.ReadString(reader, 8);
        region = InstallerConsentPipe.ReadString(reader, 6);
        if (region == "") region = null;
        return stream.Position == stream.Length && acceptedAtUtc > 0 && acceptedAtUtc <= DateTimeOffset.MaxValue.ToUnixTimeSeconds() &&
          I18n.SupportedLocales.Contains(locale, StringComparer.Ordinal) && legal.GetDocuments(region, locale) != null;
      } catch (Exception error) when (error is CryptographicException || error is EndOfStreamException ||
          error is InvalidDataException || error is DecoderFallbackException) { return false; }
    }

    /// <summary>Serializes replacement with commit and removal across sessions of the same Windows user.</summary>
    private static void WithWriter(Action action) {
      using var identity = WindowsIdentity.GetCurrent();
      using var mutex = new Mutex(false, @"Global\FastGoTo.SetupConsent." + identity.User.Value);
      try {
        if (!mutex.WaitOne(TimeSpan.FromSeconds(5))) throw new IOException("SetupConsentBusy");
      } catch (AbandonedMutexException) { /* The prior owner released its registry operation atomically. */ }
      try { action(); } finally { mutex.ReleaseMutex(); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved, out uint type, byte[] data, ref int size);
  }
}
