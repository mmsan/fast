<# .SYNOPSIS Verifies an isolated Node inventory, ZIP ownership, hashes and production dependency sentinels. #>
[CmdletBinding()]
param([Parameter(Mandatory = $true)][string]$InventoryPath)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression.FileSystem
$inventory = Get-Content -LiteralPath $InventoryPath -Raw | ConvertFrom-Json
if ($inventory.schemaVersion -ne 1 -or ![IO.Path]::IsPathRooted($inventory.productRoot)) { throw 'Invalid Node inventory header.' }
$root = [IO.Path]::GetFullPath($inventory.productRoot).TrimEnd('\', '/')
$base = Split-Path -Parent ([IO.Path]::GetFullPath($InventoryPath))
$paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$owners = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($path in $inventory.paths) {
    if (!$path -or $path.Contains('\') -or $path.Length -gt 180 -or !$paths.Add($path) -or
        $path -notmatch '^(?:runtimes/node-win-x64|fastjs-runtime|formula-runtime|fastjs)/') { throw "Invalid or duplicate target path: $path" }
    foreach ($part in $path.Split('/')) {
        if (!$part -or $part -eq '.' -or $part -eq '..' -or $part -match '[<>:"|?*\x00-\x1f]' -or
            $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '^(?i:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') { throw "Unsafe target path: $path" }
    }
    $full = Join-Path $root $path
    if ((Get-Item -LiteralPath $full).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Linked target: $path" }
    $hash = (Get-FileHash -LiteralPath $full -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $inventory.hashes.$path) { throw "Product hash mismatch: $path" }
    if ($path -match '(?:^|/)(?:\.git[^/]*|test|tests|__tests__|watch|logs?|temp|cache)(?:/|$)|\.(?:py|pyc|pyo)$' -or
        $path -match '^fastjs-runtime/(?:fastkey|hosts)\.js$') { throw "Development or personal payload: $path" }
}
$formulaPolicy = Join-Path $PSScriptRoot 'FormulaRuntimeMetadata.ps1'
if ((Get-FileHash -LiteralPath $formulaPolicy -Algorithm SHA256).Hash -ine '3bf4ee0273f7d87b469f25b044c0b2d72a0f750bb79696759515f5d816df09b6') { throw 'Reviewed Formula policy changed.' }
. $formulaPolicy
$formula = $inventory.formulaRuntime
if (!$formula -or $formula.version -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$' -or
    @($formula.packagePaths).Count -ne 100) {
    throw 'The pinned Formula package closure is incomplete.'
}
Assert-ReviewedFormulaPackagePartition $inventory.dependencyInputs.productionLockSha256 $formula.exclusivePackagePaths $formula.sharedPackagePaths
$formulaPackages = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$formulaExclusive = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$formulaShared = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($package in $formula.packagePaths) {
    if (!$package.StartsWith('node_modules/', [StringComparison]::Ordinal) -or !$formulaPackages.Add($package)) { throw 'Invalid Formula lock package path.' }
}
foreach ($package in $formula.exclusivePackagePaths) {
    if (!$formulaPackages.Contains($package) -or !$formulaExclusive.Add($package)) { throw 'Invalid Formula-exclusive package path.' }
}
foreach ($package in $formula.sharedPackagePaths) {
    if (!$formulaPackages.Contains($package) -or !$formulaShared.Add($package) -or $formulaExclusive.Contains($package)) {
        throw 'Invalid Formula-shared package path.'
    }
}
if ($formulaExclusive.Count + $formulaShared.Count -ne $formulaPackages.Count) { throw 'Formula package partition is incomplete.' }
if ($inventory.archives.Count -ne 5) { throw 'Expected three mandatory Node archives and two optional Formula archives.' }
$formulaPaths = [string[]]@($inventory.paths | Where-Object { $_.StartsWith('formula-runtime/node_modules/', [StringComparison]::Ordinal) })
[Array]::Sort($formulaPaths, [StringComparer]::Ordinal)
$formulaOwners = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
for ($index = 0; $index -lt $formulaPaths.Length; $index++) {
    $formulaOwners.Add($formulaPaths[$index], ('formula-runtime-' + (1 + $index % 2) + '.zip'))
}
$archiveNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$formulaCompressedBytes = 0L
$formulaExpandedBytes = 0L
$formulaExpandedFiles = 0
foreach ($archive in $inventory.archives) {
    $formulaArchive = $archive.path -cin @('formula-runtime-1.zip', 'formula-runtime-2.zip')
    if ($archive.path -cnotin @('node-runtime.zip', 'js-dependencies.zip', 'js-project.zip', 'formula-runtime-1.zip', 'formula-runtime-2.zip') -or
        !$archiveNames.Add([string]$archive.path) -or @($archive.files).Count -lt 1 -or
        $archive.source -cne "archives/$($archive.path)" -or $archive.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
        $archive.size -lt 1 -or $archive.size -gt $(if ($formulaArchive) { 64MB } else { 1GB }) -or
        [long]$archive.size -ne $archive.size) { throw 'Unknown or invalid Node archive.' }
    if ($formulaArchive) {
        $formulaCompressedBytes += [long]$archive.size
        if ($formulaCompressedBytes -gt 64MB) { throw 'Formula archives exceed their combined compressed size bound.' }
    }
    $declared = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $entryPaths = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($path in $archive.files) {
        if (!$paths.Contains($path) -or !$owners.Add($path)) { throw "Invalid archive ownership: $path" }
        $owner = if ($path.StartsWith('runtimes/')) { 'node-runtime.zip' }
            elseif ($formulaOwners.ContainsKey($path)) { $formulaOwners[$path] }
            elseif ($path.StartsWith('fastjs-runtime/node_modules/')) { 'js-dependencies.zip' } else { 'js-project.zip' }
        if ($owner -cne $archive.path) { throw "Wrong archive owner: $path" }
        $entryPath = if ($formulaArchive) { $path.Substring('formula-runtime/'.Length) } else { $path }
        if (!$declared.Add($entryPath)) { throw "Duplicate archive member: $entryPath" }
        $entryPaths.Add($entryPath, $path)
        if ($formulaArchive) {
            if ($path -match '(?i)\.(?:node|dll|exe|so|dylib)$') { throw "Formula archive contains native code: $path" }
            $size = (Get-Item -LiteralPath (Join-Path $root $path)).Length
            if ($size -gt 32MB) { throw "Formula archive member exceeds its size bound: $path" }
            $formulaExpandedBytes += $size
            $formulaExpandedFiles++
            if ($formulaExpandedBytes -gt 256MB -or $formulaExpandedFiles -gt 10000) { throw 'Formula archive exceeds its expansion bounds.' }
        }
    }
    $archivePath = Join-Path $base $archive.source
    if ((Get-Item -LiteralPath $archivePath).Length -ne $archive.size -or
        (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant() -cne $archive.sha256) {
        throw "Node archive bytes do not match inventory: $($archive.path)"
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($archivePath)
    try {
        if ($zip.Entries.Count -ne $declared.Count) { throw "Archive entry count mismatch: $($archive.path)" }
        $zipNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $zip.Entries) {
            if (!$declared.Contains($entry.FullName) -or !$zipNames.Add($entry.FullName) -or !$entry.Name -or
                $entry.LastWriteTime.Year -ne 2000 -or (($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000) {
                throw "Unknown, directory, linked or nondeterministic ZIP entry: $($entry.FullName)"
            }
            $stream = $entry.Open(); $sha = [Security.Cryptography.SHA256]::Create()
            try { $hash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant() }
            finally { $sha.Dispose(); $stream.Dispose() }
            $productPath = $entryPaths[$entry.FullName]
            if ($hash -ne $inventory.hashes.$productPath) { throw "ZIP hash mismatch: $($entry.FullName)" }
        }
    } finally { $zip.Dispose() }
}
if ($owners.Count -ne $paths.Count) { throw 'Some product paths have no archive owner.' }
foreach ($required in @('runtimes/node-win-x64/node.exe', 'runtimes/node-win-x64/LICENSE.txt',
    'fastjs-runtime/fast.js', 'fastjs-runtime/package.json', 'fastjs/fast.js', 'fastjs/package.json', 'fastjs/utils/f.js',
    'fastjs-runtime/config-web-dist/index.html', 'fastjs-runtime/config-web-dist/THIRD-PARTY-NOTICES.txt',
    'fastjs-runtime/config-web-dist/items.html', 'fastjs-runtime/utils/config-web/item-mobile.js',
    'fastjs-runtime/node_modules/@img/sharp-win32-x64/lib/sharp-win32-x64.node',
    'fastjs-runtime/node_modules/jpegtran-bin/vendor/jpegtran.exe', 'fastjs-runtime/node_modules/jpegtran-bin/vendor/libjpeg-62.dll',
    'fastjs-runtime/node_modules/jpegtran-bin/vendor/source/libjpeg-turbo-1.5.1.tar.gz',
    'fastjs-runtime/node_modules/pngquant-bin/vendor/pngquant.exe', 'fastjs-runtime/node_modules/pngquant-bin/vendor/source/pngquant.tar.gz',
    'formula-runtime/node_modules/mathjax-node/package.json', 'formula-runtime/node_modules/mathjax-node/lib/main.js',
    'formula-runtime/node_modules/mathjax/package.json', 'formula-runtime/node_modules/mathjax/unpacked/MathJax.js',
    'formula-runtime/node_modules/mathjax/unpacked/extensions/Safe.js',
    'formula-runtime/node_modules/mathjax/unpacked/jax/output/SVG/fonts/Gyre-Termes/fontdata.js',
    'formula-runtime/node_modules/jsdom/package.json', 'formula-runtime/node_modules/jsdom/lib/api.js',
    'formula-runtime/node_modules/cssstyle/package.json')) {
    if (!$paths.Contains($required)) { throw "Missing required payload: $required" }
}
$formulaHasCssstyleCode = @($inventory.paths | Where-Object { $_.StartsWith('formula-runtime/node_modules/cssstyle/', [StringComparison]::Ordinal) -and $_.EndsWith('.js', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
if (!$formulaHasCssstyleCode) { throw 'The Formula archive is missing cssstyle runtime code.' }
foreach ($package in $formula.packagePaths) {
    $formulaPackageJson = 'formula-runtime/' + $package + '/package.json'
    if (!$paths.Contains($formulaPackageJson)) { throw "Formula lock package has no packaged manifest: $package" }
    if ($formulaExclusive.Contains($package)) {
        $basePrefix = 'fastjs-runtime/' + $package + '/'
        if (@($inventory.paths | Where-Object { $_.StartsWith($basePrefix, [StringComparison]::OrdinalIgnoreCase) }).Count) {
            throw "Formula-exclusive package remains in the base runtime: $package"
        }
    }
    elseif ($formulaShared.Contains($package)) {
        $basePackageJson = 'fastjs-runtime/' + $package + '/package.json'
        if (!$paths.Contains($basePackageJson)) { throw "Shared Formula package is missing from the base runtime: $package" }
    }
    else { throw "Formula package is absent from the shared/exclusive partition: $package" }
}
foreach ($path in @($inventory.paths | Where-Object { $_.StartsWith('formula-runtime/node_modules/', [StringComparison]::Ordinal) })) {
    $relative = $path.Substring('formula-runtime/'.Length)
    $owner = $null
    foreach ($package in $formula.packagePaths) {
        if (($relative -ceq $package -or $relative.StartsWith($package + '/', [StringComparison]::Ordinal)) -and
            (!$owner -or $package.Length -gt $owner.Length)) { $owner = $package }
    }
    if (!$owner) { throw "Formula archive contains a file outside the locked package closure: $path" }
    if ($formulaShared.Contains($owner)) {
        $basePath = 'fastjs-runtime/' + $relative
        if (!$paths.Contains($basePath) -or $inventory.hashes.$basePath -cne $inventory.hashes.$path) {
            throw "Shared Formula dependency differs from the base runtime: $relative"
        }
    }
}
$webPrefix = 'fastjs-runtime/config-web-dist/'
$html = Get-Content -LiteralPath (Join-Path $root ($webPrefix + 'index.html')) -Raw -Encoding UTF8
$hasScript = $false; $hasStyle = $false
foreach ($reference in [regex]::Matches($html, '(?i)\b(?:src|href)\s*=\s*["'']?([^\s"''>]+)')) {
    $url = $reference.Groups[1].Value
    # The configuration HTTP handler serves this stylesheet before the bundled UI loads.
    if ($url -ceq '/config/startup.css') { continue }
    if ($url -cnotmatch '^/config/(assets/[A-Za-z0-9_.-]+\.[A-Za-z0-9]+)$' -or !$paths.Contains($webPrefix + $Matches[1])) {
        throw "Missing or nonlocal configuration UI reference: $url"
    }
    if ($url.EndsWith('.js')) { $hasScript = $true }
    if ($url.EndsWith('.css')) { $hasStyle = $true }
}
if (!$hasScript -or !$hasStyle) { throw 'Configuration UI index must reference production JavaScript and CSS.' }
if ((Get-Item -LiteralPath (Join-Path $root ($webPrefix + 'THIRD-PARTY-NOTICES.txt'))).Length -le 0) {
    throw 'Empty configuration UI third-party notices.'
}
foreach ($devPackage in @('vitest', 'jscodeshift', '@vitest')) {
    if (Test-Path -LiteralPath (Join-Path $root "fastjs-runtime/node_modules/$devPackage")) { throw "Development dependency shipped: $devPackage" }
}
$mathjax = Get-Content -LiteralPath (Join-Path $root 'formula-runtime/node_modules/mathjax/package.json') -Raw | ConvertFrom-Json
if ($mathjax.version -ne '2.7.9' -or $mathjax.main -ne './unpacked/MathJax.js') { throw 'Unexpected MathJax production layout.' }
if ($paths.Contains('fastjs-runtime/node_modules/mathjax/package.json') -or
    @($inventory.paths | Where-Object { $_.StartsWith('formula-runtime/node_modules/mathjax/') -and $_ -notmatch '^formula-runtime/node_modules/mathjax/(?:unpacked/|package\.json$|LICENSE$|README\.md$)' }).Count) {
    throw 'Duplicate MathJax distributions shipped.'
}
Write-Output "Node inventory and all five ZIPs passed: $($paths.Count) files; maximum path $((($inventory.paths | ForEach-Object { $_.Length }) | Measure-Object -Maximum).Maximum) characters."
