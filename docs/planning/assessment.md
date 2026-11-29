# Assessment of the migration planning proposals

Make automated clustering the first deliverable. A single C# CLI should use MSBuild evaluation and build logs to propose small modernisation batches and export them to CSV or Markdown. Include the project inventory and dependency evidence so the team can check and adjust the plan. A database and dashboard are outside the scope of this milestone.

This assessment covers the [initial proposal](initial-proposal.md) and [architecture review](review-and-suggestions.md) at commit `f039515`. The branch contains planning documents only. Actual dependency coverage, wave assignments, and implementation effort still need validation against the target solution.

## Evidence for each dependency

Use the solution as the project inventory. For each supported CI configuration and platform, record the selected projects, their evaluated references, and which projects the clean build actually built. Retain configuration and target framework on each observation. Mark missing coverage explicitly. A project omitted from a build can otherwise appear to have no prerequisites and qualify for wave 0. [MSBuild build process](https://learn.microsoft.com/en-us/visualstudio/msbuild/build-process-overview?view=visualstudio)

Record what each dependency establishes. A solution-level dependency can impose build order. A resolved DLL identifies the assembly a consumer used. Runtime loading adds a separate migration concern. For example, if a consumer resolves `lib/B.dll` and the solution also builds `B.csproj`, the shared filename alone cannot establish that the checked-in binary came from the current project. Keep the resolved path, the evidence for the match, and any ambiguity. Distinguish direct assembly references from dependencies discovered transitively by the resolver. [MSBuild assembly resolution](https://learn.microsoft.com/en-us/visualstudio/msbuild/troubleshoot-assembly-references?view=visualstudio)

## Waves, batches, and CI

Compute waves from confirmed build-order constraints for each configuration. Wave 0 means a project has no known build prerequisites within the covered graph. Use downstream impact, test coverage, and blockers to choose a migration pilot. Report cycles with the participating projects, edge types, and evidence so a maintainer can distinguish a build cycle from a binary or runtime coupling issue.

Use a configurable maximum number of projects per batch. Start a batch with a project whose prerequisites are already scheduled. Grow it one project at a time, considering only projects whose prerequisites are in earlier batches or already in the current batch. Prefer projects in the same module, such as a library and its tests, using direct references and repository paths as evidence. Break ties by project path for repeatable output. Close the batch early when no related project is ready. A shared library can form a batch of one if its consumers belong to unrelated features.

For each batch, list its projects in build order, the reason for grouping them, prerequisite batches, and known migration blockers. List projects affected by cycles or gaps in dependency evidence for review when their order cannot be established. Owners can split or regroup a proposed batch and recheck the same size and ordering constraints. Preserve direct references in the inventory even if a diagram hides transitive paths for readability.

Compare new direct dependencies in CI with a versioned migration plan. If CI derives both the waves and the check from the changed graph, adding a dependency can move its consumer to a later wave and still pass. Fail on a specific ordering or target-framework compatibility violation. A legacy label alone is insufficient during multi-targeting.

## Migration phases and tooling

Keep package conversion, SDK-style conversion, and runtime migration as separate milestones. Eligible libraries can often change project format while their consumers remain on .NET Framework. Check for NuGet install scripts, copied content, and configuration transforms before converting packages. [NuGet migration guidance](https://learn.microsoft.com/en-au/nuget/consume-packages/migrate-packages-config-to-package-reference)

Plan application migrations by workload. Classic ASP.NET can move HTTP endpoints incrementally behind a YARP proxy. For a WCF server, assess its service contracts and bindings when evaluating CoreWCF. [Incremental ASP.NET migration](https://learn.microsoft.com/en-us/aspnet/core/migration/fx-to-core/start?view=aspnetcore-10.0) · [WCF migration guidance](https://learn.microsoft.com/en-us/dotnet/core/porting/github-copilot-upgrade/scenarios-and-skills)

Defer the proposed 200–300 line estimate until a prototype handles representative legacy builds. Remove `upgrade-assistant analyze` as a default dependency because Microsoft has deprecated Upgrade Assistant. The graph report can be delivered independently of API-porting tooling. [Upgrade Assistant status](https://learn.microsoft.com/en-us/dotnet/core/porting/upgrade-assistant-overview)

## First milestone

Generate a batch plan from a real solution and its CI builds. Verify that every in-scope project appears exactly once in a batch or the review list, every batch meets the configured size limit, and every confirmed prerequisite of a scheduled project appears earlier in the same batch or in a prerequisite batch. Repeating the run on identical inputs should produce identical batches.

Ask a maintainer to trace a conditional reference, a solution-only dependency, and a DLL reference wherever those cases exist. Then review the first proposed batch as a unit of work. The team should be able to name the change, identify the tests that validate it, and explain how downstream consumers can keep building while the next batch waits.
