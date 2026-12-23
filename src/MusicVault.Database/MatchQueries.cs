using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MusicVault;

public record CatalogScore(long Id, string Source, string Group, Edition Policy, long Rows, long Verified);
public record CatalogMembership(long Id, string Text);
public enum MatchFilter
{
    All, Verified, Missing, Mismatched, Correctable, Fills, Duplicates, Ambiguous, Unverified, Unresolved,
    Offline, Errors, Extras, RepeatedFiles, Recoverable, CollectionFiles, FillFiles
}

public sealed partial class Vault
{
    // Keep only the most recently requested profile. Validate against the report
    // token on every read, including after restore, re-scan and source changes.
    internal sealed record SummaryCache(long Profile, string Version, MatchTotals Totals);
    internal volatile SummaryCache? LastSummary;
}

public sealed partial class MatchService
{
    const string SummaryKey = "match-summary-v1";

    MatchTotals? CachedTotals(SqliteConnection db, SqliteTransaction tx, string key)
    {
        if (vault.LastSummary is { } previous && previous.Profile == profile && previous.Version == key)
            return previous.Totals;
        using var lookup = Command(db, tx, "SELECT value FROM ui_preferences WHERE profile=$p0 AND name=$p1", profile, SummaryKey);
        if (lookup.ExecuteScalar() is not string json)
            return null;
        try
        {
            var saved = JsonSerializer.Deserialize<Vault.SummaryCache>(json);
            if (saved?.Profile != profile || saved.Version != key || saved.Totals == null)
                return null;
            vault.LastSummary = saved;
            return saved.Totals;
        }
        catch (JsonException) { return null; }
    }

    public MatchTotals? Totals()
    {
        using var db = vault.Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var version = Command(db, tx, "SELECT token FROM recovery_versions JOIN match_runs USING(profile) WHERE profile=$p0", profile);
        if (version.ExecuteScalar() is not string key)
            return null;
        if (CachedTotals(db, tx, key) is { } cached)
            return cached;
        var totals = CalculateTotals(db, tx);
        tx.Commit();
        if (totals != null)
        {
            var summary = new Vault.SummaryCache(profile, key, totals);
            vault.LastSummary = summary;
            // Avoid upgrading the read snapshot or overwriting a newer report.
            // Cache failures must not make a committed comparison appear to fail.
            try
            {
                using var save = Command(db, null, """
                    INSERT OR REPLACE INTO ui_preferences
                    SELECT profile,$p1,$p2 FROM recovery_versions JOIN match_runs USING(profile)
                    WHERE profile=$p0 AND token=$p3
                    """, profile, SummaryKey, JsonSerializer.Serialize(summary), key);
                save.CommandTimeout = 1;
                save.ExecuteNonQuery();
            }
            catch (SqliteException) { }
        }
        return totals;
    }

    MatchTotals? CalculateTotals(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = Command(db, tx, """
            SELECT s.created,s.raw,count(CASE WHEN e.lookup<>'' THEN 1 END),sum(m.status='Verified'),sum(m.missing),
              sum(m.mismatch),sum(m.correction),sum(m.fills),sum(m.unresolved),
              sum(m.ambiguous),sum(m.duplicate),
              (SELECT count(*) FROM match_files WHERE profile=s.profile AND kind='Collection' AND used=0 AND reserved=0),
              sum(e.lookup=''),sum(m.recoverable),(SELECT count(*) FROM match_files WHERE profile=s.profile AND duplicate=1),s.coverage FROM match_runs s
              LEFT JOIN match_results m ON m.profile=s.profile LEFT JOIN entries e ON e.id=m.entry
              WHERE s.profile=$p0 GROUP BY s.profile
            """, profile);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return null;
        long Number(int column) => r.IsDBNull(column) ? 0 : r.GetInt64(column);
        return new(r.GetString(0), Number(1), Number(2), Number(3), Number(4), Number(5), Number(6), Number(7),
            Number(8), Number(9), Number(10), Number(11), Number(12), Number(13), Number(14), r.GetString(15));
    }

    public MatchOptions Settings()
    {
        using var db = vault.Open();
        using var cmd = Command(db, null, "SELECT options FROM match_runs WHERE profile=$p0", profile);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<MatchOptions>(json)! : new();
    }

    public List<MatchRow> Page(MatchFilter filter = MatchFilter.All, string search = "", long after = 0, int size = 150)
    {
        if (size is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(size));
        using var db = vault.Open();
        return ReadPage(db, filter, search, after, size, false);
    }

    List<MatchRow> ReadPage(SqliteConnection db, MatchFilter filter, string search, long after, int size, bool snapshot)
    {
        db.CreateFunction<string, string, bool>("contains_text", (a, b) => a.Contains(b, StringComparison.OrdinalIgnoreCase), true);
        List<MatchRow> rows = [];
        if (MatchView.Physical(filter))
        {
            var condition = PhysicalWhere(filter);
            var sequence = snapshot ? "s.position" : "x.id";
            var link = snapshot ? "JOIN selection s ON s.item=x.id" : "";
            foreach (var file in Observations(db, null, $"""
                {link} WHERE x.profile=$p0 AND {sequence}>$p1 AND {condition}
                  AND ($p2='' OR contains_text(x.path,$p2)) ORDER BY {sequence} LIMIT $p3
                """, profile, after, search, size))
                rows.Add(new(file.Id, file.Path, filter switch
                {
                    MatchFilter.Extras => "Extra",
                    MatchFilter.RepeatedFiles => "Duplicate signature",
                    _ => file.Kind
                },
                    filter switch
                    {
                        MatchFilter.Extras => "Provisional • check catalog coverage",
                        MatchFilter.RepeatedFiles => "Same size and at least one matching digest • review",
                        _ => file.Evidence
                    },
                    file.Bytes, file.Digests, file.Path, "", 0, 0, "", $"Scan {file.Job} · {file.Evidence}", "", file.Bytes, file.Digests, false, null));
            return rows;
        }
        var where = ExpectedWhere(filter);
        var position = snapshot ? "s.position" : "m.entry";
        var join = snapshot ? "JOIN selection s ON s.item=m.entry" : "";
        return Destinations(db, search, after, size, where, position, join);
    }
    static string ExpectedWhere(MatchFilter filter) => filter switch
    {
        MatchFilter.Verified => "m.status='Verified'",
        MatchFilter.Missing => "m.missing=1",
        MatchFilter.Mismatched => "m.mismatch=1",
        MatchFilter.Recoverable => "m.recoverable=1",
        MatchFilter.Correctable => "m.correction=1",
        MatchFilter.Fills => "m.fills=1",
        MatchFilter.Duplicates => "m.duplicate=1",
        MatchFilter.Ambiguous => "m.ambiguous=1",
        MatchFilter.Unverified => "m.status='Unverified'",
        MatchFilter.Unresolved => "m.unresolved=1",
        MatchFilter.Offline => "m.status='Offline'",
        MatchFilter.Errors => "m.status='Access error'",
        _ => "1"
    };
    List<MatchRow> Destinations(SqliteConnection db, string search, long after, int size, string where, string position, string join)
    {
        List<MatchRow> rows = [];
        using var cmd = Command(db, null, $"""
            SELECT m.entry,e.destination,m.status,m.flags,e.bytes,e.digests,coalesce(a.path,''),coalesce(c.path,(SELECT chain FROM archive_entries WHERE id=-m.chosen),''),
                m.candidates,m.memberships,m.preview,m.evidence,e.source,f.size,
                coalesce((SELECT group_concat(algorithm||':'||hex(digest)||' [job '||originJob||']','; ')
                    FROM file_hashes WHERE file=m.actual),''),m.manual,m.chosen
            FROM match_results m JOIN entries e ON e.id=m.entry
            LEFT JOIN match_files a ON a.id=m.actual LEFT JOIN match_files c ON c.id=m.chosen
            LEFT JOIN scan_files f ON f.id=m.actual
            {join} WHERE m.profile=$p0 AND {position}>$p1 AND {where} AND
                ($p2='' OR contains_text(e.destination,$p2) OR contains_text(e.filename,$p2) OR contains_text(e.source,$p2)
                OR EXISTS(SELECT 1 FROM required_entries b WHERE b.profile=m.profile AND b.lookup=e.lookup AND e.lookup<>'' AND contains_text(b.source,$p2)))
            ORDER BY {position} LIMIT $p3
            """, profile, after, search, size);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var target = JsonSerializer.Deserialize<Expectation>(r.GetString(11))!;
            rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4), target.Digests,
                r.GetString(6), r.GetString(7), r.GetInt64(8), r.GetInt64(9), r.GetString(10),
                target.Lookup == "" ? "No mapped destination" : target.Conflict ? "Catalog conflict" : $"{target.Memberships} memberships",
                r.GetString(12), r.IsDBNull(13) ? null : r.GetInt64(13), r.GetString(14), r.GetBoolean(15), r.IsDBNull(16) ? null : r.GetInt64(16)));
        }
        return rows;
    }

    static MatchPolicy Policy(SqliteConnection db, SqliteTransaction? tx, long profile, long entry)
    {
        using var cmd = Command(db, tx, """
            SELECT m.evidence,s.options FROM match_results m JOIN match_runs s ON s.profile=m.profile
            WHERE m.profile=$p0 AND m.entry=$p1
            """, profile, entry);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            throw new InvalidOperationException("The index changed. Run matching again.");
        return new(JsonSerializer.Deserialize<Expectation>(r.GetString(0))!, JsonSerializer.Deserialize<MatchOptions>(r.GetString(1))!);
    }

    public List<CatalogScore> Editions(long after = 0, CancellationToken token = default)
    {
        using var db = vault.Open();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        var options = Settings();
        using var cmd = Command(db, null, """
            SELECT m.id,r.path,m.source,m.edition,m.policy FROM manifests m JOIN roots r ON r.id=m.rootId
            JOIN match_runs s ON s.profile=r.profile
            WHERE r.profile=$p0 AND m.id>$p1 ORDER BY m.id LIMIT 100
            """, profile, after);
        List<CatalogScore> page = [];
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var id = reader.GetInt64(0);
            long rows = 0, verified = 0;
            using var files = Command(db, null, """
                SELECT e.id,e.destination,e.bytes,e.digests,e.lookup,e.status,f.size,
                  coalesce((SELECT group_concat(h.algorithm||':'||hex(h.digest),'; ') FROM file_hashes h
                    WHERE h.file=x.id AND h.version=$p2),'')
                FROM entries e LEFT JOIN match_files x ON x.profile=$p0 AND x.path=e.destination AND x.kind='Collection'
                  LEFT JOIN scan_files f ON f.id=x.id WHERE e.manifest=$p1
                """, profile, id, Checksums.Version);
            using var f = files.ExecuteReader();
            while (f.Read())
            {
                token.ThrowIfCancellationRequested();
                rows++;
                if (f.IsDBNull(6))
                    continue;
                var target = new Expectation(f.GetInt64(0), f.GetString(1), f.GetInt64(2), f.GetString(3), f.GetString(4),
                    reader.GetString(2), 1, false, false, f.GetString(5).Contains("Suggested"));
                var file = new Observation(0, target.Destination, f.GetInt64(6), f.GetString(7), "Collection", 0, "", 0);
                if (new MatchPolicy(target, options).Verify(file).State == "Verified")
                    verified++;
            }
            page.Add(new(id, Path.Combine(reader.GetString(1), reader.GetString(2)), reader.GetString(3),
                (Edition)reader.GetInt32(4), rows, verified));
        }
        return page;
    }

    public List<CatalogMembership> Memberships(long entry, long after = 0)
    {
        using var db = vault.Open();
        using var cmd = Command(db, null, """
            SELECT e.id,r.path,e.source,e.record,e.digests,e.bytes,e.destination
            FROM match_results m JOIN entries a ON m.entry=a.id JOIN required_entries e
            ON e.profile=m.profile AND ((a.lookup<>'' AND e.lookup=a.lookup) OR e.id=m.entry)
            JOIN roots r ON r.id=e.rootId WHERE m.entry=$p0 AND m.profile=$p1 AND e.id>$p2 ORDER BY e.id LIMIT 100
            """, entry, profile, after);
        using var reader = cmd.ExecuteReader();
        List<CatalogMembership> sources = [];
        while (reader.Read())
            sources.Add(new(reader.GetInt64(0), $"{Path.Combine(reader.GetString(1), reader.GetString(2))} · row {reader.GetInt64(3)} · {reader.GetInt64(5):N0} bytes · {reader.GetString(4)} · {reader.GetString(6)}"));
        return sources;
    }

    public List<Candidate> Candidates(long entry, Candidate? after = null, int size = 100, CancellationToken token = default)
    {
        if (size is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(size));
        using var db = vault.Open();
        var policy = Policy(db, null, profile, entry);
        var order = CandidateOrder.Instance;
        SortedSet<Candidate> page = new(order);
        using var statements = new Statements(db, null);
        foreach (var candidate in Discover(statements, policy, token))
        {
            if (after != null && order.Compare(candidate, after) <= 0)
                continue;
            page.Add(candidate);
            if (page.Count > size)
                page.Remove(page.Max!);
        }
        return page.ToList();
    }

    public void Choose(long entry, long file)
    {
        using var db = vault.Open();
        using var tx = db.BeginTransaction();
        var policy = Policy(db, tx, profile, entry);
        using var statements = new Statements(db, tx);
        var observed = file < 0 ? ArchiveCandidates(statements, policy).Single(x => x.Id == file) : Observations(db, tx, "WHERE x.profile=$p0 AND x.id=$p1", profile, file).Single();
        var choice = policy.Evaluate(observed);
        if (choice == null || choice.ReviewOnly || choice.ExactPath || policy.Target.Unavailable)
            throw new InvalidOperationException("Only a different source matching the size and all provided digests can be selected.");
        var direct = Observations(db, tx, "WHERE x.profile=$p0 AND x.id=(SELECT actual FROM match_results WHERE entry=$p1)", profile, entry).SingleOrDefault();
        Execute(db, tx, """
            UPDATE match_results SET chosen=$p0,manual=1,preview=$p1
              WHERE entry=$p2 AND profile=$p3 AND status NOT IN ('Verified','Conflict','Offline','Access error','Unverified')
            """, file, "Manual review · " + Proposal(choice, direct), entry, profile);
        if (Execute(db, tx, "SELECT changes()") == 0)
            throw new InvalidOperationException("This result does not permit a proposal.");
        tx.Commit();
    }
}
