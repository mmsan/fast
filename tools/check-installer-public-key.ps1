<# .SYNOPSIS Rejects accidental private-key embedding; a blank file keeps the unconfigured client disabled. #>
param([Parameter(Mandatory = $true)][string]$Path)
$ErrorActionPreference = 'Stop'
if (!(Test-Path -LiteralPath $Path -PathType Leaf) -or (Get-Item -LiteralPath $Path).Length -gt 16384) {
    throw 'InstallerPublicKeyPath must be a bounded RSA public-key XML file.'
}
$xml = [IO.File]::ReadAllText($Path)
if ([string]::IsNullOrWhiteSpace($xml)) { return }
$rsa = New-Object Security.Cryptography.RSACryptoServiceProvider
$rsa.PersistKeyInCsp = $false
try {
    $rsa.FromXmlString($xml)
    if (!$rsa.PublicOnly -or $rsa.KeySize -lt 2048) { throw 'Embed only a public RSA key of at least 2048 bits.' }
} finally { $rsa.Dispose() }
