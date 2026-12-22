using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;

namespace MusicVault;

public record ArchiveLimits(int Depth = 5, long Temporary = 50L << 30, long Entry = 8L << 30, long Expanded = 100L << 30,
    int Count = 100000, int Ratio = 1000, int Seconds = 1800, string Temp = "")
{
    public void Validate()
    {
        if (Depth is < 1 or > 32 || Temporary <= 0 || Entry <= 0 || Expanded <= 0 || Count is < 1 or > 500000 ||
            Ratio <= 0 || Seconds is < 1 or > 86400)
            throw new ArgumentException("Invalid archive limits.");
    }
}
public enum ArchiveState
{
    Listed, Verified, Encrypted, IncorrectPassword, MissingPart, Corrupt, Unsupported, Unsafe, LimitExceeded, Unavailable, Changed
}
public sealed class ArchiveError(ArchiveState state) : IOException(state.ToString())
{
    public ArchiveState State => state;
}
public record ArchiveVolume(string Path, Proof Proof);
public record ArchiveGroup(string Main, string[] Files, bool Missing)
{
    static readonly Regex split = new(@"^(.*?)(?:\.part(\d+)\.rar|\.(\d{3,})|\.([rz])(\d{2,}))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool Container(string name) => Regex.IsMatch(name, @"\.(rar|zip|7z|[rz]\d{2,}|(7z|zip|rar)\.\d{3,})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static IEnumerable<ArchiveGroup> Group(IEnumerable<string> files)
    {
        var volumes = new Dictionary<string, List<(int Index, string Path)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in files.Where(Container))
        {
            var m = split.Match(path);
            string key = path;
            int n = 0;
            if (m.Success)
            {
                var stem = m.Groups[1].Value;
                if (m.Groups[2].Success || m.Groups[3].Success)
                {
                    string part = m.Groups[m.Groups[2].Success ? 2 : 3].Value;
                    n = int.TryParse(part, out var value) ? value - 1 : -1;
                    var first = new string('0', part.Length - 1) + "1";
                    key = stem + (m.Groups[2].Success ? ".part" + first + ".rar" : "." + first);
                }
                else
                {
                    bool rar = m.Groups[4].Value.Equals("r", StringComparison.OrdinalIgnoreCase);
                    key = stem + (rar ? ".rar" : ".zip");
                    n = int.TryParse(m.Groups[5].Value, out var number) ? (rar ? number + 1 : number) : -1;
                }
            }
            if (!volumes.TryGetValue(key, out var group))
                volumes[key] = group = [];
            group.Add((n, path));
        }
        foreach (var pair in volumes)
        {
            var ordered = pair.Value.OrderBy(v => v.Index).ToArray();
            yield return new(ordered[0].Path, ordered.Select(v => v.Path).ToArray(), ordered.Where((v, i) => v.Index != i).Any());
        }
    }
    public static ArchiveVolume[] Inspect(ApprovedRoot root, ArchiveGroup group, CancellationToken token)
    {
        if (group.Missing)
            throw new ArchiveError(ArchiveState.MissingPart);
        using var pins = new PathPins();
        return group.Files.Select(path =>
        {
            pins.Validate(root, path);
            return new ArchiveVolume(path, ProtectedFiles.Inspect(path, "", token));
        }).ToArray();
    }
    public static string Fingerprint(IEnumerable<ArchiveVolume> volumes) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join("\n", volumes.Select(v => v.Path + "|" + v.Proof.Stamp + "|" + v.Proof.Sha256)))));
}

public sealed class ArchiveWorkspace : IDisposable
{
    static readonly SemaphoreSlim worker = new(1);
    readonly PathPins pins = new();
    readonly CancellationTokenSource deadline;
    public ArchiveLimits Limits
    {
        get;
    }
    public CancellationToken Token => deadline.Token;
    public string Folder
    {
        get;
    }
    long temporary, expanded;
    int count;
    public ArchiveWorkspace(string data, ArchiveLimits limits, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();
        limits.Validate();
        Limits = limits;
        worker.Wait(token);
        try
        {
            deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(limits.Seconds));
            string parent = limits.Temp == "" ? Path.Combine(data, "Temp") : limits.Temp;
            if (!Path.IsPathFullyQualified(parent) || parent.StartsWith(@"\\") || !Directory.Exists(parent))
                throw new IOException("Choose a local existing temporary folder.");
            parent = Path.GetFullPath(parent);
            pins.Pin(parent);
            Folder = Path.Combine(parent, "mv-" + Guid.NewGuid().ToString("N"));
            var security = new DirectorySecurity();
            var user = WindowsIdentity.GetCurrent().User!;
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new(user, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(Folder).Create(security);
            var ticket = Path.Combine(data, "Temp", Path.GetFileName(Folder) + ".lease");
            using (var output = new StreamWriter(new FileStream(ticket, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                output.Write(Convert.ToBase64String(LocalSecrets.Protect(Folder)));
            Ticket = ticket;
        }
        catch { pins.Dispose(); worker.Release(); throw; }
    }
    string Ticket
    {
        get;
    }
    public void Charge(long bytes)
    {
        Token.ThrowIfCancellationRequested();
        if (bytes < 0 || bytes > Limits.Temporary - temporary)
            throw new ArchiveError(ArchiveState.LimitExceeded);
        ProtectedFiles.Space(Folder, bytes);
        temporary += bytes;
    }
    public void Expand(long bytes, long packed)
    {
        Token.ThrowIfCancellationRequested();
        if (++count > Limits.Count || bytes < 0 || bytes > Limits.Entry || bytes > Limits.Expanded - expanded ||
            (packed > 0 && (double)bytes / packed > Limits.Ratio))
            throw new ArchiveError(ArchiveState.LimitExceeded);
        expanded += bytes;
    }
    internal string StageName(string prefix, string path)
    {
        var ext = Regex.Match(path, @"(\.part[0-9]+\.rar|\.(?:7z|zip|rar)(?:\.[0-9]+)?|\.[rz][0-9]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!ext.Success || ext.Length > 64)
            throw new ArchiveError(ArchiveState.Unsupported);
        return Path.Combine(Folder, prefix + ext.Value.ToLowerInvariant());
    }
    internal long PackedSize(string main)
    {
        var prefix = Path.GetFileName(main)[..32];
        return Directory.EnumerateFiles(Folder, prefix + ".*").Sum(f => new FileInfo(f).Length);
    }
    public string Stage(ApprovedRoot root, ArchiveVolume[] volumes)
    {
        var prefix = Guid.NewGuid().ToString("N");
        string? main = null;
        foreach (var volume in volumes)
        {
            pins.Validate(root, volume.Path);
            Charge(volume.Proof.Stamp.Size);


            var dest = StageName(prefix, volume.Path);
            ProtectedFiles.Copy(volume.Path, dest, volume.Proof, Token, false);
            if (ProtectedFiles.Inspect(dest, "", Token).Sha256 != volume.Proof.Sha256)
                throw new ArchiveError(ArchiveState.Changed);
            main ??= dest;
        }
        return main!;
    }
    public static void Cleanup(string data)
    {
        foreach (var ticket in Directory.EnumerateFiles(Path.Combine(data, "Temp"), "mv-*.lease"))
            try
            {
                Clean(ticket);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or CryptographicException or ArgumentException) { }
    }
    static void Clean(string ticket)
    {
        if (File.GetAttributes(ticket).HasFlag(FileAttributes.ReparsePoint) || new FileInfo(ticket).Length > 65536)
            return;
        string folder = LocalSecrets.Read(Convert.FromBase64String(File.ReadAllText(ticket)));
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\") || folder != Path.GetFullPath(folder) ||
           Path.GetFileName(folder) != Path.GetFileNameWithoutExtension(ticket) || !Regex.IsMatch(Path.GetFileName(folder), "^mv-[a-f0-9]{32}$"))
            return;
        if (Directory.Exists(folder))
        {
            using (var pins = new PathPins())
            {
                pins.Pin(folder);
                foreach (string file in Directory.EnumerateFiles(folder))
                {
                    if (!Regex.IsMatch(Path.GetFileName(file), @"^[a-f0-9]{32}(\.[a-z0-9]+){1,3}$") ||
                        File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    File.Delete(file);
                }
            }
            Directory.Delete(folder, false);
        }
        File.Delete(ticket);
    }
    public void Dispose()
    {
        try
        {
            deadline.Dispose();
            pins.Dispose();
            Clean(Ticket);
        }
        finally { worker.Release(); }
    }
}
