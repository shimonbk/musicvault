using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;

namespace MusicVault;

public record ParsedEntry(long Record, string Filename, long Bytes, string Checksums, string Directory,
    Destination Path, string Raw, string Status);
public record FormatInfo(string Delimiter, string Encoding, bool Header, string[] Names, string Mapping, string Evidence, bool Bom = false);
public record Preview(FormatInfo Format, List<ParsedEntry> Rows, List<string> Errors);

public static class Manifest
{
    static readonly Dictionary<string, int> Lengths = new()
    {
        ["CRC16ARC"] = 4,
        ["CRC16CCITTFALSE"] = 4,
        ["CRC16X25"] = 4,
        ["CRC32"] = 8,
        ["CRC32C"] = 8,
        ["ADLER32"] = 8,
        ["XXHASH32"] = 8,
        ["CRC64ECMA182"] = 16,
        ["CRC64XZ"] = 16,
        ["XXHASH64"] = 16,
        ["XXH364"] = 16,
        ["MD4"] = 32,
        ["MD5"] = 32,
        ["ED2K"] = 32,
        ["XXH3128"] = 32,
        ["SHA1"] = 40,
        ["RIPEMD160"] = 40,
        ["TIGER192"] = 48,
        ["TTH"] = 48,
        ["SHA224"] = 56,
        ["SHA3224"] = 56,
        ["SHA256"] = 64,
        ["SHA3256"] = 64,
        ["SHA384"] = 96,
        ["SHA3384"] = 96,
        ["SHA512"] = 128,
        ["SHA3512"] = 128,
        ["WHIRLPOOL"] = 128,
        ["BLAKE3"] = 64,
        ["BLAKE2B"] = 128,
        ["BLAKE2S"] = 64
    };

    static Manifest() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    static string Name(string s) => s.Trim().Replace("-", "").Replace("_", "").Replace(" ", "").ToUpperInvariant() switch
    {
        "FILE" or "FILENAME" or "NAME" or "TRACK" => "NAME",
        "SIZE" or "LENGTH" or "BYTES" or "FILESIZE" or "SIZEBYTES" => "BYTES",
        "PATH" or "FOLDER" or "DIRECTORY" or "RELATIVEPATH" or "RELATIVEDIRECTORY" or "DIR" => "DIR",
        "HASH" or "DIGEST" or "CHECKSUM" or "AUTO" => "HASH",
        "XXH32" => "XXHASH32",
        "XXH64" => "XXHASH64",
        "" => "-",
        var key => key
    };

    static string[] Infer(string[] fields)
    {
        // Only reorder a headerless row when the filename, size and digest are distinguishable.
        var defaults = new[] { "NAME", "BYTES", "HASH", "DIR" }.Take(fields.Length)
            .Concat(Enumerable.Repeat("-", Math.Max(0, fields.Length - 4))).ToArray();
        if (fields.Length is not (3 or 4))
            return defaults;
        var indexes = Enumerable.Range(0, fields.Length).ToArray();
        var names = indexes.Where(i => Path.HasExtension(fields[i]) && !fields[i].Contains('\\') && !fields[i].Contains('/')).ToList();
        var sizes = indexes.Where(i => long.TryParse(fields[i], NumberStyles.None, CultureInfo.InvariantCulture, out _)).ToList();
        var hashes = indexes.Where(i => fields[i].Contains(':') && !CatalogPaths.DrivePath(fields[i]) ||
            (Lengths.ContainsValue(fields[i].Length) && fields[i].All(Uri.IsHexDigit) && !sizes.Contains(i))).ToList();
        if (names.Count != 1 || sizes.Count != 1 || hashes.Count != 1 || new[] { names[0], sizes[0], hashes[0] }.Distinct().Count() != 3)
            return defaults;
        var roles = Enumerable.Repeat("DIR", fields.Length).ToArray();
        roles[names[0]] = "NAME";
        roles[sizes[0]] = "BYTES";
        roles[hashes[0]] = "HASH";
        return roles;
    }

    public static string Evidence(string checksums)
    {
        return string.Join(" • ", checksums.Split("; ").Select(value =>
        {
            if (!value.StartsWith("?:"))
                return value.Split(':')[0] + " (mapped)";
            var candidates = Lengths.Where(x => x.Value == value.Length - 2).Select(x => x.Key);
            return $"Unconfirmed {value.Length - 2} hex digits. Candidates include {string.Join(", ", candidates.DefaultIfEmpty("variable-length hashes"))}";
        }));
    }

    static string Check(string role, string value, bool sample)
    {
        var pair = value.Split(':', 2);
        if (pair.Length == 2 && pair[0].ToUpperInvariant() is not ("HEX" or "DEC" or "BASE32" or "BASE64"))
        {
            var tag = Name(pair[0]);
            if (!Lengths.ContainsKey(tag) || (role != "HASH" && tag != role))
                throw new InvalidDataException("Unrecognized or conflicting algorithm tag");
            role = tag;
            value = pair[1];
        }
        if (sample && role == "HASH" && value.Length == 8)
            role = "CRC32";
        bool generic = role == "HASH";
        var length = generic ? 0 : Lengths[role];
        value = DigestText.Canonical(role, value, length);
        bool size = generic ? value.Length is >= 4 and <= 128 :
            role is "BLAKE2B" or "BLAKE2S" ? value.Length <= length : value.Length == length;
        if (!size || value.Length == 0 || value.Length % 2 != 0 || !value.All(Uri.IsHexDigit))
            throw new InvalidDataException($"Invalid {role} digest syntax or length");
        return (generic ? "?" : role) + ":" + value.ToUpperInvariant();
    }

    static (Encoding, int) Detect(Stream stream, string encoding)
    {
        Span<byte> bytes = stackalloc byte[3];
        int count = stream.ReadAtLeast(bytes, 3, false);
        var prefix = bytes[..count];
        int code = prefix.StartsWith(Encoding.UTF8.Preamble) ? 65001 :
            prefix.StartsWith(Encoding.Unicode.Preamble) ? 1200 :
            prefix.StartsWith(Encoding.BigEndianUnicode.Preamble) ? 1201 : 0;
        var chosen = encoding == "Auto" ? Encoding.GetEncoding(code == 0 ? 65001 : code) : Encoding.GetEncoding(encoding);
        if (code != 0 && code != chosen.CodePage)
            throw new InvalidDataException("Encoding conflicts with BOM");
        return (Encoding.GetEncoding(chosen.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
            code == 0 ? 0 : chosen.Preamble.Length);
    }

    static string Separator(Stream stream, Encoding encoding, int offset)
    {
        stream.Position = offset;
        using var reader = new StreamReader(stream, encoding, false, 4096, true);
        var counts = new Dictionary<char, int> { [','] = 0, [';'] = 0, ['\t'] = 0, ['|'] = 0 };
        bool quote = false;
        for (int i = 0; i < 65536 && reader.Read() is int next && next >= 0; i++)
        {
            var c = (char)next;
            if (c == '"')
                quote = !quote;
            if (quote)
                continue;
            if (c is '\r' or '\n' && counts.Values.Sum() > 0)
                break;
            if (counts.ContainsKey(c))
                counts[c]++;
        }
        return counts.MaxBy(p => p.Value).Key.ToString();
    }

    public static Preview Read(Stream stream, string source, ImportOptions options, IReadOnlyDictionary<long, string> roots,
        CancellationToken token, Action<ParsedEntry>? publish = null, int limit = 20, bool knownSample = false)
    {
        var (encoding, offset) = Detect(stream, options.Encoding);
        string separator = options.Delimiter == "Auto" ? Separator(stream, encoding, offset) : options.Delimiter;
        stream.Position = offset;
        using var parser = new TextFieldParser(stream, encoding, false, true);
        parser.SetDelimiters(separator);
        parser.TrimWhiteSpace = false;
        parser.HasFieldsEnclosedInQuotes = true;
        var rows = new List<ParsedEntry>();
        var errors = new List<string>();
        FormatInfo? format = null;
        long record = 0;
        string[] roles = [];
        while ((publish != null || rows.Count + errors.Count < limit) && !parser.EndOfData)
        {
            token.ThrowIfCancellationRequested();
            record++;
            int column = 0;
            try
            {
                var fields = parser.ReadFields() ?? throw new InvalidDataException("Missing fields");
                if (format == null)
                {
                    var inferred = fields.Select(Name).ToArray();
                    bool header = options.Header == HeaderMode.Yes || (options.Header == HeaderMode.Auto &&
                        inferred.Contains("NAME") && inferred.Contains("BYTES"));
                    roles = options.Columns.Length > 0 ? options.Columns.Split(',').Select(Name).ToArray() :
                        header ? inferred.Select(x => Lengths.ContainsKey(x) || x is "HASH" or "NAME" or "DIR" or "BYTES" ? x : "-").ToArray() :
                        Infer(fields);
                    if (roles.Length != fields.Length || roles.Count(r => r == "NAME") != 1 ||
                        roles.Count(r => r == "BYTES") != 1 || roles.Count(r => r == "DIR") > 1 ||
                        !roles.Any(r => r == "HASH" || Lengths.ContainsKey(r)) ||
                        roles.Any(r => r is not ("NAME" or "BYTES" or "DIR" or "HASH" or "-" or "IGNORE") && !Lengths.ContainsKey(r)))
                        throw new InvalidDataException("Map columns in file order using NAME, BYTES, HASH or algorithm, DIR and - for ignored fields");
                    format = new(separator, encoding.WebName, header, header ? fields : [], string.Join(",", roles),
                        options.Columns.Length > 0 ? "Explicit mapping" : header ? "Header labels" : knownSample ? "Confirmed sample fingerprint • CRC32" : "Suggested from position and types • review", offset > 0);
                    if (header)
                        continue;
                }
                if (fields.Length != roles.Length)
                    throw new InvalidDataException($"Expected {roles.Length} columns");
                string Field(string role)
                {
                    column = Array.IndexOf(roles, role) + 1;
                    return column == 0 ? "" : fields[column - 1];
                }
                if (!long.TryParse(Field("BYTES"), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes))
                    throw new InvalidDataException("Invalid nonnegative 64-bit byte count");
                var hashes = new List<string>();
                for (int i = 0; i < roles.Length; i++)
                {
                    if (roles[i] != "HASH" && !Lengths.ContainsKey(roles[i]))
                        continue;
                    column = i + 1;
                    hashes.Add(Check(roles[i], fields[i], !format.Header && options.Columns.Length == 0 &&
                        fields.Length == 4 && separator == "," && knownSample));
                }
                var name = Field("NAME");
                if (name.Length == 0 || name.Contains('/') || name.Contains('\\') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                    throw new InvalidDataException("Invalid filename");
                var directory = Field("DIR");
                var path = CatalogPaths.Resolve(source, directory, name, options, roots);
                var status = string.Join(" • ", new[] { hashes.Any(h => h.StartsWith('?')) ? "Ambiguous hash" : "", path.Warning }.Where(x => x != ""));
                var entry = new ParsedEntry(record, name, bytes, string.Join("; ", hashes.Order(StringComparer.Ordinal)),
                    directory, path, JsonSerializer.Serialize(fields), status.Length == 0 ? "Unverified" : status);
                if (publish != null)
                    publish(entry);
                else
                    rows.Add(entry);
            }
            catch (Exception ex) when (ex is InvalidDataException or MalformedLineException)
            {
                errors.Add($"{source} • record {record}, column {(column == 0 ? "mapping" : column)}: {ex.Message}");
                if (format == null || errors.Count >= 100)
                    break;
            }
        }
        if (format == null || record <= (format.Header ? 1 : 0))
            throw new InvalidDataException(errors.FirstOrDefault() ?? $"{source}: empty catalog");
        if (publish != null && errors.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        return new(format, rows, errors);
    }
}
