using Microsoft.Data.Sqlite;

namespace MusicVault;

public record Profile(long Id, string Name, bool Active);
public enum RootKind
{
    Catalog, Collection, Fills
}
public record StorageRoot(long Id, RootKind Kind, string Path, int Priority) : System.ComponentModel.INotifyPropertyChanged
{
    string availability = "Unknown";
    public string Availability
    {
        get => availability;
        set
        {
            availability = value;
            PropertyChanged?.Invoke(this, new(nameof(Availability)));
        }
    }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed partial class Vault
{
    readonly string path;
    public Vault(string path)
    {
        this.path = path;
        using var db = Open();
        var version = (long)Scalar(db, "PRAGMA user_version")!;
        if (version > 7)
            throw new InvalidDataException("A newer MusicVault version is required.");
        if (version == 0)
        {
            var existing = (long)Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='table'")! > 0;
            if (existing)
            {
                if ((long)Scalar(db, "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='catalog'")! != 1)
                    throw new InvalidDataException("Unrecognized database. No migration attempted.");
                Backup();
            }
            Migrate(db, existing);
        }
        if (version is 1 or 2 or 3 or 4 or 5 or 6)
            Backup();
        if (version < 2)
            UpgradeCatalog(db);
        if (version < 3)
            UpgradeScanner(db);
        if (version < 4)
            UpgradeMatches(db);
        if (version < 5)
            UpgradeRecovery(db);
        if (version < 6)
            UpgradeArchives(db);
        if (version < 7)
            UpgradeInterface(db);
        Execute(db, "PRAGMA journal_mode=WAL");
    }

    internal SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        db.Open();
        return db;
    }

    static SqliteCommand Command(SqliteConnection db, string sql, params object[] values)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue("$p" + i, values[i]);
        return cmd;
    }

    static object? Scalar(SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = Command(db, sql, args);
        return cmd.ExecuteScalar();
    }

    static void Execute(SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = Command(db, sql, args);
        cmd.ExecuteNonQuery();
    }

    static void Migrate(SqliteConnection db, bool legacy)
    {
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE profiles(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                createdUtc TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, settingsVersion INTEGER NOT NULL DEFAULT 1,
                active INTEGER NOT NULL DEFAULT 0);
            CREATE UNIQUE INDEX active_profile ON profiles(active) WHERE active=1;
            CREATE TABLE roots(id INTEGER PRIMARY KEY AUTOINCREMENT, profile INTEGER NOT NULL REFERENCES profiles ON DELETE CASCADE,
                kind TEXT NOT NULL CHECK(kind IN ('Catalog','Collection','Fills')), path TEXT NOT NULL COLLATE NOCASE,
                priority INTEGER NOT NULL, UNIQUE(profile,kind,path));
            CREATE TABLE preferences(id INTEGER PRIMARY KEY CHECK(id=1), light INTEGER NOT NULL);
            INSERT INTO preferences VALUES(1,0);
            CREATE TABLE entries(id INTEGER PRIMARY KEY, rootId INTEGER NOT NULL REFERENCES roots ON DELETE CASCADE,
                source TEXT NOT NULL COLLATE NOCASE, filename TEXT NOT NULL, bytes INTEGER NOT NULL CHECK(bytes>=0),
                checksum TEXT NOT NULL, directory TEXT NOT NULL);
            CREATE INDEX ix_entries_page ON entries(rootId,id);
            CREATE INDEX ix_entries_source ON entries(rootId,source);
            CREATE INDEX ix_entries_hash ON entries(checksum,bytes);
            PRAGMA user_version=1;
            """;
        cmd.ExecuteNonQuery();
        if (legacy)
        {
            cmd.CommandText = """
                INSERT INTO profiles(name,active) VALUES('Imported library',1);
                INSERT INTO roots(profile,kind,path,priority)
                    SELECT 1,'Catalog',root,row_number() OVER (ORDER BY root)
                    FROM (SELECT DISTINCT root COLLATE NOCASE AS root FROM catalog);
                INSERT INTO entries SELECT c.id,r.id,c.source,c.filename,c.bytes,c.checksum,c.directory
                    FROM catalog c JOIN roots r ON r.path=c.root;
                DROP TABLE catalog;
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public string Backup()
    {
        using var db = Open();
        using var pins = new PathPins();
        pins.Pin(BackupDirectory, true);
        var folder = new DirectoryInfo(BackupDirectory);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked backup directory.");
        var target = Path.Combine(folder.FullName, $"vault-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.db");
        var pending = target + ".partial";
        try
        {
            using (var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = pending, Pooling = false }.ToString()))
            {
                copy.Open();
                db.BackupDatabase(copy);
                Execute(copy, "PRAGMA journal_mode=DELETE");
                Verify(copy);
            }
            File.Move(pending, target);
        }
        finally { File.Delete(pending); }
        return target;
    }

    public bool Light
    {
        get
        {
            using var db = Open();
            return (long)Scalar(db, "SELECT light FROM preferences")! == 1;
        }
        set
        {
            using var db = Open();
            Execute(db, "UPDATE preferences SET light=$p0", value);
        }
    }

    public List<Profile> Profiles()
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT id,name,active FROM profiles ORDER BY name");
        using var r = cmd.ExecuteReader();
        var list = new List<Profile>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), r.GetString(1), r.GetBoolean(2)));
        return list;
    }

    static string Name(string value) => value.Trim().Length is > 0 and <= 80
        ? value.Trim() : throw new ArgumentException("Enter a profile name of 1–80 characters.");

    public long Create(string name, long? duplicate = null)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE profiles SET active=0 WHERE active=1; INSERT INTO profiles(name,active) VALUES($name,1); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$name", Name(name));
        var id = (long)cmd.ExecuteScalar()!;
        if (duplicate.HasValue)
        {
            cmd.CommandText = "INSERT INTO roots(profile,kind,path,priority) SELECT $id,kind,path,priority FROM roots WHERE profile=$source";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$source", duplicate.Value);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return id;
    }

    public void Rename(long id, string name)
    {
        using var db = Open();
        Execute(db, "UPDATE profiles SET name=$p0 WHERE id=$p1", Name(name), id);
    }

    public void Select(long id)
    {
        using var db = Open();
        Execute(db, """
            BEGIN IMMEDIATE;
            UPDATE profiles SET active=0 WHERE active=1 AND EXISTS(SELECT 1 FROM profiles WHERE id=$p0);
            UPDATE profiles SET active=1 WHERE id=$p0;
            COMMIT;
            """, id);
    }

    public void Delete(long id)
    {
        using var db = Open();
        Execute(db, """
            BEGIN IMMEDIATE;
            DELETE FROM profiles WHERE id=$p0;
            UPDATE profiles SET active=1 WHERE id=(SELECT min(id) FROM profiles) AND NOT EXISTS(SELECT 1 FROM profiles WHERE active=1);
            COMMIT;
            """, id);
    }

    public List<StorageRoot> Roots(long profile)
    {
        using var db = Open();
        using var cmd = Command(db, "SELECT id,kind,path,priority FROM roots WHERE profile=$p0 ORDER BY kind,priority,id", profile);
        using var r = cmd.ExecuteReader();
        var list = new List<StorageRoot>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), Enum.Parse<RootKind>(r.GetString(1)), r.GetString(2), r.GetInt32(3)));
        return list;
    }

    public long AddRoot(long profile, RootKind kind, string directory)
    {
        if (!Path.IsPathFullyQualified(directory))
            throw new ArgumentException("Choose an absolute folder path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        using var db = Open();
        return (long)Scalar(db, """
            INSERT INTO roots(profile,kind,path,priority)
            SELECT $p0,$p1,$p2,coalesce(max(priority),0)+1 FROM roots WHERE profile=$p0 AND kind=$p1
            RETURNING id
            """, profile, kind.ToString(), full)!;
    }

    public void RemoveRoot(long profile, long id)
    {
        using var db = Open();
        if ((long)Scalar(db, """
            SELECT count(*) FROM manifests m JOIN manifests other ON other.edition=m.edition COLLATE NOCASE
            JOIN roots a ON a.id=m.rootId JOIN roots b ON b.id=other.rootId
            WHERE a.profile=$p0 AND b.profile=$p0 AND a.id=$p1 AND b.id<>a.id AND m.policy=1 AND other.policy=2
            """, profile, id)! > 0)
            throw new InvalidOperationException("Reassign alternative editions in other roots before deleting their selected catalog.");
        Execute(db, "DELETE FROM roots WHERE profile=$p0 AND id=$p1", profile, id);
    }

    public void Prioritize(long profile, long id)
    {
        using var db = Open();
        Execute(db, """
            UPDATE roots AS r SET priority=(SELECT min(priority)-1 FROM roots WHERE profile=$p0 AND kind=r.kind)
            WHERE profile=$p0 AND id=$p1
            """, profile, id);
    }
}
