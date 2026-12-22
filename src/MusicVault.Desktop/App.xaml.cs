using System.Windows;

namespace MusicVault;

public partial class App : Application
{
    System.IO.FileStream? session;

    protected override void OnExit(ExitEventArgs e)
    {
        session?.Dispose();
        base.OnExit(e);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        try
        {
            var model = await Task.Run(() =>
            {
                var path = PortableData.Prepare(AppContext.BaseDirectory);
                session = PortableData.AcquireLock(path);
                var vault = new Vault(path);
                vault.InterruptAbandonedJobs();
                return new ShellModel(vault);
            });
            MainWindow = new MainWindow(model);
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            MainWindow.Show();
        }
        catch (Exception error)
        {
            MessageBox.Show($"Cannot start MusicVault in {AppContext.BaseDirectory}Data. Check local write access, free space and database version.\n\n{error.Message}",
                "MusicVault", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
