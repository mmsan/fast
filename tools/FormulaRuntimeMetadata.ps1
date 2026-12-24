<# .SYNOPSIS Returns the ordered transport objects of a validated legacy or split Formula descriptor. #>
function Get-FormulaRuntimeArchives($Descriptor) {
    if ($Descriptor.PSObject.Properties['archives']) { return @($Descriptor.archives) }
    return @($Descriptor.archive)
}

<# .SYNOPSIS Derives the split Formula cache identity from ordered immutable archive hashes. #>
function Get-FormulaRuntimeSplitCacheKey([object[]]$Archives) {
    $canonical = "formula-runtime-split-v1`nformula-runtime-1.zip:$($Archives[0].sha256)`nformula-runtime-2.zip:$($Archives[1].sha256)"
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($canonical))).Replace('-', '').ToLowerInvariant()
    }
    finally { $sha.Dispose() }
}

<# .SYNOPSIS Validates bounded legacy/split Formula transports, member ownership and selective public hashes. #>
function Assert-FormulaRuntimeMetadata($Descriptor, [switch]$FullHashes) {
    if (!$Descriptor -or !$Descriptor.PSObject.Properties['version'] -or !$Descriptor.PSObject.Properties['files'] -or
        $Descriptor.version -isnot [string] -or $Descriptor.version -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$' -or
        @($Descriptor.files).Count -lt 6 -or @($Descriptor.files).Count -gt 10000) {
        throw 'Invalid signed Formula runtime descriptor.'
    }
    $split = [bool]$Descriptor.PSObject.Properties['archives']
    $allowedDescriptor = if ($split) { @('version', 'archives', 'cacheKey', 'files') } else { @('version', 'archive', 'files') }
    if (@($Descriptor.PSObject.Properties.Name | Where-Object { $_ -cnotin $allowedDescriptor }).Count -or
        @($allowedDescriptor | Where-Object { !$Descriptor.PSObject.Properties[$_] }).Count) {
        throw 'Formula runtime requires either its legacy archive or exactly two archives and a cache key.'
    }
    $archives = @(Get-FormulaRuntimeArchives $Descriptor)
    $names = @(if ($split) { 'formula-runtime-1.zip'; 'formula-runtime-2.zip' } else { 'formula-runtime.zip' })
    if ($archives.Count -ne $names.Count) { throw 'Invalid signed Formula runtime archive count.' }
    $compressedTotal = 0L
    for ($index = 0; $index -lt $archives.Count; $index++) {
        $archive = $archives[$index]
        if (!$archive -or @(@('path', 'asset', 'assetVersion', 'size', 'sha256') | Where-Object { !$archive.PSObject.Properties[$_] }).Count -or
            @($archive.PSObject.Properties.Name | Where-Object { $_ -cnotin @('path', 'asset', 'assetVersion', 'size', 'sha256') }).Count -or
            $archive.path -isnot [string] -or $archive.asset -isnot [string] -or $archive.sha256 -isnot [string] -or
            $archive.assetVersion -isnot [string] -or $archive.path -cne $names[$index] -or $archive.size -is [string] -or $archive.size -is [bool] -or
            $archive.size -lt 1 -or $archive.size -gt 64MB -or [long]$archive.size -ne $archive.size -or
            $archive.sha256 -cnotmatch '^[a-f0-9]{64}$' -or $archive.asset -cne ($archive.sha256 + '.bin') -or
            $archive.assetVersion -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$') {
            throw 'Invalid signed Formula runtime archive metadata.'
        }
        $compressedTotal += [long]$archive.size
    }
    if ($compressedTotal -gt 64MB) { throw 'Formula runtime archives exceed their combined compressed size limit.' }
    if ($split -and ($Descriptor.cacheKey -isnot [string] -or $Descriptor.cacheKey -cnotmatch '^[a-f0-9]{64}$' -or
        $Descriptor.cacheKey -cne (Get-FormulaRuntimeSplitCacheKey $archives))) {
        throw 'Formula runtime cache key differs from its ordered signed archives.'
    }
    $critical = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in @(
        'node_modules/mathjax-node/package.json', 'node_modules/mathjax-node/lib/main.js',
        'node_modules/mathjax/package.json', 'node_modules/mathjax/unpacked/MathJax.js',
        'node_modules/jsdom/package.json', 'node_modules/jsdom/lib/api.js'
    )) { $critical.Add($path, $path) }
    $members = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    $total = 0L
    foreach ($file in $Descriptor.files) {
        if (!$file -or !$file.PSObject.Properties['path'] -or $file.path -isnot [string] -or !$file.PSObject.Properties['size']) {
            throw 'Formula runtime member is missing its path or size.'
        }
        $path = [string]$file.path
        if (!$path.StartsWith('node_modules/', [StringComparison]::Ordinal) -or ('fastjs-runtime/' + $path).Length -gt 180 -or
            $path.Contains('\') -or $path -match '(?i)\.(?:node|dll|exe|so|dylib)$' -or $members.ContainsKey($path) -or
            @($path.Split('/') | Where-Object { !$_.Length -or $_ -in @('.', '..') -or $_.EndsWith('.') -or $_.EndsWith(' ') -or
                $_ -match '[<>:"|?*\x00-\x1f]' -or $_ -match '^(?i:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(?:\.|$)' }).Count -or
            $file.size -is [string] -or $file.size -is [bool] -or $file.size -lt 0 -or
            $file.size -gt 32MB -or [long]$file.size -ne $file.size) {
            throw 'Invalid signed Formula runtime member path or size.'
        }
        $isCritical = $critical.ContainsKey($path)
        $allowed = @('path', 'size')
        if ($isCritical -or $FullHashes) { $allowed += 'sha256' }
        if ($split) { $allowed += 'archive' }
        if (($isCritical -and $path -cne $critical[$path]) -or
            (($isCritical -or $FullHashes) -and (!$file.PSObject.Properties['sha256'] -or $file.sha256 -isnot [string] -or $file.sha256 -cnotmatch '^[a-f0-9]{64}$')) -or
            @($file.PSObject.Properties.Name | Where-Object { $_ -cnotin $allowed }).Count -or
            ($split -and (!$file.PSObject.Properties['archive'] -or $file.archive -isnot [string] -or $file.archive -cnotin $names))) {
            throw 'Invalid signed Formula runtime member ownership or hash metadata.'
        }
        $members.Add($path, $file)
        $total += [long]$file.size
        if ($total -gt 256MB) { throw 'Formula runtime members exceed their expanded size limit.' }
    }
    foreach ($path in $critical.Values) { if (!$members.ContainsKey($path)) { throw 'Formula runtime is missing a critical member.' } }
    $paths = [string[]]@($members.Keys)
    [Array]::Sort($paths, [StringComparer]::Ordinal)
    for ($index = 0; $index -lt $paths.Length; $index++) {
        $path = $paths[$index]
        if ($split -and $members[$path].archive -cne $names[$index % 2]) {
            throw 'Formula runtime member ownership differs from its deterministic ordinal partition.'
        }
        for ($slash = $path.IndexOf('/'); $slash -ge 0; $slash = $path.IndexOf('/', $slash + 1)) {
            if ($members.ContainsKey($path.Substring(0, $slash))) { throw 'Formula runtime file and directory paths conflict.' }
        }
    }
}

<# .SYNOPSIS Verifies the exact reviewed Formula package partition for a production lock. #>
function Assert-ReviewedFormulaPackagePartition([string]$LockSha256,[string[]]$Exclusive,[string[]]$Shared) {
    # The second approved lock removes art-template; only its former base overlaps move to Formula.
    $expected = switch -CaseSensitive ($LockSha256) {
        'c8b888f5d0a71128557afd50376147ae60d8e0d1345c3783fa0418007a8fce07' { '9abe72b77df03969734dddb545dc4abbc064652c79518ffaed85e7e7260b5813' }
        '1858f9b47e3fd1414460f4bc3051b1025d2f399b50103ef38ccab19f774fda11' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        'a608ab1ca66b1216d8125fd575c920c0179fbacbe3c2ca96a41ae0039535d863' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        # Runtime 1.0.2 changes only the two root version fields.
        '2029181604159f02333a34e7ee4b4e5bd1a84b14c823d471e653b455116cb275' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        'd2a6a64427741d1c2776e965d783864bea0d1b46c6c7d513707e1c27c7b5c834' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        'dbb5033be3bbb57d3dd942be2e4b63dcc4418891475d27210c529ba1100e80a4' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        '36bdd3a2922257b2daed840b97bb0bc928b234923bfb98b2900bf8dd4c13a827' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        '3cbabbea391358ce9f72bab0d6b6e3fe8575d481e13cd3333ab6c5e353de236d' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        '45601cb36b6bf11d9bb94ad099eaa92b2400d8bd30c3fc386c6262dfd116ce88' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        '26f0beb0787b5fd86b44a7a1ac7e2d25d160291f17b00dda24f16ed1f65e6a0b' { '8dcb2b8982b2e9e3391235e3cdef78ed1333041682dc44d2596540ac32f86290' }
        default { throw 'Formula production lock has no reviewed package partition.' }
    }
    if ($Exclusive.Count + $Shared.Count -ne 100) { throw 'The reviewed Formula package closure must contain 100 packages.' }
    $exclusivePaths = [string[]]$Exclusive.Clone()
    $sharedPaths = [string[]]$Shared.Clone()
    [Array]::Sort($exclusivePaths,[StringComparer]::Ordinal)
    [Array]::Sort($sharedPaths,[StringComparer]::Ordinal)
    $rows = @('formula-package-partition-v1') +
        @($exclusivePaths | ForEach-Object { 'exclusive:' + $_ }) +
        @($sharedPaths | ForEach-Object { 'shared:' + $_ })
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($rows -join [char]10))).Replace('-','').ToLowerInvariant() }
    finally { $sha.Dispose() }
    if ($actual -cne $expected) { throw 'The Formula package partition differs from the reviewed production lock.' }
}
