using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MusicVault;

public sealed record Proof(FileStamp Stamp, string Sha256, FileAttributes Attributes, long Access);
public sealed record ApprovedRoot(string Path, string Identity);

public sealed class PathPins : IDisposable
{
    readonly Dictionary<string, SafeFileHandle> pins = new(StringComparer.OrdinalIgnoreCase);

    public void Pin(string directory, bool create = false)
    {
        if (pins.ContainsKey(directory))
            return;
        var parent = Path.GetDirectoryName(directory);
        if (parent != null)
            Pin(parent, create);
        if (create && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);
        var handle = Native.Open(directory, true, false);
        try
        {
            var attributes = File.GetAttributes(handle);
            if (!attributes.HasFlag(FileAttributes.Directory) || attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked or invalid parent: " + directory);
            pins.Add(directory, handle);
        }
        catch { handle.Dispose(); throw; }
    }

    public void Validate(ApprovedRoot root, string path, bool create = false)
    {
        var full = Path.GetFullPath(path);
        if (!Path.IsPathFullyQualified(path) || full != path || !ScanFiles.IsUnder(root.Path, path) ||
           full.Equals(root.Path, StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\"))
            throw new InvalidDataException("Outside the approved root: " + path);
        foreach (var part in Path.GetRelativePath(root.Path, path).Split('\\'))
        {
            var stem = part.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || stem is "NUL" or "CON" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
                (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
                throw new InvalidDataException("Invalid Windows path: " + path);
        }
        Pin(root.Path);
        if (ScanFiles.RootIdentity(root.Path) != root.Identity)
            throw new IOException("Root identity changed: " + root.Path);
        var parent = Path.GetDirectoryName(path)!;
        if (!create)
            while (!Directory.Exists(parent))
                parent = Path.GetDirectoryName(parent) ?? throw new IOException("Parent unavailable.");
        Pin(parent, create);
        if (ProtectedFiles.Exists(path) && (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException("Target is a directory or link: " + path);
    }
    public void Dispose()
    {
        foreach (var handle in pins.Values.Reverse())
            handle.Dispose();
    }
}

static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileTime(SafeFileHandle handle, IntPtr creation, ref long access, IntPtr write);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool CreateHardLinkW(string link, string original, IntPtr security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern bool GetDiskFreeSpaceExW(string directory, out ulong available, out ulong total, out ulong free);
    static string Extended(string path) => path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

    internal static SafeFileHandle Open(string path, bool directory, bool rename)
    {
        // Deny delete sharing while inspecting a specific file or holding its parent chain.
        var handle = CreateFileW(Extended(path), (directory ? 0x80u : 0x80000100u) | (rename ? 0x10000u : 0),
            directory ? 3u : 1u, IntPtr.Zero, 3, 0x00200000u | (directory ? 0x02000000u : 0x08000000u), IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException(path, new Win32Exception(Marshal.GetLastWin32Error()));
        long sentinel = -1;
        if (!directory && !SetFileTime(handle, IntPtr.Zero, ref sentinel, IntPtr.Zero))
        {
            var ex = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("Cannot suppress access time updates.", ex);
        }
        return handle;
    }

    internal static void RemoveEmpty(SafeFileHandle directory)
    {
        // FileDispositionInfo refuses a non-empty directory, even after our last check.
        if (!SetFileInformationByHandle(directory, 4, [1, 0, 0, 0], 4))
            throw new IOException("Could not remove empty folder.", new Win32Exception(Marshal.GetLastWin32Error()));
    }

    internal static void Rename(SafeFileHandle handle, string to)
    {
        // FILE_RENAME_INFO, null root handle, ReplaceIfExists = FALSE.
        var bytes = Encoding.Unicode.GetBytes(Extended(to));
        int offset = 2 * IntPtr.Size;
        var data = new byte[offset + 4 + bytes.Length + 2];
        BitConverter.GetBytes(bytes.Length).CopyTo(data, offset);
        bytes.CopyTo(data, offset + 4);
        if (!SetFileInformationByHandle(handle, 3, data, data.Length))
            throw new IOException("Cannot publish without replacing an existing file: " + to, new Win32Exception(Marshal.GetLastWin32Error()));
    }
}

public static class ProtectedFiles
{
    public static bool Exists(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public static ApprovedRoot Root(string path) => new(path, ScanFiles.RootIdentity(path));

    public static bool SameVolume(ApprovedRoot a, ApprovedRoot b) =>
        a.Identity.Split(':')[0] == b.Identity.Split(':')[0] &&
        string.Equals(Path.GetPathRoot(a.Path), Path.GetPathRoot(b.Path), StringComparison.OrdinalIgnoreCase);

    public static void Space(string root, long bytes)
    {
        if (!Native.GetDiskFreeSpaceExW(root.TrimEnd('\\') + "\\", out var available, out _, out _))
            throw new IOException("Cannot determine available space for " + root);
        if ((ulong)bytes > available)
            throw new IOException($"Not enough space on {root} for {bytes:N0} bytes.");
    }

    static Proof Measure(string path, FileStream input, string digests, CancellationToken token)
    {
        if (File.GetAttributes(input.SafeFileHandle).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Reparse point blocked.");
        var stamp = ScanFiles.Inspect(path);
        if (stamp.Identity.EndsWith(":0000000000000000"))
            throw new IOException("Stable identity unavailable.");
        var required = MatchPolicy.Parse(digests);
        if (required.ContainsKey("?"))
            throw new InvalidDataException("Unresolved digest.");
        var hashes = Checksums.Compute(input, required.Keys.Append("SHA256"), token);
        if (input.Position != stamp.Size || ScanFiles.Inspect(path) != stamp)
            throw new IOException("File changed: " + path);
        foreach (var pair in required)
            if (Convert.ToHexString(hashes[pair.Key]) != pair.Value)
                throw new InvalidDataException($"{pair.Key} mismatch: {path}");
        return new(stamp, Convert.ToHexString(hashes["SHA256"]), File.GetAttributes(input.SafeFileHandle),
            File.GetLastAccessTimeUtc(input.SafeFileHandle).ToFileTimeUtc());
    }

    public static IDisposable Hold(string path, Proof expected)
    {
        var stream = new FileStream(Native.Open(path, false, false), FileAccess.Read, 1);
        try
        {
            Check(expected, Measure(path, stream, "", default));
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    public static Proof Inspect(string path, string digests = "", CancellationToken token = default)
    {
        using var handle = Native.Open(path, false, false);
        using var input = new FileStream(handle, FileAccess.Read, 1);
        return Measure(path, input, digests, token);
    }

    public static void Check(Proof expected, Proof actual)
    {
        // Access time may change through unrelated readers. This application never resets it on originals.
        if (expected.Stamp != actual.Stamp || expected.Sha256 != actual.Sha256 || expected.Attributes != actual.Attributes)
            throw new IOException("File identity, content or metadata changed since review.");
    }

    public static void Move(string source, string target, Proof expected, CancellationToken token, Action observed)
    {
        using var handle = Native.Open(source, false, true);
        using var input = new FileStream(handle, FileAccess.Read, 1);
        Check(expected, Measure(source, input, "", token));
        token.ThrowIfCancellationRequested();
        Native.Rename(handle, target);
        observed();
        // NTFS tunneling can substitute the previous occupant's creation time on rename.
        // Only compensate for that filesystem change, on the same locked file.
        if (File.GetCreationTimeUtc(handle).ToFileTimeUtc() != expected.Stamp.Created)
            File.SetCreationTimeUtc(handle, DateTime.FromFileTimeUtc(expected.Stamp.Created));
    }

    public static void Copy(string source, string stage, Proof expected, CancellationToken token, bool preserveMetadata = true)
    {
        using var handle = Native.Open(source, false, false);
        using var input = new FileStream(handle, FileAccess.Read, 1);
        if (ScanFiles.Inspect(source) != expected.Stamp)
            throw new IOException("Source changed.");
        using var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
        try
        {
            int n;
            while ((n = input.Read(buffer, 0, 131072)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (input.Position > expected.Stamp.Size)
                    throw new IOException("Source grew during copy.");
                output.Write(buffer, 0, n);
            }
            output.Flush(true);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, true); }
        if (ScanFiles.Inspect(source) != expected.Stamp)
            throw new IOException("Source changed while copying.");
        if (!preserveMetadata)
            return;
        File.SetCreationTimeUtc(output.SafeFileHandle, DateTime.FromFileTimeUtc(expected.Stamp.Created));
        File.SetLastWriteTimeUtc(output.SafeFileHandle, DateTime.FromFileTimeUtc(expected.Stamp.Modified));
        File.SetLastAccessTimeUtc(output.SafeFileHandle, DateTime.FromFileTimeUtc(expected.Access));
        File.SetAttributes(output.SafeFileHandle, expected.Attributes);
    }

    public static void RemoveEmpty(ApprovedRoot root, string path, string identity)
    {
        using var pins = new PathPins();
        if (ScanFiles.Managed(path) || !ScanFiles.IsUnder(root.Path, path) || Path.GetRelativePath(root.Path, path) == ".")
            throw new IOException("Protected folder.");
        pins.Pin(Path.GetDirectoryName(path)!);
        using var handle = Native.Open(path, true, true);
        if (ScanFiles.RootIdentity(root.Path) != root.Identity || ScanFiles.RootIdentity(path) != identity ||
            Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException("Folder changed or no longer empty.");
        Native.RemoveEmpty(handle);
    }

    public static void Link(string source, string stage, Proof expected)
    {
        using var handle = Native.Open(source, false, false);
        if (ScanFiles.Inspect(source) != expected.Stamp)
            throw new IOException("Hard link source changed.");
        if (!Native.CreateHardLinkW(stage, source, IntPtr.Zero))
            throw new IOException("Hard link failed.", new Win32Exception(Marshal.GetLastWin32Error()));
        if (ScanFiles.Inspect(stage) != expected.Stamp)
            throw new IOException("Hard link identity mismatch.");
    }
}
