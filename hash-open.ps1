param([ValidateSet('Debug', 'Release')] [string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot ('fast\bin\x64\' + $Configuration)
$rows = foreach ($name in @('FastGoTo.exe', 'fastHelper.exe', 'FastBroker.dll', 'FastContracts.dll')) {
  $path = Join-Path $output $name
  [pscustomobject]@{ File = $name; SHA256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
}
$manifest = Join-Path $PSScriptRoot 'artifacts'
New-Item -ItemType Directory -Path $manifest -Force | Out-Null
$rows | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $manifest ('open-' + $Configuration + '-sha256.json')) -Encoding UTF8
$rows
