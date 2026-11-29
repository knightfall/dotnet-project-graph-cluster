# Orchard Release pilot

The Windows CLI scheduled all 88 in-scope C# projects exactly once in both whole-solution runs. Local validation returned 0 for all four scopes and capacities. The cap-four repeat matched every graph, plan, Markdown and CSV file byte-for-byte. The maintainer and Neon accepted the first three batch boundaries. The Orchard.Profile migration has a staging check before merge. CI baseline approval remains open.

The pilot used tool source commit `1942185b9ad8a4f3d0784d2176f482bf8941bbf5` (CLI assembly version `1.0.0.0`) and Orchard commit `5953441c0b9ed91db83c7cd824aa13016f3c7940`. The exact restore and build recipe, VS components, .NET Framework 4.8 reference assemblies and binlog digests are in the [capture record](capture.md). Binlogs and generated reports live under the local artifact directories.

## Reproduce the plans

```powershell
dotnet build src/GraphCli/GraphCli.csproj -c Release
$cli = '.\src\GraphCli\bin\Release\net48\msbuild-graph.exe'
$orchard = '../orchard-capture'
$capture = 'artifacts/orchard-baseline'
$out = 'artifacts/orchard-review'
& $cli plan "$orchard/src/Orchard.sln" --manifest "$capture/solution.json" --phase runtime --max-batch-size 4 --out "$out/cap4"
& $cli plan "$orchard/src/Orchard.sln" --manifest "$capture/solution.json" --phase runtime --max-batch-size 2 --out "$out/cap2"
& $cli plan "$orchard/src/Orchard.sln" --target Orchard.Framework --manifest "$capture/solution.json" --phase runtime --max-batch-size 4 --out "$out/framework-target"
& $cli plan "$orchard/src/Orchard/Orchard.Framework.csproj" --manifest "$capture/project.json" --phase runtime --max-batch-size 4 --out "$out/framework-root"
& $cli plan "$orchard/src/Orchard.sln" --manifest "$capture/solution.json" --phase runtime --max-batch-size 4 --out "$out/cap4-repeat"
foreach ($run in 'cap4', 'cap2', 'framework-target', 'framework-root', 'cap4-repeat') {
    & $cli validate --graph "$out/$run/graph.json" --plan "$out/$run/plan.json"
    if ($LASTEXITCODE) { throw "Unexpected validation exit for $run" }
}
foreach ($file in (Get-ChildItem -File "$out/cap4" | Where-Object Name -ne 'run-metadata.json').Name) {
    if ((Get-FileHash "$out/cap4/$file").Hash -ne (Get-FileHash "$out/cap4-repeat/$file").Hash) {
        throw "Unstable output $file"
    }
}
```

Each graph fingerprint uses SHA-256.

| Run | Scheduled / in scope | Graph fingerprint |
| --- | ---: | --- |
| Solution cap 4 | 88 / 88 | `d3e3deff777465d873d89c9f56b20942eef70d02c2016caf1668792dbc527153` |
| Solution cap 2 | 88 / 88 | `b4521c71dfdf6d0a7d343069d1422b062f48b203182bfd0a05db6800c7cf9fe6` |
| Framework solution target | 2 / 2 | `d4a636191365c27c8d5fdc106aaa525696c0e4f8238576fda892bc885c402015` |
| Framework project root | 2 / 2 | `b0ee3a4294d0c45902775b1df4cc6463b88482ee6a22e92af2f665272e7af282` |

## Source and evidence reconciliation

The pinned solution contains 88 C# project entries and 79 declarations in the Orchard.Web `ProjectDependencies` section. All 88 entries mapped to Release and compiled successfully, with no exclusions or additional project IDs discovered outside the solution. The 79 declarations correspond to 79 distinct applicable ordering pairs. The binary log records matching invocations for all 79, classified as 78 solution invocations and one direct project-reference invocation. Across typed build and runtime-compatibility evidence, there are 392 distinct hard prerequisite-to-consumer pairs. The declaration count describes solution ordering. Compilation provenance is represented separately in the same snapshot. [Pinned Orchard solution](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/src/Orchard.sln)

| Trace | Reproduction in the cap-four export |
| --- | --- |
| Orchard.Profile → Orchard.Web | Find `E-fc6802932843d12cdcf14069` in `dependencies.csv`. Its source locator is the Orchard.Web GUID's `ProjectDependencies` entry for Orchard.Profile. Find the same pair under `solutionBuild` for the logged `ResolveProjectReferences/MSBuild` invocation. |
| NHibernate.Linq → Orchard.Framework | `E-97d0cd9b6cf670ea917efc1c` points to the evaluated `ProjectReference` in Orchard.Framework. `E-f44efef0dbd2596fbd829d9c` records its invocation. `E-23f9b70a10a803f4c0f9cb6d` is the primary DLL under the producer's Release output path. |
| Autofac in Orchard.Framework | `E-fa6391ec6057319d687beb3a` points to `ResolveAssemblyReference/ResolvedFiles` and `src/packages/autofac.3.5.2/lib/net40/autofac.dll`. It contributes zero project ordering pairs. |

The stable CSV locators can be replayed against the recorded binlog with MSBuild diagnostic text output. The standalone `evidence` command also prints the event context identifiers for that log. The conditional reference was verified on Commerce. Orders imports the Billing → Orders project requirement from `ReleaseReferences.props` in Release only. The incomplete Commerce replay records a Release coverage gap and a separate intentional Debug exclusion for WcfClient. The hand-authored overlap fixture confirms that one descendant can retain two causes while appearing once in the report. The two root causes count three and one distinct descendants respectively, including one shared descendant. [Commerce expectations](../../fixtures/Commerce/README.md)

## Capacity and scope

| Measure | Cap four | Cap two |
| --- | ---: | ---: |
| Total batches | 86 | 86 |
| Intentional singletons | 85 | 84 |
| Two-project batches | 0 | 2 |
| Three-project batches | 1 | 0 |
| Test-to-production reference pairs assigned to separate batches | 48 | 48 |
| Distinct consumers outside a grouped batch that acquire waits | 4 | 4 |
| Added-wait rows by contributing batch | 8 | 4 |
| Review causes | 0 | 0 |

Cap four proposes Orchard.Media, Orchard.MediaPicker and Orchard.Rules together in B022. Cap two keeps the first pair and puts Orchard.Rules with Orchard.CustomForms in B041. The shared `Modules.Deprecated` solution folder supplies grouping evidence for those projects. At cap four, Core.Tests and Tests.Modules both acquire waits for MediaPicker and Rules. At cap two, those suites gain a wait for MediaPicker. Inspect the report before treating a deprecated-module grouping as one migration change. Eight confirmed suites had uncertain module breadth and two were wide. The pilot produced no dedicated library/test pair, while the Commerce fixture exercised this pairing rule.

Solution-target and project-root planning both schedule NHibernate.Linq before Orchard.Framework as separate singleton batches. The solution-target snapshot retains all 88 projects and shows Orchard.Web as a known consumer outside the target scope. The project-root snapshot contains only two projects and states its narrower consumer visibility.

## Windows timings

Windows 11 Pro Insider Preview build 26320 on a Ryzen 7 5700X, 8 cores and 16 logical processors, with 31.9 GiB of RAM. The 3,066,821-byte solution capture used 4.523 s for warm-cache restore and 50.786 s for the clean rebuild. The 259,360-byte project capture used 2.018 s for its separate rebuild. The first clean checkout took 12.627 s to restore. The numbers below come from fresh CLI processes after capture. Replay is included in evidence time. Reporting includes consumer impact calculation. Peak refers to the CLI process.

| Run | Wall | Inventory | Evidence | Of which replay and digest | Graph | Planning and validation | Reporting | Peak |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Solution cap 4 | 7.14 s | 4.29 s | 1.17 s | 0.92 s | 0.73 s | 0.33 s | 0.15 s | 330.4 MiB |
| Solution cap 2 | 6.27 s | 3.93 s | 0.96 s | 0.71 s | 0.75 s | 0.32 s | 0.14 s | 325.8 MiB |
| Framework solution target | 6.37 s | 4.02 s | 0.99 s | 0.74 s | 0.72 s | 0.28 s | 0.13 s | 313.7 MiB |
| Framework project root | 1.40 s | 0.92 s | 0.22 s | 0.10 s | 0.05 s | 0.04 s | 0.04 s | 72.8 MiB |
| Repeated cap 4 | 6.74 s | 4.14 s | 1.18 s | 0.92 s | 0.80 s | 0.32 s | 0.16 s | 360.0 MiB |

The representative 120-project and 160-project graphs and their planner-only measurements are recorded in [PR #18](https://github.com/knightfall/dotnet-project-graph-cluster/pull/18).

## First three cap-four batches for maintainer judgement

All three are wave-zero singletons with no prerequisite batches. Greedy selected each seed by distinct downstream count among ready wave-zero projects and found no eligible member with sufficient grouping evidence.

| Batch and member | Proposed one-PR change | Merge-time checks | Known consumers |
| --- | --- | --- | --- |
| **B001 · NHibernate.Linq** | Modernise the query provider in isolation while preserving the API and assembly identity used by Orchard.Framework. Investigate its System.ServiceModel reference during the port. | Rebuild Orchard.Framework and the full solution. Run `Orchard.Tests.LinqToNHibernateTests` through Orchard.Framework to check LINQ translation and enumeration against persisted data. | Orchard.Framework is the direct consumer, with 82 known downstream projects across the solution. |
| **B002 · Orchard command-line tool** | Modernise the command tool while preserving argument parsing, command dispatch and its external invocation contract. Review its System.Web dependency. | Run the command parser suite in `src/Tools/Orchard.Tests`, check usage output, and exercise command dispatch with the Orchard.Specs tenant-listing scenario. | Orchard.Specs, Tools/Orchard.Tests and Orchard.Web are direct consumers. Four projects are downstream. |
| **B003 · Orchard.Profile** | Modernise the profiling harness and preserve the existing site request and authentication workflows. The project carries a System.Web reference. | Run the profile suite against a configured local site. Check the warmup, admin and blog request scenarios, and confirm Orchard.Web still builds in the solution. | Orchard.Web consumes the ordering constraint. Three projects are downstream. |

### Maintainer and Neon review

| Batch | Judgement | Conditions |
| --- | --- | --- |
| B001 | Accept | Keep the high-impact provider isolated. Rebuild Orchard.Framework and the solution, then test persisted LINQ queries with the target NHibernate version. |
| B002 | Accept | Keep the command tool actionable on its own. Run its parser and command-dispatch tests. Its direct test project remains in B007 because the generic `tools` path supplies no specific module evidence. |
| B003 | Accept batch boundary | Keep the profiling harness standalone. Rebuild Orchard.Web and the solution, then verify warmup, admin and blog requests against a seeded profiling site and database before merging a live B003 migration PR. Review the System.Web reference. |

Both reviewers agreed on the three judgements. B003’s staging check applies to the migration PR for the batch. [Joint review on issue #10](https://github.com/knightfall/dotnet-project-graph-cluster/issues/10#issuecomment-7249447160)

The owner also suggested splitting B022 because `Modules.Deprecated` describes lifecycle status across modules and supplies weak evidence of a shared feature change. The review identified two classification limits behind the singleton-heavy pilot. A test suite becomes uncertain when it refers to an unclassified shared project even if its feature is identifiable. Module inference misses hierarchical feature families and the Orchard command tool and its test sibling under `Tools`. Future clustering comparisons can measure supported test pairing and false grouping against these examples. [Owner’s Orchard review](https://github.com/knightfall/dotnet-project-graph-cluster/pull/20#issuecomment-7249317327)

### Baseline checks on the pinned build

The B001 LINQ fixture passed on the pinned build. It persisted three records in SQL Server Compact, filtered for two names, and checked both the count and enumerated results. The test reaches NHibernate.Linq through Orchard.Framework, so it is absent from the graph's direct-test suggestions.

The pinned B002 command tool printed usage and returned 0. All 13 parser tests passed. Orchard.Specs installed a temporary ASP.NET site, added a tenant, and verified that `tenant list` printed the expected tenant and request host. These tests used the restored NUnit 2.7.1 runner's .NET 4 agent. Its default single-process runtime is .NET 3.5 and cannot load the .NET Framework 4.8 test assemblies. Repeat these baseline checks after the proposed changes.

The Orchard.Profile scenarios remain unverified. The pinned `src/Orchard.Profile/Readme.txt` requires a seeded profiling site on localhost port 80 and a separate test database. Release staging with `Orchard.proj /t:Package-Stage;Profiling-Stage` succeeded in 67.34 s. In a disposable SQL Server 2025 LocalDB instance, the setup recipe completed and the site reached `State: Running`. The setup CLI hung during shutdown and was stopped after the recipe finished. A separate command session then created all five test blogs.

IIS Express received access denied when registering localhost port 80. It started on port 51873, where the first login request returned HTTP 500 because Windows Application Control blocked the generated `App_global.asax.dll` with HRESULT `0x800711C7`. This prevented verification of sign-in and the warmup, admin and blog workload. The temporary server and LocalDB instance were stopped. When B003 is tested on a suitable host, verify status codes and successful sign-in explicitly. The profile client also reads HTTP error responses as part of its load run.

```powershell
$pilotRoot = (Resolve-Path $orchard).Path
& "$pilotRoot/src/Tools/Orchard/bin/Release/Orchard.exe" '/?'
$nunit = "$pilotRoot/src/packages/NUnit.Runners.2.7.1/tools/nunit-console.exe"
$flags = @('/nologo', '/noshadow', '/nothread', '/framework:net-4.0')
$work = (Resolve-Path $out).Path
& $nunit "$pilotRoot/src/Tools/Orchard.Tests/bin/Release/Orchard.Tests.dll" @flags "/work:$work" "/result:$work/orchard-command-parser-tests.xml"
& $nunit "$pilotRoot/src/Orchard.Tests/bin/Release/Orchard.Framework.Tests.dll" @flags "/work:$work" "/result:$work/orchard-nhibernate-tests.xml" /run:Orchard.Tests.LinqToNHibernateTests
& $nunit "$pilotRoot/src/Orchard.Specs/bin/Release/Orchard.Specs.dll" @flags "/work:$work" "/result:$work/orchard-tenant-command-spec.xml" /run:Orchard.Specs.Tests.MultipleTenantManagementFeature.ListingTenantsFromCommandLine
```

## Candidate baseline files

After recording the batch judgements, approve an exact graph and plan pair for the agreed-plan check. If the review requests membership changes, validate the edited plan against its matching graph and record its new file digest. The two generated whole-solution pairs currently have these SHA-256 file digests.

| Pair | `graph.json` | `plan.json` |
| --- | --- | --- |
| `cap4` | `500c4f2937ca0e87f1d669f79666318e03ff0fae48723fe101b37e3c4e4f7af5` | `07bef335c2e3b5e37abb835f06278dcc2ea1556dd6064cff507aec0d01a68aa2` |
| `cap2` | `920f5ab7dfb1557f6253c236dbd0fc3531ac23c73351500c622c444fd37ba5bb` | `f5e1bc96be9a89a057d1cbcd3131c3c2ab63be03ec054e60d8a68943d6d92248` |
| Proposed cap-four B022 split | `500c4f2937ca0e87f1d669f79666318e03ff0fae48723fe101b37e3c4e4f7af5` | `a2d50d14ae519b7aa6b01b174e976aae2e3413916b5c1657fd6360caf0db1c9a` |

The proposed split keeps Orchard.Media in B022 and assigns Orchard.MediaPicker and Orchard.Rules to `orchard-media-picker` and `orchard-rules`. Keep every other batch ID and member as generated in `cap4/plan.json`. Validate the edited plan against `cap4/graph.json` and export with `--out cap4-split-b022`. The exported plan validated with exit 0 and covers 88 projects in 88 singleton batches. All eight added-wait rows from the original cap-four plan disappeared.
