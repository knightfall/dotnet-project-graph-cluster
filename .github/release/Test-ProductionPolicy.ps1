. (Join-Path $PSScriptRoot 'Preflight.ps1')

$tag = 'v0.2.0'
$commit = '1' * 40
$maintainer = @{ actor_type = 'RepositoryRole'; actor_id = 5; bypass_mode = 'always' }
$previous = @($env:GITHUB_REPOSITORY, $env:GITHUB_REF, $env:GITHUB_EVENT_NAME)

function New-TagRuleset([int] $Id, [string[]] $Types, [array] $Actors) {
    @{
        id = $Id
        target = 'tag'
        enforcement = 'active'
        conditions = @{ ref_name = @{ include = @('refs/tags/v*'); exclude = @() } }
        rules = @($Types | ForEach-Object { @{ type = $_ } })
        bypass_actors = $Actors
    }
}

function Invoke-ReleaseGitHub([string] $Endpoint) {
    switch -Wildcard ($Endpoint) {
        '*/git/ref/tags/v0.2.0' { @{ object = @{ type = 'commit'; sha = $commit } }; break }
        '*/environments/production' {
            @{
                can_admins_bypass = $false
                protection_rules = @(@{ type = 'required_reviewers'; reviewers = @('maintainer') })
                deployment_branch_policy = @{ custom_branch_policies = $true }
            }
            break
        }
        '*/environments/production/deployment-branch-policies' {
            @{ branch_policies = @(@{ name = 'main'; type = 'branch' }) }
            break
        }
        '*/rulesets?targets=*' { $script:fixtureRulesets.Values; break }
        '*/rulesets/*' { $script:fixtureRulesets[[int]($Endpoint.Split('/')[-1])]; break }
        '*/actions/workflows/ci.yml/runs?*' {
            @{ workflow_runs = @(@{ run_number = 1; run_attempt = 1; conclusion = 'success'; head_sha = $commit }) }
            break
        }
        default { throw "Unexpected policy request '$Endpoint'." }
    }
}

function Assert-BypassRejected([string] $RuleType) {
    try { Assert-ProductionPolicy $tag $commit }
    catch {
        if ($_.Exception.Message -eq "An active v* tag ruleset must enforce $RuleType with a visible, empty bypass actor list.") { return }
        throw
    }
    throw "Expected a release block for unverified $RuleType restrictions."
}

try {
    $env:GITHUB_REPOSITORY = $ReleaseRepository
    $env:GITHUB_REF = 'refs/heads/main'
    $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
    $script:fixtureRulesets = @{
        1 = New-TagRuleset 1 @('creation', 'update', 'deletion') @($maintainer)
    }
    Assert-ProductionPolicy $tag $commit -PublicChecksOnly
    Assert-BypassRejected 'update'
    $fixtureRulesets[2] = New-TagRuleset 2 @('update') @()
    Assert-BypassRejected 'deletion'
    $fixtureRulesets[3] = New-TagRuleset 3 @('deletion') @()
    Assert-ProductionPolicy $tag $commit

    $fixtureRulesets[3].Remove('bypass_actors')
    Assert-BypassRejected 'deletion'
    $fixtureRulesets[3].bypass_actors = $null
    Assert-BypassRejected 'deletion'
    $fixtureRulesets[3].bypass_actors = @()
    $fixtureRulesets[3].conditions.ref_name.exclude = @('refs/tags/v0.2.0')
    Assert-BypassRejected 'deletion'
    $fixtureRulesets[3].conditions.ref_name.exclude = @()
    $fixtureRulesets[3].enforcement = 'evaluate'
    Assert-BypassRejected 'deletion'
    $fixtureRulesets[3].enforcement = 'active'
    $fixtureRulesets[1].rules = @(@{ type = 'creation' })
    Assert-ProductionPolicy $tag $commit
} finally {
    $env:GITHUB_REPOSITORY, $env:GITHUB_REF, $env:GITHUB_EVENT_NAME = $previous
}
Write-Host 'Verified v* rulesets reject bypass actors and hidden actor lists, and accept separate creation protection with bypass-free update and deletion.'
