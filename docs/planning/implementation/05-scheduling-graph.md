# T05 · Construct the scheduling graph

**Depends on** T03 and T04. **Deliverable** is a graph snapshot with an explicit planning scope, confirmed constraints, attributed review items and project waves.

## Rationale

The tool schedules changes to projects. A successful build in one configuration can coexist with a different valid build order in another. The team needs to know when a single ordering works and why individual projects have been held back.

## Implementation strategy

1. Use prerequisite → consumer throughout. Keep all direct observations. Derive a per-context graph of confirmed build constraints from applicable project, solution and custom build evidence. For runtime planning add confirmed direct producer/consumer compatibility constraints from T04 as a separately labelled reason to schedule the producer first. Keep informational and ambiguous observations out of the hard edge set. For format work use the conservative confirmed build constraints.
2. Resolve cycles first within evaluation instances for each supported build context. Then project instances onto changeable projects and take the union across applicable contexts. Ignore intra-project outer-to-inner dispatch when projecting. Preserve genuine self-references for review. Label conflicts introduced only by projection or by union. For each cycle retain a short witness with the supporting contexts on each edge.
3. Set the scope from the entry point. A solution run covers its selected projects and reachable confirmed prerequisites. Keep projects excluded in every requested context visible in the inventory with their scope reason. For a solution plus target, resolve a unique name or path, take its prerequisite closure, and retain the full inventory for impact reporting. A project-root run can report downstream impact only within the discovered graph.
4. Mark direct review items for cycles, missing applicable coverage, unsupported required dependencies or unresolved evidence that could change ordering. Propagate review status through confirmed prerequisite → consumer edges and store a chain to at least one original cause. Emit outside-scope items separately. Include a relevant unresolved prerequisite as a review cause on its target-side consumer.
5. Compute earliest project waves and downstream reachability for the remaining acyclic graph. Keep project waves distinct from the batch waves the validator derives later. Canonically sort records and evidence before computing the graph fingerprint.

## Acceptance checks

- Debug requires A before B and Release requires B before A. Both individual graphs are acyclic. The unified plan shows a cross-configuration conflict with both observations and marks A and B for review. A dependent C records an upstream cause. An independent D remains schedulable.
- A multi-targeted project remains one changeable project. A conflict introduced only by collapsing framework-specific instances is distinguishable from a cycle seen in one inner build.
- Targeting Billing includes its required shared library, omits independent Orders from the batches, and still lists Orders as an affected consumer of that library in solution mode. A project-only run reports its narrower impact boundary.
- Every inventoried project has a visible disposition. Intentionally excluded and outside-scope items stay distinguishable from blocked in-scope work.
