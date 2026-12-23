using System.ComponentModel;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicVault;

public enum ScanMode
{
    Quick, Full, Incremental, Force, SmartFills, IndexFills
}
public record ScanOptions(long RootId, ScanMode Mode, string[] Algorithms, string Relative = "", string Exclude = "",
    bool SkipHidden = false, int Workers = 2, long CatalogRoot = 0, string CatalogScope = "", long Checkpoint = 0, PerformanceMode Performance = PerformanceMode.Manual);
public record FileStamp(string Identity, long Size, long Created, long Modified);
public record ScanItem(string Relative, string? Error = null, bool Excluded = false);
public record CachedDigest(byte[] Bytes, long Origin);
public record ScanResult(ScanItem Item, FileStamp? Stamp, Dictionary<string, byte[]> Digests, int Hits = 0, Dictionary<string, long>? Origins = null);
public record ScanProgress(long Job, string State, long Files, long Bytes, long Hits, long Errors, long Skipped, string Detail);

public sealed class ScanControl : IDisposable
{
    readonly ManualResetEventSlim gate = new(true);
    readonly CancellationTokenSource cancel = new();
    public CancellationToken Token => cancel.Token;
    public bool Paused => !gate.IsSet;
    public void Pause() => gate.Reset();
    public void Resume() => gate.Set();
    public void Cancel() => cancel.Cancel();
    public void Check()
    {
        Token.ThrowIfCancellationRequested();
        gate.Wait(Token);
    }
    public void Dispose()
    {
        gate.Dispose();
        cancel.Dispose();
    }
}

public static class ScanFiles
{
    public const string RecoveryFolder = ".MusicVault-Recovery";
    public static bool Managed(string path) => path.Split('\\', '/').Contains(RecoveryFolder, StringComparer.OrdinalIgnoreCase);
    public static bool IsUnder(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(@"..\", StringComparison.Ordinal);
    }

    public static string Resolve(string root, string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':') || relative.Split('\\', '/').Any(x => x == ".."))
            throw new ArgumentException("Choose a file or folder inside the selected root.");
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!IsUnder(root, path))
            throw new ArgumentException("Path outside scan root.");
        return path;
    }

    public static IEnumerable<ScanItem> Walk(string root, string data, ScanOptions options, ScanControl control)
    {
        var start = Resolve(root, options.Relative);
        if (IsUnder(data, start))
            throw new IOException("Application Data is excluded.");
        RejectAncestors(start);
        var filters = options.Exclude.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var stack = new Stack<IEnumerator<string>>();
        stack.Push(((IEnumerable<string>)new[] { start }).GetEnumerator());
        try
        {
            while (stack.Count != 0)
            {
                control.Check();
                var next = stack.Peek();
                if (!next.MoveNext())
                {
                    stack.Pop().Dispose();
                    continue;
                }
                var path = next.Current;
                var rel = Path.GetRelativePath(root, path);
                FileAttributes attrs = default;
                string? issue = null;
                try
                {
                    attrs = File.GetAttributes(path);
                }
                catch (Exception error) when (error is UnauthorizedAccessException or IOException)
                {
                    issue = error.Message;
                }
                if (issue != null)
                {
                    yield return new(rel, issue);
                    continue;
                }
                if (Managed(path) || IsUnder(data, path) || (attrs & FileAttributes.ReparsePoint) != 0 ||
                   (options.SkipHidden && (attrs & (FileAttributes.System | FileAttributes.Hidden)) != 0) ||
                   filters.Any(pattern => FileSystemName.MatchesSimpleExpression(pattern, rel, true) ||
                        FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(path), true)))
                {
                    yield return new(rel, "Excluded or linked path", true);
                    continue;
                }
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    try
                    {
                        stack.Push(Directory.EnumerateFileSystemEntries(path).GetEnumerator());
                    }
                    catch (Exception error) when (error is UnauthorizedAccessException or IOException)
                    {
                        issue = error.Message;
                    }
                    if (issue != null)
                        yield return new(rel, issue);
                }
                else
                    yield return new(rel);
            }
        }
        finally { while (stack.TryPop(out var iter)) iter.Dispose(); }
    }

    static void RejectAncestors(string path)
    {
        for (string? p = path; p != null; p = Path.GetDirectoryName(p))
            if (File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("A linked path was skipped: " + p);
    }

    // BY_HANDLE_FILE_INFORMATION is 13 DWORDs with FILETIMEs packed on 4-byte boundaries.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileInfoNative
    {
        public uint Attributes;
        public long Creation, Access, Write;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetFileTime(SafeFileHandle handle, IntPtr creation, ref long access, IntPtr write);

    static SafeFileHandle Open(string path, bool content)
    {
        // Extended-length Win32 paths require backslashes even when the caller mixed separators.
        path = path.Replace('/', '\\');
        string native = path.StartsWith(@"\\?\") ? path : path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        // No FILE_WRITE_DATA or FILE_APPEND_DATA. FILE_WRITE_ATTRIBUTES is solely for the
        // per-handle no-access-time-update sentinel. Never restore timestamps after a read.
        var handle = CreateFileW(native, content ? 0x80000100u : 0x80u, content ? 1u : 7u, IntPtr.Zero, 3,
            0x00200000u | (content ? 0x08000000u : 0x02000000u), IntPtr.Zero);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        long suppress = -1;
        if (content && !SetFileTime(handle, IntPtr.Zero, ref suppress, IntPtr.Zero))
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw new IOException("Cannot suppress access-time updates. File was not read.", error);
        }
        return handle;
    }

    static FileStamp Stamp(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & (uint)FileAttributes.ReparsePoint) != 0)
            throw new IOException("Reparse point encountered.");
        return new($"{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}",
            ((long)info.SizeHigh << 32) | info.SizeLow, info.Creation, info.Write);
    }

    public static FileStamp Inspect(string path)
    {
        using var handle = Open(path, false);
        return Stamp(handle);
    }

    public static string RootIdentity(string path)
    {
        RejectAncestors(path);
        if (!Directory.Exists(path))
            throw new IOException("Root unavailable: " + path);
        return Inspect(path).Identity;
    }

    public static ScanResult Process(string root, ScanItem item, ScanControl control,
        Func<FileStamp, string[]> required, Func<FileStamp, Dictionary<string, CachedDigest>> cached, Action<int> read)
    {
        if (item.Excluded || item.Error != null)
            return new(item, null, []);
        var path = Resolve(root, item.Relative);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            control.Check();
            RejectAncestors(path);
            var before = Inspect(path);
            var algorithms = required(before);
            if (algorithms.Length == 0)
                return new(item, before, []);
            var previous = cached(before);
            var missing = algorithms.Except(previous.Keys).ToArray();
            var result = algorithms.Where(previous.ContainsKey).ToDictionary(k => k, k => previous[k].Bytes);
            var origins = result.Keys.ToDictionary(k => k, k => previous[k].Origin);
            int hits = result.Count;
            if (missing.Length == 0)
            {
                using var check = Open(path, true);
                if (Stamp(check) != before)
                    continue;
            }
            else
            {
                using var handle = Open(path, true);
                if (Stamp(handle) != before)
                    continue;
                using var stream = new FileStream(handle, FileAccess.Read, 1, false);
                foreach (var pair in Checksums.Compute(stream, missing, control.Token, control.Check, read))
                    result.Add(pair.Key, pair.Value);
                if (stream.Position != before.Size || Stamp(handle) != before)
                    continue;
            }
            if (Inspect(path) == before)
                return new(item, before, result, hits, origins);
        }
        throw new IOException("File changed during hashing. Retry the scan.");
    }
}
