using TestProject.FileBrowser;

namespace TestProject.Tests;

public sealed class FolderSizeTests : IDisposable {
    private readonly TempHome _home = new();

    [Fact]
    public async Task One_scan_gives_the_total_and_every_child() {
        _home.File("root.txt", 1);
        _home.File("a/one.bin", 100);
        _home.File("a/deep/two.bin", 20);
        _home.File("b/three.bin", 3);
        _home.Folder("empty");

        var sizes = await _home.Sizes.GetAsync("", CancellationToken.None);

        Assert.Equal(new FolderSize(124, 4, 4), sizes.Total);
        Assert.Equal(new FolderSize(120, 2, 1), sizes.Children["a"]);
        Assert.Equal(new FolderSize(3, 1, 0), sizes.Children["b"]);
        Assert.Equal(new FolderSize(0, 0, 0), sizes.Children["empty"]);
        Assert.False(sizes.Partial);
    }

    [Fact]
    public async Task Results_are_cached_until_a_change_invalidates_them() {
        _home.File("a/one.bin", 10);
        var first = await _home.Sizes.GetAsync("", CancellationToken.None);

        _home.File("a/two.bin", 5); // changed behind the cache's back: still the cached figure
        Assert.Same(first, await _home.Sizes.GetAsync("", CancellationToken.None));

        _home.Sizes.Invalidate("a/two.bin"); // what every write through the API does
        Assert.Equal(15, (await _home.Sizes.GetAsync("", CancellationToken.None)).Total.Bytes);
    }

    [Fact]
    public async Task Concurrent_requests_share_one_scan() {
        _home.File("x.bin", 1);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _home.Sizes.GetAsync("", CancellationToken.None)));
        Assert.All(results, r => Assert.Same(results[0], r));
    }

    public void Dispose() => _home.Dispose();
}
