# T07 · Generate small batches with Frontier Greedy

**Depends on** T05 and T06. **Deliverable** is a deterministic sequence of proposed batches with membership reasons, internal order and the effect of each batch on its consumers.

## Rationale

A topological wave can contain many unrelated libraries, while one feature’s library and tests can occupy different waves. Teams need a unit of work they can describe and verify in one change. Greedy growth can cross waves while preserving dependency order, and its individual decisions are straightforward to inspect.

## Implementation strategy

1. Start from the schedulable graph. Keep a count of unmet prerequisites for each project. Seed a batch from ready projects using the lowest project wave, then the greatest number of distinct downstream projects, then normalised path. Document the exact ordering and use an ordinal tie-break independent of machine locale.
2. After selecting each member, release its eligible consumers into the ready set. Require every candidate’s prerequisites to be in a closed batch or already ordered earlier in this batch. Evaluate candidates against the batch’s seed module and existing members. Grouping via an intermediary must not let a generic shared library join unrelated domains into one batch.
3. Implement a first, reviewable ranking. Prefer a dedicated test project with a direct reference to its production module, then a directly related project in the same feature, then sibling projects with a specific shared module and shared direct prerequisites. Use explicit solution folders or matching feature path segments as module evidence. Discard generic roots such as `src`, `Tests` and `Modules` alone. Use the dedicated, wide or uncertain classification and evidence IDs from T05. Only a dedicated suite qualifies for automatic pairing as its module’s tests. Break equally ranked choices by normalised path. Store the signal and its values in the decision record.
4. End the batch at the size cap or when no candidate meets a grouping rule. Default to a singleton on weak evidence. Separate a candidate with a phase-specific blocker when its migration path differs from the existing batch and there is no evidence of a shared change. A shared blocker flag, framework or NuGet package alone is insufficient evidence of cohesion. Count every in-scope test project assigned for change. Tests merely listed for execution do not consume a slot. List a wide suite as a run-only validation action on each relevant earlier batch. In whole-solution mode, schedule its own migration as a separate batch after its prerequisites when schedulable, or record its review causes. Multiple run-only appearances leave its exact-once migration assignment intact.
5. Treat each closed batch as one change when calculating downstream impact. For an outside scheduled consumer, expand the projects in its prerequisite batches and compare them with its original project ancestors. Report added waits and the batch responsible. For out-of-scope consumers with known dependencies, report impact separately with the available scope. Grouping can add waiting even when the build order is valid.
6. Run T06. Derive parallel batch waves from actual batch dependencies. Independent seeds discovered sequentially by the algorithm may still be worked on in parallel. Record closing reason and keep an explanation for intentional singletons.

## Acceptance checks

- With capacity two, a ready Billing library and dedicated Billing test that has no other prerequisite can land together in build order. Independent Payments plugins with a specific shared module and common prerequisite can be grouped. Unrelated helpers sharing only a framework stay separate.
- A shared library consumed by unrelated domains can stand alone. A wide integration suite never joins several unrelated features just because it references them. An in-scope integration suite still appears exactly once as changed or under review.
- A suite consuming Billing and Orders appears as a validation action on both affected batches. It consumes zero slots there. Its own migration occupies one slot in its later batch, or has one review disposition if blocked.
- For Billing → Billing.Tests, Shared.TestHelpers → Billing.Tests and Billing → Orders, exercise a grouping that pairs Billing with its tests after the helper is ready. The impact report identifies that Orders would then wait on Shared.TestHelpers. If greedy splits the pair, the reason record identifies the readiness or affinity decision.
- With cap one, every scheduled batch is a singleton. With cap four, no batch exceeds four. Shuffling node and edge enumeration order preserves membership, internal order, reasons and batch waves. A graph where all projects are under review terminates cleanly.
