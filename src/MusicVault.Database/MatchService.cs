using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed record MatchTotals(string Created, long Raw, long Required, long Verified, long Missing, long Mismatched,
    long Correctable, long Fills, long Unresolved, long Ambiguous, long Duplicates, long Extras, long Unmapped, long Recoverable, long RepeatedFiles, string Coverage)
{
    public string Completeness => Required == 0 ? "No mapped destinations" : $"{Verified:N0} / {Required:N0} verified ({(double)Verified / Required:P1})";
}

public sealed record MatchRow(long Id, string Destination, string Status, string Flags, long Size, string Digests, string Actual,
    string Source, long Candidates, long Memberships, string Preview, string Evidence, string Catalog, long? ActualSize, string ActualHashes,
    bool Manual, long? Choice);

public sealed partial class MatchService(Vault vault, long profile)
{
    public Vault.RecoveryService Recovery => new(vault, profile);
    sealed record Coverage(StorageRoot Root, long Job, string State);
    static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue("$p" + i, args[i]);
        return cmd;
    }

    static long Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params object[] args)
    {
        using var cmd = Command(db, tx, sql, args);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    // Commands are private to one run. Readers close before a statement is rebound.
    sealed class Statements(SqliteConnection db, SqliteTransaction? tx) : IDisposable
    {
        readonly Dictionary<string, SqliteCommand> prepared = [];
        public SqliteCommand Bind(string sql, params object[] values)
        {
            if (!prepared.TryGetValue(sql, out var command))
            {
                command = Command(db, tx, sql, values);
                prepared.Add(sql, command);
            }
            else
                for (int i = 0; i < values.Length; i++)
                    command.Parameters[i].Value = values[i];
            return command;
        }
        public void Dispose()
        {
            foreach (var cmd in prepared.Values)
                cmd.Dispose();
        }
    }

    static string Fold(string path) => path.Normalize().ToUpperInvariant();

    List<Coverage> Index(SqliteConnection db, SqliteTransaction tx, List<StorageRoot> roots, List<string> notes, CancellationToken token)
    {
        var coverage = new List<Coverage>();
        db.CreateFunction<string, string>("fold_path", Fold, true);
        foreach (var root in roots.Where(r => r.Kind != RootKind.Catalog))
        {
            token.ThrowIfCancellationRequested();
            string state = "Unverified", identity = "", ended = "";
            long job = 0;
            var snapshots = new List<(long Id, ScanOptions Options)>();
            using (var cmd = Command(db, tx, """
                SELECT j.id,j.identity,j.ended,j.state,j.config,coalesce(h.job,0)
                FROM scan_jobs j LEFT JOIN scan_heads h ON h.rootId=j.rootId
                WHERE j.rootId=$p0 AND j.id>=coalesce(h.job,0) ORDER BY j.id
                """, root.Id))
            using (var r = cmd.ExecuteReader())
            {
                while (r.Read())
                {
                    token.ThrowIfCancellationRequested();
                    job = r.GetInt64(5);
                    var status = r.GetString(3);
                    if (status != "Completed")
                    {
                        state = status is "Partial" or "Failed" ? "Access error" : "Unverified";
                        snapshots.Clear();
                        notes.Add($"{root.Path} · job {r.GetInt64(0)} {status}. Run a complete scan to refresh coverage.");
                        continue;
                    }
                    if (r.GetInt64(0) == job)
                        state = "Ready";
                    identity = r.GetString(1);
                    ended = r.GetString(2);
                    snapshots.Add((r.GetInt64(0), JsonSerializer.Deserialize<ScanOptions>(r.GetString(4))!));
                }
            }
            try
            {
                if (!Directory.Exists(root.Path))
                    state = "Offline";
                else if (identity != "" && ScanFiles.RootIdentity(root.Path) != identity)
                    state = "Offline";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                state = "Access error";
            }
            coverage.Add(new(root, job, state));
            var prefix = root.Path.TrimEnd('\\') + "\\";
            notes.Add($"{root.Kind}  {root.Path}  ·  {state}" + (job == 0 ? "  ·  no complete index" : $"  ·  base job {job}") +
                (ended == "" ? "" : $"  ·  last indexed {ended} UTC"));
            if (state is "Offline" or "Access error")
                continue;
            foreach (var (id, config) in snapshots)
            {
                token.ThrowIfCancellationRequested();
                if (id != job)
                {
                    notes.Add($"Scoped update {id} · {config.Mode} · {config.Relative} {config.CatalogScope}");
                    if (config.Relative != "" && config.Exclude == "" && !config.SkipHidden && config.CatalogRoot == 0)
                    {
                        string path = ScanFiles.Resolve(root.Path, config.Relative).TrimEnd('\\');
                        Execute(db, tx, """
                            DELETE FROM match_files WHERE profile=$p0 AND id IN
                            (SELECT f.id FROM scan_files f JOIN scan_jobs j ON j.id=f.job WHERE j.rootId=$p1)
                            AND (path=$p2 OR substr(path,1,length($p2)+1)=$p2||'\')
                            """, profile, root.Id, path);
                    }
                }
                Execute(db, tx, """
                    INSERT INTO match_files(id,profile,path,folded,kind,priority)
                    SELECT f.id,$p0,$p1||f.relative,fold_path($p1||f.relative),$p2,$p3
                    FROM scan_files f WHERE f.job=$p4
                    ON CONFLICT(profile,path) DO UPDATE SET id=excluded.id
                    WHERE match_files.id IN (SELECT sf.id FROM scan_files sf JOIN scan_jobs sj ON sf.job=sj.id WHERE sj.rootId=$p5)
                    """, profile, prefix, root.Kind.ToString(), root.Priority, id, root.Id);
            }
        }
        return coverage;
    }

    const string ObservationSql = """
        SELECT x.id,x.path,f.size,coalesce((SELECT group_concat(h.algorithm||':'||hex(h.digest),'; ')
        FROM file_hashes h WHERE h.file=f.id AND h.version=$version),''),x.kind,x.priority,
        f.status,f.job,x.reserved FROM
        """;

    IEnumerable<Observation> Observations(SqliteConnection db, SqliteTransaction? tx, string condition, params object[] args)
    {
        using var local = new Statements(db, tx);
        foreach (var row in ReadFiles(local, "match_files x JOIN scan_files f ON f.id=x.id " + condition, args))
            yield return row;
    }

    IEnumerable<Observation> ReadFiles(Statements statements, string from, params object[] args)
    {
        var cmd = statements.Bind(ObservationSql + " " + from, args);
        if (!cmd.Parameters.Contains("$version"))
            cmd.Parameters.AddWithValue("$version", Checksums.Version);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            yield return new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4),
                r.GetInt64(5), r.GetString(6), r.GetInt64(7), r.GetBoolean(8));
    }

    IEnumerable<Candidate> Discover(Statements statements, MatchPolicy policy, CancellationToken token)
    {
        if (!policy.Resolved)
            yield break;
        foreach (var entry in ArchiveCandidates(statements, policy))
        {
            token.ThrowIfCancellationRequested();
            if (policy.Evaluate(entry) is { } archive)
                yield return archive;
        }
        foreach (var file in ReadFiles(statements, """
            file_hashes a INDEXED BY ix_hash_find CROSS JOIN match_files x ON x.id=a.file
            JOIN scan_files f ON f.id=x.id WHERE x.profile=$p0 AND a.algorithm=$p1 AND a.digest=$p2 AND a.version=$version
            """, profile, policy.Anchor, Convert.FromHexString(policy.Digest)))
        {
            token.ThrowIfCancellationRequested();
            if (policy.Evaluate(file) is { } candidate)
                yield return candidate;
        }
    }

    const string TargetSql = """
        SELECT e.id,e.destination,e.bytes,e.digests,e.lookup,e.source,g.members,g.conflict,
           g.offline,g.suggested,coalesce(json_extract(nullif(m.settings,''),'$.options.CaseSensitive'),0),
           coalesce(json_extract(nullif(m.settings,''),'$.options.Normalize'),1)
        FROM grouped g JOIN entries e ON e.id=g.entry JOIN manifests m ON m.id=e.manifest
        """;

    static Expectation ReadTarget(SqliteDataReader r) => new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3),
        r.GetString(4), r.GetString(5), r.GetInt64(6), r.GetBoolean(7), r.GetBoolean(8), r.GetBoolean(9), r.GetBoolean(10), r.GetBoolean(11));

    // Reconcile complementary checksum columns without collapsing memberships or accepting
    // a contradictory size, path spelling, or algorithm value.
    Expectation Reconcile(SqliteConnection db, SqliteTransaction tx, Expectation target, CancellationToken token)
    {
        if (!target.Conflict || target.Lookup == "")
            return target;
        var merged = new SortedDictionary<string, string>(StringComparer.Ordinal);
        using var cmd = Command(db, tx, "SELECT destination,bytes,digests FROM required_entries WHERE profile=$p0 AND lookup=$p1", profile, target.Lookup);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            token.ThrowIfCancellationRequested();
            if (r.GetString(0) != target.Destination || r.GetInt64(1) != target.Bytes)
                return target;
            var hashes = MatchPolicy.Parse(r.GetString(2));
            if (hashes.Count == 0 || hashes.ContainsKey("?"))
                return target;
            foreach (var (key, digest) in hashes)
            {
                if (merged.TryGetValue(key, out var prior) && prior != digest)
                    return target;
                merged[key] = digest;
            }
        }
        return target with
        {
            Conflict = false,
            Digests = string.Join("; ", merged.Select(pair => pair.Key + ":" + pair.Value))
        };
    }

    static string CoverageState(Statements statements, List<Coverage> roots, string destination)
    {
        var owner = roots.Where(r => r.Root.Kind == RootKind.Collection && ScanFiles.IsUnder(r.Root.Path, destination))
            .OrderByDescending(r => r.Root.Path.Length).FirstOrDefault();
        if (owner == null)
            return "Unverified";
        if (owner.State != "Ready")
            return owner.State;
        var relative = Path.GetRelativePath(owner.Root.Path, destination);
        if (statements.Bind("""
            SELECT 1 FROM scan_events WHERE job=$p0 AND
              ($p1=relative COLLATE NOCASE OR substr($p1,1,length(relative)+1)=relative||'\' COLLATE NOCASE) LIMIT 1
            """, owner.Job, relative).ExecuteScalar() != null)
            return "Unverified";
        return "Missing";
    }

    public MatchTotals Run(MatchOptions options, CancellationToken token = default, Action<long>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        if (options.Policy == DigestPolicy.Selected && string.IsNullOrWhiteSpace(options.Selected))
            throw new ArgumentException("Enter the required algorithm IDs.");
        var roots = vault.Roots(profile);
        using var db = vault.Open();
        using (var settings = Command(db, null, "PRAGMA cache_size=-65536; PRAGMA temp_store=FILE;"))
            settings.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        try
        {
            Execute(db, tx, "DELETE FROM match_runs WHERE profile=$p0", profile);
            Execute(db, tx, """
                INSERT INTO match_runs(profile,options,raw,coverage)
                SELECT $p0,$p1,count(*),'' FROM entries e JOIN roots r ON e.rootId=r.id WHERE r.profile=$p0
                """, profile, JsonSerializer.Serialize(options));
            List<string> notes = [];
            var coverage = Index(db, tx, roots, notes, token);
            CheckArchives(db, tx, notes, token);
            var incomplete = Execute(db, tx, """
                SELECT count(*) FROM manifests m JOIN roots r ON r.id=m.rootId
                WHERE r.profile=$p0 AND m.policy<>2 AND (m.available=0 OR m.settings='')
                """, profile);
            if (incomplete > 0 || roots.Any(r => r.Kind == RootKind.Catalog && !Directory.Exists(r.Path)))
                notes.Add("Catalog coverage incomplete or offline. Extras are provisional.");
            if (Execute(db, tx, "SELECT count(*) FROM required_entries WHERE profile=$p0 AND lookup<>''", profile) == 0)
                notes.Add("No mapped catalog rows. Extras are provisional.");
            Execute(db, tx, "UPDATE match_runs SET coverage=$p1 WHERE profile=$p0", profile, string.Join(Environment.NewLine, notes));
            Execute(db, tx, """
                CREATE TEMP TABLE referenced(id INTEGER PRIMARY KEY);
                CREATE TEMP TABLE grouped(entry INTEGER PRIMARY KEY,members INTEGER,conflict INTEGER,offline INTEGER,suggested INTEGER);
                INSERT INTO grouped
                SELECT min(e.id),count(*),count(DISTINCT e.bytes||':'||e.digests)>1 OR count(DISTINCT e.destination)>1,
                  min(m.available)=0,max(instr(e.status,'Suggested'))>0
                FROM required_entries e JOIN manifests m ON m.id=e.manifest WHERE e.profile=$p0
                GROUP BY CASE WHEN e.lookup='' THEN e.id ELSE e.lookup END;
                UPDATE match_files SET reserved=1 WHERE profile=$p0 AND kind='Collection' AND folded IN
                  (SELECT fold_path(destination) FROM required_entries WHERE profile=$p0 AND lookup<>'');
                """, profile);
            using var statements = new Statements(db, tx);
            long cursor = 0, total = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                List<Expectation> batch = [];
                using (var cmd = Command(db, tx, TargetSql + " WHERE g.entry>$p0 ORDER BY g.entry LIMIT 256", cursor))
                using (var r = cmd.ExecuteReader())
                    while (r.Read())
                        batch.Add(ReadTarget(r));
                if (batch.Count == 0)
                    break;
                foreach (var target in batch)
                {
                    token.ThrowIfCancellationRequested();
                    Classify(statements, coverage, Reconcile(db, tx, target, token), options, token);
                    cursor = target.Entry;
                    total++;
                }
                progress?.Invoke(total);
            }
            token.ThrowIfCancellationRequested();
            Execute(db, tx, """
                UPDATE match_files SET used=1 WHERE id IN (SELECT id FROM referenced);
                CREATE TEMP TABLE repeats AS
                  SELECT h.algorithm,h.digest,f.size FROM match_files x JOIN scan_files f ON f.id=x.id
                  JOIN file_hashes h ON h.file=x.id
                  WHERE x.profile=$p0 AND x.kind='Collection' AND h.version=$p1
                  GROUP BY h.algorithm,h.digest,f.size HAVING count(*)>1;
                UPDATE match_files SET duplicate=1 WHERE profile=$p0 AND kind='Collection' AND id IN
                  (SELECT h.file FROM repeats d JOIN file_hashes h ON h.algorithm=d.algorithm AND h.digest=d.digest
                  JOIN scan_files f ON f.id=h.file AND f.size=d.size WHERE h.version=$p1);
                """, profile, Checksums.Version);
            token.ThrowIfCancellationRequested();
            tx.Commit();
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
        return Totals()!;
    }

    void Classify(Statements statements, List<Coverage> roots, Expectation target, MatchOptions options, CancellationToken token)
    {
        var policy = new MatchPolicy(target, options);
        var flags = new List<string>();
        if (target.Unavailable)
            flags.Add("Catalog unavailable");
        if (target.Suggested)
            flags.Add("Review mapping");
        if (target.Lookup == "")
            flags.Add("Unmapped");
        if (!policy.Resolved)
            flags.Add("Check required digests or mapping");
        var direct = target.Lookup.Length == 0 ? [] : ReadFiles(statements,
            "match_files x JOIN scan_files f ON f.id=x.id WHERE x.profile=$p0 AND x.kind='Collection' AND x.folded=$p1 ORDER BY x.path=$p2 DESC",
            profile, Fold(target.Destination), target.Destination)
            .Where(f => string.Equals(target.Normalize ? f.Path.Normalize() : f.Path,
                target.Normalize ? target.Destination.Normalize() : target.Destination,
                target.Sensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        var actual = direct.FirstOrDefault();
        bool conflict = target.Conflict || direct.Length > 1;
        string state = target.Lookup == "" || actual != null ? "Unverified" : CoverageState(statements, roots, target.Destination);
        if (actual != null)
        {
            var verification = policy.Verify(actual);
            state = verification.State;
            flags.Add(verification.Evidence);
        }
        bool missing = state == "Missing";
        if (missing)
            flags.Add("Absent at destination");
        if (!policy.Resolved && state == "Missing")
            state = "Unverified";
        var summary = new CandidateSummary(policy);
        foreach (var candidate in Discover(statements, policy, token))
        {
            summary.Add(candidate);
            if (candidate.Source == "Collection" && !candidate.ReviewOnly)
                statements.Bind("INSERT OR IGNORE INTO referenced VALUES($p0)", candidate.File.Id).ExecuteNonQuery();
        }
        if (policy.Resolved)
            flags.Add("Required " + policy.Required);
        bool mismatch = state is "Size mismatch" or "Checksum mismatch";
        if (mismatch)
            flags.Add("Destination " + state.ToLowerInvariant());
        if (summary.Compatible > 1)
            flags.Add("Duplicate candidates");
        if (summary.Fill)
            flags.Add("Fill available");
        if (summary.Review)
            flags.Add("Review-only evidence");
        if (summary.Ambiguous)
            flags.Add("Ambiguous content");
        if (conflict)
            state = "Conflict";
        else if (summary.Ambiguous)
            state = "Ambiguous";
        else if (missing && policy.Resolved && summary.Correction is { } correction)
            state = correction.Action;
        var blocked = conflict || summary.Ambiguous || !policy.Resolved || target.Unavailable ||
            state is "Access error" or "Offline" or "Unverified";
        var best = blocked || state == "Verified" ? null : summary.Best;
        bool correctable = !blocked && summary.Correction != null && state != "Verified";
        if (correctable)
            flags.Add("Correction available");
        if (best?.File.Reserved == true && best.File.Id != actual?.Id)
            flags.Add("Source required elsewhere");
        var proposed = best == null ? "" : Proposal(best, actual);
        statements.Bind("""
            INSERT INTO match_results(entry,profile,status,flags,memberships,actual,chosen,candidates,missing,
                correction,fills,duplicate,ambiguous,unresolved,preview,evidence,mismatch,recoverable)
            VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6,$p7,$p8,$p9,$p10,$p11,$p12,$p13,$p14,$p15,$p16,$p17)
            """, target.Entry, profile, state, string.Join(" · ", flags), target.Memberships, (object?)actual?.Id ?? DBNull.Value,
                (object?)best?.File.Id ?? DBNull.Value, summary.Count, missing, correctable, summary.Fill, summary.Compatible > 1,
                conflict || summary.Ambiguous, state != "Verified" && best == null, proposed, JsonSerializer.Serialize(target), mismatch, best != null && summary.Fill).ExecuteNonQuery();
    }

    static string Proposal(Candidate candidate, Observation? actual)
    {
        if (candidate.ReviewOnly)
            return "Review only";
        var action = candidate.File.Reserved && !candidate.ExactPath && candidate.File.Id != actual?.Id
            ? "Copy • keep required source" : candidate.Action;
        action = action switch
        {
            "Fill" => "Restore",
            "Renamed" => "Rename",
            "Misplaced" => "Move",
            _ => action
        };
        if (actual != null && actual.Id != candidate.File.Id)
            action = "Back up existing file first · " + action;
        return action + " from " + candidate.Path;
    }
}
