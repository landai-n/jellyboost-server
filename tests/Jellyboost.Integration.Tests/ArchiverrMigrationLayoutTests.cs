using Jellyboost.Archive;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using Xunit;
using Xunit.Abstractions;

namespace Jellyboost.Integration.Tests;

/// <summary>The LTS layout shared by the mover and the Archiverr migration: LtsRoot + the path below the library root's parent.</summary>
public class ArchiveLayoutUnitTests
{
    [Fact]
    public void LtsPath_IsRelativeToTheParentOfTheLibraryRoot()
    {
        Assert.Equal("/archives/series/Show/Season 1/x.mkv", ArchiveLayout.LtsPathFor("/archives/", "/media/series", "/media/series/Show/Season 1/x.mkv"));
        Assert.Equal("/archives/movies/T (Y)/T.mkv", ArchiveLayout.LtsPathFor("/archives/", "/media/movies/", "/media/movies/T (Y)/T.mkv"));
    }

    [Fact]
    public void SameLeafName_IsRefused()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ArchiveLayout.EnsureUniqueLeaf("/media/series", ["/media/series", "/mnt/other/Series", "/media/movies"]));
        Assert.Contains("both named 'series'", ex.Message, StringComparison.Ordinal);
        ArchiveLayout.EnsureUniqueLeaf("/media/series", ["/media/series", "/media/movies"]);
    }

    [Fact]
    public void RootOfAVolume_IsRefused() => Assert.Throws<InvalidOperationException>(() => ArchiveLayout.LtsPathFor("/archives/", "/", "/x.mkv"));
}

/// <summary>Two libraries named alike would share one LTS directory: archiving is refused, nothing is overwritten.</summary>
[Collection("Archive")]
public sealed class ArchiveLayoutCollisionTests : ArchiveTestBase, IClassFixture<ArchiveFactory>
{
    public ArchiveLayoutCollisionTests(ArchiveFactory factory, ITestOutputHelper output)
        : base(factory, output)
    {
    }

    [Fact]
    public async Task TwoLibraryRootsWithTheSameLeafName_ArchivingIsRefused_AndAUniqueRootMirrorsItsName()
    {
        await ClientAsync();
        var one = Path.Combine(_f.Sts, "one", "shows");
        var two = Path.Combine(_f.Sts, "two", "Shows");
        var solo = Path.Combine(_f.Sts, "solo", "films");
        foreach (var (name, path) in new[] { ("lib-one", one), ("lib-two", two), ("lib-solo", solo) })
        {
            Directory.CreateDirectory(path);
            await Library.AddVirtualFolder(name, CollectionTypeOptions.movies, new LibraryOptions { PathInfos = [new MediaPathInfo(path)], EnableRealtimeMonitor = false }, false);
        }

        var a = Fake(Path.Combine(one, "A (2020)", "A (2020).mkv"), 1000);
        var b = Fake(Path.Combine(solo, "B (2021)", "B (2021).mkv"), 1000);
        await ScanAsync();
        var aId = Library.FindByPath(a, false)!.Id;
        var bId = Library.FindByPath(b, false)!.Id;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Archive.ArchiveFileAsync(new ArchiveFileRequest(a, one, [aId]), CancellationToken.None));
        Assert.Contains("both named", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(a));
        Assert.Null(Inventory.GetByItem(aId));

        var row = await Archive.ArchiveFileAsync(new ArchiveFileRequest(b, solo, [bId]), CancellationToken.None);
        Assert.Equal(Path.Combine(_f.Lts, "films", "B (2021)", "B (2021).mkv"), row.LtsPath);
    }
}
