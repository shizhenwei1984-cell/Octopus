using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Terminals;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using Octopus.Remote.Protocol;
using Octopus.Terminal.Avalonia;
using TKCode.Arc;

namespace Octopus.Mobile.Conversations;

/// <summary>One choice in a composer option sheet (model, permission mode, or effort).</summary>
public sealed record ConversationOptionChoice(ConversationOptionKind Kind, string Value);

/// <summary>One model row rendered inside the unified mobile model &amp; reasoning settings sheet.</summary>
public sealed record ComposerModelRowViewModel(
    string Id,
    string Label,
    string? Detail,
    string? IconKey,
    bool IsSelected)
{
    public bool HasDetail => !string.IsNullOrWhiteSpace(Detail);
}

/// <summary>One uploaded image or file staged in the mobile composer before sending.</summary>
public sealed record ConversationAttachmentItem(string Name, string RemotePath, bool IsImage)
{
    public Geometry Icon => IsImage ? ArcIcons.Image : ArcIcons.FileText;
}

/// <summary>Text quoted from a message, staged as a card above the composer until the prompt goes out.</summary>
public sealed record ConversationQuoteItem(string Text)
{
    /// <summary>One collapsed line of the quote for the card; the card clips it to two lines.</summary>
    public string Preview { get; } = QuoteText.Preview(Text, 240);
}

/// <summary>
/// One GUI conversation on a host (design/ui/移动端功能扩展方案.html, G-A): attaches to the host's timeline, renders its
/// entries, sends prompts and answers back, and shares the session's "⋯" actions with the other session pages.
/// </summary>
public sealed partial class ConversationViewModel : ObservableObject, IDisposable
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;
    private readonly Action<Uri> _openBrowser;
    private Func<Task<PickedImage?>> _pickImage = () => MobileHost.PickImage(null);
    private Func<Task<PickedImage?>> _pickFile = () => MobileHost.PickFile(null);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly HashSet<ConversationWorkflowTask> _watchedTasks = [];
    private RemoteConversation? _conversation;
    private DispatcherTimer? _statusPhraseTimer;
    private string? _openError;
    private bool _isOpening;
    private bool _disposed;
    private int _visibleTailLimit = InitialVisibleEntries;
    // Inline @mentions of the draft (the same rules as the desktop composer: Octopus.App/Common/Mentions).
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private IReadOnlyList<ConversationMentionTarget> _mentionTargets = [];
    private DateTime _mentionTargetsAt;
    private Task? _mentionFetch;
    private int _mentionCaret;
    private int _lastPromptLength;
    private static readonly TimeSpan MentionTargetsLifetime = TimeSpan.FromSeconds(20);

    public ConversationViewModel(RemoteSession session, IRemoteWorkspace workspace, INavigator navigator, Action<Uri>? openBrowser = null)
    {
        Session = session;
        _workspace = workspace;
        _navigator = navigator;
        _openBrowser = openBrowser ?? MobileHost.OpenBrowser;
        // Closed from its own menu: the page leaves (the session on the host has ended).
        Actions = new SessionActionsViewModel(workspace, navigator, session, _ => navigator.Back());
        WorkspaceMenu = new SessionWorkspaceViewModel(session, workspace, navigator, Actions, BackCommand)
        {
            PrimaryActionLabel = Text(MobileLangResourceKind.ConversationReconnect),
            PrimaryActionCommand = ReloadCommand,
        };
        Voice = new VoiceComposerViewModel(MobileHost.Voice, InsertDictation, SendDictationAsync, navigator.ShowVoiceSettings, Actions.ShowNotice, CollectHotwords);
        Voice.PropertyChanged += OnVoicePropertyChanged;
        PendingAttachments.CollectionChanged += OnPendingAttachmentsChanged;
        Quotes.CollectionChanged += OnQuotesChanged;
        session.PropertyChanged += OnSessionChanged;
        _workspace.ResumingChanged += OnWorkspaceResumingChanged;
        IsResuming = _workspace.IsResuming;
        MobileHost.Backgrounded += OnAppBackgrounded;
        MobileHost.Foregrounded += OnAppForegrounded;
        if (Application.Current is not null)
        {
            // Defer RPC attach past the first frame so NavigationStack.Push starts sliding immediately with the skeleton visible.
            Dispatcher.UIThread.Post(() => OpenAsync().SafeFireAndForget("CONV"), DispatcherPriority.Loaded);
        }
        else
        {
            _ = OpenAsync();
        }
    }

    /// <summary>Initial number of latest timeline entries mounted on entry so long histories open without frame drops.</summary>
    public const int InitialVisibleEntries = 18;

    /// <summary>Additional earlier entries revealed each time the person taps the expand pill.</summary>
    public const int LoadMoreBatchSize = 24;

    public RemoteSession Session { get; }

    /// <summary>True while the workspace is reconnecting / resyncing snapshots after returning from background.</summary>
    [ObservableProperty] public partial bool IsResuming { get; private set; }

    /// <summary>The rename sheet, close confirmation, and toast notices.</summary>
    public SessionActionsViewModel Actions { get; }

    /// <summary>The Scheme B capsule top bar and Scheme C top-right popover menu (files, changes, branches, sessions, actions).</summary>
    public SessionWorkspaceViewModel WorkspaceMenu { get; }

    /// <summary>The live conversation once attached; null while opening or if opening failed.</summary>
    public RemoteConversation? Conversation => _conversation;

    /// <summary>"Hold to talk" of the composer: the microphone switch, the bar, and the overlay.</summary>
    public VoiceComposerViewModel Voice { get; }

    /// <summary>The full timeline entries in chronological order.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationEntry> Entries { get; private set; } = [];

    /// <summary>
    /// Windowed tail of <see cref="Entries"/> actually mounted in the visual tree, keeping initial conversation entry
    /// fast even on 100+ turn histories while letting the user expand earlier turns on demand.
    /// </summary>
    public ObservableCollection<ConversationEntry> DisplayedEntries { get; } = [];

    /// <summary>The session-level workflow task list shown in the docked tray above the composer.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationWorkflowTask> Tasks { get; private set; } = [];

    /// <summary>Queued follow-up prompts waiting on the host, shown in the collapsible queue tray above the composer.</summary>
    [ObservableProperty] public partial ObservableCollection<ConversationQueuedPrompt> QueuedPrompts { get; private set; } = [];

    /// <summary>Whether the docked task list tray above the composer is expanded (collapsed by default on mobile).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TaskTrayHeadline))]
    public partial bool IsTaskListExpanded { get; set; }

    /// <summary>Whether the docked queued prompts management tray above the composer is expanded.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCollapsedQueuePreview))]
    public partial bool IsQueueExpanded { get; set; }

    /// <summary>The model, mode, and effort choices offered by the host.</summary>
    [ObservableProperty] public partial ConversationComposer Composer { get; private set; } = new();

    /// <summary>What the person is typing in the composer.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerInput))]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(ShowComposerStop))]
    [NotifyPropertyChangedFor(nameof(ShowComposerSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    [NotifyPropertyChangedFor(nameof(IsPromptMultiline))]
    public partial string PromptText { get; set; } = "";

    /// <summary>True when the inline prompt field has soft-wrapped onto more than one visual line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPromptMultiline))]
    public partial bool IsPromptWrappedMultiline { get; set; }

    /// <summary>True while the WeChat-style expanded multiline editor sheet is open.</summary>
    [ObservableProperty] public partial bool IsExpandedComposerOpen { get; set; }

    private bool _syncingComposerSheet;

    /// <summary>True while the unified model, Codex-style effort slider, and mode sheet is open.</summary>
    [ObservableProperty] public partial bool IsComposerSettingsOpen { get; set; }

    /// <summary>Search filter inside the unified model &amp; reasoning sheet.</summary>
    [ObservableProperty] public partial string ModelSearchQuery { get; set; } = "";

    /// <summary>Discrete stop index for the Codex-style reasoning effort <c>arc:ElasticSlider</c>.</summary>
    [ObservableProperty] public partial double EffortSliderIndex { get; set; }

    /// <summary>Selected index for the collaboration/permission mode <c>arcm:Segmented</c>.</summary>
    [ObservableProperty] public partial int SelectedModeIndex { get; set; } = -1;

    /// <summary>Filtered models displayed inside the unified composer settings sheet.</summary>
    public ObservableCollection<ComposerModelRowViewModel> FilteredModelItems { get; } = [];

    /// <summary>Raised when <see cref="Composer"/> effort/model choices change so the view refreshes slider marks.</summary>
    public event Action? ComposerOptionsSynced;

    partial void OnIsComposerSettingsOpenChanged(bool value)
    {
        if (value) RebuildFilteredModels();
    }

    partial void OnModelSearchQueryChanged(string value)
    {
        if (IsComposerSettingsOpen) RebuildFilteredModels();
    }

    partial void OnEffortSliderIndexChanged(double value)
    {
        if (_syncingComposerSheet || Composer.Efforts.Count == 0) return;
        var idx = Math.Clamp((int)Math.Round(value), 0, Composer.Efforts.Count - 1);
        var chosen = Composer.Efforts[idx];
        if (!string.Equals(Composer.Effort, chosen.Id, StringComparison.Ordinal))
        {
            _ = SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Effort, chosen.Id));
        }
    }

    partial void OnSelectedModeIndexChanged(int value)
    {
        if (_syncingComposerSheet || value < 0 || value >= Composer.Modes.Count) return;
        var chosen = Composer.Modes[value];
        if (!string.Equals(Composer.Mode, chosen.Id, StringComparison.Ordinal))
        {
            _ = SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Mode, chosen.Id));
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    public partial bool IsSending { get; private set; }

    /// <summary>Images and files already uploaded to the host, staged to go out with the next prompt.</summary>
    public ObservableCollection<ConversationAttachmentItem> PendingAttachments { get; } = [];

    /// <summary>Quoted message text staged above the composer; goes out as quote blocks ahead of the typed prompt.</summary>
    public ObservableCollection<ConversationQuoteItem> Quotes { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyPropertyChangedFor(nameof(CanSendNow))]
    [NotifyPropertyChangedFor(nameof(IsPlusButtonEnabled))]
    public partial bool IsUploading { get; private set; }

    [ObservableProperty] public partial string UploadText { get; private set; } = "";

    /// <summary>The prompt field's caret, two-way bound: an <c>@</c> query is the word before it.</summary>
    [ObservableProperty] public partial int PromptCaretIndex { get; set; }

    /// <summary>Session / agent tokens of the draft, bound to the prompt field's <c>MentionEditing.Tokens</c>.</summary>
    public IReadOnlyList<MentionToken> MentionTokens { get; private set; } = [];

    /// <summary>What the suggestion strip above the keyboard offers for the <c>@</c> query being typed.</summary>
    public ObservableCollection<ConversationMentionTarget> MentionSuggestions { get; } = [];

    /// <summary>The suggestion strip shows: an <c>@</c> query is being typed and something matches it.</summary>
    [ObservableProperty] public partial bool IsMentionStripOpen { get; private set; }

    /// <summary>The host takes @mentions: the <c>@</c> button shows.</summary>
    public bool SupportsMentions => _conversation?.SupportsMentions == true;

    public string Title => Session.Title;

    /// <summary>Project (with branch when in a worktree), host, and how the host is reached.</summary>
    public string Location => string.Join(" · ",
        Session.WorkspaceBranch is { Length: > 0 } branch
            ? $"{Session.Project.Name} ({branch})"
            : Session.Project.Name,
        Session.Project.Host.Name,
        LinkName(Session.Project.Host.Link));

    public bool IsLoaded => _conversation is not null;
    public ConversationState State => _conversation?.State ?? (_openError is not null ? ConversationState.Error : ConversationState.Connecting);
    public bool IsConnecting => State == ConversationState.Connecting;
    public bool IsWorking => State == ConversationState.Working;
    public bool IsWaiting => State == ConversationState.Waiting;
    public bool IsError => State == ConversationState.Error;
    public bool ShowSpinner => IsConnecting || IsWorking;
    public string? StatusDetail => _conversation?.StatusDetail;
    public bool HasStatusPill => State != ConversationState.Ready || !string.IsNullOrEmpty(StatusDetail);

    public string StatusText => State switch
    {
        ConversationState.Connecting => StatusDetail ?? Text(MobileLangResourceKind.ConversationConnecting),
        ConversationState.Working => StatusDetail ?? Text(MobileLangResourceKind.ConversationWorking),
        ConversationState.Waiting => StatusDetail ?? Text(MobileLangResourceKind.ConversationWaiting),
        ConversationState.Error => Text(MobileLangResourceKind.ConversationFailed),
        _ => StatusDetail ?? "",
    };

    public string? ErrorText => _conversation?.ErrorText ?? _openError;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);
    public bool HasEarlier => _conversation?.HasEarlier == true;
    public int HiddenEarlierCount => Math.Max(0, Entries.Count - DisplayedEntries.Count);
    public bool HasHiddenEarlier => HiddenEarlierCount > 0;
    public bool ShowEarlierServerNotice => HasEarlier && !HasHiddenEarlier;
    public string LoadEarlierVisibleText => HasHiddenEarlier
        ? MobileLangResources.Format(MobileLangResourceKind.ConversationLoadEarlierVisible, HiddenEarlierCount)
        : "";
    public string LoadingHeadline => string.IsNullOrWhiteSpace(StatusDetail)
        ? Text(MobileLangResourceKind.SessionLoadingConversationHint)
        : StatusDetail!;
    public bool ShowInitialLoading => !IsLoaded && !HasError;
    public bool IsEmpty => IsLoaded && Entries.Count == 0 && !IsConnecting && !HasError;
    public int QueuedCount => QueuedPrompts.Count > 0 ? QueuedPrompts.Count : (_conversation?.QueuedCount ?? 0);
    public bool HasQueued => QueuedCount > 0;
    public bool HasQueuedDetails => QueuedPrompts.Count > 0;
    public bool ShowQueueLegacyHint => HasQueued && !HasQueuedDetails;
    public string FirstQueuedPreview => QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : "";
    public bool ShowCollapsedQueuePreview => !IsQueueExpanded && HasQueuedDetails;
    public string QueuedText => HasQueued ? string.Format(Text(MobileLangResourceKind.ConversationQueued), QueuedCount) : "";
    public bool ShowComposerTopRow => Composer.HasChoices;
    public string? SelectedModelIconKey => ModelIcons.KeyFor(Composer.Model, Composer.ModelLabel, null, Session.AgentId);
    public string CompactModelLabel => FormatCompactModelName(Composer.HasModels ? Composer.ModelLabel : (Composer.HasModes ? Composer.ModeLabel : Composer.EffortLabel));
    public string CompactEffortLabel => Composer.HasEfforts ? Composer.EffortLabel : "";
    public bool HasCompactEffortLabel => Composer.HasModels && !string.IsNullOrEmpty(CompactEffortLabel);
    public bool HasActiveModeBadge => Composer.HasModes && Composer.Modes.Count > 1
        && !string.IsNullOrEmpty(Composer.Mode)
        && !string.Equals(Composer.Mode, Composer.Modes[0].Id, StringComparison.Ordinal);
    public bool ShowInlineModelTrigger => Composer.HasChoices && !Voice.IsVoiceMode;
    /// <summary>True when the prompt spans more than one line (explicit newline or soft wrap), showing the WeChat-style expand button.</summary>
    public bool IsPromptMultiline => !Voice.IsVoiceMode && (PromptText.Contains('\n') || IsPromptWrappedMultiline);
    public bool ShowModelSearch => Composer.Models.Count > 5;
    public double EffortSliderMaximum => Math.Max(1d, Composer.Efforts.Count - 1);
    public IReadOnlyList<string> ModeOptionLabels => [.. Composer.Modes.Select(m => m.Label)];
    public string EffortSliderHint
    {
        get
        {
            if (Composer.Efforts.Count == 0) return "";
            var current = Composer.Efforts.FirstOrDefault(e => string.Equals(e.Id, Composer.Effort, StringComparison.Ordinal))
                          ?? Composer.Efforts[0];
            return !string.IsNullOrWhiteSpace(current.Detail)
                   && !string.Equals(current.Detail, current.Label, StringComparison.OrdinalIgnoreCase)
                ? current.Detail!
                : "";
        }
    }
    public bool HasPendingAttachments => PendingAttachments.Count > 0;
    public bool HasQuotes => Quotes.Count > 0;
    public bool HasComposerInput => !string.IsNullOrWhiteSpace(PromptText) || HasPendingAttachments || HasQuotes;
    public bool CanAttach => IsLoaded && _workspace.SupportsUpload(Session.Project.Host);
    /// <summary>True when the '+' composer menu has at least one action (attachments and/or voice input).</summary>
    public bool CanOpenPlusMenu => CanAttach || Voice.IsSupported;
    public bool IsPlusButtonEnabled => (CanAttach && !IsUploading) || Voice.IsSupported;
    public bool CanStop => IsLoaded && (IsWorking || IsWaiting);
    public bool CanSend => IsLoaded && !IsSending && !IsUploading && HasComposerInput;
    /// <summary>Merged right-side primary action: shows Stop only when active and the composer has no draft text or attachments.</summary>
    public bool ShowComposerStop => CanStop && !HasComposerInput;
    /// <summary>Merged right-side primary action: shows Send whenever Stop is not shown.</summary>
    public bool ShowComposerSend => !ShowComposerStop;
    /// <summary>Shown alongside Send while a turn is active and the composer has input, to interrupt and send immediately.</summary>
    public bool CanSendNow => CanStop && CanSend;
    public bool CanOpenFiles => _workspace.SupportsFiles(Session.Project.Host);
    public string WorkingDirectory => RemoteFolders.WorkspacePathOf(Session) ?? Session.Project.Path;
    public MobileMarkdownImageContext MarkdownImageContext => _markdownImageContext ??= new MobileMarkdownImageContext(_workspace, Session.Project, WorkingDirectory);
    private MobileMarkdownImageContext? _markdownImageContext;

    public bool HasTasks => Tasks.Count > 0;
    public bool HasRunningTasks => Tasks.Any(t => t.IsInProgress);
    public bool HasFailedTasks => !HasRunningTasks && Tasks.Any(t => t.IsFailed);
    public bool IsAllTasksCompleted => Tasks.Count > 0 && Tasks.All(t => t.IsCompleted);
    public bool IsTasksIdlePending => HasTasks && !HasRunningTasks && !HasFailedTasks && !IsAllTasksCompleted;
    public double TaskProgressPercent => Tasks.Count == 0 ? 0d : Tasks.Count(t => t.IsCompleted) * 100d / Tasks.Count;
    public string TaskRatioText => $"{Tasks.Count(t => t.IsCompleted)}/{Tasks.Count}";

    public string TaskTrayHeadline
    {
        get
        {
            if (IsTaskListExpanded || Tasks.Count == 0) return Text(MobileLangResourceKind.ConversationTaskList);
            if (Tasks.FirstOrDefault(t => t.IsInProgress) is { } active)
            {
                var label = string.IsNullOrWhiteSpace(active.ActiveForm) ? active.Title : active.ActiveForm!;
                return $"{active.DisplayId} {label}";
            }
            if (IsAllTasksCompleted) return Text(MobileLangResourceKind.ConversationTaskCompletedAll);
            if (Tasks.FirstOrDefault(t => t.IsFailed) is { } failed) return $"{failed.DisplayId} {failed.Title}";
            if (Tasks.FirstOrDefault(t => !t.IsCompleted) is { } next) return $"{next.DisplayId} {next.Title}";
            return Text(MobileLangResourceKind.ConversationTaskList);
        }
    }

    /// <summary>Raised when the person taps a model, mode, or effort chip; the page shows an <c>ActionSheet</c>.</summary>
    public event Action<ConversationOptionKind, string, IReadOnlyList<ConversationOption>, string?>? OptionPickerRequested;

    /// <summary>Raised when the person taps the attach button; the page shows a photo/file picker sheet.</summary>
    public event Action? AttachPickerRequested;

    /// <summary>Raised when entries change so the page can stay pinned to the bottom.</summary>
    public event Action? TimelineChanged;

    /// <summary>Raised when the view should force-pin and scroll to the very bottom (initial attach or sending a prompt).</summary>
    public event Action? ScrollToBottomRequested;

    /// <summary>Supplies the page-scoped photo and file pickers (using the page's <c>TopLevel</c>).</summary>
    internal void SetPickers(Func<Task<PickedImage?>> pickImage, Func<Task<PickedImage?>> pickFile)
    {
        _pickImage = pickImage;
        _pickFile = pickFile;
    }

    [RelayCommand]
    private void Back() => _navigator.Back();

    /// <summary>Opens the top-right workspace &amp; session popover menu.</summary>
    [RelayCommand]
    private void OpenMenu() => WorkspaceMenu.OpenMenuCommand.Execute(null);

    /// <summary>Opens a clicked Markdown link or image: web URLs in the system browser, project/file paths in the in-app preview.</summary>
    [RelayCommand]
    private void OpenLink(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return;
        if (MobileFileLinks.IsWebUrl(target) && Uri.TryCreate(target.Trim(), UriKind.Absolute, out var uri))
        {
            _openBrowser(uri);
            return;
        }
        OpenFile(target);
    }

    /// <summary>Opens a file or image path (from Markdown, tool steps, or attachments) in the mobile file/image preview page.</summary>
    [RelayCommand]
    private void OpenFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (MobileFileLinks.ResolveRemotePath(path, WorkingDirectory) is not { } resolved) return;
        _navigator.ShowFile(Session.Project, resolved);
    }

    [RelayCommand]
    private void LoadEarlierVisible()
    {
        if (!HasHiddenEarlier) return;
        _visibleTailLimit += LoadMoreBatchSize;
        SyncDisplayedEntries();
    }

    [RelayCommand]
    private async Task ReloadAsync()
    {
        if (_conversation is null)
        {
            await OpenAsync();
            return;
        }
        try
        {
            await _conversation.ReloadAsync(_lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private Task SendAsync() => SendInternalAsync(immediate: false);

    [RelayCommand]
    private Task SendNowAsync() => SendInternalAsync(immediate: true);

    private async Task SendInternalAsync(bool immediate)
    {
        if (_conversation is null || IsSending || IsUploading) return;
        var text = PromptText.Trim();
        var staged = PendingAttachments.ToList();
        var quoted = Quotes.ToList();
        if (text.Length == 0 && staged.Count == 0 && quoted.Count == 0) return;
        var prompt = QuoteText.Compose(quoted.Select(static q => q.Text), text);
        var attachments = staged.Count > 0 ? staged.Select(a => a.RemotePath).ToList() : null;
        // "#图1" tokens point at attachments, which go out as attachments; only sessions and agents are mentions.
        var mentions = MentionText.DistinctInOrder(MentionText.Scan(text, _draftMentions))
            .Where(static m => m.Kind != MentionText.ImageKind).ToList();
        IsSending = true;
        IsExpandedComposerOpen = false;
        IsPromptWrappedMultiline = false;
        PromptText = "";
        PendingAttachments.Clear();
        Quotes.Clear();
        try
        {
            if (immediate || mentions.Count > 0) await _conversation.SendAsync(prompt, attachments, mentions, immediate, _lifetime.Token);
            else await _conversation.SendAsync(prompt, attachments, _lifetime.Token);
            // Kept until the prompt is out, so a failed send gives the text back with its tokens.
            if (PromptText.Length == 0) ClearMentions();
            ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            // Keep what the person typed and staged when sending failed so they do not lose it.
            if (string.IsNullOrEmpty(PromptText)) PromptText = text;
            if (PendingAttachments.Count == 0 && staged.Count > 0)
            {
                foreach (var item in staged) PendingAttachments.Add(item);
            }
            if (Quotes.Count == 0)
            {
                foreach (var item in quoted) Quotes.Add(item);
            }
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsSending = false;
        }
    }

    [RelayCommand]
    private void OpenAttachPicker()
    {
        if (!IsPlusButtonEnabled) return;
        AttachPickerRequested?.Invoke();
    }

    [RelayCommand]
    private void OpenExpandedComposer()
    {
        if (Voice.IsVoiceMode) return;
        CollapseTaskList();
        IsExpandedComposerOpen = true;
    }

    [RelayCommand]
    private void CloseExpandedComposer() => IsExpandedComposerOpen = false;

    [RelayCommand]
    private Task AttachImageAsync() => PickAndUploadAttachmentAsync(_pickImage, forceImagePrepare: true);

    [RelayCommand]
    private Task AttachFileAsync() => PickAndUploadAttachmentAsync(_pickFile, forceImagePrepare: false);

    /// <summary>Quote reply: stages <paramref name="text"/> as a card above the composer (the same text is not staged twice).</summary>
    public void AddQuote(string? text)
    {
        text = text?.Replace("\r\n", "\n").Trim('\r', '\n');
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Quotes.Any(q => q.Text == text)) return;
        Quotes.Add(new ConversationQuoteItem(text));
    }

    [RelayCommand]
    private void RemoveQuote(ConversationQuoteItem? item)
    {
        if (item is not null) Quotes.Remove(item);
    }

    [RelayCommand]
    private void RemoveAttachment(ConversationAttachmentItem? item)
    {
        if (item is null) return;
        PendingAttachments.Remove(item);
        RemoveImageToken(item);
    }

    /// <summary>
    /// A picked photo is named "图1", "图2"… and that name goes into the prompt at the caret as an inline <c>#图1</c> token,
    /// so the sentence can say which picture it means.
    /// </summary>
    private void AddImageAttachment(string remotePath)
    {
        var label = string.Format(Text(MobileLangResourceKind.UploadImageLabel), MentionText.NextImageNumber(_draftMentions));
        PendingAttachments.Add(new ConversationAttachmentItem(label, remotePath, IsImage: true));
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        PublishMentions();
        var text = PromptText;
        var caret = Math.Clamp(PromptCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        PromptText = inserted.Text;
        PromptCaretIndex = inserted.Caret;
    }

    /// <summary>Drops a removed image's <c>#图1</c> token from the draft, and from the prompt text with the space after it.</summary>
    private void RemoveImageToken(ConversationAttachmentItem item)
    {
        if (!item.IsImage) return;
        var token = _draftMentions.FirstOrDefault(t => t.Kind == MentionText.ImageKind && t.TargetId == item.Name);
        if (token is null) return;

        MentionSpan? found = null;
        foreach (var candidate in _mentionSpans)
        {
            if (candidate.Token == token) { found = candidate; break; }
        }
        _draftMentions.Remove(token);
        PublishMentions();
        if (found is not { } span) return;
        var text = PromptText;
        var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
        PromptText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
        PromptCaretIndex = span.Start;
    }

    private async Task PickAndUploadAttachmentAsync(Func<Task<PickedImage?>> pick, bool forceImagePrepare)
    {
        if (!CanAttach || IsUploading) return;
        try
        {
            var picked = await pick();
            if (picked is null) return;
            IsUploading = true;
            ShowUploadProgress(0);
            var isImage = forceImagePrepare || MobileFileLinks.IsImageExtension(picked.Name) || ClipboardImages.ImageExtension(picked.Name) is not null;
            PickedImage toUpload;
            if (isImage)
            {
                toUpload = await Task.Run(() => UploadImages.Prepare(picked), _lifetime.Token);
            }
            else
            {
                if (picked.Data.Length > RemoteMethods.UploadMaxBytes) throw new ImageTooLargeException();
                toUpload = picked;
            }
            var remotePath = await _workspace.UploadImageAsync(Session, toUpload.Name, toUpload.Data, new Progress<double>(ShowUploadProgress), _lifetime.Token);
            if (_disposed) return;
            if (isImage)
            {
                AddImageAttachment(remotePath);
                return;
            }
            var displayName = Path.GetFileName(picked.Name);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = Path.GetFileName(remotePath);
            PendingAttachments.Add(new ConversationAttachmentItem(displayName, remotePath, isImage));
        }
        catch (ImageTooLargeException)
        {
            Actions.ShowNotice(string.Format(Text(MobileLangResourceKind.UploadTooLarge), RemoteMethods.UploadMaxBytes / (1024 * 1024)));
        }
        catch (InvalidDataException)
        {
            Actions.ShowNotice(Text(MobileLangResourceKind.UploadUnreadable));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Actions.ShowNotice(string.Format(Text(MobileLangResourceKind.UploadFailed), e.Message));
        }
        finally
        {
            IsUploading = false;
        }
    }

    private void ShowUploadProgress(double share) =>
        UploadText = string.Format(Text(MobileLangResourceKind.UploadProgress), (int)Math.Round(share * 100));

    private void OnQuotesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasQuotes));
        OnPropertyChanged(nameof(HasComposerInput));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
    }

    private void OnPendingAttachmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasPendingAttachments));
        OnPropertyChanged(nameof(HasComposerInput));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
    }

    /// <summary>
    /// What this conversation talks about, for the recognizer to expect: the project, who can be @-mentioned, the files
    /// the agent touched lately, and the code-like words of the last messages.
    /// </summary>
    internal IReadOnlyList<string> CollectHotwords()
    {
        var recent = Entries.Reverse().Take(30).ToList();
        return VoiceHotwords.Collect(
            [Session.Project.Name, .. _mentionTargets.Select(target => target.Name)],
            recent.OfType<ConversationAssistantEntry>().SelectMany(entry => entry.Tools.Reverse()).Select(tool => tool.Path),
            recent.Select(entry => entry switch
            {
                ConversationUserEntry user => user.Text,
                ConversationAssistantEntry assistant => assistant.Text,
                _ => null,
            }));
    }

    /// <summary>Dictated text into the prompt field at the caret, to be checked before it is sent.</summary>
    internal void InsertDictation(string text)
    {
        var current = PromptText;
        var caret = Math.Clamp(PromptCaretIndex, 0, current.Length);
        // Only words in Latin letters need a space between them; Chinese runs straight on.
        var lead = caret > 0 && IsWordChar(current[caret - 1]) && IsWordChar(text[0]) ? " " : "";
        var tail = caret < current.Length && IsWordChar(current[caret]) && IsWordChar(text[^1]) ? " " : "";
        var inserted = lead + text + tail;
        PromptText = string.Concat(current.AsSpan(0, caret), inserted, current.AsSpan(caret));
        PromptCaretIndex = caret + inserted.Length;

        static bool IsWordChar(char c) => char.IsAsciiLetterOrDigit(c);
    }

    /// <summary>Dictated text released on "send": goes out as it is, the draft in the field stays.</summary>
    private async Task SendDictationAsync(string text)
    {
        if (_conversation is null || IsSending)
        {
            InsertDictation(text);
            return;
        }
        IsSending = true;
        try
        {
            await _conversation.SendAsync(text, cancellationToken: _lifetime.Token);
            ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            // Not lost: it waits in the field.
            InsertDictation(text);
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            IsSending = false;
        }
    }

    partial void OnPromptTextChanged(string value)
    {
        if (string.IsNullOrEmpty(value)) IsPromptWrappedMultiline = false;
        // The field moves its caret right after changing the text; until then assume the edit happened at the caret.
        var delta = value.Length - _lastPromptLength;
        _lastPromptLength = value.Length;
        _mentionCaret = Math.Clamp(PromptCaretIndex + delta, 0, value.Length);
        _mentionSpans = MentionText.Scan(value, _draftMentions);
        UpdateMentionStrip();
    }

    partial void OnPromptCaretIndexChanged(int value)
    {
        _mentionCaret = Math.Clamp(value, 0, PromptText.Length);
        UpdateMentionStrip();
    }

    /// <summary>The <c>@</c> button: types an <c>@</c> at the caret (typing one on a phone keyboard takes a layer switch).</summary>
    [RelayCommand]
    private void StartMention()
    {
        if (!SupportsMentions) return;
        var text = PromptText;
        var caret = Math.Clamp(_mentionCaret, 0, text.Length);
        var lead = caret > 0 && !char.IsWhiteSpace(text[caret - 1]) ? " " : "";
        PromptText = string.Concat(text.AsSpan(0, caret), lead + "@", text.AsSpan(caret));
        PromptCaretIndex = caret + lead.Length + 1;
        UpdateMentionStrip();
    }

    /// <summary>Writes the chosen target's token in place of the <c>@</c> query.</summary>
    [RelayCommand]
    private void InsertMention(ConversationMentionTarget? target)
    {
        if (target is null) return;
        var text = PromptText;
        var caret = Math.Clamp(_mentionCaret, 0, text.Length);
        var range = MentionText.FindQuery(text, caret, _mentionSpans) is { } query ? (query.Start, query.End) : (caret, caret);
        var label = MentionText.BuildLabel(target.Name, target.IsSession ? target.Detail : null, target.Kind, target.TargetId, _draftMentions);
        if (!_draftMentions.Any(m => m.Kind == target.Kind && m.TargetId == target.TargetId))
        {
            _draftMentions.Add(new MentionToken(target.Kind, target.TargetId, label, target.AgentId));
            PublishMentions();
        }
        var inserted = MentionText.InsertToken(text, range.Item1, range.Item2, label);
        CloseMentionStrip();
        PromptText = inserted.Text;
        PromptCaretIndex = inserted.Caret;
    }

    private void UpdateMentionStrip()
    {
        if (!SupportsMentions || MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans) is not { } query)
        {
            CloseMentionStrip();
            return;
        }
        if (_mentionTargets.Count == 0 || DateTime.UtcNow - _mentionTargetsAt > MentionTargetsLifetime)
        {
            // One list per few seconds, filtered here while typing: no round trip per keystroke.
            _mentionFetch ??= FetchMentionTargetsAsync();
            if (_mentionTargets.Count == 0) return;
        }
        FilterMentionSuggestions(query.Query);
    }

    private async Task FetchMentionTargetsAsync()
    {
        try
        {
            if (_conversation is not { } conversation) return;
            _mentionTargets = await conversation.ListMentionTargetsAsync("", _lifetime.Token);
            _mentionTargetsAt = DateTime.UtcNow;
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // No list this time: the strip stays closed and plain text still sends.
        }
        finally
        {
            _mentionFetch = null;
        }
        if (!_disposed && _mentionTargets.Count > 0 && MentionText.FindQuery(PromptText, _mentionCaret, _mentionSpans) is { } query)
        {
            FilterMentionSuggestions(query.Query);
        }
    }

    private void FilterMentionSuggestions(string query)
    {
        MentionSuggestions.Clear();
        foreach (var target in _mentionTargets)
        {
            if (query.Length == 0
                || target.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (target.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                || target.TargetId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (target.AgentId?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
            {
                MentionSuggestions.Add(target);
                if (MentionSuggestions.Count >= 12) break;
            }
        }
        IsMentionStripOpen = MentionSuggestions.Count > 0;
    }

    private void CloseMentionStrip()
    {
        IsMentionStripOpen = false;
        if (MentionSuggestions.Count > 0) MentionSuggestions.Clear();
    }

    private void PublishMentions()
    {
        MentionTokens = _draftMentions.ToArray();
        OnPropertyChanged(nameof(MentionTokens));
        _mentionSpans = MentionText.Scan(PromptText, _draftMentions);
    }

    private void ClearMentions()
    {
        if (_draftMentions.Count == 0) return;
        _draftMentions.Clear();
        PublishMentions();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_conversation is null) return;
        try
        {
            await _conversation.CancelAsync(_lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task RespondAsync(ConversationPermissionOption? option)
    {
        if (_conversation is null || option is null || !option.Card.IsOpen) return;
        var card = option.Card;
        card.IsAnswering = true;
        try
        {
            await _conversation.RespondAsync(card, option.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            card.IsAnswering = false;
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            card.IsAnswering = false;
        }
    }

    [RelayCommand]
    private static void ToggleChoice(ConversationChoice? choice)
    {
        choice?.IsSelected = !choice.IsSelected;
    }

    [RelayCommand]
    private async Task SubmitQuestionAsync(ConversationQuestionEntry? card)
    {
        if (_conversation is null || card is null || !card.IsOpen) return;
        var answers = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var freeText = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in card.Fields)
        {
            IReadOnlyList<string> picked = [.. field.Choices.Where(choice => choice.IsSelected).Select(choice => choice.Id)];
            if (picked.Count > 0) answers[field.Id] = picked;
            if (field.AllowFreeText && !string.IsNullOrWhiteSpace(field.FreeText)) freeText[field.Id] = field.FreeText.Trim();
        }
        card.IsAnswering = true;
        try
        {
            await _conversation.AnswerAsync(card, answers, freeText, _lifetime.Token);
        }
        catch (IOException e)
        {
            card.IsAnswering = false;
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
            card.IsAnswering = false;
        }
    }

    [RelayCommand]
    private static void ToggleWork(ConversationAssistantEntry? entry)
    {
        if (entry is { CanExpandWork: true }) entry.IsWorkExpanded = !entry.IsWorkExpanded;
    }

    [RelayCommand]
    private static void ToggleWorkStep(ConversationWorkStep? step)
    {
        if (step is { CanExpand: true }) step.IsExpanded = !step.IsExpanded;
    }

    [RelayCommand]
    private static void ToggleThought(ConversationAssistantEntry? entry)
    {
        entry?.IsThoughtExpanded = !entry.IsThoughtExpanded;
    }

    [RelayCommand]
    private static void ToggleTool(ConversationTool? tool)
    {
        if (tool is { HasDetails: true }) tool.IsExpanded = !tool.IsExpanded;
    }

    [RelayCommand]
    private void ToggleTaskList()
    {
        if (!HasTasks) return;
        IsTaskListExpanded = !IsTaskListExpanded;
        if (IsTaskListExpanded && IsQueueExpanded) IsQueueExpanded = false;
    }

    [RelayCommand]
    private void ToggleQueueExpanded()
    {
        if (!HasQueued) return;
        IsQueueExpanded = !IsQueueExpanded;
        if (IsQueueExpanded && IsTaskListExpanded) IsTaskListExpanded = false;
    }

    [RelayCommand]
    private async Task SendQueuedNowAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.SendNow, item.Id, _lifetime.Token);
            ScrollToBottomRequested?.Invoke();
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task MoveQueuedUpAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null || !item.CanMoveUp) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.MoveUp, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task MoveQueuedDownAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null || !item.CanMoveDown) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.MoveDown, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task EditQueuedAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        var text = item.Text;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Remove, item.Id, _lifetime.Token);
            if (!string.IsNullOrWhiteSpace(text))
            {
                PromptText = string.IsNullOrWhiteSpace(PromptText) ? text : $"{PromptText.TrimEnd()}\n{text}";
                PromptCaretIndex = PromptText.Length;
            }
            IsQueueExpanded = false;
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task RemoveQueuedAsync(ConversationQueuedPrompt? item)
    {
        if (_conversation is null || item is null) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Remove, item.Id, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    [RelayCommand]
    private async Task ClearQueuedAsync()
    {
        if (_conversation is null || !HasQueued) return;
        try
        {
            await _conversation.ManageQueueAsync(AcpQueueActions.Clear, null, _lifetime.Token);
            IsQueueExpanded = false;
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    internal void CollapseTaskList()
    {
        if (IsTaskListExpanded) IsTaskListExpanded = false;
    }

    [RelayCommand]
    private void OpenComposerSettings()
    {
        ModelSearchQuery = "";
        SyncComposerSheetState();
        if (!IsComposerSettingsOpen) IsComposerSettingsOpen = true;
        else RebuildFilteredModels();
    }

    [RelayCommand]
    private async Task SelectModelRowAsync(ComposerModelRowViewModel? row)
    {
        if (row is null) return;
        await SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Model, row.Id));
        SyncComposerSheetState();
    }

    [RelayCommand]
    private async Task ResetModeAsync()
    {
        if (Composer.Modes.Count == 0) return;
        await SelectOptionAsync(new ConversationOptionChoice(ConversationOptionKind.Mode, Composer.Modes[0].Id));
    }

    [RelayCommand]
    private void OpenModelPicker() => RequestPicker(ConversationOptionKind.Model, MobileLangResourceKind.ConversationModel);

    [RelayCommand]
    private void OpenModePicker() => RequestPicker(ConversationOptionKind.Mode, MobileLangResourceKind.ConversationMode);

    [RelayCommand]
    private void OpenEffortPicker() => RequestPicker(ConversationOptionKind.Effort, MobileLangResourceKind.ConversationEffort);

    [RelayCommand]
    private async Task SelectOptionAsync(ConversationOptionChoice? choice)
    {
        if (_conversation is null || choice is null) return;
        try
        {
            await _conversation.SetOptionAsync(choice.Kind, choice.Value, _lifetime.Token);
        }
        catch (IOException e)
        {
            Actions.ShowNotice(e.Message);
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        MobileHost.Backgrounded -= OnAppBackgrounded;
        MobileHost.Foregrounded -= OnAppForegrounded;
        _workspace.ResumingChanged -= OnWorkspaceResumingChanged;
        Voice.PropertyChanged -= OnVoicePropertyChanged;
        Voice.Dispose();
        StopStatusPhraseTimer();
        _lifetime.Cancel();
        _lifetime.Dispose();
        PendingAttachments.CollectionChanged -= OnPendingAttachmentsChanged;
        Quotes.CollectionChanged -= OnQuotesChanged;
        Session.PropertyChanged -= OnSessionChanged;
        WorkspaceMenu.Dispose();
        DetachConversation();
    }

    private async Task OpenAsync()
    {
        if (_isOpening || _disposed) return;
        _isOpening = true;
        _openError = null;
        NotifyState();
        try
        {
            var opened = await _workspace.OpenConversationAsync(Session, _lifetime.Token);
            if (_disposed)
            {
                opened.Dispose();
                return;
            }
            AttachConversation(opened);
        }
        catch (IOException e)
        {
            if (!_disposed)
            {
                _openError = e.Message;
                Actions.ShowNotice(e.Message);
                NotifyState();
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            _isOpening = false;
        }
    }

    private void AttachConversation(RemoteConversation conversation)
    {
        DetachConversation();
        _conversation = conversation;
        _openError = null;
        _visibleTailLimit = InitialVisibleEntries;
        Entries = conversation.Entries;
        Tasks = conversation.Tasks;
        QueuedPrompts = conversation.QueuedPrompts;
        Composer = conversation.Composer;
        SyncDisplayedEntries();
        conversation.PropertyChanged += OnConversationChanged;
        conversation.Entries.CollectionChanged += OnEntriesChanged;
        conversation.Tasks.CollectionChanged += OnTasksChanged;
        conversation.QueuedPrompts.CollectionChanged += OnQueuedPromptsChanged;
        conversation.Composer.PropertyChanged += OnComposerChanged;
        WatchTasks();
        OnPropertyChanged(nameof(Conversation));
        NotifyState();
        SyncComposerSheetState();
        NotifyTaskState();
        NotifyQueueState();
        ScrollToBottomRequested?.Invoke();
    }

    private void DetachConversation()
    {
        if (_conversation is null) return;
        _conversation.PropertyChanged -= OnConversationChanged;
        _conversation.Entries.CollectionChanged -= OnEntriesChanged;
        _conversation.Tasks.CollectionChanged -= OnTasksChanged;
        _conversation.QueuedPrompts.CollectionChanged -= OnQueuedPromptsChanged;
        _conversation.Composer.PropertyChanged -= OnComposerChanged;
        ClearWatchedTasks();
        _conversation.Dispose();
        _conversation = null;
        if (DisplayedEntries.Count > 0) DisplayedEntries.Clear();
        NotifyWindowState();
    }

    private void RequestPicker(ConversationOptionKind kind, MobileLangResourceKind title)
    {
        var (options, current) = Composer.Of(kind);
        if (options.Count == 0) return;
        OptionPickerRequested?.Invoke(kind, Text(title), options, current);
    }

    private void OnConversationChanged(object? sender, PropertyChangedEventArgs e)
    {
        NotifyState();
        if (e.PropertyName is nameof(RemoteConversation.State) or nameof(RemoteConversation.ErrorText))
        {
            TimelineChanged?.Invoke();
        }
    }

    private void OnEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } && Entries.Count > _visibleTailLimit)
        {
            // Keep already-mounted earlier entries stable while new messages stream in at the tail.
            _visibleTailLimit += e.NewItems.Count;
        }
        SyncDisplayedEntries();
        OnPropertyChanged(nameof(IsEmpty));
        TimelineChanged?.Invoke();
    }

    private void SyncDisplayedEntries()
    {
        var total = Entries.Count;
        var limit = Math.Max(InitialVisibleEntries, _visibleTailLimit);
        var start = Math.Max(0, total - limit);
        var target = new List<ConversationEntry>(total - start);
        for (var i = start; i < total; i++)
        {
            target.Add(Entries[i]);
        }
        MobileCollectionSync.SyncByReference(DisplayedEntries, target);
        NotifyWindowState();
    }

    private void NotifyWindowState()
    {
        OnPropertyChanged(nameof(HiddenEarlierCount));
        OnPropertyChanged(nameof(HasHiddenEarlier));
        OnPropertyChanged(nameof(ShowEarlierServerNotice));
        OnPropertyChanged(nameof(LoadEarlierVisibleText));
    }

    private void OnTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        WatchTasks();
        if (!HasTasks && IsTaskListExpanded) IsTaskListExpanded = false;
        NotifyTaskState();
    }

    private void OnQueuedPromptsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!HasQueued && IsQueueExpanded) IsQueueExpanded = false;
        NotifyQueueState();
    }

    private void NotifyQueueState()
    {
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(HasQueuedDetails));
        OnPropertyChanged(nameof(ShowQueueLegacyHint));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(QueuedText));
    }

    private void OnTaskPropertyChanged(object? sender, PropertyChangedEventArgs e) => NotifyTaskState();

    private void WatchTasks()
    {
        var current = Tasks.ToHashSet();
        foreach (var gone in _watchedTasks.Where(t => !current.Contains(t)).ToList())
        {
            gone.PropertyChanged -= OnTaskPropertyChanged;
            _watchedTasks.Remove(gone);
        }
        foreach (var task in current)
        {
            if (_watchedTasks.Add(task)) task.PropertyChanged += OnTaskPropertyChanged;
        }
    }

    private void ClearWatchedTasks()
    {
        foreach (var task in _watchedTasks) task.PropertyChanged -= OnTaskPropertyChanged;
        _watchedTasks.Clear();
    }

    private void NotifyTaskState()
    {
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(HasRunningTasks));
        OnPropertyChanged(nameof(HasFailedTasks));
        OnPropertyChanged(nameof(IsAllTasksCompleted));
        OnPropertyChanged(nameof(IsTasksIdlePending));
        OnPropertyChanged(nameof(TaskProgressPercent));
        OnPropertyChanged(nameof(TaskRatioText));
        OnPropertyChanged(nameof(TaskTrayHeadline));
    }

    private void OnComposerChanged(object? sender, PropertyChangedEventArgs e) => SyncComposerSheetState();

    private void OnVoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VoiceComposerViewModel.IsVoiceMode))
        {
            if (Voice.IsVoiceMode) IsExpandedComposerOpen = false;
            OnPropertyChanged(nameof(ShowInlineModelTrigger));
            OnPropertyChanged(nameof(IsPromptMultiline));
        }
        else if (e.PropertyName == nameof(VoiceComposerViewModel.IsSupported))
        {
            OnPropertyChanged(nameof(CanOpenPlusMenu));
            OnPropertyChanged(nameof(IsPlusButtonEnabled));
        }
    }

    private void SyncComposerSheetState()
    {
        _syncingComposerSheet = true;
        try
        {
            if (Composer.Efforts.Count > 0)
            {
                var idx = 0;
                for (var i = 0; i < Composer.Efforts.Count; i++)
                {
                    if (string.Equals(Composer.Efforts[i].Id, Composer.Effort, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                EffortSliderIndex = idx;
            }
            else
            {
                EffortSliderIndex = 0;
            }

            if (Composer.Modes.Count > 0)
            {
                var idx = 0;
                for (var i = 0; i < Composer.Modes.Count; i++)
                {
                    if (string.Equals(Composer.Modes[i].Id, Composer.Mode, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                SelectedModeIndex = idx;
            }
            else
            {
                SelectedModeIndex = -1;
            }
        }
        finally
        {
            _syncingComposerSheet = false;
        }

        if (IsComposerSettingsOpen) RebuildFilteredModels();
        OnPropertyChanged(nameof(ShowComposerTopRow));
        OnPropertyChanged(nameof(SelectedModelIconKey));
        OnPropertyChanged(nameof(CompactModelLabel));
        OnPropertyChanged(nameof(CompactEffortLabel));
        OnPropertyChanged(nameof(HasCompactEffortLabel));
        OnPropertyChanged(nameof(HasActiveModeBadge));
        OnPropertyChanged(nameof(ShowInlineModelTrigger));
        OnPropertyChanged(nameof(ShowModelSearch));
        OnPropertyChanged(nameof(EffortSliderMaximum));
        OnPropertyChanged(nameof(ModeOptionLabels));
        OnPropertyChanged(nameof(EffortSliderHint));
        ComposerOptionsSynced?.Invoke();
    }

    private void RebuildFilteredModels()
    {
        var query = ModelSearchQuery.Trim();
        var currentId = Composer.Model ?? Composer.Models.FirstOrDefault()?.Id;
        FilteredModelItems.Clear();
        foreach (var option in Composer.Models)
        {
            if (query.Length > 0
                && !option.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !option.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && (option.Detail is null || !option.Detail.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var iconKey = ModelIcons.KeyFor(option.Id, option.Label, option.Detail, Session.AgentId);
            FilteredModelItems.Add(new ComposerModelRowViewModel(
                option.Id,
                option.Label,
                option.Detail,
                iconKey,
                string.Equals(option.Id, currentId, StringComparison.Ordinal)));
        }
    }

    private static string FormatCompactModelName(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var trimmed = label.Trim();
        // Strip verbose vendor prefixes so narrow mobile inline pills read cleanly like "4 Neon" / "Opus 4.6".
        ReadOnlySpan<string> prefixes = ["Gemini ", "Claude ", "OpenAI ", "Anthropic ", "DeepSeek "];
        foreach (var prefix in prefixes)
        {
            if (trimmed.Length > prefix.Length + 2 && trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed[prefix.Length..].TrimStart();
                break;
            }
        }
        var paren = trimmed.IndexOf('(');
        if (paren > 3) trimmed = trimmed[..paren].TrimEnd();
        return trimmed;
    }

    private void OnSessionChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RemoteSession.Title):
                OnPropertyChanged(nameof(Title));
                break;
            case nameof(RemoteSession.WorkspaceBranch):
                OnPropertyChanged(nameof(Location));
                break;
        }
    }

    private void NotifyState()
    {
        OnPropertyChanged(nameof(IsLoaded));
        OnPropertyChanged(nameof(SupportsMentions));
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(IsWaiting));
        OnPropertyChanged(nameof(IsError));
        OnPropertyChanged(nameof(ShowSpinner));
        OnPropertyChanged(nameof(StatusDetail));
        OnPropertyChanged(nameof(HasStatusPill));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(HasEarlier));
        OnPropertyChanged(nameof(ShowEarlierServerNotice));
        OnPropertyChanged(nameof(LoadingHeadline));
        OnPropertyChanged(nameof(ShowInitialLoading));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueued));
        OnPropertyChanged(nameof(HasQueuedDetails));
        OnPropertyChanged(nameof(ShowQueueLegacyHint));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(QueuedText));
        if (!HasQueued && IsQueueExpanded) IsQueueExpanded = false;
        OnPropertyChanged(nameof(CanAttach));
        OnPropertyChanged(nameof(CanOpenPlusMenu));
        OnPropertyChanged(nameof(IsPlusButtonEnabled));
        OnPropertyChanged(nameof(CanStop));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(ShowComposerStop));
        OnPropertyChanged(nameof(ShowComposerSend));
        OnPropertyChanged(nameof(CanSendNow));
        WorkspaceMenu.UpdateLiveStatus(IsWorking, IsWaiting, IsError, ShowSpinner, HasStatusPill ? StatusText : null);
        EnsureStatusPhraseTimer();
    }

    private void OnAppBackgrounded() => Dispatcher.UIThread.Post(() =>
    {
        StopStatusPhraseTimer();
        // A call came in or the app was left mid-sentence: nothing half-heard goes anywhere.
        Voice.Abort();
    });

    private void OnAppForegrounded() => Dispatcher.UIThread.Post(EnsureStatusPhraseTimer);

    private void OnWorkspaceResumingChanged(bool resuming) => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed) IsResuming = resuming;
    });

    private void EnsureStatusPhraseTimer()
    {
        if (_disposed || Application.Current is null || !Dispatcher.UIThread.CheckAccess()) return;
        var need = IsWorking && !MobileHost.IsBackgrounded;
        if (need && _statusPhraseTimer is null)
        {
            _statusPhraseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _statusPhraseTimer.Tick += OnStatusPhraseTick;
            _statusPhraseTimer.Start();
        }
        else if (!need && _statusPhraseTimer is not null)
        {
            StopStatusPhraseTimer();
        }
    }

    private void StopStatusPhraseTimer()
    {
        if (_statusPhraseTimer is null) return;
        _statusPhraseTimer.Stop();
        _statusPhraseTimer.Tick -= OnStatusPhraseTick;
        _statusPhraseTimer = null;
    }

    private void OnStatusPhraseTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsWorking)
        {
            StopStatusPhraseTimer();
            return;
        }
        for (var i = Entries.Count - 1; i >= 0; i--)
        {
            if (Entries[i] is ConversationAssistantEntry { IsStreaming: true } active)
            {
                active.AdvanceLiveStatus();
                break;
            }
        }
    }

    private static string LinkName(HostLink link) => Text(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });

    private static string Text(MobileLangResourceKind kind) => MobileLangResources.Get(kind);
}
