# M3 scanner guide and review

## Running a scan

Create a profile and add collection or fills roots. Choose **Scan and jobs**. For a catalog scope, select a catalog or folder in the main tree before opening the window, then enable **Only selected catalog destinations**. Refresh catalogs after upgrading from M2 to apply the new digest normalization rules.

Choose a root, root group or the entire profile. A relative path narrows one root to a file or folder. A profile run processes roots sequentially and skips nested paths covered by a parent in that run. Readers operate concurrently within a root. Use semicolon-separated globs such as `*.tmp;Cache` to exclude matching filenames, directories or relative paths. Linked paths and the portable Data directory are excluded.

| Mode | Evidence recorded |
| --- | --- |
| Quick | Identity, length and times only. No file contents read. |
| Full | Fresh whole-file digests using the chosen algorithms. |
| Incremental | Reuse eligible digests and compute missing ones. |
| Force | Ignore cached results, including during a restart. |
| SmartFills | Hash files with a required catalog size. Other sizes remain metadata only. Use IndexFills for checksum-only searches across different sizes. |
| IndexFills | Hash all eligible files on fills roots for a reusable index. |

Leave algorithms blank to use the distinct confirmed algorithms from required catalogs in scope. Ambiguous hashes do not select an algorithm. With no confirmed algorithms choose Quick or enter explicit IDs. Use **All** only when the extra CPU work is worthwhile. Catalog matching belongs to M4.

Pause and resume at enumeration, file and buffer boundaries. An outstanding filesystem read can delay cancellation. Select a job to page through 250 results at a time, or switch to **Errors and exclusions**. History pages contain 100 jobs. Each digest identifies its originating job.

**Restart selected job** re-enumerates the saved scope. Incremental restarts can use committed rows of the selected interrupted, partial or cancelled job after checking metadata. Uncommitted batches are recomputed. Full and forced jobs reread content. No job resumes automatically.

## File protection and snapshot rules

- The scanner has no collection data-write, rename, move, delete or tagging operation. Windows content handles request read access plus FILE_WRITE_ATTRIBUTES solely for the [per-handle last-access suppression sentinel](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-setfiletime). No timestamp value is assigned. If access or suppression fails, the item is reported as an error and content is skipped. Read-only shares may therefore support only Quick. Verify behavior on each filesystem and NAS before deployment.
- Identity combines the volume serial and file index reported by Windows. Creation and last-write times are raw UTC FILETIME ticks. Effective precision varies by filesystem. Unknown file IDs disable cache reuse. A changed root identity blocks publication.
- Before and after checks detect changes during processing. One retry is allowed. A cache hit remains a heuristic. Edits with preserved metadata may require Force. No cache entry authorizes file changes.
- Two bounded 128-item queues connect lazy discovery, readers and a single SQLite writer. Each reader uses a pooled 128 KiB buffer. SQLite commits up to 128 results per batch and atomically publishes whole-root generations only on success. Filtered and scoped jobs remain separately browsable. Job history and digests accumulate over time. Plan for database and backup growth.
- Schema version 3 adds jobs, generation pointers, physical metadata, digest BLOBs and events. The app backs up earlier databases before upgrading. Restore upgrades staged M1/M2 copies. Startup marks abandoned jobs interrupted after acquiring the session lock.

## Provider conventions

The 31 default IDs are listed in [Checksums.cs](../src/MusicVault.Scanner/Checksums.cs). Cache version mv3.1 covers whole files, including tags and artwork. Numeric outputs use big-endian bytes. Catalog input accepts hexadecimal and explicit `base32:`, `base64:`, `hex:` and compatible unsigned `dec:` encodings. Unprefixed 39-character TTH uses Base32. Column overrides and explicit tags provide algorithm evidence.

| CRC | Polynomial in normal notation | Initial | Reflect input/output | XOR out |
| --- | --- | --- | --- | --- |
| CRC16ARC | 8005 | 0000 | yes | 0000 |
| CRC16CCITTFALSE | 1021 | FFFF | no | 0000 |
| CRC16X25 | 1021 | FFFF | yes | FFFF |
| CRC32 ISO-HDLC | 04C11DB7 | FFFFFFFF | yes | FFFFFFFF |
| CRC32C | 1EDC6F41 | FFFFFFFF | yes | FFFFFFFF |
| CRC64ECMA182 | 42F0E1EBA9EA3693 | 0 | no | 0 |
| CRC64XZ | 42F0E1EBA9EA3693 | all ones | yes | all ones |

The [CRC catalogue](https://reveng.sourceforge.io/crc-catalogue/all.htm) supplies check values. Adler-32 starts at 1. xxHash and XXH3 use seed zero and canonical ordering, including the high half first for XXH3-128. See [xxHash vectors](https://github.com/Cyan4973/xxHash/blob/dev/tests/sanity_test_vectors.h).

ED2K follows eMule with 9,728,000-byte parts and a final empty part at exact positive multiples. Tiger is original Tiger-192. TTH uses 1024-byte leaves prefixed with 00 and ordered child nodes prefixed with 01. The [RHash tests](https://github.com/rhash/RHash/blob/master/librhash/test_lib.c) provide independent ED2K, TTH, Tiger, MD4 and Whirlpool answers. BLAKE2B and BLAKE2S default to 512 and 256 bits and accept byte-aligned sizes such as BLAKE2B/256 and BLAKE2S/128. BLAKE3 uses [256-bit unkeyed output](https://github.com/BLAKE3-team/BLAKE3/blob/master/test_vectors/test_vectors.json). SHA, RIPEMD-160, MD5 and default BLAKE2 reference values for abc were generated separately with Node/OpenSSL.

The pinned [BouncyCastle.Cryptography 2.7.0](https://www.nuget.org/packages/BouncyCastle.Cryptography/2.7.0) and [System.IO.Hashing 10.0.16](https://www.nuget.org/packages/System.IO.Hashing/10.0.16) packages declare MIT licenses. SHA-256/384/512 use .NET platform hashing. The NuGet audit including transitive dependencies reported no known vulnerable packages at review time.

## Code review against 6bf48f8

| Finding | Resolution |
| --- | --- |
| A metadata-only handle could allow cache reuse on an exclusively locked track. | Require a readable handle and recheck identity before counting hits. The locked-file test expects a partial job and preserved prior index. |
| Combining historical scans could revive obsolete digests after a subset was forced. | Use the newest eligible digest-bearing job only. Recompute missing algorithms. Preserve each digest's origin. |
| Interrupted work or scoped scans could replace the current root. | Separate job evidence from publication. Commit the final state and root pointer together. |
| Schema changes could invalidate existing backups. | Test staged M2 restoration followed by a successful scan, and M3 backup restoration with cached results. |
| Old parser settings could skip updated normalization. | Include parser version 3 in the configuration fingerprint. |

See [checksum tests](../tests/MusicVault.Tests/ChecksumTests.cs) and [scanner tests](../tests/MusicVault.Tests/ScannerTests.cs). Local synthetic tests cover provider vectors, short reads, ED2K boundaries, multi-leaf TTH, cache behavior, attributes and timestamps, profile separation, WPF startup and pagination.

Remaining validation includes real NAS disconnects, removable media, Windows 10 build 19045.4894, very large files and 5M/20M workloads. Concurrency is manually bounded per root. Automatic disk topology tuning, network alias detection, retention controls and measured resource limits remain open. No throughput claim is made.
