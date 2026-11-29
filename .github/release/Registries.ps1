. (Join-Path $PSScriptRoot 'Bundle.ps1')

function Get-RegistrySource([string] $Registry) {
    switch ($Registry) {
        'nuget' { return 'https://api.nuget.org/v3/index.json' }
        'github' { return 'https://nuget.pkg.github.com/knightfall/index.json' }
        default { throw "Unknown package registry '$Registry'." }
    }
}

function Receive-RegistryPackage([string] $Registry, [string] $Version, [string] $Destination, [switch] $Wait) {
    $indexUri = [Uri](Get-RegistrySource $Registry)
    $headers = @{}
    if ($Registry -eq 'github') {
        if (!$env:GH_TOKEN) { throw 'GitHub Packages requires the workflow token.' }
        $credential = [Text.Encoding]::UTF8.GetBytes("knightfall:$env:GH_TOKEN")
        $headers.Authorization = 'Basic ' + [Convert]::ToBase64String($credential)
    }
    $index = Invoke-RestMethod -Uri $indexUri -Headers $headers -TimeoutSec 30
    $resource = $index.resources | Where-Object { $_.'@type' -eq 'PackageBaseAddress/3.0.0' } | Select-Object -First 1
    if (!$resource) { throw "$Registry did not return a NuGet package base address." }
    $base = [Uri]$resource.'@id'
    if ($base.Scheme -ne 'https' -or $base.Host -ne $indexUri.Host -or $base.UserInfo) {
        throw "Unexpected $Registry package endpoint."
    }
    $packageId = $ReleasePackageId.ToLowerInvariant()
    $url = "{0}/{1}/{2}/{1}.{2}.nupkg" -f $base.AbsoluteUri.TrimEnd('/'), $packageId, $Version
    $tries = if ($Wait) { 8 } else { 1 }
    for ($attempt = 1; $attempt -le $tries; $attempt++) {
        $response = Invoke-WebRequest -Uri $url -Headers $headers -TimeoutSec 30 -OutFile $Destination -PassThru -SkipHttpErrorCheck
        if ($response.StatusCode -eq 200) { return $true }
        if ($response.StatusCode -ne 404) { throw "$Registry package lookup returned HTTP $($response.StatusCode)." }
        if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination }
        if ($attempt -lt $tries) { Start-Sleep -Seconds 15 }
    }
    if ($Wait) { throw "$Registry has not made the published version available." }
    return $false
}

function New-VerifiedDraft([string] $Bundle, [string] $Tag) {
    $existing = & gh release view $Tag --repo $ReleaseRepository --json isDraft,assets 2>$null
    if ($LASTEXITCODE -ne 0) {
        $create = @('release', 'create', $Tag, '--repo', $ReleaseRepository, '--draft', '--verify-tag', '--generate-notes')
        if ((Get-ReleaseVersion $Tag).Contains('-')) { $create += '--prerelease' }
        & gh @create
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the draft release.' }
        $existing = '{"isDraft":true,"assets":[]}'
    }
    $draft = ($existing -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable
    if (!$draft.isDraft) { throw 'The release has already been announced.' }
    $files = @(Get-ChildItem -LiteralPath $Bundle -File)
    $expected = @($files.Name)
    $assets = @($draft.assets | ForEach-Object { $_.name })
    if (@($assets | Where-Object { $_ -cnotin $expected }).Count -gt 0) { throw 'Unexpected asset already exists in the draft.' }
    $scratch = [IO.Directory]::CreateTempSubdirectory('graph-draft-').FullName
    try {
        foreach ($file in $files) {
            if ($file.Name -cin $assets) {
                if ($file.Name.EndsWith('.sigstore.json', [StringComparison]::Ordinal)) { continue }
                & gh release download $Tag --repo $ReleaseRepository --dir $scratch --pattern $file.Name
                if ($LASTEXITCODE -ne 0 -or (Get-Sha256 (Join-Path $scratch $file.Name)) -cne (Get-Sha256 $file.FullName)) {
                    throw "The existing draft asset '$($file.Name)' differs from this candidate."
                }
            }
        }
        $missing = @($files | Where-Object { $_.Name -cnotin $assets } | ForEach-Object FullName)
        if ($missing.Count) {
            & gh release upload $Tag --repo $ReleaseRepository @missing
            if ($LASTEXITCODE -ne 0) { throw 'Could not upload the verified draft assets.' }
        }
    } finally { [IO.Directory]::Delete($scratch, $true) }
}

function Publish-VerifiedPackage([string] $Bundle, [string] $Tag) {
    if (!$env:NUGET_PUBLISH_TOKEN -or !$env:GH_TOKEN) { throw 'Expected short-lived workflow publication credentials.' }
    $version = Get-ReleaseVersion $Tag
    $package = Join-Path $Bundle (Get-ReleasePackageFileName $version)
    $scratch = [IO.Directory]::CreateTempSubdirectory('graph-publish-').FullName
    try {
        $missing = @()
        foreach ($registry in 'nuget', 'github') {
            $existing = Join-Path $scratch "$registry.nupkg"
            if (Receive-RegistryPackage $registry $version $existing) {
                Assert-SamePackagePayload $package $existing
            } else {
                $missing += $registry
            }
        }
        New-VerifiedDraft $Bundle $Tag
        foreach ($registry in $missing) {
            $token = if ($registry -eq 'nuget') { $env:NUGET_PUBLISH_TOKEN } else { $env:GH_TOKEN }
            & dotnet nuget push $package --source (Get-RegistrySource $registry) --api-key $token --skip-duplicate --no-symbols
            if ($LASTEXITCODE -ne 0) { throw "Publication to $registry did not succeed." }
        }
    } finally { [IO.Directory]::Delete($scratch, $true) }
}
