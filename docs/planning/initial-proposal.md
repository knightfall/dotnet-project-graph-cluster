# Initial Proposal: Dependency Graph & Build-Order-Constrained Clustering

> **Context:** Original proposal discussed for modernising a solution with ~160 C# projects, predominantly legacy non-SDK-style `.csproj` files.

For a solution with 160 C# projects, predominantly legacy non-SDK-style `.csproj` files, use a **directed dependency graph with build-order-constrained clustering**, rather than conventional graph community detection.

The objective is not simply to discover which projects are closely related. It is to establish independently actionable modernisation batches, with a guaranteed dependency order.

---

## 1. Recommended Technology Stack

| Component | Recommended Tool |
| --- | --- |
| Dependency extraction | `Microsoft.Build.Graph` + MSBuild evaluation |
| Build dependency verification | MSBuild Structured Log |
| Graph database | SQLite, or Neo4j for richer exploration |
| Graph algorithms | Python NetworkX |
| Interactive visualisation | Cytoscape.js |
| Hierarchical graph layout | Eclipse ELK |
| Static report | Graphviz |
| Supplementary code analysis | NDepend |

**Preferred combination:** MSBuild + NetworkX + SQLite + Cytoscape.js/ELK.

All the core components are open source, and the entire solution can run locally without exposing proprietary source code. At 160 projects, a dedicated graph database is not necessary unless evolving this into a broader software architecture analysis platform.

---

## 2. How the Clustering Should Work

This approach combines:

* **Directed acyclic graph (DAG)** — represents build dependencies.
* **Topological layering** — determines modernisation order.
* **Constrained graph partitioning** — creates manageable clusters without violating dependencies.
* **Strongly connected component detection** — identifies circular dependencies.

Standard clustering algorithms such as Louvain or Leiden should not be used on their own because they optimise connectivity rather than build order.

**Visualisation conventions:**
* Arrows point from prerequisites to consumers.
* Clusters within the same wave can be scheduled independently from a build-dependency perspective.
* Waves are numbered from zero (`0`), with zero being the highest modernisation priority. No earlier wave should require a later wave to be built.

---

## 3. Extracting Dependencies from Legacy `.csproj` Files

Legacy non-SDK-style ("2003-style") MSBuild projects contain:

```xml
<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
```

Do not rely on simple XML parsing because it can miss dependencies introduced during MSBuild evaluation and execution.

| Dependency Source | Extraction Method |
| --- | --- |
| `ProjectReference` | MSBuild evaluation |
| Solution-level dependencies | `SolutionFile.Parse()` |
| Conditional references | Evaluate each relevant build configuration |
| Imported `.props` and `.targets` | MSBuild evaluation |
| DLL references with `HintPath` | Assembly resolution and output-path mapping |
| `packages.config` | NuGet package inventory |
| Custom MSBuild tasks | Binary log analysis |
| Pre/post-build scripts | Static inspection and build log analysis |
| GAC and COM references | Assembly resolution and migration inventory |

Microsoft explicitly distinguishes solution-level dependencies from ordinary project references; the former may be ignored when building an individual project rather than the solution.

### Recommended Extraction Approach

Use these .NET libraries:

* `Microsoft.Build`
* `Microsoft.Build.Locator`
* `Microsoft.Build.Graph`
* `MSBuild.StructuredLogger`

Run the extractor on Windows using the same Visual Studio MSBuild installation as the existing build pipeline (`Microsoft.Build.Locator` supports selecting the installed MSBuild toolchain).

Capture a clean baseline build:

```bat
MSBuild.exe MySolution.sln /t:Rebuild /m /bl:baseline.binlog
```

Then reconcile the static dependency graph against the binary log, particularly the resolved assembly references and custom project build invocations. This is important for an older monolith where projects might reference another project's compiled DLL rather than its `.csproj`.

---

## 4. The Actual Clustering Algorithm

NetworkX provides most of the fundamental algorithms needed:

| Algorithm | Purpose |
| --- | --- |
| `strongly_connected_components()` | Identify circular dependencies |
| `condensation()` | Represent cycles as single analysis nodes |
| `topological_generations()` | Determine earliest valid build waves |
| `transitive_reduction()` | Simplify visualisation |
| `descendants()` | Calculate downstream blast radius |
| `ancestors()` | Identify all prerequisites |
| `dag_longest_path()` | Identify the longest dependency chain |

NetworkX's topological generations algorithm guarantees that ancestors appear in earlier generations and descendants in subsequent generations.

### Basic Implementation

```python
import networkx as nx

graph = nx.DiGraph()
graph.add_nodes_from(projects)
# Direction: prerequisite -> dependent
graph.add_edges_from(dependencies)

if not nx.is_directed_acyclic_graph(graph):
    raise ValueError("Circular build dependencies detected")

waves = list(nx.topological_generations(graph))
for level, wave_projects in enumerate(waves):
    print(level, sorted(wave_projects))
```

### Secondary Clustering Stage

Topological waves alone are not necessarily good modernisation clusters. Introduce a secondary clustering stage based on:

* Shared NuGet dependencies
* Functional domain
* Target framework
* Lines of code and complexity
* Test coverage
* Shared modernisation blockers
* Estimated migration effort

Initially, only group projects within the same wave. Later, allow clusters to span multiple waves if the resulting cluster-level graph remains acyclic and each cluster has a valid internal build order.

* **Build order** should be a hard constraint.
* **Functional cohesion** should be an optimisation objective.
* A genuine circular build dependency must be resolved, not simply hidden by putting the affected projects in one cluster.

---

## 5. Database Options

| Capability | SQLite | Neo4j |
| --- | --- | --- |
| Infrastructure overhead | Very low | Moderate |
| Recursive dependency queries | Supported | Excellent |
| Graph traversal | SQL / Python | Native |
| Graph algorithms | NetworkX | Graph Data Science |
| Historical snapshots | Easy | Supported |
| Interactive graph exploration | Custom UI | Built-in tooling available |
| Suitability for 160 projects | Excellent | Excellent |
| Suitability for class-level analysis | Moderate | Excellent |

### When to Choose Neo4j

Neo4j becomes considerably more attractive if evolving into an extended software architecture knowledge graph to investigate questions such as:

* Which clusters are blocked by NHibernate or a particular Npgsql version?
* Which projects still use `System.Web`?
* Which business services are affected by upgrading a shared library?
* Which projects have insufficient test coverage relative to their downstream impact?

---

## 6. Visualisation Options

* **[Cytoscape.js](https://js.cytoscape.org/) + ELK:** Best for a custom interactive modernisation dashboard. Supports hierarchical layout, clustering, filtering, and dependency exploration. Use computed wave positions so the layout cannot obscure build order.
* **[NDepend](https://www.ndepend.com/docs/project-dependency-diagram/):** Best existing commercial .NET-specific tool. Supports dependency matrices, assembly clustering, and drilling down into code coupling. Its automatic clustering is intended for exploration, not necessarily migration scheduling.
* **[Neo4j Bloom](https://neo4j.com/product/bloom/):** Useful for ad hoc graph exploration and dependency investigations. Less suited to a strictly ordered modernisation roadmap without additional custom tooling.
* **[Graphviz](https://graphviz.org/):** Best for automatically generating static SVG reports as part of CI. Simple, deterministic, and easy to distribute.

---

## 7. Proposed Modernisation Planning Platform

```text
160-project solution (.sln · .csproj · .targets · .binlog)
  └── C# dependency extractor (Microsoft.Build + StructuredLogger)
        └── SQLite / Neo4j (Projects, dependencies, metrics and snapshots)
              └── NetworkX clustering engine (Topological waves · constrained partitioning)
                    └── React + TypeScript dashboard (Cytoscape.js + ELK)
                          ├── Build-order graph
                          ├── Dependency matrix
                          ├── Migration readiness
                          ├── Blast radius
                          ├── Cluster ownership
                          └── Progress tracking
```

For every cluster, capture:
* Number of projects
* Prerequisites and downstream consumers
* Legacy project count
* Target framework compatibility
* Test coverage
* Migration blockers
* Assigned development team

Introduce a **CI validation rule** that rejects invalid cluster assignments or flags newly introduced dependencies that violate the agreed modernisation order.

---

## 8. Separate SDK Conversion from Framework Modernisation

Track build-system conversion and runtime modernisation as distinct milestones:

| Phase | Objective |
| --- | --- |
| 0 | Dependency discovery and baseline build |
| 1 | Convert eligible `packages.config` projects to `PackageReference` |
| 2 | Convert eligible legacy projects to SDK-style while retaining .NET Framework |
| 3 | Remove incompatible APIs and dependencies |
| 4 | Multi-target where practical |
| 5 | Migrate to .NET 10 |
| 6 | Remove legacy framework support |

This avoids unnecessarily coupling changes to the build system with changes to application runtime behaviour.

Some projects, particularly classic ASP.NET applications, will require a different migration path. A valid build order does not automatically guarantee framework compatibility between modernised and legacy projects.

### Summary Recommendation

* Start with `Microsoft.Build` + SQLite + NetworkX + Cytoscape.js + ELK. Use NDepend alongside it if licensed.
* Choose Neo4j instead of SQLite only if turning this into a permanent architecture intelligence platform rather than a one-off modernisation planning tool.
* Do not determine cluster sizes or the number of migration waves until the actual dependency graph has been extracted and verified against the build pipeline.
