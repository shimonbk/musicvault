# Development plan

The initial baseline uses the 0.1 source preview and the v1.0 requirements revision dated 2026-12-22. The full requirements document stays outside version control.

M10 adds the [release build and installer](review-m10.md). See the [architecture and traceability map](architecture.md).

## Architecture decisions

Keep WPF on .NET 10 for the Windows shell. Keep storage independent of WPF so tests can exercise real SQLite transactions without a window. MusicVault.Catalog owns the streaming parser and path resolver. MusicVault.Database owns SQLite persistence. Add shared models and policies to MusicVault.Core when they have consumers.

Use local SQLite with WAL for the preview. Validate migrations, backup consistency and large indexes before relying on it for persistent collections. Treat all imported paths as untrusted metadata. Filesystem changes require a separate reviewed plan, revalidation and a durable journal. Keep tests on synthetic files.

## M1 foundation

See [review and verification](review-m1.md) for implemented behavior, safety rules and remaining validation. M2 adds [catalog previews and mapping](review-m2.md) in MusicVault.Catalog, with incremental persistence in MusicVault.Database. M3 adds the [scanner, checksum registry, cache and jobs](review-m3.md). M4 adds [read-only matching, ranked candidates and report snapshots](review-m4.md). M5 adds [planned file recovery, backup and undo](review-m5.md) in MusicVault.Recovery with a SQLite journal and WPF review dialog. M6 adds [archive readers, verification and extraction](review-m6.md) in MusicVault.Archives. M7 integrates the [dashboard, explorer, tasks and preferences](review-m7.md) in the desktop shell. M8 adds [catalog generation, exports, Task Scheduler, CLI and preference transfer](review-m8.md). M9 adds [scan presets, indexed paging, database diagnostics and reproducible benchmarks](review-m9.md).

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
