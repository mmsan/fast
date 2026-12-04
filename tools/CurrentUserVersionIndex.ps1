# .SYNOPSIS Builds the exact ASCII payload shared by the publisher and current-user client.
function Get-FastCurrentUserVersionIndexPayload([string]$Version, [string]$ManifestSha256) {
    if ($Version -cnotmatch '\Av(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){1,3}\z' -or
        $ManifestSha256 -cnotmatch '\A[a-f0-9]{64}\z') { throw 'Invalid current-user index identity.' }
    return "FastGoTo-current-user-index-v1`n$Version`n$ManifestSha256`n"
}

# .SYNOPSIS Signs a bounded index with the same in-memory RSA identity as the detailed manifest.
function New-FastCurrentUserVersionIndex([string]$Version, [byte[]]$Manifest, [Security.Cryptography.RSACryptoServiceProvider]$Signer) {
    $algorithm = [Security.Cryptography.SHA256]::Create()
    try { $hash = [BitConverter]::ToString($algorithm.ComputeHash($Manifest)).Replace('-', '').ToLowerInvariant() }
    finally { $algorithm.Dispose() }
    $payload = Get-FastCurrentUserVersionIndexPayload $Version $hash
    if ($Signer.PublicOnly -or $Signer.KeySize -lt 2048) { throw 'An approved release signer is required.' }
    $signature = $Signer.SignData([Text.Encoding]::ASCII.GetBytes($payload), [Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'))
    $bytes = [Text.Encoding]::ASCII.GetBytes($payload + [Convert]::ToBase64String($signature) + "`n")
    if ($bytes.Length -gt 1024) { throw 'Current-user index exceeds its limit.' }
    return ,$bytes
}

# .SYNOPSIS Verifies the candidate index against its exact signed manifest version and digest.
function Assert-FastCurrentUserVersionIndex([byte[]]$Bytes, [string]$Version, [string]$ManifestSha256, [string]$PublicKeyPath) {
    if (!$Bytes -or $Bytes.Length -gt 1024) { throw 'Current-user index size is invalid.' }
    $record = [Text.Encoding]::ASCII.GetString($Bytes)
    $payload = Get-FastCurrentUserVersionIndexPayload $Version $ManifestSha256
    if (!$record.StartsWith($payload, [StringComparison]::Ordinal) -or !$record.EndsWith("`n", [StringComparison]::Ordinal) -or
        $record.Length -le $payload.Length + 1) { throw 'Current-user index differs from the signed manifest.' }
    $encoded = $record.Substring($payload.Length, $record.Length - $payload.Length - 1)
    $signature = [Convert]::FromBase64String($encoded)
    if ($encoded -cne [Convert]::ToBase64String($signature)) { throw 'Current-user index signature encoding is invalid.' }
    $rsa = [Security.Cryptography.RSACryptoServiceProvider]::new()
    $rsa.PersistKeyInCsp = $false
    try {
        $rsa.FromXmlString([IO.File]::ReadAllText($PublicKeyPath))
        if (!$rsa.PublicOnly -or $rsa.KeySize -lt 2048 -or !$rsa.VerifyData([Text.Encoding]::ASCII.GetBytes($payload),
            [Security.Cryptography.CryptoConfig]::MapNameToOID('SHA256'), $signature)) { throw 'Current-user index signature is invalid.' }
    } finally { $rsa.Dispose() }
}
