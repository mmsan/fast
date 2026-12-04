param(
  [ValidateSet('Debug', 'Release')] [string]$Configuration = 'Debug',
  [switch]$Restore,
  [switch]$Rebuild,
  [switch]$SkipTests,
  [string]$InstallerPublicKeyPath,
  [string]$InstallerSourceConfigurationPath,
  [switch]$RecoveryInputTest,
  [string]$MSBuildPath
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
. (Join-Path $root 'tools\Resolve-PublisherTool.ps1')
$msbuild = Resolve-FastPublisherMSBuild -Path $MSBuildPath
$target = if ($Rebuild) { 'Rebuild' } else { 'Build' }
$arguments = '"' + (Join-Path $root 'fast-open.sln') + '" /m:1 /nr:false /v:minimal /t:' + $target +
  ' /p:Configuration=' + $Configuration + ' /p:Platform=x64'
if ($Restore) { $arguments += ' /restore /p:RestorePackagesConfig=true' }
$arguments += ' /p:FastRecoveryInputTest=' + $RecoveryInputTest.IsPresent.ToString().ToLowerInvariant()
if ($RecoveryInputTest) { $arguments += ' /p:SkipLocalDebugPublish=true /p:SkipLocalReleasePublish=true' }
if ($InstallerPublicKeyPath) {
  $keyPath = (Resolve-Path -LiteralPath $InstallerPublicKeyPath).Path
  if ($keyPath.Contains(';') -or $keyPath.Contains('%')) { throw 'The installer public-key path must not contain MSBuild property separators.' }
  $arguments += ' /p:InstallerPublicKeyPath="' + $keyPath + '"'
}
if ($InstallerSourceConfigurationPath) {
  $sourcePath = (Resolve-Path -LiteralPath $InstallerSourceConfigurationPath).Path
  if ($sourcePath.Contains(';') -or $sourcePath.Contains('%')) { throw 'The source configuration path must not contain MSBuild property separators.' }
  $arguments += ' /p:InstallerSourceConfigurationPath="' + $sourcePath + '"'
}
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $msbuild
$start.Arguments = $arguments
$start.WorkingDirectory = $root
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
# Avoid duplicate differently-cased PATH entries inherited by Windows PowerShell hosts.
$start.EnvironmentVariables.Clear()
Get-ChildItem Env: | ForEach-Object {
  if (!$start.EnvironmentVariables.ContainsKey($_.Name)) { $start.EnvironmentVariables.Add($_.Name, $_.Value) }
}
$process = [Diagnostics.Process]::Start($start)
$stdout = $process.StandardOutput.ReadToEndAsync()
$stderr = $process.StandardError.ReadToEndAsync()
$process.WaitForExit()
$stdout.GetAwaiter().GetResult() | Write-Output
$stderr.GetAwaiter().GetResult() | Write-Output
if ($process.ExitCode -ne 0) { throw "Build failed: $($process.ExitCode)" }
& (Join-Path $root 'hash-open.ps1') -Configuration $Configuration

# Tests are owned by the private repository and run only through explicit private acceptance.
