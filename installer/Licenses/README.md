# Runtime components

The Windows x64 build includes .NET and Windows Desktop 10.0.16, Microsoft.Data.Sqlite and Microsoft.Data.Sqlite.Core 10.0.16, System.IO.Hashing 10.0.16 and the platform implementation of ProtectedData. The .NET Foundation MIT terms and runtime third-party notices accompany these files. BouncyCastle.Cryptography 2.7.0 has its own included MIT license.

SQLitePCLRaw.bundle_e_sqlite3, core, provider.e_sqlite3 and lib.e_sqlite3 2.1.14 by Eric Sink and contributors use Apache License 2.0. See Apache-2.0.txt and https://github.com/ericsink/SQLitePCL.raw. SQLite itself is in the public domain. See https://sqlite.org/copyright.html.

7-Zip is installed separately. No 7-Zip binaries or upstream archive test corpus are bundled. The installer uses Inno Setup by Jordan Russell and Martijn Laan. Its compiler is a build prerequisite only. Tests, benchmark tools and the .NET SDK are excluded from the application payload. See the source lockfiles for development dependencies.
