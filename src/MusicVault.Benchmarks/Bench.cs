using System.Diagnostics;
using Microsoft.Data.Sqlite;
using MusicVault;

static class Bench
{
    static void Check(bool ok)
    {
        if (!ok)
            throw new InvalidDataException("Benchmark result mismatch.");
    }
    public static void Run(string phase, Vault vault, string path, int expected, int indexed, Action<string, Action> measure, CancellationToken token)
    {
        var id = vault.Profiles().Single(x => x.Name == "Synthetic M9").Id;
        var matches = vault.Matches(id);
        var roots = vault.Roots(id);
        long catalog = roots.Single(x => x.Kind == RootKind.Catalog).Id, storage = roots.Single(x => x.Kind == RootKind.Collection).Id;
        if (phase == "match")
        {
            measure("Match", () =>
            {
                var result = matches.Run(new(), token, n => { if (n % 250112 == 0 || n == expected) Console.WriteLine($"matched={n}"); });
                Console.WriteLine(result.Completeness);
                Check(result.Verified == expected && result.Required == expected && result.Extras == 0);
            });
            return;
        }
        if (phase != "pages")
            throw new ArgumentException("Unknown phase.");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        db.Open();
        using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        using var query = db.CreateCommand();
        measure("Index validation", () =>
        {
            query.CommandText = "SELECT (SELECT count(*) FROM archive_entries)+(SELECT count(*) FROM scan_files)";
            Check((long)query.ExecuteScalar()! == indexed);
            query.CommandText = "PRAGMA quick_check";
            Check((string)query.ExecuteScalar()! == "ok");
        });
        foreach (var sql in new[]{
            "SELECT id FROM scan_files WHERE job=1 AND id>100 ORDER BY id LIMIT 250",
            "SELECT id FROM archive_entries WHERE container=1 AND id>100 ORDER BY id LIMIT 150",
            "SELECT entry FROM match_results WHERE profile=1 AND status='Verified' AND entry>100 ORDER BY entry LIMIT 150",
            "SELECT file FROM file_hashes WHERE algorithm='CRC32' AND digest=X'00000001'"})
        {
            query.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var reader = query.ExecuteReader();
            while (reader.Read())
                Console.WriteLine(reader.GetString(3));
        }
        void Sample(string label, Func<int, int> sample, int count = 100)
        {
            measure(label, () =>
            {
                List<double> elapsed = [];
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var timer = Stopwatch.StartNew();
                    Check(sample(i) > 0);
                    elapsed.Add(timer.Elapsed.TotalMilliseconds);
                }
                elapsed.Sort();
                Console.WriteLine($"{label} n={count} p50={elapsed[count / 2 - 1]:F2}ms p95={elapsed[(int)Math.Ceiling(count * .95) - 1]:F2}ms max={elapsed[^1]:F2}ms");
            });
        }
        long Position(int i) => (long)i * (expected - 250) / 100;
        var store = new CatalogStore(vault, id, catalog);
        var scans = vault.Scans(id);
        var archives = vault.Archives(id);
        Sample("Catalog", i => store.Page(Position(i)).Count);
        Sample("Physical", i => scans.Page(1, Position(i)).Count);
        Sample("Archive", i =>
        {
            long after = (long)i * (indexed - expected - 150) / 100;
            return archives.Page(storage, after / 50000 + 1, after).Count;
        });
        Sample("Verified", i => matches.Page(MatchFilter.Verified, after: Position(i)).Count);
        Sample("Explorer filter + first page", i =>
        {
            using var selection = matches.Select(new(i % 2 == 0 ? MatchFilter.Verified : MatchFilter.All), token);
            Check(selection.Count == expected);
            return selection.Page(0, token).Count;
        }, 20);
        using var view = matches.Select(new(MatchFilter.Verified), token);
        Sample("Sequential explorer", i => view.Page(i * 150L, token).Count, Math.Min(100, expected / 150));
    }
}
