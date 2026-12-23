using System.IO;
using System.Text;


namespace MusicVault;

public static class Headless
{
    public const string Help = """
        MusicVault • use MusicVault.exe COMMAND or dotnet MusicVault.Desktop.dll COMMAND
        profiles list
        roots list --profile NAME
        catalog import --profile NAME --root ID
        scan | fills scan --profile NAME [--root ID] [--mode Incremental] [--algorithms CRC32,SHA256] [--relative PATH] [--performance Balanced] [--readers 2]
        match --profile NAME
        jobs status --profile NAME
        report export --profile NAME --out NEW_FOLDER [--kind Files] [--format Xlsx] [--filter Missing] [--search TEXT] [--root CATALOG_ID]
        recover --profile NAME --plan GUID --dry-run
        """;
    public static int Run(string directory, string[] args, TextWriter output, CancellationToken token = default)
    {
        if (args is ["--help"] or ["help"])
        {
            output.WriteLine(Help);
            return 0;
        }
        Guid task = default;
        if (args is ["scheduled", _, var key])
            Guid.TryParseExact(key, "N", out task);
        string? database = null;
        void Log(string message)
        {
            output.WriteLine(message);
            if (task == Guid.Empty || database == null)
                return;
            try
            {
                string folder = Path.Combine(Path.GetDirectoryName(database)!, "Logs");
                using var pins = new PathPins();
                pins.Pin(folder);
                using var file = new FileStream(Path.Combine(folder, $"{task:N}-{DateTime.UtcNow:yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.log"), FileMode.CreateNew, FileAccess.Write);
                file.Write(Encoding.UTF8.GetBytes($"{DateTime.UtcNow:u} {message}"));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        try
        {
            database = PortableData.Prepare(directory);
            FileStream lease;
            try
            {
                lease = PortableData.AcquireLock(database);
            }
            catch (IOException) { Log("Skipped • Data is busy or cannot be locked."); return 4; }
            using (lease)
            {
                var vault = new Vault(database);
                token.ThrowIfCancellationRequested();
                if (task != Guid.Empty && long.TryParse(args[1], out long profile))
                {
                    var schedule = Schedule.For(vault, profile).SingleOrDefault(x => x.Id == task);
                    if (schedule == null || !schedule.Enabled)
                    {
                        Log("Skipped • schedule is absent or disabled.");
                        return 4;
                    }
                    vault.InterruptAbandonedJobs();
                    return schedule.Execute(vault, profile, Log, token);
                }
                if (args is ["profiles", "list"])
                {
                    foreach (var p in vault.Profiles())
                        output.WriteLine($"{p.Id}\t{p.Name}");
                    return 0;
                }
                int first = Array.FindIndex(args, s => s.StartsWith("--"));
                if (first < 0)
                    throw new ArgumentException(Help);
                var command = string.Join(" ", args.Take(first));
                Dictionary<string, string> options = [];
                for (int i = first; i < args.Length; i++)
                {
                    var option = args[i];
                    if (!option.StartsWith("--") || option != "--dry-run" && i + 1 == args.Length)
                        throw new ArgumentException(Help);
                    options.Add(option, option == "--dry-run" ? "yes" : args[++i]);
                }
                string Take(string k, string fallback = "") => options.Remove("--" + k, out var v) ? v : fallback;
                void Validate()
                {
                    if (options.Count != 0)
                        throw new ArgumentException("Unknown option • " + options.Keys.First());
                }
                long Id() => long.TryParse(Take("root", "0"), out long n) && n >= 0 ? n : throw new ArgumentException("Invalid root ID.");
                T Choice<T>(T fallback) where T : struct, Enum => Enum.TryParse<T>(Take(typeof(T) == typeof(ScanMode) ? "mode" : typeof(T) == typeof(ReportKind) ? "kind" : typeof(T) == typeof(MatchFilter) ? "filter" : "format", fallback.ToString()), true, out var value) && Enum.IsDefined(value) ? value : throw new ArgumentException("Invalid " + typeof(T).Name);
                string name = Take("profile");
                var pId = vault.Profiles().SingleOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))?.Id ?? throw new ArgumentException("Specify an existing profile by name.");
                switch (command)
                {
                    case "roots list":
                        Validate();
                        foreach (var r in vault.Roots(pId))
                            output.WriteLine($"{r.Id}\t{r.Kind}\t{r.Path}");
                        break;
                    case "jobs status":
                        Validate();
                        foreach (var j in vault.Scans(pId).Jobs())
                            output.WriteLine($"{j.Id}\t{j.Started}\t{j.State}\t{j.Root}\t{j.Errors} errors");
                        break;
                    case "catalog import":
                        var id = Id();
                        Validate();
                        if (!vault.Roots(pId).Any(r => r.Id == id && r.Kind == RootKind.Catalog))
                            throw new ArgumentException("Select one catalog root.");
                        output.WriteLine(new CatalogStore(vault, pId, id).ImportTree(token, output.WriteLine));
                        break;
                    case "match":
                        Validate();
                        var match = vault.Matches(pId);
                        output.WriteLine(match.Run(match.Settings(), token).Completeness);
                        break;
                    case "scan":
                    case "fills scan":
                        var mode = Choice(command == "scan" ? ScanMode.Incremental : ScanMode.IndexFills);
                        var root = Id();
                        var algorithms = Take("algorithms");
                        var relative = Take("relative");
                        if (!Enum.TryParse<PerformanceMode>(Take("performance", "Balanced"), true, out var performance) || !Enum.IsDefined(performance))
                            throw new ArgumentException("Invalid performance mode.");
                        var readers = Take("readers");
                        if (readers != "")
                            performance = PerformanceMode.Manual;
                        if (!int.TryParse(readers == "" ? "2" : readers, out int workers) || workers is < 1 or > 12)
                            throw new ArgumentException("Choose 1 to 12 readers.");
                        Validate();
                        vault.InterruptAbandonedJobs();
                        return Scan(vault, pId, root, mode, algorithms, relative, command == "fills scan", output.WriteLine, token, performance, workers);
                    case "report export":
                        var report = new ReportOptions(Take("out"), Choice(ReportKind.Files), Choice(ReportFormat.SpreadsheetCsv), Choice(MatchFilter.All), Take("search"), Take("encoding", "utf-8"), CatalogRoot: Id());
                        Validate();
                        output.WriteLine(vault.Export(pId, report, token));
                        break;
                    case "recover":
                        if (Take("dry-run") != "yes")
                        {
                            output.WriteLine("Only --dry-run is supported. Review and approve in the desktop.");
                            return 4;
                        }
                        var plan = Guid.Parse(Take("plan"));
                        Validate();
                        output.WriteLine("Dry run. No operations executed.");
                        output.WriteLine(vault.Matches(pId).Recovery.DryRun(plan, token));
                        break;
                    default:
                        throw new ArgumentException(Help);
                }
                return 0;
            }
        }
        catch (Exception) when (token.IsCancellationRequested) { Log("Cancelled."); return 2; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidDataException) { Log(ex.Message); return 3; }
        catch (Exception ex) { Log(ex.Message); return 1; }
    }

    public static int Scan(Vault vault, long profile, long root, ScanMode mode, string algorithms, string relative, bool fills, Action<string> log, CancellationToken token, PerformanceMode performance = PerformanceMode.Balanced, int workers = 2)
    {
        var service = vault.Scans(profile);
        var targets = service.Roots.Where(r => (root == 0 || r.Id == root) && (!(fills || mode is ScanMode.IndexFills or ScanMode.SmartFills) || r.Kind == RootKind.Fills)).OrderBy(r => r.Path.Length).ToList();
        if (targets.Count == 0 || root == 0 && relative != "")
            throw new ArgumentException("No compatible scan scope. A relative path requires a single root.");
        var ids = mode == ScanMode.Quick ? [] : algorithms == "" ? service.CatalogAlgorithms(token: token) : Vault.Algorithms(algorithms);
        if (mode != ScanMode.Quick && ids.Length == 0)
            throw new ArgumentException("Select checksum algorithms or import a mapped catalog.");
        using var control = new ScanControl();
        using var cancel = token.Register(control.Cancel);
        int exit = 0;
        List<string> covered = [];
        foreach (var r in targets)
        {
            token.ThrowIfCancellationRequested();
            if (covered.Any(path => ScanFiles.IsUnder(path, r.Path)))
                continue;
            covered.Add(r.Path);
            var job = service.Run(new(r.Id, mode, ids, relative, Workers: workers, Performance: performance), control);
            log($"Root {r.Id} • job {job.Job} • {job.State} • {job.Files} files • {job.Errors} errors • {job.Detail}");
            token.ThrowIfCancellationRequested();
            if (job.State != "Completed" || job.Errors > 0)
                exit = 1;
        }
        return exit;
    }
}
