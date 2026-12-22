using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MusicVault;

public record RecoveryRules(string Fill = "", string Collection = "", string Extras = "", int RetainDays = 0)
{
    public bool Enabled => Fill != "" && Collection != "";
}
public record RecoveryPreview(Guid Id, IReadOnlyList<RecoveryItem> Items, string[] Skipped)
{
    public string Summary => $"{Items.Count:N0} operations · {Items.Sum(i => i.Bytes):N0} bytes · {Items.Sum(i => i.Space):N0} additional bytes · {Items.Count(i => i.Occupant != null)} occupied · {Skipped.Length} skipped";
}
public sealed partial class Vault
{
    static void UpgradeRecovery(SqliteConnection db)
    {
        Execute(db, """
            BEGIN IMMEDIATE;
            CREATE TABLE recovery_versions(profile INTEGER PRIMARY KEY REFERENCES profiles ON DELETE CASCADE,token TEXT NOT NULL);
            INSERT INTO recovery_versions SELECT profile,hex(randomblob(16)) FROM match_runs;
            CREATE TRIGGER recovery_new AFTER INSERT ON match_runs BEGIN
              INSERT OR REPLACE INTO recovery_versions VALUES(new.profile,hex(randomblob(16)));
            END;
            CREATE TRIGGER recovery_choice AFTER UPDATE OF chosen ON match_results BEGIN
              UPDATE recovery_versions SET token=hex(randomblob(16)) WHERE profile=new.profile;
            END;
            CREATE TABLE recovery_rules(profile INTEGER PRIMARY KEY REFERENCES profiles ON DELETE CASCADE,settings TEXT NOT NULL);
            CREATE TABLE recovery_batches(id TEXT PRIMARY KEY,profile INTEGER NOT NULL,created TEXT DEFAULT CURRENT_TIMESTAMP,
                state TEXT NOT NULL,version TEXT NOT NULL,plan TEXT NOT NULL,detail TEXT NOT NULL,retention INTEGER NOT NULL);
            CREATE TABLE recovery_events(seq INTEGER PRIMARY KEY,batch TEXT REFERENCES recovery_batches,operation TEXT NOT NULL,
                created TEXT DEFAULT CURRENT_TIMESTAMP,step TEXT NOT NULL,proof TEXT NOT NULL);
            CREATE INDEX ix_recovery_events ON recovery_events(batch,seq);
            PRAGMA user_version=5;
            COMMIT;
            """);
    }

    public sealed partial class RecoveryService
    {
        readonly Vault vault;
        readonly long profile;
        internal RecoveryService(Vault vault, long profile)
        {
            this.vault = vault;
            this.profile = profile;
        }
        public List<StorageRoot> Roots => vault.Roots(profile);
        public RecoveryRules Settings()
        {
            using var db = vault.Open();
            return Scalar(db, "SELECT settings FROM recovery_rules WHERE profile=$p0", profile) is string json ?
                JsonSerializer.Deserialize<RecoveryRules>(json)! : new();
        }
        public void Configure(RecoveryRules rules)
        {
            if (rules.RetainDays < 0)
                throw new ArgumentException("Use zero for indefinite retention.");
            if (rules.Enabled && (!Roots.Any(r => r.Kind == RootKind.Fills && r.Path == rules.Fill) ||
                !Roots.Any(r => r.Kind == RootKind.Collection && r.Path == rules.Collection)))
                throw new ArgumentException("Select an existing fills and collection pair.");
            if (rules.Extras != "")
                ExtraRoot(rules.Extras);
            using var db = vault.Open();
            Execute(db, "INSERT OR REPLACE INTO recovery_rules VALUES($p0,$p1)", profile, JsonSerializer.Serialize(rules));
        }
        ApprovedRoot ExtraRoot(string path)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!Path.IsPathFullyQualified(path) || ScanFiles.Managed(full) ||
               Roots.Select(r => r.Path).Append(Path.GetDirectoryName(vault.path)!).Any(p => ScanFiles.IsUnder(p, full) || ScanFiles.IsUnder(full, p)))
                throw new IOException("Choose an existing separate extra folder outside library and Data roots.");
            return ProtectedFiles.Root(full);
        }

        string Version(SqliteConnection db) => Scalar(db, """
            SELECT token||coalesce(settings,'') FROM recovery_versions JOIN match_runs USING(profile)
            LEFT JOIN recovery_rules USING(profile) WHERE profile=$p0
            """, profile) as string ?? throw new IOException("Run matching first.");

        void CheckCatalog(SqliteConnection db, CancellationToken token)
        {
            using var cmd = Command(db, """
                SELECT r.path,m.source,m.fingerprint,m.settings,m.available FROM manifests m JOIN roots r ON m.rootId=r.id
                WHERE r.profile=$p0 AND m.policy IN (0,1)
                """, profile);
            using var reader = cmd.ExecuteReader();
            using var pins = new PathPins();
            int count = 0;
            while (reader.Read())
            {
                var root = ProtectedFiles.Root(reader.GetString(0));
                string csv = ScanFiles.Resolve(root.Path, reader.GetString(1));
                pins.Validate(root, csv);
                if (!reader.GetBoolean(4) || reader.GetString(3) == "" || ProtectedFiles.Inspect(csv, "", token).Sha256 != reader.GetString(2))
                    throw new IOException("Refresh changed or unavailable catalog: " + csv);
                count++;
            }
            if (count == 0)
                throw new IOException("Import a catalog first.");
        }

        record Indexed(string Path, ApprovedRoot Root, string Kind, bool Reserved, bool Used, Proof Proof);
        Indexed FileAt(SqliteConnection db, long id, string required, CancellationToken token)
        {
            using var cmd = Command(db, """
                SELECT x.path,r.path,j.identity,x.kind,x.reserved,x.used,f.identity,f.size,f.created,f.modified,
                  coalesce((SELECT group_concat(algorithm||':'||hex(digest),';') FROM file_hashes WHERE file=f.id),'')
                FROM match_files x JOIN scan_files f ON x.id=f.id JOIN scan_jobs j ON j.id=f.job JOIN roots r ON j.rootId=r.id
                WHERE x.profile=$p0 AND x.id=$p1 AND r.profile=x.profile
                """, profile, id);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                throw new IOException("File no longer indexed.");
            var path = r.GetString(0);
            var root = new ApprovedRoot(r.GetString(1), r.GetString(2));
            using var pins = new PathPins();
            pins.Validate(root, path);
            if (ScanFiles.Managed(path) || ScanFiles.IsUnder(Path.GetDirectoryName(vault.path)!, path))
                throw new IOException("Protected application path.");
            var proof = ProtectedFiles.Inspect(path, required + ";" + r.GetString(10), token);
            if (proof.Stamp != new FileStamp(r.GetString(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9)))
                throw new IOException("Indexed file changed. Scan again.");
            return new(path, root, r.GetString(3), r.GetBoolean(4), r.GetBoolean(5), proof);
        }

        void CheckExtra(SqliteConnection db, long id, Indexed extra)
        {
            var hashes = Scalar(db, "SELECT group_concat(algorithm||':'||hex(digest),';') FROM file_hashes WHERE file=$p0", id) as string;
            if (string.IsNullOrEmpty(hashes))
                throw new IOException("Run a checksum scan before moving extras.");
            var indexed = MatchPolicy.Parse(hashes);
            using var cmd = Command(db, """
                SELECT e.digests,e.destination FROM entries e JOIN roots r ON r.id=e.rootId
                WHERE r.profile=$p0 AND (e.bytes=$p1 OR e.destination=$p2 COLLATE NOCASE)
                """, profile, extra.Proof.Stamp.Size, extra.Path);
            using var rows = cmd.ExecuteReader();
            while (rows.Read())
            {
                var expected = MatchPolicy.Parse(rows.GetString(0));
                if (rows.GetString(1).Equals(extra.Path, StringComparison.OrdinalIgnoreCase) ||
                   expected.Count == 0 || expected.Keys.Any(k => !indexed.ContainsKey(k)) ||
                   expected.All(h => indexed[h.Key] == h.Value))
                    throw new IOException("Possible catalog content or incomplete evidence. Keep this file in place.");
            }
        }

        RecoveryItem Propose(SqliteConnection db, long id, RecoveryAction action, RecoveryRules rules, bool automatic, CancellationToken token)
        {
            if (action == RecoveryAction.Quarantine)
            {
                var extra = FileAt(db, id, "", token);
                if (extra.Kind != "Collection" || extra.Reserved || extra.Used || rules.Extras == "")
                    throw new IOException("Select an unlisted file and configure an extra folder.");
                if (ArchiveGroup.Container(extra.Path))
                    throw new IOException("Archive volumes are protected.");
                CheckExtra(db, id, extra);
                var to = ExtraRoot(rules.Extras);
                var destination = ScanFiles.Resolve(to.Path, Path.GetRelativePath(extra.Root.Path, extra.Path));
                return new(Guid.NewGuid(), id, action, extra.Root, to, extra.Path, destination, destination, "", extra.Proof, null, false);
            }
            using var cmd = Command(db, """
                SELECT evidence,actual,chosen,candidates,manual,status FROM match_results WHERE profile=$p0 AND entry=$p1
                AND ambiguous=0 AND status NOT IN ('Conflict','Ambiguous','Offline','Access error','Unverified')
                """, profile, id);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                throw new IOException("Conflict or insufficient evidence.");
            var e = JsonSerializer.Deserialize<Expectation>(r.GetString(0))!;
            long? actual = r.IsDBNull(1) ? null : r.GetInt64(1);
            long? choice = r.IsDBNull(2) ? null : r.GetInt64(2);
            bool verified = r.GetString(5) == "Verified";
            if (verified && action is RecoveryAction.Rename or RecoveryAction.MoveRename)
                choice = actual;
            if (choice == null || e.Unavailable || e.Suggested || e.Conflict || e.Lookup == "" || e.Digests == "")
                throw new IOException("Already verified or no safe mapped candidate.");
            if (automatic && (actual != null || r.GetInt64(3) != 1 || r.GetBoolean(4) || !MatchPolicy.Parse(e.Digests).ContainsKey("SHA256")))
                throw new IOException("Automatic policy requires one SHA256 fill and an absent destination.");
            r.Close();
            if (action is RecoveryAction.Move or RecoveryAction.MoveRename or RecoveryAction.Rename &&
                Scalar(db, "SELECT 1 FROM match_results WHERE profile=$p0 AND chosen=$p1 AND entry<>$p2 LIMIT 1", profile, choice.Value, id) != null)
                throw new IOException("A second destination needs this candidate. Use Copy.");
            var archive = choice.Value < 0;
            if (archive)
            {
                if (automatic || action is RecoveryAction.HardLink or RecoveryAction.Rename)
                    throw new IOException("Archive entries require manual extraction as a copy.");
                action = RecoveryAction.Copy;
            }
            var source = archive ? Archived(db, -choice.Value, e.Digests) : FileAt(db, choice.Value, e.Digests, token);
            if (!archive && ArchiveGroup.Container(source.Path) && action != RecoveryAction.Copy)
                throw new IOException("Archive containers can only be copied.");
            if (action is RecoveryAction.Copy or RecoveryAction.HardLink && source.Path.Equals(e.Destination, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Use explicit rename for case-only corrections.");
            if (source.Proof.Stamp.Size != e.Bytes)
                throw new IOException("Source size differs.");
            var collection = Roots.Single(x => x.Kind == RootKind.Collection && ScanFiles.IsUnder(x.Path, e.Destination));
            if (automatic && (source.Kind != "Fills" || source.Root.Path != rules.Fill || collection.Path != rules.Collection))
                throw new IOException("Outside automatic scope.");
            var identity = Scalar(db, "SELECT j.identity FROM scan_heads h JOIN scan_jobs j ON h.job=j.id WHERE h.rootId=$p0", collection.Id) as string;
            var targetRoot = new ApprovedRoot(collection.Path, identity ?? throw new IOException("Scan the collection first."));
            string target = action switch
            {
                RecoveryAction.Rename when source.Kind == "Collection" => Path.Combine(Path.GetDirectoryName(source.Path)!, Path.GetFileName(e.Destination)),
                RecoveryAction.Move => Path.Combine(Path.GetDirectoryName(e.Destination)!, Path.GetFileName(source.Path)),
                RecoveryAction.Rename => throw new IOException("Use MoveRename for fills."),
                _ => e.Destination
            };
            if (action == RecoveryAction.Rename)
                targetRoot = source.Root;
            if (ScanFiles.Managed(target) || ScanFiles.IsUnder(Path.GetDirectoryName(vault.path)!, target) ||
                source.Path == target || verified && !source.Path.Equals(target, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Protected path or no correction required.");
            Proof? occupant = null;
            if (target != e.Destination && !source.Path.Equals(target, StringComparison.OrdinalIgnoreCase) &&
               Scalar(db, "SELECT 1 FROM required_entries WHERE profile=$p0 AND destination=$p1 COLLATE NOCASE", profile, target) != null)
                throw new IOException("Partial correction would occupy a different catalog destination.");
            if (actual != null && actual != choice && target == e.Destination)
            {
                var old = FileAt(db, actual.Value, "", token);
                if (ArchiveGroup.Container(old.Path))
                    throw new IOException("Existing archive containers are protected.");
                if (!old.Path.Equals(target, StringComparison.OrdinalIgnoreCase) || old.Proof.Sha256 == source.Proof.Sha256)
                    throw new IOException("Destination already matches or path differs.");
                occupant = old.Proof;
                target = old.Path;
            }
            return new(Guid.NewGuid(), id, action, source.Root, targetRoot, source.Path, target, e.Destination, e.Digests, source.Proof, occupant, source.Reserved, ArchiveId: archive ? -choice.Value : 0);
        }

        public RecoveryPreview Preview(IEnumerable<long> entries, RecoveryAction action, CancellationToken token = default, bool automatic = false, string? snapshot = null, Action<int>? progress = null)
        {
            if (!Enum.IsDefined(action))
                throw new ArgumentException("Invalid recovery action.");
            using var db = vault.Open();
            var version = Version(db);
            if (snapshot != null && (snapshot.Length != 32 || !version.StartsWith(snapshot, StringComparison.Ordinal)))
                throw new IOException("The matching snapshot changed. Refresh before preview.");
            var settings = Settings();
            if (automatic && (!settings.Enabled || action != RecoveryAction.Copy))
                throw new IOException("Automatic copy disabled.");
            CheckCatalog(db, token);
            List<RecoveryItem> items = [];
            List<string> skipped = [];
            foreach (long id in entries.Distinct())
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    progress?.Invoke(items.Count + skipped.Count + 1);
                    items.Add(Propose(db, id, action, settings, automatic, token));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException)
                {
                    skipped.Add($"Row {id} · {ex.Message}");
                }
            }
            if (items.Count == 0)
                throw new IOException(skipped.FirstOrDefault() ?? "Nothing selected.");
            using var work = items.Any(i => i.ArchiveId != 0) ? vault.Archives(profile).Workspace(token) : null;
            using var pins = new PathPins();
            new RecoveryBatch(Extract(db, items, work, token), (_, _, _) => { }).Validate(pins, token);
            var batch = Guid.NewGuid();
            if (version != Version(db))
                throw new IOException("Report changed.");
            Execute(db, "INSERT INTO recovery_batches(id,profile,state,version,plan,detail,retention) VALUES($p0,$p1,'Planned',$p2,$p3,$p4,$p5)",
                batch.ToString(), profile, version, JsonSerializer.Serialize(items), automatic ? "Automatic" : "Manual", settings.RetainDays);
            return new(batch, items.AsReadOnly(), skipped.ToArray());
        }
    }
}
