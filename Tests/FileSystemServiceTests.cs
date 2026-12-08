using TestProject.FileBrowser;

namespace TestProject.Tests;

public sealed class FileSystemServiceTests : IDisposable {
    private readonly TempHome _home = new();

    [Fact]
    public void List_returns_folders_first_with_totals() {
        _home.File("b.txt", 10);
        _home.File("a.txt", 5);
        _home.Folder("zeta");

        var listing = _home.Files.List("");

        Assert.Equal(["zeta", "a.txt", "b.txt"], listing.Entries.Select(e => e.Name));
        Assert.Equal(new ListingTotals(1, 2, 15), listing.Totals);
        Assert.Null(listing.Entries[0].Size);
    }

    [Fact]
    public void List_hides_dot_files_unless_configured() {
        _home.File(".secret");
        _home.File("visible.txt");
        Assert.Equal(["visible.txt"], _home.Files.List("").Entries.Select(e => e.Name));
    }

    [Fact]
    public void List_of_a_missing_folder_is_404() {
        var error = Assert.Throws<FileBrowserException>(() => _home.Files.List("nope"));
        Assert.Equal(404, error.StatusCode);
    }

    [Fact]
    public void Search_is_recursive_and_reports_truncation() {
        for (var i = 0; i < 5; i++) _home.File($"deep/er/report-{i}.txt");
        _home.File("other.md");

        var all = _home.Files.Search("", "report", limit: null, CancellationToken.None);
        Assert.Equal(5, all.Results.Count);
        Assert.False(all.Truncated);
        Assert.All(all.Results, r => Assert.StartsWith("deep/er/", r.Path));

        var some = _home.Files.Search("", "report", limit: 2, CancellationToken.None);
        Assert.Equal(2, some.Results.Count);
        Assert.True(some.Truncated);
    }

    [Fact]
    public void Copy_into_the_same_folder_keeps_both() {
        _home.File("docs/report.pdf");
        var result = _home.Files.Transfer(new TransferRequest(["docs/report.pdf"], "docs"), TransferMode.Copy);
        Assert.Equal("docs/report (2).pdf", Assert.Single(result.Succeeded).Path);
        Assert.True(_home.Exists("docs/report.pdf"));
    }

    [Fact]
    public void Move_with_fail_policy_reports_the_conflict_and_leaves_both() {
        _home.File("a/x.txt");
        _home.File("b/x.txt");
        var result = _home.Files.Transfer(new TransferRequest(["a/x.txt"], "b", ConflictPolicy.Fail), TransferMode.Move);
        Assert.Empty(result.Succeeded);
        Assert.Contains("already exists", Assert.Single(result.Failed).Error);
        Assert.True(_home.Exists("a/x.txt"));
    }

    [Fact]
    public void Move_with_overwrite_replaces_the_target() {
        _home.File("a/x.txt", 3);
        _home.File("b/x.txt", 9);
        _home.Files.Transfer(new TransferRequest(["a/x.txt"], "b", ConflictPolicy.Overwrite), TransferMode.Move);
        Assert.False(_home.Exists("a/x.txt"));
        Assert.Equal(3, _home.Files.Describe("b/x.txt").Size);
    }

    [Fact]
    public void A_folder_cannot_be_moved_into_itself() {
        _home.Folder("a/b");
        var result = _home.Files.Transfer(new TransferRequest(["a"], "a/b"), TransferMode.Move);
        Assert.Contains("into itself", Assert.Single(result.Failed).Error);
    }

    [Fact]
    public void Copying_a_folder_copies_the_whole_tree() {
        _home.File("src/one.txt", 4);
        _home.File("src/sub/two.txt", 6);
        _home.Folder("dest");
        _home.Files.Transfer(new TransferRequest(["src"], "dest"), TransferMode.Copy);
        Assert.True(_home.Exists("dest/src/sub/two.txt"));
        Assert.True(_home.Exists("src/sub/two.txt"));
    }

    [Fact]
    public void Delete_handles_each_item_on_its_own() {
        _home.File("keep.txt");
        _home.File("gone.txt");
        var result = _home.Files.Delete(["gone.txt", "missing.txt", ""]);
        Assert.Equal("gone.txt", Assert.Single(result.Succeeded).Path);
        Assert.Equal(2, result.Failed.Count);
        Assert.True(_home.Exists("keep.txt"));
    }

    [Fact]
    public void Rename_refuses_an_existing_name_but_allows_a_case_change() {
        _home.File("a.txt");
        _home.File("b.txt");
        Assert.Equal(409, Assert.Throws<FileBrowserException>(() => _home.Files.Rename("a.txt", "b.txt")).StatusCode);
        Assert.Equal("A.txt", _home.Files.Rename("a.txt", "A.txt").Name);
    }

    [Theory]
    [InlineData("report.pdf", "report (2).pdf")]
    [InlineData("photos", "photos (2)")]
    [InlineData(".gitignore", ".gitignore (2)")]
    public void FreeName_appends_a_counter(string name, string expected) {
        _home.File(name);
        Assert.Equal(expected, FileSystemService.FreeName(_home.Root, name));
    }

    public void Dispose() => _home.Dispose();
}
