using System.Text;
using System.Globalization;
using System.IO.Compression;
using System.Xml;

namespace MusicVault;

// Publish a complete directory with a single non-replacing rename.
public sealed class Publication : IDisposable
{
    readonly PathPins pins = new();
    readonly string destination;
    readonly ApprovedRoot stage;
    bool published;
    public Publication(string output, params string[] forbidden)
    {
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
        var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Choose a new child folder.");
        if (!Path.IsPathFullyQualified(output) || ScanFiles.Managed(destination) || forbidden.Any(root => ScanFiles.IsUnder(root, destination)))
            throw new IOException("Choose a new folder outside the source, library roots and application Data.");
        try
        {
            pins.Validate(ProtectedFiles.Root(parent), destination);
            if (ProtectedFiles.Exists(destination))
                throw new IOException("Output already exists. Choose a new name.");
            var temp = Path.Combine(parent, ".mv-" + Guid.NewGuid().ToString("N") + ".partial");
            Directory.CreateDirectory(temp);
            stage = ProtectedFiles.Root(temp);
        }
        catch { pins.Dispose(); throw; }
    }
    public void Write(string relative, Action<Stream> write)
    {
        var file = ScanFiles.Resolve(stage.Path, relative);
        using var lockPath = new PathPins();
        lockPath.Validate(stage, file, true);
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        write(output);
        output.Flush(true);
    }
    public void Publish(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ScanFiles.RootIdentity(stage.Path) != stage.Identity)
            throw new IOException("Staging folder changed.");
        Directory.Move(stage.Path, destination);
        published = true;
    }
    public void Dispose()
    {
        try
        {
            if (!published && Directory.Exists(stage.Path) && ScanFiles.RootIdentity(stage.Path) == stage.Identity)
                Directory.Delete(stage.Path, true);
        }
        finally { pins.Dispose(); }
    }
}

public static class ReportWriter
{
    public static Encoding Charset(string name, bool bom = false)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var e = Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        if (e.CodePage == 65001)
            return new UTF8Encoding(bom, true);
        if (e.CodePage is 1200 or 1201)
            return new UnicodeEncoding(e.CodePage == 1201, bom, true);
        if (e.CodePage is not (>= 1250 and <= 1258 or 20127 or 28591))
            throw new ArgumentException("Unsupported output encoding.");
        return e;
    }
    public static void Csv(TextWriter writer, IEnumerable<string> fields, string delimiter, bool safe = false)
    {
        if (delimiter is not ("," or ";" or "\t" or "|"))
            throw new ArgumentException("Invalid delimiter.");
        bool first = true;
        foreach (var value in fields)
        {
            if (!first)
                writer.Write(delimiter);
            first = false;
            string s = value;
            if (safe && (s.TrimStart().TrimStart('\uFEFF').TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@' or '＝' or '＋' or '－' or '＠' || s.StartsWith('\t') || s.StartsWith('\r') || s.StartsWith('\n')))
                s = "'" + s;
            if (s.Contains(delimiter) || s.IndexOfAny(['"', '\r', '\n']) >= 0)
            {
                writer.Write('"');
                writer.Write(s.Replace("\"", "\"\""));
                writer.Write('"');
            }
            else
                writer.Write(s);
        }
        writer.WriteLine();
    }

    public static long Workbook(Stream output, string[] headers, IEnumerable<string[]> rows, CancellationToken token = default)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, true);
        const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string pkg = "http://schemas.openxmlformats.org/package/2006/relationships";
        const string types = "http://schemas.openxmlformats.org/package/2006/content-types";
        const string mime = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
        void Part(string name, string element, string ns, Action<XmlWriter> body)
        {
            using var stream = zip.CreateEntry(name, CompressionLevel.Fastest).Open();
            using var xml = XmlWriter.Create(stream, new()
            {
                Encoding = new UTF8Encoding(false)
            });
            xml.WriteStartElement(element, ns);
            body(xml);
            xml.WriteEndElement();
        }
        void Row(XmlWriter x, string[] fields)
        {
            x.WriteStartElement("row", main);
            foreach (string s in fields)
            {
                if (s.Length > 32767)
                    throw new InvalidDataException("Cell exceeds Excel limits. Export as CSV.");
                x.WriteStartElement("c", main);
                x.WriteAttributeString("t", "inlineStr");
                x.WriteStartElement("is", main);
                x.WriteStartElement("t", main);
                x.WriteAttributeString("xml", "space", null, "preserve");
                x.WriteString(s);
                x.WriteEndElement();
                x.WriteEndElement();
                x.WriteEndElement();
            }
            x.WriteEndElement();
        }
        List<(string Name, long Count)> sheets = [];
        long total = 0;
        using var e = rows.GetEnumerator();
        bool more = e.MoveNext();
        do
        {
            token.ThrowIfCancellationRequested();
            int n = sheets.Count + 1;
            int count = 0;
            Part($"xl/worksheets/sheet{n}.xml", "worksheet", main, x =>
            {
                x.WriteStartElement("sheetData", main);
                Row(x, headers);
                while (more && count < 1048575)
                {
                    token.ThrowIfCancellationRequested();
                    Row(x, e.Current);
                    count++;
                    more = e.MoveNext();
                }
                x.WriteEndElement();
            });
            sheets.Add(($"Data {n}", count));
            total += count;
        } while (more);
        Part($"xl/worksheets/sheet{sheets.Count + 1}.xml", "worksheet", main, x =>
        {
            x.WriteStartElement("sheetData", main);
            Row(x, ["Worksheet", "Records excluding header"]);
            foreach (var sheet in sheets)
                Row(x, [sheet.Name, sheet.Count.ToString(CultureInfo.InvariantCulture)]);
            x.WriteEndElement();
        });
        sheets.Add(("Manifest", 0));
        void Link(XmlWriter x, int n, string kind, string target)
        {
            x.WriteStartElement("Relationship", pkg);
            x.WriteAttributeString("Id", "rId" + n);
            x.WriteAttributeString("Type", rel + "/" + kind);
            x.WriteAttributeString("Target", target);
            x.WriteEndElement();
        }
        Part("_rels/.rels", "Relationships", pkg, x => Link(x, 1, "officeDocument", "xl/workbook.xml"));
        Part("xl/_rels/workbook.xml.rels", "Relationships", pkg, x =>
        {
            for (int i = 1; i <= sheets.Count; i++)
                Link(x, i, "worksheet", $"worksheets/sheet{i}.xml");
        });
        Part("xl/workbook.xml", "workbook", main, x =>
        {
            x.WriteStartElement("sheets", main);
            for (int i = 1; i <= sheets.Count; i++)
            {
                x.WriteStartElement("sheet", main);
                x.WriteAttributeString("name", sheets[i - 1].Name);
                x.WriteAttributeString("sheetId", i.ToString());
                x.WriteAttributeString("r", "id", rel, "rId" + i);
                x.WriteEndElement();
            }
            x.WriteEndElement();
        });
        Part("[Content_Types].xml", "Types", types, x =>
        {
            x.WriteStartElement("Default", types);
            x.WriteAttributeString("Extension", "rels");
            x.WriteAttributeString("ContentType", "application/vnd.openxmlformats-package.relationships+xml");
            x.WriteEndElement();
            void Override(string path, string type)
            {
                x.WriteStartElement("Override", types);
                x.WriteAttributeString("PartName", path);
                x.WriteAttributeString("ContentType", mime + type + "+xml");
                x.WriteEndElement();
            }
            Override("/xl/workbook.xml", "sheet.main");
            for (int i = 1; i <= sheets.Count; i++)
                Override($"/xl/worksheets/sheet{i}.xml", "worksheet");
        });
        return total;
    }
}
