# Development plan

The initial baseline uses the 0.1 source preview and the v1.0 requirements revision dated 2026-12-22. The full requirements document stays outside version control.

## Architecture decisions

Keep WPF on .NET 10 for the Windows shell. Keep storage independent of WPF so tests can exercise real SQLite transactions without a window. MusicVault.Database currently owns both CSV parsing and persistence. Extract the streaming parser into MusicVault.Catalog when alternate formats are introduced. Add shared models and policies to MusicVault.Core when they have consumers.

Use local SQLite with WAL for the preview. Validate migrations, backup consistency and large indexes before relying on it for persistent collections. Treat all imported paths as untrusted metadata. Future filesystem changes require a separate reviewed plan, revalidation and a durable journal. Keep tests on synthetic files.

## Next pull requests

1. Add a portable data directory service and dependency injection at startup. Test a writable directory, denied access and an existing database. Surface a clear failure before starting any job.
2. Introduce schema versions, a migration from the preview table, backup and restore tests. Preserve existing rows and roll back interrupted migrations.
3. Scope catalog keys and queries to profiles. Test two profiles that use identical paths, switch profiles and reopen the database.
4. Move window state into a view model. Add dark and light resources, keyboard navigation and a DPI smoke test.

These are the remaining M1 foundations. Keep the sample import and rollback tests green on each change.

## Later milestones

| Phase | Exit evidence |
| --- | --- |
| M2 | Import previews, editions, mapping and incremental generations survive interruption |
| M3 | Scanner, jobs, cache and checksum providers pass known-answer tests |
| M4 | Matching distinguishes missing, misplaced, duplicate and extra files across roots and fills |
| M5 | Recovery, backup, undo and hard links pass fault injection on disposable fixtures |
| M6 | Archive matrix covers encrypted, nested, multipart and malformed inputs |
| M7 | Integrated UI passes accessibility, theme and task control checks |
| M8 | Generated catalogs round-trip, reports scale and scheduled CLI runs are isolated |
| M9 | Measure 5M and 20M workloads, test Windows 10 build 19045.4894 and Windows 11, review security and crash behavior |
| M10 | Verify portable and installed builds on clean machines, document release evidence and licenses |
