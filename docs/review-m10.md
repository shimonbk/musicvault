# M10 packaging, review and verification

## Reproduce

Use Windows x64, PowerShell 7.2 or later, Git, SDK 10.0.405 pinned by global.json and Inno Setup 6 (reference compiler 6.7.1). Install 64-bit 7-Zip 26.06 or later for the archive suite. Run these commands from the root of a clean checkout. Build dependencies and the optional external fixture corpus require initial network access.

~~~powershell
./test.ps1 -FetchFixtures
./benchmark.ps1 -SkipBuild
./package.ps1
./tests/Test-Package.ps1
~~~

Use `./build.ps1` for the regular build and suite. Add `-Run` to launch the development shell. The fixture fetcher pins an upstream revision. Its files remain outside the source and application bundles. For the larger performance run use `./benchmark.ps1 -SkipBuild -Scale` with 40 GiB free. Read [M9](review-m9.md) first.

Packaging creates a fresh artifacts/release folder. For another run pass a new `-Output` and the corresponding `-Bundle` to Test-Package. Use `-Compiler` for a nonstandard ISCC.exe location or `-PortableOnly` to omit setup. The tool records actual SDK, PowerShell, compiler and source identifiers in Build.txt. It publishes untrimmed win-x64 binaries from a locked restore. The Git checkout also emits a source ZIP from HEAD. From an extracted source ZIP the same commands rebuild the application without nesting another source ZIP. Archive timestamps, commit metadata and installer output can differ across environments. Compare against the SHA256SUMS.txt from the same run.

## Code review

- Publishing directly from a development output risks packaging Data, previous tests or local documentation. The build uses a fresh stage, a named document list and a tracked source archive. It refuses unexpected local data and missing native dependencies. No signing key is packaged.
- The packaged launcher name must match scheduled actions. Schedule.cs selects MusicVault.exe for the distribution and retains the development apphost and dotnet paths. The installer never creates a task.
- Setup requests normal user privileges. It refuses unrelated nonempty destinations and linked program trees. Its marker identifies an installed copy. Data is absent from the files list and no recursive uninstall deletion is configured. A named application mutex guards installation while the GUI or CLI is running.
- The package test verifies checksums, extracts into a new path, launches with SDK paths removed, checks the loaded coreclr.dll location, verifies a competing process is refused, closes WPF and reopens the database via CLI. Installer tests are restricted to disposable hosted runners. They install a test baseline, run with a program-specific outbound block, upgrade, check database and backup preservation, reopen and uninstall. No local machine firewall changes are needed.

## Evidence and remaining verification

On Windows 11 Business 26300.9911 with PowerShell 7.6.9 the local Release build passed 164 tests with no skips, warnings or errors. The extracted self-contained ZIP loaded the bundled runtime, opened a new local database, refused concurrent access and reopened from CLI. Packaging review caught a false positive on System.Transactions.Local.dll and a relative output path resolved against the process directory. Both checks were corrected. The [first hosted M10 run](https://github.com/shimonbk/musicvault/actions/runs/51254238341) passed 164 tests, all 20 forced exits and both deployment paths. A second local build from the extracted source ZIP passed all 164 tests and reproduced a working portable build. ISCC's executable metadata returned a zero version on the runner, so the packaging script now reads the engine banner. [M9 measurements](review-m9.md) cover 5 million references, 20 million synthetic index records and 20 crash points. The [Windows workflow](https://github.com/shimonbk/musicvault/actions/workflows/windows.yml) reruns tests, smoke benchmarks, packaging and deployment checks. A successful push to main stores the checked artifacts for 30 days. Use the workflow for the same commit to inspect its actual logs.

Before production, repeat portable and installed startup on a clean machine without a preinstalled SDK and Windows 10 22H2 build 19045.4894. Disconnect networking, launch the GUI, import the demo, scan and recover disposable fixtures, toggle themes, test long paths and preserve a database plus external backup through upgrade and uninstall. Verify the expected unsigned publisher warning. Record OS revision, package hashes and outcomes. [Architecture and traceability](architecture.md) links the scenarios to code, tests and outstanding gaps.
