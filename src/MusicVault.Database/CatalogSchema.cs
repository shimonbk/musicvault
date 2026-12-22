using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed partial class Vault
{
    static void UpgradeCatalog(SqliteConnection db)
    {
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE manifests(
                id INTEGER PRIMARY KEY AUTOINCREMENT, rootId INTEGER NOT NULL REFERENCES roots ON DELETE CASCADE,
                source TEXT NOT NULL COLLATE NOCASE, fingerprint TEXT NOT NULL DEFAULT '',
                length INTEGER NOT NULL DEFAULT 0, modified INTEGER NOT NULL DEFAULT 0,
                generation INTEGER NOT NULL DEFAULT 0, available INTEGER NOT NULL DEFAULT 1,
                settings TEXT NOT NULL DEFAULT '', format TEXT NOT NULL DEFAULT '',
                edition TEXT NOT NULL DEFAULT '', policy INTEGER NOT NULL DEFAULT 0,
                note TEXT NOT NULL DEFAULT '', UNIQUE(rootId,source));
            INSERT INTO manifests(rootId,source) SELECT DISTINCT rootId,source FROM entries;
            ALTER TABLE entries ADD COLUMN manifest INTEGER REFERENCES manifests ON DELETE CASCADE;
            ALTER TABLE entries ADD COLUMN record INTEGER DEFAULT 0;
            ALTER TABLE entries ADD COLUMN raw TEXT DEFAULT '';
            ALTER TABLE entries ADD COLUMN digests TEXT DEFAULT '';
            ALTER TABLE entries ADD COLUMN destination TEXT DEFAULT '';
            ALTER TABLE entries ADD COLUMN lookup TEXT DEFAULT '';
            ALTER TABLE entries ADD COLUMN status TEXT DEFAULT 'Legacy • refresh required';
            UPDATE entries SET manifest=(SELECT id FROM manifests m WHERE m.rootId=entries.rootId AND m.source=entries.source);
            CREATE INDEX ix_manifest_page ON entries(manifest,id);
            CREATE INDEX ix_destination ON entries(lookup);
            CREATE INDEX ix_manifest_digest ON manifests(rootId,fingerprint);
            CREATE TABLE catalog_rules(profile INTEGER REFERENCES profiles ON DELETE CASCADE,
                rootId INTEGER REFERENCES roots ON DELETE CASCADE, scope TEXT NOT NULL COLLATE NOCASE, config TEXT NOT NULL);
            CREATE UNIQUE INDEX ix_rules ON catalog_rules(profile,ifnull(rootId,0),scope);
            CREATE VIEW required_entries AS
                SELECT e.*,r.profile FROM entries e JOIN manifests m ON m.id=e.manifest
                JOIN roots r ON r.id=m.rootId WHERE m.policy IN (0,1);
            CREATE TRIGGER added_collection AFTER INSERT ON roots WHEN new.kind='Collection'
            BEGIN
                UPDATE entries SET lookup='', destination='', status='Roots changed • refresh required'
                  WHERE rootId IN (SELECT id FROM roots WHERE profile=new.profile AND kind='Catalog');
                UPDATE manifests SET settings='' WHERE rootId IN (SELECT id FROM roots WHERE profile=new.profile);
            END;
            CREATE TRIGGER removed_collection AFTER DELETE ON roots WHEN old.kind='Collection'
            BEGIN
                UPDATE entries SET lookup='', destination='', status='Roots changed • refresh required'
                  WHERE rootId IN (SELECT id FROM roots WHERE profile=old.profile AND kind='Catalog');
                UPDATE manifests SET settings='' WHERE rootId IN (SELECT id FROM roots WHERE profile=old.profile);
            END;
            PRAGMA user_version=2;
            """;
        command.ExecuteNonQuery();
        tx.Commit();
    }
}
