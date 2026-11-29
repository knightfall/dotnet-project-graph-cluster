# Knightfall ProjectGraph

The `project-graph` command uses MSBuild evaluations and binary logs to plan dependency-ordered .NET modernisation batches. It exports editable plans, split solutions, solution filters, and interactive reports that open offline.

## Install

Install from NuGet.org once the first package is published:

~~~powershell
dotnet tool install -g Knightfall.ProjectGraph
project-graph --version
~~~

To pin the tool in a repository:

~~~powershell
dotnet new tool-manifest
dotnet tool install Knightfall.ProjectGraph
dotnet tool run project-graph --version
~~~

Use a .NET 10 SDK for SDK-style project evaluation and capture. Plain plan validation and agreed-plan checks only need a compatible .NET runtime. For classic projects, use Windows x64 with .NET Framework 4.7.2, 4.8, or 4.8.1 and Visual Studio 2022 17.14+ or compatible Build Tools. Install the workloads and targeting packs required by the projects.

## Quickstart

~~~powershell
project-graph capture App.sln --host auto --restore --out artifacts/capture
project-graph plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --strategy islands --emit-sln --emit-slnf --out artifacts/plan
~~~

Open `artifacts/plan/report.html` locally to inspect dependencies and edit batches. An existing binlog can be passed directly to `plan --binlog`.

## Build and test locally

Install the .NET 10 SDK to build the CLI and analyze SDK-style projects. Windows builds bundle an x64 .NET Framework 4.7.2 evaluation worker for classic projects. To evaluate and build legacy solutions, install Visual Studio 2022 17.14 or newer or compatible Build Tools with MSBuild, the Web development build tools, and the targeting packs for your projects. The full fixture suite uses both evaluation hosts. See [Microsoft's SDK compatibility table](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs).

```powershell
dotnet restore
dotnet test -c Release --no-restore
$cli = (Resolve-Path ./src/GraphCli/bin/Release/net10.0/project-graph.exe).Path
& $cli --help
& $cli probe tests/host/Web/Common.csproj tests/host/Sdk/Common.csproj
& $cli probe tests/host/Broken.csproj
```

The probe prints the evaluation host, MSBuild version, evaluated imports, SDK version and compile items with their defining import. The last command intentionally fails with exit 2. Use `--eval-host dotnet` to evaluate SDK-style projects in-process, or `--eval-host msbuild` to use the bundled Windows worker. Auto selects the host from the relevant projects and the capture. Set `GRAPH_VS_INSTANCE` to select an installed Visual Studio root, or pass `--msbuild` for a specific desktop executable. To pin the SDK in the isolated smoke fixture, set `GRAPH_TEST_SDK_VERSION` to an installed compatible SDK version. Production evaluation uses the source tree's SDK resolution.

## File contract

[The example files](examples/v1) are hand-authored examples. The capture manifest records the original checkout and toolchain. Resolve log paths and an explicit `repositoryRoot` relative to the manifest, and entry points relative to that root. When the root is omitted, walk up from the input to the nearest Git checkout, falling back to the input directory. Each capture identifies its solution selection and effective invocation properties. Each evaluated project context records its own configuration, platform, framework and global properties. Two SDK contexts in the example belong to one changeable project.

Project IDs use normalised repository-relative paths, forward slashes and invariant lowercase. Keep the original spelling for display. Distinct files colliding under Windows path semantics are an input error. A same-volume path outside the root receives the prefix `external:` and a relative path including its upward traversal. A cross-volume path needs a source mapping before it can contribute a portable identity.

A version 1 graph records scope, projects, contexts, typed edges with evidence IDs, review dispositions and the phase and cap. Every graph field except the top-level `fingerprint` contributes to SHA-256. Recursively sort object keys ordinally and graph set arrays by the ordinal compact JSON of each canonical element. Hash the resulting compact JSON as UTF-8 without BOM. Use JSON strings for labels and identifiers, integers for counts and booleans for flags. Keep timestamps and absolute capture paths in the manifest. The plan references the digest and holds opaque batch IDs, ordered project IDs and review project IDs. Membership order is significant.

Exit 0 denotes success, 2 invalid invocation/input, 3 an invalid plan, and 4 a valid plan with in-scope review work.

## Validate a plan

```powershell
& $cli validate --graph examples/v1/graph.json --plan examples/v1/plan.json
```

The validator checks exact coverage, authoritative review dispositions, the graph's size cap, prerequisites and cycles between batches. It derives batch prerequisites and waves from the graph and the supplied membership order. Batch IDs are case-sensitive strings and remain as supplied. A review entry can be a project ID or an object with `project` and `causeIds`. When causes are supplied, they must match the graph.

## Inspect evaluated inputs

After running the [fixture capture](fixtures/Commerce/README.md), inspect a selected solution or project through the executable:

```powershell
& $cli inventory fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json > inventory.json
& $cli inventory fixtures/Commerce/Clients/WcfClient/WcfClient.csproj --manifest artifacts/commerce/project.json > project-inventory.json
```

The JSON records per-selection membership, mappings, evaluated instances, source imports and direct declarations. A project may have several evaluations under the same solution selection. A reference with multiple unresolved framework matches retains its candidate evaluation IDs for reconciliation with logged builds. A failed branch retains its diagnostic while other reachable projects remain available. Verify observed build execution and binary provenance against the capture logs.

## Inspect captured build evidence

```powershell
& $cli evidence fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json > evidence.json
./scripts/VerifyEvidence.ps1 -Cli $cli -CommerceCapture artifacts/commerce
```

The evidence command reads MSBuild Structured Logger records, validates available capture metadata and reports coverage by evaluated project instance. A successful compilation establishes observed coverage. A clean-only or incremental capture can therefore leave expected coverage gaps. The JSON retains diagnostics for missing, failed and mismatched captures.

Resolver observations retain the direct or transitive output parameter, task context, resolved path and original reference metadata. Binary ownership requires a current compiler output and any observed copy chain. The capture recipe uses English MSBuild task messages for actual copy operations. Captures in other locales can leave copy ownership unresolved. The source check compares tracked input files and root build settings against a recorded Git revision when available.

## Capture a build or import a binlog

`capture` writes a schema-v1 manifest, binlogs, and per-step exit codes, elapsed time, and sampled parent-process memory into a new directory. By default it rebuilds with the Release configuration. Auto host selection uses the .NET SDK for SDK-style projects and Visual Studio MSBuild for classic projects. Use `--dotnet <path>` or `--msbuild <path>` to select a specific binary.

~~~powershell
& $cli capture App.sln --host dotnet --restore --out artifacts/capture
& $cli plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --out artifacts/plan
& $cli capture Commerce.sln --host msbuild --target Billing --out artifacts/billing-capture
& $cli plan App.sln --capture --host dotnet --restore --phase runtime --max-batch-size 4 --out artifacts/one-shot
& $cli plan App.sln --binlog ci-build.binlog --phase runtime --max-batch-size 4 --out artifacts/imported-plan
& $cli capture App.sln --from-binlog ci-build.binlog --out artifacts/imported-capture
~~~

Repeat `--selection "Debug|Any CPU"` and `--selection "Release|Any CPU"` to capture both configurations. Use `--target` to select solution projects and `--property Key=Value` for global build properties. With targeted restores the CLI restores the requested projects directly. Use `--restore-tool` to select MSBuild, .NET, or NuGet explicitly. For a targeted mixed build, NuGet restores `packages.config` files and the build host restores PackageReference projects. Use `--allow-failed-build` to write a manifest for a failed build with a usable binlog. One-shot plans save their capture in `<out>/capture` by default, and `--capture-out` saves it separately. Binlog import copies the log and reads the invocation from it without starting a build.

`steps.json`, `capture.json`, and `.binlog` files can record build arguments and properties verbatim. If you plan to share a capture, avoid passing secrets or tokens through `--property` or `--msbuild-arg`.

## Export a scheduling graph

```powershell
& $cli graph fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 > graph.json
& $cli graph fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json --phase format --max-batch-size 4 --target Billing > billing-graph.json
```

The graph uses prerequisite-to-consumer arcs and assigns earliest waves to schedulable projects. Repeat `--target` on a solution to schedule the union of the requested projects and their prerequisites. Use a solution project name or a repository-relative project path to disambiguate. The graph keeps the full solution inventory and reports downstream project declarations from consumers outside the target cone. Only confirmed dependencies affect order and added waits. Version 1 graphs store a single target in `scope.target` and multiple targets in the ordinal-sorted `scope.targets` array. Runtime planning includes proved primary binary relationships. Format planning uses build ordering. Each blocked project retains its direct and inherited causes and a witness path. Graph fingerprinting preserves the order of witness paths and copy chains.

Frontier Greedy seeds a batch by lowest project wave, greatest distinct downstream count, and ordinal project ID. It adds ready dedicated tests first, then directly related projects in the same feature, then feature siblings with a shared prerequisite. Members with different migration risks stay separate unless a dedicated test directly validates the change. The planner independently validates the result and computes tests to run and waits added for downstream consumers.

Use `plan --strategy islands` for topology-based batching. The planner removes redundant dependency edges, peels highly connected projects into singleton boundary hubs, and keeps the remaining connected projects together when their build order, phase risks, and cap allow. Both strategies use the same graph snapshot and validator. Compare the batch counts, hub and island counts, maximum batch wave, and added waits in `report.md` or `run-metadata.json`. The default is `--strategy greedy`.

## Generate and edit a plan

After capturing Commerce, run:

```powershell
& $cli plan fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 --out artifacts/plan-all
& $cli plan fixtures/Commerce/Commerce.sln --target Billing --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 --out artifacts/plan-billing
& $cli plan fixtures/Commerce/Clients/WcfClient/WcfClient.csproj --manifest artifacts/commerce/project.json --phase format --max-batch-size 2 --out artifacts/plan-project
Copy-Item artifacts/plan-all/plan.json artifacts/edited-plan.json
# Edit batch IDs, membership, or member order in artifacts/edited-plan.json.
& $cli validate --graph artifacts/plan-all/graph.json --plan artifacts/edited-plan.json --out artifacts/reviewed-plan
```

Each run publishes a complete report into a new output directory. The editable plan contains batch membership and order. The Markdown report and CSV tables derive waves, prerequisites, risks, validation suites and downstream impact. Use the evidence IDs in the dependency and review reports to find their observations in `evidence.csv`. Planning writes capture metadata and stage timings to `run-metadata.json`.

Open `report.html` directly from disk for the wave board, dependency matrix, and visual plan editor. Select a batch to see its build cone and blast radius, or select a matrix cell to inspect the underlying evidence. The editor checks membership, order, capacity, and batch cycles as you work. Download `edited-plan.json` and run the displayed `validate` command against the original graph.

The Graphviz roadmap groups batches by wave and draws essential dependencies. Render it with `dot -Tsvg artifacts/plan-all/batch-graph.dot -o roadmap.svg`. Add `--emit-slnf` to `plan` or `validate --out` to write a filter per batch under `slnf/`. The filter lists batch members and confirmed prerequisites that belong to the original solution. MSBuild also follows their project references to prerequisites outside the solution. Check `MembersRequiringDirectBuild` in `slnf/index.csv` for batch members that the captured build invocations do not reach from any project in the filter. The CLI also names those projects in a warning.

```powershell
& $msbuild artifacts/plan-all/slnf/B001.slnf /t:Build /p:Configuration=Release '/p:Platform=Any CPU'
```

Keep `run-metadata.json` beside the graph when regenerating filters from another checkout, or run `validate` from the input checkout. Filter paths are relative when the output and solution are on the same volume. A cross-volume filter uses the full solution path.

Add `--emit-sln` or `--emit-slnx` to `plan` or `validate --out` to export standalone solutions alongside the reports. Use `--sln-group batch,wave,cone` to export per-batch, per-wave, and whole-scope solutions. The default group is `batch`. Closure scope includes confirmed C# prerequisites, including projects omitted from the source solution. Use `--sln-scope members` to include only the group's projects. Each format's `index.csv` lists the included projects by count and reports omitted prerequisites, unresolved paths, and members that need a direct build.

~~~powershell
& $cli validate --graph artifacts/plan-all/graph.json --plan artifacts/edited-plan.json --out artifacts/split-plan --emit-sln --emit-slnx --sln-group batch,wave,cone
dotnet build artifacts/split-plan/slnx/scope.slnx
~~~

Use `--sln-flatten-folders` to omit source solution folders, `--sln-exclude-tests` for a production-only grouping, and `--sln-prefix` for output names. When moving the files, pass the intended final directory as `--sln-path-base`, then copy the exports there before opening or building them. The reports link to the generated files and show build commands.

For a mixed solution, restore the requested projects and their dependencies, then rebuild them through the solution to preserve its configuration mappings and solution-level dependencies.

```powershell
& $msbuild App.sln '/t:TargetA:Rebuild;TargetB:Rebuild' /p:Configuration=Release '/p:Platform=Any CPU' /bl:targets.binlog
& $cli plan App.sln --target TargetA --target TargetB --manifest targets.json --phase runtime --max-batch-size 4 --out artifacts/targets
```

In `targets.json`, record the solution entry point, configuration, platform, binlog and capture target names, such as `"targets": ["TargetA:Rebuild", "TargetB:Rebuild"]`. MSBuild may require the solution folder and replace punctuation such as dots in its target names, for example `Support\My_Project:Rebuild`. The manifest can use the exact MSBuild names. For a failed solution capture, a targeted plan can reuse observed compilations when every logged build error is attributable to a known project outside the requested cone.

## Check changes against an agreed plan

After an owner accepts a graph and plan pair, keep both files under version control. Capture the candidate checkout using the same entry point and build contexts, then run:

```powershell
./scripts/CheckAgreedPlan.ps1 -Cli $cli -BaselineGraph baseline/graph.json -BaselinePlan baseline/plan.json -CandidateEntry App.sln -CandidateManifest captures/candidate.json -Out artifacts/candidate-check
```

The script forwards all targets from the accepted graph before running `check-agreed`. The check preserves the accepted internal order, batch IDs and prerequisite closure while comparing fresh constraints and coverage. Exit 0 indicates compatibility. Exit 3 indicates reversed member order, a dependency on a later accepted batch or a batch cycle formed by new constraints. Exit 4 requests review for lost coverage, a changed target set or project identity, new blockers, new phase risks or a prerequisite that removes agreed parallelism. An intentional baseline update must validate its graph and plan together and go through owner review.

The [approved Orchard baseline](baseline/orchard/README.md) records the exact pair, the candidate capture command and how the gate handles each exit code.

## Package and release

On Windows, run `dotnet pack src/GraphCli/GraphCli.csproj -c Release -o artifacts/nupkg` to create a package with the bundled desktop evaluation worker. The Release test suite installs its own package from a temporary local feed. Set `GRAPH_TEST_TOOL_PACKAGE` to an absolute `.nupkg` path and run `dotnet test -c Release --filter FullyQualifiedName~ToolPackagingTests` to check a specific package.

Windows CI uses locked NuGet dependencies, runs both test suites, installs the packed tool from a local feed, and uploads the tested package. The **Package release** workflow also audits direct and transitive dependencies and generates an SPDX 2.2 SBOM for the package contents.

Before the first production release, configure these controls:

- In GitHub, configure the `production` environment with required reviewers, a custom branch policy for `main` only, and administrator bypass disabled. Use an active `v*` tag ruleset that allows authorized maintainers to bypass the creation restriction. Use a separate active `v*` ruleset with an empty bypass list to prevent updates and deletions. Enable [immutable releases](https://docs.github.com/en/code-security/how-tos/secure-your-supply-chain/establish-provenance-and-integrity/prevent-release-changes) to lock the published release assets and tag.
- Install a dedicated GitHub App on this repository only. Grant repository **Administration: write**, **Actions: read**, and **Contents: read**. In the `production` environment, set the `RELEASE_RULESET_APP_CLIENT_ID` variable and `RELEASE_RULESET_APP_PRIVATE_KEY` secret. GitHub only shows bypass actors to callers with ruleset write access. After production approval, the workflow mints a short-lived installation token for that verification step. Publication requires visible, empty bypass lists for the update and deletion restrictions. [GitHub ruleset API](https://docs.github.com/en/rest/repos/rules#get-a-repository-ruleset)
- In NuGet.org, configure [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) for owner `knightfall`, repository `dotnet-project-graph-cluster`, workflow `release.yml`, and environment `production`. Scope it to `Knightfall.ProjectGraph` and allow new package creation for the first version. GitHub Actions exchanges an OIDC identity for a short-lived publish credential. GitHub Packages uses the repository's workflow token.

Create a protected version tag such as `v0.2.0-preview.1` at the current green `main` commit. Manually dispatch **Package release** from `main` with the tag. The default build produces a candidate with the tested package, SBOM, validation report, and a SHA-256 manifest. Review the candidate and note its run ID, attempt, and manifest digest from the run summary. To publish those exact bytes, dispatch again from the same commit with `publish` enabled and all three candidate fields populated. The workflow checks the tag, CI, and candidate before requesting production approval.

After approval, the workflow signs and verifies Sigstore provenance for the release files and a separate signed SPDX attestation for the package. It publishes the package to NuGet.org and GitHub Packages, checks both downloads against the candidate, verifies the NuGet.org repository signature, and installs and smoke-tests each download before announcing the GitHub release. To resume a partial publication, reuse the same candidate and manifest digest.

The GitHub release includes the original package, SBOM, validation report, manifest, and both signature bundles. To check the downloaded package and its SBOM with GitHub CLI, run the following with the release commit and package filename substituted:

```powershell
gh attestation verify <package.nupkg> --bundle provenance.sigstore.json --repo knightfall/dotnet-project-graph-cluster --signer-workflow knightfall/dotnet-project-graph-cluster/.github/workflows/release.yml --source-ref refs/heads/main --source-digest <release-commit> --deny-self-hosted-runners
gh attestation verify <package.nupkg> --bundle sbom.sigstore.json --predicate-type https://spdx.dev/Document --repo knightfall/dotnet-project-graph-cluster --signer-workflow knightfall/dotnet-project-graph-cluster/.github/workflows/release.yml --source-ref refs/heads/main --source-digest <release-commit> --deny-self-hosted-runners
```
