# T10 · Check an agreed plan in CI

**Depends on** T09 and a batch plan the team has accepted. **Delivery** follows Milestone 1. The output is a read-only check of proposed dependency changes against the agreed batch boundaries.

## Rationale

If CI recomputes a fresh clustering on every change, an added dependency can simply move the consumer into a later batch. The check passes while the team’s agreed sequence has become invalid. CI needs both the committed plan and evidence from the candidate revision.

## Implementation strategy

1. Version an accepted graph/plan pair with its phase, scope and build contexts. Validate that baseline normally. For the candidate revision, use the same selection and extraction rules to generate fresh graph evidence. Identify changes to direct constraints and coverage by project identity and context.
2. Implement a separate comparison path so an expected new graph fingerprint does not bypass the stale-input protection of ordinary plan validation. Map existing projects back to their agreed assignments, preserve internal order and evaluate new direct constraints against that schedule. Do not run the clusterer or rewrite the accepted files as part of the check.
3. Report harmless changes, violated internal order, newly required later batches and loss of evidence separately. A new edge between previously independent batches can remove agreed parallelism. Require review when it introduces a prerequisite absent from the accepted batch dependency closure. New, renamed, removed or newly blocked projects need an explicit baseline update or a reviewed identity mapping. Document which outcomes block merge versus request review when the team adopts the check.
4. Give the author a short diagnostic with consumer, prerequisite, context, affected batches and evidence. To revise the plan intentionally, regenerate or edit the candidate plan, validate it against its own graph and submit that baseline change for team review. Use the accepted plan’s batch IDs verbatim in diagnostics and baseline diffs, including human-readable names such as `billing-core`.

## Acceptance checks

- Add a direct constraint already satisfied by the approved internal order or existing batch prerequisite closure. The check reports the change without a false ordering violation.
- Introduce a new dependency on a later scheduled batch. The check flags it against the original assignments even when freshly computed greedy batches could accommodate it.
- Remove capture coverage for a relevant context or introduce a new project. The result explicitly requires review and cannot pass as an unchanged compatible plan.
- Repeat the comparison on identical revisions. The accepted plan is untouched and the result is stable.
