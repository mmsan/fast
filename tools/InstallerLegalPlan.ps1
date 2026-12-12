<# .SYNOPSIS Validates the exact document fields shared by the publisher and signed feed composer. #>
function Assert-FastInstallerLegalFields($Value, [string[]]$Expected, [string]$Label) {
    if ($Value -isnot [pscustomobject]) { throw "$Label must be a JSON object." }
    $actual = @($Value.PSObject.Properties.Name)
    if ($actual.Count -ne $Expected.Count -or @($Expected | Where-Object { $_ -cnotin $actual }).Count) {
        throw "$Label has unexpected or missing fields."
    }
}

<# .SYNOPSIS Validates both complete agreement documents and preserves their exact text. #>
function ConvertTo-FastInstallerLegalDocuments($Documents) {
    Assert-FastInstallerLegalFields $Documents @('terms', 'privacy') 'Installer legal documents'
    $result = [ordered]@{}
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    foreach ($name in @('terms', 'privacy')) {
        $document = $Documents.$name
        Assert-FastInstallerLegalFields $document @('version', 'text') "Installer legal plan $name"
        if ($document.version -isnot [string] -or
            $document.version -cnotmatch '\Av(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})\.(?:0|[1-9][0-9]{0,5})\z' -or
            $document.text -isnot [string] -or [string]::IsNullOrWhiteSpace($document.text) -or
            $document.text.Length -gt 256KB -or $document.text -match '[\x00-\x08\x0B\x0C\x0E-\x1F\x7F-\x9F]') {
            throw "Installer legal plan $name document is invalid."
        }
        try { $textBytes = $utf8.GetByteCount($document.text) }
        catch { throw "Installer legal plan $name contains invalid Unicode." }
        if ($textBytes -gt 256KB) { throw "Installer legal plan $name exceeds 256 KiB of UTF-8." }
        $result[$name] = [ordered]@{ version = [string]$document.version; text = [string]$document.text }
    }
    return $result
}

<# .SYNOPSIS Validates and normalizes the bounded, versioned agreement documents and optional Setup binding. #>
function ConvertTo-FastInstallerLegalPlan($Plan, [switch]$IncludeSetupHash) {
    $regional = $Plan -is [pscustomobject] -and $Plan.PSObject.Properties['regions']
    $fields = if ($regional) { @('generation', 'regions') } else { @('generation', 'terms', 'privacy') }
    $unified = $Plan -is [pscustomobject] -and $Plan.PSObject.Properties['unified']
    if ($unified) {
        if (!$regional -or $Plan.unified -isnot [bool] -or !$Plan.unified) {
            throw 'Unified installer legal plans require unified=true and both compatibility slots.'
        }
        $fields += 'unified'
    }
    if ($IncludeSetupHash) { $fields += 'setupSha256' }
    Assert-FastInstallerLegalFields $Plan $fields 'Installer legal plan'
    if (($Plan.generation -isnot [int] -and $Plan.generation -isnot [long]) -or
        $Plan.generation -lt 1 -or $Plan.generation -gt [int]::MaxValue) {
        throw 'Installer legal plan generation must be a positive 32-bit integer.'
    }
    $result = [ordered]@{ generation = [int]$Plan.generation }
    if ($IncludeSetupHash) {
        if ($Plan.setupSha256 -isnot [string] -or $Plan.setupSha256 -cnotmatch '\A[a-f0-9]{64}\z') {
            throw 'Installer legal plan Setup digest is invalid.'
        }
        $result['setupSha256'] = [string]$Plan.setupSha256
    }
    if (!$regional) {
        $documents = ConvertTo-FastInstallerLegalDocuments ([pscustomobject]@{ terms = $Plan.terms; privacy = $Plan.privacy })
        $result['terms'] = $documents.terms
        $result['privacy'] = $documents.privacy
        return $result
    }
    $regions = @('cn', 'global')
    $localeNames = @('en', 'zh-CN', 'zh-TW', 'ja', 'ko', 'es', 'de', 'fr')
    Assert-FastInstallerLegalFields $Plan.regions $regions 'Installer legal regions'
    $result['regions'] = [ordered]@{}
    foreach ($region in $regions) {
        $bundle = $Plan.regions.$region
        Assert-FastInstallerLegalFields $bundle @('locales') "Installer legal region $region"
        Assert-FastInstallerLegalFields $bundle.locales $localeNames "Installer legal locales for $region"
        $locales = [ordered]@{}
        foreach ($locale in $localeNames) {
            $documents = ConvertTo-FastInstallerLegalDocuments $bundle.locales.$locale
            if ($locale -cne 'en' -and ($documents.terms.version -cne $locales.en.terms.version -or
                $documents.privacy.version -cne $locales.en.privacy.version)) {
                throw "Installer legal document versions differ across translations for $region."
            }
            $locales[$locale] = $documents
        }
        $result.regions[$region] = [ordered]@{ locales = $locales }
    }
    if ($unified) {
        foreach ($locale in $localeNames) {
            foreach ($kind in @('terms', 'privacy')) {
                $china = $result.regions.cn.locales[$locale][$kind]
                $global = $result.regions.global.locales[$locale][$kind]
                if (![string]::Equals($china.version, $global.version, [StringComparison]::Ordinal) -or ![string]::Equals($china.text, $global.text, [StringComparison]::Ordinal)) {
                    throw "Unified installer legal compatibility slots differ for $locale/$kind."
                }
            }
        }
        $result['unified'] = $true
    }
    return $result
}

<# .SYNOPSIS Captures a bounded legal input while excluding concurrent writers. #>
function Read-FastInstallerLegalBytes([string]$Path, [int]$MaximumSize) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'Installer legal input path is required.' }
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        if ($stream.Length -lt 2 -or $stream.Length -gt $MaximumSize) { throw 'Installer legal input size is invalid.' }
        $reader = [IO.BinaryReader]::new($stream)
        try {
            $bytes = $reader.ReadBytes([int]$stream.Length)
            if ($bytes.Length -ne $stream.Length) { throw 'Installer legal input changed during reading.' }
            return ,$bytes
        } finally { $reader.Dispose() }
    } finally { $stream.Dispose() }
}

<# .SYNOPSIS Reads and validates a bounded UTF-8 signing input. #>
function Read-FastInstallerLegalPlan([string]$Path, [switch]$IncludeSetupHash) {
    $bytes = Read-FastInstallerLegalBytes $Path 16MB
    try {
        $json = [Text.UTF8Encoding]::new($false, $true).GetString($bytes)
        if ($json -notmatch '\A\s*\{') { throw 'Expected a JSON object.' }
        $plan = ConvertFrom-Json -InputObject $json -ErrorAction Stop
    } catch { throw 'Installer legal plan must be a valid UTF-8 JSON object.' }
    return (ConvertTo-FastInstallerLegalPlan $plan -IncludeSetupHash:$IncludeSetupHash)
}
