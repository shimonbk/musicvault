using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MusicVault;

public enum CatalogLayout
{
    Album, Artist, AlbumFolder, Collection
}
public record GenerateOptions(string Source, string Output, string Algorithms = "CRC32", CatalogLayout Layout = CatalogLayout.Album,
    bool Header = false, string Delimiter = ",", string Encoding = "utf-8", bool ForwardSlash = false, string Exclude = "", bool SkipHidden = false);
public record GenerationPreview(long Files, long Catalogs, long Excluded, string[] Examples, string Signature);

public sealed partial class Vault
{
    public string DataDirectory => Path.GetDirectoryName(path)!;
    public string[] ProtectedRoots() => [DataDirectory, .. Profiles().SelectMany(p => Roots(p.Id)).Select(r => r.Path)];
    public static string[] Algorithms(string input)
    {
        var ids = input.ToUpperInvariant().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToArray();
        Checksums.Compute(Stream.Null, ids);
        return ids;
    }
    static string CatalogName(string relative, CatalogLayout layout)
    {
        var parts = relative.Split('\\');
        return layout switch
        {
            CatalogLayout.Collection => "Collection.csv",
            _ when parts.Length == 1 => "_Root.csv",
            CatalogLayout.Artist => parts[0] + ".csv",
            CatalogLayout.AlbumFolder => Path.Combine(parts[0], parts.Length >= 3 ? parts[1] : "", "Catalog.csv"),
            CatalogLayout.Album => Path.Combine(parts[0], parts.Length >= 3 ? parts[1] + ".csv" : "_Loose.csv"),
            _ => throw new ArgumentException("Unknown catalog layout.")
        };
    }

    public GenerationPreview Generate(GenerateOptions options, CancellationToken token = default, Action<long>? progress = null, GenerationPreview? approved = null)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.Source));
        if (!Path.IsPathFullyQualified(options.Source) || !Enum.IsDefined(options.Layout))
            throw new ArgumentException("Select a source folder and layout.");
        var identity = ScanFiles.RootIdentity(root);
        var algorithms = Algorithms(options.Algorithms);
        string[] labels = algorithms.Select(a => a.Split('/')[0]).ToArray();
        bool header = options.Header || algorithms.Length != 1 || algorithms[0] != "CRC32";
        var encoding = ReportWriter.Charset(options.Encoding, options.Encoding != "utf-8");
        ReportWriter.Csv(TextWriter.Null, labels, options.Delimiter);
        using var stage = new Publication(options.Output, [root, .. ProtectedRoots()]);
        using var control = new ScanControl();
        using var cancel = token.Register(control.Cancel);
        using var db = Open();
        Execute(db, "PRAGMA temp_store=FILE; CREATE TEMP TABLE inventory(catalog TEXT,relative TEXT,identity TEXT,size INTEGER,created INTEGER,modified INTEGER,PRIMARY KEY(catalog,relative)) WITHOUT ROWID;");
        long files = 0, excluded = 0, catalogs = 0;
        var scan = new ScanOptions(0, ScanMode.Full, algorithms, Exclude: options.Exclude, SkipHidden: options.SkipHidden);
        using (var tx = db.BeginTransaction(deferred: true))
        using (var add = Command(db, "INSERT INTO inventory VALUES($p0,$p1,$p2,$p3,$p4,$p5)", "", "", "", 0L, 0L, 0L))
        {
            add.Transaction = tx;
            foreach (var item in ScanFiles.Walk(root, DataDirectory, scan, control))
            {
                if (item.Excluded)
                {
                    excluded++;
                    continue;
                }
                if (item.Error != null)
                    throw new IOException(item.Relative + " • " + item.Error);
                var stamp = ScanFiles.Inspect(ScanFiles.Resolve(root, item.Relative));
                var args = add.Parameters;
                args[0].Value = CatalogName(item.Relative, options.Layout);
                args[1].Value = item.Relative;
                args[2].Value = stamp.Identity;
                args[3].Value = stamp.Size;
                args[4].Value = stamp.Created;
                args[5].Value = stamp.Modified;
                add.ExecuteNonQuery();
                if (++files % 500 == 0)
                    progress?.Invoke(files);
            }
            tx.Commit();
        }
        if (files == 0)
            throw new IOException("No files in scope.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            options,
            identity
        }));
        using (var cmd = Command(db, "SELECT * FROM inventory ORDER BY catalog,relative"))
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                for (int i = 0; i < 6; i++)
                    hash.AppendData(Encoding.UTF8.GetBytes(rows.GetString(i) + "\0"));
            }
        }
        var signature = Convert.ToHexString(hash.GetHashAndReset());
        if (approved != null && approved.Signature != signature)
            throw new IOException("Source or options changed. Preview again.");
        List<string> samples = [];
        long written = 0;
        using var groups = Command(db, "SELECT catalog,count(*) FROM inventory GROUP BY catalog ORDER BY catalog");
        using var list = groups.ExecuteReader();
        while (list.Read())
        {
            token.ThrowIfCancellationRequested();
            string name = list.GetString(0);
            catalogs++;
            if (samples.Count < 100)
                samples.Add($"{name}    {list.GetInt64(1):N0} files");
            if (approved == null)
                continue;
            stage.Write(name, stream =>
            {
                using var writer = new StreamWriter(stream, encoding, 65536, true);
                if (header)
                    ReportWriter.Csv(writer, ["Name", "Bytes", .. labels, "Directory"], options.Delimiter);
                using var cmd = Command(db, "SELECT relative,identity,size,created,modified FROM inventory WHERE catalog=$p0 ORDER BY relative", name);
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                {
                    var relative = rows.GetString(0);
                    var stamp = new FileStamp(rows.GetString(1), rows.GetInt64(2), rows.GetInt64(3), rows.GetInt64(4));
                    var result = ScanFiles.Process(root, new(relative), control, _ => algorithms, _ => [], _ => { });
                    if (stamp != result.Stamp)
                        throw new IOException("File changed: " + relative);
                    string directory = Path.GetDirectoryName(relative) ?? "";
                    if (options.ForwardSlash)
                        directory = directory.Replace('\\', '/');
                    ReportWriter.Csv(writer, [Path.GetFileName(relative),stamp.Size.ToString(CultureInfo.InvariantCulture),
                        ..algorithms.Select(a=>Convert.ToHexString(result.Digests[a])),directory], options.Delimiter);
                    if (++written % 100 == 0)
                        progress?.Invoke(written);
                }
            });
        }
        if (ScanFiles.RootIdentity(root) != identity)
            throw new IOException("Source folder changed.");
        if (approved != null)
        {
            if (written != files)
                throw new IOException("Incomplete catalog.");
            // A file hashed early in a long run might have changed while other folders were read.
            long checkedCount = 0;
            using var verify = Command(db, "SELECT identity,size,created,modified FROM inventory WHERE catalog=$p0 AND relative=$p1", "", "");
            foreach (var item in ScanFiles.Walk(root, DataDirectory, scan, control))
            {
                if (item.Excluded)
                    continue;
                if (item.Error != null)
                    throw new IOException(item.Relative + " • " + item.Error);
                verify.Parameters[0].Value = CatalogName(item.Relative, options.Layout);
                verify.Parameters[1].Value = item.Relative;
                using var reader = verify.ExecuteReader();
                if (!reader.Read() || new FileStamp(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)) != ScanFiles.Inspect(ScanFiles.Resolve(root, item.Relative)))
                    throw new IOException("Source changed during generation. Preview again.");
                checkedCount++;
            }
            if (checkedCount != files)
                throw new IOException("Source files disappeared during generation.");
            stage.Publish(token);
        }
        return new(files, catalogs, excluded, samples.ToArray(), signature);
    }
}
