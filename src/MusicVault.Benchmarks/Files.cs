using MusicVault;
using System.IO.Compression;
using System.Diagnostics;

static class Files
{
    public static void Run(Vault vault, string folder, Action<string, Action> measure, CancellationToken token)
    {
        var id = vault.Create("Benchmark files");
        var path = Directory.CreateDirectory(Path.Combine(folder, "Files")).FullName;
        var root = vault.AddRoot(id, RootKind.Collection, path);
        var service = vault.Scans(id);
        var random = new Random(918);
        var buffer = new byte[65536];
        var first = Path.Combine(path, "track-0.bin");
        for (int i = 0; i < 1024; i++)
        {
            token.ThrowIfCancellationRequested();
            random.NextBytes(buffer);
            using var output = new FileStream(Path.Combine(path, $"track-{i}.bin"), FileMode.CreateNew);
            output.Write(buffer);
        }
        var stamp = ScanFiles.Inspect(first);
        var access = File.GetLastAccessTimeUtc(first);
        Console.WriteLine("Detected device: " + ScanBudget.Detect(path));
        foreach (var mode in new[] { ScanMode.Quick, ScanMode.Full, ScanMode.Incremental })
        {
            measure(mode.ToString(), () =>
            {
                using var control = new ScanControl();
                using var cancel = token.Register(control.Cancel);
                var result = service.Run(new(root, mode, ["CRC32", "SHA256"], Performance: PerformanceMode.Balanced), control);
                if (result.State != "Completed" || result.Files != 1024 || result.Errors != 0 ||
                    mode == ScanMode.Full && result.Bytes != 67108864 || mode == ScanMode.Incremental && result.Hits != 2048)
                    throw new IOException(result.ToString());
                Console.WriteLine($"files={result.Files} bytes={result.Bytes} hits={result.Hits}");
            });
        }
        if (stamp != ScanFiles.Inspect(first) || access != File.GetLastAccessTimeUtc(first))
            throw new IOException("Source metadata changed.");
        var active = service.Active(root);
        using (var stop = new ScanControl())
        {
            Stopwatch? timer = null;
            var result = service.Run(new(root, ScanMode.Force, ["SHA256"], Workers: 1), stop, p =>
            {
                if (p.State == "Running" && timer == null && p.Files > 0)
                {
                    timer = Stopwatch.StartNew();
                    stop.Cancel();
                }
            });
            if (timer != null)
            {
                if (result.State != "Cancelled" || active != service.Active(root))
                    throw new IOException("Cancellation did not retain the index.");
                Console.WriteLine($"cancelMs={timer.Elapsed.TotalMilliseconds:F1}");
            }
        }
        var zip = Path.Combine(path, "archive.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            for (int i = 0; i < 64; i++)
            {
                random.NextBytes(buffer);
                using var item = archive.CreateEntry($"part-{i}.bin").Open();
                item.Write(buffer);
            }
        }
        measure("ZIP verification", () =>
        {
            var archives = vault.Archives(id);
            archives.Scan(root, true, token);
            var set = archives.Page(root).Single();
            if (set.State != "Verified" || archives.Page(root, set.Id).Count != 64)
                throw new IOException(set.ToString());
        });
    }
}
