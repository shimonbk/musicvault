namespace MusicVault;

public enum DiscoveryMode
{
    Checksum, ChecksumName, ChecksumSize, Strict, MultiChecksum, StrictMultiChecksum
}
public enum DigestPolicy
{
    All, Strongest, Selected
}
public sealed record MatchOptions(DiscoveryMode Mode = DiscoveryMode.ChecksumSize,
    DigestPolicy Policy = DigestPolicy.All, string Selected = "", bool CaseSensitive = false, bool IgnoreExtension = false);

public sealed record Expectation(long Entry, string Destination, long Bytes, string Digests, string Lookup,
    string Catalog, long Memberships, bool Conflict, bool Unavailable, bool Suggested, bool Sensitive = false, bool Normalize = true);

public sealed record Observation(long Id, string Path, long Bytes, string Digests, string Kind, long Priority,
    string Evidence, long Job, bool Reserved = false);

public sealed record Candidate(Observation File, bool SameSize, bool ExactPath, bool ExactName, bool Eligible,
    bool Complete, string Action, string Evidence)
{
    public bool ReviewOnly => !SameSize || !Complete;
    public string Path => File.Path;
    public string Source => File.Kind;
    public long Priority => File.Priority;
    public long Bytes => File.Bytes;
    public string Digests => File.Digests;
    public long Job => File.Job;
}

public sealed class CandidateOrder : IComparer<Candidate>
{
    public static readonly CandidateOrder Instance = new();
    public int Compare(Candidate? x, Candidate? y)
    {
        if (x == null || y == null)
            return x == y ? 0 : x == null ? 1 : -1;
        var order = x.ReviewOnly.CompareTo(y.ReviewOnly);
        if (order == 0)
            order = y.SameSize.CompareTo(x.SameSize);
        if (order == 0)
            order = y.ExactPath.CompareTo(x.ExactPath);
        if (order == 0)
            order = y.ExactName.CompareTo(x.ExactName);
        if (order == 0)
            order = x.Priority.CompareTo(y.Priority);
        if (order == 0)
            order = (x.Source == "Archive").CompareTo(y.Source == "Archive");
        if (order == 0)
            order = string.CompareOrdinal(x.Path, y.Path);
        return order != 0 ? order : x.File.Id.CompareTo(y.File.Id);
    }
}

public sealed class MatchPolicy
{
    readonly MatchOptions options;
    readonly Dictionary<string, string> expected;
    readonly string[] required;
    public Expectation Target
    {
        get;
    }
    public bool Resolved
    {
        get;
    }
    public string Anchor => required[0];
    public string Digest => expected[Anchor];
    public bool Weak => required.All(k => Strength(k) < 100);
    public string Required => string.Join(", ", required);

    // Explicit ordering, never infer the algorithm or trust level from hex length alone.
    static int Strength(string algorithm)
    {
        var pieces = algorithm.Split('/');
        int score = pieces[0] switch
        {
            "SHA3512" => 150,
            "SHA512" => 148,
            "SHA3384" => 145,
            "SHA384" => 144,
            "BLAKE2B" => 140,
            "SHA3256" => 135,
            "SHA256" => 134,
            "BLAKE3" => 133,
            "BLAKE2S" => 132,
            "SHA3224" => 120,
            "SHA224" => 119,
            "WHIRLPOOL" => 110,
            "TTH" or "TIGER192" or "RIPEMD160" => 70,
            "SHA1" => 60,
            "MD5" => 50,
            "MD4" or "ED2K" => 40,
            "XXH3128" => 30,
            "XXHASH64" or "XXH364" or "CRC64XZ" or "CRC64ECMA182" => 20,
            "?" => 0,
            _ => 10
        };
        if (pieces.Length == 2 && int.TryParse(pieces[1], out int bits) && bits < 224)
            return bits < 128 ? 15 : 75;
        return score;
    }

    public static Dictionary<string, string> Parse(string digests)
    {
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (var item in digests.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = item.Split(':', 2);
            if (pair.Length != 2 || pair[0] == "?" || pair[1].Length == 0 || pair[1].Length % 2 != 0 || !pair[1].All(Uri.IsHexDigit))
            {
                fields["?"] = "";
                continue;
            }
            var name = pair[0];
            if (name == "BLAKE2B" && pair[1].Length != 128 || name == "BLAKE2S" && pair[1].Length != 64)
                name += "/" + (pair[1].Length * 4);
            if (fields.TryGetValue(name, out var prior) && prior != pair[1])
                fields["?"] = "";
            fields[name] = pair[1];
        }
        return fields;
    }

    public MatchPolicy(Expectation target, MatchOptions options)
    {
        Target = target;
        this.options = options;
        expected = Parse(target.Digests);
        var ranked = expected.Keys.OrderByDescending(Strength).ThenBy(k => k, StringComparer.Ordinal).ToArray();
        required = options.Policy switch
        {
            DigestPolicy.Strongest => ranked.Take(1).ToArray(),
            DigestPolicy.Selected => options.Selected.ToUpperInvariant().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray(),
            _ => ranked
        };
        Resolved = !target.Conflict && !target.Suggested && target.Lookup.Length > 0 && !expected.ContainsKey("?") &&
            required.Length > 0 && required.All(expected.ContainsKey) &&
            (options.Mode is not (DiscoveryMode.MultiChecksum or DiscoveryMode.StrictMultiChecksum) || required.Length >= 2);
    }

    public (string State, string Evidence) Verify(Observation file)
    {
        var actual = Parse(file.Digests);
        var wrong = expected.Keys.Where(k => actual.TryGetValue(k, out var value) && value != expected[k]).ToArray();
        var missing = expected.Keys.Where(k => !actual.ContainsKey(k)).ToArray();
        List<string> flags = [];
        if (file.Bytes != Target.Bytes)
            flags.Add("Size mismatch");
        if (wrong.Length != 0)
            flags.Add("Mismatch " + string.Join(", ", wrong));
        if (missing.Length != 0)
            flags.Add("Not indexed " + string.Join(", ", missing));
        if (file.Path != Target.Destination && file.Path.Equals(Target.Destination, StringComparison.OrdinalIgnoreCase))
            flags.Add("Case only");
        if (Weak)
            flags.Add("Weak reference");
        flags.Add(file.Evidence);
        var state = file.Bytes != Target.Bytes ? "Size mismatch" :
            wrong.Any(required.Contains) ? "Checksum mismatch" :
            !Resolved || missing.Any(required.Contains) ? "Unverified" :
            file.Path == Target.Destination ? "Verified" : Discrepancy(file.Path);
        return (state, string.Join(" · ", flags));
    }

    string Discrepancy(string path)
    {
        bool name = Path.GetFileName(path) == Path.GetFileName(Target.Destination);
        bool folder = Path.GetDirectoryName(path) == Path.GetDirectoryName(Target.Destination);
        return name ? "Misplaced" : folder ? "Renamed" : "Rename + move";
    }

    public Candidate? Evaluate(Observation file)
    {
        if (!Resolved)
            return null;
        var actual = Parse(file.Digests);
        if (!required.All(k => actual.GetValueOrDefault(k) == expected[k]))
            return null;
        var sameSize = file.Bytes == Target.Bytes;
        var exact = file.Path == Target.Destination;
        var name = Path.GetFileName(file.Path);
        var wanted = Path.GetFileName(Target.Destination);
        var comparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        bool nameMatches = options.IgnoreExtension ?
            string.Equals(Path.GetFileNameWithoutExtension(name), Path.GetFileNameWithoutExtension(wanted), comparison) :
            string.Equals(name, wanted, comparison);
        bool eligible = options.Mode switch
        {
            DiscoveryMode.ChecksumName => nameMatches,
            DiscoveryMode.ChecksumSize => sameSize,
            DiscoveryMode.Strict or DiscoveryMode.StrictMultiChecksum => sameSize && nameMatches,
            _ => true
        };
        // Corrections deliberately use size and digest independently of discovery's filename rule.
        if (!eligible && !(file.Kind == "Collection" && sameSize && !exact))
            return null;
        var complete = expected.All(k => actual.GetValueOrDefault(k.Key) == k.Value);
        var action = exact ? "At destination" : file.Kind == "Archive" ? "Extract copy • archive preserved" : file.Kind == "Fills" ? "Fill" : Discrepancy(file.Path);
        var evidence = Verify(file).Evidence;
        if (!eligible)
            evidence = "Correction only · " + evidence;
        if (file.Reserved && !exact)
            evidence = "Required elsewhere · " + evidence;
        return new(file, sameSize, exact, name == wanted, eligible, complete, action, evidence);
    }

    public static KeyValuePair<string, string>? StrongSignature(Observation file)
    {
        var pair = Parse(file.Digests).Where(x => Strength(x.Key) >= 100).OrderByDescending(x => Strength(x.Key)).FirstOrDefault();
        return pair.Key == null ? null : pair;
    }
}

public sealed class CandidateSummary(MatchPolicy policy)
{
    public Candidate? Best
    {
        get; private set;
    }
    public Candidate? Correction
    {
        get; private set;
    }
    public long Count
    {
        get; private set;
    }
    public long Compatible
    {
        get; private set;
    }
    public bool Fill
    {
        get; private set;
    }
    public bool Ambiguous
    {
        get; private set;
    }
    public bool Review
    {
        get; private set;
    }
    KeyValuePair<string, string>? signature;
    Dictionary<string, string>? seen;

    public void Add(Candidate c)
    {
        Count++;
        if (c.ReviewOnly)
        {
            Review = true;
            return;
        }
        Compatible++;
        if (c.Source is "Fills" or "Archive")
            Fill = true;
        if (c.Source == "Collection" && !c.ExactPath && CandidateOrder.Instance.Compare(c, Correction) < 0)
            Correction = c;
        if (CandidateOrder.Instance.Compare(c, Best) < 0)
            Best = c;
        var hashes = MatchPolicy.Parse(c.Digests);
        if (seen == null)
        {
            seen = hashes;
            signature = MatchPolicy.StrongSignature(c.File);
        }
        else
        {
            if (hashes.Any(h => seen.TryGetValue(h.Key, out var digest) && digest != h.Value))
                Ambiguous = true;
            foreach (var hash in hashes)
                seen.TryAdd(hash.Key, hash.Value);
            if (policy.Weak && (signature is not { } strong || hashes.GetValueOrDefault(strong.Key) != strong.Value))
                Ambiguous = true;
        }
    }
}
