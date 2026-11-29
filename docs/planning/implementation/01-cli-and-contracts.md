# T01 · Define the CLI and data contracts

**Depends on** no other task. **Deliverable** is a buildable C# CLI and a small set of versioned examples used by extraction, clustering and validation.

## Rationale

A project path identifies the thing a team will change. The same path can be evaluated several times under different MSBuild properties. Collapsing those evaluations on input loses conditional dependencies. Treating each evaluation as a separate migration unit counts a multi-targeted project twice.

## Implementation strategy

1. Build one Windows x64 `net48` CLI and one test project. Keep graph and validation logic on plain C# data. In the bootstrap, use `Microsoft.Build.Locator` to register the selected VS 2022 / Build Tools full-framework MSBuild before calling code that loads MSBuild types. Exclude runtime assets from compile-time MSBuild assembly references so evaluation uses the selected installation. Record its instance, MSBuild path, architecture and version. [MSBuild toolset discovery](https://learn.microsoft.com/en-us/visualstudio/msbuild/find-and-use-msbuild-versions)
2. Specify a project ID as a normalised repository-relative path. Resolve source paths against an explicit or discovered repository root. Define slash, Windows case, collision and outside-root handling. Keep external paths explicitly identified. Project display name, assembly name and solution folder are labels.
3. Define a build context with configuration, platform, effective global properties and target framework where applicable. A capture manifest identifies the input revision or source snapshot, root entry point, toolchain, CI configurations, log path and checkout path used during capture. Preserve the distinction between solution selection and effective project configuration.
4. Define two local files. The authoritative `graph.json` snapshot contains the evidenced inventory, typed edges, context selection, scope, review decisions and run policy, including the cap and phase. The editable `plan.json` references its fingerprint and holds batches, ordered member IDs and review IDs. Store evidence IDs on edges. Define schema and policy versions, stable sorting, and which fields participate in fingerprints. Runtime timestamps and checkout paths belong in capture metadata outside stable plan content.
5. Reserve `plan <input> --manifest <file> --max-batch-size <n> --phase <phase> --out <dir>`, optional `--target <project>` for solution inputs, and `validate --graph <file> --plan <file>`. Define phase values `runtime` and `format`. The latter covers package/project-format work and keeps conservative build ordering for this milestone. Enforce a positive integer cap. Return distinct results for invalid invocation/input, an invalid plan, and a valid plan that contains review items.

## Acceptance checks

- Check in a tiny graph and plan example. Two target-framework evaluations map to one project ID with two evidence contexts. Two projects with the same name in different directories remain distinguishable.
- Exercise help and argument validation through the executable. Unknown file versions, ambiguous target names, invalid phases and a size cap of zero yield actionable messages.
- Through the executable, evaluate a classic web project and verify its `Microsoft.WebApplication.targets` import. In the same host, evaluate an SDK-style project against a supported SDK and check a known imported item. Record the build/test command, SDK version and workload prerequisites. Missing web targets or an incompatible SDK should identify the project, selected toolset and failed import or resolver. [SDK and MSBuild compatibility](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs)
