# M4 collection matching and code review

## Run a comparison

1. Add a catalog and at least one collection root to the same profile. Refresh the CSV import after changing storage roots. Confirm algorithm mappings and review the proposed destinations.
2. In **Scan and jobs**, run Full or Incremental on the collection and index any fills roots. A Quick scan can establish presence and size but cannot verify bytes. Use IndexFills when looking for checksum-only candidates across different sizes.
3. Open **Match collection**. The defaults are ChecksumSize and All. Select **Run matching**. Use **Scan coverage** to inspect the jobs and dates used. A report is a snapshot of indexed evidence. Rescan after external changes.
4. Use the status filter and search by destination, artist, album, filename or CSV. **Comparison** shows expected and observed sizes and digests. **Catalog rows** lists memberships. **Editions** shows independent exact-destination checks for each source, including inactive alternatives.
5. Inspect **Ranked sources**. **Use for preview** records a manual choice in this report. It cannot alter files, approve a recovery, clear an ambiguity or override the size and full digest checks. Rerunning matching replaces this profile's prior report and choices. Cancellation rolls back the replacement.

## How to interpret results

**Completeness** is verified destinations divided by unique mapped destinations in required and selected editions. Each mapped conflict stays in the denominator. Unmapped rows are listed separately. The raw row count includes inactive editions and repeated memberships. Per-CSV scores count rows and can differ from the profile score. Counts overlap and must not be added together.

- **Verified** requires the exact destination spelling, byte count and configured digest policy. All requires every provided algorithm. Strongest chooses the highest-ranked reference algorithm using the explicit ordering in [MatchPolicy](../src/MusicVault.Matching/MatchPolicy.cs). Selected takes a comma-separated list such as CRC32,SHA256. A mismatch outside the selected policy stays visible. Proposals require all provided digests.
- **Missing** filters every confirmed absence at a required location, including a file identified elsewhere. A wrong destination file keeps its size or checksum mismatch, even when a replacement exists. Offline, failed, excluded and unscanned scopes cannot establish absence.
- **Correctable** identifies a collection candidate that matches size and digests despite a path discrepancy. A stricter filename rule never hides these corrections. Case-only differences remain visible. A source required at another destination is retained in the preview.
- **Fills** indicates compatible indexed fills. **Recoverable** requires an unresolved destination with a compatible fill and no blocking conflict. **Unresolved** means there is no verified destination or safe default preview. A manual choice on an ambiguous result does not change the count.
- **Duplicates** lists destinations with multiple compatible candidates. **RepeatedFiles** lists collection paths that share size and at least one digest. Repeated signatures are evidence for review. Differing secondary hashes or weak-only candidates without enough independent evidence block automatic ranking decisions.
- **Extras** are provisionally unreferenced collection paths. Review catalog coverage, unavailable CSVs, ambiguous algorithms and scan dates before interpreting this list. An extra need not be unwanted.

## Discovery modes

| Mode | Candidate requirements |
| --- | --- |
| Checksum | Required digest equality, even with a different size |
| ChecksumName | Digest and filename |
| ChecksumSize | Digest and size |
| Strict | Digest, size and filename |
| MultiChecksum | All required digests with at least two algorithms |
| StrictMultiChecksum | Multiple required digests, size and filename |

Case sensitivity and extension options apply to discovery. Destination verification never ignores extensions or silently changes path spelling. A different-size digest hit is review-only. The ranked list favors compatible size and content, exact path and filename, then configured root priority. Ordinal path and file ID stabilize the display. A tie-break does not resolve a weak-hash collision.

## Review against 7b95191

| Finding | Change and test evidence |
| --- | --- |
| The latest whole-root generation could hide a newer file-level rehash. An initial failed scan might have no published generation. | Merge scoped observations in job order and treat failures or absent coverage separately. ScopedRehashReplacesStaleEvidenceButNotWholeRootCoverage and FailedFirstScanAndMetadataOnlyRemainInconclusive cover these cases. |
| Grouping by raw digest strings could misclassify complementary columns as conflicts. | Merge compatible checksums for identical size and destination, retain memberships and flag conflicting values. ComplementaryMembershipsRequireAllKnownDigests exercises the all-hash policy. |
| Using a single status could hide a destination mismatch behind a collision. | Store independent absence, mismatch, ambiguity, recovery and duplicate flags. UnknownAlgorithmCannotPassAndMismatchMustKeepSeparateEvidence verifies overlapping counts. |
| Weak checksums can match candidates of different content. | Keep size mismatch review-only and reject silent priority choices. The collision test injects identical CRC metadata into two synthetic files with different SHA-256 evidence. |
| Materializing all candidate pairs multiplies repeated content. | Index digest lookups, stream candidates and retain only the bounded ranked page. The 105-source test verifies deterministic pagination. |
| A prior report could outlive its input. | Schema 4 invalidates reports on root, scan or manifest changes. A single transaction publishes the new profile report. Backup and restore tests cover prior schemas and M4 evidence. |

The [matching tests](../tests/MusicVault.Tests/MatchingTests.cs) include a WPF comparison run, exclusive lock and metadata checks on a disposable track, cancellation, profile isolation and backup restoration. The matching engine reads the database and checks root availability and identity. It does not open tracks or write collection files. A cached digest remains an observation from the originating scan.

Archive candidates require the archive index in M6. Writing corrections, journaled recovery and undo remain in M5. Large-scale timing, network interruptions and Windows 10 compatibility still need dedicated validation. Matching uses SQLite temporary space and one transaction per profile. Cancel before changing the scope. An interrupted or failed job may require a complete root rescan before absence can be established.
