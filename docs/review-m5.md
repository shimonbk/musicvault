# M5 recovery guide and review

## Review a correction

1. Import the CSV tree, scan with catalog checksums and run matching. Use a disposable library for evaluation.
2. Select a row, or narrow the report with its filter and search. A path fragment can select an artist or album. A CSV name selects catalog membership. With All and an empty query, filtered preview covers the profile across pages. Use the matching candidate list to choose an eligible source.
3. Open **Recovery and history**. Copy uses the expected path and leaves the source in place. Rename keeps the current folder. Move keeps the current name. MoveRename uses both CSV fields. Partial corrections can leave an outstanding discrepancy. HardLink requires local NTFS on one volume. **Every hard link shares edits**, including a link subsequently quarantined by undo.
4. Preview and read the paths, checksums, space estimate and skipped rows. Defer a row to rebuild the plan without it. Check for other writers, keep a separate backup and confirm only the reviewed operation. Cancellation can leave quarantined staging files. Return to matching after refresh.
5. Inspect history before confirming undo. Undo checks the published files, backups and original destinations. Changed evidence stops undo. Created copies move into recovery storage. Keep that storage and the live database together. Restoring a database snapshot archives previous plans and undo permissions.

## Other actions

- Automatic recovery defaults off. Profile settings allow a single preferred fills root and collection pair. After **Run matching**, only missing destinations with one eligible SHA256 candidate can receive a copy. Manual choices, replacements, moves, weak evidence and conflicts are excluded. No background schedule runs.
- For extras, configure an existing separate folder and choose the Extras filter. Relocation preserves relative paths and rejects collisions. An incomplete scan or potential catalog match can block relocation. Empty folder removal has its own preview, explicit approval and final identity and emptiness checks. It is nonrecursive and has no undo.
- Each operation uses a unique directory under `.MusicVault-Recovery` on the relevant volume. Scans exclude these directories. Retention defaults to indefinite. A positive number sets a review date for new backups. **Preview retained backups** lists originals due for review. There is no automatic purge.

## Code review and safety checks

- The schema v5 migration saves a database backup first. Report generation, source changes and policy settings invalidate stale approvals. The planner checks active CSV fingerprints, indexed root and file identities, bytes and checksums. It rejects unmapped, ambiguous, unavailable and conflicting evidence. A shared source requires copying or a complete rotation.
- The engine pins parent directories, rejects reparse points, checks capacity, stages exclusively and verifies contents before publication. Renames use locked file handles with replacement disabled. A regression test caught NTFS creation-time tunneling on replacement. The held handle compensates only when Windows changes that timestamp. No code edits tags or rewrites original audio bytes.
- SQLite records intent and observed transitions separately. Incorrect destinations move into protected storage before publication. Cross-volume moves verify and hold the new file before moving the original into same-volume retention. A changed source stays in place and yields CopiedNotMoved.
- Rollback avoids overwriting a racing file. For NeedsReconciliation, stop other writers, inspect the history for actual paths, identities and hashes, and preserve all copies before manual resolution. Startup inspects interrupted batches without replaying operations. Rescan affected roots before planning again.
- Review found and corrected a move-only path that could rename a fill, a risk of relocating incompletely scanned extras, and a stale automatic policy after database restore. The dialog now labels automatic copy when enabled.

## Verification boundaries

[Recovery execution tests](../tests/MusicVault.Tests/RecoveryTests.cs) and [policy tests](../tests/MusicVault.Tests/RecoveryPolicyTests.cs) use synthetic files. They cover copy, NTFS hard link, rename cycles, case-only names, stale evidence, undo, locking, cancellation, collision, backup, automatic scope and cleanup. Eight injected replacement failures reopen committed database snapshots against the actual intermediate filesystem state. The copy-first protocol is exercised on one volume, including a source changed after publication.

Real NAS interruption, physical volume boundaries, power loss and mid-write disk exhaustion still need hardware testing. A space check cannot reserve capacity. Copy verification covers the primary byte stream, creation and modification times and attributes. It does not clone ACLs or alternate streams. Backups on the same disk cannot protect against drive failure. Archive extraction belongs to M6.
