# M9 performance and reliability review

The scale test uses an isolated MusicVault database. Running it never requires a collection, a user profile, or an existing database. The Windows 10 and real network storage checks are still open.

## Reproduce on Windows x64

Install the prerequisites in the [README](../README.md). Run the following from a writable local checkout in PowerShell.

~~~powershell
./build.ps1
./tests/Test-Portable.ps1
./benchmark.ps1 -SkipBuild
./benchmark.ps1 -SkipBuild -Scale
~~~

The portable test needs an interactive desktop. It copies only program files and runtimes to a fresh directory, starts WPF, checks for a responsive MusicVault window and a new local database, verifies that a concurrent CLI process refuses the lock, then closes the application and reopens the database through the CLI.

The default benchmark uses 3,000 expected and 6,000 indexed rows. The Windows workflow runs this smaller case. The full run requires at least 40 GiB of free space. It can keep the disk and a CPU core busy for a long time. Allow for SQLite temporary files, indexes, the write-ahead log and final checkpoint. Each run uses a unique directory under `artifacts`. Successful runs keep a metrics log. Use `-Keep` to retain the generated files or `-SkipUi` when no desktop is available. Failed runs retain the directory for inspection. Only use these disposable profiles for benchmarking.

## Measurements

Windows 11 Business x64 10.0.26300.9911, Intel Core Ultra 7 255U, 14 logical processors, 23.4 GiB usable RAM, SK hynix PVC10 NVMe SSD, .NET 10.0.16 Release. Local development machine with other work running. These are single-run observations. The large phases ran separately against the same fixture during development. The matching process had a 768 MiB managed heap limit. The final dashboard cache and scan presets were tested separately from the initial seed and matching run.

The generator wrote 100 CSVs with 50,000 rows each. The production importer read all 5 million references. The fixture inserted 5 million matching physical records with distinct paths, sizes and CRC32 values plus 15 million **listed** archive entries across 300 synthetic containers. Listed entries are ineligible for recovery. This measures the cost of a large index with exact matches. Neither 20 million real reads nor mass archive verification is represented here. Candidate fan-out, disconnected storage, deep nesting and other digest policies can have different costs.

Peak is the process high-water working set through that phase. Database size includes SQLite sidecars at sampling time. Read and write volumes use Windows process transfer counters, which include cached I/O and exclude child processes. Sizes are in MiB, rounded down. Elapsed times exclude process startup and final disposal.

| Phase | Seconds | Peak | Database | Read | Written |
|---|---:|---:|---:|---:|---:|
| Generate CSV | 1.979 | 46 | 0 | 0 | 305 |
| Import | 411.657 | 74 | 3,392 | 13,861 | 10,712 |
| Physical metadata and digest index | 66.634 | 128 | 5,037 | 3,823 | 3,324 |
| Archive metadata | 77.010 | 129 | 7,273 | 2,288 | 4,623 |
| Match | 1981.648 | 207 | 13181 | 44535 | 19764 |
| First dashboard calculation on an existing report | 264.662 | 38 | 13181 | 7983 | 0 |
| Index validation | 271.736 | 36 | 13181 | 21837 | 0 |
| Catalog | 0.468 | 45 | 13181 | 23 | 0 |
| Physical | 0.402 | 45 | 13181 | 11 | 0 |
| Archive | 0.294 | 46 | 13181 | 7 | 0 |
| Verified | 0.803 | 52 | 13181 | 33 | 0 |
| Explorer filter + first page | 0.153 | 52 | 13181 | 6 | 0 |
| Sequential explorer | 0.454 | 55 | 13181 | 21 | 0 |
| Dashboard totals | 0.034 | 35 | 13181 | 0 | 0 |
| WPF open | 0.358 | 164 | 13181 | 0 | 0 |
| WPF paging | 13.507 | 235 | 13181 | 21 | 0 |

All 5 million required destinations verified, with zero extras and zero errors. The 20 million indexed rows passed the count and SQLite quick check. During checkpoint the main database reached 12.9 GiB while the write-ahead log still occupied 5.8 GiB. The final database alone understates working space. Query plans used covering indexes on the physical job, archive container, verification status and digest lookup.

### Indexed queries and WPF

Times in milliseconds. The target is a p95 under 1,000 ms for typical indexed pages. The storage samples span the dataset. The explorer alternates All and Verified 20 times in a new process, then reads sequential pages of 150 rows. WPF opens the actual Verified explorer with zero opacity, advances 100 pages via the Next button and checks the first row after layout. This includes dispatcher work and excludes visible screen presentation.

| Operation | Samples | p50 | p95 | Max |
|---|---:|---:|---:|---:|
| Catalog | 100 | 4.22 | 7.19 | 17.51 |
| Physical | 100 | 3.69 | 6.27 | 8.69 |
| Archive | 100 | 2.77 | 4.15 | 10.47 |
| Verified | 100 | 7.13 | 10.39 | 88.88 |
| Explorer filter + first page | 20 | 4.44 | 13.45 | 36.59 |
| Sequential explorer | 100 | 4.36 | 5.66 | 11.23 |
| WPF | 100 | 132.20 | 204.63 | 259.16 |

The initial filter and first page p95 was 1,506 ms. Retaining counts only within one process brought that to 1,326 ms because the first two filters still counted millions of rows. The final run reused versioned totals saved in the database. A new comparison computes these totals before returning. Existing reports created without this cache pay a one-time cost on dashboard load, shown separately above. Full-text queries, arbitrary sorts, grouping, first-time aggregation and window startup are outside the indexed paging target.

### Separate real-file trial

A generated 64 MiB tree contains 1,024 files of 64 KiB each. Quick discovery took 0.843 s, Full with CRC32 and SHA256 took 1.533 s and Incremental took 1.344 s with 2,048 cache hits and zero payload bytes hashed. Forced hashing acknowledged cancellation in 25.9 ms and retained the previous index. ZIP verification of 64 generated 64 KiB members took 0.981 s. Peak working set reached 66 MiB. No errors were reported. This small local sample cannot predict 10 TB throughput.

## Code review and fixes

- Per-target SQL construction consumed work on every comparison. Matching now reuses parameterized commands within one connection and transaction, releases readers before rebinding and uses file-backed temporary tables. Candidate order and digest requirements remain unchanged.
- The explorer copied every selected ID up front. Unmodified All, Verified, Unverified, Offline and Errors views now read an indexed count and page by entry ID, retaining at most 128 recent boundaries. Arbitrary jumps can still pay an offset cost. Custom sorts, text, ranges and complex filters retain a temporary ordered selection. The version check rejects stale pages and recovery selections. Dashboard totals are saved per profile and keyed by the report version. A version mismatch or invalid JSON triggers a fresh calculation. Restore clears both the persisted and in-memory summary caches.
- Large selections load the folder tree on demand. Matching progress is limited to four UI updates per second. Scan queues remain bounded. Balanced adjusts active readers against throughput, queue pressure, CPU and working set every 1.5 seconds. Background requests Windows background CPU and I/O scheduling for the reader threads, leaving the interface at normal priority. Manual overrides the reader budget.
- The standard workflow scans one root at a time. Background, Balanced and Maximum cap readers at 1/2/2 for rotating or unknown devices, 2/6/12 for non-seeking local storage and 1/2/4 for network roots. SQLite cache targets of 128/512/1,024 MiB are split across the writer and readers. Memory targets are advisory. Device classification uses the drive and seek penalty, without resolving physical disks behind mount points or distinguishing SATA SSD from NVMe. Archive work remains serial. These limits are conservative for some configurations.
- A mixed-separator path failed after applying the Windows extended-length prefix. Normalizing separators first fixed the fixture. All four presets now scan a path over 350 characters. Tests compare file identity, size, creation, modification and access times. No tag writer or automatic file change was added. Collection matches retain the existing restriction to explicitly authorized CSV rename or move-and-rename operations.

## Security and failure checks

- Reviewed portable data locking, reparse points, backup and restore, archive secret handling, scheduled execution, diagnostics and recovery. Backup and restore now hold directory handles during staging. Restore removes only a staging file it successfully created. Database snapshots still contain private paths and catalog data. Protect the entire Data directory and copies of it.
- Stored archive secrets use Windows DPAPI for the current user. The archive backend receives passwords on redirected standard input. Settings exports exclude saved passwords. Local logs may contain filenames and error messages. The new diagnostics export is an allowlist of counts, sizes, runtime versions and timestamps, published into a new directory outside protected roots. Tests verify cancellation, redaction and overwrite refusal. Integrity checks use SQLite integrity and foreign key checks. Counts include historical scan jobs.
- Locked restore and the NuGet direct and transitive package audit reported no known vulnerable packages from the configured source. This check does not cover external 7-Zip installations. It is a point-in-time dependency check.
- The crash harness terminates 20 separate processes with no stack unwinding at staging, backup, destination, rollback and undo checkpoints, including native return moves. Each fresh session marks the interrupted batch for review. A second reconciliation does nothing. Both original byte sequences survive and the complete file inventory remains unchanged across restart. The harness exercises journal boundaries, without simulating torn writes or cutting power.
- Removing the root during enumeration and aborting database publication both retain the old scan. Three injected I/O exceptions during recovery check rollback and refusal to replay. These failures model lost access locally. They cannot establish how an SMB client handles timeouts or server reconnection.

## Remaining compatibility gates

- Windows 11 portable launch, session lock, clean shutdown, CLI reopen, WPF theme tests, long paths, scans and recovery fixtures passed locally. Repeat the commands above on Windows 10 22H2 build 19045.4894. Confirm the exact revision in the portable test output. The hosted Windows runner does not substitute for this machine.
- On a disposable NAS share disconnect during enumeration, hashing and staged copy. Reconnect, verify old scan visibility, inspect journal and surviving bytes, then explicitly retry. Check real disk exhaustion on a disposable volume and abrupt power loss in a throwaway VM.
- Installer upgrade and data preservation await the installer milestone. Independent network traffic inspection and physical storage topology tests remain open.
