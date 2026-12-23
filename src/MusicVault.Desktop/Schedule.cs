using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Globalization;

namespace MusicVault;

public enum Frequency
{
    Once, Daily, Weekly
}
public record Schedule(Guid Id, string Name, long Root, ScanMode Mode, string Algorithms, string Relative, Frequency Frequency,
    DateTime Start, bool CatchUp, bool Wake, bool LoggedOff, bool Enabled = true)
{
    public string TaskName => "MusicVault-" + Id.ToString("N");
    public override string ToString() => $"{Name} • {Frequency} {Start:g} • {Mode} • {(Enabled ? "Enabled" : "Disabled")}";
    public static Schedule[] For(Vault vault, long profile) => vault.Preference<Schedule[]>("schedules", profile) ?? [];
    public int Execute(Vault vault, long profile, Action<string> log, CancellationToken token)
    {
        if (!Enabled)
            throw new ArgumentException("Schedule disabled.");
        return Headless.Scan(vault, profile, Root, Mode, Algorithms, Relative, false, log, token);
    }

    static dynamic Folder(out dynamic service)
    {
        service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service.GetFolder("\\");
    }
    string Arguments(long profile) => $"scheduled {profile} {Id:N}";
    static string Exe(string directory)
    {
        if (File.Exists(Path.Combine(directory, "coreclr.dll")))
            return Path.Combine(directory, File.Exists(Path.Combine(directory, "MusicVault.exe")) ? "MusicVault.exe" : "MusicVault.Desktop.exe");
        return Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));
    }
    string Command(long profile, string directory) => Path.GetFileName(Exe(directory)) == "dotnet.exe" ?
        $"\"{Path.Combine(directory, "MusicVault.Desktop.dll")}\" " + Arguments(profile) : Arguments(profile);

    public void Register(long profile, string directory)
    {
        var exe = Exe(directory);
        if (!File.Exists(exe))
            throw new IOException("MusicVault executable missing. Rebuild or restore the application folder.");
        dynamic folder = Folder(out dynamic service);
        dynamic task = service.NewTask(0);
        var user = WindowsIdentity.GetCurrent().Name;
        int type = LoggedOff ? 2 : 3;
        task.RegistrationInfo.Description = "MusicVault • read-only scheduled scan";
        task.Principal.UserId = user;
        task.Principal.LogonType = type;
        task.Principal.RunLevel = 0;
        task.Settings.MultipleInstances = 2;
        task.Settings.WakeToRun = Wake;
        task.Settings.StartWhenAvailable = CatchUp;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.Enabled = Enabled;
        dynamic trigger = task.Triggers.Create(Frequency switch
        {
            Frequency.Once => 1,
            Frequency.Daily => 2,
            Frequency.Weekly => 3,
            _ => throw new ArgumentException("Unknown frequency.")
        });
        trigger.StartBoundary = Start.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        if (Frequency == Frequency.Daily)
            trigger.DaysInterval = (short)1;
        if (Frequency == Frequency.Weekly)
        {
            trigger.WeeksInterval = (short)1;
            trigger.DaysOfWeek = (short)(1 << (int)Start.DayOfWeek);
        }
        dynamic action = task.Actions.Create(0);
        action.Path = exe;
        action.Arguments = Command(profile, directory);
        action.WorkingDirectory = directory;
        folder.RegisterTaskDefinition(TaskName, task, 2, user, null, type, null);
    }
    dynamic Existing(long profile)
    {
        dynamic folder = Folder(out dynamic service);
        dynamic task = folder.GetTask(TaskName);
        dynamic actions = task.Definition.Actions;
        if (actions.Count != 1 || (string)actions.Item(1).Arguments != Command(profile, (string)actions.Item(1).WorkingDirectory) ||
            Path.GetFileName((string)actions.Item(1).Path) is not ("MusicVault.exe" or "MusicVault.Desktop.exe" or "dotnet.exe"))
            throw new IOException("Task definition changed. Review in Windows Task Scheduler.");
        return task;
    }
    public void Remove(long profile)
    {
        try
        {
            Existing(profile);
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return; }
        dynamic folder = Folder(out dynamic service);
        folder.DeleteTask(TaskName, 0);
    }
    public void Enable(long profile, bool value) => Existing(profile).Enabled = value;
    public string Status(long profile, string directory)
    {
        dynamic task = Existing(profile);
        var moved = !string.Equals((string)task.Definition.Actions.Item(1).WorkingDirectory, directory, StringComparison.OrdinalIgnoreCase) || !string.Equals((string)task.Definition.Actions.Item(1).Path, Exe(directory), StringComparison.OrdinalIgnoreCase);
        static string Time(DateTime date) => date.Year < 2000 ? "—" : date.ToString("g");
        return $"{(moved ? "Executable moved • remove and recreate this schedule. " : "")}Windows enabled {task.Enabled} • last {Time((DateTime)task.LastRunTime)} • result {task.LastTaskResult} • next {Time((DateTime)task.NextRunTime)}";
    }

    public string History(Vault vault, long profile)
    {
        string status;
        try
        {
            status = Status(profile, AppContext.BaseDirectory);
        }
        catch (Exception ex) { status = "Windows task unavailable. " + ex.Message; }
        var logs = Directory.EnumerateFiles(Path.Combine(vault.DataDirectory, "Logs"), $"{Id:N}-*.log")
            .OrderDescending().Take(20).Where(f => new FileInfo(f) is { Length: < 65536, LinkTarget: null }).Select(File.ReadAllText);
        return $"{TaskName} • root {(Root == 0 ? "all" : Root)} {Relative} • {Algorithms} • catch up {CatchUp} • wake {Wake} • logged off {LoggedOff}\n{status}\n" + string.Join("\n", logs);
    }
}
