using TestProject.FileBrowser;

namespace TestProject.Tests;

public sealed class PathResolverTests : IDisposable {
    private readonly TempHome _home = new();

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("/", "")]
    [InlineData("docs", "docs")]
    [InlineData("/docs//2024/", "docs/2024")]
    [InlineData("./docs/./2024", "docs/2024")]
    public void Normalize_produces_canonical_virtual_paths(string? input, string expected) =>
        Assert.Equal(expected, PathResolver.Normalize(input));

    [Fact]
    public void Backslash_is_a_separator_only_on_Windows() =>
        Assert.Equal(OperatingSystem.IsWindows() ? "docs/2024" : @"docs\2024", PathResolver.Normalize(@"docs\2024"));

    [Theory]
    [InlineData("..")]
    [InlineData("docs/../../etc")]
    public void Traversal_is_rejected(string input) {
        var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical(input));
        Assert.Equal(400, error.StatusCode);
    }

    [Theory]
    [InlineData(@"..\windows")]
    [InlineData("C:/Windows")]
    [InlineData("docs/a:b")]
    public void Windows_style_paths_are_rejected_on_Windows_and_stay_inside_home_elsewhere(string input) {
        if (OperatingSystem.IsWindows()) {
            var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical(input));
            Assert.Equal(400, error.StatusCode);
        } else {
            // On Unix '\\' and ':' are ordinary name characters: "..\\windows" is one (odd) name, not a way out.
            var physical = PathResolver.Normalize(input).Split('/').Aggregate(_home.Paths.Root, Path.Combine);
            Assert.StartsWith(_home.Paths.Root + Path.DirectorySeparatorChar, Path.GetFullPath(physical));
        }
    }

    [Fact]
    public void Physical_and_virtual_paths_round_trip() {
        var physical = _home.Paths.ToPhysical("docs/report.pdf");
        Assert.StartsWith(_home.Paths.Root, physical);
        Assert.Equal("docs/report.pdf", _home.Paths.ToVirtual(physical));
        Assert.Equal("", _home.Paths.ToVirtual(_home.Paths.Root));
    }

    [Fact]
    public void A_symlink_pointing_outside_home_is_refused() {
        var outside = Directory.CreateTempSubdirectory("fb-outside-");
        try {
            Directory.CreateSymbolicLink(Path.Combine(_home.Root, "escape"), outside.FullName);
            var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical("escape/secret.txt"));
            Assert.Equal(403, error.StatusCode);
        } finally {
            outside.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_symlink_that_stays_inside_home_is_allowed() {
        _home.Folder("real");
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "alias"), Path.Combine(_home.Root, "real"));
        var physical = _home.Paths.ToPhysical("alias/file.txt");
        Assert.EndsWith(Path.Combine("alias", "file.txt"), physical);
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData(".gitignore")]
    [InlineData("name with spaces (2)")]
    public void Valid_names_pass(string name) => PathResolver.ValidateName(name);

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData(@"a\b")]
    [InlineData("what?")]
    [InlineData(" leading")]
    [InlineData("trailing.")]
    public void Invalid_names_are_rejected(string name) =>
        Assert.Throws<FileBrowserException>(() => PathResolver.ValidateName(name));

    [Theory]
    [InlineData("docs/a", "docs", true)]
    [InlineData("docs", "docs", true)]
    [InlineData("docs2", "docs", false)]
    [InlineData("anything", "", true)]
    public void IsSameOrInside_respects_segment_boundaries(string candidate, string ancestor, bool expected) =>
        Assert.Equal(expected, PathResolver.IsSameOrInside(candidate, ancestor));

    public void Dispose() => _home.Dispose();
}
