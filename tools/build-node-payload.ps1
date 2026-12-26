<# .SYNOPSIS Builds the isolated Windows x64 Node payload and exact archive inventories. Never publishes. #>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$RuntimeRoot,
    [Parameter(Mandatory = $true)][string]$StarterRoot,
    [Parameter(Mandatory = $true)][string]$NodeExePath,
    [Parameter(Mandatory = $true)][string]$OutputRoot,
    [Parameter(Mandatory = $true)][string]$CrtDirectory,
    [Parameter(Mandatory = $true)][string]$CrtSha256,
    [string]$DependencyLockPath,
    [string]$NpmCliPath,
    [string]$NodeLicensePath,
    [Parameter(Mandatory = $true)][string]$ContentEncryptionCheckPath,
    [switch]$NpmOffline,
    [switch]$RebuildDependencies
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
. (Join-Path $PSScriptRoot 'PublisherWorkLifecycle.ps1')
$formulaPolicy = Join-Path $PSScriptRoot 'FormulaRuntimeMetadata.ps1'
if ((Get-FileHash -LiteralPath $formulaPolicy -Algorithm SHA256).Hash -ine '3bf4ee0273f7d87b469f25b044c0b2d72a0f750bb79696759515f5d816df09b6') { throw 'Reviewed Formula policy changed.' }
. $formulaPolicy

<# .SYNOPSIS Rejects links on a source, destination, or any existing parent. #>
function Assert-NoLink([string]$Path) {
    $cursor = [IO.Path]::GetFullPath($Path)
    while ($cursor) {
        if (([IO.File]::Exists($cursor) -or [IO.Directory]::Exists($cursor)) -and
            (([IO.File]::GetAttributes($cursor) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
            throw "Links are not allowed: $cursor"
        }
        $cursor = [IO.Path]::GetDirectoryName($cursor)
    }
}

<# .SYNOPSIS Validates the exact portable Windows target-relative file name. #>
function Assert-TargetPath([string]$Path) {
    if (!$Path -or [IO.Path]::IsPathRooted($Path) -or $Path.Contains('\') -or $Path.Length -gt 180) {
        throw "Invalid Node payload path: $Path"
    }
    foreach ($part in $Path.Split('/')) {
        if (!$part -or $part -eq '.' -or $part -eq '..' -or $part -match '[<>:"|?*\x00-\x1f]' -or
            $part.EndsWith('.') -or $part.EndsWith(' ') -or
            $part -match '^(?i:CON|PRN|AUX|NUL|CLOCK\$|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') {
            throw "Invalid Node payload path: $Path"
        }
    }
}

<# .SYNOPSIS Runs bundled Node/npm without a console window and checks completion. #>
function Invoke-Node([string[]]$Arguments, [string]$WorkingDirectory) {
    foreach ($arg in $Arguments) { if ($arg.Contains('"')) { throw 'Unexpected quote in Node argument.' } }
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = $NodeExePath
    $start.Arguments = ($Arguments | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $start.WorkingDirectory = $WorkingDirectory
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = $stdout.GetAwaiter().GetResult(); $errors = $stderr.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "Node failed ($($process.ExitCode)):`n$output`n$errors" }
        if ($errors) { Write-Verbose $errors }
        return $output.Trim()
    } finally { $process.Dispose() }
}

<# .SYNOPSIS Copies one source file, rejecting collisions and reparse points. #>
function Copy-Target([string]$Source, [string]$Relative) {
    Assert-NoLink $Source
    Assert-TargetPath $Relative
    if (!$script:seen.Add($Relative)) { throw "Duplicate or case-colliding Node payload path: $Relative" }
    $target = Join-Path $product $Relative
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
    [IO.File]::Copy($Source, $target, $false)
}

<# .SYNOPSIS Validates the pinned official x64 Release CRT without loading it. #>
function Get-NodeCrt {
    $source = Join-Path ([IO.Path]::GetFullPath($CrtDirectory)) 'vcruntime140.dll'
    Assert-NoLink $source
    if ($CrtSha256 -cnotmatch '^[a-f0-9]{64}$' -or
        (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant() -cne $CrtSha256) {
        throw 'Node CRT must match the reviewed SHA-256 pin.'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $source
    if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate -or
        $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
        throw 'Node CRT must have a valid Microsoft Authenticode signature.'
    }
    . (Join-Path $PSScriptRoot 'Assert-ReleaseDependencies.ps1')
    Initialize-ReleasePeReader
    $pe = [FastRelease.PeReader]::Inspect($source, $CrtSha256)
    if ($pe.Error -or !$pe.IsPe -or !$pe.IsDll -or $pe.IlOnly -or $pe.Machine -cne 'AMD64') {
        throw 'Node CRT must be a native x64 DLL.'
    }
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($source)
    $version = [Version]::new($info.FileMajorPart, $info.FileMinorPart, $info.FileBuildPart, $info.FilePrivatePart)
    if ($version -lt [Version]'14.51.36247.0') { throw 'Node CRT is older than the reviewed redistributable.' }
    return [ordered]@{ source = $source; sha256 = $CrtSha256; fileVersion = $version.ToString() }
}

<# .SYNOPSIS Enumerates ordinary files without following links. #>
function Get-SourceFiles([string]$Directory) {
    Assert-NoLink $Directory
    foreach ($entry in [IO.Directory]::EnumerateFileSystemEntries($Directory)) {
        Assert-NoLink $entry
        if ([IO.Directory]::Exists($entry)) { Get-SourceFiles $entry }
        else { $entry }
    }
}

<# .SYNOPSIS Validates only the current measured production configuration UI emission. #>
function Get-ConfigurationWebFiles {
    $webRoot = Join-Path $RuntimeRoot 'config-web-dist'
    $reportPath = Join-Path $webRoot 'size-report.json'
    Assert-NoLink $reportPath
    if (![IO.File]::Exists($reportPath) -or (Get-Item -LiteralPath $reportPath).Length -gt 262144) {
        throw 'Build and measure the production configuration UI before packaging.'
    }
    $report = Get-Content -LiteralPath $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $files = @($report.files)
    if ($files.Count -lt 3 -or $files.Count -gt 256) { throw 'Invalid configuration UI emission count.' }
    $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $records = @()
    $total = 0L
    foreach ($file in $files) {
        $relative = ([string]$file.file).Replace('\', '/')
        Assert-TargetPath ('fastjs-runtime/config-web-dist/' + $relative)
        if (!$names.Add($relative) -or $relative -cnotmatch '^(?:(?:index|api-device|items)\.html|assets/[A-Za-z0-9_.-]+\.(?:js|css|svg|png|jpg|jpeg|webp|ico|woff2?))$' -or
            $file.bytes -is [string] -or $file.bytes -le 0 -or $file.bytes -gt 16777216 -or [math]::Truncate($file.bytes) -ne $file.bytes) {
            throw "Invalid configuration UI emission: $relative"
        }
        $source = Join-Path $webRoot $relative
        Assert-NoLink $source
        if (![IO.File]::Exists($source) -or (Get-Item -LiteralPath $source).Length -ne $file.bytes) {
            throw "Missing or changed configuration UI emission: $relative"
        }
        if ($relative.EndsWith('.js', [StringComparison]::OrdinalIgnoreCase) -and
            [IO.File]::ReadAllText($source) -match 'synthetic-banner|host-locale-simulator|confirm-synthetic-picker|cancel-synthetic-picker') {
            throw 'Production configuration UI contains synthetic controls. Rebuild a clean production UI before archiving.'
        }
        $total += [long]$file.bytes
        $records += [pscustomobject]@{ path = $relative; source = $source; sha256 = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash }
    }
    if ($total -gt 33554432 -or $report.totalBytes -ne $total) {
        throw 'Incomplete or oversized configuration UI emission.'
    }
    foreach ($page in @('index.html', 'api-device.html', 'items.html')) {
        if (!$names.Contains($page)) { throw "Missing configuration UI page: $page" }
        $html = Get-Content -LiteralPath (Join-Path $webRoot $page) -Raw -Encoding UTF8
        $references = [regex]::Matches($html, '(?i)\b(?:src|href)\s*=\s*["'']?([^\s"''>]+)')
        $hasScript = $false
        $hasStyle = $false
        foreach ($reference in $references) {
            $url = $reference.Groups[1].Value
            # The configuration HTTP handler serves this stylesheet before the bundled UI loads.
            if ($url -ceq '/config/startup.css') { continue }
            if ($url -cnotmatch '^/config/(assets/[A-Za-z0-9_.-]+\.[A-Za-z0-9]+)$' -or !$names.Contains($Matches[1])) {
                throw "Undeclared or nonlocal configuration UI reference in ${page}: $url"
            }
            if ($url.EndsWith('.js')) { $hasScript = $true }
            if ($url.EndsWith('.css')) { $hasStyle = $true }
        }
        if (!$hasScript -or !$hasStyle) { throw "Configuration UI page $page must reference production JavaScript and CSS." }
    }
    $notice = Join-Path $webRoot 'THIRD-PARTY-NOTICES.txt'
    Assert-NoLink $notice
    if (![IO.File]::Exists($notice) -or (Get-Item -LiteralPath $notice).Length -le 0 -or (Get-Item -LiteralPath $notice).Length -gt 1048576) {
        throw 'Missing or oversized configuration UI third-party notices.'
    }
    $records += [pscustomobject]@{ path = 'THIRD-PARTY-NOTICES.txt'; source = $notice; sha256 = (Get-FileHash -LiteralPath $notice -Algorithm SHA256).Hash }
    return $records
}

<# .SYNOPSIS Writes sorted, timestamp-fixed ZIP entries at their complete target-relative paths. #>
function Install-VerifiedImageTools {
    # This manifest and the three locations were independently reviewed for the 75/25 recipe.
    $manifestHash = '48f5b5264b1d87232528ade8ca6d222d2c3166e0f06d9b12aa0e805bd9d53a11'
    if ($dependencyInputs.nativeBinariesSha256 -cne $manifestHash) { throw 'Unreviewed image tool manifest.' }
    $manifestBytes = [IO.File]::ReadAllBytes($nativePinsPath)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        if ([BitConverter]::ToString($sha.ComputeHash($manifestBytes)).Replace('-','').ToLowerInvariant() -cne $manifestHash) { throw 'Image tool manifest changed.' }
    } finally { $sha.Dispose() }
    $pins = [Text.Encoding]::UTF8.GetString($manifestBytes).TrimStart([char]0xfeff) | ConvertFrom-Json
    $urls = @{
        'jpegtran-bin/vendor/jpegtran.exe'='https://raw.githubusercontent.com/imagemin/jpegtran-bin/v5.0.2/vendor/win/x64/jpegtran.exe'
        'jpegtran-bin/vendor/libjpeg-62.dll'='https://raw.githubusercontent.com/imagemin/jpegtran-bin/v5.0.2/vendor/win/x64/libjpeg-62.dll'
        'pngquant-bin/vendor/pngquant.exe'='https://raw.githubusercontent.com/imagemin/pngquant-bin/v6.0.1/vendor/win/pngquant.exe'
    }
    if (!('FastGoTo.Testing.PublisherTestRootAdmission' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'PublisherTestRootGuard.cs') -ReferencedAssemblies 'System.Web.Extensions.dll','System.Core.dll','System.dll'
    }
    $privateRoot = Join-Path $install 'native-selftest'
    if (Test-Path -LiteralPath $privateRoot) { throw 'Native self-test root already exists.' }
    $null = New-FastPublisherPrivateDirectory $privateRoot
    $scope = [FastGoTo.Testing.PublisherTestRootAdmission]::OpenPreparedCache($privateRoot)
    $leases = [Collections.Generic.List[IO.Stream]]::new()
    try {
        $bin = $scope.Root
        if ([IO.Directory]::Exists($bin)) { throw 'Native self-test requires a fresh private directory.' }
        $scope.CreatePrivateDirectory($bin)
        foreach ($pin in $pins) {
            $path = Join-Path $bin ([IO.Path]::GetFileName($pin.path))
            $request = [Net.HttpWebRequest]::Create($urls[$pin.path])
            $request.AllowAutoRedirect = $false
            $request.Timeout = 30000
            $request.ReadWriteTimeout = 30000
            $response = $request.GetResponse()
            try {
                if ($response.StatusCode -ne 200 -or $response.ContentLength -gt 16MB) { throw 'Unexpected vendor response.' }
                $stream = [IO.File]::Open($path,'CreateNew','Write','None')
                try {
                    $inputStream = $response.GetResponseStream()
                    $buffer = [byte[]]::new(65536)
                    while (($n = $inputStream.Read($buffer,0,$buffer.Length)) -gt 0) {
                        if ($stream.Length + $n -gt 16MB) { throw 'Vendor file exceeds bound.' }
                        $stream.Write($buffer,0,$n)
                    }
                } finally { $stream.Dispose() }
            } finally { $response.Dispose() }
            $scope.ValidateFile($path)
            $lease = [IO.File]::Open($path,'Open','Read','Read')
            $leases.Add($lease)
            $hash = (Get-FileHash -InputStream $lease -Algorithm SHA256).Hash.ToLowerInvariant()
            if ($hash -cne $pin.sha256) { throw "Native image tool SHA-256 mismatch: $($pin.path)" }
        }
        # Run the same image transformation and version probe directly, with all three input handles held.
        $fixture = Join-Path $install 'node_modules/jpegtran-bin/test/fixtures/test.jpg'
        Assert-NoLink $fixture
        [IO.File]::Copy($fixture,(Join-Path $bin 'test.jpg'),$false)
        foreach ($probe in @(@('jpegtran.exe','-copy none -optimize -outfile result.jpg test.jpg'),@('pngquant.exe','--version'))) {
            $start = [Diagnostics.ProcessStartInfo]::new()
            $start.FileName = Join-Path $bin $probe[0]
            $start.WorkingDirectory = $bin
            $start.Arguments = $probe[1]
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.EnvironmentVariables['PATH'] = [Environment]::SystemDirectory
            $scope.ValidateIdentity()
            $process = [Diagnostics.Process]::Start($start)
            try {
                if (!$process.WaitForExit(30000)) { $process.Kill(); $process.WaitForExit(); throw 'Native self-test timed out.' }
                if ($process.ExitCode -ne 0) { throw "Native self-test failed: $($probe[0])" }
            } finally { $process.Dispose() }
        }
        $jpeg = [IO.File]::ReadAllBytes((Join-Path $bin 'result.jpg'))
        if ($jpeg.Length -lt 4 -or $jpeg[0] -ne 255 -or $jpeg[1] -ne 216 -or $jpeg[-2] -ne 255 -or $jpeg[-1] -ne 217) { throw 'JPEG self-test output is invalid.' }
        foreach ($pin in $pins) {
            $destination = Join-Path $install ('node_modules/' + $pin.path)
            Assert-NoLink $destination
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
            [IO.File]::Copy((Join-Path $bin ([IO.Path]::GetFileName($pin.path))),$destination,$false)
        }
    } finally {
        foreach ($lease in $leases) { $lease.Dispose() }
        $scope.Dispose()
    }
}

function Write-Archive([string]$Name, [string[]]$Files) {
    $formulaArchive = $Name -cin @('formula-runtime-1.zip', 'formula-runtime-2.zip')
    if ($formulaArchive -and (!$Files.Count -or $Files.Count -gt 10000)) {
        throw 'Formula runtime archive must contain 1-10000 files.'
    }
    $archivePath = Join-Path $archives $Name
    $compress = {
        param($target)
        $stream = [IO.File]::Open($target, [IO.FileMode]::CreateNew)
        $zip = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
        $expandedBytes = 0L
        try {
            foreach ($file in $Files) {
                $sourcePath = Join-Path $product $file
                if ($formulaArchive) {
                    if (!$file.StartsWith('formula-runtime/node_modules/', [StringComparison]::Ordinal)) {
                        throw "Formula archive contains a path outside node_modules: $file"
                    }
                    $memberSize = (Get-Item -LiteralPath $sourcePath).Length
                    $expandedBytes += $memberSize
                    if ($memberSize -gt 32MB -or $expandedBytes -gt 256MB) {
                        throw 'Formula runtime archive exceeds its expanded member bounds.'
                    }
                }
                $entryPath = if ($formulaArchive) { $file.Substring('formula-runtime/'.Length) } else { $file }
                $entry = $zip.CreateEntry($entryPath, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $inputStream = [IO.File]::OpenRead($sourcePath)
                $outputStream = $entry.Open()
                try { $inputStream.CopyTo($outputStream) }
                finally { $outputStream.Dispose(); $inputStream.Dispose() }
            }
        } finally { $zip.Dispose(); $stream.Dispose() }
    }.GetNewClosure()
    $cacheDecision = 'BUILT'
    if ($Name -ceq 'js-project.zip' -and $archiveCacheWorkspace) {
        $fields = [Collections.Generic.List[string]]::new()
        foreach ($value in @('project-zip-reviewed-partition-v1','win-x64',$formulaLockSha256,$dependencyInputsSha256,$archiveHelperSha256,$Name,$dependencyInputs.builderSha256,$archiveCompressorSha256,[Environment]::Version.ToString())) { $fields.Add($value) }
        foreach ($file in $Files) { $fields.Add($file); $fields.Add($hashes[$file]) }
        $id = Get-FastCacheKey $fields.ToArray()
        $verify = {
            param($archive)
            try {
                $stream = [IO.File]::OpenRead($archive)
                try {
                    $zip = [IO.Compression.ZipArchive]::new($stream,'Read',$true)
                    try {
                        if ($zip.Entries.Count -ne $Files.Count) { return $false }
                        for ($i = 0; $i -lt $Files.Count; $i++) {
                            $f = $Files[$i]; $member = $zip.Entries[$i]
                            $expectedName = if ($formulaArchive) { $f.Substring('formula-runtime/'.Length) } else { $f }
                            $length = ([IO.FileInfo](Join-Path $product $f)).Length
                            if ($member.FullName -cne $expectedName -or $member.Length -ne $length) { return $false }
                            $input = $member.Open(); $digest = [Security.Cryptography.SHA256]::Create()
                            try {
                                $remaining = $length; $buffer = [byte[]]::new(65536)
                                while ($remaining -gt 0) {
                                    $count = $input.Read($buffer,0,[int][Math]::Min($remaining,65536L))
                                    if (!$count) { return $false }
                                    $null = $digest.TransformBlock($buffer,0,$count,$buffer,0)
                                    $remaining -= $count
                                }
                                $null = $digest.TransformFinalBlock([byte[]]@(),0,0)
                                if ($input.ReadByte() -ne -1 -or ([BitConverter]::ToString($digest.Hash)).Replace('-','').ToLowerInvariant() -cne $hashes[$f]) { return $false }
                            } finally { $digest.Dispose(); $input.Dispose() }
                        }
                        return $true
                    } finally { $zip.Dispose() }
                } finally { $stream.Dispose() }
            } catch [IO.InvalidDataException] { return $false }
        }.GetNewClosure()
        $cached = Use-FastPreparedFile -Workspace $archiveCacheWorkspace.Root -Category component-zips -Key $id -Destination $archivePath -Build $compress -Validate $verify
        $cacheDecision = $cached.Status
    } else { & $compress $archivePath }
    $archiveSize = (Get-Item -LiteralPath $archivePath).Length
    if ($formulaArchive -and $archiveSize -gt 64MB) { throw 'Formula runtime archive exceeds its compressed size bound.' }
    Write-Host "NODE_COMPONENT_ZIP $cacheDecision $Name"
    return [ordered]@{ path = $Name; source = "archives/$Name"; files = @($Files)
        size = $archiveSize
        sha256 = (Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash.ToLowerInvariant() }
}

<# .SYNOPSIS Resolves a dependency from the lockfile using Node's nearest node_modules rule. #>
function Resolve-LockPackage([string]$Current, [string]$Name, $Packages) {
    $cursor = $Current
    while ($true) {
        $candidate = "$cursor/node_modules/$Name"
        if ($Packages.ContainsKey($candidate)) { return $candidate }
        $marker = $cursor.LastIndexOf('/node_modules/', [StringComparison]::Ordinal)
        if ($marker -ge 0) {
            $cursor = $cursor.Substring(0, $marker)
            continue
        }
        $candidate = "node_modules/$Name"
        if ($Packages.ContainsKey($candidate)) { return $candidate }
        return $null
    }
}

<# .SYNOPSIS Returns the exact locked package instances reachable from a set of production roots. #>
function Get-LockPackageClosure([string[]]$RootNames, $Packages) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $pending = [Collections.Generic.Stack[string]]::new()
    foreach ($name in $RootNames) {
        $path = Resolve-LockPackage 'node_modules' $name $Packages
        if (!$path) { throw "Production lock is missing root dependency: $name" }
        $pending.Push($path)
    }
    while ($pending.Count) {
        $path = $pending.Pop()
        if (!$seen.Add($path)) { continue }
        $record = $Packages[$path]
        foreach ($field in @('dependencies', 'optionalDependencies')) {
            $propertyGroup = $record.PSObject.Properties[$field]
            if (!$propertyGroup) { continue }
            $group = $propertyGroup.Value
            if (!$group) { continue }
            foreach ($property in $group.PSObject.Properties) {
                $dependency = Resolve-LockPackage $path $property.Name $Packages
                if (!$dependency) { throw "Production lock is missing dependency $($property.Name) of $path" }
                $pending.Push($dependency)
            }
        }
    }
    return ,$seen
}

<# .SYNOPSIS Finds the longest lockfile package path that owns a staged module file. #>
function Get-LockPackageOwner([string]$Relative, [string[]]$PackagePaths) {
    $owner = $null
    foreach ($path in $PackagePaths) {
        $packageRelative = $path.Substring('node_modules/'.Length)
        if (($Relative -ceq $packageRelative -or $Relative.StartsWith($packageRelative + '/', [StringComparison]::Ordinal)) -and
            (!$owner -or $path.Length -gt $owner.Length)) { $owner = $path }
    }
    return $owner
}

<# .SYNOPSIS Reads the owning publisher's pinned payload only when its reviewed inputs still match. #>
function Get-PinnedNodePayload {
    if ($RebuildDependencies) { return $null }
    $workspace = Read-FastPublisherWorkspace
    if (!$workspace) { return $null }
    $cacheRoot = Join-Path $workspace.Root 'node-bundles'
    $pinPath = Join-Path $cacheRoot 'current.json'
    Assert-NoLink $pinPath
    if (![IO.File]::Exists($pinPath)) { return $null }
    Assert-FastPublisherPrivateAcl $cacheRoot
    $pin = Read-FastPublisherJson $pinPath
    if ($pin.schemaVersion -ne 1 -or $pin.root -isnot [string] -or $pin.inventorySha256 -cnotmatch '^[a-f0-9]{64}$') {
        throw 'Invalid pinned Node payload descriptor.'
    }
    $root = Resolve-FastPublisherPath $pin.root
    if (!(Test-FastPublisherWithin $root $cacheRoot) -or $root -ieq $cacheRoot -or
        (Test-FastPublisherWithin $OutputRoot $root) -or (Test-FastPublisherWithin $root $OutputRoot)) {
        throw 'Pinned Node payload must be separate from output and inside the publisher node-bundles directory.'
    }
    Assert-FastPublisherPrivateAcl $root
    $inventoryPath = Join-Path $root 'inventory.json'
    Assert-NoLink $inventoryPath
    Assert-FastPublisherPrivateAcl $inventoryPath
    $stream = [IO.File]::Open($inventoryPath, 'Open', 'Read', 'Read')
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        if ($stream.Length -le 0 -or $stream.Length -gt 16MB) { throw 'Pinned Node inventory exceeds its size limit.' }
        $hash = ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace('-', '').ToLowerInvariant()
        if ($hash -cne $pin.inventorySha256) { throw 'Pinned Node inventory SHA-256 changed.' }
        $stream.Position = 0
        $reader = [IO.StreamReader]::new($stream, [Text.UTF8Encoding]::new($false, $true), $true)
        try { $value = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    } finally { $sha.Dispose(); $stream.Dispose() }
    if ($value.schemaVersion -ne 1 -or !$value.PSObject.Properties['dependencyInputsSha256'] -or
        $value.dependencyInputsSha256 -cne $dependencyInputsSha256 -or $value.nodeVersion -cne $nodeVersion) {
        throw 'Pinned Node dependency inputs changed. Review and rebuild with -RebuildDependencies, verify, then replace the publisher pin.'
    }
    if (![IO.Path]::GetFullPath($value.productRoot).TrimEnd('\').Equals((Join-Path $root 'product'), [StringComparison]::OrdinalIgnoreCase) -or
        @($value.paths).Count -lt 1 -or @($value.paths).Count -gt 50000 -or @($value.archives).Count -ne 5) {
        throw 'Invalid pinned Node payload inventory.'
    }
    if (!$value.PSObject.Properties['formulaRuntime']) {
        throw 'Pinned Node Formula closure differs from the reviewed lock graph.'
    }
    $pinnedFormulaPaths = [string[]]@($value.formulaRuntime.packagePaths)
    $pinnedFormulaExclusive = [string[]]@($value.formulaRuntime.exclusivePackagePaths)
    $pinnedFormulaShared = [string[]]@($value.formulaRuntime.sharedPackagePaths)
    [Array]::Sort($pinnedFormulaPaths, [StringComparer]::Ordinal)
    [Array]::Sort($pinnedFormulaExclusive, [StringComparer]::Ordinal)
    [Array]::Sort($pinnedFormulaShared, [StringComparer]::Ordinal)
    if ($value.formulaRuntime.version -cne $script:formulaRuntimeVersion -or
        ($pinnedFormulaPaths -join "`n") -cne ($script:formulaPackagePaths -join "`n") -or
        ($pinnedFormulaExclusive -join "`n") -cne ($script:formulaExclusivePackagePaths -join "`n") -or
        ($pinnedFormulaShared -join "`n") -cne ($script:formulaSharedPackagePaths -join "`n")) {
        throw 'Pinned Node Formula closure differs from the reviewed lock graph.'
    }
    return $value
}

<# .SYNOPSIS Restores the pinned Node archives, preserving their exact bytes and expanded file hashes. #>
function Restore-NodeDependencyPayload($Inventory) {
    $root = Split-Path -Parent $Inventory.productRoot
    $records = @()
    foreach ($name in @('node-runtime.zip', 'js-dependencies.zip', 'formula-runtime-1.zip', 'formula-runtime-2.zip')) {
        $formulaArchive = $name -cin @('formula-runtime-1.zip', 'formula-runtime-2.zip')
        $record = @($Inventory.archives | Where-Object { $_.path -ceq $name })
        if ($record.Count -ne 1) { throw 'Pinned Node archive ownership is invalid.' }
        $archive = $record[0]
        if ($archive.source -cne "archives/$name" -or $archive.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
            $archive.size -le 0 -or $archive.size -gt $(if ($formulaArchive) { 64MB } else { 1GB }) -or
            @($archive.files).Count -lt 1 -or ($formulaArchive -and @($archive.files).Count -gt 10000)) {
            throw 'Pinned Node archive metadata is invalid.'
        }
        $source = Join-Path $root $archive.source
        $target = Join-Path $archives $name
        Assert-NoLink $source
        [IO.File]::Copy($source, $target, $false)
        if ((Get-Item -LiteralPath $target).Length -ne $archive.size -or
            (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash.ToLowerInvariant() -cne $archive.sha256) {
            throw "Pinned Node archive changed: $name"
        }
        foreach ($path in $archive.files) {
            $prefix = if ($name -ceq 'node-runtime.zip') { 'runtimes/node-win-x64/' }
                elseif ($formulaArchive) { 'formula-runtime/node_modules/' }
                else { 'fastjs-runtime/node_modules/' }
            if (!$path.StartsWith($prefix, [StringComparison]::Ordinal) -or
                !$Inventory.hashes.PSObject.Properties[$path] -or $Inventory.hashes.$path -cnotmatch '^[a-f0-9]{64}$') {
                throw 'Pinned Node file ownership or hash is invalid.'
            }
            Copy-Target (Join-Path $Inventory.productRoot $path) $path
            $script:reusedHashes.Add($path, [string]$Inventory.hashes.$path)
        }
        $records += $archive
    }
    return $records
}

$RuntimeRoot = [IO.Path]::GetFullPath($RuntimeRoot).TrimEnd('\', '/')
$StarterRoot = [IO.Path]::GetFullPath($StarterRoot).TrimEnd('\', '/')
$NodeExePath = [IO.Path]::GetFullPath($NodeExePath)
$OutputRoot = [IO.Path]::GetFullPath($OutputRoot).TrimEnd('\', '/')
foreach ($inputPath in @($RuntimeRoot, $StarterRoot, $NodeExePath, $OutputRoot)) { Assert-NoLink $inputPath }
if (Test-Path -LiteralPath $OutputRoot) { throw 'OutputRoot must be a fresh, nonexisting isolated directory.' }
$webFiles = @(Get-ConfigurationWebFiles)
$crt = Get-NodeCrt
foreach ($sourceRoot in @($RuntimeRoot, $StarterRoot, [IO.Path]::GetDirectoryName($NodeExePath))) {
    if ($OutputRoot.Equals($sourceRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $OutputRoot.StartsWith($sourceRoot + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'OutputRoot must be outside source and Node installation directories.'
    }
}
if (!$DependencyLockPath) { $DependencyLockPath = Join-Path $RuntimeRoot 'release/npm-lock.json' }
if (!$NpmCliPath) { $NpmCliPath = Join-Path ([IO.Path]::GetDirectoryName($NodeExePath)) 'node_modules/npm/bin/npm-cli.js' }
foreach ($inputPath in @($DependencyLockPath, $NpmCliPath)) {
    Assert-NoLink $inputPath
    if (![IO.File]::Exists($inputPath)) { throw "Missing Node packaging input: $inputPath" }
}
$nodeVersion = Invoke-Node @('--version') $RuntimeRoot
$platform = Invoke-Node @('-p', "process.platform + '/' + process.arch") $RuntimeRoot
if ($platform -ne 'win32/x64' -or $nodeVersion -notmatch '^v\d+\.\d+\.\d+$' -or
    [version]$nodeVersion.Substring(1) -lt [version]'24.19.0') { throw 'Node payload requires Node >= 24.19.0 for Windows x64.' }
if (!$NodeLicensePath) { $NodeLicensePath = Join-Path $RuntimeRoot "release/node-$nodeVersion-LICENSE.txt" }
Assert-NoLink $NodeLicensePath
if (![IO.File]::Exists($NodeLicensePath) -or (Get-Item -LiteralPath $NodeLicensePath).Length -eq 0) {
    throw "Missing full Node redistribution license: $NodeLicensePath"
}

$manifest = Get-Content -LiteralPath (Join-Path $RuntimeRoot 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$lockJson = Get-Content -LiteralPath $DependencyLockPath -Raw -Encoding UTF8
# PowerShell 5.1 PSCustomObject cannot represent npm's empty root-package key.
$lock = [regex]::Replace($lockJson, '(?m)^(\s*)"":', '$1"__root":') | ConvertFrom-Json
if ($lock.lockfileVersion -ne 3 -or $lock.name -ne $manifest.name -or $lock.version -ne $manifest.version -or
    (($lock.packages.__root.dependencies | ConvertTo-Json -Compress) -ne ($manifest.dependencies | ConvertTo-Json -Compress))) {
    throw 'Production lock does not match package.json; refresh and review release/npm-lock.json.'
}
foreach ($package in $lock.packages.PSObject.Properties) {
    if ($package.Name -eq '__root') { continue }
    if (!$package.Name.StartsWith('node_modules/')) { throw "Dependency is outside node_modules: $($package.Name)" }
    Assert-TargetPath ('fastjs-runtime/' + $package.Name + '/package.json')
    $record = $package.Value
    if ($record.PSObject.Properties.Name -contains 'dev' -and $record.dev) { throw "Development dependency in production lock: $($package.Name)" }
    $url = [Uri]$record.resolved
    if (!$record.integrity -or !$url.IsAbsoluteUri -or $url.Scheme -cne 'https' -or $url.UserInfo -or !$url.IsDefaultPort -or
        $url.Host -cnotin @('registry.npmjs.org','registry.npmmirror.com','repo.huaweicloud.com','registry.npm.taobao.org')) {
        throw "Unpinned or unreviewed dependency URL: $($package.Name)"
    }
    # Retired mirrors used a different URL layout. npm still verifies the original lock integrity on every tarball.
    $name = $package.Name.Substring($package.Name.LastIndexOf('node_modules/', [StringComparison]::Ordinal) + 'node_modules/'.Length)
    $version = [string]$record.version
    if ($name -cnotmatch '^(?:@[a-zA-Z0-9._-]+/)?[a-zA-Z0-9._-]+$' -or $version -cnotmatch '^[0-9][0-9A-Za-z.+-]*$' -or
        ($record.PSObject.Properties['name'] -and $record.name -cne $name)) { throw "Unexpected dependency identity: $($package.Name)" }
    $leaf = $name.Substring($name.LastIndexOf('/') + 1)
    $record.resolved = 'https://registry.npmjs.org/' + $name + '/-/' + $leaf + '-' + [Uri]::EscapeDataString($version) + '.tgz'
}
$lockPackages = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::Ordinal)
foreach ($package in $lock.packages.PSObject.Properties) {
    if ($package.Name -ne '__root') { $lockPackages.Add($package.Name, $package.Value) }
}
$rootNames = [Collections.Generic.List[string]]::new()
foreach ($field in @('dependencies', 'optionalDependencies')) {
    $propertyGroup = $lock.packages.__root.PSObject.Properties[$field]
    if (!$propertyGroup) { continue }
    $group = $propertyGroup.Value
    if ($group) { foreach ($property in $group.PSObject.Properties) { $rootNames.Add($property.Name) } }
}
if (!$rootNames.Contains('mathjax-node')) { throw 'The pinned Formula wrapper must remain in the production lock as a lazy optional root.' }
$baseRootNames = [string[]]@($rootNames | Where-Object { $_ -cne 'mathjax-node' })
$baseClosure = Get-LockPackageClosure $baseRootNames $lockPackages
$formulaClosure = Get-LockPackageClosure @('mathjax-node') $lockPackages
$formulaExclusive = [string[]]@($formulaClosure | Where-Object { !$baseClosure.Contains($_) })
$formulaShared = [string[]]@($formulaClosure | Where-Object { $baseClosure.Contains($_) })
$formulaLockSha256 = (Get-FileHash -LiteralPath $DependencyLockPath -Algorithm SHA256).Hash.ToLowerInvariant()
Assert-ReviewedFormulaPackagePartition $formulaLockSha256 $formulaExclusive $formulaShared
if ($formulaClosure.Count -ne 100 -or
    $lockPackages['node_modules/mathjax-node'].version -cne '2.1.1' -or
    $lockPackages['node_modules/jsdom'].version -cne '11.12.0' -or
    $lockPackages['node_modules/mathjax'].version -cne '2.7.9') {
    throw 'The pinned Formula dependency closure changed; review the optional package and its shared base dependencies.'
}
$script:formulaPackagePaths = [string[]]@($formulaClosure)
[Array]::Sort($script:formulaPackagePaths, [StringComparer]::Ordinal)
[Array]::Sort($formulaExclusive, [StringComparer]::Ordinal)
[Array]::Sort($formulaShared, [StringComparer]::Ordinal)
$script:formulaExclusivePackagePaths = $formulaExclusive
$script:formulaSharedPackagePaths = $formulaShared
$script:formulaRuntimeVersion = 'mathjax-node-2.1.1_jsdom-11.12.0_mathjax-2.7.9'

$nativePinsPath = Join-Path $RuntimeRoot 'release/native-binaries.json'
Assert-NoLink $nativePinsPath
$dependencyFiles = [ordered]@{
    productionLockSha256 = $DependencyLockPath
    nativeBinariesSha256 = $nativePinsPath
    nodeSha256 = $NodeExePath
    nodeLicenseSha256 = $NodeLicensePath
    crtSha256 = $crt.source
    builderSha256 = Join-Path $PSScriptRoot 'build-node-payload.ps1'
}
$dependencyInputs = [ordered]@{}
foreach ($entry in $dependencyFiles.GetEnumerator()) {
    Assert-NoLink $entry.Value
    $dependencyInputs[$entry.Key] = (Get-FileHash -LiteralPath $entry.Value -Algorithm SHA256).Hash.ToLowerInvariant()
}
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $dependencyInputsSha256 = ([BitConverter]::ToString($sha.ComputeHash(
        [Text.Encoding]::UTF8.GetBytes(($dependencyInputs | ConvertTo-Json -Compress))))).Replace('-', '').ToLowerInvariant()
} finally { $sha.Dispose() }
$cachedInventory = Get-PinnedNodePayload
$archiveCacheWorkspace = Read-FastPublisherWorkspace
$cacheHelper = Join-Path $PSScriptRoot 'VerifiedPublisherCache.ps1'
. $cacheHelper
$archiveHelperSha256 = (Get-FileHash -LiteralPath $cacheHelper).Hash.ToLowerInvariant()
$archiveCompressorSha256 = (Get-FileHash -LiteralPath ([IO.Compression.ZipArchive].Assembly.Location)).Hash.ToLowerInvariant()


$product = Join-Path $OutputRoot 'product'
$archives = Join-Path $OutputRoot 'archives'
$install = Join-Path $OutputRoot 'npm-install'
foreach ($directory in @($product, $archives, $install)) { [void][IO.Directory]::CreateDirectory($directory) }
$utf8 = [Text.UTF8Encoding]::new($false)
$manifest.PSObject.Properties.Remove('devDependencies')
$manifest.PSObject.Properties.Remove('scripts')
[IO.File]::WriteAllText((Join-Path $install 'package.json'), ($manifest | ConvertTo-Json -Depth 20) + "`n", $utf8)
$stagingLock = [regex]::Replace(($lock | ConvertTo-Json -Depth 50), '(?m)^(\s*)"__root":', '$1"":')
[IO.File]::WriteAllText((Join-Path $install 'package-lock.json'), $stagingLock, $utf8)
if (!$cachedInventory) {
    $npmArgs = @($NpmCliPath, 'ci', '--omit=dev', '--include=optional', '--ignore-scripts', '--no-audit', '--no-fund', '--global=false')
    if ($NpmOffline) { $npmArgs += '--offline' }
    Write-Verbose (Invoke-Node $npmArgs $install)
    Install-VerifiedImageTools
    $nativeRecords = Get-Content -LiteralPath $nativePinsPath -Raw -Encoding UTF8 | ConvertFrom-Json
    foreach ($record in $nativeRecords) {
        Assert-TargetPath ('fastjs-runtime/node_modules/' + $record.path)
        $nativeFile = Join-Path $install ('node_modules/' + $record.path)
        Assert-NoLink $nativeFile
        if ((Get-FileHash -LiteralPath $nativeFile -Algorithm SHA256).Hash.ToLowerInvariant() -ne $record.sha256) {
            throw "Unexpected downloaded native image tool: $($record.path)"
        }
    }
}

$script:seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$script:reusedHashes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($file in $webFiles) {
    $relative = 'fastjs-runtime/config-web-dist/' + $file.path
    Copy-Target $file.source $relative
    if ((Get-FileHash -LiteralPath (Join-Path $product $relative) -Algorithm SHA256).Hash -cne $file.sha256) {
        throw "Configuration UI changed while the payload was being prepared: $($file.path)"
    }
}
if (!$cachedInventory) {
    Copy-Target $NodeExePath 'runtimes/node-win-x64/node.exe'
    Copy-Target $NodeLicensePath 'runtimes/node-win-x64/LICENSE.txt'
}
foreach ($file in @('fast.js', 'bridge-version.json')) { Copy-Target (Join-Path $RuntimeRoot $file) "fastjs-runtime/$file" }
Copy-Target (Join-Path $install 'package.json') 'fastjs-runtime/package.json'
$runtimeDirs = @('api', 'clipboard-cmd', 'cmd', 'code', 'copy', 'handlers', 'hotkey', 'input', 'node-init', 'on-input', 'request', 'socket-browser', 'utils', 'proto')
$personalFiles = @('api/copy.js', 'api/brightness.js', 'api/ipad-task.js', 'api/ipad-task-return.js', 'clipboard-cmd/text/to-ipad.js', 'socket-browser/cmds.js')
foreach ($directory in $runtimeDirs) {
    $source = Join-Path $RuntimeRoot $directory
    # An empty on-input extension directory is omitted by file-only source snapshots.
    if ($directory -eq 'on-input' -and !(Test-Path -LiteralPath $source -ErrorAction Stop)) { continue }
    foreach ($file in Get-SourceFiles $source) {
        $relative = $file.Substring($RuntimeRoot.Length + 1).Replace('\', '/')
        if ($relative -match '(^|/)(?:\.[^/]+|dev|test|tests|__tests__|watch|logs?|data|temp|cache)(/|$)' -or
            $relative -match '\.(?:test|spec|check)\.[cm]?[jt]sx?$' -or $relative -match '^input/0-project/' -or
            $personalFiles -contains $relative -or $relative -notmatch '\.(?:[cm]?js|json|ya?ml|proto|d\.ts)$') { continue }
        Copy-Target $file "fastjs-runtime/$relative"
    }
}
# Check the staged encryption implementation before it can enter a payload archive.
Assert-NoLink $ContentEncryptionCheckPath
if (![IO.File]::Exists($ContentEncryptionCheckPath)) { throw 'The private content-encryption compatibility check is required.' }
Write-Output (Invoke-Node @($ContentEncryptionCheckPath, (Join-Path $product 'fastjs-runtime')) $RuntimeRoot)
# Only the reusable user-project watcher is needed from the developer watch tree.
Copy-Target (Join-Path $RuntimeRoot 'watch/fast-watch.js') 'fastjs-runtime/utils/project-watch.js'
Copy-Target (Join-Path $RuntimeRoot 'timer/clear-log.js') 'fastjs-runtime/timer/clear-log.js'
foreach ($file in @('fast.js', 'package.json', 'README.md', 'jsconfig.json', 'fastjs.d.ts', 'utils/f.js', 'cmd/hello.js', 'cmd/demo.js')) {
    Copy-Target (Join-Path $StarterRoot $file) "fastjs/$file"
}
$starterPackage = Get-Content -LiteralPath (Join-Path $product 'fastjs/package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$starterPackage.PSObject.Properties.Remove('dependencies')
# This is the neutral installed library's stable identity, never an execution grant.
$starterIdentity = 'cc1aabf8-0941-4531-b56f-1f9e75a75573'
$runtimePackage = Get-Content -LiteralPath (Join-Path $product 'fastjs-runtime/package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($runtimePackage.fastgoto.libraryId -eq $starterIdentity) { throw 'Starter and runtime library identities must differ.' }
if (!$starterPackage.PSObject.Properties['fastgoto']) { $starterPackage | Add-Member -NotePropertyName fastgoto -NotePropertyValue ([pscustomobject]@{}) }
if ($starterPackage.fastgoto.PSObject.Properties['libraryId'] -and $starterPackage.fastgoto.libraryId -cne $starterIdentity) {
    throw 'The neutral starter has an unexpected library identity.'
}
$starterPackage.fastgoto | Add-Member -NotePropertyName libraryId -NotePropertyValue $starterIdentity -Force
[IO.File]::WriteAllText((Join-Path $product 'fastjs/package.json'), ($starterPackage | ConvertTo-Json -Depth 20) + "`n", $utf8)

if ($cachedInventory) {
    $dependencyRecords = @(Restore-NodeDependencyPayload $cachedInventory)
} else {
    $dependencies = Join-Path $install 'node_modules'
    $momentRoot = Join-Path $dependencies 'moment'
    $momentPackage = Get-Content -LiteralPath (Join-Path $momentRoot 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $momentMin = Join-Path $momentRoot 'min/moment.min.js'
    Assert-NoLink $momentMin
    if ($momentPackage.version -cne '2.24.0' -or $momentPackage.main -cne './moment.js' -or
        (Get-FileHash -LiteralPath $momentMin -Algorithm SHA256).Hash.ToLowerInvariant() -cne 'e22419e8154be2a34a950dbb4c4c448413751c53ef02f00c6c56af28aa2c4964') {
        throw 'Review the official Moment minified distribution before changing its production layout.'
    }
    $lodashRoot = Join-Path $dependencies 'lodash'
    $lodashPackage = Get-Content -LiteralPath (Join-Path $lodashRoot 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    $lodashMin = Join-Path $lodashRoot 'lodash.min.js'
    Assert-NoLink $lodashMin
    if ($lodashPackage.version -cne '4.17.21' -or $lodashPackage.main -cne 'lodash.js' -or
        (Get-FileHash -LiteralPath $lodashMin -Algorithm SHA256).Hash.ToLowerInvariant() -cne 'a9705dfc47c0763380d851ab1801be6f76019f6b67e40e9b873f8b4a0603f7a9') {
        throw 'Review the official Lodash minified distribution before changing its production entry.'
    }
    $mathjaxRoot = Join-Path $dependencies 'mathjax'
    $mathjaxVersion = (Get-Content -LiteralPath (Join-Path $mathjaxRoot 'package.json') -Raw -Encoding UTF8 | ConvertFrom-Json).version
    if ($mathjaxVersion -cne '2.7.9') { throw 'Review the paired MathJax distributions before changing their production layout.' }
    $mathjaxCompressed = 0
    $allLockPackagePaths = [string[]]@($lockPackages.Keys)
    foreach ($file in Get-SourceFiles $dependencies) {
        $relative = $file.Substring($dependencies.Length + 1).Replace('\', '/')
        if ($relative -match '(^|/)(?:\.bin|\.git[^/]*|\.github|test|tests|__tests__|examples)(/|$)' -or
            $relative -match '\.(?:test|spec|check)\.[cm]?[jt]sx?$' -or
            $relative -match '^\.package-lock\.json$' -or $relative -match '\.(?:py|pyc|pyo)$') { continue }
        # Keep the source-map libraries, declarations and assets; only JavaScript debug sidecars are omitted.
        if ($relative -match '\.[cm]?js\.map$') { continue }
        # Node loads gRPC's compiled build/src tree; its TypeScript sources are not runtime inputs.
        if ($relative -match '^@grpc/grpc-js/src/.+\.ts$') { continue }
        if ($relative -match '^mathjax-node/(?:package-lock\.json|\.npmignore|\.travis\.yml)$') { continue }
        if ($relative.StartsWith('mathjax/') -and $relative -notmatch '^mathjax/(?:unpacked/|package\.json$|LICENSE$|README\.md$)') { continue }
        if ($relative.StartsWith('moment/') -and $relative -notmatch '^moment/(?:locale/[^/]+\.js|moment\.d\.ts|package\.json|LICENSE|README\.md)$' -and
            $relative -cne 'moment/moment.js') { continue }
        $packageOwner = Get-LockPackageOwner $relative $allLockPackagePaths
        if (!$packageOwner) { throw "Staged dependency file is outside the production lock: $relative" }
        if ($relative.StartsWith('mathjax/unpacked/')) {
            $mathjaxPath = $relative.Substring('mathjax/unpacked/'.Length)
            # Combined configs embed extra components; retain those loaders and every original resource path.
            if (!$mathjaxPath.StartsWith('config/') -and $mathjaxPath.EndsWith('.js')) {
                $packed = Join-Path $mathjaxRoot $mathjaxPath
                if ([IO.File]::Exists($packed) -and (Get-Item -LiteralPath $packed).Length -lt (Get-Item -LiteralPath $file).Length) {
                    $file = $packed
                    $mathjaxCompressed++
                }
            }
        }
        # Keep Moment's Node entry and lazy locales together, using the same-version official minified core.
        if ($relative -ceq 'moment/moment.js') { $file = $momentMin }
        # Lodash/fp needs lodash.min.js; retain it and all method modules alongside the compressed main entry.
        if ($relative -ceq 'lodash/lodash.js') { $file = $lodashMin }
        $isFormulaPackage = $formulaClosure.Contains($packageOwner)
        if ($isFormulaPackage) {
            if ($relative -match '(?i)\.(?:node|dll|exe|so|dylib)$') { throw "Formula runtime cannot contain native code: $relative" }
            Copy-Target $file "formula-runtime/node_modules/$relative"
            if ($baseClosure.Contains($packageOwner)) { Copy-Target $file "fastjs-runtime/node_modules/$relative" }
        } else {
            Copy-Target $file "fastjs-runtime/node_modules/$relative"
        }
    }
    if ($mathjaxCompressed -ne 1214) { throw 'MathJax paired production files differ from the reviewed distribution.' }
    # Source/bundler metadata must not advertise files omitted from the Node-only distribution.
    foreach ($runtimePrefix in @('fastjs-runtime', 'formula-runtime')) {
        $momentPackagePath = Join-Path $product "$runtimePrefix/node_modules/moment/package.json"
        if (![IO.File]::Exists($momentPackagePath)) { continue }
        $stagedMoment = Get-Content -LiteralPath $momentPackagePath -Raw -Encoding UTF8 | ConvertFrom-Json
        foreach ($field in @('jsnext:main', 'ender', 'dojoBuild', 'jspm', 'spm', 'scripts', 'devDependencies')) {
            $stagedMoment.PSObject.Properties.Remove($field)
        }
        [IO.File]::WriteAllText($momentPackagePath, ($stagedMoment | ConvertTo-Json -Depth 20) + "`n", $utf8)
    }
    if (@($script:seen | Where-Object { $_.StartsWith('fastjs-runtime/node_modules/moment/') }).Count -ne 132) {
        throw 'Moment production layout must retain its core, all 127 locales, typings, package metadata and notices.'
    }
    Copy-Target $crt.source 'fastjs-runtime/node_modules/pngquant-bin/vendor/vcruntime140.dll'
    if ((Get-FileHash -LiteralPath (Join-Path $product 'fastjs-runtime/node_modules/pngquant-bin/vendor/vcruntime140.dll') -Algorithm SHA256).Hash.ToLowerInvariant() -cne $CrtSha256) {
        throw 'Node CRT changed while the payload was being prepared.'
    }
    # MathJax's package entry must follow the retained unpacked distribution.
    $mathjaxPackageFile = Join-Path $product 'formula-runtime/node_modules/mathjax/package.json'
    $mathjaxPackage = Get-Content -LiteralPath $mathjaxPackageFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $mathjaxPackage.main = './unpacked/MathJax.js'
    [IO.File]::WriteAllText($mathjaxPackageFile, ($mathjaxPackage | ConvertTo-Json -Depth 20) + "`n", $utf8)
    # pn 1.1.0's legacy constant getters emit DEP0176 on Node 24; keep their identical supported values.
    foreach ($runtimePrefix in @('fastjs-runtime', 'formula-runtime')) {
        $pnFile = Join-Path $product "$runtimePrefix/node_modules/pn/fs.js"
        if (![IO.File]::Exists($pnFile)) { continue }
        if ((Get-FileHash -LiteralPath $pnFile -Algorithm SHA256).Hash.ToLowerInvariant() -cne '33b0c01a30db1d4bb7cc0d3caadfe7edb94582e8ec73d3225e4bdccec70a4e63') {
            throw 'Review the pinned pn filesystem wrapper before updating its Node constants.'
        }
        $pnSource = [IO.File]::ReadAllText($pnFile)
        foreach ($name in @('F_OK', 'R_OK', 'W_OK', 'X_OK')) { $pnSource = $pnSource.Replace('value: fs.' + $name + ' }', 'value: fs.constants.' + $name + ' }') }
        [IO.File]::WriteAllText($pnFile, $pnSource, $utf8)
    }
}
foreach ($required in @('fastjs-runtime/node_modules/@img/sharp-win32-x64/lib/sharp-win32-x64.node',
    'formula-runtime/node_modules/mathjax/unpacked/extensions/Safe.js',
    'formula-runtime/node_modules/mathjax/unpacked/jax/output/SVG/fonts/Gyre-Termes/fontdata.js',
    'formula-runtime/node_modules/cssstyle/package.json')) {
    if (!$script:seen.Contains($required)) { throw "Missing required production dependency: $required" }
}

$paths = [string[]]@($script:seen)
[Array]::Sort($paths, [StringComparer]::Ordinal)
$hashes = [ordered]@{}
foreach ($file in $paths) {
    $hashes[$file] = (Get-FileHash -LiteralPath (Join-Path $product $file) -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($script:reusedHashes.ContainsKey($file) -and $hashes[$file] -cne $script:reusedHashes[$file]) {
        throw "Pinned Node product file changed: $file"
    }
}
if (!$cachedInventory) {
    $formulaPaths = [string[]]@($paths | Where-Object { $_.StartsWith('formula-runtime/node_modules/', [StringComparison]::Ordinal) })
    [Array]::Sort($formulaPaths, [StringComparer]::Ordinal)
    $formulaParts = @([Collections.Generic.List[string]]::new(), [Collections.Generic.List[string]]::new())
    for ($index = 0; $index -lt $formulaPaths.Length; $index++) { $formulaParts[$index % 2].Add($formulaPaths[$index]) }
    $dependencyRecords = @(
        (Write-Archive 'node-runtime.zip' @($paths | Where-Object { $_.StartsWith('runtimes/node-win-x64/') })),
        (Write-Archive 'js-dependencies.zip' @($paths | Where-Object { $_.StartsWith('fastjs-runtime/node_modules/') })),
        (Write-Archive 'formula-runtime-1.zip' $formulaParts[0].ToArray()),
        (Write-Archive 'formula-runtime-2.zip' $formulaParts[1].ToArray())
    )
}
$formulaRecords = @($dependencyRecords | Where-Object { $_.path -cin @('formula-runtime-1.zip', 'formula-runtime-2.zip') })
$formulaFileCount = 0
$formulaExpandedBytes = 0L
foreach ($record in $formulaRecords) {
    foreach ($path in $record.files) {
        $length = (Get-Item -LiteralPath (Join-Path $product $path)).Length
        if ($length -gt 32MB) { throw 'Formula runtime member exceeds its size bound.' }
        $formulaExpandedBytes += $length
        $formulaFileCount++
    }
}
if ($formulaRecords.Count -ne 2 -or ($formulaRecords | ForEach-Object { [long]$_.size } | Measure-Object -Sum).Sum -gt 64MB -or
    $formulaFileCount -lt 2 -or $formulaFileCount -gt 10000 -or $formulaExpandedBytes -gt 256MB) {
    throw 'Formula runtime parts exceed their combined transport or expansion bounds.'
}
$records = @($dependencyRecords) + @(
    Write-Archive 'js-project.zip' @($paths | Where-Object {
        !$_.StartsWith('runtimes/') -and !$_.StartsWith('fastjs-runtime/node_modules/') -and !$_.StartsWith('formula-runtime/')
    })
)
foreach ($entry in $dependencyFiles.GetEnumerator()) {
    Assert-NoLink $entry.Value
    if ((Get-FileHash -LiteralPath $entry.Value -Algorithm SHA256).Hash.ToLowerInvariant() -cne $dependencyInputs[$entry.Key]) {
        throw 'Node dependency inputs changed during packaging.'
    }
}
$dependencySource = if ($cachedInventory) { 'pinned' } else { 'rebuilt' }
$inventory = [ordered]@{ schemaVersion = 1; nodeVersion = $nodeVersion; crt = $crt; productRoot = $product; paths = @($paths); hashes = $hashes; archives = $records
    formulaRuntime = [ordered]@{ version = $script:formulaRuntimeVersion; packagePaths = @($script:formulaPackagePaths)
        exclusivePackagePaths = @($formulaExclusive); sharedPackagePaths = @($formulaShared) }
    dependencyInputs = $dependencyInputs; dependencyInputsSha256 = $dependencyInputsSha256; dependencySource = $dependencySource }
[IO.File]::WriteAllText((Join-Path $OutputRoot 'inventory.json'), ($inventory | ConvertTo-Json -Depth 30) + "`n", $utf8)
# This is the fresh staging directory created above, never a development tree.
$installFull = [IO.Path]::GetFullPath($install)
if (!$installFull.StartsWith($OutputRoot + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe npm staging cleanup target.' }
Assert-NoLink $installFull
Remove-Item -LiteralPath $installFull -Recurse -Force
Write-Output "Node payload: $($paths.Count) files, maximum target path $((($paths | ForEach-Object { $_.Length }) | Measure-Object -Maximum).Maximum) characters"
Write-Output "Node dependency source: $dependencySource"
foreach ($archive in $records) { Write-Output "$($archive.path): $((Get-Item -LiteralPath (Join-Path $archives $archive.path)).Length) bytes" }
Write-Output (Join-Path $OutputRoot 'inventory.json')
