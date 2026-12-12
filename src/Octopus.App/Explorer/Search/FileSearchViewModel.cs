using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Explorer.Files;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.FileSystem;
using Octopus.Platform;

namespace Octopus.App.Explorer.Search;

/// <summary>The search box above the tree: by file name or by file content, with regex/glob/case/whole-word filters and cross-file replace.</summary>
public sealed partial class FileSearchViewModel(
    IFileSearchService service,
    IDialogService? dialogs = null,
    IAppPaths? appPaths = null,
    ITabContentRegistry? tabs = null) : ObservableObject
{
    public static readonly TimeSpan DebounceDelay = TimeSpan.FromMilliseconds(250);

    private CancellationTokenSource? _cancel;
    private string? _root;
    private readonly List<ContentMatch> _allMatches = [];
    private readonly HashSet<string> _collapsedFiles = new(StringComparer.OrdinalIgnoreCase);

    private readonly BatchObservableCollection<SearchRowViewModel> _results = [];
    public ObservableCollection<SearchRowViewModel> Results => _results;

    [ObservableProperty] public partial string Query { get; set; } = "";

    /// <summary><c>name</c> or <c>content</c>: the value of the segmented control.</summary>
    [ObservableProperty] public partial string ModeKey { get; set; } = "name";

    [ObservableProperty] public partial bool IsSearching { get; private set; }
    [ObservableProperty] public partial bool CaseSensitive { get; set; }
    [ObservableProperty] public partial bool WholeWord { get; set; }
    [ObservableProperty] public partial bool UseRegex { get; set; }
    [ObservableProperty] public partial bool ShowFilters { get; set; }
    [ObservableProperty] public partial string IncludeGlob { get; set; } = "";
    [ObservableProperty] public partial string ExcludeGlob { get; set; } = "";
    [ObservableProperty] public partial bool ShowReplace { get; set; }
    [ObservableProperty] public partial string ReplaceText { get; set; } = "";
    [ObservableProperty] public partial bool IsReplacing { get; private set; }
    [ObservableProperty] public partial bool IsTruncated { get; private set; }
    [ObservableProperty] public partial string? SearchError { get; private set; }
    [ObservableProperty] public partial string? StatusNotice { get; private set; }
    [ObservableProperty] public partial string? LastBackupDirectory { get; private set; }
    [ObservableProperty] public partial int MatchCount { get; private set; }
    [ObservableProperty] public partial int MatchedFileCount { get; private set; }

    /// <summary>Raised with the absolute path of a file to open.</summary>
    public event EventHandler<string>? OpenRequested;

    /// <summary>Raised for a content match: open the file and place the caret on the match, optionally selecting it.</summary>
    public event EventHandler<SearchOpenRequest>? OpenMatchRequested;

    /// <summary>Provider of dirty (unsaved) file paths currently open in editors, so Replace skips them safely.</summary>
    public Func<IReadOnlySet<string>>? DirtyFilesProvider { get; set; } = tabs is null ? null : tabs.GetUnsavedFilePaths;

    public SearchMode Mode => ModeKey == "content" ? SearchMode.Content : SearchMode.Name;
    public bool IsContentMode => Mode == SearchMode.Content;

    /// <summary>There is something typed: the results replace the tree.</summary>
    public bool IsActive => Query.Trim().Length > 0;

    public bool HasNoMatches => IsActive && !IsSearching && SearchError is null && Results.Count == 0;
    public bool HasSearchError => !string.IsNullOrWhiteSpace(SearchError);
    public bool HasStatusNotice => !string.IsNullOrWhiteSpace(StatusNotice);
    public bool CanUndoReplace => !string.IsNullOrWhiteSpace(LastBackupDirectory) && !IsReplacing;
    public bool CanReplaceAll => IsContentMode && HasRoot && IsActive && !IsSearching && !IsReplacing && MatchCount > 0 && SearchError is null;
    public bool HasSummary => IsContentMode && IsActive && !IsSearching && MatchCount > 0;

    public string SummaryText => PluginText.Get(
        $"{MatchedFileCount} 个文件中共 {MatchCount} 处匹配",
        $"{MatchCount} matches in {MatchedFileCount} files");

    public string TruncatedNotice => PluginText.Get(
        "结果已达上限，请缩小搜索范围或使用过滤条件。",
        "Results reached the limit; narrow your query or add glob filters.");

    public string CaseSensitiveTooltip => PluginText.Get("区分大小写 (Aa)", "Match case (Aa)");
    public string WholeWordTooltip => PluginText.Get("全词匹配", "Match whole word");
    public string UseRegexTooltip => PluginText.Get("正则表达式 (.*)", "Use regular expression (.*)");
    public string FiltersTooltip => PluginText.Get("文件包含/排除过滤 (glob)", "Include / exclude file globs");
    public string ReplaceToggleTooltip => PluginText.Get("跨文件替换", "Replace in files");
    public string IncludeGlobPlaceholder => PluginText.Get("包含文件，例如 *.cs, src/**", "Files to include, e.g. *.cs, src/**");
    public string ExcludeGlobPlaceholder => PluginText.Get("排除文件，例如 **/*.min.js, docs/**", "Files to exclude, e.g. **/*.min.js, docs/**");
    public string ReplacePlaceholder => PluginText.Get("替换为…", "Replace with…");
    public string ReplaceAllLabel => PluginText.Get("全部替换", "Replace All");
    public string ReplaceFileTooltip => PluginText.Get("替换此文件中的所有匹配", "Replace all matches in this file");
    public string UndoReplaceLabel => PluginText.Get("撤销上次替换", "Undo replace");

    public string Placeholder => AppLangResources.Get(Mode == SearchMode.Name
        ? AppLangResourceKind.ExplorerSearchNamePlaceholder
        : AppLangResourceKind.ExplorerSearchContentPlaceholder);

    public ContentSearchOptions CurrentOptions => new(
        CaseSensitive: CaseSensitive,
        WholeWord: WholeWord,
        UseRegex: UseRegex,
        IncludeGlob: string.IsNullOrWhiteSpace(IncludeGlob) ? null : IncludeGlob.Trim(),
        ExcludeGlob: string.IsNullOrWhiteSpace(ExcludeGlob) ? null : ExcludeGlob.Trim());

    partial void OnQueryChanged(string value)
    {
        OnPropertyChanged(nameof(IsActive));
        OnPropertyChanged(nameof(CanReplaceAll));
        OnPropertyChanged(nameof(HasSummary));
        _ = SearchAfterDelayAsync(allowIndexedSearch: true);
    }

    partial void OnModeKeyChanged(string value)
    {
        OnPropertyChanged(nameof(Mode));
        OnPropertyChanged(nameof(IsContentMode));
        OnPropertyChanged(nameof(Placeholder));
        OnPropertyChanged(nameof(CanReplaceAll));
        OnPropertyChanged(nameof(HasSummary));
        if (IsActive) _ = SearchNowAsync();
    }

    partial void OnCaseSensitiveChanged(bool value) { if (IsContentMode && IsActive) _ = SearchNowAsync(); }
    partial void OnWholeWordChanged(bool value) { if (IsContentMode && IsActive) _ = SearchNowAsync(); }
    partial void OnUseRegexChanged(bool value) { if (IsContentMode && IsActive) _ = SearchNowAsync(); }
    partial void OnIncludeGlobChanged(string value) { if (IsContentMode && IsActive) _ = SearchAfterDelayAsync(); }
    partial void OnExcludeGlobChanged(string value) { if (IsContentMode && IsActive) _ = SearchAfterDelayAsync(); }
    partial void OnIsSearchingChanged(bool value) { OnPropertyChanged(nameof(HasNoMatches)); OnPropertyChanged(nameof(CanReplaceAll)); OnPropertyChanged(nameof(HasSummary)); }
    partial void OnIsReplacingChanged(bool value) { OnPropertyChanged(nameof(CanReplaceAll)); OnPropertyChanged(nameof(CanUndoReplace)); }
    partial void OnSearchErrorChanged(string? value) { OnPropertyChanged(nameof(HasSearchError)); OnPropertyChanged(nameof(HasNoMatches)); OnPropertyChanged(nameof(CanReplaceAll)); }
    partial void OnStatusNoticeChanged(string? value) => OnPropertyChanged(nameof(HasStatusNotice));
    partial void OnLastBackupDirectoryChanged(string? value) => OnPropertyChanged(nameof(CanUndoReplace));
    partial void OnMatchCountChanged(int value) { OnPropertyChanged(nameof(SummaryText)); OnPropertyChanged(nameof(HasSummary)); OnPropertyChanged(nameof(CanReplaceAll)); }
    partial void OnMatchedFileCountChanged(int value) => OnPropertyChanged(nameof(SummaryText));

    [RelayCommand] private void ToggleCaseSensitive() => CaseSensitive = !CaseSensitive;
    [RelayCommand] private void ToggleWholeWord() => WholeWord = !WholeWord;
    [RelayCommand] private void ToggleUseRegex() => UseRegex = !UseRegex;
    [RelayCommand] private void ToggleFilters() => ShowFilters = !ShowFilters;
    [RelayCommand] private void ToggleReplace() => ShowReplace = !ShowReplace;

    /// <summary>The folder to search; clears the box and the results. Null (a folder on an SSH host): nothing is searched.</summary>
    public void SetRoot(string? root)
    {
        CancelCurrent();
        _root = root;
        _allMatches.Clear();
        _collapsedFiles.Clear();
        Results.Clear();
        IsSearching = false;
        IsTruncated = false;
        SearchError = null;
        StatusNotice = null;
        LastBackupDirectory = null;
        MatchCount = 0;
        MatchedFileCount = 0;
        Query = "";
        OnPropertyChanged(nameof(HasNoMatches));
        OnPropertyChanged(nameof(HasRoot));
        OnPropertyChanged(nameof(CanReplaceAll));
    }

    /// <summary>There is a folder to search on this computer.</summary>
    public bool HasRoot => _root is not null;

    private void CancelCurrent()
    {
        if (_cancel is not { } old) return;
        _cancel = null;
        old.Cancel();
        old.Dispose();
    }

    private async Task SearchAfterDelayAsync(bool allowIndexedSearch = false)
    {
        CancelCurrent();
        if (!IsActive)
        {
            ClearResultsState();
            return;
        }
        var cts = _cancel = new CancellationTokenSource();
        if (!allowIndexedSearch || Mode != SearchMode.Content || _root is not { } root
            || !service.HasIndexedContentSearch(root, Query.Trim(), CurrentOptions))
        {
            try
            {
                await Task.Delay(DebounceDelay, cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        if (ReferenceEquals(_cancel, cts)) await RunAsync(cts);
    }

    /// <summary>Searches now (without the typing delay); a search that is still running is cancelled.</summary>
    public Task SearchNowAsync()
    {
        CancelCurrent();
        if (!IsActive)
        {
            ClearResultsState();
            return Task.CompletedTask;
        }
        return RunAsync(_cancel = new CancellationTokenSource());
    }

    private void ClearResultsState()
    {
        _allMatches.Clear();
        _collapsedFiles.Clear();
        Results.Clear();
        IsSearching = false;
        IsTruncated = false;
        SearchError = null;
        MatchCount = 0;
        MatchedFileCount = 0;
        OnPropertyChanged(nameof(HasNoMatches));
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        var cancellationToken = cts.Token;
        var root = _root;
        var query = Query.Trim();
        var mode = Mode;
        _allMatches.Clear();
        _collapsedFiles.Clear();
        Results.Clear();
        IsTruncated = false;
        SearchError = null;
        MatchCount = 0;
        MatchedFileCount = 0;
        OnPropertyChanged(nameof(HasNoMatches));
        if (root is null || query.Length == 0)
        {
            IsSearching = false;
            return;
        }
        IsSearching = true;
        try
        {
            const int flushBatchSize = 64;
            var batch = new List<SearchRowViewModel>(flushBatchSize);
            if (mode == SearchMode.Name)
            {
                var nameCount = 0;
                await foreach (var entry in service.SearchNamesAsync(root, query, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    nameCount++;
                    batch.Add(SearchRowViewModel.ForName(entry.FullPath, entry.Name, RelativeDirectory(root, entry.FullPath), entry.IsDirectory));
                    if (batch.Count >= flushBatchSize)
                    {
                        _results.AddRange(batch);
                        batch.Clear();
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (batch.Count > 0)
                {
                    _results.AddRange(batch);
                    batch.Clear();
                }
                if (nameCount >= FileSearchService.MaxNameResults)
                {
                    IsTruncated = true;
                }
            }
            else
            {
                var options = CurrentOptions;
                var truncated = false;
                var fileCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var headerByFile = new Dictionary<string, SearchRowViewModel>(StringComparer.OrdinalIgnoreCase);

                await foreach (var match in service.SearchContentAsync(root, query, options, t => truncated |= t, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    _allMatches.Add(match);
                    if (!headerByFile.TryGetValue(match.FilePath, out var header))
                    {
                        header = SearchRowViewModel.ForHeader(match.FilePath, Path.GetFileName(match.FilePath), RelativeDirectory(root, match.FilePath));
                        headerByFile[match.FilePath] = header;
                        fileCounts[match.FilePath] = 0;
                        batch.Add(header);
                    }
                    fileCounts[match.FilePath] = fileCounts[match.FilePath] + 1;
                    header.MatchCount = fileCounts[match.FilePath];
                    var matchLen = match.MatchLength > 0 ? match.MatchLength : query.Length;
                    batch.Add(SearchRowViewModel.ForMatch(match.FilePath, match.Line, match.Column, match.LineText, matchLen));
                    if (batch.Count >= flushBatchSize)
                    {
                        _results.AddRange(batch);
                        batch.Clear();
                    }
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (batch.Count > 0)
                {
                    _results.AddRange(batch);
                    batch.Clear();
                }

                IsTruncated = truncated;
                MatchCount = _allMatches.Count;
                MatchedFileCount = headerByFile.Count;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (ArgumentException ex)
        {
            if (cancellationToken.IsCancellationRequested) return;
            SearchError = PluginText.Get($"正则表达式无效：{ex.Message}", $"Invalid regex: {ex.Message}");
        }
        if (ReferenceEquals(_cancel, cts)) IsSearching = false;
        OnPropertyChanged(nameof(HasNoMatches));
    }

    private void RebuildContentRows()
    {
        if (_root is not { } root) return;
        var rows = new List<SearchRowViewModel>(_allMatches.Count + 16);
        var queryLen = Query.Trim().Length;
        foreach (var group in _allMatches.GroupBy(m => m.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            var collapsed = _collapsedFiles.Contains(group.Key);
            var list = group.ToList();
            rows.Add(SearchRowViewModel.ForHeader(group.Key, Path.GetFileName(group.Key), RelativeDirectory(root, group.Key), list.Count, collapsed));
            if (collapsed) continue;
            foreach (var match in list)
            {
                var matchLen = match.MatchLength > 0 ? match.MatchLength : queryLen;
                rows.Add(SearchRowViewModel.ForMatch(match.FilePath, match.Line, match.Column, match.LineText, matchLen));
            }
        }
        _results.ReplaceAll(rows);
    }

    [RelayCommand]
    private async Task ReplaceAllAsync()
    {
        if (!CanReplaceAll || _root is not { } root) return;
        var query = Query.Trim();
        var files = _allMatches.Select(m => m.FilePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (files.Count == 0) return;

        var dirtyFiles = DirtyFilesProvider?.Invoke();
        if (dialogs is not null)
        {
            // The dialog must promise exactly what replace will do: the result list caps matches per file and in
            // total, so the numbers on screen are not the whole story. Count the real matches first (nothing is
            // written), then tell the truth.
            FileReplaceSummary preview;
            IsReplacing = true;
            try
            {
                preview = await service.ReplaceInFilesAsync(
                    root,
                    query,
                    ReplaceText ?? "",
                    CurrentOptions,
                    files,
                    dirtyFiles,
                    dryRun: true);
            }
            catch (Exception ex)
            {
                StatusNotice = PluginText.Get($"统计替换范围失败：{ex.Message}", $"Could not count the replacements: {ex.Message}");
                return;
            }
            finally
            {
                IsReplacing = false;
            }

            if (preview.FilesModified == 0)
            {
                StatusNotice = preview.SkippedDirtyFiles.Count > 0
                    ? PluginText.Get(
                        $"所有匹配都在 {preview.SkippedDirtyFiles.Count} 个有未保存改动的文件中，未替换任何内容。",
                        $"Every match is in {preview.SkippedDirtyFiles.Count} files with unsaved edits; nothing was replaced.")
                    : PluginText.Get(
                        "没有可替换的匹配（文件可能已变化，请重新搜索）。",
                        "No replaceable matches (the files may have changed; search again).");
                return;
            }

            var scopeNote = IsTruncated
                ? PluginText.Get("搜索结果已达上限，仅替换下方列出的文件。", "Search results reached the limit; only the listed files are affected. ")
                : "";
            var body = preview.SkippedDirtyFiles.Count > 0
                ? PluginText.Get(
                    $"将在 {preview.FilesModified} 个文件中共替换 {preview.ReplacementsMade} 处匹配（{preview.SkippedDirtyFiles.Count} 个有未保存改动的文件将被跳过）。{scopeNote}系统会自动备份改前内容，支持一键撤销。",
                    $"Replace {preview.ReplacementsMade} matches across {preview.FilesModified} files ({preview.SkippedDirtyFiles.Count} files with unsaved edits will be skipped). {scopeNote}Originals are backed up for undo.")
                : PluginText.Get(
                    $"将在 {preview.FilesModified} 个文件中共替换 {preview.ReplacementsMade} 处匹配为 \"{ReplaceText}\"。{scopeNote}系统会自动备份改前内容，支持一键撤销。",
                    $"Replace {preview.ReplacementsMade} matches across {preview.FilesModified} files with \"{ReplaceText}\". {scopeNote}Originals are backed up for undo.");
            var confirmed = await dialogs.ConfirmAsync(
                PluginText.Get("确认跨文件替换", "Confirm Replace All"),
                body,
                PluginText.Get("全部替换", "Replace All"),
                isDanger: false);
            if (!confirmed) return;

            // The set may have changed while the dialog was open: ask again just before writing.
            dirtyFiles = DirtyFilesProvider?.Invoke();
        }

        await ExecuteReplaceAsync(root, query, files, dirtyFiles);
    }

    [RelayCommand]
    private async Task ReplaceInFileAsync(SearchRowViewModel? row)
    {
        if (row is null || !IsContentMode || _root is not { } root || string.IsNullOrWhiteSpace(row.Path)) return;
        var query = Query.Trim();
        if (query.Length == 0) return;
        await ExecuteReplaceAsync(root, query, [row.Path], DirtyFilesProvider?.Invoke());
    }

    private async Task ExecuteReplaceAsync(string root, string query, IReadOnlyCollection<string> targetFiles, IReadOnlySet<string>? dirtyFiles)
    {
        IsReplacing = true;
        StatusNotice = null;
        try
        {
            var backupRoot = appPaths is not null
                ? Path.Combine(appPaths.CacheDirectory, "search-replace-backups")
                : null;
            var summary = await service.ReplaceInFilesAsync(
                root,
                query,
                ReplaceText ?? "",
                CurrentOptions,
                targetFiles,
                dirtyFiles,
                backupRoot);
            if (!string.IsNullOrWhiteSpace(summary.BackupDirectory))
            {
                LastBackupDirectory = summary.BackupDirectory;
            }
            StatusNotice = summary.SkippedDirtyFiles.Count > 0
                ? PluginText.Get(
                    $"已替换 {summary.FilesModified} 个文件中的 {summary.ReplacementsMade} 处匹配（跳过 {summary.SkippedDirtyFiles.Count} 个未保存文件）。",
                    $"Replaced {summary.ReplacementsMade} matches in {summary.FilesModified} files (skipped {summary.SkippedDirtyFiles.Count} unsaved files).")
                : PluginText.Get(
                    $"已替换 {summary.FilesModified} 个文件中的 {summary.ReplacementsMade} 处匹配。",
                    $"Replaced {summary.ReplacementsMade} matches in {summary.FilesModified} files.");
        }
        catch (Exception ex)
        {
            StatusNotice = PluginText.Get($"替换失败：{ex.Message}", $"Replace failed: {ex.Message}");
        }
        finally
        {
            IsReplacing = false;
        }
        await SearchNowAsync();
    }

    [RelayCommand]
    private async Task UndoLastReplaceAsync()
    {
        if (string.IsNullOrWhiteSpace(LastBackupDirectory) || IsReplacing) return;
        IsReplacing = true;
        try
        {
            var restored = await service.RestoreReplaceBackupAsync(LastBackupDirectory);
            LastBackupDirectory = null;
            StatusNotice = PluginText.Get(
                $"已撤销替换并恢复 {restored} 个文件。",
                $"Undid replace and restored {restored} files.");
        }
        catch (Exception ex)
        {
            StatusNotice = PluginText.Get($"撤销失败：{ex.Message}", $"Undo failed: {ex.Message}");
        }
        finally
        {
            IsReplacing = false;
        }
        if (IsActive) await SearchNowAsync();
    }

    /// <summary>Click or Enter on a result: file headers collapse/expand, files and matching lines open, folders do not.</summary>
    public void RequestOpen(SearchRowViewModel? row)
    {
        if (row is null || row.IsDirectory) return;
        if (row.IsHeader)
        {
            if (!_collapsedFiles.Add(row.Path))
            {
                _collapsedFiles.Remove(row.Path);
            }
            RebuildContentRows();
            return;
        }
        if (row.IsMatch)
        {
            if (OpenMatchRequested is { } matchHandler)
            {
                matchHandler.Invoke(this, new SearchOpenRequest(
                    row.Path,
                    row.Line,
                    row.Column >= 1 ? row.Column : null,
                    row.MatchLength > 0 ? row.MatchLength : null));
            }
            else
            {
                OpenRequested?.Invoke(this, row.Path);
            }
            return;
        }
        OpenRequested?.Invoke(this, row.Path);
    }

    private static string RelativeDirectory(string root, string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is null) return "";
        var relative = RealPath.Relative(root, directory);
        return relative is null or "." ? "" : relative;
    }
}

/// <summary>A content-search hit to open at a 1-based line/column (and optionally select a length of text).</summary>
public sealed record SearchOpenRequest(string Path, int Line, int? Column = null, int? Length = null);
