using System.Collections.ObjectModel;
using System.Security.Cryptography;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Files.Code;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Storage;

namespace Octopus.App.Files;

public sealed record ConflictHunkRowViewModel(int Index, string Header, string OursPreview, string TheirsPreview);

/// <summary>
/// A diff of one changed file (staged, unstaged, or a commit), rendered with Arc's Monaco <c>DiffEditor</c> when both
/// full sides are available (with live editing and saving for local unstaged working-tree diffs), falling back to the
/// unified <c>CodeView</c> for truncated or remote-only diffs. Watches the file and <c>.git</c> for live updates.
/// </summary>
public sealed partial class DiffTabViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    private readonly IGitService _git;
    private readonly IFileTreeService _files;
    private readonly ISettingsStore _settings;
    private DiffTabRequest _request;
    private readonly UiContext _ui = new();
    private readonly List<IDisposable> _watches = [];
    private CodeFileText _worktreeDocument = CodeFileText.Empty;
    private byte[]? _diskHash;
    private long _diskLength = -1;
    private string? _modifiedBaseline;
    private bool _editorLoading;
    private int _version;
    private bool _disposed;
    private bool _isHostVisible = true;
    private bool _dirtyWhileHidden;
    private bool _watching;
    private int _watchGeneration;
    private bool _hasLoaded;
    private GitFileDiff? _pendingFallbackDiff;
    private bool _fallbackMaterialized = true;
    private string _codeText = "";
    private IReadOnlyList<CodeLineMark> _marks = [];
    private IReadOnlyList<DiffRowViewModel> _rows = [];

    public DiffTabViewModel(
        DiffTabRequest request,
        IGitService git,
        IFileTreeService files,
        ISettingsStore settings,
        Services.Forge.IPullRequestReviewSessionStore? prReviewStore = null,
        Services.Forge.IPullRequestProvider? prProvider = null,
        Services.IDialogService? dialogs = null)
    {
        _request = request;
        _git = git;
        _files = files;
        _settings = settings;
        _lastDiffEditor = settings.Current.Experiments.DiffEditor;
        _lastCodeEditor = settings.Current.Experiments.CodeEditor;
        _prReviewStore = prReviewStore;
        _prProvider = prProvider;
        _dialogs = dialogs;
        _settings.Changed += OnSettingsChanged;
        var name = System.IO.Path.GetFileName(request.Path);
        Title = request.BaseRef is { } baseRef && request.HeadRef is { } headRef
            ? $"{name} ({baseRef} → {headRef})"
            : request.Commit is { } commit
                ? AppLangResources.Format(AppLangResourceKind.DiffTitleCommit, name, commit[..Math.Min(7, commit.Length)])
                : AppLangResources.Format(request.Staged ? AppLangResourceKind.DiffTitleStaged : AppLangResourceKind.DiffTitleChanges, name);
        MonoFontFamily = string.IsNullOrWhiteSpace(settings.Current.Terminal.FontFamily) ? null : settings.Current.Terminal.FontFamily;
        FontSize = settings.Current.Terminal.FontSize is > 6 and < 60 ? settings.Current.Terminal.FontSize : 13;
        var shown = request.Path.Replace('\\', '/');
        var cut = shown.LastIndexOf('/');
        FolderText = cut < 0 ? "" : shown[..(cut + 1)];
        FileLabel = cut < 0 ? shown : shown[(cut + 1)..];
        Language = FileLanguages.For(name);
        EditorLanguageId = FileLanguages.ForCodeEditor(name);

        // What a commit or ref-to-ref diff changed never changes: nothing to watch.
        StartWatches();
        InitPrReview();
        _ = RefreshAsync();
    }

    public DiffTabRequest Request => _request;
    public string Title { get; }

    /// <summary>Updates fallback diff snapshots or repository metadata when re-opening an existing diff tab.</summary>
    public void UpdateRequest(DiffTabRequest request)
    {
        if (request.FallbackOriginalText is not null || request.FallbackModifiedText is not null)
        {
            _request = _request with
            {
                RepositoryRoot = string.IsNullOrWhiteSpace(request.RepositoryRoot) ? _request.RepositoryRoot : request.RepositoryRoot,
                Path = string.IsNullOrWhiteSpace(request.Path) ? _request.Path : request.Path,
                FallbackOriginalText = request.FallbackOriginalText ?? _request.FallbackOriginalText,
                FallbackModifiedText = request.FallbackModifiedText ?? _request.FallbackModifiedText,
            };
        }
    }

    /// <summary>The terminal's font; null is the theme's monospace stack.</summary>
    public string? MonoFontFamily { get; }

    /// <summary>The folder part of the path (relative to the repository) and the file name, as the bar shows them.</summary>
    public string FolderText { get; }
    public string FileLabel { get; }

    public string Language { get; }
    public string EditorLanguageId { get; }
    public double FontSize { get; }

    /// <summary>Reads the live right-hand modified text from <c>DiffEditor</c> (set by the view).</summary>
    public Func<string>? ReadModifiedEditor { get; set; }

    /// <summary>Long lines wrap instead of scrolling sideways (unified fallback view).</summary>
    [ObservableProperty] public partial bool WrapLines { get; set; }

    /// <summary>Side-by-side diff (true) vs inline diff (false) in <c>DiffEditor</c>.</summary>
    [ObservableProperty] public partial bool RenderSideBySide { get; set; } = true;

    /// <summary>Collapse long runs of unchanged lines in <c>DiffEditor</c>.</summary>
    [ObservableProperty] public partial bool HideUnchangedRegions { get; set; } = true;

    /// <summary>Full original and modified texts for <c>DiffEditor</c>.</summary>
    [ObservableProperty] public partial string OriginalText { get; private set; } = "";
    [ObservableProperty] public partial string ModifiedText { get; private set; } = "";
    [ObservableProperty] public partial int DiffLoadId { get; private set; }
    [ObservableProperty] public partial bool UseDiffEditor { get; private set; }

    /// <summary>True when the right-hand modified pane can be edited and saved back to the working tree.</summary>
    [ObservableProperty] public partial bool IsEditing { get; private set; }
    [ObservableProperty] public partial bool IsDirty { get; private set; }

    /// <summary>The lines' text (one per row, each ended by a newline) and what the unified fallback view needs.</summary>
    public string CodeText
    {
        get { EnsureFallbackMaterialized(); return _codeText; }
    }
    public IReadOnlyList<CodeLineMark> Marks
    {
        get { EnsureFallbackMaterialized(); return _marks; }
    }
    public IReadOnlyList<DiffRowViewModel> Rows
    {
        get { EnsureFallbackMaterialized(); return _rows; }
    }

    /// <summary>Said instead of the lines: binary, too large, no changes, unreadable. Null while lines show.</summary>
    [ObservableProperty] public partial string? Notice { get; private set; }
    /// <summary>Said above the lines when only the first part of a long diff shows.</summary>
    [ObservableProperty] public partial string? TruncatedNotice { get; private set; }
    [ObservableProperty] public partial string? SaveError { get; private set; }
    [ObservableProperty] public partial int Added { get; private set; }
    [ObservableProperty] public partial int Removed { get; private set; }

    // Three-way merge / conflict resolution state (Issue #74)
    [ObservableProperty] public partial bool IsConflictMode { get; private set; }
    [ObservableProperty] public partial string ConflictOursText { get; private set; } = "";
    [ObservableProperty] public partial string ConflictTheirsText { get; private set; } = "";
    [ObservableProperty] public partial string ConflictBaseText { get; private set; } = "";
    [ObservableProperty] public partial bool ComparingWithTheirs { get; private set; }
    [ObservableProperty] public partial string ConflictStatusText { get; private set; } = "";
    public ObservableCollection<ConflictHunkRowViewModel> ConflictHunks { get; } = [];
    public bool HasConflictHunks => ConflictHunks.Count > 0;
    public bool ComparingWithOurs => !ComparingWithTheirs;
    public string CompareOursLabel => PluginText.Get("左侧对比：我方 (Ours)", "Left: Ours");
    public string CompareTheirsLabel => PluginText.Get("左侧对比：对方 (Theirs)", "Left: Theirs");
    public string AcceptAllOursLabel => PluginText.Get("全部采用我方", "Accept all Ours");
    public string AcceptAllTheirsLabel => PluginText.Get("全部采用对方", "Accept all Theirs");
    public string SaveResolveLabel => PluginText.Get("保存并标记已解决", "Save & Mark Resolved");
    public string HunkOursLabel => PluginText.Get("我方", "Ours");
    public string HunkTheirsLabel => PluginText.Get("对方", "Theirs");
    public string HunkBothLabel => PluginText.Get("双方", "Both");

    public bool HasChangeCounts => Added > 0 || Removed > 0;
    public string AddedText => "+" + Added;
    public string RemovedText => "−" + Removed;
    public bool HasTruncatedNotice => TruncatedNotice is not null;
    public bool HasSaveError => SaveError is not null;
    public bool HasNotice => Notice is not null;
    public bool HasRows => Notice is null;
    public bool ShowDiffEditor => HasRows && UseDiffEditor;
    public bool ShowUnifiedFallback => _hasLoaded && HasRows && !UseDiffEditor;
    public bool IsDiffReadOnly => !IsEditing;
    public bool HasUnsavedChanges => IsDirty && IsEditing;
    public bool CanSave => IsEditing;
    public bool ShowUnsaved => IsDirty && IsEditing;
    public bool ShowSave => IsEditing && ShowDiffEditor;

    [RelayCommand]
    private void ToggleWrap() => WrapLines = !WrapLines;

    [RelayCommand]
    private void ToggleSideBySide() => RenderSideBySide = !RenderSideBySide;

    [RelayCommand]
    private void ToggleHideUnchanged() => HideUnchangedRegions = !HideUnchangedRegions;

    [RelayCommand(CanExecute = nameof(IsDirty))]
    private Task SaveDocumentAsync() => SaveAsync();

    [RelayCommand]
    private void CompareWithOurs()
    {
        if (!IsConflictMode || !ComparingWithTheirs) return;
        ComparingWithTheirs = false;
        OnPropertyChanged(nameof(ComparingWithOurs));
        var currentResult = ReadModifiedEditor?.Invoke() ?? ModifiedText;
        OriginalText = ConflictOursText;
        ModifiedText = currentResult;
        DiffLoadId++;
    }

    [RelayCommand]
    private void CompareWithTheirs()
    {
        if (!IsConflictMode || ComparingWithTheirs) return;
        ComparingWithTheirs = true;
        OnPropertyChanged(nameof(ComparingWithOurs));
        var currentResult = ReadModifiedEditor?.Invoke() ?? ModifiedText;
        OriginalText = ConflictTheirsText;
        ModifiedText = currentResult;
        DiffLoadId++;
    }

    [RelayCommand]
    private void AcceptAllOurs() => ApplyConflictResolution(text =>
        GitConflictParser.HasConflictMarkers(text) ? GitConflictParser.ResolveAll(text, GitConflictChoice.Ours) : ConflictOursText);

    [RelayCommand]
    private void AcceptAllTheirs() => ApplyConflictResolution(text =>
        GitConflictParser.HasConflictMarkers(text) ? GitConflictParser.ResolveAll(text, GitConflictChoice.Theirs) : ConflictTheirsText);

    [RelayCommand]
    private void AcceptHunkOurs(ConflictHunkRowViewModel? row)
    {
        if (row is null) return;
        ApplyConflictResolution(text => GitConflictParser.ResolveHunk(text, row.Index, GitConflictChoice.Ours));
    }

    [RelayCommand]
    private void AcceptHunkTheirs(ConflictHunkRowViewModel? row)
    {
        if (row is null) return;
        ApplyConflictResolution(text => GitConflictParser.ResolveHunk(text, row.Index, GitConflictChoice.Theirs));
    }

    [RelayCommand]
    private void AcceptHunkBoth(ConflictHunkRowViewModel? row)
    {
        if (row is null) return;
        ApplyConflictResolution(text => GitConflictParser.ResolveHunk(text, row.Index, GitConflictChoice.Both));
    }

    [RelayCommand]
    private async Task SaveAndMarkResolvedAsync()
    {
        var current = ReadModifiedEditor?.Invoke() ?? ModifiedText;
        if (GitConflictParser.HasConflictMarkers(current))
        {
            SaveError = PluginText.Get("文件中仍存在冲突标记 (<<<<<<< / >>>>>>>)，请先全部解决再标记。", "Conflict markers still remain in the file. Resolve all hunks before marking resolved.");
            return;
        }
        var saved = await SaveAsync(forceWrite: true);
        if (!saved) return;
        var res = await _git.MarkConflictResolvedAsync(Request.RepositoryRoot, Request.Path);
        if (!res.Succeeded)
        {
            SaveError = res.Error ?? "git add failed.";
            return;
        }
        IsConflictMode = false;
        ConflictHunks.Clear();
        OnPropertyChanged(nameof(HasConflictHunks));
        _ = RefreshAsync();
    }

    private void ApplyConflictResolution(Func<string, string> transform)
    {
        if (!IsConflictMode) return;
        var current = ReadModifiedEditor?.Invoke() ?? ModifiedText;
        var updated = transform(current);
        ModifiedText = updated;
        DiffLoadId++;
        IsDirty = !string.Equals(updated, _modifiedBaseline, StringComparison.Ordinal);
        RefreshConflictHunks(updated);
    }

    private void RefreshConflictHunks(string text)
    {
        ConflictHunks.Clear();
        var hunks = GitConflictParser.Parse(text);
        foreach (var h in hunks)
        {
            var header = PluginText.Get($"冲突 #{h.Index + 1} (第 {h.StartLine}-{h.EndLine} 行)", $"Conflict #{h.Index + 1} (lines {h.StartLine}-{h.EndLine})");
            ConflictHunks.Add(new ConflictHunkRowViewModel(h.Index, header, PreviewLine(h.OursText), PreviewLine(h.TheirsText)));
        }
        OnPropertyChanged(nameof(HasConflictHunks));
        ConflictStatusText = hunks.Count > 0
            ? PluginText.Get($"三方合并 · 剩余 {hunks.Count} 处冲突块", $"3-way merge · {hunks.Count} conflict hunk(s) remaining")
            : PluginText.Get("所有冲突标记已清除，点击「保存并标记已解决」完成。", "All conflict markers cleared. Click Save & Mark Resolved.");
    }

    private static string PreviewLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return "(empty)";
        var first = text.Split('\n')[0].Trim();
        return first.Length > 48 ? first[..48] + "…" : first;
    }

    partial void OnAddedChanged(int value) => NotifyCounts();
    partial void OnRemovedChanged(int value) => NotifyCounts();
    partial void OnTruncatedNoticeChanged(string? value) => OnPropertyChanged(nameof(HasTruncatedNotice));
    partial void OnSaveErrorChanged(string? value) => OnPropertyChanged(nameof(HasSaveError));

    partial void OnNoticeChanged(string? value)
    {
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(ShowDiffEditor));
        OnPropertyChanged(nameof(ShowUnifiedFallback));
        OnPropertyChanged(nameof(ShowSave));
    }

    partial void OnUseDiffEditorChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDiffEditor));
        OnPropertyChanged(nameof(ShowUnifiedFallback));
        OnPropertyChanged(nameof(ShowSave));
    }

    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsDiffReadOnly));
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(ShowUnsaved));
        OnPropertyChanged(nameof(ShowSave));
    }

    partial void OnIsDirtyChanged(bool value)
    {
        OnPropertyChanged(nameof(HasUnsavedChanges));
        OnPropertyChanged(nameof(ShowUnsaved));
        SaveDocumentCommand.NotifyCanExecuteChanged();
    }

    private void NotifyCounts()
    {
        OnPropertyChanged(nameof(HasChangeCounts));
        OnPropertyChanged(nameof(AddedText));
        OnPropertyChanged(nameof(RemovedText));
    }

    private bool _lastDiffEditor;
    private bool _lastCodeEditor;

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        var exp = _settings.Current.Experiments;
        if (exp.DiffEditor == _lastDiffEditor && exp.CodeEditor == _lastCodeEditor)
        {
            return;
        }
        _lastDiffEditor = exp.DiffEditor;
        _lastCodeEditor = exp.CodeEditor;
        _ui.Post(() =>
        {
            if (_disposed || HasUnsavedChanges) return;
            if (!_isHostVisible)
            {
                _dirtyWhileHidden = true;
                return;
            }
            _ = RefreshAsync();
        });
    }

    public void SetHostVisible(bool visible)
    {
        if (_disposed || _isHostVisible == visible) return;
        _isHostVisible = visible;
        if (!visible)
        {
            // Pause file + .git watchers while this diff tab is in an inactive tab or project so commits
            // don't spawn background git subprocesses for hidden diff tabs.
            StopWatches();
            return;
        }
        if (_request.Commit is null && _request.BaseRef is null)
        {
            StartWatches();
            _dirtyWhileHidden = false;
            if (!HasUnsavedChanges) _ = RefreshAsync();
        }
        else if (_dirtyWhileHidden && !HasUnsavedChanges)
        {
            _dirtyWhileHidden = false;
            _ = RefreshAsync();
        }
    }

    private void Reload() => _ui.Post(() =>
    {
        if (_disposed || HasUnsavedChanges) return;
        if (!_isHostVisible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        _ = RefreshAsync();
    });

    private void StartWatches()
    {
        if (_disposed || _watching || _request.Commit is not null || _request.BaseRef is not null)
        {
            return;
        }
        _watching = true;
        var generation = ++_watchGeneration;
        _watches.Add(_files.WatchFile(Request.FullPath, Reload, Debounce));
        _ = WatchRepositoryAsync(generation);
    }

    private void StopWatches()
    {
        _watching = false;
        _watchGeneration++;
        foreach (var watch in _watches) watch.Dispose();
        _watches.Clear();
    }

    private async Task WatchRepositoryAsync(int generation)
    {
        var directory = System.IO.Path.GetDirectoryName(Request.FullPath);
        if (directory is null || !System.IO.Directory.Exists(directory)) return;
        var directories = await _git.GetGitDirectoriesAsync(directory);
        if (directories is null) return;
        _ui.Post(() =>
        {
            if (_disposed || !_watching || generation != _watchGeneration) return;
            _watches.Add(_files.WatchGitDirectory(directories.GitDirectory, directories.CommonDirectory, Reload, Debounce));
        });
    }

    /// <summary>Reads the diff again. A newer read makes an older one drop its result.</summary>
    public void Refresh() => _ = RefreshAsync();

    public async Task RefreshAsync()
    {
        var version = ++_version;
        GitFileDiff? diff;
        GitFileDiffPair? pair = null;
        GitConflictVersions? conflict = null;
        CodeFileText? worktreeDoc = null;
        byte[]? diskHash = null;
        long diskLength = -1;
        try
        {
            if (Request.IsConflict)
            {
                conflict = await _git.GetConflictVersionsAsync(Request.RepositoryRoot, Request.Path);
            }

            if (conflict is not null)
            {
                if (File.Exists(Request.FullPath))
                {
                    var bytes = await Task.Run(() => File.ReadAllBytes(Request.FullPath));
                    diskHash = SHA256.HashData(bytes);
                    diskLength = bytes.Length;
                    if (CodeFileText.TryDecode(bytes, out var decoded)) worktreeDoc = decoded;
                }
                var working = worktreeDoc?.Text ?? conflict.WorkingText;
                var leftSide = ComparingWithTheirs ? conflict.TheirsText : conflict.OursText;
                diff = BuildFallbackDiff(leftSide, working);
                pair = new GitFileDiffPair(leftSide, working, CanEditModified: worktreeDoc is not null);
            }
            else if (Request.BaseRef is { } baseRef && Request.HeadRef is { } headRef)
            {
                diff = await _git.GetRefFileDiffAsync(Request.RepositoryRoot, baseRef, headRef, Request.Path, Request.OriginalPath, Request.UseThreeDot);
                var experiments = _settings.Current.Experiments;
                if (experiments.DiffEditor && diff is { Kind: GitFileDiffKind.Text, IsTruncated: false })
                {
                    pair = await _git.GetRefFileDiffPairAsync(Request.RepositoryRoot, baseRef, headRef, Request.Path, Request.OriginalPath, Request.UseThreeDot);
                }
            }
            else
            {
                diff = Request.Commit is { } commit
                    ? await _git.GetCommitFileDiffAsync(Request.RepositoryRoot, commit, Request.Path, Request.OriginalPath)
                    : await _git.GetFileDiffAsync(Request.RepositoryRoot, Request.Path, Request.Staged, Request.OriginalPath);

                var experiments = _settings.Current.Experiments;
                if (experiments.DiffEditor && diff is { Kind: GitFileDiffKind.Text, IsTruncated: false })
                {
                    pair = await _git.GetFileDiffPairAsync(Request.RepositoryRoot, Request.Path, Request.Staged, Request.OriginalPath, Request.Commit);
                    if (pair is { CanEditModified: true } && experiments.CodeEditor && File.Exists(Request.FullPath))
                    {
                        var bytes = await Task.Run(() => File.ReadAllBytes(Request.FullPath));
                        diskHash = SHA256.HashData(bytes);
                        diskLength = bytes.Length;
                        if (CodeFileText.TryDecode(bytes, out var decoded)) worktreeDoc = decoded;
                    }
                }
                else if (diff is null or { Kind: not GitFileDiffKind.Text }
                    && (Request.FallbackOriginalText is not null || Request.FallbackModifiedText is not null))
                {
                    var fallbackOriginal = Request.FallbackOriginalText ?? "";
                    var fallbackModified = Request.FallbackModifiedText ?? "";
                    if (Request.Commit is null && !Request.Staged && File.Exists(Request.FullPath))
                    {
                        try
                        {
                            var bytes = await Task.Run(() => File.ReadAllBytes(Request.FullPath));
                            if (CodeFileText.TryDecode(bytes, out var decoded))
                            {
                                diskHash = SHA256.HashData(bytes);
                                diskLength = bytes.Length;
                                worktreeDoc = decoded;
                                if (!string.IsNullOrEmpty(decoded.Text) || string.IsNullOrEmpty(fallbackModified))
                                {
                                    fallbackModified = decoded.Text;
                                }
                            }
                        }
                        catch (IOException)
                        {
                        }
                    }
                    diff = BuildFallbackDiff(fallbackOriginal, fallbackModified);
                    if (experiments.DiffEditor && diff is { Kind: GitFileDiffKind.Text, IsTruncated: false })
                    {
                        pair = new GitFileDiffPair(fallbackOriginal, fallbackModified, CanEditModified: worktreeDoc is not null);
                    }
                }
            }
        }
        catch (Exception)
        {
            diff = null;
            pair = null;
        }
        if (version != _version || _disposed) return;
        if (conflict is not null)
        {
            IsConflictMode = true;
            ConflictOursText = conflict.OursText;
            ConflictTheirsText = conflict.TheirsText;
            ConflictBaseText = conflict.BaseText;
            RefreshConflictHunks(worktreeDoc?.Text ?? conflict.WorkingText);
        }
        else if (!Request.IsConflict)
        {
            IsConflictMode = false;
            ConflictHunks.Clear();
            OnPropertyChanged(nameof(HasConflictHunks));
        }
        Apply(diff, pair, worktreeDoc, diskHash, diskLength);
    }

    private static GitFileDiff BuildFallbackDiff(string originalText, string modifiedText)
    {
        var oldLines = SplitLines(originalText);
        var newLines = SplitLines(modifiedText);
        if (oldLines.Length == 0 && newLines.Length == 0)
        {
            return GitFileDiff.Of(GitFileDiffKind.Empty);
        }

        var prefix = 0;
        while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix])
        {
            prefix++;
        }
        var suffix = 0;
        while (suffix < oldLines.Length - prefix
            && suffix < newLines.Length - prefix
            && oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
        {
            suffix++;
        }

        var removedCount = oldLines.Length - prefix - suffix;
        var addedCount = newLines.Length - prefix - suffix;
        if (removedCount == 0 && addedCount == 0)
        {
            return GitFileDiff.Of(GitFileDiffKind.Empty);
        }

        var lines = new List<GitDiffLine>();
        var totalLines = 0;
        void AddLine(GitDiffLineKind kind, int? oldNo, int? newNo, string text)
        {
            totalLines++;
            if (lines.Count >= GitDiffParser.MaxLines) return;
            var clipped = text.Length > GitDiffParser.MaxLineLength ? text[..GitDiffParser.MaxLineLength] : text;
            lines.Add(new GitDiffLine(kind, oldNo, newNo, clipped));
        }

        const int context = 3;
        var ctxStart = Math.Max(0, prefix - context);
        var ctxEnd = Math.Min(suffix, context);
        var hunkOldStart = oldLines.Length == 0 ? 0 : ctxStart + 1;
        var hunkNewStart = newLines.Length == 0 ? 0 : ctxStart + 1;
        var hunkOldCount = (prefix - ctxStart) + removedCount + ctxEnd;
        var hunkNewCount = (prefix - ctxStart) + addedCount + ctxEnd;
        AddLine(GitDiffLineKind.Hunk, null, null, $"@@ -{hunkOldStart},{hunkOldCount} +{hunkNewStart},{hunkNewCount} @@");

        for (var i = ctxStart; i < prefix; i++)
        {
            AddLine(GitDiffLineKind.Context, i + 1, i + 1, oldLines[i]);
        }
        for (var i = 0; i < removedCount; i++)
        {
            var idx = prefix + i;
            AddLine(GitDiffLineKind.Removed, idx + 1, null, oldLines[idx]);
        }
        for (var i = 0; i < addedCount; i++)
        {
            var idx = prefix + i;
            AddLine(GitDiffLineKind.Added, null, idx + 1, newLines[idx]);
        }
        for (var i = 0; i < ctxEnd; i++)
        {
            var oldIdx = oldLines.Length - suffix + i;
            var newIdx = newLines.Length - suffix + i;
            AddLine(GitDiffLineKind.Context, oldIdx + 1, newIdx + 1, oldLines[oldIdx]);
        }

        return new GitFileDiff(GitFileDiffKind.Text, lines, totalLines, addedCount, removedCount);
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Contains('\r') ? text.Replace("\r\n", "\n") : text;
        if (normalized.EndsWith('\n')) normalized = normalized[..^1];
        return normalized.Length == 0 ? [] : normalized.Split('\n');
    }

    private void EnsureFallbackMaterialized()
    {
        if (_fallbackMaterialized) return;
        _fallbackMaterialized = true;
        var diff = _pendingFallbackDiff;
        _pendingFallbackDiff = null;
        if (diff is null or { Kind: not GitFileDiffKind.Text } || diff.Lines.Count == 0)
        {
            UpdateFallbackData([], [], "");
            return;
        }
        var digits = diff.Lines.Max(l => Math.Max(l.OldNumber ?? 0, l.NewNumber ?? 0)).ToString().Length;
        var rows = diff.Lines.Select(l => new DiffRowViewModel(l, digits)).ToArray();
        var marks = rows.Select(r => r.ToMark()).ToArray();
        var text = string.Concat(rows.Select(r => r.Text + "\n"));
        UpdateFallbackData(rows, marks, text);
    }

    private void UpdateFallbackData(IReadOnlyList<DiffRowViewModel> rows, IReadOnlyList<CodeLineMark> marks, string text)
    {
        // Any change under .git reads the diff again, mostly to find it as it was: then the view keeps what it has
        // instead of laying out and coloring every line again.
        if (!string.Equals(text, _codeText, StringComparison.Ordinal) || !marks.SequenceEqual(_marks))
        {
            _rows = rows;
            _marks = marks;
            _codeText = text;
            OnPropertyChanged(nameof(Rows));
            OnPropertyChanged(nameof(Marks));
            OnPropertyChanged(nameof(CodeText));
        }
    }

    private void Apply(GitFileDiff? diff, GitFileDiffPair? pair, CodeFileText? worktreeDoc, byte[]? diskHash, long diskLength)
    {
        var firstLoad = !_hasLoaded;
        _hasLoaded = true;
        TruncatedNotice = null;
        Added = diff?.Added ?? 0;
        Removed = diff?.Removed ?? 0;
        if (diff is null or { Kind: not GitFileDiffKind.Text })
        {
            _pendingFallbackDiff = null;
            _fallbackMaterialized = true;
            UpdateFallbackData([], [], "");
            UseDiffEditor = false;
            IsEditing = false;
            IsDirty = false;
            _modifiedBaseline = null;
            Notice = AppLangResources.Get(diff?.Kind switch
            {
                GitFileDiffKind.Binary => AppLangResourceKind.DiffBinary,
                GitFileDiffKind.TooLarge => AppLangResourceKind.DiffTooLarge,
                GitFileDiffKind.Empty => AppLangResourceKind.DiffEmpty,
                _ => AppLangResourceKind.DiffFailed,
            });
            if (firstLoad) OnPropertyChanged(nameof(ShowUnifiedFallback));
            return;
        }
        Notice = null;
        var willUseDiffEditor = !diff.IsTruncated && pair is not null;
        _pendingFallbackDiff = diff;
        _fallbackMaterialized = false;
        if (!willUseDiffEditor)
        {
            // Unified CodeView fallback is visible: materialize rows/marks/text now.
            EnsureFallbackMaterialized();
        }
        if (diff.IsTruncated)
        {
            TruncatedNotice = AppLangResources.Format(AppLangResourceKind.DiffTruncated, diff.Lines.Count, diff.TotalLines);
            UseDiffEditor = false;
            IsEditing = false;
            IsDirty = false;
            if (firstLoad) OnPropertyChanged(nameof(ShowUnifiedFallback));
            return;
        }
        if (pair is not null)
        {
            _worktreeDocument = worktreeDoc ?? CodeFileText.Empty;
            _diskHash = diskHash;
            _diskLength = diskLength;
            IsEditing = pair.CanEditModified && worktreeDoc is not null;
            UseDiffEditor = true;
            if (DiffLoadId == 0
                || !string.Equals(OriginalText, pair.OriginalText, StringComparison.Ordinal)
                || !string.Equals(ModifiedText, pair.ModifiedText, StringComparison.Ordinal))
            {
                OriginalText = pair.OriginalText;
                ModifiedText = pair.ModifiedText;
                _modifiedBaseline = pair.ModifiedText;
                IsDirty = false;
                DiffLoadId++;
            }
            else if (_modifiedBaseline is null)
            {
                _modifiedBaseline = pair.ModifiedText;
            }
        }
        else
        {
            UseDiffEditor = false;
            IsEditing = false;
            IsDirty = false;
        }
        if (firstLoad) OnPropertyChanged(nameof(ShowUnifiedFallback));
    }

    public void BeginDiffLoad() => _editorLoading = true;

    public void DiffLoaded(string modifiedText)
    {
        _modifiedBaseline = modifiedText;
        _editorLoading = false;
        IsDirty = false;
    }

    public void ModifiedEditorChanged()
    {
        if (_editorLoading || !IsEditing || _modifiedBaseline is null || ReadModifiedEditor is not { } read) return;
        SaveError = null;
        var current = read();
        IsDirty = !string.Equals(current, _modifiedBaseline, StringComparison.Ordinal);
        if (IsConflictMode) RefreshConflictHunks(current);
    }

    public Task<bool> SaveAsync() => SaveAsync(forceWrite: false);

    public async Task<bool> SaveAsync(bool forceWrite)
    {
        if (!IsEditing || ReadModifiedEditor is not { } read || _modifiedBaseline is null) return true;
        var current = read();
        if (!forceWrite && string.Equals(current, _modifiedBaseline, StringComparison.Ordinal))
        {
            IsDirty = false;
            return true;
        }
        var bytes = _worktreeDocument.Encode(current);
        try
        {
            await Task.Run(() => AtomicFileWriter.WriteAllBytes(Request.FullPath, bytes));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            SaveError = e.Message;
            return false;
        }
        _diskHash = SHA256.HashData(bytes);
        _diskLength = bytes.Length;
        _modifiedBaseline = current;
        ModifiedText = current;
        IsDirty = false;
        SaveError = null;
        _ = RefreshAsync();
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        DisposePrReview();
        StopWatches();
    }
}
