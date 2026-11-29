#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Cli,
    [Parameter(Mandatory)][string] $BaselineGraph,
    [Parameter(Mandatory)][string] $BaselinePlan,
    [Parameter(Mandatory)][string] $CandidateEntry,
    [Parameter(Mandatory)][string] $CandidateManifest,
    [Parameter(Mandatory)][string] $Out
)
$ErrorActionPreference = 'Stop'
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$BaselineGraph = (Resolve-Path -LiteralPath $BaselineGraph).Path
$BaselinePlan = (Resolve-Path -LiteralPath $BaselinePlan).Path
$CandidateEntry = (Resolve-Path -LiteralPath $CandidateEntry).Path
$CandidateManifest = (Resolve-Path -LiteralPath $CandidateManifest).Path

& $Cli validate --graph $BaselineGraph --plan $BaselinePlan | Out-Null
if ($LASTEXITCODE -notin 0, 4) { throw "Baseline validation failed with exit $LASTEXITCODE." }
$accepted = Get-Content -LiteralPath $BaselineGraph -Raw | ConvertFrom-Json

$destination = [IO.Path]::GetFullPath($Out)
if (Test-Path -LiteralPath $destination) { throw "Use a new candidate output directory: $destination" }
[void](New-Item -ItemType Directory -Path $destination)
$candidate = Join-Path $destination 'candidate-graph.json'
$extra = @()
if ($accepted.scope.mode -eq 'solutionTarget') {
    $targets = if ($null -ne $accepted.scope.targets) { $accepted.scope.targets } else { $accepted.scope.target }
    foreach ($target in $targets) { $extra += @('--target', [string]$target) }
}

& $Cli graph $CandidateEntry --manifest $CandidateManifest --phase $accepted.policy.phase --max-batch-size $accepted.policy.maxBatchSize @extra > $candidate
if ($LASTEXITCODE) { exit $LASTEXITCODE }
& $Cli check-agreed --baseline-graph $BaselineGraph --baseline-plan $BaselinePlan --candidate-graph $candidate
exit $LASTEXITCODE
