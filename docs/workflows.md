# Workflows & Recipes

This guide covers end-to-end workflows for capturing builds, choosing planning strategies, editing plans, exporting split solutions and filters, gating pull requests in CI, and inspecting raw MSBuild evidence.

---

## 1. Capturing Builds

`project-graph` combines **static MSBuild project evaluation** with **observed build logs** (`.binlog`) so it can prove binary dependencies, copy chains, conditional imports, and actual build coverage.

### Standard SDK-style or classic capture

```powershell
# Auto-detect build host (dotnet for SDK projects, VS MSBuild for classic projects)
project-graph capture App.sln --host auto --restore --out artifacts/capture

# Explicit .NET SDK host
project-graph capture App.sln --host dotnet --restore --out artifacts/capture

# Explicit Visual Studio MSBuild host with a custom executable
project-graph capture Legacy.sln --host msbuild --msbuild "C:\Program Files\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\amd64\MSBuild.exe" --restore --out artifacts/capture
```

By default, `capture` runs `/t:Rebuild` with `Configuration=Release` (and `Any CPU` for solutions, `AnyCPU` for standalone `.csproj` files).

### Capturing multiple configurations (Debug and Release)

Conditional references or imports (for example, references enabled only in `Release`) appear only in the configurations you capture. Repeat `--selection` to capture multiple configurations into one manifest:

```powershell
project-graph capture App.sln `
  --selection "Debug|Any CPU" `
  --selection "Release|Any CPU" `
  --restore --out artifacts/capture-both
```

### Targeted captures and mixed restores

When working on a subset of a large solution, pass `--target` to capture only specific projects and their prerequisites:

```powershell
project-graph capture Commerce.sln --host msbuild --target Billing --restore --out artifacts/billing-capture
```

How `--restore` behaves:
- On targeted captures, `project-graph` restores the requested projects and their solution prerequisites directly.
- Use `--restore-tool <auto|msbuild|dotnet|nuget>` to choose the restore tool explicitly.
- For targeted mixed builds using `nuget`, `nuget.exe` restores `packages.config` files (resolving the enclosing solution directory automatically) while the build host restores `PackageReference` / SDK-style projects.
- For `msbuild` restores on solutions containing `packages.config`, `project-graph` automatically adds `RestorePackagesConfig=true` unless already specified.

### Handling partially failing solutions

Use `--allow-failed-build` to still produce a capture manifest when a solution build exits non-zero but emits a usable `.binlog`:

```powershell
project-graph capture App.sln --host msbuild --allow-failed-build --out artifacts/partial-capture
```

For a failed solution capture, a targeted `plan` can reuse observed compilations when every logged build error is attributable to a known project outside the requested target cone.

### Reusing existing CI binary logs (`.binlog`)

If CI already produces `.binlog` files, skip rebuilding entirely:

```powershell
# Import into a reusable capture directory
project-graph capture App.sln --from-binlog ci-debug.binlog --from-binlog ci-release.binlog --out artifacts/imported-capture

# Or plan directly from a binlog in one step
project-graph plan App.sln --binlog ci-build.binlog --phase runtime --max-batch-size 4 --out artifacts/imported-plan
```

Binlog import copies the `.binlog` file(s) and extracts the configuration, platform, targets, properties, and toolchain straight from the log without starting a build.

### Manual MSBuild capture for mixed solutions

If you capture logs outside `project-graph capture`, restore the requested projects and their dependencies first, then rebuild them **through the solution** to preserve solution configuration mappings and solution-level project dependencies:

```powershell
MSBuild.exe App.sln '/t:TargetA:Rebuild;TargetB:Rebuild' /p:Configuration=Release '/p:Platform=Any CPU' /bl:targets.binlog
project-graph plan App.sln --target TargetA --target TargetB --manifest targets.json --phase runtime --max-batch-size 4 --out artifacts/targets
```

In a hand-written `targets.json`, record the solution entry point, configuration, platform, binlog path, and exact MSBuild capture target names—for example `"targets": ["TargetA:Rebuild", "TargetB:Rebuild"]`. Remember that MSBuild may require solution folder prefixes and replaces punctuation such as dots with underscores (e.g. `Support\My_Project:Rebuild`).

> **Locale requirement for copy chains:** Binary copy-chain detection reads English MSBuild `Copy` task messages from the `.binlog`. Captures produced under non-English locales can leave copy ownership unresolved.

> **Do not capture secrets:** `steps.json`, `capture.json`, and `.binlog` files preserve build arguments and MSBuild properties verbatim. Avoid passing secrets or NuGet tokens via `--property` or `--msbuild-arg` if the capture will be shared.

---

## 2. Planning Strategies, Phases, and Targets

### Choosing a phase (`--phase`)

| Phase | Use when | Ordering rules |
| --- | --- | --- |
| `runtime` | Migrating target frameworks (e.g. `.NET Framework` → `.NET 8/10`) | Enforces build dependencies **and** proved primary binary dependencies (including staged/copied DLLs). |
| `format` | Converting classic `.csproj` files to SDK-style format | Enforces MSBuild build ordering only. |

### Comparing strategies (`--strategy`)

Both strategies consume the exact same scheduling graph snapshot and pass through the same independent validator:

- **`greedy` *(default — Frontier Greedy)***:
  1. Seeds a batch by lowest project wave, greatest distinct downstream count, and ordinal project ID.
  2. Pulls in ready dedicated test suites first, then directly related projects in the same feature/module, then feature siblings sharing a prerequisite.
  3. Keeps projects with different migration risks separate unless a dedicated test directly validates the change.
- **`islands` *(MSBuild Islands)***:
  1. Removes redundant transitive edges from the dependency graph.
  2. Peels highly connected shared projects into singleton **boundary hubs**.
  3. Keeps remaining connected components together as **build islands** whenever build order, phase risks, and `--max-batch-size` allow.

Run both against the same capture and compare batch counts, boundary hubs, build islands, max batch wave, and added downstream waits in `report.md` or `run-metadata.json`:

```powershell
project-graph plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --strategy greedy --out artifacts/plan-greedy
project-graph plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --strategy islands --out artifacts/plan-islands
```

### Multi-target scoping (`--target`)

Repeat `--target` on a `.sln` input to schedule only the union of the requested projects and their prerequisites:

```powershell
project-graph plan Commerce.sln `
  --target Billing --target Orders `
  --manifest artifacts/commerce/solution.json `
  --phase runtime --max-batch-size 4 --out artifacts/plan-subset
```

- Pass either a solution project name (e.g. `Billing`) or a repository-relative path (e.g. `modules/billing/billing/billing.csproj`) to disambiguate duplicate names.
- The graph still retains the full solution inventory so `report.md` and `report.html` can warn you about downstream consumers outside the target cone. Only confirmed dependencies affect scheduling order and added waits.

---

## 3. Reviewing and Editing Plans

Every `plan` run publishes a self-contained output directory.

### Interactive HTML report (`report.html`)

Open `report.html` directly from disk in any modern browser (no web server or internet access required):
- **Wave board:** Inspect batches organized by parallelizable execution waves.
- **Dependency matrix:** Click any cell to inspect the underlying MSBuild evidence (`EvidenceId`, task, locator, copy hops).
- **Blast radius & build cone:** Select a batch to highlight its prerequisites and downstream consumers.
- **Visual plan editor:** Rename batch IDs, move projects between batches, or reorder members inside a batch. Capacity, membership, ordering, and batch cycles are checked live as you edit.
- Click **Download** to save `edited-plan.json` and copy the displayed `validate` command.

### Validating an edited plan and republishing reports

You can also copy and edit `plan.json` directly in a text editor, then validate and publish a fresh report bundle:

```powershell
Copy-Item artifacts/plan/plan.json artifacts/edited-plan.json
# Edit batch IDs, membership, or member order in artifacts/edited-plan.json
project-graph validate --graph artifacts/plan/graph.json --plan artifacts/edited-plan.json --out artifacts/reviewed-plan
```

### Tracing evidence in CSVs and Graphviz

- Look up any `EvidenceId` from `report.md`, `dependencies.csv`, or `review.csv` inside `evidence.csv` to see exact MSBuild tasks, locators, resolved paths, candidates, and copy hops.
- Render the Graphviz wave roadmap (`batch-graph.dot`) to SVG or PNG:

```powershell
dot -Tsvg artifacts/plan/batch-graph.dot -o artifacts/plan/roadmap.svg
```

---

## 4. Exporting Split Solutions and Solution Filters

Both `plan` and `validate --out` can generate buildable solution files for each batch, wave, or target cone.

### Split solutions (`.sln` and `.slnx`)

```powershell
project-graph validate --graph artifacts/plan/graph.json --plan artifacts/edited-plan.json `
  --out artifacts/split-plan `
  --emit-sln --emit-slnx --sln-group batch,wave,cone

dotnet build artifacts/split-plan/slnx/scope.slnx
```

Key tuning options:
- **`--sln-group batch,wave,cone`**: Export per-batch solutions (`B001.sln`), per-wave solutions (`wave-01.sln`), and/or a whole-scope solution (`scope.sln`). Default is `batch`.
- **`--sln-scope closure` *(default)* vs `members`**: `closure` includes confirmed C# prerequisites, even if they were omitted from the original `.sln`. `members` includes only projects assigned to that group.
- **`--sln-exclude-tests`**: Emit production-only solutions without test projects.
- **`--sln-flatten-folders`**: Remove original solution folders for a flat layout.
- **`--sln-prefix <prefix>`**: Add a filename prefix (e.g. `mig-`).
- **`--sln-path-base <dir>`**: Compute relative project paths as if the generated `.sln`/`.slnx` files already live in `<dir>`. Pass the final destination directory, then copy the exported files there before opening or building them.

Check `sln/index.csv` or `slnx/index.csv` for `MemberCount`, `IncludedProjectCount`, `AddedNonSolutionProjects`, `ExternalPrerequisiteCount`, `SkippedProjects`, and `MembersRequiringDirectBuild`.

### Solution filters (`.slnf`)

```powershell
project-graph plan App.sln --manifest artifacts/capture/capture.json `
  --phase runtime --max-batch-size 4 --emit-slnf --out artifacts/plan

MSBuild.exe artifacts/plan/slnf/B001.slnf /t:Build /p:Configuration=Release "/p:Platform=Any CPU"
```

- Each `.slnf` lists the batch's members plus confirmed prerequisites that belong to the original `.sln` (MSBuild automatically follows `<ProjectReference>` links to prerequisites outside the `.sln`).
- Filter paths to the parent `.sln` are relative when on the same volume, or absolute when cross-volume.
- Check `MembersRequiringDirectBuild` in `slnf/index.csv` (and stderr warnings) for batch members not reached by any project in the filter during the captured build.
- When regenerating filters or split solutions via `validate --out` from another checkout or directory, keep `run-metadata.json` alongside `graph.json`, or run `validate` from the original input checkout.

---

## 5. Enforcing an Agreed Plan in CI

Once stakeholders approve a `graph.json` and `plan.json` pair, commit both files to source control as a baseline. On subsequent pull requests, capture the candidate checkout with the same entry point and build contexts, build a candidate graph, and run `check-agreed`:

```powershell
# Using the CLI directly
project-graph graph App.sln --manifest artifacts/candidate/capture.json --phase runtime --max-batch-size 4 > artifacts/candidate-graph.json
project-graph check-agreed --baseline-graph baseline/graph.json --baseline-plan baseline/plan.json --candidate-graph artifacts/candidate-graph.json
```

Or use the helper script from this repository (which automatically validates the baseline and forwards all targets from `baseline/graph.json`):

```powershell
./scripts/CheckAgreedPlan.ps1 `
  -Cli (Get-Command project-graph).Source `
  -BaselineGraph baseline/graph.json `
  -BaselinePlan baseline/plan.json `
  -CandidateEntry App.sln `
  -CandidateManifest captures/candidate.json `
  -Out artifacts/candidate-check
```

### Interpreting CI gate exit codes

| Exit | CI Action | Reason |
| ---: | --- | --- |
| `0` | Pass | Schedule and coverage are unchanged, or all changes are compatible with the accepted order. |
| `2` | Fail build | Invocation, input, or baseline validation error. |
| `3` | Block merge | Hard ordering violation: reversed member order within a batch, dependency on a later batch, or a new batch cycle. |
| `4` | Require owner review | Lost coverage, changed targets/project IDs, new blockers, new phase risks, or a new prerequisite removing agreed parallelism. |

An intentional baseline update must validate the updated `graph.json` and `plan.json` together and go through owner approval. See [baseline/orchard/README.md](../baseline/orchard/README.md) for an approved real-world baseline.

---

## 6. Inspecting Raw Evaluation and Evidence

When diagnosing unexpected edges, missing coverage, or MSBuild evaluation errors, drop down to the lower-level commands:

```powershell
# 1. Check which MSBuild host, imports, SDK, and Compile items a project evaluates with
project-graph probe path/to/Project.csproj

# 2. Dump evaluated project inventory (selections, mappings, multi-targeted contexts, imports)
project-graph inventory App.sln --manifest artifacts/capture/capture.json > inventory.json

# 3. Dump reconciled build-log evidence and per-instance coverage
project-graph evidence App.sln --manifest artifacts/capture/capture.json > evidence.json

# 4. Dump the raw scheduling graph snapshot without running a planner
project-graph graph App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 > graph.json
```

Notes when interpreting `inventory` and `evidence`:
- A single `.csproj` can have multiple evaluated instances under one solution selection (for example, multi-targeted `TargetFrameworks` produce an outer evaluation plus one inner evaluation per framework).
- A reference with multiple unresolved framework matches retains its `candidates` evaluation IDs for reconciliation against logged builds.
- A failed evaluation branch retains its diagnostic while other reachable projects remain available.
- Observed coverage requires a **successful compilation** in the `.binlog`. Clean-only or incremental builds can leave expected coverage gaps.
- Source checks compare tracked input files and root build settings against `sourceRevision` when the capture was recorded from a clean Git revision.
