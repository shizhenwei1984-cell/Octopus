using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Sessions;
using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Common.Mentions;
using Octopus.App.Explorer.Subagent;
using Octopus.App.Files;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Sidebar;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Platform;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>Connection & turn lifecycle state of an ACP GUI tab.</summary>
public enum AgentGuiState
{
    Connecting,
    Ready,
    Working,
    Waiting,
    Disconnected,
    Error,
}

/// <summary>A queued follow-up prompt waiting for dispatch in the ACP GUI queue tray.</summary>
public sealed partial class QueuedPrompt : ObservableObject
{
    private readonly Func<QueuedPrompt, Task>? _onSendNow;
    private readonly Action<QueuedPrompt>? _onEdit;
    private readonly Action<QueuedPrompt>? _onMoveUp;
    private readonly Action<QueuedPrompt>? _onMoveDown;
    private readonly Action<QueuedPrompt>? _onRemove;

    public QueuedPrompt(
        string text,
        IReadOnlyList<AcpPromptAttachment> attachments,
        Func<QueuedPrompt, Task>? onSendNow = null,
        Action<QueuedPrompt>? onEdit = null,
        Action<QueuedPrompt>? onMoveUp = null,
        Action<QueuedPrompt>? onMoveDown = null,
        Action<QueuedPrompt>? onRemove = null,
        string? collabThreadId = null,
        string? collabTaskId = null,
        string? collabDeliveryId = null,
        bool collabExpectReply = false,
        bool isTransferredSteering = false,
        string? collabCallerLabel = null,
        string? collabCallerDevice = null)
    {
        Text = text;
        Attachments = attachments;
        CollabThreadId = collabThreadId;
        CollabTaskId = collabTaskId;
        CollabDeliveryId = collabDeliveryId;
        CollabExpectReply = collabExpectReply;
        CollabCallerLabel = collabCallerLabel;
        CollabCallerDevice = collabCallerDevice;
        IsTransferredSteering = isTransferredSteering;
        _onSendNow = onSendNow;
        _onEdit = onEdit;
        _onMoveUp = onMoveUp;
        _onMoveDown = onMoveDown;
        _onRemove = onRemove;
    }

    public string Text { get; }
    public IReadOnlyList<AcpPromptAttachment> Attachments { get; }
    public string? CollabThreadId { get; }
    public string? CollabTaskId { get; }
    public string? CollabDeliveryId { get; }
    public bool CollabExpectReply { get; }
    public bool IsTransferredSteering { get; }
    /// <summary>Display label of the collaborating session that sent this prompt, if known.</summary>
    public string? CollabCallerLabel { get; }
    /// <summary>Authenticated device name that delivered this prompt, captured when it arrived.</summary>
    public string? CollabCallerDevice { get; }
    public bool HasCollabIdentity =>
        !string.IsNullOrWhiteSpace(CollabThreadId)
        || !string.IsNullOrWhiteSpace(CollabTaskId)
        || !string.IsNullOrWhiteSpace(CollabDeliveryId);
    public CollabTurnRef? CollabTurn => HasCollabIdentity
        ? new CollabTurnRef(CollabThreadId, CollabTaskId, CollabDeliveryId,
            CallerLabel: CollabCallerLabel, CallerDevice: CollabCallerDevice)
        : null;

    [ObservableProperty] public partial int Position { get; set; } = 1;
    [ObservableProperty] public partial bool CanMoveUp { get; set; }
    [ObservableProperty] public partial bool CanMoveDown { get; set; }

    public string PositionText => Position.ToString();
    public bool IsNext => Position == 1;
    public int AttachmentCount => Attachments.Count;
    public bool HasAttachments => Attachments.Count > 0;
    public LucideIconKind AttachmentIcon => Attachments.Count > 0 && Attachments.All(a => a.Kind == "image")
        ? LucideIconKind.Image
        : LucideIconKind.FileText;

    public string PreviewText
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Text))
            {
                return CollapseWhitespace(Text);
            }
            if (Attachments.Count > 0)
            {
                return string.Join(", ", Attachments.Select(AttachmentName));
            }
            return "";
        }
    }

    public string FullTooltip
    {
        get
        {
            var body = Text.Length > 800 ? Text[..800] + "…" : Text;
            if (Attachments.Count == 0) return body;
            var names = string.Join(", ", Attachments.Select(AttachmentName));
            return string.IsNullOrWhiteSpace(body) ? names : $"{body}\n[{names}]";
        }
    }

    public string AttachmentTooltip =>
        string.Join("\n", Attachments.Select(AttachmentName));

    partial void OnPositionChanged(int value)
    {
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(IsNext));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SendNowAsync() => _onSendNow?.Invoke(this) ?? Task.CompletedTask;

    [RelayCommand]
    private void Edit() => _onEdit?.Invoke(this);

    [RelayCommand]
    private void MoveUp() => _onMoveUp?.Invoke(this);

    [RelayCommand]
    private void MoveDown() => _onMoveDown?.Invoke(this);

    [RelayCommand]
    private void Remove() => _onRemove?.Invoke(this);

    private static string AttachmentName(AcpPromptAttachment attachment) =>
        string.IsNullOrWhiteSpace(attachment.DisplayName) ? Path.GetFileName(attachment.Path) : attachment.DisplayName;

    private static string CollapseWhitespace(string value)
    {
        var sb = new StringBuilder(Math.Min(value.Length, 200));
        var prevSpace = false;
        foreach (var ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }
            if (sb.Length >= 200)
            {
                sb.Append('…');
                break;
            }
        }
        return sb.ToString();
    }
}

/// <summary>
/// ViewModel for an ACP Agent GUI tab with Scheme D orchestration (Live Workflow Swimlane, Floating HUD Capsules,
/// Slide-Over SubAgent Drawer, persistent Background Bash tracking) and Bash Style 2 (output-first + script modal).
/// </summary>
public sealed partial class AgentGuiTabViewModel : ObservableObject, IRecipient<FocusSubagentRequested>, ICollabSessionBridge, IDisposable
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp",
    };

    private static readonly HashSet<string> FileWriteToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "write", "write_file", "create_file", "write_to_file", "create_text_file", "new_file",
    };

    private static readonly HashSet<string> FileEditToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "edit", "edit_file", "multiedit", "multi_edit", "notebookedit", "replace_file_content",
        "multi_replace_file_content", "apply_patch", "str_replace_editor", "str_replace_based_edit_tool",
        "patch_file", "update_file",
    };

    private static readonly HashSet<string> FileDeleteToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "delete", "delete_file", "remove_file", "rm_file",
    };

    private static readonly string[] FilePathInputPropertyNames =
    [
        "file_path", "path", "TargetFile", "AbsolutePath", "Path", "target_path", "destination",
    ];

    private static readonly string[] FileContentInputPropertyNames =
    [
        "content", "Content", "CodeContent", "text", "new_content",
    ];

    private static readonly ConcurrentDictionary<string, WeakReference<AgentGuiTabViewModel>> ActiveTabModels = new(StringComparer.Ordinal);

    private sealed record RecordedFileImpact(
        string NormalizedKey,
        string FullPath,
        string RelativePath,
        string Status,
        int AddedLines,
        int RemovedLines,
        string AgentLabel,
        string? AgentId,
        long Sequence,
        string? OriginalText = null,
        string? ModifiedText = null);

    private sealed record OrchestrationSnapshot(
        bool HasWorkflowTasks,
        bool HasSubagents,
        bool HasBackgroundShells,
        bool HasCollabTrayItems,
        bool HasActivityTray,
        bool IsSingleBackgroundShell,
        bool IsMultiActivityTray,
        BackgroundBashViewModel? SingleBackgroundShell,
        bool ShowCollapsedSingleShellActions,
        bool ShowCollapsedSingleShellStop,
        bool HasRunningSubagents,
        bool HasRunningBackgroundShells,
        bool HasRunningWorkflowTasks,
        bool HasRunningCollabItems,
        bool HasWaitingCollabItems,
        bool HasFailedWorkflowTasks,
        bool ShowSpinnerInActivityHeader,
        bool ShowRunningBashDotOnly,
        bool HasFailedBackgroundShell,
        bool HasRunningActivity,
        bool HasWaitingActivity,
        bool HasFailedActivity,
        bool HasCompletedActivity,
        bool HasExpandedBackgroundShellLogs,
        bool IsOnlyWorkflowTasks,
        bool ShowCollabSectionHeader,
        bool ShowWorkflowTasksSectionHeader,
        bool IsWorkflowTasksListVisible,
        double WorkflowProgressPercent,
        bool IsAllWorkflowTasksCompleted,
        string WorkflowProgressRatioText,
        string? ActiveWorkflowTaskTitle,
        bool ShowCollapsedActiveTaskPreview,
        bool ShowMultiHeaderSummary,
        string ActivityTrayTitle,
        string ActivityTraySummary,
        string WorkflowTasksSummaryText);

    private const int MaxMentionSuggestions = 20;
    private const int MinFileMentionSuggestions = 12;
    private const int StreamFlushIntervalMs = 33;
    private const int TurnStreamingThrottleMs = 200;
    /// <summary>Maximum fallback diff text characters retained per impacted file (16K chars = 32 KB UTF-16, well below the 85 KB LOH threshold).</summary>
    private const int MaxRetainedImpactTextChars = 16 * 1024;
    /// <summary>Total fallback diff text characters retained across all impacted files in a single tab (~512 KB UTF-16).</summary>
    private const int MaxTotalRetainedImpactTextChars = 256 * 1024;

    private enum QueuedUiEventKind
    {
        TextDelta,
        RuntimeEvent,
        BarrierAction,
    }

    private sealed class QueuedUiEvent
    {
        public QueuedUiEventKind Kind;
        public long TurnEpoch;
        public string? Channel;
        public string? MessageId;
        public string? SessionId;
        public StringBuilder? TextBuffer;
        public AcpRuntimeEvent? RuntimeEvent;
        public Action? BarrierAction;
    }

    private readonly Project _project;
    private readonly ProjectItem _item;
    private readonly AgentDefinition _definition;
    private readonly ISettingsStore _settings;
    private readonly IAgentScanner _scanner;
    private readonly IAgentCommandCompiler _compiler;
    private readonly AcpLaunchResolver _launchResolver;
    private readonly IAcpSessionFactory _sessionFactory;
    private readonly AcpDialectRegistry _dialects;
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IPickerService? _pickers;
    private readonly IItemActivityService? _activity;
    private readonly IAgentAccountService? _accounts;
    private readonly Octopus.Agents.Providers.IAgentBackendResolver? _backends;
    private LaunchedSessionEvidence? _launchedEvidence;
    private readonly Func<IWorkspaceCommands?>? _workspaceCommands;
    private readonly ISubagentService? _subagents;
    private readonly IModelDiscovery? _modelDiscovery;
    private readonly IFileOpener? _fileOpener;
    private readonly IBotService? _bots;
    private readonly BotScheduleMcpServer? _botScheduleMcp;
    private readonly ICollabCoordinator? _collab;
    private IDisposable? _collabSub;
    private readonly object _collabRefreshGate = new();
    private bool _collabRefreshScheduled;
    private bool _collabTopologyDirty;
    private readonly HashSet<string> _collabActivityDirtyIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collabTitleDirtyIds = new(StringComparer.Ordinal);
    private readonly object _ownedCollabGate = new();
    private readonly HashSet<string> _ownedCollabDeliveryIds = new(StringComparer.Ordinal);
    private CollabTurnRef? _activeCollabTurn;
    private bool _activeCollabExpectReply;
    private bool _activeCollabTransferred;
    private CollabTurnRef? _draftCollabTurn;
    private bool _draftCollabExpectReply;
    private bool _populatingDraftCollab;
    private readonly IWorkspaceFileIndex _workspaceFileIndex;
    private readonly Action _onWorkspaceFilesRefreshed;
    private readonly Dictionary<string, UrlElicitationCardItem> _urlElicitations = new(StringComparer.Ordinal);

    private readonly object _credentialLeaseGate = new();
    private long _credentialSessionGeneration;
    private IDisposable? _activeCollabLease;
    private IDisposable? _activeBotScheduleLease;
    private IDisposable? _activePluginMcpLease;
    private IReadOnlyList<string> _pluginLaunchInstructions = [];
    private IReadOnlyList<string> _pluginPromptSuffixes = [];
    private bool _pluginInstructionsApplied;
    private long _pluginContextQuerySeq;
    private Action<AcpRuntimeEvent>? _sessionEventHandler;
    private IAcpSession? _session;
    private AssistantTurnItem? _activeTurn;
    private string? _desiredModelId;
    private string? _desiredEffortId;
    private bool? _desiredFast;
    private string? _confirmedModelId;
    private bool _reconnectingForModel;
    private bool _hasSyncedInitialPreferences;
    private readonly Dictionary<string, SubagentRunViewModel> _subagentsById = new(StringComparer.Ordinal);
    /// <summary>Child session id → subagent card, for agents that run subagents in their own sessions (OpenCode). Written on the UI thread, read from event-pump threads.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SubagentRunViewModel> _subagentsByChildSession = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SubagentRunViewModel> _agySubagentsByConvId = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<AgySubagentSpawn> _agyUnmatchedSpawns = new();
    private readonly Dictionary<string, AgySubagentMessage> _agyBufferedMessages = new(StringComparer.OrdinalIgnoreCase);
    private string? _agyParentTranscriptPath;
    private long _agyParentTranscriptOffset;
    private bool _agyPolling;
    private bool _agyPollAgain;
    private bool _agyFinalizeOnRepoll;
    private Task? _agyPollTask;
    private string? _agyAppDataDirOverride;
    private readonly Dictionary<string, BackgroundBashViewModel> _shellsById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BackgroundBashViewModel> _shellsByTaskId = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _liveTickTimer;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _turnCts;
    private Task? _pumpTask;
    private TaskCompletionSource? _activeTurnSettled;
    private TaskCompletionSource? _cancellingTurn;
    private QueuedPrompt? _urgentPrompt;
    private bool _isTurnActive;
    private volatile bool _manualStopRequested;
    private string _lastFileFilterQuery = "";
    private readonly List<MentionToken> _draftMentions = [];
    private IReadOnlyList<MentionSpan> _mentionSpans = [];
    private int _caretForPickers;
    private int _lastInputLength;
    private readonly List<string> _promptHistory = [];
    private int _historyCursor = -1;
    private string _historyDraft = "";
    private bool _applyingHistory;
    private bool _initialPromptSent;
    private bool _titledFromPrompt;
    private bool _hasConnectedOnce;
    private volatile bool _acceptReplay;
    private readonly object _replayGate = new();
    private readonly List<AcpRuntimeEvent> _replayBuffer = [];
    private readonly object _streamGate = new();
    private List<QueuedUiEvent> _eventQueue = [];
    private List<QueuedUiEvent> _drainBuffer = [];
    private long _lastTurnStreamingTimestamp;
    private long _turnEpochSeq;
    private long _currentTurnEpoch;
    private long _cancelledTurnEpoch;
    private long _uiActiveTurnEpoch;
    private volatile bool _dropLateTurnEvents;
    private readonly object _fileImpactGate = new();
    private readonly Dictionary<string, List<RecordedFileImpact>> _localFileImpactsByToolId = new(StringComparer.Ordinal);
    /// <summary>Per-file fallback diff text snapshots (at most earliest OriginalText and latest ModifiedText per normalized path, never duplicated per tool call).</summary>
    private readonly Dictionary<string, (string? FirstOriginal, long FirstOriginalSeq, string? LastModified, long LastModifiedSeq)> _localImpactSnapshotsByKey = new(StringComparer.Ordinal);
    private int _retainedImpactTextChars;
    private readonly Dictionary<string, (string? OriginalText, string? ModifiedText)> _impactedDiffByKey = new(StringComparer.Ordinal);
    private long _fileImpactSequence;
    private int _lastImpactedCount;
    private int _lastImpactedAdded;
    private int _lastImpactedRemoved;
    private OrchestrationSnapshot? _lastOrchestrationSnapshot;
    private bool _delayedFlushScheduled;
    private bool _immediateFlushPosted;
    private bool _disposed;
    private readonly Octopus.Core.Usage.IUsageBudgetGuard? _budgetGuard;
    private readonly Octopus.Agents.Memory.IProjectMemoryService? _projectMemory;
    private readonly Octopus.Platform.IAppPaths? _appPaths;
    private readonly ISessionTelemetryService? _telemetry;
    private readonly PluginMcpServer? _pluginMcp;
    private readonly PluginAgentBridge? _pluginAgents;
    private readonly Octopus.Storage.ISessionStatsStore? _sessionStats;

    public AgentGuiTabViewModel(
        Project project,
        ProjectItem item,
        AgentDefinition definition,
        ISettingsStore settings,
        IAgentScanner scanner,
        IAgentCommandCompiler compiler,
        AcpLaunchResolver launchResolver,
        IAcpSessionFactory sessionFactory,
        AcpDialectRegistry dialects,
        IProjectService projects,
        IItemOpener opener,
        IPickerService? pickers = null,
        IItemActivityService? activity = null,
        IAgentAccountService? accounts = null,
        Func<IWorkspaceCommands?>? workspaceCommands = null,
        ISubagentService? subagents = null,
        IModelDiscovery? modelDiscovery = null,
        IFileOpener? fileOpener = null,
        IBotService? bots = null,
        ICollabCoordinator? collab = null,
        BotScheduleMcpServer? botScheduleMcp = null,
        IWorkspaceFileIndex? workspaceFileIndex = null,
        Octopus.Agents.Providers.IAgentBackendResolver? backends = null,
        Octopus.Agents.Memory.IProjectMemoryService? projectMemory = null,
        Octopus.Platform.IAppPaths? appPaths = null,
        ISessionTelemetryService? telemetry = null,
        PluginMcpServer? pluginMcp = null,
        PluginAgentBridge? pluginAgents = null,
        Octopus.Storage.ISessionStatsStore? sessionStats = null)
    {
        _project = project;
        _item = item;
        _definition = definition;
        _settings = settings;
        _scanner = scanner;
        _compiler = compiler;
        _launchResolver = launchResolver;
        _sessionFactory = sessionFactory;
        _dialects = dialects;
        _projects = projects;
        _opener = opener;
        _pickers = pickers;
        _activity = activity;
        _accounts = accounts;
        _backends = backends;
        _projectMemory = projectMemory;
        _appPaths = appPaths;
        if (appPaths is not null) AttachmentPreviewFiles.UseCacheDirectory(appPaths.CacheDirectory);
        _telemetry = telemetry;
        _pluginMcp = pluginMcp;
        _pluginAgents = pluginAgents;
        _sessionStats = sessionStats;
        _workspaceCommands = workspaceCommands;
        _subagents = subagents;
        _modelDiscovery = modelDiscovery;
        _fileOpener = fileOpener;
        _bots = bots;
        _collab = collab;
        _botScheduleMcp = botScheduleMcp;
        _workspaceFileIndex = workspaceFileIndex ?? WorkspaceFileIndex.Shared;
        _onWorkspaceFilesRefreshed = OnWorkspaceFilesRefreshed;

        var profile = settings.Current.Agents.ProfileOf(definition.Id);
        var effectivePerm = !string.IsNullOrWhiteSpace(item.Launch?.Permission)
            ? item.Launch!.Permission!
            : (compiler.ResolvePermission(definition, profile, settings.Current.Agents.DefaultPermission) ?? PermissionModes.Default);
        var dialect = dialects.Resolve(definition.Acp?.Dialect);

        _desiredModelId = item.Launch?.Model is not null
            ? NormalizeLaunchOption(item.Launch.Model)
            : NormalizeLaunchOption(profile.Model) ?? NormalizeLaunchOption(settings.Current.Agents.DefaultModel);
        _desiredEffortId = NormalizeLaunchOption(item.Launch?.Effort is not null ? item.Launch.Effort : profile.Effort);
        _desiredFast = item.Launch?.Fast ?? profile.Fast;

        Composer = new AgentComposerCapabilities(
            definition,
            dialect,
            effectivePerm,
            _desiredModelId,
            _desiredEffortId,
            _desiredFast,
            onModeChanged: ApplyModeAsync,
            onPermissionChanged: ApplyPermissionAsync,
            onModelChanged: ApplyModelAsync,
            onConfigSelectChanged: ApplyConfigSelectAsync,
            onConfigBoolChanged: ApplyConfigBoolAsync);

        WorkingDirectory = AgentLaunchPaths.EffectiveWorkingDirectory(project, item);
        WorkingDirectoryName = Path.GetFileName(WorkingDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(WorkingDirectoryName)) WorkingDirectoryName = WorkingDirectory;

        QuickPrompts =
        [
            AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptOverview),
            AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptDiff),
            AppLangResources.Get(AppLangResourceKind.AgentGuiQuickPromptTests),
        ];

        WeakReferenceMessenger.Default.Register(this);
        ActiveTabModels[_item.Id] = new WeakReference<AgentGuiTabViewModel>(this);
        if (_telemetry is not null)
        {
            _telemetry.RegisterSession(_item.Id, AgentId, AgentName, _desiredModelId);
            _telemetry.Changed += OnSessionTelemetryChanged;
            RefreshComposerFooterTelemetry();
        }
        ScriptPreview.PropertyChanged += OnScriptPreviewPropertyChanged;
        PlanPreview.PropertyChanged += OnPlanPreviewPropertyChanged;
        if (_collab is not null)
        {
            _collab.RegisterGuiSession(this);
            _collabSub = _collab.SubscribeItemChanges(_item.Id, OnCollabChanged);
            RefreshCollabTopology();
        }
        try { _budgetGuard = Octopus.App.Composition.AppHost.Services.GetService(typeof(Octopus.Core.Usage.IUsageBudgetGuard)) as Octopus.Core.Usage.IUsageBudgetGuard; } catch { }
        _budgetGuard?.Tripped += OnBudgetTripped;
        _projects.Changed += OnProjectsChanged;
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed || e.Kind != ProjectChangeKind.Projects || e.PreviousPath is null || !ReferenceEquals(e.Project, _project))
        {
            return;
        }
        var nextDir = AgentLaunchPaths.EffectiveWorkingDirectory(_project, _item);
        if (string.Equals(nextDir, WorkingDirectory, StringComparison.Ordinal))
        {
            return;
        }
        var nextName = Path.GetFileName(nextDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(nextName)) nextName = nextDir;
        _ = RunOnUiAsync(() =>
        {
            if (_disposed) return;
            WorkingDirectory = nextDir;
            WorkingDirectoryName = nextName;
            OnPropertyChanged(nameof(WorkingDirectory));
            OnPropertyChanged(nameof(WorkingDirectoryName));
            if (!string.IsNullOrWhiteSpace(nextDir))
            {
                _ = _workspaceFileIndex.WarmAsync(nextDir);
            }
        });
    }

    private void OnBudgetTripped(object? sender, Octopus.Core.Usage.UsageBudgetStatus status)
    {
        if (_disposed) return;
        var shouldStop = status.Action == Octopus.Core.Usage.UsageBudgetActions.PauseAllAgents
            || (status.Action == Octopus.Core.Usage.UsageBudgetActions.PauseBackgroundOnly && _activeCollabTurn is not null);
        if (!shouldStop) return;
        _ = RunOnUiAsync(() =>
        {
            ErrorBanner = status.SummaryReason;
            IsQueuePaused = true;
            if (_isTurnActive)
            {
                _ = RequestCancelActiveTurnAsync(isManualStop: false);
            }
        });
    }

    public ProjectItem Item => _item;
    public AgentDefinition Definition => _definition;
    public string AgentId => _definition.Id;
    public string AgentName => _definition.Name;
    public string WorkingDirectory { get; private set; }
    public string WorkingDirectoryName { get; private set; }
    public AgentComposerCapabilities Composer { get; }
    public IReadOnlyList<string> QuickPrompts { get; }

    public AgentTimelineCollection Timeline { get; } = new();
    public ObservableCollection<AttachmentChipViewModel> Attachments { get; } = [];
    /// <summary>Quoted text staged above the composer; goes out as quote blocks ahead of the typed prompt.</summary>
    public ObservableCollection<ComposerQuoteViewModel> Quotes { get; } = [];
    public ObservableCollection<SlashCommandSuggestion> FilteredCommands { get; } = [];
    public ObservableCollection<FileMentionSuggestion> FilteredFiles { get; } = [];
    public ObservableCollection<QueuedPrompt> QueuedPrompts { get; } = [];
    /// <summary>Claude Code / Antigravity workflow task entries rendered in the Docked Activity Tray.</summary>
    public ObservableCollection<WorkflowTaskViewModel> WorkflowTasks { get; } = [];
    /// <summary>SubAgents dispatched during this session (Docked Activity Tray, Slide-Over Drawer & Sidebar).</summary>
    public ObservableCollection<SubagentRunViewModel> Subagents { get; } = [];
    /// <summary>Persistent background Bash shells running or recently exited across turns.</summary>
    public ObservableCollection<BackgroundBashViewModel> BackgroundShells { get; } = [];
    /// <summary>Advertised ACP auth methods surfaced when authentication is required.</summary>
    public ObservableCollection<AuthMethodActionViewModel> AuthMethods { get; } = [];
    /// <summary>Saved ACP sessions fetched via <c>session/list</c>.</summary>
    public ObservableCollection<AcpSessionListEntryViewModel> RemoteSessions { get; } = [];
    /// <summary>Collaboration topology nodes (parent, self, direct spawned children, and peer negotiation threads).</summary>
    public ObservableCollection<CollabRibbonNodeViewModel> CollabRibbonNodes { get; } = [];
    /// <summary>Direct spawned child sessions and peer negotiation threads rendered inside the unified bottom Activity Tray.</summary>
    public ObservableCollection<CollabRibbonNodeViewModel> CollabTrayItems { get; } = [];
    /// <summary>Pending permission approval requests bubbled up from direct child agents spawned by this session.</summary>
    public ObservableCollection<CollabBubbledApprovalViewModel> BubbledApprovals { get; } = [];
    /// <summary>Modal viewer for collapsed multi-line Bash scripts (Bash Style 2).</summary>
    public ScriptPreviewViewModel ScriptPreview { get; } = new();
    /// <summary>Full-height Plan Document Reader modal overlay for Plan Mode / ExitPlanMode (#38).</summary>
    public PlanPreviewViewModel PlanPreview { get; } = new();
    /// <summary>Live deduplicated overview of files created, modified, or deleted in this session and its team (#51).</summary>
    public ObservableCollection<ImpactedFileItemViewModel> ImpactedFiles { get; } = [];

    [ObservableProperty] public partial bool IsImpactedFilesOpen { get; set; }

    public PlanPreviewViewModel? ActivePlanPreview => PlanPreview.IsOpen ? PlanPreview : null;
    public bool HasImpactedFiles => ImpactedFiles.Count > 0;
    public bool HasHeaderTelemetry => HasImpactedFiles || HasUsageStats;
    public bool HasHeaderTelemetrySeparator => HasImpactedFiles && HasUsageStats;
    public int ImpactedAddedTotal { get; private set; }
    public int ImpactedRemovedTotal { get; private set; }
    public bool HasImpactedAdded => ImpactedAddedTotal > 0;
    public bool HasImpactedRemoved => ImpactedRemovedTotal > 0;
    public string ImpactedAddedText => $"+{ImpactedAddedTotal}";
    public string ImpactedRemovedText => $"-{ImpactedRemovedTotal}";
    public string ImpactedFilesCountText => PluginText.Get(
        $"{ImpactedFiles.Count} 个文件",
        $"{ImpactedFiles.Count} {(ImpactedFiles.Count == 1 ? "file" : "files")}");
    public string ImpactedFilesSummaryText
    {
        get
        {
            if (ImpactedFiles.Count == 0) return "";
            var head = PluginText.Get(
                $"{ImpactedFiles.Count} 个文件变更",
                $"{ImpactedFiles.Count} {(ImpactedFiles.Count == 1 ? "file" : "files")} changed");
            return HasImpactedAdded || HasImpactedRemoved
                ? $"{head} +{ImpactedAddedTotal} -{ImpactedRemovedTotal}"
                : head;
        }
    }
    public string ImpactedFilesTooltip => ImpactedFilesSummaryText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCollabParent))]
    public partial CollabRibbonNodeViewModel? CollabParentNode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveCollabThread))]
    public partial CollabThreadPanelViewModel? ActiveCollabThread { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasComposerFooterTelemetry))]
    public partial string ComposerFooterTelemetryText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsComposerFooterStreaming { get; private set; }

    [ObservableProperty]
    public partial string ComposerFooterTelemetryTooltip { get; private set; } = "";

    public bool HasComposerFooterTelemetry => !string.IsNullOrWhiteSpace(ComposerFooterTelemetryText);
    public string ComposerFooterShortcutHint => OperatingSystem.IsMacOS()
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsMac)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterShortcutsOther);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RouteModeLabel))]
    public partial bool IsDirectRelayMode { get; set; }

    public bool HasCollabParent => CollabParentNode is not null;
    public bool HasCollabTopology => CollabRibbonNodes.Count > 0;
    public bool HasBubbledApprovals => BubbledApprovals.Count > 0;
    public bool HasActiveCollabThread => ActiveCollabThread is not null;
    /// <summary>True when the draft @-mentions at least one existing session (the direct-relay toggle applies).</summary>
    public bool HasSessionMention => _mentionSpans.Any(s => s.Token.Kind == "session");

    /// <summary>
    /// Session / agent mention tokens of the current draft, written inline in <see cref="InputText"/> (for example
    /// <c>让 @Codex（重构登录） 和 @Claude Code 一起处理</c>). Bound to the composer's <c>MentionEditing.Tokens</c>.
    /// </summary>
    public IReadOnlyList<MentionToken> MentionTokens { get; private set; } = [];

    /// <summary>The composer's caret, two-way bound so <c>@</c> queries and insertion follow the caret, not the text's end.</summary>
    [ObservableProperty] public partial int ComposerCaretIndex { get; set; }
    public string RouteModeLabel => AppLangResources.Get(
        IsDirectRelayMode ? AppLangResourceKind.CollabRouteDirectRelay : AppLangResourceKind.CollabRouteOrchestrate);

    [RelayCommand]
    private void ToggleRouteMode() => IsDirectRelayMode = !IsDirectRelayMode;

    // ICollabSessionBridge implementation
    string ICollabSessionBridge.ItemId => _item.Id;
    string ICollabSessionBridge.DisplayTitle => _item.DisplayTitle;
    bool ICollabSessionBridge.IsConnected => _session?.IsConnected == true;
    string? ICollabSessionBridge.CurrentStatusDetail => StatusDetail;
    string? ICollabSessionBridge.LaunchedAccountDirectory => ReadLaunchedEvidence()?.AccountDirectory;
    string? ICollabSessionBridge.LaunchedWorkingDirectory => ReadLaunchedEvidence()?.WorkingDirectory;
    string? ICollabSessionBridge.LaunchedAccountId => ReadLaunchedEvidence()?.AccountId;
    string? ICollabSessionBridge.LaunchedBackendRef => ReadLaunchedEvidence()?.BackendRef;
    CollabLaunchEvidence? ICollabSessionBridge.LaunchedEvidence => ReadLaunchedEvidence();
    bool ICollabSessionBridge.TracksActiveTurn => true;
    bool ICollabSessionBridge.HasActiveTurn => Volatile.Read(ref _isTurnActive);
    CollabTurnRef? ICollabSessionBridge.ActiveCollabTurn => Volatile.Read(ref _isTurnActive) ? Volatile.Read(ref _activeCollabTurn) : null;
    bool ICollabSessionBridge.TracksActiveDelivery => true;
    string? ICollabSessionBridge.ActiveTurnDeliveryId =>
        Volatile.Read(ref _isTurnActive) && Volatile.Read(ref _activeCollabTurn) is { } active
            ? active.DeliveryId
            : null;
    bool ICollabSessionBridge.SupportsExactDeliveryWithdrawal => true;

    void ICollabSessionBridge.NotifyDeferredTurnReady(CollabTurnRef turn) => SetUi(() =>
    {
        foreach (var item in Timeline.OfType<AssistantTurnItem>())
        {
            var correlation = item.CollabCorrelation;
            if (correlation is not { Deferred: true }) continue;
            if (!CollabDeliveryTracker.MatchesIdentity(
                    correlation.ThreadId, correlation.TaskId, correlation.DeliveryId,
                    turn.ThreadId, turn.TaskId, turn.DeliveryId))
            {
                continue;
            }
            item.SetCollabDeferred(false);
        }
    });

    private string? _activeOperationId;
    private readonly List<AgentGuiPendingApproval> _pendingApprovals = [];

    /// <summary>Raised when a prompt turn begins executing: (itemId, operationId).</summary>
    public event Action<string, string?>? TurnStarted;
    /// <summary>Raised as assistant text deltas flush during a turn: (itemId, operationId, currentMarkdown).</summary>
    public event Action<string, string?, string>? TurnStreaming;
    /// <summary>Raised when a prompt turn settles: (itemId, operationId, finalMarkdown, cancelled, error).</summary>
    public event Action<string, string?, string?, bool, string?>? TurnFinished;
    /// <summary>Raised when a permission/plan approval request awaits user action.</summary>
    public event Action<AgentGuiPendingApproval>? PermissionApprovalAdded;
    /// <summary>Raised when a permission/plan approval request is resolved or cancelled: (approvalId).</summary>
    public event Action<string>? PermissionApprovalCleared;

    public IReadOnlyList<AgentGuiPendingApproval> PendingApprovals
    {
        get
        {
            lock (_pendingApprovals)
            {
                return [.. _pendingApprovals];
            }
        }
    }

    public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default) =>
        DeliverCollabPromptAsync(new CollabDeliveryRequest(promptText, threadId, taskId), cancellationToken);

    public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(request.PromptText)) return false;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetUi(() =>
        {
            if (_disposed)
            {
                tcs.TrySetResult(false);
                return;
            }
            var accepted = _collab is not null
                ? _collab.TryAcceptCollabDelivery(_item.Id, request)
                : (request.ShouldCommit?.Invoke() ?? true);
            if (!accepted)
            {
                tcs.TrySetResult(false);
                return;
            }

            TrackOwnedCollabDelivery(request.DeliveryId);
            var trimmed = request.PromptText.Trim();
            if (!HasStarted)
            {
                // State starts at Connecting even before the view is ever attached; kick off the first connection now.
                EnqueuePrompt(trimmed, [], request.ThreadId, request.TaskId, request.DeliveryId, request.ExpectReply);
                EnsureStarted();
                tcs.TrySetResult(true);
                return;
            }
            if (State == AgentGuiState.Connecting)
            {
                EnqueuePrompt(trimmed, [], request.ThreadId, request.TaskId, request.DeliveryId, request.ExpectReply);
                tcs.TrySetResult(true);
                return;
            }
            if (_session is null || State is AgentGuiState.Disconnected or AgentGuiState.Error)
            {
                EnqueuePrompt(trimmed, [], request.ThreadId, request.TaskId, request.DeliveryId, request.ExpectReply);
                _ = ConnectAsync();
                tcs.TrySetResult(true);
                return;
            }
            if (_isTurnActive || IsTurnActive)
            {
                EnqueuePrompt(trimmed, [], request.ThreadId, request.TaskId, request.DeliveryId, request.ExpectReply);
                tcs.TrySetResult(true);
                return;
            }
            _ = StartPumpAsync(CreateQueuedPrompt(trimmed, [], request.ThreadId, request.TaskId, request.DeliveryId, request.ExpectReply));
            tcs.TrySetResult(true);
        });
        return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null) =>
        CancelQueuedCollabPrompts(new CollabTurnRef(threadId, taskId));

    public int CancelQueuedCollabPrompts(CollabTurnRef target)
    {
        if (_disposed || !target.HasIdentity) return 0;

        int RemoveMatching()
        {
            var removed = 0;
            for (var i = QueuedPrompts.Count - 1; i >= 0; i--)
            {
                var q = QueuedPrompts[i];
                if (CollabDeliveryTracker.MatchesIdentity(
                    q.CollabThreadId, q.CollabTaskId, q.CollabDeliveryId,
                    target.ThreadId, target.TaskId, target.DeliveryId))
                {
                    QueuedPrompts.RemoveAt(i);
                    ReleaseOwnedCollabDelivery(q.CollabDeliveryId);
                    removed++;
                }
            }
            if (_urgentPrompt is { } urgent
                && CollabDeliveryTracker.MatchesIdentity(
                    urgent.CollabThreadId, urgent.CollabTaskId, urgent.CollabDeliveryId,
                    target.ThreadId, target.TaskId, target.DeliveryId))
            {
                _urgentPrompt = null;
                ReleaseOwnedCollabDelivery(urgent.CollabDeliveryId);
                removed++;
            }
            if (_draftCollabTurn is { } draft
                && CollabDeliveryTracker.MatchesTurn(draft, target))
            {
                _draftCollabTurn = null;
                _draftCollabExpectReply = false;
                ReleaseOwnedCollabDelivery(draft.DeliveryId);
                removed++;
            }
            if (removed > 0)
            {
                RefreshQueueState();
            }
            return removed;
        }

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return RemoveMatching();
        }
        return Dispatcher.UIThread.Invoke(RemoveMatching);
    }

    private void TrackOwnedCollabDelivery(string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_ownedCollabGate)
        {
            _ownedCollabDeliveryIds.Add(deliveryId);
        }
    }

    private void ReleaseOwnedCollabDelivery(string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_ownedCollabGate)
        {
            _ownedCollabDeliveryIds.Remove(deliveryId);
        }
    }

    private HashSet<string> TakeAllOwnedCollabDeliveries()
    {
        lock (_ownedCollabGate)
        {
            var copy = new HashSet<string>(_ownedCollabDeliveryIds, StringComparer.Ordinal);
            _ownedCollabDeliveryIds.Clear();
            return copy;
        }
    }

    private (HashSet<string> OwnedDeliveryIds, bool HadAnyCollabWork) DiscardQueuedCollabPromptsAndTakeOwnedOnUi()
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        var hadAny = false;
        var queueChanged = false;

        for (var i = QueuedPrompts.Count - 1; i >= 0; i--)
        {
            var q = QueuedPrompts[i];
            if (!q.HasCollabIdentity) continue;
            hadAny = true;
            if (!string.IsNullOrWhiteSpace(q.CollabDeliveryId)) owned.Add(q.CollabDeliveryId);
            QueuedPrompts.RemoveAt(i);
            queueChanged = true;
        }

        if (_urgentPrompt is { HasCollabIdentity: true } urgent)
        {
            hadAny = true;
            if (!string.IsNullOrWhiteSpace(urgent.CollabDeliveryId)) owned.Add(urgent.CollabDeliveryId);
            _urgentPrompt = null;
        }

        if (_draftCollabTurn is { HasIdentity: true } draft)
        {
            hadAny = true;
            if (!string.IsNullOrWhiteSpace(draft.DeliveryId)) owned.Add(draft.DeliveryId);
            _draftCollabTurn = null;
            _draftCollabExpectReply = false;
        }

        if (!_initialPromptSent && _item.Launch is { } launch && !string.IsNullOrWhiteSpace(launch.Prompt))
        {
            var hasLaunchCollab = !string.IsNullOrWhiteSpace(launch.CollabThreadId)
                || !string.IsNullOrWhiteSpace(launch.CollabTaskId)
                || !string.IsNullOrWhiteSpace(launch.CollabDeliveryId);
            if (hasLaunchCollab)
            {
                hadAny = true;
                if (!string.IsNullOrWhiteSpace(launch.CollabDeliveryId)) owned.Add(launch.CollabDeliveryId);
                _initialPromptSent = true;
                launch.Prompt = null;
            }
        }

        lock (_ownedCollabGate)
        {
            if (_ownedCollabDeliveryIds.Count > 0)
            {
                hadAny = true;
                owned.UnionWith(_ownedCollabDeliveryIds);
                _ownedCollabDeliveryIds.Clear();
            }
        }

        if (queueChanged)
        {
            RefreshQueueState();
        }
        return (owned, hadAny);
    }

    private void NotifyCollabSessionAbortedForDiscarded(string reason, HashSet<string> discardedOwnedIds, bool hadAnyCollabWork)
    {
        if (_collab is null || !hadAnyCollabWork) return;
        _collab.NotifySessionAborted(
            _item.Id,
            reason,
            failed: true,
            onlyDeliveryIds: discardedOwnedIds.Count > 0 ? discardedOwnedIds : null,
            exitReason: CollabExitReasons.ConnectFailed);
    }

    private void AbandonDraftCollabTurn(string reason)
    {
        var draft = _draftCollabTurn;
        var expectReply = _draftCollabExpectReply;
        _draftCollabTurn = null;
        _draftCollabExpectReply = false;
        if (draft is null || !draft.HasIdentity) return;

        ReleaseOwnedCollabDelivery(draft.DeliveryId);
        if (_collab is null) return;
        if (expectReply)
        {
            _collab.NotifyTurnAborted(_item.Id, reason, failed: false, draft);
        }
        else if (!string.IsNullOrWhiteSpace(draft.DeliveryId))
        {
            _collab.ReleaseCollabDelivery(_item.Id, draft.DeliveryId);
        }
    }

    public string ReadRecentSummary(int maxTurns = 5)
    {
        var sb = new StringBuilder();
        var collected = new List<string>();
        for (var i = Timeline.Count - 1; i >= 0 && collected.Count < maxTurns * 2; i--)
        {
            if (Timeline[i] is UserTurnItem u && !string.IsNullOrWhiteSpace(u.Text))
            {
                var snippet = u.Text.Length > 400 ? u.Text[..400] + "…" : u.Text;
                collected.Add($"User: {snippet}");
            }
            else if (Timeline[i] is AssistantTurnItem a && !string.IsNullOrWhiteSpace(a.MarkdownText))
            {
                var md = a.MarkdownText.Trim();
                var snippet = md.Length > 600 ? md[..600] + "…" : md;
                collected.Add($"Assistant ({AgentName}): {snippet}");
            }
        }
        collected.Reverse();
        foreach (var entry in collected)
        {
            sb.AppendLine(entry);
            sb.AppendLine();
        }
        return sb.Length > 0 ? sb.ToString().Trim() : "(No conversation turns recorded yet.)";
    }

    private void OnCollabChanged(string? changedItemId, CollabChangeKind kind)
    {
        if (_disposed) return;
        var schedule = false;
        lock (_collabRefreshGate)
        {
            if (kind == CollabChangeKind.Activity && !string.IsNullOrEmpty(changedItemId))
            {
                _collabActivityDirtyIds.Add(changedItemId);
            }
            else if (kind == CollabChangeKind.Title && !string.IsNullOrEmpty(changedItemId))
            {
                _collabTitleDirtyIds.Add(changedItemId);
            }
            else
            {
                _collabTopologyDirty = true;
            }
            if (!_collabRefreshScheduled)
            {
                _collabRefreshScheduled = true;
                schedule = true;
            }
        }
        if (schedule)
        {
            SetUi(FlushScheduledCollabRefresh);
        }
    }

    private void FlushScheduledCollabRefresh()
    {
        if (_disposed) return;
        bool rebuildTopology;
        List<string>? activityIds = null;
        List<string>? titleIds = null;
        lock (_collabRefreshGate)
        {
            _collabRefreshScheduled = false;
            rebuildTopology = _collabTopologyDirty;
            _collabTopologyDirty = false;
            if (!rebuildTopology)
            {
                if (_collabActivityDirtyIds.Count > 0) activityIds = [.. _collabActivityDirtyIds];
                if (_collabTitleDirtyIds.Count > 0) titleIds = [.. _collabTitleDirtyIds];
            }
            _collabActivityDirtyIds.Clear();
            _collabTitleDirtyIds.Clear();
        }

        if (rebuildTopology)
        {
            RefreshCollabTopology();
            return;
        }
        if (activityIds is not null)
        {
            foreach (var id in activityIds) RefreshRibbonActivityBadge(id);
        }
        if (titleIds is not null)
        {
            foreach (var id in titleIds) RefreshRibbonNodeLabel(id);
        }
    }

    private void RefreshRibbonActivityBadge(string itemId)
    {
        if (CollabRibbonNodes.Count == 0) return;
        var trayStatusChanged = false;
        foreach (var node in CollabRibbonNodes)
        {
            if (!node.MatchesItem(itemId)) continue;
            string nextStatus;
            if (node.Kind == "self")
            {
                nextStatus = IsBusy ? "working" : "idle";
            }
            else if (node.Kind == "peer" && _collab?.FindThread(node.Id) is { Status: CollabThreadStatus.PausedBudget })
            {
                nextStatus = "waiting_approval";
            }
            else
            {
                nextStatus = DescribeRibbonStatus(itemId);
            }
            if (!string.Equals(node.Status, nextStatus, StringComparison.Ordinal))
            {
                node.Status = nextStatus;
                if (node.IsChild || node.IsPeer) trayStatusChanged = true;
            }
        }
        if (trayStatusChanged) NotifyOrchestrationProperties();
    }

    private void RefreshRibbonNodeLabel(string itemId)
    {
        if (CollabRibbonNodes.Count == 0) return;
        var item = _projects.FindItem(itemId);
        if (item is null) return;
        foreach (var node in CollabRibbonNodes)
        {
            if (node.MatchesItem(itemId))
            {
                node.Label = item.DisplayTitle;
            }
        }
    }

    private void SyncSelfRibbonNodeStatus()
    {
        if (CollabRibbonNodes.Count == 0) return;
        var selfStatus = IsBusy ? "working" : "idle";
        foreach (var node in CollabRibbonNodes)
        {
            if (node.Kind == "self")
            {
                node.Status = selfStatus;
                break;
            }
        }
    }

    private void RefreshCollabTopology()
    {
        if (_disposed || _collab is null) return;

        var hadTopology = HasCollabTopology;
        var hadApprovals = HasBubbledApprovals;

        var nextNodes = new List<CollabRibbonNodeViewModel>();
        var children = _collab.GetSpawnedChildren(_item.Id);
        var threads = _collab.GetThreadsForItem(_item.Id);
        var parentItem = !string.IsNullOrEmpty(_item.ParentItemId) ? _projects.FindItem(_item.ParentItemId) : null;

        // Only populate Scheme C's ribbon when this session participates in parent/child or peer collaboration.
        if (parentItem is not null || children.Count > 0 || threads.Count > 0)
        {
            if (parentItem is not null)
            {
                nextNodes.Add(new CollabRibbonNodeViewModel(
                    parentItem.Id,
                    "parent",
                    parentItem.AgentId ?? "terminal",
                    parentItem.DisplayTitle,
                    DescribeRibbonStatus(parentItem.Id),
                    null,
                    isCurrent: false,
                    activate: () => _projects.ActivateItem(parentItem.Id)));
            }

            nextNodes.Add(new CollabRibbonNodeViewModel(
                _item.Id,
                "self",
                AgentId,
                _item.DisplayTitle,
                IsBusy ? "working" : "idle",
                _item.CollabIsolation is "worktree" ? "wt" : _item.CollabIsolation is "read_only" ? "ro" : null,
                isCurrent: true,
                activate: () => { }));

            foreach (var child in children)
            {
                var childId = child.Id;
                // A delegate on another computer shows which one; isolation there is always shared.
                var childMeta = _collab.HostNameOf(childId) is { } childHost
                    ? "@" + childHost
                    : child.CollabIsolation switch
                    {
                        "worktree" => "wt",
                        "read_only" => "ro",
                        _ => null,
                    };
                nextNodes.Add(new CollabRibbonNodeViewModel(
                    childId,
                    "child",
                    child.AgentId ?? "terminal",
                    child.DisplayTitle,
                    DescribeRibbonStatus(childId),
                    childMeta,
                    isCurrent: false,
                    activate: () => _projects.ActivateItem(childId)));
            }

            // Peer negotiation threads (involving sessions that are neither our direct parent nor direct child).
            foreach (var thread in threads)
            {
                var otherId = thread.ParticipantItemIds.FirstOrDefault(pid => pid != _item.Id);
                if (otherId is null) continue;
                if (otherId == _item.ParentItemId || children.Any(c => c.Id == otherId)) continue;
                var other = _projects.FindItem(otherId);
                if (other is null) continue;
                var threadId = thread.ThreadId;
                nextNodes.Add(new CollabRibbonNodeViewModel(
                    threadId,
                    "peer",
                    other.AgentId ?? "terminal",
                    other.DisplayTitle,
                    thread.Status == CollabThreadStatus.PausedBudget ? "waiting_approval" : DescribeRibbonStatus(otherId),
                    _collab.HostNameOf(otherId) is { } peerHost ? $"@{peerHost} · {thread.Hops}/{thread.MaxHops}" : $"{thread.Hops}/{thread.MaxHops}",
                    isCurrent: ActiveCollabThread?.ThreadId == threadId,
                    activate: () => ToggleCollabThread(threadId),
                    peerItemId: otherId));
            }
        }

        // Reconcile ribbon capsules in place so unchanged status ticks never blink or reset active spinners (#45).
        var sharedNodes = Math.Min(CollabRibbonNodes.Count, nextNodes.Count);
        for (var i = 0; i < sharedNodes; i++)
        {
            if (!RibbonNodeEquals(CollabRibbonNodes[i], nextNodes[i]))
            {
                CollabRibbonNodes[i] = nextNodes[i];
            }
        }
        while (CollabRibbonNodes.Count > nextNodes.Count)
        {
            CollabRibbonNodes.RemoveAt(CollabRibbonNodes.Count - 1);
        }
        for (var i = sharedNodes; i < nextNodes.Count; i++)
        {
            CollabRibbonNodes.Add(nextNodes[i]);
        }

        // Sync parent breadcrumb and unified bottom Activity Tray collab items using the exact same live node instances.
        CollabParentNode = CollabRibbonNodes.FirstOrDefault(n => n.IsParent);
        var nextTrayNodes = CollabRibbonNodes.Where(n => n.IsChild || n.IsPeer).ToList();
        var sharedTray = Math.Min(CollabTrayItems.Count, nextTrayNodes.Count);
        for (var i = 0; i < sharedTray; i++)
        {
            if (!ReferenceEquals(CollabTrayItems[i], nextTrayNodes[i]))
            {
                CollabTrayItems[i] = nextTrayNodes[i];
            }
        }
        while (CollabTrayItems.Count > nextTrayNodes.Count)
        {
            CollabTrayItems.RemoveAt(CollabTrayItems.Count - 1);
        }
        for (var i = sharedTray; i < nextTrayNodes.Count; i++)
        {
            CollabTrayItems.Add(nextTrayNodes[i]);
        }

        var nextApprovals = _collab.GetBubbledApprovalsForParent(_item.Id);
        var approvalsSame = BubbledApprovals.Count == nextApprovals.Count;
        if (approvalsSame)
        {
            for (var i = 0; i < nextApprovals.Count; i++)
            {
                if (!string.Equals(BubbledApprovals[i].ApprovalId, nextApprovals[i].ApprovalId, StringComparison.Ordinal))
                {
                    approvalsSame = false;
                    break;
                }
            }
        }
        if (!approvalsSame)
        {
            BubbledApprovals.Clear();
            foreach (var apr in nextApprovals)
            {
                BubbledApprovals.Add(new CollabBubbledApprovalViewModel(apr, childId => _projects.ActivateItem(childId)));
            }
        }

        if (ActiveCollabThread is { } openThread)
        {
            var refreshed = _collab.FindThread(openThread.ThreadId);
            if (refreshed is null)
            {
                ActiveCollabThread = null;
            }
            else
            {
                openThread.UpdateFrom(refreshed);
            }
        }

        if (hadTopology != HasCollabTopology) OnPropertyChanged(nameof(HasCollabTopology));
        if (hadApprovals != HasBubbledApprovals) OnPropertyChanged(nameof(HasBubbledApprovals));
        NotifyOrchestrationProperties();
        RefreshImpactedFiles();
    }

    private static bool RibbonNodeEquals(CollabRibbonNodeViewModel a, CollabRibbonNodeViewModel b) =>
        string.Equals(a.Id, b.Id, StringComparison.Ordinal)
        && string.Equals(a.Kind, b.Kind, StringComparison.Ordinal)
        && string.Equals(a.AgentId, b.AgentId, StringComparison.Ordinal)
        && string.Equals(a.Label, b.Label, StringComparison.Ordinal)
        && string.Equals(a.Status, b.Status, StringComparison.Ordinal)
        && string.Equals(a.Meta, b.Meta, StringComparison.Ordinal)
        && a.IsCurrent == b.IsCurrent;

    private void ToggleCollabThread(string threadId)
    {
        if (ActiveCollabThread?.ThreadId == threadId)
        {
            ActiveCollabThread = null;
            RefreshCollabTopology();
            return;
        }
        if (_collab?.FindThread(threadId) is { } thread)
        {
            ActiveCollabThread = BuildThreadPanel(thread);
            RefreshCollabTopology();
        }
    }

    private CollabThreadPanelViewModel BuildThreadPanel(CollabThreadRecord thread) =>
        new(
            thread,
            (tid, text, extend) => _collab?.InterjectInThreadAsync(tid, text, extend) ?? Task.CompletedTask,
            () =>
            {
                ActiveCollabThread = null;
                RefreshCollabTopology();
            });

    private string DescribeRibbonStatus(string itemId)
    {
        if (_collab?.GetBubbledApprovalsForParent(_item.Id).Any(a => a.ChildItemId == itemId) == true)
        {
            return "waiting_approval";
        }
        return (_activity?.Of(itemId) ?? ItemActivity.Idle) switch
        {
            ItemActivity.Working => "working",
            ItemActivity.Waiting => "waiting_approval",
            ItemActivity.Done => "done",
            _ => "idle",
        };
    }

    [ObservableProperty] public partial AgentGuiState State { get; private set; } = AgentGuiState.Connecting;
    [ObservableProperty] public partial string? StatusDetail { get; private set; }
    [ObservableProperty] public partial string InputText { get; set; } = "";
    [ObservableProperty] public partial string? ErrorBanner { get; private set; }
    [ObservableProperty] public partial bool IsAuthRequired { get; private set; }
    [ObservableProperty] public partial bool IsSessionHistoryOpen { get; set; }
    [ObservableProperty] public partial bool IsLoadingSessionHistory { get; private set; }
    [ObservableProperty] public partial bool IsLoadingMoreSessionHistory { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryNextCursor { get; private set; }
    [ObservableProperty] public partial string? SessionHistoryError { get; private set; }
    private int _sessionHistoryEpoch;
    private bool _sessionHistoryFailedOnLoadMore;
    private ItemActivity? _pendingStateActivityOverride;
    private bool _pendingStateCancelledOverride;
    [ObservableProperty] public partial string SourceLabel { get; private set; } = "";
    [ObservableProperty] public partial string AcpProtocolBadgeText { get; private set; } = "ACP";
    [ObservableProperty] public partial long ContextUsed { get; private set; }
    [ObservableProperty] public partial long ContextSize { get; private set; }
    [ObservableProperty] public partial double? ContextCostAmount { get; private set; }
    [ObservableProperty] public partial string? ContextCostCurrency { get; private set; }
    [ObservableProperty] public partial bool IsCommandPopupOpen { get; set; }
    [ObservableProperty] public partial bool IsFilePopupOpen { get; set; }
    [ObservableProperty] public partial int SelectedPickerIndex { get; set; }
    [ObservableProperty] public partial bool ShowDiagnostics { get; set; }
    [ObservableProperty] public partial string DiagnosticsText { get; private set; } = "";
    [ObservableProperty] public partial bool IsPinnedToBottom { get; set; } = true;
    [ObservableProperty] public partial bool IsActivityTrayExpanded { get; set; }
    [ObservableProperty] public partial bool IsWorkflowTasksExpanded { get; set; } = true;
    [ObservableProperty] public partial SubagentRunViewModel? SelectedSubagent { get; set; }
    [ObservableProperty] public partial BackgroundBashViewModel? SelectedBackgroundShell { get; set; }
    [ObservableProperty] public partial WorkflowPhase CurrentPhase { get; private set; } = WorkflowPhase.Idle;
    [ObservableProperty] public partial bool IsQueueExpanded { get; set; } = true;
    [ObservableProperty] public partial bool IsQueuePaused { get; private set; }
    [ObservableProperty] public partial bool IsCancelling { get; private set; }

    /// <summary>Grace period to wait for the ACP agent to reply to <c>session/prompt</c> after <c>session/cancel</c> before force-cancelling locally.</summary>
    internal TimeSpan CancelGraceTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Optional Antigravity CLI app data directory override for deterministic subagent transcript tests.</summary>
    internal string? AgyAppDataDirOverride
    {
        get => _agyAppDataDirOverride;
        set
        {
            _agyAppDataDirOverride = value;
            _agyParentTranscriptPath = null;
            _agyParentTranscriptOffset = 0;
        }
    }

    public ScriptPreviewViewModel? ActiveScriptPreview => ScriptPreview.IsOpen ? ScriptPreview : null;
    public bool HasWorkflowTasks => WorkflowTasks.Count > 0;
    public bool HasSubagents => Subagents.Count > 0;
    public bool HasBackgroundShells => BackgroundShells.Count > 0;
    public bool HasCollabTrayItems => CollabTrayItems.Count > 0;
    public bool HasActivityTray => HasWorkflowTasks || HasSubagents || HasBackgroundShells || HasCollabTrayItems;
    public bool IsSingleBackgroundShell => !HasSubagents && !HasWorkflowTasks && !HasCollabTrayItems && BackgroundShells.Count == 1;
    public bool IsMultiActivityTray => HasActivityTray && !IsSingleBackgroundShell;
    public BackgroundBashViewModel? SingleBackgroundShell => IsSingleBackgroundShell ? BackgroundShells[0] : null;
    public bool ShowCollapsedSingleShellActions => IsSingleBackgroundShell && !IsActivityTrayExpanded;
    public bool ShowCollapsedSingleShellStop => ShowCollapsedSingleShellActions && (SingleBackgroundShell?.IsRunning ?? false);
    public bool HasSelectedSubagent => SelectedSubagent is not null;
    public bool HasSelectedBackgroundShell => SelectedBackgroundShell is not null;
    public bool HasRunningSubagents => Subagents.Any(s => s.IsRunning);
    public bool HasRunningBackgroundShells => BackgroundShells.Any(s => s.IsRunning);
    public bool HasRunningWorkflowTasks => WorkflowTasks.Any(t => t.IsInProgress);
    public bool HasRunningCollabItems => CollabTrayItems.Any(n => n.IsWorking);
    public bool HasWaitingCollabItems => CollabTrayItems.Any(n => n.IsWaiting);
    public bool HasFailedWorkflowTasks => WorkflowTasks.Any(t => t.IsFailed);
    public bool ShowSpinnerInActivityHeader => HasRunningSubagents || HasRunningWorkflowTasks || HasRunningCollabItems;
    public bool ShowRunningBashDotOnly => HasRunningBackgroundShells && !ShowSpinnerInActivityHeader;
    public bool HasFailedBackgroundShell => BackgroundShells.Any(s => s.IsFailed);
    public bool HasRunningActivity => HasRunningSubagents || HasRunningBackgroundShells || HasRunningWorkflowTasks || HasRunningCollabItems;
    public bool HasWaitingActivity => !HasRunningActivity && HasWaitingCollabItems;
    public bool HasFailedActivity => !HasRunningActivity && !HasWaitingActivity && (HasFailedBackgroundShell || Subagents.Any(s => s.IsFailed) || HasFailedWorkflowTasks);
    public bool HasCompletedActivity => HasActivityTray && !HasRunningActivity && !HasWaitingActivity && !HasFailedActivity;
    public bool HasExpandedBackgroundShellLogs => BackgroundShells.Any(s => s.IsLogsExpanded);
    public bool IsOnlyWorkflowTasks => HasWorkflowTasks && !HasSubagents && !HasBackgroundShells && !HasCollabTrayItems;
    public bool ShowCollabSectionHeader => HasCollabTrayItems && (HasSubagents || HasBackgroundShells || HasWorkflowTasks);
    public bool ShowWorkflowTasksSectionHeader => HasWorkflowTasks && (HasSubagents || HasBackgroundShells || HasCollabTrayItems);
    public bool IsWorkflowTasksListVisible => !ShowWorkflowTasksSectionHeader || IsWorkflowTasksExpanded;
    public double WorkflowProgressPercent => WorkflowTasks.Count == 0
        ? 0d
        : WorkflowTasks.Count(t => t.IsCompleted) * 100d / WorkflowTasks.Count;
    public bool IsAllWorkflowTasksCompleted => WorkflowTasks.Count > 0 && WorkflowTasks.All(t => t.IsCompleted);
    public string WorkflowProgressRatioText => $"{WorkflowTasks.Count(t => t.IsCompleted)}/{WorkflowTasks.Count}";
    public string? ActiveWorkflowTaskTitle
    {
        get
        {
            var active = WorkflowTasks.FirstOrDefault(t => t.IsInProgress);
            if (active is null) return null;
            return !string.IsNullOrWhiteSpace(active.ActiveForm) ? active.ActiveForm : active.Title;
        }
    }
    public bool ShowCollapsedActiveTaskPreview => IsOnlyWorkflowTasks && !IsActivityTrayExpanded && !string.IsNullOrWhiteSpace(ActiveWorkflowTaskTitle);
    public bool ShowMultiHeaderSummary => !IsOnlyWorkflowTasks;

    public string ActivityTrayTitle
    {
        get
        {
            var kinds = (HasSubagents ? 1 : 0) + (HasBackgroundShells ? 1 : 0) + (HasWorkflowTasks ? 1 : 0) + (HasCollabTrayItems ? 1 : 0);
            if (kinds > 1)
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleMixed);
            if (HasCollabTrayItems)
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleCollab);
            if (HasSubagents)
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleSubagents);
            if (HasBackgroundShells)
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleShells);
            if (HasWorkflowTasks)
                return AppLangResources.Get(AppLangResourceKind.AgentGuiActivityTrayTitleTasks);
            return "";
        }
    }

    public string ActivityTraySummary
    {
        get
        {
            var parts = new List<string>(4);
            if (CollabTrayItems.Count > 0)
            {
                var running = CollabTrayItems.Count(n => n.IsWorking);
                var waiting = CollabTrayItems.Count(n => n.IsWaiting);
                if (waiting > 0)
                {
                    parts.Add(AppLangResources.Format(
                        AppLangResourceKind.AgentGuiActivityTrayCollabWaitingSummary,
                        waiting,
                        CollabTrayItems.Count));
                }
                else if (running > 0)
                {
                    parts.Add(AppLangResources.Format(
                        AppLangResourceKind.AgentGuiActivityTrayCollabRunningSummary,
                        running,
                        CollabTrayItems.Count));
                }
                else
                {
                    parts.Add(AppLangResources.Format(
                        AppLangResourceKind.AgentGuiActivityTrayCollabCountSummary,
                        CollabTrayItems.Count(n => n.IsDone),
                        CollabTrayItems.Count));
                }
            }
            if (Subagents.Count > 0)
            {
                parts.Add(AppLangResources.Format(
                    AppLangResourceKind.AgentGuiActivityTraySubagentsSummary,
                    Subagents.Count(s => s.IsDone),
                    Subagents.Count));
            }
            if (BackgroundShells.Count > 0)
            {
                var running = BackgroundShells.Count(s => s.IsRunning);
                parts.Add(running > 0
                    ? AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsRunningSummary, running)
                    : AppLangResources.Format(AppLangResourceKind.AgentGuiActivityTrayShellsCountSummary, BackgroundShells.Count));
            }
            if (WorkflowTasks.Count > 0)
            {
                parts.Add(AppLangResources.Format(
                    AppLangResourceKind.AgentGuiActivityTrayTasksSummary,
                    WorkflowTasks.Count(t => t.IsCompleted),
                    WorkflowTasks.Count));
            }
            return string.Join(" · ", parts);
        }
    }

    public string WorkflowTasksSummaryText => AppLangResources.Format(
        AppLangResourceKind.AgentGuiActivityTrayTasksSummary,
        WorkflowTasks.Count(t => t.IsCompleted),
        WorkflowTasks.Count);

    public string CurrentPhaseLabel => CurrentPhase switch
    {
        WorkflowPhase.Research => AppLangResources.Get(AppLangResourceKind.AgentGuiPhaseResearch),
        WorkflowPhase.PlanGate => AppLangResources.Get(AppLangResourceKind.AgentGuiPhasePlanGate),
        WorkflowPhase.Executing => AppLangResources.Get(AppLangResourceKind.AgentGuiPhaseExecute),
        WorkflowPhase.Verifying => AppLangResources.Get(AppLangResourceKind.AgentGuiPhaseVerify),
        WorkflowPhase.Completed => AppLangResources.Get(AppLangResourceKind.AgentGuiPhasePlan),
        _ => "",
    };

    public bool IsPhasePlanGate => CurrentPhase == WorkflowPhase.PlanGate;
    public bool IsPhaseExecuting => CurrentPhase == WorkflowPhase.Executing;
    public bool IsPhaseCompleted => CurrentPhase == WorkflowPhase.Completed;

    partial void OnIsActivityTrayExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowCollapsedSingleShellActions));
        OnPropertyChanged(nameof(ShowCollapsedSingleShellStop));
        OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
    }

    partial void OnIsWorkflowTasksExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWorkflowTasksListVisible));
    }

    private void OnScriptPreviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScriptPreviewViewModel.IsOpen))
        {
            OnPropertyChanged(nameof(ActiveScriptPreview));
        }
    }

    private void OnPlanPreviewPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlanPreviewViewModel.IsOpen))
        {
            OnPropertyChanged(nameof(ActivePlanPreview));
        }
    }

    /// <summary>Opens the spacious full-height Plan Document Reader modal overlay (#38).</summary>
    public void OpenPlanPreview(string? title, string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return;
        PlanPreview.Open(title, markdown);
    }

    [RelayCommand]
    private void OpenPlanPreviewRequest(PlanPreviewRequest? request)
    {
        if (request is null) return;
        OpenPlanPreview(request.Title, request.Markdown);
    }

    [RelayCommand]
    public void ClosePlanPreview() => PlanPreview.Close();

    partial void OnSelectedSubagentChanged(SubagentRunViewModel? value) => OnPropertyChanged(nameof(HasSelectedSubagent));

    partial void OnSelectedBackgroundShellChanged(BackgroundBashViewModel? value)
    {
        foreach (var sh in BackgroundShells)
        {
            sh.IsSelected = ReferenceEquals(sh, value);
        }
        value?.ClearUnread();
        OnPropertyChanged(nameof(HasSelectedBackgroundShell));
    }

    partial void OnCurrentPhaseChanged(WorkflowPhase value)
    {
        OnPropertyChanged(nameof(CurrentPhaseLabel));
        OnPropertyChanged(nameof(IsPhasePlanGate));
        OnPropertyChanged(nameof(IsPhaseExecuting));
        OnPropertyChanged(nameof(IsPhaseCompleted));
        NotifyPluginSessionStateChanged();
    }

    public bool IsConnecting => State == AgentGuiState.Connecting;
    public bool IsBusy => State is AgentGuiState.Connecting or AgentGuiState.Working;
    public bool IsWorking => State == AgentGuiState.Working;
    public bool IsTurnActive => State is AgentGuiState.Working or AgentGuiState.Waiting;
    public bool HasComposerInput => !string.IsNullOrWhiteSpace(InputText) || Attachments.Count > 0 || Quotes.Count > 0;
    public bool CanSend => State is AgentGuiState.Ready or AgentGuiState.Waiting or AgentGuiState.Working
        && HasComposerInput;
    public bool CanSendNow => IsTurnActive && CanSend;
    public bool ShowComposerLoading => IsTurnActive && !HasComposerInput;
    public bool CanStopFromComposerButton => ShowComposerLoading && !IsCancelling;
    public bool CanExecuteComposerAction => CanSend || IsTurnActive;
    public bool ShowEmptyState => Timeline.Count == 0 && !HasErrorBanner && !IsAuthRequired;
    public bool HasTimeline => Timeline.Count > 0;
    public bool HasErrorBanner => !string.IsNullOrWhiteSpace(ErrorBanner);
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasQuotes => Quotes.Count > 0;
    public int QueuedCount => QueuedPrompts.Count;
    public bool HasQueuedPrompts => QueuedPrompts.Count > 0;
    public bool ShowResumeQueueButton => IsQueuePaused && HasQueuedPrompts && !IsTurnActive && State == AgentGuiState.Ready;
    public string FirstQueuedPreview => QueuedPrompts.Count > 0 ? QueuedPrompts[0].PreviewText : "";
    public bool ShowCollapsedQueuePreview => !IsQueueExpanded && HasQueuedPrompts;
    public string QueuedBadgeText => AppLangResources.Format(AppLangResourceKind.AgentGuiQueuedBadge, QueuedPrompts.Count);
    public string SendNowTooltip => AppLangResources.Format(AppLangResourceKind.AgentGuiSendNowTip, OperatingSystem.IsMacOS() ? "⌘↵" : "Ctrl+↵");
    public string SendButtonTooltip => ShowComposerLoading
        ? StopButtonLabel
        : IsTurnActive
            ? AppLangResources.Get(AppLangResourceKind.AgentGuiQueuePromptTip)
            : AppLangResources.Get(AppLangResourceKind.AgentGuiSend);
    public string StopButtonLabel => IsCancelling
        ? AppLangResources.Get(AppLangResourceKind.AgentGuiStopping)
        : AppLangResources.Get(AppLangResourceKind.AgentGuiStop);
    public bool HasContextUsage => ContextSize > 0 || ContextUsed > 0;
    public bool HasDiagnostics => !string.IsNullOrWhiteSpace(DiagnosticsText);
    public bool ShowReconnect => State is AgentGuiState.Disconnected or AgentGuiState.Error || IsAuthRequired;
    public bool ShowJumpToBottom => !IsPinnedToBottom && Timeline.Count > 0;
    public bool HasAuthMethods => AuthMethods.Count > 0;
    public bool CanLogout => _session?.Initialized?.AgentCapabilities.AuthCapabilities.Logout == true
        && State is AgentGuiState.Ready or AgentGuiState.Working;
    public bool CanForkSession => _session?.Initialized?.AgentCapabilities.SessionCapabilities.SupportsFork == true
        && !string.IsNullOrWhiteSpace(_session.SessionId)
        && !IsConnecting;
    public bool CanListSessions => _session?.Initialized?.AgentCapabilities.SessionCapabilities.SupportsList == true
        && !IsConnecting;
    public bool HasRemoteSessions => RemoteSessions.Count > 0;
    public bool HasMoreSessionHistory => !string.IsNullOrWhiteSpace(SessionHistoryNextCursor);
    public bool CanLoadMoreSessionHistory => HasMoreSessionHistory && !IsLoadingSessionHistory && !IsLoadingMoreSessionHistory;
    public bool HasSessionHistoryError => !string.IsNullOrWhiteSpace(SessionHistoryError);
    public bool ShowEmptyRemoteSessions => !IsLoadingSessionHistory && !HasSessionHistoryError && RemoteSessions.Count == 0;

    public string EmptyTitle => AppLangResources.Format(AppLangResourceKind.AgentGuiEmptyTitle, AgentName);
    public string ComposerPlaceholder => AppLangResources.Format(AppLangResourceKind.AgentGuiComposerPlaceholder, AgentName);
    public string ContextUsageText
    {
        get
        {
            if (!HasContextUsage) return "";
            return ContextSize > 0
                ? AppLangResources.Format(AppLangResourceKind.AgentGuiContextUsage, FormatTokens(ContextUsed), FormatTokens(ContextSize))
                : $"{FormatTokens(ContextUsed)} tok";
        }
    }
    public double ContextUsagePercent => ContextSize > 0 ? Math.Clamp((double)ContextUsed / ContextSize * 100.0, 0, 100) : 0;

    public string StatusText => State switch
    {
        AgentGuiState.Connecting => !string.IsNullOrWhiteSpace(StatusDetail)
            ? StatusDetail!
            : AppLangResources.Get(AppLangResourceKind.AgentGuiStatusConnecting),
        AgentGuiState.Ready => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusReady),
        AgentGuiState.Working => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusThinking),
        AgentGuiState.Waiting => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusWaiting),
        AgentGuiState.Disconnected => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusDisconnected),
        _ => AppLangResources.Get(AppLangResourceKind.AgentGuiStatusError),
    };

    partial void OnStatusDetailChanged(string? value) => OnPropertyChanged(nameof(StatusText));

    partial void OnIsQueueExpandedChanged(bool value) => OnPropertyChanged(nameof(ShowCollapsedQueuePreview));

    partial void OnIsQueuePausedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowResumeQueueButton));
        ResumeQueueCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsCancellingChanged(bool value)
    {
        OnPropertyChanged(nameof(StopButtonLabel));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(SendButtonTooltip));
    }

    private void NotifyComposerActionStateChanged()
    {
        OnPropertyChanged(nameof(HasComposerInput));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanSendNow));
        OnPropertyChanged(nameof(ShowComposerLoading));
        OnPropertyChanged(nameof(CanStopFromComposerButton));
        OnPropertyChanged(nameof(CanExecuteComposerAction));
        OnPropertyChanged(nameof(SendButtonTooltip));
        SendPromptCommand.NotifyCanExecuteChanged();
        SendPromptNowCommand.NotifyCanExecuteChanged();
        ComposerActionCommand.NotifyCanExecuteChanged();
    }

    public event EventHandler<bool>? ScrollToBottomRequested;
    public event EventHandler? FocusComposerRequested;

    partial void OnIsPinnedToBottomChanged(bool value) => OnPropertyChanged(nameof(ShowJumpToBottom));

    partial void OnStateChanged(AgentGuiState value)
    {
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsWorking));
        OnPropertyChanged(nameof(IsTurnActive));
        OnPropertyChanged(nameof(ShowResumeQueueButton));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(ShowReconnect));
        OnPropertyChanged(nameof(CanLogout));
        OnPropertyChanged(nameof(CanForkSession));
        OnPropertyChanged(nameof(CanListSessions));
        NotifyComposerActionStateChanged();
        CancelTurnCommand.NotifyCanExecuteChanged();
        ResumeQueueCommand.NotifyCanExecuteChanged();
        ForkSessionCommand.NotifyCanExecuteChanged();
        SideQuestCommand.NotifyCanExecuteChanged();
        LogoutCommand.NotifyCanExecuteChanged();

        if (_pendingStateCancelledOverride)
        {
            _pendingStateCancelledOverride = false;
            _pendingStateActivityOverride = null;
            _activity?.ReportCancelled(_item.Id);
        }
        else if (_pendingStateActivityOverride is { } activityOverride)
        {
            _pendingStateActivityOverride = null;
            _activity?.ReportStatus(_item.Id, activityOverride);
        }
        else
        {
            var mapped = value switch
            {
                AgentGuiState.Working => ItemActivity.Working,
                AgentGuiState.Waiting => ItemActivity.Waiting,
                AgentGuiState.Error => ItemActivity.Error,
                _ => ItemActivity.Idle,
            };
            _activity?.ReportStatus(_item.Id, mapped);
        }
        _activeTurn?.SetWaitingForInput(value == AgentGuiState.Waiting);
        SyncSelfRibbonNodeStatus();
        NotifyPluginSessionStateChanged();
    }

    partial void OnInputTextChanged(string value)
    {
        if (!_applyingHistory)
        {
            _historyCursor = -1;
        }
        if (!_populatingDraftCollab
            && !_applyingHistory
            && _draftCollabTurn is not null
            && string.IsNullOrWhiteSpace(value)
            && Attachments.Count == 0)
        {
            AbandonDraftCollabTurn("The edited collaboration prompt was cleared.");
        }
        NotifyComposerActionStateChanged();
        // The TextBox moves its caret right after changing the text; until that arrives, assume the edit happened at
        // the caret (true for typing, deleting and IME commits) so the @ picker does not flicker.
        var delta = value.Length - _lastInputLength;
        _lastInputLength = value.Length;
        _caretForPickers = Math.Clamp(ComposerCaretIndex + delta, 0, value.Length);
        RefreshMentionSpans();
        UpdateInlinePickers(value);
    }

    partial void OnComposerCaretIndexChanged(int value)
    {
        _caretForPickers = Math.Clamp(value, 0, InputText.Length);
        UpdateInlinePickers(InputText);
    }

    /// <summary>
    /// True once the session was started (by a view coming on screen or by a device asking for it). Kept here, not on
    /// the view: a tab closed and opened again gets a new view over this model, and must not start the session again.
    /// </summary>
    public bool HasStarted { get; private set; }

    /// <summary>Starts the ACP session the first time it is called; later calls do nothing.</summary>
    public void EnsureStarted()
    {
        if (HasStarted || _disposed) return;
        HasStarted = true;
        SeedLaunchDraft();
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            _ = _workspaceFileIndex.WarmAsync(WorkingDirectory);
        }
        _ = ConnectAsync();
    }

    /// <summary>
    /// The configuration directory the child actually uses. An absent variable for the default account means its
    /// conventional directory; a variable that is present but blank is reported as blank evidence, never as the
    /// default directory.
    /// </summary>
    private string? CaptureLaunchedAccountDirectory(
        IReadOnlyDictionary<string, string> environment,
        AgentAccountRecord? account)
    {
        if (_definition.Accounts is not { Mode: AccountModes.EnvDir, Env: { Length: > 0 } envName })
        {
            return null;
        }
        if (environment.TryGetValue(envName, out var directory))
        {
            return directory;
        }
        return account?.IsDefaultOrigin == true && !string.IsNullOrWhiteSpace(account.Directory)
            ? account.Directory
            : null;
    }

    /// <summary>Starts or reconnects the underlying ACP child session.</summary>
    public async Task ConnectAsync()
    {
        if (_disposed) return;
        HasStarted = true;
        SetUi(() =>
        {
            State = AgentGuiState.Connecting;
            StatusDetail = null;
            ErrorBanner = null;
            IsAuthRequired = false;
            OnPropertyChanged(nameof(HasErrorBanner));
            OnPropertyChanged(nameof(ShowEmptyState));
        });

        // Reserve this attempt's generation and cancellation source in the same step that detaches the previous
        // owner, before awaiting its disposal, so a later reconnect cannot be overwritten after this one resumes.
        var attempt = await DisconnectAndReserveConnectAsync().ConfigureAwait(false);
        if (attempt is null) return;

        var generation = attempt.Generation;
        var ct = attempt.Cancellation.Token;
        IDisposable? collabLease = null;
        IDisposable? botScheduleLease = null;
        IDisposable? pluginMcpLease = null;
        var leasesCommitted = false;
        IAcpSession? createdSession = null;
        Action<AcpRuntimeEvent>? createdHandler = null;

        try
        {
            if (!AgentLaunchPaths.TryValidateWorkingDirectory(_project, _item, out _, out var cwdError))
            {
                throw new InvalidOperationException(cwdError ?? "Workspace directory is unavailable.");
            }
            var agentSettings = _settings.Current.Agents;
            var profile = agentSettings.ProfileOf(_definition.Id);
            IReadOnlyDictionary<string, string>? accountEnv = null;
            IReadOnlyList<string>? unsetEnv = null;
            ModelProviderRecord? resolvedProvider = null;
            string? resolvedModelPrefix = null;
            string? resolvedAccountId = null;
            string? resolvedBackendRef = null;
            AgentAccountRecord? resolvedAccountRecord = null;
            IReadOnlyList<string>? resolvedExtraArgs = null;
            if (_backends is not null)
            {
                var resolvedBackend = await _backends.ResolveAsync(_definition, profile, _project, _item.Launch, ct, agentSettings.DefaultModel).ConfigureAwait(false);
                accountEnv = resolvedBackend.Environment;
                unsetEnv = resolvedBackend.UnsetEnvironment;
                resolvedProvider = resolvedBackend.Provider;
                resolvedModelPrefix = resolvedBackend.ModelPrefix;
                resolvedAccountId = resolvedBackend.Account?.Id;
                resolvedBackendRef = resolvedBackend.BackendRef;
                resolvedAccountRecord = resolvedBackend.Account;
                resolvedExtraArgs = resolvedBackend.ExtraArgs;
            }
            else if (_accounts is not null && _definition.Accounts is not null)
            {
                var resolvedAcc = _accounts.Resolve(_definition, profile, _project, _item.Launch);
                accountEnv = resolvedAcc.Environment;
                unsetEnv = resolvedAcc.UnsetEnvironment;
                resolvedAccountId = resolvedAcc.Account?.Id;
                resolvedAccountRecord = resolvedAcc.Account;
                if (resolvedAcc.Account is { } resolvedAccount)
                {
                    resolvedBackendRef = AgentBackendRefs.Account(resolvedAccount.Id);
                }
            }

            // An explicit default selection must keep Claude's default auth file in use; inherited or overridden
            // CLAUDE_CONFIG_DIR is removed after every other environment layer. An ordinary tab or an omitted
            // selector keeps the user's configured account directory.
            var defaultAccountEnv = resolvedAccountRecord?.IsDefaultOrigin == true
                && !string.IsNullOrWhiteSpace(_item.Launch?.AccountId)
                && _definition.Accounts is { Mode: AccountModes.EnvDir, Env: { Length: > 0 } authEnv }
                    ? authEnv
                    : null;

            var effectiveInitialModel = !string.IsNullOrWhiteSpace(_desiredModelId)
                && !string.IsNullOrWhiteSpace(resolvedModelPrefix)
                && !_desiredModelId.StartsWith(resolvedModelPrefix, StringComparison.OrdinalIgnoreCase)
                    ? resolvedModelPrefix + _desiredModelId
                    : _desiredModelId;

            var installation = _scanner.Find(_definition.Id);
            var perm = Composer.SelectedPermissionId ?? PermissionModes.Default;
            IReadOnlyDictionary<string, string>? mergedLaunchEnv = _item.Launch?.Env;
            var memoryEnv = _projectMemory is not null && _appPaths is not null
                ? _projectMemory.BuildAcpLaunchEnv(_definition.Id, WorkingDirectory, _appPaths.CacheDirectory)
                : null;
            if (memoryEnv is { Count: > 0 })
            {
                var combined = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in memoryEnv) combined[k] = v;
                if (mergedLaunchEnv is not null)
                {
                    foreach (var (k, v) in mergedLaunchEnv)
                    {
                        if (k == "OPENCODE_CONFIG_CONTENT" && combined.TryGetValue(k, out var existing))
                        {
                            combined[k] = Octopus.Agents.Providers.ProviderMaterializer.MergeOpenCodeConfigJson(existing, v);
                        }
                        else
                        {
                            combined[k] = v;
                        }
                    }
                }
                mergedLaunchEnv = combined;
            }
            var pluginLaunchAug = _pluginMcp is not null
                ? await _pluginMcp.RunLaunchContributorsAsync(AgentId, WorkingDirectory, _item.Id, ct).ConfigureAwait(false)
                : PluginLaunchAugmentation.Empty;
            _pluginLaunchInstructions = pluginLaunchAug.Instructions;
            _pluginPromptSuffixes = pluginLaunchAug.PromptSuffixes;
            _pluginInstructionsApplied = false;

            if (pluginLaunchAug.Environment.Count > 0)
            {
                var combined = mergedLaunchEnv is not null
                    ? new Dictionary<string, string>(mergedLaunchEnv, StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in pluginLaunchAug.Environment)
                {
                    if (!combined.ContainsKey(k)) combined[k] = v;
                }
                mergedLaunchEnv = combined;
            }
            var skipRestoredResume = !_hasConnectedOnce
                && _projects.WasRestored(_item.Id)
                && !_settings.Current.Terminal.ResumeAgentsOnRestart;
            var requestedResumeId = skipRestoredResume ? null : (_item.AcpSessionId ?? _item.Launch?.SessionId);
            var effectiveForceUnsetEnv = defaultAccountEnv;
            mergedLaunchEnv = WithTranscriptConfigDir(
                mergedLaunchEnv,
                requestedResumeId,
                profile.Env,
                accountEnv,
                ref unsetEnv,
                ref effectiveForceUnsetEnv,
                resolvedProvider is not null);
            var plan = await _launchResolver.ResolveAsync(
                _definition,
                installation,
                agentSettings,
                WorkingDirectory,
                perm,
                accountEnv,
                unsetEnv,
                ct,
                progress => SetUi(() => StatusDetail = progress),
                launchEnv: mergedLaunchEnv,
                initialModelId: effectiveInitialModel,
                initialEffortId: _desiredEffortId,
                extraArgs: resolvedExtraArgs,
                forceUnsetEnvironment: effectiveForceUnsetEnv is null ? null : [effectiveForceUnsetEnv]).ConfigureAwait(false);

            SetUi(() => StatusDetail = null);

            // Evidence is per connection generation: the plan is known before the session is published, so a retry
            // concurrent with startup reads a coherent account identity instead of a connected session with null
            // evidence. It is republished only by this successful connect, never by a stale one.
            var launchedEvidence = new LaunchedSessionEvidence(
                generation,
                CaptureLaunchedAccountDirectory(plan.Environment, resolvedAccountRecord),
                plan.WorkingDirectory,
                resolvedAccountId,
                resolvedBackendRef,
                AgentLaunchEnvironment.EffectiveHome(plan.Environment),
                defaultAccountEnv is not null && plan.Environment.ContainsKey(defaultAccountEnv));

            var additionalDirectories = ResolveAdditionalDirectories();
            var userMcpServers = new Octopus.Agents.Mcp.McpConfigInjector().ResolveForAgent(agentSettings.McpServers, AgentId, WorkingDirectory);
            var mcpServers = BotConnectorRuntime.MergeMcpServers(agentSettings.AcpMcpServers, userMcpServers);
            if (_bots?.FindBotByBackingProjectId(_project.Id) is { } ownerBot)
            {
                var botMcpServers = await _bots.BuildAcpMcpServersAsync(ownerBot.Id, ct).ConfigureAwait(false);
                mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, botMcpServers);
                // Bot chats only: the octopus-bot tools (schedules Octopus keeps and fires for any agent).
                if (_botScheduleMcp is not null
                    && await _botScheduleMcp.TryBuildAcpServerConfigLeaseAsync(_item.Id, ct).ConfigureAwait(false) is { } scheduleLease)
                {
                    botScheduleLease = scheduleLease.Lease;
                    mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, [scheduleLease.Config]);
                }
            }
            if (_collab?.TryBuildAcpMcpServerLease(_item.Id) is { } collabIssued)
            {
                collabLease = collabIssued.Lease;
                mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, [collabIssued.Config]);
            }
            if (_pluginMcp is not null)
            {
                var pluginExternalMcp = await _pluginMcp.ResolveExternalMcpServersAsync(AgentId, WorkingDirectory, _item.Id, ct).ConfigureAwait(false);
                if (pluginExternalMcp.Count > 0)
                {
                    mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, pluginExternalMcp);
                }
                if (pluginLaunchAug.McpServers.Count > 0)
                {
                    mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, pluginLaunchAug.McpServers);
                }
                var forwarderPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "octopus-signal.exe" : "octopus-signal");
                if (_pluginMcp.TryBuildAcpGatewayLease(_item.Id, AgentId, WorkingDirectory, forwarderPath) is { } pluginGateway)
                {
                    pluginMcpLease = pluginGateway.Lease;
                    mcpServers = BotConnectorRuntime.MergeMcpServers(mcpServers, [pluginGateway.Config]);
                }
            }

            var callbacks = new AcpSessionCallbacks
            {
                EnableFormElicitation = agentSettings.AcpEnableFormElicitation,
                EnableUrlElicitation = agentSettings.AcpEnableUrlElicitation,
                EnableClientFileSystem = agentSettings.AcpEnableClientFileSystem,
                EnableClientTerminal = agentSettings.AcpEnableClientTerminal,
                McpServers = mcpServers,
                AllowedFileSystemRoots = BuildAllowedFileSystemRoots(additionalDirectories),
                GetActivePermissionMode = () => Composer.SelectedPermissionId ?? PermissionModes.Default,
                // The collaboration server is Octopus's own first-party IPC: its calls are approved without asking,
                // so unattended children never stall on a prompt (or a remote approval review) for them.
                AutoApproveToolCall = collabLease is null ? null : CollabMcpToolMatcher.IsCollabToolCall,
                OnPermissionRequest = HandlePermissionRequestAsync,
                OnQuestionRequest = HandleQuestionRequestAsync,
                OnFormElicitationRequest = HandleFormElicitationRequestAsync,
                OnUrlElicitationRequest = HandleUrlElicitationRequestAsync,
            };

            var session = _sessionFactory.Create(plan, callbacks);
            createdSession = session;
            createdHandler = evt => OnSessionEvent(evt, generation);
            session.EventReceived += createdHandler;

            // Validate and publish under the lease gate so a concurrent close or reconnect cannot replace this session.
            var published = false;
            lock (_credentialLeaseGate)
            {
                if (IsCurrentConnectLocked(generation, attempt.Cancellation))
                {
                    _activeCollabLease = collabLease;
                    _activeBotScheduleLease = botScheduleLease;
                    _activePluginMcpLease = pluginMcpLease;
                    leasesCommitted = true;
                    _sessionEventHandler = createdHandler;
                    _session = session;
                    _launchedEvidence = launchedEvidence;
                    published = true;
                }
            }
            if (!published)
            {
                await CleanupFailedSessionAsync(session, createdHandler).ConfigureAwait(false);
                return;
            }
            AttachProcessExitCleanup(session, generation);

            // Set the replay flag before StartAsync: the session emits session/load history synchronously, and a
            // fire-and-forget UI post can run after those events and drop them (empty timeline on reopen).
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                SourceLabel = session.SourceLabel;
                AcpProtocolBadgeText = session.Initialized?.ProtocolVersion == 2 ? "ACP v2" : "ACP";
                // Rebuild history from session/load replay only when nothing is on screen yet
                // (reopened tab / app restart); a reconnect in a live tab already shows it.
                _acceptReplay = Timeline.Count == 0;
                ClearReplayBuffer();
            });
            if (!IsCurrentConnect(generation, attempt.Cancellation))
            {
                await CleanupFailedSessionAsync(session, createdHandler).ConfigureAwait(false);
                return;
            }

            _hasConnectedOnce = true;

            var started = await session.StartAsync(
                WorkingDirectory,
                additionalDirectories: additionalDirectories,
                resumeSessionId: requestedResumeId,
                cancellationToken: ct).ConfigureAwait(false);
            if (!IsCurrentConnect(generation, attempt.Cancellation))
            {
                await CleanupFailedSessionAsync(session, createdHandler).ConfigureAwait(false);
                return;
            }

            var desiredPermission = Composer.SelectedPermissionId ?? PermissionModes.Default;

            var appliedStart = false;
            var needsLocalTranscriptHydration = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentConnect(generation, attempt.Cancellation)) return;
                appliedStart = true;
                AcpProtocolBadgeText = session.Initialized?.ProtocolVersion == 2 ? "ACP v2" : "ACP";
                AuthMethods.Clear();
                OnPropertyChanged(nameof(HasAuthMethods));
                PersistAcpSessionId(started.SessionId);
                InitAgyTranscriptMonitor(started.SessionId);
                if (!string.IsNullOrWhiteSpace(requestedResumeId) && started.Kind == "new" && _acceptReplay)
                {
                    // session/load fell back to session/new -> discard any partial replay buffer without touching Timeline.
                    ClearReplayBuffer();
                    _acceptReplay = false;
                }
                FinishHistoryReplay();
                needsLocalTranscriptHydration = !string.IsNullOrWhiteSpace(requestedResumeId)
                    && (string.Equals(started.Kind, "load", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(started.Kind, "resume", StringComparison.OrdinalIgnoreCase))
                    && Timeline.Count == 0
                    && (string.Equals(AgentId, "codex", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(AgentId, "claude", StringComparison.OrdinalIgnoreCase));
                _pluginAgents?.NotifySessionStarted(_item.Id, AgentId, AgentName, _item.DisplayTitle, WorkingDirectory);
                Composer.UpdateFromSession(
                    session.Initialized,
                    session.Modes ?? started.Modes,
                    session.Models ?? started.Models,
                    session.ConfigOptions.Count > 0 ? session.ConfigOptions : started.ConfigOptions,
                    session.AvailableCommands,
                    preserveConfiguredPermission: true);
                _confirmedModelId = Composer.SelectedModelId;
                OnStatsSessionStarted(
                    started.SessionId,
                    resolvedAccountId,
                    _confirmedModelId ?? _desiredModelId,
                    isResumed: !string.IsNullOrWhiteSpace(requestedResumeId) && !string.Equals(started.Kind, "new", StringComparison.OrdinalIgnoreCase));
                State = AgentGuiState.Ready;
                OnPropertyChanged(nameof(CanLogout));
                OnPropertyChanged(nameof(CanForkSession));
                OnPropertyChanged(nameof(CanListSessions));
                ForkSessionCommand.NotifyCanExecuteChanged();
                SideQuestCommand.NotifyCanExecuteChanged();
                LogoutCommand.NotifyCanExecuteChanged();
                RefreshDiagnostics();
            });
            if (!appliedStart)
            {
                await CleanupFailedSessionAsync(session, createdHandler).ConfigureAwait(false);
                return;
            }
            if (needsLocalTranscriptHydration)
            {
                await HydrateLocalTranscriptFallbackAsync(
                    started.SessionId,
                    plan.Environment,
                    generation,
                    attempt.Cancellation,
                    ct).ConfigureAwait(false);
            }
            // Evidence is written once, atomically with the session it belongs to; a later profile edit does not
            // rewrite what the live child process was actually started with.

            // Feed managed provider models immediately into the GUI model picker; otherwise fall back to third-party discovery.
            if (resolvedProvider is not null)
            {
                var providerModels = resolvedProvider.Models
                    .Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id))
                    .Select(m => new AgentOption
                    {
                        Id = !string.IsNullOrWhiteSpace(resolvedModelPrefix) && !m.Id.StartsWith(resolvedModelPrefix, StringComparison.OrdinalIgnoreCase)
                            ? resolvedModelPrefix + m.Id
                            : m.Id,
                        Label = m.EffectiveLabel,
                        Note = resolvedProvider.Name,
                    })
                    .ToList();
                if (providerModels.Count > 0)
                {
                    SetUi(() => Composer.MergeSupplementalModels(providerModels));
                }
            }
            else if (_modelDiscovery is not null
                && _definition.Capabilities.Model?.Discover is { } discover
                && !string.Equals(discover.Kind, "command", StringComparison.OrdinalIgnoreCase))
            {
                _ = DiscoverSupplementalModelsAsync(installation?.Path ?? "", plan.Environment, ct);
            }

            if (!IsCurrentConnect(generation, attempt.Cancellation))
            {
                await CleanupFailedSessionAsync(session, createdHandler).ConfigureAwait(false);
                return;
            }

            // Apply configured AgentMode permission (unless fullAccessArgs already granted full access at process launch).
            var launchedWithFullArgs = desiredPermission == PermissionModes.Full
                && _definition.Acp?.FullAccessArgs is { Count: > 0 };
            if (_definition.Acp?.PermissionStrategy == AcpPermissionStrategy.AgentMode
                && !launchedWithFullArgs
                && !string.IsNullOrEmpty(desiredPermission))
            {
                await ApplyPermissionAsync(desiredPermission).ConfigureAwait(false);
            }

            // Apply requested launch/profile model, effort, and fast mode when the session started on a different default.
            if (!_hasSyncedInitialPreferences)
            {
                _hasSyncedInitialPreferences = true;
                await ApplyInitialLaunchPreferencesAsync(session, ct).ConfigureAwait(false);
            }

            if (!_initialPromptSent && !string.IsNullOrWhiteSpace(_item.Launch?.Prompt))
            {
                Task? pump = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || _session is null) return;
                    if (!_initialPromptSent && _item.Launch is { } launch && !string.IsNullOrWhiteSpace(launch.Prompt))
                    {
                        _initialPromptSent = true;
                        var firstPrompt = launch.Prompt.Trim();
                        var parsedInitialCollab = CollabEnvelope.TryExtractCorrelation(firstPrompt);
                        var initialThreadId = launch.CollabThreadId ?? parsedInitialCollab?.ThreadId;
                        var initialTaskId = launch.CollabTaskId ?? parsedInitialCollab?.TaskId;
                        var initialDeliveryId = launch.CollabDeliveryId;
                        var initialCallerLabel = string.IsNullOrWhiteSpace(_item.CollabOriginSession)
                            ? parsedInitialCollab?.FromLabel
                            : _item.CollabOriginSession.Trim();
                        var initialCallerDevice = string.IsNullOrWhiteSpace(_item.CollabOriginDevice)
                            ? null
                            : _item.CollabOriginDevice.Trim();
                        var initialTurn = new CollabTurnRef(initialThreadId, initialTaskId, initialDeliveryId,
                            CallerLabel: initialCallerLabel, CallerDevice: initialCallerDevice);
                        var isInitialCollab = initialTurn.HasIdentity;
                        var initialExpectReply = parsedInitialCollab?.ExpectsReply ?? isInitialCollab;
                        if (isInitialCollab && _collab?.IsInitialLaunchDeliveryCancelled(_item.Id, initialTurn) == true)
                        {
                            launch.Prompt = null;
                            if (QueuedPrompts.Count > 0 && !_isTurnActive && !IsTurnActive)
                            {
                                pump = StartPumpAsync();
                            }
                            return;
                        }
                        if (isInitialCollab)
                        {
                            TrackOwnedCollabDelivery(initialDeliveryId);
                        }
                        if (_isTurnActive || IsTurnActive)
                        {
                            EnqueuePrompt(firstPrompt, [], initialThreadId, initialTaskId, initialDeliveryId,
                                collabExpectReply: initialExpectReply,
                                collabCallerLabel: initialCallerLabel,
                                collabCallerDevice: initialCallerDevice);
                            return;
                        }
                        pump = StartPumpAsync(CreateQueuedPrompt(firstPrompt, [], initialThreadId, initialTaskId, initialDeliveryId,
                            collabExpectReply: initialExpectReply,
                            collabCallerLabel: initialCallerLabel,
                            collabCallerDevice: initialCallerDevice));
                    }
                    else if (QueuedPrompts.Count > 0 && !_isTurnActive && !IsTurnActive)
                    {
                        pump = StartPumpAsync();
                    }
                });
                if (pump is not null)
                {
                    await pump.ConfigureAwait(false);
                }
            }
            else
            {
                Task? pump = null;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!_disposed && _session is not null && QueuedPrompts.Count > 0 && !_isTurnActive && !IsTurnActive)
                    {
                        pump = StartPumpAsync();
                    }
                });
                if (pump is not null)
                {
                    await pump.ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled due to close/reconnect.
            ReleaseActiveCredentialLeases(onlyGeneration: generation);
            await CleanupFailedSessionAsync(createdSession, createdHandler).ConfigureAwait(false);
        }
        catch (AcpAuthRequiredException authEx)
        {
            ReleaseActiveCredentialLeases(onlyGeneration: generation);
            if (!IsCurrentConnect(generation, attempt.Cancellation))
            {
                await CleanupFailedSessionAsync(createdSession, createdHandler).ConfigureAwait(false);
                return;
            }
            // Keep _session alive for RunAuthMethodAsync when this attempt is still current,
            // and atomically discard queued collab work on UI thread before notifying coordinator.
            HashSet<string> discardedOwned = [];
            var hadCollab = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentConnect(generation, attempt.Cancellation)) return;
                PopulateAuthMethods(authEx.AuthMethods.Count > 0 ? authEx.AuthMethods : _session?.Initialized?.AuthMethods);
                IsAuthRequired = true;
                State = AgentGuiState.Disconnected;
                (discardedOwned, hadCollab) = DiscardQueuedCollabPromptsAndTakeOwnedOnUi();
                RefreshDiagnostics();
                OnPropertyChanged(nameof(ShowEmptyState));
            });
            NotifyCollabSessionAbortedForDiscarded(
                $"{AgentName} needs to be signed in again before it can continue.",
                discardedOwned,
                hadCollab);
        }
        catch (Exception ex)
        {
            ReleaseActiveCredentialLeases(onlyGeneration: generation);
            var stderrSnapshot = createdSession?.GetStderrSnapshot();
            await CleanupFailedSessionAsync(createdSession, createdHandler).ConfigureAwait(false);
            if (!IsCurrentConnect(generation, attempt.Cancellation)) return;
            HashSet<string> discardedOwned = [];
            var hadCollab = false;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentConnect(generation, attempt.Cancellation)) return;
                ErrorBanner = ex.Message;
                State = AgentGuiState.Error;
                (discardedOwned, hadCollab) = DiscardQueuedCollabPromptsAndTakeOwnedOnUi();
                if (!string.IsNullOrEmpty(stderrSnapshot))
                {
                    DiagnosticsText = stderrSnapshot;
                    OnPropertyChanged(nameof(HasDiagnostics));
                }
                else
                {
                    RefreshDiagnostics();
                }
                OnPropertyChanged(nameof(HasErrorBanner));
                OnPropertyChanged(nameof(ShowEmptyState));
            });
            NotifyCollabSessionAbortedForDiscarded(
                $"{AgentName} failed to connect: {ex.Message}",
                discardedOwned,
                hadCollab);
        }
        finally
        {
            if (!leasesCommitted)
            {
                collabLease?.Dispose();
                botScheduleLease?.Dispose();
                pluginMcpLease?.Dispose();
            }
            lock (_credentialLeaseGate)
            {
                if (ReferenceEquals(_connectCts, attempt.Cancellation))
                {
                    _connectCts = null;
                }
            }
            attempt.Cancellation.Dispose();
        }
    }

    private async Task CleanupFailedSessionAsync(IAcpSession? session, Action<AcpRuntimeEvent>? handler)
    {
        if (session is null) return;
        if (handler is not null)
        {
            session.EventReceived -= handler;
        }
        lock (_credentialLeaseGate)
        {
            if (ReferenceEquals(_session, session))
            {
                _session = null;
                _sessionEventHandler = null;
                _launchedEvidence = null;
            }
        }
        try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private QueuedPrompt CreateQueuedPrompt(
        string text,
        IReadOnlyList<AcpPromptAttachment> attachments,
        string? collabThreadId = null,
        string? collabTaskId = null,
        string? collabDeliveryId = null,
        bool collabExpectReply = false,
        bool isTransferredSteering = false,
        string? collabCallerLabel = null,
        string? collabCallerDevice = null) =>
        new(
            text,
            attachments,
            onSendNow: SendQueuedPromptNowAsync,
            onEdit: EditQueuedPrompt,
            onMoveUp: MoveQueuedPromptUp,
            onMoveDown: MoveQueuedPromptDown,
            onRemove: RemoveQueuedPrompt,
            collabThreadId: collabThreadId,
            collabTaskId: collabTaskId,
            collabDeliveryId: collabDeliveryId,
            collabExpectReply: collabExpectReply,
            isTransferredSteering: isTransferredSteering,
            collabCallerLabel: collabCallerLabel,
            collabCallerDevice: collabCallerDevice);

    private void EnqueuePrompt(
        string text,
        IReadOnlyList<AcpPromptAttachment> attachments,
        string? collabThreadId = null,
        string? collabTaskId = null,
        string? collabDeliveryId = null,
        bool collabExpectReply = false,
        string? collabCallerLabel = null,
        string? collabCallerDevice = null)
    {
        QueuedPrompts.Add(CreateQueuedPrompt(text, attachments, collabThreadId, collabTaskId, collabDeliveryId,
            collabExpectReply, collabCallerLabel: collabCallerLabel, collabCallerDevice: collabCallerDevice));
        RefreshQueueState();
    }

    private (string Text, List<AcpPromptAttachment> Attachments, CollabTurnRef? CollabTurn, bool CollabExpectReply)? CaptureComposerPrompt()
    {
        var text = InputText.Trim();
        if (text.Length == 0 && Attachments.Count == 0 && Quotes.Count == 0) return null;

        var attached = CurrentDraftAttachments();
        var prompt = QuoteText.Compose(Quotes.Select(static q => q.Text), text);
        var draftCollab = _draftCollabTurn;
        var draftExpectReply = _draftCollabExpectReply;
        _draftCollabTurn = null;
        _draftCollabExpectReply = false;
        _populatingDraftCollab = true;
        try
        {
            InputText = "";
        }
        finally
        {
            _populatingDraftCollab = false;
        }
        ClearDraftMentions();
        Attachments.Clear();
        Quotes.Clear();
        IsCommandPopupOpen = false;
        IsFilePopupOpen = false;
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionStateChanged();

        if (text.Length > 0 && (_promptHistory.Count == 0 || _promptHistory[^1] != text))
        {
            _promptHistory.Add(text);
        }
        _historyCursor = -1;
        return (prompt, attached, draftCollab, draftExpectReply);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteComposerAction), AllowConcurrentExecutions = true)]
    public Task ComposerActionAsync()
    {
        if (CanSend)
        {
            return SendPromptAsync();
        }
        if (IsTurnActive)
        {
            return CancelTurnAsync();
        }
        return Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    public async Task SendPromptAsync()
    {
        if (CaptureComposerPrompt() is not { } captured) return;

        // Direct relay mode: send straight to every @-mentioned existing session (one shared thread) without burning a
        // turn here.
        var directTargets = captured.Attachments.Where(a => a.Kind == "session").Select(a => a.Path).Distinct(StringComparer.Ordinal).ToList();
        if (IsDirectRelayMode && _collab is not null && directTargets.Count > 0)
        {
            if (captured.CollabTurn is { HasIdentity: true } relayedDraft)
            {
                ReleaseOwnedCollabDelivery(relayedDraft.DeliveryId);
                if (captured.CollabExpectReply)
                {
                    _collab.NotifyTurnAborted(_item.Id, "The edited collaboration prompt was redirected.", failed: false, relayedDraft);
                }
                else
                {
                    _collab.ReleaseCollabDelivery(_item.Id, relayedDraft.DeliveryId);
                }
            }
            var body = string.IsNullOrWhiteSpace(captured.Text) ? "(ping)" : captured.Text;
            var thread = await _collab.SendUserBroadcastAsync(_item.Id, directTargets, body);
            SetUi(() =>
            {
                IsDirectRelayMode = false;
                if (thread is not null)
                {
                    ActiveCollabThread = BuildThreadPanel(thread);
                    RefreshCollabTopology();
                }
            });
            return;
        }

        var prompt = CreateQueuedPrompt(
            captured.Text,
            captured.Attachments,
            captured.CollabTurn?.ThreadId,
            captured.CollabTurn?.TaskId,
            captured.CollabTurn?.DeliveryId,
            captured.CollabExpectReply);

        if (_session is null)
        {
            QueuedPrompts.Add(prompt);
            RefreshQueueState();
            return;
        }

        // If a turn is currently active (Working or Waiting for approval/question), queue this follow-up.
        if (_isTurnActive || IsTurnActive)
        {
            QueuedPrompts.Add(prompt);
            RefreshQueueState();
            return;
        }

        var pumpTask = StartPumpAsync(prompt);
        // Release captured attachments (e.g. large base64 images) from this async state machine while the turn runs.
        captured = default;
        prompt = null!;
        await pumpTask;
    }

    /// <summary>Interrupts any active turn gracefully and immediately sends the composer's message.</summary>
    [RelayCommand(CanExecute = nameof(CanSendNow), AllowConcurrentExecutions = true)]
    public async Task SendPromptNowAsync()
    {
        if (_session is null) return;
        if (CaptureComposerPrompt() is not { } captured) return;

        var prompt = CreateQueuedPrompt(
            captured.Text,
            captured.Attachments,
            captured.CollabTurn?.ThreadId,
            captured.CollabTurn?.TaskId,
            captured.CollabTurn?.DeliveryId,
            captured.CollabExpectReply);
        captured = default;
        if (_isTurnActive || IsTurnActive)
        {
            var interruptTask = InterruptAndSendAsync(prompt);
            prompt = null!;
            await interruptTask;
            return;
        }

        var pumpTask = StartPumpAsync(prompt);
        prompt = null!;
        await pumpTask;
    }

    /// <summary>Promotes a queued prompt and sends it immediately (gracefully interrupting any active turn).</summary>
    public async Task SendQueuedPromptNowAsync(QueuedPrompt item)
    {
        if (_disposed || _session is null) return;
        if (!QueuedPrompts.Remove(item)) return;
        RefreshQueueState();

        if (_isTurnActive || IsTurnActive)
        {
            await InterruptAndSendAsync(item);
            return;
        }

        await StartPumpAsync(item);
    }

    /// <summary>Moves a queued prompt back into the composer for editing without losing any existing draft.</summary>
    public void EditQueuedPrompt(QueuedPrompt item)
    {
        var idx = QueuedPrompts.IndexOf(item);
        if (idx < 0) return;
        QueuedPrompts.RemoveAt(idx);

        var existingText = QuoteText.Compose(Quotes.Select(static q => q.Text), InputText.Trim());
        var existingAttachments = CurrentDraftAttachments();
        var existingDraftCollab = _draftCollabTurn;
        var existingDraftExpectReply = _draftCollabExpectReply;
        _draftCollabTurn = null;
        _draftCollabExpectReply = false;
        if (existingText.Length > 0 || existingAttachments.Count > 0)
        {
            QueuedPrompts.Add(CreateQueuedPrompt(
                existingText,
                existingAttachments,
                existingDraftCollab?.ThreadId,
                existingDraftCollab?.TaskId,
                existingDraftCollab?.DeliveryId,
                existingDraftExpectReply));
        }
        else if (existingDraftCollab is { HasIdentity: true })
        {
            _draftCollabTurn = existingDraftCollab;
            _draftCollabExpectReply = existingDraftExpectReply;
            AbandonDraftCollabTurn("The edited collaboration prompt was replaced.");
        }

        Attachments.Clear();
        Quotes.Clear();
        OnPropertyChanged(nameof(HasQuotes));
        ClearDraftMentions();
        foreach (var att in item.Attachments)
        {
            if (Octopus.Core.Agents.CollabMentionKinds.IsCollab(att.Kind) && !string.IsNullOrEmpty(att.DisplayName))
            {
                // Mentions travel as attachments once captured; bring them back as inline tokens.
                _draftMentions.Add(new MentionToken(att.Kind, att.Path, att.DisplayName, att.MimeType));
                continue;
            }
            if (att.Kind == "image" && !string.IsNullOrEmpty(att.DisplayName) && item.Text.Contains("#" + att.DisplayName, StringComparison.Ordinal))
            {
                _draftMentions.Add(MentionText.BuildImageToken(att.DisplayName));
            }
            Attachments.Add(AttachmentChipViewModel.Removable(att, RemoveAttachment));
        }
        PublishMentionTokens();
        _draftCollabTurn = item.CollabTurn;
        _draftCollabExpectReply = item.CollabExpectReply;
        _populatingDraftCollab = true;
        try
        {
            InputText = item.Text;
        }
        finally
        {
            _populatingDraftCollab = false;
        }
        ComposerCaretIndex = item.Text.Length;
        OnPropertyChanged(nameof(HasAttachments));
        NotifyComposerActionStateChanged();
        RefreshQueueState();
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    public void MoveQueuedPromptUp(QueuedPrompt item)
    {
        var idx = QueuedPrompts.IndexOf(item);
        if (idx <= 0) return;
        QueuedPrompts.Move(idx, idx - 1);
        RefreshQueueState();
    }

    public void MoveQueuedPromptDown(QueuedPrompt item)
    {
        var idx = QueuedPrompts.IndexOf(item);
        if (idx < 0 || idx >= QueuedPrompts.Count - 1) return;
        QueuedPrompts.Move(idx, idx + 1);
        RefreshQueueState();
    }

    public void RemoveQueuedPrompt(QueuedPrompt item)
    {
        if (!QueuedPrompts.Remove(item)) return;
        if (item.CollabTurn is { HasIdentity: true } removedTurn)
        {
            ReleaseOwnedCollabDelivery(removedTurn.DeliveryId);
            if (item.CollabExpectReply)
            {
                _collab?.NotifyTurnAborted(_item.Id, "The queued collaboration prompt was removed by the user.", failed: false, removedTurn);
            }
            else
            {
                _collab?.ReleaseCollabDelivery(_item.Id, removedTurn.DeliveryId);
            }
        }
        RefreshQueueState();
    }

    [RelayCommand]
    private void ToggleQueueExpanded() => IsQueueExpanded = !IsQueueExpanded;

    [RelayCommand(CanExecute = nameof(ShowResumeQueueButton), AllowConcurrentExecutions = true)]
    public async Task ResumeQueueAsync()
    {
        if (_disposed || _session is null || QueuedPrompts.Count == 0) return;
        IsQueuePaused = false;
        RefreshQueueState();
        if (_isTurnActive || IsTurnActive) return;
        await StartPumpAsync();
    }

    private async Task InterruptAndSendAsync(QueuedPrompt urgent)
    {
        if (_disposed || _session is null) return;

        // Transfer active collaboration ownership at most once when steering an active collab turn
        // with a manual message, keeping _ownedCollabDeliveryIds intact and marking the prompt as transferred steering.
        if (!urgent.HasCollabIdentity
            && (_isTurnActive || IsTurnActive)
            && _activeCollabTurn is { HasIdentity: true } activeCollab
            && !_activeCollabTransferred)
        {
            _activeCollabTransferred = true;
            urgent = CreateQueuedPrompt(
                urgent.Text,
                urgent.Attachments,
                activeCollab.ThreadId,
                activeCollab.TaskId,
                activeCollab.DeliveryId,
                _activeCollabExpectReply,
                isTransferredSteering: true);
        }

        // If another urgent prompt was already waiting for cancellation, keep it at the head of the queue.
        if (_urgentPrompt is { } previousUrgent)
        {
            QueuedPrompts.Insert(0, previousUrgent);
            RefreshQueueState();
        }
        _urgentPrompt = urgent;
        _manualStopRequested = false;

        if (_isTurnActive || IsTurnActive)
        {
            await RequestCancelActiveTurnAsync(isManualStop: false);
            if (_pumpTask is { } pump)
            {
                await pump;
            }
        }

        // Guard against the narrow window where the previous pump exited just as _urgentPrompt was set.
        if (!_disposed && ReferenceEquals(_urgentPrompt, urgent))
        {
            _urgentPrompt = null;
            await StartPumpAsync(urgent);
        }
    }

    private Task StartPumpAsync(QueuedPrompt? initialPrompt = null)
    {
        if (_pumpTask is { IsCompleted: false })
        {
            if (initialPrompt is not null)
            {
                QueuedPrompts.Insert(0, initialPrompt);
                RefreshQueueState();
            }
            return _pumpTask;
        }

        _pumpTask = RunTurnPumpAsync(initialPrompt);
        return _pumpTask;
    }

    private async Task RunTurnPumpAsync(QueuedPrompt? initialPrompt)
    {
        var next = initialPrompt;
        while (!_disposed && _session is { } activeSession)
        {
            if (next is null)
            {
                if (_urgentPrompt is { } urgent)
                {
                    _urgentPrompt = null;
                    next = urgent;
                }
                else if (!_manualStopRequested && !IsQueuePaused && State == AgentGuiState.Ready && QueuedPrompts.Count > 0)
                {
                    next = QueuedPrompts[0];
                    QueuedPrompts.RemoveAt(0);
                    RefreshQueueState();
                }
                else
                {
                    break;
                }
            }

            // Claim collaboration delivery before starting the turn; transferred steering prompts downgrade cleanly
            // to ordinary user turns if the original collaboration turn already settled.
            var effectiveTurn = next.CollabTurn;
            var effectiveExpectReply = next.CollabExpectReply;
            if (effectiveTurn is { HasIdentity: true } candidateTurn && _collab is not null)
            {
                if (next.IsTransferredSteering)
                {
                    if (_collab.IsInitialLaunchDeliveryCancelled(_item.Id, candidateTurn))
                    {
                        ReleaseOwnedCollabDelivery(candidateTurn.DeliveryId);
                        effectiveTurn = null;
                        effectiveExpectReply = false;
                    }
                }
                else if (!_collab.TryClaimCollabDelivery(_item.Id, candidateTurn))
                {
                    ReleaseOwnedCollabDelivery(candidateTurn.DeliveryId);
                    next = null;
                    continue;
                }
            }

            if (_budgetGuard is not null)
            {
                var decision = _budgetGuard.CheckLaunch(
                    AgentId,
                    WorkingDirectory,
                    isBackground: effectiveTurn is not null,
                    consumeOneTimeBypass: effectiveTurn is null);
                if (!decision.Allowed)
                {
                    await RunOnUiAsync(() =>
                    {
                        ErrorBanner = decision.BlockedReason ?? "Usage budget limit reached.";
                        IsQueuePaused = true;
                    });
                    break;
                }
                if (!string.IsNullOrWhiteSpace(decision.OverrideModelId)
                    && !string.Equals(_confirmedModelId, decision.OverrideModelId, StringComparison.OrdinalIgnoreCase))
                {
                    await ApplyModelAsync(decision.OverrideModelId);
                }
            }

            _manualStopRequested = false;
            await ExecutePromptAsync(activeSession, next.Text, next.Attachments, effectiveTurn, effectiveExpectReply);
            next = null;

            // 1. An urgent "Send Now" prompt always dispatches immediately after the cancelled turn settles.
            if (_urgentPrompt is not null && State is not (AgentGuiState.Disconnected or AgentGuiState.Error))
            {
                if (State != AgentGuiState.Ready) SetUi(() => State = AgentGuiState.Ready);
                continue;
            }

            // 2. Manual Stop pauses automatic queue draining so remaining queued prompts stay safe for user review.
            if (_manualStopRequested)
            {
                _manualStopRequested = false;
                if (QueuedPrompts.Count > 0)
                {
                    SetUi(() =>
                    {
                        IsQueuePaused = true;
                        RefreshQueueState();
                    });
                }
                break;
            }

            if (State != AgentGuiState.Ready || IsQueuePaused || QueuedPrompts.Count == 0)
            {
                break;
            }
        }
    }

    private async Task ExecutePromptAsync(
        IAcpSession session,
        string text,
        IReadOnlyList<AcpPromptAttachment> attached,
        CollabTurnRef? collabTurn = null,
        bool collabExpectReply = false)
    {
        if (collabTurn is { HasIdentity: true }
            && string.IsNullOrWhiteSpace(collabTurn.CallerLabel)
            && CollabEnvelope.TryExtractCorrelation(text)?.FromLabel is { Length: > 0 } fromLabel)
        {
            collabTurn = collabTurn with { CallerLabel = fromLabel };
        }
        var operationId = collabTurn?.TaskId;
        var turnStartedAt = DateTimeOffset.UtcNow;
        var turnSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var myEpoch = Interlocked.Increment(ref _turnEpochSeq);
        _dropLateTurnEvents = false;
        Volatile.Write(ref _cancelledTurnEpoch, 0);
        Volatile.Write(ref _currentTurnEpoch, myEpoch);
        _activeTurnSettled = turnSettled;
        _activeCollabTurn = collabTurn;
        _activeCollabExpectReply = collabExpectReply;
        _activeCollabTransferred = false;
        _isTurnActive = true;
        _activeOperationId = operationId;
        TurnStarted?.Invoke(_item.Id, operationId);
        var telemetryStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
        _telemetry?.RecordTurnStart(_item.Id, AgentId, AgentName, Composer.SelectedModelId ?? _desiredModelId);
        _pluginAgents?.NotifyTurnStarted(_item.Id, AgentId, Composer.SelectedModelId ?? _desiredModelId);
        OnStatsTurnStarted();

        var correlation = BuildCollabCorrelation(text, collabTurn, collabExpectReply);
        var userTurn = new UserTurnItem(text, attached, ReusePrompt, trustLocalAttachmentFiles: true)
        {
            CollabCorrelation = correlation,
        };
        var assistantTurn = CreateAssistantTurnItem();
        assistantTurn.CollabCorrelation = correlation;
        _activeTurn = assistantTurn;
        _uiActiveTurnEpoch = myEpoch;
        EnsureLiveTickTimer();
        PruneFinishedForegroundSubagents();
        Timeline.Add(userTurn);
        Timeline.Add(assistantTurn);
        IsPinnedToBottom = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        ScrollToBottomRequested?.Invoke(this, true);

        if (!_titledFromPrompt && text.Length > 0 && !userTurn.IsCollabMessage)
        {
            _titledFromPrompt = true;
            var shortTitle = text.Length > 48 ? text[..48] + "…" : text;
            _projects.SetItemTitle(_item.Id, shortTitle);
        }

        State = AgentGuiState.Working;
        _turnCts?.Dispose();
        _turnCts = new CancellationTokenSource();

        var keepOwnership = false;
        try
        {
            var promptToSend = text;
            var acpAttachments = attached;
            var collabMentions = attached.Where(a => Octopus.Core.Agents.CollabMentionKinds.IsCollab(a.Kind)).ToList();
            if (collabMentions.Count > 0 && _collab is not null)
            {
                var refs = collabMentions.Select(a => new CollabMentionReference(a.Kind, a.Path, a.DisplayName, a.MimeType)).ToList();
                promptToSend = text + _collab.FormatMentionContextBlock(_item.Id, refs);
                acpAttachments = attached.Where(a => !Octopus.Core.Agents.CollabMentionKinds.IsCollab(a.Kind)).ToList();
            }
            var pluginMentions = acpAttachments.Where(a => a.Kind == "plugin").ToList();
            if (pluginMentions.Count > 0 && _pluginAgents is not null)
            {
                foreach (var pm in pluginMentions)
                {
                    var sep = pm.Path.IndexOf("::", StringComparison.Ordinal);
                    if (sep <= 0) continue;
                    var providerId = pm.Path[..sep];
                    var ctxItemId = pm.Path[(sep + 2)..];
                    var block = await _pluginAgents.ResolveContextAsync(providerId, ctxItemId, WorkingDirectory, AgentId, _turnCts.Token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(block))
                    {
                        promptToSend += block;
                    }
                }
                acpAttachments = acpAttachments.Where(a => a.Kind != "plugin").ToList();
            }
            if (!_pluginInstructionsApplied && _pluginLaunchInstructions.Count > 0)
            {
                _pluginInstructionsApplied = true;
                promptToSend = string.Join("\n\n", _pluginLaunchInstructions) + "\n\n" + promptToSend;
            }
            if (_pluginPromptSuffixes.Count > 0)
            {
                promptToSend += "\n\n" + string.Join("\n\n", _pluginPromptSuffixes);
            }

            var promptResult = await session.PromptAsync(promptToSend, acpAttachments, _turnCts.Token);
            var turnElapsedSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(telemetryStartTs).TotalSeconds;
            var stopNotice = FormatStopReasonNotice(promptResult.StopReason);
            var stopKind = ClassifyStopKind(promptResult.StopReason, _manualStopRequested);
            string? finalMarkdown = null;
            await RunOnUiAsync(() =>
            {
                DrainEventQueue();
                if (promptResult.Usage is { TotalTokens: > 0 } turnUsage)
                {
                    _budgetGuard?.ReportTurnTokens(turnUsage.TotalTokens);
                    if (ContextSize == 0)
                    {
                        ContextUsed = turnUsage.TotalTokens;
                        OnPropertyChanged(nameof(HasContextUsage));
                        OnPropertyChanged(nameof(ContextUsageText));
                        OnPropertyChanged(nameof(ContextUsagePercent));
                        OnPropertyChanged(nameof(ContextUsageTooltip));
                        NotifyUsagePresentationProperties();
                    }
                }
                _telemetry?.RecordTurnComplete(_item.Id, AgentId, AgentName, Composer.SelectedModelId ?? _desiredModelId, promptResult.Usage, turnElapsedSeconds);
                _pluginAgents?.NotifyTurnFinished(_item.Id, AgentId, promptResult.StopReason, promptResult.StopReason == "cancelled", turnElapsedSeconds, promptResult.Usage?.TotalTokens ?? 0);
                OnStatsTurnCompleted(promptResult.Usage, promptResult.StopReason, turnElapsedSeconds);
                var closingTurn = _activeTurn ?? assistantTurn;
                if (closingTurn.IsStreaming)
                {
                    closingTurn.Complete(stopReasonNotice: stopNotice, stopReason: promptResult.StopReason, stopKind: stopKind);
                }
                else if (!string.IsNullOrWhiteSpace(stopNotice) || stopKind is not null)
                {
                    closingTurn.Complete(showDuration: false, stopReasonNotice: stopNotice, stopReason: promptResult.StopReason, stopKind: stopKind);
                }
                finalMarkdown = !string.IsNullOrEmpty(closingTurn.MarkdownText)
                    ? closingTurn.MarkdownText
                    : assistantTurn.MarkdownText;
                if (_uiActiveTurnEpoch == myEpoch)
                {
                    _activeTurn = null;
                    _uiActiveTurnEpoch = 0;
                }
                if (State is AgentGuiState.Working or AgentGuiState.Waiting)
                {
                    if (promptResult.StopReason == "cancelled") _pendingStateCancelledOverride = true;
                    State = AgentGuiState.Ready;
                    _pendingStateCancelledOverride = false;
                }
                RefreshDiagnostics();
                EnsureLiveTickTimer();
                if (Subagents.Any(s => s.IsRunning && s.RunsAsynchronously))
                {
                    PollAgySubagents(finalizeMissingTranscript: true);
                }
            });
            if (promptResult.StopReason == "cancelled")
            {
                if (_activeCollabTransferred)
                {
                    keepOwnership = true;
                }
                else
                {
                    NotifyCollabTurnStopped(turnStartedAt, finalMarkdown, collabTurn);
                }
                TurnFinished?.Invoke(_item.Id, operationId, finalMarkdown, true, null);
            }
            else
            {
                if (collabTurn is { HasIdentity: true })
                {
                    if (_collab?.HasUnfinishedDelegationsForTurn(_item.Id, collabTurn) == true)
                    {
                        keepOwnership = true;
                        _collab.NotifyTurnDeferred(_item.Id, collabTurn);
                        SetUi(() => assistantTurn.SetCollabDeferred(true));
                    }
                    else
                    {
                        _collab?.NotifyTurnCompleted(_item.Id, finalMarkdown, collabTurn);
                    }
                }
                else
                {
                    // Explicitly signal a non-collab manual turn so it never consumes a pending collab task.
                    _collab?.NotifyTurnCompleted(_item.Id, finalMarkdown, new CollabTurnRef());
                }
                TurnFinished?.Invoke(_item.Id, operationId, finalMarkdown, false, null);
            }
        }
        catch (OperationCanceledException)
        {
            _dropLateTurnEvents = true;
            Volatile.Write(ref _cancelledTurnEpoch, myEpoch);
            _telemetry?.RecordTurnCancelled(_item.Id);
            var cancelledSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(telemetryStartTs).TotalSeconds;
            await RunOnUiAsync(() =>
            {
                DrainEventQueue();
                OnStatsTurnCancelled(cancelledSeconds);
                var closingTurn = _activeTurn ?? assistantTurn;
                if (closingTurn.IsStreaming) closingTurn.Complete(stopReason: "cancelled", stopKind: _manualStopRequested ? AcpStopKinds.ManualStop : AcpStopKinds.Cancelled);
                if (_uiActiveTurnEpoch == myEpoch)
                {
                    _activeTurn = null;
                    _uiActiveTurnEpoch = 0;
                }
                InterruptRunningAsyncSubagents();
                if (State != AgentGuiState.Disconnected)
                {
                    _pendingStateCancelledOverride = true;
                    State = AgentGuiState.Ready;
                    _pendingStateCancelledOverride = false;
                }
                EnsureLiveTickTimer();
            });
            if (_activeCollabTransferred)
            {
                keepOwnership = true;
            }
            else if (_manualStopRequested)
            {
                NotifyCollabTurnStopped(turnStartedAt, partialText: null, collabTurn);
            }
            else
            {
                keepOwnership = true;
            }
            TurnFinished?.Invoke(_item.Id, operationId, null, true, null);
        }
        catch (AcpRpcException ex) when (ex.Code == -32800)
        {
            _dropLateTurnEvents = true;
            Volatile.Write(ref _cancelledTurnEpoch, myEpoch);
            var cancelledSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(telemetryStartTs).TotalSeconds;
            await RunOnUiAsync(() =>
            {
                DrainEventQueue();
                OnStatsTurnCancelled(cancelledSeconds);
                var closingTurn = _activeTurn ?? assistantTurn;
                if (closingTurn.IsStreaming) closingTurn.Complete(stopReason: "cancelled", stopKind: _manualStopRequested ? AcpStopKinds.ManualStop : AcpStopKinds.Cancelled);
                if (_uiActiveTurnEpoch == myEpoch)
                {
                    _activeTurn = null;
                    _uiActiveTurnEpoch = 0;
                }
                InterruptRunningAsyncSubagents();
                if (State != AgentGuiState.Disconnected)
                {
                    _pendingStateCancelledOverride = true;
                    State = AgentGuiState.Ready;
                    _pendingStateCancelledOverride = false;
                }
                EnsureLiveTickTimer();
            });
            if (_activeCollabTransferred)
            {
                keepOwnership = true;
            }
            else if (_manualStopRequested)
            {
                NotifyCollabTurnStopped(turnStartedAt, partialText: null, collabTurn);
            }
            else
            {
                keepOwnership = true;
            }
            TurnFinished?.Invoke(_item.Id, operationId, null, true, null);
        }
        catch (AcpAuthRequiredException authEx)
        {
            var failedSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(telemetryStartTs).TotalSeconds;
            await RunOnUiAsync(() =>
            {
                DrainEventQueue();
                OnStatsTurnFailed(failedSeconds);
                PopulateAuthMethods(authEx.AuthMethods.Count > 0 ? authEx.AuthMethods : _session?.Initialized?.AuthMethods);
                var closingTurn = _activeTurn ?? assistantTurn;
                closingTurn.Complete(AppLangResources.Get(AppLangResourceKind.AgentGuiAuthRequiredTitle), stopKind: AcpStopKinds.Error);
                if (_uiActiveTurnEpoch == myEpoch)
                {
                    _activeTurn = null;
                    _uiActiveTurnEpoch = 0;
                }
                IsAuthRequired = true;
                _pendingStateActivityOverride = ItemActivity.Error;
                State = AgentGuiState.Disconnected;
                _pendingStateActivityOverride = null;
                RefreshDiagnostics();
                EnsureLiveTickTimer();
            });
            var authMsg = $"{AgentName} needs to be signed in again before it can continue.";
            _collab?.NotifyTurnAborted(_item.Id, authMsg, failed: true, collabTurn ?? new CollabTurnRef(), CollabExitReasons.ProcessExited);
            TurnFinished?.Invoke(_item.Id, operationId, null, false, authMsg);
        }
        catch (Exception ex)
        {
            var failedSeconds = System.Diagnostics.Stopwatch.GetElapsedTime(telemetryStartTs).TotalSeconds;
            await RunOnUiAsync(() =>
            {
                DrainEventQueue();
                OnStatsTurnFailed(failedSeconds);
                var closingTurn = _activeTurn ?? assistantTurn;
                // AcpClosedEvent may have marked this turn TransportLost just before the prompt task failed; keep that
                // stronger fact instead of rewriting it as a generic error.
                closingTurn.Complete(ex.Message, stopKind: closingTurn.StopKind ?? AcpStopKinds.Error);
                if (_uiActiveTurnEpoch == myEpoch)
                {
                    _activeTurn = null;
                    _uiActiveTurnEpoch = 0;
                }
                _pendingStateActivityOverride = ItemActivity.Error;
                State = AgentGuiState.Ready;
                _pendingStateActivityOverride = null;
                RefreshDiagnostics();
                EnsureLiveTickTimer();
            });
            var errMsg = $"{AgentName} stopped with an error: {ex.Message}";
            _collab?.NotifyTurnAborted(_item.Id, errMsg, failed: true, collabTurn ?? new CollabTurnRef(), CollabExitReasons.ProcessExited);
            TurnFinished?.Invoke(_item.Id, operationId, null, false, errMsg);
        }
        finally
        {
            if (!keepOwnership && collabTurn is { DeliveryId: { Length: > 0 } delId })
            {
                ReleaseOwnedCollabDelivery(delId);
            }
            _activeCollabTurn = null;
            _activeCollabExpectReply = false;
            _activeCollabTransferred = false;
            Interlocked.CompareExchange(ref _currentTurnEpoch, 0, myEpoch);
            _activeOperationId = null;
            if (_uiActiveTurnEpoch == myEpoch)
            {
                _activeTurn = null;
                _uiActiveTurnEpoch = 0;
            }
            SetUi(EnsureLiveTickTimer);
            _isTurnActive = false;
            if (ReferenceEquals(_activeTurnSettled, turnSettled))
            {
                _activeTurnSettled = null;
            }
            if (ReferenceEquals(_cancellingTurn, turnSettled))
            {
                _cancellingTurn = null;
                SetUi(() => IsCancelling = false);
            }
            turnSettled.TrySetResult();
        }
    }

    private static AcpCollabCorrelationMessage? BuildCollabCorrelation(string text, CollabTurnRef? turn, bool collabExpectReply)
    {
        var parsed = CollabEnvelope.TryExtractCorrelation(text);
        var threadId = turn?.ThreadId ?? parsed?.ThreadId;
        var taskId = turn?.TaskId ?? parsed?.TaskId;
        var deliveryId = turn?.DeliveryId;
        if (string.IsNullOrWhiteSpace(threadId) && string.IsNullOrWhiteSpace(taskId) && string.IsNullOrWhiteSpace(deliveryId))
        {
            return null;
        }
        var expectsReply = turn is { HasIdentity: true }
            ? collabExpectReply
            : (parsed?.ExpectsReply ?? false);
        return new AcpCollabCorrelationMessage
        {
            ThreadId = threadId,
            TaskId = taskId,
            DeliveryId = deliveryId,
            ExpectsReply = expectsReply,
        };
    }

    private void RefreshQueueState()
    {
        for (var i = 0; i < QueuedPrompts.Count; i++)
        {
            var entry = QueuedPrompts[i];
            entry.Position = i + 1;
            entry.CanMoveUp = i > 0;
            entry.CanMoveDown = i < QueuedPrompts.Count - 1;
        }
        if (QueuedPrompts.Count == 0 && IsQueuePaused)
        {
            IsQueuePaused = false;
        }
        OnPropertyChanged(nameof(QueuedCount));
        OnPropertyChanged(nameof(HasQueuedPrompts));
        OnPropertyChanged(nameof(QueuedBadgeText));
        OnPropertyChanged(nameof(FirstQueuedPreview));
        OnPropertyChanged(nameof(ShowCollapsedQueuePreview));
        OnPropertyChanged(nameof(ShowResumeQueueButton));
        ResumeQueueCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void ClearQueuedPrompts()
    {
        List<QueuedPrompt>? removedCollab = null;
        foreach (var q in QueuedPrompts)
        {
            if (q.HasCollabIdentity) (removedCollab ??= []).Add(q);
        }
        QueuedPrompts.Clear();
        IsQueuePaused = false;
        RefreshQueueState();
        if (removedCollab is not null)
        {
            foreach (var q in removedCollab)
            {
                var turn = q.CollabTurn!;
                ReleaseOwnedCollabDelivery(turn.DeliveryId);
                if (q.CollabExpectReply)
                {
                    _collab?.NotifyTurnAborted(_item.Id, "The queued collaboration prompt was cleared by the user.", failed: false, turn);
                }
                else
                {
                    _collab?.ReleaseCollabDelivery(_item.Id, turn.DeliveryId);
                }
            }
        }
    }

    [RelayCommand]
    private void ClearTimeline()
    {
        if (IsTurnActive) return;
        DisposeAndClearTimeline();
        ClearLocalFileImpacts();
        IsPinnedToBottom = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
    }

    /// <summary>
    /// Locates the configuration directory holding a resumed session's transcript when the default or active backend
    /// directory does not contain it:
    /// <list type="bullet">
    /// <item>Claude: a wrapper launcher (<c>profiles.claude.command = "rec"</c>) sets <c>CLAUDE_CONFIG_DIR</c> only
    /// for the CLI it spawns, so the adapter replays <c>session/load</c> history from <c>~/.claude</c>, finds nothing
    /// and opens blank.</item>
    /// <item>Codex: a session created under <c>~/.codex</c>, another account, or a provider home fails
    /// <c>session/load</c> with <c>no rollout found</c> if the active default backend points <c>CODEX_HOME</c>
    /// elsewhere.</item>
    /// </list>
    /// Explicit per-tab / profile environment overrides are always respected.
    /// </summary>
    private IReadOnlyDictionary<string, string>? WithTranscriptConfigDir(
        IReadOnlyDictionary<string, string>? launchEnv,
        string? resumeSessionId,
        IReadOnlyDictionary<string, string> profileEnv,
        IReadOnlyDictionary<string, string>? accountEnv,
        ref IReadOnlyList<string>? unsetEnv,
        ref string? forceUnsetEnv,
        bool isManagedProvider)
    {
        if (string.IsNullOrWhiteSpace(resumeSessionId) || forceUnsetEnv is not null)
        {
            return launchEnv;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        bool HasExplicitBackendPin() =>
            !string.IsNullOrWhiteSpace(_item.Launch?.AccountId)
            || !string.IsNullOrWhiteSpace(_item.Launch?.BackendRef);

        if (string.Equals(AgentId, "claude", StringComparison.OrdinalIgnoreCase))
        {
            const string variable = "CLAUDE_CONFIG_DIR";
            bool Has(IReadOnlyDictionary<string, string>? env) => env is not null && env.Keys.Any(k => comparer.Equals(k, variable));
            string? Get(IReadOnlyDictionary<string, string>? env) =>
                env?.FirstOrDefault(kv => comparer.Equals(kv.Key, variable)).Value;

            if (Has(launchEnv) || Has(profileEnv) || HasExplicitBackendPin())
            {
                return launchEnv;
            }

            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var currentConfigDir = Get(accountEnv) ?? Environment.GetEnvironmentVariable(variable);
                var found = ClaudeSessionLocator.FindOtherDirectory(
                    home,
                    currentConfigDir,
                    WorkingDirectory,
                    resumeSessionId,
                    _appPaths?.DataDirectory);
                if (found is null) return launchEnv;

                var defaultClaudeDir = Path.Combine(home, ".claude");
                var sameAsDefault = string.Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(found)),
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(defaultClaudeDir)),
                    OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

                if (isManagedProvider)
                {
                    unsetEnv = null;
                }

                // Claude reads ~/.claude.json only while CLAUDE_CONFIG_DIR is unset: when redirecting back to ~/.claude
                // from an active account or provider overlay, force-unset CLAUDE_CONFIG_DIR instead of setting it.
                if (sameAsDefault)
                {
                    forceUnsetEnv = variable;
                    return launchEnv;
                }

                var combined = launchEnv is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(launchEnv, StringComparer.Ordinal);
                combined[variable] = found;
                return combined;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return launchEnv;
            }
        }

        if (string.Equals(AgentId, "codex", StringComparison.OrdinalIgnoreCase))
        {
            const string variable = "CODEX_HOME";
            bool Has(IReadOnlyDictionary<string, string>? env) => env is not null && env.Keys.Any(k => comparer.Equals(k, variable));
            string? Get(IReadOnlyDictionary<string, string>? env) =>
                env?.FirstOrDefault(kv => comparer.Equals(kv.Key, variable)).Value;

            // Respect explicit per-tab / profile CODEX_HOME or explicit per-tab account/provider selection.
            if (Has(launchEnv) || Has(profileEnv) || HasExplicitBackendPin())
            {
                return launchEnv;
            }

            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var currentCodexHome = Get(accountEnv) ?? Environment.GetEnvironmentVariable(variable);
                var found = CodexSessionLocator.FindOtherDirectory(home, _appPaths?.DataDirectory, currentCodexHome, resumeSessionId);
                if (found is null) return launchEnv;

                var combined = launchEnv is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(launchEnv, StringComparer.Ordinal);
                combined[variable] = found;
                // When redirecting away from a managed provider overlay home back to the session's own CODEX_HOME,
                // keep native OPENAI_* credentials intact instead of stripping them.
                if (isManagedProvider)
                {
                    unsetEnv = null;
                }
                return combined;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return launchEnv;
            }
        }

        return launchEnv;
    }

    /// <summary>
    /// Fallback when an ACP adapter loads or resumes an existing Codex or Claude session without replaying prior turns
    /// (for example, via <c>session/resume</c> or an empty replay): reads the local transcript off the UI thread and
    /// populates the timeline so the tab never opens blank.
    /// </summary>
    private async Task HydrateLocalTranscriptFallbackAsync(
        string sessionId,
        IReadOnlyDictionary<string, string> environment,
        long generation,
        CancellationTokenSource attemptCancellation,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        IReadOnlyList<SessionTurn>? turns;
        try
        {
            turns = await Task.Run(() =>
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

                if (string.Equals(AgentId, "codex", StringComparison.OrdinalIgnoreCase))
                {
                    var codexHome = environment.FirstOrDefault(kv => comparer.Equals(kv.Key, "CODEX_HOME")).Value;
                    if (string.IsNullOrWhiteSpace(codexHome))
                    {
                        codexHome = Path.Combine(home, ".codex");
                    }
                    var rolloutPath = CodexSessionLocator.FindRolloutFile(codexHome, sessionId);
                    if (rolloutPath is null)
                    {
                        var other = CodexSessionLocator.FindOtherDirectory(home, _appPaths?.DataDirectory, codexHome, sessionId);
                        if (other is not null)
                        {
                            rolloutPath = CodexSessionLocator.FindRolloutFile(other, sessionId);
                        }
                    }
                    return rolloutPath is null ? null : CodexSessionSource.ReadTurnsFromFile(rolloutPath, ct);
                }

                if (string.Equals(AgentId, "claude", StringComparison.OrdinalIgnoreCase))
                {
                    var configDir = environment.FirstOrDefault(kv => comparer.Equals(kv.Key, "CLAUDE_CONFIG_DIR")).Value;
                    var effectiveDir = string.IsNullOrWhiteSpace(configDir) ? Path.Combine(home, ".claude") : configDir;
                    var transcriptPath = ClaudeSessionLocator.FindTranscriptFile(effectiveDir, WorkingDirectory, sessionId);
                    if (transcriptPath is null)
                    {
                        var other = ClaudeSessionLocator.FindOtherDirectory(home, configDir, WorkingDirectory, sessionId, _appPaths?.DataDirectory);
                        if (other is not null)
                        {
                            transcriptPath = ClaudeSessionLocator.FindTranscriptFile(other, WorkingDirectory, sessionId);
                        }
                    }
                    return transcriptPath is null ? null : ClaudeSessionSource.ReadTurnsFromFile(transcriptPath, ct);
                }

                return null;
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return;
        }

        if (turns is null || turns.Count == 0) return;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (!IsCurrentConnect(generation, attemptCancellation) || Timeline.Count > 0) return;

            var built = new List<AgentTimelineItem>();
            AssistantTurnItem? currentAssistant = null;
            var toolSeq = 0;

            AssistantTurnItem EnsureAssistant()
            {
                if (currentAssistant is not null) return currentAssistant;
                currentAssistant = CreateAssistantTurnItem(isReplay: true);
                built.Add(currentAssistant);
                return currentAssistant;
            }

            foreach (var turn in turns)
            {
                switch (turn.Role)
                {
                    case SessionTurnRole.User:
                        currentAssistant?.Complete(showDuration: false);
                        currentAssistant = null;
                        if (!string.IsNullOrWhiteSpace(turn.Text))
                        {
                            built.Add(new UserTurnItem(turn.Text, null, ReusePrompt));
                        }
                        break;

                    case SessionTurnRole.Assistant:
                        if (!string.IsNullOrWhiteSpace(turn.Text))
                        {
                            EnsureAssistant().AppendMessage(turn.Text, null);
                        }
                        break;

                    case SessionTurnRole.Tool:
                        EnsureAssistant().UpsertToolCall(new AcpToolCallUpdate
                        {
                            ToolCallId = $"codex-rollout-tool-{++toolSeq}",
                            Name = turn.ToolName ?? "tool",
                            Title = string.IsNullOrWhiteSpace(turn.Text) ? (turn.ToolName ?? "tool") : turn.Text,
                            Status = "completed",
                            TextOutputs = string.IsNullOrEmpty(turn.Output) ? [] : [turn.Output],
                        });
                        break;
                }
            }

            currentAssistant?.Complete(showDuration: false);
            if (built.Count == 0) return;

            Timeline.AddRange(built);
            if (_promptHistory.Count == 0)
            {
                foreach (var user in built.OfType<UserTurnItem>())
                {
                    if (!user.IsCollabMessage && !string.IsNullOrWhiteSpace(user.PromptText))
                    {
                        _promptHistory.Add(user.PromptText.Trim());
                    }
                }
            }
            _titledFromPrompt = true;
            IsPinnedToBottom = true;
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasTimeline));
            OnPropertyChanged(nameof(ShowJumpToBottom));
            ScrollToBottomRequested?.Invoke(this, true);
        });
    }

    /// <summary>Persists an ACP session id in the owning store. Bot backing items live outside <see cref="IProjectService"/>.</summary>

    private void PersistAcpSessionId(string? sessionId)
    {
        if (_bots?.SetChatSessionId(_item.Id, sessionId, isAcp: true) == true)
        {
            return;
        }
        _projects.SetItemSessionId(_item.Id, sessionId, isAcp: true);
    }

    /// <summary>Starts a clean new ACP session in this tab without carrying the previous session id.</summary>
    [RelayCommand]
    public async Task NewSessionAsync()
    {
        if (IsTurnActive || _isTurnActive) await CancelTurnAsync();
        ResetStatsForNewSession();
        PersistAcpSessionId(null);
        _item.AcpSessionId = null;
        _item.Launch?.SessionId = null;
        _titledFromPrompt = false;
        _urgentPrompt = null;
        _cancellingTurn = null;
        _manualStopRequested = false;
        QueuedPrompts.Clear();
        IsQueuePaused = false;
        IsQueueExpanded = true;
        DisposeAndClearTimeline();
        ResetOrchestrationState();
        ContextUsed = 0;
        ContextSize = 0;
        ContextCostAmount = null;
        ContextCostCurrency = null;
        IsPinnedToBottom = true;
        RefreshQueueState();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        OnPropertyChanged(nameof(HasContextUsage));
        OnPropertyChanged(nameof(ContextUsageText));
        OnPropertyChanged(nameof(ContextUsagePercent));
        OnPropertyChanged(nameof(ContextUsageTooltip));
        NotifyUsagePresentationProperties();
        await ConnectAsync();
    }

    public void ReusePrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (_draftCollabTurn is not null)
        {
            AbandonDraftCollabTurn("The edited collaboration prompt was replaced.");
        }
        InputText = text;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void JumpToBottom()
    {
        IsPinnedToBottom = true;
        ScrollToBottomRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private async Task UseQuickPromptAsync(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;
        if (_draftCollabTurn is not null)
        {
            AbandonDraftCollabTurn("The edited collaboration prompt was replaced.");
        }
        InputText = prompt;
        if (State == AgentGuiState.Ready)
        {
            await SendPromptAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(IsTurnActive), AllowConcurrentExecutions = true)]
    public Task CancelTurnAsync() => RequestCancelActiveTurnAsync(isManualStop: true);

    CollabReportPublication ICollabSessionBridge.ReportStructuredResult(CollabTurnRef turn, Octopus.Remote.Protocol.AcpStructuredResultMessage result)
    {
        var outcome = CollabReportPublication.NoActiveTurn;
        void Apply()
        {
            if (!turn.HasIdentity)
            {
                outcome = CollabReportPublication.NotAttempted;
                return;
            }
            var target = _activeTurn;
            if (target is not { IsStreaming: true }
                || target.CollabCorrelation is not { } active
                || !CollabDeliveryTracker.MatchesTurn(
                    new CollabTurnRef(active.ThreadId, active.TaskId, active.DeliveryId), turn))
            {
                target = Timeline.OfType<AssistantTurnItem>().LastOrDefault(t =>
                    t.IsStreaming
                    && t.CollabCorrelation is { } correlation
                    && CollabDeliveryTracker.MatchesTurn(
                        new CollabTurnRef(correlation.ThreadId, correlation.TaskId, correlation.DeliveryId), turn));
            }
            if (target is not null)
            {
                target.StructuredResult = result;
                outcome = CollabReportPublication.Published;
                return;
            }
            outcome = Timeline.OfType<AssistantTurnItem>().Any(t =>
                t.CollabCorrelation is { } correlation
                && CollabDeliveryTracker.MatchesTurn(
                    new CollabTurnRef(correlation.ThreadId, correlation.TaskId, correlation.DeliveryId), turn))
                ? CollabReportPublication.TurnClosed
                : CollabReportPublication.NoActiveTurn;
        }
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Invoke(Apply);
        return outcome;
    }

    Task ICollabSessionBridge.CancelActiveTurnAsync() =>
        ((ICollabSessionBridge)this).CancelActiveTurnAsync(new CollabTurnRef());

    Task ICollabSessionBridge.CancelActiveTurnAsync(CollabTurnRef target)
    {
        if (_disposed) return Task.CompletedTask;

        Task CancelOnUi()
        {
            if (!_initialPromptSent && _item.Launch is { } launch && !string.IsNullOrWhiteSpace(launch.Prompt))
            {
                var matchesInitial = !target.HasIdentity
                    || CollabDeliveryTracker.MatchesIdentity(
                        launch.CollabThreadId, launch.CollabTaskId, launch.CollabDeliveryId,
                        target.ThreadId, target.TaskId, target.DeliveryId);
                if (matchesInitial)
                {
                    _initialPromptSent = true;
                    launch.Prompt = null;
                    ReleaseOwnedCollabDelivery(launch.CollabDeliveryId);
                }
            }
            if (!_isTurnActive && !IsTurnActive) return Task.CompletedTask;
            if (target.HasIdentity
                && (_activeCollabTurn is not { } active || !CollabDeliveryTracker.MatchesTurn(active, target)))
            {
                return Task.CompletedTask;
            }
            RejectAllPendingApprovals();
            if (State == AgentGuiState.Connecting && QueuedPrompts.Count == 0)
            {
                try { _connectCts?.Cancel(); } catch (ObjectDisposedException) { }
            }
            return RequestCancelActiveTurnAsync(isManualStop: true);
        }

        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            return CancelOnUi();
        }
        return Dispatcher.UIThread.InvokeAsync(CancelOnUi);
    }

    private void RejectAllPendingApprovals()
    {
        foreach (var approval in PendingApprovals)
        {
            if (!approval.IsResolved)
            {
                approval.TryRespond(null);
            }
        }
    }

    /// <summary>
    /// A cancelled turn means different things for collaboration. After Stop it ends the task this session owed (and
    /// cancels what it delegated during the turn). After a "Send now" interrupt the session keeps working, so nothing is settled.
    /// </summary>
    private void NotifyCollabTurnStopped(DateTimeOffset turnStartedAt, string? partialText, CollabTurnRef? collabTurn)
    {
        if (_collab is null || !_manualStopRequested) return;
        var reason = string.IsNullOrWhiteSpace(partialText)
            ? "The user stopped this session before it finished."
            : "The user stopped this session before it finished. Partial output:\n" + (partialText.Length > 1500 ? partialText[..1500] + "…" : partialText);
        _collab.NotifyTurnAborted(_item.Id, reason, failed: false, collabTurn ?? new CollabTurnRef(), CollabExitReasons.CancelledByUser, cancelDelegationsSince: turnStartedAt);
    }

    private async Task RequestCancelActiveTurnAsync(bool isManualStop)
    {
        var session = _session;
        if (session is null || (!_isTurnActive && !IsTurnActive)) return;

        if (isManualStop)
        {
            _manualStopRequested = true;
            RejectAllPendingApprovals();
            if (_urgentPrompt is { } pendingUrgent)
            {
                _urgentPrompt = null;
                QueuedPrompts.Insert(0, pendingUrgent);
                RefreshQueueState();
            }
        }

        var turnSettled = _activeTurnSettled;
        var turnCts = _turnCts;
        if (turnSettled is null || turnSettled.Task.IsCompleted) return;

        // Clicking Stop a second time on the same active turn forces an immediate local abort.
        if (ReferenceEquals(_cancellingTurn, turnSettled))
        {
            MarkCurrentTurnCancelled();
            try { turnCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        _cancellingTurn = turnSettled;
        var settledTask = turnSettled.Task;
        SetUi(() => IsCancelling = true);

        try
        {
            try
            {
                await session.CancelAsync();
            }
            catch
            {
                // Best-effort cancellation notification.
            }

            if (!settledTask.IsCompleted)
            {
                using var graceCts = new CancellationTokenSource();
                var delayTask = Task.Delay(CancelGraceTimeout, graceCts.Token);
                var completed = await Task.WhenAny(settledTask, delayTask);
                if (ReferenceEquals(completed, settledTask))
                {
                    graceCts.Cancel();
                }
                else
                {
                    // Agent did not settle session/prompt within grace window -> force local RPC abort.
                    MarkCurrentTurnCancelled();
                    try { turnCts?.Cancel(); } catch (ObjectDisposedException) { }
                    try { await settledTask.WaitAsync(TimeSpan.FromMilliseconds(500)); } catch { }
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_cancellingTurn, turnSettled))
            {
                _cancellingTurn = null;
                SetUi(() => IsCancelling = false);
            }
        }
    }

    [RelayCommand]
    public Task ReconnectAsync()
    {
        RecordStatsRetry();
        return ConnectAsync();
    }

    /// <summary>Opens a Terminal tab for the same agent and working directory (resuming session if supported).</summary>
    [RelayCommand]
    public void ContinueInTerminal()
    {
        var resumeSupported = _definition.Capabilities.Resume?.ById is { Count: > 0 }
            || _definition.Capabilities.Resume?.ContinueLatest is { Count: > 0 };
        var opts = new AgentLaunchOptions
        {
            Surface = AgentSurface.Terminal,
            Model = Composer.SelectedModelId,
            Effort = Composer.SelectedEffortId,
            Fast = Composer.ShowFastToggle ? Composer.FastMode : null,
            AccountId = _item.Launch?.AccountId,
            SessionId = _definition.Capabilities.Resume?.ById is { Count: > 0 } ? _item.AcpSessionId : null,
            Resume = resumeSupported && _definition.Capabilities.Resume?.ById is null,
        };
        _opener.OpenAgent(_definition.Id, opts, _item.WorkspaceId, _item.WorkingDirectory);
    }

    [RelayCommand]
    private async Task PickImageAsync()
    {
        if (!Composer.SupportsImageAttachments || _pickers is null) return;
        var path = await _pickers.PickImageAsync();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        await AttachFilePathsAsync([path]);
    }

    /// <summary>Attaches dropped or picked file/folder/image paths, honoring the current agent's image capability.</summary>
    public async Task AttachFilePathsAsync(IEnumerable<string> paths)
    {
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        foreach (var attachment in await ReadAttachmentsAsync(paths))
        {
            if (!string.IsNullOrEmpty(attachment.Path)
                && Attachments.Any(c => string.Equals(c.Attachment.Path, attachment.Path, comparison)))
            {
                continue;
            }
            AddAttachment(attachment);
        }
    }

    /// <summary>
    /// Sends a prompt that comes from another device rather than this tab's composer (design/12 §6, G-A): it is
    /// queued like the composer's while a turn runs, and whatever the person here is typing stays where it is.
    /// Returns once the prompt is sent or queued, not when the turn ends; false when there is no session to send to.
    /// </summary>
    internal async Task<bool> SendExternalPromptAsync(
        string text,
        IEnumerable<string> attachmentPaths,
        IReadOnlyList<MentionToken>? mentions = null,
        bool immediate = false,
        string? collabDeliveryId = null,
        string? collabSenderDevice = null)
    {
        if (_disposed || _session is null) return false;
        var attached = await ReadAttachmentsAsync(attachmentPaths);
        if (mentions is { Count: > 0 })
        {
            // Inline @mentions from a device travel like the composer's: session / agent attachments ahead of the files.
            attached.InsertRange(0, MentionText.DistinctInOrder(MentionText.Scan(text, mentions)).Select(m => new AcpPromptAttachment
            {
                Kind = m.Kind,
                Path = m.TargetId,
                DisplayName = m.Text,
                MimeType = m.AgentId,
            }));
        }
        text = text.Trim();
        if (text.Length == 0 && attached.Count == 0) return true;
        if (_session is null) return false;
        var parsedCollab = CollabEnvelope.TryExtractCorrelation(text);
        var effectiveDeliveryId = string.IsNullOrWhiteSpace(collabDeliveryId) ? null : collabDeliveryId.Trim();
        if (text.Length > 0 && parsedCollab is null && (_promptHistory.Count == 0 || _promptHistory[^1] != text))
        {
            _promptHistory.Add(text);
        }
        var prompt = CreateQueuedPrompt(
            text,
            attached,
            collabThreadId: parsedCollab?.ThreadId,
            collabTaskId: parsedCollab?.TaskId,
            collabDeliveryId: effectiveDeliveryId,
            collabExpectReply: parsedCollab?.ExpectsReply ?? false,
            collabCallerLabel: parsedCollab?.FromLabel,
            collabCallerDevice: string.IsNullOrWhiteSpace(collabSenderDevice) ? null : collabSenderDevice.Trim());
        if (_isTurnActive || IsTurnActive)
        {
            if (immediate)
            {
                _ = InterruptAndSendAsync(prompt);
                return true;
            }
            QueuedPrompts.Add(prompt);
            RefreshQueueState();
            return true;
        }
        // The turn runs on; the timeline shows the prompt before this returns.
        _ = StartPumpAsync(prompt);
        return true;
    }

    private async Task<List<AcpPromptAttachment>> ReadAttachmentsAsync(IEnumerable<string> paths)
    {
        var result = new List<AcpPromptAttachment>();
        var seen = new HashSet<string>(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string path;
            try
            {
                path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawPath));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (!seen.Add(path)) continue;

            var isDirectory = Directory.Exists(path);
            if (!isDirectory && !File.Exists(path)) continue;

            if (isDirectory)
            {
                result.Add(new AcpPromptAttachment
                {
                    Kind = "folder",
                    Path = path,
                    DisplayName = FormatAttachmentDisplayName(path),
                });
                continue;
            }

            var ext = Path.GetExtension(path);
            if (ImageExtensions.Contains(ext) && Composer.SupportsImageAttachments)
            {
                try
                {
                    var bytes = await File.ReadAllBytesAsync(path);
                    var mime = ext.ToLowerInvariant() switch
                    {
                        ".jpg" or ".jpeg" => "image/jpeg",
                        ".gif" => "image/gif",
                        ".webp" => "image/webp",
                        ".bmp" => "image/bmp",
                        _ => "image/png",
                    };
                    result.Add(new AcpPromptAttachment
                    {
                        Kind = "image",
                        Path = path,
                        DisplayName = Path.GetFileName(path),
                        MimeType = mime,
                        Base64Data = Convert.ToBase64String(bytes),
                    });
                }
                catch
                {
                    // Ignore unreadable image.
                }
            }
            else
            {
                result.Add(new AcpPromptAttachment
                {
                    Kind = "file",
                    Path = path,
                    DisplayName = FormatAttachmentDisplayName(path),
                });
            }
        }
        return result;
    }

    private string FormatAttachmentDisplayName(string fullPath)
    {
        if (IsStrictlyWithinDirectory(fullPath, WorkingDirectory))
        {
            return Path.GetRelativePath(WorkingDirectory, fullPath).Replace('\\', '/');
        }
        return fullPath;
    }

    private static bool IsStrictlyWithinDirectory(string fullPath, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var prefix = root.EndsWith(Path.DirectorySeparatorChar)
                ? root
                : root + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>Attaches an image directly from clipboard bytes (only when current agent supports images).</summary>
    public bool AttachImageBytes(byte[] pngBytes, string displayName = "clipboard.png", string mimeType = "image/png")
    {
        if (!Composer.SupportsImageAttachments || pngBytes.Length == 0) return false;

        // The image is named "图1", "图2"… and that name is written into the prompt at the caret as an inline token, so the
        // sentence can say which picture it means ("把 #图1 的按钮改成 #图2 的样式").
        var label = AppLangResources.Format(
            AppLangResourceKind.AgentGuiPastedImageLabel,
            MentionText.NextImageNumber(_draftMentions));
        AddAttachment(new AcpPromptAttachment
        {
            Kind = "image",
            Path = "",
            DisplayName = label,
            MimeType = mimeType,
            Base64Data = Convert.ToBase64String(pngBytes),
        });
        var token = MentionText.BuildImageToken(label);
        _draftMentions.Add(token);
        PublishMentionTokens();
        var text = InputText;
        var caret = Math.Clamp(ComposerCaretIndex, 0, text.Length);
        var inserted = MentionText.InsertToken(text, caret, caret, token.Text);
        InputText = inserted.Text;
        ComposerCaretIndex = inserted.Caret;
        return true;
    }

    /// <summary>Opens a file referenced by a tool call inside an Octopus code tab.</summary>
    public void OpenToolFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var full = Path.IsPathRooted(path) ? path : Path.Combine(WorkingDirectory, path);
        if (!File.Exists(full)) return;
        if (_bots?.FindBotByBackingProjectId(_project.Id) is { } ownerBot)
        {
            _bots.OpenFile(ownerBot.Id, full);
            return;
        }
        _opener.OpenFile(full);
    }

    /// <summary>Opens the Style 2 full-script viewer modal for a large/multiline Bash command.</summary>
    public void OpenToolScript(ToolCallItemViewModel tool)
    {
        if (string.IsNullOrWhiteSpace(tool.CommandText)) return;
        ScriptPreview.Open(tool.DisplayTitle, tool.ScriptLanguage, tool.CommandText!);
    }

    public void Receive(FocusSubagentRequested message)
    {
        if (!string.Equals(message.ItemId, _item.Id, StringComparison.Ordinal)) return;
        UiContext.Run(() =>
        {
            if (_subagentsById.TryGetValue(message.SubagentId, out var run))
            {
                OpenSubagentInRightPanel(run);
            }
        });
    }

    [RelayCommand]
    private void ToggleActivityTray() => IsActivityTrayExpanded = !IsActivityTrayExpanded;

    [RelayCommand]
    private void ToggleWorkflowTasksExpanded() => IsWorkflowTasksExpanded = !IsWorkflowTasksExpanded;

    [RelayCommand]
    private void OpenSingleShellLogs()
    {
        var shell = SingleBackgroundShell;
        if (shell is null) return;
        IsActivityTrayExpanded = true;
        SelectedBackgroundShell = shell;
        shell.IsLogsExpanded = true;
        OnPropertyChanged(nameof(HasExpandedBackgroundShellLogs));
    }

    [RelayCommand]
    private void SelectSubagent(SubagentRunViewModel? sub)
    {
        if (sub is null) return;
        OpenSubagentInRightPanel(sub);
    }

    private void OpenSubagentInRightPanel(SubagentRunViewModel sub)
    {
        SelectedSubagent = sub;
        WeakReferenceMessenger.Default.Send(new OpenSubagentPanelRequested(
            _item.Id,
            sub.Id,
            WorkingDirectory,
            sub,
            Subagents));
    }

    [RelayCommand]
    private void SelectBackgroundShell(BackgroundBashViewModel? shell)
    {
        if (shell is null) return;
        var nextExpanded = !shell.IsLogsExpanded;
        foreach (var other in BackgroundShells)
        {
            if (!ReferenceEquals(other, shell)) other.IsLogsExpanded = false;
        }
        shell.IsLogsExpanded = nextExpanded;
        SelectedBackgroundShell = shell;
        if (nextExpanded)
        {
            IsActivityTrayExpanded = true;
        }
        OnPropertyChanged(nameof(HasExpandedBackgroundShellLogs));
    }

    public void CollapseExpandedShellLogs()
    {
        foreach (var sh in BackgroundShells)
        {
            sh.IsLogsExpanded = false;
        }
        OnPropertyChanged(nameof(HasExpandedBackgroundShellLogs));
    }

    /// <summary>Opens the file's live Git working-tree diff (or captured inline tool diff) inside Octopus's native DiffTabView.</summary>
    public void OpenToolDiff(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var (key, full, _) = NormalizeImpactedPath(path);
        var commands = _workspaceCommands?.Invoke();
        if (commands is null)
        {
            OpenToolFile(full);
            return;
        }

        string? fallbackOriginal = null;
        string? fallbackModified = null;
        lock (_fileImpactGate)
        {
            if (_impactedDiffByKey.TryGetValue(key, out var snap))
            {
                fallbackOriginal = snap.OriginalText;
                fallbackModified = snap.ModifiedText;
            }
        }

        var repoRoot = TryFindGitRepositoryRoot(full);
        if (repoRoot is null && fallbackOriginal is null && fallbackModified is null)
        {
            if (File.Exists(full))
            {
                OpenToolFile(full);
                return;
            }
        }

        var effectiveRoot = repoRoot ?? WorkingDirectory;
        var rel = !string.IsNullOrWhiteSpace(effectiveRoot)
            ? Path.GetRelativePath(effectiveRoot, full).Replace('\\', '/')
            : Path.GetFileName(full);
        commands.OpenDiff(new DiffTabRequest(
            effectiveRoot,
            rel,
            full,
            Staged: false,
            FallbackOriginalText: fallbackOriginal,
            FallbackModifiedText: fallbackModified));
    }

    private static string? TryFindGitRepositoryRoot(string fullPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(fullPath));
            while (!string.IsNullOrWhiteSpace(dir))
            {
                var dotGit = Path.Combine(dir, ".git");
                if (Directory.Exists(dotGit) || File.Exists(dotGit))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
        }
        return null;
    }

    /// <summary>Navigates prompt history up (older) when the composer is single-line.</summary>
    public bool NavigateHistoryUp()
    {
        if (_promptHistory.Count == 0 || InputText.Contains('\n')) return false;
        // Switching to a history entry replaces any edited collaboration draft.
        if (_draftCollabTurn is not null)
        {
            AbandonDraftCollabTurn("The edited collaboration prompt was replaced by prompt history.");
        }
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
            return true;
        }
        SetInputFromHistory(_promptHistory[_historyCursor]);
        return true;
    }

    /// <summary>Navigates prompt history down (newer, back to draft).</summary>
    public bool NavigateHistoryDown()
    {
        if (_historyCursor < 0 || InputText.Contains('\n')) return false;
        if (_historyCursor < _promptHistory.Count - 1)
        {
            _historyCursor++;
            SetInputFromHistory(_promptHistory[_historyCursor]);
        }
        else
        {
            _historyCursor = -1;
            SetInputFromHistory(_historyDraft);
        }
        return true;
    }

    private void SetInputFromHistory(string value)
    {
        _applyingHistory = true;
        try { InputText = value; }
        finally { _applyingHistory = false; }
    }

    /// <summary>Moves highlight inside an open <c>/</c> or <c>@</c> picker popup.</summary>
    public bool MovePickerSelection(int delta)
    {
        if (IsCommandPopupOpen && FilteredCommands.Count > 0)
        {
            SelectedPickerIndex = (SelectedPickerIndex + delta + FilteredCommands.Count) % FilteredCommands.Count;
            SyncPickerHighlights();
            return true;
        }
        if (IsFilePopupOpen && FilteredFiles.Count > 0)
        {
            SelectedPickerIndex = (SelectedPickerIndex + delta + FilteredFiles.Count) % FilteredFiles.Count;
            SyncPickerHighlights();
            return true;
        }
        return false;
    }

    /// <summary>Commits the currently highlighted suggestion in the open <c>/</c> or <c>@</c> picker.</summary>
    public bool CommitSelectedPickerItem()
    {
        if (IsCommandPopupOpen && FilteredCommands.Count > 0)
        {
            var idx = Math.Clamp(SelectedPickerIndex, 0, FilteredCommands.Count - 1);
            InsertSlashCommand(FilteredCommands[idx]);
            return true;
        }
        if (IsFilePopupOpen && FilteredFiles.Count > 0)
        {
            var idx = Math.Clamp(SelectedPickerIndex, 0, FilteredFiles.Count - 1);
            InsertFileMention(FilteredFiles[idx]);
            return true;
        }
        return false;
    }

    private void SyncPickerHighlights()
    {
        for (var i = 0; i < FilteredCommands.Count; i++) FilteredCommands[i].IsSelected = i == SelectedPickerIndex;
        for (var i = 0; i < FilteredFiles.Count; i++) FilteredFiles[i].IsSelected = i == SelectedPickerIndex;
    }

    [RelayCommand]
    private void ToggleDiagnostics() => ShowDiagnostics = !ShowDiagnostics;

    [RelayCommand]
    public void InsertSlashCommand(SlashCommandSuggestion? cmd)
    {
        if (cmd is null) return;
        InputText = $"/{cmd.Name} ";
        IsCommandPopupOpen = false;
    }

    [RelayCommand]
    public void InsertFileMention(FileMentionSuggestion? file)
    {
        if (file is null) return;
        var text = InputText;
        var caret = Math.Clamp(_caretForPickers, 0, text.Length);
        var range = MentionText.FindQuery(text, caret, _mentionSpans) is { } query ? (query.Start, query.End) : (caret, caret);

        if (file.IsSession || file.IsAgent)
        {
            // Sessions and agents become inline tokens: the sentence itself says who does what.
            var label = MentionText.BuildLabel(
                file.IsSession ? MentionAgentName(file) : file.RelativePath,
                file.IsSession ? file.RelativePath : null,
                file.Kind,
                file.TargetId,
                _draftMentions);
            if (!_draftMentions.Any(m => m.Kind == file.Kind && m.TargetId == file.TargetId))
            {
                _draftMentions.Add(new MentionToken(file.Kind, file.TargetId, label, file.AgentId));
                PublishMentionTokens();
            }
            var inserted = MentionText.InsertToken(text, range.Item1, range.Item2, label);
            IsFilePopupOpen = false;
            InputText = inserted.Text;
            ComposerCaretIndex = inserted.Caret;
            return;
        }

        AddAttachment(new AcpPromptAttachment
        {
            Kind = "file",
            Path = file.FullPath,
            DisplayName = file.RelativePath,
        });
        IsFilePopupOpen = false;
        InputText = string.Concat(text.AsSpan(0, range.Item1), text.AsSpan(range.Item2));
        ComposerCaretIndex = range.Item1;
    }

    /// <summary>Agent display name for a session suggestion (its title goes in the token's detail).</summary>
    internal string MentionAgentName(FileMentionSuggestion session)
    {
        if (_collab is not null && !string.IsNullOrEmpty(session.AgentId))
        {
            foreach (var agent in _collab.ListAvailableAgents())
            {
                if (string.Equals(agent.AgentId, session.AgentId, StringComparison.OrdinalIgnoreCase)) return agent.Name;
            }
        }
        return string.IsNullOrEmpty(session.AgentId) ? session.RelativePath : session.AgentId;
    }

    /// <summary>Session / agent mentions of the draft (in order of appearance) followed by the attached files and images.</summary>
    private List<AcpPromptAttachment> CurrentDraftAttachments()
    {
        var result = new List<AcpPromptAttachment>();
        foreach (var token in MentionText.DistinctInOrder(_mentionSpans))
        {
            if (token.Kind == MentionText.ImageKind) continue; // the image itself is an attachment chip
            result.Add(new AcpPromptAttachment
            {
                Kind = token.Kind,
                Path = token.TargetId,
                DisplayName = token.Text,
                MimeType = token.AgentId,
            });
        }
        result.AddRange(Attachments.Select(c => c.Attachment));
        return result;
    }

    private void RefreshMentionSpans()
    {
        var hadSession = HasSessionMention;
        _mentionSpans = MentionText.Scan(InputText, _draftMentions);
        if (hadSession != HasSessionMention) OnPropertyChanged(nameof(HasSessionMention));
        if (!HasSessionMention) IsDirectRelayMode = false;
    }

    private void PublishMentionTokens()
    {
        MentionTokens = _draftMentions.ToArray();
        OnPropertyChanged(nameof(MentionTokens));
        RefreshMentionSpans();
    }

    private void ClearDraftMentions()
    {
        if (_draftMentions.Count == 0) return;
        _draftMentions.Clear();
        PublishMentionTokens();
    }

    /// <summary>Last moment the user or a plugin interacted with this GUI session, used by <c>targetPolicy: "mostRecent"</c>.</summary>
    public DateTimeOffset LastInteractionAt { get; private set; } = DateTimeOffset.UtcNow;

    /// <summary>True when this session is a local GUI tab that can accept plugin draft attachments.</summary>
    public bool SupportsPluginDraft => !ProjectLocation.IsOnRemoteHost(_project);

    public void TouchInteraction() => LastInteractionAt = DateTimeOffset.UtcNow;

    public void AddAttachment(AcpPromptAttachment attachment)
    {
        Attachments.Add(AttachmentChipViewModel.Removable(attachment, RemoveAttachment));
        LastInteractionAt = DateTimeOffset.UtcNow;
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasSessionMention));
        NotifyComposerActionStateChanged();
    }

    /// <summary>
    /// Appends plugin-supplied draft text and attachments without sending or discarding existing composer input.
    /// Validates all limits up front so a rejected call leaves the composer untouched.
    /// </summary>
    public (bool Ok, string? ErrorCode, string? ErrorMessage, IReadOnlyList<string> AttachmentIds) TryAppendPluginDraft(
        string? text,
        IReadOnlyList<AcpPromptAttachment>? attachments)
    {
        if (!SupportsPluginDraft)
        {
            return (false, "Unsupported", "Draft injection is only supported for local GUI agent sessions.", []);
        }

        var list = attachments ?? [];
        var hasImages = list.Any(static a => a.Kind == "image");
        if (hasImages && !Composer.SupportsImageAttachments)
        {
            return (false, "Unsupported", "The target agent session does not support image attachments.", []);
        }

        var existingNonMentions = Attachments.Count(static c => !c.IsCollabMention);
        if (existingNonMentions + list.Count > Plugins.SessionDraftValidator.MaxAttachmentsPerDraft)
        {
            return (
                false,
                "LimitExceeded",
                $"Adding {list.Count} attachment(s) would exceed the draft limit of {Plugins.SessionDraftValidator.MaxAttachmentsPerDraft} attachments.",
                []);
        }

        var totalImageBytes = Attachments.Sum(static c => (long)Plugins.SessionDraftValidator.EstimateDecodedImageBytes(c.Attachment));
        foreach (var att in list)
        {
            totalImageBytes += Plugins.SessionDraftValidator.EstimateDecodedImageBytes(att);
        }
        if (totalImageBytes > Plugins.SessionDraftValidator.MaxTotalDraftImageBytes)
        {
            return (
                false,
                "LimitExceeded",
                $"Total image attachments in the draft would exceed the {Plugins.SessionDraftValidator.MaxTotalDraftImageBytes} byte limit.",
                []);
        }

        if (!string.IsNullOrEmpty(text))
        {
            var current = InputText ?? "";
            InputText = current.Length == 0
                ? text
                : current.EndsWith('\n')
                    ? current + text
                    : $"{current}\n{text}";
        }

        var ids = new List<string>(list.Count);
        foreach (var att in list)
        {
            AddAttachment(att);
            ids.Add($"att_{Guid.NewGuid():N}");
        }

        LastInteractionAt = DateTimeOffset.UtcNow;
        return (true, null, null, ids);
    }

    private void RemoveAttachment(AttachmentChipViewModel chip)
    {
        Attachments.Remove(chip);
        RemoveImageToken(chip.Attachment);
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(HasSessionMention));
        if (!HasSessionMention) IsDirectRelayMode = false;
        NotifyComposerActionStateChanged();
    }

    /// <summary>Drops a removed image's <c>#图1</c> token from the draft, and from the prompt text with the space after it.</summary>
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
        PublishMentionTokens();
        if (found is not { } span) return;
        var text = InputText;
        var end = span.End < text.Length && text[span.End] == ' ' ? span.End + 1 : span.End;
        InputText = string.Concat(text.AsSpan(0, span.Start), text.AsSpan(end));
        ComposerCaretIndex = span.Start;
    }

    private void UpdateInlinePickers(string text)
    {
        if (Composer.SupportsSlashCommands && text.StartsWith('/') && !text.Contains(' ') && !text.Contains('\n'))
        {
            IsFilePopupOpen = false;
            IsCommandPopupOpen = true;
            FilterCommands(text[1..]);
            return;
        }
        IsCommandPopupOpen = false;

        if (MentionText.FindQuery(text, _caretForPickers, _mentionSpans) is { } query)
        {
            // Caret moves inside the same query must not reset the highlighted suggestion.
            if (!IsFilePopupOpen || !string.Equals(query.Query, _lastFileFilterQuery, StringComparison.Ordinal))
            {
                FilterFiles(query.Query);
            }
            IsFilePopupOpen = FilteredFiles.Count > 0;
            return;
        }
        IsFilePopupOpen = false;
    }

    private void FilterCommands(string query)
    {
        FilteredCommands.Clear();
        foreach (var cmd in Composer.AllCommands)
        {
            if (string.IsNullOrEmpty(query)
                || cmd.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || cmd.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredCommands.Add(cmd);
                if (FilteredCommands.Count >= 16) break;
            }
        }
        SelectedPickerIndex = 0;
        SyncPickerHighlights();
    }

    /// <summary>
    /// Sessions of this project / workspace group (not this one) and installed agents an <c>@query</c> may mention;
    /// shared by the composer's picker and devices (<c>acp/mentionTargets</c>).
    /// </summary>
    internal List<FileMentionSuggestion> ListCollabMentionSuggestions(string query)
    {
        var result = new List<FileMentionSuggestion>();
        var q = query.Trim();
        if (_collab is { IsEnabled: true })
        {
            // 1. Active sessions in the current project / merged workspace group (excluding self).
            foreach (var peer in _collab.ListPeers(_item.Id))
            {
                if (peer.ItemId == _item.Id) continue;
                var matches = string.IsNullOrEmpty(q)
                    || peer.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || peer.AgentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || peer.AgentName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(peer.Branch) && peer.Branch.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;
                var sub = peer.Host is { } peerHost
                    ? (peer.ParentItemId == _item.Id ? $"↳ @{peerHost} · {peer.Status}" : $"@{peerHost} · {peer.Status}")
                    : peer.ParentItemId == _item.Id
                        ? $"↳ {peer.Status}"
                        : string.IsNullOrEmpty(peer.Branch) ? $"{peer.Surface} · {peer.Status}" : $"{peer.Branch} · {peer.Status}";
                result.Add(new FileMentionSuggestion("session", peer.ItemId, peer.Title, peer.AgentId, sub, peer.Status));
                if (result.Count >= 6) break;
            }

            // 2. Installed coding agents eligible for delegation (e.g. @codex, @agy / @反重力, @claude).
            var agentCount = 0;
            foreach (var ag in _collab.ListAvailableAgents())
            {
                var matches = string.IsNullOrEmpty(q)
                    || ag.AgentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || ag.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || ag.Aliases.Any(a => a.Contains(q, StringComparison.OrdinalIgnoreCase));
                if (!matches) continue;
                result.Add(new FileMentionSuggestion("agent", ag.AgentId, ag.Name, ag.AgentId, ag.DefaultSurface));
                if (++agentCount >= 5) break;
            }

            // 3. Agents of other computers whose switch is on (design/27 §7.2): run there in a new branch workspace.
            var deviceCount = 0;
            foreach (var device in _collab.ListDevices())
            {
                if (!device.Online) continue;
                var deviceMatches = string.IsNullOrEmpty(q) || device.Name.Contains(q, StringComparison.OrdinalIgnoreCase);
                foreach (var ag in device.Agents.OrderByDescending(a => a.IsDefault))
                {
                    if (!deviceMatches
                        && !ag.AgentId.Contains(q, StringComparison.OrdinalIgnoreCase)
                        && !ag.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    result.Add(new FileMentionSuggestion(
                        Octopus.Core.Agents.CollabMentionKinds.DeviceAgent,
                        Octopus.Core.Agents.CollabMentionKinds.DeviceAgentTarget(device.DeviceId, ag.AgentId),
                        $"{device.Name}/{ag.Name}",
                        ag.AgentId,
                        Octopus.App.Plugins.PluginText.Get($"在 {device.Name} 上新建分支执行", $"Runs on {device.Name} in a new branch")));
                    if (++deviceCount >= 6) break;
                }
                if (deviceCount >= 6) break;
            }
        }
        return result;
    }

    private void FilterFiles(string query)
    {
        _lastFileFilterQuery = query;
        FilteredFiles.Clear();

        var q = query.Trim();
        foreach (var suggestion in ListCollabMentionSuggestions(q))
        {
            FilteredFiles.Add(suggestion);
        }

        // 3. Workspace files (ranked via shared fuzzy path index).
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            var fileLimit = Math.Max(MinFileMentionSuggestions, MaxMentionSuggestions - FilteredFiles.Count);
            var matches = _workspaceFileIndex.Search(WorkingDirectory, q, fileLimit, _onWorkspaceFilesRefreshed);
            foreach (var match in matches)
            {
                FilteredFiles.Add(new FileMentionSuggestion(match.RelativePath, match.FullPath));
            }
        }

        if (_pluginAgents is not null && _pluginAgents.GetContextProviders().Count > 0)
        {
            var seq = Interlocked.Increment(ref _pluginContextQuerySeq);
            var capturedQuery = q;
            _ = Task.Run(async () =>
            {
                var items = await _pluginAgents.QueryContextAsync(capturedQuery, WorkingDirectory, AgentId).ConfigureAwait(false);
                if (items.Count == 0 || Volatile.Read(ref _pluginContextQuerySeq) != seq) return;
                UiContext.PostToUi(() =>
                {
                    if (_disposed || Volatile.Read(ref _pluginContextQuerySeq) != seq) return;
                    if (!string.Equals(_lastFileFilterQuery.Trim(), capturedQuery, StringComparison.Ordinal)) return;
                    foreach (var s in items)
                    {
                        var tokenPath = $"{s.ProviderId}::{s.ItemId}";
                        if (FilteredFiles.Any(f => f.Kind == "plugin" && f.FullPath == tokenPath)) continue;
                        FilteredFiles.Add(new FileMentionSuggestion("plugin", tokenPath, s.Label, s.Detail ?? s.PluginName, s.Badge));
                    }
                    IsFilePopupOpen = FilteredFiles.Count > 0;
                    SyncPickerHighlights();
                });
            });
        }

        SelectedPickerIndex = 0;
        SyncPickerHighlights();
    }

    private void OnWorkspaceFilesRefreshed()
    {
        UiContext.PostToUi(() =>
        {
            if (_disposed) return;
            if (MentionText.FindQuery(InputText, _caretForPickers, _mentionSpans) is { } activeQuery)
            {
                FilterFiles(activeQuery.Query);
                IsFilePopupOpen = FilteredFiles.Count > 0;
            }
        });
    }

    private void MarkCurrentTurnCancelled()
    {
        _dropLateTurnEvents = true;
        var epoch = Volatile.Read(ref _currentTurnEpoch);
        if (epoch > 0)
        {
            Volatile.Write(ref _cancelledTurnEpoch, epoch);
        }
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Application.Current is null || Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static bool IsTurnScopedEvent(AcpRuntimeEvent evt) => evt is
        AcpTextDeltaEvent
        or AcpImageEvent
        or AcpToolCallEvent
        or AcpPlanEvent
        or AcpPlanRemovedEvent
        or AcpCompactionEvent;

    private void OnSessionEvent(AcpRuntimeEvent evt, long sessionGeneration)
    {
        if (_disposed) return;

        if (evt is AcpClosedEvent)
        {
            ReleaseActiveCredentialLeases(onlyGeneration: sessionGeneration);
        }

        if (evt is AcpReplayResetEvent)
        {
            ClearReplayBuffer();
            return;
        }

        // Buffer session/load history replay off the UI thread so reopening a long conversation
        // builds the timeline in a single batch instead of posting hundreds of UI mutations.
        if (evt.IsReplay)
        {
            if (!_acceptReplay) return;
            lock (_replayGate)
            {
                if (_acceptReplay) _replayBuffer.Add(evt);
            }
            return;
        }

        // Stamp turn-scoped events with the current turn epoch; immediately drop late zombie events
        // emitted by a cancelled turn so they can never spawn an orphan turn or bleed into the next turn.
        var turnScoped = IsTurnScopedEvent(evt);
        var epoch = turnScoped ? Volatile.Read(ref _currentTurnEpoch) : 0;
        if (turnScoped && (_dropLateTurnEvents || (epoch > 0 && epoch == Volatile.Read(ref _cancelledTurnEpoch))))
        {
            return;
        }

        // Single FIFO ordered queue for BOTH text deltas and non-text structural events:
        // consecutive text deltas coalesce ONLY with the queue tail when no barrier sits between them,
        // eliminating the dual-queue race where Text(2) after Tool(A) could flush ahead of Tool(A).
        if (evt is AcpTextDeltaEvent textDelta)
        {
            EnqueueTextDelta(textDelta, epoch);
            return;
        }

        EnqueueRuntimeEvent(evt, epoch);
    }

    private void EnqueueTextDelta(AcpTextDeltaEvent delta, long turnEpoch)
    {
        if (string.IsNullOrEmpty(delta.Text)) return;
        var shouldScheduleDelayed = false;
        lock (_streamGate)
        {
            if (_eventQueue.Count > 0 && _eventQueue[^1] is { Kind: QueuedUiEventKind.TextDelta } last
                && last.TurnEpoch == turnEpoch
                && last.Channel == delta.Channel
                && string.Equals(last.SessionId ?? "", delta.SessionId ?? "", StringComparison.Ordinal)
                && (string.IsNullOrEmpty(last.MessageId)
                    || string.IsNullOrEmpty(delta.MessageId)
                    || string.Equals(last.MessageId, delta.MessageId, StringComparison.Ordinal)))
            {
                if (string.IsNullOrEmpty(last.MessageId) && !string.IsNullOrEmpty(delta.MessageId))
                {
                    last.MessageId = delta.MessageId;
                }
                last.TextBuffer!.Append(delta.Text);
            }
            else
            {
                _eventQueue.Add(new QueuedUiEvent
                {
                    Kind = QueuedUiEventKind.TextDelta,
                    TurnEpoch = turnEpoch,
                    Channel = delta.Channel,
                    MessageId = delta.MessageId,
                    SessionId = delta.SessionId,
                    TextBuffer = new StringBuilder(delta.Text),
                });
            }

            if (!_delayedFlushScheduled && !_immediateFlushPosted)
            {
                _delayedFlushScheduled = true;
                shouldScheduleDelayed = true;
            }
        }

        if (shouldScheduleDelayed)
        {
            _ = Task.Delay(StreamFlushIntervalMs).ContinueWith(
                _ => UiContext.PostToUi(DrainEventQueue),
                TaskScheduler.Default);
        }
    }

    private void EnqueueRuntimeEvent(AcpRuntimeEvent evt, long turnEpoch)
    {
        var shouldPostImmediate = false;
        lock (_streamGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedUiEventKind.RuntimeEvent,
                TurnEpoch = turnEpoch,
                RuntimeEvent = evt,
            });
            if (!_immediateFlushPosted)
            {
                _immediateFlushPosted = true;
                shouldPostImmediate = true;
            }
        }

        if (shouldPostImmediate)
        {
            UiContext.Run(DrainEventQueue);
        }
    }

    /// <summary>
    /// Enqueues an interactive UI barrier (permission / plan approval / question / URL elicitation)
    /// into the exact same FIFO queue as streaming events so prior text/tools always materialize above the card.
    /// </summary>
    private void EnqueueBarrierAction(Action action, bool turnScoped = true)
    {
        var epoch = turnScoped ? Volatile.Read(ref _currentTurnEpoch) : 0;
        var shouldPostImmediate = false;
        lock (_streamGate)
        {
            _eventQueue.Add(new QueuedUiEvent
            {
                Kind = QueuedUiEventKind.BarrierAction,
                TurnEpoch = epoch,
                BarrierAction = action,
            });
            if (!_immediateFlushPosted)
            {
                _immediateFlushPosted = true;
                shouldPostImmediate = true;
            }
        }

        if (shouldPostImmediate)
        {
            UiContext.Run(DrainEventQueue);
        }
    }

    private void DrainEventQueue()
    {
        List<QueuedUiEvent> batch;
        lock (_streamGate)
        {
            _delayedFlushScheduled = false;
            _immediateFlushPosted = false;
            if (_eventQueue.Count == 0) return;
            batch = _eventQueue;
            _eventQueue = _drainBuffer;
            _eventQueue.Clear();
            _drainBuffer = batch;
        }

        if (_disposed)
        {
            batch.Clear();
            return;
        }

        var hasMessageDelta = false;
        var needsScroll = false;

        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                if (_disposed) return;
                var item = batch[i];

                if (item.TurnEpoch > 0)
                {
                    var cancelledEpoch = Volatile.Read(ref _cancelledTurnEpoch);
                    if (item.TurnEpoch == cancelledEpoch) continue;
                    if (_uiActiveTurnEpoch > 0 && item.TurnEpoch != _uiActiveTurnEpoch) continue;
                }

                // Non-tool output streaming on a subagent's child session (OpenCode) is not the parent's
                // own output: rendering it in the parent timeline misattributes the subagent's work.
                // Tool calls survive — HandleToolCallUpdate routes them into the subagent's step list.
                // Checked here on the UI thread so the FIFO order guarantees any child-session binding
                // produced by earlier frames is already in place.
                if (item.Kind is QueuedUiEventKind.TextDelta or QueuedUiEventKind.RuntimeEvent
                    && item.RuntimeEvent is not AcpToolCallEvent)
                {
                    var itemSessionId = item.Kind == QueuedUiEventKind.TextDelta ? item.SessionId : item.RuntimeEvent?.SessionId;
                    if (!string.IsNullOrEmpty(itemSessionId) && _subagentsByChildSession.ContainsKey(itemSessionId))
                    {
                        continue;
                    }
                }

                switch (item.Kind)
                {
                    case QueuedUiEventKind.TextDelta:
                    {
                        var text = item.TextBuffer?.ToString();
                        if (string.IsNullOrEmpty(text)) break;
                        var turn = EnsureActiveTurn();
                        var isThought = item.Channel == "reasoning";
                        if (isThought)
                        {
                            turn.AppendThought(text, item.MessageId);
                        }
                        else
                        {
                            turn.AppendMessage(text, item.MessageId);
                            hasMessageDelta = true;
                        }
                        _telemetry?.RecordStreamChunk(_item.Id, text, isThought);
                        needsScroll = true;
                        break;
                    }

                    case QueuedUiEventKind.RuntimeEvent when item.RuntimeEvent is { } evt:
                    {
                        if (ProcessRuntimeEventOnUi(evt))
                        {
                            needsScroll = true;
                        }
                        break;
                    }

                    case QueuedUiEventKind.BarrierAction when item.BarrierAction is { } barrier:
                    {
                        barrier();
                        break;
                    }
                }
            }
        }
        finally
        {
            batch.Clear();
        }

        if (hasMessageDelta && TurnStreaming is not null && _activeTurn is { } active)
        {
            // Throttle full-markdown snapshot emission to <=5 Hz (200ms) so multi-KB streaming replies
            // avoid O(N^2) LOH string allocations on every 33ms UI frame; TurnFinished always delivers the final text.
            var nowTs = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastTurnStreamingTimestamp == 0
                || System.Diagnostics.Stopwatch.GetElapsedTime(_lastTurnStreamingTimestamp, nowTs).TotalMilliseconds >= TurnStreamingThrottleMs)
            {
                _lastTurnStreamingTimestamp = nowTs;
                var markdownText = active.MarkdownText;
                if (!string.IsNullOrEmpty(markdownText))
                {
                    TurnStreaming.Invoke(_item.Id, _activeOperationId, markdownText);
                }
            }
        }
        if (needsScroll)
        {
            RequestAutoScrollIfPinned();
        }
    }

    private bool ProcessRuntimeEventOnUi(AcpRuntimeEvent evt)
    {
        switch (evt)
        {
            case AcpImageEvent img:
                EnsureActiveTurn().AddGeneratedImage(img.Image, img.MessageId);
                return true;

            case AcpToolCallEvent tc:
                HandleToolCallUpdate(tc.Update, tc.SessionId);
                _pluginAgents?.NotifyToolCalled(_item.Id, AgentId, tc.Update.Title ?? tc.Update.Kind ?? "tool", tc.Update.Kind, tc.Update.Status);
                return true;

            case AcpPlanEvent plan:
                EnsureActiveTurn().SetPlan(plan.Entries, plan.Markdown);
                if (plan.Entries.Count > 0)
                {
                    SyncWorkflowTasksFromEntries(plan.Entries);
                }
                return true;

            case AcpPlanRemovedEvent:
                WorkflowTasks.Clear();
                _activeTurn?.ClearPlan();
                NotifyOrchestrationProperties();
                return false;

            case AcpCompactionEvent comp:
                EnsureActiveTurn().SetCompactionNotice(comp.Update.Summary);
                return true;

            case AcpElicitationCompletedEvent done:
                if (_urlElicitations.Remove(done.ElicitationId, out var activeUrlCard))
                {
                    activeUrlCard.MarkCompletedFromServer();
                }
                return false;

            case AcpCumulativeUsageEvent cumulativeUsage:
                OnStatsCumulativeUsage(cumulativeUsage.Usage);
                _telemetry?.RecordCumulativeUsage(_item.Id, cumulativeUsage.Usage);
                return false;

            case AcpUsageEvent usage:
                if (ContextUsed != usage.Usage.Used
                    || ContextSize != usage.Usage.Size
                    || ContextCostAmount != usage.Usage.CostAmount
                    || !string.Equals(ContextCostCurrency, usage.Usage.CostCurrency, StringComparison.Ordinal))
                {
                    ContextUsed = usage.Usage.Used;
                    ContextSize = usage.Usage.Size;
                    ContextCostAmount = usage.Usage.CostAmount;
                    ContextCostCurrency = usage.Usage.CostCurrency;
                }
                // The context and stats properties are raised together, once per burst (OnStatsUsageEvent schedules it).
                OnStatsUsageEvent(usage.Usage);
                _telemetry?.RecordContextUsage(_item.Id, usage.Usage.Used, usage.Usage.Size, usage.Usage.CostAmount, usage.Usage.CostCurrency);
                return false;

            case AcpCommandsUpdatedEvent:
            case AcpModesUpdatedEvent:
            case AcpModelsUpdatedEvent:
            case AcpConfigOptionsUpdatedEvent:
                if (_session is not null)
                {
                    // When launched with fullAccessArgs (e.g. agy acp --dangerously-skip-permissions), the server's
                    // reported mode may still say "default" even though full access is active -> preserve user's mode.
                    var preservePerm = Composer.SelectedPermissionId == PermissionModes.Full
                        && _definition.Acp?.FullAccessArgs is { Count: > 0 };
                    Composer.UpdateFromSession(
                        _session.Initialized,
                        _session.Modes,
                        _session.Models,
                        _session.ConfigOptions,
                        _session.AvailableCommands,
                        preserveConfiguredPermission: preservePerm);
                    _confirmedModelId = Composer.SelectedModelId;
                }
                return false;

            case AcpTitleUpdatedEvent title:
                if (!string.IsNullOrWhiteSpace(title.Title))
                {
                    _projects.SetItemTitle(_item.Id, title.Title);
                }
                return false;

            case AcpClosedEvent closed:
                _activeTurn?.Complete(stopKind: AcpStopKinds.TransportLost);
                _activeTurn = null;
                _uiActiveTurnEpoch = 0;
                State = AgentGuiState.Disconnected;
                FinalizeSessionStats(string.IsNullOrWhiteSpace(closed.Reason.Message)
                    ? null
                    : Octopus.Core.Usage.SessionExitReasons.Error);
                if (!string.IsNullOrWhiteSpace(closed.Reason.Message) && string.IsNullOrWhiteSpace(ErrorBanner))
                {
                    ErrorBanner = closed.Reason.Message;
                    OnPropertyChanged(nameof(HasErrorBanner));
                }
                var (closedOwned, closedHadCollab) = DiscardQueuedCollabPromptsAndTakeOwnedOnUi();
                RefreshDiagnostics();
                if (closedHadCollab)
                {
                    var closedMsg = string.IsNullOrWhiteSpace(closed.Reason.Message)
                        ? $"{AgentName} disconnected before finishing queued collaboration work."
                        : $"{AgentName} disconnected: {closed.Reason.Message}";
                    NotifyCollabSessionAbortedForDiscarded(closedMsg, closedOwned, closedHadCollab);
                }
                return false;

            default:
                return false;
        }
    }

    private void ClearPendingTextDeltas()
    {
        lock (_streamGate)
        {
            _eventQueue.Clear();
            _delayedFlushScheduled = false;
            _immediateFlushPosted = false;
            _lastTurnStreamingTimestamp = 0;
        }
    }

    private void ClearReplayBuffer()
    {
        lock (_replayGate)
        {
            _replayBuffer.Clear();
        }
    }

    /// <summary>Materializes buffered <c>session/load</c> replay events into the timeline in one batch without live timers.</summary>
    private void FinishHistoryReplay()
    {
        List<AcpRuntimeEvent>? events = null;
        lock (_replayGate)
        {
            if (_acceptReplay && _replayBuffer.Count > 0)
            {
                events = [.. _replayBuffer];
            }
            _replayBuffer.Clear();
            _acceptReplay = false;
        }

        if (events is null || events.Count == 0) return;

        var built = new List<AgentTimelineItem>();
        UserTurnItem? currentUser = null;
        StringBuilder? userBuf = null;
        AssistantTurnItem? currentAssistant = null;

        void CommitUser()
        {
            if (currentUser is null) return;
            if (userBuf is not null)
            {
                // The text of a message can arrive in several chunks around its pictures; the rebuilt turn keeps the pictures.
                var pictures = currentUser.Attachments;
                currentUser = new UserTurnItem(userBuf.ToString(), null, ReusePrompt) { MessageId = currentUser.MessageId };
                foreach (var picture in pictures) currentUser.Attachments.Add(picture);
                userBuf = null;
            }
            built.Add(currentUser);
            currentUser = null;
        }

        AssistantTurnItem EnsureReplayAssistant()
        {
            CommitUser();
            if (currentAssistant is not null) return currentAssistant;
            currentAssistant = CreateAssistantTurnItem(isReplay: true);
            built.Add(currentAssistant);
            return currentAssistant;
        }

        foreach (var evt in events)
        {
            switch (evt)
            {
                case AcpUserMessageEvent user:
                    currentAssistant?.Complete(showDuration: false);
                    currentAssistant = null;
                    if (currentUser is not null
                        && (string.IsNullOrEmpty(user.MessageId) || user.MessageId == currentUser.MessageId))
                    {
                        userBuf ??= new StringBuilder(currentUser.Text);
                        userBuf.Append(user.Text);
                    }
                    else
                    {
                        CommitUser();
                        currentUser = new UserTurnItem(user.Text, null, ReusePrompt) { MessageId = user.MessageId };
                    }
                    break;

                case AcpUserImageEvent userImg:
                {
                    currentAssistant?.Complete(showDuration: false);
                    currentAssistant = null;
                    if (currentUser is not null
                        && !string.IsNullOrEmpty(userImg.MessageId) && userImg.MessageId != currentUser.MessageId)
                    {
                        CommitUser();
                    }
                    currentUser ??= new UserTurnItem("", null, ReusePrompt) { MessageId = userImg.MessageId };
                    // Replayed pictures come from the agent: their path or URI is only a label, never opened (trustLocalFile stays false).
                    currentUser.Attachments.Add(AttachmentChipViewModel.ForSentMessage(new AcpPromptAttachment
                    {
                        Kind = "image",
                        Path = userImg.Image.FilePath ?? userImg.Image.Uri ?? "",
                        DisplayName = userImg.Image.AltText ?? "image",
                        MimeType = userImg.Image.MimeType,
                        Base64Data = userImg.Image.Base64Data,
                    }));
                    break;
                }

                case AcpTextDeltaEvent delta:
                {
                    var turn = EnsureReplayAssistant();
                    if (delta.Channel == "reasoning") turn.AppendThought(delta.Text, delta.MessageId);
                    else turn.AppendMessage(delta.Text, delta.MessageId);
                    break;
                }

                case AcpImageEvent img:
                    EnsureReplayAssistant().AddGeneratedImage(img.Image, img.MessageId);
                    break;

                case AcpToolCallEvent tc:
                {
                    var update = tc.Update;
                    // Sub-agent internals and background-shell/task bookkeeping only make sense live.
                    if (!string.IsNullOrWhiteSpace(update.ParentToolCallId)) break;
                    if (update.WorkflowAction is "task_create" or "task_update" or "background_output" or "background_stop" or "subagent_stop" or "subagent_stop_all") break;
                    if (update.WorkflowAction == "todo_write" && update.WorkflowTasks.Count > 0)
                    {
                        EnsureReplayAssistant().SetPlan(update.WorkflowTasks, null);
                        break;
                    }
                    if (update.WorkflowAction == "exit_plan" && !string.IsNullOrWhiteSpace(update.PlanMarkdown))
                    {
                        EnsureReplayAssistant().SetPlan([], update.PlanMarkdown);
                    }
                    RecordToolCallFileImpacts(update, AgentName, AgentId, refreshImmediately: false);
                    EnsureReplayAssistant().UpsertToolCall(update);
                    break;
                }

                case AcpPlanEvent plan:
                    EnsureReplayAssistant().SetPlan(plan.Entries, plan.Markdown);
                    break;

                case AcpPlanRemovedEvent:
                    currentAssistant?.ClearPlan();
                    break;

                case AcpCompactionEvent comp:
                    EnsureReplayAssistant().SetCompactionNotice(comp.Update.Summary);
                    break;
            }
        }

        CommitUser();
        currentAssistant?.Complete(showDuration: false);

        // One change for the whole history: the timeline view and any mirroring device catch up once.
        Timeline.AddRange(built);
        RefreshImpactedFiles();

        if (_promptHistory.Count == 0)
        {
            foreach (var user in built.OfType<UserTurnItem>())
            {
                if (!user.IsCollabMessage && !string.IsNullOrWhiteSpace(user.PromptText)) _promptHistory.Add(user.PromptText.Trim());
            }
        }
        // The tab already carries a title from the original conversation.
        _titledFromPrompt = true;
        IsPinnedToBottom = true;
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        OnPropertyChanged(nameof(ShowJumpToBottom));
        ScrollToBottomRequested?.Invoke(this, true);
    }

    private void RequestAutoScrollIfPinned()
    {
        if (IsPinnedToBottom)
        {
            ScrollToBottomRequested?.Invoke(this, false);
        }
    }

    private AssistantTurnItem EnsureActiveTurn()
    {
        if (_activeTurn is not null) return _activeTurn;
        var turn = CreateAssistantTurnItem();
        _activeTurn = turn;
        EnsureLiveTickTimer();
        Timeline.Add(turn);
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        return turn;
    }

    private bool IsChildSession(string sessionId)
    {
        var root = _session?.SessionId ?? _item.AcpSessionId;
        return !string.IsNullOrWhiteSpace(root) && !string.Equals(sessionId, root, StringComparison.Ordinal);
    }

    /// <summary>
    /// The subagent a child session belongs to. OpenCode only names the child session in the task tool's
    /// completion metadata — far too late for live steps — so while exactly one running subagent still
    /// lacks a binding, an unknown child session is attributed to it. With several spawns racing the
    /// events stay in the parent timeline rather than being attributed to the wrong subagent.
    /// </summary>
    private SubagentRunViewModel? ResolveChildSessionSubagent(string sessionId)
    {
        if (_subagentsByChildSession.TryGetValue(sessionId, out var bound))
        {
            return bound; // late events may trickle in after completion; they still belong to this subagent
        }
        SubagentRunViewModel? candidate = null;
        foreach (var sub in Subagents)
        {
            if (!sub.IsRunning || _subagentsByChildSession.Values.Contains(sub)) continue;
            if (candidate is not null) return null; // several unbound spawns racing: cannot tell them apart
            candidate = sub;
        }
        if (candidate is not null)
        {
            _subagentsByChildSession[sessionId] = candidate;
        }
        return candidate;
    }

    private void HandleToolCallUpdate(AcpToolCallUpdate update, string? eventSessionId = null)
    {
        var now = DateTimeOffset.Now;

        // Tool calls reported on a subagent's own child session (OpenCode) belong to that subagent's
        // step list, not the parent timeline: the parent never executed them.
        if (!string.IsNullOrWhiteSpace(eventSessionId) && IsChildSession(eventSessionId))
        {
            var host = ResolveChildSessionSubagent(eventSessionId!);
            if (host is not null)
            {
                host.UpsertStep(update);
                RecordToolCallFileImpacts(update, host.DisplayTitle, AgentId, refreshImmediately: true);
                SyncSidebarSubagents();
                NotifyOrchestrationProperties();
                return;
            }
        }

        // Hydrate client-hosted ACP terminal snapshots for tool calls referencing type="terminal" blocks.
        if (update.TerminalIds.Count > 0 && _session is not null)
        {
            foreach (var termId in update.TerminalIds)
            {
                if (_session.TryGetTerminalSnapshot(termId) is { } snap)
                {
                    update.Command ??= snap.Command;
                    if (string.IsNullOrEmpty(update.Stdout) && !string.IsNullOrEmpty(snap.Output))
                    {
                        update.Stdout = snap.Output;
                    }
                    if (!update.ExitCode.HasValue && snap.ExitStatus?.ExitCode is { } code)
                    {
                        update.ExitCode = code;
                    }
                }
            }
        }

        // 1. SubAgent launch / update (Claude Code Agent / Task tool, Antigravity invoke_subagent)
        OnStatsToolCallUpdate(update);
        // Follow-up frames often lose every classifying trait (OpenCode replaces the title with the
        // task description and drops rawInput on completion), so once a tool call id is tracked as a
        // subagent, keep routing its updates to the card no matter how the frame classifies.
        var isTrackedSubagent = !string.IsNullOrWhiteSpace(update.ToolCallId) && _subagentsById.ContainsKey(update.ToolCallId);
        if (update.IsSubagentLaunch || isTrackedSubagent)
        {
            var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? $"sub-{Subagents.Count + 1}" : update.ToolCallId;
            if (!_subagentsById.TryGetValue(id, out var sub))
            {
                sub = new SubagentRunViewModel(
                    id,
                    update.SubagentType ?? "general-purpose",
                    update.Description ?? update.Title,
                    now,
                    onSelect: OpenSubagentInRightPanel,
                    onStop: StopSubagent);
                _subagentsById[id] = sub;
                Subagents.Add(sub);
                if (CurrentPhase is WorkflowPhase.Idle or WorkflowPhase.Research)
                {
                    CurrentPhase = WorkflowPhase.Executing;
                }
            }
            sub.ApplyLaunchUpdate(update, now);
            if (!string.IsNullOrWhiteSpace(update.SubagentChildSessionId))
            {
                _subagentsByChildSession[update.SubagentChildSessionId!] = sub;
            }
            if (sub.RunsAsynchronously)
            {
                EnsureAgyTranscriptMonitor();
                if (string.IsNullOrEmpty(sub.ConversationId) && _agyUnmatchedSpawns.Count > 0)
                {
                    BindAgySpawn(sub, _agyUnmatchedSpawns.Dequeue(), now);
                }
                if (update.Status == "completed" && sub.IsRunning)
                {
                    PollAgySubagents();
                }
            }
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
            EnsureLiveTickTimer();
            return;
        }

        // 1b. SubAgent management actions (Antigravity manage_subagents kill / kill_all)
        if (update.WorkflowAction == "subagent_stop_all")
        {
            foreach (var running in Subagents.Where(s => s.IsRunning))
            {
                running.MarkInterrupted(now);
            }
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
            EnsureLiveTickTimer();
            return;
        }
        if (update.WorkflowAction == "subagent_stop")
        {
            foreach (var targetId in update.TargetSubagentIds)
            {
                if (_agySubagentsByConvId.TryGetValue(targetId, out var byConv) && byConv.IsRunning)
                {
                    byConv.MarkInterrupted(now);
                }
                else if (_subagentsById.TryGetValue(targetId, out var byId) && byId.IsRunning)
                {
                    byId.MarkInterrupted(now);
                }
            }
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
            EnsureLiveTickTimer();
            return;
        }

        // 2. Child tool call executed inside a spawned SubAgent (parentToolUseId)
        if (!string.IsNullOrWhiteSpace(update.ParentToolCallId)
            && _subagentsById.TryGetValue(update.ParentToolCallId!, out var parentSub))
        {
            parentSub.UpsertStep(update);
            RecordToolCallFileImpacts(update, parentSub.DisplayTitle, AgentId, refreshImmediately: true);
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
            return;
        }

        // 3. Claude Code Workflow tools (TodoWrite / TaskCreate / TaskUpdate / EnterPlanMode / ExitPlanMode)
        if (update.WorkflowAction == "todo_write" && update.WorkflowTasks.Count > 0)
        {
            SyncWorkflowTasksFromEntries(update.WorkflowTasks);
            EnsureActiveTurn().SetPlan(update.WorkflowTasks, null);
            return;
        }
        if (update.WorkflowAction == "task_create" && update.WorkflowTasks.Count > 0)
        {
            UpsertWorkflowTasks(update.WorkflowTasks, replaceAll: false);
            return;
        }
        if (update.WorkflowAction == "task_update" && update.WorkflowTasks.Count > 0)
        {
            UpsertWorkflowTasks(update.WorkflowTasks, replaceAll: false);
            return;
        }
        if (update.WorkflowAction == "enter_plan")
        {
            CurrentPhase = WorkflowPhase.PlanGate;
            NotifyOrchestrationProperties();
        }
        else if (update.WorkflowAction == "exit_plan")
        {
            if (!string.IsNullOrWhiteSpace(update.PlanMarkdown))
            {
                EnsureActiveTurn().SetPlan([], update.PlanMarkdown);
            }
            CurrentPhase = update.Status == "completed" ? WorkflowPhase.Executing : WorkflowPhase.PlanGate;
            NotifyOrchestrationProperties();
        }

        // 4. Background Bash follow-up output / stop tools (TaskOutput / BashOutput / TaskStop / KillShell)
        if (update.WorkflowAction == "background_output")
        {
            var shell = FindBackgroundShell(update.BackgroundTaskId);
            if (shell is not null)
            {
                var outText = update.Stdout ?? (update.TextOutputs.Count > 0 ? string.Join("\n", update.TextOutputs) : null);
                shell.AppendOutput(outText, update.Stderr, markUnread: true);
                if (update.ExitCode.HasValue)
                {
                    shell.MarkExited(update.ExitCode, update.Status == "failed", now);
                }
                NotifyOrchestrationProperties();
            }
            return;
        }
        if (update.WorkflowAction == "background_stop")
        {
            var shell = FindBackgroundShell(update.BackgroundTaskId);
            if (shell is not null)
            {
                shell.MarkStopped(now);
                NotifyOrchestrationProperties();
            }
            return;
        }

        // 5. Background Bash launch (Bash with run_in_background: true)
        if (update.IsBackground && (update.Kind == "execute" || !string.IsNullOrWhiteSpace(update.Command)))
        {
            UpsertBackgroundShell(update, now);
        }

        // 6. Regular timeline tool call (with Style 2 Large Bash handling & impacted-files tracking)
        RecordToolCallFileImpacts(update, AgentName, AgentId, refreshImmediately: true);
        EnsureActiveTurn().UpsertToolCall(update);
    }

    private void UpsertBackgroundShell(AcpToolCallUpdate update, DateTimeOffset now)
    {
        var id = string.IsNullOrWhiteSpace(update.ToolCallId) ? $"bg-{BackgroundShells.Count + 1}" : update.ToolCallId;
        if (!_shellsById.TryGetValue(id, out var shell))
        {
            shell = new BackgroundBashViewModel(
                id,
                update.BackgroundTaskId,
                update.Command ?? update.Title ?? "bash",
                update.Description,
                now,
                onSelect: SelectBackgroundShell,
                onStop: StopBackgroundShell,
                onOpenTerminal: OpenBackgroundShellInTerminal);
            _shellsById[id] = shell;
            BackgroundShells.Add(shell);
            SelectedBackgroundShell ??= shell;
        }
        if (!string.IsNullOrWhiteSpace(update.BackgroundTaskId))
        {
            shell.TaskId = update.BackgroundTaskId;
            _shellsByTaskId[update.BackgroundTaskId!] = shell;
        }
        var outText = update.Stdout ?? (update.TextOutputs.Count > 0 ? string.Join("\n", update.TextOutputs) : null);
        shell.AppendOutput(outText, update.Stderr, markUnread: true);
        if (update.Status == "failed" || (update.ExitCode.HasValue && update.ExitCode.Value != 0))
        {
            shell.MarkExited(update.ExitCode, failed: true, now);
        }
        else if (update.ExitCode == 0 && !string.IsNullOrEmpty(update.Stdout)
            && !update.Stdout.Contains("running in background", StringComparison.OrdinalIgnoreCase))
        {
            shell.MarkExited(0, failed: false, now);
        }
        NotifyOrchestrationProperties();
        EnsureLiveTickTimer();
    }

    private BackgroundBashViewModel? FindBackgroundShell(string? taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            if (_shellsByTaskId.TryGetValue(taskId!, out var byTask)) return byTask;
            if (_shellsById.TryGetValue(taskId!, out var byId)) return byId;
        }
        return BackgroundShells.LastOrDefault(s => s.IsRunning) ?? BackgroundShells.LastOrDefault();
    }

    private void SyncWorkflowTasksFromEntries(IReadOnlyList<AcpPlanEntry> entries) => UpsertWorkflowTasks(entries, replaceAll: true);

    private void UpsertWorkflowTasks(IReadOnlyList<AcpPlanEntry> entries, bool replaceAll)
    {
        if (replaceAll)
        {
            // Reconcile tasks in place by Id to avoid tearing down active spinners and flickering the tray (#45).
            var existingById = new Dictionary<string, WorkflowTaskViewModel>(WorkflowTasks.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var existing in WorkflowTasks)
            {
                existingById.TryAdd(existing.Id, existing);
            }

            var desired = new List<WorkflowTaskViewModel>(entries.Count);
            var desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idx = 1;
            foreach (var entry in entries)
            {
                var id = string.IsNullOrWhiteSpace(entry.Id) ? idx.ToString() : entry.Id!;
                if (!existingById.TryGetValue(id, out var vm) || !desiredIds.Add(id))
                {
                    vm = new WorkflowTaskViewModel(id, entry.Content, FocusSubagentById);
                    desiredIds.Add(id);
                }
                vm.Apply(entry, MatchSubagentIdByOwner(entry.Owner));
                desired.Add(vm);
                idx++;
            }

            // Remove items no longer present.
            for (var i = WorkflowTasks.Count - 1; i >= 0; i--)
            {
                if (!desired.Contains(WorkflowTasks[i]))
                {
                    WorkflowTasks.RemoveAt(i);
                }
            }

            // Align order and insert new items in place.
            for (var i = 0; i < desired.Count; i++)
            {
                var target = desired[i];
                if (i < WorkflowTasks.Count && ReferenceEquals(WorkflowTasks[i], target))
                {
                    continue;
                }
                var currentIdx = WorkflowTasks.IndexOf(target);
                if (currentIdx >= 0)
                {
                    WorkflowTasks.Move(currentIdx, i);
                }
                else
                {
                    WorkflowTasks.Insert(i, target);
                }
            }
        }
        else
        {
            foreach (var entry in entries)
            {
                var id = string.IsNullOrWhiteSpace(entry.Id) ? (WorkflowTasks.Count + 1).ToString() : entry.Id!;
                var existing = WorkflowTasks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                {
                    existing = new WorkflowTaskViewModel(id, entry.Content, FocusSubagentById);
                    WorkflowTasks.Add(existing);
                }
                existing.Apply(entry, MatchSubagentIdByOwner(entry.Owner));
            }
        }

        if (WorkflowTasks.Count > 0 && CurrentPhase != WorkflowPhase.PlanGate)
        {
            CurrentPhase = WorkflowTasks.All(t => t.IsCompleted)
                ? WorkflowPhase.Completed
                : WorkflowPhase.Executing;
        }
        NotifyOrchestrationProperties();
    }

    private string? MatchSubagentIdByOwner(string? owner)
    {
        if (string.IsNullOrWhiteSpace(owner)) return null;
        return Subagents.LastOrDefault(s => string.Equals(s.AgentType, owner, StringComparison.OrdinalIgnoreCase))?.Id;
    }

    private void FocusSubagentById(string subagentId)
    {
        if (_subagentsById.TryGetValue(subagentId, out var sub))
        {
            OpenSubagentInRightPanel(sub);
        }
    }

    private void StopSubagent(SubagentRunViewModel sub)
    {
        sub.MarkInterrupted(DateTimeOffset.Now);
        SyncSidebarSubagents();
        NotifyOrchestrationProperties();
    }

    private void StopBackgroundShell(BackgroundBashViewModel shell)
    {
        shell.MarkStopped(DateTimeOffset.Now);
        NotifyOrchestrationProperties();
        EnsureLiveTickTimer();
    }

    private void OpenBackgroundShellInTerminal(BackgroundBashViewModel shell)
    {
        _opener.OpenTerminal(_item.WorkspaceId, WorkingDirectory);
    }

    private void SyncSidebarSubagents()
    {
        if (_subagents is null) return;
        var snapshot = Subagents.Select(s => s.ToExternalRun()).ToList();
        _subagents.ReportExternal(_item.Id, snapshot);
    }

    private void PruneFinishedForegroundSubagents()
    {
        var removed = false;
        for (var i = Subagents.Count - 1; i >= 0; i--)
        {
            if (!Subagents[i].IsRunning && !Subagents[i].IsBackground)
            {
                _subagentsById.Remove(Subagents[i].Id);
                if (ReferenceEquals(SelectedSubagent, Subagents[i])) SelectedSubagent = null;
                Subagents.RemoveAt(i);
                removed = true;
            }
        }
        if (removed)
        {
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
        }
    }

    private void ResetOrchestrationState()
    {
        StopLiveTickTimer();
        WorkflowTasks.Clear();
        Subagents.Clear();
        _subagentsById.Clear();
        _subagentsByChildSession.Clear();
        _agySubagentsByConvId.Clear();
        _agyUnmatchedSpawns.Clear();
        _agyBufferedMessages.Clear();
        _agyParentTranscriptPath = null;
        _agyParentTranscriptOffset = 0;
        BackgroundShells.Clear();
        _shellsById.Clear();
        _shellsByTaskId.Clear();
        SelectedSubagent = null;
        SelectedBackgroundShell = null;
        IsActivityTrayExpanded = false;
        IsWorkflowTasksExpanded = true;
        CurrentPhase = WorkflowPhase.Idle;
        ScriptPreview.Close();
        PlanPreview.Close();
        ClearLocalFileImpacts();
        _subagents?.ReportExternal(_item.Id, []);
        NotifyOrchestrationProperties();
    }

    private void NotifyOrchestrationProperties()
    {
        var next = new OrchestrationSnapshot(
            HasWorkflowTasks,
            HasSubagents,
            HasBackgroundShells,
            HasCollabTrayItems,
            HasActivityTray,
            IsSingleBackgroundShell,
            IsMultiActivityTray,
            SingleBackgroundShell,
            ShowCollapsedSingleShellActions,
            ShowCollapsedSingleShellStop,
            HasRunningSubagents,
            HasRunningBackgroundShells,
            HasRunningWorkflowTasks,
            HasRunningCollabItems,
            HasWaitingCollabItems,
            HasFailedWorkflowTasks,
            ShowSpinnerInActivityHeader,
            ShowRunningBashDotOnly,
            HasFailedBackgroundShell,
            HasRunningActivity,
            HasWaitingActivity,
            HasFailedActivity,
            HasCompletedActivity,
            HasExpandedBackgroundShellLogs,
            IsOnlyWorkflowTasks,
            ShowCollabSectionHeader,
            ShowWorkflowTasksSectionHeader,
            IsWorkflowTasksListVisible,
            WorkflowProgressPercent,
            IsAllWorkflowTasksCompleted,
            WorkflowProgressRatioText,
            ActiveWorkflowTaskTitle,
            ShowCollapsedActiveTaskPreview,
            ShowMultiHeaderSummary,
            ActivityTrayTitle,
            ActivityTraySummary,
            WorkflowTasksSummaryText);

        var prev = _lastOrchestrationSnapshot;
        _lastOrchestrationSnapshot = next;

        if (prev is null)
        {
            OnPropertyChanged(nameof(HasWorkflowTasks));
            OnPropertyChanged(nameof(HasSubagents));
            OnPropertyChanged(nameof(HasBackgroundShells));
            OnPropertyChanged(nameof(HasCollabTrayItems));
            OnPropertyChanged(nameof(HasActivityTray));
            OnPropertyChanged(nameof(IsSingleBackgroundShell));
            OnPropertyChanged(nameof(IsMultiActivityTray));
            OnPropertyChanged(nameof(SingleBackgroundShell));
            OnPropertyChanged(nameof(ShowCollapsedSingleShellActions));
            OnPropertyChanged(nameof(ShowCollapsedSingleShellStop));
            OnPropertyChanged(nameof(HasRunningSubagents));
            OnPropertyChanged(nameof(HasRunningBackgroundShells));
            OnPropertyChanged(nameof(HasRunningWorkflowTasks));
            OnPropertyChanged(nameof(HasRunningCollabItems));
            OnPropertyChanged(nameof(HasWaitingCollabItems));
            OnPropertyChanged(nameof(HasFailedWorkflowTasks));
            OnPropertyChanged(nameof(ShowSpinnerInActivityHeader));
            OnPropertyChanged(nameof(ShowRunningBashDotOnly));
            OnPropertyChanged(nameof(HasFailedBackgroundShell));
            OnPropertyChanged(nameof(HasRunningActivity));
            OnPropertyChanged(nameof(HasWaitingActivity));
            OnPropertyChanged(nameof(HasFailedActivity));
            OnPropertyChanged(nameof(HasCompletedActivity));
            OnPropertyChanged(nameof(HasExpandedBackgroundShellLogs));
            OnPropertyChanged(nameof(IsOnlyWorkflowTasks));
            OnPropertyChanged(nameof(ShowCollabSectionHeader));
            OnPropertyChanged(nameof(ShowWorkflowTasksSectionHeader));
            OnPropertyChanged(nameof(IsWorkflowTasksListVisible));
            OnPropertyChanged(nameof(WorkflowProgressPercent));
            OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
            OnPropertyChanged(nameof(WorkflowProgressRatioText));
            OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
            OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
            OnPropertyChanged(nameof(ShowMultiHeaderSummary));
            OnPropertyChanged(nameof(ActivityTrayTitle));
            OnPropertyChanged(nameof(ActivityTraySummary));
            OnPropertyChanged(nameof(WorkflowTasksSummaryText));
            return;
        }

        if (prev.HasWorkflowTasks != next.HasWorkflowTasks) OnPropertyChanged(nameof(HasWorkflowTasks));
        if (prev.HasSubagents != next.HasSubagents) OnPropertyChanged(nameof(HasSubagents));
        if (prev.HasBackgroundShells != next.HasBackgroundShells) OnPropertyChanged(nameof(HasBackgroundShells));
        if (prev.HasCollabTrayItems != next.HasCollabTrayItems) OnPropertyChanged(nameof(HasCollabTrayItems));
        if (prev.HasActivityTray != next.HasActivityTray) OnPropertyChanged(nameof(HasActivityTray));
        if (prev.IsSingleBackgroundShell != next.IsSingleBackgroundShell) OnPropertyChanged(nameof(IsSingleBackgroundShell));
        if (prev.IsMultiActivityTray != next.IsMultiActivityTray) OnPropertyChanged(nameof(IsMultiActivityTray));
        if (!ReferenceEquals(prev.SingleBackgroundShell, next.SingleBackgroundShell)) OnPropertyChanged(nameof(SingleBackgroundShell));
        if (prev.ShowCollapsedSingleShellActions != next.ShowCollapsedSingleShellActions) OnPropertyChanged(nameof(ShowCollapsedSingleShellActions));
        if (prev.ShowCollapsedSingleShellStop != next.ShowCollapsedSingleShellStop) OnPropertyChanged(nameof(ShowCollapsedSingleShellStop));
        if (prev.HasRunningSubagents != next.HasRunningSubagents) OnPropertyChanged(nameof(HasRunningSubagents));
        if (prev.HasRunningBackgroundShells != next.HasRunningBackgroundShells) OnPropertyChanged(nameof(HasRunningBackgroundShells));
        if (prev.HasRunningWorkflowTasks != next.HasRunningWorkflowTasks) OnPropertyChanged(nameof(HasRunningWorkflowTasks));
        if (prev.HasRunningCollabItems != next.HasRunningCollabItems) OnPropertyChanged(nameof(HasRunningCollabItems));
        if (prev.HasWaitingCollabItems != next.HasWaitingCollabItems) OnPropertyChanged(nameof(HasWaitingCollabItems));
        if (prev.HasFailedWorkflowTasks != next.HasFailedWorkflowTasks) OnPropertyChanged(nameof(HasFailedWorkflowTasks));
        if (prev.ShowSpinnerInActivityHeader != next.ShowSpinnerInActivityHeader) OnPropertyChanged(nameof(ShowSpinnerInActivityHeader));
        if (prev.ShowRunningBashDotOnly != next.ShowRunningBashDotOnly) OnPropertyChanged(nameof(ShowRunningBashDotOnly));
        if (prev.HasFailedBackgroundShell != next.HasFailedBackgroundShell) OnPropertyChanged(nameof(HasFailedBackgroundShell));
        if (prev.HasRunningActivity != next.HasRunningActivity) OnPropertyChanged(nameof(HasRunningActivity));
        if (prev.HasWaitingActivity != next.HasWaitingActivity) OnPropertyChanged(nameof(HasWaitingActivity));
        if (prev.HasFailedActivity != next.HasFailedActivity) OnPropertyChanged(nameof(HasFailedActivity));
        if (prev.HasCompletedActivity != next.HasCompletedActivity) OnPropertyChanged(nameof(HasCompletedActivity));
        if (prev.HasExpandedBackgroundShellLogs != next.HasExpandedBackgroundShellLogs) OnPropertyChanged(nameof(HasExpandedBackgroundShellLogs));
        if (prev.IsOnlyWorkflowTasks != next.IsOnlyWorkflowTasks) OnPropertyChanged(nameof(IsOnlyWorkflowTasks));
        if (prev.ShowCollabSectionHeader != next.ShowCollabSectionHeader) OnPropertyChanged(nameof(ShowCollabSectionHeader));
        if (prev.ShowWorkflowTasksSectionHeader != next.ShowWorkflowTasksSectionHeader) OnPropertyChanged(nameof(ShowWorkflowTasksSectionHeader));
        if (prev.IsWorkflowTasksListVisible != next.IsWorkflowTasksListVisible) OnPropertyChanged(nameof(IsWorkflowTasksListVisible));
        if (Math.Abs(prev.WorkflowProgressPercent - next.WorkflowProgressPercent) > 0.01) OnPropertyChanged(nameof(WorkflowProgressPercent));
        if (prev.IsAllWorkflowTasksCompleted != next.IsAllWorkflowTasksCompleted) OnPropertyChanged(nameof(IsAllWorkflowTasksCompleted));
        if (!string.Equals(prev.WorkflowProgressRatioText, next.WorkflowProgressRatioText, StringComparison.Ordinal)) OnPropertyChanged(nameof(WorkflowProgressRatioText));
        if (!string.Equals(prev.ActiveWorkflowTaskTitle, next.ActiveWorkflowTaskTitle, StringComparison.Ordinal)) OnPropertyChanged(nameof(ActiveWorkflowTaskTitle));
        if (prev.ShowCollapsedActiveTaskPreview != next.ShowCollapsedActiveTaskPreview) OnPropertyChanged(nameof(ShowCollapsedActiveTaskPreview));
        if (prev.ShowMultiHeaderSummary != next.ShowMultiHeaderSummary) OnPropertyChanged(nameof(ShowMultiHeaderSummary));
        if (!string.Equals(prev.ActivityTrayTitle, next.ActivityTrayTitle, StringComparison.Ordinal)) OnPropertyChanged(nameof(ActivityTrayTitle));
        if (!string.Equals(prev.ActivityTraySummary, next.ActivityTraySummary, StringComparison.Ordinal)) OnPropertyChanged(nameof(ActivityTraySummary));
        if (!string.Equals(prev.WorkflowTasksSummaryText, next.WorkflowTasksSummaryText, StringComparison.Ordinal)) OnPropertyChanged(nameof(WorkflowTasksSummaryText));
    }

    private void OnSessionTelemetryChanged(object? sender, SessionTelemetrySnapshot? snapshot)
    {
        if (_disposed) return;
        // Telemetry fires at 4 Hz for whichever tab is streaming; ignore snapshots belonging to other tabs.
        if (snapshot is not null && !string.Equals(snapshot.ItemId, _item.Id, StringComparison.Ordinal)) return;
        SetUi(RefreshComposerFooterTelemetry);
    }

    private void RefreshComposerFooterTelemetry()
    {
        if (_disposed || _telemetry is null) return;
        var snap = _telemetry.Get(_item.Id);
        if (snap is null)
        {
            ComposerFooterTelemetryText = "";
            IsComposerFooterStreaming = false;
            ComposerFooterTelemetryTooltip = "";
            return;
        }

        var parts = new List<string>(2);
        if (double.IsFinite(snap.CurrentTps) && snap.CurrentTps > 0)
        {
            var num = snap.CurrentTps >= 100
                ? snap.CurrentTps.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                : snap.CurrentTps.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            parts.Add($"{(snap.IsTpsEstimated ? "~" : "")}{num} tok/s");
        }
        else if (snap.IsStreaming)
        {
            parts.Add(AppLangResources.Get(AppLangResourceKind.AgentGuiComposerFooterStreaming));
        }

        if (snap.CacheHitRate is { } cacheRate && double.IsFinite(cacheRate))
        {
            var pct = $"{Math.Round(cacheRate * 100.0):0}%";
            parts.Add(AppLangResources.Format(AppLangResourceKind.AgentGuiComposerFooterCache, pct));
        }

        var text = parts.Count > 0 ? string.Join(" · ", parts) : "";
        ComposerFooterTelemetryText = text;
        IsComposerFooterStreaming = snap.IsStreaming;
        ComposerFooterTelemetryTooltip = text;
    }

    private void OpenImpactedFile(string fullPath)
    {
        IsImpactedFilesOpen = false;
        OpenToolFile(fullPath);
    }

    private void OpenImpactedDiff(string fullPath)
    {
        IsImpactedFilesOpen = false;
        OpenToolDiff(fullPath);
    }

    private void ClearLocalFileImpacts()
    {
        lock (_fileImpactGate)
        {
            _localFileImpactsByToolId.Clear();
            _localImpactSnapshotsByKey.Clear();
            _retainedImpactTextChars = 0;
            _impactedDiffByKey.Clear();
        }
        IsImpactedFilesOpen = false;
        RefreshImpactedFiles();
        NotifyAncestorsImpactedFilesChanged();
    }

    private void RecordToolCallFileImpacts(AcpToolCallUpdate update, string sourceAgentLabel, string? sourceAgentId, bool refreshImmediately)
    {
        var toolId = string.IsNullOrWhiteSpace(update.ToolCallId)
            ? $"tool-impact-{Interlocked.Increment(ref _fileImpactSequence)}"
            : update.ToolCallId;

        var extracted = ExtractFileImpacts(update, sourceAgentLabel, sourceAgentId);
        if (extracted.Count == 0) return;

        var changed = false;
        lock (_fileImpactGate)
        {
            if (_localFileImpactsByToolId.TryGetValue(toolId, out var existing))
            {
                // Keep earliest sequence number and merge non-empty line stats so trailing status-only updates never regress data.
                var seq = existing.Count > 0 ? existing[0].Sequence : Interlocked.Increment(ref _fileImpactSequence);
                var merged = new List<RecordedFileImpact>(extracted.Count);
                foreach (var item in extracted)
                {
                    var prev = existing.FirstOrDefault(e => string.Equals(e.NormalizedKey, item.NormalizedKey, StringComparison.Ordinal));
                    var status = prev is not null && prev.Status == "A" && item.Status == "M" ? "A" : item.Status;
                    var added = item.AddedLines > 0 || item.RemovedLines > 0 ? item.AddedLines : (prev?.AddedLines ?? 0);
                    var removed = item.AddedLines > 0 || item.RemovedLines > 0 ? item.RemovedLines : (prev?.RemovedLines ?? 0);
                    var itemSeq = prev?.Sequence ?? seq;
                    if (MergeImpactTextSnapshotLocked(item.NormalizedKey, itemSeq, item.OriginalText, item.ModifiedText))
                    {
                        changed = true;
                    }
                    // Strip file body text from per-tool entries; deduplicated fallback snapshots live in _localImpactSnapshotsByKey.
                    merged.Add(item with
                    {
                        Status = status,
                        AddedLines = added,
                        RemovedLines = removed,
                        Sequence = itemSeq,
                        OriginalText = null,
                        ModifiedText = null,
                    });
                }
                if (!FileImpactsEqual(existing, merged))
                {
                    _localFileImpactsByToolId[toolId] = merged;
                    changed = true;
                }
            }
            else
            {
                var seq = Interlocked.Increment(ref _fileImpactSequence);
                var stripped = new List<RecordedFileImpact>(extracted.Count);
                foreach (var item in extracted)
                {
                    MergeImpactTextSnapshotLocked(item.NormalizedKey, seq, item.OriginalText, item.ModifiedText);
                    stripped.Add(item with
                    {
                        Sequence = seq,
                        OriginalText = null,
                        ModifiedText = null,
                    });
                }
                _localFileImpactsByToolId[toolId] = stripped;
                changed = true;
            }
        }

        if (changed && refreshImmediately)
        {
            RefreshImpactedFiles();
            NotifyAncestorsImpactedFilesChanged();
        }
    }

    private bool MergeImpactTextSnapshotLocked(string normalizedKey, long seq, string? originalText, string? modifiedText)
    {
        if (originalText is null && modifiedText is null) return false;
        if (!_localImpactSnapshotsByKey.TryGetValue(normalizedKey, out var cur))
        {
            var keptOrig = TryReserveImpactText(originalText);
            var keptMod = TryReserveImpactText(modifiedText);
            if (keptOrig is null && keptMod is null) return false;
            _localImpactSnapshotsByKey[normalizedKey] = (keptOrig, keptOrig is not null ? seq : long.MaxValue, keptMod, keptMod is not null ? seq : long.MinValue);
            return true;
        }

        var nextOrig = cur.FirstOriginal;
        var nextOrigSeq = cur.FirstOriginalSeq;
        if (originalText is not null && (cur.FirstOriginal is null || seq < cur.FirstOriginalSeq))
        {
            if (TryReplaceImpactText(cur.FirstOriginal, originalText, out var updatedOrig))
            {
                nextOrig = updatedOrig;
                nextOrigSeq = seq;
            }
        }

        var nextMod = cur.LastModified;
        var nextModSeq = cur.LastModifiedSeq;
        if (modifiedText is not null && (cur.LastModified is null || seq >= cur.LastModifiedSeq))
        {
            if (TryReplaceImpactText(cur.LastModified, modifiedText, out var updatedMod))
            {
                nextMod = updatedMod;
                nextModSeq = seq;
            }
        }

        if (string.Equals(nextOrig, cur.FirstOriginal, StringComparison.Ordinal)
            && nextOrigSeq == cur.FirstOriginalSeq
            && string.Equals(nextMod, cur.LastModified, StringComparison.Ordinal)
            && nextModSeq == cur.LastModifiedSeq)
        {
            return false;
        }

        _localImpactSnapshotsByKey[normalizedKey] = (nextOrig, nextOrigSeq, nextMod, nextModSeq);
        return true;
    }

    private string? TryReserveImpactText(string? text)
    {
        if (text is null || text.Length > MaxRetainedImpactTextChars) return null;
        if (_retainedImpactTextChars + text.Length > MaxTotalRetainedImpactTextChars) return null;
        _retainedImpactTextChars += text.Length;
        return text;
    }

    private bool TryReplaceImpactText(string? existing, string candidate, out string? result)
    {
        if (candidate.Length > MaxRetainedImpactTextChars)
        {
            result = existing;
            return false;
        }
        var existingLen = existing?.Length ?? 0;
        var delta = candidate.Length - existingLen;
        if (delta > 0 && _retainedImpactTextChars + delta > MaxTotalRetainedImpactTextChars)
        {
            result = existing;
            return false;
        }
        _retainedImpactTextChars = Math.Max(0, _retainedImpactTextChars + delta);
        result = candidate;
        return true;
    }

    private List<RecordedFileImpact> ExtractFileImpacts(AcpToolCallUpdate update, string sourceAgentLabel, string? sourceAgentId)
    {
        var results = new List<RecordedFileImpact>();
        var toolName = update.Name?.Trim() ?? "";
        var kind = update.Kind?.Trim().ToLowerInvariant() ?? "";
        var isDeleteTool = kind == "delete" || FileDeleteToolNames.Contains(toolName);
        var isWriteTool = FileWriteToolNames.Contains(toolName);

        if (update.Diffs.Count > 0)
        {
            foreach (var diff in update.Diffs)
            {
                if (string.IsNullOrWhiteSpace(diff.Path)) continue;
                var (key, full, rel) = NormalizeImpactedPath(diff.Path);
                if (key.Length == 0) continue;
                var (added, removed) = CountSimpleDiffLines(diff.OldText, diff.NewText);
                var status = isDeleteTool
                    ? "D"
                    : string.IsNullOrEmpty(diff.OldText) && !string.IsNullOrEmpty(diff.NewText) && kind != "move"
                        ? "A"
                        : "M";
                // Never pin multi-hundred-KB file contents in _localFileImpactsByToolId across every edit;
                // only keep small fallback snapshots (<= 64 KB) for non-git/untracked diff previews.
                var origSnap = diff.OldText is { Length: <= MaxRetainedImpactTextChars } ? diff.OldText
                    : diff.OldText is null && status == "A" ? "" : null;
                var modSnap = diff.NewText is { Length: <= MaxRetainedImpactTextChars } ? diff.NewText
                    : diff.NewText is null && status == "D" ? "" : null;
                results.Add(new RecordedFileImpact(
                    key,
                    full,
                    rel,
                    status,
                    added,
                    removed,
                    sourceAgentLabel,
                    sourceAgentId,
                    0,
                    origSnap,
                    modSnap));
            }
            return results;
        }

        var isMutating = kind is "edit" or "delete" or "move"
            || isDeleteTool
            || isWriteTool
            || FileEditToolNames.Contains(toolName);
        if (!isMutating) return results;

        var rawPaths = new List<string>();
        foreach (var loc in update.Locations)
        {
            if (!string.IsNullOrWhiteSpace(loc.Path)) rawPaths.Add(loc.Path);
        }
        if (rawPaths.Count == 0 && update.RawInput is { ValueKind: JsonValueKind.Object } rawIn)
        {
            foreach (var propName in FilePathInputPropertyNames)
            {
                if (rawIn.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String
                    && el.GetString() is { Length: > 0 } p)
                {
                    rawPaths.Add(p);
                    break;
                }
            }
        }
        if (rawPaths.Count == 0) return results;

        var inferredAdded = 0;
        string? inferredContent = null;
        if (isWriteTool && update.RawInput is { ValueKind: JsonValueKind.Object } writeIn)
        {
            foreach (var contentProp in FileContentInputPropertyNames)
            {
                if (writeIn.TryGetProperty(contentProp, out var el) && el.ValueKind == JsonValueKind.String
                    && el.GetString() is { Length: > 0 } body)
                {
                    inferredAdded = CountNormalizedLines(body);
                    inferredContent = body.Length <= MaxRetainedImpactTextChars ? body : null;
                    break;
                }
            }
        }

        var defaultStatus = isDeleteTool ? "D" : isWriteTool ? "A" : "M";
        var seenInCall = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in rawPaths)
        {
            var (key, full, rel) = NormalizeImpactedPath(raw);
            if (key.Length == 0 || !seenInCall.Add(key)) continue;
            results.Add(new RecordedFileImpact(
                key,
                full,
                rel,
                defaultStatus,
                inferredAdded,
                0,
                sourceAgentLabel,
                sourceAgentId,
                0,
                inferredContent is not null ? "" : null,
                inferredContent));
        }
        return results;
    }

    private (string NormalizedKey, string FullPath, string RelativePath) NormalizeImpactedPath(string rawPath)
    {
        var candidate = rawPath.Trim();
        if (candidate.Length == 0) return ("", "", "");
        string full;
        try
        {
            full = Path.IsPathRooted(candidate)
                ? Path.GetFullPath(candidate)
                : !string.IsNullOrWhiteSpace(WorkingDirectory)
                    ? Path.GetFullPath(Path.Combine(WorkingDirectory, candidate))
                    : Path.GetFullPath(candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            full = candidate;
        }

        var relative = !string.IsNullOrWhiteSpace(WorkingDirectory) && IsStrictlyWithinDirectory(full, WorkingDirectory)
            ? Path.GetRelativePath(WorkingDirectory, full).Replace('\\', '/')
            : candidate.Replace('\\', '/');
        var key = OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
        return (key, full, relative);
    }

    private List<RecordedFileImpact> SnapshotLocalFileImpacts(string? overrideAgentLabel = null)
    {
        lock (_fileImpactGate)
        {
            if (_localFileImpactsByToolId.Count == 0) return [];
            var result = new List<RecordedFileImpact>(_localFileImpactsByToolId.Count);
            foreach (var list in _localFileImpactsByToolId.Values)
            {
                foreach (var entry in list)
                {
                    string? orig = null;
                    string? mod = null;
                    if (_localImpactSnapshotsByKey.TryGetValue(entry.NormalizedKey, out var snap))
                    {
                        if (entry.Sequence == snap.FirstOriginalSeq) orig = snap.FirstOriginal;
                        if (entry.Sequence == snap.LastModifiedSeq) mod = snap.LastModified;
                    }
                    var item = orig is not null || mod is not null || !string.IsNullOrWhiteSpace(overrideAgentLabel)
                        ? entry with
                        {
                            AgentLabel = string.IsNullOrWhiteSpace(overrideAgentLabel) ? entry.AgentLabel : overrideAgentLabel!,
                            OriginalText = orig,
                            ModifiedText = mod,
                        }
                        : entry;
                    result.Add(item);
                }
            }
            return result;
        }
    }

    private void NotifyAncestorsImpactedFilesChanged()
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { _item.Id };
        var parentId = _item.ParentItemId;
        while (!string.IsNullOrWhiteSpace(parentId) && visited.Add(parentId))
        {
            if (TryGetActiveTabModel(parentId) is { } parentVm)
            {
                parentVm.RefreshImpactedFilesOnUi();
                parentId = parentVm._item.ParentItemId;
            }
            else
            {
                parentId = _projects.FindItem(parentId)?.ParentItemId;
            }
        }
    }

    private void RefreshImpactedFilesOnUi()
    {
        if (_disposed) return;
        SetUi(RefreshImpactedFiles);
    }

    /// <summary>Recomputes the deduplicated Session &amp; Team Impacted Files overview in place (zero flicker, #51).</summary>
    internal void RefreshImpactedFiles()
    {
        if (_disposed) return;

        var collected = new List<RecordedFileImpact>();
        collected.AddRange(SnapshotLocalFileImpacts());

        // Aggregate impacted files from spawned child collab sessions (recursively, cycle-safe).
        if (_collab is not null)
        {
            var visited = new HashSet<string>(StringComparer.Ordinal) { _item.Id };
            var queue = new Queue<ProjectItem>();
            foreach (var child in _collab.GetSpawnedChildren(_item.Id))
            {
                if (visited.Add(child.Id)) queue.Enqueue(child);
            }
            while (queue.Count > 0)
            {
                var childItem = queue.Dequeue();
                if (TryGetActiveTabModel(childItem.Id) is { } childVm)
                {
                    var childLabel = string.IsNullOrWhiteSpace(childItem.DisplayTitle) ? childVm.AgentName : childItem.DisplayTitle;
                    collected.AddRange(childVm.SnapshotLocalFileImpacts(childLabel));
                }
                foreach (var grandChild in _collab.GetSpawnedChildren(childItem.Id))
                {
                    if (visited.Add(grandChild.Id)) queue.Enqueue(grandChild);
                }
            }
        }

        // Deduplicate by normalized path while preserving first-touch order, status priority, cumulative line stats, and agents.
        var grouped = new Dictionary<string, (string FullPath, string RelativePath, string FirstStatus, string LastStatus, int Added, int Removed, List<string> Agents, string? FirstAgentId, int Touches, long MinSeq, long MaxSeq, string? FirstOriginal, string? LastModified)>(StringComparer.Ordinal);
        foreach (var entry in collected)
        {
            if (!grouped.TryGetValue(entry.NormalizedKey, out var agg))
            {
                var rel = !string.IsNullOrWhiteSpace(WorkingDirectory) && IsStrictlyWithinDirectory(entry.FullPath, WorkingDirectory)
                    ? Path.GetRelativePath(WorkingDirectory, entry.FullPath).Replace('\\', '/')
                    : entry.RelativePath;
                grouped[entry.NormalizedKey] = (
                    entry.FullPath,
                    rel,
                    entry.Status,
                    entry.Status,
                    entry.AddedLines,
                    entry.RemovedLines,
                    string.IsNullOrWhiteSpace(entry.AgentLabel) ? [] : [entry.AgentLabel],
                    entry.AgentId,
                    1,
                    entry.Sequence,
                    entry.Sequence,
                    entry.OriginalText,
                    entry.ModifiedText);
            }
            else
            {
                var firstStatus = entry.Sequence < agg.MinSeq ? entry.Status : agg.FirstStatus;
                var lastStatus = entry.Sequence >= agg.MaxSeq ? entry.Status : agg.LastStatus;
                var firstOriginal = entry.Sequence < agg.MinSeq
                    ? (entry.OriginalText ?? agg.FirstOriginal)
                    : (agg.FirstOriginal ?? entry.OriginalText);
                var lastModified = entry.Sequence >= agg.MaxSeq
                    ? (entry.ModifiedText ?? agg.LastModified)
                    : (agg.LastModified ?? entry.ModifiedText);
                if (!string.IsNullOrWhiteSpace(entry.AgentLabel)
                    && !agg.Agents.Contains(entry.AgentLabel, StringComparer.OrdinalIgnoreCase))
                {
                    agg.Agents.Add(entry.AgentLabel);
                }
                grouped[entry.NormalizedKey] = (
                    agg.FullPath,
                    agg.RelativePath,
                    firstStatus,
                    lastStatus,
                    agg.Added + entry.AddedLines,
                    agg.Removed + entry.RemovedLines,
                    agg.Agents,
                    agg.FirstAgentId ?? entry.AgentId,
                    agg.Touches + 1,
                    Math.Min(agg.MinSeq, entry.Sequence),
                    Math.Max(agg.MaxSeq, entry.Sequence),
                    firstOriginal,
                    lastModified);
            }
        }

        lock (_fileImpactGate)
        {
            _impactedDiffByKey.Clear();
            foreach (var (key, agg) in grouped)
            {
                if (agg.FirstOriginal is not null || agg.LastModified is not null)
                {
                    _impactedDiffByKey[key] = (agg.FirstOriginal, agg.LastModified);
                }
            }
        }

        var ordered = grouped
            .OrderBy(kv => kv.Value.MinSeq)
            .ThenBy(kv => kv.Value.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var existingByKey = new Dictionary<string, ImpactedFileItemViewModel>(ImpactedFiles.Count, StringComparer.Ordinal);
        foreach (var existing in ImpactedFiles)
        {
            existingByKey.TryAdd(existing.NormalizedKey, existing);
        }

        var desiredKeys = new HashSet<string>(ordered.Select(kv => kv.Key), StringComparer.Ordinal);
        for (var i = ImpactedFiles.Count - 1; i >= 0; i--)
        {
            if (!desiredKeys.Contains(ImpactedFiles[i].NormalizedKey))
            {
                ImpactedFiles.RemoveAt(i);
            }
        }

        var totalAdded = 0;
        var totalRemoved = 0;
        var diffHandler = _workspaceCommands is null ? null : (Action<string>)OpenImpactedDiff;

        for (var i = 0; i < ordered.Count; i++)
        {
            var key = ordered[i].Key;
            var agg = ordered[i].Value;
            var effectiveStatus = agg.LastStatus == "D"
                ? "D"
                : agg.FirstStatus == "A"
                    ? "A"
                    : "M";
            var agentsText = string.Join(", ", agg.Agents);
            totalAdded += agg.Added;
            totalRemoved += agg.Removed;

            if (existingByKey.TryGetValue(key, out var item))
            {
                item.UpdateInPlace(effectiveStatus, agg.Added, agg.Removed, agentsText, agg.FirstAgentId, agg.Touches);
                if (i >= ImpactedFiles.Count || !ReferenceEquals(ImpactedFiles[i], item))
                {
                    var curIdx = ImpactedFiles.IndexOf(item);
                    if (curIdx >= 0) ImpactedFiles.Move(curIdx, i);
                    else ImpactedFiles.Insert(i, item);
                }
            }
            else
            {
                var created = new ImpactedFileItemViewModel(
                    key,
                    agg.FullPath,
                    agg.RelativePath,
                    effectiveStatus,
                    agg.Added,
                    agg.Removed,
                    agentsText,
                    agg.FirstAgentId,
                    agg.Touches,
                    OpenImpactedFile,
                    diffHandler);
                ImpactedFiles.Insert(i, created);
            }
        }

        var count = ImpactedFiles.Count;
        if (count == 0 && IsImpactedFilesOpen)
        {
            IsImpactedFilesOpen = false;
        }

        var countChanged = _lastImpactedCount != count;
        var hadChanged = (_lastImpactedCount > 0) != (count > 0);
        var addedChanged = _lastImpactedAdded != totalAdded;
        var removedChanged = _lastImpactedRemoved != totalRemoved;

        _lastImpactedCount = count;
        _lastImpactedAdded = totalAdded;
        _lastImpactedRemoved = totalRemoved;
        ImpactedAddedTotal = totalAdded;
        ImpactedRemovedTotal = totalRemoved;

        if (hadChanged)
        {
            OnPropertyChanged(nameof(HasImpactedFiles));
            OnPropertyChanged(nameof(HasHeaderTelemetry));
            OnPropertyChanged(nameof(HasHeaderTelemetrySeparator));
        }
        if (countChanged) OnPropertyChanged(nameof(ImpactedFilesCountText));
        if (addedChanged)
        {
            OnPropertyChanged(nameof(ImpactedAddedTotal));
            OnPropertyChanged(nameof(HasImpactedAdded));
            OnPropertyChanged(nameof(ImpactedAddedText));
        }
        if (removedChanged)
        {
            OnPropertyChanged(nameof(ImpactedRemovedTotal));
            OnPropertyChanged(nameof(HasImpactedRemoved));
            OnPropertyChanged(nameof(ImpactedRemovedText));
        }
        if (countChanged || addedChanged || removedChanged)
        {
            OnPropertyChanged(nameof(ImpactedFilesSummaryText));
            OnPropertyChanged(nameof(ImpactedFilesTooltip));
        }
    }

    private static AgentGuiTabViewModel? TryGetActiveTabModel(string itemId)
    {
        if (ActiveTabModels.TryGetValue(itemId, out var weak) && weak.TryGetTarget(out var vm) && !vm._disposed)
        {
            return vm;
        }
        return null;
    }

    private static bool FileImpactsEqual(List<RecordedFileImpact> a, List<RecordedFileImpact> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static (int Added, int Removed) CountSimpleDiffLines(string? oldText, string? newText)
    {
        var oldLines = SplitNormalizedLines(oldText);
        var newLines = SplitNormalizedLines(newText);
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
        var removed = oldLines.Length - suffix - prefix;
        var added = newLines.Length - suffix - prefix;
        return (Math.Max(0, added), Math.Max(0, removed));
    }

    private static string[] SplitNormalizedLines(string? text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Contains('\r') ? text.Replace("\r\n", "\n") : text;
        return normalized.Split('\n');
    }

    private static int CountNormalizedLines(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var count = 1;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') count++;
        }
        return count;
    }

    private bool _isViewVisible = true;

    internal void SetViewVisible(bool visible)
    {
        if (_isViewVisible == visible) return;
        _isViewVisible = visible;
        if (visible)
        {
            if (_activeTurn is { IsStreaming: true })
            {
                _activeTurn.TickElapsed();
            }
            EnsureLiveTickTimer();
        }
        else
        {
            StopLiveTickTimer();
        }
    }

    private void EnsureLiveTickTimer()
    {
        if (Application.Current is null || !Dispatcher.UIThread.CheckAccess()) return;
        var need = _isViewVisible && (HasRunningSubagents || HasRunningBackgroundShells || (_activeTurn is { IsStreaming: true }));
        if (need && _liveTickTimer is null)
        {
            _liveTickTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _liveTickTimer.Tick += OnLiveTick;
            _liveTickTimer.Start();
        }
        else if (!need && _liveTickTimer is not null)
        {
            StopLiveTickTimer();
        }
    }

    private void StopLiveTickTimer()
    {
        if (_liveTickTimer is null) return;
        _liveTickTimer.Stop();
        _liveTickTimer.Tick -= OnLiveTick;
        _liveTickTimer = null;
    }

    private void OnLiveTick(object? sender, EventArgs e)
    {
        var hasActiveTurn = _activeTurn is { IsStreaming: true };
        if (_disposed || (!HasRunningSubagents && !HasRunningBackgroundShells && !hasActiveTurn))
        {
            StopLiveTickTimer();
            return;
        }
        if (hasActiveTurn)
        {
            _activeTurn!.TickElapsed();
        }
        var now = DateTimeOffset.Now;
        foreach (var s in Subagents)
        {
            if (s.IsRunning) s.Tick(now);
        }
        foreach (var sh in BackgroundShells)
        {
            if (sh.IsRunning) sh.Tick(now);
        }
        if (Subagents.Any(s => s.IsRunning && s.RunsAsynchronously))
        {
            PollAgySubagents();
        }
    }

    private void InitAgyTranscriptMonitor(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        var isAgy = string.Equals(_definition.Acp?.Dialect, "antigravity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_definition.Id, "agy", StringComparison.OrdinalIgnoreCase);
        if (!isAgy) return;

        var path = AgySubagentTranscript.TranscriptPathFor(sessionId, AgyAppDataDirOverride);
        if (string.Equals(_agyParentTranscriptPath, path, StringComparison.Ordinal)) return;
        _agyParentTranscriptPath = path;
        _agyParentTranscriptOffset = AgySubagentTranscript.CurrentLength(path);
    }

    private void EnsureAgyTranscriptMonitor()
    {
        if (!string.IsNullOrEmpty(_agyParentTranscriptPath)) return;
        var sid = _session?.SessionId ?? _item.AcpSessionId;
        if (string.IsNullOrWhiteSpace(sid)) return;
        _agyParentTranscriptPath = AgySubagentTranscript.TranscriptPathFor(sid, AgyAppDataDirOverride);
        _agyParentTranscriptOffset = 0;
    }

    private void InterruptRunningAsyncSubagents()
    {
        var now = DateTimeOffset.Now;
        var changed = false;
        foreach (var s in Subagents)
        {
            if (s.IsRunning && s.RunsAsynchronously)
            {
                s.MarkInterrupted(now);
                changed = true;
            }
        }
        if (changed)
        {
            SyncSidebarSubagents();
            NotifyOrchestrationProperties();
            EnsureLiveTickTimer();
        }
    }

    private void PollAgySubagents(bool finalizeMissingTranscript = false)
    {
        var task = PollAgySubagentsCoreAsync(finalizeMissingTranscript);
        if (!task.IsCompleted)
        {
            _agyPollTask = task;
        }
    }

    /// <summary>Runs one deterministic Antigravity subagent transcript poll cycle. For tests.</summary>
    internal async Task PollAgySubagentsNowAsync(bool finalizeMissingTranscript = false)
    {
        while (_agyPolling || _agyPollTask is { IsCompleted: false })
        {
            if (_agyPollTask is { IsCompleted: false } inflight)
            {
                await inflight;
            }
            else
            {
                await Task.Yield();
            }
        }
        var task = PollAgySubagentsCoreAsync(finalizeMissingTranscript);
        _agyPollTask = task;
        await task;
    }

    private sealed record AgyChildPollWork(SubagentRunViewModel Subagent, string Path, long Offset);
    private sealed record AgyChildPollResult(SubagentRunViewModel Subagent, AgyChildTranscriptDelta Delta);

    private async Task PollAgySubagentsCoreAsync(bool finalizeMissingTranscript)
    {
        if (_disposed) return;
        if (_agyPolling)
        {
            _agyPollAgain = true;
            if (finalizeMissingTranscript) _agyFinalizeOnRepoll = true;
            return;
        }
        EnsureAgyTranscriptMonitor();
        var parentPath = _agyParentTranscriptPath;
        var parentOffset = _agyParentTranscriptOffset;
        var appDataDir = AgyAppDataDirOverride;

        var runningAsync = Subagents.Where(s => s.IsRunning && s.RunsAsynchronously).ToList();
        if (runningAsync.Count == 0) return;

        _agyPolling = true;
        try
        {
            // Step 1: Read parent transcript delta off the UI thread.
            AgyParentTranscriptDelta? parentDelta = null;
            var parentExists = false;
            if (!string.IsNullOrEmpty(parentPath))
            {
                (parentExists, parentDelta) = await Task.Run(() =>
                {
                    var exists = File.Exists(parentPath);
                    var delta = exists
                        ? AgySubagentTranscript.ReadParentDelta(parentPath, parentOffset, appDataDir)
                        : null;
                    return (exists, delta);
                }).ConfigureAwait(false);
            }

            // Step 2: Bind newly spawned subagents on the UI thread (before reading children so fast subagents still get their steps read).
            List<AgyChildPollWork> childWork = [];
            List<AgySubagentMessage> messages = [];
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;
                var now = DateTimeOffset.Now;
                if (parentDelta is not null)
                {
                    _agyParentTranscriptOffset = parentDelta.ToOffset;
                    foreach (var spawn in parentDelta.Spawns)
                    {
                        if (_agySubagentsByConvId.ContainsKey(spawn.ConversationId)) continue;
                        var unbound = Subagents.FirstOrDefault(s => s.RunsAsynchronously && string.IsNullOrEmpty(s.ConversationId));
                        if (unbound is not null)
                        {
                            BindAgySpawn(unbound, spawn, now);
                        }
                        else
                        {
                            _agyUnmatchedSpawns.Enqueue(spawn);
                        }
                    }
                    messages.AddRange(parentDelta.Messages);
                }

                foreach (var sub in Subagents)
                {
                    if (sub.IsRunning && sub.RunsAsynchronously && !string.IsNullOrEmpty(sub.TranscriptPath))
                    {
                        childWork.Add(new AgyChildPollWork(sub, sub.TranscriptPath!, sub.TranscriptOffset));
                    }
                }
            });

            // Step 3: Read each bound child's transcript delta off the UI thread.
            List<AgyChildPollResult> childResults = [];
            if (childWork.Count > 0)
            {
                childResults = await Task.Run(() =>
                    childWork.Select(w => new AgyChildPollResult(w.Subagent, AgySubagentTranscript.ReadChildDelta(w.Path, w.Offset))).ToList()
                ).ConfigureAwait(false);
            }

            // Step 4: Apply child tool steps, then completion/error messages on the UI thread.
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;
                var now = DateTimeOffset.Now;
                var changed = false;

                foreach (var res in childResults)
                {
                    var sub = res.Subagent;
                    var delta = res.Delta;
                    if (delta.ToOffset != sub.TranscriptOffset)
                    {
                        sub.TranscriptOffset = delta.ToOffset;
                    }
                    foreach (var call in delta.ToolCalls)
                    {
                        sub.UpsertStep(new AcpToolCallUpdate
                        {
                            ToolCallId = $"agy-{sub.Steps.Count + 1}",
                            Name = call.Name,
                            Kind = call.Kind,
                            Title = call.Target ?? call.Name,
                            Description = call.Target,
                            Status = "in_progress",
                        });
                        changed = true;
                    }
                    if (delta.CompletedResults > 0)
                    {
                        sub.CompleteOldestRunningSteps(delta.CompletedResults, failed: false);
                        changed = true;
                    }
                    if (delta.FailedResults > 0)
                    {
                        sub.CompleteOldestRunningSteps(delta.FailedResults, failed: true);
                        changed = true;
                    }
                }

                foreach (var msg in messages)
                {
                    if (_agySubagentsByConvId.TryGetValue(msg.ConversationId, out var target))
                    {
                        ApplyAgyMessage(target, msg, now);
                        changed = true;
                    }
                    else
                    {
                        _agyBufferedMessages[msg.ConversationId] = msg;
                    }
                }

                if (finalizeMissingTranscript && !parentExists)
                {
                    foreach (var sub in Subagents)
                    {
                        if (sub.IsRunning && sub.RunsAsynchronously && string.IsNullOrEmpty(sub.TranscriptPath))
                        {
                            sub.MarkCompleted(null, now);
                            changed = true;
                        }
                    }
                }

                if (changed)
                {
                    SyncSidebarSubagents();
                    NotifyOrchestrationProperties();
                    EnsureLiveTickTimer();
                }
            });
        }
        finally
        {
            _agyPolling = false;
            if (_agyPollAgain && !_disposed)
            {
                var repollFinalize = _agyFinalizeOnRepoll;
                _agyPollAgain = false;
                _agyFinalizeOnRepoll = false;
                PollAgySubagents(repollFinalize);
            }
        }
    }

    private void BindAgySpawn(SubagentRunViewModel sub, AgySubagentSpawn spawn, DateTimeOffset now)
    {
        sub.ConversationId = spawn.ConversationId;
        sub.TranscriptPath = spawn.TranscriptPath;
        sub.TranscriptOffset = 0;
        _agySubagentsByConvId[spawn.ConversationId] = sub;
        if (_agyBufferedMessages.Remove(spawn.ConversationId, out var buffered))
        {
            ApplyAgyMessage(sub, buffered, now);
        }
    }

    private static void ApplyAgyMessage(SubagentRunViewModel sub, AgySubagentMessage msg, DateTimeOffset now)
    {
        if (msg.IsError)
        {
            sub.MarkFailed(msg.Content, now);
        }
        else
        {
            sub.MarkCompleted(msg.Content, now);
        }
    }

    /// <summary>
    /// Seals the active assistant turn right before appending a persistent decision card
    /// (<see cref="PlanApprovalCardItem"/>, <see cref="QuestionCardItem"/>, <see cref="UrlElicitationCardItem"/>)
    /// so all post-decision output spawns a fresh continuation turn strictly BELOW the resolved card
    /// (preserving exact chronological order on Desktop, Remote Desktop, and Mobile).
    /// </summary>
    private void SealActiveTurnBeforeDecisionCard()
    {
        if (_activeTurn is not { } current) return;
        var hasContent = current.WorkStepCount > 0
            || current.HasMarkdown
            || current.HasGeneratedImages
            || current.HasCompactionNotice
            || current.HasError
            || current.HasStopReasonNotice;
        current.Complete(showDuration: false);
        if (!hasContent)
        {
            Timeline.Remove(current);
            current.Dispose();
        }
        _activeTurn = null;
    }

    private async Task<string?> HandlePermissionRequestAsync(AcpPermissionRequest request, CancellationToken ct)
    {
        if (!request.IsPlanApproval && _pluginAgents is not null)
        {
            var verdict = await _pluginAgents.EvaluateApprovalHooksAsync(
                _item.Id,
                AgentId,
                WorkingDirectory,
                request.ToolCall.Title,
                request.ToolCall.Kind,
                request.ToolCall.RawInput?.ToString(),
                ct).ConfigureAwait(false);
            if (verdict.IsDeny)
            {
                var rejectOption = request.Options.FirstOrDefault(o =>
                    o.Kind.Contains("reject", StringComparison.OrdinalIgnoreCase)
                    || o.Kind.Contains("deny", StringComparison.OrdinalIgnoreCase))?.OptionId;
                var notice = string.IsNullOrWhiteSpace(verdict.Reason)
                    ? PluginText.Get($"已由插件「{verdict.PluginName}」安全策略拦截工具调用。", $"Tool call blocked by plugin \"{verdict.PluginName}\".")
                    : PluginText.Get($"已由插件「{verdict.PluginName}」拦截：{verdict.Reason}", $"Blocked by \"{verdict.PluginName}\": {verdict.Reason}");
                SetUi(() => StatusDetail = notice);
                return rejectOption;
            }
        }

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (request.IsPlanApproval)
        {
            PlanApprovalCardItem? planCard = null;
            CancellationTokenRegistration planReg = default;
            planReg = ct.Register(() =>
            {
                tcs.TrySetResult(null);
                SetUi(() =>
                {
                    if (planCard is { IsResolved: false }) planCard.CancelCommand.Execute(null);
                });
            });
            EnqueueBarrierAction(() =>
            {
                var prev = State;
                State = AgentGuiState.Waiting;
                CurrentPhase = WorkflowPhase.PlanGate;
                planCard = new PlanApprovalCardItem(request, (optionId, feedback) =>
                {
                    planReg.Dispose();
                    if (State == AgentGuiState.Waiting) State = prev == AgentGuiState.Working ? AgentGuiState.Working : AgentGuiState.Ready;
                    if (!string.IsNullOrEmpty(optionId))
                    {
                        CurrentPhase = WorkflowPhase.Executing;
                    }
                    tcs.TrySetResult(optionId);
                    if (!string.IsNullOrWhiteSpace(feedback))
                    {
                        EnqueuePrompt(feedback!, []);
                    }
                });
                SealActiveTurnBeforeDecisionCard();
                Timeline.Add(planCard);
                OnPropertyChanged(nameof(ShowEmptyState));
                OnPropertyChanged(nameof(HasTimeline));
                ScrollToBottomRequested?.Invoke(this, true);
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        PermissionCardItem? card = null;
        var approvalId = Guid.NewGuid().ToString("N");
        var reg = ct.Register(() =>
        {
            _collab?.ClearChildApproval(_item.Id, approvalId);
            ClearPendingApproval(approvalId);
            tcs.TrySetResult(null);
            if (card is not null)
            {
                SetUi(() => RemovePermissionCard(card));
            }
        });

        EnqueueBarrierAction(() =>
        {
            var prev = State;
            State = AgentGuiState.Waiting;
            void ResolvePermission(string? optionId)
            {
                reg.Dispose();
                _collab?.ClearChildApproval(_item.Id, approvalId);
                ClearPendingApproval(approvalId);
                if (State == AgentGuiState.Waiting) State = prev == AgentGuiState.Working ? AgentGuiState.Working : AgentGuiState.Ready;
                tcs.TrySetResult(optionId);
                if (card is not null)
                {
                    var resolvedCard = card;
                    _ = DismissPermissionCardAsync(resolvedCard);
                }
            }

            card = new PermissionCardItem(request, ResolvePermission);
            Timeline.Add(card);
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasTimeline));
            ScrollToBottomRequested?.Invoke(this, true);

            var permTitle = string.IsNullOrWhiteSpace(request.ToolCall.Title)
                ? (request.ToolCall.Name ?? "Tool permission")
                : request.ToolCall.Title!;
            var permDetail = request.ActionDetail ?? request.ToolCall.Command ?? permTitle;
            AddPendingApproval(new AgentGuiPendingApproval(
                approvalId,
                _item.Id,
                permTitle,
                permDetail,
                request.WarningMessage,
                request.Options,
                opt => SetUi(() => ResolvePermission(opt))));

            // Bubble spawned child permission requests up to the parent session so the user can approve in-place.
            if (!string.IsNullOrEmpty(_item.ParentItemId) && _collab is not null)
            {
                var allowOption = request.Options.FirstOrDefault(o =>
                    string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Kind, "allow", StringComparison.OrdinalIgnoreCase))?.OptionId
                    ?? request.Options.FirstOrDefault()?.OptionId;
                var denyOption = request.Options.FirstOrDefault(o =>
                    string.Equals(o.Kind, "reject_once", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Kind, "reject", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(o.Kind, "deny", StringComparison.OrdinalIgnoreCase))?.OptionId;
                var toolTitle = string.IsNullOrWhiteSpace(request.ToolCall.Title)
                    ? (request.ToolCall.Name ?? "Tool permission")
                    : request.ToolCall.Title!;
                var detail = request.ActionDetail ?? request.ToolCall.Command ?? toolTitle;
                _collab.ReportChildApproval(new CollabBubbledApproval(
                    approvalId,
                    _item.ParentItemId,
                    _item.Id,
                    AgentId,
                    _item.DisplayTitle,
                    toolTitle,
                    detail,
                    request.WarningMessage,
                    allow => SetUi(() => ResolvePermission(allow ? allowOption : denyOption))));
            }
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private void AddPendingApproval(AgentGuiPendingApproval approval)
    {
        lock (_pendingApprovals)
        {
            _pendingApprovals.Add(approval);
        }
        PermissionApprovalAdded?.Invoke(approval);
        NotifyPluginSessionStateChanged();
    }

    private void ClearPendingApproval(string approvalId)
    {
        var removed = false;
        lock (_pendingApprovals)
        {
            removed = _pendingApprovals.RemoveAll(a => string.Equals(a.ApprovalId, approvalId, StringComparison.Ordinal)) > 0;
        }
        if (removed)
        {
            PermissionApprovalCleared?.Invoke(approvalId);
            NotifyPluginSessionStateChanged();
        }
    }

    private async Task DismissPermissionCardAsync(PermissionCardItem card)
    {
        try
        {
            await Task.Delay(210);
        }
        catch
        {
            // Ignore delay failures.
        }
        if (_disposed) return;
        SetUi(() => RemovePermissionCard(card));
    }

    private void RemovePermissionCard(PermissionCardItem card)
    {
        if (Timeline.Remove(card))
        {
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasTimeline));
            OnPropertyChanged(nameof(ShowJumpToBottom));
        }
    }

    private Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?> HandleQuestionRequestAsync(AcpQuestionRequest request, CancellationToken ct) =>
        HandleFormElicitationRequestAsync(request, ct)
            .ContinueWith(
                t => t.Result.Action == AcpElicitationAction.Accept ? t.Result.Answers : null,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

    private Task<AcpFormElicitationResponse> HandleFormElicitationRequestAsync(AcpQuestionRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AcpFormElicitationResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        QuestionCardItem? card = null;
        CancellationTokenRegistration reg = default;
        reg = ct.Register(() =>
        {
            tcs.TrySetResult(new AcpFormElicitationResponse(AcpElicitationAction.Cancel));
            SetUi(() =>
            {
                if (card is { IsResolved: false }) card.CancelCommand.Execute(null);
            });
        });

        EnqueueBarrierAction(() =>
        {
            var prev = State;
            State = AgentGuiState.Waiting;
            card = new QuestionCardItem(request, response =>
            {
                reg.Dispose();
                if (State == AgentGuiState.Waiting) State = prev == AgentGuiState.Working ? AgentGuiState.Working : AgentGuiState.Ready;
                tcs.TrySetResult(response);
            });
            SealActiveTurnBeforeDecisionCard();
            Timeline.Add(card);
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasTimeline));
            ScrollToBottomRequested?.Invoke(this, true);
        });
        return tcs.Task;
    }

    private Task<AcpElicitationAction> HandleUrlElicitationRequestAsync(AcpUrlElicitationRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AcpElicitationAction>(TaskCreationOptions.RunContinuationsAsynchronously);
        UrlElicitationCardItem? card = null;
        CancellationTokenRegistration reg = default;
        reg = ct.Register(() =>
        {
            tcs.TrySetResult(AcpElicitationAction.Cancel);
            SetUi(() =>
            {
                if (card is not null)
                {
                    _urlElicitations.Remove(request.ElicitationId);
                    if (!card.IsResolved) card.CancelCommand.Execute(null);
                }
            });
        });

        EnqueueBarrierAction(() =>
        {
            var prev = State;
            State = AgentGuiState.Waiting;
            card = new UrlElicitationCardItem(
                request,
                action =>
                {
                    reg.Dispose();
                    _urlElicitations.Remove(request.ElicitationId);
                    if (State == AgentGuiState.Waiting) State = prev == AgentGuiState.Working ? AgentGuiState.Working : AgentGuiState.Ready;
                    tcs.TrySetResult(action);
                },
                url => _fileOpener?.OpenUrl(url));
            _urlElicitations[request.ElicitationId] = card;
            SealActiveTurnBeforeDecisionCard();
            Timeline.Add(card);
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(HasTimeline));
            ScrollToBottomRequested?.Invoke(this, true);
        });
        return tcs.Task;
    }

    private void PopulateAuthMethods(IReadOnlyList<AcpAuthMethod>? methods)
    {
        AuthMethods.Clear();
        if (methods is { Count: > 0 })
        {
            foreach (var m in methods)
            {
                AuthMethods.Add(new AuthMethodActionViewModel(m, RunAuthMethodAsync));
            }
        }
        OnPropertyChanged(nameof(HasAuthMethods));
    }

    private async Task RunAuthMethodAsync(AcpAuthMethod method)
    {
        if (string.Equals(method.Type, "terminal", StringComparison.OrdinalIgnoreCase))
        {
            ContinueInTerminal();
            return;
        }
        if (_session is null)
        {
            await ConnectAsync();
            return;
        }
        try
        {
            await _session.AuthenticateAsync(method.Id);
            await ConnectAsync();
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanLogout))]
    public async Task LogoutAsync()
    {
        if (_session is null || !CanLogout) return;
        try
        {
            await _session.LogoutAsync();
            SetUi(() =>
            {
                PopulateAuthMethods(_session.Initialized?.AuthMethods);
                IsAuthRequired = true;
                State = AgentGuiState.Disconnected;
                OnPropertyChanged(nameof(ShowEmptyState));
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanForkSession))]
    public Task ForkSessionAsync() => ForkIntoNewTabAsync(draftText: null);

    /// <summary>
    /// Quote reply: stages the selected text as a card above the composer (the same text is not staged twice) and
    /// focuses the composer for the follow-up. The quote goes out as a <c>&gt;</c> block ahead of the prompt.
    /// </summary>
    [RelayCommand]
    public void QuoteSelection(string? selection)
    {
        var text = selection?.Replace("\r\n", "\n").Trim('\r', '\n');
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!Quotes.Any(q => q.Text == text))
        {
            Quotes.Add(new ComposerQuoteViewModel(text, RemoveQuote));
            OnPropertyChanged(nameof(HasQuotes));
            NotifyComposerActionStateChanged();
        }
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RemoveQuote(ComposerQuoteViewModel quote)
    {
        if (!Quotes.Remove(quote)) return;
        OnPropertyChanged(nameof(HasQuotes));
        NotifyComposerActionStateChanged();
    }

    /// <summary>
    /// New session with the selection: forks this session (the new one continues from here and knows the task so far),
    /// nests it under this one in the sidebar, and leaves a draft in its composer: an @mention of this session, so it can
    /// read what this one is doing now, and the selected text as a quote.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanForkSession))]
    public Task SideQuestAsync(string? selection)
    {
        var quote = QuoteText.Format(selection);
        return quote.Length == 0 ? Task.CompletedTask : ForkIntoNewTabAsync(quote + "\n\n");
    }

    private async Task ForkIntoNewTabAsync(string? draftText)
    {
        if (_session is null || !CanForkSession) return;
        try
        {
            var session = _session;
            AcpSessionStartResult forked;
            try
            {
                forked = await session.ForkSessionAsync(WorkingDirectory);
            }
            catch (AcpRpcException ex) when (ex.Code == ResourceNotFoundCode
                && session.SessionId is { Length: > 0 } sourceId
                && ClaudeTranscriptElsewhere(sourceId) is { } overrides)
            {
                forked = await session.ForkSessionInSeparateProcessAsync(sourceId, WorkingDirectory, overrides);
            }
            if (string.IsNullOrWhiteSpace(forked.SessionId)) return;
            var opts = new AgentLaunchOptions
            {
                Surface = AgentSurface.Gui,
                Model = Composer.SelectedModelId,
                Effort = Composer.SelectedEffortId,
                Fast = Composer.ShowFastToggle ? Composer.FastMode : null,
                AccountId = _item.Launch?.AccountId,
                SessionId = forked.SessionId,
                DraftText = draftText,
                DraftSourceItemId = draftText is null ? null : _item.Id,
            };
            _opener.OpenAgent(_definition.Id, opts, _item.WorkspaceId, _item.WorkingDirectory, parentItemId: draftText is null ? null : _item.Id);
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
            });
        }
    }

    private const int ResourceNotFoundCode = -32002;

    /// <summary>
    /// When Claude's adapter cannot find <paramref name="sessionId"/> to fork, the environment that points a process at
    /// the configuration directory actually holding its transcript; null when no other directory holds it. A wrapper
    /// launcher (<c>profiles.claude.command = "rec"</c>) sets <c>CLAUDE_CONFIG_DIR</c> only for the CLI it spawns, while
    /// the adapter copies the transcript from its own <c>CLAUDE_CONFIG_DIR</c> (default <c>~/.claude</c>).
    /// </summary>
    private IReadOnlyDictionary<string, string?>? ClaudeTranscriptElsewhere(string sessionId)
    {
        if (!string.Equals(AgentId, "claude", StringComparison.OrdinalIgnoreCase)) return null;
        const string variable = "CLAUDE_CONFIG_DIR";
        try
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var found = ClaudeSessionLocator.FindOtherDirectory(
                home,
                _launchedEvidence?.AccountDirectory,
                WorkingDirectory,
                sessionId,
                _appPaths?.DataDirectory);
            if (found is null) return null;
            // Claude reads ~/.claude.json only while CLAUDE_CONFIG_DIR is unset, so ~/.claude is reached by unsetting it.
            var isDefault = string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(found)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(home, ".claude"))),
                OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            return new Dictionary<string, string?>(StringComparer.Ordinal) { [variable] = isDefault ? null : found };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Puts the draft a launch carries (see <see cref="AgentLaunchOptions.DraftText"/>) into the composer, once: first
    /// an @mention of the session it came from, then the text, with the caret at the end.
    /// </summary>
    private void SeedLaunchDraft()
    {
        if (_item.Launch is not { } launch || string.IsNullOrWhiteSpace(launch.DraftText)) return;
        var text = launch.DraftText;
        var sourceId = launch.DraftSourceItemId;
        launch.DraftText = null;
        launch.DraftSourceItemId = null;

        var lead = "";
        if (!string.IsNullOrEmpty(sourceId) && _projects.FindItem(sourceId) is { } source)
        {
            var label = MentionText.BuildLabel(SourceAgentName(source), source.Title, "session", source.Id, _draftMentions);
            if (!_draftMentions.Any(m => m.Kind == "session" && m.TargetId == source.Id))
            {
                _draftMentions.Add(new MentionToken("session", source.Id, label, source.AgentId));
                PublishMentionTokens();
            }
            lead = label + "\n\n";
        }
        InputText = lead + text;
        ComposerCaretIndex = InputText.Length;
        FocusComposerRequested?.Invoke(this, EventArgs.Empty);
    }

    private string SourceAgentName(ProjectItem source)
    {
        if (_collab is not null && !string.IsNullOrEmpty(source.AgentId))
        {
            foreach (var agent in _collab.ListAvailableAgents())
            {
                if (string.Equals(agent.AgentId, source.AgentId, StringComparison.OrdinalIgnoreCase)) return agent.Name;
            }
        }
        return string.IsNullOrEmpty(source.AgentId) ? source.Title : source.AgentId;
    }

    partial void OnIsSessionHistoryOpenChanged(bool value)
    {
        if (value)
        {
            _ = RefreshSessionHistoryAsync();
        }
    }

    partial void OnSessionHistoryNextCursorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasMoreSessionHistory));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsLoadingMoreSessionHistoryChanged(bool value)
    {
        OnPropertyChanged(nameof(CanLoadMoreSessionHistory));
        LoadMoreSessionHistoryCommand.NotifyCanExecuteChanged();
    }

    partial void OnSessionHistoryErrorChanged(string? value)
    {
        OnPropertyChanged(nameof(HasSessionHistoryError));
        OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
    }

    [RelayCommand]
    public async Task RefreshSessionHistoryAsync()
    {
        var session = _session;
        if (session is null || !CanListSessions || IsLoadingSessionHistory) return;
        var epoch = ++_sessionHistoryEpoch;
        SetUi(() =>
        {
            IsLoadingSessionHistory = true;
            IsLoadingMoreSessionHistory = false;
            SessionHistoryNextCursor = null;
            SessionHistoryError = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var result = await session.ListSessionsAsync(WorkingDirectory, cursor: null);
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true;
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch || !ReferenceEquals(_session, session)) return;
                RemoteSessions.Clear();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var info in result.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    RemoteSessions.Add(new AcpSessionListEntryViewModel(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        onLoad: LoadSessionByIdAsync,
                        onDelete: DeleteRemoteSessionAsync));
                }
                SessionHistoryNextCursor = string.IsNullOrWhiteSpace(result.NextCursor) ? null : result.NextCursor;
                OnPropertyChanged(nameof(HasRemoteSessions));
                OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                _sessionHistoryFailedOnLoadMore = false;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                IsLoadingSessionHistory = false;
            });
        }
    }

    [RelayCommand(CanExecute = nameof(CanLoadMoreSessionHistory))]
    public async Task LoadMoreSessionHistoryAsync()
    {
        var session = _session;
        var cursor = SessionHistoryNextCursor;
        if (session is null || !CanListSessions || IsLoadingSessionHistory || IsLoadingMoreSessionHistory || string.IsNullOrWhiteSpace(cursor))
        {
            return;
        }
        var epoch = _sessionHistoryEpoch;
        SetUi(() =>
        {
            IsLoadingMoreSessionHistory = true;
            SessionHistoryError = null;
            _sessionHistoryFailedOnLoadMore = false;
        });
        try
        {
            var result = await session.ListSessionsAsync(WorkingDirectory, cursor: cursor);
            var currentId = session.SessionId;
            var canDelete = session.Initialized?.AgentCapabilities.SessionCapabilities.SupportsDelete == true;
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch || !ReferenceEquals(_session, session)) return;
                var seen = new HashSet<string>(RemoteSessions.Select(s => s.SessionId), StringComparer.Ordinal);
                var added = 0;
                foreach (var info in result.Sessions)
                {
                    if (!seen.Add(info.SessionId)) continue;
                    added++;
                    RemoteSessions.Add(new AcpSessionListEntryViewModel(
                        info,
                        isCurrent: string.Equals(info.SessionId, currentId, StringComparison.Ordinal),
                        canDelete: canDelete,
                        onLoad: LoadSessionByIdAsync,
                        onDelete: DeleteRemoteSessionAsync));
                }
                var nextCursor = string.IsNullOrWhiteSpace(result.NextCursor) ? null : result.NextCursor;
                if (string.Equals(nextCursor, cursor, StringComparison.Ordinal) && added == 0)
                {
                    nextCursor = null;
                }
                SessionHistoryNextCursor = nextCursor;
                OnPropertyChanged(nameof(HasRemoteSessions));
                OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                _sessionHistoryFailedOnLoadMore = true;
                SessionHistoryError = ex.Message;
            });
        }
        finally
        {
            SetUi(() =>
            {
                if (epoch != _sessionHistoryEpoch) return;
                IsLoadingMoreSessionHistory = false;
            });
        }
    }

    [RelayCommand]
    public Task RetrySessionHistoryAsync() =>
        _sessionHistoryFailedOnLoadMore && HasMoreSessionHistory
            ? LoadMoreSessionHistoryAsync()
            : RefreshSessionHistoryAsync();

    public async Task LoadSessionByIdAsync(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        IsSessionHistoryOpen = false;
        if (IsTurnActive || _isTurnActive) await CancelTurnAsync();
        ResetStatsForNewSession();
        PersistAcpSessionId(sessionId);
        _item.AcpSessionId = sessionId;
        DisposeAndClearTimeline();
        ResetOrchestrationState();
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(HasTimeline));
        await ConnectAsync();
    }

    private async Task DeleteRemoteSessionAsync(string sessionId)
    {
        if (_session is null || string.IsNullOrWhiteSpace(sessionId)) return;
        try
        {
            await _session.DeleteSessionAsync(sessionId);
            SetUi(() =>
            {
                var found = RemoteSessions.FirstOrDefault(s => string.Equals(s.SessionId, sessionId, StringComparison.Ordinal));
                if (found is not null) RemoteSessions.Remove(found);
                OnPropertyChanged(nameof(HasRemoteSessions));
                OnPropertyChanged(nameof(ShowEmptyRemoteSessions));
            });
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
            });
        }
    }

    /// <summary>Resolves other existing local project directories in the same group when <c>MergeWorkspaces</c> is enabled.</summary>
    private IReadOnlyList<string>? ResolveAdditionalDirectories()
    {
        if (!ProjectLocation.IsOnThisComputer(_project) || _project.GroupId is not { } groupId)
        {
            return null;
        }
        var group = _projects.Groups.FirstOrDefault(g => g.Id == groupId);
        if (group is null || !group.MergeWorkspaces)
        {
            return null;
        }
        var comparer = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            seen.Add(Path.GetFullPath(WorkingDirectory));
        }
        var result = new List<string>();
        foreach (var member in _projects.Projects)
        {
            if (member.GroupId != groupId || !ProjectLocation.IsOnThisComputer(member)) continue;
            if (string.IsNullOrWhiteSpace(member.Path) || !Directory.Exists(member.Path)) continue;
            var full = Path.GetFullPath(member.Path);
            if (seen.Add(full))
            {
                result.Add(member.Path);
            }
        }
        return result.Count == 0 ? null : result;
    }

    private IReadOnlyList<string> BuildAllowedFileSystemRoots(IReadOnlyList<string>? additionalDirectories)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(WorkingDirectory)) roots.Add(WorkingDirectory);
        if (additionalDirectories is { Count: > 0 }) roots.AddRange(additionalDirectories);
        return roots;
    }

    private static string? FormatStopReasonNotice(string? stopReason) => stopReason switch
    {
        "max_tokens" => AppLangResources.Get(AppLangResourceKind.AgentGuiStopReasonMaxTokens),
        "max_turn_requests" => AppLangResources.Get(AppLangResourceKind.AgentGuiStopReasonMaxTurnRequests),
        "refusal" => AppLangResources.Get(AppLangResourceKind.AgentGuiStopReasonRefusal),
        _ => null,
    };

    /// <summary>The typed stop kind sent to remote mirrors; null when the reason is unknown or absent.</summary>
    private static string? ClassifyStopKind(string? stopReason, bool manualStop) => stopReason switch
    {
        "end_turn" => AcpStopKinds.EndTurn,
        "cancelled" => manualStop ? AcpStopKinds.ManualStop : AcpStopKinds.Cancelled,
        "max_tokens" => AcpStopKinds.MaxTokens,
        "max_turn_requests" => AcpStopKinds.MaxTurnRequests,
        "refusal" => AcpStopKinds.Refusal,
        _ => null,
    };

    private async Task ApplyModeAsync(string modeId)
    {
        if (_session is null) return;
        try { await _session.SetModeAsync(modeId); } catch { }
    }

    private async Task ApplyPermissionAsync(string unifiedMode)
    {
        if (_session is null || _definition.Acp?.PermissionStrategy != AcpPermissionStrategy.AgentMode) return;
        if (_definition.Acp.PermissionModes?.TryGetValue(unifiedMode, out var nativeMode) == true)
        {
            try { await _session.SetModeAsync(nativeMode); } catch { }
        }
    }

    private async Task ApplyModelAsync(string modelId) =>
        await SwitchModelAsync(modelId, configId: null);

    private async Task ApplyConfigSelectAsync(string configId, string value)
    {
        if (_session is null) return;
        if (string.Equals(configId, Composer.ModelConfigId, StringComparison.OrdinalIgnoreCase))
        {
            await SwitchModelAsync(value, configId);
            return;
        }
        try
        {
            await _session.SetConfigOptionAsync(configId, value);
            if (string.Equals(configId, Composer.EffortConfigId, StringComparison.OrdinalIgnoreCase))
            {
                _desiredEffortId = value;
                _item.Launch ??= new AgentLaunchOptions();
                _item.Launch.Effort = value;
            }
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
                OnPropertyChanged(nameof(ShowEmptyState));
            });
        }
    }

    private async Task SwitchModelAsync(string modelId, string? configId)
    {
        if (_session is null || string.IsNullOrWhiteSpace(modelId)) return;
        var session = _session;
        var previousModel = _confirmedModelId;
        try
        {
            if (configId is not null)
            {
                await session.SetConfigOptionAsync(configId, modelId);
            }
            else
            {
                await session.SetModelAsync(modelId);
            }
            _confirmedModelId = modelId;
            _desiredModelId = modelId;
            _item.Launch ??= new AgentLaunchOptions();
            _item.Launch.Model = modelId;
            SetUi(() =>
            {
                if (!string.IsNullOrEmpty(ErrorBanner))
                {
                    ErrorBanner = null;
                    OnPropertyChanged(nameof(HasErrorBanner));
                    OnPropertyChanged(nameof(ShowEmptyState));
                }
            });
        }
        catch (AcpRpcException) when (session.Dialect.ReconnectOnCustomModelSwitch && !IsTurnActive && !_reconnectingForModel)
        {
            // Adapters like codex-acp reject session/set_config_option for third-party model ids outside their
            // built-in catalog, but honor custom models via launch config (CODEX_CONFIG) on start/resume.
            _reconnectingForModel = true;
            _desiredModelId = modelId;
            _item.Launch ??= new AgentLaunchOptions();
            _item.Launch.Model = modelId;
            try
            {
                await ConnectAsync();
            }
            finally
            {
                _reconnectingForModel = false;
            }
        }
        catch (Exception ex)
        {
            SetUi(() =>
            {
                if (!string.Equals(Composer.SelectedModelId, previousModel, StringComparison.Ordinal))
                {
                    Composer.SyncModelSelectionSilently(previousModel);
                }
                ErrorBanner = ex.Message;
                OnPropertyChanged(nameof(HasErrorBanner));
                OnPropertyChanged(nameof(ShowEmptyState));
            });
        }
    }

    private async Task ApplyConfigBoolAsync(string configId, bool value)
    {
        if (_session is null) return;
        try
        {
            await _session.SetBooleanConfigOptionAsync(configId, value);
            if (string.Equals(configId, Composer.FastConfigId, StringComparison.OrdinalIgnoreCase))
            {
                _desiredFast = value;
                _item.Launch ??= new AgentLaunchOptions();
                _item.Launch.Fast = value;
            }
        }
        catch { }
    }

    private async Task ApplyInitialLaunchPreferencesAsync(IAcpSession session, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_desiredModelId)
            && !string.Equals(Composer.SelectedModelId, _desiredModelId, StringComparison.OrdinalIgnoreCase)
            && (Composer.ShowModelSelector || Composer.ModelConfigId is not null || session.Models is not null))
        {
            try
            {
                if (Composer.ModelConfigId is { } modelCfgId)
                {
                    await session.SetConfigOptionAsync(modelCfgId, _desiredModelId, ct).ConfigureAwait(false);
                }
                else
                {
                    await session.SetModelAsync(_desiredModelId, ct).ConfigureAwait(false);
                }
                SetUi(() =>
                {
                    Composer.SyncModelSelectionSilently(_desiredModelId);
                    _confirmedModelId = _desiredModelId;
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Keep the session's active model if the server rejects the pre-selected model.
            }
        }

        var sessionConfigOptions = session.ConfigOptions;
        if (!string.IsNullOrWhiteSpace(_desiredEffortId)
            && sessionConfigOptions.FirstOrDefault(AgentComposerCapabilities.IsEffortOption) is { } effortOption
            && !string.Equals(effortOption.CurrentValue, _desiredEffortId, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                await session.SetConfigOptionAsync(effortOption.Id, _desiredEffortId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }

        if (_desiredFast is { } wantFast
            && Composer.ShowFastToggle
            && Composer.FastConfigId is { } fastCfgId
            && Composer.FastMode != wantFast)
        {
            try
            {
                if (Composer.FastConfigIsBoolean)
                {
                    await session.SetBooleanConfigOptionAsync(fastCfgId, wantFast, ct).ConfigureAwait(false);
                }
                else
                {
                    await session.SetConfigOptionAsync(fastCfgId, wantFast ? "on" : "off", ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch { }
        }
    }

    private async Task DiscoverSupplementalModelsAsync(
        string executable,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken ct)
    {
        if (_modelDiscovery is null) return;
        try
        {
            var found = await _modelDiscovery.DiscoverAsync(
                _definition,
                executable,
                refresh: false,
                cancellationToken: ct,
                environmentOverrides: environment).ConfigureAwait(false);
            if (found.Count > 0 && !_disposed && !ct.IsCancellationRequested)
            {
                SetUi(() => Composer.MergeSupplementalModels(found));
            }
        }
        catch
        {
            // Supplemental third-party model discovery is best-effort.
        }
    }

    private static string? NormalizeLaunchOption(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void RefreshDiagnostics()
    {
        DiagnosticsText = _session?.GetStderrSnapshot() ?? "";
        OnPropertyChanged(nameof(HasDiagnostics));
    }

    public Task<bool> HasRunningChildAsync() => Task.FromResult(State == AgentGuiState.Working || HasRunningSubagents || HasRunningBackgroundShells);

    /// <summary>
    /// True once an ACP session was started and is still alive: connecting (attach/initialize in flight) or
    /// connected — the agent is running, working, or waiting on the user. Lifecycle code treats this like a
    /// running terminal session: an ephemeral sandbox must never reap the worktree out from under it.
    /// </summary>
    public bool HasLiveSession =>
        HasStarted && !_disposed && (State == AgentGuiState.Connecting || _session?.IsConnected == true);

    public async Task CloseAsync()
    {
        StopLiveTickTimer();
        FinalizeSessionStats();
        _activity?.ReportExit(_item.Id);
        _subagents?.ReportExit(_item.Id);
        await DisconnectInternalAsync();
        await DisposeToolSpillStoreAsync();
    }

    public Task RestartAsync()
    {
        RecordStatsRetry();
        return ConnectAsync();
    }

    private sealed record ConnectAttempt(long Generation, CancellationTokenSource Cancellation);

    private sealed record LaunchedSessionEvidence(
        long Generation,
        string? AccountDirectory,
        string? WorkingDirectory,
        string? AccountId,
        string? BackendRef,
        string? Home,
        bool AccountEnvironmentPresent);

    /// <summary>
    /// One coherent snapshot of the live connection's launch facts. A reconnect publishes a new generation, so a
    /// reader never mixes the previous connection's account with the new connection's session.
    /// </summary>
    private CollabLaunchEvidence? ReadLaunchedEvidence()
    {
        lock (_credentialLeaseGate)
        {
            if (_session?.IsConnected != true
                || _launchedEvidence is not { } evidence
                || evidence.Generation != Volatile.Read(ref _credentialSessionGeneration))
            {
                return null;
            }
            return new CollabLaunchEvidence(
                evidence.AccountDirectory,
                evidence.WorkingDirectory,
                evidence.AccountId,
                evidence.BackendRef,
                evidence.Home,
                evidence.AccountEnvironmentPresent);
        }
    }

    /// <summary>Whether this connect attempt still owns the tab's session generation and cancellation source.</summary>
    private bool IsCurrentConnectLocked(long generation, CancellationTokenSource cancellation) =>
        !_disposed
        && !cancellation.IsCancellationRequested
        && Volatile.Read(ref _credentialSessionGeneration) == generation
        && ReferenceEquals(_connectCts, cancellation);

    private bool IsCurrentConnect(long generation, CancellationTokenSource cancellation)
    {
        lock (_credentialLeaseGate)
        {
            return IsCurrentConnectLocked(generation, cancellation);
        }
    }

    private static void CancelIfAlive(CancellationTokenSource? cancellation)
    {
        if (cancellation is null) return;
        try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void AttachProcessExitCleanup(IAcpSession session, long sessionGeneration)
    {
        _ = session.ProcessExited.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                var (vm, generation) = ((AgentGuiTabViewModel, long))state!;
                vm.ReleaseActiveCredentialLeases(onlyGeneration: generation);
            },
            (this, sessionGeneration),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void ReleaseActiveCredentialLeases(long? onlyGeneration = null)
    {
        IDisposable? collabLease;
        IDisposable? botLease;
        IDisposable? pluginLease;
        lock (_credentialLeaseGate)
        {
            if (onlyGeneration is { } expected && Volatile.Read(ref _credentialSessionGeneration) != expected)
            {
                return;
            }
            collabLease = _activeCollabLease;
            botLease = _activeBotScheduleLease;
            pluginLease = _activePluginMcpLease;
            _activeCollabLease = null;
            _activeBotScheduleLease = null;
            _activePluginMcpLease = null;
        }
        collabLease?.Dispose();
        botLease?.Dispose();
        pluginLease?.Dispose();
    }

    private async Task<ConnectAttempt?> DisconnectAndReserveConnectAsync()
    {
        IDisposable? collabLease;
        IDisposable? botLease;
        IDisposable? pluginLease;
        IAcpSession? old;
        Action<AcpRuntimeEvent>? oldHandler;
        CancellationTokenSource? previousConnect;
        CancellationTokenSource? previousTurn;
        var cancellation = new CancellationTokenSource();
        long generation;

        lock (_credentialLeaseGate)
        {
            if (_disposed)
            {
                cancellation.Dispose();
                return null;
            }
            generation = Interlocked.Increment(ref _credentialSessionGeneration);
            previousConnect = _connectCts;
            _connectCts = cancellation;
            previousTurn = _turnCts;
            _turnCts = null;
            collabLease = _activeCollabLease;
            botLease = _activeBotScheduleLease;
            pluginLease = _activePluginMcpLease;
            _activeCollabLease = null;
            _activeBotScheduleLease = null;
            _activePluginMcpLease = null;
            old = _session;
            oldHandler = _sessionEventHandler;
            _session = null;
            _sessionEventHandler = null;
            _launchedEvidence = null;
        }

        collabLease?.Dispose();
        botLease?.Dispose();
        pluginLease?.Dispose();
        ClearPendingTextDeltas();
        ClearReplayBuffer();
        _activeTurn?.Complete();
        _activeTurn = null;
        _urgentPrompt = null;
        _cancellingTurn = null;
        _manualStopRequested = false;
        _isTurnActive = false;
        SetUi(() => IsCancelling = false);
        CancelIfAlive(previousConnect);
        CancelIfAlive(previousTurn);
        previousTurn?.Dispose();

        if (old is not null)
        {
            if (oldHandler is not null) old.EventReceived -= oldHandler;
            try { await old.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        lock (_credentialLeaseGate)
        {
            if (IsCurrentConnectLocked(generation, cancellation))
            {
                return new ConnectAttempt(generation, cancellation);
            }
            if (ReferenceEquals(_connectCts, cancellation))
            {
                _connectCts = null;
            }
            cancellation.Dispose();
            return null;
        }
    }

    private async Task DisconnectInternalAsync()
    {
        IDisposable? collabLease;
        IDisposable? botLease;
        IDisposable? pluginLease;
        IAcpSession? old;
        Action<AcpRuntimeEvent>? oldHandler;
        CancellationTokenSource? connectCts;
        CancellationTokenSource? turnCts;
        lock (_credentialLeaseGate)
        {
            Interlocked.Increment(ref _credentialSessionGeneration);
            collabLease = _activeCollabLease;
            botLease = _activeBotScheduleLease;
            pluginLease = _activePluginMcpLease;
            _activeCollabLease = null;
            _activeBotScheduleLease = null;
            _activePluginMcpLease = null;
            old = _session;
            oldHandler = _sessionEventHandler;
            _session = null;
            _sessionEventHandler = null;
            _launchedEvidence = null;
            connectCts = _connectCts;
            _connectCts = null;
            turnCts = _turnCts;
            _turnCts = null;
        }
        collabLease?.Dispose();
        botLease?.Dispose();
        pluginLease?.Dispose();
        _pluginAgents?.NotifySessionEnded(_item.Id, AgentId, "disconnected");
        ClearPendingTextDeltas();
        ClearReplayBuffer();
        _activeTurn?.Complete();
        _activeTurn = null;
        _urgentPrompt = null;
        _cancellingTurn = null;
        _manualStopRequested = false;
        _isTurnActive = false;
        SetUi(() => IsCancelling = false);
        CancelIfAlive(connectCts);
        CancelIfAlive(turnCts);
        turnCts?.Dispose();

        if (old is not null)
        {
            if (oldHandler is not null) old.EventReceived -= oldHandler;
            try { await old.DisposeAsync().ConfigureAwait(false); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        FinalizeSessionStats();
        _projects.Changed -= OnProjectsChanged;
        _budgetGuard?.Tripped -= OnBudgetTripped;
        if (_telemetry is not null)
        {
            _telemetry.Changed -= OnSessionTelemetryChanged;
            _telemetry.Remove(_item.Id);
        }
        _pluginAgents?.NotifySessionEnded(_item.Id, AgentId, "disposed");
        IDisposable? collabLease;
        IDisposable? botLease;
        IDisposable? pluginLease;
        IAcpSession? old;
        Action<AcpRuntimeEvent>? oldHandler;
        CancellationTokenSource? connectCts;
        CancellationTokenSource? turnCts;
        lock (_credentialLeaseGate)
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _credentialSessionGeneration);
            collabLease = _activeCollabLease;
            botLease = _activeBotScheduleLease;
            pluginLease = _activePluginMcpLease;
            _activeCollabLease = null;
            _activeBotScheduleLease = null;
            _activePluginMcpLease = null;
            old = _session;
            oldHandler = _sessionEventHandler;
            _session = null;
            _sessionEventHandler = null;
            _launchedEvidence = null;
            connectCts = _connectCts;
            _connectCts = null;
            turnCts = _turnCts;
            _turnCts = null;
        }
        collabLease?.Dispose();
        botLease?.Dispose();
        pluginLease?.Dispose();
        _collabSub?.Dispose();
        _collabSub = null;
        if (ActiveTabModels.TryGetValue(_item.Id, out var existingRef)
            && existingRef.TryGetTarget(out var existingTarget)
            && ReferenceEquals(existingTarget, this))
        {
            ActiveTabModels.TryRemove(_item.Id, out _);
        }
        if (_collab is not null)
        {
            var owned = TakeAllOwnedCollabDeliveries();
            _collab.UnregisterGuiSession(this, owned.Count > 0 ? owned : null);
        }
        WeakReferenceMessenger.Default.UnregisterAll(this);
        ScriptPreview.PropertyChanged -= OnScriptPreviewPropertyChanged;
        PlanPreview.PropertyChanged -= OnPlanPreviewPropertyChanged;
        StopLiveTickTimer();
        ClearPendingTextDeltas();
        ClearReplayBuffer();
        _activeTurn?.Complete();
        _activeTurn = null;
        CancelIfAlive(connectCts);
        CancelIfAlive(turnCts);
        turnCts?.Dispose();
        if (old is not null)
        {
            if (oldHandler is not null) old.EventReceived -= oldHandler;
            _ = old.DisposeAsync().AsTask();
        }
        // Release collections & transient buffers promptly when a tab closes.
        lock (_fileImpactGate)
        {
            _localFileImpactsByToolId.Clear();
            _localImpactSnapshotsByKey.Clear();
            _retainedImpactTextChars = 0;
            _impactedDiffByKey.Clear();
        }
        UiContext.Run(() =>
        {
            DisposeAndClearTimeline(backgroundSpillCleanup: false);
            QueuedPrompts.Clear();
            Attachments.Clear();
            FilteredCommands.Clear();
            FilteredFiles.Clear();
            ResetOrchestrationState();
            DiagnosticsText = "";
        });
        _promptHistory.Clear();
    }

    private void DisposeAndClearTimeline(bool backgroundSpillCleanup = true)
    {
        foreach (var item in Timeline)
        {
            if (item is AssistantTurnItem turn) turn.Dispose();
        }
        Timeline.Clear();
        DisposeToolSpillStore(background: backgroundSpillCleanup);
    }

    private static void SetUi(Action action) => UiContext.Run(action);

    private static string FormatTokens(long n) => n switch
    {
        >= 1_000_000 => $"{n / 1_000_000.0:0.#}M",
        >= 1_000 => $"{n / 1_000.0:0.#}k",
        _ => n.ToString(),
    };
}
