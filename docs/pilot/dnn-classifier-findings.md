# Classifier Refinement: Orchard Before/After & DNN Platform Findings

This note records empirical verification of the updated module and test-suite classifier ([ProjectClassification.cs](../../src/GraphCli/ProjectClassification.cs), [SchedulingGraph.cs](../../src/GraphCli/SchedulingGraph.cs), [FrontierGreedy.cs](../../src/GraphCli/FrontierGreedy.cs)) across two real-world multi-project solutions: **Orchard 1.x** (pure legacy `.NET Framework`, 88 C# projects) and **DNN Platform** (mixed SDK-style + legacy `.NET Framework` + `.vbproj` + `.esproj`, 84 inventoried projects).

---

## 1. Orchard 1.x (`5953441c`) — Before vs. After (Cap 4, `runtime` phase)

| Measure | Before (`main` `8467f74`) | After (`feat/classifier-refinement`) |
| --- | ---: | ---: |
| Total batches (88 in-scope projects) | 86 | **80** |
| Multi-project batches | 1 *(false positive: `Modules.Deprecated`)* | **8** *(0 false positives)* |
| Singletons | 85 | **72** |
| Test suites classified `dedicated` | 0 | **7** |
| Test suites classified `wide` | 2 | **2** (`Orchard.Specs`, `Orchard.Tests.Modules`) |
| Test suites classified `uncertain` | 8 | **1** (`Orchard.Profile`, no production refs) |
| Validation exit code | 0 | **0** |

### Resulting multi-project batches on Orchard
1. **`B002`:** `src/tools/orchard/orchard.csproj`, `src/tools/orchard.tests/orchard.tests.csproj` *(unmoduled single-subject dedicated test pairing)*
2. **`B007`:** `src/orchard.web/core/orchard.core.csproj`, `src/orchard.tests/orchard.framework.tests.csproj`
3. **`B009`:** `src/orchard.web/modules/orchard.scripting/orchard.scripting.csproj`, `src/orchard.web/modules/orchard.scripting.dlr/orchard.scripting.dlr.csproj` *(dotted feature-family folding)*
4. **`B012`:** `src/orchard.web/modules/orchard.azure/orchard.azure.csproj`, `src/orchard.azure.tests/orchard.azure.tests.csproj`
5. **`B015`:** `src/orchard.web/modules/orchard.tokens/orchard.tokens.csproj`, `src/orchard.web/modules/orchard.tokens/tests/orchard.tokens.tests.csproj`
6. **`B048`:** `src/orchard.web/modules/orchard.projections/orchard.projections.csproj`, `src/orchard.web/modules/orchard.projections/tests/orchard.projections.tests.csproj`
7. **`B056`:** `src/orchard.web/modules/orchard.medialibrary/orchard.medialibrary.csproj`, `src/orchard.web/modules/orchard.medialibrary.websearch/orchard.medialibrary.websearch.csproj` *(dotted feature-family folding)*
8. **`B079`:** `src/orchard.web/orchard.web.csproj`, `src/orchard.web.tests/orchard.web.tests.csproj`

`Modules.Deprecated` (`Orchard.Media`, `Orchard.MediaPicker`, `Orchard.Rules`, `Orchard.CustomForms`) is no longer grouped into a false-positive batch.

---

## 2. DNN Platform (`fe51faec`, `DNN_Platform.sln`) — Mixed Legacy + SDK Stress Test

* **Corpus profile:** 82 `.csproj` files (**59 SDK-style**, **23 legacy non-SDK**) + 2 `.vbproj` (`DotNetNuke.WebControls.vbproj`, `DotNetNuke.WebUtility.vbproj`) + 1 `.esproj` (`Dnn.ClientSide.esproj`), using Central Package Management (`Directory.Packages.props`), `Directory.Build.props`, and Roslyn source generators (`DotNetNuke.Internal.SourceGenerators`).
* **Local capture note:** `global.json` in the disposable checkout was aligned from `10.0.403` to installed SDK `10.0.400` (`035ecd4`) to run `MSBuild.exe DNN_Platform.sln /t:Restore` and `/t:Rebuild /p:Configuration=Release "/p:Platform=Any CPU"` (7.38 MB `dnn-release.binlog`).

### Classifier results on DNN Platform (84 inventoried projects)

Initial testing on DNN exposed an umbrella-folder issue where `DNN Platform/Modules`, `DNN Platform/Tests/Unit`, and `DNN Platform/Support Projects` collapsed 29 unrelated projects into module `dnn platform`, 13 test projects into `unit`, and 9 shared libs into `support projects`. After refining `ProjectClassification.Module` (prioritizing container repo paths over umbrella/generic solution folders and filtering `platform`/`solution` umbrella tokens and `unit`/`integration`/`support` tokens):

* **Multi-project feature modules identified (0 false umbrella groupings):**
  * `dnn.adminexperience` (7): `Dnn.PersonaBar.Library`, `Dnn.PersonaBar.UI`, `Dnn.PersonaBar.Extensions`, plus 4 `Dnn.PersonaBar.*.Tests`
  * `authentication` (5): `Dnn.AuthServices.Jwt` + 4 `DotNetNuke.Authentication.*` providers
  * `connectors` (4): `Dnn.AzureConnector`, `Dnn.GoogleAnalyticsConnector`, `Dnn.GoogleAnalytics4Connector`, `Dnn.GoogleTagManagerConnector`
  * `dotnetnuke.bulkinstall` (3): `Encryption`, `DeployClient`, `Tests.BulkInstall.DeployClient`
  * `smtpoauth` (2): `Dnn.ExchangeOnlineAuthProvider`, `Dnn.GoogleMailAuthProvider`
  * `editbar` (2): `Dnn.EditBar.Library`, `Dnn.EditBar.UI`
* **Platform core & support libraries (`module = null`):** All 22 core/support projects (`DotNetNuke.Library`, `DotNetNuke.Abstractions`, `DotNetNuke.Web`, `DotNetNuke.Log4Net`, `CountryListBox`, `DotNetNuke.Website`, etc.) cleanly stay unclassified so they are not falsely bundled together.
* **Test suite classification (22 suites total):**
  * **20 `dedicated`:** Including `DotNetNuke.Tests.Authentication` (4 auth providers in `authentication`), `DotNetNuke.Tests.Mail` (2 providers in `smtpoauth`), `DotNetNuke.Tests.Modules.DDRMenu`, `DotNetNuke.Tests.BulkInstall.DeployClient`, `DotNetNuke.Tests.AspNetCCP`, `DotNetNuke.Tests.ContentSecurityPolicy`, `DotNetNuke.Tests.Web.Mvc`, and all 4 `Dnn.PersonaBar.*.Tests`.
  * **2 `wide`:** `DotNetNuke.Tests.Modules` (spans `DnnExportImportLibrary` and `DotNetNuke.Modules.Html`) and `DotNetNuke.Tests.SourceGenerators` (spans `DotNetNuke.Abstractions` and `DotNetNuke.Internal.SourceGenerators`).
  * **0 `uncertain`.**

---

## 3. Follow-Up Extractor Issues Surfaced by DNN Platform

Running `msbuild-graph plan` on DNN Platform's real Release capture also surfaced three extractor/corpus items outside the scope of this classifier PR that warrant dedicated follow-up issues:

1. **Spurious `TargetFramework` global-property propagation into single-targeted SDK dependencies (`InventoryReader.cs`):**
   * Single-targeted `netstandard2.0` projects (`DotNetNuke.Abstractions`, `DotNetNuke.Internal.SourceGenerators`, `DotNetNuke.Log4Net`) compiled cleanly (`observed`), yet `InventoryReader` also created extra evaluations with `TargetFramework=net48` and explicit `TargetFramework=netstandard2.0` propagated from consumers — producing `expectedMissing` coverage gaps that blocked 69–74 downstream projects.
2. **Non-C# project references (`.vbproj` and `.esproj`):**
   * `DotNetNuke.Library` references `DotNetNuke.WebUtility.vbproj` and `DotNetNuke.WebControls.vbproj`. Both correctly surfaced as `unsupportedPrerequisite` (blocking 60+ downstream C# projects), and `Dnn.ClientSide.esproj` failed without `tsx`. Supporting `.vbproj` evaluation or documenting an explicit non-C# boundary option will be needed for mixed C#/VB.NET enterprise monoliths.
3. **Roslyn analyzer SDK version alignment on local capture:**
   * `DotNetNuke.Internal.SourceGenerators` targets Roslyn `5.9.0` (requiring SDK `10.0.403`), causing `CS9057` on 7 legacy modules when built under SDK `10.0.400` (`Roslyn 5.8.0`).
