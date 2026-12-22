using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MusicVault;

public sealed partial class MatchService
{
    void CheckArchives(SqliteConnection db, SqliteTransaction tx, List<string> notes, CancellationToken token)
    {
        using var cmd = Command(db, tx, """
            SELECT s.id,r.path,s.identity,s.volumes,s.fingerprint,s.state,s.version FROM archive_sets s
            JOIN roots r ON s.root=r.id WHERE r.profile=$p0
            """, profile);
        using var reader = cmd.ExecuteReader();
        List<long> changed = [];
        int complete = 0, incomplete = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            if (reader.GetString(5) != "Verified")
            {
                incomplete++;
                continue;
            }
            try
            {
                var volumes = JsonSerializer.Deserialize<ArchiveVolume[]>(reader.GetString(3))!;
                var paths = volumes.Select(v => v.Path).ToArray();
                var current = ArchiveGroup.Inspect(new(reader.GetString(1), reader.GetString(2)), new(paths[0], paths, false), token);
                if (reader.GetString(4) == ArchiveGroup.Fingerprint(current) && reader.GetString(6).StartsWith(Checksums.Version + "|", StringComparison.Ordinal))
                {
                    complete++;
                    continue;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
            changed.Add(reader.GetInt64(0));
        }
        reader.Close();
        foreach (long id in changed)
            Execute(db, tx, "UPDATE archive_sets SET state='Changed' WHERE id=$p0", id);
        notes.Add($"Archive index · {complete} verified containers · {incomplete + changed.Count} incomplete or changed. Missing refers only to the destination. Refresh archives separately.");
    }

    IEnumerable<Observation> ArchiveCandidates(SqliteConnection db, SqliteTransaction? tx, MatchPolicy policy)
    {
        using var cmd = Command(db, tx, """
            SELECT -e.id,e.chain,e.size,e.digests,r.priority,s.id FROM archive_hashes h JOIN archive_entries e ON e.id=h.entry
            JOIN archive_sets s ON s.id=e.container JOIN roots r ON r.id=s.root
            WHERE r.profile=$p0 AND h.algorithm=$p1 AND h.digest=$p2 AND e.state='Verified' AND s.state='Verified'
            """, profile, policy.Anchor, Convert.FromHexString(policy.Digest));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return new(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
            "Archive", reader.GetInt64(4), "Verified archive content", reader.GetInt64(5));
    }
}

public sealed partial class Vault
{
    public sealed partial class RecoveryService
    {
        Indexed Archived(SqliteConnection db, long id, string required)
        {
            using var cmd = Command(db, """
                SELECT e.chain,r.path,s.identity,e.size,e.digests,s.fingerprint FROM archive_entries e JOIN archive_sets s ON e.container=s.id
                JOIN roots r ON s.root=r.id WHERE r.profile=$p0 AND e.id=$p1 AND e.state='Verified' AND s.state='Verified'
                """, profile, id);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                throw new IOException("Verify the archive again.");
            var hashes = MatchPolicy.Parse(r.GetString(4));
            if (MatchPolicy.Parse(required).Any(h => hashes.GetValueOrDefault(h.Key) != h.Value))
                throw new IOException("Incomplete archive evidence.");
            return new(r.GetString(0), new(r.GetString(1), r.GetString(2)), "Archive", false, false,
                new(new(r.GetString(5), r.GetInt64(3), 0, 0), hashes["SHA256"], FileAttributes.Normal, 0));
        }

        RecoveryItem[] Extract(SqliteConnection db, IReadOnlyList<RecoveryItem> plan, ArchiveWorkspace? work, CancellationToken token)
        {
            var items = plan.ToArray();
            if (work == null)
                return items;
            var service = vault.Archives(profile);
            var algorithms = vault.Scans(profile).CatalogAlgorithms(token: token);
            var requests = new List<(int Index, long Set, string Key)>();
            for (int index = 0; index < items.Length; index++)
            {
                var i = items[index];
                if (i.ArchiveId == 0)
                    continue;
                using var cmd = Command(db, "SELECT container,ordinal FROM archive_entries WHERE id=$p0", i.ArchiveId);
                using var r = cmd.ExecuteReader();
                if (!r.Read() || i.Action != RecoveryAction.Copy)
                    throw new IOException("Invalid archive plan.");
                requests.Add((index, r.GetInt64(0), r.GetString(1)));
            }
            foreach (var group in requests.GroupBy(q => q.Set))
            {
                using var cmd = Command(db, """
                    SELECT s.path,s.volumes,s.fingerprint,r.path,s.identity FROM archive_sets s JOIN roots r ON s.root=r.id
                    WHERE r.profile=$p0 AND s.id=$p1 AND s.state='Verified'
                    """, profile, group.Key);
                using var r = cmd.ExecuteReader();
                if (!r.Read())
                    throw new IOException("Stale archive review.");
                var root = new ApprovedRoot(r.GetString(3), r.GetString(4));
                var source = r.GetString(0);
                var paths = JsonSerializer.Deserialize<ArchiveVolume[]>(r.GetString(1))!.Select(x => x.Path).ToArray();
                var current = ArchiveGroup.Inspect(root, new(source, paths, false), work.Token);
                string fingerprint = ArchiveGroup.Fingerprint(current);
                if (fingerprint != r.GetString(2))
                    throw new IOException("Archive changed. Verify again.");
                r.Close();
                var staged = work.Stage(root, current);
                var entries = new ArchiveReader(new SevenZip()).Read(work, staged, source, service.Secrets(source), algorithms, true,
                    group.Select(x => x.Key).ToHashSet()).ToDictionary(x => x.Key);
                foreach (var request in group)
                {
                    var item = items[request.Index];
                    if (item.Original.Stamp.Identity != fingerprint || !entries.TryGetValue(request.Key, out var entry) ||
                        entry.Output == null || entry.Chain != item.Source || entry.State != ArchiveState.Verified)
                        throw new IOException("Archive entry unavailable. Check password and limits.");
                    var proof = ProtectedFiles.Inspect(entry.Output, item.Digests, token);
                    if (proof.Sha256 != item.Original.Sha256 || proof.Stamp.Size != item.Bytes)
                        throw new IOException("Archive content changed.");
                    items[request.Index] = item with
                    {
                        Source = entry.Output,
                        From = ProtectedFiles.Root(work.Folder),
                        Original = proof
                    };
                }
            }
            return items;
        }
    }
}
