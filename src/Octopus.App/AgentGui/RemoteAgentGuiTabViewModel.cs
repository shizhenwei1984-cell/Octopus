using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>
/// Desktop GUI conversation tab mirrored from an ACP agent session running on a paired remote host or Octopus Cloud.
/// The agent process, dialect, and permissions stay on the host; this view model attaches over <see cref="RemoteHostClient"/>
/// (<c>acp/*</c>), projects snapshots &amp; sequence-ordered deltas directly into <see cref="AgentTimelineItem"/> instances
/// rendered 1:1 by <see cref="AgentTimelineView"/>, and forwards prompts, approvals, option changes, and uploads back.
/// </summary>
public sealed partial class RemoteAgentGuiTabViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(25);

    private readonly Project _project;
    private readonly ProjectItem _item;
    private readonly RemoteClientRuntime _runtime;
    private readonly IItemOpener? _opener;
    private readonly IPickerService? _pickers;
    private readonly string _hostId;
    private readonly bool _isCloudHost;

    // Sequence-ordered state matching HostConversations' protocol (AcpMessages.cs).
    private readonly List<AcpUpdateMessage> _earlyUpdates = [];
    private readonly Dictionary<string, AgentTimelineItem> _entriesById = new(StringComparer.Ordinal);
    private readonly List<string> _entryOrder = [];
    private readonly ConcurrentQueue<(RemoteHostClient Client, AcpUpdateMessage Update)> _pendingUpdates = new();
    private int _drainScheduled;
    private long _sequence;
    private bool _hasSnapshot;
    private bool _hasExplicitTasks;

    private RemoteHostClient? _client;
    private Action<AcpUpdateMessage>? _acpListener;
    private bool _started;
    private bool _attaching;
    private bool _attachAgain;
    private bool _disposed;

    // Mention editing & prompt history (mirrors AgentGuiTabViewModel).
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private readonly List<string> _promptHistory = [];
    private int _historyCursor = -1;
    private string _historyDraft = "";
    private bool _applyingHistory;
    private CancellationTokenSource? _mentionCts;

    // Pending uploaded attachments (remote host paths + display labels).
    private readonly List<(string RemotePath, AttachmentChipViewModel Chip)> _pendingAttachments = [];

    public RemoteAgentGuiTabViewModel(
        Project project,
        ProjectItem item,
        RemoteClientRuntime runtime,
        IItemOpener? opener = null,
        IPickerService? pickers = null,
        bool isCloudHost = false,
        string? hostId = null)
    {
        _project = project;
        _item = item;
        _runtime = runtime;
        _opener = opener;
        _pickers = pickers;
        // The host the conversation runs on: the project's, or (a workspace of a local project on another computer,
        // design/27) the workspace's.
        _hostId = hostId ?? project.RemoteHost ?? "";
        _isCloudHost = isCloudHost;

        AgentId = item.AgentId ?? "";
        AgentName = string.IsNullOrWhiteSpace(item.Title) ? (item.AgentId ?? "Agent") : item.Title;
        HostName = runtime.HostName(_hostId);
        WorkingDirectory = item.WorkingDirectory ?? project.Path;
        WorkingDirectoryName = ExtractFolderName(WorkingDirectory);

        ScriptPreview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ScriptPreviewViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActiveScriptPreview));
            }
        };
        PlanPreview.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlanPreviewViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ActivePlanPreview));
            }
        };

        _runtime.StateChanged += OnHostStateChanged;
    }

    public Project Project => _project;
    public ProjectItem Item => _item;
    public string AgentId { get; }
    public string HostName { get; }
    public bool IsCloudHost => _isCloudHost;
    public LucideIconKind HostIcon => _isCloudHost ? LucideIconKind.Cloud : LucideIconKind.Monitor;
    public string WorkingDirectory { get; }
    public string WorkingDirectoryName { get; }

    public AgentTimelineCollection Timeline { get; } = [];
    public ObservableCollection<WorkflowTaskViewModel> WorkflowTasks { get; } = [];
    public ObservableCollection<AttachmentChipViewModel> Attachments { get; } = [];
    /// <summary>Quoted text staged above the composer; goes out as quote blocks ahead of the typed prompt.</summary>
    public ObservableCollection<ComposerQuoteViewModel> Quotes { get; } = [];
    public bool HasQuotes => Quotes.Count > 0;
    public ObservableCollection<FileMentionSuggestion> MentionSuggestions { get; } = [];

    // Composer choices mirrored from the host.
    public ObservableCollection<ComposerChoiceItem> ModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> FilteredModelChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> ModeChoices { get; } = [];
    public ObservableCollection<ComposerChoiceItem> EffortChoices { get; } = [];

    public ScriptPreviewViewModel ScriptPreview { get; } = new();
    public ScriptPreviewViewModel? ActiveScriptPreview => ScriptPreview.IsOpen ? ScriptPreview : null;
    public PlanPreviewViewModel PlanPreview { get; } = new();
    public PlanPreviewViewModel? ActivePlanPreview => PlanPreview.IsOpen ? PlanPreview : null;

    [ObservableProperty] public partial string AgentName { get; private set; } = "";
    [ObservableProperty] public partial AgentGuiState State { get; private set; } = AgentGuiState.Connecting;
    [ObservableProperty] public partial string? StatusDetail { get; private set; }
    [ObservableProperty] public partial string? ErrorBanner { get; private set; }
    [ObservableProperty] public partial bool HasEarlier { get; private set; }
    [ObservableProperty] public partial int QueuedCount { get; private set; }
    [ObservableProperty] public partial bool IsUploading { get; private set; }

    [ObservableProperty] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial int ComposerCaretIndex { get; set; }
    [ObservableProperty] public partial IReadOnlyList<MentionToken> MentionTokens { get; private set; } = [];
    [ObservableProperty] public partial bool IsMentionPopupOpen { get; set; }
    [ObservableProperty] public partial bool IsPinnedToBottom { get; set; } = true;
    [ObservableProperty] public partial bool IsTasksExpanded { get; set; }

    [ObservableProperty] public partial bool IsModelPickerOpen { get; set; }
    [ObservableProperty] public partial bool IsModePickerOpen { get; set; }
    [ObservableProperty] public partial bool IsEffortPickerOpen { get; set; }
    [ObservableProperty] public partial string ModelSearchQuery { get; set; } = "";
    [ObservableProperty] public partial string? SelectedModelId { get; private set; }
    [ObservableProperty] public partial string? SelectedModeId { get; private set; }
    [ObservableProperty] public partial string? SelectedEffortId { get; private set; }

    public bool IsBusy => State is AgentGuiState.Connecting or AgentGuiState.Working;
    public bool IsTurnActive => State is AgentGuiState.Working or AgentGuiState.Waiting;
    public bool IsEmptyTimeline => Timeline.Count == 0 && State != AgentGuiState.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorBanner);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasQueued => QueuedCount > 0;
    public string QueuedBadgeText => AppLangResources.Format(AppLangResourceKind.AgentGuiQueuedBadge, QueuedCount);
    public bool ShowJumpToBottom => !IsPinnedToBottom && Timeline.Count > 0;

    public bool HasWorkflowTasks => WorkflowTasks.Count > 0;
    public string WorkflowProgressRatioText
    {
        get
        {
            if (WorkflowTasks.Count == 0) return "";
            var done = WorkflowTasks.Count(t => t.IsCompleted);
            return $"{done}/{WorkflowTasks.Count}";
        }
    }
    public double WorkflowProgressPercent => WorkflowTasks.Count == 0
        ? 0
        : 100.0 * WorkflowTasks.Count(t => t.IsCompleted) / WorkflowTasks.Count;
    public bool IsAllWorkflowTasksCompleted => WorkflowTasks.Count > 0 && WorkflowTasks.All(t => t.IsCompleted);
    public string ActiveWorkflowTaskTitle =>
        WorkflowTasks.FirstOrDefault(t => t.IsInProgress)?.Title
        ?? WorkflowTasks.FirstOrDefault(t => t.IsPending)?.Title
        ?? AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle);

    public bool SupportsUpload => _client?.SupportsUpload == true;
    public bool SupportsMentions => _client?.SupportsAcpGui == true && RemoteHello.Shared(_client.OwnHello, _client.HostHello).Contains(RemoteMethods.CapabilityAcpMentions);

    private IReadOnlyList<string> _effortStepLabels = [];

    public bool ShowModelSelector => ModelChoices.Count > 0;
    public bool ShowModelSearch => ModelChoices.Count > 8;
    public bool ShowNoModelMatches => ShowModelSearch && FilteredModelChoices.Count == 0;
    public bool ShowModeSelector => ModeChoices.Count > 0;
    public bool ShowEffortSelector => EffortChoices.Count > 0;
    public bool ShowSplitEffortInCapsule => ShowModelSelector && ShowEffortSelector;
    public bool ShowStandaloneEffortSelector => !ShowModelSelector && ShowEffortSelector;

    public IReadOnlyList<string> EffortStepLabels => _effortStepLabels;

    public int SelectedEffortIndex
    {
        get
        {
            if (EffortChoices.Count == 0) return 0;
            for (var i = 0; i < EffortChoices.Count; i++)
            {
                if (string.Equals(EffortChoices[i].Id, SelectedEffortId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
            return 0;
        }
        set
        {
            if (EffortChoices.Count == 0) return;
            var clamped = Math.Clamp(value, 0, EffortChoices.Count - 1);
            var nextId = EffortChoices[clamped].Id;
            if (!string.Equals(SelectedEffortId, nextId, StringComparison.Ordinal))
            {
                SelectRemoteOption(AcpOptionKinds.Effort, nextId);
            }
        }
    }

    public int EffortBarLevel => AgentComposerCapabilities.ComputeEffortBarLevel(SelectedEffortIndex, EffortChoices.Count);
    public bool IsEffortBar1On => EffortBarLevel >= 1;
    public bool IsEffortBar2On => EffortBarLevel >= 2;
    public bool IsEffortBar3On => EffortBarLevel >= 3;
    public bool IsEffortBar4On => EffortBarLevel >= 4;
    public string EffortSliderHint => Plugins.PluginText.Get("· 拖拽或左右键", "· Drag or ←/→");
    public string EffortCycleTip => ShowEffortSelector
        ? Plugins.PluginText.Get($"推理深度：{SelectedEffortLabel}（点击快速切换）", $"Reasoning Effort: {SelectedEffortLabel} (click to cycle)")
        : AppLangResources.Get(AppLangResourceKind.AgentGuiEffortLabel);

    [RelayCommand]
    private void CycleEffort()
    {
        if (EffortChoices.Count <= 1) return;
        SelectedEffortIndex = (SelectedEffortIndex + 1) % EffortChoices.Count;
    }

    public string SelectedModelLabel =>
        ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId)?.Label
        ?? (!string.IsNullOrWhiteSpace(SelectedModelId) ? SelectedModelId! : AppLangResources.Get(AppLangResourceKind.AgentGuiModelLabel));

    public string? SelectedModelIconKey =>
        ModelChoices.FirstOrDefault(c => c.Id == SelectedModelId)?.ModelIconKey
        ?? ModelIcons.KeyFor(SelectedModelId, fallbackAgentId: AgentId);

    public string SelectedModeLabel =>
        ModeChoices.FirstOrDefault(c => c.Id == SelectedModeId)?.Label
        ?? (!string.IsNullOrWhiteSpace(SelectedModeId) ? SelectedModeId! : AppLangResources.Get(AppLangResourceKind.AgentGuiModeLabel));

    public string SelectedEffortLabel =>
        EffortChoices.FirstOrDefault(c => c.Id == SelectedEffortId)?.Label
        ?? (!string.IsNullOrWhiteSpace(SelectedEffortId) ? SelectedEffortId! : AppLangResources.Get(AppLangResourceKind.AgentGuiEffortLabel));

    public string StatusText => !string.IsNullOrWhiteSpace(StatusDetail)
        ? StatusDetail!
        : State switch
        {
            AgentGuiState.Connecting => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting),
            AgentGuiState.Ready => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady),
            AgentGuiState.Working => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking),
            AgentGuiState.Waiting => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting),
            AgentGuiState.Error => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError),
            _ => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected),
        };

    public string ComposerPlaceholder => AppLangResources.Format(AppLangResourceKind.AgentGuiComposerPlaceholder, AgentName);

    public bool HasDraftContent => !string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0 || Quotes.Count > 0;
    public bool CanSend => !_disposed && !IsUploading && State is AgentGuiState.Ready or AgentGuiState.Working or AgentGuiState.Waiting && HasDraftContent;
    public bool ShowComposerLoading => IsTurnActive && !HasDraftContent;
    public bool CanStopFromComposerButton => ShowComposerLoading;
    public string SendButtonTooltip => ShowComposerLoading
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStop)
        : IsTurnActive
            ? AppLangResources.Get(AppLangResourceKind.AgentGuiQueuePromptTip)
            : AppLangResources.Get(AppLangResourceKind.AgentGuiSend);

    public event EventHandler<bool>? ScrollToBottomRequested;
    public event EventHandler? FocusComposerRequested;

    partial void OnStateChanged(AgentGuiState value)
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsTurnActive));
        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(StatusText));
        NotifyComposerActionChanged();
    }

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusText));

    partial void OnErrorBannerChanged(string? value)
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(IsEmptyTimeline));
    }

    partial void OnQueuedCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(QueuedBadgeText));
    }

    partial void OnIsPinnedToBottomChanged(bool value) => OnPropertyChanged(nameof(ShowJumpToBottom));

    partial void OnIsUploadingChanged(bool value) => NotifyComposerActionChanged();

    partial void OnModelSearchQueryChanged(string value) => ApplyModelFilter();

    partial void OnInputTextChanged(string oldValue, string newValue)
    {
        if (!_applyingHistory && _mentionSpans.Count > 0)
        {
            if (MentionText.RepairEdit(oldValue, _mentionSpans, newValue) is { } repaired)
            {
                _applyingHistory = true;
                InputText = repaired.Text;
                ComposerCaretIndex = repaired.Caret;
                _applyingHistory = false;
                RefreshMentions(repaired.Text);
                NotifyComposerActionChanged();
                return;
            }
        }
        RefreshMentions(newValue);
        NotifyComposerActionChanged();
        UpdateMentionPopup();
    }

    partial void OnComposerCaretIndexChanged(int oldValue, int newValue)
    {
        if (_mentionSpans.Count > 0)
        {
            var snapped = MentionText.SnapCaret(newValue, oldValue, _mentionSpans);
            if (snapped != newValue)
            {
                ComposerCaretIndex = snapped;
                return;
            }
        }
        if (IsMentionPopupOpen) UpdateMentionPopup();
    }

    /// <summary>Begins connecting to the remote host and attaching to this GUI conversation (idempotent).</summary>
    public void EnsureStarted()
    {
        if (_disposed || _started) return;
        _started = true;
        _ = AttachOrConnectAsync();
    }

    [RelayCommand]
    public Task ReloadAsync() => AttachOrConnectAsync(forceReset: true);

    /// <summary>Quote reply: stages the selected text as a card above the composer and focuses it for the follow-up.</summary>
    [RelayCommand]
    public void QuoteSelection(string? selection)
    {
        var text = selection?.Replace("\r\n", "\n").Trim('\r', '\n');
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!Quotes.Any(q => q.Text == text))
        {
            Quotes.Add(new ComposerQuoteViewModel(text, RemoveQuote));
            OnPropertyChanged(nameof(HasQuotes));
            NotifyComposerActionChanged();
        }
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveQuote(ComposerQuoteViewModel quote)
    {
        if (!Quotes.Remove(quote)) return;
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionChanged();
    }

    [RelayCommand]
    private void ToggleTasksExpanded() => IsTasksExpanded = !IsTasksExpanded;

    [RelayCommand]
    private void JumpToBottom()
    {
        IsPinnedToBottom = true;
        ScrollToBottomRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private Task ComposerActionAsync()
    {
        if (ShowComposerLoading) return CancelTurnAsync();
        if (CanSend) return SendPromptAsync();
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task SendPromptAsync() => SendPromptCoreAsync(immediate: false);

    public Task SendPromptNowAsync() => SendPromptCoreAsync(immediate: true);

    private async Task SendPromptCoreAsync(bool immediate)
    {
        if (!CanSend) return;
        var text = InputText.Trim();
        var mentions = MentionText.DistinctInOrder(_mentionSpans).Where(static m => m.Kind != MentionText.ImageKind).ToList();
        var remoteAttachments = _pendingAttachments.Select(a => a.RemotePath).ToList();
        if (text.Length == 0 && remoteAttachments.Count == 0 && Quotes.Count == 0) return;
        var prompt = QuoteText.Compose(Quotes.Select(static q => q.Text), text);

        var client = await EnsureClientAsync();
        if (client is null)
        {
            ErrorBanner = _runtime.ErrorOf(_hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
            return;
        }

        // Remember history before clearing draft.
        if (text.Length > 0 && (_promptHistory.Count == 0 || !string.Equals(_promptHistory[^1], text, StringComparison.Ordinal)))
        {
            _promptHistory.Add(text);
        }
        _historyCursor = -1;
        _historyDraft = "";

        var mentionMessages = SupportsMentions && mentions.Count > 0
            ? mentions.Select(m => new AcpMentionMessage
            {
                Kind = m.Kind,
                TargetId = m.TargetId,
                Text = m.Text,
                AgentId = m.AgentId,
            }).ToList()
            : null;

        // Clear draft optimistically.
        _applyingHistory = true;
        InputText = "";
        _draftMentions.Clear();
        _mentionSpans = [];
        MentionTokens = [];
        IsMentionPopupOpen = false;
        _applyingHistory = false;
        _pendingAttachments.Clear();
        Attachments.Clear();
        Quotes.Clear();
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionChanged();

        try
        {
            await client.SendPromptAsync(_item.Id, prompt, remoteAttachments.Count > 0 ? remoteAttachments : null, mentionMessages, immediate).ConfigureAwait(false);
            Ui(() =>
            {
                IsPinnedToBottom = true;
                ScrollToBottomRequested?.Invoke(this, true);
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    [RelayCommand]
    public async Task CancelTurnAsync()
    {
        if (_client is not { } client) return;
        try
        {
            await client.CancelTurnAsync(_item.Id).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (_pickers is null || !SupportsUpload) return;
        var path = await _pickers.PickImageAsync();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await AttachFilePathsAsync([path]);
        }
    }

    public async Task AttachFilePathsAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0 || !SupportsUpload) return;
        var client = await EnsureClientAsync();
        if (client is null) return;

        IsUploading = true;
        try
        {
            foreach (var localPath in paths)
            {
                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) continue;
                var info = new FileInfo(localPath);
                if (info.Length > RemoteMethods.UploadMaxBytes) continue;
                var bytes = await File.ReadAllBytesAsync(localPath).ConfigureAwait(false);
                var fileName = Path.GetFileName(localPath);
                var remotePath = await client.UploadAsync(_item.Id, fileName, bytes).ConfigureAwait(false);
                Ui(() => AddPendingAttachment(remotePath, fileName, imageBytes: bytes));
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException or UnauthorizedAccessException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
        finally
        {
            Ui(() => IsUploading = false);
        }
    }

    public async Task AttachImageBytesAsync(byte[] pngBytes, string fileName)
    {
        if (pngBytes.Length == 0 || !SupportsUpload) return;
        var client = await EnsureClientAsync();
        if (client is null) return;

        IsUploading = true;
        try
        {
            var remotePath = await client.UploadAsync(_item.Id, fileName, pngBytes).ConfigureAwait(false);
            Ui(() => AddPastedImage(remotePath, pngBytes));
        }
        catch (Exception e) when (e is IOException or RemoteException or InvalidDataException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
        finally
        {
            Ui(() => IsUploading = false);
        }
    }

    /// <summary>
    /// A pasted image is named "图1", "图2"… and that name goes into the prompt at the caret as an inline <c>#图1</c> token,
    /// so the sentence can say which picture it means.
    /// </summary>
    private void AddPastedImage(string remotePath, byte[] imageBytes)
    {
        var label = AppLangResources.Format(AppLangResourceKind.AgentGuiPastedImageLabel, MentionText.NextImageNumber(_draftMentions));
        AddPendingAttachment(remotePath, label, "image", imageBytes);
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        var text = InputText;
        var caret = Math.Clamp(ComposerCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        // Make the token known before the text changes, so the edit is not mistaken for a half-deleted token.
        RefreshMentions(text);
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
    }

    private void RemoveImageToken(AcpPromptAttachment attachment)
    {
        if (attachment.Kind != "image") return;
        var token = _draftMentions.FirstOrDefault(t => t.Kind == MentionText.ImageKind && t.TargetId == attachment.DisplayName);
        if (token is null) return;

        MentionSpan? found = null;
        foreach (var candidate in _mentionSpans)
        {
            if (candidate.Token == token) { found = candidate; break; }
        }
        _draftMentions.Remove(token);
        RefreshMentions(InputText);
        if (found is not { } span) return;
        var text = InputText;
        var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
        InputText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
        ComposerCaretIndex = span.Start;
    }

    private void AddPendingAttachment(string remotePath, string displayName, string? kindOverride = null, byte[]? imageBytes = null)
    {
        var ext = Path.GetExtension(displayName).ToLowerInvariant();
        var kind = kindOverride ?? (ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".webp" or ".bmp" ? "image" : "file");
        var attachment = new AcpPromptAttachment
        {
            Kind = kind,
            Path = remotePath,
            DisplayName = displayName,
        };
        void OnRemoved(AttachmentChipViewModel removed)
        {
            var idx = _pendingAttachments.FindIndex(p => ReferenceEquals(p.Chip, removed));
            if (idx >= 0) _pendingAttachments.RemoveAt(idx);
            Attachments.Remove(removed);
            RemoveImageToken(removed.Attachment);
            OnPropertyChanged(nameof(HasAttachments));
            NotifyComposerActionChanged();
        }
        // The remote path means nothing on this machine, so a picture's thumbnail comes from the bytes that were just uploaded.
        var chip = kind == "image" && imageBytes is { Length: > 0 }
            ? AttachmentChipViewModel.RemovableImage(attachment, imageBytes, OnRemoved)
            : AttachmentChipViewModel.Removable(attachment, OnRemoved);
        _pendingAttachments.Add((remotePath, chip));
        Attachments.Add(chip);
        OnPropertyChanged(nameof(HasAttachments));
        NotifyComposerActionChanged();
    }

    // ---- Mention popup navigation ----

    public bool MovePickerSelection(int delta)
    {
        if (!IsMentionPopupOpen || MentionSuggestions.Count == 0) return false;
        var current = -1;
        for (var i = 0; i < MentionSuggestions.Count; i++)
        {
            if (MentionSuggestions[i].IsSelected) { current = i; break; }
        }
        var next = current < 0 ? 0 : (current + delta + MentionSuggestions.Count) % MentionSuggestions.Count;
        for (var i = 0; i < MentionSuggestions.Count; i++) MentionSuggestions[i].IsSelected = i == next;
        return true;
    }

    public bool CommitSelectedPickerItem()
    {
        if (!IsMentionPopupOpen || MentionSuggestions.Count == 0) return false;
        var chosen = MentionSuggestions.FirstOrDefault(s => s.IsSelected) ?? MentionSuggestions[0];
        InsertMention(chosen);
        return true;
    }

    [RelayCommand]
    private void InsertMention(FileMentionSuggestion? suggestion)
    {
        if (suggestion is null) return;
        var query = MentionText.FindQuery(InputText, ComposerCaretIndex, _mentionSpans);
        var start = query?.Start ?? ComposerCaretIndex;
        var end = query?.End ?? ComposerCaretIndex;

        var label = MentionText.BuildLabel(suggestion.RelativePath, suggestion.Subtitle, suggestion.Kind, suggestion.TargetId, _draftMentions);
        var token = new MentionToken(suggestion.Kind, suggestion.TargetId, label, suggestion.AgentId);
        if (!_draftMentions.Any(t => t.Kind == token.Kind && string.Equals(t.TargetId, token.TargetId, StringComparison.Ordinal)))
        {
            _draftMentions.Add(token);
        }
        var repaired = MentionText.InsertToken(InputText, start, end, label);
        _applyingHistory = true;
        InputText = repaired.Text;
        ComposerCaretIndex = repaired.Caret;
        _applyingHistory = false;
        RefreshMentions(repaired.Text);
        IsMentionPopupOpen = false;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateMentionPopup()
    {
        if (!SupportsMentions || _client is null)
        {
            IsMentionPopupOpen = false;
            return;
        }
        var query = MentionText.FindQuery(InputText, ComposerCaretIndex, _mentionSpans);
        if (query is null)
        {
            _mentionCts?.Cancel();
            IsMentionPopupOpen = false;
            return;
        }
        _mentionCts?.Cancel();
        var cts = _mentionCts = new CancellationTokenSource();
        var q = query.Value.Query;
        var client = _client;
        _ = FetchMentionsAsync(client, q, cts.Token);
    }

    private async Task FetchMentionsAsync(RemoteHostClient client, string query, CancellationToken ct)
    {
        try
        {
            var result = await client.ListMentionTargetsAsync(_item.Id, query, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            Ui(() =>
            {
                if (ct.IsCancellationRequested || _disposed) return;
                MentionSuggestions.Clear();
                for (var i = 0; i < result.Targets.Count; i++)
                {
                    var t = result.Targets[i];
                    var display = string.IsNullOrWhiteSpace(t.Detail) ? t.Name : $"{t.Name} ({t.Detail})";
                    var item = new FileMentionSuggestion(t.Kind, t.TargetId, display, t.AgentId, t.Subtitle)
                    {
                        IsSelected = i == 0,
                    };
                    MentionSuggestions.Add(item);
                }
                IsMentionPopupOpen = MentionSuggestions.Count > 0;
            });
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) Ui(() => IsMentionPopupOpen = false);
        }
    }

    private void RefreshMentions(string text)
    {
        _mentionSpans = MentionText.Scan(text, _draftMentions);
        var active = MentionText.DistinctInOrder(_mentionSpans);
        MentionTokens = active;
    }

    public bool NavigateHistoryUp()
    {
        if (_promptHistory.Count == 0 || InputText.Contains('\n')) return false;
        if (_historyCursor < 0)
        {
            _historyDraft = InputText;
            _historyCursor = _promptHistory.Count - 1;
        }
        else if (_historyCursor > 0)
        {
            _historyCursor--;
        }
        else
        {
            return false;
        }
        _applyingHistory = true;
        InputText = _promptHistory[_historyCursor];
        ComposerCaretIndex = InputText.Length;
        _applyingHistory = false;
        return true;
    }

    public bool NavigateHistoryDown()
    {
        if (_historyCursor < 0 || InputText.Contains('\n')) return false;
        _applyingHistory = true;
        if (_historyCursor < _promptHistory.Count - 1)
        {
            _historyCursor++;
            InputText = _promptHistory[_historyCursor];
        }
        else
        {
            _historyCursor = -1;
            InputText = _historyDraft;
        }
        ComposerCaretIndex = InputText.Length;
        _applyingHistory = false;
        return true;
    }

    // ---- File & modal previews ----

    public void OpenRemoteFile(string path)
    {
        if (_opener is null || string.IsNullOrWhiteSpace(path)) return;
        _ = _opener.OpenRemoteFileAsync(path);
    }

    public void OpenPlanPreview(string title, string markdown)
    {
        var rewritten = _hostId.Length > 0
            ? Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(markdown, _hostId, WorkingDirectory)
            : markdown;
        PlanPreview.Open(title, rewritten);
    }

    private void OpenToolScript(ToolCallItemViewModel tool)
    {
        if (string.IsNullOrWhiteSpace(tool.CommandText)) return;
        ScriptPreview.Open(tool.DisplayTitle, tool.ScriptLanguage, tool.CommandText!);
    }

    private void ReusePrompt(string promptText)
    {
        if (string.IsNullOrWhiteSpace(promptText)) return;
        InputText = promptText;
        ComposerCaretIndex = InputText.Length;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    // ---- Connection, attach, and live ACP delta streaming ----

    private async Task<RemoteHostClient?> EnsureClientAsync()
    {
        if (_runtime.ClientOf(_hostId) is { } live) return live;
        try
        {
            return _runtime.Hosts.Find(_hostId) is not null
                ? await _runtime.ConnectAsync(_hostId).ConfigureAwait(false)
                : await _runtime.ConnectCloudAsync(_hostId).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or Octopus.Remote.Security.HandshakeException or ObjectDisposedException)
        {
            return null;
        }
    }

    private async Task AttachOrConnectAsync(bool forceReset = false)
    {
        if (_disposed) return;
        Ui(() =>
        {
            if (_disposed) return;
            if (_attaching)
            {
                _attachAgain = true;
                return;
            }
            _attaching = true;
            if (forceReset || !_hasSnapshot)
            {
                ResetTimelineSync();
                State = AgentGuiState.Connecting;
                StatusDetail = null;
                ErrorBanner = null;
            }
        });

        try
        {
            var client = await EnsureClientAsync().ConfigureAwait(false);
            if (_disposed) return;
            if (client is null)
            {
                Ui(() =>
                {
                    if (_disposed) return;
                    State = AgentGuiState.Error;
                    ErrorBanner = _runtime.ErrorOf(_hostId) ?? AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected);
                });
                return;
            }
            if (!client.SupportsAcpGui)
            {
                Ui(() =>
                {
                    if (_disposed) return;
                    State = AgentGuiState.Error;
                    ErrorBanner = "The remote host does not support GUI conversations. Update Octopus on the remote host.";
                });
                return;
            }

            await UiAsync(() => AttachListener(client)).ConfigureAwait(false);

            using var cts = new CancellationTokenSource(CallTimeout);
            var snapshot = await client.AttachConversationAsync(_item.Id, cts.Token).ConfigureAwait(false);
            if (_disposed) return;

            var needReattach = false;
            await UiAsync(() =>
            {
                if (_disposed || !ReferenceEquals(_client, client)) return;
                needReattach = !ApplySnapshot(snapshot);
            }).ConfigureAwait(false);

            if (needReattach)
            {
                _attachAgain = true;
            }
        }
        catch (Exception e) when (e is IOException or RemoteException or OperationCanceledException or ObjectDisposedException)
        {
            Ui(() =>
            {
                if (_disposed) return;
                State = AgentGuiState.Error;
                ErrorBanner = e is OperationCanceledException
                    ? "The remote conversation did not answer in time."
                    : e.Message;
            });
        }
        finally
        {
            Ui(() =>
            {
                _attaching = false;
                if (_attachAgain && !_disposed)
                {
                    _attachAgain = false;
                    _ = AttachOrConnectAsync(forceReset: true);
                }
            });
        }
    }

    private void AttachListener(RemoteHostClient client)
    {
        if (ReferenceEquals(_client, client)) return;
        DetachListener();
        _client = client;
        Action<AcpUpdateMessage> listener = update =>
        {
            if (_disposed || !string.Equals(update.ItemId, _item.Id, StringComparison.Ordinal)) return;
            _pendingUpdates.Enqueue((client, update));
            if (Interlocked.Exchange(ref _drainScheduled, 1) == 0)
            {
                Dispatcher.UIThread.Post(DrainPendingUpdates, DispatcherPriority.Background);
            }
        };
        _acpListener = listener;
        client.AcpUpdated += listener;
        OnPropertyChanged(nameof(SupportsUpload));
        OnPropertyChanged(nameof(SupportsMentions));
    }

    private void DetachListener()
    {
        if (_client is not null && _acpListener is not null)
        {
            _client.AcpUpdated -= _acpListener;
        }
        _acpListener = null;
        _client = null;
        while (_pendingUpdates.TryDequeue(out _)) { }
        Volatile.Write(ref _drainScheduled, 0);
        OnPropertyChanged(nameof(SupportsUpload));
        OnPropertyChanged(nameof(SupportsMentions));
    }

    private void DrainPendingUpdates()
    {
        if (_disposed)
        {
            while (_pendingUpdates.TryDequeue(out _)) { }
            Volatile.Write(ref _drainScheduled, 0);
            return;
        }
        const int maxPerTick = 16;
        var processed = 0;
        var gapDetected = false;
        while (processed < maxPerTick && _pendingUpdates.TryDequeue(out var pending))
        {
            if (!ReferenceEquals(pending.Client, _client)) continue;
            if (!ApplyUpdate(pending.Update))
            {
                gapDetected = true;
                break;
            }
            processed++;
        }
        Volatile.Write(ref _drainScheduled, 0);
        if (gapDetected)
        {
            _ = AttachOrConnectAsync(forceReset: true);
            return;
        }
        if (!_pendingUpdates.IsEmpty && Interlocked.Exchange(ref _drainScheduled, 1) == 0)
        {
            Dispatcher.UIThread.Post(DrainPendingUpdates, DispatcherPriority.Background);
        }
    }

    private void OnHostStateChanged(string hostId)
    {
        if (!string.Equals(hostId, _hostId, StringComparison.Ordinal) || _disposed || !_started) return;
        Ui(() =>
        {
            if (_disposed) return;
            var live = _runtime.ClientOf(_hostId);
            if (live is null)
            {
                DetachListener();
                ResetTimelineSync();
                State = AgentGuiState.Connecting;
                StatusDetail = null;
            }
            else if (!ReferenceEquals(live, _client))
            {
                _ = AttachOrConnectAsync(forceReset: true);
            }
        });
    }

    // ---- Snapshot & update projection into AgentTimelineView models (UI thread; internal for tests) ----

    internal bool ApplySnapshot(AcpSnapshotMessage snapshot)
    {
        _sequence = snapshot.Sequence;
        _hasSnapshot = true;

        State = MapState(snapshot.State);
        StatusDetail = NullIfEmpty(snapshot.StatusDetail);
        ErrorBanner = NullIfEmpty(snapshot.ErrorText);
        if (!string.IsNullOrWhiteSpace(snapshot.AgentName))
        {
            AgentName = snapshot.AgentName;
            OnPropertyChanged(nameof(ComposerPlaceholder));
        }
        HasEarlier = snapshot.HasEarlier;
        QueuedCount = snapshot.QueuedCount;
        ApplyComposer(snapshot.Composer);

        var nextOrder = new List<string>(snapshot.Entries.Count);
        var nextItems = new List<AgentTimelineItem>(snapshot.Entries.Count);
        var nextMap = new Dictionary<string, AgentTimelineItem>(snapshot.Entries.Count, StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            if (string.IsNullOrEmpty(entry.Id) || nextMap.ContainsKey(entry.Id)) continue;
            var vm = UpsertEntry(_entriesById.GetValueOrDefault(entry.Id), entry);
            nextOrder.Add(entry.Id);
            nextItems.Add(vm);
            nextMap[entry.Id] = vm;
        }
        foreach (var (oldId, oldItem) in _entriesById)
        {
            if (!nextMap.ContainsKey(oldId) && oldItem is IDisposable d) d.Dispose();
        }
        _entriesById.Clear();
        foreach (var (id, vm) in nextMap) _entriesById[id] = vm;
        _entryOrder.Clear();
        _entryOrder.AddRange(nextOrder);
        ReconcileTimeline(nextItems);

        if (snapshot.Tasks is { } tasks)
        {
            _hasExplicitTasks = true;
            ApplyTasks(tasks);
        }
        else
        {
            _hasExplicitTasks = false;
            SyncFallbackTasks();
        }

        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        if (IsPinnedToBottom) ScrollToBottomRequested?.Invoke(this, false);

        var early = _earlyUpdates.Where(u => u.Sequence > _sequence).OrderBy(u => u.Sequence).ToList();
        _earlyUpdates.Clear();
        foreach (var update in early)
        {
            if (!ApplyUpdate(update)) return false;
        }
        return true;
    }

    internal bool ApplyUpdate(AcpUpdateMessage update)
    {
        if (!_hasSnapshot)
        {
            _earlyUpdates.Add(update);
            return true;
        }
        if (update.Sequence <= _sequence) return true;
        if (update.Sequence > _sequence + 1)
        {
            ResetTimelineSync();
            return false;
        }
        _sequence = update.Sequence;

        foreach (var id in update.Removed)
        {
            var idx = _entryOrder.IndexOf(id);
            if (idx >= 0)
            {
                _entryOrder.RemoveAt(idx);
                if (idx < Timeline.Count)
                {
                    if (Timeline[idx] is IDisposable d) d.Dispose();
                    Timeline.RemoveAt(idx);
                }
            }
            _entriesById.Remove(id);
        }

        foreach (var message in update.Upserts)
        {
            if (string.IsNullOrEmpty(message.Id)) continue;
            var idx = _entryOrder.IndexOf(message.Id);
            if (idx >= 0)
            {
                var updated = UpsertEntry(_entriesById.GetValueOrDefault(message.Id), message);
                _entriesById[message.Id] = updated;
                if (idx < Timeline.Count && !ReferenceEquals(Timeline[idx], updated))
                {
                    if (Timeline[idx] is IDisposable d) d.Dispose();
                    Timeline[idx] = updated;
                }
            }
            else
            {
                var created = UpsertEntry(null, message);
                _entriesById[message.Id] = created;
                var after = message.AfterId is { } afterId ? _entryOrder.IndexOf(afterId) : -1;
                if (after >= 0 && after + 1 <= _entryOrder.Count)
                {
                    _entryOrder.Insert(after + 1, message.Id);
                    Timeline.Insert(after + 1, created);
                }
                else
                {
                    _entryOrder.Add(message.Id);
                    Timeline.Add(created);
                }
            }
        }

        if (update.BlockDeltas is { Count: > 0 } deltas)
        {
            for (var i = 0; i < deltas.Count; i++)
            {
                var delta = deltas[i];
                if (string.IsNullOrEmpty(delta.EntryId)) continue;
                if (!_entriesById.TryGetValue(delta.EntryId, out var existing) || existing is not AssistantTurnItem turn)
                {
                    // Delta references an entry this mirror does not have yet -> re-attach for a fresh snapshot.
                    ResetTimelineSync();
                    return false;
                }
                turn.ApplyRemoteBlockDelta(delta);
            }
        }

        if (update.State is { } stateStr)
        {
            var next = MapState(stateStr);
            if (update.StatusDetail is null) StatusDetail = null;
            if (update.ErrorText is null && next != AgentGuiState.Error) ErrorBanner = null;
            State = next;
        }
        if (update.StatusDetail is not null) StatusDetail = NullIfEmpty(update.StatusDetail);
        if (update.ErrorText is not null) ErrorBanner = NullIfEmpty(update.ErrorText);
        if (update.QueuedCount is { } queued) QueuedCount = queued;
        if (update.Composer is { } composer) ApplyComposer(composer);

        if (update.Tasks is { } tasks)
        {
            _hasExplicitTasks = true;
            ApplyTasks(tasks);
        }
        else if (!_hasExplicitTasks && (update.Upserts.Count > 0 || update.Removed.Count > 0))
        {
            SyncFallbackTasks();
        }

        OnPropertyChanged(nameof(IsEmptyTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        if (IsPinnedToBottom && (update.Upserts.Count > 0 || (update.BlockDeltas?.Count ?? 0) > 0 || update.Removed.Count > 0))
        {
            ScrollToBottomRequested?.Invoke(this, false);
        }
        return true;
    }

    private void ResetTimelineSync()
    {
        _hasSnapshot = false;
        _hasExplicitTasks = false;
        _earlyUpdates.Clear();
    }

    private AgentTimelineItem UpsertEntry(AgentTimelineItem? existing, AcpEntryMessage message)
    {
        switch (message.Kind)
        {
            case AcpEntryKinds.User:
            {
                var user = existing as UserTurnItem ?? new UserTurnItem(message.Text ?? "", null, ReusePrompt);
                user.SyncFromRemote(message.Text ?? "", message.Attachments);
                return user;
            }
            case AcpEntryKinds.Permission:
            {
                var card = message.Permission ?? new AcpPermissionMessage();
                if (existing is PermissionCardItem perm
                    && string.Equals(perm.Title, card.Title, StringComparison.Ordinal)
                    && perm.Actions.Count == card.Options.Count)
                {
                    perm.SyncFromRemote(card);
                    return perm;
                }
                var entryId = message.Id;
                var req = new AcpPermissionRequest
                {
                    ToolCall = new AcpToolCallUpdate { Title = card.Title },
                    ActionDetail = card.Detail,
                    WarningMessage = card.Warning,
                    Options =
                    [
                        .. card.Options.Select(o => new AcpPermissionOption
                        {
                            OptionId = o.Id,
                            Name = o.Label,
                            Kind = o.Detail ?? "",
                        }),
                    ],
                };
                var created = new PermissionCardItem(req, optionId =>
                {
                    if (optionId is not null) _ = RespondPermissionAsync(entryId, optionId);
                });
                created.SyncFromRemote(card);
                return created;
            }
            case AcpEntryKinds.Question:
            {
                var q = message.Question ?? new AcpQuestionMessage();
                if (existing is QuestionCardItem existingQuestion
                    && string.Equals(existingQuestion.Title, q.Title, StringComparison.Ordinal)
                    && existingQuestion.Fields.Count == q.Fields.Count)
                {
                    existingQuestion.SyncFromRemote(q);
                    return existingQuestion;
                }
                var entryId = message.Id;
                var req = new AcpQuestionRequest
                {
                    Title = q.Title,
                    Questions =
                    [
                        .. q.Fields.Select(f => new AcpQuestionItem
                        {
                            Id = f.Id,
                            Prompt = f.Prompt,
                            MultiSelect = f.MultiSelect,
                            AllowFreeText = f.AllowFreeText,
                            Options =
                            [
                                .. f.Choices.Select(c => new AcpQuestionOption
                                {
                                    Id = c.Id,
                                    Label = c.Label,
                                    Description = c.Detail,
                                }),
                            ],
                        }),
                    ],
                };
                QuestionCardItem? created = null;
                created = new QuestionCardItem(req, resp =>
                {
                    if (resp.Action == AcpElicitationAction.Accept && created is not null)
                    {
                        _ = RespondQuestionAsync(entryId, created);
                    }
                });
                created.SyncFromRemote(q);
                return created;
            }
            default:
            {
                var turn = existing as AssistantTurnItem ?? new AssistantTurnItem(
                    AgentId,
                    AgentName,
                    openFile: OpenRemoteFile,
                    openDiff: null,
                    openScript: OpenToolScript,
                    isReplay: !message.IsStreaming,
                    workingDirectory: WorkingDirectory,
                    openPlanPreview: OpenPlanPreview);
                RewriteRemoteMarkdownImages(message);
                turn.SyncFromRemote(message);
                return turn;
            }
        }
    }

    private void RewriteRemoteMarkdownImages(AcpEntryMessage message)
    {
        if (_hostId.Length == 0) return;
        if (!string.IsNullOrEmpty(message.Text))
        {
            message.Text = Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(message.Text, _hostId, WorkingDirectory);
        }
        if (message.Blocks is { Count: > 0 } blocks)
        {
            foreach (var block in blocks)
            {
                if (block.Kind == AcpBlockKinds.Markdown && !string.IsNullOrEmpty(block.Text))
                {
                    block.Text = Octopus.Core.Common.RemoteMarkdownImageUri.RewriteHostImageTargets(block.Text, _hostId, WorkingDirectory);
                }
            }
        }
    }

    private async Task RespondPermissionAsync(string entryId, string optionId)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = _item.Id,
                EntryId = entryId,
                OptionId = optionId,
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private async Task RespondQuestionAsync(string entryId, QuestionCardItem card)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        var answers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var freeText = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in card.Fields)
        {
            var selected = field.Choices.Where(c => c.IsSelected).Select(c => c.Id).ToList();
            if (selected.Count > 0) answers[field.Id] = selected;
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) freeText[field.Id] = field.FreeText.Trim();
        }
        try
        {
            await client.RespondAsync(new AcpRespondMessage
            {
                ItemId = _item.Id,
                EntryId = entryId,
                Answers = answers,
                FreeText = freeText.Count > 0 ? freeText : null,
            }).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private void ApplyComposer(AcpComposerMessage message)
    {
        SelectedModelId = NullIfEmpty(message.Model);
        SelectedModeId = NullIfEmpty(message.Mode);
        SelectedEffortId = NullIfEmpty(message.Effort);

        SyncChoices(ModelChoices, message.Models, SelectedModelId, id => SelectRemoteOption(AcpOptionKinds.Model, id), includeModelIcon: true);
        SyncChoices(ModeChoices, message.Modes, SelectedModeId, id => SelectRemoteOption(AcpOptionKinds.Mode, id), includeModelIcon: false);
        SyncChoices(EffortChoices, message.Efforts, SelectedEffortId, id => SelectRemoteOption(AcpOptionKinds.Effort, id), includeModelIcon: false);

        ApplyModelFilter();
        var nextEffortLabels = EffortChoices.Select(c => c.Label).ToList();
        if (!_effortStepLabels.SequenceEqual(nextEffortLabels, StringComparer.Ordinal))
        {
            _effortStepLabels = nextEffortLabels;
            OnPropertyChanged(nameof(EffortStepLabels));
        }
        OnPropertyChanged(nameof(ShowModelSelector));
        OnPropertyChanged(nameof(ShowModelSearch));
        OnPropertyChanged(nameof(ShowModeSelector));
        OnPropertyChanged(nameof(ShowEffortSelector));
        OnPropertyChanged(nameof(ShowSplitEffortInCapsule));
        OnPropertyChanged(nameof(ShowStandaloneEffortSelector));
        OnPropertyChanged(nameof(SelectedModelLabel));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(SelectedModeLabel));
        NotifyRemoteEffortChanged();
    }

    private void NotifyRemoteEffortChanged()
    {
        OnPropertyChanged(nameof(SelectedEffortLabel));
        OnPropertyChanged(nameof(SelectedEffortIndex));
        OnPropertyChanged(nameof(EffortBarLevel));
        OnPropertyChanged(nameof(IsEffortBar1On));
        OnPropertyChanged(nameof(IsEffortBar2On));
        OnPropertyChanged(nameof(IsEffortBar3On));
        OnPropertyChanged(nameof(IsEffortBar4On));
        OnPropertyChanged(nameof(EffortCycleTip));
    }

    private void SyncChoices(
        ObservableCollection<ComposerChoiceItem> target,
        List<AcpOptionMessage> incoming,
        string? selectedId,
        Action<string> onSelect,
        bool includeModelIcon)
    {
        var same = target.Count == incoming.Count;
        if (same)
        {
            for (var i = 0; i < incoming.Count; i++)
            {
                if (!string.Equals(target[i].Id, incoming[i].Id, StringComparison.Ordinal)
                    || !string.Equals(target[i].Label, incoming[i].Label, StringComparison.Ordinal)
                    || !string.Equals(target[i].Description, NullIfEmpty(incoming[i].Detail), StringComparison.Ordinal))
                {
                    same = false;
                    break;
                }
            }
        }
        if (!same)
        {
            target.Clear();
            foreach (var opt in incoming)
            {
                target.Add(new ComposerChoiceItem(
                    opt.Id,
                    opt.Label,
                    onSelect,
                    description: NullIfEmpty(opt.Detail),
                    modelIconKey: includeModelIcon ? ModelIcons.KeyFor(opt.Id, fallbackAgentId: AgentId) : null)
                {
                    IsSelected = string.Equals(opt.Id, selectedId, StringComparison.Ordinal),
                });
            }
        }
        else
        {
            for (var i = 0; i < target.Count; i++)
            {
                target[i].IsSelected = string.Equals(target[i].Id, selectedId, StringComparison.Ordinal);
            }
        }
    }

    private void ApplyModelFilter()
    {
        var query = ModelSearchQuery.Trim();
        FilteredModelChoices.Clear();
        foreach (var choice in ModelChoices)
        {
            if (query.Length == 0
                || choice.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || choice.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (choice.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) == true))
            {
                FilteredModelChoices.Add(choice);
            }
        }
        OnPropertyChanged(nameof(ShowNoModelMatches));
    }

    private void SelectRemoteOption(string kind, string value)
    {
        switch (kind)
        {
            case AcpOptionKinds.Model:
                SelectedModelId = value;
                IsModelPickerOpen = false;
                foreach (var c in ModelChoices) c.IsSelected = c.Id == value;
                OnPropertyChanged(nameof(SelectedModelLabel));
                OnPropertyChanged(nameof(SelectedModelIconKey));
                break;
            case AcpOptionKinds.Mode:
                SelectedModeId = value;
                IsModePickerOpen = false;
                foreach (var c in ModeChoices) c.IsSelected = c.Id == value;
                OnPropertyChanged(nameof(SelectedModeLabel));
                break;
            case AcpOptionKinds.Effort:
                SelectedEffortId = value;
                IsEffortPickerOpen = false;
                foreach (var c in EffortChoices) c.IsSelected = c.Id == value;
                NotifyRemoteEffortChanged();
                break;
        }
        _ = SendSetOptionAsync(kind, value);
    }

    private async Task SendSetOptionAsync(string kind, string value)
    {
        var client = await EnsureClientAsync().ConfigureAwait(false);
        if (client is null) return;
        try
        {
            await client.SetConversationOptionAsync(_item.Id, kind, value).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException)
        {
            Ui(() => ErrorBanner = e.Message);
        }
    }

    private void ApplyTasks(IReadOnlyList<AcpWorkflowTaskMessage> incoming)
    {
        if (incoming.Count == 0)
        {
            if (WorkflowTasks.Count > 0) WorkflowTasks.Clear();
            NotifyTasksChanged();
            return;
        }
        var known = WorkflowTasks.GroupBy(t => t.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var next = new List<WorkflowTaskViewModel>(incoming.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < incoming.Count; i++)
        {
            var msg = incoming[i];
            var id = string.IsNullOrWhiteSpace(msg.Id) ? (i + 1).ToString() : msg.Id;
            if (!seen.Add(id)) continue;
            var task = known.GetValueOrDefault(id) ?? new WorkflowTaskViewModel(id, msg.Title);
            task.Apply(new AcpPlanEntry
            {
                Content = msg.Title,
                Status = string.IsNullOrWhiteSpace(msg.Status) ? "pending" : msg.Status,
                ActiveForm = msg.ActiveForm,
                Owner = msg.Owner,
                BlockedBy = msg.BlockedBy ?? [],
            });
            next.Add(task);
        }
        ReconcileObservable(WorkflowTasks, next);
        NotifyTasksChanged();
    }

    private void SyncFallbackTasks()
    {
        AssistantTurnItem? latest = null;
        for (var i = Timeline.Count - 1; i >= 0; i--)
        {
            if (Timeline[i] is AssistantTurnItem { HasPlan: true } turn)
            {
                latest = turn;
                break;
            }
        }
        if (latest is null)
        {
            if (WorkflowTasks.Count > 0) WorkflowTasks.Clear();
            NotifyTasksChanged();
            return;
        }
        var list = latest.PlanEntries.Select((p, idx) => new AcpWorkflowTaskMessage
        {
            Id = (idx + 1).ToString(),
            Title = p.Content,
            Status = p.Status,
        }).ToList();
        ApplyTasks(list);
    }

    private void NotifyTasksChanged()
    {
        OnPropertyChanged(nameof(HasWorkflowTasks));
        OnPropertyChanged(nameof(WorkflowProgressRatioText));
        OnPropertyChanged(nameof(WorkflowProgressPercent));
        OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
        OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
    }

    private void ReconcileTimeline(List<AgentTimelineItem> next)
    {
        if (Timeline.Count == 0)
        {
            if (next.Count > 0) Timeline.AddRange(next);
            return;
        }
        var common = Math.Min(Timeline.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(Timeline[i], next[i])) Timeline[i] = next[i];
        }
        while (Timeline.Count > next.Count) Timeline.RemoveAt(Timeline.Count - 1);
        var added = next.Count - common;
        if (added == 1)
        {
            Timeline.Add(next[common]);
        }
        else if (added > 1)
        {
            Timeline.AddRange(next.GetRange(common, added));
        }
    }

    private static void ReconcileObservable<T>(ObservableCollection<T> target, List<T> next)
    {
        var common = Math.Min(target.Count, next.Count);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(target[i], next[i])) target[i] = next[i];
        }
        while (target.Count > next.Count) target.RemoveAt(target.Count - 1);
        for (var i = common; i < next.Count; i++) target.Add(next[i]);
    }

    private void NotifyComposerActionChanged()
    {
        OnPropertyChanged(nameof(HasDraftContent));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(SendButtonTooltip));
    }

    // ---- ITabContent lifecycle ----

    public Task<bool> HasRunningChildAsync() => Task.FromResult(false);

    public async Task CloseAsync()
    {
        var client = _client;
        DetachListener();
        if (client is not null)
        {
            try { await client.DetachConversationAsync(_item.Id).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    public Task RestartAsync() => AttachOrConnectAsync(forceReset: true);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _runtime.StateChanged -= OnHostStateChanged;
        _mentionCts?.Cancel();
        _mentionCts?.Dispose();
        var client = _client;
        DetachListener();
        if (client is not null)
        {
            _ = DetachQuietlyAsync(client, _item.Id);
        }
        foreach (var item in Timeline)
        {
            if (item is IDisposable d) d.Dispose();
        }
        Timeline.Clear();
        _entriesById.Clear();
        _entryOrder.Clear();
    }

    private static async Task DetachQuietlyAsync(RemoteHostClient client, string itemId)
    {
        try { await client.DetachConversationAsync(itemId).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or OperationCanceledException) { }
    }

    private static AgentGuiState MapState(string? state) => state switch
    {
        AcpStates.Ready => AgentGuiState.Ready,
        AcpStates.Working => AgentGuiState.Working,
        AcpStates.Waiting => AgentGuiState.Waiting,
        AcpStates.Error => AgentGuiState.Error,
        _ => AgentGuiState.Connecting,
    };

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string ExtractFolderName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.TrimEnd('/', '\\');
        var idx = trimmed.LastIndexOfAny(['/', '\\']);
        return idx >= 0 && idx + 1 < trimmed.Length ? trimmed[(idx + 1)..] : trimmed;
    }

    private static void Ui(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static Task UiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }
}
