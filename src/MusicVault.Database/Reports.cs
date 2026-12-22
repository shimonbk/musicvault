using Microsoft.Data.Sqlite;
using System.Globalization;
using System.Text.Json;

namespace MusicVault;

public enum ReportKind
{
    Files, Candidates, Catalogs, Artists, Albums, Recovery, Errors, Scans, MissingCatalogs
}
public enum ReportFormat
{
    SpreadsheetCsv, Xlsx, ExactCsv
}
public record ReportOptions(string Output, ReportKind Kind = ReportKind.Files, ReportFormat Format = ReportFormat.SpreadsheetCsv,
    MatchFilter Filter = MatchFilter.All, string Search = "", string Encoding = "utf-8", string Delimiter = ",", long CatalogRoot = 0, bool IncludeEmpty = false);

public sealed partial class Vault
{
    public long Export(long profile, ReportOptions o, CancellationToken token = default, Action<long>? progress = null)
    {
        if (!Enum.IsDefined(o.Kind) || !Enum.IsDefined(o.Format) || !Enum.IsDefined(o.Filter))
            throw new ArgumentException("Invalid report options.");
        using var stage = new Publication(o.Output, ProtectedRoots());
        var matcher = Matches(profile);
        bool historical = o.Kind is ReportKind.Recovery or ReportKind.Scans or ReportKind.Errors;
        if (!historical && matcher.Totals() == null)
            throw new IOException("Run matching first.");
        long count = 0;
        void Tick()
        {
            token.ThrowIfCancellationRequested();
            if (++count % 500 == 0)
                progress?.Invoke(count);
        }
        if (o.Kind == ReportKind.MissingCatalogs)
            MissingCatalogs(profile, o, stage, token, Tick);
        else
        {
            string[] header = o.Kind switch
            {
                ReportKind.Files => ["Destination", "Status", "Evidence", "Bytes", "Checksums", "Observed", "Observed checksums", "Chosen source", "Candidates", "Catalog", "Proposed action"],
                ReportKind.Candidates => ["Destination", "Source", "Location", "Bytes", "Checksums", "Evidence", "Action", "Review only", "Chosen"],
                ReportKind.Recovery => ["Batch", "Created UTC", "State", "Detail", "Retention days"],
                ReportKind.Errors => ["Job", "Root", "Relative path", "Diagnostic", "Excluded"],
                ReportKind.Scans => ["Job", "Root", "Mode", "Started UTC", "Ended UTC", "State", "Files", "Bytes", "Cache hits", "Errors", "Skipped", "Detail"],
                _ => ["Catalog root", o.Kind.ToString(), "References", "Verified", "Missing", "Mismatched", "Correctable", "Unresolved"]
            };
            IEnumerable<string[]> Rows()
            {
                foreach (var row in ReportRows(profile, o, token))
                {
                    Tick();
                    yield return row;
                }
            }
            if (o.Format == ReportFormat.Xlsx)
                stage.Write(o.Kind + ".xlsx", stream => ReportWriter.Workbook(stream, header, Rows(), token));
            else
                stage.Write(o.Kind + ".csv", stream =>
                {
                    using var writer = new StreamWriter(stream, ReportWriter.Charset(o.Encoding, true), 65536, true);
                    ReportWriter.Csv(writer, header, o.Delimiter);
                    foreach (var row in Rows())
                        ReportWriter.Csv(writer, row, o.Delimiter, o.Format == ReportFormat.SpreadsheetCsv);
                });
        }
        stage.Publish(token);
        return count;
    }

    IEnumerable<string[]> ReportRows(long profile, ReportOptions o, CancellationToken token)
    {
        if (o.Kind is ReportKind.Files or ReportKind.Candidates)
        {
            if (o.Kind == ReportKind.Candidates && MatchView.Physical(o.Filter))
                throw new ArgumentException("Choose a destination filter for candidates.");
            var matches = Matches(profile);
            using var view = matches.Select(new(o.Filter, o.Search), token);
            for (long offset = 0; offset < view.Count; offset += 150)
                foreach (var r in view.Page(offset, token))
                {
                    if (o.Kind == ReportKind.Files)
                    {
                        yield return [r.Destination, r.Status, r.Flags, r.Size.ToString(), r.Digests, r.Actual, r.ActualHashes, r.Source, r.Candidates.ToString(), r.Catalog, r.Preview];
                        continue;
                    }
                    if (r.Candidates == 0)
                        continue;
                    Candidate? cursor = null;
                    while (true)
                    {
                        var candidates = matches.Candidates(r.Id, cursor, 500, token);
                        foreach (var c in candidates)
                            yield return [r.Destination, c.Path, c.Source, c.Bytes.ToString(), c.Digests, c.Evidence, c.Action, c.ReviewOnly.ToString(), (c.File.Id == r.Choice).ToString()];
                        if (candidates.Count < 500)
                            break;
                        cursor = candidates[^1];
                    }
                }
            view.Check();
            yield break;
        }
        using var db = Open();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        db.CreateFunction<string, string>("scope", source =>
        {
            var parts = source.Split('\\', '/');
            return o.Kind switch
            {
                ReportKind.Artists => parts.Length > 1 ? parts[0] : "(root)",
                ReportKind.Albums => parts.Length >= 3 ? Path.Combine(parts[0], parts[1]) : Path.ChangeExtension(source, null)!,
                _ => source
            };
        });
        db.CreateFunction<string, bool>("included", s => s.Contains(o.Search, StringComparison.OrdinalIgnoreCase));
        var sql = o.Kind switch
        {
            ReportKind.Recovery => "SELECT id,created,state,detail,retention FROM recovery_batches WHERE profile=$p0 ORDER BY rowid",
            ReportKind.Errors => """
                SELECT j.id,r.path,e.relative,e.description,e.excluded FROM scan_events e JOIN scan_jobs j ON e.job=j.id
                JOIN roots r ON r.id=j.rootId WHERE r.profile=$p0 ORDER BY e.id
                """,
            ReportKind.Scans => """
                SELECT j.id,r.path,j.mode,j.started,j.ended,j.state,j.files,j.bytes,j.hits,j.errors,j.skipped,j.detail
                FROM scan_jobs j JOIN roots r ON r.id=j.rootId WHERE r.profile=$p0 ORDER BY j.id
                """,
            _ => """
                SELECT r.path,scope(e.source),count(*),sum(m.status='Verified'),sum(m.missing),sum(m.mismatch),sum(m.correction),sum(m.unresolved)
                FROM match_results m JOIN entries a ON a.id=m.entry JOIN required_entries e ON e.profile=m.profile AND
                ((a.lookup<>'' AND a.lookup=e.lookup) OR e.id=m.entry) JOIN roots r ON r.id=e.rootId
                WHERE m.profile=$p0 AND included(e.source) AND ($p1=0 OR e.rootId=$p1)
                GROUP BY r.id,scope(e.source) ORDER BY r.id,scope(e.source)
                """
        };
        using var cmd = Command(db, sql, profile, o.CatalogRoot);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            var row = Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "").ToArray();
            if (o.Kind is ReportKind.Recovery or ReportKind.Scans or ReportKind.Errors && !row.Any(s => s.Contains(o.Search, StringComparison.OrdinalIgnoreCase)))
                continue;
            yield return row;
        }
    }

    void MissingCatalogs(long profile, ReportOptions o, Publication stage, CancellationToken token, Action tick)
    {
        if (o.Filter is not (MatchFilter.Missing or MatchFilter.Unresolved))
            throw new ArgumentException("Choose Missing or Unresolved for catalog export.");
        var roots = Roots(profile).Where(r => r.Kind == RootKind.Catalog && (o.CatalogRoot == 0 || r.Id == o.CatalogRoot)).ToList();
        if (roots.Count == 0)
            throw new ArgumentException("Choose a catalog root.");
        using var db = Open();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        db.CreateFunction<string, bool>("included", s => s.Contains(o.Search, StringComparison.OrdinalIgnoreCase));
        Execute(db, """
            CREATE TEMP TABLE absent(id INTEGER PRIMARY KEY);
            INSERT INTO absent SELECT e.id FROM match_results m JOIN entries a ON a.id=m.entry
            JOIN required_entries e ON e.profile=m.profile AND e.lookup=a.lookup
            WHERE m.profile=$p0 AND a.lookup<>'' AND m.missing=1 AND m.status NOT IN ('Offline','Access error')
              AND ($p1=0 OR m.unresolved=1) AND ($p2=0 OR e.rootId=$p2) AND (included(e.source) OR included(e.destination));
            """, profile, o.Filter == MatchFilter.Unresolved, o.CatalogRoot);
        foreach (var root in roots)
        {
            using var cmd = Command(db, "SELECT id,source,format FROM manifests WHERE rootId=$p0 AND policy IN (0,1) ORDER BY id", root.Id);
            using var catalogs = cmd.ExecuteReader();
            while (catalogs.Read())
            {
                token.ThrowIfCancellationRequested();
                string relative = catalogs.GetString(1);
                if (!relative.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || Path.IsPathRooted(relative))
                    throw new InvalidDataException("Invalid source path.");
                using var select = Command(db, "SELECT raw FROM entries WHERE manifest=$p0 AND id IN (SELECT id FROM absent) ORDER BY id", catalogs.GetInt64(0));
                using var rows = select.ExecuteReader();
                bool more = rows.Read();
                if (!more && !o.IncludeEmpty)
                    continue;
                var format = JsonSerializer.Deserialize<FormatInfo>(catalogs.GetString(2)) ?? throw new InvalidDataException("Refresh the catalog first.");
                stage.Write(roots.Count == 1 ? relative : Path.Combine("Root-" + root.Id, relative), stream =>
                {
                    using var writer = new StreamWriter(stream, ReportWriter.Charset(format.Encoding, format.Bom), 65536, true);
                    if (format.Header)
                        ReportWriter.Csv(writer, format.Names, format.Delimiter);
                    while (more)
                    {
                        tick();
                        ReportWriter.Csv(writer, JsonSerializer.Deserialize<string[]>(rows.GetString(0))!, format.Delimiter);
                        more = rows.Read();
                    }
                });
            }
        }
    }
}
