using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed partial class Vault
{
    public string BackupDirectory => Path.Combine(Path.GetDirectoryName(path)!, "DbBackups");

    static void Verify(SqliteConnection db)
    {
        if ((string?)Scalar(db, "PRAGMA integrity_check") != "ok" || Scalar(db, "PRAGMA foreign_key_check") != null)
            throw new InvalidDataException("Database integrity check failed.");
    }

    static string Schema(SqliteConnection db) =>
        (string)Scalar(db, """
            SELECT coalesce(group_concat(sql, char(10)), '') FROM
                (SELECT sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type,name)
            """)!;

    static void ValidateRestore(SqliteConnection candidate)
    {
        Execute(candidate, "PRAGMA trusted_schema=OFF");
        var version = (long)Scalar(candidate, "PRAGMA user_version")!;
        if (version == 0)
        {
            if ((long)Scalar(candidate, "SELECT count(*) FROM sqlite_master WHERE type='table'")! != 1 ||
                (long)Scalar(candidate, "SELECT count(*) FROM sqlite_master WHERE type IN ('trigger','view')")! != 0 ||
                (string?)Scalar(candidate, "SELECT group_concat(name) FROM pragma_table_info('catalog')") !=
                    "id,root,source,filename,bytes,checksum,directory")
                throw new InvalidDataException("Unrecognized preview database.");
            Verify(candidate);
            Migrate(candidate, true);
        }
        else if (version is not (1 or 2 or 3 or 4 or 5 or 6 or 7))
            throw new InvalidDataException("Unsupported MusicVault backup version.");

        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        Migrate(reference, false);
        if (version < 2)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M1 database.");
            UpgradeCatalog(candidate);
        }
        UpgradeCatalog(reference);
        if (version < 3)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M2 database.");
            UpgradeScanner(candidate);
        }
        UpgradeScanner(reference);
        if (version < 4)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M3 database.");
            UpgradeMatches(candidate);
        }
        UpgradeMatches(reference);
        if (version < 5)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M4 database.");
            UpgradeRecovery(candidate);
        }
        UpgradeRecovery(reference);
        if (version < 6)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M5 database.");
            UpgradeArchives(candidate);
        }
        UpgradeArchives(reference);
        if (version < 7)
        {
            if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
                throw new InvalidDataException("Unrecognized M6 database.");
            UpgradeInterface(candidate);
        }
        UpgradeInterface(reference);
        if (Schema(candidate).Replace("\r\n", "\n") != Schema(reference).Replace("\r\n", "\n"))
            throw new InvalidDataException("This backup does not match the MusicVault schema.");
        Verify(candidate);
        Execute(candidate, "DELETE FROM ui_preferences WHERE name IN ('schedules','match-summary-v1'); DELETE FROM archive_passwords; DELETE FROM archive_settings; DELETE FROM recovery_rules; UPDATE recovery_batches SET state='Archived' WHERE state IN ('Planned','Completed','CopiedNotMoved','Running','Undoing')");
        if ((long)Scalar(candidate, "SELECT count(*) FROM preferences WHERE light IN (0,1)")! != 1 ||
            (long)Scalar(candidate, "SELECT count(*) FROM profiles WHERE active=1")! !=
            Math.Min(1L, (long)Scalar(candidate, "SELECT count(*) FROM profiles")!) ||
            (long)Scalar(candidate, "SELECT count(*) FROM profiles WHERE active NOT IN (0,1)")! != 0)
            throw new InvalidDataException("Invalid preferences or active profile in backup.");
    }

    public sealed class RestorePlan : IDisposable
    {
        readonly Vault owner;
        readonly PathPins stagingPins = new();
        readonly string staged;
        bool ownsStage;
        readonly SqliteConnection candidate;
        bool used;
        public long Profiles
        {
            get;
        }
        public long Entries
        {
            get;
        }

        internal RestorePlan(Vault owner, string file)
        {
            this.owner = owner;
            var source = Path.GetFullPath(file);
            if (StringComparer.OrdinalIgnoreCase.Equals(source, Path.GetFullPath(owner.path)) ||
                !string.Equals(Path.GetExtension(source), ".db", StringComparison.OrdinalIgnoreCase) ||
                File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Choose a standalone MusicVault .db backup.");
            var directory = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(owner.path)!, "Temp"));
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked temporary folder.");
            staged = Path.Combine(directory.FullName, $"restore-{Guid.NewGuid():N}.db");
            candidate = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = staged,
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            }.ToString());
            try
            {
                stagingPins.Pin(directory.FullName);
                // Only closed, standalone snapshots are accepted. Never open the user's source for writing.
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (input.Length < 512 || new[] { "-wal", "-shm", "-journal" }.Any(s => File.Exists(source + s)))
                        throw new InvalidDataException("Choose a complete, closed backup without database sidecars.");
                    using var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    ownsStage = true;
                    input.CopyTo(output);
                }
                candidate.Open();
                ValidateRestore(candidate);
                Execute(candidate, "PRAGMA locking_mode=EXCLUSIVE; BEGIN EXCLUSIVE; COMMIT");
                Profiles = (long)Scalar(candidate, "SELECT count(*) FROM profiles")!;
                Entries = (long)Scalar(candidate, "SELECT count(*) FROM entries")!;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public string Apply()
        {
            if (used)
                throw new InvalidOperationException("Review a new backup before restoring.");
            used = true;
            var previous = owner.Backup();
            using var live = owner.Open();
            // SQLite's online backup API commits the destination as one transaction.
            candidate.BackupDatabase(live);
            owner.LastSummary = null;
            owner.sessionPasswords.Clear();
            return previous;
        }

        public void Dispose()
        {
            used = true;
            candidate.Dispose();
            try
            {
                if (ownsStage)
                {
                    File.Delete(staged);
                    ownsStage = false;
                }
            }
            finally { stagingPins.Dispose(); }
        }
    }

    public RestorePlan PreviewRestore(string file) => new(this, file);
}
