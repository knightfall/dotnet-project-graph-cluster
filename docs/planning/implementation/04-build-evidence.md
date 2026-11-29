# T04 · Read build evidence and reconcile references

**Depends on** T02 and T03. **Deliverable** is a record of observed builds, resolved references, coverage and the evidence behind each scheduling decision.

## Rationale

A resolved DLL establishes which file a consumer used. It may be a restored package, an external binary, a stale copy of another project’s output, or the output produced in this build. Treating all four alike would invent ordering constraints and distort the clusters.

## Implementation strategy

1. Read each manifest’s binlog using MSBuild Structured Log. Verify the entry point and available configuration, platform, toolchain and source information against the manifest. Remap checkout prefixes explicitly for logs captured on another machine. If a log and inventory cannot be matched, surface the mismatch before proposing batches.
2. Associate project executions with their evaluated instances and build targets. Distinguish a successful build from evaluation, a clean-only invocation, an incremental skip and a failed target. Classify coverage per applicable context as observed, intentionally excluded, expected but missing, or failed. A referenced project can still be observed even if excluded as a top-level solution entry. Record both facts.
3. Match observed project build invocations to declared edges. Preserve a custom task’s project invocation when its calling context and build target establish an order requirement. A project-start timestamp from a parallel build supplies no such evidence. Record the source, consumer, producer, target or item, context, and binlog location or reproducible lookup keys.
4. Read each `ResolveAssemblyReference` invocation in its project instance. `ResolvedFiles` contains primary outputs and `ResolvedDependencyFiles` contains transitive ones. Inspect `OriginalItemSpec`, `ReferenceSourceTarget` and `ResolvedFrom` when present and correlate them with the inputs. Preserve the output kind even when metadata is absent. Identify package and targeting-pack inputs from their own evidence. Apply the producer-matching rules below to possible project outputs. [ResolveAssemblyReference task outputs](https://learn.microsoft.com/en-us/visualstudio/msbuild/resolveassemblyreference-task)
5. Emit typed evidence. A direct project build requirement or applicable solution dependency can constrain scheduling. A primary DLL uniquely matched to a current project output can establish producer/consumer compatibility for migration. Mark separately whether the build actually invokes that producer. A package, runtime observation or transitive DLL supplies context. If uncertainty could change the set of required projects, identify the consumer for review and preserve the unresolved alternatives.

## Producer matching in order of evidence

1. **Exact target path.** Compare normalised paths after checkout remapping in the matching configuration, platform and target framework. A unique evaluated `TargetPath` identifies the expected producer. Confirm attribution to the current build with evidence that this instance supplied the file. Keep an evaluated-only match as a candidate.
2. **Traceable copy.** Follow logged source-to-destination mappings, including intermediate staging paths, back to a confirmed output. Require an unbroken chain with evidence of the file at the time the consumer resolved it. Record the hops and account for competing writers. A planned copy or `CopyLocal=true` alone leaves provenance unconfirmed.
3. **Ambiguous origin.** A filename, assembly identity or unexplained `lib/*.dll` match to an in-solution producer leaves ownership unresolved. Retain candidate producers and the missing evidence. Confirmed external package or vendor provenance identifies an external input.

## Acceptance checks

| Input observation | Expected result |
| --- | --- |
| Evaluated reference and a matching observed build | One ordered pair for scheduling, with both evidence records retained |
| Direct package DLL and one of its transitive DLLs | Distinct assembly observations and no inferred in-solution project dependency |
| Two producers share an assembly name and the consumer reads a vendored copy | Ambiguous attribution with paths and candidates visible |
| A uniquely matched current output is consumed as a binary | The evidence identifies its producer and records separately whether MSBuild invoked that producer |
| A staged primary DLL has a proven two-hop copy chain | Attribute the binary to its producer, retain both hops and determine build invocation independently. |
| CopyLocal metadata only, an uncertain overwrite, or two plausible producers | Keep the unresolved candidates visible. A transitive resolver output alone cannot establish a direct edge. |
| Release capture omits an expected project and Debug intentionally excludes it | A Release coverage gap and a distinct Debug exclusion |

A missing or failed log must never silently produce a fully evidenced schedule. Keep the unaffected inventory available and make the blocking condition traceable.
