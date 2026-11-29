param(
    [Parameter(Mandatory)][string] $Bundle,
    [Parameter(Mandatory)][string] $Tag,
    [Parameter(Mandatory)][string] $Commit,
    [Parameter(Mandatory)][string] $RunId,
    [Parameter(Mandatory)][string] $Attempt,
    [Parameter(Mandatory)][string] $ManifestDigest
)

. (Join-Path $PSScriptRoot 'Bundle.ps1')

function Assert-Rejected([scriptblock] $Check, [string] $ExpectedError) {
    try { & $Check }
    catch {
        if ($_.Exception.Message.StartsWith($ExpectedError, [StringComparison]::Ordinal)) { return }
        throw
    }
    throw "Release check unexpectedly accepted: $ExpectedError"
}

Assert-ReleaseBundle $Bundle $Tag $Commit $RunId $Attempt $ManifestDigest
Assert-Rejected { Assert-ReleaseBundle $Bundle $Tag $Commit $RunId $Attempt ('0' * 64) } 'Candidate manifest digest differs.'
Assert-Rejected { Assert-ReleaseBundle $Bundle $Tag ('0' * 40) $RunId $Attempt $ManifestDigest } 'Candidate manifest source'

$scratch = [IO.Directory]::CreateTempSubdirectory('graph-release-test-').FullName
try {
    Copy-Item (Join-Path $Bundle '*') -Destination $scratch
    $files = Get-ReleaseFileNames (Get-ReleaseVersion $Tag)
    $original = Join-Path $Bundle $files[0]
    $changed = Join-Path $scratch $files[0]
    Assert-SamePackagePayload $original $changed
    $archive = [IO.Compression.ZipFile]::Open($changed, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $null = $archive.CreateEntry('.signature.p7s')
    } finally { $archive.Dispose() }
    Assert-SamePackagePayload $original $changed
    $archive = [IO.Compression.ZipFile]::Open($changed, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $archive.GetEntry('README.md').Delete()
        $null = $archive.CreateEntry('README.md')
    } finally { $archive.Dispose() }
    Assert-Rejected { Assert-SamePackagePayload $original $changed } 'Published package payload differs'
    Assert-Rejected { Assert-ReleaseBundle $scratch $Tag $Commit $RunId $Attempt $ManifestDigest } "Candidate digest differs for $($files[0])."
    Copy-Item -LiteralPath $original -Destination $changed -Force
    $version = Get-ReleaseVersion $Tag
    Assert-PackageIdentity $changed $version $Commit
    $archive = [IO.Compression.ZipFile]::Open($changed, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $name = "$ReleasePackageId.nuspec"
        $entry = $archive.GetEntry($name)
        $reader = [IO.StreamReader]::new($entry.Open())
        try { $nuspec = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $entry.Delete()
        $writer = [IO.StreamWriter]::new($archive.CreateEntry($name).Open())
        try {
            $writer.Write('<!DOCTYPE package [<!ELEMENT package ANY>]>')
            $writer.Write(($nuspec -replace '\A<\?xml[^?]*\?>', ''))
        } finally { $writer.Dispose() }
    } finally { $archive.Dispose() }
    try {
        Assert-PackageIdentity $changed $version $Commit
        throw 'Package identity check accepted a DTD in the nuspec.'
    } catch {
        if ($_.Exception.GetBaseException() -isnot [Xml.XmlException]) { throw }
    }
    Copy-Item -LiteralPath $original -Destination $changed -Force
    Add-Content -LiteralPath (Join-Path $scratch 'package.spdx.json') -Value 'changed'
    Assert-Rejected { Assert-ReleaseBundle $scratch $Tag $Commit $RunId $Attempt $ManifestDigest } 'Candidate digest differs for package.spdx.json.'
    Copy-Item -LiteralPath (Join-Path $Bundle 'package.spdx.json') -Destination $scratch -Force
    $null = New-Item -ItemType File -Path (Join-Path $scratch 'unexpected.txt')
    Assert-Rejected { Assert-ReleaseBundle $scratch $Tag $Commit $RunId $Attempt $ManifestDigest } 'Unexpected release bundle contents.'
} finally { [IO.Directory]::Delete($scratch, $true) }
Write-Host 'Verified package, source and SBOM round trip. Rejected a nuspec DTD, tampered manifest, package, SBOM, and unexpected bundle entry.'
