namespace MusicVault;

public sealed partial class CatalogStore
{
    public List<SourceInfo> Sources()
    {
        using var db = vault.Open();
        using var c = db.CreateCommand();
        c.CommandText = """
            SELECT m.id,m.source,m.fingerprint,m.generation,m.available,m.settings,m.format,m.edition,m.policy,
               (SELECT count(*) FROM entries e WHERE e.manifest=m.id),m.note
            FROM manifests m JOIN roots r ON m.rootId=r.id WHERE r.profile=$p AND r.id=$r ORDER BY m.source
            """;
        c.Parameters.AddWithValue("$p", profile);
        c.Parameters.AddWithValue("$r", rootId);
        using var reader = c.ExecuteReader();
        var list = new List<SourceInfo>();
        while (reader.Read())
            list.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetBoolean(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7), (Edition)reader.GetInt32(8), reader.GetInt64(9), reader.GetString(10)));
        return list;
    }

    public void ForgetMissing(long id)
    {
        var item = Sources().Single(x => x.Id == id && !x.Available);
        if (Discover(default).Contains(item.Source, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException("Source returned. Refresh instead.");
        using var db = vault.Open();
        using var c = db.CreateCommand();
        using var tx = db.BeginTransaction();
        c.Transaction = tx;
        c.CommandText = """
            DELETE FROM manifests WHERE id=$id AND rootId=$root AND available=0 AND
              (policy<>1 OR NOT EXISTS(SELECT 1 FROM manifests m JOIN roots r ON r.id=m.rootId
                WHERE r.profile=$profile AND m.policy=2 AND m.edition=manifests.edition COLLATE NOCASE))
            """;
        c.Parameters.AddWithValue("$id", id);
        c.Parameters.AddWithValue("$root", rootId);
        c.Parameters.AddWithValue("$profile", profile);
        if (c.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Reassign the edition group before removing its selected catalog.");
        c.CommandText = "DELETE FROM catalog_rules WHERE profile=$profile AND rootId=$root AND scope=$source";
        c.Parameters.AddWithValue("$source", item.Source);
        c.ExecuteNonQuery();
        tx.Commit();
    }

    public CatalogTotals Totals()
    {
        using var db = vault.Open();
        using var c = db.CreateCommand();
        c.CommandText = """
            WITH active AS (SELECT * FROM required_entries WHERE profile=$p),
            groups AS (SELECT lookup,count(DISTINCT bytes||':'||digests) variants,count(DISTINCT destination) spellings
                FROM active WHERE lookup<>'' GROUP BY lookup)
            SELECT (SELECT count(*) FROM entries e JOIN roots r ON r.id=e.rootId WHERE r.profile=$p),
                count(*),coalesce(sum(variants>1),0),
                (SELECT count(*) FROM (SELECT 1 FROM active WHERE digests<>'' GROUP BY bytes,digests HAVING count(*)>1)),
                (SELECT count(*) FROM active WHERE lookup=''),coalesce(sum(spellings>1),0) FROM groups
            """;
        c.Parameters.AddWithValue("$p", profile);
        using var r = c.ExecuteReader();
        r.Read();
        return new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5));
    }

    public List<CatalogRow> Page(long after, int size = 250, string scope = "")
    {
        if (size is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(size));
        using var db = vault.Open();
        using var c = db.CreateCommand();
        c.CommandText = """
            SELECT e.id,e.source,e.filename,e.bytes,e.checksum,e.directory,coalesce(nullif(e.digests,''),e.checksum),e.destination,
              CASE WHEN m.policy=2 THEN 'Alternative • ' ELSE '' END ||
              CASE WHEN m.available=0 THEN 'Unavailable • ' ELSE '' END ||
              CASE WHEN e.lookup<>'' AND EXISTS(SELECT 1 FROM required_entries a WHERE a.profile=$profile AND a.lookup=e.lookup
                AND (a.bytes<>e.bytes OR a.digests<>e.digests)) THEN 'Conflict • ' ELSE '' END ||
              CASE WHEN e.lookup<>'' AND EXISTS(SELECT 1 FROM required_entries a WHERE a.profile=$profile AND a.lookup=e.lookup
                AND a.destination<>e.destination) THEN 'Spelling collision • ' ELSE '' END || e.status,e.raw
            FROM entries e JOIN manifests m ON m.id=e.manifest JOIN roots r ON r.id=m.rootId
            WHERE r.profile=$profile AND r.kind='Catalog' AND e.rootId=$root AND e.id>$id AND
              ($scope='' OR e.source=$scope OR (substr($scope,-1)='\' AND substr(e.source,1,length($scope))=$scope COLLATE NOCASE))
            ORDER BY e.id LIMIT $size
            """;
        c.Parameters.AddWithValue("$profile", profile);
        c.Parameters.AddWithValue("$root", rootId);
        c.Parameters.AddWithValue("$scope", scope);
        c.Parameters.AddWithValue("$id", after);
        c.Parameters.AddWithValue("$size", size);
        using var reader = c.ExecuteReader();
        var rows = new List<CatalogRow>();
        while (reader.Read())
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9)));
        return rows;
    }
}
