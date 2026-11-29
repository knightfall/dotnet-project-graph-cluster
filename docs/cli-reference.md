# CLI Reference

This document lists every `project-graph` command, option, default value, validation rule, environment variable, and exit code.

## Global Options

| Invocation | Description |
| --- | --- |
| `project-graph --help` or `-h` | Print concise command usage and exit `0`. |
| `project-graph --version`, `-v`, or `version` | Print the tool's informational version and exit `0`. |

> **Output directory safety:** Any command that accepts `--out <dir>` or `--capture-out <dir>` requires a **new** (non-existent) path. Existing files or directories are rejected with exit `2`.

---

## `capture`

Runs an MSBuild/`dotnet` build with binary logging—or imports existing `.binlog` files—and writes a schema-v1 manifest (`capture.json`), copied/generated `.binlog` files, and `steps.json` (per-step executable, arguments, exit code, elapsed seconds, and sampled parent-process peak memory).

```powershell
project-graph capture <input.sln|input.csproj> --out <dir> [options]
```

### Build & host options

| Option | Default | Repeatable | Description |
| --- | --- | :---: | --- |
| `--out <dir>` | *(required)* | No | New directory for `capture.json`, `steps.json`, and `build-XX.binlog` files. |
| `--host <auto\|msbuild\|dotnet>` | `auto` | No | Build host. `auto` chooses `msbuild` when any relevant project is classic (non-SDK) or `--msbuild` is given, otherwise `dotnet`. |
| `--msbuild <path>` | auto-discovered | No | Explicit path to Visual Studio `MSBuild.exe`. Cannot be combined with `--host dotnet`. |
| `--dotnet <path>` | `DOTNET_ROOT` / `PATH` | No | Explicit path to `dotnet` executable. Cannot be combined with `--host msbuild`. |
| `--from-binlog <file>` | — | Yes | Import one or more existing `.binlog` files instead of running a build. Reads configuration, platform, targets, and properties directly from the log. Cannot be combined with build/restore options (only `--target` is permitted alongside it). |

### Configuration, target, and MSBuild options

| Option | Default | Repeatable | Description |
| --- | --- | :---: | --- |
| `--configuration <cfg>` | `Release` | No | Build configuration (cannot be combined with `--selection`). |
| `--platform <plat>` | `Any CPU` (`.sln`) / `AnyCPU` (`.csproj`) | No | Build platform (cannot be combined with `--selection`). |
| `--selection <Config\|Platform>` | — | Yes | Explicit configuration/platform pair (e.g. `"Debug|Any CPU"`). Repeat to capture multiple selections in one manifest. Cannot be combined with `--configuration` or `--platform`. |
| `--target <project>` | entire solution | Yes | Solution project name or repository-relative `.csproj` path to build. Requires a `.sln` input. |
| `--build-target <name>` | `Rebuild` | No | Single MSBuild target name to execute (e.g. `Build`, `Rebuild`). |
| `--property <Key=Value>` | — | Yes | Additional MSBuild global property. Do not pass `Configuration` or `Platform` here; use `--configuration`/`--platform`/`--selection`. |
| `--msbuild-arg <arg>` | — | Yes | Additional MSBuild switch starting with `-` or `/`. May not override managed switches (`bl`, `binarylogger`, `t`, `target`, `m`, `maxcpucount`, `nr`, `nodereuse`, `v`, `verbosity`, `restore`, `r`). |
| `--max-cpu <n>` | `4` | No | Positive integer passed to MSBuild `/m:<n>` when `n > 1`. |
| `--verbosity <q\|m\|n\|d\|diag>` | `m` | No | MSBuild console verbosity (`quiet`, `minimal`, `normal`, `detailed`, `diagnostic`). |
| `--allow-failed-build` | off | No | Still write `capture.json` when MSBuild exits non-zero, provided a usable `.binlog` was produced. |

### Restore options

| Option | Default | Repeatable | Description |
| --- | --- | :---: | --- |
| `--restore` | off | No | Run package restore before each build selection. |
| `--restore-tool <auto\|msbuild\|dotnet\|nuget>` | `auto` | No | Requires `--restore`. `auto` uses `nuget.exe` if `--nuget` is specified or if any relevant project has `packages.config` and `nuget` is on `PATH`; otherwise uses the active build host. |
| `--nuget <path>` | `PATH` | No | Explicit path to `nuget.exe`. Requires `--restore` and `--restore-tool auto` or `nuget`. |

> **Security note:** `steps.json`, `capture.json`, and `.binlog` files record build arguments and properties verbatim. Avoid passing secrets, PATs, or feed tokens through `--property` or `--msbuild-arg` if you plan to share a capture.

---

## `plan`

Evaluates MSBuild projects, reconciles build evidence, builds the deterministic scheduling graph, generates batches using the chosen strategy, independently validates the result, and publishes a complete report directory.

```powershell
project-graph plan <input.sln|input.csproj> (--manifest <file> | --capture | --binlog <file> ...) `
  --phase <runtime|format> --max-batch-size <n> --out <dir> [options]
```

### Input source (choose exactly one)

| Option | Repeatable | Description |
| --- | :---: | --- |
| `--manifest <file>` | No | Use an existing capture manifest (e.g. `artifacts/capture/capture.json`). Cannot be combined with capture build flags (other than `--target` and `--msbuild`). |
| `--capture` | No | Run a fresh capture before planning. Accepts all [`capture`](#capture) build/restore options plus `--capture-out <dir>`. |
| `--binlog <file>` | Yes | Import one or more existing `.binlog` files and plan from them directly. Accepts `--capture-out <dir>`. |
| `--capture-out <dir>` | No | Optional new directory for the capture created by `--capture` or `--binlog`. Must be outside `--out`. When omitted, the capture is saved inside `<out>/capture`. |

### Planning & evaluation options

| Option | Default | Repeatable | Description |
| --- | --- | :---: | --- |
| `--phase <runtime\|format>` | *(required)* | No | `runtime` enforces build order and proved primary binary relationships; `format` enforces build order only. |
| `--max-batch-size <n>` | *(required)* | No | Positive integer cap on projects per batch. |
| `--out <dir>` | *(required)* | No | New directory for the generated plan, graph, reports, CSVs, and optional solution exports. |
| `--target <project>` | entire input | Yes | Limit scheduling scope to the union of the requested solution projects and their prerequisites. Requires a `.sln` input. |
| `--strategy <greedy\|islands>` | `greedy` | No | Batching strategy: `greedy` (Frontier Greedy) or `islands` (topology-based boundary hubs and build islands). |
| `--eval-host <auto\|msbuild\|dotnet>` | matches `--host` on `--capture`, else `auto` | No | Host used for MSBuild project evaluation (`dotnet` in-process SDK vs `msbuild` bundled Windows `net472-host` worker). |
| `--msbuild <path>` | auto-discovered | No | Explicit Visual Studio `MSBuild.exe` for desktop evaluation (and for `--capture` when using desktop MSBuild). Conflicts with `--eval-host dotnet`. |

### Solution filter & split solution export options

These options are supported on both `plan` and `validate --out`:

| Option | Default | Repeatable | Description |
| --- | --- | :---: | --- |
| `--emit-slnf` | off | No | Write one `.slnf` solution filter per batch under `<out>/slnf/` plus `slnf/index.csv`. Requires a `.sln` input. |
| `--emit-sln` | off | No | Write standalone classic `.sln` files under `<out>/sln/` plus `sln/index.csv`. |
| `--emit-slnx` | off | No | Write standalone XML `.slnx` files under `<out>/slnx/` plus `slnx/index.csv`. |
| `--sln-group <batch\|wave\|cone>` | `batch` | Yes | Grouping for split solutions. Accepts comma-separated values or repeated flags (e.g. `--sln-group batch,wave,cone`). Requires `--emit-sln` or `--emit-slnx`. |
| `--sln-scope <closure\|members>` | `closure` | No | `closure` includes confirmed C# prerequisites (even projects omitted from the original `.sln`); `members` includes only projects assigned to the group. Requires `--emit-sln` or `--emit-slnx`. |
| `--sln-path-base <dir>` | `<out>/<format>` | No | Target directory used to compute relative project paths inside exported `.sln`/`.slnx` files when you plan to copy them elsewhere. |
| `--sln-prefix <prefix>` | *(empty)* | No | Filename prefix added to generated split solution filenames. |
| `--sln-flatten-folders` | off | No | Omit original solution folders in exported split solutions. |
| `--sln-exclude-tests` | off | No | Exclude projects classified as tests from exported split solutions. |

---

## `validate`

Validates a `plan.json` (generated or manually edited) against its `graph.json`, prints the wave schedule to stdout, and optionally writes a complete refreshed report and solution export bundle.

```powershell
project-graph validate --graph <file> --plan <file> [--out <dir> [export options]]
```

| Option | Default | Description |
| --- | --- | --- |
| `--graph <file>` | *(required)* | Path to a schema-v1 `graph.json` with a valid `fingerprint`. |
| `--plan <file>` | *(required)* | Path to a schema-v1 `plan.json` whose `graphFingerprint` matches the graph. |
| `--out <dir>` | — | Optional new directory to publish refreshed reports, CSVs, DOT roadmap, and HTML report. |
| `--emit-slnf`, `--emit-sln`, `--emit-slnx`, `--sln-*` | off | Requires `--out`. Same behavior as in [`plan`](#solution-filter--split-solution-export-options). Keep `run-metadata.json` beside `graph.json` when exporting from a different working directory, or run from the input checkout. |

**Validation checks performed:**
- Exact project coverage across batches and in-scope review entries (no missing, duplicate, or out-of-scope projects)
- Authoritative review dispositions (and matching `causeIds` when supplied)
- Batch size `<= maxBatchSize`
- Prerequisite ordering within batches and across batches
- Absence of cycles between batches

---

## `check-agreed`

Compares a freshly generated candidate `graph.json` against a committed baseline `graph.json` and `plan.json` to gate repository changes in CI.

```powershell
project-graph check-agreed --baseline-graph <file> --baseline-plan <file> --candidate-graph <file>
```

| Option | Description |
| --- | --- |
| `--baseline-graph <file>` | Accepted schema-v1 `graph.json`. |
| `--baseline-plan <file>` | Accepted schema-v1 `plan.json` (must validate cleanly against `--baseline-graph`). |
| `--candidate-graph <file>` | Freshly generated schema-v1 `graph.json` for the candidate commit. |

The check preserves accepted batch IDs, internal member order, and prerequisite closure while evaluating fresh constraints, coverage, scope, blockers, and phase risks:
- **Exit `0`:** Compatible (unchanged or only compatible removals / outside-scope changes).
- **Exit `3`:** Hard ordering violation (reversed member order within a batch, dependency on a later batch, or a batch cycle formed by new constraints).
- **Exit `4`:** Review required (lost coverage, changed phase/cap/scope/targets/project IDs, new blockers or review causes, new phase risks, or a new prerequisite that removes agreed parallelism).

---

## `graph`

Computes and prints the deterministic schema-v1 scheduling graph (`graph.json`) to stdout without generating batches or HTML reports.

```powershell
project-graph graph <input.sln|input.csproj> (--manifest <file> | --capture | --binlog <file> ...) `
  --phase <runtime|format> --max-batch-size <n> [--target <project> ...] [--eval-host <auto|msbuild|dotnet>] [--msbuild <path>]
```

Accepts the same input source options as [`plan`](#plan) (including `--capture-out <dir>` and capture build flags when using `--capture`). Does **not** accept `--out`, `--strategy`, `--emit-slnf`, or `--emit-sln*`.

---

## `inventory`

Evaluates MSBuild projects for every selection in the capture manifest and prints the inventory JSON to stdout.

```powershell
project-graph inventory <input.sln|input.csproj> --manifest <file> [--eval-host <auto|msbuild|dotnet>] [--msbuild <path>]
```

Records per-selection membership, configuration/platform mappings, evaluated project instances (including multi-targeted outer/inner evaluations), source imports, direct references, and diagnostics for any failed evaluation branches.

---

## `evidence`

Reads MSBuild Structured Logger records from the capture manifest's `.binlog` files, reconciles them against the evaluated inventory, and prints the evidence and coverage JSON to stdout.

```powershell
project-graph evidence <input.sln|input.csproj> --manifest <file> [--eval-host <auto|msbuild|dotnet>] [--msbuild <path>]
```

Reports observed compilation coverage per evaluated instance, resolver observations (direct and transitive), copy chains, binary ownership, and source-revision mismatch diagnostics.

---

## `probe`

Diagnostic command that evaluates one or more `.csproj` files and prints the active evaluation host, MSBuild version, target framework(s), SDK version, evaluated imports, and `Compile` items with their defining import file.

```powershell
project-graph probe <project.csproj> [project.csproj ...] [--eval-host <auto|msbuild|dotnet>] [--msbuild <path>]
```

> Pass all `.csproj` paths **before** `--eval-host` or `--msbuild`.

---

## Environment Variables

| Variable | Used by | Purpose |
| --- | --- | --- |
| `GRAPH_VS_INSTANCE` | `capture`, `plan`, `graph`, `inventory`, `evidence`, `probe` | Select a specific installed Visual Studio root directory (17.14+) when multiple instances are installed on Windows. |
| `DOTNET_ROOT` | `capture`, `plan --capture` | Preferred location to find the `dotnet` executable before searching `PATH`. |
| `GRAPH_TEST_SDK_VERSION` | Test suite | Pin a specific installed compatible .NET SDK version for isolated smoke tests. |
| `GRAPH_TEST_TOOL_PACKAGE` | `ToolPackagingTests` | Absolute path to a `.nupkg` to install and smoke-test instead of packing during the test run. |
| `GRAPH_TEST_DOT` | `ReportGraphvizTests` | Explicit path to Graphviz `dot` executable during tests. |

---

## Exit Codes

| Exit code | Meaning |
| ---: | --- |
| `0` | Success (or valid plan / compatible agreed-plan check with no in-scope review items). |
| `2` | Invalid command invocation, missing/bad input files, invalid JSON/fingerprint, or failed build/evaluation. |
| `3` | Invalid plan (`plan`/`validate`) or hard ordering/cycle violation (`check-agreed`). |
| `4` | Valid plan with in-scope review items (`plan`/`validate`), or candidate changes requiring maintainer review (`check-agreed`). |
