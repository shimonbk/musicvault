using System.Diagnostics;
using MusicVault;

static class Faults
{
    const string Original = "123456789";
    static readonly string[] Points = ["Stage intent","Staged","StagedVerified","BackupCommitted intent",
        "BackupCommitted","DestinationCommitted intent","DestinationCommitted","DestinationVerified",
        "Rollback quarantine intent","Rollback quarantine","Rollback restore intent","Rollback restore",
        "Undo quarantine intent","Undo quarantine","Undo restore intent","Undo restore",
        "Rollback return intent","Rollback return","Undo return intent","Undo return"];
    public static void Run()
    {
        foreach (var point in Points)
        {
            var root = Directory.CreateTempSubdirectory("mv9-fault-");
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                    start.ArgumentList.Add(typeof(Faults).Assembly.Location);
                start.ArgumentList.Add("fault");
                start.ArgumentList.Add(point);
                start.ArgumentList.Add(root.FullName);
                using var child = Process.Start(start)!;
                if (!child.WaitForExit(60000))
                {
                    child.Kill();
                    child.WaitForExit();
                    throw new TimeoutException(point);
                }
                if (child.ExitCode != 73)
                    throw new IOException("Transition not reached: " + point);
                var db = PortableData.Prepare(root.FullName);
                using var lease = PortableData.AcquireLock(db);
                var vault = new Vault(db);
                string[] Inventory() => new[] { "Music", "Fills" }.SelectMany(name => Directory.EnumerateFiles(Path.Combine(root.FullName, name), "*", SearchOption.AllDirectories))
                    .Order().Select(file => file + "=" + File.ReadAllText(file)).ToArray();
                var before = Inventory();
                if (!before.Any(s => s.EndsWith("=" + Original)) || !before.Any(s => s.EndsWith("=wrong")) ||
                    vault.ReconcileRecovery() != 1 || vault.ReconcileRecovery() != 0 ||
                    vault.Matches(vault.Profiles().Single().Id).Recovery.History().Single().State != "NeedsReconciliation" ||
                    !before.SequenceEqual(Inventory()))
                    throw new IOException("Restart failed: " + point);
                Console.WriteLine("Reconciled • " + point);
            }
            finally { root.Delete(true); }
        }
        Console.WriteLine($"process exits={Points.Length} errors=0");
    }

    public static void Interrupt(string step, string directory)
    {
        if (!Points.Contains(step) || !Path.GetFileName(directory).StartsWith("mv9-fault-") ||
            Directory.EnumerateFileSystemEntries(directory).Any())
            throw new ArgumentException("Requires a new disposable fixture.");
        var path = PortableData.Prepare(directory);
        using var lease = PortableData.AcquireLock(path);
        var vault = new Vault(path);
        long id = vault.Create("Crash test");
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(directory, name)).FullName;
        long music = vault.AddRoot(id, RootKind.Collection, Folder("Music"));
        long fills = vault.AddRoot(id, RootKind.Fills, Folder("Fills"));
        long lists = vault.AddRoot(id, RootKind.Catalog, Folder("Lists"));
        File.WriteAllText(Path.Combine(Folder("Lists"), "album.csv"), "Name,Bytes,CRC32,Directory\nsong.mp3,9,CBF43926,Album");
        File.WriteAllText(Path.Combine(Folder("Music/Album"), "song.mp3"), "wrong");
        File.WriteAllText(Path.Combine(Folder("Fills"), "source.mp3"), Original);
        new CatalogStore(vault, id, lists).ImportTree(default, _ => { });
        using var control = new ScanControl();
        foreach (long root in new[] { music, fills })
            if (vault.Scans(id).Run(new(root, ScanMode.Full, ["CRC32", "SHA256"]), control).State != "Completed")
                throw new IOException();
        var match = vault.Matches(id);
        match.Run(new());
        var service = match.Recovery;
        var plan = service.Preview([match.Page().Single().Id], step.Contains("return") ? RecoveryAction.MoveRename : RecoveryAction.Copy);
        void Observe(string transition)
        {
            if (step == transition)
                Environment.Exit(73); // Exit without unwinding the recovery stack.
            if (step.StartsWith("Rollback") && transition == "DestinationVerified")
                throw new IOException("Inject rollback");
        }
        var applied = service.Apply(plan.Id, true, true, observe: Observe);
        if (step.StartsWith("Undo") && applied.State == "Completed")
            service.Undo(plan.Id, Observe);
        throw new IOException("Missed transition " + step + " • " + applied.Detail);
    }
}
