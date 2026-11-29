# T08 · Export, edit and revalidate plans

**Depends on** T04, T05, T06 and T07. **Deliverable** is the end-to-end local CLI with reports suitable for a migration planning session.

## Rationale

The first reader needs to decide whether to take a batch as one PR. The next reader may need to explain an unexpected prerequisite or correct the grouping. Give the former a concise batch summary and the latter a traceable path back to the evidence.

## Implementation strategy

1. Connect the `plan` command to inventory, reconciliation, scope selection, greedy generation and independent validation. Emit coverage counts and the review-list summary alongside scheduled work. A valid partial plan should be recognisable both in terminal output and by the documented process exit result.
2. Write `report.md` with one row per batch and details beneath it. Include the change objective suggested by the grouping evidence, ordered members, prerequisite batches, batch wave, grouping reason, phase blockers, tests to run, affected consumers and added waits. Mark inferred test suggestions as such. Surface unknown test coverage explicitly. Report the planning phase, capture contexts, cap and scope near the top. Lead the review section with **Root-Cause Review Items**, sorted by decreasing distinct downstream count and then cause ID. Show the source project(s), evidence and “blocks N downstream projects”. Follow with the full affected-project table, including every cause ID and a route to its evidence. Overlapping counts show impact per cause and cannot be added to predict how many projects a fix releases.
3. Export UTF-8 CSV tables for projects, dependencies, batch assignments and review items. Provide stable project, batch and evidence IDs to link rows. Include the relevant configuration, evidence kind and locator on dependency rows. Cover quotes, commas and newlines in CSV and Markdown table delimiters in names. Preserve all direct references even when a shorter summary would imply them. Keep one CSV review row per affected project with all direct and inherited cause IDs so the full list remains available.
4. Export T01’s `graph.json` and `plan.json`. Keep the editable membership/order separate from derived waves and impact. Add `validate --graph <file> --plan <file> --out <dir>` to re-render a validated edit without re-clustering. Reject writing outputs over input source files. Publish complete outputs into a new directory or use an atomic handoff so a failed run cannot mix old and new reports. Write the validated `plan.json`, Markdown, CSV and derived dependency references using the owner’s supplied batch IDs verbatim. Preserve those IDs across repeated revalidation and wave changes.
5. Add a usage example for each scope and document stable exit codes. Use 0 for a valid complete plan, 2 for invocation/input failure, 3 for an invalid plan, and 4 for a valid plan with in-scope review items. Keep errors actionable for missing toolsets, unsupported inputs, stale snapshots and ambiguous target names.

## Proposed command examples

```powershell
msbuild-graph plan App.sln --manifest solution-builds.json --phase runtime --max-batch-size 4 --out plan-all
msbuild-graph plan App.sln --target Billing.Web --manifest solution-builds.json --phase runtime --max-batch-size 4 --out plan-billing
msbuild-graph plan src/Billing/Billing.csproj --manifest project-build.json --phase format --max-batch-size 2 --out plan-project
msbuild-graph validate --graph plan-all/graph.json --plan edited-plan.json --out reviewed-plan
```

## Acceptance checks

- Run each command through the executable against the fixtures. Follow one reported prerequisite from Markdown to CSV and back to its evidence. The solution-target report retains known external consumers and the project-root report states its narrower visibility.
- Split a valid batch in the editable plan, revalidate, and confirm the reports show recalculated prerequisites, waves and impacts. Make a cyclic edit and verify the command returns 3 with a witness and leaves the previous successful output intact.
- Rename `B001` to `billing-core`, split off a uniquely named batch and rerun validation on the exported plan. Both IDs survive both runs and all prerequisite references resolve.
- With two causes sharing one downstream project, render two root summaries and a single affected-project CSV row for that project with both IDs. A diamond path must not inflate either count.
- Re-run with identical inputs in a second checkout. Stable graph, plan, CSV and Markdown content matches after using the specified path mapping. Toolchain/capture metadata remains available separately.
