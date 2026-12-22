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
| A07 | 5M expected entries | M9 | Pending. Import/match without memory exhaustion, record metrics |
| A08 | 20M indexed entries | M9 | Pending. Stable database, paged UI, measured p95 filters and memory |
| A09 | Unchanged and modified files | M3 | [Scanner tests](../tests/MusicVault.Tests/ScannerTests.cs) cover changed files, locked files, forced rehash with preserved timestamps and partial cache hits |
| A10 | CRC-only with different size | M4 | [ChecksumOnlyWithDifferentSizeIsReviewOnly](../tests/MusicVault.Tests/MatchingTests.cs) verifies discovery and blocked source selection |
| A11 | Rename, move, both, case-only | M5 | M4 covers discrepancy previews including case-only names. Execution, verification and undo pending |
| A12 | Multiple roots and custom mapping | M2 | LongestPrefixExplicitRootsCombinedAndCollision covers mappings and duplicate prefixes. Profile isolation covered in M1 |
| A13 | Wrong destination file | M5 | M4 previews backup for a mismatch with a fill. Execution and consent handling pending |
| A14 | Multiple candidates / deliberate CRC collision | M4 | [M4](review-m4.md) covers priority, manual selection and conflicting secondary evidence using simulated CRC collisions |
| A15 | Copy/move/hard link | M5 | Pending. Correct bytes, cross-volume copy-verify-delete, same NTFS hardlink only, timestamps preserved when possible |
| A16 | Archive matrix | M6 | Pending. ZIP/ZIP64/RAR4/RAR5/7z, solid/encrypted/header-encrypted/multipart/nested fixtures; report exact unsupported variants as failures or documented gaps |
| A17 | Incorrect password/missing part/corrupt archive | M6 | Pending. Distinct statuses, no false missing/verified, secrets redacted |
| A18 | Malicious paths/archive expansion | M6 | Pending. No escape from authorized roots, enforced quotas, safe cleanup |
| A19 | NAS disconnect during scan/copy | M9 | Offline local root and explicit checkpoint restart covered. Real NAS disconnect testing pending |
| A20 | Crash at every recovery transition | M5 | Pending. Correct journal reconciliation, no silent data loss or duplicate destructive action |
| A21 | Disk full, access denied, changed source, target race | M5 | Pending. Fail closed, preserve original and report |
| A22 | Extras and empty folder cleanup | M5 | M4 identifies provisional extras. Relocation, empty folders and revalidation pending |
| A23 | CSV/XLSX export >1M rows | M8 | Pending. Streaming, sheet splitting, exact missing hierarchy and fields |
| A24 | Generator round trip | M8 | Pending. Generated hierarchical catalog reimports and verifies fixtures |
| A25 | Scheduled scan when GUI closed | M8 | Pending. Correct profile, no overlapping jobs, log, safe missed-run behavior |
| A26 | Windows 10 exact build / Windows 11 | M9 | Pending. Launch, scan, recover fixtures, themes, long paths, portable and installer upgrade |
| A27 | Database backup/restore/migration | M1 | Covered for preview migration, rollback, verified restore, undo and invalid inputs in FoundationTests. Large and interrupted restores pending |
| A28 | Accessibility / DPI / compact UI | M7 | Pending. Keyboard, focus, readable status and responsive UI at stated scaling |
| A29 | Automatic recovery | M5 | Pending. Opt-in policy only, no ambiguous/conflicting/inaccessible writes |
| A30 | Portable data and secrets | M1 | Partial. Local storage, alias rejection and session locking tested. Secrets and network audit pending |
