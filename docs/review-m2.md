# M2 catalog guide and review

## Import a root

1. Add a catalog folder to the active profile. Add collection folders if you want to preview absolute destinations. No music files are opened by the importer.
2. Select the catalog root and choose **Import CSV tree**. Choose a file on the left. The preview reads up to 20 data records. Scroll horizontally for original fields and proposed paths.
3. Review delimiter, header, encoding and column order. For a headerless custom layout, enter a comma-separated role for every field, even when the file uses another delimiter. For example, use `DIR,NAME,BYTES,MD5,SHA256,-`. A dash ignores the extra field while preserving its value. Choose **Preview and apply settings**. The wizard keeps edits in memory until import.
4. Choose the scope. A CSV override wins over the nearest configured folder, then the profile default, then automatic detection. Each scope stores a complete set of options. Use **Inherit settings** to remove the chosen override. Changing a profile default marks other catalog roots for refresh.
5. Use **Check entire root** for a non-publishing validation pass. It reports conflicts and shows up to ten example paths. Fix errors, then select **Import root**. Force reimport bypasses unchanged-source skipping. Cancelling or encountering a malformed row rolls back the entire root refresh.
6. Browse folders and source catalogs in the tree. Arrows page through 100 source catalogs at a time. Selecting a folder includes descendants across pages. **All** resets the filter. The grid uses 250-row keyset pages. Profile counts cover all catalog roots.

## Formats and confidence

Comma, semicolon, pipe and tab are supported. Automatic encoding uses UTF-8 or the UTF-8/UTF-16 byte-order mark. Select UTF-16 manually for a BOM-less file or choose Windows-1252 or Windows-1255. Invalid input requires a corrected configuration or file. The parser retains decoded fields, header labels, format and source-relative path. It does not retain byte-for-byte CSV quoting.

The bundled sample has a confirmed CRC32 mapping tied to its SHA-256 fingerprint. Generic hex remains ambiguous, including eight-digit values. Explicit header labels, tagged values such as `CRC32C:12345678` and named column overrides supply algorithm evidence. Digest parsing supports hex and TTH Base32. No audio checksum is computed. A repeated signature is a metadata observation, never proof of identical content.

## Destinations and editions

- **Csv** uses the CSV directory field. **Parent** uses the containing catalog folders. **Album** adds the CSV filename stem to those folders. **Combined** joins the parent and CSV directory, eliding overlapping path components. **Suggest** uses the CSV directory when supplied and otherwise suggests the parent. Suggestions require review.
- Configure one prefix substitution per line. For example, `Artist => Archive\Artist` preserves the rest of the relative path. Use `Artist\Live => 3|Concerts` to direct that longer prefix to the collection root labeled 3. With multiple collection roots, choose a target or provide a matching root rule. Unmapped rows remain visible.
- Normalization and ordinal case comparison affect lookup keys. Stored field spellings stay intact. Conflicting reference signatures and spelling collisions require review. A full drive directory such as `D:\Music\Artist\Album\` is accepted under the chosen collection root. Select `D:\Music` to keep `Artist\Album`. To rebase a catalog from a different drive, enter `D:\Music =>` as a prefix rule and select the new root. A drive prefix rule runs before layout and is never chained with a second substitution. Drive-relative paths, UNC input, device paths, invalid components and traversal are rejected. Future file operations must revalidate filesystem containment and reparse points at execution time.
- Default catalogs are all required. Give alternative catalogs the same group name and choose exactly one **Selected edition** per profile group. Mark the rest **Inactive alternative**. Only the selected edition contributes required paths. The raw count retains every membership. Missing source catalogs retain reference records until explicitly forgotten. Physical completeness per edition depends on future scanning and matching.

## Code review against d2aef59

| Finding | Resolution and evidence |
| --- | --- |
| Replacing one source before a later failure could publish a partial refresh. | One SQLite transaction covers the root, including configuration, generation and availability changes. RootRefreshFailureCannotPartiallyPublishEarlierFiles and InvalidRowsAreDiagnosedAndCancellationIsAtomic exercise rollback. |
| Length and timestamps can remain unchanged after edits. Duplicate copies can be mistaken for moves. | Fingerprint CSV content, retain identity only for unambiguous moves, and flag duplicates. SkipForceMoveMissingAndOffline covers equal-size edits with preserved timestamps. |
| An unrelated eight-digit checksum could be mislabeled CRC32. | Require explicit evidence or the exact sample fingerprint. TaggedHashesAndHeaderlessColumnInference covers generic and tagged values. |
| Changed root configuration could leave stale mapped paths. | Invalidate proposed paths when collection roots change. ChangedRootInvalidatesDestinationsAndNoImplicitSelection checks stale-state removal. |
| A schema change could break M1 restore or hide legacy rows. | Snapshot before upgrading. Validate and upgrade older backups on the staged copy. M1UpgradeAndRestoreKeepLegacyReferences exercises the M1 schema. |
| Shell bindings could trigger redundant profile and folder selection on refresh. | Ignore selection of the current identity. The STA test opens the shell and wizard with a populated catalog in both themes. |

## Limits and follow-up

The importer streams rows through prepared SQLite inserts inside one root transaction. SQLite stages uncommitted changes on disk. A large refresh can need substantial journal space. Discovery retains source descriptors in memory and reads CSV fingerprints even for unchanged sources. The grid and tree presentation are paged. Large-scale memory use, network interruptions during reads, concurrent filesystem changes, and Windows 10 compatibility still need dedicated testing. A disconnected root fails discovery. A successfully enumerated empty root marks prior sources unavailable without deleting records.

The review and automated tests use synthetic fixtures and the bundled reference CSV. No personal music files are required. See [M2 tests](../tests/MusicVault.Tests/MilestoneTwoTests.cs) and the [acceptance tracker](acceptance.md).
