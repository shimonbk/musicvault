using Microsoft.Data.Sqlite;
using System.Text.Json;
using System.Security.Cryptography;

namespace MusicVault;

public enum PasswordScope
{
    Archive, Folder, Root, Profile, Global
}
public record SecretInfo(long Id, string Scope, string Location)
{
    public override string ToString() => $"#{Id}  {Scope}  {Location}";
}
public record ArchiveRow(long Id, string Path, string State, string Format, long Size, string Crc, string Digests, string Detail, string Key);
public sealed partial class Vault
{
    static void UpgradeArchives(SqliteConnection db) => Execute(db, """
        BEGIN IMMEDIATE;
        CREATE TABLE archive_settings(profile INTEGER PRIMARY KEY REFERENCES profiles ON DELETE CASCADE,limits TEXT NOT NULL);
        CREATE TABLE archive_passwords(id INTEGER PRIMARY KEY,profile INTEGER REFERENCES profiles ON DELETE CASCADE,
            scope TEXT NOT NULL,location TEXT NOT NULL,secret BLOB NOT NULL);
        CREATE TABLE archive_sets(id INTEGER PRIMARY KEY AUTOINCREMENT,root INTEGER NOT NULL REFERENCES roots ON DELETE CASCADE,
            path TEXT NOT NULL,identity TEXT NOT NULL,volumes TEXT NOT NULL,fingerprint TEXT NOT NULL,state TEXT NOT NULL,
            version TEXT NOT NULL,checked TEXT DEFAULT CURRENT_TIMESTAMP,UNIQUE(root,path));
        CREATE TABLE archive_entries(id INTEGER PRIMARY KEY AUTOINCREMENT,container INTEGER NOT NULL REFERENCES archive_sets ON DELETE CASCADE,
            ordinal TEXT NOT NULL,chain TEXT NOT NULL,format TEXT NOT NULL,solid INTEGER NOT NULL,size INTEGER NOT NULL,packed INTEGER NOT NULL,
            crc TEXT NOT NULL,encrypted INTEGER NOT NULL,modified TEXT NOT NULL,state TEXT NOT NULL,digests TEXT NOT NULL,
            UNIQUE(container,ordinal));
        CREATE INDEX ix_archive_page ON archive_entries(container,id);
        CREATE INDEX ix_archive_crc ON archive_entries(crc,size);
        CREATE TABLE archive_hashes(entry INTEGER NOT NULL REFERENCES archive_entries ON DELETE CASCADE,
            algorithm TEXT NOT NULL,digest BLOB NOT NULL,PRIMARY KEY(entry,algorithm));
        CREATE INDEX ix_archive_find ON archive_hashes(algorithm,digest,entry);
        PRAGMA user_version=6;
        COMMIT;
        """);
    readonly Dictionary<(long, string), byte[]> sessionPasswords = [];
    public ArchiveService Archives(long profile) => new(this, profile);
    public sealed class ArchiveService(Vault vault, long profile)
    {
        string Data => Path.GetDirectoryName(vault.path)!;
        public List<StorageRoot> Roots => vault.Roots(profile).Where(x => x.Kind != RootKind.Catalog).ToList();
        public ArchiveLimits Settings()
        {
            using var db = vault.Open();
            return Scalar(db, "SELECT limits FROM archive_settings WHERE profile=$p0", profile) is string json ?
                JsonSerializer.Deserialize<ArchiveLimits>(json)! : new();
        }
        public void Configure(ArchiveLimits limits)
        {
            limits.Validate();
            if (limits.Temp != "" && Roots.Any(r => ScanFiles.IsUnder(r.Path, limits.Temp)))
                throw new IOException("Keep staging outside collection and fills roots.");
            using var probe = new ArchiveWorkspace(Data, limits, default);
            using var db = vault.Open();
            Execute(db, "INSERT OR REPLACE INTO archive_settings VALUES($p0,$p1)", profile, JsonSerializer.Serialize(limits));
            Execute(db, "DELETE FROM match_runs WHERE profile=$p0", profile);
        }
        public List<SecretInfo> Passwords()
        {
            using var db = vault.Open();
            using var cmd = Command(db, "SELECT id,scope,location FROM archive_passwords WHERE profile=$p0 OR profile IS NULL ORDER BY id DESC", profile);
            using var r = cmd.ExecuteReader();
            List<SecretInfo> result = [];
            while (r.Read())
                result.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2)));
            return result;
        }
        public void Remember(PasswordScope scope, string path, string password)
        {
            if (scope is PasswordScope.Profile or PasswordScope.Global)
                path = "";
            else if (!Roots.Any(r => ScanFiles.IsUnder(r.Path, path)))
                throw new IOException("Select a path inside a profile root.");
            using var db = vault.Open();
            Execute(db, "INSERT INTO archive_passwords(profile,scope,location,secret) VALUES($p0,$p1,$p2,$p3)",
                scope == PasswordScope.Global ? DBNull.Value : profile, scope.ToString(), path, LocalSecrets.Protect(password));
        }
        public void Forget(long id)
        {
            using var db = vault.Open();
            Execute(db, "DELETE FROM archive_passwords WHERE id=$p0 AND (profile=$p1 OR profile IS NULL)", id, profile);
        }
        internal List<string> Secrets(string path, string? transient = null)
        {
            List<string> list = [];
            if (vault.sessionPasswords.TryGetValue((profile, path), out var saved))
                list.Add(LocalSecrets.Read(saved));
            if (!string.IsNullOrEmpty(transient))
            {
                if (transient.Length > 512 || transient.IndexOfAny(['\r', '\n', '\0']) >= 0)
                    throw new IOException("Invalid password length or line break.");
                list.Insert(0, transient);
            }
            using var db = vault.Open();
            using var cmd = Command(db, """
                SELECT scope,location,secret FROM archive_passwords WHERE profile=$p0 OR profile IS NULL
                ORDER BY CASE scope WHEN 'Archive' THEN 1 WHEN 'Folder' THEN 2 WHEN 'Root' THEN 3 WHEN 'Profile' THEN 4 ELSE 5 END,
                length(location) DESC,id DESC
                """, profile);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var location = r.GetString(1);
                if (location != "" && !ScanFiles.IsUnder(location, path))
                    continue;
                try
                {
                    list.Add(LocalSecrets.Read((byte[])r[2]));
                }
                catch (CryptographicException) { throw new IOException("Re-enter saved archive passwords for this Windows user."); }
            }
            return list.Distinct().ToList();
        }
        public List<ArchiveRow> Page(long root, long container = 0, long after = 0, string search = "", string? parent = null)
        {
            using var db = vault.Open();
            using var cmd = Command(db, container == 0 ? """
                SELECT s.id,s.path,s.state,coalesce((SELECT format FROM archive_entries WHERE container=s.id LIMIT 1),''),
                  (SELECT count(*) FROM archive_entries WHERE container=s.id),'','',
                  s.checked||' UTC · '||json_array_length(s.volumes)||' volumes · '||s.fingerprint,''
                FROM archive_sets s JOIN roots r ON s.root=r.id WHERE r.profile=$p0 AND s.root=$p1 AND s.id>$p2
                AND instr(lower(s.path),lower($p3))>0 ORDER BY s.id LIMIT 150
                """ : """
                SELECT e.id,e.chain,CASE WHEN s.state='Changed' THEN 'Changed' ELSE e.state END,e.format,e.size,e.crc,
                  CASE WHEN s.state='Changed' THEN '' ELSE e.digests END,
                  'Ordinal '||e.ordinal||' · packed '||e.packed||' · solid '||e.solid||' · encrypted '||e.encrypted||' · '||e.modified,e.ordinal
                FROM archive_entries e JOIN archive_sets s ON e.container=s.id JOIN roots r ON s.root=r.id
                WHERE r.profile=$p0 AND s.root=$p1 AND e.id>$p2 AND instr(lower(e.chain),lower($p3))>0 AND s.id=$p4
                AND ($p5='*' OR (substr(e.ordinal,1,length($p5)+1)=$p5||'/' AND instr(substr(e.ordinal,length($p5)+2),'/')=0))
                ORDER BY e.id LIMIT 150
                """, profile, root, after, search, container, parent ?? "*");
            using var reader = cmd.ExecuteReader();
            List<ArchiveRow> rows = [];
            while (reader.Read())
                rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt64(4), reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8)));
            return rows;
        }

        public int Scan(long rootId, bool verify, CancellationToken token, string? selected = null, string? password = null,
            Action<string>? progress = null, bool force = false)
        {
            lock (recoveryLock)
            {
                if (!string.IsNullOrEmpty(password) && selected == null)
                    throw new IOException("Choose one archive for a session password.");
                var storage = Roots.Single(r => r.Id == rootId);
                var root = ProtectedFiles.Root(storage.Path);
                var algorithms = vault.Scans(profile).CatalogAlgorithms(token: token);
                var limits = Settings();
                string version = Checksums.Version + "|" + string.Join(",", algorithms) + "|" + JsonSerializer.Serialize(limits);
                using var db = vault.Open();
                using var control = new ScanControl();
                using var cancel = token.Register(control.Cancel);
                IEnumerable<string> Find()
                {
                    foreach (var item in ScanFiles.Walk(root.Path, Data, new(rootId, ScanMode.Quick, []), control))
                    {
                        if (item.Excluded)
                            continue;
                        if (item.Error != null)
                            throw new IOException("Incomplete archive coverage. " + item.Error);
                        if (ArchiveGroup.Container(item.Relative))
                            yield return ScanFiles.Resolve(root.Path, item.Relative);
                    }
                }
                // Sort by folder on disk so multipart grouping needs only one directory in memory.
                Execute(db, "CREATE TEMP TABLE discovered(folder TEXT,path TEXT,PRIMARY KEY(folder,path)) WITHOUT ROWID");
                Execute(db, "BEGIN");
                foreach (var file in Find())
                    Execute(db, "INSERT INTO discovered VALUES($p0,$p1)", Path.GetDirectoryName(file)!, file);
                Execute(db, "COMMIT");
                IEnumerable<ArchiveGroup> Groups()
                {
                    using var folders = Command(db, "SELECT DISTINCT folder FROM discovered ORDER BY folder");
                    using var dirs = folders.ExecuteReader();
                    while (dirs.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        using var files = Command(db, "SELECT path FROM discovered WHERE folder=$p0", dirs.GetString(0));
                        using var paths = files.ExecuteReader();
                        IEnumerable<string> FolderFiles()
                        {
                            while (paths.Read())
                            {
                                token.ThrowIfCancellationRequested();
                                yield return paths.GetString(0);
                            }
                        }
                        foreach (var group in ArchiveGroup.Group(FolderFiles()))
                            yield return group;
                    }
                }
                var groups = Groups();
                Execute(db, "CREATE TEMP TABLE seen(path TEXT PRIMARY KEY); BEGIN IMMEDIATE");
                int count = 0;
                foreach (var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    if (selected != null && !group.Files.Contains(selected, StringComparer.OrdinalIgnoreCase))
                        continue;
                    count++;
                    progress?.Invoke(group.Main);
                    Execute(db, "INSERT INTO seen VALUES($p0)", group.Main);
                    ArchiveVolume[] volumes = [];
                    string fingerprint = "";
                    ArchiveState state;
                    List<ArchiveEntry> entries = [];
                    try
                    {
                        using var work = new ArchiveWorkspace(Data, limits, token);
                        volumes = ArchiveGroup.Inspect(root, group, work.Token);
                        fingerprint = ArchiveGroup.Fingerprint(volumes);
                        if (!force && Scalar(db, "SELECT 1 FROM archive_sets WHERE root=$p0 AND path=$p1 AND fingerprint=$p2 AND version=$p3 AND state='Verified' AND identity=$p4",
                            rootId, group.Main, fingerprint, version, root.Identity) != null)
                            continue;
                        var staged = work.Stage(root, volumes);
                        entries = new ArchiveReader(new SevenZip()).Read(work, staged, group.Main, Secrets(group.Main, password), algorithms, verify);
                        state = entries.FirstOrDefault(x => x.State is not (ArchiveState.Verified or ArchiveState.Listed))?.State ??
                            (verify ? ArchiveState.Verified : ArchiveState.Listed);
                    }
                    catch (ArchiveError e) { state = e.State; }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested) { state = ArchiveState.LimitExceeded; }
                    catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
                    {
                        state = ArchiveState.Unavailable;
                    }
                    token.ThrowIfCancellationRequested();
                    if (state == ArchiveState.Verified && !string.IsNullOrEmpty(password))
                        vault.sessionPasswords[(profile, group.Main)] = LocalSecrets.Protect(password);
                    Execute(db, "DELETE FROM archive_sets WHERE root=$p0 AND path=$p1", rootId, group.Main);
                    var set = (long)Scalar(db, """
                        INSERT INTO archive_sets(root,path,identity,volumes,fingerprint,state,version) VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) RETURNING id
                        """, rootId, group.Main, root.Identity, JsonSerializer.Serialize(volumes), fingerprint, state.ToString(), version)!;
                    foreach (var e in entries)
                    {
                        token.ThrowIfCancellationRequested();
                        var m = e.Member;
                        var id = (long)Scalar(db, """
                            INSERT INTO archive_entries(container,ordinal,chain,format,solid,size,packed,crc,encrypted,modified,state,digests)
                            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11) RETURNING id
                            """, set, e.Key, e.Chain, e.Format, e.Solid, m.Size, m.Packed, m.Crc, m.Encrypted, m.Modified, e.State.ToString(), e.Digests)!;
                        if (e.State == ArchiveState.Verified)
                            foreach (var h in MatchPolicy.Parse(e.Digests))
                                Execute(db, "INSERT INTO archive_hashes VALUES($p0,$p1,$p2)", id, h.Key, Convert.FromHexString(h.Value));
                    }
                }
                if (selected == null)
                    Execute(db, "DELETE FROM archive_sets WHERE root=$p0 AND path NOT IN (SELECT path FROM seen)", rootId);
                else if (count == 0)
                    throw new IOException("Archive unavailable. Refresh this root.");
                token.ThrowIfCancellationRequested();
                Execute(db, "DELETE FROM match_runs WHERE profile=$p0", profile);
                Execute(db, "COMMIT");
                return count;
            }
        }

        internal ArchiveWorkspace Workspace(CancellationToken token) => new(Data, Settings(), token);
    }
}
