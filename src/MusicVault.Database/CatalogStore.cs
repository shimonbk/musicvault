using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;
using System.IO;
using System.Globalization;
namespace MusicVault;

public record CatalogRow(long Id, string Catalog, string Filename, long Bytes, string Checksum, string Directory);
public sealed class CatalogStore(Vault vault, long profile, long rootId)
{
    public long ImportTree(CancellationToken token, Action<string> progress)
    {
        token.ThrowIfCancellationRequested();
        var root = vault.Roots(profile).Single(r => r.Id == rootId && r.Kind == RootKind.Catalog).Path;
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked catalog folders cannot be imported.");
        long total = 0;
        using var db = vault.Open();
        foreach (var file in System.IO.Directory.EnumerateFiles(root, "*.csv", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false }))
        {
            token.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, file);
            progress(relative);
            using var tx = db.BeginTransaction();
            using var del = db.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM entries WHERE rootId=$root AND source=$source";
            del.Parameters.AddWithValue("$root", rootId);
            del.Parameters.AddWithValue("$source", relative);
            del.ExecuteNonQuery();
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO entries(rootId,source,filename,bytes,checksum,directory) VALUES($root,$source,$name,$bytes,$hash,$dir)";
            insert.Parameters.AddWithValue("$root", rootId);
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
            token.ThrowIfCancellationRequested();
            if (line == 0)
                throw new InvalidDataException($"{relative}: empty catalog");
            tx.Commit();
        }
        return total;
    }
    public List<CatalogRow> Page(long after, int size = 250)
    {
        using var db = vault.Open();
        using var c = db.CreateCommand();
        c.CommandText = "SELECT id,source,filename,bytes,checksum,directory FROM entries WHERE rootId=$root AND rootId IN (SELECT id FROM roots WHERE profile=$profile AND kind='Catalog') AND id>$id ORDER BY id LIMIT $size";
        if (size is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(size));
        c.Parameters.AddWithValue("$profile", profile);
        c.Parameters.AddWithValue("$root", rootId);
        c.Parameters.AddWithValue("$id", after);
        c.Parameters.AddWithValue("$size", size);
        using var r = c.ExecuteReader();
        var rows = new List<CatalogRow>();
        while (r.Read())
            rows.Add(new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.GetString(4), r.GetString(5)));
        return rows;
    }
}
