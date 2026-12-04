# Inspect metadata bytes without loading or executing a candidate assembly.
function Assert-FastRecoveryInputPolicy {
    param([Parameter(Mandatory=$true)][string]$HostPath, [switch]$TestPackage)
    $bytes = [IO.File]::ReadAllBytes($HostPath)
    $text = [Text.Encoding]::UTF8.GetString($bytes)
    $test = $text.Contains('TEST_AUTOMATED_INPUT')
    $manual = $text.Contains('MANUAL_INPUT_REQUIRED')
    if ($TestPackage) {
        if (!$test -or $manual) { throw 'RECOVERY_INPUT_TEST_POLICY_MISSING_OR_AMBIGUOUS' }
    } elseif ($test) { throw 'RECOVERY_INPUT_TEST_ARTIFACT_FORBIDDEN_IN_RELEASE' }
    # Historical unmarked production inputs remain subject to existing provenance gates.
}
