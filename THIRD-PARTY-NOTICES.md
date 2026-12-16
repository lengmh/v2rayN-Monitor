# Third-party notices

The original v2rayN Monitor code is MIT licensed. It uses these separately licensed components, without copying v2rayN or Xray implementation source:

| Component | License | Source |
|---|---|---|
| .NET / ASP.NET Core / Windows Forms / Microsoft.Data.Sqlite / System.Management | MIT | https://github.com/dotnet |
| SQLitePCLRaw | Apache-2.0, Copyright 2014–2025 SourceGear, LLC | https://github.com/ericsink/SQLitePCL.raw |
| SQLite | Public domain | https://sqlite.org/copyright.html |
| Vite (build tool) | MIT | https://github.com/vitejs/vite |
| TypeScript (build tool) | Apache-2.0 | https://github.com/microsoft/TypeScript |
| Playwright (test tool) | Apache-2.0 | https://github.com/microsoft/playwright |
| xUnit (test tool) | Apache-2.0 | https://github.com/xunit/xunit |

License texts for distributed runtime components are in `licenses/` and included in the portable archive. Package versions are specified in project files and `web/package-lock.json`. Frontend code is original vanilla TypeScript; build/test tools are not installed on end-user machines.

An optional build can include the Rust history reader. In a prepared package with this reader, `history/THIRD-PARTY-NOTICES.json` lists the locked Windows Cargo dependencies, including build tools, with their declared licenses, source links and original notice texts indexed by SHA-256. The list includes the time-zone data notice from chrono-tz. The `rustStandardLibrary` entry identifies the compiler release and source revision. It indexes the Rust standard library copyright notice, including its bundled dependencies, and the MIT and Apache-2.0 license texts from the build toolchain. Look up each digest in `textsBySha256` to read the corresponding file. The default runtime excludes the reader. The reader source and Cargo lockfile are under `rust/history/` in the rebuild archive.

The basic Monitor package does not contain a proxy core. The full package additionally bundles the separate GPL-3.0-or-later sing-box program; the extended package also bundles the separate MPL-2.0 Xray experimental program. These are independent executables, not automatically installed or started by Monitor. Each bundled component retains its upstream license, fixed source archive, patches and build provenance under `components/`. The sing-box component includes the complete GPLv3 COPYING text. Monitor's original MIT license does not replace the component licenses.

Source patches, exact upstream revisions and build instructions are maintained in `extensions/sing-box/` and `extensions/xray/`. The bundled `source/monitor-source.zip` identifies the Monitor source used for the candidate build; any build version override is recorded in `RELEASE-MANIFEST.json`. Component metadata retains its original build identity rather than claiming a new core build.
