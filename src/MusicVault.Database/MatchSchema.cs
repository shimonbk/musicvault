using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed partial class Vault
{
    static void UpgradeMatches(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE match_runs(profile INTEGER PRIMARY KEY REFERENCES profiles ON DELETE CASCADE,
                options TEXT NOT NULL, created TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP,
                raw INTEGER NOT NULL, coverage TEXT NOT NULL);
            CREATE TABLE match_files(
                id INTEGER PRIMARY KEY REFERENCES scan_files ON DELETE CASCADE,
                profile INTEGER NOT NULL REFERENCES match_runs ON DELETE CASCADE,
                path TEXT NOT NULL, folded TEXT NOT NULL, kind TEXT NOT NULL, priority INTEGER NOT NULL,
                reserved INTEGER DEFAULT 0, used INTEGER DEFAULT 0, duplicate INTEGER DEFAULT 0,
                UNIQUE(profile,path));
            CREATE INDEX ix_matched_path ON match_files(profile,folded);
            CREATE INDEX ix_matched_file_page ON match_files(profile,id);
            CREATE INDEX ix_hash_find ON file_hashes(algorithm,digest,file);
            CREATE TABLE match_results(
                entry INTEGER PRIMARY KEY REFERENCES entries ON DELETE CASCADE,
                profile INTEGER NOT NULL REFERENCES match_runs ON DELETE CASCADE,
                status TEXT NOT NULL, flags TEXT NOT NULL, memberships INTEGER NOT NULL,
                actual INTEGER, chosen INTEGER, candidates INTEGER NOT NULL, missing INTEGER NOT NULL,
                correction INTEGER NOT NULL, fills INTEGER NOT NULL, duplicate INTEGER NOT NULL,
                ambiguous INTEGER NOT NULL, unresolved INTEGER NOT NULL, manual INTEGER NOT NULL DEFAULT 0,
                preview TEXT NOT NULL, evidence TEXT NOT NULL,mismatch INTEGER NOT NULL,recoverable INTEGER NOT NULL);
            CREATE INDEX ix_matches_page ON match_results(profile,entry);
            CREATE INDEX ix_matches_status ON match_results(profile,status,entry);
            CREATE TRIGGER invalidate_on_scan AFTER INSERT ON scan_jobs BEGIN
                DELETE FROM match_runs WHERE profile=(SELECT profile FROM roots WHERE id=new.rootId);
            END;
            CREATE TRIGGER invalidate_new_root AFTER INSERT ON roots BEGIN
                DELETE FROM match_runs WHERE profile=new.profile;
            END;
            CREATE TRIGGER invalidate_root AFTER UPDATE ON roots BEGIN
                DELETE FROM match_runs WHERE profile=new.profile;
            END;
            CREATE TRIGGER invalidate_removed_root BEFORE DELETE ON roots BEGIN
                DELETE FROM match_runs WHERE profile=old.profile;
            END;
            CREATE TRIGGER invalidate_catalog AFTER UPDATE ON manifests BEGIN
                DELETE FROM match_runs WHERE profile=(SELECT profile FROM roots WHERE id=new.rootId);
            END;
            CREATE TRIGGER invalidate_removed_catalog BEFORE DELETE ON manifests BEGIN
                DELETE FROM match_runs WHERE profile=(SELECT profile FROM roots WHERE id=old.rootId);
            END;
            PRAGMA user_version=4;
            """;
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public MatchService Matches(long profile) => new(this, profile);
}
