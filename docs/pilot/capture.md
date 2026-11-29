# Pinned Orchard capture

Orchard commit `5953441c0b9ed91db83c7cd824aa13016f3c7940` built successfully from a clean Windows checkout on 29 November 2026. Both Orchard.Web and Orchard.Framework declare v4.8. Independent replay of the solution's evaluation events returned **88 distinct C# paths**, all Release/AnyCPU, .NETFramework v4.8. The separately rebuilt Orchard.Framework project evaluated itself and NHibernate.Linq.

## Reproduce

```powershell
git clone --depth 1 --revision=5953441c0b9ed91db83c7cd824aa13016f3c7940 https://github.com/OrchardCMS/Orchard.git ../orchard-capture
dotnet restore tests/GraphCli.Tests/GraphCli.Tests.csproj
$ref = Join-Path $env:USERPROFILE '.nuget/packages/microsoft.netframework.referenceassemblies.net48/1.0.3/build'
./scripts/Capture.ps1 -Corpus Orchard -Checkout ../orchard-capture -Out artifacts/orchard-baseline -ReferenceAssembliesRoot $ref
```

Use the installed 4.8 targeting pack by omitting the last parameter on machines that have it. This run used Microsoft.NETFramework.ReferenceAssemblies.net48 1.0.3. Orchard's ClickToBuild script limits vswhere discovery to VS versions below 18. This machine has VS Professional 2026, so the capture script explicitly selects its installed x64 MSBuild. It uses Orchard's pinned NuGet 6.9.1.3 executable to restore the solution from nuget.org, then invokes Rebuild with four worker slots and node reuse disabled. The selected Visual Studio components include Microsoft.Component.MSBuild and Microsoft.VisualStudio.ComponentGroup.WebToolsExtensions. The web import was available under MSBuild/Microsoft/VisualStudio/v18.0/WebApplications. The capture manifests include the complete workload selection relevant to this run.

The script writes the matching input manifests, their original checkout paths, effective invocation properties, log digests and individual build/evaluation inventories into the local output directory. The [recorded captures](capture-record.json) identify the exact measurements and files from this run. Binlogs stay local. A fresh build produces new digests.

## Observations

The machine ran Windows 11 Pro Insider Preview 10.0.26320 on an AMD Ryzen 7 5700X, 8 cores/16 logical processors, with 31.9 GiB installed RAM. Toolset was VS 18.8.12021.73 and full-framework x64 MSBuild 18.8.2.30814. All five steps exited 0. Peak memory measures the parent process working set sampled every 100 ms. MSBuild child nodes and the shared compiler are outside that measurement.

| Step | Elapsed | Parent peak | Output |
| --- | ---: | ---: | --- |
| NuGet restore, warm package cache | 4.523 s | 111.8 MiB | Restored clean checkout |
| Release solution rebuild | 50.786 s | 144.1 MiB | 3,066,821-byte binlog |
| Independent replay of solution evaluations | 1.195 s | 68.6 MiB | 88 project/framework rows |
| Release Orchard.Framework rebuild | 2.018 s | 74.9 MiB | 259,360-byte binlog |
| Independent replay of project evaluations | 0.749 s | 48.8 MiB | 2 project/framework rows |

A first clean checkout took 12.627 s to restore and 52.410 s to rebuild the solution. These figures describe capture and independent inventory inspection. Extraction, planning, reporting and maintainer judgements are measured in their own tasks.
