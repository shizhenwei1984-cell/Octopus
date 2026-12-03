using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private ToolOutputSpillStore? _toolSpillStore;

    [ObservableProperty] public partial bool IsExportMenuOpen { get; set; }
    [ObservableProperty] public partial bool ExportRedactSecrets { get; set; } = true;
    [ObservableProperty] public partial bool ExportIncludeFullToolOutput { get; set; }
    [ObservableProperty] public partial bool ExportIncludeDiffs { get; set; } = true;

    private ToolOutputSpillStore EnsureToolSpillStore() => _toolSpillStore ??= new ToolOutputSpillStore();

    private Task DisposeToolSpillStoreAsync()
    {
        var store = Interlocked.Exchange(ref _toolSpillStore, null);
        return store is null ? Task.CompletedTask : Task.Run(store.Dispose);
    }

    private void DisposeToolSpillStore(bool background = true)
    {
        var store = Interlocked.Exchange(ref _toolSpillStore, null);
        if (store is null) return;
        if (background)
        {
            // Dispose waits up to 2s on the background writer and deletes the temp spill directory: avoid blocking UI resets.
            _ = Task.Run(store.Dispose);
        }
        else
        {
            store.Dispose();
        }
    }

    private AssistantTurnItem CreateAssistantTurnItem(bool isReplay = false) =>
        new(
            AgentId,
            AgentName,
            OpenToolFile,
            _workspaceCommands is null ? null : OpenToolDiff,
            OpenToolScript,
            isReplay: isReplay,
            workingDirectory: WorkingDirectory,
            openPlanPreview: OpenPlanPreview,
            spillStore: EnsureToolSpillStore(),
            openFullOutput: OpenToolFullOutput,
            openFullDiff: OpenToolFullDiff,
            exportRaw: tool => _ = ExportToolRawAsync(tool));

    /// <summary>Opens the complete un-truncated tool output in a native file viewer tab (or preview modal fallback).</summary>
    public void OpenToolFullOutput(ToolCallItemViewModel tool)
    {
        var path = tool.GetOrCreateFullOutputFilePath();
        if (path is not null && _projects.Current is not null && _opener.OpenFile(path) is not null)
        {
            return;
        }
        var full = tool.ReadFullOutput();
        if (!string.IsNullOrEmpty(full))
        {
            ScriptPreview.Open(tool.DisplayTitle, "txt", full);
        }
    }

    /// <summary>Opens the complete un-truncated tool diff in a native file viewer tab (or preview modal fallback).</summary>
    public void OpenToolFullDiff(ToolCallItemViewModel tool)
    {
        var path = tool.GetOrCreateFullDiffFilePath();
        if (path is not null && _projects.Current is not null && _opener.OpenFile(path) is not null)
        {
            return;
        }
        var fullDiff = tool.ReadFullDiff();
        if (!string.IsNullOrEmpty(fullDiff))
        {
            ScriptPreview.Open(tool.DisplayTitle, "diff", fullDiff);
        }
    }

    /// <summary>Saves the complete raw output or diff of a truncated tool call to a user-selected file.</summary>
    public async Task<string?> ExportToolRawAsync(ToolCallItemViewModel tool, string? targetPath = null)
    {
        var (ext, readDiff, readOutput) = tool.IsDiffTruncated && !tool.IsOutputTruncated
            ? ("diff", true, false)
            : tool.IsOutputTruncated && !tool.IsDiffTruncated
                ? ("log", false, true)
                : ("txt", true, true);

        var content = await Task.Run(() =>
        {
            var diff = readDiff ? tool.ReadFullDiff() : null;
            var output = readOutput ? tool.ReadFullOutput() : null;
            if (readDiff && readOutput)
            {
                return string.Join("\n\n", new[] { diff, output }.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            return readDiff ? diff : output;
        });

        if (string.IsNullOrEmpty(content)) return null;

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            if (_pickers is null) return null;
            var baseName = SanitizeExportFileName(string.IsNullOrWhiteSpace(tool.DisplayTitle) ? tool.ToolCallId : tool.DisplayTitle);
            targetPath = await _pickers.SaveFileAsync(
                $"{baseName}.{ext}",
                AgentGuiLabels.ExportRaw,
                ext,
                [(ext.ToUpperInvariant(), [$"*.{ext}", "*.*"])]);
            if (string.IsNullOrWhiteSpace(targetPath)) return null;
        }

        await WriteExportFileAsync(targetPath, content);
        return targetPath;
    }

    /// <summary>Builds a structured export document from the current live timeline and session metadata.</summary>
    public SessionExportDocument BuildExportDocument() => BuildExportDocument(includeFullToolOutput: true, includeDiffs: true);

    private SessionExportDocument BuildExportDocument(bool includeFullToolOutput, bool includeDiffs)
    {
        var metadata = CaptureExportMetadata();
        return SessionTranscriptExporter.FromTimeline(
            metadata,
            Timeline,
            includeFullToolOutput: includeFullToolOutput,
            includeDiffs: includeDiffs);
    }

    private SessionExportMetadata CaptureExportMetadata()
    {
        var sessionId = _session?.SessionId ?? _item.AcpSessionId;
        var model = Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId;
        var branch = ResolveGitBranch();
        var title = !string.IsNullOrWhiteSpace(_item.Title) ? _item.Title : $"{AgentName} ({WorkingDirectoryName})";

        return new SessionExportMetadata(
            Title: title,
            SessionId: sessionId,
            Project: _project.Name,
            WorkingDirectory: WorkingDirectory,
            GitBranch: branch,
            AgentId: AgentId,
            AgentName: AgentName,
            Model: model,
            ContextUsedTokens: ContextUsed > 0 ? ContextUsed : null,
            ContextSizeTokens: ContextSize > 0 ? ContextSize : null,
            CostAmount: ContextCostAmount,
            CostCurrency: ContextCostCurrency);
    }

    /// <summary>Renders the current timeline in the requested export format.</summary>
    public string ExportTranscript(SessionExportOptions? options = null)
    {
        var includeFull = options is null || options.ToolOutputMode == SessionExportToolOutputMode.Full;
        var includeDiffs = options is null || options.IncludeDiffs;
        return SessionTranscriptExporter.Export(BuildExportDocument(includeFull, includeDiffs), options);
    }

    [RelayCommand]
    private Task ExportMarkdownAsync() => ExportSessionAsync(SessionExportFormat.Markdown);

    [RelayCommand]
    private Task ExportJsonAsync() => ExportSessionAsync(SessionExportFormat.Json);

    [RelayCommand]
    private Task ExportHtmlAsync() => ExportSessionAsync(SessionExportFormat.Html);

    /// <summary>Exports the live session transcript to <paramref name="targetPath"/> or prompts via the save picker.</summary>
    public async Task<string?> ExportSessionAsync(
        SessionExportFormat format,
        string? targetPath = null,
        SessionExportOptions? optionsOverride = null)
    {
        IsExportMenuOpen = false;
        var options = optionsOverride ?? new SessionExportOptions(
            Format: format,
            RedactSecrets: ExportRedactSecrets,
            MaskHomeDirectory: true,
            ToolOutputMode: ExportIncludeFullToolOutput ? SessionExportToolOutputMode.Full : SessionExportToolOutputMode.Summary,
            IncludeDiffs: ExportIncludeDiffs);

        var (ext, filterName) = options.Format switch
        {
            SessionExportFormat.Json => ("json", "JSON"),
            SessionExportFormat.Html => ("html", "HTML"),
            _ => ("md", "Markdown"),
        };

        if (string.IsNullOrWhiteSpace(targetPath))
        {
            if (_pickers is null) return null;
            var baseName = SanitizeExportFileName(string.IsNullOrWhiteSpace(_item.Title) ? $"{AgentId}-session" : _item.Title);
            targetPath = await _pickers.SaveFileAsync(
                $"{baseName}.{ext}",
                AgentGuiLabels.ExportSession,
                ext,
                [(filterName, [$"*.{ext}"])]);
            if (string.IsNullOrWhiteSpace(targetPath)) return null;
        }

        // Snapshot UI-bound state then read spilled tool outputs and render off the UI thread.
        var metadata = CaptureExportMetadata();
        var timelineSnapshot = Timeline.ToArray();
        var includeFull = options.ToolOutputMode == SessionExportToolOutputMode.Full;
        var includeDiffs = options.IncludeDiffs;
        var content = await Task.Run(() =>
        {
            var document = SessionTranscriptExporter.FromTimeline(
                metadata,
                timelineSnapshot,
                includeFullToolOutput: includeFull,
                includeDiffs: includeDiffs);
            return SessionTranscriptExporter.Export(document, options);
        });

        await WriteExportFileAsync(targetPath, content);
        return targetPath;
    }

    private string? ResolveGitBranch()
    {
        if (!string.IsNullOrWhiteSpace(_item.WorkspaceId))
        {
            var ws = _project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, _item.WorkspaceId, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(ws?.Branch)) return ws.Branch;
        }
        try
        {
            var repoRoot = TryFindGitRepositoryRoot(WorkingDirectory);
            if (string.IsNullOrWhiteSpace(repoRoot)) return null;
            var dotGit = Path.Combine(repoRoot, ".git");
            var headPath = Directory.Exists(dotGit) ? Path.Combine(dotGit, "HEAD") : null;
            if (headPath is null || !File.Exists(headPath)) return null;
            var head = File.ReadAllText(headPath).Trim();
            const string refPrefix = "ref: refs/heads/";
            if (head.StartsWith(refPrefix, StringComparison.Ordinal))
            {
                return head[refPrefix.Length..].Trim();
            }
            return head.Length >= 7 ? head[..7] : head;
        }
        catch
        {
            return null;
        }
    }

    internal static string SanitizeExportFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "session";
        var sb = new StringBuilder(Math.Min(raw.Length, 64));
        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= 64) break;
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '-');
        }
        var cleaned = sb.ToString().Trim('-', '.');
        return string.IsNullOrEmpty(cleaned) ? "session" : cleaned;
    }

    internal static async Task WriteExportFileAsync(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(path, content, new UTF8Encoding(false)).ConfigureAwait(false);
    }
}
