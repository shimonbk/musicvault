namespace MusicVault.Tests;

public partial class MatchingTests
{
    [Fact]
    public void M9CommandLineUsesBalancedUnlessOverridden()
    {
        Write("Music/test.bin");
        int Run(params string[] args) => Headless.Run(temp,
            ["scan", "--profile", "Main", "--root", collection.ToString(), "--mode", "Quick", .. args], TextWriter.Null);
        var scans = vault.Scans(profile);
        Assert.Equal(3, Run("--performance", "Invalid"));
        Assert.Equal(3, Run("--readers", "13"));
        Assert.Empty(scans.Jobs());
        Assert.Equal(0, Run());
        Assert.Equal(PerformanceMode.Balanced, scans.Jobs().First().Options.Performance);
        Assert.Equal(0, Run("--performance", "Background"));
        Assert.Equal(PerformanceMode.Background, scans.Jobs().First().Options.Performance);
        Assert.Equal(0, Run("--performance", "Maximum", "--readers", "3"));
        var manual = scans.Jobs().First().Options;
        Assert.Equal(PerformanceMode.Manual, manual.Performance);
        Assert.Equal(3, manual.Workers);
    }

    [Fact]
    public void M9RestoreDropsPersistedAndInMemorySummary()
    {
        Write("Music/Album/track.mp3");
        Import();
        Scan(collection);
        var expected = matches.Run(new());
        Assert.Equal(1, expected.Verified);
        Assert.NotNull(vault.Preference<object>("match-summary-v1", profile));
        var backup = vault.Backup();
        using (var plan = vault.PreviewRestore(backup))
            plan.Apply();
        Assert.Null(vault.Preference<object>("match-summary-v1", profile));
        Assert.Equal(expected, matches.Totals());
        Assert.NotNull(vault.Preference<object>("match-summary-v1", profile));
    }

    [Fact]
    public void M9DiagnosticsExcludePrivateDataAndRejectOverwrite()
    {
        Write("Music/private-track.mp3");
        Import("private-track.mp3,9,CBF43926,Album");
        Scan(collection);
        vault.SavePreference("private-setting", "secret-value", profile);
        vault.Backup();
        var health = vault.Health(default);
        Assert.Equal(1, health.References);
        Assert.Equal(1, health.IndexedFiles);
        Assert.True(health.BackupBytes > 0);
        Assert.Throws<OperationCanceledException>(() => vault.Health(new CancellationToken(true)));
        string output = Path.Combine(temp, "diagnostics");
        vault.SaveDiagnostics(output, health, default);
        var json = File.ReadAllText(Path.Combine(output, "Health.json"));
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("secret-value", json);
        Assert.DoesNotContain(Path.GetFileName(temp), json);
        Assert.Throws<IOException>(() => vault.SaveDiagnostics(output, health, default));
    }

    [Fact]
    public void M9IndexedViewsKeepOrderAcrossGapsAndRejectStaleIds()
    {
        Import(string.Join("\n", Enumerable.Range(0, 308).Select(n => $"song{n}.mp3,9,CBF43926,Album")));
        Scan(collection);
        matches.Run(new());
        using var selected = matches.Select(new(MatchFilter.All, Sort: []));
        var ids = selected.Ids(default).ToArray();
        Assert.Equal(308, selected.Count);
        foreach (int offset in new[] { 300, 0, 150, 10, 308, 400 })
            Assert.Equal(ids.Skip(offset).Take(150), selected.Page(offset).Select(r => r.Id));
        Assert.Throws<ArgumentOutOfRangeException>(() => selected.Page(-1));
        using var empty = matches.Select(new(MatchFilter.Verified));
        Assert.Empty(empty.Page(0));
        Assert.NotNull(vault.Preference<object>("match-summary-v1", profile));
        var reopened = new Vault(PortableData.Prepare(temp)).Matches(profile);
        Assert.Equal(matches.Totals(), reopened.Totals());
        vault.SavePreference("match-summary-v1", "invalid cache", profile);
        var separate = new Vault(PortableData.Prepare(temp)).Matches(profile);
        using (var cold = separate.Select(new(MatchFilter.Verified)))
            Assert.Equal(0, cold.Count);
        for (int i = 0; i < 308; i += 2)
            Write($"Music/Album/song{i}.mp3");
        Scan(collection);
        Assert.Throws<IOException>(() => selected.Page(0));
        Assert.Throws<IOException>(() => selected.Ids(default).ToArray());
        Assert.Null(matches.Totals());
        Assert.Equal(154, matches.Run(new()).Verified);
        using (var refreshed = separate.Select(new(MatchFilter.Verified)))
            Assert.Equal(154, refreshed.Count);
        using var verified = matches.Select(new(MatchFilter.Verified));
        var expected = ids.Where((_, i) => i % 2 == 0).ToArray();
        Assert.Equal(expected, verified.Ids(default));
        Assert.Equal(expected.Skip(150), verified.Page(150).Select(r => r.Id));
        Assert.Equal(expected.Take(150), verified.Page(0).Select(r => r.Id));
        Assert.Equal(expected.Skip(150), verified.Page(150).Select(r => r.Id));
    }

    [Fact]
    public void M9VolumeUnavailableAndDatabasePublishFailureRetainLastScan()
    {
        var file = Write("Music/track.mp3");
        Scan(collection);
        var scans = vault.Scans(profile);
        var old = scans.Active(collection);
        string folder = Path.Combine(temp, "Music"), offline = Path.Combine(temp, "unavailable");
        using var control = new ScanControl();
        var options = new ScanOptions(collection, ScanMode.Full, ["CRC32"], Performance: PerformanceMode.Balanced);
        bool disconnected = false;
        var drop = scans.Run(options, control, p =>
        {
            if (!disconnected && p.State == "Running")
            {
                Directory.Move(folder, offline);
                disconnected = true;
            }
        });
        Assert.True(disconnected);
        Assert.Equal("Failed", drop.State);
        Assert.Equal(old, scans.Active(collection));
        Directory.Move(offline, folder);
        Sql("CREATE TRIGGER full_disk BEFORE INSERT ON scan_heads BEGIN SELECT raise(ABORT,'simulated write failure'); END;");
        var failed = scans.Run(options, control);
        Assert.Equal("Failed", failed.State);
        Assert.Contains("simulated write failure", failed.Detail);
        Assert.Equal(old, scans.Active(collection));
        Sql("DROP TRIGGER full_disk");
        Assert.Equal("Completed", scans.Run(options, control).State);
        Assert.Equal(Sample, File.ReadAllText(file));
    }

    [Theory]
    [InlineData("Stage intent")]
    [InlineData("BackupCommitted")]
    [InlineData("DestinationCommitted")]
    public void M9DisconnectDuringRecoveryRestoresOriginalContent(string point)
    {
        var plan = PrepareRecovery(replace: true);
        bool reached = false;
        var result = Recovery.Apply(plan.Id, true, observe: step =>
        {
            if (step != point)
                return;
            reached = true;
            throw new IOException("Simulated connection loss");
        });
        Assert.True(reached);
        Assert.Equal("Failed", result.State);
        Assert.Equal("wrong", File.ReadAllText(Target));
        Assert.Equal(Sample, File.ReadAllText(plan.Items.Single().Source));
        Assert.Throws<IOException>(() => Recovery.Apply(plan.Id, true));
    }

    [Fact]
    public void M9LongPathScansDoNotModifyTheTrack()
    {
        var file = Write("Music/" + string.Join("/", Enumerable.Repeat(new string('d', 48), 7)) + "/song.bin");
        Assert.True(file.Length > 260);
        var stamp = ScanFiles.Inspect(file);
        var access = File.GetLastAccessTimeUtc(file);
        using var control = new ScanControl();
        foreach (var mode in Enum.GetValues<PerformanceMode>())
        {
            var result = vault.Scans(profile).Run(new(collection, ScanMode.Full, ["CRC32"], Performance: mode), control);
            Assert.Equal("Completed", result.State);
            Assert.Equal(1, result.Files);
        }
        Assert.Equal(stamp, ScanFiles.Inspect(file));
        Assert.Equal(access, File.GetLastAccessTimeUtc(file));
    }

    [Fact]
    public void M9AdaptiveReaderBudgetRespectsBackpressureAndManualOverride()
    {
        var adaptive = new ScanBudget(PerformanceMode.Balanced, StorageClass.SolidState, 2);
        for (int i = 0; i < 10; i++)
            adaptive.Adjust(100, 0.3, 128, 100, 0);
        Assert.Equal(6, adaptive.Active);
        adaptive.Adjust(60, .2, 128, 100, 0);
        adaptive.Adjust(60, .2, 128, 100, 120);
        adaptive.Adjust(60, .9, 128, 100, 0);
        adaptive.Adjust(60, .2, 2048, 100, 0);
        Assert.Equal(2, adaptive.Active);
        var manual = new ScanBudget(PerformanceMode.Manual, StorageClass.Network, 1);
        manual.Adjust(60, .1, 12, 100, 0);
        Assert.Equal(1, manual.Active);
        using var one = manual.Acquire(default);
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        Assert.Throws<OperationCanceledException>(() => manual.Acquire(cancel.Token));
        Assert.Equal(1, new ScanBudget(PerformanceMode.Background, StorageClass.RotatingOrUnknown, 8).Limit);
        Assert.Equal(4, new ScanBudget(PerformanceMode.Maximum, StorageClass.Network, 1).Limit);
        Assert.Equal(12, new ScanBudget(PerformanceMode.Maximum, StorageClass.SolidState, 1).Limit);
    }
}
