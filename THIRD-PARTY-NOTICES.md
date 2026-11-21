# Third-party notices

wintrail itself is MIT-licensed ([LICENSE](LICENSE)). It uses the NuGet packages below; their versions are pinned in
[Directory.Packages.props](Directory.Packages.props). Each package's full license text ships inside the package (and is
linked from its nuget.org page). When a package is added, removed or upgraded, update this file with it.

## Shipped with the programs

| Package | Version | License | Used by |
|---|---|---|---|
| FSharp.Core | 10.0.115 | MIT | all F# projects (Schema, Render, Export, Mcp) |
| FSharp.SystemTextJson | 1.3.13 | MIT | Wintrail.Schema (JSON of events, snapshots, element tables) |
| ModelContextProtocol (with ModelContextProtocol.Core) | 2.4.0 | Apache-2.0 | Wintrail.Mcp (`wintrail-mcp`) |
| Microsoft.Extensions.Logging.Console (and the Microsoft.Extensions.* packages it and ModelContextProtocol pull in) | 10.0.0 | MIT | Wintrail.Mcp |
| Interop.UIAutomationClient | 10.19041.0 | MIT (© 2019 Roman / Roemer, github.com/Roemer/UIAutomation-Interop) | Wintrail.Collector (UI Automation COM interop) |
| Microsoft.Data.Sqlite (with Microsoft.Data.Sqlite.Core) | 10.0.14 | MIT | Wintrail.Store |
| SQLitePCLRaw.bundle_e_sqlite3, SQLitePCLRaw.core, SQLitePCLRaw.provider.e_sqlite3, SQLitePCLRaw.lib.e_sqlite3 (pulled in by Microsoft.Data.Sqlite) | 2.1.13 | Apache-2.0 | Wintrail.Store |
| SQLite (the native `e_sqlite3` library inside SQLitePCLRaw.lib.e_sqlite3) | — | public domain | Wintrail.Store |
| System.Security.Cryptography.ProtectedData | 10.0.14 | MIT | Wintrail.Store (DPAPI protection of the data key) |

## Build time only (not shipped)

| Package | Version | License | Purpose |
|---|---|---|---|
| Microsoft.Windows.CsWin32 | 0.3.371 | MIT | source generator for Win32 P/Invoke declarations (the generated code is part of wintrail) |
| Microsoft.CodeAnalysis.BannedApiAnalyzers | 4.14.0 | MIT | analyzer enforcing `BannedSymbols.txt` |

## Tests only (not shipped)

| Package | Version | License |
|---|---|---|
| Microsoft.NET.Test.Sdk | 17.14.1 | MIT |
| xunit | 2.9.3 | Apache-2.0 |
| xunit.runner.visualstudio | 3.1.5 | Apache-2.0 |
| JsonSchema.Net (with Json.More.Net 2.1.1 and JsonPointer.Net 5.3.1) | 7.4.0 | MIT |

Later releases of the json-everything packages (e.g. Json.More.Net 3.x, JsonPointer.Net 7.x) are published under a
different license (an "OSMF EULA" file instead of MIT); check the license before upgrading JsonSchema.Net.

## Apache-2.0 notices

ModelContextProtocol, SQLitePCLRaw, xunit and xunit.runner.visualstudio are licensed under the Apache License,
Version 2.0 (https://www.apache.org/licenses/LICENSE-2.0). They are redistributed unmodified; none of the shipped
Apache-2.0 packages contains a NOTICE file that would have to be reproduced here.
