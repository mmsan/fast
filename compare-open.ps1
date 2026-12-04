param(
  [Parameter(Mandatory)] [string]$Directory,
  [ValidateSet('Debug', 'Release')] [string]$Configuration = 'Debug'
)
$ErrorActionPreference = 'Stop'
$built = Join-Path $PSScriptRoot ('fast\bin\x64\' + $Configuration)
$different = $false
foreach ($name in @('FastGoTo.exe', 'fastHelper.exe', 'FastBroker.dll', 'FastContracts.dll')) {
  $expected = (Get-FileHash -LiteralPath (Join-Path $built $name) -Algorithm SHA256).Hash
  $actual = (Get-FileHash -LiteralPath (Join-Path $Directory $name) -Algorithm SHA256).Hash
  $equal = $expected -eq $actual
  [pscustomobject]@{ File = $name; Match = $equal; BuiltSHA256 = $expected; ComparedSHA256 = $actual }
  if (!$equal) { $different = $true }
}
if ($different) { throw 'Open assembly hashes differ. Compare the same source version, configuration and toolchain.' }
