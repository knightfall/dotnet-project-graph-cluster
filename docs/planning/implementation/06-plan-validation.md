# T06 · Validate a proposed batch plan

**Depends on** T01. **Deliverable** is a standalone validator that takes a graph snapshot and a proposed plan. It can be built against the T01 examples while the extractor is under development.

## Rationale

A valid project graph can yield an invalid set of batches. For example, with A → B → C, putting A and C together and leaving B in another batch creates a dependency in each direction between the batches. Checking only the order inside each batch misses that error.

## Implementation strategy

1. Load graph and plan versions, scope, selected phase and fingerprint. Treat the graph and agreed policy as authoritative. Treat batch IDs as opaque, nonblank, ordinal case-sensitive strings. Allow owners to rename IDs, split or regroup members, and change internal order. Preserve each supplied ID exactly. Derive ordering only from dependencies and internal membership order. A plan edit cannot remove a review cause, change the project cap or drop a hard edge. Require regeneration against the graph for a policy change.
2. Check ID resolution, unique batch IDs, nonempty batches, size cap and exact-once coverage of the in-scope project set across batches and review items. Verify review membership and upstream reasons against the graph. Reject scheduled consumers of unresolved required work. A valid plan may contain a review list and even zero schedulable batches.
3. Recompute inter-batch edges from each confirmed prerequisite. Inside each batch require the producer to precede the consumer. Check the resulting batch graph for cycles. Derive direct prerequisite batches and zero-based batch waves from that graph, using stable ordering within each wave. Keep derived fields in the reports and regenerate them for every validated edit.
4. Return diagnostics with project and batch IDs and an example violated edge, cycle or review cause. Keep grouping quality advisory so owners can make a different valid trade-off. Call the same validator after clustering, when reopening edits, and later from the agreed-plan CI check.

## Acceptance checks

| Case | Validator result |
| --- | --- |
| Chain A → B → C in one batch ordered A, B, C within the cap | Pass |
| A and C in one batch with B in another | Reject and show both inter-batch edges |
| Duplicate assignment, unknown project, missing in-scope project, over-cap batch, or reversed internal edge | Reject each case with the responsible IDs |
| All in-scope nodes legitimately blocked | Valid partial plan with reasons and no scheduled batch |
| Edited plan removes a blocker or refers to another snapshot | Reject with the coverage or fingerprint diagnostic |
| Two independent batches and a third that depends on both | Both independent batches get wave 0 and the third gets wave 1 |
| Rename `B001` to `billing-core` and split a batch with a new unique ID | Accept a structurally valid edit. Keep both supplied IDs in the resulting dependencies, waves and diagnostics. |
| A split leaves a blank or duplicate ID | Reject the edit and identify the affected batch entries. |

Use hand-authored cases in both valid and deliberately invalid order. Keep this validator independent of greedy seed or affinity logic so a shared implementation error cannot bless the plan.
