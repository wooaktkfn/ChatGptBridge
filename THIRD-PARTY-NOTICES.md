# Third-party notices

ChatGptBridge includes the dependencies listed below. Original license and notice texts are retained in [docs/licenses](docs/upstream-licenses/); [the inventory](docs/upstream-licenses/INVENTORY.md) records every resolved production package version, copyright metadata, official source and archive hash.

| Component | Version | License / retained notices |
|---|---|---|
| .NET, ASP.NET Core and WindowsDesktop runtime packs | 10.0.12 | MIT; original runtime LICENSE and THIRD-PARTY-NOTICES files in docs/licenses |
| .NET SDK (build tool) | 10.0.401 | [LICENSE](docs/upstream-licenses/dotnet-sdk-10.0.401-LICENSE.txt), [ThirdPartyNotices](docs/upstream-licenses/dotnet-sdk-10.0.401-ThirdPartyNotices.txt) |
| ModelContextProtocol, Core and AspNetCore C# SDK | 2.2.0 | [Apache-2.0](docs/upstream-licenses/mcp-csharp-sdk-2.2.0-LICENSE.txt) |
| Npgsql | 10.0.0 | [PostgreSQL license](docs/upstream-licenses/npgsql-10.0.0-LICENSE.txt) |
| Microsoft.Data.Sqlite and Core | 10.0.0 | [MIT](docs/upstream-licenses/efcore-sqlite-10.0.0-LICENSE.txt) |
| SQLitePCLRaw bundle, config, core and provider | 3.0.2 | [Apache-2.0](docs/upstream-licenses/sqlitepclraw-3.0.2-LICENSE.txt) |
| SourceGear.sqlite3 native SQLite binaries | 3.50.4.2 (SQLite 3.50.4) | [SQLite public-domain statement](docs/upstream-licenses/sqlite-public-domain.html); [package README](docs/upstream-licenses/sourcegear-sqlite3-3.50.4.2-README.md) |
| Microsoft.Extensions.AI.Abstractions | 10.8.3 | [MIT](docs/upstream-licenses/dotnet-extensions-ai-10.8.3-LICENSE.txt) |
| Microsoft IdentityModel and JWT packages | 8.0.1 / 8.14.0, as resolved per application | [MIT 8.0.1](docs/upstream-licenses/identitymodel-8.0.1-LICENSE.txt), [MIT 8.14.0](docs/upstream-licenses/identitymodel-8.14.0-LICENSE.txt) |
| Other Microsoft support libraries | Exact versions in inventory | MIT; package-supplied files retained under docs/upstream-licenses/package-notices |
| NSIS installer stub, plugins and compression | 3.09 (Ubuntu 3.09-4ubuntu1) | [Upstream COPYING](docs/upstream-licenses/nsis-3.09-COPYING.txt), [distribution copyright and LZMA exception](docs/upstream-licenses/nsis-3.09-ubuntu-copyright.txt) |

The NSIS installer uses LZMA compression. Its original component notices, including the distribution's LZMA exception, are retained with the other NSIS notices. Package metadata under docs/upstream-licenses/package-metadata preserves the original declarations and repository commits.

## ChatGptBridge distribution additions

The production package versions and archive hashes are recorded in each project’s NuGet lock file. The upstream inventory above describes the source snapshots. The merged Router uses OpenIddict 7.7.1 (Apache-2.0) and Microsoft Entity Framework Core SQLite 10.0.0 (MIT). The exact .NET 10.0.15 win-x64 runtime pack notices and NSIS 3.12 distribution copying terms used for packaging are retained with the [additional license files](docs/upstream-licenses/merged-distribution/).

Caddy and OpenAI tunnel-client are optional, separately obtained tools. They are excluded from distributed payloads. See [dependencies](docs/DEPENDENCIES.ko.md).
