$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../fast/sys/AutoRun.cs'))
if ([regex]::Matches($source, 'Registry\.CurrentUser').Count -ne 2) { throw 'Update the registry test seam for the changed source.' }
# Compile the actual implementation against an in-memory registry; never access Windows startup entries.
$source = $source.Replace('Registry.CurrentUser', 'AutoRunTestRegistry.CurrentUser').
  Replace('internal static class AutoRun {', 'public static class AutoRun {').
  Replace('internal static void Set(', 'public static void Set(').
  Replace('Log.log.Info(', 'System.Diagnostics.Debug.WriteLine(')
Add-Type -TypeDefinition ($source + @'
namespace fast.sys {
  public sealed class AutoRunTestKey : System.IDisposable {
    public readonly System.Collections.Generic.Dictionary<string, object> Values =
      new System.Collections.Generic.Dictionary<string, object>(System.StringComparer.OrdinalIgnoreCase);
    public bool RejectWrite;
    /// <summary>Returns the isolated in-memory key.</summary>
    public AutoRunTestKey CreateSubKey(string path) {
      return this;
    }
    /// <summary>Returns the isolated in-memory key.</summary>
    public AutoRunTestKey OpenSubKey(string path, bool writable) {
      return this;
    }
    /// <summary>Reads a fixture value.</summary>
    public object GetValue(string name) {
      object value;
      return Values.TryGetValue(name, out value) ? value : null;
    }
    /// <summary>Simulates successful and denied startup writes.</summary>
    public void SetValue(string name, object value) {
      if (RejectWrite) throw new System.UnauthorizedAccessException();
      Values[name] = value;
    }
    /// <summary>Removes only the requested fixture value.</summary>
    public void DeleteValue(string name, bool throwOnMissing) {
      Values.Remove(name);
    }
    /// <summary>Keeps fixture values available for assertions.</summary>
    public void Dispose() {
    }
  }
  public static class AutoRunTestRegistry {
    public static readonly AutoRunTestKey CurrentUser = new AutoRunTestKey();
  }
}
'@)
$key = [fast.sys.AutoRunTestRegistry]::CurrentUser
$file = 'D:\FastGoTo\FastGoTo.exe'
$legacy = '"D:\FastGoTo\fast.exe" -autorun'
$current = '"D:\FastGoTo\FastGoTo.exe" -autorun'

# Same-directory upgrades migrate during both explicit enable and startup repair.
foreach ($preserve in @($false, $true)) {
  $key.Values.Clear()
  $key.Values['fast'] = $legacy
  [fast.sys.AutoRun]::Set($file, $true, $preserve)
  if ($key.GetValue('FastGoTo') -ne $current -or $key.Values.ContainsKey('fast')) { throw 'Legacy enable migration failed.' }
}

# Disabling removes both owned names, including an upgrade with only the old name.
foreach ($hasCurrent in @($false, $true)) {
  $key.Values.Clear()
  $key.Values['fast'] = $legacy
  if ($hasCurrent) { $key.Values['FastGoTo'] = $current }
  [fast.sys.AutoRun]::Set($file, $false)
  if ($key.Values.Count -ne 0) { throw 'Legacy disable migration failed.' }
}

# Foreign, malformed and differently invoked legacy entries remain protected.
foreach ($foreign in @('"D:\Other\fast.exe" -autorun', '"D:\FastGoTo\fast.exe" -other', 123)) {
  $key.Values.Clear()
  $key.Values['fast'] = $foreign
  [fast.sys.AutoRun]::Set($file, $true, $true)
  $rejected = $false
  try { [fast.sys.AutoRun]::Set($file, $true) } catch { $rejected = $true }
  if (!$rejected -or $key.GetValue('fast') -ne $foreign -or $key.Values.Count -ne 1) { throw 'Foreign legacy startup entry was not protected.' }
  [fast.sys.AutoRun]::Set($file, $false)
  if ($key.GetValue('fast') -ne $foreign) { throw 'Disable removed a foreign legacy entry.' }
}

$key.Values.Clear()
$key.Values['fast'] = $legacy
$key.Values['FastGoTo'] = '"D:\Other\FastGoTo.exe" -autorun'
[fast.sys.AutoRun]::Set($file, $true, $true)
if ($key.Values.Count -ne 2 -or $key.GetValue('fast') -ne $legacy) { throw 'Conflicting current installation was not preserved.' }

# A failed replacement must retain the recoverable old registration.
$key.Values.Clear()
$key.Values['fast'] = $legacy
$key.RejectWrite = $true
$rejected = $false
try { [fast.sys.AutoRun]::Set($file, $true) } catch { $rejected = $true }
if (!$rejected -or $key.GetValue('fast') -ne $legacy -or $key.Values.Count -ne 1) { throw 'Failed write lost the legacy startup entry.' }
Write-Output 'PASS: autorun migration, disable, foreign installation protection and failed-write preservation (in-memory registry).'
