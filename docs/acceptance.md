# Acceptance tracker

The milestone column identifies the main verification phase. See [M2 test cases](../tests/MusicVault.Tests/MilestoneTwoTests.cs) and [review notes](review-m2.md). M1 evidence is in [FoundationTests](../tests/MusicVault.Tests/FoundationTests.cs). Import test names refer to [CatalogStoreTests](../tests/MusicVault.Tests/CatalogStoreTests.cs) against [CatalogStore](../src/MusicVault.Database/CatalogStore.cs).

| ID | Scenario | Phase | Evidence or remaining gap |
| --- | --- | --- | --- |
| A01 | Import actual demo CSV | M2 | Covered by A01_DemoImportsAsReferenceMetadata |
| A02 | Mixed Artist/Album CSV hierarchy | M2 | HierarchyMembershipAndDuplicateCounts covers root files, nested sources and membership counts |
| A03 | Quoted fields, Unicode, alternate delimiters/encodings | M2 | ReorderedHeadersAndRawQuotedValues covers delimiters, UTF-8, UTF-16 LE/BE and Windows-1252/1255 |
| A04 | Incremental add/change/move/delete/offline/cancel | M2 | SkipForceMoveMissingAndOffline and InvalidRowsAreDiagnosedAndCancellationIsAtomic cover local fixtures. NAS testing pending |
| A05 | Alternative/all-required conflicting editions | M2 | RequiredConflictsAndAlternativeSelection covers required scope and conflicts. M4 checks per-edition observations and selected-edition totals |
| A06 | All hash algorithms and detection | M3 | [M3](review-m3.md) covers all 31 default providers, variable BLAKE2 examples, ambiguous fields, overrides and cache keys. More large-file and external interoperability testing remains |
| A07 | 5M expected entries | M9 | [M9 scale run](review-m9.md) records production import and matching on 5M generated catalog entries |
| A08 | 20M indexed entries | M9 | [M9 index](review-m9.md) combines 5M physical records and 15M listed archive entries. Measured paging covers indexed views |
| A09 | Unchanged and modified files | M3 | [Scanner tests](../tests/MusicVault.Tests/ScannerTests.cs) cover changed files, locked files, forced rehash with preserved timestamps and partial cache hits |
| A10 | CRC-only with different size | M4 | [ChecksumOnlyWithDifferentSizeIsReviewOnly](../tests/MusicVault.Tests/MatchingTests.cs) verifies discovery and blocked source selection |
| A11 | Rename, move, both, case-only | M5 | RecoveryPreservesBytesMetadataAndUndoes and RecoverySwapsTwoNamesAndRestoresBoth cover execution and undo |
| A12 | Multiple roots and custom mapping | M2 | LongestPrefixExplicitRootsCombinedAndCollision covers mappings and duplicate prefixes. Profile isolation covered in M1 |
| A13 | Wrong destination file | M5 | RecoveryRequiresReplacementConsentAndRefusesStaleUndo and RecoveryBackupRestoreUndoAndScanExclusion |
| A14 | Multiple candidates / deliberate CRC collision | M4 | [M4](review-m4.md) covers priority, manual selection and conflicting secondary evidence using simulated CRC collisions |
| A15 | Copy/move/hard link | M5 | NTFS link, timestamp and forced copy-first tests pass. Physical cross-volume run remains open |
| A16 | Archive matrix | M6 | [Archive matrix](review-m6.md) covers generated ZIP, ZIP64, 7z and pinned RAR fixtures. See listed gaps |
| A17 | Incorrect password/missing part/corrupt archive | M6 | ArchiveEncryption, ArchiveMatrixUpstream, ArchiveMissingLastSplitVolume and ArchiveChangedAfterPreviewIsNeverPublished cover distinct states |
| A18 | Malicious paths/archive expansion | M6 | ArchiveLimitsAndTraversal, ArchiveExpansionCancellationAndCleanup and ArchiveRejectsDevicePathsStreamsAndLinks cover refusal and cleanup |
| A19 | NAS disconnect during scan/copy | M9 | Root disappearance during scan and three recovery I/O failures covered. Physical NAS disconnect still open |
| A20 | Crash at every recovery transition | M5 | [M9 restart suite](review-m9.md) exits at 20 journal points and reconciles twice. Physical power loss still open |
| A21 | Disk full, access denied, changed source, target race | M5 | Injected database publication failure retains the old scan. Locked and changed files, space guard and target race covered. Physical disk exhaustion still open |
| A22 | Extras and empty folder cleanup | M5 | RecoveryQuarantineAndFolderCleanupNeverRemoveNewContents and quick-scan refusal |
| A23 | CSV/XLSX export >1M rows | M8 | [M8 review](review-m8.md) covers 1,048,576-record writer tests, XML row counts, CSV hierarchy and field fidelity |
| A24 | Generator round trip | M8 | [M8 round trip](review-m8.md) verifies four layouts, two checksums, nesting, exclusions, metadata and cancellation |
| A25 | Scheduled scan when GUI closed | M8 | [M8 schedule checks](review-m8.md) include a closed-GUI Windows trigger, profile isolation and lock refusal. Sleep, missed starts, NAS and logged-off runs need manual verification |
| A26 | Windows 10 exact build / Windows 11 | M9 | Windows 11 build 26300.9911 portable startup, lock, themes, scan, long paths and recovery fixtures. [M10](review-m10.md) adds packaged launch and upgrade checks. Exact Windows 10 and a clean SDK-free machine still open |
| A27 | Database backup/restore/migration | M1 | Covered for preview migration, rollback, verified restore, undo and invalid inputs in FoundationTests. Large and interrupted restores pending |
| A28 | Accessibility / DPI / compact UI | M7 | [M7 review](review-m7.md) covers WPF controls, theme contrast, window bounds and scaled renders. Manual screen reader, keyboard and mixed-monitor checks remain open |
| A29 | Automatic recovery | M5 | RecoveryAutoRequiresExplicitScopeAndStrongUniqueEvidence and weak digest refusal |
| A30 | Portable data and secrets | M1 | [M9 code review](review-m9.md) covers portable locking, path protection, DPAPI, settings and aggregate diagnostics. Independent traffic inspection still open |
