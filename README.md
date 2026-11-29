# Dotnet ProjectGraph

`project-graph` analyzes MSBuild evaluations and binary logs (`.binlog`) from `.sln` or `.csproj` inputs to produce dependency-ordered .NET modernisation plans. It exports editable JSON plans, CSV tables, Graphviz roadmaps, standalone split solutions (`.sln`/`.slnx`), solution filters (`.slnf`), and an interactive HTML report that opens offline.

```text
  .sln / .csproj  ──▶  capture  ──▶  capture.json + *.binlog
                                             │
  existing .binlog ──────────────────────────┴──▶  plan  ──▶  report.html, report.md,
                                                              plan.json, graph.json, CSVs,
                                                              optional sln/ slnx/ slnf/
                                                                     │
                             edit in report.html or plan.json  ◀─────┘
                                     │
                                     ▼
                                  validate  ──▶  updated reports & split solutions
                                     │
                              commit baseline
                                     │
                                     ▼
                                check-agreed  ──▶  CI gate for future PRs
```

## Requirements

| Use case | Requirements |
| --- | --- |
| Validate plans & run CI checks (`validate`, `check-agreed`) | Compatible .NET 10+ runtime (Windows, Linux, or macOS) |
| Capture & analyze SDK-style projects | .NET 10 SDK (Windows, Linux, or macOS) |
| Capture & analyze classic .NET Framework projects | Windows x64, .NET Framework 4.7.2 / 4.8 / 4.8.1, and Visual Studio 2022 17.14+ (or Build Tools) with the workloads and targeting packs required by your projects |

> Classic `.csproj` evaluation uses the Windows x64 `net472-host` worker bundled inside the tool package. See [Microsoft's SDK compatibility table](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs).

## Install

Install globally from NuGet.org:

```powershell
dotnet tool install -g Knightfall.ProjectGraph
project-graph --version
```

Or pin the tool in a repository with a local tool manifest:

```powershell
dotnet new tool-manifest
dotnet tool install Knightfall.ProjectGraph
dotnet tool run project-graph --version
```

## Quickstart

Pick the workflow that matches what you have:

### 1. Capture once, then plan (recommended)

Separating `capture` and `plan` lets you adjust batch size, strategy, phase, or targets without rebuilding your solution.

```powershell
project-graph capture App.sln --host auto --restore --out artifacts/capture
project-graph plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --strategy islands --emit-sln --emit-slnf --out artifacts/plan
```

### 2. One-shot capture and plan

```powershell
project-graph plan App.sln --capture --host auto --restore --phase runtime --max-batch-size 4 --out artifacts/plan
```

The capture is saved to `artifacts/plan/capture` (use `--capture-out <dir>` to place it elsewhere).

### 3. Plan directly from an existing CI binary log

No build is executed—`project-graph` reads the build invocation straight from the `.binlog`:

```powershell
project-graph plan App.sln --binlog ci-build.binlog --phase runtime --max-batch-size 4 --out artifacts/plan
```

### Inspect the result

Open `artifacts/plan/report.html` directly from disk in any browser. It works completely offline and includes a wave board, dependency matrix with underlying MSBuild evidence, blast-radius view, and a visual batch editor.

> **Important:** `--out` must always point to a **new** (non-existent) directory so previous runs are never silently overwritten.

## Core Concepts

- **Phases (`--phase`)**
  - `runtime` — Plans target-framework / runtime migration. Enforces MSBuild build order **and** proved primary binary dependencies (including copied or staged DLLs).
  - `format` — Plans SDK-style `.csproj` format conversion. Enforces build ordering only.
- **Strategies (`--strategy`)**
  - `greedy` *(default)* — **Frontier Greedy**: seeds batches by lowest wave and highest downstream impact, adding ready dedicated tests and same-feature siblings while separating projects with different migration risks.
  - `islands` — **MSBuild Islands**: removes redundant transitive edges, isolates highly connected shared projects as singleton boundary hubs, and groups remaining connected components into build islands within the batch cap.
- **Waves, Batches, and Review Items**
  - Schedulable projects are assigned to **batches** (capped at `--max-batch-size`) and grouped into parallelizable **waves** derived strictly from confirmed dependencies.
  - Projects with dependency cycles, missing build coverage, or ambiguous/competing binary ownership are never guessed; they are placed in **review** with root-cause IDs and witness paths.
- **Targeted Scoping (`--target`)**
  - Repeat `--target <ProjectNameOrRelativePath>` on a solution to schedule only the requested projects and their prerequisite cone. Downstream consumers outside the cone are still reported in the impact analysis.
- **Build & Evaluation Hosts (`--host`, `--eval-host`)**
  - `auto` *(default)* picks `dotnet` for SDK-style projects and Visual Studio `msbuild` for classic projects. Override with `--host`/`--eval-host`, `--dotnet <path>`, `--msbuild <path>`, or the `GRAPH_VS_INSTANCE` environment variable.

## Commands at a Glance

| Command | Purpose | Typical invocation |
| --- | --- | --- |
| `capture` | Build (or import `.binlog` files) and write a schema-v1 capture manifest | `project-graph capture App.sln --restore --out artifacts/capture` |
| `plan` | Build a scheduling graph, generate batches, validate, and export reports | `project-graph plan App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 --out artifacts/plan` |
| `validate` | Validate a `plan.json` (including hand-edited plans) against `graph.json` and optionally re-export reports / split solutions | `project-graph validate --graph artifacts/plan/graph.json --plan edited-plan.json --out artifacts/reviewed` |
| `check-agreed` | Verify a freshly captured candidate graph against a committed baseline graph and plan | `project-graph check-agreed --baseline-graph baseline/graph.json --baseline-plan baseline/plan.json --candidate-graph candidate-graph.json` |
| `graph` | Print the deterministic scheduling graph JSON (`graph.json`) to stdout | `project-graph graph App.sln --manifest artifacts/capture/capture.json --phase runtime --max-batch-size 4 > graph.json` |
| `inventory` | Print evaluated MSBuild project inventory JSON to stdout | `project-graph inventory App.sln --manifest artifacts/capture/capture.json > inventory.json` |
| `evidence` | Print build-log evidence and coverage JSON to stdout | `project-graph evidence App.sln --manifest artifacts/capture/capture.json > evidence.json` |
| `probe` | Diagnostic check of MSBuild host, imports, SDK version, and compile items for one or more `.csproj` files | `project-graph probe path/to/Project.csproj` |
| `--version` / `--help` | Print tool version (`-v`, `version`) or full CLI usage (`-h`) | `project-graph --help` |

See the [CLI Reference](docs/cli-reference.md) for every flag, default value, and constraint.

## Common Workflows

### Edit a plan and regenerate reports

1. Open `artifacts/plan/report.html` and drag/reorder projects between batches (the editor checks capacity, membership, order, and cycles live), or edit `plan.json` directly.
2. Download `edited-plan.json` from the HTML report.
3. Validate and publish fresh reports, split solutions, or filters against the original `graph.json`:

```powershell
project-graph validate --graph artifacts/plan/graph.json --plan edited-plan.json --out artifacts/reviewed-plan --emit-sln --emit-slnf
```

### Export split solutions (`.sln`, `.slnx`) and solution filters (`.slnf`)

Add export flags to `plan` or `validate --out`:

```powershell
project-graph plan App.sln --manifest artifacts/capture/capture.json `
  --phase runtime --max-batch-size 4 --out artifacts/plan `
  --emit-sln --emit-slnx --emit-slnf --sln-group batch,wave,cone
```

- `--emit-sln` / `--emit-slnx` writes standalone solutions grouped by `batch` *(default)*, `wave`, and/or `cone` (`--sln-group`). By default (`--sln-scope closure`), each solution includes confirmed C# prerequisites even if they were omitted from the original `.sln`. Use `--sln-scope members` for group members only.
- `--emit-slnf` writes one `.slnf` filter per batch containing the batch's members and confirmed in-solution prerequisites.
- Check `index.csv` inside `sln/`, `slnx/`, or `slnf/` for project counts and any `MembersRequiringDirectBuild`.

### Enforce an agreed plan in CI

Commit the accepted `graph.json` and `plan.json` to your repository. On pull requests, generate a fresh candidate graph with the same phase, batch cap, and targets, then run `check-agreed`:

```powershell
project-graph graph App.sln --manifest artifacts/candidate/capture.json --phase runtime --max-batch-size 4 > artifacts/candidate-graph.json
project-graph check-agreed --baseline-graph baseline/graph.json --baseline-plan baseline/plan.json --candidate-graph artifacts/candidate-graph.json
```

If you are working from this repository, [scripts/CheckAgreedPlan.ps1](scripts/CheckAgreedPlan.ps1) automates target forwarding and baseline checks. See [baseline/orchard/README.md](baseline/orchard/README.md) for a real-world baseline example.

### Render the Graphviz wave roadmap

```powershell
dot -Tsvg artifacts/plan/batch-graph.dot -o artifacts/plan/roadmap.svg
```

## Output Directory Layout

Running `plan` (or `validate --out`) creates a new output directory containing:

| File / Folder | Description |
| --- | --- |
| `report.html` | Offline interactive wave board, dependency matrix, evidence inspector, and visual plan editor |
| `report.md` | Human-readable Markdown summary with batch tables, risks, validation suites, downstream impact, and root-cause review items |
| `plan.json` | Editable batch plan (batch IDs, ordered members, review entries, and `graphFingerprint`) |
| `graph.json` | Deterministic schema-v1 scheduling graph with SHA-256 fingerprint, projects, contexts, edges, evidence, and causes |
| `batch-graph.dot` | Graphviz DOT wave roadmap showing essential batch dependencies |
| `projects.csv`, `batches.csv`, `batch-dependencies.csv`, `dependencies.csv`, `evidence.csv`, `review.csv` | Tabular exports for spreadsheets, scripts, or BI tools (cross-referenced by `EvidenceId`) |
| `run-metadata.json` | Tool version, strategy metrics, capture metadata, and per-stage timings |
| `sln/`, `slnx/`, `slnf/` | Optional split solutions or solution filters with an `index.csv` summary |
| `capture/` | Saved capture manifest, `.binlog` files, and `steps.json` (when running `plan --capture` or `plan --binlog` without `--capture-out`) |

## Exit Codes

| Exit code | Meaning | `plan` / `validate` | `check-agreed` |
| ---: | --- | --- | --- |
| `0` | Success | Valid plan with no in-scope review items | Candidate is compatible with the agreed plan |
| `2` | Invocation or input failure | Bad flags, missing files, invalid JSON/fingerprint, or failed build/evaluation | Bad flags, missing files, or invalid baseline |
| `3` | Plan or ordering violation | Invalid plan (coverage mismatch, cap exceeded, reversed order, or batch cycle) | Hard violation (reversed order, dependency on a later batch, or batch cycle) |
| `4` | Review required | Valid plan, but one or more in-scope projects require review | Scope/coverage changed, new blockers or phase risks, or lost parallelism |

## Documentation

- **[CLI Reference](docs/cli-reference.md)** — Complete syntax, options, defaults, constraints, and environment variables for all commands.
- **[Workflows & Recipes](docs/workflows.md)** — Detailed guides for multi-configuration captures, targeted restores, binlog imports, planning strategies, split solution tuning, CI gating, and raw MSBuild diagnostics.
- **[File Contracts & Determinism](docs/file-contracts.md)** — Schema-v1 manifest, graph, and plan specifications, project ID normalization, and canonical SHA-256 fingerprinting.
- **[Development & Release Guide](docs/development-and-release.md)** — Building and testing locally, fixture verification, NuGet packaging, CI, and GitHub/NuGet.org production release controls.
- **Examples & Baselines** — [Schema-v1 Examples](examples/v1) · [Commerce Fixture](fixtures/Commerce/README.md) · [Orchard CI Baseline](baseline/orchard/README.md)

## License

Licensed under the [Apache License 2.0](LICENSE).
