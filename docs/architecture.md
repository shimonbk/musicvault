# Architecture and data lifecycle

MusicVault runs as a local Windows desktop process. The same WPF executable handles CLI commands and scheduled tasks. App.xaml.cs chooses a mode at startup. PortableData checks for writable local storage, rejects linked components and acquires an exclusive session lock. No runtime service or server is required. Archive decoding uses a separately installed 7-Zip process. SQLite and the application runtime ship with each build.

## Requirements and verification map

Paths below start in src/MusicVault.* or tests/MusicVault.Tests. [Acceptance](acceptance.md) tracks all 30 scenarios individually, including unsettled hardware and compatibility checks.

| Area | Implementation | Test or evidence | Gaps to check |
|---|---|---|---|
| Profiles, catalogs, editions and mappings | Database/Vault.cs, CatalogStore.cs, CatalogQueries.cs, Catalog and Desktop/ImportWizard.xaml.cs | FoundationTests, CatalogStoreTests, MilestoneTwoTests, A01–A05, A12 | Live network changes |
| File preservation, hashing, incremental and forced scans | Scanner/ScanFiles.cs, ScanBudget.cs, Database/ScanService.cs | ScannerTests, ScaleTests, A06, A09, A19 | Very large real files and physical NAS |
| Comparison and ranking | Matching, Database/MatchService.cs, MatchQueries.cs, Workspace.cs | MatchingTests, WorkspaceTests, A10, A14 | High candidate fan-out |
| Approved recovery operations and undo | Recovery, Database/RecoveryPlan.cs, RecoveryJournal.cs, RecoveryCleanup.cs | MatchingTests partial classes, Benchmarks/Faults.cs, A11, A13, A15, A20–A22, A29 | Physical power loss, disk exhaustion and cross-volume trials |
| Archive safety and credentials | Archives/ArchiveReader.cs, SevenZip.cs, Database/ArchiveStore.cs | A16–A18, A30 and review-m6.md | See format matrix |
| Dashboard, filters and accessibility | Desktop/MainWindow.xaml, MatchWindow.xaml, English.xaml, Database/Workspace.cs | FoundationTests, WorkspaceTests, A28 | Mixed displays and assistive devices |
| Reports, generator and schedules | Database/Generation.cs, Reports.cs, Desktop/Schedule.cs, Headless.cs | MilestoneEightTests, A23–A25 | Wake, logged-off and network cases |
| Backup, restore, diagnostics | Database/Vault.cs, Restore.cs, Health.cs | FoundationTests, ScaleTests, A27, A30 | Very large restores |
| Performance and deployment | Benchmarks, benchmark.ps1, package.ps1, installer/MusicVault.iss | A07, A08, A26, tests/Test-Portable.ps1 and tests/Test-Package.ps1 | Exact Windows 10 and clean SDK-free systems |

## SQLite migrations

Data/musicvault.db uses WAL, enabled foreign keys and SQLite user_version. Settings are stored in the database. Keep the database, sidecars and recovery state together. Use the application's online backup while it is running. Copy an entire Data folder only when closed.

| Version | Owner | Main state |
|---|---|---|
| 1 | Vault.Migrate | profiles, roots, preferences and the original catalog |
| 2 | CatalogSchema | manifests, entries, catalog rules, edition selection and destination mapping |
| 3 | ScanSchema | scan jobs, active scan heads, file metadata, digest cache and errors |
| 4 | MatchSchema | match runs, files, destination results and choices |
| 5 | RecoveryPlan | report version tokens, recovery rules, batches and journal |
| 6 | ArchiveStore | archive sets, member rows, hashes and protected settings |
| 7 | Workspace | per-profile and global UI preferences, schedules and versioned summary cache |

Vault.cs upgrades recognized legacy schemas in sequence, making a backup before upgrading a populated earlier database. A newer schema is refused. Restore.cs stages a standalone copy, validates schema, integrity and foreign keys, migrates supported versions and strips sensitive or executable state. A pre-restore snapshot provides a return path. M10 keeps version 7. Setup never opens, migrates or deletes the database. Migration happens on application startup.

## Work and safety boundaries

CSV records stream into a transactional catalog generation. Scans enumerate lazily, use bounded worker queues and batch writes. Failed publication retains the last complete scan. Matching reads indexed evidence and publishes a versioned result. Simple views use indexed pages. Complex views materialize a temporary ordered selection. The dashboard reuses versioned totals.

A separate recovery plan captures user-approved scope and observed identities. Execution rechecks evidence, stages changes, verifies bytes and records durable transitions. Undo depends on both the journal and original files in recovery storage. Database restore cannot undo filesystem changes. [M5](review-m5.md) documents restrictions. [M9](review-m9.md) records performance and crash experiments.
