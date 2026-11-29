# Clustering Strategies for Dependency-Ordered Migration Batches

> **Purpose:** Evaluate candidate algorithms, cross-cutting policies, and evaluation metrics for the CLI's automated batching engine, building on the requirements in [assessment.md](assessment.md) (commit `c525ea2`).

---

## 1. Hard Invariants (Non-Negotiable Across All Strategies)

Regardless of which clustering strategy is selected, every generated batch plan must satisfy the following invariants and pass a standalone validator (`BatchPlanValidator`):

1. **Exact-once coverage:** Every in-scope project appears **exactly once** — either in a scheduled batch or in the review list.
2. **Review list separation & attribution:** Projects whose order cannot be established (cycles, missing build coverage, or unresolved/ambiguous critical evidence) go to the review list. Projects that depend transitively on a review-list item are also placed in the review list, explicitly tagged as *"blocked by upstream review item"* rather than *"direct cycle/gap"*.
3. **Bounded batch size:** Every batch satisfies `1 <= |B| <= maxBatchSize` (configurable via CLI flag).
4. **Acyclic Batch DAG & internal build order:** For every confirmed prerequisite edge $u \to v$ among scheduled projects, either $u$ appears earlier than $v$ in the same batch, or $u$'s batch is a strict prerequisite of $v$'s batch. The resulting quotient graph over batches must be a DAG.
5. **Parallel Batch Waves:** After batches are formed, running topological generations on the Batch DAG assigns each batch a `BatchWave` so teams can see which batches are independent and executable in parallel.
6. **Determinism & explainability:** Identical inputs produce identical batches (deterministic tie-breaking by normalized project path). Every batch records its internal build order, prerequisite batches, blockers, and the concrete reasons its projects were grouped.
7. **Editable & re-validatable:** Owners can manually split or regroup batches in an exported plan and re-run the CLI to verify the same size and ordering constraints.

---

## 2. Project Archetypes to Handle Well

In a ~100–160 project legacy `.NET Framework` monolith, a clustering algorithm should produce noticeably different shapes for four common project archetypes:

1. **Shared foundations / "god" libraries** (`Core`, `Common`, `Logging`) — High fan-out across unrelated domains. Should typically become a **batch of 1** (or pair *only* with its own dedicated unit test project) rather than bundling unrelated consumers.
2. **Vertical feature mini-slices** (`Billing.Contracts` → `Billing.Core` → `Billing.Data` → `Billing.Tests`) — Tightly coupled projects in the same module spanning 2–3 waves. Grouping vertically in build order yields a single cohesive PR/story.
3. **Sibling leaves / plugins** (`Payments.Stripe`, `Payments.PayPal`) — Same folder/namespace, same prerequisites, same migration profile, no edges between them. Grouping horizontally up to `maxBatchSize` prevents batch sprawl.
4. **Blocked application heads & wide integration tests** (`System.Web` WebForms/MVC apps, WCF servers, WinForms/COM projects, or integration test suites referencing 20+ modules) — Should not be mixed into clean library batches where they would stall otherwise ready work.

---

## 3. Candidate Clustering Strategies

### Strategy 1: Frontier-Constrained Greedy Growing *(Baseline from `assessment.md`)*

* **Mechanics:**
  1. Maintain the ready frontier $R$ (unscheduled projects whose confirmed prerequisites are all scheduled).
  2. Pick a seed $s \in R$ using a deterministic priority rule (e.g., lowest wave / highest downstream unblocking power, tie-broken by project path).
  3. Grow batch $B$ one project at a time from candidates whose prerequisites are all in earlier batches $\cup\, B$, choosing the highest-affinity candidate above a cohesion threshold $\tau$.
  4. Close $B$ early when $|B| = \text{maxBatchSize}$ or no ready candidate clears $\tau$.
* **Strengths:** Simple, transparent, pure C#, guarantees zero unlock delay (never drags an early foundation into a later wave), and every membership decision is directly explainable.
* **Limitations:**
  * **Seed-order sensitivity ("Test Helper Trap"):** If `Billing.Tests` depends on both `Billing` and `Shared.TestHelpers`, and `Billing` is seeded before `Shared.TestHelpers` is scheduled, `Billing.Tests` is not yet ready and gets split into a separate later batch.
  * Can leave stranded 1-project orphans at module boundaries (e.g., splitting a 5-project module into 4 + 1).
* **Mitigation:** Prioritize high-fan-in utilities/test helpers in seed ordering, and optionally follow with Strategy 4 (local refinement).

---

### Strategy 2: Delay-Guarded Constrained Agglomerative Merging *(Bottom-Up DAG Contraction)*

* **Mechanics:**
  1. Start with every schedulable project as a singleton cluster.
  2. Repeatedly merge the globally highest-affinity cluster pair $(C_1, C_2)$ clearing threshold $\tau$, **only if**:
     * **Size bound:** $|C_1| + |C_2| \le \text{maxBatchSize}$.
     * **Acyclicity (path convexity):** No directed path of length $\ge 2$ exists between $C_1$ and $C_2$ through another cluster $X \notin \{C_1, C_2\}$. (At ~160 nodes, exact reachability via bitsets/BFS takes microseconds.)
     * **Blocker compatibility:** Combining $C_1$ and $C_2$ obeys the blocker-mixing policy.
     * **External unlock-delay guard:** Merging must not pull a shared upstream project behind unrelated prerequisites required only by the other cluster (e.g., prevents `Core.Models` in Wave 0 from being dragged into Wave 4 by `Core.AdminUI`).
  3. Topologically sort the final Cluster DAG into Batch Waves and topologically sort projects inside each batch.
* **Strengths:** Eliminates greedy seed-order myopia — naturally pairs `Billing` + `Billing.Tests` even when `Billing.Tests` also depends on `Shared.TestHelpers` (the Cluster DAG simply schedules `Shared.TestHelpers` in an earlier Batch Wave). Pure C#, fast, deterministic, and logs every merge reason.
* **Limitations:** Requires careful definition of the unlock-delay guard (e.g., maximum allowed wave increase for nodes with external fan-out > $k$) so merges don't accidentally collapse cross-team parallelism.

---

### Strategy 3: Wave-Sliced (Horizontal) Clustering

* **Mechanics:**
  1. Compute topological waves (ASAP = earliest valid wave, or ALAP = latest valid wave).
  2. Cluster projects **strictly within the same wave** using repo path, solution folder, namespace prefix, and Jaccard similarity of prerequisites/consumers.
* **Strengths:** Guarantees zero wave slippage and maximum horizontal parallelism across teams; dead simple to implement and audit.
* **Limitations:** Always splits vertical module chains (`Contracts` → `Core` → `Tests`) across multiple batches, increasing coordination overhead for feature teams.
* **Best fit:** Bulk horizontal sweeps (e.g., Phase 1 `PackageReference` or Phase 2 SDK-style format conversions) rather than vertical feature modernisation.

---

### Strategy 4: Acyclic Local Search / Move Refinement *(Inspired by `dagP` / Fiduccia–Mattheyses)*

* **Mechanics:**
  * Run as a **Phase 2 refinement pass** on top of any valid initial clustering (e.g., Strategy 1 or 3).
  * Iteratively evaluate deterministic candidate moves:
    * Move a boundary project $v$ from batch $B_a$ to an adjacent batch $B_b$, or
    * Merge a stranded singleton batch into a related adjacent batch.
  * Accept a move **only if** it preserves `size <= maxBatchSize`, blocker compatibility, and an acyclic Batch DAG, and strictly improves a composite cohesion/cut objective (without violating unlock-delay bounds).
* **Strengths:** Small amount of pure C# code, milliseconds on 160 nodes, heals greedy seed-order artifacts and stranded singletons while keeping every adjustment logged and auditable.
* **Limitations:** Not a standalone clustering algorithm — needs a constructive Phase 1 strategy.

---

### Strategy 5: Dominator / Exclusive-Subtree Analysis *(Compiler-Theory Structural Backbone)*

* **Mechanics:**
  * Compute reverse-DAG dominators (or exclusive-consumer cones): if project $A$ is *only* ever reached (directly or transitively) by consumers inside project $B$'s cone (i.e., $B$ post-dominates $A$), then $A$ is effectively **private** to $B$.
  * Bundling private helpers or dedicated single-target test projects with their exclusive owner has **zero external blast radius** and delays no other project.
  * Conversely, any project with consumers in multiple independent branches is identified purely from topology as a **shared hub** to isolate.
* **Strengths:** Mathematically distinguishes *"private module internal"* from *"shared cross-cutting hub"* without relying on fragile directory naming conventions.
* **Limitations:** Does not group independent sibling leaves/plugins on its own.
* **Best fit:** As a **structural pre-pass / hub-detection signal** feeding Strategy 1 or Strategy 2.

---

### Strategy 6: Target-Cone ("Vertical Value Slice") Scheduling

* **Mechanics:**
  * Accept one or more prioritized target applications/services via `--target <ProjectName>` (e.g., `Orders.Worker` or `Checkout.Api`).
  * Extract the target's **ancestor cone** (only the prerequisites needed to unblock that target) and apply Strategy 1/2/4 to produce the minimum sequence of small bottom-up batches needed to ship that target.
  * Optionally repeat iteratively across a prioritized list of targets, scheduling only the remaining unscheduled delta for each subsequent target.
* **Strengths:** Aligns migration order with business value — teams can unblock and ship one real service to `.NET 10` quickly instead of sweeping dozens of unrelated Wave 0 libraries first.
* **Limitations:** Requires target prioritization; complements rather than replaces whole-solution planning.

---

### Strategy 7: Exact Constraint Optimization (`CP-SAT` / MILP via OR-Tools)

* **Mechanics:**
  * Formulate acyclic bounded clustering declaratively using `Google.OrTools.Sat` (C# NuGet):
    * Assign each project $v$ a batch index $b_v \in \{1, \dots, K\}$ with hard constraints: batch size $\le \text{maxBatchSize}$, blocker separation, optional owner-pinned assignments, and $b_u \le b_v$ for every prerequisite edge $u \to v$ (enforcing acyclicity directly).
    * Optimize a weighted objective: maximize intra-batch cohesion $-$ cross-batch edge cuts $-$ unlock-delay penalty.
* **Strengths:** Globally optimal (zero greedy myopia); trivial to encode complex real-world constraints (e.g., effort/LoC caps, team ownership locks, pinned manual overrides).
* **Limitations:** Introduces a native runtime dependency (`Google.OrTools`), harder to explain *"why did project X land in Batch 4 instead of Batch 5?"*, and requires strict single-threaded/fixed-seed configuration for determinism.

---

## 4. Strategy Comparison Matrix

| Strategy | Optimizes For | Handles `Lib` + `Tests` | Unlock-Delay Risk | Pure C# (Zero Native Deps) | Explainability | Recommended Role |
| --- | --- | --- | --- | --- | --- | --- |
| **1. Frontier Greedy** | Simplicity, zero unlock delay | Partial *(seed-sensitive)* | None | Yes | Very high | Baseline / `--strategy greedy` |
| **2. Delay-Guarded Agglomerative** | Cohesive vertical modules + `Lib`/`Tests` | Strong | Low *(guarded)* | Yes | High | Primary candidate / `--strategy agglomerative` |
| **3. Wave-Sliced (Horizontal)** | Max parallel team throughput | Poor *(splits across waves)* | None | Yes | Very high | Bulk format sweeps / `--strategy wave` |
| **4. Acyclic Local Search (FM)** | Healing greedy splits & orphans | Strong *(as polish)* | Low *(guarded)* | Yes | High | Phase 2 polish pass |
| **5. Dominator / Exclusive-Subtree** | Hub vs. private-internal detection | Strong for private tests | None | Yes | High | Structural signal / pre-analysis |
| **6. Target-Cone (`--target`)** | Fastest path to migrating one app | Inherits base strategy | Scoped to target | Yes | Very high | Secondary CLI mode |
| **7. CP-SAT Solver (OR-Tools)** | Global optimality + rich constraints | Strong | Configurable | No *(OR-Tools)* | Medium | Future/optional if heuristics fall short |

---

## 5. Cross-Cutting Policy Decisions Needed

Before locking the Milestone 1 implementation, these policy choices affect output quality as much as the core algorithm:

1. **Cohesion scoring signals & early-close threshold:**
   * Proposed signals: direct confirmed edge (attenuated when either endpoint is a high-fan-out hub), shared repository directory prefix (weighted by depth), shared `.sln` folder, shared root namespace prefix, and shared target framework/blocker profile.
   * Needs a clear early-close threshold so unrelated Wave 0/1 leftovers don't get packed together just to reach `maxBatchSize`.
2. **Blocker mixing policy:**
   * Should runtime blockers (`System.Web`, WCF server, WinForms/WPF, COM/GAC) be a **hard veto** against grouping with clean libraries, while build-format blockers (`packages.config`, legacy non-SDK `.csproj`) are only a soft signal or ignored?
3. **Test project handling:**
   * Should dedicated unit test projects (`Foo.Tests`) count toward `maxBatchSize`, or be tracked as companion projects (with a separate cap)?
   * How should multi-module integration test projects (referencing 10+ libraries) be classified so they stay in late verification batches instead of pulling unrelated modules together?
4. **Project count vs. effort cap:**
   * Keep Milestone 1 strictly bounded by project count (`maxBatchSize`), or also allow an optional secondary cap (e.g., source file count / LoC) so two massive projects aren't bundled?
5. **Multi-configuration graph combination:**
   * Waves are reported per `(Configuration, Platform)`. For the single unified batch plan, should batching run on the **union** of confirmed prerequisite edges across supported CI configurations (with any per-config coverage gap sending affected projects to the review list)?

---

## 6. Proposed Architecture & Objective Comparison Scorecard

Decouple the **graph model, invariant validator, and quality scorecard** from the clustering strategy so we can benchmark strategies empirically on real open-source legacy/mixed solutions (such as `dnnsoftware/Dnn.Platform` or `OrchardCMS/Orchard`) before committing to one default:

* **Milestone 1 implementation candidate:**
  * Implement **Strategy 1 (Frontier Greedy)** and **Strategy 2 (Delay-Guarded Agglomerative)** — both enriched with **Strategy 5 (Dominator/hub signals)** and an optional **Strategy 4 (Acyclic Local Search)** polish pass — behind a `--strategy` flag.
  * Defer **Strategy 7 (CP-SAT)** unless empirical runs show heuristics fail on real graphs.
  * Consider **Strategy 6 (`--target`)** as a lightweight Milestone 1.5 / Milestone 2 CLI mode.
* **Strategy Scorecard (printed for every run):**
  * Total batches, batch size histogram, and singleton batch % (distinguishing intentional hub singletons vs. stranded orphans).
  * **Batch-DAG critical path depth** and max parallel batches per Batch Wave.
  * **Same-module cohesion %** (fraction of same-folder/same-namespace neighbors co-located) and cross-batch edge cut ratio.
  * **Hub unlock delay** (count and max waves any high-fan-out project was delayed past its ASAP wave).
  * **Blocker purity %** (fraction of batches with homogeneous runtime blocker profiles).
  * **Review-list breakdown** (direct cycles, direct coverage gaps, and downstream-blocked count).

---

## 7. Questions for Review (Astra)

1. For Milestone 1, should we ship **Frontier Greedy** alone first (simplest baseline), or implement both **Frontier Greedy** and **Delay-Guarded Agglomerative** (plus the scorecard) so we can evaluate them side-by-side on a real legacy solution?
2. Is **external unlock-delay guarding** + **dominator-based hub isolation** the right way to prevent shared core libraries from stalling downstream waves, or is a simpler fan-out threshold sufficient to start?
3. Should runtime blockers (`System.Web`, WCF, WinForms, COM) be a **hard veto** on batch co-location, or only reported as batch metadata?
4. Should the unified batch plan operate on the **union of confirmed edges across supported CI configurations** (sending partially unobserved projects to the review list), or generate separate batch plans per configuration?
5. Should dedicated unit test projects count toward `maxBatchSize`, or be treated as companions with a separate limit?
