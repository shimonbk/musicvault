# M6 archive guide and code review

## Use

Install [7-Zip x64](https://www.7-zip.org/download.html) 26.06 or later in Program Files. The archive adapter uses the installed copy. MusicVault makes no network requests during archive processing.

1. Import catalog references and scan the ordinary collection. Add a collection or fills root containing archives.
2. Choose **Archives** and the root. **List metadata** records names, sizes and reported CRC without decompressing members. **Verify contents** reads archive contents, including nested sets. Double-click a container or nested entry to open it. Use **Up**, search and the page controls to navigate. Recheck a selected container to force a new verification.
3. If encrypted, select the container and enter a password in **Passwords and retry**. **Retry selected** uses the supplied password for the session. **Remember password** separately confirms persistent storage at archive, folder, root, profile or global scope. Recheck after saving. Use **Forget saved password** to remove a saved record. Close the application to clear session credentials.
4. Run **Match collection**. Only fully verified containers can supply candidates. An inaccessible archive may still contain a wanted file. Missing describes the expected physical destination. Container bytes participate separately through normal file scanning.
5. Select a candidate, then open **Recovery and history**. A requested move from an archive becomes an **Extract copy**. Preview and confirmation each check the volumes and stream selected content again. The destination follows the catalog. M5 staging, collision checks, replacement approval, backup and undo apply. Automatic recovery and hard links are disabled for archive entries. MusicVault never edits or deletes an archive to remove a member.

## Boundaries and review findings

- The backend uses the installed decoder for all three formats to keep one password channel, one volume policy and sequential solid-block handling. It redirects input through a private pipe and consumes stdout as bytes. No member name reaches a filesystem extraction command. The child runs with a Windows job memory ceiling of 1.5 GiB and kill-on-close. Cancellation terminates the child. The job limits resources but does not provide a separate security principal. Keep the decoder patched. See the [release history](https://www.7-zip.org/history.txt) and [license](https://www.7-zip.org/license.txt). No 7-Zip or unRAR binaries are redistributed.
- Defaults are depth 5 including the outer container, 50 GiB of temporary data, 8 GiB per member, 100 GiB expanded, 100,000 entries, 1,000-fold expansion and 1,800 seconds. A single worker serializes staging. Limits apply per top-level set during indexing and per extraction batch during recovery. Staging includes private copies of input volumes. Technical listings have a separate 16 MiB character ceiling. Exceeding a limit prevents publication. Native filesystem calls may delay cancellation.
- Private staging uses random names and a current-user ACL. Startup checks Windows-protected cleanup records. A read-only source no longer makes its temporary copy read-only. Cleanup skips reparse points and unexpected names. Never put the configurable temp location inside a library.
- Review found a ZIP made on Windows whose Unix link bits were invisible in the technical listing. An independent single-volume ZIP directory check rejects these attributes. Split formats rely on the backend listing. Directories and links are never recreated. Nonstandard metadata, comments and unsupported decoder output may be refused.
- Stored CRC is distinct from computed checksums. The SQLite v6 index stores root identity, SHA256 volume fingerprints, chain ordinals, compression details and algorithm-scoped content hashes. Reverification checks the volume set. Matching checks indexed volumes again and excludes changed containers. Refresh the archive root after adding or removing parts. Cancellation rolls back index changes.
- Passwords are limited to user-supplied entries. Windows [DPAPI](https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.protecteddata) protects saved and session values under the current account. Passwords stay out of arguments and persisted diagnostic text. Managed strings and decoder memory cannot be guaranteed to clear immediately. Database backups contain encrypted blobs. Database restore clears archive secrets and limits. Re-enter passwords after migration.

## Reproducible matrix

Run the following from the repository root in PowerShell. The first command retrieves test inputs from a pinned [SharpCompress test revision](https://github.com/adamhathcock/sharpcompress/tree/e371252f3d312a6925d96bd20899a3b9ab98e7a5/tests/TestArchives/Archives) and sets MV_TEST_ARCHIVES for this shell. The CI workflow does this on every run. Without that variable, the external matrix is reported as skipped. The app itself needs no test fixtures.

~~~powershell
./tests/Get-ArchiveFixtures.ps1 ./artifacts/archive-fixtures
./build.ps1
~~~

| Family | Exercised cases |
| --- | --- |
| ZIP | Ordinary, split numbered volumes, AES-256, duplicate names, nested ZIP, nested split solid 7z, ZIP64 directory and locator |
| ZIP64 malformed input | The upstream DotNetZip sample has header errors and is rejected. A separate valid ZIP64 directory fixture verifies successfully |
| RAR | RAR4, RAR5, solid, RAR4 multipart, solid multipart, encrypted headers in two generations, missing intermediate parts |
| 7z | Solid, split, encrypted headers and missing final volume |
| Safety | Password refusal, stale volume, corrupt input, devices, alternate streams, links, traversal, depth, count, entry size, aggregate size, ratio, temp quota, cancellation, restart cleanup, replacement and undo |

See [backend tests](../tests/MusicVault.Tests/ArchiveTests.cs) and [integration tests](../tests/MusicVault.Tests/ArchiveIntegrationTests.cs). No compatibility claim is made for every permutation. Physical files over 4 GiB, legacy .r00 and .z01 sets, mixed passwords inside one archive, unsupported compression methods, real NAS disconnects, hard resource exhaustion and hostile native decoder exploits remain outside the tested matrix.
