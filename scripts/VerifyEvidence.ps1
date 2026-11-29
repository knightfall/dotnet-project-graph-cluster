#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Cli,
    [Parameter(Mandatory)][string] $CommerceCapture,
    [string] $OrchardCapture
)
$ErrorActionPreference = 'Stop'
$Cli = (Resolve-Path -LiteralPath $Cli).Path
$commerce = (Resolve-Path -LiteralPath $CommerceCapture).Path

function Assert([bool] $Passed, [string] $Message) {
    if (!$Passed) { throw $Message }
}
function Read-Evidence([string] $Manifest, [string] $Entry) {
    $data = & $Cli evidence $Entry --manifest $Manifest | ConvertFrom-Json
    if ($LASTEXITCODE) { throw "Cannot read evidence from $Manifest" }
    return $data
}
function Read-Manifest([string] $Manifest) {
    Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
}

$solution = Join-Path $commerce 'solution.json'
$record = Read-Manifest $solution
$entry = Join-Path $record.repositoryRoot $record.entryPoint
$result = Read-Evidence $solution $entry
Assert (@($result.captures | Where-Object status -eq 'matched').Count -eq 2) 'Both Commerce logs must match.'
Assert (@($result.coverage | Where-Object status -eq 'observed').Count -eq 29) 'Expected 14 Debug and 15 Release compilations.'
$observations = @($result.observations | Where-Object selection -eq 'commerce-release')
$exact = @($observations | Where-Object { $_.kind -eq 'currentOutput' -and $_.consumer -like '*/exact.csproj' -and $_.path -like '*/exchange.dll' })
Assert ($exact.Count -eq 1 -and $exact[0].prerequisite -like '*/binary/one/one.csproj' -and
    $exact[0].binaryCompatibility -and $exact[0].buildInvokesProducer -and !$exact[0].requiresBuild) 'Expected independent exact-path compatibility and observed solution invocation.'
$stage = @($observations | Where-Object { $_.kind -eq 'stagedOutput' -and $_.consumer -like '*/staged.csproj' })
Assert ($stage.Count -eq 1 -and $stage[0].copyHops.Count -ge 2 -and $stage[0].copyHops[-2] -like '*stage/first/exchange.dll' -and
    $stage[0].copyHops[-1] -like '*stage/second/exchange.dll') 'Expected two proved staging hops.'
$ambiguous = @($observations | Where-Object kind -eq 'ambiguousOutput')
Assert ($ambiguous.Count -eq 2 -and @($ambiguous | Where-Object { $_.candidates.Count -eq 2 -and !$_.binaryCompatibility }).Count -eq 2) 'Both uncertain Exchange inputs must retain two alternatives.'
Assert ([bool]($observations | Where-Object { $_.kind -eq 'package' -and $_.path -like '*/nunit.framework.dll' -and !$_.prerequisite } | Select-Object -First 1)) 'Expected NUnit package provenance.'
Assert ([bool]($observations | Where-Object { $_.parameter -eq 'ResolvedDependencyFiles' -and $_.path -like '*/contracts.dll' -and !$_.binaryCompatibility } | Select-Object -First 1)) 'Expected transitive Contracts observation without direct compatibility.'
Assert ([bool]($observations | Where-Object { $_.kind -eq 'projectBuild' -and $_.prerequisite -like '*/billing.csproj' -and $_.consumer -like '*/orders.csproj' } | Select-Object -First 1)) 'Expected an observed Billing invocation from Orders.'
Assert ([bool]($observations | Where-Object { $_.kind -eq 'projectDeclaration' -and $_.locator -like '*releasereferences.props*' } | Select-Object -First 1)) 'Expected the imported declaration alongside the invocation.'

$partial = Read-Evidence (Join-Path $commerce 'incomplete.json') $entry
$wcf = @($partial.coverage | Where-Object project -like '*/wcfclient.csproj')
Assert ($wcf.Count -eq 2 -and $wcf[0].status -eq 'intentionallyExcluded' -and $wcf[1].status -eq 'expectedMissing') 'Expected separate WcfClient Debug exclusion and Release gap.'
Assert (@($partial.coverage | Where-Object { $_.selection -eq 'incomplete-release' -and $_.status -eq 'observed' }).Count -eq 1) 'Partial Release must have exactly one observed compilation.'

$temp = [IO.Path]::GetTempFileName()
try {
    $invalid = Read-Manifest $solution
    foreach ($capture in $invalid.captures) {
        $capture.logPath = Join-Path $commerce $capture.logPath
    }
    $invalid.captures[0].sha256 = '00'
    $invalid.captures[1].globalProperties.Configuration = 'Debug'
    $invalid.captures[1].configuration = 'Debug'
    $invalid | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $temp
    $rejected = Read-Evidence $temp $entry
    Assert (@($rejected.captures | Where-Object status -eq 'unavailable').Count -eq 2) 'Expected both mismatches to be unavailable.'
    Assert ($rejected.captures[0].detail -like '*SHA-256*' -and $rejected.captures[1].detail -like '*Configuration*') 'Expected distinct digest and configuration diagnostics.'
    Assert (@($rejected.coverage | Where-Object status -eq 'observed').Count -eq 0) 'Mismatched captures cannot establish coverage.'
} finally { Remove-Item -LiteralPath $temp }

if ($OrchardCapture) {
    $manifest = Join-Path $OrchardCapture 'solution.json'
    $record = Read-Manifest $manifest
    $pilot = Read-Evidence $manifest (Join-Path $record.repositoryRoot $record.entryPoint)
    Assert (@($pilot.coverage | Where-Object status -eq 'observed').Count -eq 88) 'Expected 88 Orchard compilations.'
    Assert (@($pilot.observations | Where-Object kind -eq 'solutionDeclaration').Count -eq 79) 'Expected 79 solution declarations.'
    Assert ([bool]($pilot.observations | Where-Object { $_.kind -eq 'package' -and $_.consumer -like '*/orchard.framework.csproj' -and $_.path -like '*/autofac.3.5.2/lib/net40/autofac.dll' } | Select-Object -First 1)) 'Expected the logged Autofac package path.'
    $pilot.captures | Format-Table selection,status,bytes,parseSeconds
}
Write-Output 'Build evidence assertions passed.'
