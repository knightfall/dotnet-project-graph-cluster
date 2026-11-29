. (Join-Path $PSScriptRoot 'Bundle.ps1')

function Invoke-ReleaseGitHub([string] $Endpoint) {
    $out = & gh api $Endpoint
    if ($LASTEXITCODE -ne 0) { throw "Unable to verify GitHub release policy at $Endpoint." }
    return (($out -join [Environment]::NewLine) | ConvertFrom-Json -AsHashtable -DateKind String)
}

function Assert-ReleaseTag([string] $Tag, [string] $Commit) {
    $null = Get-ReleaseVersion $Tag
    if ($Commit -cnotmatch '^[a-f0-9]{40}$') { throw 'Invalid release source commit.' }
    $escaped = [Uri]::EscapeDataString($Tag)
    $target = (Invoke-ReleaseGitHub "repos/$ReleaseRepository/git/ref/tags/$escaped").object
    for ($i = 0; $target.type -eq 'tag' -and $i -lt 5; $i++) {
        if ($target.sha -cnotmatch '^[a-f0-9]{40}$') { throw 'Invalid annotated tag object.' }
        $target = (Invoke-ReleaseGitHub "repos/$ReleaseRepository/git/tags/$($target.sha)").object
    }
    if ($target.type -ne 'commit' -or $target.sha -cne $Commit) {
        throw "$Tag must already point at the dispatch commit on main."
    }
}

function Assert-ProductionPolicy([string] $Tag, [string] $Commit, [switch] $PublicChecksOnly) {
    if ($env:GITHUB_REPOSITORY -cne $ReleaseRepository -or $env:GITHUB_REF -cne 'refs/heads/main' -or
        $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch') {
        throw 'Production can only be dispatched from the canonical main branch.'
    }
    Assert-ReleaseTag $Tag $Commit

    $environment = Invoke-ReleaseGitHub "repos/$ReleaseRepository/environments/production"
    $required = @($environment.protection_rules | Where-Object { $_.type -eq 'required_reviewers' -and @($_.reviewers).Count -gt 0 })
    $policies = (Invoke-ReleaseGitHub "repos/$ReleaseRepository/environments/production/deployment-branch-policies").branch_policies
    if ($required.Count -eq 0 -or $environment.deployment_branch_policy.custom_branch_policies -ne $true -or
        @($policies).Count -ne 1 -or $policies[0].name -cne 'main' -or $policies[0].type -ne 'branch' -or
        ($environment.Contains('can_admins_bypass') -and $environment.can_admins_bypass)) {
        throw 'Configure production with required reviewers and a main-only branch policy. Disable administrator bypass.'
    }

    $ruleTypes = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $rulesets = Invoke-ReleaseGitHub "repos/$ReleaseRepository/rulesets?targets=tag&per_page=100"
    foreach ($summary in $rulesets) {
        if ($summary.target -ne 'tag' -or $summary.enforcement -ne 'active') { continue }
        $rule = Invoke-ReleaseGitHub "repos/$ReleaseRepository/rulesets/$($summary.id)"
        if ($rule.target -ne 'tag' -or $rule.enforcement -ne 'active') { continue }
        $names = $rule.conditions.ref_name
        if ($null -eq $names -or @($names.exclude).Count -ne 0 -or
            ('refs/tags/v*' -cnotin $names.include -and '~ALL' -cnotin $names.include)) { continue }
        # GitHub omits bypass_actors for callers without write access to the ruleset.
        $noBypass = $rule.Contains('bypass_actors') -and $rule.bypass_actors -is [array] -and $rule.bypass_actors.Count -eq 0
        foreach ($entry in $rule.rules) {
            if ($PublicChecksOnly -or $entry.type -ceq 'creation' -or $noBypass) {
                $null = $ruleTypes.Add($entry.type)
            }
        }
    }
    foreach ($ruleType in 'creation', 'update', 'deletion') {
        if (!$ruleTypes.Contains($ruleType)) {
            if (!$PublicChecksOnly -and $ruleType -cne 'creation') {
                throw "An active v* tag ruleset must enforce $ruleType with a visible, empty bypass actor list."
            }
            throw "Active v* release tag rules must restrict $ruleType."
        }
    }

    $runs = (Invoke-ReleaseGitHub "repos/$ReleaseRepository/actions/workflows/ci.yml/runs?branch=main&event=push&head_sha=$Commit&per_page=25").workflow_runs
    $ci = $runs | Sort-Object -Property run_number, run_attempt -Descending | Select-Object -First 1
    if ($null -eq $ci -or $ci.conclusion -cne 'success' -or $ci.head_sha -cne $Commit) {
        throw 'The exact main commit must have a successful Windows CI run.'
    }
}

function Find-VerifiedCandidate([string] $RunId, [string] $Attempt, [string] $Commit) {
    if ($RunId -cnotmatch '^[1-9][0-9]*$' -or $Attempt -cnotmatch '^[1-9][0-9]*$') {
        throw 'Candidate run and attempt must be positive integers.'
    }
    $workflow = Invoke-ReleaseGitHub "repos/$ReleaseRepository/actions/workflows/release.yml"
    $run = Invoke-ReleaseGitHub "repos/$ReleaseRepository/actions/runs/$RunId/attempts/$Attempt"
    if ($run.workflow_id -ne $workflow.id -or $run.event -cne 'workflow_dispatch' -or
        $run.conclusion -cne 'success' -or $run.head_branch -cne 'main' -or $run.head_sha -cne $Commit -or
        $run.head_repository.full_name -cne $ReleaseRepository) {
        throw 'Use a successful release workflow attempt for the exact canonical main commit.'
    }
    $artifactName = "release-candidate-$Commit-$Attempt"
    $artifacts = @((Invoke-ReleaseGitHub "repos/$ReleaseRepository/actions/runs/$RunId/artifacts?name=$artifactName&per_page=100").artifacts |
        Where-Object { $_.name -ceq $artifactName -and !$_.expired })
    if ($artifacts.Count -ne 1) { throw 'Exactly one unexpired candidate artifact must match that run attempt.' }
    return $artifacts[0].id.ToString()
}
