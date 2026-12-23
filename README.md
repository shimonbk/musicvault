# MusicVault

MusicVault is an offline Windows desktop application for auditing collections against reference catalogs. The M10 preview imports CSV catalogs and compares collection and fills indexes against required destinations. It shows verified content, discrepancies, possible replacements, duplicates and extras. Recovery starts with a preview. Confirming a plan can change files on disk.

## Run the Windows x64 preview

Open the latest successful [Windows build on main](https://github.com/shimonbk/musicvault/actions/workflows/windows.yml) and download the MusicVault-win-x64 artifact. Extract the outer bundle and compare the files to SHA256SUMS.txt. Choose the per-user setup program or extract the full portable ZIP into a new local writable folder and run **MusicVault.exe**. Both include the .NET runtime. This preview is unsigned. Archive features require a separate 64-bit 7-Zip installation.

Start with the [user manual](docs/manual.md). See [release notes](docs/release-notes.md), [architecture and migration history](docs/architecture.md), [build and test evidence](docs/review-m10.md) and [remaining checks](docs/acceptance.md).

## Run the development build

Use a writable local folder on Windows x64 with PowerShell and the .NET 10.0.405 SDK. Archive processing and the archive tests require the [64-bit 7-Zip distribution](https://www.7-zip.org/download.html) version 26.06 or newer in Program Files. From the repository root run the following commands. The first restore requires NuGet access.

~~~powershell
.\build.ps1
.\build.ps1 -Run
~~~

The first command restores locked dependencies, builds Release and runs the tests. The second repeats the checks and starts WPF. You can also open MusicVault.sln in a .NET 10 capable IDE.

1. Enter a profile name in the sidebar and choose **Create**.
2. Open **Catalogs and roots**, choose **+ Catalog**, select the repository's **samples** folder, then select **Import CSV tree**. Review the first 20 rows, select **Check entire root**, then **Import root**. Expect 50 reference rows. See the [M2 import guide](docs/review-m2.md) for column mappings, path rules and alternatives.
3. Add collection or fills folders to save their paths. **Make first** raises the selected folder's priority within its type. Only catalog roots can be imported.
4. Select another profile to switch. **Duplicate** copies configured roots into a new named profile with an empty catalog. Removing a root or deleting a profile removes its database records only.

5. Choose **Scan and jobs**. Start with **Quick** for metadata or **Incremental** for catalog-selected checksums. See the [scanner guide and M3 review](docs/review-m3.md) for scopes, cache behavior, permissions and restart options.

6. For archive sources, open **Archives**, select a collection or fills root and choose **Verify contents**. See the [archive guide and M6 matrix](docs/review-m6.md) for password handling, staging limits and optional test fixtures.

7. Choose **Match collection** and **Run matching**. Review the profile totals, scan coverage and ranked sources. See the [M4 matching guide and review](docs/review-m4.md) for policies and filters.

8. Open **Recovery and history** from the matching report. Preview selected files or all matching rows, review the source, destination and backup paths, then confirm. Read the [recovery guide and M5 review](docs/review-m5.md) before using it.

## Dashboard and explorer

The dashboard shows the active profile’s last report and recent scans. Choose a count to review its rows. Open **Explorer** to resume your last view. Use **Advanced and saved filters** to narrow the results. Click a column header to sort and Shift-click another to add a sort key.

**Select page** selects up to 150 rows. **Recovery and history** shows separate counts for the selection and all matching rows. Review which scope you are previewing before approving any operation. See the [M7 guide and review](docs/review-m7.md) for shortcuts, display options and validation.

## Catalogs, reports and automation

Use **Catalog generator** to preview new CSV catalogs. **Reports** exports spreadsheet-safe CSV, exact CSV, XLSX or missing catalogs. Choose a **new output folder** outside library roots. Use **Schedules** for manual and unattended scans. **Settings** has a separate export for display, reader and explorer preferences.

See the [M8 user guide, CLI and review](docs/review-m8.md) for examples, scheduling permissions, output formats and known limits.

## Performance and diagnostics

Under **Scan and jobs**, Balanced adjusts concurrent readers during a scan. Background lowers reader priority. Maximum uses the device limit and Manual uses the selected reader count. The CLI accepts `--performance Background` or `--readers 2` on scan commands. An explicit reader count selects Manual.

Use **Settings → Check integrity** to check SQLite and see database, backup and temporary storage usage. **Export diagnostics** runs the same checks and writes aggregate counts and versions into a new folder outside the library. Large checks can take time.

Run `.\benchmark.ps1` for a disposable smoke test or `.\benchmark.ps1 -Scale` for 5 million references and 20 million index rows. Allow at least 40 GiB free for the full run. See the [M9 measurements and review](docs/review-m9.md) for the workload, verification steps and limits.

## Backup and restore

Open **Settings** to access the backup and restore controls.

**Back up database** saves a dated, integrity-checked SQLite snapshot in Data/DbBackups beside the executable. It includes all profiles, paths, imported records, theme preferences, scan history, file digests and the latest matching report. Store a copy of the finished .db file outside the build directory before cleaning or replacing it. Treat backups as private. They contain paths and catalog data in plaintext.

**Restore database** opens a file picker. Choose a trusted, standalone MusicVault .db backup. Review the profile and row counts. Confirming replaces the entire live database. The app saves a verified snapshot of the previous state first and reports its path. To undo, select that snapshot using **Restore database**. Cancelling leaves the live database alone. Allow free space for the staged copy, safety backup and database journal.

Restore requires a functioning MusicVault session. If the original database prevents startup, preserve its entire Data folder and use a fresh application directory to restore a known good snapshot. Backups contain no music or source CSV files. They include archive paths, content hashes and Windows-protected password blobs. Restore removes current Windows scan tasks and clears imported schedules, saved archive passwords, custom archive settings and the in-memory password cache. Re-enter credentials as needed.

## Safety and scope

Scanning and matching leave music bytes and tags unchanged. Recovery defaults to copy. Correctly placed verified files are protected. CSV-directed name and location changes require approval. Automatic copying is off by default. If enabled it runs after manual matching for missing destinations only.

Preserve the .MusicVault-Recovery folders inside your roots. They hold originals and undo material. Database backups contain the recovery history but no audio. Restoring the database disables automatic recovery and archives old execution permissions.

Use disposable fixtures in development. A failed refresh rolls back the entire selected catalog root. Missing CSVs keep their rows until explicitly forgotten. Build cleanup can erase the portable Data folder.

See the [M2 review and test evidence](docs/review-m2.md), [development plan](docs/development.md) and [acceptance tracker](docs/acceptance.md).
