# T05 · Construct the scheduling graph

**Depends on** T03 and T04. **Deliverable** is a graph snapshot with an explicit planning scope, confirmed constraints, attributed review items and project waves.

## Rationale

The tool schedules changes to projects. A successful build in one configuration can coexist with a different valid build order in another. The team needs to know when a single ordering works and why individual projects have been held back.

## Implementation strategy

1. Use prerequisite → consumer throughout. Keep all direct observations. Derive a per-context graph of confirmed build constraints from applicable project, solution and custom build evidence. For runtime planning add confirmed direct producer/consumer compatibility constraints from T04 as a separately labelled reason to schedule the producer first. Keep informational and ambiguous observations out of the hard edge set. For format work use the conservative confirmed build constraints.
2. Resolve cycles first within evaluation instances for each supported build context. Then project instances onto changeable projects and take the union across applicable contexts. Ignore intra-project outer-to-inner dispatch when projecting. Preserve genuine self-references for review. Label conflicts introduced only by projection or by union. For each cycle retain a short witness with the supporting contexts on each edge.
3. Set the scope from the entry point. A solution run covers its selected projects and reachable confirmed prerequisites. Keep projects excluded in every requested context visible in the inventory with their scope reason. For a solution plus target, resolve a unique name or path, take its prerequisite closure, and retain the full inventory for impact reporting. A project-root run can report downstream impact only within the discovered graph.
4. Record cycles, missing applicable coverage, unsupported required dependencies and unresolved evidence that could alter ordering as direct causes. Attribute an unresolved prerequisite outside the scope to its in-scope consumer. Give each cause a stable ID, its affected project or cycle members, contexts and evidence. Propagate the set of cause IDs along confirmed prerequisite → consumer edges. Retain one witness path per affected project and cause. Keep direct and inherited causes separately even when a project has both. Count distinct in-scope downstream projects per cause, excluding the cause’s own members. A project can count toward multiple causes and should appear once in the overall review total. Preserve outside-scope items separately.
5. Compute earliest project waves and downstream reachability for the remaining acyclic graph. Keep project waves distinct from the batch waves the validator derives later. Canonically sort records and evidence before computing the graph fingerprint.

## Classification supplied to the planner

For a confirmed test project, group its direct production references by module using the same specific solution-folder or feature-path evidence as T07. Exclude confirmed test projects and recorded test-only helpers. For a helper, require a test-support declaration or fixture-verified module convention with exclusively test consumers visible in the inventory. Preserve uncertainty when project-root scope hides those consumers. One identified production module makes a suite dedicated. Two or more make it wide. Missing or conflicting evidence leaves it unclassified and ineligible for automatic test pairing.

Attach T03’s blocker signals to the relevant phase with evidence IDs. Classic web imports and package install behaviours affect format conversion. WCF hosting and Windows-specific dependencies affect runtime planning. An unsupported required project can prevent establishing build order in either phase. A migration risk alone is a grouping/reporting signal. Use the review list when a confirmed conflict or missing evidence prevents establishing a valid order.

## Acceptance checks

- Debug requires A before B and Release requires B before A. Both individual graphs are acyclic. The unified plan shows a cross-configuration conflict with both observations and marks A and B for review. A dependent C records an upstream cause. An independent D remains schedulable.
- A multi-targeted project remains one changeable project. A conflict introduced only by collapsing framework-specific instances is distinguishable from a cycle seen in one inner build.
- Targeting Billing includes its required shared library, omits independent Orders from the batches, and still lists Orders as an affected consumer of that library in solution mode. A project-only run reports its narrower impact boundary.
- Every inventoried project has a visible disposition. Intentionally excluded and outside-scope items stay distinguishable from blocked in-scope work.
- In a diamond, a root cause reaching the same consumer by two paths counts it once. If an independent cause also affects that consumer, retain both IDs and a witness for each. Resolving one cause leaves the other visible.
- A suite referencing two Billing libraries and a confirmed test helper is dedicated to Billing. Adding an Orders production reference makes it wide. A standalone project run with insufficient module/helper evidence leaves the classification uncertain.
