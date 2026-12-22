using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed partial class Vault
{
    static void UpgradeScanner(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE scan_jobs(
                id INTEGER PRIMARY KEY AUTOINCREMENT, rootId INTEGER NOT NULL REFERENCES roots ON DELETE CASCADE,
                mode TEXT NOT NULL, config TEXT NOT NULL, state TEXT NOT NULL, identity TEXT NOT NULL DEFAULT '',
                started TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, ended TEXT, files INTEGER DEFAULT 0, bytes INTEGER DEFAULT 0,
                hits INTEGER DEFAULT 0, errors INTEGER DEFAULT 0, skipped INTEGER DEFAULT 0, detail TEXT NOT NULL DEFAULT '');
            CREATE UNIQUE INDEX ix_one_active_job ON scan_jobs(rootId)
                WHERE state IN ('Queued','Running','Pausing','Paused','Cancelling');
            CREATE INDEX ix_entries_size ON entries(bytes,rootId);
            CREATE INDEX ix_jobs_root ON scan_jobs(rootId,id);
            CREATE TABLE scan_heads(rootId INTEGER PRIMARY KEY REFERENCES roots ON DELETE CASCADE,
                job INTEGER NOT NULL REFERENCES scan_jobs ON DELETE CASCADE);
            CREATE TABLE scan_files(id INTEGER PRIMARY KEY, job INTEGER NOT NULL REFERENCES scan_jobs ON DELETE CASCADE,
                relative TEXT NOT NULL, identity TEXT NOT NULL, size INTEGER NOT NULL, created INTEGER NOT NULL,
                modified INTEGER NOT NULL, status TEXT NOT NULL, UNIQUE(job,relative));
            CREATE INDEX ix_scan_page ON scan_files(job,id);
            CREATE INDEX ix_scan_stamp ON scan_files(relative,identity,size,created,modified,job);
            CREATE TABLE file_hashes(file INTEGER NOT NULL REFERENCES scan_files ON DELETE CASCADE,
                algorithm TEXT NOT NULL, version TEXT NOT NULL, digest BLOB NOT NULL, originJob INTEGER NOT NULL, PRIMARY KEY(file,algorithm));
            CREATE TABLE scan_events(id INTEGER PRIMARY KEY,job INTEGER NOT NULL REFERENCES scan_jobs ON DELETE CASCADE,
                relative TEXT NOT NULL, description TEXT NOT NULL, excluded INTEGER NOT NULL);
            CREATE INDEX ix_scan_events ON scan_events(job,id);
            PRAGMA user_version=3;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
    }

    public void InterruptAbandonedJobs()
    {
        using var db = Open();
        Execute(db, """
            UPDATE scan_jobs SET state='Interrupted', ended=CURRENT_TIMESTAMP,detail='Session ended. Restart to re-enumerate.'
            WHERE state IN ('Queued','Running','Pausing','Paused','Cancelling')
            """);
    }

    public ScanService Scans(long profile) => new(this, profile, Path.GetDirectoryName(path)!);
}
