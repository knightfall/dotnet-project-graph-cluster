# Milestone 1 implementation plan

Deliver a local C# CLI that turns a Visual Studio solution or a C# project into **small modernisation batches**. A maintainer should be able to pick a batch, see why its projects belong in one change, see what must land first, and identify tests and consumers to check before merging. The plan builds on the [assessment](../assessment.md) and [Neon’s strategy proposals](../clustering-strategies.md).

## What reviewers should expect

Start with one clustering algorithm, Frontier Greedy. It can put a library and its dedicated tests in the same batch across project waves. Independent projects can share a batch when there is evidence that they belong to the same feature. A size cap limits the number of projects changed per batch. A batch may close after one project. Output is a local Markdown report, CSV tables and a machine-readable plan that owners can edit and validate.

Use the same planner for three entry points. A solution run inventories solution members and follows their required project references. A project run follows prerequisites from that project and states its limited view of downstream consumers. A solution run with a target retains the solution inventory for impact analysis and schedules only the target and its prerequisites.

Use a single Windows x64 `net48` CLI for the Orchard pilot. T01 proves both legacy web imports and compatible SDK-style imports resolve using the selected Visual Studio MSBuild installation.

## Task order and deliverables

Each row is a separately reviewable implementation change. T03 and T04 need the small fixtures from T02. Only T09 needs its successful Orchard capture. Work on the planner can therefore continue while a pilot restore or toolchain issue is being resolved.

| Task | Depends on | Deliverable |
| --- | --- | --- |
| [T01 · Define the CLI and data contracts](01-cli-and-contracts.md) | — | Buildable command shell, input contract and example handoff files |
| [T02 · Establish fixtures and capture the baseline](02-fixtures-and-capture.md) | T01 | Hand-checked small graph, build recipe and pinned Orchard capture |
| [T03 · Evaluate solutions and projects](03-msbuild-inventory.md) | T01, T02 | Configuration-aware inventory and declared references |
| [T04 · Read build evidence and reconcile references](04-build-evidence.md) | T02, T03 | Coverage and classified dependency observations with provenance |
| [T05 · Construct the scheduling graph](05-scheduling-graph.md) | T03, T04 | Project graph, target scope, cycles and attributed review items |
| [T06 · Validate a proposed batch plan](06-plan-validation.md) | T01 | Independent validator, exercised against hand-authored graphs and plans |
| [T07 · Generate small batches](07-frontier-greedy.md) | T05, T06 | Deterministic Frontier Greedy planner and batch impact calculation |
| [T08 · Export, edit and revalidate](08-reports-and-cli.md) | T04, T05, T06, T07 | End-to-end commands, readable reports and plan-edit round trip |
| [T09 · Run the Orchard acceptance review](09-orchard-acceptance.md) | T02, T08 | Reproducible run, evidence traces and first-three-batches review |
| [T10 · Check an agreed plan in CI](10-agreed-plan-ci.md) | T09, owner-approved baseline | Follow-up after Milestone 1 acceptance |

## Agreed planning decisions

- **Batch size.** Start the pilot at four changed projects and compare it with a cap of two. A dedicated test project counts when changed. A test suite that only needs to run is a validation action.
- **Configuration coverage.** Build one schedule that respects all selected CI contexts. Preserve evidence per context. An intentional exclusion differs from an expected build missing from the log.
- **Cohesion and blockers.** Start with explicit, ordered grouping rules and a conservative early close. Use the selected migration phase when assessing blockers. Runtime API compatibility and deployment readiness still require the maintainer’s judgement.
- **Shared libraries.** Report consumers that gain prerequisites when a batch lands as one change. Verify the effect on Orchard before setting a numerical threshold for highly shared projects.
- **Reviewable boundary.** T09 completes the milestone. Compare constrained merging against greedy only if real reviews repeatedly split or recombine the same kinds of batches. Defer a second strategy, a database and a dashboard.

## Definition of done

A fresh Windows checkout can reproduce the fixture runs and the pinned pilot using the recorded toolchain. A solution, a project root and a solution target each produce a scoped plan. The independent validator accepts the generated plans, catches invalid edits, and accounts for every in-scope project. Repeat runs match on stable outputs. The Orchard review records whether its first three batches could each be taken as one change and explains every requested regrouping. This directory specifies future implementation work. Pilot build results and batch memberships are deliverables of T02 and T09.
