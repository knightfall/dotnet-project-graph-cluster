# Architecture Review & Lean Recommendations

> **Summary:** The **mental model** in the [initial proposal](./initial-proposal.md) makes sense, and the **phased migration strategy (Section 8)** is solid—but the **proposed platform architecture is heavily over-engineered** for 160 projects, and it misses a few important legacy .NET Framework realities.

---

## 1. What Makes Sense (Keep This)

* **Topological waves over community detection:** Avoiding Louvain/Leiden alone is the right call. For bottom-up library modernisation (multi-targeting `net48;netstandard2.0` or `net48;net10.0`), build-dependency order is a hard constraint.
* **Reconciling static files with a real `.binlog`:** Naive XML parsing of legacy `.csproj` files misses imported `.props`/`.targets`, conditional references, `.sln` project dependencies, and—most importantly in old monoliths—`<Reference>` tags with `<HintPath>` pointing at another project's compiled DLL. Using a real clean-rebuild `.binlog` via `MSBuild.StructuredLogger` gives ground truth.
* **Decoupling SDK-style conversion from `.NET 10` migration:** Moving `packages.config` → `PackageReference` and legacy `.csproj` → SDK-style *while staying on .NET Framework* is much safer than changing the build system and runtime at the same time.
* **Not guessing cluster sizes upfront:** Extract the real graph first. You will almost certainly find 2–3 "god libraries" in Wave 0/1 that dictate the entire schedule.

---

## 2. Where It's Over-Engineered (Cut This)

* **4-technology stack for 160 nodes:** Combining **C#** (MSBuild) + **Python** (NetworkX) + **SQLite/Neo4j** + **React/TypeScript** (Cytoscape.js/ELK) is excessive for a 160-node graph.
  * Topological generations, Tarjan's SCC, transitive reduction, ancestors/descendants, and longest path on 160 nodes take ~100–150 lines of C# (or `QuikGraph`) inside the **same C# CLI** that parses the `.binlog`. Neither Python/NetworkX nor a database is required.
* **Neo4j:** Unnecessary at 160 projects. Answering *"which projects use `System.Web` or `NHibernate`?"* takes seconds with a C# script, Roslyn, `upgrade-assistant analyze`, or NDepend—no graph database required.
* **Building a custom React "modernisation planning platform":** Adding cluster ownership, progress tracking, and interactive dashboards turns a migration into a side-product to build and maintain. Export the graph/waves to CSV/Markdown, track batches in Jira/Azure DevOps, and spend engineering time actually migrating code.
* **Secondary automated clustering algorithm:** Writing a constrained multi-objective DAG partitioning algorithm for 160 projects is false precision. Once you have the topological wave table + metrics (LoC, blockers, fan-in/fan-out), two senior engineers will assign better domain batches in an hour on a whiteboard.
* **Node-link diagrams at 160 nodes:** Even with ELK and transitive reduction, a 160-project monolith graph with dense cross-cutting references (logging, common, domain) quickly becomes unreadable spaghetti. A **Dependency Structure Matrix (DSM)** (such as NDepend's) or a sorted table by wave + blast radius is far more actionable for planning.

---

## 3. Legacy .NET Blind Spots in the Proposal

### 1. Where Circular Dependencies *Actually* Hide

MSBuild already forbids circular `ProjectReference`s, so a compiling `.sln` is already a DAG at the `ProjectReference` level. Real cycles in legacy monoliths hide in:

* **Checked-in stale DLLs:** Project A references a prebuilt `B.dll` in `lib\`, while B has a `ProjectReference` to A.
* **Runtime coupling:** `Assembly.Load`, reflection, IoC/DI container assembly scanning (Autofac, Castle Windsor, Unity XML), or post-build `xcopy` scripts.

A `.binlog` catches the `HintPath`/DLL case (when resolved assembly paths are mapped back to project outputs), **not** reflection/DI coupling—IL inspection (e.g., `Mono.Cecil` or NDepend) may be needed if the codebase relies heavily on dynamic loading.

### 2. Not All Phases Require Topological Wave Order

* **Phases 1 & 2** (`PackageReference` + SDK-style while staying on .NET Framework) generally do **not** require strict bottom-up ordering—many projects can be converted independently.
* **Bottom-up waves work for libraries, not always for classic ASP.NET apps.** For WebForms, MVC 5, or WCF, migrating bottom-up to `.NET 10` can stall at the top layer for a year. Microsoft's standard pattern there is **incremental Strangler Fig (YARP + `System.Web` Adapters)**, which slices *vertically* by feature/endpoint rather than purely by bottom-up wave.

### 3. Classic ASP.NET & `packages.config` Caveats

Section 8 briefly notes *"eligible"* projects, which hides important constraints:

* Classic ASP.NET Web Application projects (`System.Web`) **cannot** cleanly convert to SDK-style `.csproj`.
* Migrating `packages.config` → `PackageReference` breaks NuGet packages that rely on `install.ps1`, `content/` file copies, or `web.config.transform`.
* Switching from legacy `.csproj` to SDK-style makes `ProjectReference`s **transitive** by default (legacy projects were not), which subtly changes what assemblies are visible at compile time—keep this in mind before blindly applying transitive reduction to analysis.

### 4. `Microsoft.Build.Graph` vs. `.binlog`-First

`Microsoft.Build.Graph` works best on clean `ProjectReference` graphs and can be finicky on quirky 2003-style `.csproj` files. Since a clean rebuild `.binlog` is already required, extracting the graph **directly from the `.binlog`** (using `MSBuild.StructuredLogger` to inspect `Project` evaluations + `ResolveAssemblyReference` outputs mapped back to built projects) is often simpler and closer to build reality than trying to reconcile two separate MSBuild evaluation models.

---

## 4. Recommended Lean Alternative

1. **Single C# CLI tool (~200–300 lines):**
   * Take `baseline.binlog` + `.sln` as input via `MSBuild.StructuredLogger` (plus lightweight `.csproj` / `packages.config` inspection for NuGet, TFM, and `ProjectTypeGuids`).
   * Map `<HintPath>` / resolved DLLs back to owning projects in the solution so hidden project-to-project DLL dependencies show up as edges.
   * Compute waves (`topological_generations`), SCCs, fan-in/fan-out, longest path, and blocker flags (`System.Web`, WCF, WinForms, `packages.config`, COM/GAC) directly in C#.
   * Output:
     * A **CSV / Markdown report** (feed straight into Excel/Jira for wave planning).
     * A **Graphviz `.dot` / SVG** (or a single self-contained HTML file) for high-level visualisation.
2. **Pair with existing .NET tooling instead of building custom analysis:**
   * **NDepend** (if budget allows) for the DSM view, code-level coupling, and CQLinq blocker queries.
   * **`.NET Upgrade Assistant` (`analyze`)** to flag incompatible APIs and NuGet dependencies per project.
3. **Keep the CI guardrail idea:** A small test or MSBuild check in CI that fails if a modernised/Wave-*N* project adds a reference back into an unmigrated/higher-wave legacy project is genuinely high-value and prevents months of architectural drift.
