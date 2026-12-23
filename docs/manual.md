# MusicVault user manual

## First run

This Windows x64 preview is unsigned. Obtain the complete distribution from the repository's Windows workflow. Compare the SHA-256 digest of the ZIP or setup program with SHA256SUMS.txt from the same build. In PowerShell run `Get-FileHash -Algorithm SHA256 -LiteralPath 'path to downloaded file'`. Checksums detect accidental changes. They cannot establish the publisher's identity.

Choose one deployment.

- **Portable** — extract the entire ZIP into a new writable local folder and open MusicVault.exe. Keep the runtime files alongside it. Running from inside the ZIP will not work.
- **Setup** — select a dedicated writable local folder. The default is Programs\\MusicVault under your local user profile. Choose the optional desktop shortcut or use the Start menu. Run as your normal user. Setup does not register scheduled scans.

MusicVault creates **Data** alongside the executable. A portable copy and an installed copy have separate databases. Only one session can use each Data folder. If startup fails, close competing instances, check free space and use a local writable path without junctions or links. Preserve the existing folder before troubleshooting.

## Try the sample

1. Create and select a profile. Each profile has its own catalogs, collections and fills.
2. Open **Catalogs and roots**. Add **samples** as a catalog, then select **Import CSV tree**. Review the preview and mapping, check the entire root, and import. The demo contains 50 references and no music files.
3. Add a separate disposable collection folder. Map CSV directories to the intended collection. Inspect resulting destination paths. Never point test recovery at your real collection.
   If the CSV contains full drive paths, add the collection root **before** importing. Choose **Csv** and select that root. For `D:\Music\Artist\Album\`, selecting `D:\Music` keeps `Artist\Album`. If your library has moved to a different folder, select the new collection root and enter `D:\Music =>` under **Prefix rules**. Preview the destination before importing.

4. Add optional fills folders containing possible sources. Adjust root priority. A fills root supplies candidates and does not count toward collection completeness.

## Scan and compare

Use **Scan and jobs**. Quick indexes metadata. Full reads file contents. Incremental reuses compatible cached digests. Force recomputes them after suspected changes. For routine use start with Balanced and the catalog's algorithms. Background reduces reader priority. Maximum increases the reader limit. Manual uses the chosen reader count. Inspect errors and scope before accepting results. An interrupted scan can retain a previous index. Refresh affected roots after reconnecting drives.

Use **Archives** to list or verify containers. Archive processing requires 64-bit 7-Zip 26.06 or later in Program Files. Install it separately. Keep multipart volumes together. Listing alone cannot verify contents. Enter archive passwords in the application and save only when appropriate. Saved secrets are bound to the Windows account and may need re-entry after a move. See [archive limits](review-m6.md).

Open **Match collection → Run matching**. Compare verified, missing, ambiguous, mismatched and unverified rows. Review paths, evidence, source priority and duplicate candidates. A checksum hit alone can be insufficient. Check offline and partial coverage before treating extras as genuine. Use the explorer's filters and saved views to narrow the scope. **Select page** and all filtered rows can produce very different plans.

## Recovery and undo

Scanning and matching do not edit music or tags. Back up music independently. Review **Recovery and history** before confirming any plan. Keep the default copy for missing files. Select a CSV-directed rename or move-and-rename explicitly when correcting a matched file's location or name. Check the exact old and new paths. Review replacement backups separately. A hard link shares future changes with its source. Archive recovery always extracts a copy. Automatic copying is off by default. See [recovery policy](review-m5.md) before enabling it.

To reverse a completed action, open its history and preview undo. Revalidate files first. Preserve the hidden .MusicVault-Recovery folders in the library. After an interruption, inspect the journal and surviving files before retrying. Never replay an interrupted batch blindly. Empty folder cleanup has no undo.

## Settings, backups and upgrades

- **Settings** controls theme, density, fonts and preferences. **Check integrity** validates SQLite. **Export diagnostics** writes aggregate information to a new folder. Logs and backups may contain private paths.
- **Back up database** saves an integrity-checked snapshot under Data/DbBackups. Keep an external copy. **Restore** previews a closed snapshot and first backs up the current database. Restoring does not roll back music files. Restored plans lose execution rights, scheduled definitions and saved archive secrets are cleared, and automatic rules must be reviewed again.
- Use **Catalog generator** for CSVs and **Reports** for CSV or XLSX. Choose a new output directory outside all library roots. Prefer spreadsheet-safe CSV for viewing. See [reports and automation](review-m8.md).
- Use **Schedules** to opt into Windows Task Scheduler. Remove schedules before uninstalling or moving a copy. Restore or recreate them after relocation. Do not place passwords in task arguments.
- Close MusicVault and all jobs before upgrading. Back up the database and copy the full closed Data folder elsewhere. Run setup into the existing installation. For portable updates extract into a fresh folder and copy your closed Data folder into it before launch. Never merge two databases. Check profile paths and integrity after upgrading. Uninstall leaves Data in place. Keep that folder for reinstallation or recovery.
