using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MusicVault;

public record RecoveryHistory(Guid Id, string Created, string State, string Detail, int Retention)
{
    public override string ToString() => $"{Created} UTC · {State} · {Id.ToString()[..8]}";
}
public sealed partial class Vault
{
    static readonly object recoveryLock = new();

    public int ReconcileRecovery()
    {
        lock (recoveryLock)
        {
            using var db = Open();
            using var cmd = Command(db, "SELECT id,plan FROM recovery_batches WHERE state IN ('Running','Undoing')");
            using var reader = cmd.ExecuteReader();
            List<(string Id, string Detail)> pending = [];
            while (reader.Read())
            {
                var lines = new List<string>();
                using var pins = new PathPins();
                foreach (var i in JsonSerializer.Deserialize<RecoveryItem[]>(reader.GetString(1))!)
                {
                    foreach (var (root, file) in new[] { (i.From, i.Source), (i.To, i.Stage), (i.To, i.Target), (i.To, i.Backup), (i.From, i.Park) })
                    {
                        if (file == "" || i.ArchiveId != 0 && file == i.Source)
                            continue;
                        try
                        {
                            pins.Validate(root, file);
                            if (!ProtectedFiles.Exists(file))
                            {
                                lines.Add(file + " · Absent");
                                continue;
                            }
                            var actual = ProtectedFiles.Inspect(file);
                            string status = actual.Stamp == i.Original.Stamp && actual.Sha256 == i.Original.Sha256 ? "Source identity and content" :
                                actual.Stamp == i.Occupant?.Stamp && actual.Sha256 == i.Occupant.Sha256 ? "Original destination" :
                                actual.Sha256 == i.Original.Sha256 ? "Matching content, check identity" : "Unexpected file";
                            lines.Add(file + " · " + status + " · " + JsonSerializer.Serialize(actual));
                        }
                        catch (Exception e) { lines.Add(file + " · " + e.Message); }
                    }
                }
                pending.Add((reader.GetString(0), string.Join("\n", lines)));
            }
            reader.Close();
            foreach (var p in pending)
                Execute(db, "UPDATE recovery_batches SET state='NeedsReconciliation',detail=detail||char(10)||$p1 WHERE id=$p0", p.Id, p.Detail);
            return pending.Count;
        }
    }

    public sealed partial class RecoveryService
    {
        public List<RecoveryHistory> History()
        {
            using var db = vault.Open();
            using var cmd = Command(db, "SELECT id,created,state,detail,retention FROM recovery_batches WHERE profile=$p0 ORDER BY rowid DESC", profile);
            using var r = cmd.ExecuteReader();
            List<RecoveryHistory> result = [];
            while (r.Read())
                result.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt32(4)));
            return result;
        }

        public string Report(Guid id)
        {
            using var db = vault.Open();
            var plan = Scalar(db, "SELECT plan FROM recovery_batches WHERE id=$p0 AND profile=$p1", id.ToString(), profile) as string;
            if (plan == null)
                throw new IOException("Unknown recovery batch.");
            using var cmd = Command(db, "SELECT created,operation,step,proof FROM recovery_events WHERE batch=$p0 ORDER BY seq", id.ToString());
            using var r = cmd.ExecuteReader();
            List<string> lines = [];
            foreach (var item in JsonSerializer.Deserialize<RecoveryItem[]>(plan)!)
                lines.Add($"{item.Id}   {item.Description}   {item.Source} → {item.Target}\nStage / quarantine   {item.Stage}\nBackup   {item.Backup}\nRetained source   {item.Park}\n{item.Digests}\n{item.Original}\n{item.Occupant}");
            while (r.Read())
                lines.Add($"{r.GetString(0)}   {r.GetString(1)}   {r.GetString(2)}   {r.GetString(3)}");
            return string.Join("\n", lines);
        }

        public RecoveryResult Apply(Guid id, bool allowReplacement = false, bool allowMove = false, bool allowLink = false,
            CancellationToken token = default, Action<string>? observe = null)
            => Run(id, false, allowReplacement, allowMove, allowLink, token, observe);
        public string DryRun(Guid id, CancellationToken token)
        {
            using var db = vault.Open();
            using var cmd = Command(db, "SELECT plan,version FROM recovery_batches WHERE id=$p0 AND profile=$p1 AND state='Planned'", id.ToString(), profile);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                throw new IOException("No pending plan for this profile.");
            var items = JsonSerializer.Deserialize<RecoveryItem[]>(r.GetString(0))!;
            var version = r.GetString(1);
            r.Close();
            if (Version(db) != version)
                throw new IOException("Report changed. Preview again.");
            CheckCatalog(db, token);
            using var work = items.Any(i => i.ArchiveId != 0) ? vault.Archives(profile).Workspace(token) : null;
            using var pins = new PathPins();
            new RecoveryBatch(Extract(db, items, work, token), (_, _, _) => { }).Validate(pins, token);
            return Report(id);
        }
        public RecoveryResult Undo(Guid id, Action<string>? observe = null) => Run(id, true, false, false, false, default, observe);

        void Invalidate(SqliteConnection db, IEnumerable<RecoveryItem> items)
        {
            var affected = items.Select(i => i.To.Path).Concat(items.Where(i => i.Moves).Select(i => i.From.Path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var root in Roots.Where(x => affected.Contains(x.Path)))
                Execute(db, """
                    INSERT INTO scan_jobs(rootId,mode,config,state,ended,detail)
                    VALUES($p0,'Incremental',$p1,'Interrupted',CURRENT_TIMESTAMP,'File recovery · refresh whole root before matching')
                    """, root.Id, JsonSerializer.Serialize(new ScanOptions(root.Id, ScanMode.Incremental, ["SHA256"])));
            Execute(db, "DELETE FROM match_runs WHERE profile=$p0", profile);
        }

        RecoveryResult Run(Guid id, bool undo, bool replace, bool move, bool link, CancellationToken token, Action<string>? observe)
        {
            lock (recoveryLock)
            {
                using var db = vault.Open();
                Execute(db, "PRAGMA synchronous=FULL");
                var key = id.ToString();
                using var cmd = Command(db, "SELECT plan,state,version FROM recovery_batches WHERE id=$p0 AND profile=$p1", key, profile);
                using var r = cmd.ExecuteReader();
                if (!r.Read() || !(undo ? r.GetString(1) is "Completed" or "CopiedNotMoved" : r.GetString(1) == "Planned"))
                    throw new IOException("This operation is no longer available.");
                var items = JsonSerializer.Deserialize<RecoveryItem[]>(r.GetString(0))!;
                var version = r.GetString(2);
                r.Close();
                void Begin()
                {
                    Execute(db, "BEGIN IMMEDIATE");
                    if (Scalar(db, "SELECT 1 FROM recovery_batches WHERE state IN ('Running','Undoing') LIMIT 1") != null)
                        throw new IOException("Finish active recovery or restart for reconciliation.");
                    if (!undo && Version(db) != version)
                        throw new IOException("Report or settings changed. Preview again.");
                    if (Scalar(db, "SELECT 1 FROM scan_jobs WHERE state IN ('Queued','Running','Paused','Pausing','Cancelling')") != null)
                        throw new IOException("Finish the current scan first.");
                    Execute(db, "UPDATE recovery_batches SET state=$p1 WHERE id=$p0", key, undo ? "Undoing" : "Running");
                    Invalidate(db, items);
                    Execute(db, "COMMIT");
                }
                using var work = !undo && items.Any(i => i.ArchiveId != 0) ? vault.Archives(profile).Workspace(token) : null;
                var engine = new RecoveryBatch(Extract(db, items, work, token), (i, step, proof) =>
                {
                    Execute(db, "INSERT INTO recovery_events(batch,operation,step,proof) VALUES($p0,$p1,$p2,$p3)",
                        key, i.Id.ToString(), step, JsonSerializer.Serialize(proof));
                    observe?.Invoke(step);
                });
                RecoveryResult result;
                if (!undo)
                {
                    if (items.Any(i => i.Moves && !move || i.Action == RecoveryAction.HardLink && !link || i.Occupant != null && !replace))
                        throw new IOException("Explicit action approval required.");
                    CheckCatalog(db, token);
                    Begin();
                    result = engine.Apply(token);
                }
                else
                {
                    Dictionary<Guid, Proof> verified = [];
                    HashSet<Guid> retained = [];
                    using var log = Command(db, "SELECT operation,step,proof FROM recovery_events WHERE batch=$p0", key);
                    using var reader = log.ExecuteReader();
                    while (reader.Read())
                    {
                        var op = Guid.Parse(reader.GetString(0));
                        if (reader.GetString(1) == "DestinationVerified")
                            verified.Add(op, JsonSerializer.Deserialize<Proof>(reader.GetString(2))!);
                        if (reader.GetString(1) == "SourceRetained")
                            retained.Add(op);
                    }
                    reader.Close();
                    result = engine.Undo(verified, retained, Begin);
                }
                Execute(db, "UPDATE recovery_batches SET state=$p1,detail=$p2 WHERE id=$p0", key, result.State, result.Detail);
                return result;
            }
        }

        public IEnumerable<long> Filtered(MatchFilter filter, string query, CancellationToken token)
        {
            long cursor = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var rows = vault.Matches(profile).Page(filter, query, cursor, 500);
                foreach (var row in rows)
                    yield return row.Id;
                if (rows.Count < 500)
                    yield break;
                cursor = rows[^1].Id;
            }
        }
        public RecoveryResult? Automatic(CancellationToken token)
        {
            if (!Settings().Enabled)
                return null;
            var ids = Filtered(MatchFilter.Recoverable, "", token).ToArray();
            if (ids.Length == 0)
                return null;
            var plan = Preview(ids, RecoveryAction.Copy, token, true);
            return Apply(plan.Id, token: token);
        }
        public MatchTotals Refresh(MatchOptions options, CancellationToken token)
        {
            var scans = vault.Scans(profile);
            var algorithms = scans.CatalogAlgorithms(token: token).Append("SHA256").Distinct().ToArray();
            using var control = new ScanControl();
            using var stop = token.Register(control.Cancel);
            foreach (var root in scans.Roots)
            {
                token.ThrowIfCancellationRequested();
                using var db = vault.Open();
                if (Scalar(db, "SELECT detail FROM scan_jobs WHERE rootId=$p0 ORDER BY id DESC LIMIT 1", root.Id) is string detail &&
                    detail.StartsWith("File recovery", StringComparison.Ordinal))
                    scans.Run(new(root.Id, ScanMode.Incremental, algorithms), control);
            }
            return vault.Matches(profile).Run(options, token);
        }
    }
}
