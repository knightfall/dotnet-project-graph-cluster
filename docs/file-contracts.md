# File Contracts & Determinism

`project-graph` uses three versioned JSON documents (`schemaVersion: 1`): a **capture manifest**, a **scheduling graph**, and an **editable plan**. Hand-authored reference examples live in [examples/v1](../examples/v1).

All three files are validated strictly: duplicate JSON keys, trailing data, mismatched `kind`, or unsupported `schemaVersion` values fail with exit `2`.

---

## 1. Project Identity Normalization

To keep graphs and plans portable across machines and checkouts, project IDs follow deterministic path rules:

- **Repository-relative paths:** Normalized with forward slashes (`/`) and invariant lowercase (e.g. `modules/billing/billing/billing.csproj`). Original path casing is retained separately for display and for emitted solution files.
- **Case collisions:** Two distinct files that collide under Windows case-insensitive path semantics are rejected as an input error.
- **Same-volume paths outside the repository root:** Receive the prefix `external:` followed by the normalized relative path including upward traversal (`..`).
- **Cross-volume paths:** Cannot be represented portably on their own and require a source mapping before contributing a portable project identity.

---

## 2. Capture Manifest (`capture.json`)

See [examples/v1/manifest.json](../examples/v1/manifest.json).

A capture manifest (`kind: "capture"`, `schemaVersion: 1`) records the original checkout, build toolchain, optional Git `sourceRevision`, and one or more captured MSBuild invocations (`captures[]`).

### Path resolution rules

- `logPath` values and an explicit `repositoryRoot` are resolved **relative to the manifest file**.
- `entryPoint` values are resolved **relative to `repositoryRoot`**.
- When `repositoryRoot` is omitted, `project-graph` walks upward from the input file to the nearest Git checkout (`.git`), falling back to the input's parent directory.

### What stays in the manifest (and out of `graph.json`)

Machine-specific timestamps, absolute checkout paths (`captureCheckout`), executable paths, and per-step execution telemetry (`steps.json`) stay in the capture manifest so the derived `graph.json` remains portable and reproducibly fingerprinted.

Each entry in `captures[]` identifies:
- Solution/project `entryPoint`, `configuration`, and `platform`
- Effective `globalProperties` and `targets` (e.g. `["Rebuild"]` or `["TargetA:Rebuild", "TargetB:Rebuild"]`)
- `logPath` and `.binlog` `sha256` digest
- Optional per-capture `toolchain` override when selections used different toolchains

---

## 3. Scheduling Graph (`graph.json`)

See [examples/v1/graph.json](../examples/v1/graph.json).

A scheduling graph (`kind: "graph"`, `schemaVersion: 1`, `policyVersion: 1`) is an immutable, fingerprinted snapshot of everything needed to plan or validate batches without re-evaluating MSBuild:

- **`policy`**: `phase` (`runtime` or `format`) and `maxBatchSize` (positive integer).
- **`scope`**: `mode` (`solution`, `solutionTarget`, or `project`), `entryPoint`, `projects[]`, `consumerVisibility`, and solution targets:
  - A single solution target is stored in `scope.target`.
  - Multiple targets are stored in the ordinal-sorted `scope.targets` array.
- **`projects[]`**: Full solution inventory including normalized `id`, display `name`, inferred `module`, `solutionFolder`, `disposition` (`schedulable`, `review`, `intentionallyExcluded`, `outsideScope`), earliest `wave`, `downstreamCount`, `test` classification, phase `risks`, per-selection `mappings`, and `contexts[]` references.
- **`contexts[]`**: Evaluated MSBuild project contexts recording `selection`, `configuration`, `platform`, `targetFramework`, `outer` flag (for multi-targeted projects), and portable `globalProperties`. Multiple evaluated contexts (such as two SDK target frameworks) can belong to a single changeable project.
- **`edges[]`**: Prerequisite-to-consumer directed edges (`prerequisite` → `consumer`) with `kind`, `hard` flag, and `evidenceIds[]`.
- **`evidence[]`**: Underlying MSBuild observations (project declarations, assembly resolution outputs `ResolvedFiles` / `ResolvedDependencyFiles`, task context, locators, resolved paths, original item metadata, candidate evaluations, and observed `copies` chains).
- **`causes[]` & `review[]`**: Root causes blocking projects (cycles, missing build coverage, ambiguous or competing binary ownership) along with per-project `directCauseIds`, `inheritedCauseIds`, and ordered `witnesses` paths.
- **`coverage[]`**: Observed build coverage status per evaluated project instance or intentional exclusion.

### Evidence & binary ownership rules

- **Observed coverage** requires a successful compilation in the `.binlog`. Clean-only or incremental builds leave expected coverage gaps.
- **Binary ownership** requires a current compiler output plus any observed copy chain (`Copy` task operations in the `.binlog`). The parser matches English MSBuild task messages for copy operations; non-English locales can leave copy ownership unresolved.
- **Source check** compares tracked input files and root build settings against the manifest's `sourceRevision` when available.

### Canonical JSON & SHA-256 `fingerprint`

Every field in `graph.json` except the top-level `fingerprint` contributes to its `sha256:<hex>` digest:

1. Remove the top-level `fingerprint` property.
2. Recursively sort every JSON object's keys in ordinal (`StringComparer.Ordinal`) order.
3. Sort graph set arrays by the ordinal compact JSON representation of each canonicalized element, **except** traversal-ordered arrays—`path`, `witness`, and `copies`—which preserve their exact element order.
4. Serialize as compact JSON (no whitespace) encoded as UTF-8 without BOM.
5. Compute SHA-256 and format as `sha256:<64-lowercase-hex-chars>`.

Conventions: JSON strings for labels and identifiers, integers for counts, booleans for flags.

---

## 4. Editable Plan (`plan.json`)

See [examples/v1/plan.json](../examples/v1/plan.json).

A plan (`kind: "plan"`, `schemaVersion: 1`) is intentionally compact and human-editable:

```json
{
  "kind": "plan",
  "schemaVersion": 1,
  "graphFingerprint": "sha256:b67ca2231d1d0dcd1be90500fcc785bafe95a71461c2fc34235fcce99af9caca",
  "batches": [
    {
      "id": "B001",
      "members": [
        "tests/host/sdk/common.csproj",
        "tests/host/web/common.csproj"
      ]
    }
  ],
  "review": []
}
```

### Rules enforced by `validate`

- **`graphFingerprint`** must match the validated `graph.json`'s canonical SHA-256 digest.
- **`batches[]`**:
  - `id` values are opaque, case-sensitive strings preserved as authored (e.g. `B001` or `orchard-rules`).
  - `members[]` contains normalized project IDs. **Order is significant**—if project A is a prerequisite of project B inside the same batch, A must appear before B.
  - Batch length must not exceed `graph.policy.maxBatchSize`.
  - Batch prerequisites and execution waves are **derived** from `graph.json` and the supplied membership; any cycle between batches fails validation (exit `3`).
- **`review[]`**:
  - Must match the authoritative in-scope review projects from `graph.json`.
  - Each entry can be either a project ID string (`"path/to/proj.csproj"`) or an object (`{ "project": "path/to/proj.csproj", "causeIds": ["C001"] }`). When `causeIds` are supplied, they must match the graph.
- **Exact coverage**: Every in-scope project in `graph.json` must appear exactly once—either in one batch (if schedulable) or in `review` (if blocked).
