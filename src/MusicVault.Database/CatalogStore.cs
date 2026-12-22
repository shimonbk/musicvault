using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;
using System.IO;
using System.Globalization;
namespace MusicVault;

public record CatalogRow(long Id, string Catalog, string Filename, long Bytes, string Checksum, string Directory);
public sealed class CatalogStore
{
    readonly string connectionString;
    public CatalogStore(string path)
    {
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var c = db.CreateCommand();
        c.CommandText = """
 PRAGMA journal_mode=WAL;
 CREATE TABLE IF NOT EXISTS catalog(id INTEGER PRIMARY KEY, root TEXT NOT NULL, source TEXT NOT NULL, filename TEXT NOT NULL, bytes INTEGER NOT NULL, checksum TEXT NOT NULL, directory TEXT NOT NULL);
 CREATE INDEX IF NOT EXISTS ix_source ON catalog(root,source);
 CREATE INDEX IF NOT EXISTS ix_checksum ON catalog(checksum,bytes);
 """;
        c.ExecuteNonQuery();
    }
    SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        return c;
    }
    public long ImportTree(string root, CancellationToken token, Action<string> progress)
    {
        root = Path.GetFullPath(root);
        long total = 0;
        using var db = Open();
        foreach (var file in System.IO.Directory.EnumerateFiles(root, "*.csv", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file);
            progress(relative);
            using var tx = db.BeginTransaction();
            using var del = db.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM catalog WHERE root=$root AND source=$source";
            del.Parameters.AddWithValue("$root", root);
            del.Parameters.AddWithValue("$source", relative);
            del.ExecuteNonQuery();
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO catalog(root,source,filename,bytes,checksum,directory) VALUES($root,$source,$name,$bytes,$hash,$dir)";
            insert.Parameters.AddWithValue("$root", root);
            insert.Parameters.AddWithValue("$source", relative);
            foreach (var key in new[] { "$name", "$bytes", "$hash", "$dir" })
                insert.Parameters.Add(new SqliteParameter(key, null));
            using var parser = new TextFieldParser(file);
            parser.SetDelimiters(",");
            parser.HasFieldsEnclosedInQuotes = true;
            parser.TrimWhiteSpace = false;
            long line = 0;
            while (!parser.EndOfData)
            {
                token.ThrowIfCancellationRequested();
                var fields = parser.ReadFields();
                line++;
                if (fields is null || fields.Length != 4 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes < 0 || fields[2].Length != 8 || !fields[2].All(Uri.IsHexDigit))
                    throw new InvalidDataException($"{relative}: invalid row {line}");
                insert.Parameters["$name"].Value = fields[0];
                insert.Parameters["$bytes"].Value = bytes;
                insert.Parameters["$hash"].Value = fields[2].ToUpperInvariant();
                insert.Parameters["$dir"].Value = fields[3];
                insert.ExecuteNonQuery();
                total++;
            }
            tx.Commit();
        }
        return total;
    }
    public List<CatalogRow> Page(long after, int size = 250)
    {
        using var db = Open();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT id,source,filename,bytes,checksum,directory FROM catalog WHERE id>$id ORDER BY id LIMIT $size";
        c.Parameters.AddWithValue("$id", after);
        c.Parameters.AddWithValue("$size", size);
        using var r = c.ExecuteReader();
        var rows = new List<CatalogRow>();
        while (r.Read())
            rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5)));
        return rows;
    }
}
