# T03 · Evaluate solutions and projects

**Depends on** T01 and T02. **Deliverable** is the inventory and declared dependencies for each requested build context.

## Rationale

A solution folder can look like a project in a text scan. A conditional import can add a real reference absent from the project file. A project opened on its own also lacks the solution configuration mappings that affect a solution build. The inventory must preserve those differences for the planner.

## Implementation strategy

1. Select and register the matching MSBuild installation before loading evaluation assemblies. Parse a solution with MSBuild’s solution model. Record each buildable entry’s path, type, explicit solution dependencies, configuration mappings and build-selection flag. Keep solution folders as grouping metadata. Account explicitly for unsupported project types and how they affect C# consumers. [MSBuild toolset discovery](https://learn.microsoft.com/en-us/visualstudio/msbuild/find-and-use-msbuild-versions)
2. Evaluate each selected project with its effective properties and imports. Walk direct project references recursively, including referenced projects outside solution membership. For a project entry point, start from that root alone. Retain whether a node came from solution membership or reference traversal and explain the boundary on external consumers.
3. Use project graph evaluation where compatible. Retain project-level evaluation and per-project errors when one graph entry fails. Track visited evaluation instances to terminate even in the presence of a cycle. Distinguish outer and inner builds for multi-targeting. Resolve actual per-reference configurations, including overrides, before attaching an observation to a project pair.
4. For each instance, collect target paths, framework, assembly name, output type, package format, project style, project references and declared assembly references. Preserve source item, import path and relevant reference metadata. For example, an order-only project reference can build its prerequisite without exposing the output to the compiler. Record declarations before matching observed build behaviour. [MSBuild build process](https://learn.microsoft.com/en-us/visualstudio/msbuild/build-process-overview)
5. Emit a recoverable diagnostic with project, build context and import or SDK lookup when evaluation fails. Yield a partial inventory that T04 can reconcile. Treat an unreadable root solution or project as an input failure.

## Evidence for test classification and phase blockers

Record each signal with the project, evaluated context and source item or file. Match GUIDs, package IDs and assembly simple names case-insensitively against a versioned list of exact identifiers.

| Classification | Evidence to capture | Interpretation |
| --- | --- | --- |
| Test project | Evaluated `IsTestProject=true`, VS test project GUID `{3AC096D0-A1C2-E12C-1390-A8335801FDAB}`, or direct dependencies such as `xunit`, `NUnit`, `MSTest.TestFramework`, their test-framework assemblies or `Microsoft.NET.Test.Sdk` | Record the matching signal. A generic `Microsoft.VisualStudio.TestPlatform` tooling reference or name suffix alone is weak evidence. Conflicting explicit signals leave the role uncertain. |
| Format migration | Classic web project GUID `{349C5851-65DF-11DA-9384-00065B846F21}` or WebApplication targets import, `packages.config`, unsupported project type | Inspect available package contents for install scripts, legacy content and configuration transforms. Record missing package contents as unknown. |
| Runtime migration | `System.Web`, `System.ServiceModel`, WCF hosting evidence such as a `.svc` service directive or configured service implementation, `System.Windows.Forms` / `UseWindowsForms`, `PresentationFramework` / `UseWPF`, `COMReference`, GAC resolution and evidenced native dependencies | A WCF reference alone leaves the hosting role unknown. Record desktop, interop and native dependencies as platform constraints for T05. |

## Acceptance checks

- Solution mode reports both endpoints of a solution-only dependency and its source. Project mode discovers the same root’s reachable project references without importing solution-only edges.
- The Release-only imported reference appears only in its intended context. Duplicate project names, a multi-targeted project and an out-of-solution prerequisite retain distinct, stable identities where appropriate.
- A failed import leaves the affected project visible with a reason. A solution folder never becomes a schedulable project. Re-running with a different solution-to-project platform mapping changes only the affected evaluations.
- Identify a legacy NUnit test and an SDK test independently of their names. A TestPlatform utility and a WCF client remain distinguishable from a test project and a service host. Package contents awaiting inspection stay visible.
