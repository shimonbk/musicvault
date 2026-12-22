# MusicVault

MusicVault is an offline Windows desktop project for auditing file collections against reference catalogs. This development preview imports CSV metadata into SQLite and displays paged results. Content verification, collection scanning and recovery are still planned.

## Build and run

Use Windows x64, PowerShell and the .NET 10 SDK. Run these commands from the repository root. The first restore needs NuGet access.

~~~powershell
.\build.ps1
.\build.ps1 -Run
~~~

The first command restores locked dependencies, builds Release and runs the integration tests. The second repeats those checks and launches the WPF preview. You can also open MusicVault.sln in a .NET 10 capable IDE.

Choose **Browse**, select the repository’s **samples** folder and click **Import CSV tree**. Expect 50 rows. The input is headerless CSV with filename, byte length, eight hexadecimal characters and relative directory. The sample contains reference metadata only.

## Development boundaries

- Use disposable fixtures. The preview writes its database to Data/musicvault.db beside the executable. Cleaning build outputs can remove that database.
- Each CSV replaces its own previous rows in one transaction. Earlier files can remain committed if a later file fails. Removing a CSV leaves its old rows in the database.
- The preview has one shared catalog. It lacks profile isolation, migrations, automatic format detection and destination validation.
- Windows 10 compatibility, large collections, installer behavior and performance remain untested.

See the [development plan](docs/development.md) and [acceptance tracker](docs/acceptance.md).
