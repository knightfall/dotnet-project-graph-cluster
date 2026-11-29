# Approved Orchard CI baseline

The owner approved the runtime-phase, cap-four whole-solution plan with B022 split. The graph comes from the Release / Any CPU capture of Orchard revision `5953441c0b9ed91db83c7cd824aa13016f3c7940`. The plan covers all 88 projects in singleton batches. Orchard.Media stays in `B022`. Orchard.MediaPicker and Orchard.Rules use `orchard-media-picker` and `orchard-rules`. The [pilot record](../../docs/pilot/orchard-acceptance.md) explains the split and links the maintainer and Neon review.

| File | Approved SHA-256 |
| --- | --- |
| `graph.json` | `500c4f2937ca0e87f1d669f79666318e03ff0fae48723fe101b37e3c4e4f7af5` |
| `plan.json` | `a2d50d14ae519b7aa6b01b174e976aae2e3413916b5c1657fd6360caf0db1c9a` |

On a Windows machine with the toolchain in the [capture record](../../docs/pilot/capture.md), supply a disposable checkout of the Orchard candidate revision. The approved comparison extracts fresh Release evidence and keeps the original batch assignments.

```powershell
$candidate = '../orchard-candidate'
$revision = git -C $candidate rev-parse HEAD
if ($LASTEXITCODE) { exit $LASTEXITCODE }
$cli = './src/GraphCli/bin/Release/net10.0/project-graph.exe'
./scripts/Capture.ps1 -Corpus Orchard -Checkout $candidate -ExpectedOrchardRevision $revision -Out artifacts/orchard-candidate-capture
./scripts/CheckAgreedPlan.ps1 -Cli $cli -BaselineGraph baseline/orchard/graph.json -BaselinePlan baseline/orchard/plan.json -CandidateEntry "$candidate/src/Orchard.sln" -CandidateManifest artifacts/orchard-candidate-capture/solution.json -Out artifacts/orchard-ci-check
```

Use `-ReferenceAssembliesRoot` with the .NET Framework 4.8 reference assembly package when the targeting pack is unavailable. The capture script defaults to the original Orchard pin. Passing an exact expected revision enables capture of a different candidate.

| Exit | Gate outcome |
| ---: | --- |
| 0 | The candidate passes the agreed-plan check. |
| 2 | Fix the command, input, or baseline validation error before merging. |
| 3 | Block merge and resolve the ordering violation. |
| 4 | Route the change for maintainer review. An intentional schedule or scope change requires a validated and owner-approved baseline update. |
