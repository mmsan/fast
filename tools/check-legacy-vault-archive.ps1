$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
& (Join-Path $repo '..\fast-core\tests\host\tools\Assert-CoreTestAccess.ps1')
$sqlite = Join-Path $repo 'fast\bin\x64\Debug\System.Data.SQLite.dll'
$source = [IO.File]::ReadAllText((Join-Path $repo 'fast\common\CredentialVault.cs'))
$start = $source.IndexOf('    private static bool SameBytes(')
$end = $source.IndexOf('    private static byte[] Meta(', $start)
if ($start -lt 0 -or $end -le $start) { throw 'Vault methods not found.' }
$methods = $source.Substring($start, $end - $start)
$null = [Reflection.Assembly]::LoadFrom($sqlite)
$harness = @'
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Data.SQLite;
public static class VaultArchiveCheck {
  private static class SqliteStore { public static string DatabasePath; }
  private sealed class VaultMaintenanceException : Exception { }
  private static IDisposable ReadExistingState(SQLiteConnection db, SQLiteTransaction transaction) { throw new InvalidOperationException("modern vault must not be replaced"); }
  METHODS
  private static void Sql(string sql) {
    using (var db = Open()) using (var c = db.CreateCommand()) { c.CommandText = sql; c.ExecuteNonQuery(); }
  }
  private static string Scalar(string sql) {
    using (var db = Open()) using (var c = db.CreateCommand()) { c.CommandText = sql; return Convert.ToString(c.ExecuteScalar()); }
  }
  private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
  private static void Legacy() {
    Sql("CREATE TABLE credentials(app_id TEXT,id TEXT,description TEXT,secret BLOB,created_at INTEGER,updated_at INTEGER,extra BLOB);" +
      "CREATE TABLE credential_meta(name TEXT PRIMARY KEY,value BLOB NOT NULL);" +
      "INSERT INTO credentials VALUES('app','id','description',x'0001FF80',11,22,x'AA00');" +
      "INSERT INTO credential_meta VALUES('domain_format',x'01'),('master_key_dpapi',x'00FF'),('recovery_salt',x'010002'),('recovery_master',x'ABCD');");
  }
  private static string Snapshot(string credentials, string meta) {
    return Scalar("SELECT group_concat(quote(app_id)||'|'||quote(id)||'|'||quote(description)||'|'||hex(secret)||'|'||created_at||'|'||updated_at||'|'||hex(extra),'#') FROM " + credentials) +
      ";" + Scalar("SELECT group_concat(name||'='||hex(value),'#') FROM (SELECT name,value FROM " + meta + " ORDER BY name)");
  }
  public static void Run(string root) {
    SqliteStore.DatabasePath = Path.Combine(root, "archive.sqlite");
    Legacy(); var before = Snapshot("credentials", "credential_meta");
    Check(EnsureSchema(), "legacy archive not reported");
    Check(before == Snapshot("credentials_legacy_archive", "credential_meta_legacy_archive"), "legacy data changed");
    Check(Scalar("SELECT COUNT(*) FROM credentials") == "0" && Scalar("SELECT hex(value) FROM credential_meta WHERE name='domain_format'") == "02", "new vault invalid");
    try { EnsureSchema(); throw new Exception("modern validation was bypassed"); } catch (InvalidOperationException) { }
    Check(before == Snapshot("credentials_legacy_archive", "credential_meta_legacy_archive"), "repeat altered archive");
    Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'credential*_legacy_archive*'") == "2", "duplicate archive");
    SqliteStore.DatabasePath = Path.Combine(root, "collision.sqlite");
    Legacy(); before = Snapshot("credentials", "credential_meta"); Sql("CREATE TABLE credentials_legacy_archive(marker TEXT); INSERT INTO credentials_legacy_archive VALUES('existing');");
    try { EnsureSchema(); throw new Exception("collision accepted"); } catch (VaultMaintenanceException) { }
    Check(before == Snapshot("credentials", "credential_meta") && Scalar("SELECT marker FROM credentials_legacy_archive") == "existing", "collision changed data");
    Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='credential_meta_legacy_archive'") == "0", "collision left partial archive");
    SqliteStore.DatabasePath = Path.Combine(root, "missing.sqlite");
    Legacy(); Sql("DELETE FROM credential_meta WHERE name='domain_format'; INSERT INTO credential_meta VALUES('modern_unknown',x'0200');"); before = Snapshot("credentials", "credential_meta");
    try { EnsureSchema(); throw new Exception("missing modern format accepted"); } catch (VaultMaintenanceException) { }
    Check(before == Snapshot("credentials", "credential_meta"), "missing format changed data");
    Check(Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name GLOB 'credential*_legacy_archive*'") == "0", "missing format archived data");
    SQLiteConnection.ClearAllPools();
  }
}
'@
$scratch = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) ('FastGoTo\Tests\vault-archive-' + [Guid]::NewGuid().ToString('N'))
try {
  [IO.Directory]::CreateDirectory($scratch) | Out-Null
  Add-Type -TypeDefinition $harness.Replace('  METHODS', $methods) -ReferencedAssemblies @('System', 'System.Core', 'System.Data', $sqlite)
  [VaultArchiveCheck]::Run($scratch)
  Write-Host 'Legacy vault archive checks passed.'
} finally {
  [System.Data.SQLite.SQLiteConnection]::ClearAllPools()
  if ([IO.Directory]::Exists($scratch)) { [IO.Directory]::Delete($scratch, $true) }
}
