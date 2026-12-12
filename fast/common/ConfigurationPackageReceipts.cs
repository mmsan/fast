using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace fast {
  internal static partial class ConfigurationRuntimeBridge {
    internal static void ProjectPackageReceipts(string root, string library, JArray records) {
      using (ScriptPackageHostBarrier.Read()) lock (Gate) {
        Require(Settings.NodeProjectRoots.Any(p => string.Equals(Path.GetFullPath(p).TrimEnd('\\', '/'), root, StringComparison.OrdinalIgnoreCase)) &&
          ScriptPackageService.LibraryId(root) == library, "IDENTITY_CONFLICT");
        using (var db = OpenExisting(false))
#pragma warning disable 618
        using (var tx = db.BeginTransaction(false)) {
#pragma warning restore 618
          foreach (JObject record in records) {
            var relative = (string)record["path"]; var file = ScriptPackageService.Resolve(root, relative, false);
            if (!File.Exists(file)) continue; // Retained arrival history never forces source recreation.
            var feature = ScriptFeatureMetadata.Read(root, library, file, relative.Split('/')[0]);
            if (feature.Error != null || feature.Id != (string)record["id"]) continue; // A replacement ID never inherits an old receipt.
            ScriptOriginMetadata.RecordPackageInstalled(db, tx, feature, (string)record["installationId"], (string)record["packageSha256"],
              DateTimeOffset.FromUnixTimeMilliseconds((long)record["installedAt"]));
          }
          tx.Commit();
        }
      }
    }
  }
}
