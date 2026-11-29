# Development & Release Guide

This guide is for contributors building Dotnet ProjectGraph (`project-graph`) locally, running the test and fixture suites, and maintainers publishing verified releases to NuGet.org and GitHub Packages.

---

## 1. Local Prerequisites

- **.NET 10 SDK** — required to build the CLI and analyze SDK-style projects.
- **Node.js** — required to run the interactive HTML report model tests (`tests/report/model.test.cjs`).
- **Windows x64 with Visual Studio 2022 17.14+ (or Build Tools)** — required to bundle the `.NET Framework 4.7.2` desktop evaluation worker (`net472-host`) and run the classic-project test suite. Install MSBuild, the Web development build tools workload, and the targeting packs required by the test fixtures (e.g. `.NET Framework 4.8`). See [Microsoft's SDK compatibility table](https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs).

---

## 2. Build, Test, and Probe Locally

```powershell
dotnet restore
dotnet test -c Release --no-restore
node --test tests/report/model.test.cjs
```

Run a quick `probe` smoke check against the built executable:

```powershell
$cli = (Resolve-Path ./src/GraphCli/bin/Release/net10.0/project-graph.exe).Path
& $cli --help
& $cli probe tests/host/Web/Common.csproj tests/host/Sdk/Common.csproj
& $cli probe tests/host/Broken.csproj   # intentionally fails with exit 2
```

- `probe` prints the evaluation host, MSBuild version, target framework(s), SDK version, evaluated imports, and `Compile` items with their defining import.
- Pass `--eval-host dotnet` to force in-process SDK evaluation or `--eval-host msbuild` to force the bundled Windows desktop worker.
- Set `GRAPH_VS_INSTANCE` to pick a specific installed Visual Studio root, or pass `--msbuild <path>` for a specific `MSBuild.exe`.
- To pin the SDK version in isolated smoke tests, set `GRAPH_TEST_SDK_VERSION` to an installed compatible SDK version. Production evaluation always uses the source tree's own SDK resolution (`global.json` / `hostfxr`).

### Running the Commerce fixture suite

See [fixtures/Commerce/README.md](../fixtures/Commerce/README.md) for full details on the hand-checked Commerce solution fixture.

```powershell
# 1. Capture Commerce (PowerShell 7 on Windows with full-framework x64 MSBuild)
./scripts/Capture.ps1 -Corpus Commerce -Checkout . -Out artifacts/commerce

# 2. Verify evidence and inspect outputs
./scripts/VerifyEvidence.ps1 -Cli $cli -CommerceCapture artifacts/commerce
& $cli inventory fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json > inventory.json
& $cli evidence fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json > evidence.json
& $cli graph fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 > graph.json

# 3. Generate sample plans
& $cli plan fixtures/Commerce/Commerce.sln --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 --out artifacts/plan-all
& $cli plan fixtures/Commerce/Commerce.sln --target Billing --manifest artifacts/commerce/solution.json --phase runtime --max-batch-size 4 --out artifacts/plan-billing
& $cli plan fixtures/Commerce/Clients/WcfClient/WcfClient.csproj --manifest artifacts/commerce/project.json --phase format --max-batch-size 2 --out artifacts/plan-project
```

You can also validate the hand-authored schema-v1 examples without capturing anything:

```powershell
& $cli validate --graph examples/v1/graph.json --plan examples/v1/plan.json
```

---

## 3. Packaging & Testing the NuGet Tool Locally

On Windows, pack the tool (which bundles the x64 `net472-host` evaluation worker):

```powershell
dotnet pack src/GraphCli/GraphCli.csproj -c Release -o artifacts/nupkg
```

The Release test suite automatically packs and installs the tool from a temporary local feed. To test a specific `.nupkg` file instead:

```powershell
$env:GRAPH_TEST_TOOL_PACKAGE = (Resolve-Path artifacts/nupkg/Knightfall.ProjectGraph.*.nupkg).Path
dotnet test -c Release --filter FullyQualifiedName~ToolPackagingTests
```

---

## 4. Continuous Integration

Windows CI ([`.github/workflows/ci.yml`](../.github/workflows/ci.yml)) runs on pushes to `main` and all pull requests:
- Restores with locked NuGet mode (`--locked-mode`) and treats NuGet vulnerability audits (`NU1900`–`NU1905`) as errors.
- Runs the full .NET Release test suite (`dotnet test -c Release`) and Node report model tests (`node --test tests/report/model.test.cjs`).
- Packs `Knightfall.ProjectGraph` with `--no-build`, installs the packed tool from a local feed, smoke-tests it via `ToolPackagingTests`, and uploads the `.nupkg` artifact.

---

## 5. Production Release Setup & Process

The **Package release** workflow ([`.github/workflows/release.yml`](../.github/workflows/release.yml)) audits direct and transitive dependencies, generates an SPDX 2.2 SBOM, signs Sigstore attestations, and publishes verified packages to NuGet.org and GitHub Packages.

### One-time repository & registry controls

Configure these controls before the first production release:

1. **GitHub environment & tag protection**
   - Create a `production` environment with required reviewers, a custom branch policy restricting deployment to `main` only, and administrator bypass disabled.
   - Add an active `v*` tag ruleset allowing authorized maintainers to bypass the **creation** restriction.
   - Add a **separate** active `v*` tag ruleset with an **empty bypass list** preventing **updates and deletions**.
   - Enable [immutable releases](https://docs.github.com/en/code-security/how-tos/secure-your-supply-chain/establish-provenance-and-integrity/prevent-release-changes) to lock published release assets and tags.

2. **Dedicated ruleset-verification GitHub App**
   - Install a dedicated GitHub App on this repository only, with repository permissions:
     - **Administration: write** (required by the [GitHub ruleset API](https://docs.github.com/en/rest/repos/rules#get-a-repository-ruleset) so bypass actor lists are visible)
     - **Actions: read**
     - **Contents: read**
   - In the `production` environment, set:
     - Variable `RELEASE_RULESET_APP_CLIENT_ID`
     - Secret `RELEASE_RULESET_APP_PRIVATE_KEY`
   - After production approval, the workflow mints a short-lived installation token to verify that update and deletion bypass lists are visibly empty before publishing.

3. **NuGet.org Trusted Publishing**
   - Configure [Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) for:
     - Owner: `knightfall`
     - Repository: `dotnet-project-graph-cluster`
     - Workflow: `release.yml`
     - Environment: `production`
     - Package ID: `Knightfall.ProjectGraph` (allow new package creation for the first release)
   - GitHub Actions exchanges an OIDC token for a short-lived NuGet publish credential. GitHub Packages authenticates with the workflow token.

### Two-stage release workflow

1. **Create and push a protected version tag** (e.g. `v0.2.0-preview.1`) at the current green `main` commit.
2. **Build a release candidate:** Manually dispatch **Package release** from `main` with `tag` set and `publish` left `false`.
   - Produces a candidate bundle containing the tested `.nupkg`, SPDX 2.2 SBOM, validation report, and SHA-256 `release.json` manifest, plus tamper-rejection checks.
   - Review the candidate summary and note three values:
     - **Candidate run ID** (`candidate_run_id`)
     - **Candidate attempt** (`candidate_attempt`)
     - **SHA-256 of `release.json`** (`candidate_manifest_sha256`)
3. **Publish those exact bytes:** Dispatch **Package release** again from the same `main` commit with `publish: true` and all three candidate fields populated.
   - Verifies the tag, CI status, and candidate integrity before pausing for `production` environment approval.
   - After approval, signs and verifies Sigstore provenance for the release files and a separate signed SPDX attestation for the package, publishes to NuGet.org and GitHub Packages, verifies both downloads against the candidate, checks the NuGet.org repository signature, installs and smoke-tests each download, and publishes the GitHub release.
   - To resume a partial publication, re-dispatch with the same candidate run ID, attempt, and manifest digest.

### Verifying downloaded release artifacts

Each GitHub release includes the `.nupkg`, SPDX SBOM, validation report, SHA-256 manifest, and both Sigstore bundles (`provenance.sigstore.json` and `sbom.sigstore.json`). Verify a downloaded package with GitHub CLI (`gh`), substituting `<package.nupkg>` and `<release-commit>`:

```powershell
gh attestation verify <package.nupkg> `
  --bundle provenance.sigstore.json `
  --repo knightfall/dotnet-project-graph-cluster `
  --signer-workflow knightfall/dotnet-project-graph-cluster/.github/workflows/release.yml `
  --source-ref refs/heads/main `
  --source-digest <release-commit> `
  --deny-self-hosted-runners

gh attestation verify <package.nupkg> `
  --bundle sbom.sigstore.json `
  --predicate-type https://spdx.dev/Document `
  --repo knightfall/dotnet-project-graph-cluster `
  --signer-workflow knightfall/dotnet-project-graph-cluster/.github/workflows/release.yml `
  --source-ref refs/heads/main `
  --source-digest <release-commit> `
  --deny-self-hosted-runners
```
