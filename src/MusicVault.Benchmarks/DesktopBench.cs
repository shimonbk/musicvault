using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MusicVault;

static class DesktopBench
{
    public static void Run(Vault vault, int expected, Action<string, Action> measure, CancellationToken token)
    {
        var profile = vault.Profiles().Single(p => p.Name == "Synthetic M9");
        var matches = vault.Matches(profile.Id);
        measure("Dashboard totals", () =>
        {
            if (matches.Totals()?.Verified != expected)
                throw new InvalidDataException("Missing results.");
        });
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            try
            {
                var window = new MatchWindow(matches, profile.Name, false, MatchFilter.Verified)
                {
                    Opacity = 0,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };
                var grid = (DataGrid)window.FindName("Results");
                var next = (Button)window.FindName("NextPage");
                void WaitForPage(long first)
                {
                    var clock = Stopwatch.StartNew();
                    var frame = new DispatcherFrame();
                    var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
                    timer.Tick += (_, _) =>
                    {
                        if (next.IsEnabled || clock.Elapsed.TotalMinutes > 3 || token.IsCancellationRequested)
                            frame.Continue = false;
                    };
                    timer.Start();
                    Dispatcher.PushFrame(frame);
                    timer.Stop();
                    token.ThrowIfCancellationRequested();
                    window.UpdateLayout();
                    if (grid.Items.Count == 0 || ((MatchRow)grid.Items[0]).Id != first || !next.IsEnabled)
                        throw new IOException("Page failed: " + ((TextBlock)window.FindName("Notice")).Text);
                }
                measure("WPF open", () => { window.Show(); WaitForPage(1); });
                measure("WPF paging", () =>
                {
                    List<double> timings = [];
                    for (int i = 1; i < Math.Min(101, expected / 150); i++)
                    {
                        var clock = Stopwatch.StartNew();
                        next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        WaitForPage(1 + i * 150);
                        timings.Add(clock.Elapsed.TotalMilliseconds);
                    }
                    timings.Sort();
                    Console.WriteLine($"WPF n={timings.Count} p50={timings[timings.Count / 2]:F2}ms p95={timings[(int)Math.Ceiling(.95 * timings.Count) - 1]:F2}ms max={timings[^1]:F2}ms");
                });
                window.Close();
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
            throw new IOException("Explorer benchmark failed.", failure);
    }
}
