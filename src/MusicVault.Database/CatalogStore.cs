using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace MusicVault;

public record CatalogRow(long Id, string Catalog, string Filename, long Bytes, string Checksum, string Directory,
    string Digests, string Destination, string Status, string Raw);
public record SourceInfo(long Id, string Source, string Fingerprint, long Generation, bool Available,
    string Settings, string Format, string Group, Edition Policy, long Count, string Note);
public record RefreshResult(long Rows, int Parsed, int Skipped, int Moved, int Missing, long Conflicts, string Examples);
public record CatalogTotals(long Raw, long Destinations, long Conflicts, long DuplicateContent, long Unmapped, long Collisions);

public sealed partial class CatalogStore(Vault vault, long profile, long rootId)
{
    const string Demo = "D1A6E4D1FA7199C84AF5AED0FB3764DDCB95C31E9D33CA9C8B0F1C53F00933B8";
    string Root => vault.Roots(profile).Single(r => r.Id == rootId && r.Kind == RootKind.Catalog).Path;
    public Dictionary<long, string> Targets => vault.Roots(profile).Where(r => r.Kind == RootKind.Collection).ToDictionary(r => r.Id, r => r.Path);

    public List<string> Discover(CancellationToken token)
    {
        var root = Root;
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked catalog folders cannot be imported.");
        List<string> files = [];
        foreach (var file in Directory.EnumerateFiles(root, "*.csv", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        }))
        {
            token.ThrowIfCancellationRequested();
            if (!ScanFiles.Managed(file))
                files.Add(Path.GetRelativePath(root, file));
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    static FileStream OpenSource(string root, string source)
    {
        var full = Path.GetFullPath(Path.Combine(root, source));
        if (!source.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(source) ||
            Path.GetRelativePath(root, full) != source || source.Contains(':') || source.Split('\\', '/').Contains(".."))
            throw new InvalidDataException("Invalid catalog path");
        var current = root;
        foreach (var part in source.Split('\\', '/'))
        {
            current = Path.Combine(current, part);
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked catalog paths cannot be imported.");
        }
        return File.Open(full, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    static string Fingerprint(Stream input, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        int read;
        while ((read = input.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        input.Position = 0;
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    public Preview Preview(string source, ImportOptions options, CancellationToken token)
    {
        using var input = OpenSource(Root, source);
        var sample = input.Length <= 8192 && Fingerprint(input, token) == Demo;
        return Manifest.Read(input, source, options, Targets, token, knownSample: sample);
    }

    public Dictionary<string, ImportOptions> Rules()
    {
        using var db = vault.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT scope,config FROM catalog_rules WHERE profile=$profile AND (rootId=$root OR rootId IS NULL)";
        cmd.Parameters.AddWithValue("$profile", profile);
        cmd.Parameters.AddWithValue("$root", rootId);
        using var r = cmd.ExecuteReader();
        var rules = new Dictionary<string, ImportOptions>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
            rules.Add(r.GetString(0), JsonSerializer.Deserialize<ImportOptions>(r.GetString(1))!);
        return rules;
    }

    public static ImportOptions Options(IReadOnlyDictionary<string, ImportOptions> rules, string source)
    {
        if (rules.TryGetValue(source, out var exact))
            return exact;
        for (var dir = Path.GetDirectoryName(source); dir != null; dir = Path.GetDirectoryName(dir))
            if (rules.TryGetValue(dir + "\\", out var folder))
                return folder;
        return rules.GetValueOrDefault("*") ?? new();
    }

    public long ImportTree(CancellationToken token, Action<string> progress) => Refresh(token, progress).Rows;

    public RefreshResult Refresh(CancellationToken token, Action<string> progress,
        Dictionary<string, ImportOptions>? edits = null, bool force = false, bool review = false)
    {
        token.ThrowIfCancellationRequested();
        var root = Root;
        var files = Discover(token);
        var targets = Targets;
        var savedRules = Rules();
        var rules = edits == null ? savedRules : new Dictionary<string, ImportOptions>(edits, StringComparer.OrdinalIgnoreCase);
        var old = Sources().ToDictionary(x => x.Source, StringComparer.OrdinalIgnoreCase);
        var absent = old.Keys.Except(files, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            progress(file);
            using var input = OpenSource(root, file);
            hashes.Add(file, Fingerprint(input, token));
        }
        var counts = hashes.Values.CountBy(x => x).ToDictionary();
        var previous = old.Values.ToLookup(x => x.Fingerprint);
        using var db = vault.Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        long Execute(string sql, params object[] args)
        {
            cmd.Parameters.Clear();
            cmd.CommandText = sql;
            for (int i = 0; i < args.Length; i++)
                cmd.Parameters.AddWithValue("$p" + i, args[i]);
            return Convert.ToInt64(cmd.ExecuteScalar());
        }

        long rows = 0;
        int skipped = 0, parsed = 0, moved = 0;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            string fingerprint = hashes[file];
            old.TryGetValue(file, out var prior);
            var note = counts[fingerprint] > 1 ? "Duplicate manifest" : "";
            if (prior == null && previous[fingerprint].Any(x => absent.Contains(x.Source)))
            {
                if (counts[fingerprint] == 1 && previous[fingerprint].Count() == 1)
                {
                    prior = previous[fingerprint].Single();
                    absent.Remove(prior.Source);
                    if (rules.Remove(prior.Source, out var saved))
                        rules.TryAdd(file, saved);
                    moved++;
                }
                else
                    note = "Ambiguous move • review";
            }
            var options = Options(rules, file);
            if (options.Edition != Edition.Required && string.IsNullOrWhiteSpace(options.Group))
                throw new InvalidDataException($"{file}: choose an edition group");
            var config = JsonSerializer.Serialize(new
            {
                parserVersion = 4,
                options,
                targets
            });
            using var input = OpenSource(root, file);
            var modified = File.GetLastWriteTimeUtc(input.Name).Ticks;
            if (Fingerprint(input, token) != fingerprint)
                throw new IOException($"{file} changed during discovery. Retry.");
            if (!force && prior != null && prior.Source == file && prior.Fingerprint == fingerprint && prior.Settings == config)
            {
                Execute("UPDATE manifests SET available=1,modified=$p0,note=$p1 WHERE id=$p2", modified, note, prior.Id);
                rows += prior.Count;
                skipped++;
                continue;
            }
            progress($"Parsing {file}");
            long id = prior?.Id ?? Execute("INSERT INTO manifests(rootId,source) VALUES($p0,$p1) RETURNING id", rootId, file);
            Execute("""
                UPDATE manifests SET source=$p0,fingerprint=$p1,length=$p2,modified=$p3,settings=$p4,
                    available=1,generation=generation+1,edition=$p5,policy=$p6,note=$p7 WHERE id=$p8
                """, file, fingerprint, input.Length, modified, config, options.Edition == Edition.Required ? "" : options.Group.Trim(),
                    (int)options.Edition, note, id);
            Execute("DELETE FROM entries WHERE manifest=$p0", id);
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO entries(rootId,source,manifest,record,filename,bytes,checksum,directory,raw,digests,destination,lookup,status)
                VALUES($root,$file,$id,$record,$name,$size,$first,$dir,$raw,$hashes,$path,$key,$status)
                """;
            insert.Parameters.AddWithValue("$root", rootId);
            insert.Parameters.AddWithValue("$file", file);
            insert.Parameters.AddWithValue("$id", id);
            foreach (string key in new[] { "record", "name", "size", "first", "dir", "raw", "hashes", "path", "key", "status" })
                insert.Parameters.Add(new SqliteParameter("$" + key, null));
            var result = Manifest.Read(input, file, options, targets, token, row =>
            {
                var p = insert.Parameters;
                p[3].Value = row.Record;
                p[4].Value = row.Filename;
                p[5].Value = row.Bytes;
                p[6].Value = row.Checksums.Split(';')[0].Split(':')[1];
                p[7].Value = row.Directory;
                p[8].Value = row.Raw;
                p[9].Value = row.Checksums;
                p[10].Value = row.Path.Display;
                p[11].Value = row.Path.Key;
                p[12].Value = row.Status;
                insert.ExecuteNonQuery();
                if (++rows % 512 == 0)
                    progress($"{file} • {rows:N0} rows");
            }, knownSample: fingerprint == Demo);
            Execute("UPDATE manifests SET format=$p0 WHERE id=$p1", JsonSerializer.Serialize(result.Format), id);
            parsed++;
        }

        if (!files.SequenceEqual(Discover(token), StringComparer.OrdinalIgnoreCase))
            throw new IOException("Catalog tree changed during import. Retry.");
        foreach (var file in absent)
        {
            var prior = old[file];
            if (rules.TryGetValue(file, out var change))
            {
                if (change.Edition != Edition.Required && string.IsNullOrWhiteSpace(change.Group))
                    throw new InvalidDataException($"{file}: choose an edition group");
                Execute("UPDATE manifests SET available=0,settings='',policy=$p1,edition=$p2 WHERE id=$p0", prior.Id, (int)change.Edition, change.Group.Trim());
            }
            else
                Execute("UPDATE manifests SET available=0 WHERE id=$p0", prior.Id);
        }
        if (Execute("""
            SELECT count(*) FROM (SELECT m.edition FROM manifests m JOIN roots r ON m.rootId=r.id
                WHERE r.profile=$p0 AND m.policy<>0 GROUP BY m.edition COLLATE NOCASE HAVING sum(m.policy=1)<>1)
            """, profile) > 0)
            throw new InvalidDataException("Choose exactly one selected catalog for each alternative group across the profile.");
        if (rules.GetValueOrDefault("*") != savedRules.GetValueOrDefault("*"))
        {
            Execute("""
                UPDATE entries SET lookup='',destination='',status='Profile settings changed • refresh required'
                WHERE rootId IN (SELECT id FROM roots WHERE profile=$p0 AND id<>$p1 AND kind='Catalog')
                """, profile, rootId);
            Execute("UPDATE manifests SET settings='' WHERE rootId IN (SELECT id FROM roots WHERE profile=$p0 AND id<>$p1)", profile, rootId);
        }
        Execute("DELETE FROM catalog_rules WHERE profile=$p0 AND (rootId=$p1 OR rootId IS NULL)", profile, rootId);
        foreach (var (scope, config) in rules)
            Execute("INSERT INTO catalog_rules VALUES($p0,$p1,$p2,$p3)", profile, scope == "*" ? DBNull.Value : rootId, scope, JsonSerializer.Serialize(config));
        token.ThrowIfCancellationRequested();
        var conflicts = Execute("""
            SELECT count(*) FROM (SELECT lookup FROM required_entries WHERE profile=$p0 AND lookup<>''
            GROUP BY lookup HAVING count(DISTINCT bytes||':'||digests)>1 OR count(DISTINCT destination)>1)
            """, profile);
        token.ThrowIfCancellationRequested();
        string examples = "";
        if (review && conflicts > 0)
        {
            cmd.CommandText = """
                SELECT min(destination) FROM required_entries WHERE profile=$p0 AND lookup<>''
                GROUP BY lookup HAVING count(DISTINCT bytes||':'||digests)>1 OR count(DISTINCT destination)>1 LIMIT 10
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                examples += "\n" + reader.GetString(0);
        }
        token.ThrowIfCancellationRequested();
        if (review)
            tx.Rollback();
        else
            tx.Commit();
        return new(rows, parsed, skipped, moved, absent.Count, conflicts, examples);
    }
}
