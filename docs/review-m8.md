# M8 guide and code review

## Catalog generator

Choose a source directory. Select **Choose parent** and review the proposed new output folder. It must have an existing parent and be outside the source, application Data, recovery storage and configured roots across profiles. Existing folders and files are refused. Pick a different folder for a new edition.

| Layout | Output for Artist/Album/Disc/track.flac |
| --- | --- |
| Album (default) | Artist/Album.csv |
| Artist | Artist.csv |
| AlbumFolder | Artist/Album/Catalog.csv |
| Collection | Collection.csv |

The first two source directory levels represent artist and album. Nested discs keep their original relative directories. Root-level files go to _Root.csv in grouped layouts. Album groups loose artist files into _Loose.csv. Reserve those names to avoid combining loose rows with a like-named group.

1. Set checksum IDs, separated by commas. The default is headerless name, bytes, CRC32 and relative directory. When importing headerless output, confirm the column mapping **NAME,BYTES,CRC32,DIR**. An unlabelled eight-digit digest is ambiguous. Enable headers or choose multiple algorithms for automatic recognition.
2. Choose encoding, delimiter and slash direction. Semicolon-separated exclusions match a file name or relative path. Empty exclusions include all ordinary file types. Application data, recovery directories and reparse points are excluded.
3. Choose **Preview hierarchy**. The preview shows counts and the first 100 output paths. A disk-backed SQLite inventory records relative paths and file identities, sizes, creation and modification times. Preview does not hash music or publish output.
4. Confirm **Generate catalogs**. The scanner uses its protected read handles and hashes selected algorithms together. Unreadable files, changed inventory, cancellation or encoding errors prevent publication. The final check compares file stamps again. It cannot detect every concurrent edit that preserves all stamps. Use a stable source during generation.
5. Add the resulting folder as a catalog root. Map CSV directories to the original source collection root, import and scan with the same checksum IDs. Run matching.

## Reports

Choose a report, scope and new output directory. Reports use the last matching snapshot, except recovery, errors and scans which read history directly. Refresh matching after a scan. Output is staged on the destination volume and published through a non-replacing directory rename. A crash can leave a **.partial** directory. Do not import that directory.

- **Files** exports destinations or physical observations with a status and text filter. Choose Missing, Mismatched, Correctable, Duplicates, RepeatedFiles or Extras as appropriate. Candidate exports enumerate ranked sources for expected destinations.
- **Artists**, **Albums** and **Catalogs** group required memberships by catalog source path. A path appearing in two required manifests counts in each. These figures can differ from the dashboard's unique destinations. Search refers to the catalog path.
- **Scans**, **Errors** and **Recovery** cover scan metrics, scan diagnostics including exclusions and recovery batch outcomes. Search matches any exported field.
- **MissingCatalogs** recreates required source CSVs. Missing means confirmed absent at destination. Unresolved narrows that set to rows without a chosen source. Search matches catalog or destination. Offline and excluded locations alone are insufficient evidence of absence. Empty outputs are optional. Multiple roots use separate Root-ID directories. Refresh older imports to record BOM presence before exporting. Fields, headers, delimiter, original paths, checksums and encoding are preserved. CSV quoting and line endings can be normalized.
- **SpreadsheetCsv** guards formula-like leading characters. **Xlsx** uses inline text cells, repeats the header on each sheet, splits after 1,048,575 data rows and adds a Manifest sheet with row counts. Cells over 32,767 characters require CSV. **ExactCsv**, generated catalogs and missing catalogs are machine-readable. Treat them as untrusted input and avoid opening them directly in spreadsheet software.

## Scheduled scans

Select a profile and open **Schedules**. Choose a root or entire profile, mode, algorithms and optional relative path for a single root. **Run scope now** executes those controls. Enter the first future start in local time as yyyy-MM-dd HH:mm. Weekly repeats use that weekday. Select the missed-start and wake policies, then create the task. Refresh to view Windows status, next and last start, result and recent log entries. Use **Tasks** for scanner history.

Windows Task Scheduler runs under the current user with ordinary privileges. The default requires a logged-in session. Logged-off mode requests S4U, which can require additional rights and does not provide network credentials. For NAS access use an interactive session with permissions and UNC paths. Wake and catch-up depend on Windows and power policy. A busy Data lock skips the invocation and records a diagnostic. Catch-up applies to missed starts, not busy sessions. Close the desktop for unattended work. No scheduled job initiates recovery.

Keep the application and runtime at stable paths. Framework-dependent builds use the running .NET installation and the desktop DLL. Self-contained deployments use the application executable. After moving the app, remove and recreate tasks. Windows task names start with MusicVault- followed by a unique ID. The arguments identify a profile and schedule without credentials. The database holds configuration, and Data/Logs holds per-invocation diagnostics that can include local paths. Remove obsolete tasks in Windows if their original application is unavailable. Database restore discards imported schedules and attempts to remove current registrations.

## CLI

Run these PowerShell examples from the repository root after a Release build. Substitute real profile names and IDs from the first commands. The headless entry uses the same application-relative Data directory and exclusive lock as WPF. Close the GUI first.

~~~powershell
$app = 'src/MusicVault.Desktop/bin/Release/net10.0-windows/MusicVault.Desktop.dll'
dotnet $app --help
dotnet $app profiles list
dotnet $app roots list --profile Main
dotnet $app catalog import --profile Main --root 1
dotnet $app scan --profile Main --root 2 --mode Incremental --algorithms CRC32,SHA256
dotnet $app fills scan --profile Main --mode IndexFills --algorithms SHA256
dotnet $app match --profile Main
dotnet $app report export --profile Main --kind Files --filter Missing --format Xlsx --out 'D:\Exports\Missing-01'
dotnet $app report export --profile Main --kind MissingCatalogs --filter Unresolved --root 1 --out 'D:\Exports\Catalogs-01'
dotnet $app jobs status --profile Main
dotnet $app recover --profile Main --plan '<pending batch GUID>' --dry-run
~~~

Scan modes are Quick, Full, Incremental, Force, SmartFills and IndexFills. A blank algorithm list uses catalog requirements for content scans. Use **--relative** with one root. Report export accepts **--search** and **--encoding**. Jobs status lists the latest 100 scans. Dry-run checks the pending plan version, catalogs and current file evidence. Execution requires approval in the desktop.

| Exit | Meaning |
| --- | --- |
| 0 | Success |
| 1 | Partial scan, unavailable input, I/O or other execution error |
| 2 | Cancelled |
| 3 | Invalid arguments or configuration |
| 4 | Lock unavailable, disabled schedule or unsafe execution request |

## Settings transfer

In **Settings**, **Back up settings** writes a versioned Settings.json containing theme, desktop layout, active profile reader options and explorer filters. It may contain folder names. Restore validates the file, requests confirmation and makes a database backup before applying the preferences in a transaction. Reopen the app to restore window placement. Use the full database backup for profiles, roots, parser mappings, scans and journals. Settings transfer excludes passwords, schedules and recovery authorizations.

## Review and validation

- Generator checks the approved inventory again before output and rechecks sources after hashing. Publication validates parent folders, uses exclusive file creation and refuses an existing destination.
- CLI dry-run revalidates pending plans. Scheduled scans share the desktop session lock. Restoring a database cannot restore permission to launch scheduled scans.
- Tests use disposable fixtures. The generator round-trip covers all four layouts, nested Unicode paths, multiple hashes, timestamps and exclusions. Missing catalogs cover shared memberships, UTF-16 BOM, quoted semicolons and original checksum case. The large writer test streams 1,048,576 records through CSV and a temporary XLSX file, then parses worksheet XML to verify boundaries and absence of formula cells.
- A separate Windows integration check registered a temporary one-time task against an isolated build with the desktop closed. The task scanned one synthetic file, logged completion with zero errors and was removed. Automated tests cover busy locks, disabled jobs, profile isolation, dry-run refusal after a file change and settings isolation.
- Still to verify on representative systems are sleep and missed starts, logged-off permissions, NAS reconnects and spreadsheet application compatibility. Large-library performance measurement belongs to M9.
