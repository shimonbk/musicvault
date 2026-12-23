global using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;
using MusicVault;

if (args is ["fault", var step, var root]) { Faults.Interrupt(step, root); return; }
if (args is ["crashes"]) { Faults.Run(); return; }
if (args.Length != 4) throw new ArgumentException("Use benchmark.ps1.");
var folder = Path.GetFullPath(args[1]);
int expected = int.Parse(args[2]), indexed = int.Parse(args[3]);
if (expected < 1000 || expected > 5000000 || indexed < expected + 1000 || indexed > 20000000) throw new ArgumentException("Invalid sizes.");
var marker = Path.Combine(folder, "synthetic.m9");
var config = $"{expected}-{indexed}";
if (args[0] is "seed" or "files")
{
    if (Directory.Exists(folder))
        throw new IOException("Choose a fresh benchmark folder.");
    Directory.CreateDirectory(folder);
    File.WriteAllText(marker, config);
}
if (File.ReadAllText(marker) != config) throw new IOException("Dataset mismatch.");
var path = PortableData.Prepare(folder);
using var lease = PortableData.AcquireLock(path);
var vault = new Vault(path);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var token = stop.Token;
using var process = Process.GetCurrentProcess();
var watch = Stopwatch.StartNew();
Console.WriteLine($"{Environment.OSVersion} {Environment.Version} processors={Environment.ProcessorCount} expected={expected} indexed={indexed}");
void Measure(string label, Action action)
{
    token.ThrowIfCancellationRequested();
    var before = Io.Read(process);
    var clock = Stopwatch.StartNew();
    action();
    process.Refresh();
    var after = Io.Read(process);
    Console.WriteLine($"{label} elapsed={clock.Elapsed.TotalSeconds:F3}s peakMiB={process.PeakWorkingSet64 >> 20} dbMiB={vault.DatabaseBytes() >> 20} readMiB={(after.ReadBytes - before.ReadBytes) >> 20} writeMiB={(after.WriteBytes - before.WriteBytes) >> 20}");
}
string Make(string name) => Directory.CreateDirectory(Path.Combine(folder, name)).FullName;
void Check(bool ok) { if (!ok) throw new InvalidDataException("Benchmark result mismatch."); }
if (args[0] == "seed")
{
    long id = vault.Create("Synthetic M9");
    var lists = Make("Lists");
    long catalog = vault.AddRoot(id, RootKind.Catalog, lists);
    var music = Make("Music");
    long collection = vault.AddRoot(id, RootKind.Collection, music);
    Measure("CSV", () =>
    {
        for (int start = 0; start < expected; start += 50000)
        {
            token.ThrowIfCancellationRequested();
            using var writer = new StreamWriter(Path.Combine(lists, $"catalog-{start:D7}.csv"));
            writer.WriteLine("Name,Bytes,CRC32,Directory");
            for (int i = start + 1; i <= Math.Min(expected, start + 50000); i++)
                writer.WriteLine($@"Track-{i:D8}.flac,{1000000 + i},{i:X8},Artist-{i / 1000:D5}\Album-{i / 20:D6}");
        }
    });
    Measure("Import", () => Check(new CatalogStore(vault, id, catalog).ImportTree(token, _ => { }) == expected));
    using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
    db.Open();
    using var cancel = token.Register(() => SQLitePCL.raw.sqlite3_interrupt(db.Handle));
    void Sql(string sql, params object[] values)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < values.Length; i++)
            cmd.Parameters.AddWithValue("$p" + i, values[i]);
        cmd.ExecuteNonQuery();
    }
    db.CreateFunction<long, byte[]>("digest", i => BitConverter.GetBytes(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness((int)i)));
    Sql("PRAGMA cache_size=-65536;PRAGMA wal_checkpoint(TRUNCATE)");
    Measure("Physical", () =>
    {
        Sql("""
            INSERT INTO scan_jobs(id,rootId,mode,config,state,identity,files,ended)
            VALUES(1,$p0,'Full',$p1,'Completed',$p2,$p3,CURRENT_TIMESTAMP);
            INSERT INTO scan_heads VALUES($p0,1);
            """, collection, System.Text.Json.JsonSerializer.Serialize(new ScanOptions(collection, ScanMode.Full, ["CRC32"])), ScanFiles.RootIdentity(music), expected);
        for (int start = 0; start < expected; start += 50000)
        {
            token.ThrowIfCancellationRequested();
            Sql("""
                BEGIN;
                INSERT INTO scan_files(id,job,relative,identity,size,created,modified,status)
                SELECT id,1,directory||'\'||filename,printf('SIM:%016X',id),bytes,0,0,'Hashed' FROM entries WHERE id>$p0 AND id<=$p1;
                INSERT INTO file_hashes SELECT id,'CRC32',$p2,digest(id),1 FROM scan_files WHERE id>$p0 AND id<=$p1;
                COMMIT;
                """, start, start + 50000, Checksums.Version);
            if (start % 1000000 == 0)
                Console.WriteLine($"physical={start}");
        }
    });
    Measure("ArchiveIndex", () =>
    {
        for (int start = 0; start < indexed - expected; start += 50000)
        {
            token.ThrowIfCancellationRequested();
            Sql("""
                BEGIN;
                INSERT INTO archive_sets(root,path,identity,volumes,fingerprint,state,version)
                VALUES($p0,printf('archive-%08d.zip',$p1),'SIM','[]','SIM','Listed','synthetic');
                WITH RECURSIVE series(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM series WHERE i<$p2)
                INSERT INTO archive_entries(container,ordinal,chain,format,solid,size,packed,crc,encrypted,modified,state,digests)
                SELECT $p3,i,printf('Artist-%05d/Album-%06d/Track-%08d.flac',($p1+i)/1000,($p1+i)/20,$p1+i),
                'zip',0,1000000+i,900000+i,printf('%08X',$p1+i),0,'','Listed','' FROM series;
                COMMIT;
                """, collection, start, Math.Min(50000, indexed - expected - start), start / 50000 + 1);
            if (start % 1000000 == 0)
                Console.WriteLine($"archive={start}");
        }
        Sql("PRAGMA wal_checkpoint(TRUNCATE)");
    });
}
else if (args[0] == "files")
    Files.Run(vault, folder, Measure, token);
else if (args[0] == "ui")
    DesktopBench.Run(vault, expected, Measure, token);
else
    Bench.Run(args[0], vault, path, expected, indexed, Measure, token);
Console.WriteLine($"total={watch.Elapsed.TotalSeconds:F2}s errors=0");

[StructLayout(LayoutKind.Sequential)]
struct Io
{
    public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes;
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr handle, out Io io);
    public static Io Read(Process p) => GetProcessIoCounters(p.Handle, out var io) ? io : throw new IOException("I/O counters unavailable");
}
