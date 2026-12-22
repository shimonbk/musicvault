# MusicVault review and M1 verification

Reviewed baseline d8eddba. The original importer opened CSVs for reading and wrote SQLite records. It did not open files named in CSV rows. No music mutation path was found.

| Priority | Finding in baseline | M1 change |
| --- | --- | --- |
| High | CatalogStore.Page returned every root and lacked profile identity. Shared folders would expose or replace another profile's rows. | Entries reference a profile-owned root. Reads check profile and root kind. Imports require a catalog root owned by that profile. Failed page loads clear previous results. |
| High | An empty CSV committed a deletion. Cancellation after the last parsed row could still commit. | Reject empty input and check cancellation immediately before commit. |
| High | Startup assumed a safe writable database path and had no migration or backup boundary. | Validate the local directory, reject reparse paths and linked SQLite files, probe writes and take a session lock. Back up before upgrading the legacy schema. |
| Medium | Negative page limits could remove the bound. UI page reads ran synchronously. | Restrict page size to 1–1000. Read 251 rows off the UI thread for a 250-row page and next-page indicator. |
| Medium | Catalog records can outlive missing CSVs. CSV directory strings are untrusted. | Still open for M2. No path from a row is resolved for a filesystem operation. |

## Collection invariant

The desktop app checks configured folder availability. Only catalog roots feed the CSV reader. Music tracks are never opened for writing. Profile rename, deletion, database restore and root removal are database operations. The synthetic test uses a nine-byte track with matching reference CRC32, size, filename and directory. It checks the bytes, file count, creation, access and last-write timestamps and attributes. This exercises preservation during M1 operations. No matching engine or music tag parser is involved.

Future matching and recovery must leave matching collection files alone unless the user explicitly approves CSV-directed rename or move plus rename. Do not change embedded tags, attributes, timestamps or other file metadata. Block operations where preservation cannot be established. Automatic recovery must never override this rule.

## Storage and verification

App composes Vault, ShellModel and MainWindow with constructor injection. Schema version 1 retains Data/musicvault.db to find preview installations. Preferences are stored in SQLite so they travel with the snapshot. The upgrade copies legacy records into Imported library inside a transaction. WAL, foreign keys and separate short-lived connections support the preview.

Restore validates a staged copy, including schema, integrity, foreign keys and active profile. The source stays closed to writes. SQLite's backup API replaces the live database after a safety snapshot. This process assumes a trusted application folder and trusted backup source. Keep external database writers closed.

The Release suite in [FoundationTests](../tests/MusicVault.Tests/FoundationTests.cs) and [CatalogStoreTests](../tests/MusicVault.Tests/CatalogStoreTests.cs) covers migration rollback, profile separation, offline roots, theme switching on an STA window, matched-track preservation, backup, restore, cancellation, undo and rejected backups. Windows 10 19045.4894, network disconnects, adversarial filesystem races, large databases, DPI and assistive technologies still require dedicated testing.
