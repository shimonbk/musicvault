using System.Text.Json;

namespace MusicVault;

public record EmptyFolder(ApprovedRoot Root, string Path, string Identity);
public sealed partial class Vault
{
    public sealed partial class RecoveryService
    {
        public List<EmptyFolder> EmptyFolders(CancellationToken token)
        {
            var roots = Roots;
            var data = Path.GetDirectoryName(vault.path)!;
            List<EmptyFolder> folders = [];
            foreach (var collection in roots.Where(r => r.Kind == RootKind.Collection))
            {
                if (ScanFiles.Managed(collection.Path) || ScanFiles.IsUnder(data, collection.Path))
                    continue;
                var root = ProtectedFiles.Root(collection.Path);
                Stack<string> pending = new();
                pending.Push(root.Path);
                while (pending.TryPop(out string? dir))
                {
                    token.ThrowIfCancellationRequested();
                    using var pins = new PathPins();
                    pins.Pin(dir);
                    foreach (string path in Directory.EnumerateDirectories(dir))
                    {
                        if (ScanFiles.Managed(path) || ScanFiles.IsUnder(data, path) || roots.Any(r => ScanFiles.IsUnder(path, r.Path)) ||
                            File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                            continue;
                        using var child = new PathPins();
                        child.Pin(path);
                        if (!Directory.EnumerateFileSystemEntries(path).Any())
                            folders.Add(new(root, path, ScanFiles.RootIdentity(path)));
                        else
                            pending.Push(path);
                    }
                }
            }
            return folders;
        }
        public void RemoveEmpty(EmptyFolder folder)
        {
            lock (recoveryLock)
            {
                var roots = Roots;
                if (!roots.Any(r => r.Kind == RootKind.Collection && r.Path == folder.Root.Path) ||
                   roots.Any(r => ScanFiles.IsUnder(folder.Path, r.Path)) || ScanFiles.IsUnder(Path.GetDirectoryName(vault.path)!, folder.Path))
                    throw new IOException("Folder outside permitted scope.");
                using var db = vault.Open();
                string key = Guid.NewGuid().ToString();
                Execute(db, "PRAGMA synchronous=FULL");
                Execute(db, "INSERT INTO recovery_batches(id,profile,state,version,plan,detail,retention) VALUES($p0,$p1,'Running','','[]',$p2,0)",
                    key, profile, "Remove empty folder · " + JsonSerializer.Serialize(folder));
                try
                {
                    ProtectedFiles.RemoveEmpty(folder.Root, folder.Path, folder.Identity);
                    Execute(db, "UPDATE recovery_batches SET state='Folder removed' WHERE id=$p0", key);
                }
                catch (Exception ex)
                {
                    Execute(db, "UPDATE recovery_batches SET state='Refused',detail=detail||$p1 WHERE id=$p0", key, " · " + ex.Message);
                    throw;
                }
            }
        }

        public string RetentionPreview()
        {
            using var db = vault.Open();
            using var cmd = Command(db, """
                SELECT plan FROM recovery_batches WHERE profile=$p0 AND retention>0
                AND julianday('now')-julianday(created)>=retention AND state IN ('Completed','CopiedNotMoved')
                """, profile);
            using var reader = cmd.ExecuteReader();
            List<string> lines = [];
            while (reader.Read())
                foreach (var item in JsonSerializer.Deserialize<RecoveryItem[]>(reader.GetString(0))!)
                    foreach (var path in new[] { item.Backup, item.Moves && !item.NativeMove ? item.Park : "" })
                        if (path != "" && File.Exists(path))
                            lines.Add(path);
            return lines.Count == 0 ? "No retained originals due for review." : string.Join(Environment.NewLine, lines);
        }
    }
}
