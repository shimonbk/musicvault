using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MusicVault;

public sealed partial class Vault
{
    static void UpgradeInterface(SqliteConnection db) => Execute(db, """
        BEGIN IMMEDIATE;
        CREATE TABLE ui_preferences(profile INTEGER REFERENCES profiles ON DELETE CASCADE,
            name TEXT NOT NULL,value TEXT NOT NULL);
        CREATE UNIQUE INDEX ix_preferences ON ui_preferences(ifnull(profile,0),name);
        PRAGMA user_version=7;
        COMMIT;
        """);

    public T? Preference<T>(string name, long? profile = null) where T : class
    {
        using var db = Open();
        if (Scalar(db, "SELECT value FROM ui_preferences WHERE profile IS $p0 AND name=$p1", (object?)profile ?? DBNull.Value, name) is not string json)
            return null;
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException) { return null; }
    }
    public void SavePreference<T>(string name, T value, long? profile = null)
    {
        using var db = Open();
        Execute(db, "INSERT OR REPLACE INTO ui_preferences VALUES($p0,$p1,$p2)", (object?)profile ?? DBNull.Value, name, JsonSerializer.Serialize(value));
    }

    public long DatabaseBytes() => new[] { path, path + "-wal", path + "-shm" }.Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0);
    public long ReferenceCount(long profile)
    {
        using var db = Open();
        return (long)Scalar(db, "SELECT count(*) FROM entries e JOIN roots r ON r.id=e.rootId WHERE r.profile=$p0", profile)!;
    }
}

public record SortKey(string Column, bool Descending = false);
public record MatchView(MatchFilter Filter = MatchFilter.All, string Query = "", string Folder = "", string Catalog = "",
    long Minimum = 0, long? Maximum = null, bool WithSource = false, SortKey[]? Sort = null, string Signature = "")
{
    public static bool Physical(MatchFilter filter) => filter is MatchFilter.Extras or MatchFilter.RepeatedFiles or MatchFilter.CollectionFiles or MatchFilter.FillFiles;
    public bool IsPhysical => Physical(Filter);
    public string Description => string.Join(" · ", new[]{Filter.ToString(),Query,Folder,Catalog,
        Minimum>0?$"≥ {Minimum:N0} B":"",Maximum is long max?$"≤ {max:N0} B":"",WithSource?"With source":"",Signature}.Where(x => !string.IsNullOrEmpty(x)));
}

public sealed partial class MatchService
{
    public Vault Database => vault;
    public long ProfileId => profile;
    static string PhysicalWhere(MatchFilter filter) => filter switch
    {
        MatchFilter.Extras => "x.kind='Collection' AND x.used=0 AND x.reserved=0",
        MatchFilter.RepeatedFiles => "x.kind='Collection' AND x.duplicate=1",
        MatchFilter.FillFiles => "x.kind='Fills'",
        MatchFilter.CollectionFiles => "x.kind='Collection'",
        _ => throw new ArgumentException("Invalid physical filter.")
    };

    static string Order(MatchView view)
    {
        bool physical = view.IsPhysical;
        List<string> parts = [];
        foreach (var sort in view.Sort ?? [])
        {
            string field = sort.Column switch
            {
                "Destination" => physical ? "x.path" : "e.destination",
                "Status" => physical ? "f.status" : "m.status",
                "Size" => physical ? "f.size" : "e.bytes",
                "Actual" => physical ? "x.path" : "a.path",
                "Catalog" when !physical => "e.source",
                "Candidates" when !physical => "m.candidates",
                "Memberships" when !physical => "m.memberships",
                "ActualSize" => "f.size",
                "Flags" when !physical => "m.flags",
                _ => ""
            };
            if (field != "")
                parts.Add(field + " COLLATE NOCASE" + (sort.Descending ? " DESC" : " ASC"));
        }
        parts.Add(physical ? "x.id" : "m.entry");
        return string.Join(",", parts);
    }

    // Keep one result per supported filter for callers that open the explorer
    // without a dashboard. Use the same transaction's report token as the key.
    readonly System.Collections.Concurrent.ConcurrentDictionary<MatchFilter, (string Version, long Count)> counts = new();
    long IndexedCount(SqliteConnection db, SqliteTransaction tx, string version, MatchFilter filter, string clause)
    {
        if (version == "")
            return 0;
        if (CachedTotals(db, tx, version) is { } totals)
        {
            if (filter == MatchFilter.Verified)
                return totals.Verified;
            if (filter == MatchFilter.All)
                return totals.Required + totals.Unmapped;
        }
        if (counts.TryGetValue(filter, out var previous) && previous.Version == version)
            return previous.Count;
        long count = Execute(db, tx, "SELECT count(*)" + clause, profile);
        counts[filter] = (version, count);
        return count;
    }

    public sealed class Selection : IDisposable
    {
        readonly SqliteConnection db;
        readonly MatchService service;
        public MatchView View
        {
            get;
        }
        public string Version
        {
            get;
        }
        public string Created
        {
            get;
        }
        public long Count
        {
            get;
        }
        // For an unmodified indexed view the report version and ordered index
        // already identify the selected set. Keep only recent page boundaries.
        readonly string? indexed;
        readonly Dictionary<long, long> cursors = [];
        public string Label => $"{Count:N0} matching · {Created} · {Version[..Math.Min(8, Version.Length)]}";
        internal Selection(MatchService owner, SqliteConnection connection, MatchView view, long profile, CancellationToken token)
        {
            service = owner;
            db = connection;
            View = view;
            if (view.Minimum < 0 || view.Maximum < view.Minimum || !Enum.IsDefined(view.Filter))
                throw new ArgumentException("Invalid filter or byte range.");
            token.ThrowIfCancellationRequested();
            using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            db.CreateFunction<string, string, bool>("matches_text", (text, q) => text.Contains(q, StringComparison.OrdinalIgnoreCase), true);
            db.CreateFunction<string, string, bool>("below_folder", (path, folder) => path.StartsWith(folder, StringComparison.OrdinalIgnoreCase), true);
            using var tx = db.BeginTransaction(deferred: true);
            using (var cmd = Command(db, tx, "SELECT token,created FROM recovery_versions JOIN match_runs USING(profile) WHERE profile=$p0", profile))
            using (var r = cmd.ExecuteReader())
            {
                var found = r.Read();
                Version = found ? r.GetString(0) : "";
                Created = found ? r.GetString(1) + " UTC" : "No current snapshot";
            }
            if (view.Filter is MatchFilter.All or MatchFilter.Verified or MatchFilter.Unverified or MatchFilter.Offline or MatchFilter.Errors &&
                view.Sort is null or { Length: 0 } && (view with
                {
                    Sort = null
                }) == new MatchView(view.Filter))
            {
                indexed = " FROM match_results m WHERE m.profile=$p0 AND " + ExpectedWhere(view.Filter);
                Count = service.IndexedCount(db, tx, Version, view.Filter, indexed);
                token.ThrowIfCancellationRequested();
                tx.Commit();
                return;
            }
            Execute(db, tx, "CREATE TEMP TABLE selection(position INTEGER PRIMARY KEY,item INTEGER NOT NULL UNIQUE)");
            var query = view.IsPhysical ? $"""
                SELECT x.id FROM match_files x JOIN scan_files f ON f.id=x.id WHERE x.profile=$p0 AND {PhysicalWhere(view.Filter)}
                AND f.size BETWEEN $p1 AND $p2 AND ($p3='' OR matches_text(x.path,$p3))
                AND ($p4='' OR below_folder(x.path,$p4))
                AND ($p7='' OR EXISTS(SELECT 1 FROM file_hashes h WHERE h.file=x.id
                    AND h.algorithm||':'||hex(h.digest)||':'||f.size=$p7))
                """ : $"""
                SELECT m.entry FROM match_results m JOIN entries e ON e.id=m.entry
                LEFT JOIN match_files a ON a.id=m.actual LEFT JOIN scan_files f ON f.id=m.actual
                WHERE m.profile=$p0 AND {ExpectedWhere(view.Filter)} AND e.bytes BETWEEN $p1 AND $p2
                AND ($p4='' OR below_folder(e.destination,$p4)) AND ($p6=0 OR m.chosen IS NOT NULL)
                AND ($p3='' OR matches_text(e.destination,$p3) OR matches_text(e.filename,$p3) OR matches_text(e.source,$p3)
                     OR EXISTS(SELECT 1 FROM required_entries b WHERE b.profile=m.profile AND e.lookup<>'' AND b.lookup=e.lookup AND matches_text(b.source,$p3)))
                AND ($p5='' OR matches_text(e.source,$p5) OR EXISTS(SELECT 1 FROM required_entries b WHERE b.profile=m.profile
                     AND e.lookup<>'' AND b.lookup=e.lookup AND matches_text(b.source,$p5)))
                """;
            Execute(db, tx, "INSERT INTO selection(item) " + query + " ORDER BY " + Order(view), profile, view.Minimum, view.Maximum ?? long.MaxValue,
                view.Query, view.Folder, view.Catalog, view.WithSource, view.Signature);
            Count = Execute(db, tx, "SELECT count(*) FROM selection");
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        public void Check()
        {
            using var cmd = Command(db, null, "SELECT token FROM recovery_versions JOIN match_runs USING(profile) WHERE profile=$p0", service.ProfileId);
            if ((cmd.ExecuteScalar() as string ?? "") != Version)
                throw new IOException("The report changed. Refresh the selection.");
        }
        public List<MatchRow> Page(long after, CancellationToken token = default)
        {
            Check();
            token.ThrowIfCancellationRequested();
            using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
            if (after < 0)
                throw new ArgumentOutOfRangeException(nameof(after));
            if (after >= Count)
                return [];
            if (indexed == null)
                return service.ReadPage(db, View.Filter, "", after, 150, true);
            long cursor = 0;
            if (after > 0 && !cursors.TryGetValue(after, out cursor))
                cursor = Execute(db, null, "SELECT m.entry" + indexed + " ORDER BY m.entry LIMIT 1 OFFSET $p1", service.ProfileId, after - 1);
            var rows = service.ReadPage(db, View.Filter, "", cursor, 150, false);
            if (cursors.Count >= 128)
                cursors.Remove(cursors.Keys.First());
            if (rows.Count > 0)
                cursors[after + rows.Count] = rows[^1].Id;
            Check();
            return rows;
        }
        public IEnumerable<long> Ids(CancellationToken token)
        {
            Check();
            token.ThrowIfCancellationRequested();
            using var cmd = indexed == null ? Command(db, null, "SELECT item FROM selection ORDER BY position") :
                Command(db, null, "SELECT m.entry" + indexed + " ORDER BY m.entry", service.ProfileId);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                token.ThrowIfCancellationRequested();
                yield return r.GetInt64(0);
            }
            r.Close();
            Check();
        }
        public void Dispose() => db.Dispose();
    }
    public Selection Select(MatchView view, CancellationToken token = default)
    {
        var db = vault.Open();
        try
        {
            return new Selection(this, db, view, profile, token);
        }
        catch { db.Dispose(); token.ThrowIfCancellationRequested(); throw; }
    }

    public List<string> Children(MatchFilter filter, string prefix, string after = "", CancellationToken token = default)
    {
        using var db = vault.Open();
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        db.CreateFunction<string, string>("child", path =>
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return "";
            int end = path.IndexOf('\\', prefix.Length);
            if (prefix == "" && path.StartsWith(@"\\"))
            {
                try
                {
                    return Path.GetPathRoot(path) ?? "";
                }
                catch (ArgumentException) { return ""; }
            }
            return end < 0 ? "" : path[..(end + 1)];
        }, true);
        var sql = MatchView.Physical(filter) ? $"SELECT child(x.path) AS node FROM match_files x WHERE x.profile=$p0 AND {PhysicalWhere(filter)}" :
            $"SELECT child(e.destination) AS node FROM match_results m JOIN entries e ON e.id=m.entry WHERE m.profile=$p0 AND {ExpectedWhere(filter)}";
        using var cmd = Command(db, null, "SELECT DISTINCT node FROM (" + sql + ") WHERE node>$p1 ORDER BY node LIMIT 101", profile, after);
        using var reader = cmd.ExecuteReader();
        List<string> children = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            children.Add(reader.GetString(0));
        }
        return children;
    }
    public List<string> DuplicateGroups(string after = "", CancellationToken token = default)
    {
        using var db = vault.Open();
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var cmd = Command(db, null, """
            SELECT h.algorithm||':'||hex(h.digest)||':'||f.size AS signature FROM match_files x JOIN scan_files f ON f.id=x.id
            JOIN file_hashes h ON h.file=f.id WHERE x.profile=$p0 AND x.kind='Collection' AND x.duplicate=1
            AND signature>$p1 GROUP BY h.algorithm,h.digest,f.size HAVING count(*)>1 ORDER BY signature LIMIT 101
            """, profile, after);
        using var reader = cmd.ExecuteReader();
        List<string> groups = [];
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            groups.Add(reader.GetString(0));
        }
        return groups;
    }
}
