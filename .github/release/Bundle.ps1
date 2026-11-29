Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$ReleaseRepository = 'knightfall/dotnet-project-graph-cluster'
$ReleasePackageId = 'Knightfall.ProjectGraph'
$ReleaseWorkflow = '.github/workflows/release.yml'
$SbomToolUri = 'https://github.com/microsoft/sbom-tool/releases/download/v4.1.5/sbom-tool-win-x64.exe'
$SbomToolDigest = '625767b371b7fdd58f40f618b8a86da0247a33c89e419039c86b4edba1dad4b5'

function Get-ReleaseVersion([string] $Tag) {
    $identifier = '(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)'
    if ($Tag -cnotmatch "^v(?<version>(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-$identifier(?:\.$identifier)*)?)$") {
        throw 'Use a NuGet version tag such as v0.2.0 or v0.2.0-preview.1.'
    }
    return $Matches.version.ToLowerInvariant()
}

function Get-Sha256([string] $Path) {
    (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
}

function Read-ReleaseJson([string] $Path) {
    Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable -DateKind String
}

function Get-ReleasePackageFileName([string] $Version) {
    "$ReleasePackageId.$Version.nupkg"
}

function Get-ReleaseFileNames([string] $Version) {
    @((Get-ReleasePackageFileName $Version), 'package.spdx.json', 'sbom-validation.json')
}

function Assert-PackageIdentity([string] $Path, [string] $Version, [string] $Commit) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $nuspec = $archive.GetEntry("$ReleasePackageId.nuspec")
        if ($null -eq $nuspec) { throw 'Package nuspec is missing.' }
        $stream = $nuspec.Open()
        try {
            $settings = [Xml.XmlReaderSettings]::new()
            $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
            $settings.XmlResolver = $null
            $reader = [Xml.XmlReader]::Create($stream, $settings)
            $doc = [Xml.XmlDocument]::new()
            try { $doc.Load($reader) } finally { $reader.Dispose() }
        } finally { $stream.Dispose() }
        $metadata = $doc.SelectSingleNode("/*[local-name()='package']/*[local-name()='metadata']")
        $repository = $metadata.SelectSingleNode("*[local-name()='repository']")
        if ($metadata.id -cne $ReleasePackageId -or $metadata.version -cne $Version -or
            $null -eq $repository -or $repository.GetAttribute('commit') -cne $Commit -or
            $repository.GetAttribute('url') -cne "https://github.com/$ReleaseRepository") {
            throw 'Package source, ID or version does not match this release.'
        }
        foreach ($entryName in @('README.md', 'tools/net10.0/any/project-graph.dll',
                'tools/net10.0/any/net472-host/project-graph-net472.exe')) {
            if ($null -eq $archive.GetEntry($entryName)) { throw "Package missing $entryName." }
        }
        $engine = @($archive.Entries | Where-Object {
            ($_.Name -match '^Microsoft\.Build.*\.dll$' -and $_.Name -ne 'Microsoft.Build.Locator.dll') -or
            $_.Name -eq 'Microsoft.NET.StringTools.dll'
        })
        if ($engine.Count -gt 0) { throw 'Package contains an MSBuild engine runtime assembly.' }
    } finally { $archive.Dispose() }
}

function Assert-ReleaseBundle([string] $Bundle, [string] $Tag, [string] $Commit, [string] $RunId,
    [string] $Attempt, [string] $ManifestDigest, [switch] $Signed) {
    if ($ManifestDigest -cnotmatch '^[a-f0-9]{64}$') { throw 'Expected a lowercase SHA-256 manifest digest.' }
    $manifestPath = Join-Path $Bundle 'release.json'
    if ((Get-Sha256 $manifestPath) -cne $ManifestDigest) { throw 'Candidate manifest digest differs.' }
    $manifest = Read-ReleaseJson $manifestPath
    $version = Get-ReleaseVersion $Tag
    if ($manifest.schemaVersion -ne 1 -or $manifest.repository -cne $ReleaseRepository -or
        $manifest.tag -cne $Tag -or $manifest.version -cne $version -or $manifest.commit -cne $Commit -or
        $manifest.runId -cne $RunId -or $manifest.attempt -cne $Attempt) {
        throw 'Candidate manifest source, tag, or build identity differs.'
    }
    $files = Get-ReleaseFileNames $version
    if ($manifest.files.Count -ne $files.Count) { throw 'Unexpected release file list.' }
    foreach ($name in $files) {
        if ($manifest.files[$name] -cnotmatch '^[a-f0-9]{64}$' -or
            (Get-Sha256 (Join-Path $Bundle $name)) -cne $manifest.files[$name]) {
            throw "Candidate digest differs for $name."
        }
    }
    $allowed = $files + 'release.json'
    if ($Signed) { $allowed += 'provenance.sigstore.json', 'sbom.sigstore.json' }
    $entries = @(Get-ChildItem -LiteralPath $Bundle -Force)
    if ($entries.Count -ne $allowed.Count -or @($entries | Where-Object { $_.PSIsContainer -or $_.Name -cnotin $allowed }).Count -gt 0) {
        throw 'Unexpected release bundle contents.'
    }
    Assert-PackageIdentity (Join-Path $Bundle $files[0]) $version $Commit
}

function New-ReleaseBundle([string] $Package, [string] $Bundle, [string] $Tag, [string] $Commit,
    [string] $RunId, [string] $Attempt, [string] $SbomTool) {
    $version = Get-ReleaseVersion $Tag
    Assert-PackageIdentity $Package $version $Commit
    if (Test-Path -LiteralPath $Bundle) { throw 'Use a new release bundle directory.' }
    $scratch = [IO.Directory]::CreateTempSubdirectory('graph-release-sbom-').FullName
    try {
        if (!$SbomTool) {
            $SbomTool = Join-Path $scratch 'sbom-tool.exe'
            Invoke-WebRequest -Uri $SbomToolUri -OutFile $SbomTool
        }
        if ((Get-Sha256 $SbomTool) -cne $SbomToolDigest) { throw 'SBOM tool checksum differs.' }
        $extracted = Join-Path $scratch 'payload'
        [IO.Compression.ZipFile]::ExtractToDirectory($Package, $extracted)
        $manifestDir = New-Item -ItemType Directory -Path (Join-Path $scratch 'manifest')
        $source = (Resolve-Path (Join-Path $PSScriptRoot '../../src')).Path
        $generate = @('generate', '-b', $extracted, '-bc', $source, '-m', $manifestDir.FullName, '-pn', $ReleasePackageId,
            '-pv', $version, '-ps', 'knightfall', '-nsb', "https://github.com/$ReleaseRepository/sbom", '-mi', 'SPDX:2.2')
        & $SbomTool @generate | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Failed to generate the SPDX SBOM.' }
        $validation = Join-Path $scratch 'sbom-validation.json'
        & $SbomTool validate -b $extracted -m (Join-Path $manifestDir.FullName '_manifest') -o $validation -mi SPDX:2.2 | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'SPDX validation failed.' }
        $sbomPath = Join-Path $manifestDir.FullName '_manifest/spdx_2.2/manifest.spdx.json'
        $sbom = Read-ReleaseJson $sbomPath
        if ($sbom.spdxVersion -ne 'SPDX-2.2' -or
            @($sbom.files | Where-Object { $_.fileName -like '*/net472-host/project-graph-net472.exe' }).Count -ne 1 -or
            @($sbom.packages | Where-Object { $_.name -eq 'Newtonsoft.Json' }).Count -eq 0) {
            throw 'The SBOM must identify the shipped worker and resolved dependencies.'
        }
        $null = New-Item -ItemType Directory -Path $Bundle
        $files = Get-ReleaseFileNames $version
        Copy-Item -LiteralPath $Package -Destination (Join-Path $Bundle $files[0])
        Copy-Item -LiteralPath $sbomPath -Destination (Join-Path $Bundle $files[1])
        Copy-Item -LiteralPath $validation -Destination (Join-Path $Bundle $files[2])
        $digests = [ordered]@{}
        foreach ($name in $files) { $digests[$name] = Get-Sha256 (Join-Path $Bundle $name) }
        $manifest = [ordered]@{
            schemaVersion = 1
            repository = $ReleaseRepository
            tag = $Tag
            version = $version
            commit = $Commit
            runId = $RunId
            attempt = $Attempt
            files = $digests
        }
        $manifestPath = Join-Path $Bundle 'release.json'
        $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
        $digest = Get-Sha256 $manifestPath
        Assert-ReleaseBundle $Bundle $Tag $Commit $RunId $Attempt $digest
        return $digest
    } finally { [IO.Directory]::Delete($scratch, $true) }
}

function Get-PackagePayload([string] $Path) {
    $result = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        foreach ($entry in $archive.Entries) {
            if (!$entry.Name -or $entry.FullName -ceq '.signature.p7s') { continue }
            $stream = $entry.Open()
            try {
                $result.Add($entry.FullName, [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)))
            } finally { $stream.Dispose() }
        }
        return $result
    } finally { $archive.Dispose() }
}

function Assert-SamePackagePayload([string] $Candidate, [string] $Published) {
    $expected = Get-PackagePayload $Candidate
    $actual = Get-PackagePayload $Published
    if ($expected.Count -ne $actual.Count) { throw 'Published package file count differs from the tested candidate.' }
    foreach ($file in $expected.Keys) {
        if (!$actual.ContainsKey($file) -or $actual[$file] -cne $expected[$file]) {
            throw "Published package payload differs for '$file'."
        }
    }
}

function ConvertTo-CanonicalJsonValue($Value) {
    if ($Value -is [Collections.IDictionary]) {
        $result = [ordered]@{}
        $keys = [string[]] @($Value.Keys)
        [Array]::Sort($keys, [StringComparer]::Ordinal)
        foreach ($key in $keys) { $result[$key] = ConvertTo-CanonicalJsonValue $Value[$key] }
        return $result
    }
    if ($Value -is [Collections.IList]) {
        return ,@($Value | ForEach-Object { ConvertTo-CanonicalJsonValue $_ })
    }
    return $Value
}

function Assert-ReleaseSignatures([string] $Bundle, [string] $Tag, [string] $Commit) {
    $version = Get-ReleaseVersion $Tag
    $files = Get-ReleaseFileNames $version
    $cases = @(
        @{ File = 'provenance.sigstore.json'; Predicate = 'https://slsa.dev/provenance/v1'; Subjects = $files + 'release.json' },
        @{ File = 'sbom.sigstore.json'; Predicate = 'https://spdx.dev/Document/v2.2'; Subjects = @($files[0]) }
    )
    foreach ($case in $cases) {
        $verify = @('attestation', 'verify', (Join-Path $Bundle $files[0]), '--repo', $ReleaseRepository,
            '--bundle', (Join-Path $Bundle $case.File), '--signer-workflow', "$ReleaseRepository/$ReleaseWorkflow",
            '--source-ref', 'refs/heads/main', '--source-digest', $Commit, '--predicate-type', $case.Predicate,
            '--deny-self-hosted-runners', '--format', 'json')
        $json = & gh @verify
        if ($LASTEXITCODE -ne 0) { throw "Signature verification failed for $($case.File)." }
        $verified = @(($json -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable -DateKind String)
        if ($verified.Count -ne 1) { throw "Expected one verified $($case.File) statement." }
        $statement = $verified[0].verificationResult.statement
        $subjects = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::Ordinal)
        foreach ($subject in $statement.subject) {
            $subjects.Add([IO.Path]::GetFileName($subject.name.Replace('\', '/')), $subject.digest.sha256)
        }
        if ($subjects.Count -ne $case.Subjects.Count) { throw 'Signed subject list differs.' }
        foreach ($name in $case.Subjects) {
            if (!$subjects.ContainsKey($name) -or $subjects[$name] -cne (Get-Sha256 (Join-Path $Bundle $name))) {
                throw "Signed subject digest differs for '$name'."
            }
        }
        if ($case.File -eq 'sbom.sigstore.json') {
            $actual = ConvertTo-CanonicalJsonValue $statement.predicate | ConvertTo-Json -Compress -Depth 100
            $expected = ConvertTo-CanonicalJsonValue (Read-ReleaseJson (Join-Path $Bundle $files[1])) | ConvertTo-Json -Compress -Depth 100
            if ($actual -cne $expected) { throw 'Signed SPDX predicate differs from the release SBOM.' }
        }
    }
}
