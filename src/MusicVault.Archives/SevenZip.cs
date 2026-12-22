using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicVault;

public record Member(int Ordinal, string Name, long Size, long Packed, string Crc, bool Encrypted, string Modified);
public record Listing(string Format, bool Solid, List<Member> Members);
public interface IArchiveBackend
{
    Listing List(string path, string? password, ArchiveWorkspace work);
    void Stream(string path, string? password, ArchiveWorkspace work, Action<Stream> consume);
}

public sealed class SevenZip : IArchiveBackend
{
    public static string Executable => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe");
    public static bool Available => File.Exists(Executable) && FileVersionInfo.GetVersionInfo(Executable) is var v &&
        (v.FileMajorPart > 26 || v.FileMajorPart == 26 && v.FileMinorPart >= 6);

    // A kill-on-close job also bounds native decoder allocations independently of managed buffers.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(SafeFileHandle job, int kind, byte[] limits, int length);
    [DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    static async Task<string> Diagnostics(StreamReader reader)
    {
        var message = new StringBuilder();
        char[] buffer = new char[1024];
        int n;
        while ((n = await reader.ReadAsync(buffer)) > 0)
            if (message.Length < 8192)
                message.Append(buffer, 0, n);
        return message.ToString();
    }

    static void Run(string path, string? password, ArchiveWorkspace work, bool list, Action<Stream> consume)
    {
        if (!Available || !Environment.Is64BitProcess)
            throw new ArchiveError(ArchiveState.Unsupported);
        var start = new ProcessStartInfo(Executable)
        {
            WorkingDirectory = work.Folder,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { list ? "l" : "x", list ? "-slt" : "-so", "-bsp0", "-sccUTF-8", "-y", "-mmt=2", "--", path })
            start.ArgumentList.Add(arg);
        using var job = CreateJobObjectW(IntPtr.Zero, null);
        byte[] limits = new byte[144];
        BitConverter.GetBytes(0x2100).CopyTo(limits, 16);
        BitConverter.GetBytes(1536L << 20).CopyTo(limits, 112);
        if (job.IsInvalid || !SetInformationJobObject(job, 9, limits, limits.Length))
            throw new ArchiveError(ArchiveState.Unavailable);
        using var process = Process.Start(start) ?? throw new ArchiveError(ArchiveState.Unavailable);
        void Stop()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var cancel = work.Token.Register(Stop);
        try
        {
            if (!AssignProcessToJobObject(job, process.Handle) && !process.HasExited)
                throw new ArchiveError(ArchiveState.Unavailable);
            var diagnostics = Diagnostics(process.StandardError);
            try
            {
                process.StandardInput.WriteLine(password ?? "");
                process.StandardInput.Close();
            }
            catch (IOException) { }
            bool shortRead = false;
            try
            {
                consume(process.StandardOutput.BaseStream);
            }
            catch (EndOfStreamException) { shortRead = true; }
            process.WaitForExit();
            work.Token.ThrowIfCancellationRequested();
            var error = diagnostics.GetAwaiter().GetResult().ToLowerInvariant();
            if (process.ExitCode != 0 || shortRead)
                throw new ArchiveError(error.Contains("password") || error.Contains("encrypted") ?
                    password == null ? ArchiveState.Encrypted : ArchiveState.IncorrectPassword :
                    error.Contains("missing volume") || error.Contains("unexpected end") && Regex.IsMatch(path, @"\.[0-9]{3,}$") ? ArchiveState.MissingPart :
                    error.Contains("unsupported") ? ArchiveState.Unsupported :
                    error.Contains("memory") ? ArchiveState.LimitExceeded : ArchiveState.Corrupt);
        }
        finally { Stop(); process.WaitForExit(); work.Token.ThrowIfCancellationRequested(); }
    }

    public void Stream(string path, string? password, ArchiveWorkspace work, Action<Stream> consume) => Run(path, password, work, false, consume);

    public Listing List(string path, string? password, ArchiveWorkspace work)
    {
        var text = new StringBuilder();
        Run(path, password, work, true, input =>
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false, true));
            var buffer = new char[4096];
            int n;
            while ((n = reader.Read(buffer)) != 0)
            {
                if (text.Length + n > 16 * 1024 * 1024)
                    throw new ArchiveError(ArchiveState.LimitExceeded);
                text.Append(buffer, 0, n);
            }
        });
        var sections = text.ToString().Replace("\r\n", "\n").Split("\n----------\n", 2);
        if (sections[0].Contains("Missing volume", StringComparison.OrdinalIgnoreCase))
            throw new ArchiveError(ArchiveState.MissingPart);
        if (sections.Length != 2 || sections[0].Contains("ERROR =") || sections[0].Contains("Headers Error"))
            throw new ArchiveError(ArchiveState.Corrupt);
        string format = sections[0].Split('\n').LastOrDefault(x => x.StartsWith("Type = "))?[7..] ?? "";
        if (format is not ("Rar5" or "Rar" or "7z" or "zip"))
            throw new ArchiveError(ArchiveState.Unsupported);
        bool solid = sections[0].Contains("\nSolid = +");
        List<Member> entries = [];
        int ordinal = 0;
        foreach (string block in sections[1].Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (++ordinal > work.Limits.Count)
                throw new ArchiveError(ArchiveState.LimitExceeded);
            Dictionary<string, string> fields = [];
            foreach (string line in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = line.Split(" = ", 2);
                if (pair.Length != 2 || !fields.TryAdd(pair[0], pair[1]))
                    throw new ArchiveError(ArchiveState.Unsafe);
            }
            string Get(string name) => fields.GetValueOrDefault(name, "");
            string name = Get("Path").Replace('/', '\\');
            string attrs = Get("Attributes");
            if (name.Length == 0 || name.Length > 4096 || Path.IsPathRooted(name) ||
                name.TrimEnd('\\').Split('\\').Any(UnsafePart) || Get("Symbolic Link") != "" || Get("Hard Link") != "" ||
                Get("Copy Link") != "" || Get("Alternate Stream") == "+" || Get("Anti") == "+" ||
                Regex.IsMatch(attrs, @"(^| )[lbcps][rwx-]") || attrs.Split(' ')[0].Contains('L'))
                throw new ArchiveError(ArchiveState.Unsafe);
            if (Get("Folder") == "+" || attrs.StartsWith('D'))
                continue;
            if (!long.TryParse(Get("Size"), out long size) || size < 0)
                throw new ArchiveError(ArchiveState.Unsupported);
            long.TryParse(Get("Packed Size"), out long packed);
            entries.Add(new(ordinal, name, size, packed, Get("CRC"), Get("Encrypted") == "+", Get("Modified")));
        }
        // Some ZIP producers mark the host as FAT while setting Unix file types.
        // The technical listing can omit these bits. Inspect the directory independently.
        if (format == "zip" && work.PackedSize(path) == new FileInfo(path).Length)
        {
            try
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                if (zip.Entries.Count != ordinal)
                    throw new ArchiveError(ArchiveState.Corrupt);
                foreach (var e in zip.Entries)
                {
                    work.Token.ThrowIfCancellationRequested();
                    int type = (e.ExternalAttributes >> 16) & 0xF000;
                    if (type is not (0 or 0x4000 or 0x8000) ||
                       (e.ExternalAttributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                        throw new ArchiveError(ArchiveState.Unsafe);
                }
            }
            catch (InvalidDataException) { throw new ArchiveError(ArchiveState.Corrupt); }
        }
        return new(format, solid, entries);
    }

    static bool UnsafePart(string part) => part.Length is 0 or > 255 || part.EndsWith('.') || part.EndsWith(' ') ||
        part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
        Regex.IsMatch(part.Split('.')[0].TrimEnd(), @"^(CON|NUL|PRN|AUX|CONIN\$|CONOUT\$|COM[1-9¹²³]|LPT[1-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
