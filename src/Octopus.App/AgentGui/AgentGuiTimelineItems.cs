using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Ticker;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Images;
using ImageDecoders = Octopus.App.Files.Images.ImageDecoders;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>Base class for every block rendered in the lightweight Agent GUI timeline.</summary>
public abstract class AgentTimelineItem : ObservableObject
{
    /// <summary>Lightweight diagnostic summary describing this timeline item's state and footprint.</summary>
    public virtual string DiagnosticSummary => GetType().Name;
}

/// <summary>A user-authored prompt rendered as a compact right-aligned capsule.</summary>
public sealed partial class UserTurnItem : AgentTimelineItem
{
    private readonly Action<string>? _onReuse;

    /// <param name="trustLocalAttachmentFiles">
    /// True only for a prompt this user just composed on this machine, whose attached files they chose themselves; the
    /// full-size preview of such a picture then reuses that file instead of storing another copy. Anything replayed from an
    /// agent or a remote host must leave it false: its paths are text, never opened.
    /// </param>
    public UserTurnItem(string text, IReadOnlyList<AcpPromptAttachment>? attachments = null, Action<string>? onReuse = null, bool trustLocalAttachmentFiles = false)
    {
        Text = text;
        _onReuse = onReuse;
        ParseCollabMetadata();
        if (attachments is { Count: > 0 })
        {
            foreach (var att in attachments)
            {
                // Base64 payloads are dropped once sent; the chip keeps a small thumbnail instead.
                Attachments.Add(AttachmentChipViewModel.ForSentMessage(att, trustLocalAttachmentFiles));
            }
        }
    }

    private const int CollapsedPreviewMaxChars = 1600;
    private const int CollapsedPreviewMaxLines = 14;

    private string _displaySource = "";
    private string? _collapsedPreview;

    public string Text { get; private set; }

    /// <summary>True when this turn was injected by the Octopus multi-agent collaboration bus rather than typed by the user.</summary>
    public bool IsCollabMessage { get; private set; }
    public bool IsRegularUserMessage => !IsCollabMessage;
    public string CollabHeader { get; private set; } = "";
    /// <summary>Structured collaboration attribution preserved for remote mirrors independently of display text truncation.</summary>
    public Octopus.Remote.Protocol.AcpCollabCorrelationMessage? CollabCorrelation { get; set; }

    /// <summary>Expanded state bound two-way to <see cref="ExpandableContent.IsExpanded"/> so it survives list recycling.</summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>Full display text (without mention context block).</summary>
    public string DisplayText => _displaySource;

    /// <summary>
    /// Text bound to the visual <c>SelectableTextBlock</c>. When collapsed and very long (e.g. multi-KB pasted logs),
    /// bounds shaping to ~14 lines so <see cref="ExpandableContent"/> still detects 8-line overflow cleanly while
    /// avoiding a massive Skia <c>TextLayout</c> until the user clicks Expand.
    /// </summary>
    public string VisibleText => IsExpanded || _collapsedPreview is null ? _displaySource : _collapsedPreview;

    partial void OnIsExpandedChanged(bool value)
    {
        if (_collapsedPreview is not null)
        {
            OnPropertyChanged(nameof(VisibleText));
        }
    }

    /// <summary>Message id from a replayed <c>user_message_chunk</c>, used to stitch chunks together.</summary>
    public string? MessageId { get; init; }

    /// <summary>Appends a replayed chunk of the same user message.</summary>
    public void Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        Text += delta;
        ParseCollabMetadata();
        OnPropertyChanged(nameof(Text));
        OnPropertyChanged(nameof(IsCollabMessage));
        OnPropertyChanged(nameof(IsRegularUserMessage));
        OnPropertyChanged(nameof(CollabHeader));
        OnPropertyChanged(nameof(DisplayText));
        OnPropertyChanged(nameof(VisibleText));
        OnPropertyChanged(nameof(CanReuse));
    }

    public ObservableCollection<AttachmentChipViewModel> Attachments { get; } = [];
    public bool HasAttachments => Attachments.Count > 0;
    public bool CanReuse => !IsCollabMessage && _onReuse is not null && !string.IsNullOrWhiteSpace(PromptText);

    [RelayCommand]
    private void Reuse()
    {
        if (CanReuse) _onReuse!(PromptText);
    }

    private void ParseCollabMetadata()
    {
        if (Octopus.Remote.Protocol.CollabEnvelope.TryParse(Text) is { } envelope)
        {
            IsCollabMessage = true;
            CollabHeader = envelope.RawHeader;
            _displaySource = envelope.Body.Length > 0 ? envelope.Body : envelope.RawHeader;
            _collapsedPreview = BuildCollapsedPreview(_displaySource);
            return;
        }

        IsCollabMessage = false;
        CollabHeader = "";
        _displaySource = StripMentionContextBlock(Text);
        _collapsedPreview = BuildCollapsedPreview(_displaySource);
        if (!ReferenceEquals(_displaySource, Text)) RestoreMentionChips();
    }

    private static string? BuildCollapsedPreview(string text)
    {
        if (text.Length <= CollapsedPreviewMaxChars) return null;
        var limit = Math.Min(text.Length, CollapsedPreviewMaxChars);
        var lines = 1;
        var cut = limit;
        for (var i = 0; i < limit; i++)
        {
            if (text[i] == '\n' && ++lines > CollapsedPreviewMaxLines)
            {
                cut = i;
                break;
            }
        }
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return string.Concat(text.AsSpan(0, cut), "\n…");
    }

    /// <summary>The prompt as the person wrote it: without the <c>&lt;octopus-mentions&gt;</c> block a replayed turn carries.</summary>
    public string PromptText => IsCollabMessage ? Text : _displaySource;

    public override string DiagnosticSummary =>
        $"User(chars={_displaySource.Length}, attachments={Attachments.Count}, collab={IsCollabMessage}, expanded={IsExpanded})";

    private const string MentionBlockOpen = "<octopus-mentions>";

    [GeneratedRegex(@"<(session|agent)(?: order=""\d+"")? id=""([^""]*)"" label=""([^""]*)""(?: agent=""([^""]*)"")?")]
    private static partial Regex MentionEntryRegex();

    /// <summary>
    /// Drops the mention context block appended to a sent prompt (<c>CollabCoordinator.FormatMentionContextBlock</c>);
    /// live turns never show it, but <c>session/load</c> replays the prompt as the agent received it. A block still
    /// streaming in (no closing tag yet) is dropped too.
    /// </summary>
    private static string StripMentionContextBlock(string text)
    {
        var at = text.LastIndexOf("\n" + MentionBlockOpen, StringComparison.Ordinal);
        return at < 0 ? text : text[..at].TrimEnd();
    }

    /// <summary>Rebuilds session / agent chips of a replayed turn from its mention block (live turns already have them).</summary>
    private void RestoreMentionChips()
    {
        var at = Text.LastIndexOf(MentionBlockOpen, StringComparison.Ordinal);
        if (at < 0 || Text.IndexOf("</octopus-mentions>", at, StringComparison.Ordinal) < 0) return;
        foreach (Match m in MentionEntryRegex().Matches(Text, at))
        {
            var kind = m.Groups[1].Value;
            var id = WebUtility.HtmlDecode(m.Groups[2].Value);
            if (Attachments.Any(c => c.Attachment.Kind == kind && c.Attachment.Path == id)) continue;
            Attachments.Add(new AttachmentChipViewModel(new AcpPromptAttachment
            {
                Kind = kind,
                Path = id,
                DisplayName = WebUtility.HtmlDecode(m.Groups[3].Value),
                MimeType = m.Groups[4].Success ? WebUtility.HtmlDecode(m.Groups[4].Value) : null,
            }));
        }
        OnPropertyChanged(nameof(HasAttachments));
    }

    internal void SyncFromRemote(string text, IReadOnlyList<string>? attachmentNames)
    {
        if (!string.Equals(Text, text, StringComparison.Ordinal))
        {
            Text = text;
            ParseCollabMetadata();
            OnPropertyChanged(nameof(Text));
            OnPropertyChanged(nameof(IsCollabMessage));
            OnPropertyChanged(nameof(IsRegularUserMessage));
            OnPropertyChanged(nameof(CollabHeader));
            OnPropertyChanged(nameof(DisplayText));
            OnPropertyChanged(nameof(VisibleText));
            OnPropertyChanged(nameof(CanReuse));
        }

        var nextNames = attachmentNames ?? [];
        var sameAttachments = Attachments.Count == nextNames.Count;
        if (sameAttachments)
        {
            for (var i = 0; i < nextNames.Count; i++)
            {
                if (!string.Equals(Attachments[i].Label, nextNames[i], StringComparison.Ordinal))
                {
                    sameAttachments = false;
                    break;
                }
            }
        }
        if (!sameAttachments)
        {
            Attachments.Clear();
            foreach (var name in nextNames)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var ext = Path.GetExtension(name).ToLowerInvariant();
                var kind = ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" ? "image" : "file";
                // A name from the remote host is only a label: with no inline data the chip never opens it as a local path.
                Attachments.Add(new AttachmentChipViewModel(new AcpPromptAttachment
                {
                    Kind = kind,
                    Path = name,
                    DisplayName = name,
                }));
            }
            OnPropertyChanged(nameof(HasAttachments));
        }
    }

}

/// <summary>A quote staged above the composer: the selected text, shown as a card and sent as a Markdown quote block ahead of the prompt.</summary>
public sealed class ComposerQuoteViewModel
{
    public ComposerQuoteViewModel(string text, Action<ComposerQuoteViewModel> onRemove)
    {
        Text = text;
        Preview = QuoteText.Preview(text, 240);
        RemoveCommand = new RelayCommand(() => onRemove(this));
    }

    /// <summary>The selected text as copied, before the <c>&gt;</c> formatting.</summary>
    public string Text { get; }

    /// <summary>Collapsed, trimmed text for the card; the card clips it to two lines.</summary>
    public string Preview { get; }

    public string Tooltip => Text.Length > 800 ? Text[..800] + QuoteText.Ellipsis : Text;
    public IRelayCommand RemoveCommand { get; }
}

/// <summary>A single unified-diff line inside an expanded edit tool detail view.</summary>
public sealed record DiffLineViewModel(string Prefix, string Text, bool IsAdd, bool IsRemove);

/// <summary>A single plan checklist step reported via ACP <c>plan</c> updates.</summary>
public sealed class PlanEntryViewModel(AcpPlanEntry entry)
{
    public string Content { get; } = entry.Content;
    public string Status { get; } = entry.Status;
    public bool IsCompleted => Status == "completed";
    public bool IsInProgress => Status == "in_progress";
    public string StatusMark => Status switch
    {
        "completed" => "✓",
        "in_progress" => "◌",
        _ => "○",
    };
    public LucideIconKind Icon => Status switch
    {
        "completed" => LucideIconKind.CircleCheck,
        "in_progress" => LucideIconKind.Loader,
        _ => LucideIconKind.Circle,
    };
}

/// <summary>One tool execution record inside an assistant turn, updated in place by <see cref="ToolCallId"/>.</summary>
public sealed partial class ToolCallItemViewModel : ObservableObject, IDisposable
{
    /// <summary>Maximum characters retained per output stream (Stdout / Stderr / OutputText) to bound memory in long sessions.</summary>
    internal const int MaxOutputChars = 32 * 1024;
    private const int OutputHeadChars = 4 * 1024;
    internal const int MaxDiffLines = 120;
    internal const int MaxRetainedRawDiffChars = 16 * 1024;

    private readonly Action<string>? _openFile;
    private readonly Action<string>? _openDiff;
    private readonly Action<ToolCallItemViewModel>? _openScript;
    private readonly Action<ToolCallItemViewModel>? _openFullOutput;
    private readonly Action<ToolCallItemViewModel>? _openFullDiff;
    private readonly Action<ToolCallItemViewModel>? _exportRaw;
    private readonly ToolOutputSpillStore? _spillStore;
    private ToolOutputSpillStore? _ownedSpillStore;
    private readonly string _spillKeyPrefix;
    private readonly long _startedTimestamp;
    private double? _elapsedSeconds;

    // Cached command metadata recomputed only when CommandText changes.
    private int _commandLineCount;
    private string _singleLineCommandPreview = "";
    private string? _scriptLanguage;

    // Compact diff backing store: DiffLines is populated lazily ONLY when IsExpanded == true to save memory.
    private bool _hasDiff;
    private List<AcpToolDiff>? _rawDiffs;
    private (int Count, ulong Hash)? _rawDiffFingerprint;
    private List<string>? _remoteDiffLines;
    private bool _diffLinesMaterialized;

    // Disk-spilled backing references for outputs > MaxOutputChars or diffs > MaxRetainedRawDiffChars / MaxDiffLines (#99).
    private string? _fullStdoutPath;
    private string? _fullStderrPath;
    private string? _fullOutputTextPath;
    private string? _fullCombinedOutputPath;
    private string? _fullDiffPath;
    private bool _isOutputTruncated;
    private bool _isDiffTruncated;

    public ToolCallItemViewModel(
        string toolCallId,
        Action<string>? openFile = null,
        Action<string>? openDiff = null,
        Action<ToolCallItemViewModel>? openScript = null,
        bool isReplay = false,
        ToolOutputSpillStore? spillStore = null,
        Action<ToolCallItemViewModel>? openFullOutput = null,
        Action<ToolCallItemViewModel>? openFullDiff = null,
        Action<ToolCallItemViewModel>? exportRaw = null)
    {
        ToolCallId = toolCallId;
        _openFile = openFile;
        _openDiff = openDiff;
        _openScript = openScript;
        _spillStore = spillStore;
        _openFullOutput = openFullOutput;
        _openFullDiff = openFullDiff;
        _exportRaw = exportRaw;
        _spillKeyPrefix = $"{(string.IsNullOrWhiteSpace(toolCallId) ? "tool" : toolCallId)}-{Guid.NewGuid():N}";
        _startedTimestamp = isReplay ? 0 : Stopwatch.GetTimestamp();
    }

    public string ToolCallId { get; }

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string? Description { get; set; }
    [ObservableProperty] public partial string Kind { get; set; } = "other";
    [ObservableProperty] public partial string Status { get; set; } = "in_progress";
    [ObservableProperty] public partial string? CommandText { get; set; }
    [ObservableProperty] public partial string? InputSummary { get; set; }
    [ObservableProperty] public partial string? Stdout { get; set; }
    [ObservableProperty] public partial string? Stderr { get; set; }
    [ObservableProperty] public partial int? ExitCode { get; set; }
    [ObservableProperty] public partial string OutputText { get; set; } = "";
    [ObservableProperty] public partial string? PrimaryPath { get; set; }
    [ObservableProperty] public partial int AddedLines { get; set; }
    [ObservableProperty] public partial int RemovedLines { get; set; }
    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool IsBackground { get; set; }

    public ObservableCollection<DiffLineViewModel> DiffLines { get; } = [];

    public bool IsRunning => Status is "pending" or "in_progress";
    public bool IsCompleted => Status == "completed" && !HasFailedExit;
    public bool IsFailed => Status == "failed" || HasFailedExit;
    public bool HasFailedExit => ExitCode.HasValue && ExitCode.Value != 0;
    public bool HasDiff => _hasDiff;
    public bool HasAddedStats => AddedLines > 0;
    public bool HasRemovedStats => RemovedLines > 0;
    public string AddedStatsText => $"+{AddedLines}";
    public string RemovedStatsText => $"-{RemovedLines}";
    public string DiffStatsText => $"+{AddedLines} -{RemovedLines}";
    public bool HasCommand => !string.IsNullOrWhiteSpace(CommandText);
    public int CommandLineCount => _commandLineCount;
    /// <summary>Multi-line or long commands fold into a 1-line text summary with a full-script modal link.</summary>
    public bool IsLargeCommand => HasCommand && (_commandLineCount >= 4 || CommandText!.Length > 180);
    public bool IsCompactCommand => HasCommand && !IsLargeCommand;
    public string? ScriptLanguage => _scriptLanguage;
    public bool HasScriptLanguage => IsLargeCommand && !string.IsNullOrWhiteSpace(_scriptLanguage);
    public string LinesBadgeText => _commandLineCount >= 2 ? AppLangResources.Format(AppLangResourceKind.AgentGuiBashLinesBadge, _commandLineCount) : "";
    public bool ShowLinesBadge => IsLargeCommand && _commandLineCount >= 2;
    public string LinesCollapsedText => AppLangResources.Format(AppLangResourceKind.AgentGuiBashLinesCollapsed, Math.Max(1, _commandLineCount));
    public string SingleLineCommandPreview => _singleLineCommandPreview;
    public bool HasInputSummary => !HasCommand && !string.IsNullOrWhiteSpace(InputSummary);
    public bool HasStdout => !string.IsNullOrWhiteSpace(Stdout);
    public bool HasStderr => !string.IsNullOrWhiteSpace(Stderr);
    public bool HasOutputText => !string.IsNullOrWhiteSpace(OutputText);
    public bool HasExitCode => ExitCode.HasValue;
    public string ExitCodeText => ExitCode.HasValue ? $"exit {ExitCode.Value}" : "";
    public bool HasDetails => HasDiff || HasCommand || HasInputSummary || HasStdout || HasStderr || HasOutputText;
    public bool CanExpand => HasDetails || IsRunning;
    public bool IsRunningWithoutOutput => IsRunning && !HasDiff && !HasStdout && !HasStderr && !HasOutputText;
    public bool CanOpenFile => _openFile is not null && !string.IsNullOrWhiteSpace(PrimaryPath);
    public bool CanOpenDiff => _openDiff is not null && !string.IsNullOrWhiteSpace(PrimaryPath) && (HasDiff || Kind is "edit" or "delete" or "move");
    public bool CanOpenScriptPreview => _openScript is not null && IsLargeCommand;
    public bool IsOutputTruncated => _isOutputTruncated;
    public bool IsDiffTruncated => _isDiffTruncated;
    public string? FullOutputPath
    {
        get
        {
            var path = _fullCombinedOutputPath ?? _fullStdoutPath ?? _fullOutputTextPath ?? _fullStderrPath;
            if (path is not null) (_spillStore ?? _ownedSpillStore)?.FlushPending();
            return path;
        }
    }

    public string? FullDiffPath
    {
        get
        {
            if (_fullDiffPath is not null) (_spillStore ?? _ownedSpillStore)?.FlushPending();
            return _fullDiffPath;
        }
    }
    public bool CanViewFullOutput => _openFullOutput is not null && _isOutputTruncated;
    public bool CanViewFullDiff => _openFullDiff is not null && _isDiffTruncated;
    public bool CanExportRaw => _exportRaw is not null && (_isOutputTruncated || _isDiffTruncated);

    public string DurationText => _elapsedSeconds is >= 0.1
        ? FormatShortDuration(_elapsedSeconds.Value)
        : "";

    public string CopyableOutput
    {
        get
        {
            var parts = new List<string>(5);
            if (!string.IsNullOrWhiteSpace(CommandText)) parts.Add($"$ {CommandText}");
            else if (!string.IsNullOrWhiteSpace(InputSummary)) parts.Add(InputSummary!);
            if (DiffLines.Count > 0)
            {
                parts.Add(string.Join("\n", DiffLines.Select(l => $"{l.Prefix}{l.Text}")));
            }
            else if (_hasDiff && GetRemoteDiffLines(MaxDiffLines) is { Count: > 0 } rawLines)
            {
                parts.Add(string.Join("\n", rawLines));
            }
            if (!string.IsNullOrWhiteSpace(Stdout)) parts.Add(Stdout!);
            if (!string.IsNullOrWhiteSpace(Stderr)) parts.Add(Stderr!);
            if (!string.IsNullOrWhiteSpace(OutputText)) parts.Add(OutputText);
            return string.Join("\n", parts);
        }
    }

    /// <summary>
    /// Formats compact wire diff lines for remote sync without forcing Avalonia <see cref="DiffLines"/> materialization
    /// while the tool step is collapsed.
    /// </summary>
    internal List<string>? GetRemoteDiffLines(int maxLines)
    {
        if (!_hasDiff) return null;
        if (_remoteDiffLines is { Count: > 0 } remote)
        {
            return remote.Count <= maxLines ? [.. remote] : remote.Take(maxLines).ToList();
        }
        if (DiffLines.Count > 0)
        {
            return DiffLines.Take(maxLines).Select(l => l.Prefix + l.Text).ToList();
        }
        if (_rawDiffs is { Count: > 0 } diffs)
        {
            var built = BuildDiffViewModels(diffs, maxLines, out _, out _);
            return built.Count > 0 ? built.Select(l => l.Prefix + l.Text).ToList() : null;
        }
        return null;
    }

    /// <summary>
    /// The raw diffs <see cref="GetRemoteDiffLines"/> renders its lines from, when it has to (the costly case); null
    /// when it copies lines the call already has. The raw diffs are only ever replaced, never changed, so the same
    /// object means the same lines for the same limit.
    /// </summary>
    internal object? RemoteDiffBuildSource =>
        _hasDiff && _remoteDiffLines is not { Count: > 0 } && DiffLines.Count == 0 && _rawDiffs is { Count: > 0 } diffs ? diffs : null;

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            EnsureDiffLinesMaterialized();
            OnPropertyChanged(nameof(CopyableOutput));
        }
        else if (_diffLinesMaterialized || DiffLines.Count > 0)
        {
            DiffLines.Clear();
            _diffLinesMaterialized = false;
        }
    }

    private void EnsureDiffLinesMaterialized()
    {
        if (!_hasDiff)
        {
            if (DiffLines.Count > 0) DiffLines.Clear();
            _diffLinesMaterialized = false;
            return;
        }
        if (_diffLinesMaterialized) return;

        List<DiffLineViewModel> next;
        if (_rawDiffs is { Count: > 0 } diffs)
        {
            next = BuildDiffViewModels(diffs, MaxDiffLines, out _, out _);
        }
        else if (_remoteDiffLines is { Count: > 0 } remote)
        {
            next = BuildDiffViewModelsFromRemote(remote);
        }
        else
        {
            next = [];
        }
        ReconcileCollection(DiffLines, next);
        _diffLinesMaterialized = true;
    }

    partial void OnCommandTextChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            _commandLineCount = 0;
            _singleLineCommandPreview = "";
            _scriptLanguage = null;
        }
        else
        {
            _commandLineCount = CountLines(value);
            _singleLineCommandPreview = BuildSingleLineCommandPreview(value) ?? "";
            _scriptLanguage = DetectScriptLanguage(value);
        }
    }

    private static int CountLines(string text)
    {
        var count = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') count++;
        }
        return count;
    }

    /// <summary>Always a clean single-line header: never explodes on multi-line Bash scripts.</summary>
    public string DisplayTitle
    {
        get
        {
            if (HasCommand && !string.IsNullOrWhiteSpace(Description))
            {
                return ToSingleLine(Description)!;
            }
            if (!string.IsNullOrWhiteSpace(Title))
            {
                var singleTitle = ToSingleLine(Title)!;
                if (HasCommand && Title.Contains('\n'))
                {
                    return SingleLineCommandPreview.Length > 0 ? SingleLineCommandPreview : singleTitle;
                }
                return singleTitle;
            }
            if (HasCommand) return SingleLineCommandPreview;
            if (!string.IsNullOrWhiteSpace(PrimaryPath)) return ToSingleLine(PrimaryPath)!;
            return Kind;
        }
    }

    public string StatusText => IsFailed
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolFailed)
        : IsRunning
            ? AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning)
            : AppLangResources.Get(AppLangResourceKind.AgentGuiToolDone);

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (CanExpand) IsExpanded = !IsExpanded;
    }

    [RelayCommand]
    private void OpenFile()
    {
        if (CanOpenFile)
        {
            _openFile!(PrimaryPath!);
        }
    }

    [RelayCommand]
    private void OpenDiff()
    {
        if (CanOpenDiff)
        {
            _openDiff!(PrimaryPath!);
        }
    }

    [RelayCommand]
    private void OpenScriptPreview()
    {
        if (CanOpenScriptPreview)
        {
            _openScript!(this);
        }
    }

    [RelayCommand]
    private void ViewFullOutput()
    {
        if (CanViewFullOutput)
        {
            _openFullOutput!(this);
        }
    }

    [RelayCommand]
    private void ViewFullDiff()
    {
        if (CanViewFullDiff)
        {
            _openFullDiff!(this);
        }
    }

    [RelayCommand]
    private void ExportRaw()
    {
        if (CanExportRaw)
        {
            _exportRaw!(this);
        }
    }

    /// <summary>
    /// Reads the complete un-truncated output across stdout/stderr/text output, loading spilled streams from disk when truncated.
    /// </summary>
    public string? ReadFullOutput()
    {
        var parts = new List<string>(3);
        var fullStdout = ToolOutputSpillStore.ReadAll(_fullStdoutPath) ?? Stdout;
        var fullStderr = ToolOutputSpillStore.ReadAll(_fullStderrPath) ?? Stderr;
        var fullText = ToolOutputSpillStore.ReadAll(_fullOutputTextPath) ?? OutputText;
        if (!string.IsNullOrWhiteSpace(fullStdout)) parts.Add(fullStdout);
        if (!string.IsNullOrWhiteSpace(fullStderr)) parts.Add(fullStderr);
        if (!string.IsNullOrWhiteSpace(fullText)) parts.Add(fullText);
        return parts.Count > 0 ? string.Join("\n", parts) : null;
    }

    /// <summary>
    /// Reads the complete un-truncated unified diff, loading the spilled diff file from disk when truncated.
    /// </summary>
    public string? ReadFullDiff()
    {
        if (ToolOutputSpillStore.ReadAll(_fullDiffPath) is { Length: > 0 } spilled)
        {
            return spilled;
        }
        if (_rawDiffs is { Count: > 0 } diffs)
        {
            return FormatFullDiffText(diffs);
        }
        if (_remoteDiffLines is { Count: > 0 } remote)
        {
            return string.Join("\n", remote);
        }
        return null;
    }

    /// <summary>Returns a file path on disk containing the full un-truncated output for opening in a viewer tab or exporting.</summary>
    public string? GetOrCreateFullOutputFilePath()
    {
        var store = _spillStore ?? _ownedSpillStore;
        store?.FlushPending();
        var hasStdout = !string.IsNullOrEmpty(Stdout) || _fullStdoutPath is not null;
        var hasStderr = !string.IsNullOrEmpty(Stderr) || _fullStderrPath is not null;
        var hasText = !string.IsNullOrEmpty(OutputText) || _fullOutputTextPath is not null;
        var streamCount = (hasStdout ? 1 : 0) + (hasStderr ? 1 : 0) + (hasText ? 1 : 0);
        if (streamCount == 1)
        {
            if (_fullStdoutPath is not null && File.Exists(_fullStdoutPath)) return _fullStdoutPath;
            if (_fullStderrPath is not null && File.Exists(_fullStderrPath)) return _fullStderrPath;
            if (_fullOutputTextPath is not null && File.Exists(_fullOutputTextPath)) return _fullOutputTextPath;
        }
        var full = ReadFullOutput();
        if (string.IsNullOrEmpty(full)) return null;
        var activeStore = GetOrCreateSpillStore();
        _fullCombinedOutputPath = activeStore.WriteSnapshot($"{_spillKeyPrefix}.full-output.log", full);
        activeStore.FlushPending();
        return _fullCombinedOutputPath;
    }

    /// <summary>Returns a file path on disk containing the full un-truncated diff for opening in a viewer tab or exporting.</summary>
    public string? GetOrCreateFullDiffFilePath()
    {
        (_spillStore ?? _ownedSpillStore)?.FlushPending();
        if (_fullDiffPath is not null && File.Exists(_fullDiffPath)) return _fullDiffPath;
        var full = ReadFullDiff();
        if (string.IsNullOrEmpty(full)) return null;
        var activeStore = GetOrCreateSpillStore();
        _fullDiffPath = activeStore.WriteSnapshot($"{_spillKeyPrefix}.diff", full);
        activeStore.FlushPending();
        return _fullDiffPath;
    }

    private ToolOutputSpillStore GetOrCreateSpillStore() =>
        _spillStore ?? (_ownedSpillStore ??= new ToolOutputSpillStore());

    private void UpdateTruncationFlags(bool notifyOutput, bool notifyDiff)
    {
        var nextOutputTruncated = _fullStdoutPath is not null || _fullStderrPath is not null || _fullOutputTextPath is not null;
        if (nextOutputTruncated != _isOutputTruncated)
        {
            _isOutputTruncated = nextOutputTruncated;
            OnPropertyChanged(nameof(IsOutputTruncated));
            OnPropertyChanged(nameof(FullOutputPath));
            OnPropertyChanged(nameof(CanViewFullOutput));
            OnPropertyChanged(nameof(CanExportRaw));
        }
        else if (notifyOutput && _isOutputTruncated)
        {
            OnPropertyChanged(nameof(FullOutputPath));
        }

        var nextDiffTruncated = _fullDiffPath is not null;
        if (nextDiffTruncated != _isDiffTruncated)
        {
            _isDiffTruncated = nextDiffTruncated;
            OnPropertyChanged(nameof(IsDiffTruncated));
            OnPropertyChanged(nameof(FullDiffPath));
            OnPropertyChanged(nameof(CanViewFullDiff));
            OnPropertyChanged(nameof(CanExportRaw));
        }
        else if (notifyDiff && _isDiffTruncated)
        {
            OnPropertyChanged(nameof(FullDiffPath));
        }
    }

    public void Dispose()
    {
        _ownedSpillStore?.Dispose();
        _ownedSpillStore = null;
    }

    public void Apply(AcpToolCallUpdate update)
    {
        var wasRunning = IsRunning;
        var kindChanged = false;
        var titleChanged = false;
        var descChanged = false;
        var statusChanged = false;
        var commandChanged = false;
        var inputChanged = false;
        var outputChanged = false;
        var exitChanged = false;
        var pathChanged = false;
        var diffChanged = false;

        if (!string.IsNullOrWhiteSpace(update.Kind) && update.Kind != Kind) { Kind = update.Kind; kindChanged = true; }
        if (!string.IsNullOrWhiteSpace(update.Title) && update.Title != Title) { Title = update.Title; titleChanged = true; }
        if (!string.IsNullOrWhiteSpace(update.Description) && update.Description != Description) { Description = update.Description; descChanged = true; }
        if (!string.IsNullOrWhiteSpace(update.Status) && update.Status != Status) { Status = update.Status; statusChanged = true; }
        if (!string.IsNullOrWhiteSpace(update.Command) && update.Command != CommandText) { CommandText = update.Command; commandChanged = true; }
        if (update.IsBackground && !IsBackground) { IsBackground = true; }
        if (update.Stdout is not null)
        {
            if (update.Stdout.Length > MaxOutputChars)
            {
                _fullStdoutPath = GetOrCreateSpillStore().WriteSnapshot($"{_spillKeyPrefix}.stdout.log", update.Stdout);
                _fullCombinedOutputPath = null;
            }
            else if (_fullStdoutPath is not null)
            {
                _fullStdoutPath = null;
                _fullCombinedOutputPath = null;
            }
            var bounded = TruncateOutput(update.Stdout, MaxOutputChars);
            if (bounded != Stdout) { Stdout = bounded; outputChanged = true; }
        }
        if (update.Stderr is not null)
        {
            if (update.Stderr.Length > MaxOutputChars)
            {
                _fullStderrPath = GetOrCreateSpillStore().WriteSnapshot($"{_spillKeyPrefix}.stderr.log", update.Stderr);
                _fullCombinedOutputPath = null;
            }
            else if (_fullStderrPath is not null)
            {
                _fullStderrPath = null;
                _fullCombinedOutputPath = null;
            }
            var bounded = TruncateOutput(update.Stderr, MaxOutputChars);
            if (bounded != Stderr) { Stderr = bounded; outputChanged = true; }
        }
        if (update.ExitCode.HasValue && update.ExitCode != ExitCode) { ExitCode = update.ExitCode; exitChanged = true; }

        if (update.Locations.Count > 0 && string.IsNullOrEmpty(PrimaryPath))
        {
            PrimaryPath = update.Locations[0].Path;
            pathChanged = true;
        }

        if (string.IsNullOrEmpty(InputSummary) && update.RawInput is { ValueKind: System.Text.Json.JsonValueKind.Object } rawIn)
        {
            var summary = SummarizeRawInput(rawIn);
            if (summary != InputSummary) { InputSummary = summary; inputChanged = true; }
        }

        if (update.TextOutputs.Count > 0)
        {
            if (_fullOutputTextPath is not null)
            {
                GetOrCreateSpillStore().AppendChunks($"{_spillKeyPrefix}.output.log", initialPrefix: null, update.TextOutputs);
                _fullCombinedOutputPath = null;
            }
            else
            {
                var additionsTotal = 0;
                for (var i = 0; i < update.TextOutputs.Count; i++)
                {
                    if (OutputText.Length > 0 || i > 0) additionsTotal++;
                    additionsTotal += update.TextOutputs[i].Length;
                }
                if (OutputText.Length + additionsTotal > MaxOutputChars)
                {
                    _fullOutputTextPath = GetOrCreateSpillStore().AppendChunks($"{_spillKeyPrefix}.output.log", OutputText, update.TextOutputs);
                    _fullCombinedOutputPath = null;
                }
            }
            var nextOut = AppendBoundedOutput(OutputText, update.TextOutputs, MaxOutputChars);
            if (nextOut != OutputText) { OutputText = nextOut; outputChanged = true; }
        }
        else if (string.IsNullOrEmpty(Stdout) && string.IsNullOrEmpty(OutputText)
            && update.RawOutput is { ValueKind: System.Text.Json.JsonValueKind.String } rawOutStr
            && rawOutStr.GetString() is { Length: > 0 } rawStr)
        {
            if (rawStr.Length > MaxOutputChars)
            {
                _fullOutputTextPath = GetOrCreateSpillStore().WriteSnapshot($"{_spillKeyPrefix}.output.log", rawStr);
                _fullCombinedOutputPath = null;
            }
            OutputText = TruncateOutput(rawStr, MaxOutputChars);
            outputChanged = true;
        }

        if (update.Diffs.Count > 0)
        {
            for (var i = 0; i < update.Diffs.Count; i++)
            {
                if (string.IsNullOrEmpty(PrimaryPath) && !string.IsNullOrEmpty(update.Diffs[i].Path))
                {
                    PrimaryPath = update.Diffs[i].Path;
                    pathChanged = true;
                }
            }

            var incomingFingerprint = ComputeDiffFingerprint(update.Diffs, out var totalRawDiffChars);
            var sameDiffs = _rawDiffs is not null
                ? DiffListsEqual(_rawDiffs, update.Diffs)
                : (_rawDiffFingerprint.HasValue && _rawDiffFingerprint.Value == incomingFingerprint);

            if (!sameDiffs)
            {
                _rawDiffFingerprint = incomingFingerprint;
                _diffLinesMaterialized = false;

                int added;
                int removed;
                bool hasAny;
                int totalDiffLines;
                if (totalRawDiffChars > MaxRetainedRawDiffChars)
                {
                    // Avoid pinning multi-hundred-KB OldText/NewText payloads forever in _rawDiffs:
                    // materialize only the bounded <= MaxDiffLines preview lines and spill full diff to disk.
                    var built = BuildDiffViewModels(update.Diffs, MaxDiffLines, out added, out removed, out totalDiffLines);
                    hasAny = built.Count > 0 || added > 0 || removed > 0;
                    _rawDiffs = null;
                    _remoteDiffLines = built.Count > 0 ? BuildCompactDiffStrings(built) : null;
                    _fullDiffPath = hasAny
                        ? GetOrCreateSpillStore().WriteSnapshot($"{_spillKeyPrefix}.diff", FormatFullDiffText(update.Diffs))
                        : null;
                    if (IsExpanded)
                    {
                        ReconcileCollection(DiffLines, built);
                        _diffLinesMaterialized = true;
                    }
                }
                else
                {
                    _rawDiffs = [.. update.Diffs];
                    _remoteDiffLines = null;
                    if (IsExpanded)
                    {
                        var nextDiffLines = BuildDiffViewModels(_rawDiffs, MaxDiffLines, out added, out removed, out totalDiffLines);
                        hasAny = nextDiffLines.Count > 0;
                        ReconcileCollection(DiffLines, nextDiffLines);
                        _diffLinesMaterialized = true;
                    }
                    else
                    {
                        ComputeDiffStats(_rawDiffs, out added, out removed, out hasAny, out totalDiffLines);
                    }
                    _fullDiffPath = hasAny && totalDiffLines > MaxDiffLines
                        ? GetOrCreateSpillStore().WriteSnapshot($"{_spillKeyPrefix}.diff", FormatFullDiffText(_rawDiffs))
                        : null;
                }

                if (_hasDiff != hasAny || AddedLines != added || RemovedLines != removed)
                {
                    _hasDiff = hasAny;
                    AddedLines = added;
                    RemovedLines = removed;
                    diffChanged = true;
                }
                else if (hasAny)
                {
                    diffChanged = true;
                }
            }
        }

        UpdateTruncationFlags(outputChanged, diffChanged);

        if (wasRunning && !IsRunning && _startedTimestamp != 0 && _elapsedSeconds is null)
        {
            _elapsedSeconds = Stopwatch.GetElapsedTime(_startedTimestamp).TotalSeconds;
            OnPropertyChanged(nameof(DurationText));
        }

        if (kindChanged || titleChanged || descChanged || commandChanged || pathChanged)
        {
            OnPropertyChanged(nameof(DisplayTitle));
        }
        if (statusChanged || exitChanged)
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(HasFailedExit));
            OnPropertyChanged(nameof(StatusText));
        }
        if (diffChanged)
        {
            OnPropertyChanged(nameof(HasDiff));
            OnPropertyChanged(nameof(HasAddedStats));
            OnPropertyChanged(nameof(HasRemovedStats));
            OnPropertyChanged(nameof(AddedStatsText));
            OnPropertyChanged(nameof(RemovedStatsText));
            OnPropertyChanged(nameof(DiffStatsText));
        }
        if (commandChanged)
        {
            OnPropertyChanged(nameof(HasCommand));
            OnPropertyChanged(nameof(CommandLineCount));
            OnPropertyChanged(nameof(IsLargeCommand));
            OnPropertyChanged(nameof(IsCompactCommand));
            OnPropertyChanged(nameof(ScriptLanguage));
            OnPropertyChanged(nameof(HasScriptLanguage));
            OnPropertyChanged(nameof(LinesBadgeText));
            OnPropertyChanged(nameof(ShowLinesBadge));
            OnPropertyChanged(nameof(LinesCollapsedText));
            OnPropertyChanged(nameof(SingleLineCommandPreview));
            OnPropertyChanged(nameof(CanOpenScriptPreview));
        }
        if (commandChanged || inputChanged)
        {
            OnPropertyChanged(nameof(HasInputSummary));
        }
        if (outputChanged)
        {
            OnPropertyChanged(nameof(HasStdout));
            OnPropertyChanged(nameof(HasStderr));
            OnPropertyChanged(nameof(HasOutputText));
        }
        if (exitChanged)
        {
            OnPropertyChanged(nameof(HasExitCode));
            OnPropertyChanged(nameof(ExitCodeText));
        }
        if (diffChanged || commandChanged || inputChanged || outputChanged || statusChanged)
        {
            OnPropertyChanged(nameof(HasDetails));
            OnPropertyChanged(nameof(CanExpand));
            OnPropertyChanged(nameof(IsRunningWithoutOutput));
        }
        if (pathChanged)
        {
            OnPropertyChanged(nameof(CanOpenFile));
        }
        if (pathChanged || diffChanged || kindChanged)
        {
            OnPropertyChanged(nameof(CanOpenDiff));
        }
        if (IsExpanded && (commandChanged || inputChanged || diffChanged || outputChanged))
        {
            OnPropertyChanged(nameof(CopyableOutput));
        }
    }

    internal void SyncFromRemote(Octopus.Remote.Protocol.AcpToolMessage message)
    {
        var kindChanged = false;
        var titleChanged = false;
        var statusChanged = false;
        var commandChanged = false;
        var outputChanged = false;
        var exitChanged = false;
        var pathChanged = false;
        var diffChanged = false;

        var nextKind = string.IsNullOrWhiteSpace(message.Kind) ? "other" : message.Kind;
        if (!string.Equals(Kind, nextKind, StringComparison.Ordinal)) { Kind = nextKind; kindChanged = true; }

        var nextTitle = message.Title ?? "";
        if (!string.Equals(Title, nextTitle, StringComparison.Ordinal)) { Title = nextTitle; titleChanged = true; }

        var nextStatus = string.IsNullOrWhiteSpace(message.Status) ? "in_progress" : message.Status;
        if (!string.Equals(Status, nextStatus, StringComparison.Ordinal)) { Status = nextStatus; statusChanged = true; }

        var nextCommand = string.IsNullOrWhiteSpace(message.Command) ? null : message.Command;
        if (!string.Equals(CommandText, nextCommand, StringComparison.Ordinal)) { CommandText = nextCommand; commandChanged = true; }

        var nextPath = string.IsNullOrWhiteSpace(message.Path) ? null : message.Path;
        if (!string.Equals(PrimaryPath, nextPath, StringComparison.Ordinal)) { PrimaryPath = nextPath; pathChanged = true; }

        if (ExitCode != message.ExitCode) { ExitCode = message.ExitCode; exitChanged = true; }

        var nextOutput = message.Output ?? "";
        if (!string.Equals(OutputText, nextOutput, StringComparison.Ordinal)) { OutputText = nextOutput; outputChanged = true; }

        var incomingDiff = message.Diff is { Count: > 0 } ? message.Diff : null;
        var remoteDiffChanged = !StringListsEqual(_remoteDiffLines, incomingDiff);
        if (remoteDiffChanged)
        {
            _rawDiffs = null;
            _rawDiffFingerprint = null;
            _remoteDiffLines = incomingDiff is not null ? [.. incomingDiff] : null;
            _hasDiff = _remoteDiffLines is { Count: > 0 };
            _diffLinesMaterialized = false;
            if (IsExpanded)
            {
                EnsureDiffLinesMaterialized();
            }
            else if (DiffLines.Count > 0)
            {
                DiffLines.Clear();
            }
        }
        if (remoteDiffChanged || AddedLines != message.Added || RemovedLines != message.Removed)
        {
            AddedLines = message.Added;
            RemovedLines = message.Removed;
            diffChanged = true;
        }

        if (kindChanged || titleChanged || commandChanged || pathChanged) OnPropertyChanged(nameof(DisplayTitle));
        if (statusChanged || exitChanged)
        {
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(HasFailedExit));
            OnPropertyChanged(nameof(StatusText));
        }
        if (diffChanged)
        {
            OnPropertyChanged(nameof(HasDiff));
            OnPropertyChanged(nameof(HasAddedStats));
            OnPropertyChanged(nameof(HasRemovedStats));
            OnPropertyChanged(nameof(AddedStatsText));
            OnPropertyChanged(nameof(RemovedStatsText));
            OnPropertyChanged(nameof(DiffStatsText));
        }
        if (commandChanged)
        {
            OnPropertyChanged(nameof(HasCommand));
            OnPropertyChanged(nameof(CommandLineCount));
            OnPropertyChanged(nameof(IsLargeCommand));
            OnPropertyChanged(nameof(IsCompactCommand));
            OnPropertyChanged(nameof(ScriptLanguage));
            OnPropertyChanged(nameof(HasScriptLanguage));
            OnPropertyChanged(nameof(LinesBadgeText));
            OnPropertyChanged(nameof(ShowLinesBadge));
            OnPropertyChanged(nameof(LinesCollapsedText));
            OnPropertyChanged(nameof(SingleLineCommandPreview));
            OnPropertyChanged(nameof(CanOpenScriptPreview));
            OnPropertyChanged(nameof(HasInputSummary));
        }
        if (outputChanged)
        {
            OnPropertyChanged(nameof(HasOutputText));
        }
        if (exitChanged)
        {
            OnPropertyChanged(nameof(HasExitCode));
            OnPropertyChanged(nameof(ExitCodeText));
        }
        if (diffChanged || commandChanged || outputChanged || statusChanged)
        {
            OnPropertyChanged(nameof(HasDetails));
            OnPropertyChanged(nameof(CanExpand));
            OnPropertyChanged(nameof(IsRunningWithoutOutput));
        }
        if (pathChanged) OnPropertyChanged(nameof(CanOpenFile));
        if (pathChanged || diffChanged || kindChanged) OnPropertyChanged(nameof(CanOpenDiff));
        if (IsExpanded && (commandChanged || diffChanged || outputChanged)) OnPropertyChanged(nameof(CopyableOutput));
    }

    internal static string FormatShortDuration(double seconds) =>
        seconds < 60
            ? $"{seconds:0.#}s"
            : $"{(int)seconds / 60}m {(int)seconds % 60}s";

    internal static string TruncateOutput(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var headLen = Math.Min(OutputHeadChars, maxChars / 4);
        var tailLen = maxChars - headLen - 48;
        if (tailLen < 128) tailLen = Math.Max(0, maxChars - headLen);
        var omitted = text.Length - headLen - tailLen;
        if (omitted <= 0) return text;
        var headEnd = headLen;
        if (headEnd > 0 && char.IsHighSurrogate(text[headEnd - 1])) headEnd--;
        var tailStart = text.Length - tailLen;
        if (tailStart < text.Length && char.IsLowSurrogate(text[tailStart])) tailStart++;
        return $"{text[..headEnd]}\n… ({omitted:N0} chars truncated) …\n{text[tailStart..]}";
    }

    private static string AppendBoundedOutput(string existing, IReadOnlyList<string> additions, int maxChars)
    {
        var total = existing.Length;
        for (var i = 0; i < additions.Count; i++)
        {
            if (total > 0 || i > 0) total++;
            total += additions[i].Length;
        }
        var sb = new StringBuilder(Math.Min(total, maxChars + 1024));
        if (existing.Length > 0) sb.Append(existing);
        for (var i = 0; i < additions.Count; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(additions[i]);
        }
        return TruncateOutput(sb.ToString(), maxChars);
    }

    internal static string? ToSingleLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : string.Join(' ', parts);
    }

    internal static string? BuildSingleLineCommandPreview(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var lines = command.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0) return null;
        if (lines.Length == 1) return lines[0];
        var first = lines[0];
        return first.Length <= 20 && lines.Length > 1
            ? $"{first} {lines[1]}"
            : first;
    }

    private static string? DetectScriptLanguage(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var firstLine = command.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(firstLine)) return null;
        var tok = firstLine.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (string.IsNullOrEmpty(tok)) return null;
        var exe = Path.GetFileName(tok).ToLowerInvariant();
        return exe switch
        {
            "python3" or "python" or "node" or "bash" or "sh" or "zsh" or "pwsh" or "powershell" or "ruby" or "perl" or "jq" or "dotnet" or "npm" or "pnpm" or "git" or "docker" => exe,
            _ => "bash",
        };
    }

    private static string? SummarizeRawInput(System.Text.Json.JsonElement obj)
    {
        var lines = new List<string>(6);
        foreach (var prop in obj.EnumerateObject())
        {
            if (lines.Count >= 6) break;
            if (prop.Name is "WaitMsBeforeAsync" or "toolSummary") continue;
            var val = prop.Value.ValueKind == System.Text.Json.JsonValueKind.String
                ? prop.Value.GetString()
                : prop.Value.GetRawText();
            if (string.IsNullOrWhiteSpace(val)) continue;
            if (val.Length > 240) val = val[..240] + "…";
            lines.Add($"{prop.Name}: {val}");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    private static (int Count, ulong Hash) ComputeDiffFingerprint(IReadOnlyList<AcpToolDiff> diffs, out int totalChars)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;
        totalChars = 0;
        for (var i = 0; i < diffs.Count; i++)
        {
            var d = diffs[i];
            HashString(ref hash, d.Path);
            HashString(ref hash, d.OldText);
            HashString(ref hash, d.NewText);
            totalChars += (d.OldText?.Length ?? 0) + (d.NewText?.Length ?? 0);
        }
        return (diffs.Count, hash);

        static void HashString(ref ulong h, string? s)
        {
            h ^= 0xFFUL;
            h *= prime;
            if (string.IsNullOrEmpty(s)) return;
            h ^= (uint)s.Length;
            h *= prime;
            for (var i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= prime;
            }
        }
    }

    private static List<string> BuildCompactDiffStrings(List<DiffLineViewModel> lines)
    {
        var result = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            result.Add(lines[i].Prefix + lines[i].Text);
        }
        return result;
    }

    private static bool DiffListsEqual(List<AcpToolDiff>? existing, IReadOnlyList<AcpToolDiff> incoming)
    {
        if (existing is null || existing.Count != incoming.Count) return false;
        for (var i = 0; i < existing.Count; i++)
        {
            if (!string.Equals(existing[i].Path, incoming[i].Path, StringComparison.Ordinal)
                || !string.Equals(existing[i].OldText, incoming[i].OldText, StringComparison.Ordinal)
                || !string.Equals(existing[i].NewText, incoming[i].NewText, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool StringListsEqual(List<string>? existing, IReadOnlyList<string>? incoming)
    {
        var existingCount = existing?.Count ?? 0;
        var incomingCount = incoming?.Count ?? 0;
        if (existingCount != incomingCount) return false;
        for (var i = 0; i < existingCount; i++)
        {
            if (!string.Equals(existing![i], incoming![i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static void ComputeDiffStats(IReadOnlyList<AcpToolDiff> diffs, out int added, out int removed, out bool hasAny, out int totalDiffLines)
    {
        added = 0;
        removed = 0;
        hasAny = false;
        totalDiffLines = 0;
        for (var i = 0; i < diffs.Count; i++)
        {
            var oldLines = SplitLinesNormalized(diffs[i].OldText);
            var newLines = SplitLinesNormalized(diffs[i].NewText);
            var prefix = 0;
            while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix]) prefix++;
            var suffix = 0;
            while (suffix < oldLines.Length - prefix
                && suffix < newLines.Length - prefix
                && oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
            {
                suffix++;
            }
            var oldChanged = oldLines.Length - suffix - prefix;
            var newChanged = newLines.Length - suffix - prefix;
            removed += oldChanged;
            added += newChanged;
            var leadingContext = Math.Min(2, prefix);
            var trailingContext = Math.Min(2, suffix);
            totalDiffLines += leadingContext + oldChanged + newChanged + trailingContext;
            if (oldLines.Length > 0 || newLines.Length > 0) hasAny = true;
        }
    }

    private static List<DiffLineViewModel> BuildDiffViewModels(IReadOnlyList<AcpToolDiff> diffs, int maxLines, out int added, out int removed) =>
        BuildDiffViewModels(diffs, maxLines, out added, out removed, out _);

    private static List<DiffLineViewModel> BuildDiffViewModels(IReadOnlyList<AcpToolDiff> diffs, int maxLines, out int added, out int removed, out int totalDiffLines)
    {
        var result = new List<DiffLineViewModel>(Math.Min(maxLines + 1, 32));
        added = 0;
        removed = 0;
        var remainingBudget = maxLines;
        var overflowLines = 0;
        for (var i = 0; i < diffs.Count; i++)
        {
            var lines = BuildSimpleDiff(diffs[i].OldText, diffs[i].NewText, remainingBudget, ref added, ref removed, ref overflowLines);
            result.AddRange(lines);
            remainingBudget = Math.Max(0, maxLines - result.Count);
        }
        totalDiffLines = result.Count + overflowLines;
        if (overflowLines > 0)
        {
            result.Add(new DiffLineViewModel(" ", $"… ({overflowLines} more lines)", false, false));
        }
        return result;
    }

    internal static string FormatFullDiffText(IReadOnlyList<AcpToolDiff> diffs)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < diffs.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            var d = diffs[i];
            var path = string.IsNullOrWhiteSpace(d.Path) ? "diff" : d.Path.Replace('\\', '/');
            var oldLines = SplitLinesNormalized(d.OldText);
            var newLines = SplitLinesNormalized(d.NewText);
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

            var oldChangedEnd = oldLines.Length - suffix;
            var newChangedEnd = newLines.Length - suffix;
            var contextStart = Math.Max(0, prefix - 3);
            var contextEnd = Math.Min(newLines.Length, newChangedEnd + 3);
            var trailingCount = contextEnd - newChangedEnd;
            var oldCount = (prefix - contextStart) + (oldChangedEnd - prefix) + trailingCount;
            var newCount = (prefix - contextStart) + (newChangedEnd - prefix) + trailingCount;

            sb.Append("--- a/").Append(path).Append('\n');
            sb.Append("+++ b/").Append(path).Append('\n');
            sb.Append("@@ -").Append(contextStart + 1).Append(',').Append(oldCount)
              .Append(" +").Append(contextStart + 1).Append(',').Append(newCount).Append(" @@\n");

            for (var line = contextStart; line < prefix; line++)
            {
                sb.Append(' ').Append(oldLines[line]).Append('\n');
            }
            for (var line = prefix; line < oldChangedEnd; line++)
            {
                sb.Append('-').Append(oldLines[line]).Append('\n');
            }
            for (var line = prefix; line < newChangedEnd; line++)
            {
                sb.Append('+').Append(newLines[line]).Append('\n');
            }
            for (var line = newChangedEnd; line < contextEnd; line++)
            {
                sb.Append(' ').Append(newLines[line]).Append('\n');
            }
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static List<DiffLineViewModel> BuildDiffViewModelsFromRemote(IReadOnlyList<string> lines)
    {
        var result = new List<DiffLineViewModel>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var raw = lines[i];
            if (string.IsNullOrEmpty(raw))
            {
                result.Add(new DiffLineViewModel(" ", "", false, false));
            }
            else if (raw[0] == '+')
            {
                result.Add(new DiffLineViewModel("+", raw[1..], true, false));
            }
            else if (raw[0] == '-')
            {
                result.Add(new DiffLineViewModel("-", raw[1..], false, true));
            }
            else if (raw[0] == ' ')
            {
                result.Add(new DiffLineViewModel(" ", raw[1..], false, false));
            }
            else
            {
                result.Add(new DiffLineViewModel(" ", raw, false, false));
            }
        }
        return result;
    }

    private static List<DiffLineViewModel> BuildSimpleDiff(
        string? oldText,
        string newText,
        int maxLines,
        ref int added,
        ref int removed,
        ref int overflowLines)
    {
        var oldLines = SplitLinesNormalized(oldText);
        var newLines = SplitLinesNormalized(newText);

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

        var oldChangedEnd = oldLines.Length - suffix;
        var newChangedEnd = newLines.Length - suffix;
        removed += oldChangedEnd - prefix;
        added += newChangedEnd - prefix;

        var result = new List<DiffLineViewModel>(Math.Min(maxLines, 32));
        var overflow = 0;
        void AddLine(string linePrefix, string text, bool isAdd, bool isRemove)
        {
            if (result.Count < maxLines)
            {
                result.Add(new DiffLineViewModel(linePrefix, text, isAdd, isRemove));
            }
            else
            {
                overflow++;
            }
        }

        var contextStart = Math.Max(0, prefix - 2);
        for (var i = contextStart; i < prefix; i++)
        {
            AddLine(" ", oldLines[i], false, false);
        }
        for (var i = prefix; i < oldChangedEnd; i++)
        {
            AddLine("-", oldLines[i], false, true);
        }
        for (var i = prefix; i < newChangedEnd; i++)
        {
            AddLine("+", newLines[i], true, false);
        }
        var contextEnd = Math.Min(newLines.Length, newChangedEnd + 2);
        for (var i = newChangedEnd; i < contextEnd; i++)
        {
            AddLine(" ", newLines[i], false, false);
        }

        overflowLines += overflow;
        return result;
    }

    private static bool ReconcileCollection(ObservableCollection<DiffLineViewModel> target, List<DiffLineViewModel> next)
    {
        var changed = false;
        var shared = Math.Min(target.Count, next.Count);
        for (var i = 0; i < shared; i++)
        {
            if (target[i] != next[i])
            {
                target[i] = next[i];
                changed = true;
            }
        }
        while (target.Count > next.Count)
        {
            target.RemoveAt(target.Count - 1);
            changed = true;
        }
        for (var i = shared; i < next.Count; i++)
        {
            target.Add(next[i]);
            changed = true;
        }
        return changed;
    }

    private static string[] SplitLinesNormalized(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Contains('\r') ? text.Replace("\r\n", "\n") : text;
        return normalized.Split('\n');
    }
}

/// <summary>Category of a step recorded inside an <see cref="AssistantTurnItem"/>'s single unified work area.</summary>
public enum WorkStepKind
{
    Thought,
    Tool,
    Plan,
    Text,
}

/// <summary>
/// One pure-text step inside an assistant turn's single unified work area (thinking, tool call, plan, or intermediate text).
/// Visual details are only materialized when <see cref="IsExpanded"/> is toggled on, and immediately released on collapse.
/// </summary>
public sealed partial class WorkStepViewModel : ObservableObject
{
    private const int MaxThoughtChars = 64 * 1024;
    private const int ThoughtPreviewMaxChars = 110;

    private StringBuilder? _thoughtBuffer;
    private string _thoughtText = "";
    private string _thoughtPreview = "";
    private string _noteText = "";
    private string _notePreview = "";
    private bool _isThoughtActive;
    private readonly long _thoughtStartedTimestamp;
    private double? _thoughtElapsedSeconds;
    private ObservableCollection<PlanEntryViewModel>? _planEntries;
    private string? _planMarkdown;
    private Action<string, string>? _openPlanPreview;
    private bool _lastRunning;
    private bool _lastFailed;
    private string _lastVerb = "";
    private string _lastTarget = "";
    private int _lastAdded;
    private int _lastRemoved;
    private string _lastMeta = "";
    private bool _lastCanExpand;
    private bool _hasNonWhitespaceThought;

    private WorkStepViewModel(WorkStepKind stepKind, long startedTimestamp = 0)
    {
        StepKind = stepKind;
        _thoughtStartedTimestamp = startedTimestamp;
    }

    public static WorkStepViewModel CreateThought(string initialText, string? messageId, bool isActive)
    {
        var step = new WorkStepViewModel(WorkStepKind.Thought, isActive ? Stopwatch.GetTimestamp() : 0)
        {
            MessageId = messageId,
            _isThoughtActive = isActive,
            _hasNonWhitespaceThought = !string.IsNullOrWhiteSpace(initialText),
        };
        if (isActive)
        {
            step._thoughtBuffer = new StringBuilder(Math.Max(256, initialText.Length));
            var bounded = initialText.Length <= MaxThoughtChars ? initialText : initialText[..MaxThoughtChars];
            step._thoughtBuffer.Append(bounded);
            step._thoughtText = "";
            step._thoughtPreview = BuildThoughtPreview(step._thoughtBuffer);
        }
        else
        {
            step._thoughtText = ToolCallItemViewModel.TruncateOutput(initialText, MaxThoughtChars);
            step._thoughtPreview = BuildThoughtPreview(step._thoughtText);
        }
        return step;
    }

    public static WorkStepViewModel CreateText(string text, string? messageId = null)
    {
        var trimmed = text.Trim();
        return new WorkStepViewModel(WorkStepKind.Text)
        {
            MessageId = messageId,
            _noteText = trimmed,
            _notePreview = BuildTextPreview(trimmed),
        };
    }

    public static WorkStepViewModel CreateTool(ToolCallItemViewModel tool)
    {
        var step = new WorkStepViewModel(WorkStepKind.Tool) { Tool = tool };
        step.CaptureToolSnapshot();
        return step;
    }

    public static WorkStepViewModel CreatePlan(
        ObservableCollection<PlanEntryViewModel> entries,
        string? markdown,
        Action<string, string>? openPlanPreview = null) =>
        new(WorkStepKind.Plan) { _planEntries = entries, _planMarkdown = markdown, _openPlanPreview = openPlanPreview };

    public WorkStepKind StepKind { get; }
    public string? MessageId { get; internal set; }
    public ToolCallItemViewModel? Tool { get; private init; }
    public ObservableCollection<PlanEntryViewModel>? PlanEntries => _planEntries;
    public string? PlanMarkdown => _planMarkdown;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    public bool IsThought => StepKind == WorkStepKind.Thought;
    public bool IsTool => StepKind == WorkStepKind.Tool;
    public bool IsPlan => StepKind == WorkStepKind.Plan;
    public bool IsText => StepKind == WorkStepKind.Text;
    public bool IsProse => StepKind is WorkStepKind.Thought or WorkStepKind.Text;
    public bool IsRunning => StepKind switch
    {
        WorkStepKind.Tool => Tool!.IsRunning,
        WorkStepKind.Thought => _isThoughtActive,
        _ => false,
    };
    public bool IsFailed => StepKind == WorkStepKind.Tool && Tool!.IsFailed;
    public bool IsCompleted => !IsRunning && !IsFailed;

    public string ThoughtText
    {
        get
        {
            if (_thoughtBuffer is not null && _thoughtText.Length != _thoughtBuffer.Length)
            {
                _thoughtText = _thoughtBuffer.ToString();
            }
            return _thoughtText;
        }
    }
    public string NoteText => _noteText;
    public int ThoughtCharLength => _thoughtBuffer?.Length ?? _thoughtText.Length;
    public bool HasPlanEntries => _planEntries is { Count: > 0 };
    public bool HasPlanMarkdown => !string.IsNullOrWhiteSpace(_planMarkdown);
    public bool HasPlanContent => HasPlanEntries || HasPlanMarkdown;

    /// <summary>Full Markdown representation of this plan step (used for Copy and Expanded Plan Document Reader).</summary>
    public string CopyablePlanMarkdown
    {
        get
        {
            var hasMd = !string.IsNullOrWhiteSpace(_planMarkdown);
            var hasEntries = _planEntries is { Count: > 0 };
            if (!hasMd && !hasEntries) return "";
            if (hasMd && !hasEntries) return _planMarkdown!.Trim();
            var sb = new StringBuilder();
            if (hasEntries)
            {
                for (var i = 0; i < _planEntries!.Count; i++)
                {
                    var e = _planEntries[i];
                    var mark = e.IsCompleted ? "x" : e.IsInProgress ? "~" : " ";
                    sb.Append("- [").Append(mark).Append("] ").AppendLine(e.Content);
                }
            }
            if (hasMd)
            {
                if (sb.Length > 0) sb.AppendLine();
                sb.Append(_planMarkdown!.Trim());
            }
            return sb.ToString().TrimEnd();
        }
    }

    [RelayCommand]
    private void OpenPlanPreview() => TryOpenPlanPreview();

    internal bool TryOpenPlanPreview()
    {
        if (_openPlanPreview is null || !HasPlanContent) return false;
        _openPlanPreview(AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle), CopyablePlanMarkdown);
        return true;
    }

    public string StatusMark => IsFailed ? "✕" : IsExpanded ? "▾" : "·";

    public string Verb => StepKind switch
    {
        WorkStepKind.Thought => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThink),
        WorkStepKind.Plan => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbPlan),
        WorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: false, done: false),
    };

    public bool HasVerb => !string.IsNullOrEmpty(Verb);

    public string ActiveVerb => StepKind switch
    {
        WorkStepKind.Thought => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive),
        WorkStepKind.Plan => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbPlanActive),
        WorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: true, done: false),
    };

    public string DoneVerb => StepKind switch
    {
        WorkStepKind.Thought => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkDone),
        WorkStepKind.Plan => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbPlanDone),
        WorkStepKind.Text => "",
        _ => ResolveToolVerb(Tool?.Kind, active: false, done: true),
    };

    public string Target => StepKind switch
    {
        WorkStepKind.Thought => _thoughtPreview,
        WorkStepKind.Text => _notePreview,
        WorkStepKind.Plan => FormatPlanPreview(),
        _ => Tool!.DisplayTitle,
    };

    public bool HasAddedStats => Tool is { HasAddedStats: true };
    public bool HasRemovedStats => Tool is { HasRemovedStats: true };
    public string AddedStatsText => Tool?.AddedStatsText ?? "";
    public string RemovedStatsText => Tool?.RemovedStatsText ?? "";

    public string TickerStatText
    {
        get
        {
            if (StepKind == WorkStepKind.Tool && Tool is not null)
            {
                if (Tool.HasAddedStats || Tool.HasRemovedStats) return Tool.DiffStatsText;
                if (Tool.IsFailed && Tool.HasExitCode) return Tool.ExitCodeText;
                return Tool.IsRunning ? "" : Tool.DurationText;
            }
            if (StepKind == WorkStepKind.Thought && !_isThoughtActive)
            {
                return _thoughtElapsedSeconds is >= 0.1
                    ? ToolCallItemViewModel.FormatShortDuration(_thoughtElapsedSeconds.Value)
                    : $"{ThoughtCharLength}";
            }
            return "";
        }
    }

    public string MetaText
    {
        get
        {
            if (IsRunning) return AppLangResources.Get(AppLangResourceKind.AgentGuiToolRunning);
            if (StepKind == WorkStepKind.Tool && Tool is not null)
            {
                if (Tool.IsFailed && Tool.HasExitCode) return Tool.ExitCodeText;
                return Tool.DurationText;
            }
            if (StepKind == WorkStepKind.Thought)
            {
                return _thoughtElapsedSeconds is >= 0.1
                    ? ToolCallItemViewModel.FormatShortDuration(_thoughtElapsedSeconds.Value)
                    : $"{ThoughtCharLength}";
            }
            return "";
        }
    }

    public bool HasMeta => !string.IsNullOrEmpty(MetaText);

    public bool CanExpand => StepKind switch
    {
        WorkStepKind.Thought => _hasNonWhitespaceThought,
        WorkStepKind.Text => !string.IsNullOrWhiteSpace(_noteText),
        WorkStepKind.Plan => HasPlanEntries || HasPlanMarkdown,
        _ => Tool?.CanExpand ?? false,
    };

    /// <summary>Lazy detail binding: returns <c>null</c> when collapsed so Avalonia instantiates zero detail controls.</summary>
    public WorkStepViewModel? ExpandedDetail => IsExpanded && CanExpand ? this : null;

    partial void OnIsExpandedChanged(bool value)
    {
        if (Tool is not null && Tool.IsExpanded != value)
        {
            Tool.IsExpanded = value;
        }
        if (value && StepKind == WorkStepKind.Thought && _thoughtBuffer is not null && _thoughtText.Length != _thoughtBuffer.Length)
        {
            _thoughtText = _thoughtBuffer.ToString();
            OnPropertyChanged(nameof(ThoughtText));
        }
        OnPropertyChanged(nameof(StatusMark));
        OnPropertyChanged(nameof(ExpandedDetail));
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (CanExpand) IsExpanded = !IsExpanded;
    }

    internal void AppendThought(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        var prevPreview = _thoughtPreview;
        var prevCanExpand = CanExpand;
        var prevMeta = MetaText;
        var prevHasMeta = HasMeta;

        _thoughtBuffer ??= new StringBuilder(_thoughtText, Math.Max(256, _thoughtText.Length + delta.Length));
        if (_thoughtBuffer.Length < MaxThoughtChars)
        {
            var remaining = MaxThoughtChars - _thoughtBuffer.Length;
            _thoughtBuffer.Append(delta.Length <= remaining ? delta : delta[..remaining]);
        }
        if (!_hasNonWhitespaceThought && !string.IsNullOrWhiteSpace(delta))
        {
            _hasNonWhitespaceThought = true;
        }

        // Compute the 1-line ticker preview directly from the StringBuilder tail without allocating
        // a full string copy on every streamed delta while collapsed (zero LOH churn).
        _thoughtPreview = BuildThoughtPreview(_thoughtBuffer);
        if (IsExpanded)
        {
            _thoughtText = _thoughtBuffer.ToString();
            OnPropertyChanged(nameof(ThoughtText));
        }
        if (!string.Equals(prevPreview, _thoughtPreview, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(Target));
        }
        if (prevCanExpand != CanExpand)
        {
            OnPropertyChanged(nameof(CanExpand));
        }
        var nextMeta = MetaText;
        if (!string.Equals(prevMeta, nextMeta, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(MetaText));
        }
        if (prevHasMeta != HasMeta)
        {
            OnPropertyChanged(nameof(HasMeta));
        }
    }

    internal void SyncThoughtFromRemote(string text, bool isActive)
    {
        var prevPreview = _thoughtPreview;
        var prevCanExpand = CanExpand;
        var prevMeta = MetaText;
        var prevHasMeta = HasMeta;
        var prevRunning = _isThoughtActive;

        var bounded = ToolCallItemViewModel.TruncateOutput(text, MaxThoughtChars);
        var textChanged = !string.Equals(_thoughtText, bounded, StringComparison.Ordinal);
        if (textChanged)
        {
            _thoughtBuffer = null;
            _thoughtText = bounded;
            _hasNonWhitespaceThought = !string.IsNullOrWhiteSpace(bounded);
            _thoughtPreview = BuildThoughtPreview(_thoughtText);
            OnPropertyChanged(nameof(ThoughtText));
        }
        if (prevRunning != isActive)
        {
            _isThoughtActive = isActive;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (!string.Equals(prevPreview, _thoughtPreview, StringComparison.Ordinal)) OnPropertyChanged(nameof(Target));
        if (prevCanExpand != CanExpand) OnPropertyChanged(nameof(CanExpand));
        if (!string.Equals(prevMeta, MetaText, StringComparison.Ordinal)) OnPropertyChanged(nameof(MetaText));
        if (prevHasMeta != HasMeta) OnPropertyChanged(nameof(HasMeta));
    }

    internal void SyncNoteFromRemote(string text)
    {
        var trimmed = text.Trim();
        if (string.Equals(_noteText, trimmed, StringComparison.Ordinal)) return;
        var prevPreview = _notePreview;
        var prevCanExpand = CanExpand;
        _noteText = trimmed;
        _notePreview = BuildTextPreview(trimmed);
        OnPropertyChanged(nameof(NoteText));
        if (!string.Equals(prevPreview, _notePreview, StringComparison.Ordinal)) OnPropertyChanged(nameof(Target));
        if (prevCanExpand != CanExpand) OnPropertyChanged(nameof(CanExpand));
    }

    internal void FinishThought()
    {
        if (!_isThoughtActive) return;
        _isThoughtActive = false;
        if (_thoughtStartedTimestamp != 0 && _thoughtElapsedSeconds is null)
        {
            _thoughtElapsedSeconds = Stopwatch.GetElapsedTime(_thoughtStartedTimestamp).TotalSeconds;
        }
        OnPropertyChanged(nameof(IsRunning));
        OnPropertyChanged(nameof(IsCompleted));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(HasMeta));
    }

    internal void Seal()
    {
        FinishThought();
        if (_thoughtBuffer is not null)
        {
            if (_thoughtText.Length != _thoughtBuffer.Length)
            {
                _thoughtText = _thoughtBuffer.ToString();
                _thoughtPreview = BuildThoughtPreview(_thoughtText);
                OnPropertyChanged(nameof(ThoughtText));
                OnPropertyChanged(nameof(Target));
            }
            _thoughtBuffer = null;
        }
    }

    private void CaptureToolSnapshot()
    {
        _lastRunning = IsRunning;
        _lastFailed = IsFailed;
        _lastVerb = Verb;
        _lastTarget = Target;
        _lastAdded = Tool?.AddedLines ?? 0;
        _lastRemoved = Tool?.RemovedLines ?? 0;
        _lastMeta = MetaText;
        _lastCanExpand = CanExpand;
    }

    internal void NotifyToolUpdated()
    {
        var running = IsRunning;
        var failed = IsFailed;
        var verb = Verb;
        var target = Target;
        var added = Tool?.AddedLines ?? 0;
        var removed = Tool?.RemovedLines ?? 0;
        var meta = MetaText;
        var canExpand = CanExpand;

        if (_lastRunning != running)
        {
            _lastRunning = running;
            OnPropertyChanged(nameof(IsRunning));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(StatusMark));
        }
        if (_lastFailed != failed)
        {
            _lastFailed = failed;
            OnPropertyChanged(nameof(IsFailed));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(StatusMark));
        }
        if (!string.Equals(_lastVerb, verb, StringComparison.Ordinal))
        {
            _lastVerb = verb;
            OnPropertyChanged(nameof(Verb));
            OnPropertyChanged(nameof(ActiveVerb));
            OnPropertyChanged(nameof(DoneVerb));
        }
        if (!string.Equals(_lastTarget, target, StringComparison.Ordinal))
        {
            _lastTarget = target;
            OnPropertyChanged(nameof(Target));
        }
        if (_lastAdded != added)
        {
            var had = _lastAdded > 0;
            _lastAdded = added;
            if (had != (added > 0)) OnPropertyChanged(nameof(HasAddedStats));
            OnPropertyChanged(nameof(AddedStatsText));
        }
        if (_lastRemoved != removed)
        {
            var had = _lastRemoved > 0;
            _lastRemoved = removed;
            if (had != (removed > 0)) OnPropertyChanged(nameof(HasRemovedStats));
            OnPropertyChanged(nameof(RemovedStatsText));
        }
        if (!string.Equals(_lastMeta, meta, StringComparison.Ordinal))
        {
            var had = _lastMeta.Length > 0;
            _lastMeta = meta;
            OnPropertyChanged(nameof(MetaText));
            if (had != (meta.Length > 0)) OnPropertyChanged(nameof(HasMeta));
        }
        if (_lastCanExpand != canExpand)
        {
            _lastCanExpand = canExpand;
            OnPropertyChanged(nameof(CanExpand));
        }
    }

    internal void UpdatePlan(string? markdown)
    {
        if (!string.IsNullOrWhiteSpace(markdown)) _planMarkdown = markdown;
        OnPropertyChanged(nameof(PlanEntries));
        OnPropertyChanged(nameof(PlanMarkdown));
        OnPropertyChanged(nameof(HasPlanEntries));
        OnPropertyChanged(nameof(HasPlanMarkdown));
        OnPropertyChanged(nameof(HasPlanContent));
        OnPropertyChanged(nameof(CopyablePlanMarkdown));
        OnPropertyChanged(nameof(Target));
        OnPropertyChanged(nameof(CanExpand));
    }

    private string FormatPlanPreview()
    {
        if (_planEntries is { Count: > 0 })
        {
            var done = 0;
            string? active = null;
            for (var i = 0; i < _planEntries.Count; i++)
            {
                var entry = _planEntries[i];
                if (entry.IsCompleted) done++;
                else if (active is null && entry.IsInProgress) active = entry.Content;
            }
            active ??= _planEntries[0].Content;
            var single = ToolCallItemViewModel.ToSingleLine(active) ?? "";
            return $"{done}/{_planEntries.Count} · {single}";
        }
        return ToolCallItemViewModel.ToSingleLine(_planMarkdown)
            ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle);
    }

    private static string BuildThoughtPreview(StringBuilder sb)
    {
        var end = sb.Length;
        while (end > 0 && char.IsWhiteSpace(sb[end - 1])) end--;
        if (end == 0) return "";

        var lineStart = end;
        while (lineStart > 0 && sb[lineStart - 1] != '\n') lineStart--;
        var trimStart = lineStart;
        while (trimStart < end && char.IsWhiteSpace(sb[trimStart])) trimStart++;
        if (trimStart >= end)
        {
            trimStart = 0;
            while (trimStart < end && char.IsWhiteSpace(sb[trimStart])) trimStart++;
        }

        var len = end - trimStart;
        if (len <= 0) return "";
        if (len <= ThoughtPreviewMaxChars) return sb.ToString(trimStart, len);
        return string.Concat(sb.ToString(trimStart, ThoughtPreviewMaxChars), "…");
    }

    private static string BuildThoughtPreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        // Prefer the latest non-empty line so the 3-line ticker reflects live reasoning progress.
        var end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1])) end--;
        if (end == 0) return "";
        var lineStart = text.LastIndexOf('\n', end - 1) + 1;
        var slice = text.AsSpan(lineStart, end - lineStart).Trim();
        if (slice.IsEmpty) slice = text.AsSpan(0, end).Trim();
        if (slice.Length <= ThoughtPreviewMaxChars) return slice.ToString();
        return string.Concat(slice[..ThoughtPreviewMaxChars], "…");
    }

    private static string BuildTextPreview(string text)
    {
        var single = ToolCallItemViewModel.ToSingleLine(text);
        if (string.IsNullOrEmpty(single)) return "";
        return single.Length <= ThoughtPreviewMaxChars
            ? single
            : string.Concat(single.AsSpan(0, ThoughtPreviewMaxChars), "…");
    }

    private static string ResolveToolVerb(string? kind, bool active, bool done) => (kind, active, done) switch
    {
        ("read", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbReadActive),
        ("read", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbReadDone),
        ("read", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbRead),

        ("search", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearchActive),
        ("search", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearchDone),
        ("search", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbSearch),

        ("edit", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEditActive),
        ("edit", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEditDone),
        ("edit", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbEdit),

        ("delete", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDeleteActive),
        ("delete", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDeleteDone),
        ("delete", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbDelete),

        ("move", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMoveActive),
        ("move", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMoveDone),
        ("move", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbMove),

        ("execute", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExecActive),
        ("execute", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExecDone),
        ("execute", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbExec),

        ("fetch", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetchActive),
        ("fetch", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetchDone),
        ("fetch", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbFetch),

        ("think", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive),
        ("think", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkDone),
        ("think", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThink),

        ("image", true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImageActive),
        ("image", false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImageDone),
        ("image", _, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbImage),

        (_, true, _) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOtherActive),
        (_, false, true) => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOtherDone),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbOther),
    };
}

/// <summary>One fixed slot inside the Scheme C 5-line sliding live ticker window (mutated in place, zero allocation).</summary>
public sealed partial class WorkTickerLineViewModel : ObservableObject
{
    [ObservableProperty] public partial bool IsVisible { get; set; }
    [ObservableProperty] public partial double RowOpacity { get; set; } = 1.0;
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsFailed { get; set; }
    [ObservableProperty] public partial bool IsThought { get; set; }
    [ObservableProperty] public partial object? StepKey { get; set; }
    [ObservableProperty] public partial string Verb { get; set; } = "";
    [ObservableProperty] public partial string Target { get; set; } = "";
    [ObservableProperty] public partial string StatText { get; set; } = "";

    public bool IsCompleted => !IsRunning && !IsFailed;
    public bool IsActiveThought => IsThought && IsRunning;
    public bool HasStat => !string.IsNullOrEmpty(StatText);

    public void SetFrom(WorkStepViewModel step, double opacity)
    {
        var running = step.IsRunning;
        var failed = step.IsFailed;
        var thought = step.IsThought;
        var verb = running ? step.ActiveVerb : step.DoneVerb;
        var target = step.Target;
        var stat = step.TickerStatText;

        IsVisible = true;
        RowOpacity = opacity;
        var activeThoughtChanged = IsActiveThought != (thought && running);
        if (IsRunning != running)
        {
            IsRunning = running;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (IsFailed != failed)
        {
            IsFailed = failed;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (IsThought != thought)
        {
            IsThought = thought;
        }
        if (activeThoughtChanged)
        {
            OnPropertyChanged(nameof(IsActiveThought));
        }
        // Assign StepKey before Target so TickerTargetText knows whether this is the same step updating in place.
        StepKey = step;
        Verb = verb;
        Target = target;
        if (StatText != stat)
        {
            StatText = stat;
            OnPropertyChanged(nameof(HasStat));
        }
    }

    public void SetPreparing(object preparingKey)
    {
        IsVisible = true;
        RowOpacity = 1.0;
        var activeThoughtChanged = !IsActiveThought;
        if (!IsRunning)
        {
            IsRunning = true;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (IsFailed)
        {
            IsFailed = false;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (!IsThought)
        {
            IsThought = true;
        }
        if (activeThoughtChanged)
        {
            OnPropertyChanged(nameof(IsActiveThought));
        }
        StepKey = preparingKey;
        Verb = AppLangResources.Get(AppLangResourceKind.AgentGuiStepVerbThinkActive);
        Target = AppLangResources.Get(AppLangResourceKind.AgentGuiWorkPreparing);
        if (StatText.Length > 0)
        {
            StatText = "";
            OnPropertyChanged(nameof(HasStat));
        }
    }

    public void CopyFrom(WorkTickerLineViewModel source)
    {
        IsVisible = source.IsVisible;
        RowOpacity = source.RowOpacity;
        var activeThoughtChanged = IsActiveThought != source.IsActiveThought;
        if (IsRunning != source.IsRunning)
        {
            IsRunning = source.IsRunning;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (IsFailed != source.IsFailed)
        {
            IsFailed = source.IsFailed;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (IsThought != source.IsThought)
        {
            IsThought = source.IsThought;
        }
        if (activeThoughtChanged)
        {
            OnPropertyChanged(nameof(IsActiveThought));
        }
        StepKey = source.StepKey;
        Verb = source.Verb;
        Target = source.Target;
        if (StatText != source.StatText)
        {
            StatText = source.StatText;
            OnPropertyChanged(nameof(HasStat));
        }
    }

    public void Clear()
    {
        IsVisible = false;
        var activeThoughtChanged = IsActiveThought;
        if (IsRunning)
        {
            IsRunning = false;
            OnPropertyChanged(nameof(IsCompleted));
        }
        if (activeThoughtChanged)
        {
            OnPropertyChanged(nameof(IsActiveThought));
        }
        StepKey = null;
    }
}

/// <summary>
/// Fixed 5-slot live ticker window (Scheme C) materialized ONLY while a turn is actively running and collapsed.
/// Immediately detached (set to <c>null</c>) once the turn finishes or expands so idle turns keep zero ticker visuals.
/// </summary>
public sealed class WorkTickerViewModel : IWorkTickerSource
{
    public const int MaxLines = WorkTickerViewport.MaxVisibleRows;

    private static readonly object PreparingKey = new();

    private readonly WorkTickerLineViewModel[] _lines = CreateSlots(MaxLines);
    private readonly WorkTickerLineViewModel[] _exits = CreateSlots(MaxLines);
    private readonly object?[] _prevKeys = new object?[MaxLines];
    private readonly object?[] _nextKeys = new object?[MaxLines];
    private readonly WorkStepViewModel?[] _selected = new WorkStepViewModel?[MaxLines];

    private bool _hasSynced;
    private int _prevCount;

    private static WorkTickerLineViewModel[] CreateSlots(int count)
    {
        var slots = new WorkTickerLineViewModel[count];
        for (var i = 0; i < count; i++) slots[i] = new WorkTickerLineViewModel();
        return slots;
    }

    public WorkTickerLineViewModel Line0 => _lines[0];
    public WorkTickerLineViewModel Line1 => _lines[1];
    public WorkTickerLineViewModel Line2 => _lines[2];
    public WorkTickerLineViewModel Line3 => _lines[3];
    public WorkTickerLineViewModel Line4 => _lines[4];

    internal WorkTickerLineViewModel Exit0 => _exits[0];
    internal WorkTickerLineViewModel Exit1 => _exits[1];
    internal WorkTickerLineViewModel Exit2 => _exits[2];
    internal WorkTickerLineViewModel Exit3 => _exits[3];
    internal WorkTickerLineViewModel Exit4 => _exits[4];

    public int VisibleCount => _prevCount;

    object IWorkTickerSource.GetLine(int index) => _lines[index];
    object IWorkTickerSource.GetExit(int index) => _exits[index];

    public event Action<int, int>? Updated;

    public void ClearExiting()
    {
        for (var i = 0; i < _exits.Length; i++) _exits[i].Clear();
    }

    public void Sync(IReadOnlyList<WorkStepViewModel> steps)
    {
        Array.Clear(_selected);
        Array.Clear(_nextKeys);
        var count = 0;

        // Intermediate text steps stay in the expanded work area only; the 5-line live ticker focuses on work operations.
        var nonTextCount = 0;
        var runningCount = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i].StepKind == WorkStepKind.Text) continue;
            nonTextCount++;
            if (steps[i].IsRunning) runningCount++;
        }

        var preparing = nonTextCount == 0;

        if (preparing)
        {
            count = 1;
            _nextKeys[0] = PreparingKey;
        }
        else
        {
            // Keep the latest MaxLines non-text steps in strict chronological creation order so
            // parallel tools never reshuffle mid-flight when an earlier tool completes after a later one.
            var skip = Math.Max(0, nonTextCount - MaxLines);
            for (var i = 0; i < steps.Count && count < MaxLines; i++)
            {
                if (steps[i].StepKind == WorkStepKind.Text) continue;
                if (skip > 0) { skip--; continue; }
                _selected[count] = steps[i];
                _nextKeys[count] = steps[i];
                count++;
            }
        }

        var shift = _hasSynced
            ? WorkTickerShift.Compute(_prevKeys, _prevCount, _nextKeys, count)
            : 0;
        var prevCount = _prevCount;

        if (shift > 0)
        {
            ShiftExiting(shift);
        }

        if (preparing)
        {
            _lines[0].SetPreparing(PreparingKey);
            for (var i = 1; i < MaxLines; i++) _lines[i].Clear();
        }
        else
        {
            for (var i = 0; i < count; i++)
            {
                _lines[i].SetFrom(_selected[i]!, WorkTickerViewport.ComputeRowOpacity(i, count));
            }
            for (var i = count; i < MaxLines; i++) _lines[i].Clear();
        }

        var wasSynced = _hasSynced;
        _hasSynced = true;
        _prevCount = count;
        Array.Copy(_nextKeys, _prevKeys, MaxLines);

        if (wasSynced && (shift > 0 || prevCount != count))
        {
            Updated?.Invoke(shift, count);
        }
    }

    private void ShiftExiting(int shift)
    {
        var clamped = Math.Clamp(shift, 1, MaxLines);
        for (var dst = MaxLines - 1; dst >= clamped; dst--)
        {
            _exits[dst].CopyFrom(_exits[dst - clamped]);
        }
        for (var i = 0; i < clamped; i++)
        {
            _exits[clamped - 1 - i].CopyFrom(_lines[i]);
        }
    }
}

/// <summary>
/// An independent Markdown response segment for an assistant turn.
/// Backed natively by StreamMark's <see cref="MarkdownStream"/> during live streaming (worker-thread incremental
/// parsing, incremental syntax highlighting, and VSync pacing with zero full-document reparses) and by a static
/// <see cref="StaticText"/> string for replayed / pre-completed turns so historical messages hold zero stream timers.
/// </summary>
public sealed partial class MarkdownBlockViewModel : ObservableObject, IDisposable
{
    private readonly bool _staticOnly;
    private StringBuilder? _liveBuffer;
    private MarkdownStream? _stream;
    private string? _staticText;
    private bool _disposed;

    public MarkdownBlockViewModel(string initialText, string? messageId = null, bool sealedInitial = false)
    {
        MessageId = messageId;
        _staticOnly = sealedInitial;
        if (!sealedInitial)
        {
            _liveBuffer = new StringBuilder(Math.Max(256, initialText.Length));
            _liveBuffer.Append(initialText);
            _stream = AgentMarkdownLinks.Services.CreateStream();
            _stream.ShowCaret = false;
            if (initialText.Length > 0)
            {
                _stream.Push(initialText);
            }
        }
        else
        {
            _staticText = initialText;
        }
    }

    public string? MessageId { get; internal set; }

    /// <summary>Active StreamMark stream while live streaming (null for static / replayed blocks).</summary>
    public MarkdownStream? Stream => _stream;

    /// <summary>Static Markdown text used when no <see cref="Stream"/> is attached (replayed or sealed blocks).</summary>
    public string? StaticText => _staticText ?? (_staticOnly ? _liveBuffer?.ToString() : null);

    public bool HasLiveText => CharLength > 0;

    public int CharLength => _liveBuffer?.Length ?? (_staticText?.Length ?? 0);

    internal bool EndsWithDoubleNewline
    {
        get
        {
            if (_liveBuffer is not null)
            {
                return _liveBuffer.Length >= 2
                    && _liveBuffer[^2] == '\n'
                    && _liveBuffer[^1] == '\n';
            }
            return _staticText is not null && _staticText.EndsWith("\n\n", StringComparison.Ordinal);
        }
    }

    public string Text => _liveBuffer is not null ? _liveBuffer.ToString() : (_staticText ?? "");

    public void Append(string delta)
    {
        if (_disposed || string.IsNullOrEmpty(delta)) return;
        var hadContent = HasLiveText;

        if (_liveBuffer is null)
        {
            var existing = _staticText ?? "";
            _liveBuffer = new StringBuilder(existing, Math.Max(256, existing.Length + delta.Length));
            _staticText = null;
            if (!_staticOnly && _stream is null)
            {
                _stream = AgentMarkdownLinks.Services.CreateStream();
                _stream.ShowCaret = false;
                if (existing.Length > 0) _stream.Push(existing);
                OnPropertyChanged(nameof(Stream));
                OnPropertyChanged(nameof(StaticText));
            }
        }

        _liveBuffer.Append(delta);
        _stream?.Push(delta);

        if (!hadContent && HasLiveText) OnPropertyChanged(nameof(HasLiveText));
        if (_staticOnly) OnPropertyChanged(nameof(StaticText));
        OnPropertyChanged(nameof(Text));
    }

    /// <summary>Completes the StreamMark stream, releases it so <see cref="BoundMarkdown"/> switches to a clean static render, and releases the mutable streaming buffer once the block finishes (#61).</summary>
    public void Seal()
    {
        if (_disposed) return;
        var stream = _stream;
        var hadStream = stream is not null;
        if (hadStream)
        {
            _stream = null;
            try { stream!.Complete(); } catch { }
        }
        if (_liveBuffer is not null)
        {
            _staticText = _liveBuffer.ToString();
            _liveBuffer = null;
            OnPropertyChanged(nameof(StaticText));
            OnPropertyChanged(nameof(Text));
        }
        if (hadStream)
        {
            OnPropertyChanged(nameof(Stream));
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _liveBuffer = null;
        if (_stream is { } s)
        {
            _stream = null;
            try { s.Complete(); } catch { }
        }
    }
}

/// <summary>The full picture behind a conversation thumbnail, alive until <see cref="Dispose"/> (the viewer closing).</summary>
internal sealed class ConversationOriginalImage(IImage image, IDisposable owner) : IDisposable
{
    private IDisposable? _owner = owner;

    public IImage Image { get; } = image;

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Dispose();
}

/// <summary>
/// An inline generated image canvas rendered by <see cref="ImageReveal"/> inside an <see cref="AssistantTurnItem"/>.
/// Supports live queued / generating / progress / preview / done / error transitions as well as direct ACP image blocks.
/// </summary>
public sealed partial class ImageGenerationItemViewModel : ObservableObject, IDisposable
{
    /// <summary>Widest the inline thumbnail is shown (dp); the full picture opens in a viewer on click.</summary>
    public const double ThumbnailMaxWidthDip = 320;
    /// <summary>Tallest the inline thumbnail is shown (dp), so portrait pictures don't take over the timeline.</summary>
    internal const double ThumbnailMaxHeightDip = 280;
    /// <summary>
    /// Longest side the thumbnail is decoded at: 2× Retina of the thumbnail box. A 2K/4K output costs ~1.6 MB of RGBA
    /// instead of 16–64 MB; the full picture is only decoded while the viewer is open.
    /// </summary>
    internal const int ThumbnailMaxSidePx = 640;
    /// <summary>The thumbnail box, also applied to Markdown images in the conversation (<c>MarkdownServices.ImageMaxSize</c>).</summary>
    internal static Size ThumbnailMaxSize => new(ThumbnailMaxWidthDip, ThumbnailMaxHeightDip);
    private const int SyncDecodeMaxBase64Chars = 96 * 1024;
    private const long SyncDecodeMaxFileBytes = 64 * 1024;

    private readonly Action<string>? _openFile;
    private readonly string? _workingDirectory;
    private readonly MarkdownImageCacheService? _imageCache;
    private Bitmap? _currentBitmap;
    private ImageLease? _remoteLease;
    private int _decodeGeneration;
    private bool _decodePending;
    private string? _lastSourceKey;
    private string? _cachedBase64;
    private string? _cachedMimeType;
    private string? _materializedTempPath;
    private bool _disposed;

    public ImageGenerationItemViewModel(
        string id,
        Action<string>? openFile = null,
        string? workingDirectory = null,
        bool isReplay = false,
        MarkdownImageCacheService? imageCache = null)
    {
        Id = id;
        _openFile = openFile;
        _workingDirectory = workingDirectory;
        _imageCache = imageCache;
        IsReplay = isReplay;
        Seed = Math.Abs(StringComparer.Ordinal.GetHashCode(id)) % 997 + 1;
        Labels = CreateLocalizedLabels();
    }

    public string Id { get; }
    public bool IsReplay { get; }
    public int Seed { get; }
    public ImageRevealLabels Labels { get; }

    [ObservableProperty] public partial IImage? Source { get; private set; }
    [ObservableProperty] public partial ImageRevealStatus? RevealStatus { get; private set; }
    [ObservableProperty] public partial double? Progress { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayWidth))]
    public partial double AspectRatio { get; private set; } = 1.0;
    [ObservableProperty] public partial string? Prompt { get; private set; }
    [ObservableProperty] public partial string? AltText { get; private set; }
    [ObservableProperty] public partial string? ErrorMessage { get; private set; }
    [ObservableProperty] public partial string? FilePath { get; private set; }
    /// <summary>The http(s) URL the image was loaded from, when the tool returned one (carried to remote mirrors).</summary>
    public string? SourceUri { get; private set; }

    public bool HasPrompt => !string.IsNullOrWhiteSpace(Prompt);
    public bool HasFilePath => !string.IsNullOrWhiteSpace(FilePath);

    /// <summary>Thumbnail width (dp) that keeps the picture inside the <see cref="ThumbnailMaxWidthDip"/> × <see cref="ThumbnailMaxHeightDip"/> box.</summary>
    public double DisplayWidth => Math.Round(Math.Min(ThumbnailMaxWidthDip, ThumbnailMaxHeightDip * AspectRatio));

    /// <summary>Whether clicking the thumbnail can open the full picture (it is shown and its source is still reachable).</summary>
    public bool CanViewOriginal => !_disposed
        && Source is not null
        && (RevealStatus is null or ImageRevealStatus.Done)
        && (!string.IsNullOrWhiteSpace(FilePath)
            || !string.IsNullOrWhiteSpace(_materializedTempPath)
            || !string.IsNullOrWhiteSpace(_cachedBase64)
            || !string.IsNullOrWhiteSpace(SourceUri));

    /// <summary>Hover hint on a thumbnail that opens the full picture; null (no tooltip) while it can't.</summary>
    public string? ViewOriginalTip => CanViewOriginal ? AppLangResources.Get(AppLangResourceKind.AgentGuiImageViewOriginal) : null;

    partial void OnSourceChanged(IImage? value) => NotifyCanViewOriginal();

    partial void OnRevealStatusChanged(ImageRevealStatus? value) => NotifyCanViewOriginal();

    private void NotifyCanViewOriginal()
    {
        OnPropertyChanged(nameof(CanViewOriginal));
        OnPropertyChanged(nameof(ViewOriginalTip));
    }

    public bool CanOpenImage => _openFile is not null
        && (RevealStatus is null or ImageRevealStatus.Done)
        && (!string.IsNullOrWhiteSpace(FilePath)
            || !string.IsNullOrWhiteSpace(_materializedTempPath)
            || !string.IsNullOrWhiteSpace(_cachedBase64));

    public string FileDisplayName => string.IsNullOrWhiteSpace(FilePath)
        ? ""
        : Path.GetFileName(FilePath);

    [RelayCommand]
    private void OpenImage()
    {
        if (!CanOpenImage || _openFile is null) return;
        if (ResolveExistingFilePath(FilePath, _workingDirectory) is { } existing)
        {
            _openFile(existing);
            return;
        }
        if (TryMaterializeBase64ToTempFile() is { } tempPath)
        {
            _openFile(tempPath);
        }
    }

    public void ApplyToolUpdate(AcpToolCallUpdate update, AcpImageContent? image)
    {
        if (_disposed) return;

        if (!string.IsNullOrWhiteSpace(update.ImagePrompt))
        {
            SetPrompt(update.ImagePrompt!);
        }
        else if (string.IsNullOrWhiteSpace(Prompt) && !string.IsNullOrWhiteSpace(update.Description))
        {
            SetPrompt(update.Description!);
        }

        if (update.ImageAspectRatio is > 0.2 and <= 4.0)
        {
            AspectRatio = Math.Clamp(update.ImageAspectRatio.Value, 0.45, 2.4);
        }
        if (update.ImageProgress is >= 0.0 and <= 1.0)
        {
            Progress = update.ImageProgress.Value;
        }

        if (image is not null)
        {
            ApplyImageContent(image);
        }

        var status = update.Status?.Trim().ToLowerInvariant();
        if (status == "failed")
        {
            ErrorMessage = FirstNonEmpty(update.Stderr, update.TextOutputs.FirstOrDefault(), AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed));
            RevealStatus = ImageRevealStatus.Error;
        }
        else if (status == "completed")
        {
            if (Source is not null || _decodePending)
            {
                ErrorMessage = null;
                Progress = null;
                RevealStatus = IsReplay ? null : ImageRevealStatus.Done;
            }
            else
            {
                ErrorMessage = FirstNonEmpty(update.Stderr, update.TextOutputs.FirstOrDefault(), AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed));
                RevealStatus = ImageRevealStatus.Error;
            }
        }
        else if (status == "pending")
        {
            if (RevealStatus is null or ImageRevealStatus.Queued)
            {
                RevealStatus = ImageRevealStatus.Queued;
            }
        }
        else
        {
            RevealStatus = ImageRevealStatus.Generating;
        }

        NotifyComputedProperties();
    }

    public void ApplyDirectImage(AcpImageContent image)
    {
        if (_disposed) return;
        ApplyImageContent(image);
        if (Source is not null || _decodePending)
        {
            ErrorMessage = null;
            Progress = null;
            RevealStatus = IsReplay ? null : ImageRevealStatus.Done;
        }
        else
        {
            ErrorMessage = AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed);
            RevealStatus = ImageRevealStatus.Error;
        }
        NotifyComputedProperties();
    }

    public void SettleOnTurnComplete(string? turnError)
    {
        if (_disposed) return;
        if (RevealStatus is ImageRevealStatus.Queued or ImageRevealStatus.Generating)
        {
            if ((Source is not null || _decodePending) && string.IsNullOrWhiteSpace(turnError))
            {
                ErrorMessage = null;
                Progress = null;
                RevealStatus = ImageRevealStatus.Done;
            }
            else
            {
                ErrorMessage = string.IsNullOrWhiteSpace(turnError)
                    ? AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed)
                    : turnError;
                RevealStatus = ImageRevealStatus.Error;
            }
            NotifyComputedProperties();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _decodeGeneration);
        _decodePending = false;
        _cachedBase64 = null;
        Source = null;
        var bmp = _currentBitmap;
        var remoteLease = _remoteLease;
        _currentBitmap = null;
        _remoteLease = null;
        if (bmp is not null)
        {
            try { bmp.Dispose(); } catch { }
        }
        remoteLease?.Dispose();
    }

    private void SetPrompt(string value)
    {
        var single = ToolCallItemViewModel.ToSingleLine(value);
        if (string.IsNullOrWhiteSpace(single)) return;
        if (Prompt != single)
        {
            Prompt = single;
            OnPropertyChanged(nameof(HasPrompt));
        }
        if (string.IsNullOrWhiteSpace(AltText))
        {
            AltText = single;
        }
    }

    private void ApplyImageContent(AcpImageContent image)
    {
        if (!string.IsNullOrWhiteSpace(image.AltText))
        {
            AltText = image.AltText;
            if (string.IsNullOrWhiteSpace(Prompt))
            {
                SetPrompt(image.AltText!);
            }
        }
        if (image.Width is > 0 && image.Height is > 0)
        {
            AspectRatio = Math.Clamp((double)image.Width.Value / image.Height.Value, 0.45, 2.4);
        }
        if (!string.IsNullOrWhiteSpace(image.FilePath))
        {
            FilePath = image.FilePath;
            OnPropertyChanged(nameof(HasFilePath));
            OnPropertyChanged(nameof(FileDisplayName));
        }

        var existingFile = ResolveExistingFilePath(FilePath ?? image.FilePath, _workingDirectory);
        if (!string.IsNullOrWhiteSpace(image.Base64Data))
        {
            _cachedMimeType = image.MimeType ?? _cachedMimeType;
            // Never retain multi-MB Base64 strings when the backing image already exists on disk.
            _cachedBase64 = existingFile is not null ? null : image.Base64Data;
        }

        var remoteUri = IsRemoteImageUri(image.Uri)
            ? ImagePipeline.NormalizeUrl(image.Uri!) ?? image.Uri!.Trim()
            : null;
        if (remoteUri is not null) SourceUri = remoteUri;
        // Compute a lightweight fingerprint so identical updates don't re-decode bitmaps unnecessarily.
        var key = !string.IsNullOrEmpty(image.Base64Data)
            ? $"b64:{image.Base64Data.Length}:{(image.Base64Data.Length > 24 ? image.Base64Data[^24..] : image.Base64Data)}"
            : remoteUri is not null && existingFile is null
                ? $"uri:{remoteUri}"
                : !string.IsNullOrEmpty(image.FilePath)
                    ? $"file:{image.FilePath}"
                    : remoteUri is not null
                        ? $"uri:{remoteUri}"
                        : null;
        if (key is null || string.Equals(key, _lastSourceKey, StringComparison.Ordinal))
        {
            return;
        }

        var b64 = image.Base64Data;
        if (string.IsNullOrEmpty(b64) && existingFile is null && remoteUri is not null)
        {
            _lastSourceKey = key;
            BeginRemoteImageLoad(remoteUri, key);
            return;
        }

        var shouldDecodeAsync = (!string.IsNullOrEmpty(b64) && b64.Length > SyncDecodeMaxBase64Chars)
            || (string.IsNullOrEmpty(b64) && existingFile is not null && TryGetFileLength(existingFile) > SyncDecodeMaxFileBytes);

        if (!shouldDecodeAsync)
        {
            var decoded = TryDecodeBitmap(b64, existingFile);
            if (decoded is not null)
            {
                _lastSourceKey = key;
                _decodePending = false;
                ReplaceCurrentBitmap(decoded);
            }
            return;
        }

        // Offload large image Base64/disk decoding & temp-file spilling off the UI thread so animations never hitch.
        _lastSourceKey = key;
        _decodePending = true;
        var gen = Interlocked.Increment(ref _decodeGeneration);
        var id = Id;
        var seed = Seed;
        var mime = _cachedMimeType;
        var needsTempSpill = existingFile is null && !string.IsNullOrEmpty(b64);

        _ = Task.Run(() =>
        {
            Bitmap? decoded = null;
            string? spilledPath = null;
            try
            {
                if (!string.IsNullOrEmpty(b64))
                {
                    var bytes = Convert.FromBase64String(b64);
                    if (bytes.Length > 0)
                    {
                        decoded = ImageDecoders.DecodeThumbnail(bytes, ThumbnailMaxSidePx);
                        if (needsTempSpill)
                        {
                            spilledPath = TryWriteTempImageFile(id, seed, mime, bytes);
                        }
                    }
                }
                else if (existingFile is not null)
                {
                    decoded = ImageDecoders.DecodeThumbnail(File.ReadAllBytes(existingFile), ThumbnailMaxSidePx);
                }
            }
            catch
            {
                // Ignore malformed or unreadable payloads.
            }

            UiContext.PostToUi(() =>
            {
                if (_disposed || gen != Volatile.Read(ref _decodeGeneration))
                {
                    try { decoded?.Dispose(); } catch { }
                    return;
                }
                _decodePending = false;
                if (spilledPath is not null)
                {
                    _materializedTempPath = spilledPath;
                    // Once spilled to temp disk, drop the multi-MB Base64 string from managed heap immediately.
                    _cachedBase64 = null;
                }
                if (decoded is not null)
                {
                    ReplaceCurrentBitmap(decoded);
                    if (RevealStatus == ImageRevealStatus.Error)
                    {
                        ErrorMessage = null;
                        RevealStatus = IsReplay ? null : ImageRevealStatus.Done;
                    }
                }
                else if (Source is null)
                {
                    ErrorMessage ??= AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed);
                    RevealStatus = ImageRevealStatus.Error;
                }
                NotifyComputedProperties();
            });
        });
    }

    private void BeginRemoteImageLoad(string normalizedUri, string key)
    {
        var pipeline = (_imageCache ?? MarkdownImageCacheService.TryCurrent)?.Images;
        if (pipeline is null)
        {
            _decodePending = false;
            ErrorMessage ??= AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed);
            RevealStatus = ImageRevealStatus.Error;
            return;
        }

        _decodePending = true;
        var gen = Interlocked.Increment(ref _decodeGeneration);
        _ = LoadRemoteImageAsync(pipeline, normalizedUri, key, gen);
    }

    private async Task LoadRemoteImageAsync(ImagePipeline pipeline, string normalizedUri, string key, int gen)
    {
        ImageLease? lease = null;
        PixelSize pixelSize = default;
        string? failure = null;
        try
        {
            using var loaded = await pipeline.LoadAsync(normalizedUri, ThumbnailDecodeWidth(pipeline, normalizedUri), CancellationToken.None).ConfigureAwait(false);
            if (loaded.Status == ImageLoadStatus.Loaded && loaded.Lease is not null)
            {
                lease = loaded.Lease.AddRef();
                pixelSize = loaded.PixelSize;
            }
            else
            {
                failure = loaded.Reason;
            }
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TaskCanceledException or InvalidOperationException or NotSupportedException or ObjectDisposedException or ArgumentException or FormatException)
        {
            failure = ex.Message;
        }

        UiContext.PostToUi(() =>
        {
            if (_disposed || gen != Volatile.Read(ref _decodeGeneration) || !string.Equals(key, _lastSourceKey, StringComparison.Ordinal))
            {
                lease?.Dispose();
                return;
            }

            _decodePending = false;
            if (lease is not null)
            {
                ReplaceRemoteLease(lease, pixelSize);
                if (RevealStatus == ImageRevealStatus.Error)
                {
                    ErrorMessage = null;
                    RevealStatus = IsReplay ? null : ImageRevealStatus.Done;
                }
            }
            else if (Source is null)
            {
                ErrorMessage ??= FirstNonEmpty(failure, AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed));
                RevealStatus = ImageRevealStatus.Error;
            }
            NotifyComputedProperties();
        });
    }

    private void ReplaceRemoteLease(ImageLease lease, PixelSize pixelSize)
    {
        if (pixelSize.Width > 0 && pixelSize.Height > 0)
        {
            AspectRatio = Math.Clamp((double)pixelSize.Width / pixelSize.Height, 0.45, 2.4);
        }

        var previousLease = _remoteLease;
        var previousBitmap = _currentBitmap;
        _remoteLease = lease;
        _currentBitmap = null;
        Source = lease.Image;
        if (previousBitmap is not null)
        {
            try { previousBitmap.Dispose(); } catch { }
        }
        previousLease?.Dispose();
    }

    private static bool IsRemoteImageUri(string? uri) =>
        !string.IsNullOrWhiteSpace(uri)
        && Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    private void ReplaceCurrentBitmap(Bitmap decoded)
    {
        if (decoded.PixelSize.Width > 0 && decoded.PixelSize.Height > 0)
        {
            AspectRatio = Math.Clamp((double)decoded.PixelSize.Width / decoded.PixelSize.Height, 0.45, 2.4);
        }
        var previous = _currentBitmap;
        var previousLease = _remoteLease;
        _remoteLease = null;
        _currentBitmap = decoded;
        Source = decoded;
        Services.CrashBreadcrumbs.Record("img:agent-bitmap", $"{decoded.PixelSize.Width}x{decoded.PixelSize.Height} replaced={(previous is not null ? 1 : 0)}");
        // Dispose superseded streaming preview bitmap immediately instead of leaking every preview until turn Dispose.
        if (previous is not null && !ReferenceEquals(previous, decoded))
        {
            try { previous.Dispose(); } catch { }
        }
        previousLease?.Dispose();
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(HasPrompt));
        OnPropertyChanged(nameof(HasFilePath));
        OnPropertyChanged(nameof(FileDisplayName));
        OnPropertyChanged(nameof(CanOpenImage));
        NotifyCanViewOriginal();
    }

    /// <summary>
    /// Pixel width to ask the shared pipeline for so the thumbnail's longest side stays near <see cref="ThumbnailMaxSidePx"/>
    /// (the pipeline only bounds width, so a portrait picture asks for less).
    /// </summary>
    private static int ThumbnailDecodeWidth(ImagePipeline pipeline, string normalizedUri) =>
        pipeline.TryGetPixelSize(normalizedUri, out var size) && size.Width > 0 && size.Height > 0
            ? ImageDecoders.Fit(size.Width, size.Height, ThumbnailMaxSidePx).Width
            : ThumbnailMaxSidePx;

    /// <summary>
    /// Decodes the full picture behind the thumbnail for the viewer (off the UI thread for local sources). The caller owns
    /// the result and must dispose it when the viewer closes, so the full-size decode never stays in memory.
    /// </summary>
    internal async Task<ConversationOriginalImage?> LoadOriginalAsync(CancellationToken cancellationToken = default)
    {
        if (!CanViewOriginal) return null;

        var path = ResolveExistingFilePath(FilePath, _workingDirectory)
            ?? (!string.IsNullOrEmpty(_materializedTempPath) && File.Exists(_materializedTempPath) ? _materializedTempPath : null);
        var base64 = path is null ? _cachedBase64 : null;
        if (path is not null || !string.IsNullOrEmpty(base64))
        {
            var bitmap = await Task.Run(() =>
            {
                try
                {
                    var bytes = path is not null ? File.ReadAllBytes(path) : Convert.FromBase64String(base64!);
                    return ImageDecoders.DecodeOriginal(bytes);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
                {
                    return null;
                }
            }, cancellationToken).ConfigureAwait(true);
            return bitmap is null ? null : new ConversationOriginalImage(bitmap, bitmap);
        }

        var pipeline = (_imageCache ?? MarkdownImageCacheService.TryCurrent)?.Images;
        if (string.IsNullOrWhiteSpace(SourceUri) || pipeline is null) return null;
        try
        {
            using var loaded = await pipeline.LoadAsync(SourceUri, decodeWidth: 0, cancellationToken).ConfigureAwait(true);
            if (loaded.Status != ImageLoadStatus.Loaded || loaded.Lease is null) return null;
            var lease = loaded.Lease.AddRef();
            // The full-size decode is only for this viewer: keep it out of the shared memory cache.
            lease.Evict();
            return new ConversationOriginalImage(lease.Image, lease);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidOperationException or NotSupportedException or ObjectDisposedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private string? TryMaterializeBase64ToTempFile()
    {
        if (!string.IsNullOrEmpty(_materializedTempPath) && File.Exists(_materializedTempPath))
        {
            return _materializedTempPath;
        }
        if (string.IsNullOrWhiteSpace(_cachedBase64)) return null;
        try
        {
            var bytes = Convert.FromBase64String(_cachedBase64);
            var path = TryWriteTempImageFile(Id, Seed, _cachedMimeType, bytes);
            if (path is not null)
            {
                _materializedTempPath = path;
                _cachedBase64 = null;
            }
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryWriteTempImageFile(string id, int seed, string? mimeType, byte[] bytes)
    {
        try
        {
            var ext = mimeType?.ToLowerInvariant() switch
            {
                "image/jpeg" or "image/jpg" => ".jpg",
                "image/webp" => ".webp",
                "image/gif" => ".gif",
                "image/bmp" => ".bmp",
                _ => ".png",
            };
            var dir = Path.Combine(Path.GetTempPath(), "octopus-acp-images");
            Directory.CreateDirectory(dir);
            var safe = new StringBuilder(id.Length);
            foreach (var ch in id)
            {
                safe.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
            }
            var path = Path.Combine(dir, $"{safe}-{seed}{ext}");
            File.WriteAllBytes(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private static long TryGetFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static Bitmap? TryDecodeBitmap(string? base64Data, string? resolvedFilePath)
    {
        if (!string.IsNullOrWhiteSpace(base64Data))
        {
            try
            {
                if (ImageDecoders.DecodeThumbnail(Convert.FromBase64String(base64Data), ThumbnailMaxSidePx) is { } decoded)
                {
                    return decoded;
                }
            }
            catch
            {
                // Fall back to file path if Base64 payload is incomplete or malformed.
            }
        }
        if (resolvedFilePath is not null)
        {
            try
            {
                return ImageDecoders.DecodeThumbnail(File.ReadAllBytes(resolvedFilePath), ThumbnailMaxSidePx);
            }
            catch
            {
                // Ignore unreadable or unsupported file formats.
            }
        }
        return null;
    }

    private static string? ResolveExistingFilePath(string? path, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var candidate = path.Trim();
        if (Path.IsPathRooted(candidate))
        {
            return File.Exists(candidate) ? candidate : null;
        }
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var combined = Path.Combine(workingDirectory, candidate);
            if (File.Exists(combined)) return combined;
        }
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        for (var i = 0; i < candidates.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(candidates[i])) return candidates[i]!.Trim();
        }
        return "";
    }

    private static ImageRevealLabels CreateLocalizedLabels() => new()
    {
        Queued = AppLangResources.Get(AppLangResourceKind.AgentGuiImageQueued),
        Generating = AppLangResources.Get(AppLangResourceKind.AgentGuiImageGenerating),
        Done = AppLangResources.Get(AppLangResourceKind.AgentGuiImageDone),
        Failed = AppLangResources.Get(AppLangResourceKind.AgentGuiImageFailed),
        GeneratedImage = AppLangResources.Get(AppLangResourceKind.AgentGuiImageAltDefault),
    };
}

/// <summary>
/// An assistant response turn rendered with Scheme C:
/// 1) One unified pure-text Work Area (running summary + fixed 3-line sliding live ticker, auto-collapsed on finish),
/// 2) Inline generated images rendered with <see cref="ImageReveal"/>,
/// 3) Clean Markdown final response directly underneath.
/// Zero cards, zero per-turn timers, lazy-mounted expanded step details.
/// </summary>
/// <summary>Base class for one chronological segment inside an <see cref="AssistantTurnItem"/> (Scheme A interleaved block stream).</summary>
public abstract class AssistantSegment : ObservableObject;

/// <summary>
/// A contiguous cluster of agent work steps (thinking, tool calls, plan updates) rendered at its exact
/// chronological position inside an <see cref="AssistantTurnItem"/>. Shows the 5-line sliding live ticker
/// while active, then collapses to a single-line summary with zero mounted child controls once followed by prose or turn completion.
/// </summary>
public sealed partial class WorkClusterSegment : AssistantSegment
{
    private readonly List<WorkStepViewModel> _steps = [];
    private ObservableCollection<WorkStepViewModel>? _expandedSteps;
    private WorkTickerViewModel? _ticker;
    private bool _isActive;
    private bool _isWaitingForInput;
    private bool _lastShowLiveTicker;
    private string _headerTitle = "";
    private string _headerCounts = "";
    private string _headerFailedText = "";
    private string _durationText = "";

    public WorkClusterSegment(bool isActive)
    {
        _isActive = isActive;
        RefreshSummary();
        SyncLiveTicker();
    }

    public IReadOnlyList<WorkStepViewModel> Steps => _steps;
    public int StepCount => _steps.Count;
    public bool CanExpand => _steps.Count > 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }

    /// <summary>Lazy UI collection: null when collapsed so zero step controls are mounted.</summary>
    public ObservableCollection<WorkStepViewModel>? ExpandedSteps => _expandedSteps;

    public bool ShowLiveTicker => _isActive && !IsExpanded && !_isWaitingForInput;
    public WorkTickerViewModel? LiveTicker => ShowLiveTicker ? _ticker : null;
    public bool ShowWaitingBadge => _isActive && _isWaitingForInput;

    public string HeaderTitle => _headerTitle;
    public string HeaderCounts => _headerCounts;
    public bool HasHeaderCounts => !string.IsNullOrEmpty(_headerCounts);
    public string HeaderFailedText => _headerFailedText;
    public bool HasFailures => !string.IsNullOrEmpty(_headerFailedText);
    public string HeaderDurationText => _durationText;
    public bool HasHeaderDuration => !string.IsNullOrEmpty(_durationText);

    partial void OnIsExpandedChanged(bool value)
    {
        if (value && _steps.Count > 0)
        {
            _expandedSteps = new ObservableCollection<WorkStepViewModel>(_steps);
        }
        else if (_expandedSteps is not null)
        {
            for (var i = 0; i < _steps.Count; i++)
            {
                if (_steps[i].IsExpanded) _steps[i].IsExpanded = false;
            }
            _expandedSteps = null;
        }
        OnPropertyChanged(nameof(ExpandedSteps));
        SyncLiveTicker();
    }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (CanExpand) IsExpanded = !IsExpanded;
    }

    internal void AddStep(WorkStepViewModel step)
    {
        var hadExpandable = CanExpand;
        _steps.Add(step);
        _expandedSteps?.Add(step);
        OnPropertyChanged(nameof(StepCount));
        if (hadExpandable != CanExpand) OnPropertyChanged(nameof(CanExpand));
        RefreshSummary();
        SyncLiveTicker();
    }

    internal bool RemoveStep(WorkStepViewModel step)
    {
        var hadExpandable = CanExpand;
        if (!_steps.Remove(step)) return false;
        _expandedSteps?.Remove(step);
        OnPropertyChanged(nameof(StepCount));
        if (hadExpandable != CanExpand) OnPropertyChanged(nameof(CanExpand));
        RefreshSummary();
        SyncLiveTicker();
        return true;
    }

    internal void SyncSteps(List<WorkStepViewModel> nextSteps)
    {
        var changed = nextSteps.Count != _steps.Count;
        if (!changed)
        {
            for (var i = 0; i < nextSteps.Count; i++)
            {
                if (!ReferenceEquals(nextSteps[i], _steps[i]))
                {
                    changed = true;
                    break;
                }
            }
        }
        if (changed)
        {
            var hadExpandable = CanExpand;
            _steps.Clear();
            _steps.AddRange(nextSteps);
            if (_expandedSteps is not null)
            {
                ReconcileStepList(_expandedSteps, nextSteps);
            }
            OnPropertyChanged(nameof(StepCount));
            if (hadExpandable != CanExpand) OnPropertyChanged(nameof(CanExpand));
        }
        RefreshSummary();
        SyncLiveTicker();
    }

    internal bool HasAnyRunningTool()
    {
        for (var i = 0; i < _steps.Count; i++)
        {
            if (_steps[i].StepKind == WorkStepKind.Tool && _steps[i].IsRunning) return true;
        }
        return false;
    }

    internal void SetActive(bool active)
    {
        if (_isActive == active) return;
        var prevWaiting = ShowWaitingBadge;
        _isActive = active;
        RefreshSummary();
        SyncLiveTicker();
        if (prevWaiting != ShowWaitingBadge) OnPropertyChanged(nameof(ShowWaitingBadge));
    }

    internal void SetWaitingForInput(bool waiting)
    {
        if (_isWaitingForInput == waiting) return;
        var prevWaiting = ShowWaitingBadge;
        _isWaitingForInput = waiting;
        SyncLiveTicker();
        if (prevWaiting != ShowWaitingBadge) OnPropertyChanged(nameof(ShowWaitingBadge));
    }

    internal void SetDurationText(string duration)
    {
        if (string.Equals(_durationText, duration, StringComparison.Ordinal)) return;
        var had = HasHeaderDuration;
        _durationText = duration;
        OnPropertyChanged(nameof(HeaderDurationText));
        if (had != HasHeaderDuration) OnPropertyChanged(nameof(HasHeaderDuration));
    }

    internal void Refresh()
    {
        RefreshSummary();
        SyncLiveTicker();
    }

    /// <summary>Updates only the 5-line live ticker (O(1)) without re-scanning all steps for header counts.</summary>
    internal void RefreshTickerOnly() => SyncLiveTicker();

    internal void Seal(string? durationText = null)
    {
        if (durationText is not null) SetDurationText(durationText);
        SetWaitingForInput(false);
        SetActive(false);
        if (IsExpanded) IsExpanded = false;
        _ticker = null;
    }

    private void SyncLiveTicker()
    {
        var show = ShowLiveTicker;
        var showChanged = _lastShowLiveTicker != show;
        _lastShowLiveTicker = show;
        if (show)
        {
            var created = _ticker is null;
            _ticker ??= new WorkTickerViewModel();
            _ticker.Sync(_steps);
            if (showChanged) OnPropertyChanged(nameof(ShowLiveTicker));
            if (created) OnPropertyChanged(nameof(LiveTicker));
        }
        else
        {
            var hadTicker = _ticker is not null;
            _ticker = null;
            if (showChanged) OnPropertyChanged(nameof(ShowLiveTicker));
            if (hadTicker) OnPropertyChanged(nameof(LiveTicker));
        }
    }

    private void RefreshSummary()
    {
        var (nextTitle, nextCounts, nextFailed) = AssistantTurnItem.FormatWorkSummary(_steps, _isActive);
        if (_headerTitle != nextTitle)
        {
            _headerTitle = nextTitle;
            OnPropertyChanged(nameof(HeaderTitle));
        }
        if (_headerCounts != nextCounts)
        {
            _headerCounts = nextCounts;
            OnPropertyChanged(nameof(HeaderCounts));
            OnPropertyChanged(nameof(HasHeaderCounts));
        }
        if (_headerFailedText != nextFailed)
        {
            _headerFailedText = nextFailed;
            OnPropertyChanged(nameof(HeaderFailedText));
            OnPropertyChanged(nameof(HasFailures));
        }
    }

    private static void ReconcileStepList(ObservableCollection<WorkStepViewModel> target, List<WorkStepViewModel> next)
    {
        var common = Math.Min(target.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(target[i], next[i])) target[i] = next[i];
        }
        while (target.Count > next.Count) target.RemoveAt(target.Count - 1);
        for (var i = common; i < next.Count; i++) target.Add(next[i]);
    }
}

/// <summary>An interleaved Markdown prose segment staying in-place at its exact chronological position.</summary>
public sealed class MarkdownSegment(MarkdownBlockViewModel block) : AssistantSegment, IDisposable
{
    public MarkdownBlockViewModel Block { get; } = block;
    public void Dispose() => Block.Dispose();
}

/// <summary>An interleaved image output group staying in-place at its exact chronological position.</summary>
public sealed class ImageSegment : AssistantSegment
{
    public ObservableCollection<ImageGenerationItemViewModel> Images { get; } = [];
}

/// <summary>
/// One assistant turn rendered as a chronological interleaved block stream (Scheme A):
/// work clusters (thinking, tool calls, plan updates), Markdown prose segments, and generated images
/// stay in exact arrival order without ever yanking pre-tool text into a collapsed work area or
/// reordering text after tools on completion.
/// </summary>
public sealed partial class AssistantTurnItem : AgentTimelineItem, IDisposable
{
    private static readonly AppLangResourceKind[] WorkingPhrases =
    [
        AppLangResourceKind.AgentGuiWorkingPhrase01,
        AppLangResourceKind.AgentGuiWorkingPhrase02,
        AppLangResourceKind.AgentGuiWorkingPhrase03,
        AppLangResourceKind.AgentGuiWorkingPhrase04,
        AppLangResourceKind.AgentGuiWorkingPhrase05,
        AppLangResourceKind.AgentGuiWorkingPhrase06,
        AppLangResourceKind.AgentGuiWorkingPhrase07,
        AppLangResourceKind.AgentGuiWorkingPhrase08,
        AppLangResourceKind.AgentGuiWorkingPhrase09,
        AppLangResourceKind.AgentGuiWorkingPhrase10,
        AppLangResourceKind.AgentGuiWorkingPhrase11,
        AppLangResourceKind.AgentGuiWorkingPhrase12,
    ];

    private const int PhraseRotateIntervalSeconds = 4;

    private readonly Dictionary<string, (ToolCallItemViewModel Tool, WorkStepViewModel Step, WorkClusterSegment Cluster)> _toolsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImageGenerationItemViewModel> _imagesById = new(StringComparer.Ordinal);
    private readonly List<WorkStepViewModel> _workSteps = [];
    private readonly Action<string>? _openFile;
    private readonly Action<string>? _openDiff;
    private readonly Action<ToolCallItemViewModel>? _openScript;
    private readonly Action<string, string>? _openPlanPreview;
    private readonly Action<ToolCallItemViewModel>? _openFullOutput;
    private readonly Action<ToolCallItemViewModel>? _openFullDiff;
    private readonly Action<ToolCallItemViewModel>? _exportRaw;
    private readonly ToolOutputSpillStore? _spillStore;
    private ToolOutputSpillStore? _ownedSpillStore;
    private readonly string? _workingDirectory;
    private readonly Stopwatch? _elapsed;
    private readonly bool _isReplay;

    private WorkClusterSegment? _activeCluster;
    private WorkStepViewModel? _activeThoughtStep;
    private WorkStepViewModel? _planStep;
    private WorkClusterSegment? _planCluster;
    private MarkdownSegment? _activeMarkdownSegment;
    private MarkdownBlockViewModel? _markdown;
    private Dictionary<string, MarkdownSegment>? _remoteMarkdownByBlockId;
    private Dictionary<string, WorkStepViewModel>? _remoteThoughtByBlockId;
    private Dictionary<string, WorkClusterSegment>? _remoteClustersByKey;
    private WorkTickerViewModel? _ticker;
    private ObservableCollection<WorkStepViewModel>? _expandedWorkSteps;
    private int _phraseIndex = Random.Shared.Next(WorkingPhrases.Length);
    private int _statusTicks;
    private bool _hasThoughtContent;
    private bool _hasMarkdownContent;
    private bool _isWritingReply;
    private bool _markdownBreakPending;
    private bool _lastShowLiveTicker;
    private string _workHeaderTitle = "";
    private string _workHeaderCounts = "";
    private string _workHeaderFailedText = "";

    public AssistantTurnItem(
        string agentId,
        string agentName,
        Action<string>? openFile = null,
        Action<string>? openDiff = null,
        Action<ToolCallItemViewModel>? openScript = null,
        bool isReplay = false,
        string? workingDirectory = null,
        Action<string, string>? openPlanPreview = null,
        ToolOutputSpillStore? spillStore = null,
        Action<ToolCallItemViewModel>? openFullOutput = null,
        Action<ToolCallItemViewModel>? openFullDiff = null,
        Action<ToolCallItemViewModel>? exportRaw = null)
    {
        AgentId = agentId;
        AgentName = agentName;
        _openFile = openFile;
        _openDiff = openDiff;
        _openScript = openScript;
        _openPlanPreview = openPlanPreview;
        _spillStore = spillStore;
        _openFullOutput = openFullOutput;
        _openFullDiff = openFullDiff;
        _exportRaw = exportRaw;
        _workingDirectory = workingDirectory;
        _isReplay = isReplay;
        if (isReplay)
        {
            IsStreaming = false;
        }
        else
        {
            _elapsed = Stopwatch.StartNew();
            _activeCluster = new WorkClusterSegment(isActive: true);
            Segments.Add(_activeCluster);
        }
        RefreshWorkSummary();
        SyncLiveTicker();
    }

    public string AgentId { get; }
    public string AgentName { get; }

    /// <summary>Ordered chronological stream of work clusters, Markdown prose blocks, and inline images (Scheme A).</summary>
    public ObservableCollection<AssistantSegment> Segments { get; } = [];

    /// <summary>Computed on demand from thought steps so large thought streams are never duplicated in memory.</summary>
    public string ThoughtText
    {
        get
        {
            string? single = null;
            StringBuilder? sb = null;
            for (var i = 0; i < _workSteps.Count; i++)
            {
                if (_workSteps[i].StepKind != WorkStepKind.Thought) continue;
                var text = _workSteps[i].ThoughtText;
                if (single is null)
                {
                    single = text;
                }
                else
                {
                    if (sb is null)
                    {
                        sb = new StringBuilder(single.Length + text.Length + 2);
                        sb.Append(single);
                    }
                    sb.Append("\n\n");
                    sb.Append(text);
                }
            }
            return sb is not null ? sb.ToString() : (single ?? "");
        }
    }

    /// <summary>Full Markdown response text across all interleaved prose segments in chronological order.</summary>
    public string MarkdownText
    {
        get
        {
            string? single = null;
            StringBuilder? sb = null;
            for (var i = 0; i < Segments.Count; i++)
            {
                if (Segments[i] is not MarkdownSegment md) continue;
                var text = md.Block.Text;
                if (string.IsNullOrEmpty(text)) continue;
                if (single is null)
                {
                    single = text;
                }
                else
                {
                    if (sb is null)
                    {
                        sb = new StringBuilder(single.Length + text.Length + 2);
                        sb.Append(single);
                    }
                    sb.Append("\n\n");
                    sb.Append(text);
                }
            }
            return sb is not null ? sb.ToString() : (single ?? _markdown?.Text ?? "");
        }
    }

    /// <summary>
    /// Projects chronological <see cref="Segments"/> onto the v1 remote protocol's <c>Text</c> + <c>Notes</c>
    /// without duplicating prose on Mobile / remote mirrors.
    /// </summary>
    internal (string? FinalText, List<Octopus.Remote.Protocol.AcpWorkNoteMessage>? Notes) GetRemoteTextAndNotes(int maxChars)
    {
        var mdIndices = new List<int>(4);
        for (var i = 0; i < Segments.Count; i++)
        {
            if (Segments[i] is MarkdownSegment seg && !string.IsNullOrWhiteSpace(seg.Block.Text))
            {
                mdIndices.Add(i);
            }
        }
        if (mdIndices.Count == 0) return (null, null);

        var lastMdIdx = mdIndices[^1];
        var hasToolAfterLastMd = false;
        for (var i = lastMdIdx + 1; i < Segments.Count; i++)
        {
            if (Segments[i] is WorkClusterSegment wc)
            {
                for (var j = 0; j < wc.Steps.Count; j++)
                {
                    if (wc.Steps[j].StepKind == WorkStepKind.Tool)
                    {
                        hasToolAfterLastMd = true;
                        break;
                    }
                }
            }
            if (hasToolAfterLastMd) break;
        }

        List<Octopus.Remote.Protocol.AcpWorkNoteMessage>? notes = null;
        var toolIndex = 0;
        var finalBuilder = new StringBuilder();

        for (var i = 0; i < Segments.Count; i++)
        {
            if (Segments[i] is WorkClusterSegment wc)
            {
                for (var j = 0; j < wc.Steps.Count; j++)
                {
                    if (wc.Steps[j].StepKind == WorkStepKind.Tool) toolIndex++;
                }
            }
            else if (Segments[i] is MarkdownSegment seg)
            {
                var txt = seg.Block.Text;
                if (string.IsNullOrWhiteSpace(txt)) continue;
                var isFinalReply = i == lastMdIdx || (!hasToolAfterLastMd && i > lastMdIdx);
                if (isFinalReply)
                {
                    if (finalBuilder.Length > 0) finalBuilder.Append("\n\n");
                    finalBuilder.Append(txt);
                }
                else
                {
                    notes ??= [];
                    var trimmed = txt.Trim();
                    if (trimmed.Length > maxChars) trimmed = trimmed[^maxChars..];
                    notes.Add(new Octopus.Remote.Protocol.AcpWorkNoteMessage
                    {
                        Text = trimmed,
                        BeforeToolIndex = toolIndex,
                    });
                }
            }
        }

        var finalText = finalBuilder.Length > 0 ? finalBuilder.ToString() : null;
        if (finalText is not null && finalText.Length > maxChars) finalText = finalText[^maxChars..];
        return (finalText, notes);
    }

    /// <summary>Only materialized for the Copy button once streaming has finished, avoiding LOH allocations while streaming.</summary>
    public string CopyReplyValue => IsStreaming || !_hasMarkdownContent ? "" : MarkdownText;

    /// <summary>Single Markdown block bound directly below the unified work area (null until text arrives).</summary>
    public MarkdownBlockViewModel? ResponseMarkdown => _markdown;

    /// <summary>All recorded work steps (thinking, tools, plan) in chronological order.</summary>
    public IReadOnlyList<WorkStepViewModel> WorkSteps => _workSteps;

    /// <summary>Lazy UI collection: null when collapsed (zero visual controls), materialized on manual expand.</summary>
    public ObservableCollection<WorkStepViewModel>? ExpandedWorkSteps => _expandedWorkSteps;

    /// <summary>Fixed 5-line sliding ticker bound ONLY while running and collapsed; null otherwise.</summary>
    public WorkTickerViewModel? LiveTicker => ShowLiveTicker ? (_activeCluster?.LiveTicker ?? _ticker) : null;

    /// <summary>Retained for remote mobile sync (<see cref="Remote.HostConversations"/>) and tool callbacks; not bound to cards.</summary>
    public ObservableCollection<ToolCallItemViewModel> ToolCalls { get; } = [];
    public ObservableCollection<PlanEntryViewModel> PlanEntries { get; } = [];
    /// <summary>Inline image generation outputs rendered with <see cref="ImageReveal"/> directly inside the turn.</summary>
    public ObservableCollection<ImageGenerationItemViewModel> GeneratedImages { get; } = [];

    [ObservableProperty] public partial string? PlanMarkdown { get; set; }
    [ObservableProperty] public partial bool IsStreaming { get; set; } = true;
    [ObservableProperty] public partial bool IsFrozen { get; private set; }
    [ObservableProperty] public partial bool IsWaitingForInput { get; set; }
    [ObservableProperty] public partial bool IsWorkExpanded { get; set; }
    [ObservableProperty] public partial string? ErrorText { get; set; }
    [ObservableProperty] public partial string? StopReasonNotice { get; set; }
    public string? StopReason { get; private set; }
    /// <summary>Typed stop kind for remote mirrors (<see cref="Octopus.Remote.Protocol.AcpStopKinds"/>); null when unclassified.</summary>
    public string? StopKind { get; private set; }
    public int ToolCallCount => ToolCalls.Count;

    public string StatusSummary
    {
        get
        {
            if (IsStreaming) return PluginText.Get("进行中", "Running");
            if (HasError) return PluginText.Get("错误", "Error");
            if (string.Equals(StopReason, "cancelled", StringComparison.OrdinalIgnoreCase))
                return PluginText.Get("已取消", "Cancelled");
            for (var i = 0; i < ToolCalls.Count; i++)
            {
                if (ToolCalls[i].IsFailed) return PluginText.Get("部分失败", "Partial");
            }
            return PluginText.Get("已完成", "Done");
        }
    }

    public override string DiagnosticSummary =>
        $"Assistant(streaming={IsStreaming}, frozen={IsFrozen}, segments={Segments.Count}, tools={ToolCalls.Count}, status={StatusSummary}, duration={(HasDuration ? DurationText : "-")})";

    /// <summary>
    /// Freezes a completed historical turn in memory by sealing any unsealed blocks, collapsing expanded
    /// work clusters/tool diffs, and releasing any live ticker without altering underlying turn content.
    /// </summary>
    public void FreezeForHistory()
    {
        if (IsStreaming) return;

        if (IsWorkExpanded)
        {
            IsWorkExpanded = false;
        }
        for (var i = 0; i < Segments.Count; i++)
        {
            switch (Segments[i])
            {
                case MarkdownSegment md:
                    md.Block.Seal();
                    break;
                case WorkClusterSegment cluster:
                    if (cluster.IsExpanded) cluster.IsExpanded = false;
                    break;
            }
        }
        for (var i = 0; i < _workSteps.Count; i++)
        {
            if (_workSteps[i].IsExpanded) _workSteps[i].IsExpanded = false;
        }
        for (var i = 0; i < ToolCalls.Count; i++)
        {
            if (ToolCalls[i].IsExpanded) ToolCalls[i].IsExpanded = false;
        }
        _ticker = null;
        if (!IsFrozen)
        {
            IsFrozen = true;
            OnPropertyChanged(nameof(DiagnosticSummary));
        }
    }
    /// <summary>Structured collaboration attribution preserved for remote mirrors independently of display text or snapshot truncation.</summary>
    public Octopus.Remote.Protocol.AcpCollabCorrelationMessage? CollabCorrelation { get; set; }

    private Octopus.Remote.Protocol.AcpStructuredResultMessage? _structuredResult;

    /// <summary>Typed result a reporting tool attached to this turn; setting it sends that result to remote mirrors.</summary>
    public Octopus.Remote.Protocol.AcpStructuredResultMessage? StructuredResult
    {
        get => _structuredResult;
        set
        {
            if (ReferenceEquals(_structuredResult, value)) return;
            _structuredResult = value;
            OnPropertyChanged();
        }
    }

    /// <summary>Tells remote mirrors whether this turn is still waiting on child delegations.</summary>
    public void SetCollabDeferred(bool deferred)
    {
        if (CollabCorrelation is null || CollabCorrelation.Deferred == deferred) return;
        CollabCorrelation.Deferred = deferred;
        OnPropertyChanged(nameof(CollabCorrelation));
    }

    [ObservableProperty] public partial string? CompactionNotice { get; set; }
    [ObservableProperty] public partial string DurationText { get; set; } = "";
    [ObservableProperty] public partial string LiveElapsedText { get; set; } = "";

    public bool HasThought => _hasThoughtContent;
    public bool HasPlan => PlanEntries.Count > 0 || !string.IsNullOrWhiteSpace(PlanMarkdown);
    public bool HasToolCalls => ToolCalls.Count > 0;
    public bool HasGeneratedImages => GeneratedImages.Count > 0;
    public bool HasMarkdown => _hasMarkdownContent;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);
    public bool HasStopReasonNotice => !string.IsNullOrWhiteSpace(StopReasonNotice);
    public bool HasCompactionNotice => !string.IsNullOrWhiteSpace(CompactionNotice);
    public bool HasDuration => !string.IsNullOrEmpty(DurationText);
    public bool HasLiveElapsed => !string.IsNullOrEmpty(LiveElapsedText);
    public bool CanCopyReply => !IsStreaming && _hasMarkdownContent;

    public int WorkStepCount => _workSteps.Count;
    public bool HasWorkArea => IsStreaming || _workSteps.Count > 0;
    public bool CanExpandWork => _workSteps.Count > 0;
    public bool ShowLiveTicker => IsStreaming && !IsWorkExpanded && !IsWaitingForInput && !_isWritingReply;
    public bool ShowLiveStatus => IsStreaming && !IsWaitingForInput;
    public bool ShowWaitingBadge => IsStreaming && IsWaitingForInput;
    public string LiveStatusText => AppLangResources.Get(WorkingPhrases[_phraseIndex]);

    public string WorkHeaderTitle => _workHeaderTitle;
    public string WorkHeaderCounts => _workHeaderCounts;
    public bool HasWorkHeaderCounts => !string.IsNullOrEmpty(_workHeaderCounts);
    public string WorkHeaderFailedText => _workHeaderFailedText;
    public bool HasWorkFailures => !string.IsNullOrEmpty(_workHeaderFailedText);
    public string WorkHeaderDurationText => IsStreaming ? LiveElapsedText : DurationText;
    public bool HasWorkHeaderDuration => !string.IsNullOrEmpty(WorkHeaderDurationText);

    partial void OnIsWorkExpandedChanged(bool value)
    {
        if (value && _workSteps.Count > 0)
        {
            _expandedWorkSteps = new ObservableCollection<WorkStepViewModel>(_workSteps);
        }
        else
        {
            // Collapse nested step details and release the expanded visual tree immediately.
            if (_expandedWorkSteps is not null)
            {
                for (var i = 0; i < _workSteps.Count; i++)
                {
                    if (_workSteps[i].IsExpanded) _workSteps[i].IsExpanded = false;
                }
                _expandedWorkSteps = null;
            }
        }
        for (var i = 0; i < Segments.Count; i++)
        {
            if (Segments[i] is WorkClusterSegment cluster && cluster.CanExpand)
            {
                cluster.IsExpanded = value;
            }
        }
        OnPropertyChanged(nameof(ExpandedWorkSteps));
        SyncLiveTicker();
    }

    [RelayCommand]
    private void ToggleWorkExpanded()
    {
        if (CanExpandWork) IsWorkExpanded = !IsWorkExpanded;
    }

    public void SetWaitingForInput(bool waiting)
    {
        if (IsWaitingForInput == waiting) return;
        IsWaitingForInput = waiting;
        _activeCluster?.SetWaitingForInput(waiting);
        OnPropertyChanged(nameof(ShowLiveStatus));
        OnPropertyChanged(nameof(ShowWaitingBadge));
        SyncLiveTicker();
    }

    /// <summary>Advances the rotating whimsical live status phrase immediately.</summary>
    public void AdvanceLiveStatus()
    {
        if (!IsStreaming) return;
        _phraseIndex = (_phraseIndex + 1) % WorkingPhrases.Length;
        OnPropertyChanged(nameof(LiveStatusText));
    }

    /// <summary>Called once per second by the tab's single shared timer while this turn is streaming.</summary>
    public void TickElapsed()
    {
        if (!IsStreaming || _elapsed is null) return;
        var secs = (int)_elapsed.Elapsed.TotalSeconds;
        var next = secs switch
        {
            < 1 => "",
            < 60 => $"{secs}s",
            _ => $"{secs / 60}m {secs % 60:00}s",
        };
        if (LiveElapsedText != next)
        {
            LiveElapsedText = next;
            _activeCluster?.SetDurationText(next);
            OnPropertyChanged(nameof(HasLiveElapsed));
            OnPropertyChanged(nameof(WorkHeaderDurationText));
            OnPropertyChanged(nameof(HasWorkHeaderDuration));
        }
        if (!IsWaitingForInput)
        {
            _statusTicks++;
            if (_statusTicks % PhraseRotateIntervalSeconds == 0)
            {
                _phraseIndex = (_phraseIndex + 1) % WorkingPhrases.Length;
                OnPropertyChanged(nameof(LiveStatusText));
            }
        }
    }

    public void AppendThought(string delta, string? messageId = null)
    {
        if (string.IsNullOrEmpty(delta)) return;

        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;

        var appendedInPlace = false;
        if (_activeThoughtStep is not null
            && _activeCluster is not null
            && Segments.Count > 0
            && ReferenceEquals(Segments[^1], _activeCluster)
            && _workSteps.Count > 0
            && ReferenceEquals(_workSteps[^1], _activeThoughtStep)
            && CanContinueMessage(_activeThoughtStep.MessageId, messageId))
        {
            if (string.IsNullOrEmpty(_activeThoughtStep.MessageId) && !string.IsNullOrEmpty(messageId))
            {
                _activeThoughtStep.MessageId = messageId;
            }
            _activeThoughtStep.AppendThought(delta);
            appendedInPlace = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(delta)) return;
            SealActiveMarkdownInPlace();
            _activeThoughtStep?.FinishThought();
            var cluster = EnsureTailWorkCluster();
            var step = WorkStepViewModel.CreateThought(delta, messageId, isActive: IsStreaming);
            _activeThoughtStep = step;
            cluster.AddStep(step);
            AddWorkStep(step);
        }

        _isWritingReply = false;

        var becameNonEmpty = !_hasThoughtContent && !string.IsNullOrWhiteSpace(delta);
        if (becameNonEmpty) _hasThoughtContent = true;

        if (appendedInPlace)
        {
            // Step count and failure counts cannot change on an in-place thought delta: skip both O(N) summary scans.
            if (ShowLiveTicker && _activeCluster is not null)
            {
                _activeCluster.RefreshTickerOnly();
            }
            else
            {
                SyncLiveTicker();
            }
        }
        else
        {
            RefreshWorkSummary();
            SyncLiveTicker();
        }

        OnPropertyChanged(nameof(ThoughtText));
        if (becameNonEmpty) OnPropertyChanged(nameof(HasThought));
        if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
    }

    public void AppendMessage(string delta, string? messageId = null)
    {
        if (string.IsNullOrEmpty(delta)) return;

        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;

        // If an empty initial "Preparing…" cluster sits alone at the start of a pure-text reply, drop it cleanly.
        if (_activeCluster is { StepCount: 0 } emptyCluster && Segments.Count == 1 && ReferenceEquals(Segments[0], emptyCluster))
        {
            emptyCluster.Seal();
            Segments.RemoveAt(0);
            _activeCluster = null;
        }
        else if (_activeCluster is { } prevCluster && !prevCluster.HasAnyRunningTool())
        {
            // Seal the preceding work cluster in place to its 1-line summary once prose starts below it.
            prevCluster.SetActive(false);
        }

        if (_activeMarkdownSegment is null || Segments.Count == 0 || !ReferenceEquals(Segments[^1], _activeMarkdownSegment))
        {
            if (string.IsNullOrWhiteSpace(delta)) return;
            var block = new MarkdownBlockViewModel(delta, messageId, sealedInitial: !IsStreaming);
            var seg = new MarkdownSegment(block);
            _activeMarkdownSegment = seg;
            _markdown = block;
            Segments.Add(seg);
            OnPropertyChanged(nameof(ResponseMarkdown));
        }
        else
        {
            var block = _activeMarkdownSegment.Block;
            if (_markdownBreakPending && !string.IsNullOrWhiteSpace(delta))
            {
                _markdownBreakPending = false;
                if (block.CharLength > 0 && !block.EndsWithDoubleNewline)
                {
                    block.Append("\n\n");
                }
            }
            block.Append(delta);
        }

        var becameNonEmpty = !_hasMarkdownContent && !string.IsNullOrWhiteSpace(delta);
        if (becameNonEmpty) _hasMarkdownContent = true;

        // Collapse the live ticker as soon as reply prose starts streaming (unless a tool is still running).
        if (!HasAnyRunningTool() && !_isWritingReply)
        {
            _isWritingReply = true;
            SyncLiveTicker();
        }

        OnPropertyChanged(nameof(MarkdownText));
        if (becameNonEmpty)
        {
            OnPropertyChanged(nameof(HasMarkdown));
            OnPropertyChanged(nameof(CanCopyReply));
        }
    }

    public void UpsertToolCall(AcpToolCallUpdate update)
    {
        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;

        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;

        var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? $"tool-{ToolCalls.Count + 1}" : update.ToolCallId;
        if (!_toolsById.TryGetValue(id, out var entry))
        {
            SealActiveMarkdownInPlace();
            var cluster = EnsureTailWorkCluster();
            var vm = new ToolCallItemViewModel(
                id,
                _openFile,
                _openDiff,
                _openScript,
                isReplay: _isReplay,
                spillStore: EffectiveSpillStore(),
                openFullOutput: _openFullOutput,
                openFullDiff: _openFullDiff,
                exportRaw: _exportRaw);
            vm.Apply(update);
            var step = WorkStepViewModel.CreateTool(vm);
            _toolsById[id] = (vm, step, cluster);
            ToolCalls.Add(vm);
            cluster.AddStep(step);
            AddWorkStep(step);
            OnPropertyChanged(nameof(HasToolCalls));
        }
        else
        {
            entry.Tool.Apply(update);
            entry.Step.NotifyToolUpdated();
            entry.Cluster.Refresh();
        }

        _isWritingReply = false;

        if (update.IsImageGeneration || update.Images.Count > 0)
        {
            UpsertImageGeneration(id, update);
        }

        RefreshWorkSummary();
        SyncLiveTicker();

        if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
    }

    public void AddGeneratedImage(AcpImageContent image, string? messageId = null)
    {
        SealActiveMarkdownInPlace();
        var key = !string.IsNullOrWhiteSpace(messageId)
            ? $"msg-img:{messageId}:{GeneratedImages.Count + 1}"
            : $"msg-img:{GeneratedImages.Count + 1}";
        var vm = new ImageGenerationItemViewModel(key, _openFile, _workingDirectory, isReplay: _isReplay);
        vm.ApplyDirectImage(image);
        _imagesById[key] = vm;
        var hadImages = HasGeneratedImages;
        GeneratedImages.Add(vm);
        AppendImageToSegment(vm);
        if (!hadImages) OnPropertyChanged(nameof(HasGeneratedImages));
    }

    private void UpsertImageGeneration(string toolCallId, AcpToolCallUpdate update)
    {
        var hadImages = HasGeneratedImages;
        if (update.Images.Count <= 1)
        {
            var vm = GetOrCreateImageItem(toolCallId);
            vm.ApplyToolUpdate(update, update.Images.Count == 1 ? update.Images[0] : null);
        }
        else
        {
            for (var i = 0; i < update.Images.Count; i++)
            {
                var slotId = i == 0 ? toolCallId : $"{toolCallId}#{i + 1}";
                var vm = GetOrCreateImageItem(slotId);
                vm.ApplyToolUpdate(update, update.Images[i]);
            }
        }
        if (hadImages != HasGeneratedImages)
        {
            OnPropertyChanged(nameof(HasGeneratedImages));
        }
    }

    private ImageGenerationItemViewModel GetOrCreateImageItem(string key)
    {
        if (_imagesById.TryGetValue(key, out var existing))
        {
            return existing;
        }
        var created = new ImageGenerationItemViewModel(key, _openFile, _workingDirectory, isReplay: _isReplay);
        _imagesById[key] = created;
        GeneratedImages.Add(created);
        AppendImageToSegment(created);
        return created;
    }

    private void AppendImageToSegment(ImageGenerationItemViewModel image)
    {
        if (Segments.Count > 0 && Segments[^1] is ImageSegment tailImg)
        {
            tailImg.Images.Add(image);
            return;
        }
        var seg = new ImageSegment();
        seg.Images.Add(image);
        Segments.Add(seg);
    }

    public void SetPlan(IReadOnlyList<AcpPlanEntry> entries, string? markdown)
    {
        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;

        // Reconcile plan entries in place to avoid tearing down and flickering expanded plan checklists.
        var shared = Math.Min(PlanEntries.Count, entries.Count);
        for (var i = 0; i < shared; i++)
        {
            if (!string.Equals(PlanEntries[i].Content, entries[i].Content, StringComparison.Ordinal)
                || !string.Equals(PlanEntries[i].Status, entries[i].Status, StringComparison.Ordinal))
            {
                PlanEntries[i] = new PlanEntryViewModel(entries[i]);
            }
        }
        while (PlanEntries.Count > entries.Count)
        {
            PlanEntries.RemoveAt(PlanEntries.Count - 1);
        }
        for (var i = shared; i < entries.Count; i++)
        {
            PlanEntries.Add(new PlanEntryViewModel(entries[i]));
        }

        if (!string.IsNullOrWhiteSpace(markdown)) PlanMarkdown = markdown;

        if (HasPlan)
        {
            if (_planStep is null)
            {
                SealActiveMarkdownInPlace();
                var cluster = EnsureTailWorkCluster();
                _planStep = WorkStepViewModel.CreatePlan(PlanEntries, PlanMarkdown, _openPlanPreview);
                _planCluster = cluster;
                cluster.AddStep(_planStep);
                AddWorkStep(_planStep);
            }
            else
            {
                _planStep.UpdatePlan(PlanMarkdown);
                _planCluster?.Refresh();
            }
        }

        RefreshWorkSummary();
        SyncLiveTicker();
        OnPropertyChanged(nameof(HasPlan));
        if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
    }

    public void ClearPlan()
    {
        PlanEntries.Clear();
        PlanMarkdown = null;
        if (_planStep is not null)
        {
            _workSteps.Remove(_planStep);
            _expandedWorkSteps?.Remove(_planStep);
            _planCluster?.RemoveStep(_planStep);
            _planStep = null;
            _planCluster = null;
            OnPropertyChanged(nameof(WorkStepCount));
        }
        RefreshWorkSummary();
        SyncLiveTicker();
        OnPropertyChanged(nameof(HasPlan));
        OnPropertyChanged(nameof(HasWorkArea));
        OnPropertyChanged(nameof(CanExpandWork));
    }

    public void SetCompactionNotice(string? summary)
    {
        var label = AppLangResources.Get(AppLangResourceKind.AgentGuiCompactionNotice);
        CompactionNotice = string.IsNullOrWhiteSpace(summary) ? label : $"{label}: {summary.Trim()}";
        OnPropertyChanged(nameof(HasCompactionNotice));
    }

    public void Complete(string? error = null, bool showDuration = true, string? stopReasonNotice = null, string? stopReason = null, string? stopKind = null)
    {
        StopReason = string.IsNullOrWhiteSpace(stopReason) ? null : stopReason.Trim();
        StopKind = string.IsNullOrWhiteSpace(stopKind) ? null : stopKind.Trim();
        _activeThoughtStep?.FinishThought();
        _activeThoughtStep = null;
        for (var i = 0; i < _workSteps.Count; i++)
        {
            _workSteps[i].Seal();
        }
        for (var i = 0; i < GeneratedImages.Count; i++)
        {
            GeneratedImages[i].SettleOnTurnComplete(error);
        }

        if (_elapsed is not null)
        {
            _elapsed.Stop();
            if (showDuration && _elapsed.Elapsed.TotalMilliseconds >= 100)
            {
                DurationText = ToolCallItemViewModel.FormatShortDuration(_elapsed.Elapsed.TotalSeconds);
                OnPropertyChanged(nameof(HasDuration));
            }
        }

        // Seal all segments in place without ever reordering prose or tools.
        // Drop any empty initial preparing cluster so empty/pure-error turns never show a blank work header.
        for (var i = Segments.Count - 1; i >= 0; i--)
        {
            switch (Segments[i])
            {
                case MarkdownSegment md:
                    md.Block.Seal();
                    break;
                case WorkClusterSegment wc when wc.StepCount == 0:
                    wc.Seal();
                    Segments.RemoveAt(i);
                    break;
                case WorkClusterSegment wc:
                    wc.Seal(ReferenceEquals(wc, _activeCluster) ? DurationText : null);
                    break;
            }
        }
        _activeMarkdownSegment = null;
        _activeCluster = null;

        IsStreaming = false;
        IsWaitingForInput = false;
        _isWritingReply = false;

        if (IsWorkExpanded)
        {
            IsWorkExpanded = false;
        }
        _ticker = null;

        if (!string.IsNullOrWhiteSpace(error))
        {
            ErrorText = error;
            OnPropertyChanged(nameof(HasError));
        }
        if (!string.IsNullOrWhiteSpace(stopReasonNotice))
        {
            StopReasonNotice = stopReasonNotice;
            OnPropertyChanged(nameof(HasStopReasonNotice));
        }

        RefreshWorkSummary();
        OnPropertyChanged(nameof(HasWorkArea));
        OnPropertyChanged(nameof(CanCopyReply));
        OnPropertyChanged(nameof(CopyReplyValue));
        OnPropertyChanged(nameof(ShowLiveStatus));
        OnPropertyChanged(nameof(ShowWaitingBadge));
        OnPropertyChanged(nameof(ShowLiveTicker));
        OnPropertyChanged(nameof(LiveTicker));
        OnPropertyChanged(nameof(WorkHeaderDurationText));
        OnPropertyChanged(nameof(HasWorkHeaderDuration));
    }

    /// <summary>Updates this turn in place from a host <see cref="Octopus.Remote.Protocol.AcpEntryMessage"/> snapshot/delta.</summary>
    internal void SyncFromRemote(Octopus.Remote.Protocol.AcpEntryMessage message)
    {
        var wasStreaming = IsStreaming;
        var hadWork = HasWorkArea;
        var hadExpandable = CanExpandWork;
        var hadThought = _hasThoughtContent;
        var hadMarkdown = _hasMarkdownContent;
        var hadError = HasError;
        var hadDuration = HasDuration;
        var prevCanCopy = CanCopyReply;
        var prevShowLiveStatus = ShowLiveStatus;
        var prevShowWaiting = ShowWaitingBadge;
        var prevWorkHeaderDuration = WorkHeaderDurationText;
        var prevHasWorkHeaderDuration = HasWorkHeaderDuration;
        var thoughtChanged = false;
        var markdownChanged = false;

        // 1. Thought step (remote protocol flattens thoughts into a single string).
        var thought = string.IsNullOrWhiteSpace(message.Thought) ? null : message.Thought;
        var thoughtActive = message.IsStreaming
            && thought is not null
            && (message.Tools is not { Count: > 0 })
            && string.IsNullOrWhiteSpace(message.Text);
        if (thought is not null)
        {
            if (_activeThoughtStep is null)
            {
                _activeThoughtStep = WorkStepViewModel.CreateThought(thought, messageId: null, isActive: thoughtActive);
                _workSteps.Insert(0, _activeThoughtStep);
                _expandedWorkSteps?.Insert(0, _activeThoughtStep);
                OnPropertyChanged(nameof(WorkStepCount));
                thoughtChanged = true;
            }
            else
            {
                if (!string.Equals(_activeThoughtStep.ThoughtText, thought, StringComparison.Ordinal))
                {
                    thoughtChanged = true;
                }
                _activeThoughtStep.SyncThoughtFromRemote(thought, thoughtActive);
            }
            _hasThoughtContent = true;
        }
        else if (_activeThoughtStep is not null)
        {
            _workSteps.Remove(_activeThoughtStep);
            _expandedWorkSteps?.Remove(_activeThoughtStep);
            _activeThoughtStep = null;
            _hasThoughtContent = false;
            thoughtChanged = true;
            OnPropertyChanged(nameof(WorkStepCount));
        }

        // 2. Tools + intermediate work notes (in order).
        var incomingTools = message.Tools ?? [];
        var seenToolIds = new HashSet<string>(StringComparer.Ordinal);
        var orderedToolVms = new List<ToolCallItemViewModel>(incomingTools.Count);
        var orderedToolSteps = new List<WorkStepViewModel>(incomingTools.Count);
        foreach (var toolMsg in incomingTools)
        {
            var id = string.IsNullOrWhiteSpace(toolMsg.Id) ? $"tool-{orderedToolVms.Count + 1}" : toolMsg.Id;
            if (!seenToolIds.Add(id)) continue;
            if (!_toolsById.TryGetValue(id, out var existing))
            {
                var vm = new ToolCallItemViewModel(
                    id,
                    _openFile,
                    _openDiff,
                    _openScript,
                    isReplay: !message.IsStreaming,
                    spillStore: EffectiveSpillStore(),
                    openFullOutput: _openFullOutput,
                    openFullDiff: _openFullDiff,
                    exportRaw: _exportRaw);
                vm.SyncFromRemote(toolMsg);
                var step = WorkStepViewModel.CreateTool(vm);
                var hostCluster = _activeCluster ?? new WorkClusterSegment(isActive: message.IsStreaming);
                existing = (vm, step, hostCluster);
                _toolsById[id] = existing;
            }
            else
            {
                existing.Tool.SyncFromRemote(toolMsg);
                existing.Step.NotifyToolUpdated();
            }
            orderedToolVms.Add(existing.Tool);
            orderedToolSteps.Add(existing.Step);
        }
        foreach (var staleId in _toolsById.Keys.Where(id => !seenToolIds.Contains(id)).ToList())
        {
            _toolsById.Remove(staleId);
        }
        if (ReconcileCollection(ToolCalls, orderedToolVms))
        {
            OnPropertyChanged(nameof(HasToolCalls));
        }

        // ACP 2.0 chronological block stream path (falls back transparently to v1 when message.Blocks is null).
        if (message.Blocks is { Count: > 0 } v2Blocks)
        {
            SyncFromRemoteV2(message, v2Blocks, wasStreaming, hadWork, hadExpandable, hadThought, hadMarkdown, hadError, hadDuration, prevCanCopy, prevShowLiveStatus, prevShowWaiting, prevWorkHeaderDuration, prevHasWorkHeaderDuration);
            return;
        }

        // Rebuild _workSteps preserving existing Thought, Tool, Plan, and matching Text instances.
        var existingNotes = _workSteps.Where(s => s.StepKind == WorkStepKind.Text).ToList();
        var noteReuseIndex = 0;
        var notesBySlot = new Dictionary<int, List<string>>();
        if (message.Notes is { Count: > 0 })
        {
            foreach (var note in message.Notes)
            {
                if (string.IsNullOrWhiteSpace(note.Text)) continue;
                var slot = Math.Clamp(note.BeforeToolIndex, 0, orderedToolSteps.Count);
                if (!notesBySlot.TryGetValue(slot, out var bucket))
                {
                    bucket = [];
                    notesBySlot[slot] = bucket;
                }
                bucket.Add(note.Text);
            }
        }

        var nextSteps = new List<WorkStepViewModel>(_workSteps.Count + 4);
        if (_activeThoughtStep is not null) nextSteps.Add(_activeThoughtStep);
        for (var i = 0; i <= orderedToolSteps.Count; i++)
        {
            if (notesBySlot.TryGetValue(i, out var slotNotes))
            {
                foreach (var noteText in slotNotes)
                {
                    WorkStepViewModel noteStep;
                    if (noteReuseIndex < existingNotes.Count)
                    {
                        noteStep = existingNotes[noteReuseIndex++];
                        noteStep.SyncNoteFromRemote(noteText);
                    }
                    else
                    {
                        noteStep = WorkStepViewModel.CreateText(noteText);
                    }
                    nextSteps.Add(noteStep);
                }
            }
            if (i < orderedToolSteps.Count)
            {
                nextSteps.Add(orderedToolSteps[i]);
            }
        }

        // 3. Plan entries.
        if (message.Plan is { Count: > 0 })
        {
            var planModels = message.Plan.Select(p => new AcpPlanEntry { Content = p.Content, Status = p.Status }).ToList();
            var shared = Math.Min(PlanEntries.Count, planModels.Count);
            for (var i = 0; i < shared; i++)
            {
                if (!string.Equals(PlanEntries[i].Content, planModels[i].Content, StringComparison.Ordinal)
                    || !string.Equals(PlanEntries[i].Status, planModels[i].Status, StringComparison.Ordinal))
                {
                    PlanEntries[i] = new PlanEntryViewModel(planModels[i]);
                }
            }
            while (PlanEntries.Count > planModels.Count) PlanEntries.RemoveAt(PlanEntries.Count - 1);
            for (var i = shared; i < planModels.Count; i++) PlanEntries.Add(new PlanEntryViewModel(planModels[i]));
            _planStep ??= WorkStepViewModel.CreatePlan(PlanEntries, PlanMarkdown, _openPlanPreview);
            _planStep.UpdatePlan(PlanMarkdown);
            nextSteps.Add(_planStep);
            OnPropertyChanged(nameof(HasPlan));
        }
        else if (_planStep is not null || PlanEntries.Count > 0)
        {
            PlanEntries.Clear();
            PlanMarkdown = null;
            _planStep = null;
            OnPropertyChanged(nameof(HasPlan));
        }

        var stepsChanged = nextSteps.Count != _workSteps.Count;
        if (!stepsChanged)
        {
            for (var i = 0; i < nextSteps.Count; i++)
            {
                if (!ReferenceEquals(nextSteps[i], _workSteps[i]))
                {
                    stepsChanged = true;
                    break;
                }
            }
        }
        if (stepsChanged)
        {
            _workSteps.Clear();
            _workSteps.AddRange(nextSteps);
            if (_expandedWorkSteps is not null)
            {
                ReconcileCollection(_expandedWorkSteps, nextSteps);
            }
            OnPropertyChanged(nameof(WorkStepCount));
        }

        // 4. Response Markdown (append delta when monotonic so StreamMark parses incrementally).
        var nextText = message.Text ?? "";
        if (string.IsNullOrEmpty(nextText))
        {
            if (_markdown is not null)
            {
                _markdown.Dispose();
                _markdown = null;
                _hasMarkdownContent = false;
                markdownChanged = true;
                OnPropertyChanged(nameof(ResponseMarkdown));
                OnPropertyChanged(nameof(MarkdownText));
            }
        }
        else if (_markdown is null)
        {
            _markdown = new MarkdownBlockViewModel(nextText, sealedInitial: !message.IsStreaming);
            _hasMarkdownContent = !string.IsNullOrWhiteSpace(nextText);
            markdownChanged = true;
            OnPropertyChanged(nameof(ResponseMarkdown));
            OnPropertyChanged(nameof(MarkdownText));
        }
        else
        {
            var currentText = _markdown.Text;
            if (!string.Equals(currentText, nextText, StringComparison.Ordinal))
            {
                if (nextText.Length > currentText.Length && nextText.StartsWith(currentText, StringComparison.Ordinal))
                {
                    _markdown.Append(nextText[currentText.Length..]);
                }
                else
                {
                    _markdown.Dispose();
                    _markdown = new MarkdownBlockViewModel(nextText, sealedInitial: !message.IsStreaming);
                    OnPropertyChanged(nameof(ResponseMarkdown));
                }
                _hasMarkdownContent = !string.IsNullOrWhiteSpace(nextText);
                markdownChanged = true;
                OnPropertyChanged(nameof(MarkdownText));
            }
        }

        // 5. Streaming state, error, duration, and Scheme A segment projection for remote mirror.
        if (wasStreaming && !message.IsStreaming)
        {
            _activeThoughtStep?.FinishThought();
            for (var i = 0; i < _workSteps.Count; i++) _workSteps[i].Seal();
            _markdown?.Seal();
            if (IsWorkExpanded) IsWorkExpanded = false;
            _ticker = null;
        }
        IsStreaming = message.IsStreaming;
        _isWritingReply = message.IsStreaming && _hasMarkdownContent && !HasAnyRunningTool();

        var nextError = string.IsNullOrWhiteSpace(message.ErrorText) ? null : message.ErrorText;
        if (!string.Equals(ErrorText, nextError, StringComparison.Ordinal)) ErrorText = nextError;

        var nextDuration = message.Duration ?? "";
        if (!string.Equals(DurationText, nextDuration, StringComparison.Ordinal)) DurationText = nextDuration;

        SyncRemoteSegments(nextSteps, message.IsStreaming, nextDuration);
        RefreshWorkSummary();
        SyncLiveTicker();

        if (hadThought != _hasThoughtContent) OnPropertyChanged(nameof(HasThought));
        if (thoughtChanged) OnPropertyChanged(nameof(ThoughtText));
        if (hadMarkdown != _hasMarkdownContent) OnPropertyChanged(nameof(HasMarkdown));
        if (hadError != HasError) OnPropertyChanged(nameof(HasError));
        if (hadDuration != HasDuration) OnPropertyChanged(nameof(HasDuration));
        if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
        if (prevCanCopy != CanCopyReply) OnPropertyChanged(nameof(CanCopyReply));
        if (prevCanCopy != CanCopyReply || (CanCopyReply && markdownChanged)) OnPropertyChanged(nameof(CopyReplyValue));
        if (prevShowLiveStatus != ShowLiveStatus) OnPropertyChanged(nameof(ShowLiveStatus));
        if (prevShowWaiting != ShowWaitingBadge) OnPropertyChanged(nameof(ShowWaitingBadge));
        if (!string.Equals(prevWorkHeaderDuration, WorkHeaderDurationText, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(WorkHeaderDurationText));
        }
        if (prevHasWorkHeaderDuration != HasWorkHeaderDuration) OnPropertyChanged(nameof(HasWorkHeaderDuration));
    }

    private static bool ReconcileCollection<T>(ObservableCollection<T> target, List<T> next)
    {
        var changed = false;
        var common = Math.Min(target.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(target[i], next[i]))
            {
                target[i] = next[i];
                changed = true;
            }
        }
        while (target.Count > next.Count)
        {
            target.RemoveAt(target.Count - 1);
            changed = true;
        }
        for (var i = common; i < next.Count; i++)
        {
            target.Add(next[i]);
            changed = true;
        }
        return changed;
    }

    private void SyncFromRemoteV2(
        Octopus.Remote.Protocol.AcpEntryMessage message,
        List<Octopus.Remote.Protocol.AcpBlockMessage> blocks,
        bool wasStreaming,
        bool hadWork,
        bool hadExpandable,
        bool hadThought,
        bool hadMarkdown,
        bool hadError,
        bool hadDuration,
        bool prevCanCopy,
        bool prevShowLiveStatus,
        bool prevShowWaiting,
        string prevWorkHeaderDuration,
        bool prevHasWorkHeaderDuration)
    {
        _remoteMarkdownByBlockId ??= new Dictionary<string, MarkdownSegment>(StringComparer.Ordinal);
        _remoteThoughtByBlockId ??= new Dictionary<string, WorkStepViewModel>(StringComparer.Ordinal);
        _remoteClustersByKey ??= new Dictionary<string, WorkClusterSegment>(StringComparer.Ordinal);

        // Sync PlanEntries from message.Plan so plan steps and task fallback have live entries.
        if (message.Plan is { Count: > 0 })
        {
            var planModels = message.Plan.Select(p => new AcpPlanEntry { Content = p.Content, Status = p.Status }).ToList();
            var shared = Math.Min(PlanEntries.Count, planModels.Count);
            for (var i = 0; i < shared; i++)
            {
                if (!string.Equals(PlanEntries[i].Content, planModels[i].Content, StringComparison.Ordinal)
                    || !string.Equals(PlanEntries[i].Status, planModels[i].Status, StringComparison.Ordinal))
                {
                    PlanEntries[i] = new PlanEntryViewModel(planModels[i]);
                }
            }
            while (PlanEntries.Count > planModels.Count) PlanEntries.RemoveAt(PlanEntries.Count - 1);
            for (var i = shared; i < planModels.Count; i++) PlanEntries.Add(new PlanEntryViewModel(planModels[i]));
            OnPropertyChanged(nameof(HasPlan));
        }
        else if (PlanEntries.Count > 0 || _planStep is not null)
        {
            PlanEntries.Clear();
            PlanMarkdown = null;
            _planStep = null;
            _planCluster = null;
            OnPropertyChanged(nameof(HasPlan));
        }

        var nextSegments = new List<AssistantSegment>(blocks.Count);
        var nextWorkSteps = new List<WorkStepViewModel>(blocks.Count);
        var seenMarkdownIds = new HashSet<string>(StringComparer.Ordinal);
        var seenThoughtIds = new HashSet<string>(StringComparer.Ordinal);
        var seenClusterKeys = new HashSet<string>(StringComparer.Ordinal);
        var seenImageIds = new HashSet<string>(StringComparer.Ordinal);

        List<WorkStepViewModel>? pendingClusterSteps = null;
        string? pendingClusterKey = null;
        ImageSegment? pendingImageSegment = null;
        WorkClusterSegment? lastCluster = null;
        MarkdownSegment? lastMarkdown = null;
        var hasThought = false;
        var hasMarkdown = false;
        var thoughtChanged = false;
        var markdownChanged = false;
        string? nextCompaction = null;
        string? nextStopReason = null;

        void FlushPendingCluster()
        {
            if (pendingClusterSteps is not { Count: > 0 } || pendingClusterKey is null) return;
            seenClusterKeys.Add(pendingClusterKey);
            if (!_remoteClustersByKey.TryGetValue(pendingClusterKey, out var cluster))
            {
                cluster = new WorkClusterSegment(isActive: false);
                _remoteClustersByKey[pendingClusterKey] = cluster;
            }
            cluster.SyncSteps(pendingClusterSteps);
            nextSegments.Add(cluster);
            lastCluster = cluster;
            pendingClusterSteps = null;
            pendingClusterKey = null;
        }

        void FlushPendingImages()
        {
            if (pendingImageSegment is null) return;
            nextSegments.Add(pendingImageSegment);
            pendingImageSegment = null;
        }

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            var blockId = string.IsNullOrEmpty(block.Id) ? $"blk-{i}" : block.Id;
            switch (block.Kind)
            {
                case Octopus.Remote.Protocol.AcpBlockKinds.Thought:
                {
                    FlushPendingImages();
                    var text = block.Text ?? "";
                    if (string.IsNullOrWhiteSpace(text)) break;
                    seenThoughtIds.Add(blockId);
                    var active = message.IsStreaming && block.IsStreaming;
                    if (!_remoteThoughtByBlockId.TryGetValue(blockId, out var step))
                    {
                        step = WorkStepViewModel.CreateThought(text, messageId: blockId, isActive: active);
                        _remoteThoughtByBlockId[blockId] = step;
                        thoughtChanged = true;
                    }
                    else
                    {
                        if (!string.Equals(step.ThoughtText, text, StringComparison.Ordinal)) thoughtChanged = true;
                        step.SyncThoughtFromRemote(text, active);
                    }
                    pendingClusterKey ??= blockId;
                    pendingClusterSteps ??= [];
                    pendingClusterSteps.Add(step);
                    nextWorkSteps.Add(step);
                    hasThought = true;
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Tool:
                {
                    FlushPendingImages();
                    if (string.IsNullOrEmpty(block.ToolId) || !_toolsById.TryGetValue(block.ToolId, out var toolEntry)) break;
                    pendingClusterKey ??= blockId;
                    pendingClusterSteps ??= [];
                    pendingClusterSteps.Add(toolEntry.Step);
                    nextWorkSteps.Add(toolEntry.Step);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Plan:
                {
                    FlushPendingImages();
                    if (!string.IsNullOrWhiteSpace(block.Text)) PlanMarkdown = block.Text;
                    _planStep ??= WorkStepViewModel.CreatePlan(PlanEntries, PlanMarkdown, _openPlanPreview);
                    _planStep.UpdatePlan(PlanMarkdown);
                    pendingClusterKey ??= blockId;
                    pendingClusterSteps ??= [];
                    pendingClusterSteps.Add(_planStep);
                    nextWorkSteps.Add(_planStep);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Markdown:
                {
                    FlushPendingCluster();
                    FlushPendingImages();
                    var nextText = block.Text ?? "";
                    if (string.IsNullOrWhiteSpace(nextText)) break;
                    seenMarkdownIds.Add(blockId);
                    if (!_remoteMarkdownByBlockId.TryGetValue(blockId, out var seg))
                    {
                        var mdBlock = new MarkdownBlockViewModel(nextText, messageId: blockId, sealedInitial: !(message.IsStreaming && block.IsStreaming));
                        seg = new MarkdownSegment(mdBlock);
                        _remoteMarkdownByBlockId[blockId] = seg;
                        markdownChanged = true;
                    }
                    else
                    {
                        var cur = seg.Block.Text;
                        if (!string.Equals(cur, nextText, StringComparison.Ordinal))
                        {
                            if (nextText.Length > cur.Length && nextText.StartsWith(cur, StringComparison.Ordinal))
                            {
                                seg.Block.Append(nextText[cur.Length..]);
                            }
                            else
                            {
                                seg.Dispose();
                                seg = new MarkdownSegment(new MarkdownBlockViewModel(nextText, messageId: blockId, sealedInitial: !(message.IsStreaming && block.IsStreaming)));
                                _remoteMarkdownByBlockId[blockId] = seg;
                            }
                            markdownChanged = true;
                        }
                        if (!message.IsStreaming || !block.IsStreaming) seg.Block.Seal();
                    }
                    nextSegments.Add(seg);
                    lastMarkdown = seg;
                    hasMarkdown = true;
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Image when block.Image is { } imgMsg:
                {
                    FlushPendingCluster();
                    var imgId = string.IsNullOrWhiteSpace(imgMsg.Id) ? blockId : imgMsg.Id;
                    seenImageIds.Add(imgId);
                    if (!_imagesById.TryGetValue(imgId, out var imgVm))
                    {
                        imgVm = new ImageGenerationItemViewModel(imgId, _openFile, _workingDirectory, isReplay: !message.IsStreaming);
                        _imagesById[imgId] = imgVm;
                        GeneratedImages.Add(imgVm);
                        OnPropertyChanged(nameof(HasGeneratedImages));
                    }
                    imgVm.ApplyToolUpdate(new AcpToolCallUpdate
                    {
                        ToolCallId = imgId,
                        IsImageGeneration = true,
                        Status = imgMsg.Status switch
                        {
                            "queued" => "pending",
                            "generating" => "in_progress",
                            "error" => "failed",
                            _ => "completed",
                        },
                        ImagePrompt = imgMsg.Prompt,
                        ImageProgress = imgMsg.Progress,
                        ImageAspectRatio = imgMsg.AspectRatio,
                        Stderr = imgMsg.ErrorMessage,
                    }, string.IsNullOrWhiteSpace(imgMsg.FilePath) ? null : new AcpImageContent
                    {
                        FilePath = imgMsg.FilePath,
                        AltText = imgMsg.AltText,
                    });
                    pendingImageSegment ??= new ImageSegment();
                    pendingImageSegment.Images.Add(imgVm);
                    break;
                }

                case Octopus.Remote.Protocol.AcpBlockKinds.Notice:
                {
                    if (string.Equals(block.NoticeKind, Octopus.Remote.Protocol.AcpNoticeKinds.Compaction, StringComparison.Ordinal))
                    {
                        nextCompaction = block.Text;
                    }
                    else if (string.Equals(block.NoticeKind, Octopus.Remote.Protocol.AcpNoticeKinds.StopReason, StringComparison.Ordinal))
                    {
                        nextStopReason = block.Text;
                    }
                    break;
                }

                default:
                    // Forward compatibility: unknown future block kinds with plain text render as Markdown; others are ignored safely.
                    if (!string.IsNullOrWhiteSpace(block.Text))
                    {
                        FlushPendingCluster();
                        FlushPendingImages();
                        seenMarkdownIds.Add(blockId);
                        if (!_remoteMarkdownByBlockId.TryGetValue(blockId, out var fallbackSeg))
                        {
                            fallbackSeg = new MarkdownSegment(new MarkdownBlockViewModel(block.Text, messageId: blockId, sealedInitial: true));
                            _remoteMarkdownByBlockId[blockId] = fallbackSeg;
                            markdownChanged = true;
                        }
                        nextSegments.Add(fallbackSeg);
                        lastMarkdown = fallbackSeg;
                        hasMarkdown = true;
                    }
                    break;
            }
        }

        FlushPendingCluster();
        FlushPendingImages();

        // Prune stale cached remote blocks no longer in the entry.
        foreach (var stale in _remoteMarkdownByBlockId.Keys.Where(k => !seenMarkdownIds.Contains(k)).ToList())
        {
            _remoteMarkdownByBlockId[stale].Dispose();
            _remoteMarkdownByBlockId.Remove(stale);
        }
        foreach (var stale in _remoteThoughtByBlockId.Keys.Where(k => !seenThoughtIds.Contains(k)).ToList())
        {
            _remoteThoughtByBlockId.Remove(stale);
        }
        foreach (var stale in _remoteClustersByKey.Keys.Where(k => !seenClusterKeys.Contains(k)).ToList())
        {
            _remoteClustersByKey[stale].Seal();
            _remoteClustersByKey.Remove(stale);
        }
        foreach (var stale in _imagesById.Keys.Where(k => !seenImageIds.Contains(k)).ToList())
        {
            var oldImg = _imagesById[stale];
            _imagesById.Remove(stale);
            GeneratedImages.Remove(oldImg);
            oldImg.Dispose();
            OnPropertyChanged(nameof(HasGeneratedImages));
        }

        var stepsChanged = nextWorkSteps.Count != _workSteps.Count;
        if (!stepsChanged)
        {
            for (var i = 0; i < nextWorkSteps.Count; i++)
            {
                if (!ReferenceEquals(nextWorkSteps[i], _workSteps[i])) { stepsChanged = true; break; }
            }
        }
        if (stepsChanged)
        {
            _workSteps.Clear();
            _workSteps.AddRange(nextWorkSteps);
            if (_expandedWorkSteps is not null) ReconcileCollection(_expandedWorkSteps, nextWorkSteps);
            OnPropertyChanged(nameof(WorkStepCount));
        }

        var nextDuration = message.Duration ?? "";
        var tailIsCluster = nextSegments.Count > 0 && ReferenceEquals(nextSegments[^1], lastCluster);
        for (var i = 0; i < nextSegments.Count; i++)
        {
            if (nextSegments[i] is WorkClusterSegment wc)
            {
                var activeCluster = message.IsStreaming && ReferenceEquals(wc, lastCluster) && (tailIsCluster || wc.HasAnyRunningTool());
                wc.SetDurationText(ReferenceEquals(wc, lastCluster) ? nextDuration : "");
                if (!message.IsStreaming && wasStreaming) wc.Seal(ReferenceEquals(wc, lastCluster) ? nextDuration : null);
                else wc.SetActive(activeCluster);
            }
        }

        ReconcileCollection(Segments, nextSegments);

        _activeCluster = lastCluster;
        _activeMarkdownSegment = lastMarkdown;
        var prevMarkdownRef = _markdown;
        _markdown = lastMarkdown?.Block;
        _hasThoughtContent = hasThought;
        _hasMarkdownContent = hasMarkdown;

        if (!ReferenceEquals(prevMarkdownRef, _markdown)) OnPropertyChanged(nameof(ResponseMarkdown));
        if (markdownChanged) OnPropertyChanged(nameof(MarkdownText));

        if (!string.Equals(CompactionNotice, nextCompaction, StringComparison.Ordinal))
        {
            CompactionNotice = nextCompaction;
            OnPropertyChanged(nameof(HasCompactionNotice));
        }
        if (!string.Equals(StopReasonNotice, nextStopReason, StringComparison.Ordinal))
        {
            StopReasonNotice = nextStopReason;
            OnPropertyChanged(nameof(HasStopReasonNotice));
        }

        if (wasStreaming && !message.IsStreaming)
        {
            for (var i = 0; i < _workSteps.Count; i++) _workSteps[i].Seal();
            if (IsWorkExpanded) IsWorkExpanded = false;
            _ticker = null;
        }

        IsStreaming = message.IsStreaming;
        _isWritingReply = message.IsStreaming && hasMarkdown && !tailIsCluster && !HasAnyRunningTool();

        var nextError = string.IsNullOrWhiteSpace(message.ErrorText) ? null : message.ErrorText;
        if (!string.Equals(ErrorText, nextError, StringComparison.Ordinal)) ErrorText = nextError;
        if (!string.Equals(DurationText, nextDuration, StringComparison.Ordinal)) DurationText = nextDuration;

        RefreshWorkSummary();
        SyncLiveTicker();

        if (hadThought != _hasThoughtContent) OnPropertyChanged(nameof(HasThought));
        if (thoughtChanged) OnPropertyChanged(nameof(ThoughtText));
        if (hadMarkdown != _hasMarkdownContent) OnPropertyChanged(nameof(HasMarkdown));
        if (hadError != HasError) OnPropertyChanged(nameof(HasError));
        if (hadDuration != HasDuration) OnPropertyChanged(nameof(HasDuration));
        if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
        if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
        if (prevCanCopy != CanCopyReply) OnPropertyChanged(nameof(CanCopyReply));
        if (prevCanCopy != CanCopyReply || (CanCopyReply && markdownChanged)) OnPropertyChanged(nameof(CopyReplyValue));
        if (prevShowLiveStatus != ShowLiveStatus) OnPropertyChanged(nameof(ShowLiveStatus));
        if (prevShowWaiting != ShowWaitingBadge) OnPropertyChanged(nameof(ShowWaitingBadge));
        if (!string.Equals(prevWorkHeaderDuration, WorkHeaderDurationText, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(WorkHeaderDurationText));
        }
        if (prevHasWorkHeaderDuration != HasWorkHeaderDuration) OnPropertyChanged(nameof(HasWorkHeaderDuration));
    }

    /// <summary>Applies an ACP 2.0 incremental append delta in O(1) directly into the target block without reparsing the turn.</summary>
    internal bool ApplyRemoteBlockDelta(Octopus.Remote.Protocol.AcpBlockDeltaMessage delta)
    {
        if (string.IsNullOrEmpty(delta.BlockId)) return true;

        switch (delta.Kind)
        {
            case Octopus.Remote.Protocol.AcpBlockKinds.Markdown:
            {
                _remoteMarkdownByBlockId ??= new Dictionary<string, MarkdownSegment>(StringComparer.Ordinal);
                var hadMarkdown = _hasMarkdownContent;
                if (!_remoteMarkdownByBlockId.TryGetValue(delta.BlockId, out var seg))
                {
                    var text = delta.AppendText ?? "";
                    var streaming = delta.IsStreaming ?? IsStreaming;
                    seg = new MarkdownSegment(new MarkdownBlockViewModel(text, messageId: delta.BlockId, sealedInitial: !streaming));
                    _remoteMarkdownByBlockId[delta.BlockId] = seg;
                    _activeCluster?.SetActive(false);
                    Segments.Add(seg);
                    _activeMarkdownSegment = seg;
                    _markdown = seg.Block;
                    OnPropertyChanged(nameof(ResponseMarkdown));
                }
                else
                {
                    if (!string.IsNullOrEmpty(delta.AppendText))
                    {
                        seg.Block.Append(delta.AppendText);
                    }
                    if (delta.IsStreaming == false)
                    {
                        seg.Block.Seal();
                    }
                }
                if (!_hasMarkdownContent && !string.IsNullOrWhiteSpace(delta.AppendText))
                {
                    _hasMarkdownContent = true;
                }
                if (!HasAnyRunningTool() && !_isWritingReply)
                {
                    _isWritingReply = true;
                    SyncLiveTicker();
                }
                OnPropertyChanged(nameof(MarkdownText));
                if (hadMarkdown != _hasMarkdownContent)
                {
                    OnPropertyChanged(nameof(HasMarkdown));
                    OnPropertyChanged(nameof(CanCopyReply));
                }
                return true;
            }

            case Octopus.Remote.Protocol.AcpBlockKinds.Thought:
            {
                _remoteThoughtByBlockId ??= new Dictionary<string, WorkStepViewModel>(StringComparer.Ordinal);
                _remoteClustersByKey ??= new Dictionary<string, WorkClusterSegment>(StringComparer.Ordinal);
                var hadWork = HasWorkArea;
                var hadExpandable = CanExpandWork;
                var hadThought = _hasThoughtContent;

                if (!_remoteThoughtByBlockId.TryGetValue(delta.BlockId, out var step))
                {
                    var text = delta.AppendText ?? "";
                    var active = delta.IsStreaming ?? IsStreaming;
                    step = WorkStepViewModel.CreateThought(text, messageId: delta.BlockId, isActive: active);
                    _remoteThoughtByBlockId[delta.BlockId] = step;
                    var cluster = EnsureTailWorkCluster();
                    _remoteClustersByKey.TryAdd(delta.BlockId, cluster);
                    cluster.AddStep(step);
                    AddWorkStep(step);
                }
                else
                {
                    if (!string.IsNullOrEmpty(delta.AppendText))
                    {
                        step.AppendThought(delta.AppendText);
                    }
                    if (delta.IsStreaming == false)
                    {
                        step.FinishThought();
                    }
                    _activeCluster?.Refresh();
                }

                if (!_hasThoughtContent && !string.IsNullOrWhiteSpace(delta.AppendText))
                {
                    _hasThoughtContent = true;
                }
                _isWritingReply = false;
                RefreshWorkSummary();
                SyncLiveTicker();
                OnPropertyChanged(nameof(ThoughtText));
                if (hadThought != _hasThoughtContent) OnPropertyChanged(nameof(HasThought));
                if (hadWork != HasWorkArea) OnPropertyChanged(nameof(HasWorkArea));
                if (hadExpandable != CanExpandWork) OnPropertyChanged(nameof(CanExpandWork));
                return true;
            }

            default:
                // Ignore unknown future delta kinds safely.
                return true;
        }
    }

    private void SyncRemoteSegments(List<WorkStepViewModel> remoteSteps, bool isStreaming, string duration)
    {
        var desired = new List<AssistantSegment>(2);
        var hasWork = remoteSteps.Count > 0 || (isStreaming && !_hasMarkdownContent);
        if (hasWork)
        {
            _activeCluster ??= new WorkClusterSegment(isActive: isStreaming && !_isWritingReply);
            _activeCluster.SyncSteps(remoteSteps);
            _activeCluster.SetDurationText(duration);
            _activeCluster.SetActive(isStreaming && !_isWritingReply);
            desired.Add(_activeCluster);
        }
        else
        {
            _activeCluster?.Seal();
            _activeCluster = null;
        }

        if (_markdown is not null && _hasMarkdownContent)
        {
            if (_activeMarkdownSegment is null || !ReferenceEquals(_activeMarkdownSegment.Block, _markdown))
            {
                _activeMarkdownSegment = new MarkdownSegment(_markdown);
            }
            desired.Add(_activeMarkdownSegment);
        }
        else
        {
            _activeMarkdownSegment = null;
        }

        ReconcileCollection(Segments, desired);
    }

    private WorkClusterSegment EnsureTailWorkCluster()
    {
        if (_activeCluster is not null && Segments.Count > 0 && ReferenceEquals(Segments[^1], _activeCluster))
        {
            if (IsStreaming) _activeCluster.SetActive(true);
            return _activeCluster;
        }
        _activeCluster?.SetActive(false);
        var created = new WorkClusterSegment(isActive: IsStreaming);
        created.SetWaitingForInput(IsWaitingForInput);
        if (IsWorkExpanded) created.IsExpanded = true;
        _activeCluster = created;
        Segments.Add(created);
        return created;
    }

    private void SealActiveMarkdownInPlace()
    {
        if (_activeMarkdownSegment is null) return;
        _activeMarkdownSegment.Block.Seal();
        _activeMarkdownSegment = null;
        _markdownBreakPending = false;
    }

    private void AddWorkStep(WorkStepViewModel step)
    {
        _workSteps.Add(step);
        _expandedWorkSteps?.Add(step);
        OnPropertyChanged(nameof(WorkStepCount));
    }

    private bool HasAnyRunningTool()
    {
        for (var i = 0; i < ToolCalls.Count; i++)
        {
            if (ToolCalls[i].IsRunning) return true;
        }
        return false;
    }

    private void SyncLiveTicker()
    {
        var show = ShowLiveTicker;
        var showChanged = _lastShowLiveTicker != show;
        _lastShowLiveTicker = show;
        if (show)
        {
            if (_activeCluster is not null)
            {
                _activeCluster.SetActive(true);
                _activeCluster.SetWaitingForInput(IsWaitingForInput);
                _activeCluster.Refresh();
                if (showChanged)
                {
                    OnPropertyChanged(nameof(ShowLiveTicker));
                    OnPropertyChanged(nameof(LiveTicker));
                }
                return;
            }
            var created = _ticker is null;
            _ticker ??= new WorkTickerViewModel();
            _ticker.Sync(_workSteps);
            if (showChanged) OnPropertyChanged(nameof(ShowLiveTicker));
            if (created) OnPropertyChanged(nameof(LiveTicker));
        }
        else
        {
            var hadTicker = _ticker is not null || (_activeCluster?.LiveTicker is not null);
            if (!IsStreaming || _isWritingReply)
            {
                _activeCluster?.SetActive(false);
            }
            else
            {
                _activeCluster?.SetWaitingForInput(IsWaitingForInput);
                _activeCluster?.Refresh();
            }
            _ticker = null;
            if (showChanged) OnPropertyChanged(nameof(ShowLiveTicker));
            if (hadTicker) OnPropertyChanged(nameof(LiveTicker));
        }
    }

    internal static (string Title, string Counts, string Failed) FormatWorkSummary(IReadOnlyList<WorkStepViewModel> steps, bool isStreaming)
    {
        int exec = 0, search = 0, read = 0, edit = 0, fetch = 0, think = 0, plan = 0, image = 0, other = 0, failed = 0;
        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (step.IsFailed) failed++;
            switch (step.StepKind)
            {
                case WorkStepKind.Thought:
                    think++;
                    break;
                case WorkStepKind.Plan:
                    plan++;
                    break;
                case WorkStepKind.Tool:
                    switch (step.Tool?.Kind)
                    {
                        case "execute": exec++; break;
                        case "search": search++; break;
                        case "read": read++; break;
                        case "edit" or "delete" or "move": edit++; break;
                        case "fetch": fetch++; break;
                        case "think": think++; break;
                        case "image": image++; break;
                        default: other++; break;
                    }
                    break;
                case WorkStepKind.Text:
                    break;
            }
        }

        var countedSteps = exec + search + read + edit + fetch + think + plan + image + other;

        string nextTitle;
        string nextCounts;
        if (isStreaming)
        {
            nextTitle = AppLangResources.Get(AppLangResourceKind.AgentGuiWorkAreaLabel);
            var parts = new List<string>(6);
            if (exec > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountExec, exec));
            if (search > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountSearch, search));
            if (read > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountRead, read));
            if (edit > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountEdit, edit));
            if (fetch > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountFetch, fetch));
            if (image > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountImage, image));
            if (think > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountThink, think));
            if (plan > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountPlan, plan));
            if (other > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCountOther, other));
            nextCounts = parts.Count > 0
                ? string.Join(" · ", parts)
                : AppLangResources.Get(AppLangResourceKind.AgentGuiWorkPreparing);
        }
        else
        {
            nextTitle = countedSteps switch
            {
                0 => AppLangResources.Get(AppLangResourceKind.AgentGuiWorkAreaLabel),
                1 => AppLangResources.Get(AppLangResourceKind.AgentGuiWorkCompletedSingleStep),
                _ => AppLangResources.Format(AppLangResourceKind.AgentGuiWorkCompletedSteps, countedSteps),
            };
            var parts = new List<string>(6);
            if (exec > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortExec, exec));
            if (search > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortSearch, search));
            if (read > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortRead, read));
            if (edit > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortEdit, edit));
            if (fetch > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortFetch, fetch));
            if (image > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortImage, image));
            if (think > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortThink, think));
            if (plan > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortPlan, plan));
            if (other > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiWorkShortOther, other));
            nextCounts = parts.Count > 0 ? $"· {string.Join(" · ", parts)}" : "";
        }

        var nextFailed = failed > 0
            ? $"· {AppLangResources.Format(AppLangResourceKind.AgentGuiWorkFailedCount, failed)}"
            : "";

        return (nextTitle, nextCounts, nextFailed);
    }

    private void RefreshWorkSummary()
    {
        var (nextTitle, nextCounts, nextFailed) = FormatWorkSummary(_workSteps, IsStreaming);

        if (_workHeaderTitle != nextTitle)
        {
            _workHeaderTitle = nextTitle;
            OnPropertyChanged(nameof(WorkHeaderTitle));
        }
        if (_workHeaderCounts != nextCounts)
        {
            _workHeaderCounts = nextCounts;
            OnPropertyChanged(nameof(WorkHeaderCounts));
            OnPropertyChanged(nameof(HasWorkHeaderCounts));
        }
        if (_workHeaderFailedText != nextFailed)
        {
            _workHeaderFailedText = nextFailed;
            OnPropertyChanged(nameof(WorkHeaderFailedText));
            OnPropertyChanged(nameof(HasWorkFailures));
        }
    }

    private ToolOutputSpillStore EffectiveSpillStore() =>
        _spillStore ?? (_ownedSpillStore ??= new ToolOutputSpillStore());

    public void Dispose()
    {
        for (var i = 0; i < Segments.Count; i++)
        {
            if (Segments[i] is IDisposable d) d.Dispose();
        }
        Segments.Clear();
        _markdown?.Dispose();
        _markdown = null;
        _activeMarkdownSegment = null;
        _activeCluster = null;
        for (var i = 0; i < GeneratedImages.Count; i++)
        {
            GeneratedImages[i].Dispose();
        }
        GeneratedImages.Clear();
        _imagesById.Clear();
        for (var i = 0; i < ToolCalls.Count; i++)
        {
            ToolCalls[i].Dispose();
        }
        _ownedSpillStore?.Dispose();
        _ownedSpillStore = null;
    }

    private static bool CanContinueMessage(string? existingId, string? incomingId) =>
        string.IsNullOrEmpty(existingId)
        || string.IsNullOrEmpty(incomingId)
        || string.Equals(existingId, incomingId, StringComparison.Ordinal);
}

/// <summary>An actionable permission option button inside <see cref="PermissionCardItem"/>.</summary>
public sealed class PermissionActionViewModel(AcpPermissionOption option, Action<string> choose)
{
    public string OptionId { get; } = option.OptionId;
    public string Label { get; } = string.IsNullOrWhiteSpace(option.Name) ? option.OptionId : option.Name;
    /// <summary>ACP's kind of the option (<c>allow_once</c>, <c>reject_always</c>…), for a device that shows the card.</summary>
    public string Kind { get; } = option.Kind;
    public bool IsPrimary => option.Kind == "allow_once";
    public bool IsDanger => option.Kind is "reject_once" or "reject_always";
    public ButtonVariant Variant => option.Kind switch
    {
        "allow_once" => ButtonVariant.Primary,
        "reject_once" or "reject_always" => ButtonVariant.Ghost,
        _ => ButtonVariant.Secondary,
    };
    public IRelayCommand ChooseCommand { get; } = new RelayCommand(() => choose(option.OptionId));
}

/// <summary>Interactive inline permission approval strip (never auto-approved when user confirmation is required).</summary>
public sealed partial class PermissionCardItem : AgentTimelineItem
{
    private readonly Action<string?> _resolve;

    public PermissionCardItem(AcpPermissionRequest request, Action<string?> resolve)
    {
        _resolve = resolve;
        var rawTitle = request.ToolCall.Title?.Trim();
        var rawDetail = (request.ActionDetail ?? request.ToolCall.Command ?? request.ToolCall.Locations.FirstOrDefault()?.Path)?.Trim();
        if (string.IsNullOrWhiteSpace(rawTitle))
        {
            Title = AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionTitle);
            ActionDetail = rawDetail;
        }
        else if (!string.IsNullOrEmpty(rawDetail) && string.Equals(rawTitle, rawDetail, StringComparison.Ordinal))
        {
            Title = AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionTitle);
            ActionDetail = rawDetail;
        }
        else
        {
            Title = rawTitle;
            ActionDetail = rawDetail;
        }
        WarningMessage = request.WarningMessage;
        foreach (var opt in request.Options)
        {
            Actions.Add(new PermissionActionViewModel(opt, Select));
        }
    }

    public string Title { get; }
    public string? ActionDetail { get; }
    public string? WarningMessage { get; }
    public bool HasActionDetail => !string.IsNullOrWhiteSpace(ActionDetail);
    public bool HasWarning => !string.IsNullOrWhiteSpace(WarningMessage);
    public ObservableCollection<PermissionActionViewModel> Actions { get; } = [];

    [ObservableProperty] public partial bool IsResolved { get; set; }
    [ObservableProperty] public partial string ResolvedSummary { get; set; } = "";

    private void Select(string optionId)
    {
        if (IsResolved) return;
        IsResolved = true;
        var chosen = Actions.FirstOrDefault(a => a.OptionId == optionId)?.Label ?? optionId;
        ResolvedSummary = chosen;
        _resolve(optionId);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel);
        _resolve(null);
    }

    internal void SyncFromRemote(Octopus.Remote.Protocol.AcpPermissionMessage message)
    {
        IsResolved = message.IsResolved;
        ResolvedSummary = message.ResolvedSummary ?? "";
    }
}

/// <summary>One selectable choice chip inside a <see cref="QuestionFieldViewModel"/>.</summary>
public sealed partial class QuestionChoiceViewModel : ObservableObject
{
    private readonly Action<QuestionChoiceViewModel> _toggle;

    public QuestionChoiceViewModel(AcpQuestionOption option, Action<QuestionChoiceViewModel> toggle)
    {
        Id = option.Id;
        Label = option.Label;
        Description = option.Description;
        _toggle = toggle;
    }

    public string Id { get; }
    public string Label { get; }
    public string? Description { get; }
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    [ObservableProperty] public partial bool IsSelected { get; set; }

    [RelayCommand]
    private void Toggle() => _toggle(this);
}

/// <summary>One question field inside a <see cref="QuestionCardItem"/>.</summary>
public sealed partial class QuestionFieldViewModel : ObservableObject
{
    public QuestionFieldViewModel(AcpQuestionItem item)
    {
        Id = item.Id;
        Prompt = item.Prompt;
        ValueType = item.ValueType;
        Required = item.Required;
        MultiSelect = item.MultiSelect;
        AllowFreeText = item.AllowFreeText || item.Options.Count == 0;
        foreach (var opt in item.Options)
        {
            Choices.Add(new QuestionChoiceViewModel(opt, OnChoiceToggled));
        }
        if (!string.IsNullOrEmpty(item.DefaultValue))
        {
            var matched = Choices.FirstOrDefault(c => string.Equals(c.Id, item.DefaultValue, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                matched.IsSelected = true;
            }
            else if (AllowFreeText)
            {
                FreeText = item.DefaultValue;
            }
        }
        else if (Choices.Count > 0 && !MultiSelect)
        {
            Choices[0].IsSelected = true;
        }
    }

    public string Id { get; }
    public string Prompt { get; }
    public string ValueType { get; }
    public bool Required { get; }
    public bool MultiSelect { get; }
    public bool AllowFreeText { get; }
    public bool HasChoices => Choices.Count > 0;
    public ObservableCollection<QuestionChoiceViewModel> Choices { get; } = [];

    [ObservableProperty] public partial string FreeText { get; set; } = "";

    private void OnChoiceToggled(QuestionChoiceViewModel choice)
    {
        if (MultiSelect)
        {
            choice.IsSelected = !choice.IsSelected;
        }
        else
        {
            foreach (var c in Choices) c.IsSelected = ReferenceEquals(c, choice);
        }
    }

    public IReadOnlyList<string> CollectAnswers()
    {
        var list = Choices.Where(c => c.IsSelected).Select(c => c.Id).ToList();
        if (AllowFreeText && !string.IsNullOrWhiteSpace(FreeText))
        {
            list.Add(FreeText.Trim());
        }
        return list;
    }
}

/// <summary>Interactive inline elicitation / question prompt (ACP <c>elicitation/create</c> mode=form or dialect questions).</summary>
public sealed partial class QuestionCardItem : AgentTimelineItem
{
    private readonly Action<AcpFormElicitationResponse> _resolve;

    public QuestionCardItem(AcpQuestionRequest request, Action<IReadOnlyDictionary<string, IReadOnlyList<string>>?> resolve)
        : this(request, resp => resolve(resp.Action == AcpElicitationAction.Accept ? resp.Answers : null))
    {
    }

    public QuestionCardItem(AcpQuestionRequest request, Action<AcpFormElicitationResponse> resolve)
    {
        _resolve = resolve;
        Title = string.IsNullOrWhiteSpace(request.Title) ? "Question" : request.Title;
        foreach (var q in request.Questions)
        {
            Fields.Add(new QuestionFieldViewModel(q));
        }
    }

    public string Title { get; }
    public ObservableCollection<QuestionFieldViewModel> Fields { get; } = [];

    [ObservableProperty] public partial bool IsResolved { get; set; }
    [ObservableProperty] public partial string ResolvedSummary { get; set; } = "";

    [RelayCommand]
    private void Submit()
    {
        if (IsResolved) return;
        var answers = new Dictionary<string, IReadOnlyList<string>>();
        var summaryParts = new List<string>();
        foreach (var field in Fields)
        {
            var vals = field.CollectAnswers();
            if (vals.Count > 0)
            {
                answers[field.Id] = vals;
                summaryParts.Add(string.Join(", ", vals));
            }
        }
        IsResolved = true;
        ResolvedSummary = summaryParts.Count > 0 ? string.Join(" · ", summaryParts) : AppLangResources.Get(AppLangResourceKind.AgentGuiQuestionSubmit);
        _resolve(new AcpFormElicitationResponse(AcpElicitationAction.Accept, answers));
    }

    [RelayCommand]
    private void Decline()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiQuestionDecline);
        _resolve(new AcpFormElicitationResponse(AcpElicitationAction.Decline));
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiQuestionCancel);
        _resolve(new AcpFormElicitationResponse(AcpElicitationAction.Cancel));
    }

    internal void SyncFromRemote(Octopus.Remote.Protocol.AcpQuestionMessage message)
    {
        IsResolved = message.IsResolved;
        ResolvedSummary = message.ResolvedSummary ?? "";
    }
}

/// <summary>Interactive out-of-band URL elicitation card (ACP <c>elicitation/create</c> mode=url).</summary>
public sealed partial class UrlElicitationCardItem : AgentTimelineItem
{
    private readonly Action<AcpElicitationAction> _resolve;
    private readonly Action<string>? _openUrl;

    public UrlElicitationCardItem(
        AcpUrlElicitationRequest request,
        Action<AcpElicitationAction> resolve,
        Action<string>? openUrl = null)
    {
        _resolve = resolve;
        _openUrl = openUrl;
        ElicitationId = request.ElicitationId;
        Title = AppLangResources.Get(AppLangResourceKind.AgentGuiUrlElicitationTitle);
        Message = request.Message;
        Url = request.Url;
    }

    public string ElicitationId { get; }
    public string Title { get; }
    public string Message { get; }
    public string Url { get; }

    [ObservableProperty] public partial bool IsResolved { get; set; }
    [ObservableProperty] public partial string ResolvedSummary { get; set; } = "";

    [RelayCommand]
    private void OpenUrl() => _openUrl?.Invoke(Url);

    [RelayCommand]
    private void Confirm()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiUrlElicitationConfirm);
        _resolve(AcpElicitationAction.Accept);
    }

    [RelayCommand]
    private void Decline()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiUrlElicitationDecline);
        _resolve(AcpElicitationAction.Decline);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiPermissionCancel);
        _resolve(AcpElicitationAction.Cancel);
    }

    public void MarkCompletedFromServer()
    {
        if (IsResolved) return;
        IsResolved = true;
        ResolvedSummary = AppLangResources.Get(AppLangResourceKind.AgentGuiUrlElicitationConfirm);
        _resolve(AcpElicitationAction.Accept);
    }
}

/// <summary>Action button representing one ACP <c>authMethods</c> entry in the Auth Required banner.</summary>
public sealed class AuthMethodActionViewModel(AcpAuthMethod method, Func<AcpAuthMethod, Task> run)
{
    public AcpAuthMethod Method { get; } = method;
    public string Id => Method.Id;
    public string Label => string.IsNullOrWhiteSpace(Method.Name) ? Method.Id : Method.Name;
    public string? Description => Method.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);
    public bool IsTerminalAuth => string.Equals(Method.Type, "terminal", StringComparison.OrdinalIgnoreCase);
    public IAsyncRelayCommand RunCommand { get; } = new AsyncRelayCommand(() => run(method));
}

/// <summary>One ACP saved session row returned by <c>session/list</c>.</summary>
public sealed class AcpSessionListEntryViewModel(
    AcpSessionInfo info,
    bool isCurrent,
    bool canDelete,
    Func<string, Task> onLoad,
    Func<string, Task> onDelete)
{
    public string SessionId { get; } = info.SessionId;
    public string Title { get; } = string.IsNullOrWhiteSpace(info.Title) ? info.SessionId : info.Title!;
    public string? Cwd { get; } = info.Cwd;
    public string UpdatedAtText { get; } = info.UpdatedAt?.ToLocalTime().ToString("g") ?? "";
    public bool HasUpdatedAt => !string.IsNullOrEmpty(UpdatedAtText);
    public bool IsCurrent { get; } = isCurrent;
    public bool CanDelete { get; } = canDelete && !isCurrent;
    public IAsyncRelayCommand LoadCommand { get; } = new AsyncRelayCommand(() => onLoad(info.SessionId));
    public IAsyncRelayCommand DeleteCommand { get; } = new AsyncRelayCommand(() => onDelete(info.SessionId));
}

/// <summary>Bilingual UI strings for AgentGui features exposed via <c>x:Static</c> without modifying XLIFF catalogs.</summary>
public static class AgentGuiLabels
{
    public static string ExpandPlan => PluginText.Get("放大查看", "Expand");
    public static string ExpandPlanTip => PluginText.Get("在大窗口中阅读完整计划文档", "Read full plan document in expanded view");
    public static string CopyPlan => PluginText.Get("复制计划", "Copy plan");
    public static string CopyMarkdown => PluginText.Get("复制 Markdown", "Copy Markdown");
    public static string Close => PluginText.Get("关闭", "Close");
    public static string PlanDocumentTitle => PluginText.Get("计划文档", "Plan Document");
    public static string ImpactedFilesTitle => PluginText.Get("变更文件总览", "Changed Files");
    public static string OpenFile => PluginText.Get("打开文件", "Open file");
    public static string OpenDiff => PluginText.Get("查看差异", "View diff");
    public static string ViewFullOutput => PluginText.Get("查看完整输出", "View full output");
    public static string ViewFullDiff => PluginText.Get("查看完整差异", "View full diff");
    public static string ExportRaw => PluginText.Get("导出原始输出", "Export raw");
    public static string ExportSession => PluginText.Get("导出会话", "Export session");
    public static string ExportSessionTip => PluginText.Get("导出会话记录 (Markdown / JSON / HTML)", "Export session transcript (Markdown / JSON / HTML)");
    public static string ExportMarkdown => PluginText.Get("导出为 Markdown (.md)", "Export as Markdown (.md)");
    public static string ExportJson => PluginText.Get("导出为 JSON (.json)", "Export as JSON (.json)");
    public static string ExportHtml => PluginText.Get("导出为 HTML (.html)", "Export as HTML (.html)");
    public static string ExportOptionRedactSecrets => PluginText.Get("脱敏敏感信息 (Key / Token)", "Redact secrets (keys / tokens)");
    public static string ExportOptionFullToolOutput => PluginText.Get("包含完整工具输出", "Include full tool output");
    public static string ExportOptionIncludeDiffs => PluginText.Get("包含代码差异", "Include diffs");
    public static string AllProviders => PluginText.Get("全部", "All");
    public static string ExpandAllTurns => PluginText.Get("展开全部", "Expand all");
    public static string CollapseOlderTurns => PluginText.Get("收起历史", "Collapse older");
    public static string CollapseTurn => PluginText.Get("收起本轮", "Collapse turn");
    public static string ExpandTurnTip => PluginText.Get("点击展开此历史对话轮次", "Click to expand this historical turn");
    public static string SearchTimelinePlaceholder => PluginText.Get("搜索历史对话…", "Search turns…");
}

/// <summary>
/// Lightweight summary header replacing a collapsed historical turn in <see cref="AgentTimelineView"/>
/// so hundreds of completed turns avoid heavy Markdown/Diff visual trees until explicitly expanded (#98).
/// </summary>
public sealed partial class CollapsedTurnItem : AgentTimelineItem
{
    private readonly Action<CollapsedTurnItem> _onExpand;

    public CollapsedTurnItem(
        int turnIndex,
        IReadOnlyList<AgentTimelineItem> originalItems,
        UserTurnItem? userTurn,
        AssistantTurnItem? assistantTurn,
        Action<CollapsedTurnItem> onExpand)
    {
        TurnIndex = turnIndex;
        OriginalItems = originalItems;
        UserTurn = userTurn;
        AssistantTurn = assistantTurn;
        _onExpand = onExpand;

        TurnNumberLabel = $"#{turnIndex + 1}";
        PromptSnippet = BuildPromptSnippet(userTurn, assistantTurn);
        ToolCallCount = originalItems.OfType<AssistantTurnItem>().Sum(a => a.ToolCallCount);
        ToolCallBadgeText = ToolCallCount > 0
            ? PluginText.Get($"{ToolCallCount} 次工具", ToolCallCount == 1 ? "1 tool" : $"{ToolCallCount} tools")
            : "";

        var lastAssistant = originalItems.OfType<AssistantTurnItem>().LastOrDefault();
        DurationText = lastAssistant?.DurationText ?? "";
        HasError = originalItems.OfType<AssistantTurnItem>().Any(a => a.HasError);
        IsCancelled = lastAssistant is not null && string.Equals(lastAssistant.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
        HasPartialFailure = !HasError && originalItems.OfType<AssistantTurnItem>().Any(a => a.ToolCalls.Any(t => t.IsFailed));
        StatusLabel = lastAssistant?.StatusSummary ?? PluginText.Get("已完成", "Done");
        ExpandCommand = new RelayCommand(() => _onExpand(this));
    }

    public int TurnIndex { get; }
    public int TurnNumber => TurnIndex + 1;
    public string TurnNumberLabel { get; }
    public IReadOnlyList<AgentTimelineItem> OriginalItems { get; }
    public UserTurnItem? UserTurn { get; }
    public AssistantTurnItem? AssistantTurn { get; }
    public string PromptSnippet { get; }
    public int ToolCallCount { get; }
    public bool HasToolCalls => ToolCallCount > 0;
    public string ToolCallBadgeText { get; }
    public string DurationText { get; }
    public bool HasDuration => !string.IsNullOrEmpty(DurationText);
    public string StatusLabel { get; }
    public bool HasError { get; }
    public bool IsCancelled { get; }
    public bool HasPartialFailure { get; }
    public bool IsSuccessStatus => !HasError && !IsCancelled && !HasPartialFailure;
    public IRelayCommand ExpandCommand { get; }

    public override string DiagnosticSummary =>
        $"CollapsedTurn(#{TurnNumber}, tools={ToolCallCount}, status={StatusLabel}, duration={(HasDuration ? DurationText : "-")})";

    private static string BuildPromptSnippet(UserTurnItem? userTurn, AssistantTurnItem? assistantTurn)
    {
        var raw = userTurn?.DisplayText;
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = assistantTurn?.MarkdownText;
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            return PluginText.Get("（历史对话轮次）", "(Historical turn)");
        }
        var single = ToolCallItemViewModel.ToSingleLine(raw) ?? "";
        return single.Length <= 88 ? single : string.Concat(single.AsSpan(0, 87), "…");
    }
}

/// <summary>
/// Slim 1-line header shown above a manually expanded historical turn so it can be collapsed back in one click (#98).
/// </summary>
public sealed class ExpandedTurnBannerItem : AgentTimelineItem
{
    public ExpandedTurnBannerItem(int turnIndex, string snippet, Action onCollapse)
    {
        TurnIndex = turnIndex;
        TurnNumberLabel = $"#{turnIndex + 1}";
        Snippet = snippet;
        CollapseCommand = new RelayCommand(onCollapse);
    }

    public int TurnIndex { get; }
    public string TurnNumberLabel { get; }
    public string Snippet { get; }
    public IRelayCommand CollapseCommand { get; }

    public override string DiagnosticSummary => $"ExpandedTurnBanner(#{TurnIndex + 1})";
}

/// <summary>Payload raised when the user clicks Expand on any plan card or plan step inside the timeline.</summary>
public sealed record PlanPreviewRequest(string Title, string Markdown);

/// <summary>Modal reader state for viewing a Plan mode generated Markdown document in full height (#38).</summary>
public sealed partial class PlanPreviewViewModel : ObservableObject
{
    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Title { get; private set; } = "";
    [ObservableProperty] public partial string Markdown { get; private set; } = "";
    [ObservableProperty] public partial string MetaText { get; private set; } = "";

    public bool HasMeta => !string.IsNullOrWhiteSpace(MetaText);
    public bool HasMarkdown => !string.IsNullOrWhiteSpace(Markdown);

    public void Open(string? title, string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return;
        var cleanMarkdown = markdown.Trim();
        var lineCount = 1;
        for (var i = 0; i < cleanMarkdown.Length; i++)
        {
            if (cleanMarkdown[i] == '\n') lineCount++;
        }
        Title = string.IsNullOrWhiteSpace(title) ? AgentGuiLabels.PlanDocumentTitle : title.Trim();
        Markdown = cleanMarkdown;
        MetaText = PluginText.Get($"{lineCount} 行 · {cleanMarkdown.Length:N0} 字", $"{lineCount} lines · {cleanMarkdown.Length:N0} chars");
        OnPropertyChanged(nameof(HasMeta));
        OnPropertyChanged(nameof(HasMarkdown));
        IsOpen = true;
    }

    [RelayCommand]
    public void Close()
    {
        if (!IsOpen && string.IsNullOrEmpty(Markdown)) return;
        IsOpen = false;
        Title = "";
        Markdown = "";
        MetaText = "";
        OnPropertyChanged(nameof(HasMeta));
        OnPropertyChanged(nameof(HasMarkdown));
    }
}

/// <summary>One deduplicated file created, modified, or deleted during a session or its delegated team (#51).</summary>
public sealed partial class ImpactedFileItemViewModel : ObservableObject
{
    private readonly Action<string>? _openFile;
    private readonly Action<string>? _openDiff;

    public ImpactedFileItemViewModel(
        string normalizedKey,
        string fullPath,
        string relativePath,
        string status,
        int addedLines,
        int removedLines,
        string agentLabel,
        string? agentId,
        int touchCount,
        Action<string>? openFile,
        Action<string>? openDiff)
    {
        NormalizedKey = normalizedKey;
        FullPath = fullPath;
        RelativePath = relativePath;
        var slash = relativePath.LastIndexOf('/');
        FileName = slash >= 0 && slash + 1 < relativePath.Length ? relativePath[(slash + 1)..] : relativePath;
        DirectoryPath = slash > 0 ? relativePath[..slash] : "";
        Status = status;
        AddedLines = addedLines;
        RemovedLines = removedLines;
        AgentLabel = agentLabel;
        AgentId = agentId;
        TouchCount = touchCount;
        _openFile = openFile;
        _openDiff = openDiff;
    }

    public string NormalizedKey { get; }
    public string FullPath { get; }
    public string RelativePath { get; }
    public string FileName { get; }
    public string DirectoryPath { get; }
    public bool HasDirectoryPath => !string.IsNullOrEmpty(DirectoryPath);

    [ObservableProperty] public partial string Status { get; set; } = "M";
    [ObservableProperty] public partial int AddedLines { get; set; }
    [ObservableProperty] public partial int RemovedLines { get; set; }
    [ObservableProperty] public partial string AgentLabel { get; set; } = "";
    [ObservableProperty] public partial string? AgentId { get; set; }
    [ObservableProperty] public partial int TouchCount { get; set; } = 1;

    public bool IsCreated => Status == "A";
    public bool IsModified => Status == "M";
    public bool IsDeleted => Status == "D";
    public string StatusTooltip => Status switch
    {
        "A" => PluginText.Get("新建文件", "Created"),
        "D" => PluginText.Get("已删除", "Deleted"),
        _ => PluginText.Get("已修改", "Modified"),
    };
    public bool HasAdded => AddedLines > 0;
    public bool HasRemoved => RemovedLines > 0;
    public string AddedText => $"+{AddedLines}";
    public string RemovedText => $"-{RemovedLines}";
    public bool HasAgentLabel => !string.IsNullOrWhiteSpace(AgentLabel);
    public bool CanOpenFile => _openFile is not null && !IsDeleted && !string.IsNullOrWhiteSpace(FullPath);
    public bool CanOpenDiff => _openDiff is not null && !string.IsNullOrWhiteSpace(FullPath);

    public void UpdateInPlace(string status, int addedLines, int removedLines, string agentLabel, string? agentId, int touchCount)
    {
        if (!string.Equals(Status, status, StringComparison.Ordinal))
        {
            Status = status;
            OnPropertyChanged(nameof(IsCreated));
            OnPropertyChanged(nameof(IsModified));
            OnPropertyChanged(nameof(IsDeleted));
            OnPropertyChanged(nameof(StatusTooltip));
            OnPropertyChanged(nameof(CanOpenFile));
        }
        if (AddedLines != addedLines)
        {
            var had = AddedLines > 0;
            AddedLines = addedLines;
            if (had != (addedLines > 0)) OnPropertyChanged(nameof(HasAdded));
            OnPropertyChanged(nameof(AddedText));
        }
        if (RemovedLines != removedLines)
        {
            var had = RemovedLines > 0;
            RemovedLines = removedLines;
            if (had != (removedLines > 0)) OnPropertyChanged(nameof(HasRemoved));
            OnPropertyChanged(nameof(RemovedText));
        }
        if (!string.Equals(AgentLabel, agentLabel, StringComparison.Ordinal))
        {
            var had = HasAgentLabel;
            AgentLabel = agentLabel;
            if (had != HasAgentLabel) OnPropertyChanged(nameof(HasAgentLabel));
        }
        if (!string.Equals(AgentId, agentId, StringComparison.Ordinal))
        {
            AgentId = agentId;
        }
        if (TouchCount != touchCount)
        {
            TouchCount = touchCount;
        }
    }

    [RelayCommand]
    private void OpenFile()
    {
        if (CanOpenFile) _openFile!(FullPath);
    }

    [RelayCommand]
    private void OpenDiff()
    {
        if (CanOpenDiff) _openDiff!(FullPath);
    }

    [RelayCommand]
    private void OpenPrimary()
    {
        if (CanOpenDiff) _openDiff!(FullPath);
        else if (CanOpenFile) _openFile!(FullPath);
    }
}
