param()
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $root '../fast-core/tests/host/tools/Assert-CoreTestAccess.ps1')
$testsRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FastGoTo/Tests'
$fixture = Join-Path $testsRoot ('current-vault-recovery-' + [Guid]::NewGuid().ToString('N'))
$process = $null
try {
  [IO.Directory]::CreateDirectory($fixture) | Out-Null
  $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
  $vs = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -property installationPath
  $compiler = Join-Path $vs 'MSBuild/Current/Bin/Roslyn/csc.exe'
  $sqlite = Join-Path $root 'packages/Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0/lib/net46/System.Data.SQLite.dll'
  Copy-Item -LiteralPath $sqlite -Destination (Join-Path $fixture 'System.Data.SQLite.dll')
  $interop = Join-Path $root 'packages/Stub.System.Data.SQLite.Core.NetFramework.1.0.119.0/build/net46/x64/SQLite.Interop.dll'
  [IO.Directory]::CreateDirectory((Join-Path $fixture 'x64')) | Out-Null
  Copy-Item -LiteralPath $interop -Destination (Join-Path $fixture 'x64/SQLite.Interop.dll')
  $exe = Join-Path $fixture 'RecoveryChecks.exe'
  & $compiler /nologo /target:exe /platform:x64 /langversion:latest "/out:$exe" "/reference:$sqlite" (Join-Path $root 'fast/common/ConfigurationVaultRecovery.cs') (Join-Path $PSScriptRoot 'current-vault-recovery-checks.cs')
  if ($LASTEXITCODE -ne 0) { throw 'Recovery check compilation failed.' }
  $start = New-Object Diagnostics.ProcessStartInfo
  $start.FileName = $exe
  $start.Arguments = '"' + $fixture + '"'
  $start.UseShellExecute = $false
  $start.CreateNoWindow = $true
  $start.RedirectStandardOutput = $true
  $start.RedirectStandardError = $true
  $process = [Diagnostics.Process]::Start($start)
  $stdout = $process.StandardOutput.ReadToEndAsync()
  $stderr = $process.StandardError.ReadToEndAsync()
  if (!$process.WaitForExit(60000)) { throw 'Recovery checks timed out.' }
  $result = $stdout.GetAwaiter().GetResult()
  $errors = $stderr.GetAwaiter().GetResult()
  if ($process.ExitCode -ne 0) { throw $errors }
  Write-Output $result
} finally {
  if ($process) { if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }; $process.Dispose() }
  $resolvedFixture = [IO.Path]::GetFullPath($fixture)
  if (!$resolvedFixture.StartsWith([IO.Path]::GetFullPath($testsRoot).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe fixture cleanup path.' }
  if (Test-Path -LiteralPath $resolvedFixture) { Remove-Item -LiteralPath $resolvedFixture -Recurse -Force }
}
