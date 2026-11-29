# T02 · Establish fixtures and capture the baseline

**Depends on** T01. **Deliverable** is a small fixture with known answers and a reproducible capture manifest for Orchard.

## Rationale

Orchard can expose mistakes in real imports, solution dependencies and package resolution. A small fixture gives the team a graph it can verify by hand, including cases Orchard might never exercise. Keep the expected answers independent of the extractor.

## Implementation strategy

1. Create a small Windows fixture with a legacy library, an SDK-style consumer targeting a compatible framework, a dedicated test project and an unrelated consumer. Use named modules such as Billing and Orders. Include one solution-only dependency, a project reference supplied through an imported file under a Release condition, and a project excluded from one solution configuration. Record expected nodes, typed edges, context mappings and absences in a table.
2. Add an assembly reference to a known producer output and a distinct package or vendored DLL case. Include a staged DLL copied from an observed producer before reference resolution, a stale same-name copy and competing writes to a staging path. State which observations demonstrate a project build requirement, a confirmed binary relationship, or unknown ownership. Use small in-memory graphs for artificial cycles, cross-configuration conflicts and ambiguous evidence that would prevent a real build completing.
3. Capture clean Debug and Release fixture binlogs from a disposable checkout using the same MSBuild installation used for evaluation. Record the restore invocation, configuration/platform, exact entry point, effective properties and toolchain. Use a solution with at least one referenced project outside solution membership so scope traversal has a known answer. Capture a project-root build as well as the solution build to expose the difference in solution-only dependencies.
4. Pin Orchard at `5953441c0b9ed91db83c7cd824aa13016f3c7940`. Follow the repository’s tool discovery and NuGet restore procedure, then capture a clean Release solution rebuild using the discovered MSBuild. From the Orchard root after restore, the proposed command is `MSBuild.exe src\Orchard.sln /t:Rebuild /p:Configuration=Release "/p:Platform=Any CPU" /m /bl:orchard-release.binlog`. Record the actual executable, exit status, log digest and any required local build prerequisites. Keep machine-specific logs outside version control. [Pinned build script](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/ClickToBuild.cmd)

## Acceptance checks

- A second checkout can reproduce the fixture’s semantic observations. Raw binlog bytes may differ between machines. Each manifest points to the matching source tree and configuration.
- The fixture expectation table identifies an intentionally excluded project, an expected project missing from a deliberately incomplete capture, and a project present only through reference traversal.
- Include a dedicated Billing test, a Billing/Orders integration suite, a shared test helper with support-only evidence and a WCF client reference without service-host evidence. Record their expected classifications and test actions.
- `Orchard.Web` and `Orchard.Framework` each declare `v4.8` at the pin. Inventory effective targets across all selected projects and traversed prerequisites during capture. Record the actual VS Installer workloads/components for web build targets, MSBuild architecture and each required targeting pack in the manifest. Verify that configuration with the clean rebuild. [Orchard.Web project](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/src/Orchard.Web/Orchard.Web.csproj) · [Orchard.Framework project](https://github.com/OrchardCMS/Orchard/blob/5953441c0b9ed91db83c7cd824aa13016f3c7940/src/Orchard/Orchard.Framework.csproj)
- The pilot manifest has a successful Orchard capture. If restore, workloads or the project build fail, record the failing step and remedy, keep fixture development moving, and leave the Orchard acceptance gate open until a clean capture succeeds.
