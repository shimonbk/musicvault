using System.Text;

namespace MusicVault;

public enum Layout
{
    Csv, Parent, Album, Combined, Suggest
}
public enum HeaderMode
{
    Auto, Yes, No
}
public enum Edition
{
    Required, Selected, Alternative
}

public record ImportOptions(string Delimiter = "Auto", string Encoding = "Auto", HeaderMode Header = HeaderMode.Auto,
    string Columns = "", Layout Layout = Layout.Csv, long? Destination = null, string Rules = "",
    bool CaseSensitive = false, bool Normalize = true, Edition Edition = Edition.Required, string Group = "", int Version = 1);

public record Destination(string Relative, string Display, string Key, string Warning);

public static class CatalogPaths
{
    static string[] Parts(string path)
    {
        if (path.Length == 0)
            return [];
        var parts = path.Split('/', '\\');
        foreach (var part in parts)
        {
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.Length is 0 or > 255 || part.EndsWith(' ') || part.EndsWith('.') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException($"Unsafe Windows path component “{part}”");
        }
        return parts;
    }

    public static Destination Resolve(string source, string directory, string name, ImportOptions options,
        IReadOnlyDictionary<long, string> roots)
    {
        if (Parts(name).Length != 1)
            throw new InvalidDataException("Expected a single filename");
        var csv = Parts(directory);
        var parent = Parts(Path.GetDirectoryName(source) ?? "");
        var comparer = options.CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        string Normalize(string s) => options.Normalize ? s.Normalize(NormalizationForm.FormC) : s;
        bool Same(IEnumerable<string> a, IEnumerable<string> b) =>
            a.Select(Normalize).SequenceEqual(b.Select(Normalize), comparer);
        int overlap = Math.Min(parent.Length, csv.Length);
        while (overlap > 0 && !Same(parent.TakeLast(overlap), csv.Take(overlap)))
            overlap--;
        string[] parts = options.Layout switch
        {
            Layout.Parent => parent,
            Layout.Album => [.. parent, .. Parts(Path.GetFileNameWithoutExtension(source))],
            Layout.Combined => [.. parent, .. csv.Skip(overlap)],
            Layout.Suggest when csv.Length == 0 => parent,
            _ => csv
        };
        var target = options.Destination ?? (roots.Count == 1 ? roots.Keys.Single() : (long?)null);
        int best = -1;
        string[] mapped = parts;
        foreach (var line in options.Rules.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = line.Split("=>", StringSplitOptions.TrimEntries);
            if (pair.Length != 2)
                throw new InvalidDataException("Use input => output or input => rootId|output");
            var prefix = Parts(pair[0]);
            if (!Same(prefix, parts.Take(prefix.Length)) || prefix.Length < best)
                continue;
            if (prefix.Length == best)
                throw new InvalidDataException("Conflicting mapping prefixes");
            var output = pair[1].Split('|', StringSplitOptions.TrimEntries);
            if (output.Length > 2)
                throw new InvalidDataException("Invalid mapping target");
            if (output.Length == 2)
                target = long.TryParse(output[0], out var id) && roots.ContainsKey(id) ? id :
                    throw new InvalidDataException("Unknown collection root");
            else
                target = options.Destination ?? (roots.Count == 1 ? roots.Keys.Single() : (long?)null);
            best = prefix.Length;
            mapped = [.. Parts(output[^1]), .. parts.Skip(best)];
        }
        var relative = string.Join('\\', mapped.Append(name));
        if (target == null || !roots.TryGetValue(target.Value, out var root))
            return new(relative, relative, "", "Choose a collection root");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (full.Length >= 32767 || !full.StartsWith(Path.TrimEndingDirectorySeparator(root).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Destination exceeds Windows limits or leaves its root");
        var key = Normalize(full);
        return new(relative, full, options.CaseSensitive ? key : key.ToUpperInvariant(),
            options.Layout == Layout.Suggest ? "Suggested path • review required" : "");
    }
}
