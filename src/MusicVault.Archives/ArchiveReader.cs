using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MusicVault;

public static class LocalSecrets
{
    public static byte[] Protect(string password)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        if (password.Length is 0 or > 512 || password.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new ArgumentException("Enter a single nonempty password.");
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public static string Read(byte[] encrypted)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        var bytes = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
        try
        {
            return Encoding.UTF8.GetString(bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}

public record ArchiveEntry(string Key, string Chain, string Format, bool Solid, Member Member, ArchiveState State, string Digests, string? Output = null);

public sealed class ArchiveReader(IArchiveBackend backend)
{
    sealed class Slice(Stream input, long length, Stream? spool) : Stream
    {
        long position;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (position == length)
                return 0;
            var n = input.Read(buffer, offset, (int)Math.Min(length - position, count));
            if (n == 0)
                throw new EndOfStreamException();
            spool?.Write(buffer, offset, n);
            position += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position; set => throw new NotSupportedException();
        }
        public override void Flush()
        {
        }
        public override long Seek(long o, SeekOrigin s) => throw new NotSupportedException();
        public override void SetLength(long n) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int n) => throw new NotSupportedException();
    }

    public List<ArchiveEntry> Read(ArchiveWorkspace work, string staged, string display, IReadOnlyList<string> passwords,
        string[] algorithms, bool verify = true, ISet<string>? wanted = null)
    {
        List<ArchiveEntry> result = [];
        void Visit(string file, string chain, string parent, int depth)
        {
            if (depth > work.Limits.Depth)
                throw new ArchiveError(ArchiveState.LimitExceeded);
            var tries = passwords.Cast<string?>().DefaultIfEmpty(null).GetEnumerator();
            while (tries.MoveNext())
            {
                var password = tries.Current;
                try
                {
                    var listing = backend.List(file, password, work);
                    bool encrypted = listing.Members.Any(x => x.Encrypted);
                    bool read = verify && (!encrypted || password != null);
                    var entries = new List<ArchiveEntry>();
                    var children = new List<(string File, string Chain, string Key)>();
                    long total = 0;
                    foreach (var m in listing.Members)
                    {
                        work.Expand(m.Size, listing.Solid ? 0 : m.Packed);
                        total = checked(total + m.Size);
                    }
                    if ((double)total / Math.Max(1, work.PackedSize(file)) > work.Limits.Ratio)
                        throw new ArchiveError(ArchiveState.LimitExceeded);

                    // Group nested split sets under a random stem, never under the entry name.
                    var parts = new Dictionary<string, (string Prefix, string Main)>(StringComparer.OrdinalIgnoreCase);
                    var names = listing.Members.Select(m => m.Name).Distinct(StringComparer.OrdinalIgnoreCase);
                    foreach (var group in ArchiveGroup.Group(names))
                    {
                        if (group.Missing)
                            throw new ArchiveError(ArchiveState.MissingPart);
                        if (group.Files.Length == 1)
                            continue;
                        var stem = Guid.NewGuid().ToString("N");
                        foreach (var volume in group.Files)
                            parts.Add(volume, (stem, group.Main));
                    }
                    void Process(Stream? stream)
                    {
                        foreach (var m in listing.Members)
                        {
                            work.Token.ThrowIfCancellationRequested();
                            string key = parent + "/" + m.Ordinal;
                            string path = chain + " !" + m.Ordinal + @"\" + m.Name;
                            string hashes = "";
                            string? output = null;
                            if (stream != null)
                            {
                                bool split = parts.TryGetValue(m.Name, out var part);
                                bool nested = ArchiveGroup.Container(m.Name) && (split || wanted == null || wanted.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal)));
                                if (nested || wanted?.Contains(key) == true)
                                {
                                    work.Charge(m.Size);
                                    output = nested ? work.StageName(split ? part.Prefix : Guid.NewGuid().ToString("N"), m.Name) : Path.Combine(work.Folder, Guid.NewGuid().ToString("N") + ".bin");
                                }
                                using (var spool = output == null ? null : new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                                using (var slice = new Slice(stream, m.Size, spool))
                                {
                                    var computed = Checksums.Compute(slice, algorithms.Append("CRC32").Append("SHA256"), work.Token);
                                    if (m.Crc != "" && !m.Crc.Equals(Convert.ToHexString(computed["CRC32"]), StringComparison.OrdinalIgnoreCase))
                                        throw new ArchiveError(m.Encrypted ? ArchiveState.IncorrectPassword : ArchiveState.Corrupt);
                                    hashes = string.Join("; ", computed.Select(k => k.Key + ":" + Convert.ToHexString(k.Value)));
                                    spool?.Flush(true);
                                }
                                if (output != null && DateTime.TryParse(m.Modified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date) && date.Year >= 1602)
                                    File.SetLastWriteTimeUtc(output, date.ToUniversalTime());
                                if (nested && (!split || part.Main == m.Name))
                                    children.Add((output!, path, key));
                            }
                            entries.Add(new(key, path, listing.Format, listing.Solid, m, read ? ArchiveState.Verified :
                                m.Encrypted ? ArchiveState.Encrypted : ArchiveState.Listed, hashes, output));
                        }
                        if (stream != null && stream.ReadByte() != -1)
                            throw new ArchiveError(ArchiveState.Corrupt);
                    }
                    if (read)
                        backend.Stream(file, password, work, Process);
                    else
                        Process(null);
                    result.AddRange(entries);
                    foreach (var child in children)
                    {
                        try
                        {
                            Visit(child.File, child.Chain, child.Key, depth + 1);
                        }
                        catch (ArchiveError e)
                        {
                            int index = result.FindIndex(x => x.Key == child.Key);
                            result[index] = result[index] with
                            {
                                State = e.State
                            };
                        }
                    }
                    return;
                }
                catch (ArchiveError e) when (e.State == ArchiveState.IncorrectPassword) { }
            }
            throw new ArchiveError(ArchiveState.IncorrectPassword);
        }
        Visit(staged, display, "", 1);
        return result;
    }
}
