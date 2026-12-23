using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MusicVault;

public sealed record JobInfo(long Id, string Root, string Mode, string State, string Started, long Files, long Bytes, long Hits,
    long Errors, long Skipped, string Detail, string Config)
{
    public ScanOptions Options => JsonSerializer.Deserialize<ScanOptions>(Config)!;
}
public sealed record IndexedFile(long Id, string Path, long Size, string Status, string Digests);

public sealed partial class ScanService(Vault vault, long profile, string data)
{
    public Vault Database => vault;
    public long ProfileId => profile;
    public List<StorageRoot> Roots => vault.Roots(profile).Where(r => r.Kind != RootKind.Catalog).ToList();

    static SqliteCommand Cmd(SqliteConnection db, string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++)
            cmd.Parameters.AddWithValue("$p" + i, args[i]);
        return cmd;
    }

    static long Execute(SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = Cmd(db, sql, args);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public List<JobInfo> Jobs(long before = long.MaxValue)
    {
        using var db = vault.Open();
        using var cmd = Cmd(db, """
            SELECT j.id,r.path,j.mode,j.state,j.started,j.files,j.bytes,j.hits,j.errors,j.skipped,j.detail,j.config
            FROM scan_jobs j JOIN roots r ON r.id=j.rootId WHERE r.profile=$p0 AND j.id<$p1 ORDER BY j.id DESC LIMIT 100
            """, profile, before);
        using var r = cmd.ExecuteReader();
        List<JobInfo> jobs = [];
        while (r.Read())
            jobs.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
            r.GetInt64(5), r.GetInt64(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetString(10), r.GetString(11)));
        return jobs;
    }

    public long Active(long root)
    {
        using var db = vault.Open();
        return Execute(db, "SELECT h.job FROM scan_heads h JOIN roots r ON h.rootId=r.id WHERE r.profile=$p0 AND r.id=$p1", profile, root);
    }

    public List<IndexedFile> Page(long job, long after = 0, bool events = false)
    {
        using var db = vault.Open();
        var sql = events ? """
            SELECT f.id,f.relative,0,f.description,'' FROM scan_events f
            """ : """
            SELECT f.id,f.relative,f.size,f.status,coalesce((SELECT group_concat(algorithm||':'||hex(digest)||' [job '||originJob||']','  ')
                FROM file_hashes WHERE file=f.id),'') FROM scan_files f
            """;
        using var cmd = Cmd(db, sql + """

            JOIN scan_jobs j ON f.job=j.id JOIN roots r ON j.rootId=r.id
            WHERE r.profile=$p0 AND j.id=$p1 AND f.id>$p2 ORDER BY f.id LIMIT 250
            """, profile, job, after);
        using var r = cmd.ExecuteReader();
        List<IndexedFile> results = [];
        while (r.Read())
            results.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt64(2), r.GetString(3), r.GetString(4)));
        return results;
    }

    public string[] CatalogAlgorithms(long catalogRoot = 0, string scope = "", CancellationToken token = default)
    {
        using var db = vault.Open();
        using var cmd = Cmd(db, """
            SELECT digests FROM required_entries WHERE profile=$p0 AND ($p1=0 OR rootId=$p1)
            AND ($p2='' OR source=$p2 OR (substr($p2,-1)='\' AND substr(source,1,length($p2))=$p2 COLLATE NOCASE))
            """, profile, catalogRoot, scope);
        using var r = cmd.ExecuteReader();
        HashSet<string> ids = [];
        while (r.Read())
        {
            token.ThrowIfCancellationRequested();
            foreach (var digest in r.GetString(0).Split("; "))
            {
                var parts = digest.Split(':', 2);
                if (parts.Length != 2 || parts[0] == "?")
                    continue;
                var name = parts[0];
                if (name == "BLAKE2B" && parts[1].Length != 128 || name == "BLAKE2S" && parts[1].Length != 64)
                    name += "/" + (parts[1].Length * 4);
                ids.Add(name);
            }
        }
        return ids.Order().ToArray();
    }

    static Dictionary<string, CachedDigest> Cache(SqliteConnection db, long root, string relative, FileStamp stamp, long checkpoint)
    {
        if (stamp.Identity.EndsWith(":0000000000000000"))
            return [];
        using var cmd = Cmd(db, """
            SELECT h.algorithm,h.digest,j.id,h.originJob FROM scan_files f JOIN scan_jobs j ON j.id=f.job JOIN file_hashes h ON h.file=f.id
            WHERE j.rootId=$p0 AND f.relative=$p1 AND f.identity=$p2 AND f.size=$p3 AND f.created=$p4 AND f.modified=$p5
              AND h.version=$p6 AND (j.state='Completed' OR (j.id=$p7 AND j.state IN ('Cancelled','Partial','Interrupted'))) ORDER BY j.id DESC
            """, root, relative, stamp.Identity, stamp.Size, stamp.Created, stamp.Modified, Checksums.Version, checkpoint);
        using var r = cmd.ExecuteReader();
        Dictionary<string, CachedDigest> result = [];
        long? newest = null;
        while (r.Read())
        {
            newest ??= r.GetInt64(2);
            if (newest != r.GetInt64(2))
                break;
            result.TryAdd(r.GetString(0), new((byte[])r[1], r.GetInt64(3)));
        }
        return result;
    }

    static void Flush(SqliteConnection db, long job, List<ScanResult> batch)
    {
        if (batch.Count == 0)
            return;
        using var tx = db.BeginTransaction();
        using var file = Cmd(db, """
            INSERT INTO scan_files(job,relative,identity,size,created,modified,status)
              VALUES($p0,$p1,$p2,$p3,$p4,$p5,$p6) RETURNING id
            """, job, "", "", 0L, 0L, 0L, "");
        using var hash = Cmd(db, "INSERT INTO file_hashes VALUES($p0,$p1,$p2,$p3,$p4)", 0L, "", Checksums.Version, Array.Empty<byte>(), job);
        using var issue = Cmd(db, "INSERT INTO scan_events(job,relative,description,excluded) VALUES($p0,$p1,$p2,$p3)", job, "", "", 0);
        file.Transaction = hash.Transaction = issue.Transaction = tx;
        foreach (var result in batch)
        {
            if (result.Stamp is not { } stamp)
            {
                issue.Parameters[1].Value = result.Item.Relative;
                issue.Parameters[2].Value = result.Item.Error ?? "Unknown failure";
                issue.Parameters[3].Value = result.Item.Excluded;
                issue.ExecuteNonQuery();
                continue;
            }
            var p = file.Parameters;
            p[1].Value = result.Item.Relative;
            p[2].Value = stamp.Identity;
            p[3].Value = stamp.Size;
            p[4].Value = stamp.Created;
            p[5].Value = stamp.Modified;
            p[6].Value = result.Digests.Count == 0 ? "Metadata only" : result.Hits == 0 ? "Hashed" :
                result.Hits == result.Digests.Count ? "Cached" : "Hashed + cached";
            var id = (long)file.ExecuteScalar()!;
            foreach (var (algorithm, digest) in result.Digests)
            {
                hash.Parameters[0].Value = id;
                hash.Parameters[1].Value = algorithm;
                hash.Parameters[3].Value = digest;
                hash.Parameters[4].Value = result.Origins?.GetValueOrDefault(algorithm, job) ?? job;
                hash.ExecuteNonQuery();
            }
        }
        tx.Commit();
        batch.Clear();
    }

    public ScanProgress Run(ScanOptions options, ScanControl control, Action<ScanProgress>? report = null)
    {
        var root = Roots.Single(x => x.Id == options.RootId);
        if (!Enum.IsDefined(options.Performance) || options.Workers is < 1 or > 12)
            throw new ArgumentException("Choose 1 to 12 readers.");
        if (options.Mode is ScanMode.SmartFills or ScanMode.IndexFills && root.Kind != RootKind.Fills)
            throw new ArgumentException("This mode requires a fills root.");
        if (options.Mode != ScanMode.Quick)
            Checksums.Compute(Stream.Null, options.Algorithms);
        using var db = vault.Open();
        if (Execute(db, "SELECT count(*) FROM scan_jobs WHERE rootId=$p0 AND state IN ('Running','Queued','Paused','Cancelling')", root.Id) > 0)
            throw new InvalidOperationException("A scan is already running on this root.");
        if (Execute(db, "SELECT count(*) FROM recovery_batches WHERE state IN ('Running','Undoing')") > 0)
            throw new InvalidOperationException("Wait for file recovery before scanning.");
        var job = Execute(db, "INSERT INTO scan_jobs(rootId,mode,config,state) VALUES($p0,$p1,$p2,'Queued') RETURNING id",
            root.Id, options.Mode.ToString(), JsonSerializer.Serialize(options));
        long files = 0, bytes = 0, hits = 0, errors = 0, skipped = 0;
        string detail = root.Path;
        var clock = Stopwatch.StartNew();
        ScanProgress Save(string state, bool done = false)
        {
            var p = new ScanProgress(job, state, files, Interlocked.Read(ref bytes), hits, errors, skipped, detail);
            Execute(db, """
                UPDATE scan_jobs SET state=$p0,files=$p1,bytes=$p2,hits=$p3,errors=$p4,skipped=$p5,detail=$p6,
                ended=CASE WHEN $p7 THEN CURRENT_TIMESTAMP END WHERE id=$p8
                """, state, files, p.Bytes, hits, errors, skipped, detail, done, job);
            report?.Invoke(p);
            clock.Restart();
            return p;
        }
        try
        {
            Save("Running");
            var identity = ScanFiles.RootIdentity(root.Path);
            var device = options.Performance == PerformanceMode.Manual ? StorageClass.RotatingOrUnknown : ScanBudget.Detect(root.Path);
            var budget = new ScanBudget(options.Performance, device, options.Workers);
            var cache = $"PRAGMA cache_size=-{budget.CacheMiB * 1024 / (budget.Limit + 1)}";
            Execute(db, cache);
            if (Execute(db, """
                SELECT count(*) FROM scan_jobs WHERE rootId=$p0 AND state='Completed' AND identity<>$p1
                """, root.Id, identity) != 0)
                throw new IOException("Volume or root identity changed. Review the root before indexing.");
            Execute(db, "UPDATE scan_jobs SET identity=$p0 WHERE id=$p1", identity, job);
            using var queue = new BlockingCollection<ScanItem>(128);
            using var results = new BlockingCollection<ScanResult>(128);
            var token = control.Token;
            var producer = Task.Run(() =>
            {
                try
                {
                    foreach (var item in ScanFiles.Walk(root.Path, data, options, control))
                        queue.Add(item, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results.Add(new(new(root.Path, ex.Message), null, []), token);
                }
                finally { queue.CompleteAdding(); }
            });
            var workers = Enumerable.Range(0, budget.Limit).Select(worker => Task.Run(() =>
            {
                try
                {
                    using var priority = budget.WorkerPriority();
                    using var reader = vault.Open();
                    Execute(reader, cache);
                    foreach (var item in queue.GetConsumingEnumerable(token))
                    {
                        control.Check();
                        using var slot = budget.Acquire(token);
                        control.Check();
                        try
                        {
                            if (options.CatalogRoot != 0 && !item.Excluded)
                            {
                                var path = Path.Combine(root.Path, item.Relative);
                                if (Execute(reader, """
                                    SELECT 1 FROM required_entries WHERE profile=$p0 AND rootId=$p1
                                      AND lookup IN ($p2,$p3,$p5,$p6) AND ($p4='' OR source=$p4 OR
                                        (substr($p4,-1)='\' AND substr(source,1,length($p4))=$p4 COLLATE NOCASE)) LIMIT 1
                                    """, profile, options.CatalogRoot, path, path.ToUpperInvariant(), options.CatalogScope,
                                    path.Normalize(), path.Normalize().ToUpperInvariant()) == 0)
                                    continue;
                            }
                            string[] Required(FileStamp stamp)
                            {
                                if (options.Mode == ScanMode.Quick)
                                    return [];
                                if (options.Mode == ScanMode.SmartFills && Execute(reader,
                                    "SELECT 1 FROM required_entries WHERE profile=$p0 AND bytes=$p1 LIMIT 1", profile, stamp.Size) == 0)
                                    return [];
                                return options.Algorithms;
                            }
                            var result = ScanFiles.Process(root.Path, item, control, Required,
                                stamp => options.Mode == ScanMode.Incremental ? Cache(reader, root.Id, item.Relative, stamp, options.Checkpoint) : [],
                                n => Interlocked.Add(ref bytes, n));
                            results.Add(result, token);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
                        {
                            results.Add(new(item with
                            {
                                Error = ex.Message
                            }, null, []), token);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    results.Add(new(new(root.Path, ex.Message), null, []), token);
                    throw;
                }
            })).ToArray();
            var finished = Task.WhenAll(workers.Append(producer));
            List<ScanResult> batch = new(128);
            string state = "Running";
            try
            {
                while (!finished.IsCompleted || results.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (workers.Any(w => w.IsFaulted))
                        throw new IOException("Scanner worker failed.");
                    if (results.TryTake(out var result, 100, token))
                    {
                        detail = $"{options.Performance} • {budget.Active}/{budget.Limit} readers • {result.Item.Relative}";
                        if (result.Item.Excluded)
                            skipped++;
                        else if (result.Item.Error != null)
                            errors++;
                        else
                        {
                            files++;
                            hits += result.Hits;
                        }
                        batch.Add(result);
                    }
                    if (batch.Count >= 128 || clock.ElapsedMilliseconds >= 500)
                        Flush(db, job, batch);
                    if (!control.Paused)
                        budget.Observe(Interlocked.Read(ref bytes), queue.Count, results.Count);
                    string next = control.Paused ? "Paused" : "Running";
                    if (next == "Paused" && next != state)
                        Save("Pausing");
                    if (next != state || clock.ElapsedMilliseconds >= 300)
                        Save(state = next);
                }
                finished.GetAwaiter().GetResult();
                Flush(db, job, batch);
            }
            finally
            {
                if (!finished.IsCompleted)
                    control.Cancel();
                try
                {
                    finished.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) { }
            }
            token.ThrowIfCancellationRequested();
            if (ScanFiles.RootIdentity(root.Path) != identity)
                throw new IOException("Root changed during enumeration.");
            if (errors != 0)
                return Save("Partial", true);
            bool complete = options.Relative == "" && options.CatalogRoot == 0 && options.Exclude == "" && !options.SkipHidden;
            token.ThrowIfCancellationRequested();
            detail = complete ? "Root index published" : "Scoped results only";
            using var publish = db.BeginTransaction();
            using var cmd = Cmd(db, """
                UPDATE scan_jobs SET state='Completed',files=$p0,bytes=$p1,hits=$p2,skipped=$p3,
                    ended=CURRENT_TIMESTAMP,detail=$p7 WHERE id=$p4;
                INSERT OR REPLACE INTO scan_heads SELECT $p5,$p4 WHERE $p6;
                """, files, bytes, hits, skipped, job, root.Id, complete, detail);
            cmd.Transaction = publish;
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            publish.Commit();
            return new(job, "Completed", files, bytes, hits, errors, skipped, detail);
        }
        catch (OperationCanceledException)
        {
            Save("Cancelling");
            detail = "Cancelled. Previous index retained.";
            return Save("Cancelled", true);
        }
        catch (Exception ex)
        {
            errors++;
            detail = ex.Message;
            return Save("Failed", true);
        }
    }
}
