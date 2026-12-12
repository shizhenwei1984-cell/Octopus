using Avalonia.Controls;
using Octopus.App.Explorer.Search;
using Octopus.App.Files;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Xunit;

namespace Octopus.App.Tests.Explorer;

/// <summary>Regression tests for Issues #70 (regex/globs/replace), #108 (permission bits), #109 (incremental backup), #110 (dirty files), #118 (honest counts).</summary>
public sealed class FileSearchReplaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-search-replace-").FullName;
    private readonly FileSearchService _service = new();

    public void Dispose()
    {
        _service.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Issue70_SearchContent_SupportsCaseSensitiveWholeWordRegexAndGlobs()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "App.ts"), "const getUserInfo = 1;\nconst GetUserInfo = 2;\nconst getUserInfoEx = 3;\n", ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "notes.md"), "getUserInfo docs\n", ct);

        // Case-sensitive + whole word + include *.ts
        var matches = new List<ContentMatch>();
        await foreach (var m in _service.SearchContentAsync(
            _root,
            "getUserInfo",
            new ContentSearchOptions(CaseSensitive: true, WholeWord: true, IncludeGlob: "*.ts"),
            cancellationToken: ct))
        {
            matches.Add(m);
        }
        var hit = Assert.Single(matches);
        Assert.EndsWith("App.ts", hit.FilePath);
        Assert.Equal(1, hit.Line);
        Assert.Equal("getUserInfo".Length, hit.MatchLength);

        // Regex search excluding docs/**
        var regexMatches = new List<ContentMatch>();
        await foreach (var m in _service.SearchContentAsync(
            _root,
            @"getUserInfo(Ex)?",
            new ContentSearchOptions(CaseSensitive: true, UseRegex: true, ExcludeGlob: "docs/**"),
            cancellationToken: ct))
        {
            regexMatches.Add(m);
        }
        Assert.Equal(2, regexMatches.Count);
        Assert.All(regexMatches, m => Assert.EndsWith("App.ts", m.FilePath));
    }

    [Fact]
    public async Task Issue70_ReplaceInFiles_ReplacesAcrossFilesSkipsDirtyFilesAndSupportsUndoBackup()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        var fileA = Path.Combine(_root, "src", "A.ts");
        var fileB = Path.Combine(_root, "src", "B.ts");
        var dirtyFile = Path.Combine(_root, "src", "Dirty.ts");
        var backupRoot = Path.Combine(_root, ".backups");

        await File.WriteAllTextAsync(fileA, "getUserInfo();\ngetUserInfo();\n", ct);
        await File.WriteAllTextAsync(fileB, "export const fn = getUserInfo;\n", ct);
        await File.WriteAllTextAsync(dirtyFile, "const x = getUserInfo();\n", ct);

        var summary = await _service.ReplaceInFilesAsync(
            _root,
            "getUserInfo",
            "fetchUserProfile",
            new ContentSearchOptions(CaseSensitive: true, WholeWord: true),
            dirtyFiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { dirtyFile },
            backupRootDirectory: backupRoot,
            cancellationToken: ct);

        Assert.Equal(2, summary.FilesModified);
        Assert.Equal(3, summary.ReplacementsMade);
        Assert.Single(summary.SkippedDirtyFiles, dirtyFile);
        Assert.NotNull(summary.BackupDirectory);

        Assert.Equal("fetchUserProfile();\nfetchUserProfile();\n", await File.ReadAllTextAsync(fileA, ct));
        Assert.Equal("export const fn = fetchUserProfile;\n", await File.ReadAllTextAsync(fileB, ct));
        Assert.Equal("const x = getUserInfo();\n", await File.ReadAllTextAsync(dirtyFile, ct));

        // Undo restores original contents cleanly.
        var restored = await _service.RestoreReplaceBackupAsync(summary.BackupDirectory!, ct);
        Assert.Equal(2, restored);
        Assert.Equal("getUserInfo();\ngetUserInfo();\n", await File.ReadAllTextAsync(fileA, ct));
        Assert.Equal("export const fn = getUserInfo;\n", await File.ReadAllTextAsync(fileB, ct));
    }

    [Fact]
    public async Task Issue70_ViewModel_GroupsCollapsibleHeadersReportsInvalidRegexAndReplacesInFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "sample.cs");
        await File.WriteAllTextAsync(file, "foo();\nbar();\nfoo();\n", ct);

        var vm = new FileSearchViewModel(_service);
        vm.SetRoot(_root);
        vm.ModeKey = "content";
        vm.Query = "foo";
        await vm.SearchNowAsync();

        Assert.Equal(2, vm.MatchCount);
        Assert.Equal(1, vm.MatchedFileCount);
        Assert.Equal(3, vm.Results.Count); // 1 header + 2 match rows
        var header = vm.Results[0];
        Assert.True(header.IsHeader);
        Assert.Equal(2, header.MatchCount);

        // Clicking header collapses/expands its match rows.
        vm.RequestOpen(header);
        Assert.Single(vm.Results);
        Assert.True(vm.Results[0].IsCollapsed);
        vm.RequestOpen(vm.Results[0]);
        Assert.Equal(3, vm.Results.Count);

        // Invalid regex surfaces a clear error message instead of crashing.
        vm.UseRegex = true;
        vm.Query = "[unclosed";
        await vm.SearchNowAsync();
        Assert.True(vm.HasSearchError);

        // Valid replace in single file updates disk and re-searches cleanly.
        vm.UseRegex = false;
        vm.Query = "foo";
        await vm.SearchNowAsync();
        vm.ReplaceText = "baz";
        await vm.ReplaceInFileCommand.ExecuteAsync(vm.Results[0]);
        Assert.Equal("baz();\nbar();\nbaz();\n", await File.ReadAllTextAsync(file, ct));
        Assert.Equal(0, vm.MatchCount);
    }

    [Fact]
    public async Task Issue110_And_Issue118_ReplaceAllPromisesTheRealCountsAndSkipsUnsavedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        // a.ts: 33 occurrences, one per line — the result list caps it at 20 rows.
        var file = Path.Combine(_root, "a.ts");
        await File.WriteAllTextAsync(file, string.Join('\n', Enumerable.Repeat("foo", 33)) + "\n", ct);
        // b.ts: 2 occurrences on one line — the list counts matching lines, not occurrences.
        var second = Path.Combine(_root, "b.ts");
        await File.WriteAllTextAsync(second, "foo foo\n", ct);
        // d.ts: open in an editor with unsaved edits — it must be skipped.
        var dirtyFile = Path.Combine(_root, "d.ts");
        await File.WriteAllTextAsync(dirtyFile, "foo\n", ct);

        var dialogs = new FakeDialogService();
        var vm = new FileSearchViewModel(_service, dialogs: dialogs, tabs: new StubTabRegistry(dirtyFile));
        Assert.NotNull(vm.DirtyFilesProvider);
        Assert.Contains(dirtyFile, vm.DirtyFilesProvider!());
        vm.SetRoot(_root);
        vm.ModeKey = "content";
        vm.Query = "foo";
        await vm.SearchNowAsync();

        Assert.Equal(22, vm.MatchCount); // 20 capped rows in a.ts + 1 line in b.ts + 1 in d.ts
        Assert.True(vm.IsTruncated);

        vm.ReplaceText = "bar";
        await vm.ReplaceAllCommand.ExecuteAsync(null);

        Assert.Equal(1, dialogs.Asked);
        var body = dialogs.LastDescription!;
        // The dialog names the real numbers — 35 occurrences in the 2 files it will touch — not the capped 22.
        Assert.Contains("35", body);
        Assert.Contains("2", body);
        Assert.Contains("1", body); // one file skipped for unsaved edits

        Assert.Equal("foo\n", await File.ReadAllTextAsync(dirtyFile, ct));
        Assert.Equal("bar bar\n", await File.ReadAllTextAsync(second, ct));
        var replaced = await File.ReadAllTextAsync(file, ct);
        Assert.Equal(33, replaced.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l == "bar"));
        Assert.True(vm.HasStatusNotice);
        Assert.Contains("35", vm.StatusNotice);
        Assert.Contains("2", vm.StatusNotice);
    }

    [Fact]
    public async Task Issue110_WithoutATabRegistryTheProviderIsEmptyAndNothingIsSkipped()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "a.ts");
        await File.WriteAllTextAsync(file, "foo\n", ct);

        var vm = new FileSearchViewModel(_service);
        Assert.Null(vm.DirtyFilesProvider);

        var summary = await _service.ReplaceInFilesAsync(
            _root, "foo", "bar", new ContentSearchOptions(),
            targetFiles: [file], dirtyFiles: vm.DirtyFilesProvider?.Invoke(), cancellationToken: ct);
        Assert.Equal(1, summary.FilesModified);
        Assert.Empty(summary.SkippedDirtyFiles);
        Assert.Equal("bar\n", await File.ReadAllTextAsync(file, ct));
    }

    /// <summary>The tab registry the view model asks: only the unsaved-paths query is answered.</summary>
    private sealed class StubTabRegistry(params string[] unsavedPaths) : ITabContentRegistry
    {
        private readonly HashSet<string> _paths = new(unsavedPaths, StringComparer.OrdinalIgnoreCase);
        public IReadOnlySet<string> GetUnsavedFilePaths() => _paths;
        public Control GetOrCreate(Project project, ProjectItem item) => throw new NotSupportedException();
        public Control GetOrCreateDiff(DiffTabRequest request) => throw new NotSupportedException();
        public ITabContent? Find(string itemId) => null;
        public void Detach(string itemId) { }
        public Func<Task>? CaptureForRelease(string itemId) => null;
        public Task WaitForReleaseAsync(string itemId) => Task.CompletedTask;
        public Task ReleaseAsync(string itemId) => Task.CompletedTask;
        public Task ReleaseAllAsync() => Task.CompletedTask;
        public Task<bool> AnyRunningChildAsync() => Task.FromResult(false);
        public Task<bool> AnyUnsavedChangesAsync() => Task.FromResult(false);
    }

    [Fact]
    public async Task RequestOpen_OnContentMatch_ReportsExactOriginalColumnAndLength_IncludingIndentedAndLongLines()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "sample.cs");
        var longPrefix = new string('x', 320);
        await File.WriteAllTextAsync(
            file,
            $"foo();\n    // find the Needle here\n\t\tAnalysisSupplement();\n{longPrefix}NeedleEnd();\n",
            ct);

        var vm = new FileSearchViewModel(_service);
        vm.SetRoot(_root);
        vm.ModeKey = "content";

        // 1. Space-indented line: "    // find the Needle here" -> Needle is at 0-based 16 (1-based 17), length 6.
        vm.Query = "Needle";
        await vm.SearchNowAsync();

        SearchOpenRequest? opened = null;
        vm.OpenMatchRequested += (_, request) => opened = request;

        var indentedMatch = vm.Results.First(row => row.IsMatch && row.Line == 2);
        vm.RequestOpen(indentedMatch);
        Assert.NotNull(opened);
        Assert.Equal(file, opened!.Path);
        Assert.Equal(2, opened.Line);
        Assert.Equal(17, opened.Column);
        Assert.Equal(6, opened.Length);

        // 2. Long line (> 300 chars clipped in preview): NeedleEnd starts at 0-based 320 (1-based 321), length 6.
        opened = null;
        var longLineMatch = vm.Results.First(row => row.IsMatch && row.Line == 4);
        vm.RequestOpen(longLineMatch);
        Assert.NotNull(opened);
        Assert.Equal(4, opened!.Line);
        Assert.Equal(321, opened.Column);
        Assert.Equal(6, opened.Length);

        // 3. Tab-indented line: "\t\tAnalysisSupplement();" -> 0-based 2 (1-based 3), length 18.
        vm.Query = "AnalysisSupplement";
        await vm.SearchNowAsync();
        opened = null;
        var tabMatch = vm.Results.First(row => row.IsMatch && row.Line == 3);
        vm.RequestOpen(tabMatch);
        Assert.NotNull(opened);
        Assert.Equal(3, opened!.Line);
        Assert.Equal(3, opened.Column);
        Assert.Equal(18, opened.Length);
    }

    [Fact]
    public async Task RequestOpen_OnContentMatch_FallsBackToOpenRequested_WhenNoMatchSubscriber()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "fallback.cs");
        await File.WriteAllTextAsync(file, "    var target = 1;\n", ct);

        var vm = new FileSearchViewModel(_service);
        vm.SetRoot(_root);
        vm.ModeKey = "content";
        vm.Query = "target";
        await vm.SearchNowAsync();

        string? openedPath = null;
        vm.OpenRequested += (_, path) => openedPath = path;
        var match = vm.Results.First(row => row.IsMatch);
        vm.RequestOpen(match);

        Assert.Equal(file, openedPath);
    }
}
