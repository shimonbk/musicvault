# MusicVault 0.10.0-preview.2

The catalog importer now accepts drive-qualified directories under the selected collection root and a final directory separator. Use a source prefix rule for a relocated collection. Original CSV fields are preserved. No music files are opened during import.

Windows x64 evaluation build. Unsigned. Use disposable copies of music for acceptance testing.

- Portable ZIP and per-user setup share the same MusicVault.exe and self-contained .NET 10.0.16 runtime. Extract all files. No .NET SDK is needed to run the package.
- Setup defaults to a writable user directory, offers shortcuts and leaves Data in place during upgrade and removal. Scheduling stays opt-in through the application. Close all copies and remove obsolete schedules before moving or uninstalling.
- This release keeps database schema 7. Existing development copies can transfer a closed Data directory after taking a backup. See the [manual](manual.md).
- Includes the sample CSV, runtime licenses, architecture notes, migration history, acceptance matrix and milestone reports. The source ZIP includes build scripts, test generators and the pinned archive fixture fetcher.

## Limits

The exact Windows 10 build 19045.4894 and a clean SDK-free machine remain release gates. Windows runner results do not establish desktop Windows 10 support. The installer test uses a lower version label on the same payload to exercise the upgrade path. No earlier production installer exists. Code signing and automatic updates are absent.

Archive processing needs the separate 64-bit 7-Zip 26.06 or newer installation. Test coverage differs by archive format. Large first-time totals, arbitrary sorts and network scans can be slow. Synthetic index rates cannot predict throughput for 10 TB of music. See [open acceptance checks](acceptance.md) and [benchmark results](review-m9.md).
