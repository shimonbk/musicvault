using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace MusicVault;

// Intentionally aggregate-only. No free-text diagnostics, paths, names, configuration or secrets.
public sealed record HealthSnapshot(DateTime CheckedUtc, string SystemVersion, string Runtime, string Sqlite, int Processors,
    long WorkingSet, long DatabaseBytes, long BackupBytes, long TemporaryBytes, long Profiles, long References, long IndexedFiles,
    long ArchiveEntries, long ScanErrors, long PendingReconciliation)
{
    public string Summary => $"Integrity OK • database {DatabaseBytes / 1048576d:N1} MiB • backups {BackupBytes / 1048576d:N1} MiB • temp {TemporaryBytes / 1048576d:N1} MiB • {ScanErrors:N0} scan errors • {PendingReconciliation:N0} recovery batches requiring review";
}
public sealed partial class Vault
{
    public HealthSnapshot Health(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Open();
        using var interrupt = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
        long Bytes(string name)
        {
            var folder = Path.Combine(DataDirectory, name);
            using var pins = new PathPins();
            pins.Pin(folder);
            long bytes = 0;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            }))
            {
                token.ThrowIfCancellationRequested();
                bytes = checked(bytes + file.Length);
            }
            return bytes;
        }
        try
        {
            Verify(db);
            long Count(string table) => (long)Scalar(db, "SELECT count(*) FROM " + table)!;
            return new(DateTime.UtcNow, Environment.OSVersion.Version.ToString(), Environment.Version.ToString(), db.ServerVersion,
                Environment.ProcessorCount, Environment.WorkingSet, DatabaseBytes(), Bytes("DbBackups"), Bytes("Temp"),
                Count("profiles"), Count("entries"), Count("scan_files"), Count("archive_entries"),
                (long)Scalar(db, "SELECT coalesce(sum(errors),0) FROM scan_jobs")!,
                Count("recovery_batches WHERE state IN ('Running','Undoing','NeedsReconciliation')"));
        }
        catch (SqliteException) when (token.IsCancellationRequested) { throw new OperationCanceledException(token); }
    }
    public void SaveDiagnostics(string output, HealthSnapshot snapshot, CancellationToken token)
    {
        using var stage = new Publication(output, ProtectedRoots());
        stage.Write("Health.json", stream => JsonSerializer.Serialize(stream, snapshot, new JsonSerializerOptions { WriteIndented = true }));
        stage.Publish(token);
    }
}
