using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TestProject.FileBrowser;
using TestProject.Infrastructure;

namespace TestProject.Tests;

/// <summary>Regression tests for the problems found in code review: data loss, sandbox gaps and error handling.</summary>
public sealed class ReviewFixTests : IDisposable {
    private readonly TempHome _home = new();

    private UploadService Uploads => new(_home.Paths, _home.Files, _home.Sizes, Microsoft.Extensions.Options.Options.Create(_home.Options), NullLogger<UploadService>.Instance);

    // ------------------------------------------------------------ data loss

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public void Overwrite_never_replaces_a_folder_that_contains_the_source(TransferMode mode) {
        _home.File("a/a/precious.txt");

        var result = _home.Files.Transfer(new TransferRequest(["a/a"], "", ConflictPolicy.Overwrite), mode);

        Assert.Empty(result.Succeeded);
        Assert.Contains("contains it", Assert.Single(result.Failed).Error);
        Assert.True(_home.Exists("a/a/precious.txt"));
    }

    [Fact]
    public void Overwrite_of_a_folder_replaces_it_only_when_the_copy_succeeds() {
        _home.File("src/new.txt");
        _home.File("dest/src/old.txt");

        var result = _home.Files.Transfer(new TransferRequest(["src"], "dest", ConflictPolicy.Overwrite), TransferMode.Copy);

        Assert.Empty(result.Failed);
        Assert.True(_home.Exists("dest/src/new.txt"));
        Assert.False(_home.Exists("dest/src/old.txt"));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_home.Root, "dest"), ".*")); // no staging or set-aside left over
    }

    [Fact]
    public void Copy_into_a_link_that_points_back_into_the_source_is_refused() {
        _home.File("loop/src/a.txt");
        File.CreateSymbolicLink(Path.Combine(_home.Root, "loop", "srclink"), Path.Combine(_home.Root, "loop", "src"));

        var result = _home.Files.Transfer(new TransferRequest(["loop/src"], "loop/srclink"), TransferMode.Copy);

        Assert.Contains("into itself", Assert.Single(result.Failed).Error);
        Assert.False(_home.Exists("loop/src/src"));
    }

    [Fact]
    public async Task Concurrent_uploads_of_one_name_all_keep_their_own_file() {
        _home.Folder("race");
        const int count = 20;

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
            Task.Run(() => Uploads.SaveAsync("race", Multipart(("same.bin", $"upload {i}")), ConflictPolicy.Rename, CancellationToken.None))));

        var names = results.SelectMany(r => r.Succeeded).Select(e => e.Name).ToList();
        Assert.Equal(count, names.Distinct().Count());
        var contents = Directory.GetFiles(Path.Combine(_home.Root, "race")).Select(File.ReadAllText).ToHashSet();
        Assert.Equal(count, contents.Count); // every upload's bytes survived
    }

    [Fact]
    public async Task Concurrent_copies_of_one_name_all_keep_their_own_file() {
        const int count = 20;
        for (var i = 0; i < count; i++) {
            _home.Folder($"srcs/d{i}");
            System.IO.File.WriteAllText(Path.Combine(_home.Root, "srcs", $"d{i}", "x.txt"), $"copy {i}");
        }
        _home.Folder("cd");

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            _home.Files.Transfer(new TransferRequest([$"srcs/d{i}/x.txt"], "cd", ConflictPolicy.Rename), TransferMode.Copy))));

        Assert.All(results, r => Assert.Empty(r.Failed));
        Assert.Equal(count, results.SelectMany(r => r.Succeeded).Select(e => e.Name).Distinct().Count());
        var files = Directory.GetFiles(Path.Combine(_home.Root, "cd"));
        Assert.Equal(count, files.Length); // no stray temp files either
        Assert.Equal(count, files.Select(System.IO.File.ReadAllText).ToHashSet().Count);
    }

    [Fact]
    public async Task Concurrent_folder_copies_of_one_name_all_land() {
        const int count = 10;
        for (var i = 0; i < count; i++) {
            _home.Folder($"srcs/d{i}/y");
            System.IO.File.WriteAllText(Path.Combine(_home.Root, "srcs", $"d{i}", "y", "f.txt"), $"folder {i}");
        }
        _home.Folder("cf");

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            _home.Files.Transfer(new TransferRequest([$"srcs/d{i}/y"], "cf", ConflictPolicy.Rename), TransferMode.Copy))));

        Assert.All(results, r => Assert.Empty(r.Failed));
        var folders = Directory.GetDirectories(Path.Combine(_home.Root, "cf"));
        Assert.Equal(count, folders.Length); // no staging folders left
        Assert.Equal(count, folders.Select(f => System.IO.File.ReadAllText(Path.Combine(f, "f.txt"))).ToHashSet().Count);
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task Concurrent_transfers_of_empty_folders_all_land(TransferMode mode) {
        const int count = 30;
        for (var i = 0; i < count; i++) _home.Folder($"emove/s{i}/e");
        _home.Folder("emove/dest");

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            _home.Files.Transfer(new TransferRequest([$"emove/s{i}/e"], "emove/dest", ConflictPolicy.Rename), mode))));

        Assert.All(results, r => Assert.Empty(r.Failed));
        Assert.Equal(count, results.SelectMany(r => r.Succeeded).Select(e => e.Name).Distinct().Count());
        Assert.Equal(count, Directory.GetDirectories(Path.Combine(_home.Root, "emove", "dest")).Length);
    }

    [Fact]
    public void A_dangling_link_counts_as_a_taken_name() {
        _home.File("src/a.txt");
        _home.Folder("dest");
        System.IO.File.CreateSymbolicLink(Path.Combine(_home.Root, "dest", "a.txt"), "missing.txt");

        var result = _home.Files.Transfer(new TransferRequest(["src/a.txt"], "dest", ConflictPolicy.Rename), TransferMode.Copy);

        Assert.Empty(result.Failed);
        Assert.Equal("a (2).txt", Assert.Single(result.Succeeded).Name);
    }

    [Fact]
    public void A_folder_cannot_be_moved_or_copied_into_itself_through_another_unicode_form() {
        const string nfc = "caf\u00e9", nfd = "cafe\u0301";
        _home.File($"{nfc}/sub/f.txt");

        foreach (var mode in new[] { TransferMode.Copy, TransferMode.Move }) {
            var result = _home.Files.Transfer(new TransferRequest([nfc], $"{nfd}/sub", ConflictPolicy.Rename), mode);
            Assert.Contains("into itself", Assert.Single(result.Failed).Error);
        }
        Assert.Equal(["f.txt"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, nfc, "sub")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_rejected_move_does_not_switch_off_safe_folder_moves() {
        _home.File("x/sub/f.txt");
        // Straight to the OS call, past the "into itself" check: the kernel answers EINVAL.
        Assert.Throws<IOException>(() => NoReplaceMove.Directory(Path.Combine(_home.Root, "x"), Path.Combine(_home.Root, "x", "sub", "x")));

        await Concurrent_transfers_of_empty_folders_all_land(TransferMode.Move);
    }

    [Fact]
    public async Task Concurrent_overwrites_of_one_folder_leave_nothing_set_aside() {
        const int count = 20;
        for (var i = 0; i < count; i++) _home.File($"ow/s{i}/d/f{i}.txt");
        _home.File("ow/dst/d/old.txt");

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            _home.Files.Transfer(new TransferRequest([$"ow/s{i}/d"], "ow/dst", ConflictPolicy.Overwrite), TransferMode.Move))));

        Assert.Empty(results.SelectMany(r => r.Failed).Select(f => f.Error).Distinct());
        Assert.Equal(["d"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "ow", "dst")).Select(Path.GetFileName));
        Assert.Single(Directory.GetFiles(Path.Combine(_home.Root, "ow", "dst", "d"))); // the last one in wins
    }

    [Fact]
    public async Task Concurrent_creates_of_one_folder_name_succeed_once() {
        _home.Folder("cr");
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => {
            try { _home.Files.CreateFolder("cr", "new"); return 201; }
            catch (FileBrowserException ex) { return ex.StatusCode; }
        })));
        Assert.Single(outcomes, o => o == 201);
        Assert.All(outcomes.Where(o => o != 201), o => Assert.Equal(409, o));
        Assert.Equal(["new"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "cr")).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task Concurrent_file_overwrites_onto_a_free_name_leave_one_file(TransferMode mode) {
        const int count = 24;
        for (var i = 0; i < count; i++) System.IO.File.WriteAllText(_home.File($"fo/s{i}/item"), $"v{i}");
        _home.Folder("fo/dst");

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() =>
            _home.Files.Transfer(new TransferRequest([$"fo/s{i}/item"], "fo/dst", ConflictPolicy.Overwrite), mode))));

        Assert.Empty(results.SelectMany(r => r.Failed).Select(f => f.Error).Distinct());
        Assert.Equal(["item"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "fo", "dst")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Concurrent_upload_overwrites_onto_a_free_name_leave_one_file() {
        _home.Folder("uo");
        await Task.WhenAll(Enumerable.Range(0, 24).Select(i =>
            Task.Run(() => Uploads.SaveAsync("uo", Multipart(("same.txt", $"u{i}")), ConflictPolicy.Overwrite, CancellationToken.None))));
        Assert.Equal(["same.txt"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "uo")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Zip_numbering_stays_fast_for_many_files_of_one_name() {
        var roots = Enumerable.Range(0, 5000).Select(i => _home.File($"z/d{i}/README.md")).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using var zip = new MemoryStream();
        await ZipStreamer.WriteAsync(zip, roots, includeHidden: false, CancellationToken.None);
        Assert.True(watch.ElapsedMilliseconds < 5000, $"took {watch.ElapsedMilliseconds} ms");
        using var archive = new ZipArchive(new MemoryStream(zip.ToArray()));
        Assert.Equal(5000, archive.Entries.Select(e => e.FullName).Distinct().Count());
        Assert.Contains(archive.Entries, e => e.FullName == "README (5000).md");
    }

    [Fact]
    public async Task Concurrent_file_renames_to_one_name_never_destroy_a_file() {
        const int count = 12;
        for (var i = 0; i < count; i++) System.IO.File.WriteAllText(_home.File($"rn/f{i}"), $"v{i}");

        var outcomes = await Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() => {
            try { _home.Files.Rename($"rn/f{i}", "target"); return 200; }
            catch (FileBrowserException ex) { return ex.StatusCode; }
        })));

        Assert.Single(outcomes, o => o == 200);
        Assert.All(outcomes.Where(o => o != 200), o => Assert.Equal(409, o));
        var files = Directory.GetFiles(Path.Combine(_home.Root, "rn"));
        Assert.Equal(count, files.Length);
        Assert.Equal(count, files.Select(System.IO.File.ReadAllText).ToHashSet().Count);
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task A_folder_overwrite_racing_same_name_uploads_loses_nothing(TransferMode mode) {
        for (var round = 0; round < 10; round++) {
            var root = $"mx{round}";
            System.IO.File.WriteAllText(_home.File($"{root}/dst/item/precious.txt"), "old");
            for (var i = 0; i < 4; i++) System.IO.File.WriteAllText(_home.File($"{root}/s{i}/item/new.txt"), $"new{i}");

            var overwrites = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
                _home.Files.Transfer(new TransferRequest([$"{root}/s{i}/item"], $"{root}/dst", ConflictPolicy.Overwrite), mode)));
            var uploads = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
                Uploads.SaveAsync($"{root}/dst", Multipart(("item", $"up{i}")), ConflictPolicy.Rename, CancellationToken.None)));
            var uploadResults = await Task.WhenAll(uploads);
            await Task.WhenAll(overwrites);

            var dst = Path.Combine(_home.Root, root, "dst");
            var entries = Directory.GetFileSystemEntries(dst).Select(Path.GetFileName).ToList();
            Assert.DoesNotContain(entries, e => e!.StartsWith('.')); // nothing left set aside
            // Every upload that reported success is really there, as a file, with its own content.
            var uploaded = uploadResults.SelectMany(r => r.Succeeded).ToList();
            Assert.All(uploaded, e => Assert.True(System.IO.File.Exists(Path.Combine(dst, e.Name)), e.Name));
            Assert.Equal(uploaded.Count, uploaded.Select(e => System.IO.File.ReadAllText(Path.Combine(dst, e.Name))).Distinct().Count());
            Assert.True(Directory.Exists(Path.Combine(dst, "item")) || entries.Any(e => Directory.Exists(Path.Combine(dst, e!))));
        }
    }

    [Fact]
    public async Task Concurrent_overwrite_moves_of_one_source_move_it_once() {
        for (var round = 0; round < 20; round++) {
            var root = $"ss{round}";
            System.IO.File.WriteAllText(_home.File($"{root}/dst/item/old.txt"), "old");
            System.IO.File.WriteAllText(_home.File($"{root}/s/item/new.txt"), "new");

            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
                _home.Files.Transfer(new TransferRequest([$"{root}/s/item"], $"{root}/dst", ConflictPolicy.Overwrite), TransferMode.Move))));

            Assert.Single(results, r => r.Succeeded.Count == 1);
            Assert.Equal("new", System.IO.File.ReadAllText(Path.Combine(_home.Root, root, "dst", "item", "new.txt")));
            Assert.False(_home.Exists($"{root}/dst/item/old.txt"));
            Assert.False(_home.Exists($"{root}/s/item"));
            Assert.Equal(["item"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, root, "dst")).Select(Path.GetFileName));
        }
    }

    [Fact]
    public void A_folder_overwrite_by_move_never_shows_the_old_folder_at_the_source() {
        _home.File("w/dst/item/old.txt");
        _home.File("w/src/item/new.txt");
        var result = _home.Files.Transfer(new TransferRequest(["w/src/item"], "w/dst", ConflictPolicy.Overwrite), TransferMode.Move);
        Assert.Empty(result.Failed);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_home.Root, "w", "src")));
        Assert.Equal(["item"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "w", "dst")).Select(Path.GetFileName));
    }

    [Fact]
    public async Task A_failed_folder_move_comes_back_visible_even_if_its_name_was_taken() {
        for (var round = 0; round < 30; round++) {
            var root = $"rb{round}";
            System.IO.File.WriteAllText(_home.File($"{root}/s/item/precious.txt"), "keep");
            _home.Folder($"{root}/dst/item");

            var move = Task.Run(() => _home.Files.Transfer(new TransferRequest([$"{root}/s/item"], $"{root}/dst", ConflictPolicy.Fail), TransferMode.Move));
            var uploads = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
                Uploads.SaveAsync($"{root}/s", Multipart(("item", $"u{i}")), ConflictPolicy.Fail, CancellationToken.None)));
            await Task.WhenAll(uploads);
            Assert.Single((await move).Failed);

            var kept = Directory.GetFiles(Path.Combine(_home.Root, root), "precious.txt", SearchOption.AllDirectories);
            var path = Path.GetRelativePath(Path.Combine(_home.Root, root), Assert.Single(kept));
            Assert.StartsWith("s" + Path.DirectorySeparatorChar + "item", path); // "s/item" or "s/item (2)", never hidden
            Assert.DoesNotContain(Directory.GetFileSystemEntries(Path.Combine(_home.Root, root, "dst")), e => Path.GetFileName(e).StartsWith('.'));
        }
    }

    [Theory]
    [InlineData(TransferMode.Move)]
    [InlineData(TransferMode.Copy)]
    public async Task Concurrent_overwrites_of_empty_folders_onto_a_free_name_leave_one(TransferMode mode) {
        for (var round = 0; round < 10; round++) {
            var root = $"ef{round}";
            for (var i = 0; i < 16; i++) _home.Folder($"{root}/s{i}/item");
            _home.Folder($"{root}/dst");

            var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(() =>
                _home.Files.Transfer(new TransferRequest([$"{root}/s{i}/item"], $"{root}/dst", ConflictPolicy.Overwrite), mode))));

            Assert.Empty(results.SelectMany(r => r.Failed).Select(f => f.Error).Distinct());
            Assert.Equal(["item"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, root, "dst")).Select(Path.GetFileName));
        }
    }

    [Fact]
    public async Task Fail_policy_never_overwrites_an_existing_file() {
        _home.File("docs/a.txt", 3);

        var result = await Uploads.SaveAsync("docs", Multipart(("a.txt", "new")), ConflictPolicy.Fail, CancellationToken.None);

        Assert.Single(result.Failed);
        Assert.Equal(3, new FileInfo(Path.Combine(_home.Root, "docs", "a.txt")).Length);
    }

    [Fact]
    public async Task A_rejected_upload_name_leaves_no_folders_behind() {
        _home.Folder("up");

        var result = await Uploads.SaveAsync("up", Multipart(("new/../../star.txt", "x")), ConflictPolicy.Rename, CancellationToken.None);

        Assert.Single(result.Failed);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(_home.Root, "up")));
    }

    // ------------------------------------------------------------ hidden files

    [Theory]
    [InlineData(".env")]
    [InlineData(".git/config")]
    public void Hidden_files_cannot_be_reached_when_hidden_files_are_off(string path) {
        _home.File(path);
        var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical(path));
        Assert.Equal(404, error.StatusCode);
    }

    [Fact]
    public void A_visible_link_to_a_hidden_file_is_hidden_too() {
        _home.File(".env");
        _home.Folder("docs");
        System.IO.File.CreateSymbolicLink(Path.Combine(_home.Root, "docs", "envlink"), Path.Combine("..", ".env"));
        var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical("docs/envlink"));
        Assert.Equal(404, error.StatusCode);
    }

    [Fact]
    public void A_link_to_a_hidden_attribute_file_is_hidden_too() {
        _home.File("docs/flagged.txt");
        var flagged = Path.Combine(_home.Root, "docs", "flagged.txt");
        if (OperatingSystem.IsMacOS()) {
            System.Diagnostics.Process.Start("chflags", ["hidden", flagged])!.WaitForExit();
        } else if (OperatingSystem.IsWindows()) {
            System.IO.File.SetAttributes(flagged, FileAttributes.Hidden);
        } else {
            return; // Linux has no hidden attribute, only dot-names
        }
        System.IO.File.CreateSymbolicLink(Path.Combine(_home.Root, "docs", "flaglink"), "flagged.txt");
        var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical("docs/flaglink"));
        Assert.Equal(404, error.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_link_ending_in_dot_dot_cannot_reach_outside_home(bool showHidden) {
        using var outside = new TempHome();
        outside.File("secret.txt");
        _home.Folder("L/sub");
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "L", "sub", "up"), "..");
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "L", "escd"), outside.Root);
        var paths = new PathResolver(_home.Root, showHidden);

        Assert.Equal(403, Assert.Throws<FileBrowserException>(() => paths.ToPhysical("L/escd")).StatusCode);
        Assert.Equal(403, Assert.Throws<FileBrowserException>(() => paths.ToPhysical("L/sub/up/escd")).StatusCode);
        Assert.Equal(403, Assert.Throws<FileBrowserException>(() => paths.ToPhysical("L/sub/up/escd/secret.txt")).StatusCode);
        // A link to "..", or to "." that stays inside home, is an ordinary folder.
        Assert.EndsWith("up", paths.ToPhysical("L/sub/up"));
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "self"), ".");
        Assert.EndsWith("self", paths.ToPhysical("self"));
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "L", "sub", "up2"), Path.Combine("..", ".."));
        Assert.EndsWith("up2", paths.ToPhysical("L/sub/up2"));
    }

    [Fact]
    public void Nested_links_cannot_multiply_the_work() {
        _home.Folder("real");
        Directory.CreateSymbolicLink(Path.Combine(_home.Root, "l0"), "real");
        for (var k = 1; k <= 12; k++) {
            var prev = $"l{k - 1}";
            Directory.CreateSymbolicLink(Path.Combine(_home.Root, $"l{k}"), $"{prev}/../{prev}/../{prev}/../{prev}");
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = Assert.Throws<FileBrowserException>(() => _home.Paths.ToPhysical("l12"));
        Assert.Equal(400, error.StatusCode);
        Assert.True(watch.ElapsedMilliseconds < 1000, $"took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void A_broken_link_is_not_found() {
        _home.Folder("docs");
        System.IO.File.CreateSymbolicLink(Path.Combine(_home.Root, "docs", "dangling"), "missing.txt");
        Assert.Equal(404, Assert.Throws<FileBrowserException>(() => _home.Files.RequireFile("docs/dangling")).StatusCode);
        Assert.Equal(404, Assert.Throws<FileBrowserException>(() => _home.Files.RequireDirectory("docs/dangling")).StatusCode);
    }

    private static void Hide(string physical) {
        if (OperatingSystem.IsMacOS()) System.Diagnostics.Process.Start("chflags", ["hidden", physical])!.WaitForExit();
        else System.IO.File.SetAttributes(physical, System.IO.File.GetAttributes(physical) | FileAttributes.Hidden);
    }

    [Theory]
    [InlineData(TransferMode.Move, ConflictPolicy.Overwrite)]
    [InlineData(TransferMode.Copy, ConflictPolicy.Overwrite)]
    [InlineData(TransferMode.Copy, ConflictPolicy.Rename)]
    public void Move_and_copy_never_replace_or_number_around_a_hidden_item(TransferMode mode, ConflictPolicy policy) {
        if (OperatingSystem.IsLinux()) return; // no hidden attribute there
        System.IO.File.WriteAllText(_home.File("hd/hf.txt"), "SECRET");
        Hide(Path.Combine(_home.Root, "hd", "hf.txt"));
        _home.File("t/hf.txt");

        var result = _home.Files.Transfer(new TransferRequest(["t/hf.txt"], "hd", policy), mode);

        Assert.Single(result.Failed);
        Assert.Equal("SECRET", System.IO.File.ReadAllText(Path.Combine(_home.Root, "hd", "hf.txt")));
        Assert.Single(Directory.GetFileSystemEntries(Path.Combine(_home.Root, "hd")));
    }

    [Fact]
    public void A_folder_copy_leaves_hidden_entries_out() {
        if (OperatingSystem.IsLinux()) return;
        _home.File("hd/hidd/in.txt");
        _home.File("hd/.env");
        _home.File("hd/ok.txt");
        Hide(Path.Combine(_home.Root, "hd", "hidd"));
        _home.Folder("t");

        var result = _home.Files.Transfer(new TransferRequest(["hd"], "t"), TransferMode.Copy);

        Assert.Empty(result.Failed);
        Assert.Equal(["ok.txt"], Directory.GetFileSystemEntries(Path.Combine(_home.Root, "t", "hd")).Select(Path.GetFileName));
    }

    [Fact]
    public void Renaming_to_the_same_name_is_a_no_op() {
        _home.File("r/a.txt");
        Assert.Equal("a.txt", _home.Files.Rename("r/a.txt", "a.txt").Name);
    }

    // ------------------------------------------------------------ QA findings

    [Fact]
    public async Task A_zip_skips_unreadable_items_and_says_so() {
        if (OperatingSystem.IsWindows()) return; // chmod
        _home.File("docs/ok.txt", 3);
        var locked = _home.File("docs/locked.txt", 3);
        _home.File("docs/sealed/inner.txt", 3);
        var sealedDir = Path.Combine(_home.Root, "docs", "sealed");
        System.IO.File.SetUnixFileMode(locked, UnixFileMode.None);
        System.IO.File.SetUnixFileMode(sealedDir, UnixFileMode.None);
        try {
            using var zip = new MemoryStream();
            var skipped = await ZipStreamer.WriteAsync(zip, [Path.Combine(_home.Root, "docs")], includeHidden: false, CancellationToken.None);

            Assert.Equal(2, skipped.Count);
            using var archive = new ZipArchive(new MemoryStream(zip.ToArray()));
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("docs/ok.txt", names);
            Assert.DoesNotContain("docs/locked.txt", names);
            using var note = new StreamReader(archive.GetEntry(ZipStreamer.SkippedNoteName)!.Open());
            var text = await note.ReadToEndAsync();
            Assert.Contains("docs/locked.txt", text);
            Assert.Contains("docs/sealed/", text);
        } finally {
            System.IO.File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            System.IO.File.SetUnixFileMode(sealedDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void A_folder_the_server_cannot_read_is_an_error_not_an_empty_folder() {
        if (OperatingSystem.IsWindows()) return;
        var dir = _home.Folder("locked");
        System.IO.File.SetUnixFileMode(dir, UnixFileMode.None);
        try {
            Assert.Throws<UnauthorizedAccessException>(() => _home.Files.List("locked"));
        } finally {
            System.IO.File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData("more?")]
    [InlineData("\"more?\"")]
    [InlineData("100%")]
    public void Names_with_question_marks_can_be_found(string query) {
        Assert.True(SearchQuery.Parse(query).IsMatch("100% done #1 & more?.txt", isDirectory: false));
    }

    [Fact]
    public void A_quoted_question_mark_is_not_a_wildcard() {
        Assert.False(SearchQuery.Parse("\"img_?.png\"").IsMatch("img_1.png", isDirectory: false));
        Assert.True(SearchQuery.Parse("img_?.png").IsMatch("img_1.png", isDirectory: false));
    }

    [Fact]
    public void A_new_hidden_name_is_refused_with_a_reason() {
        var error = Assert.Throws<FileBrowserException>(() => _home.Files.CreateFolder("", ".hiddenfolder"));
        Assert.Equal(400, error.StatusCode);
        Assert.Contains("hidden", error.Message);
    }

    [Fact]
    public void Hidden_files_are_reachable_when_turned_on() {
        _home.File(".env");
        var paths = new PathResolver(_home.Root, showHidden: true);
        Assert.EndsWith(".env", paths.ToPhysical(".env"));
    }

    [Fact]
    public async Task Zips_and_sizes_leave_hidden_files_out() {
        _home.File("proj/.env", 100);
        _home.File("proj/app.txt", 5);

        using var zip = new MemoryStream();
        await ZipStreamer.WriteAsync(zip, [Path.Combine(_home.Root, "proj")], includeHidden: false, CancellationToken.None);
        using var archive = new ZipArchive(new MemoryStream(zip.ToArray()));
        Assert.Equal(["proj/app.txt"], archive.Entries.Select(e => e.FullName));

        var sizes = await _home.Sizes.GetAsync("", CancellationToken.None);
        Assert.Equal(new FolderSize(5, 1, 0), sizes.Children["proj"]);
    }

    [Fact]
    public async Task Zip_entry_names_stay_unique() {
        _home.File("a/x.txt");
        _home.File("b/x.txt");

        using var zip = new MemoryStream();
        var roots = new[] { "a/x.txt", "b/x.txt", "a/x.txt" }.Select(p => _home.Paths.ToPhysical(p));
        await ZipStreamer.WriteAsync(zip, roots, includeHidden: false, CancellationToken.None);
        using var archive = new ZipArchive(new MemoryStream(zip.ToArray()));
        Assert.Equal(["x.txt", "x (2).txt"], archive.Entries.Select(e => e.FullName));
    }

    // ------------------------------------------------------------ names and inputs

    [Theory]
    [InlineData("nl\nhere")]
    [InlineData("x\r\ny.txt")]
    [InlineData("tab\there")]
    [InlineData("del\u007f")]
    public void Control_characters_are_not_valid_in_names(string name) {
        var error = Assert.Throws<FileBrowserException>(() => PathResolver.ValidateName(name));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Unix_names_with_colons_and_backslashes_can_be_opened() {
        if (OperatingSystem.IsWindows()) return;
        _home.File("odd:name.txt");
        _home.File(@"back\slash.txt");
        Assert.True(File.Exists(_home.Files.RequireFile("odd:name.txt")));
        Assert.True(File.Exists(_home.Files.RequireFile(@"back\slash.txt")));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void A_search_limit_below_one_is_a_400(int limit) {
        var error = Assert.Throws<FileBrowserException>(() => _home.Files.Search("", "x", limit, CancellationToken.None));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void An_unknown_conflict_policy_is_a_400() {
        _home.File("a.txt");
        _home.Folder("b");
        var error = Assert.Throws<FileBrowserException>(() =>
            _home.Files.Transfer(new TransferRequest(["a.txt"], "b", (ConflictPolicy)7), TransferMode.Move));
        Assert.Equal(400, error.StatusCode);
    }

    [Fact]
    public void Moving_into_the_same_folder_is_reported_not_faked() {
        _home.File("docs/a.txt");
        var result = _home.Files.Transfer(new TransferRequest(["docs/a.txt"], "docs"), TransferMode.Move);
        Assert.Empty(result.Succeeded);
        Assert.Contains("already in this folder", Assert.Single(result.Failed).Error);
    }

    [Fact]
    public void Create_folder_accepts_a_missing_parent_as_home() {
        Assert.Equal("new", _home.Files.CreateFolder(null, "new").Path);
    }

    // ------------------------------------------------------------ errors

    [Fact]
    public void Error_messages_never_contain_the_physical_home_path() {
        var message = $"Could not find a part of the path '{Path.Combine(_home.Root, "dl1", "dl1")}'.";
        var scrubbed = _home.Paths.Scrub(message);
        Assert.DoesNotContain(_home.Root, scrubbed);
        Assert.Contains("'/dl1/dl1'", scrubbed);
    }

    [Fact]
    public void A_body_over_the_limit_is_a_413() {
        var context = new DefaultHttpContext();
        var tooLarge = new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge);
        Assert.Equal(413, FileBrowserErrors.Describe(tooLarge, context, _home.Paths).Status);
    }

    [Theory]
    [InlineData("POST", "/api/upload", null, null, 403)]                                  // no app header: refused
    [InlineData("POST", "/api/upload", "1", "https://evil.example", 403)]                 // header, but another origin
    [InlineData("POST", "/api/upload", "1", "http://localhost:5120", 200)]                // the app itself
    [InlineData("POST", "/api/download", null, "https://evil.example", 200)]              // read-only form download
    [InlineData("GET", "/api/files", null, "https://evil.example", 200)]                  // reads are not CSRF targets
    public async Task Writes_must_come_from_the_app(string method, string path, string? header, string? origin, int expected) {
        var context = new DefaultHttpContext();
        context.RequestServices = new ServiceProviderStub();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Host = new HostString("localhost:5120");
        if (header is not null) context.Request.Headers[SameOriginWritesMiddleware.HeaderName] = header;
        if (origin is not null) context.Request.Headers.Origin = origin;
        context.Response.Body = new MemoryStream();

        var reached = false;
        await new SameOriginWritesMiddleware(_ => { reached = true; return Task.CompletedTask; }).InvokeAsync(context);

        Assert.Equal(expected == 200, reached);
        Assert.Equal(expected, context.Response.StatusCode);
    }

    // ------------------------------------------------------------ helpers

    private static HttpRequest Multipart(params (string FileName, string Content)[] files) {
        const string boundary = "----test-boundary";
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

    /// <summary>Just enough services for <c>IResult.ExecuteAsync</c> to write a ProblemDetails body.</summary>
    private sealed class ServiceProviderStub : IServiceProvider {
        private readonly IServiceProvider _inner = new ServiceCollection()
            .AddLogging().AddProblemDetails().BuildServiceProvider();
        public object? GetService(Type serviceType) => _inner.GetService(serviceType);
    }

    public void Dispose() => _home.Dispose();
}
