using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MusicVault;

public enum PerformanceMode
{
    Manual, Background, Balanced, Maximum
}
public enum StorageClass
{
    RotatingOrUnknown, SolidState, Network
}

// Roots run serially. Only the consumer changes the reader budget.
public sealed class ScanBudget
{
    readonly PerformanceMode mode;
    readonly Stopwatch sample = Stopwatch.StartNew();
    TimeSpan cpu;
    long priorBytes;
    double priorRate;
    int readers;
    readonly object sync = new();
    int busy;
    sealed class Slot(ScanBudget owner) : IDisposable
    {
        int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
                return;
            lock (owner.sync)
            {
                owner.busy--;
                Monitor.Pulse(owner.sync);
            }
        }
    }
    // Windows background mode lowers CPU and I/O priority for this synchronous
    // worker only. Return the thread to its prior state before it rejoins the pool.
    [DllImport("kernel32.dll")]
    static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    static extern bool SetThreadPriority(IntPtr thread, int priority);
    sealed class BackgroundScope : IDisposable
    {
        readonly bool applied = SetThreadPriority(GetCurrentThread(), 0x10000);
        public void Dispose()
        {
            if (applied)
                SetThreadPriority(GetCurrentThread(), 0x20000);
        }
    }
    public IDisposable? WorkerPriority() => mode == PerformanceMode.Background ? new BackgroundScope() : null;

    public IDisposable Acquire(CancellationToken token)
    {
        lock (sync)
        {
            while (busy >= Active)
            {
                token.ThrowIfCancellationRequested();
                Monitor.Wait(sync, 150);
            }
            token.ThrowIfCancellationRequested();
            busy++;
            return new Slot(this);
        }
    }
    public int Active => Volatile.Read(ref readers);
    public int Limit
    {
        get;
    }
    public int MemoryMiB => mode switch { PerformanceMode.Background => 1024, PerformanceMode.Maximum => 4096, _ => 2048 };
    public int CacheMiB => mode switch { PerformanceMode.Background => 128, PerformanceMode.Maximum => 1024, _ => 512 };
    public ScanBudget(PerformanceMode mode, StorageClass device, int manual)
    {
        this.mode = mode;
        Limit = mode switch
        {
            PerformanceMode.Manual when manual is >= 1 and <= 12 => manual,
            PerformanceMode.Background => device == StorageClass.SolidState ? 2 : 1,
            PerformanceMode.Balanced => device == StorageClass.SolidState ? 6 : 2,
            PerformanceMode.Maximum => device switch { StorageClass.Network => 4, StorageClass.SolidState => 12, _ => 2 },
            _ => throw new ArgumentException("Invalid performance setting.")
        };
        readers = mode == PerformanceMode.Balanced ? Math.Min(2, Limit) : Limit;
        cpu = ProcessCpu();
    }

    static TimeSpan ProcessCpu()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime;
    }
    public void Observe(long bytes, int queued, int pending)
    {
        if (mode != PerformanceMode.Balanced || sample.ElapsedMilliseconds < 1500)
            return;
        double seconds = sample.Elapsed.TotalSeconds;
        var now = ProcessCpu();
        double usage = (now - cpu).TotalSeconds / seconds / Environment.ProcessorCount;
        double rate = (bytes - priorBytes) / seconds;
        Adjust(rate, usage, Environment.WorkingSet >> 20, queued, pending);
        priorBytes = bytes;
        cpu = now;
        sample.Restart();
    }

    public void Adjust(double rate, double cpuFraction, long workingMiB, int queued, int pending)
    {
        if (mode != PerformanceMode.Balanced)
            return;
        int next = Active;
        if (workingMiB >= MemoryMiB || cpuFraction >= .85 || pending >= 96 || priorRate > 0 && rate < .8 * priorRate)
            next--;
        else if (queued >= 16 && pending < 32 && rate > 0 && rate >= .95 * priorRate && cpuFraction < .7)
            next++;
        lock (sync)
        {
            Volatile.Write(ref readers, Math.Clamp(next, 1, Limit));
            Monitor.PulseAll(sync);
        }
        priorRate = rate;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")]
    static extern bool DeviceIoControl(SafeFileHandle volume, uint operation, byte[] input, int length, [Out] byte[] output, int capacity, out int used, IntPtr overlapped);
    public static StorageClass Detect(string path)
    {
        if (path.StartsWith(@"\\"))
            return StorageClass.Network;
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.DriveType == DriveType.Network)
            return StorageClass.Network;
        if (drive.DriveType != DriveType.Fixed)
            return StorageClass.RotatingOrUnknown;
        // Query StorageDeviceSeekPenaltyProperty with no data access.
        using var handle = CreateFileW(@"\\.\" + drive.Name[..2], 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        byte[] query = new byte[12], result = new byte[12];
        query[0] = 7;
        return !handle.IsInvalid && DeviceIoControl(handle, 0x2D1400, query, query.Length, result, result.Length, out int used, IntPtr.Zero)
            && used >= 9 && result[8] == 0 ? StorageClass.SolidState : StorageClass.RotatingOrUnknown;
    }
}
