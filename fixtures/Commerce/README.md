# Hand-checked Commerce build

Use PowerShell 7 and full-framework x64 MSBuild on a disposable Windows checkout. From the tool repository run:

```powershell
./scripts/Capture.ps1 -Corpus Commerce -Checkout . -Out artifacts/commerce
```

Use the .NET Framework 4.8 targeting pack, or pass `-ReferenceAssembliesRoot` pointing to the `build` directory of the restored `Microsoft.NETFramework.ReferenceAssemblies.net48` package. The solution also builds a netstandard2.0 inner target. The capture script records toolchain details, commands, exit results, elapsed seconds, parent-process memory samples, binlog SHA-256 digests and evaluated framework inventories. Use the generated `solution.json`, `project.json` and deliberately partial `incomplete.json` against their matching checkout.

## Expected inventory and relationships

The solution has 13 C# entries and one solution folder. Following project references adds Contracts, for 14 distinct C# projects. Seed runs before capture and stays outside the input graph. In the table, arrows point from prerequisites to consumers. Project paths, import item locations, task names and parameters are reproducible lookup keys in the binary logs.

| Project or observation | What to check |
| --- | --- |
| Shared/Contracts | Outside the solution. Project references from Billing, Orders and Binary/One bring it into scope. Solution builds remove the parent solution configuration for this unmapped project. Inspect its effective Debug/AnyCPU evaluation even in the Release capture. |
| Modules/Billing/Billing | Classic net48 library. Contracts → Billing in both configurations. |
| Modules/Billing/Billing.Model | One project, one outer evaluation and two inner frameworks (net48 and netstandard2.0). |
| Shared/TestHelpers | Explicit `GraphTestSupport=true` and a single test consumer. The dependency is test support. |
| Modules/Billing/Billing.Tests | Classic library with a direct NUnit package. Billing, Billing.Model and TestHelpers → Billing.Tests. Its two production references are in Billing. Run this dedicated suite for Billing changes. |
| Modules/Orders/Orders | SDK library. Contracts → Orders in both configurations. `ReleaseReferences.props` adds Billing → Orders only in Release. Check the evaluated import, then its project build. |
| Tests/Integration | SDK library with `IsTestProject=true` and NUnit. Billing and Orders → Integration. Run the suite for either module. Count its own project once when migrating the suite. |
| Clients/WcfClient | Classic library referencing System.ServiceModel. Hosting evidence is absent. Debug deliberately excludes it. Release selects it and adds the solution-only dependency Orders → WcfClient. Building its project file alone evaluates only WcfClient. |
| Binary/One, Binary/Two | Different projects produce the same assembly name, Exchange. One references Contracts. Both copy their own output to `stage/competing/Exchange.dll`. There is no dependency ordering those two writers. |
| Consumers/Exact | Primary Exchange comes from One's exact current output. Its transitive Contracts reference is a separate resolver observation. The solution also supplies One → Exact. The consumer declares an assembly reference. |
| Consumers/Staged | The solution requires One first. Two actual Copy operations run before ResolveAssemblyReference: One's target → stage/first → stage/second. Match the resolved primary path against the second copy. |
| Consumers/Stale | The primary DLL comes from vendor/Exchange.dll. It was seeded in a separate build before capture. Both producer projects have the same assembly name. The solution capture has no chain from either producer to that vendor path. Retain the ambiguous candidates. |
| Consumers/Competing | The solution requires both One and Two. The primary path has two competing writers. Their completion order can vary. Their solution prerequisites and the disputed binary ownership are separate facts. |
| NUnit assembly | A package-owned primary reference with a restored package path. It creates no in-solution producer edge. |
| Partial Release capture | The solution target `Stale:Rebuild` builds Stale alone. WcfClient is expected in a full Release build and missing here. Debug's intentional WcfClient exclusion remains distinct. |

Both complete builds should succeed. The independently replayed evaluation inventory has 15 distinct project/context rows in Debug and 16 in Release. The WcfClient and incomplete Release captures each have one. To inspect raw task evidence, replay a binlog using the recorded MSBuild executable and `/noconlog /fl "/flp:logfile=fixture.diag.txt;verbosity=diagnostic"`. Search for `StageExchange`, `WriteCompetingAssembly`, `ResolvedFiles`, and `ResolvedDependencyFiles`. MSBuild task IDs and interleaved line order vary between runs.

The small [conflict cases](conflicts.json) give graph tests independent inputs for constraints that cannot all be built together in a real execution.
