using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.ComponentModel;

namespace MusicVault;

public static class PortableData
{
    public static FileStream AcquireLock(string database)
    {
        var path = Path.Combine(Path.GetDirectoryName(database)!, "session.lock");
        if (new FileInfo(path).LinkTarget != null)
            throw new IOException("Linked session file blocked.");
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException("Cannot lock Data. Close any other MusicVault instance using this folder.", error);
        }
    }

    public static string Prepare(string applicationDirectory)
    {
        var app = Path.GetFullPath(applicationDirectory);
        if (app.StartsWith(@"\\") || new DriveInfo(Path.GetPathRoot(app)!).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new IOException("Use a local writable drive for MusicVault.");
        var data = Path.Combine(app, "Data");
        for (var parent = new DirectoryInfo(app); parent != null; parent = parent.Parent)
            RejectLink(parent.FullName);
        foreach (var name in new[] { "", "DbBackups", "Logs", "Passwords", "Temp", "RecoveryBackups" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(data, name));
            RejectLink(directory.FullName);
        }
        using var probe = new FileStream(Path.Combine(data, Path.GetRandomFileName()), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(1);
        probe.Flush(true);
        var path = Path.Combine(data, "musicvault.db");
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
        {
            var file = path + suffix;
            if (new FileInfo(file).LinkTarget != null)
                throw new IOException($"Linked database path blocked: {file}");
            if (!File.Exists(file))
                continue;
            RejectLink(file);
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var info))
                throw new Win32Exception();
            if (info.Links != 1)
                throw new IOException($"Shared database file blocked: {file}");
        }
        return path;
    }

    static void RejectLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"Use a local directory without links: {path}");
    }

    // BY_HANDLE_FILE_INFORMATION contains 13 DWORDs, nNumberOfLinks at offset 40.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    struct FileInfoNative
    {
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
}
