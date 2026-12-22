namespace MusicVault.Tests;

public partial class MatchingTests
{
    [Fact]
    public void WorkspacePagesUseOneSortedSnapshotAndRecoveryRejectsReplacedReport()
    {
        Import(string.Join("\n", Enumerable.Range(1, 156).Select(n => $"track{n:000}.mp3,9,CBF43926,Album")));
        Write("Fills/source.mp3");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        using var selection = matches.Select(new(MatchFilter.Missing, "track", Catalog: "MAIN.CSV", Minimum: 9, Maximum: 9,
            WithSource: true, Sort: [new("Size"), new("Destination", true)]));
        Assert.Equal(156, selection.Count);
        var first = selection.Page(0);
        var last = selection.Page(150);
        Assert.Equal(150, first.Count);
        Assert.Equal(6, last.Count);
        Assert.EndsWith("track156.mp3", first.First().Destination);
        Assert.EndsWith("track001.mp3", last.Last().Destination);
        var ids = selection.Ids(default).ToArray();
        Assert.Equal(first.Concat(last).Select(r => r.Id), ids);
        Assert.Equal(156, ids.Distinct().Count());
        Assert.Throws<OperationCanceledException>(() => selection.Ids(new(true)).ToArray());
        var plan = Recovery.Preview(ids.Take(2), RecoveryAction.Copy, snapshot: selection.Version);
        Assert.Equal(2, plan.Items.Count);
        Assert.False(Directory.Exists(Path.Combine(temp, "Music", "Album")));
        matches.Run(new());
        Assert.Throws<IOException>(selection.Check);
        Assert.Throws<IOException>(() => Recovery.Preview(ids, RecoveryAction.Copy, snapshot: selection.Version));
    }

    [Fact]
    public void WorkspaceIndexesFoldersAndDuplicateSignaturesWithoutOpeningMusic()
    {
        Import();
        var path = Write("Music/Album/track.mp3");
        Write("Music/Spare/copy.mp3");
        Write("Music/Spare/extra.mp3", "unlisted");
        Write("Fills/other.mp3");
        Scan(collection);
        Scan(fills);
        matches.Run(new());
        using var locked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
        var folder = Path.Combine(temp, "Music") + "\\";
        var album = folder + "Album\\";
        Assert.Contains(album, matches.Children(MatchFilter.CollectionFiles, folder));
        Assert.Contains(album, matches.Children(MatchFilter.All, folder));
        using var files = matches.Select(new(MatchFilter.CollectionFiles, Folder: album));
        Assert.Equal(Path.GetFullPath(path), Assert.Single(files.Page(0)).Destination);
        using var extras = matches.Select(new(MatchFilter.Extras, "extra", Maximum: 8));
        Assert.Single(extras.Page(0));
        using var sources = matches.Select(new(MatchFilter.FillFiles));
        Assert.Single(sources.Page(0));
        var group = matches.DuplicateGroups().First();
        using var duplicates = matches.Select(new(MatchFilter.RepeatedFiles, Signature: group));
        Assert.Equal(2, duplicates.Page(0).Count);
    }

    [Fact]
    public void WorkspacePreferencesRoundTripAndStayProfileScoped()
    {
        var view = new MatchView(MatchFilter.Missing, "album", Sort: [new("Size", true)]);
        vault.SavePreference("explorer", new MatchWindow.Views(view, new() { { "albums", view } }), profile);
        var other = vault.Create("Other");
        Assert.Null(vault.Preference<MatchWindow.Views>("explorer", other));
        var saved = vault.Preference<MatchWindow.Views>("explorer", profile)!;
        Assert.Equal(view.Sort, saved.Saved["albums"].Sort);
        Assert.Equal(view.Query, saved.Current.Query);
        vault.SavePreference("layout", new DesktopLayout { Font = 16 });
        vault.SavePreference("layout", new DesktopLayout { Font = 14 });
        Assert.Equal(14, vault.Preference<DesktopLayout>("layout")!.Font);
        Assert.True(vault.DatabaseBytes() > 0);
    }

    [Fact]
    public void WorkspaceClampsWindowToRemainingMonitor()
    {
        Assert.Equal(new Placement(-1280, 0, 1280, 720, true), DesktopLayout.Clamp(new(4000, -400, 2100, 1800, true), -1280, 0, 1280, 720));
        Assert.Equal(new Placement(0, 0, 500, 350, false), DesktopLayout.Clamp(new(-5, -1, 660, 480, false), 0, 0, 500, 350));
    }
}
