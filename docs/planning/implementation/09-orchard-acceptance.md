# T09 · Run the Orchard acceptance review

**Depends on** T02 and T08. **Deliverable** is a reproducible pilot record and a maintainer’s assessment of the first proposed migration batches.

## Rationale

A legal partition can still be a poor modernisation plan. The pilot should answer two questions independently. Determine whether the tool recovered the build evidence and whether a maintainer could use the resulting batches as PRs. Freeze the corpus so a future difference can be attributed to a tool or policy change.

## Implementation strategy

1. Use Orchard commit `5953441c0b9ed91db83c7cd824aa13016f3c7940` and the T02 clean Release capture. Record tool version, manifest, exact commands, cap, phase and graph fingerprint. The pilot describes Release coverage. Use the fixture’s separate Debug and Release captures for the multi-configuration acceptance test.
2. Check the inventory against **88 C# solution entries** and **79 dependency declarations in the Orchard.Web solution project section** at this pin. These are source facts, before configuration selection, traversal, deduplication or clustering. Show how each count reconciles with inventory, hard edges, exclusions and duplicate evidence. Avoid inferring 79 distinct compile-time references from the solution declaration count. [Pinned Orchard solution](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/src/Orchard.sln)
3. Trace one solution declaration to its evidence row, the Orchard.Framework reference to NHibernate.Linq to its evaluated project, and the Autofac DLL to its resolved package path. Exercise a conditional reference on Orchard if present and reproducible, otherwise use the T02 fixture. Report discrepancies with both the source locator and binlog evidence. [Pinned Orchard.Framework project](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/src/Orchard/Orchard.Framework.csproj)
4. Run the whole-solution plan at caps four and two and compare batch size distribution, intentional singletons, separated library/test pairs, outside consumers acquiring waits, and review causes. Run a solution target for Orchard.Framework and a separately captured project-root build for its project file. Explain changes in visibility, especially Orchard.Web as a downstream consumer.
5. For the first three proposed batches at cap four, record the members, the proposed change, the grouping reason, merge-time tests, prerequisites and affected consumers. Ask the reviewer to accept, split or regroup the batch and explain the decision. Use a real reviewer’s judgement for that decision. Record disagreements rather than tuning the algorithm to a preferred number of batches.

## Acceptance checks

- T06 verifies all pilot plans. Each in-scope project is scheduled or has an attributed review reason. A repeat run reproduces the same stable outputs.
- Each source fact and representative edge is accounted for, or has a documented discrepancy that the reviewer can reproduce. A discrepancy affecting order or coverage keeps pilot acceptance open.
- Include the targeting-pack and web workload inventory from the successful T02 build. For any propagated review item, trace the summary count to the distinct affected projects and back to the direct cause. Use the overlap fixture when the pilot contains no shared cause.
- A reviewer can describe a first actionable batch and what establishes that consumers will keep building, including any compatibility checks needed. Record the first three judgements, or explain why fewer than three actionable batches exist and address that gap before claiming success.
- Include the capture recipe, digests, results and selected traces in the pilot record. If the same regrouping recurs across batches, describe it as a concrete benchmark for constrained merging. The second algorithm gets its own implementation proposal once there is evidence to evaluate it.
