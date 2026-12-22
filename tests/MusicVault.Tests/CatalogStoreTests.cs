using Microsoft.Data.Sqlite;

namespace MusicVault.Tests;

public sealed class CatalogStoreTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("musicvault-").FullName;
    private readonly CatalogStore store;
    private readonly string root;
    private readonly string csv;

    public CatalogStoreTests()
    {
        root = Directory.CreateDirectory(Path.Combine(temp, "source")).FullName;
        csv = Path.Combine(root, "demo_songs.csv");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "demo_songs.csv"), csv);
        var vault = new Vault(Path.Combine(temp, "catalog.db"));
        var profile = vault.Create("Sample");
        store = new CatalogStore(vault, profile, vault.AddRoot(profile, RootKind.Catalog, root));
    }

    private long Import() => store.ImportTree(CancellationToken.None, _ => { });

    [Fact]
    public void A01_DemoImportsAsReferenceMetadata()
    {
        var original = File.ReadAllBytes(csv);
        Assert.Equal(50, Import());
        var rows = store.Page(0);
        Assert.Equal(50, rows.Count);
        Assert.Equal(10, rows.Select(r => r.Directory).Distinct().Count());
        Assert.Equal(870811767L, rows.Sum(r => r.Bytes));
        Assert.Equal(50, rows.Select(r => (r.Directory, r.Filename)).Distinct().Count());
        var first = rows[0];
        Assert.Equal("01 - Bohemian Rhapsody.mp3", first.Filename);
        Assert.Equal(3209805L, first.Bytes);
        Assert.Equal("BDD640FB", first.Checksum);
        Assert.Equal(@"Queen\A Night at the Opera", first.Directory);
        Assert.Equal(original, File.ReadAllBytes(csv));
    }

    [Fact]
    public void ReimportAndPagingPreserveDistinctCatalogMemberships()
    {
        var album = Directory.CreateDirectory(Path.Combine(root, "Artist", "Album"));
        File.WriteAllText(Path.Combine(album.FullName, "other.csv"), "\"a,b.音\",1,00abcdef,Album");
        Assert.Equal(51, Import());
        Assert.Equal(51, Import());
        var first = store.Page(0, 25);
        var rest = store.Page(first[^1].Id, 30);
        Assert.Equal(25, first.Count);
        Assert.Equal(26, rest.Count);
        Assert.Empty(store.Page(rest[^1].Id));
        var row = Assert.Single(first.Concat(rest), r => r.Filename == "a,b.音");
        Assert.Equal(Path.Combine("Artist", "Album", "other.csv"), row.Catalog);
        Assert.Equal("00ABCDEF", row.Checksum);
    }

    [Fact]
    public void InvalidSecondRowRollsBackReplacement()
    {
        Import();
        var before = store.Page(0);
        File.WriteAllText(csv, "ok,1,12345678,dir\nbad,2,invalid,dir");
        Assert.Throws<InvalidDataException>(() => Import());
        Assert.Equal(before, store.Page(0));
    }

    [Fact]
    public void CancellationAfterDiscoveryPreservesCommittedCatalog()
    {
        Import();
        var before = store.Page(0);
        using var source = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
            store.ImportTree(source.Token, _ => source.Cancel()));
        Assert.Equal(before, store.Page(0));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(temp, recursive: true);
    }
}
