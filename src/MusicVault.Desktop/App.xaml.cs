using System.Windows;

namespace MusicVault;

public partial class App : Application
{
    // The installer checks for the presence of this handle. Independent portable
    // copies can still run concurrently and use their own database locks.
    readonly Mutex installerGuard = new(false, "MusicVault.33A85A8A.Running");
    System.IO.FileStream? session;

    protected override void OnExit(ExitEventArgs e)
    {
        session?.Dispose();
        installerGuard.Dispose();
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        if (e.Args.Length > 0)
        {
            using var stop = new CancellationTokenSource();
            ConsoleCancelEventHandler handler = (_, eventArgs) => { eventArgs.Cancel = true; stop.Cancel(); };
            Console.CancelKeyPress += handler;
            try
            {
                Shutdown(await Task.Run(() => Headless.Run(AppContext.BaseDirectory, e.Args, Console.Out, stop.Token)));
            }
            finally { Console.CancelKeyPress -= handler; }
            return;
        }
        try
        {
            int interrupted = 0;
            var model = await Task.Run(() =>
            {
                var path = PortableData.Prepare(AppContext.BaseDirectory);
                session = PortableData.AcquireLock(path);
                var vault = new Vault(path);
                ArchiveWorkspace.Cleanup(System.IO.Path.GetDirectoryName(path)!);
                vault.InterruptAbandonedJobs();
                interrupted = vault.ReconcileRecovery();
                return new ShellModel(vault);
            });
            MainWindow = new MainWindow(model);
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow.Show();
            if (interrupted > 0)
                MessageBox.Show(MainWindow, $"{interrupted} interrupted recovery batches require review. Open Match collection and choose Recovery and history. No actions were replayed.", "MusicVault");
        }
        catch (Exception error)
        {
            MessageBox.Show($"Cannot start MusicVault in {AppContext.BaseDirectory}Data. Check local write access, free space and database version.\n\n{error.Message}",
                "MusicVault", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
