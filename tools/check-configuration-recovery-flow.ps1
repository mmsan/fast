param()
$ErrorActionPreference = 'Stop'
$source = [IO.File]::ReadAllText((Join-Path $PSScriptRoot '../fast/common/ConfigurationRuntimeEffects.cs'))
$start = $source.IndexOf('    private static readonly object RecoveryGate = new object();')
$end = $source.IndexOf('    // Only BeforeExecute', $start)
if ($start -lt 0 -or $end -le $start) { throw 'Recovery method boundaries missing.' }
$method = $source.Substring($start, $end - $start)
$harness = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'configuration-recovery-flow-checks.cs'))
Add-Type -TypeDefinition ($harness.Replace('/* ACTUAL METHOD */', $method))
[RecoveryChecks]::Run()
