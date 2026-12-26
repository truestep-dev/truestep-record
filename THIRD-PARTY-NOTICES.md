# Third-party notices

truestep-record itself is MIT-licensed ([LICENSE](LICENSE)). It uses the NuGet packages below; the direct ones are pinned in
[Directory.Packages.props](Directory.Packages.props), the others are what those pull in (versions as restored). Each
package's full license text ships inside the package (and is linked from its nuget.org page). The browser extension
uses npm packages at build and test time only (see [below](#browser-extension-npm)). When a package is added, removed
or upgraded, update this file with it.

## Shipped with the programs

| Package | Version | License | Used by |
|---|---|---|---|
| FSharp.Core | 10.0.115 | MIT | all F# projects (Schema, Render, Export, Mcp) |
| FSharp.SystemTextJson | 1.3.13 | MIT | Truestep.Record.Schema (JSON of events, snapshots, element tables) |
| ModelContextProtocol (with ModelContextProtocol.Core) | 2.4.0 | Apache-2.0 | Truestep.Record.Mcp (`truestep-record-mcp`) |
| Microsoft.Extensions.Logging.Console (and the Microsoft.Extensions.* packages it and ModelContextProtocol pull in: Logging, Logging.Abstractions, Logging.Configuration, Configuration, Configuration.Abstractions, Configuration.Binder, DependencyInjection, DependencyInjection.Abstractions, Options, Options.ConfigurationExtensions, Primitives, Caching.Abstractions, Diagnostics.Abstractions, FileProviders.Abstractions, Hosting.Abstractions) | 10.0.0 / 10.0.14 | MIT | Truestep.Record.Mcp |
| Microsoft.Extensions.AI.Abstractions (pulled in by ModelContextProtocol.Core) | 10.11.0 | MIT | Truestep.Record.Mcp |
| Interop.UIAutomationClient | 10.19041.0 | MIT (© 2019 Roman / Roemer, github.com/Roemer/UIAutomation-Interop) | Truestep.Record.Collector (UI Automation COM interop) |
| Microsoft.Data.Sqlite (with Microsoft.Data.Sqlite.Core) | 10.0.14 | MIT | Truestep.Record.Store |
| SQLitePCLRaw.bundle_e_sqlite3, SQLitePCLRaw.core, SQLitePCLRaw.provider.e_sqlite3, SQLitePCLRaw.lib.e_sqlite3 (pulled in by Microsoft.Data.Sqlite) | 2.1.13 | Apache-2.0 | Truestep.Record.Store |
| SQLite (the native `e_sqlite3` library inside SQLitePCLRaw.lib.e_sqlite3) | — | public domain | Truestep.Record.Store |
| System.Security.Cryptography.ProtectedData | 10.0.14 | MIT | Truestep.Record.Store (DPAPI protection of the data key) |

## Build time only (not shipped)

| Package | Version | License | Purpose |
|---|---|---|---|
| Microsoft.Windows.CsWin32 | 0.3.371 | MIT | source generator for Win32 P/Invoke declarations (the generated code is part of truestep-record) |
| Microsoft.Windows.SDK.Win32Metadata, Microsoft.Windows.WDK.Win32Metadata, Microsoft.Windows.SDK.Win32Docs (pulled in by CsWin32) | 71.0.45-preview, 0.13.25-experimental, 0.1.42-alpha | MIT | metadata the generator reads |
| Microsoft.CodeAnalysis.BannedApiAnalyzers | 4.14.0 | MIT | analyzer enforcing `BannedSymbols.txt` |

## Tests only (not shipped)

| Package | Version | License |
|---|---|---|
| Microsoft.NET.Test.Sdk (with Microsoft.CodeCoverage, Microsoft.TestPlatform.ObjectModel, Microsoft.TestPlatform.TestHost 17.14.1 and Newtonsoft.Json 13.0.3) | 17.14.1 | MIT |
| xunit (with xunit.core, xunit.assert, xunit.extensibility.core, xunit.extensibility.execution 2.9.3, xunit.abstractions 2.0.3, xunit.analyzers 1.18.0) | 2.9.3 | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 |
| JsonSchema.Net (with Json.More.Net 2.1.1, JsonPointer.Net 5.3.1 and Humanizer.Core 2.14.1) | 7.4.0 | MIT |

Later releases of the json-everything packages (e.g. Json.More.Net 3.x, JsonPointer.Net 7.x) are published under a
different license (an "OSMF EULA" file instead of MIT); check the license before upgrading JsonSchema.Net.

## Apache-2.0 notices

ModelContextProtocol, SQLitePCLRaw, xunit and xunit.runner.visualstudio are licensed under the Apache License,
Version 2.0 (https://www.apache.org/licenses/LICENSE-2.0). They are redistributed unmodified; none of the shipped
Apache-2.0 packages contains a NOTICE file that would have to be reproduced here.

## Browser extension (npm)

The extension (`browser-extension/`) has **no runtime dependencies**: `package.json` lists only `devDependencies`, and
the bundle in `dist/` contains only truestep-record's own code (esbuild bundles `src/`; `legalComments: 'none'`). The packages
below, pinned in `browser-extension/package-lock.json`, are used to build, type-check and test it and are not shipped.

| Package | Version | License | Purpose |
|---|---|---|---|
| typescript | 5.9.3 | Apache-2.0 | type checking |
| esbuild | 0.25.10 | MIT | bundling |
| jsdom (and its dependencies: MIT, ISC, BSD-2-Clause, BSD-3-Clause, Apache-2.0, MIT-0) | 26.1.0 | MIT | DOM for tests |
| @types/chrome, @types/jsdom, @types/node | 0.1.24, 21.1.7, 24.7.0 | MIT | type declarations |
