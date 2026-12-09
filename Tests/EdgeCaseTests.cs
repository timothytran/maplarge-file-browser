using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using TestProject.FileBrowser;

namespace TestProject.Tests;

/// <summary>
/// Links, unreadable folders, the size cache's memory, all-or-nothing uploads, the zip note's name and
/// folder names that only the disk's own folding treats as equal.
/// </summary>
public sealed class EdgeCaseTests : IDisposable {
    private readonly TempHome _home = new();
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "fb-outside-" + Guid.NewGuid().ToString("N"));

    public EdgeCaseTests() => Directory.CreateDirectory(_outside);

    private UploadService Uploads => new(_home.Paths, _home.Files, _home.Sizes, Microsoft.Extensions.Options.Options.Create(_home.Options), NullLogger<UploadService>.Instance);

    private string Link(string virtualPath, string target) {
        var physical = Path.Combine(_home.Root, virtualPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(physical)!);
        File.CreateSymbolicLink(physical, target);
        return physical;
    }

    private FileEntry Entry(string folder, string name) => _home.Files.List(folder).Entries.Single(e => e.Name == name);

    // ------------------------------------------------------------ links in listings

    [Fact]
    public void A_link_to_a_file_shows_the_files_size_not_its_own() {
        if (OperatingSystem.IsWindows()) return; // links need extra rights there
        _home.File("real/a.txt", 6000);
        Link("docs/alink", "../real/a.txt");

        var entry = Entry("docs", "alink");

        Assert.Equal(LinkStatus.Inside, entry.Link);
        Assert.False(entry.IsDirectory);
        Assert.Equal(6000, entry.Size);
    }

    [Fact]
    public void Links_that_cannot_be_opened_are_listed_without_a_size() {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_outside, "o.txt"), "outside");
        Directory.CreateDirectory(Path.Combine(_outside, "odir"));
        Link("docs/outfile", Path.Combine(_outside, "o.txt"));
        Link("docs/outdir", Path.Combine(_outside, "odir"));
        Link("docs/broken", "nowhere");
        Link("docs/c1", "c2");
        Link("docs/c2", "c1");

        Assert.All(new[] { "outfile", "outdir" }, name => {
            var entry = Entry("docs", name);
            Assert.Equal(LinkStatus.Outside, entry.Link);
            Assert.Null(entry.Size);
            Assert.False(entry.IsDirectory); // never offered as a folder to open
        });
        Assert.All(new[] { "broken", "c1", "c2" }, name => Assert.Equal(LinkStatus.Broken, Entry("docs", name).Link));
    }

    [Fact]
    public void A_link_to_a_hidden_item_is_as_hidden_as_the_item() {
        if (OperatingSystem.IsWindows()) return;
        _home.File(".env", 7);
        Link("docs/envlink", "../.env");

        Assert.DoesNotContain(_home.Files.List("docs").Entries, e => e.Name == "envlink");
        var error = Assert.Single(_home.Files.Delete(["docs/envlink"]).Failed);
        Assert.Contains("does not exist", error.Error);
        Assert.True(_home.Exists("docs/envlink"));
    }

    // ------------------------------------------------------------ deleting and renaming links

    [Fact]
    public void Any_link_can_be_deleted_and_only_the_link_goes() {
        if (OperatingSystem.IsWindows()) return;
        var outsideFile = Path.Combine(_outside, "o.txt");
        File.WriteAllText(outsideFile, "outside");
        Directory.CreateDirectory(Path.Combine(_outside, "odir"));
        _home.File("real/keep.txt");
        Link("docs/outfile", outsideFile);
        Link("docs/outdir", Path.Combine(_outside, "odir"));
        Link("docs/broken", "nowhere");
        Link("docs/c1", "c2");
        Link("docs/c2", "c1");
        Link("docs/reallink", "../real");

        var result = _home.Files.Delete(["docs/outfile", "docs/outdir", "docs/broken", "docs/c1", "docs/c2", "docs/reallink"]);

        Assert.Empty(result.Failed);
        Assert.Equal(6, result.Succeeded.Count);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_home.Root, "docs")));
        Assert.True(File.Exists(outsideFile));
        Assert.True(Directory.Exists(Path.Combine(_outside, "odir")));
        Assert.True(_home.Exists("real/keep.txt"));
    }

    [Fact]
    public void A_link_that_leads_outside_can_be_renamed_but_still_not_opened() {
        if (OperatingSystem.IsWindows()) return;
        Directory.CreateDirectory(Path.Combine(_outside, "odir"));
        Link("docs/outdir", Path.Combine(_outside, "odir"));

        var renamed = _home.Files.Rename("docs/outdir", "elsewhere");

        Assert.Equal("docs/elsewhere", renamed.Path);
        Assert.Equal(LinkStatus.Outside, renamed.Link);
        Assert.Equal(Path.Combine(_outside, "odir"), new FileInfo(Path.Combine(_home.Root, "docs", "elsewhere")).LinkTarget);
        Assert.Equal(403, Assert.Throws<FileBrowserException>(() => _home.Files.List("docs/elsewhere")).StatusCode);
    }

    [Theory]
    [InlineData(ConflictPolicy.Fail)]
    [InlineData(ConflictPolicy.Rename)]
    [InlineData(ConflictPolicy.Overwrite)]
    public void A_copy_never_replaces_or_reveals_a_link_to_a_hidden_item(ConflictPolicy policy) {
        if (OperatingSystem.IsWindows()) return;
        _home.File(".env", 7);
        _home.File(".secret/s.txt", 3);
        Link("envlink", ".env");
        Link("secretdir", ".secret");
        _home.File("src/envlink", 2);
        _home.File("src/secretdir/x.txt", 2);

        var result = _home.Files.Transfer(new TransferRequest(["src/envlink", "src/secretdir"], "", policy), TransferMode.Copy);

        Assert.Empty(result.Succeeded);
        Assert.All(result.Failed, f => Assert.Contains("cannot be used in this folder", f.Error));
        Assert.Equal(".env", new FileInfo(Path.Combine(_home.Root, "envlink")).LinkTarget);
        Assert.Equal(".secret", new FileInfo(Path.Combine(_home.Root, "secretdir")).LinkTarget);
        Assert.False(_home.Exists("envlink (2)"));
    }

    [Fact]
    public async Task An_upload_never_replaces_a_link_to_a_hidden_item() {
        if (OperatingSystem.IsWindows()) return;
        _home.File(".env", 7);
        Link("up/envlink", "../.env");
        var result = await Uploads.SaveAsync("up", Multipart(("envlink", "new")), ConflictPolicy.Overwrite, CancellationToken.None);
        Assert.Contains("cannot be used in this folder", Assert.Single(result.Failed).Error);
        Assert.Equal("../.env", new FileInfo(Path.Combine(_home.Root, "up", "envlink")).LinkTarget);
    }

    [Fact]
    public void A_link_to_a_missing_hidden_name_is_hidden_too() {
        if (OperatingSystem.IsWindows()) return;
        Link("docs/ghost", "../.nothing-here");
        Assert.Empty(_home.Files.List("docs").Entries); // not "Broken": that would say the hidden name is free
    }

    [Theory]
    [InlineData("LNK")]   // only the case changes
    [InlineData("other")]
    public void A_link_to_a_folder_can_be_renamed(string newName) {
        if (OperatingSystem.IsWindows()) return;
        _home.File("docs/a.txt");
        Link("lnk", "docs");

        var renamed = _home.Files.Rename("lnk", newName);

        Assert.Equal(newName, renamed.Name);
        Assert.Equal(LinkStatus.Inside, renamed.Link);
        Assert.Equal("docs", new FileInfo(Path.Combine(_home.Root, newName)).LinkTarget);
        Assert.Equal(newName, Assert.Single(Directory.EnumerateFileSystemEntries(_home.Root), p => Path.GetFileName(p) != "docs").Split(Path.DirectorySeparatorChar)[^1]);
        Assert.True(_home.Exists("docs/a.txt"));
    }

    [Fact]
    public void A_link_to_a_folder_renamed_by_the_plain_move_stays_a_link() {
        if (OperatingSystem.IsWindows()) return;
        _home.Folder("docs");
        var link = Link("lnk", "docs");
        NoReplaceMove.Plain(link, Path.Combine(_home.Root, "moved"));
        Assert.Equal("docs", new FileInfo(Path.Combine(_home.Root, "moved")).LinkTarget);
    }

    // ------------------------------------------------------------ folder sizes

    [Fact]
    public async Task A_link_to_a_folder_the_server_cannot_read_says_so() {
        if (OperatingSystem.IsWindows()) return;
        _home.File("na/x.bin", 10);
        Link("docs/nalink", "../na");
        var na = Path.Combine(_home.Root, "na");
        File.SetUnixFileMode(na, UnixFileMode.None);
        try {
            var sizes = await _home.Sizes.GetAsync("docs", CancellationToken.None);
            Assert.True(sizes.Children["nalink"].Unreadable);
            Assert.Equal(0, sizes.Children["nalink"].Bytes);
        } finally {
            File.SetUnixFileMode(na, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_link_to_a_folder_gets_that_folders_size_and_stays_fresh() {
        if (OperatingSystem.IsWindows()) return;
        _home.File("real/a.bin", 1000);
        _home.File("real/sub/b.bin", 500);
        Link("docs/reallink", "../real");
        Link("docs/uplink", ".."); // a link to an ancestor must not recurse

        var sizes = await _home.Sizes.GetAsync("docs", CancellationToken.None);
        Assert.Equal(1500, sizes.Children["reallink"].Bytes);
        Assert.Equal(2, sizes.Children["reallink"].Files);
        Assert.True(sizes.Children.ContainsKey("uplink"));
        Assert.Equal(0, sizes.Total.Bytes); // the folder itself holds only links

        // A change to the target, made through the API, shows through the link at once.
        _home.Files.Delete(["real/sub"]);
        sizes = await _home.Sizes.GetAsync("docs", CancellationToken.None);
        Assert.Equal(1000, sizes.Children["reallink"].Bytes);
    }

    [Fact]
    public async Task A_folder_the_server_cannot_read_is_marked_not_counted_as_empty() {
        if (OperatingSystem.IsWindows()) return; // chmod
        _home.File("open/a.bin", 100);
        _home.File("locked/secret.bin", 100);
        _home.File("mixed/a.bin", 100);
        _home.File("mixed/deep/locked/b.bin", 100);
        var locked = Path.Combine(_home.Root, "locked");
        var deepLocked = Path.Combine(_home.Root, "mixed", "deep", "locked");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        File.SetUnixFileMode(deepLocked, UnixFileMode.None);
        try {
            var sizes = await _home.Sizes.GetAsync("", CancellationToken.None);

            Assert.False(sizes.Children["open"].Unreadable);
            Assert.True(sizes.Children["locked"].Unreadable);
            Assert.Equal(0, sizes.Children["locked"].Bytes);
            Assert.True(sizes.Children["mixed"].Unreadable); // partly: the figure is a lower bound
            Assert.Equal(100, sizes.Children["mixed"].Bytes);
            Assert.True(sizes.Total.Unreadable);
            Assert.False(sizes.Partial);
        } finally {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(deepLocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task Hidden_folders_do_not_upset_the_unreadable_count() {
        _home.File("a/.git/objects/x", 10);
        _home.File("a/visible.txt", 10);
        var sizes = await _home.Sizes.GetAsync("", CancellationToken.None);
        Assert.False(sizes.Children["a"].Unreadable);
        Assert.Equal(10, sizes.Children["a"].Bytes);
    }

    [Fact]
    public async Task Expired_sizes_are_swept_out_of_the_cache() {
        var clock = new ManualClock();
        var options = new FileBrowserOptions { FolderSizeCacheDuration = TimeSpan.FromSeconds(30) };
        var cache = new FolderSizeCache(_home.Paths, Microsoft.Extensions.Options.Options.Create(options), clock);
        for (var i = 0; i < 50; i++) {
            _home.Folder($"f{i}");
            await cache.GetAsync($"f{i}", CancellationToken.None);
        }
        Assert.Equal(50, cache.Count);

        clock.Advance(TimeSpan.FromSeconds(31));
        await cache.GetAsync("f0", CancellationToken.None);

        Assert.Equal(1, cache.Count); // only the folder just asked for
    }

    // ------------------------------------------------------------ uploads: all or nothing

    [Fact]
    public async Task An_upload_over_the_limit_saves_nothing_not_even_the_files_before() {
        _home.Options.MaxUploadBytes = 100;
        _home.Folder("up");

        var error = await Assert.ThrowsAsync<FileBrowserException>(() =>
            Uploads.SaveAsync("up", Multipart(("first.txt", new string('a', 60)), ("second.txt", new string('b', 60))), ConflictPolicy.Rename, CancellationToken.None));

        Assert.Equal(413, error.StatusCode);
        Assert.Contains("none were saved", error.Message);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_home.Root, "up"))); // no file, no temp file
    }

    [Fact]
    public async Task The_limit_counts_file_content_not_the_form_around_it() {
        _home.Options.MaxUploadBytes = 120;
        _home.Folder("up");

        var result = await Uploads.SaveAsync("up", Multipart(("first.txt", new string('a', 60)), ("second.txt", new string('b', 60))), ConflictPolicy.Rename, CancellationToken.None);

        Assert.Empty(result.Failed);
        Assert.Equal(2, result.Succeeded.Count);
        Assert.True(UploadService.RequestLimit(120) > 120);
        // Thousands of tiny files: their headers are allowed for, however small the content limit.
        Assert.True(UploadService.RequestLimit(120, 6000) - UploadService.RequestLimit(120) >= 6000 * 1000);
        Assert.Equal(UploadService.RequestLimit(120, UploadService.MaxAnnouncedFiles), UploadService.RequestLimit(120, int.MaxValue));
    }

    [Fact]
    public async Task An_upload_cut_off_partway_saves_nothing() {
        _home.Folder("up/sub");
        var request = Multipart(("first.txt", "complete"), ("sub/new/second.txt", new string('x', 5000)));
        request.Body = new FailingStream(request.Body, failAfter: (int)request.Body.Length - 2000);

        await Assert.ThrowsAsync<IOException>(() => Uploads.SaveAsync("up", request, ConflictPolicy.Rename, CancellationToken.None));

        Assert.Equal([Path.Combine(_home.Root, "up", "sub")], Directory.EnumerateFileSystemEntries(Path.Combine(_home.Root, "up")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_home.Root, "up", "sub")));
    }

    [Fact]
    public async Task A_refused_name_does_not_stop_the_other_files() {
        _home.Folder("up");
        var result = await Uploads.SaveAsync("up", Multipart(("ok.txt", "fine"), (".hidden", "no"), ("also.txt", "fine")), ConflictPolicy.Rename, CancellationToken.None);
        Assert.Equal(["ok.txt", "also.txt"], result.Succeeded.Select(e => e.Name));
        Assert.Equal(".hidden", Assert.Single(result.Failed).Path);
    }

    // ------------------------------------------------------------ zip note

    [Fact]
    public async Task The_zip_note_never_takes_the_name_of_a_selected_item() {
        if (OperatingSystem.IsWindows()) return;
        var mine = _home.File(ZipStreamer.SkippedNoteName, 5);
        var locked = _home.File("locked.txt", 3);
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try {
            using var zip = new MemoryStream();
            await ZipStreamer.WriteAsync(zip, [mine, locked], includeHidden: false, CancellationToken.None);

            using var archive = new ZipArchive(new MemoryStream(zip.ToArray()));
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Equal(5, archive.GetEntry(ZipStreamer.SkippedNoteName)!.Length); // the user's own file
            Assert.Contains("_not included (2).txt", names);
        } finally {
            File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    // ------------------------------------------------------------ names the disk folds

    [Fact]
    public void A_folder_cannot_be_copied_into_itself_under_another_spelling() {
        if (!OperatingSystem.IsMacOS()) return; // only macOS folds "ß" and "ss" to one name
        _home.File("straße/sub/a.txt");
        if (!Directory.Exists(Path.Combine(_home.Root, "STRASSE"))) return; // a case-sensitive volume

        foreach (var mode in new[] { TransferMode.Copy, TransferMode.Move }) {
            var result = _home.Files.Transfer(new TransferRequest(["straße"], "STRASSE/sub", ConflictPolicy.Rename), mode);
            Assert.Contains("into itself", Assert.Single(result.Failed).Error);
        }
        Assert.Equal(["a.txt"], Directory.EnumerateFileSystemEntries(Path.Combine(_home.Root, "straße", "sub")).Select(Path.GetFileName));
    }

    [Fact]
    public void True_spelling_returns_the_name_as_stored() {
        if (!OperatingSystem.IsMacOS()) return;
        _home.Folder("straße");
        if (!Directory.Exists(Path.Combine(_home.Root, "STRASSE"))) return;
        Assert.EndsWith("straße", PathResolver.TrueSpelling(Path.Combine(_home.Root, "STRASSE")));
        Assert.Equal("/no/such/path", PathResolver.TrueSpelling("/no/such/path"));
    }

    // ------------------------------------------------------------ helpers

    private static HttpRequest Multipart(params (string FileName, string Content)[] files) {
        const string boundary = "----edge-boundary";
        var body = new StringBuilder();
        foreach (var (name, content) in files) {
            body.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"files\"; filename=\"{name}\"\r\nContent-Type: application/octet-stream\r\n\r\n{content}\r\n");
        }
        body.Append($"--{boundary}--\r\n");
        var context = new DefaultHttpContext();
        context.Request.ContentType = $"multipart/form-data; boundary={boundary}";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body.ToString()));
        return context.Request;
    }

    /// <summary>A request body whose connection drops after some bytes.</summary>
    private sealed class FailingStream(Stream inner, int failAfter) : Stream {
        private int _read;
        public override int Read(byte[] buffer, int offset, int count) {
            if (_read >= failAfter) throw new IOException("The client went away.");
            var n = inner.Read(buffer, offset, Math.Min(count, failAfter - _read));
            _read += n;
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer, offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            var array = new byte[buffer.Length];
            var n = Read(array, 0, array.Length);
            array.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ManualClock : TimeProvider {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    public void Dispose() {
        _home.Dispose();
        try { Directory.Delete(_outside, recursive: true); } catch (IOException) { }
    }
}
