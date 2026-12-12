namespace Octopus.FileSystem.Tests;

public sealed class FileSearchServiceTests : IDisposable
{
    private readonly FileSearchService _service = new();

    public void Dispose() => _service.Dispose();

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source) list.Add(item);
        return list;
    }

    [Fact]
    public async Task Names_rank_exact_then_prefix_then_rest()
    {
        using var t = new TempTree();
        t.File("deep/er/xfoo.txt");
        t.File("foobar.txt");
        t.File("foo");
        t.File("a/barfoo");
        var names = (await ToListAsync(_service.SearchNamesAsync(t.Root, "FOO"))).Select(e => e.Name).ToArray();
        Assert.Equal("foo", names[0]);
        Assert.Equal("foobar.txt", names[1]);
        Assert.Equal(["barfoo", "xfoo.txt"], names[2..]);
    }

    [Fact]
    public async Task Names_are_capped_at_500_and_skip_ignored_folders()
    {
        using var t = new TempTree();
        for (var i = 0; i < 600; i++) t.File($"m/item{i}.txt");
        t.File("node_modules/item.js");
        t.File(".git/item");
        t.File("bin/item.dll");
        var results = await ToListAsync(_service.SearchNamesAsync(t.Root, "item"));
        Assert.Equal(500, results.Count);
        Assert.DoesNotContain(results, e => e.FullPath.Contains("node_modules") || e.FullPath.Contains(".git") || e.FullPath.Contains("bin"));
    }

    [Fact]
    public async Task Content_search_finds_lines_case_insensitively()
    {
        using var t = new TempTree();
        t.File("a.txt", "one\nHello World\nthree hello");
        var matches = await ToListAsync(_service.SearchContentAsync(t.Root, "hello"));
        Assert.Equal([2, 3], matches.Select(m => m.Line).ToArray());
        Assert.Equal(0, matches[0].Column);
        Assert.Equal(6, matches[1].Column);
        Assert.Equal("Hello World", matches[0].LineText);
    }

    [Fact]
    public async Task Content_search_skips_binary_large_and_ignored()
    {
        using var t = new TempTree();
        File.WriteAllBytes(Path.Combine(t.Root, "bin.dat"), [0x68, 0x69, 0, 0x68, 0x69]);
        t.File("big.txt", new string('x', 1024 * 1024 + 10) + "needle");
        t.File("node_modules/n.js", "needle");
        t.File("obj/o.txt", "needle");
        t.File("ok.txt", "needle here");
        var matches = await ToListAsync(_service.SearchContentAsync(t.Root, "needle"));
        Assert.Single(matches);
        Assert.EndsWith("ok.txt", matches[0].FilePath);
    }

    [Fact]
    public async Task Content_search_limits_per_file_total_and_line_length()
    {
        using var t = new TempTree();
        t.File("many.txt", string.Join('\n', Enumerable.Repeat("hit", 100)));
        t.File("long.txt", "hit" + new string('y', 500));
        var matches = await ToListAsync(_service.SearchContentAsync(t.Root, "hit"));
        Assert.Equal(20, matches.Count(m => m.FilePath.EndsWith("many.txt")));
        Assert.Equal(300, matches.Single(m => m.FilePath.EndsWith("long.txt")).LineText.Length);

        for (var i = 0; i < 80; i++) t.File($"f/{i}.txt", string.Join('\n', Enumerable.Repeat("hit", 20)));
        matches = await ToListAsync(_service.SearchContentAsync(t.Root, "hit"));
        Assert.Equal(1000, matches.Count);
    }

    [Fact]
    public async Task Replace_keeps_the_files_unix_mode_and_undo_restores_content_and_mode()
    {
        if (OperatingSystem.IsWindows()) return; // the bits are the Unix part of the story
        using var t = new TempTree();
        using var backups = new TempTree();
        var script = t.File("run.sh", "foo bar\n");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        File.SetUnixFileMode(script, mode);

        var summary = await _service.ReplaceInFilesAsync(t.Root, "foo", "baz", new ContentSearchOptions(),
            backupRootDirectory: backups.Root);
        Assert.Equal(1, summary.FilesModified);
        // The temp-file-plus-move write must not drop the execute bit.
        Assert.Equal(mode, File.GetUnixFileMode(script));
        Assert.Equal("baz bar\n", File.ReadAllText(script));

        // Undo restores the bytes AND the bits recorded at backup time — not whatever the file has since.
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var restored = await _service.RestoreReplaceBackupAsync(summary.BackupDirectory!);
        Assert.Equal(1, restored);
        Assert.Equal("foo bar\n", File.ReadAllText(script));
        Assert.Equal(mode, File.GetUnixFileMode(script));
    }

    [Fact]
    public async Task A_replace_failing_mid_run_keeps_a_manifest_so_undo_still_works()
    {
        if (OperatingSystem.IsWindows()) return; // the failure below is a read-only directory
        using var t = new TempTree();
        using var backups = new TempTree();
        var a = t.File("a.txt", "foo\n");
        var b = t.File("b.txt", "foo foo\n");
        var lockedDir = t.Dir("lockeddir");
        var c = Path.Combine(lockedDir, "c.txt");
        File.WriteAllText(c, "foo\n");
        // r-x: the atomic write cannot create its temp file in here.
        File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => _service.ReplaceInFilesAsync(
                t.Root, "foo", "baz", new ContentSearchOptions(), backupRootDirectory: backups.Root));
        }
        finally
        {
            File.SetUnixFileMode(lockedDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        // The walk is breadth-first: a.txt and b.txt were replaced before lockeddir/c.txt failed.
        Assert.Equal("baz\n", File.ReadAllText(a));
        Assert.Equal("baz baz\n", File.ReadAllText(b));

        // The manifest was persisted per file, so everything already replaced can be restored.
        var backupDir = Assert.Single(Directory.GetDirectories(backups.Root));
        var manifest = File.ReadAllLines(Path.Combine(backupDir, "manifest.tsv"));
        Assert.Equal(3, manifest.Length); // a and b were written; c's backup completed before its write failed
        var restored = await _service.RestoreReplaceBackupAsync(backupDir);
        Assert.Equal(3, restored);
        Assert.Equal("foo\n", File.ReadAllText(a));
        Assert.Equal("foo foo\n", File.ReadAllText(b));
        Assert.Equal("foo\n", File.ReadAllText(c));
    }

    [Fact]
    public async Task A_dry_run_counts_every_match_without_writing_anything()
    {
        using var t = new TempTree();
        var file = t.File("many.txt", string.Join('\n', Enumerable.Repeat("hit", 33)) + "\n");
        var dirty = t.File("dirty.txt", "hit\n");
        var summary = await _service.ReplaceInFilesAsync(t.Root, "hit", "x", new ContentSearchOptions(),
            dirtyFiles: new HashSet<string> { dirty }, dryRun: true);
        Assert.Equal(1, summary.FilesModified);
        Assert.Equal(33, summary.ReplacementsMade); // more than the 20 rows a content search would show
        Assert.Single(summary.SkippedDirtyFiles, dirty);
        Assert.Null(summary.BackupDirectory);
        Assert.Equal(33, File.ReadAllText(file).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.Equal("hit\n", File.ReadAllText(dirty));
    }

    [Fact]
    public async Task Search_can_be_cancelled()
    {
        using var t = new TempTree();
        for (var i = 0; i < 50; i++) t.File($"d{i}/f.txt", "needle");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _service.SearchContentAsync(t.Root, "needle", cts.Token)) { }
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in _service.SearchNamesAsync(t.Root, "f", cts.Token)) { }
        });
    }

    [Fact]
    public async Task Indexed_search_keeps_globs_order_limits_and_exact_match_details()
    {
        using var tree = new TempTree();
        var cancellationToken = TestContext.Current.CancellationToken;
        for (var i = 0; i < 256; i++)
        {
            tree.File($"src/d{i % 8}/file{i}.cs", "\uFEFF// Café HEADER\r\nheader\n\tHeader\rHEADER\n");
        }
        tree.File("ignored.txt", "header");
        tree.File("src/bin/hidden.cs", "header");
        tree.File("src/binary.cs", "\0header");
        var options = new ContentSearchOptions(IncludeGlob: "*.cs");
        var cold = await SearchAsync(tree.Root, "header", options, cancellationToken);
        await WaitForIndexAsync(tree.Root, cancellationToken);
        var warm = await SearchAsync(tree.Root, "header", options, cancellationToken);
        Assert.True(cold.Truncated);
        Assert.Equal(FileSearchService.MaxMatchesTotal, cold.Matches.Count);
        Assert.Equal(cold.Matches, warm.Matches);
        Assert.Equal(cold.Truncated, warm.Truncated);

        var exact = await SearchAsync(tree.Root, "HEADER", options with { CaseSensitive = true }, cancellationToken);
        Assert.Equal(512, exact.Matches.Count);
        Assert.All(exact.Matches, match => Assert.Contains("HEADER", match.LineText, StringComparison.Ordinal));
        Assert.False(_service.HasIndexedContentSearch(tree.Root, "café", options));
        Assert.False(_service.HasIndexedContentSearch(tree.Root, "header", options with { UseRegex = true }));
    }

    [Fact]
    public async Task Indexed_search_observes_edits_replacements_renames_and_deletions()
    {
        using var tree = new TempTree();
        var cancellationToken = TestContext.Current.CancellationToken;
        for (var i = 0; i < 256; i++) tree.File($"file{i}.cs", "other text");
        var path = tree.File("target.cs", "before");
        var renamed = Path.Combine(tree.Root, "renamed.cs");
        await SearchAsync(tree.Root, "before", new ContentSearchOptions(), cancellationToken);
        await WaitForIndexAsync(tree.Root, cancellationToken);

        await File.WriteAllTextAsync(path, "edited", cancellationToken);
        await WaitForPathsAsync("edited", [path]);
        await WaitForPathsAsync("before", []);

        var result = await _service.ReplaceInFilesAsync(tree.Root, "edited", "replaced", new ContentSearchOptions(),
            targetFiles: [path], cancellationToken: cancellationToken);
        Assert.Equal(1, result.FilesModified);
        Assert.Equal(path, Assert.Single((await SearchAsync(tree.Root, "replaced", new ContentSearchOptions(), cancellationToken)).Matches).FilePath);
        await WaitForIndexAsync(tree.Root, cancellationToken);

        File.Move(path, renamed);
        await WaitForPathsAsync("replaced", [renamed]);
        File.Delete(renamed);
        await WaitForPathsAsync("replaced", []);
        await WaitForIndexAsync(tree.Root, cancellationToken);
        var created = tree.File("created.cs", "added content");
        await WaitForPathsAsync("added content", [created]);

        async Task WaitForPathsAsync(string query, string[] expected)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (!(await SearchAsync(tree.Root, query, new ContentSearchOptions(), timeout.Token)).Matches
                .Select(match => match.FilePath).SequenceEqual(expected))
            {
                await Task.Delay(20, timeout.Token);
            }
        }
    }

    private async Task WaitForIndexAsync(string root, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!_service.HasIndexedContentSearch(root, "needle", new ContentSearchOptions()))
        {
            await Task.Delay(100, timeout.Token);
            await SearchAsync(root, "needle", new ContentSearchOptions(), timeout.Token);
        }
    }

    private async Task<(List<ContentMatch> Matches, bool Truncated)> SearchAsync(
        string root, string query, ContentSearchOptions options, CancellationToken cancellationToken)
    {
        var truncated = false;
        var matches = await ToListAsync(_service.SearchContentAsync(root, query, options, value => truncated = value, cancellationToken));
        return (matches, truncated);
    }
}
