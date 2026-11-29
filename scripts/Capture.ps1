#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Commerce','Orchard')][string] $Corpus,
    [Parameter(Mandatory)][string] $Checkout,
    [Parameter(Mandatory)][string] $Out,
    [string] $ReferenceAssembliesRoot,
    [string] $VisualStudioRoot = $env:GRAPH_VS_INSTANCE,
    [ValidatePattern('^[0-9a-fA-F]{40}$')][string] $ExpectedOrchardRevision = '5953441c0b9ed91db83c7cd824aa13016f3c7940'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Checkout).Path
$revision = git -C $root rev-parse HEAD
if ($LASTEXITCODE) { throw "Cannot identify source revision at $root" }
if ($Corpus -eq 'Orchard' -and $revision -ne $ExpectedOrchardRevision) {
    throw "Unexpected Orchard revision $revision. Expected $ExpectedOrchardRevision."
}
$outDir = [IO.Path]::GetFullPath($Out)
if (Test-Path -LiteralPath $outDir) { throw "Use a new capture directory: $outDir" }
[void](New-Item -ItemType Directory -Path $outDir)
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$instances = & $vswhere -products '*' -requires Microsoft.Component.MSBuild -format json | ConvertFrom-Json
$instance = $instances | Where-Object {
    [version]$_.installationVersion -ge [version]'17.14' -and (!$VisualStudioRoot -or $_.installationPath -eq $VisualStudioRoot)
} | Sort-Object { ([version]$_.installationVersion).Major -eq 17 }, { [version]$_.installationVersion } -Descending | Select-Object -First 1
if (!$instance) { throw 'Install compatible x64 Visual Studio MSBuild or set GRAPH_VS_INSTANCE.' }
$msbuild = Join-Path $instance.installationPath 'MSBuild\Current\Bin\amd64\MSBuild.exe'
$packageState = Join-Path $env:ProgramData "Microsoft\VisualStudio\Packages\_Instances\$($instance.instanceId)\state.json"
$selected = (Get-Content -Raw -LiteralPath $packageState | ConvertFrom-Json).selectedPackages
$toolchain = [ordered]@{
    instance = $instance.displayName; instanceVersion = $instance.installationVersion
    msbuildPath = $msbuild; version = (Get-Item $msbuild).VersionInfo.FileVersion; architecture = 'x64'
    selectedComponents = @($selected.id | Where-Object { $_ -match 'Workload|WebTools|TargetingPack|Microsoft.Component.MSBuild' } | Sort-Object)
}
$timings = [Collections.Generic.List[object]]::new()
function Invoke-Step([string] $Label, [string] $Exe, [string[]] $Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Exe)
    $start.WorkingDirectory = $root
    $start.UseShellExecute = $false
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $peak = 0L
        while (!$process.WaitForExit(100)) {
            $process.Refresh()
            if (!$process.HasExited) { $peak = [Math]::Max($peak, $process.PeakWorkingSet64) }
        }
        $timings.Add([ordered]@{ step=$Label; executable=$Exe; arguments=$Arguments; exit=$process.ExitCode
            elapsedSeconds=[Math]::Round($clock.Elapsed.TotalSeconds,3); sampledParentPeakBytes=$peak })
        $timings | ConvertTo-Json -Depth 5 -AsArray | Set-Content -LiteralPath (Join-Path $outDir 'steps.json')
        if ($process.ExitCode) { throw "$Label failed with exit $($process.ExitCode). See $outDir." }
    } finally { $process.Dispose() }
}

$extra = @()
if ($ReferenceAssembliesRoot) {
    $ReferenceAssembliesRoot = (Resolve-Path -LiteralPath $ReferenceAssembliesRoot).Path
    $extra += "/p:TargetFrameworkRootPath=$ReferenceAssembliesRoot"
}
$inspect = Join-Path $PSScriptRoot 'InspectCapture.proj'
function Capture([string] $Id, [string] $Entry, [string] $Configuration, [string] $Platform, [string] $Target) {
    $logName = "$Id.binlog"
    $logPath = Join-Path $outDir $logName
    $properties = [ordered]@{ Configuration=$Configuration; Platform=$Platform }
    if ($ReferenceAssembliesRoot) { $properties.TargetFrameworkRootPath=$ReferenceAssembliesRoot }
    Invoke-Step $Id $msbuild (@($Entry, "/t:$Target", "/p:Configuration=$Configuration", "/p:Platform=$Platform",
        '/m:4', '/nr:false', '/v:minimal', "/bl:$logPath") + $extra)
    Invoke-Step "inspect-$Id" $msbuild @($inspect, "/p:Binlog=$logPath", "/p:InventoryFile=$outDir\$Id.tsv", '/v:q', '/nr:false')
    return [ordered]@{ id=$Id; entryPoint=$Entry; configuration=$Configuration; platform=$Platform; targets=@($Target)
        globalProperties=$properties; logPath=$logName; sha256=(Get-FileHash $logPath).Hash.ToLowerInvariant() }
}
function Manifest([string] $File, [object[]] $Captures) {
    [ordered]@{ kind='capture'; schemaVersion=1; sourceRevision=$revision; repositoryRoot=$root
        captureCheckout=$root; entryPoint=$Captures[0].entryPoint; toolchain=$toolchain; captures=$Captures } |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $outDir $File)
}

if ($Corpus -eq 'Orchard') {
    $sln='src/Orchard.sln'
    Invoke-Step 'restore' (Join-Path $root 'lib/nuget/nuget.exe') @('restore',$sln,'-Source','https://api.nuget.org/v3/index.json','-NonInteractive','-Verbosity','quiet')
    Manifest 'solution.json' @((Capture 'orchard-release' $sln 'Release' 'Any CPU' 'Rebuild'))
    Manifest 'project.json' @((Capture 'framework-release' 'src/Orchard/Orchard.Framework.csproj' 'Release' 'AnyCPU' 'Rebuild'))
} else {
    $sln='fixtures/Commerce/Commerce.sln'
    $seed='fixtures/Commerce/Seed/Seed.csproj'
    Invoke-Step 'restore' $msbuild @($sln, '/t:Restore', '/p:Configuration=Release', '/p:Platform=Any CPU', '/nr:false','/v:q')
    Invoke-Step 'seed-restore' $msbuild @($seed,'/t:Restore','/nr:false','/v:q')
    Invoke-Step 'seed-build' $msbuild (@($seed,'/t:Rebuild','/p:Configuration=Release','/v:q','/nr:false') + $extra)
    $vendor=New-Item -ItemType Directory -Force (Join-Path $root 'fixtures/Commerce/vendor')
    Copy-Item -LiteralPath (Join-Path $root 'fixtures/Commerce/Seed/bin/Release/net48/Exchange.dll') -Destination $vendor
    $debug = Capture 'commerce-debug' $sln 'Debug' 'Any CPU' 'Rebuild'
    $release = Capture 'commerce-release' $sln 'Release' 'Any CPU' 'Rebuild'
    Manifest 'solution.json' @($debug,$release)
    Manifest 'incomplete.json' @($debug,(Capture 'incomplete-release' $sln 'Release' 'Any CPU' 'Stale:Rebuild'))
    Manifest 'project.json' @((Capture 'wcf-release' 'fixtures/Commerce/Clients/WcfClient/WcfClient.csproj' 'Release' 'AnyCPU' 'Rebuild'))
}
