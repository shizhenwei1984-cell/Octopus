using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Sessions;
using Octopus.App.Collab.Tools;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Remote.Protocol;
using Octopus.Storage;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Collab;

/// <summary>Category of collaboration change raised to item-scoped UI observers.</summary>
public enum CollabChangeKind
{
    Topology,
    Activity,
    Title,
}

/// <summary>
/// Central runtime orchestrating cross-agent task delegation, @-mention routing, cross-session negotiation threads,
/// ACP GUI + native Terminal PTY bridging, git worktree isolation, and child permission bubbling.
/// </summary>
public interface ICollabCoordinator
{
    event Action<string?>? Changed;

    CollabMcpServer Server { get; }
    bool IsEnabled { get; }

    /// <summary>Builds the built-in <c>octopus-collab</c> MCP server config for an ACP GUI session, or null when disabled/stopped.</summary>
    AcpMcpServerConfig? BuildAcpMcpServer(string itemId);

    /// <summary>Builds a process-scoped <c>octopus-collab</c> MCP server config and credential lease for one ACP session.</summary>
    internal (AcpMcpServerConfig Config, IDisposable? Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null) =>
        BuildAcpMcpServer(itemId) is { } config ? (config, null) : null;

    void RegisterGuiSession(ICollabSessionBridge bridge);
    void UnregisterGuiSession(string itemId);

    /// <summary>
    /// Unregisters a specific GUI bridge instance without disturbing a replacement bridge for the same item,
    /// settling only the deliveries owned by that bridge when provided.
    /// </summary>
    void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null) =>
        UnregisterGuiSession(bridge.ItemId);

    /// <summary>Called when an ACP GUI session finishes a turn; triggers implicit reply fallback and caller wakeup if applicable.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText);

    /// <summary>
    /// Called when a session finishes a turn with explicit correlation. When <paramref name="turn"/> is non-null with
    /// no identity, the turn was a manual/unrelated turn and does not consume pending collaboration expectations.
    /// </summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompleted(itemId, finalAssistantText);

    /// <summary>Correlated completion that also carries the reporting surface's typed result, when it has one.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult) =>
        NotifyTurnCompleted(itemId, finalAssistantText, turn);

    /// <summary>Correlated completion with the surface's typed exit reason for an ordinary (unstructured) turn.</summary>
    void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason) =>
        NotifyTurnCompleted(itemId, finalAssistantText, turn, structuredResult);

    /// <summary>Marks a turn's pending expectation as deferred while child delegations spawned by that turn are still running.</summary>
    void NotifyTurnDeferred(string itemId, CollabTurnRef turn) { }

    /// <summary>
    /// Records typed progress from a remote turn that is not final (continue/needs_input) without settling it. #86 owns
    /// this conservative consumer state; the canonical public reply contract remains #88.
    /// </summary>
    void NotifyTurnProgress(string itemId, CollabTurnRef turn, AcpStructuredResultMessage result) { }

    /// <summary>
    /// Called when a session's turn ends without an answer: stopped by the user (<paramref name="failed"/> false) or broken
    /// by an error (true). Settles any task waiting on that session and tells its delegator. With
    /// <paramref name="cancelDelegationsSince"/>, also cancels the tasks this session delegated since that moment.
    /// </summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null);

    /// <summary>Correlated variant of <see cref="NotifyTurnAborted(string, string, bool, DateTimeOffset?)"/>.</summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAborted(itemId, reason, failed, cancelDelegationsSince);

    /// <summary>
    /// Correlated variant that also carries the surface's typed terminal reason (<see cref="CollabExitReasons"/>).
    /// A null reason means the surface could not classify the stop; callers stay conservative.
    /// </summary>
    void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, string? exitReason, DateTimeOffset? cancelDelegationsSince = null, AcpStructuredResultMessage? structuredResult = null, bool clearStructured = false) =>
        NotifyTurnAborted(itemId, reason, failed, turn, cancelDelegationsSince);

    /// <summary>
    /// Called when an entire session disconnects, fails to connect, or exits unexpectedly.
    /// Optional <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/> restrict settlement to specific deliveries or terminal links.
    /// <paramref name="exitReason"/> is the surface's typed terminal reason (<see cref="CollabExitReasons"/>), when it knows one.
    /// </summary>
    void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        bool clearStructured = false) =>
        NotifyTurnAborted(itemId, reason, failed);

    /// <summary>Atomically checks freshness and marks a pending collaboration delivery accepted by <paramref name="itemId"/>.</summary>
    bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request) =>
        request.ShouldCommit?.Invoke() ?? true;

    /// <summary>Claims a previously accepted collaboration delivery right before dispatching its turn on <paramref name="itemId"/>.</summary>
    bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null) =>
        shouldDispatch?.Invoke() ?? true;

    /// <summary>Releases tracking for a one-way or abandoned collaboration delivery on <paramref name="itemId"/>.</summary>
    void ReleaseCollabDelivery(string itemId, string? deliveryId) { }

    /// <summary>Returns true when the initial delegated prompt for <paramref name="itemId"/> has already been cancelled or settled.</summary>
    bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when <paramref name="turn"/> on <paramref name="itemId"/> still has unfinished child delegations.</summary>
    bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn) => false;

    /// <summary>Returns true when a change affecting <paramref name="changedItemId"/> is relevant to <paramref name="observerItemId"/>.</summary>
    bool IsRelevantChange(string observerItemId, string? changedItemId) =>
        string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal);

    /// <summary>Subscribes to collaboration changes relevant to <paramref name="observerItemId"/>.</summary>
    IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        Action<string?> forward = changedId =>
        {
            if (IsRelevantChange(observerItemId, changedId))
            {
                handler(changedId, CollabChangeKind.Topology);
            }
        };
        Changed += forward;
        return new ActionDisposable(() => Changed -= forward);
    }

    /// <summary>Cancels a delegated task, stops its delegate, and cascades to the tasks that delegate spawned in turn.</summary>
    Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default);

    /// <summary>Reports a live permission approval request from a spawned child agent so its parent can approve in-place.</summary>
    void ReportChildApproval(CollabBubbledApproval approval);

    /// <summary>Clears any pending bubbled approval for <paramref name="childItemId"/> (resolved or cancelled).</summary>
    void ClearChildApproval(string childItemId, string? approvalId = null);

    IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId);

    /// <summary>Lists peer sessions visible from <paramref name="callerItemId"/> (current project or merged group).</summary>
    IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group");

    /// <summary>Lists installed agents eligible for delegation (with search aliases such as <c>agy</c> / <c>反重力</c>).</summary>
    IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents();

    /// <summary>Paired computers whose agents may be mentioned (their switch is on), with their agents.</summary>
    IReadOnlyList<CollabDeviceInfo> ListDevices() => [];

    /// <summary>Lists direct child <see cref="ProjectItem"/>s spawned by <paramref name="parentItemId"/>, in any project (a delegate on another computer too).</summary>
    IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId);

    /// <summary>
    /// The paired host's name when <paramref name="itemId"/> lives in a project of another computer; null for a session
    /// here. Reads the projects: call it on the UI thread.
    /// </summary>
    string? HostNameOf(string itemId);

    /// <summary>Lists active collaboration threads involving <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId);

    /// <summary>Lists active tasks delegated by or targeting <paramref name="itemId"/>.</summary>
    IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId);

    CollabThreadRecord? FindThread(string threadId);

    /// <summary>Delivers a user-initiated direct message to another session (bypassing the current model).</summary>
    Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default);

    /// <summary>
    /// Delivers one user message to several sessions at once (bypassing the current model): one shared thread, each
    /// target told who else was addressed. One target behaves like <see cref="SendUserDirectMessageAsync"/>.
    /// </summary>
    Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default);

    /// <summary>User interjection inside a negotiation thread: records the message and broadcasts to participants.</summary>
    Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default);

    /// <summary>Formats structured mention metadata appended to a user prompt when sessions/agents are @-mentioned.</summary>
    string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions);

    /// <summary>Resolves well-known aliases (e.g. <c>反重力</c> -> <c>agy</c>, <c>cc</c> -> <c>claude</c>).</summary>
    string? ResolveAgentAlias(string input);

    private sealed class ActionDisposable(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }
}

public sealed class CollabCoordinator : ICollabCoordinator, ICollabToolHandler, ICollabOperations, IDisposable
{
    private static readonly Dictionary<string, string[]> ExtraAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude"] = ["claude", "cc", "claude-code", "claudecode", "克劳德"],
        ["codex"] = ["codex", "codex-cli", "openai"],
        ["agy"] = ["agy", "antigravity", "antigravity-cli", "反重力", "反重力cli"],
        ["gemini"] = ["gemini", "gemini-cli"],
        ["cursor"] = ["cursor", "cursor-agent"],
        ["opencode"] = ["opencode"],
        ["copilot"] = ["copilot", "github-copilot"],
        ["qwen"] = ["qwen", "qwen-code", "通义"],
        ["kimi"] = ["kimi", "kimi-code"],
    };

    internal enum ReplyDeliveryOutcome
    {
        Delivered,
        DeliveredViaAwait,
        /// <summary>Recorded here; the origin follows this turn through its mirror and there is no local recipient to wake.</summary>
        AwaitingMirror,
        Failed,
        /// <summary>A dispatch marker was saved, but the delivery outcome could not be durably confirmed.</summary>
        Ambiguous,
        Skipped,
        /// <summary>A batch owns this wake; the report is recorded and no per-report prompt was sent.</summary>
        BatchedPendingSeal,
        /// <summary>The batch settled, and its one aggregate is queued for a busy terminal owner until it is idle.</summary>
        QueuedForIdle,
    }

    private sealed class KeyedAsyncGate
    {
        private readonly object _sync = new();
        private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

        public async Task<IDisposable> AcquireAsync(string key, CancellationToken ct)
        {
            Entry entry;
            lock (_sync)
            {
                if (!_entries.TryGetValue(key, out var found))
                {
                    entry = new Entry();
                    _entries[key] = entry;
                }
                else
                {
                    entry = found;
                }
                entry.References++;
            }

            try
            {
                await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            }
            catch
            {
                ReleaseReference(key, entry);
                throw;
            }

            return new Lease(() =>
            {
                entry.Semaphore.Release();
                ReleaseReference(key, entry);
            });
        }

        private void ReleaseReference(string key, Entry entry)
        {
            lock (_sync)
            {
                if (--entry.References == 0 && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }
            }
        }

        private sealed class Entry
        {
            public readonly SemaphoreSlim Semaphore = new(1, 1);
            public int References;
        }

        private sealed class Lease(Action dispose) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
            }
        }
    }

    private readonly IProjectService _projects;
    // Thread-safe reads of the projects; _projects itself is only used to change them (on the UI thread) and for events.
    private readonly CollabProjectIndex _index;
    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly ISettingsStore _settings;
    private readonly CollabMcpServer _server;
    private readonly CollabCliMcpInjector? _cliInjector;
    private readonly IItemActivityService? _activity;
    private readonly TerminalSessionRegistry? _terminalSessions;
    private readonly Func<ITabContentRegistry?>? _tabRegistryFactory;
    private readonly Func<IWorkspaceManager?>? _workspaceManagerFactory;
    private readonly Func<IWorkspaceCleanupService?>? _workspaceCleanupFactory;

    // Every session the bus talks to (GUI tabs, terminals, conversations on other computers), reached through providers.
    private readonly CollabSessions _sessions = new();
    private readonly RemoteSessionProvider _remoteProvider;
    private readonly TerminalSessionProvider _terminalProvider;
    // Tasks, threads, open cards, owed answers, blocked await_events and read marks; persisted (collab/state.json).
    private readonly CollabLedger _ledger;
    // Per-bridge delivery ownership & lifetime tracker (leaf lock; never holds _ledger.Gate).
    private readonly CollabDeliveryTracker _deliveryTracker = new();
    private readonly KeyedAsyncGate _batchOperationGates = new();
    // The MCP tools agents see; each maps its JSON arguments to one of the ICollabOperations below.
    private readonly CollabToolRegistry _tools;
    // Rules product decisions may change (wake-ups, cascades, budgets, limits); defaults follow the user's settings.
    private readonly ICollabPolicy _policy;
    private readonly Func<ICollabRemoteHosts?>? _remoteHostsFactory;
    private readonly Octopus.Core.Usage.IUsageBudgetGuard? _budgetGuard;
    private readonly IAgentAccountService? _accounts;
    private readonly Octopus.Agents.Providers.IAgentBackendResolver? _backends;
    private readonly Octopus.Sandbox.ISandboxManager? _sandboxes;
    private readonly Octopus.Acp.Process.AcpLaunchResolver? _acpLaunchResolver;
    private readonly Octopus.Platform.ITerminalEnvironment? _terminalEnvironment;
    // Item-scoped observers for targeted UI ribbon invalidation (PERF-01).
    private readonly object _observerGate = new();
    private readonly Dictionary<string, List<Action<string?, CollabChangeKind>>> _itemObservers = new(StringComparer.Ordinal);
    private const int MaxStructuredReferences = 64;
    private const int MaxStructuredReferenceChars = 512;
    private bool _disposed;

    public CollabCoordinator(
        IProjectService projects,
        IAgentCatalog catalog,
        IAgentScanner scanner,
        ISettingsStore settings,
        CollabMcpServer server,
        CollabCliMcpInjector? cliInjector = null,
        IItemActivityService? activity = null,
        ISignalHub? signals = null,
        TerminalSessionRegistry? terminalSessions = null,
        Func<ITabContentRegistry?>? tabRegistryFactory = null,
        Func<IWorkspaceManager?>? workspaceManagerFactory = null,
        CollabStateStore? store = null,
        Func<ICollabRemoteHosts?>? remoteHostsFactory = null,
        IEnumerable<ICollabTool>? tools = null,
        ICollabPolicy? policy = null,
        Octopus.Core.Usage.IUsageBudgetGuard? budgetGuard = null,
        IAgentAccountService? accounts = null,
        Octopus.Agents.Providers.IAgentBackendResolver? backends = null,
        Octopus.Sandbox.ISandboxManager? sandboxes = null,
        Octopus.Acp.Process.AcpLaunchResolver? acpLaunchResolver = null,
        Octopus.Platform.ITerminalEnvironment? terminalEnvironment = null,
        Func<IWorkspaceCleanupService?>? workspaceCleanupFactory = null)
    {
        _projects = projects;
        // Subscribed before this coordinator's own handler, so that handler already sees the new snapshot.
        _index = new CollabProjectIndex(projects);
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _server = server;
        _cliInjector = cliInjector;
        _activity = activity;
        _terminalSessions = terminalSessions;
        _tabRegistryFactory = tabRegistryFactory;
        _workspaceManagerFactory = workspaceManagerFactory;
        _remoteHostsFactory = remoteHostsFactory;
        _budgetGuard = budgetGuard;
        _accounts = accounts;
        _backends = backends;
        _sandboxes = sandboxes;
        _acpLaunchResolver = acpLaunchResolver;
        _terminalEnvironment = terminalEnvironment;
        _workspaceCleanupFactory = workspaceCleanupFactory;
        _tools = new CollabToolRegistry(tools ?? CollabToolRegistry.BuiltIn);
        _policy = policy ?? new DefaultCollabPolicy(settings);
        _ledger = new CollabLedger(store);
        // Subscribe before Restore: restart cancellation settles restored tasks while the ledger is being loaded.
        _ledger.TaskSettled += OnTaskSettled;
        _ledger.Restore();

        // First match wins: another computer's project, then a GUI tab here, then a terminal here.
        _remoteProvider = new RemoteSessionProvider(_sessions, () => RemoteHosts, this, id => RaiseChanged(id));
        _sessions.AddProvider(_remoteProvider);
        _sessions.AddProvider(new LocalGuiSessionProvider(_sessions, tabRegistryFactory));
        _terminalProvider = new TerminalSessionProvider(
            _sessions,
            _index,
            terminalSessions,
            tabRegistryFactory,
            settings,
            catalog,
            signals,
            activity,
            NotifyTurnCompleted,
            (itemId, reason, failed, deliveryIds, ownerLinkIds, exitReason) => NotifySessionAborted(itemId, reason, failed, deliveryIds, ownerLinkIds, exitReason),
            NotifyTerminalSessionClosed,
            NotifyTerminalSessionRetired,
            NotifyTerminalLinkStopped,
            NotifyTerminalDeliveryAccepted,
            ReleaseCollabDelivery);
        _sessions.AddProvider(_terminalProvider);

        _server.AttachHandler(this);
        _projects.Changed += OnProjectsChanged;
        _activity?.Changed += OnActivityChanged;
        _budgetGuard?.Tripped += OnBudgetTripped;
    }

    private void OnBudgetTripped(object? sender, Octopus.Core.Usage.UsageBudgetStatus status)
    {
        if (status.Action is not (Octopus.Core.Usage.UsageBudgetActions.PauseAllAgents or Octopus.Core.Usage.UsageBudgetActions.PauseBackgroundOnly))
            return;

        List<string> activeTaskIds;
        lock (_ledger.Gate)
        {
            activeTaskIds = _ledger.Tasks.Values
                .Where(t => !t.IsFinished)
                .Select(t => t.TaskId)
                .ToList();
        }
        foreach (var taskId in activeTaskIds)
        {
            _ = CancelTaskAsync(taskId, $"Usage budget limit reached: {status.SummaryReason}", CancellationToken.None);
        }
    }

    public event Action<string?>? Changed;

    public CollabMcpServer Server => _server;

    /// <summary>Number of await_events calls currently blocked (diagnostics and tests).</summary>
    internal int PendingAwaitCount
    {
        get
        {
            lock (_ledger.Gate) return _ledger.Waiters.Count;
        }
    }

    /// <summary>Number of tracked active deliveries in <see cref="CollabDeliveryTracker"/> (diagnostics and tests).</summary>
    internal int TrackedDeliveryCount => _deliveryTracker.TrackedDeliveryCount;

    /// <summary>Number of queued wakeups still waiting for their recipient to finish a turn (diagnostics and tests).</summary>
    internal int ActiveWakeupCount
    {
        get
        {
            lock (_ledger.Gate)
            {
                var count = 0;
                foreach (var list in _ledger.ActiveWakeups.Values) count += list.Count;
                return count;
            }
        }
    }

    public bool IsEnabled => _settings.Current.Agents.Collab.Enabled && _server.IsRunning;

    /// <summary>The most recent end-of-delegation worktree audit, for diagnostics and tests.</summary>
    internal Task? LastWorktreeAudit { get; private set; }

    /// <summary>
    /// Runs the worktree lifecycle audit after a delegated task settles. Dirty, ahead, untracked or uncertain work is
    /// retained by the cleanup service; clean work follows the user's existing cleanup settings. Never merges or removes.
    /// </summary>
    private void OnTaskSettled(CollabTaskRecord task)
    {
        if (string.IsNullOrWhiteSpace(task.WorktreePath)) return;
        if (_workspaceCleanupFactory?.Invoke() is not { } cleanup) return;
        var project = _index.FindProjectOf(task.TargetItemId) ?? _index.FindProjectOf(task.CallerItemId);
        if (project is null) return;

        var path = task.WorktreePath;
        var branch = task.WorktreeBranch;
        LastWorktreeAudit = Task.Run(async () =>
        {
            try
            {
                await cleanup.AuditDelegatedWorktreeAsync(project, path, branch, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The audit is advisory; a git or UI failure must never fail the settled delegation.
            }
        });
    }

    public AcpMcpServerConfig? BuildAcpMcpServer(string itemId)
    {
        if (!IsEnabled) return null;
        return _server.BuildAcpServerConfig(itemId, ItemLaunchService.ResolveForwarderPath());
    }

    (AcpMcpServerConfig Config, IDisposable? Lease)? ICollabCoordinator.TryBuildAcpMcpServerLease(string itemId, string? leaseId) =>
        TryBuildAcpMcpServerLease(itemId, leaseId);

    internal (AcpMcpServerConfig Config, IDisposable Lease)? TryBuildAcpMcpServerLease(string itemId, string? leaseId = null)
    {
        if (!IsEnabled) return null;
        return _server.TryBuildAcpServerConfigLease(itemId, ItemLaunchService.ResolveForwarderPath(), leaseId);
    }

    public void RegisterGuiSession(ICollabSessionBridge bridge)
    {
        _deliveryTracker.MarkRegistered(bridge);
        _sessions.Register(bridge);
        RaiseChanged(bridge.ItemId);
    }

    public void UnregisterGuiSession(string itemId)
    {
        var current = _sessions.Find(itemId);
        if (!_sessions.Unregister(itemId)) return;
        var trackedDeliveries = _deliveryTracker.UnregisterExistingBridge(current);
        ClearChildApproval(itemId);
        // The session is gone, so whatever it was asked to answer will never be answered. No wake-up: this also runs
        // while the app shuts down, and the delegator learns the outcome from await_events or the persisted ledger.
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: trackedDeliveries.Count > 0 ? trackedDeliveries : null);
        RaiseChanged(itemId);
    }

    public void UnregisterGuiSession(ICollabSessionBridge bridge, IReadOnlySet<string>? ownedDeliveryIds = null)
    {
        var itemId = bridge.ItemId;
        var removedCurrent = _sessions.Unregister(bridge);
        var trackedDeliveries = _deliveryTracker.UnregisterBridge(bridge);

        HashSet<string>? scopedDeliveries = null;
        if (ownedDeliveryIds is { Count: > 0 } || trackedDeliveries.Count > 0)
        {
            scopedDeliveries = new HashSet<string>(StringComparer.Ordinal);
            if (ownedDeliveryIds is not null) scopedDeliveries.UnionWith(ownedDeliveryIds);
            scopedDeliveries.UnionWith(trackedDeliveries);
        }

        if (!removedCurrent)
        {
            // Another bridge already replaced this one for itemId; only settle deliveries owned by this retiring instance.
            if (scopedDeliveries is { Count: > 0 })
            {
                AbortTasksForTarget(
                    itemId,
                    "The delegate session was closed before it answered.",
                    failed: false,
                    allOpenTasks: false,
                    wakeCaller: false,
                    onlyDeliveryIds: scopedDeliveries);
            }
            return;
        }

        ClearChildApproval(itemId);
        AbortTasksForTarget(
            itemId,
            "The delegate session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: false,
            onlyDeliveryIds: scopedDeliveries);
        RaiseChanged(itemId);
    }

    public void ReportChildApproval(CollabBubbledApproval approval)
    {
        lock (_ledger.Gate)
        {
            _ledger.SetApproval(approval);
            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.TargetItemId == approval.ChildItemId && task.Status == CollabTaskStatus.Running)
                {
                    _ledger.SetTaskStatus(task, CollabTaskStatus.WaitingApproval, $"Waiting approval: {approval.ToolTitle}");
                }
            }
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, approval.ParentItemId, approval.ChildItemId);
    }

    public void ClearChildApproval(string childItemId, string? approvalId = null)
    {
        HashSet<string>? affectedParents = null;
        lock (_ledger.Gate)
        {
            var (cleared, hasRemaining) = _ledger.ClearApprovals(childItemId, approvalId);
            if (cleared.Count > 0)
            {
                affectedParents = new HashSet<string>(StringComparer.Ordinal);
                foreach (var existing in cleared)
                {
                    affectedParents.Add(existing.ParentItemId);
                }
            }
            // The task waits as long as any card of that child is still open.
            if (cleared.Count > 0 && !hasRemaining)
            {
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (task.TargetItemId == childItemId && task.Status == CollabTaskStatus.WaitingApproval)
                    {
                        _ledger.SetTaskStatus(task, CollabTaskStatus.Running);
                    }
                }
            }
        }
        if (affectedParents is not null)
        {
            affectedParents.Add(childItemId);
            RaiseChangedForItems(CollabChangeKind.Topology, affectedParents);
        }
    }

    public IReadOnlyList<CollabBubbledApproval> GetBubbledApprovalsForParent(string parentItemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Approvals.Values
                .Where(a => a.ParentItemId == parentItemId && !a.IsResolved)
                .ToList();
        }
    }

    public IReadOnlyList<ProjectItem> GetSpawnedChildren(string parentItemId)
    {
        if (_index.FindProjectOf(parentItemId) is not { } home) return [];
        // Children in the parent's own project first (sidebar order), then delegates on other computers.
        return _index.ItemsOf(home)
            .Concat(_index.Projects.Where(p => !ReferenceEquals(p, home)).SelectMany(_index.ItemsOf))
            .Where(i => string.Equals(i.ParentItemId, parentItemId, StringComparison.Ordinal))
            .ToList();
    }

    public string? HostNameOf(string itemId) =>
        _index.FindProjectOf(itemId) is { RemoteHost: { Length: > 0 } hostId } project && ProjectLocation.IsOnRemoteHost(project)
            ? _remoteHostsFactory?.Invoke()?.HostName(hostId) ?? hostId
            : null;

    /// <summary>This computer's name as paired devices see it (Settings → Remote), for "delegated from" labels.</summary>
    private string LocalDeviceName =>
        _settings.Current.Remote.DeviceName is { } named && !string.IsNullOrWhiteSpace(named) ? named.Trim() : Environment.MachineName;

    public IReadOnlyList<CollabThreadRecord> GetThreadsForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.GetThreadsForParticipant(itemId);
        }
    }

    public IReadOnlyList<CollabTaskRecord> GetTasksForItem(string itemId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Tasks.Values
                .Where(t => t.CallerItemId == itemId || t.TargetItemId == itemId)
                .OrderByDescending(t => t.CreatedAt)
                .ToList();
        }
    }

    public CollabThreadRecord? FindThread(string threadId)
    {
        lock (_ledger.Gate)
        {
            return _ledger.Threads.GetValueOrDefault(threadId);
        }
    }

    public bool IsRelevantChange(string observerItemId, string? changedItemId)
    {
        if (string.IsNullOrEmpty(changedItemId) || string.Equals(observerItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var observer = _index.FindItem(observerItemId);
        if (observer is not null && string.Equals(observer.ParentItemId, changedItemId, StringComparison.Ordinal))
        {
            return true;
        }
        var changed = _index.FindItem(changedItemId);
        if (changed is not null && string.Equals(changed.ParentItemId, observerItemId, StringComparison.Ordinal))
        {
            return true;
        }
        lock (_ledger.Gate)
        {
            return _ledger.HasSharedThread(observerItemId, changedItemId)
                || _ledger.HasApproval(observerItemId, changedItemId);
        }
    }

    public IDisposable SubscribeItemChanges(string observerItemId, Action<string?, CollabChangeKind> handler)
    {
        if (string.IsNullOrEmpty(observerItemId))
        {
            return new ObserverSubscription(() => { });
        }
        lock (_observerGate)
        {
            if (!_itemObservers.TryGetValue(observerItemId, out var list))
            {
                list = [];
                _itemObservers[observerItemId] = list;
            }
            list.Add(handler);
        }
        return new ObserverSubscription(() =>
        {
            lock (_observerGate)
            {
                if (_itemObservers.TryGetValue(observerItemId, out var list))
                {
                    list.Remove(handler);
                    if (list.Count == 0) _itemObservers.Remove(observerItemId);
                }
            }
        });
    }

    private sealed class ObserverSubscription(Action dispose) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) dispose();
        }
    }

    /* ==================== Delivery Acceptance & Claiming ==================== */

    public bool TryAcceptCollabDelivery(string itemId, CollabDeliveryRequest request)
    {
        // Evaluate external freshness predicate OUTSIDE _ledger.Gate (No callbacks under lock).
        if (request.ShouldCommit is not null && !request.ShouldCommit())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }

        // Snapshot caller terminal state OUTSIDE _ledger.Gate so stale check never calls external registries under lock.
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool accepted;
        lock (_ledger.Gate)
        {
            if (_ledger.FindPendingForDelivery(itemId, request.ThreadId, request.TaskId, request.DeliveryId) is { } pending)
            {
                accepted = AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: false);
            }
            else if (!string.IsNullOrWhiteSpace(request.DeliveryId) && _ledger.HasActiveWakeupByDeliveryId(itemId, request.DeliveryId))
            {
                accepted = true;
            }
            else if (!request.ExpectReply)
            {
                accepted = true;
            }
            else
            {
                accepted = false;
            }
        }

        if (!accepted && !string.IsNullOrWhiteSpace(request.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, request.DeliveryId);
        }
        return accepted;
    }

    public bool TryClaimCollabDelivery(string itemId, CollabTurnRef turn, Func<bool>? shouldDispatch = null)
    {
        // Evaluate external dispatch predicate OUTSIDE _ledger.Gate.
        if (shouldDispatch is not null && !shouldDispatch())
        {
            return false;
        }

        var currentBridge = _sessions.Find(itemId);
        string? callerItemId = null;
        lock (_ledger.Gate)
        {
            var peek = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
            callerItemId = peek?.CallerItemId;
        }
        var callerTerminalSnapshot = !string.IsNullOrWhiteSpace(callerItemId)
            ? _terminalSessions?.Find(callerItemId)
            : null;

        bool claimed;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else if (IsPendingDeliverySupersededLocked(itemId, pending))
                    {
                        _ledger.RemovePending(itemId, pending);
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                        claimed = true;
                    }
                }
                else if (_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId))
                {
                    _ledger.MarkDeliveryDispatched(itemId, turn.DeliveryId);
                    claimed = true;
                }
                else if (_deliveryTracker.WasDispatched(turn.DeliveryId))
                {
                    // Already dispatched / claimed previously (e.g. Send Now steering or one-way delivery).
                    claimed = false;
                }
                else
                {
                    // If the task associated with this delivery was cancelled/finished, refuse to dispatch a stale prompt.
                    if (!string.IsNullOrWhiteSpace(turn.TaskId)
                        && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                        && task.Status == CollabTaskStatus.Cancelled)
                    {
                        claimed = false;
                    }
                    else
                    {
                        claimed = true;
                    }
                }
            }
            else if (turn.HasIdentity)
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, deliveryId: null);
                if (pending is not null)
                {
                    if (!pending.Accepted
                        && !AcceptPendingDeliveryLocked(itemId, pending, currentBridge, callerTerminalSnapshot, markDispatched: true))
                    {
                        claimed = false;
                    }
                    else
                    {
                        pending.Dispatched = true;
                        pending.Deferred = false;
                        claimed = true;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(turn.TaskId)
                    && _ledger.Tasks.TryGetValue(turn.TaskId, out var task)
                    && task.Status == CollabTaskStatus.Cancelled)
                {
                    claimed = false;
                }
                else
                {
                    claimed = true;
                }
            }
            else
            {
                claimed = true;
            }
        }

        if (claimed)
        {
            _deliveryTracker.MarkDispatched(turn.DeliveryId);
        }
        else if (!string.IsNullOrWhiteSpace(turn.DeliveryId))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }
        return claimed;
    }

    public void ReleaseCollabDelivery(string itemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        lock (_ledger.Gate)
        {
            _ledger.RemoveActiveWakeupByDeliveryId(itemId, deliveryId);
        }
        _deliveryTracker.UntrackDelivery(_sessions.Find(itemId), deliveryId);
    }

    public bool IsInitialLaunchDeliveryCancelled(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.Tasks.TryGetValue(turn.TaskId, out var task))
            {
                if (task.IsFinished) return true;
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)
                    && !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId))
                {
                    return true;
                }
                return false;
            }
            // A local taskless steering turn has a thread this ledger owns: if its delivery was withdrawn or settled,
            // that is still a local cancellation. A foreign delivery has neither a local task nor a local thread.
            if (!string.IsNullOrWhiteSpace(turn.ThreadId) && _ledger.Threads.ContainsKey(turn.ThreadId))
            {
                return !string.IsNullOrWhiteSpace(turn.DeliveryId)
                    && !_ledger.HasActivePendingDelivery(itemId, turn.DeliveryId, turn.ThreadId, turn.TaskId)
                    && !_ledger.HasActiveWakeupByDeliveryId(itemId, turn.DeliveryId);
            }
            return false;
        }
    }

    public bool HasUnfinishedDelegationsForTurn(string itemId, CollabTurnRef turn)
    {
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(turn.ExternalTurnKey)
                && _ledger.HasUnfinishedExternalTurnChild(turn.ExternalTurnKey))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.TaskId)
                && _ledger.HasUnfinishedChildTask(turn.TaskId))
            {
                return true;
            }
            if (_ledger.HasUnfinishedDeferredTurnChild(turn))
            {
                return true;
            }
            if (!string.IsNullOrWhiteSpace(turn.ThreadId))
            {
                var pending = _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
                if (pending?.TaskId is { Length: > 0 } pendingTaskId && _ledger.HasUnfinishedChildTask(pendingTaskId))
                {
                    return true;
                }
            }
            return false;
        }
    }

    public void NotifyTurnDeferred(string itemId, CollabTurnRef turn)
    {
        if (!turn.HasIdentity) return;
        lock (_ledger.Gate)
        {
            _ledger.MarkPendingDeferred(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId);
        }
    }

    public void NotifyTurnProgress(string itemId, CollabTurnRef turn, AcpStructuredResultMessage result)
    {
        var outcome = CollabResults.NormalizeOutcome(result.Outcome);
        if (outcome is not CollabResults.Continue and not CollabResults.NeedsInput) return;
        string? notifyCallerId = null;
        var updated = false;
        lock (_ledger.Gate)
        {
            var pending = turn.HasIdentity
                ? _ledger.FindPendingForDelivery(itemId, turn.ThreadId, turn.TaskId, turn.DeliveryId)
                : null;
            // A delivery-identified progress report must belong to an open pending delivery; a closed/stale delivery
            // must neither overwrite an owner's task nor append to a thread.
            if (pending is null && !string.IsNullOrWhiteSpace(turn.DeliveryId))
            {
                return;
            }

            CollabTaskRecord? task = null;
            if (pending is not null)
            {
                if (pending.TaskId is { Length: > 0 } pendingTaskId
                    && _ledger.Tasks.TryGetValue(pendingTaskId, out var pendingTask)
                    && !pendingTask.IsFinished
                    && pendingTask.TargetItemId == itemId
                    && string.Equals(pendingTask.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
                {
                    task = pendingTask;
                }
                else if (pending.TaskId is null && pending.ThreadId is { Length: > 0 } pendingThreadId)
                {
                    // A reopened-task follow-up has no TaskId until settled, but it belongs to pending.CallerItemId.
                    // A second participant's taskless delivery on a shared thread must never overwrite the owner task.
                    var ownedTasks = _ledger.Tasks.Values
                        .Where(t => !t.IsFinished
                            && t.TargetItemId == itemId
                            && t.ThreadId == pendingThreadId
                            && string.Equals(t.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
                        .ToList();
                    if (ownedTasks.Count == 1) task = ownedTasks[0];
                }
            }
            else if (turn.TaskId is { Length: > 0 } explicitTaskId
                && _ledger.Tasks.TryGetValue(explicitTaskId, out var byId)
                && !byId.IsFinished
                && byId.TargetItemId == itemId)
            {
                task = byId;
            }

            var progressThreadId = !string.IsNullOrWhiteSpace(pending?.ThreadId)
                ? pending.ThreadId
                : !string.IsNullOrWhiteSpace(turn.ThreadId)
                    ? turn.ThreadId
                    : task?.ThreadId;
            CollabThreadRecord? progressThread = null;
            var hasProgressThread = progressThreadId is { Length: > 0 }
                && _ledger.Threads.TryGetValue(progressThreadId, out progressThread);
            if (task is null && !hasProgressThread) return;

            var progressSummary = TruncateBody(
                string.IsNullOrWhiteSpace(result.Summary) ? outcome : result.Summary.Trim(),
                _policy.MaxReplyChars);
            var exitReason = !string.IsNullOrWhiteSpace(result.ExitReason)
                ? result.ExitReason.Trim()
                : outcome == CollabResults.NeedsInput ? CollabResults.NeedsInput : null;
            var messageDeliveryId = !string.IsNullOrWhiteSpace(turn.DeliveryId)
                ? turn.DeliveryId
                : !string.IsNullOrWhiteSpace(pending?.DeliveryId)
                    ? pending.DeliveryId
                    : task?.ResultDeliveryId;
            var recipientId = pending?.CallerItemId ?? task?.CallerItemId;

            if (task is not null)
            {
                ApplyStructuredResult(task, result);
                task.Outcome = outcome;
                task.ExitReason = exitReason;
                if (!string.IsNullOrWhiteSpace(messageDeliveryId)) task.ResultDeliveryId = messageDeliveryId;
                task.LatestActivity = outcome == CollabResults.NeedsInput ? "Waiting for caller input" : "Continuing";
                if (!string.IsNullOrWhiteSpace(result.Summary)) task.ResultSummary = progressSummary;
                task.ReportedSummary = progressSummary;
                _ledger.Touch(task);
                updated = true;
            }

            if (hasProgressThread)
            {
                var responder = _index.FindItem(itemId);
                var messageArtifacts = task is not null ? task.Artifacts : ExactStructuredReferences(result.Artifacts);
                var messageModifiedFiles = task is not null ? task.ModifiedFiles : ExactStructuredReferences(result.ModifiedFiles);
                _ledger.AppendMessage(progressThread!, new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = progressThreadId!,
                    FromItemId = itemId,
                    FromLabel = responder is not null ? FormatCallerLabel(responder) : itemId,
                    FromAgentId = responder?.AgentId,
                    ToItemId = recipientId,
                    ToLabel = recipientId is not null && _index.FindItem(recipientId) is { } rec ? FormatCallerLabel(rec) : null,
                    Round = progressThread!.Hops,
                    Text = progressSummary,
                    Status = "continue",
                    Outcome = outcome,
                    Summary = progressSummary,
                    Artifacts = [.. messageArtifacts],
                    ModifiedFiles = [.. messageModifiedFiles],
                    DeliveryId = string.IsNullOrWhiteSpace(messageDeliveryId) ? null : messageDeliveryId,
                    ExitReason = exitReason,
                });
                updated = true;
            }
            notifyCallerId = recipientId;
        }
        if (!updated) return;
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, notifyCallerId, itemId);
    }

    /// <summary>Asks the host turn's own session to publish its final answer once its last child task finished.</summary>
    private void FlushReadyDeferredTurns()
    {
        List<DeferredTurnOwner> ready;
        lock (_ledger.Gate)
        {
            ready = _ledger.TakeReadyDeferredTurns();
        }
        foreach (var owner in ready)
        {
            if (_sessions.Find(owner.CallerItemId) is { } bridge)
            {
                bridge.NotifyDeferredTurnReady(owner.Turn);
            }
        }
    }

    /// <summary>
    /// Marks <paramref name="pending"/> accepted ONLY after validating that it is not stale.
    /// Must be called under <c>_ledger.Gate</c> with <paramref name="callerTerminalSnapshot"/> read beforehand.
    /// </summary>
    private bool AcceptPendingDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        object? bridgeOwner,
        TerminalSession? callerTerminalSnapshot,
        bool markDispatched)
    {
        if (pending.Accepted)
        {
            if (markDispatched)
            {
                pending.Dispatched = true;
                _ledger.RecordDispatchedDelivery(targetItemId, pending.ThreadId, pending.AcceptedSeq);
            }
            return true;
        }
        if (pending.SettledExplicitly)
        {
            return false;
        }

        // Check staleness BEFORE mutating pending.Accepted so rejected deliveries never remain corrupted.
        if (IsStaleUnacceptedDeliveryLocked(targetItemId, pending, callerTerminalSnapshot))
        {
            _ledger.RemovePending(targetItemId, pending);
            _ledger.RemoveActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId);
            return false;
        }

        pending.Accepted = true;
        pending.AcceptedSeq = _ledger.RecordAcceptedDelivery(targetItemId, pending.ThreadId, markDispatched);
        if (markDispatched)
        {
            pending.Dispatched = true;
        }
        if (!string.IsNullOrWhiteSpace(pending.ThreadId))
        {
            pending.AcceptedThreadRevision = _ledger.GetThreadTurnRevision(pending.ThreadId);
        }
        if (bridgeOwner is not null)
        {
            pending.BridgeOwner = bridgeOwner;
        }

        List<string>? reopenedTaskIds = null;
        if (pending.ReopenCompletedTask && pending.TaskId is { Length: > 0 } reopenTaskId
            && _ledger.Tasks.TryGetValue(reopenTaskId, out var taskToReopen)
            && CanReopenSettledTask(taskToReopen, pending))
        {
            _ledger.SetTaskStatus(taskToReopen, CollabTaskStatus.Running, "Follow-up accepted");
            (reopenedTaskIds ??= []).Add(taskToReopen.TaskId);
        }
        else if (pending.ReopenCompletedTask && pending.ThreadId is { Length: > 0 } reopenThreadId)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.ThreadId == reopenThreadId && t.TargetItemId == targetItemId && CanReopenSettledTask(t, pending))
                {
                    _ledger.SetTaskStatus(t, CollabTaskStatus.Running, "Follow-up accepted");
                    (reopenedTaskIds ??= []).Add(t.TaskId);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (pending.TransferCallerTerminalOwnership && pending.TaskId is { Length: > 0 } ownedTaskId)
            {
                _ledger.SetCallerTerminalLink(ownedTaskId, pending.CallerTerminalLinkId);
            }
            if (reopenedTaskIds is not null)
            {
                // The accepted successor now owns the task it reopened, so closing that link cancels it too.
                foreach (var reopenedTaskId in reopenedTaskIds)
                {
                    _ledger.SetCallerTerminalLink(reopenedTaskId, pending.CallerTerminalLinkId);
                }
            }
        }

        return true;
    }

    /// <summary>A follow-up reopens its own completed task, or one its caller's terminal retirement cancelled for a successor link.</summary>
    private bool CanReopenSettledTask(CollabTaskRecord task, PendingExpectation pending) =>
        (task.Status == CollabTaskStatus.Completed
            && string.Equals(task.CallerItemId, pending.CallerItemId, StringComparison.Ordinal))
        || (task.Status == CollabTaskStatus.Cancelled
            && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, pending.CallerTerminalLinkId, pending.CallerItemId));

    private bool IsStaleUnacceptedDeliveryLocked(
        string targetItemId,
        PendingExpectation pending,
        TerminalSession? callerTerminalSnapshot)
    {
        if (pending.ExpectedInitialTaskOwnershipEpoch is { } expectedEpoch
            && pending.TaskId is { Length: > 0 } taskId)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task)) return true;
            if (task.IsFinished)
            {
                if (string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId)
                    || !_ledger.CanReopenFromCallerTerminalRetirement(taskId, pending.CallerTerminalLinkId, pending.CallerItemId))
                {
                    return true;
                }
            }
            if (_ledger.GetTaskOwnershipEpoch(taskId) != expectedEpoch)
            {
                return true;
            }
        }

        if (!string.IsNullOrWhiteSpace(pending.CallerTerminalLinkId))
        {
            if (IsCallerTerminalLinkRetired(pending.CallerTerminalSession, pending.CallerTerminalLinkId, callerTerminalSnapshot))
            {
                return true;
            }
        }

        if (pending.DispatchedAcceptedSeq > 0
            && _ledger.HasNewerAcceptedDelivery(targetItemId, pending.ThreadId, pending.DispatchedAcceptedSeq))
        {
            return true;
        }

        if (pending.WakeupSeq is not null
            && !string.IsNullOrWhiteSpace(pending.DeliveryId)
            && !_ledger.HasActiveWakeupByDeliveryId(targetItemId, pending.DeliveryId))
        {
            return true;
        }

        return false;
    }

    private static bool IsCallerTerminalLinkRetired(
        object? expectedSession,
        string callerTerminalLinkId,
        TerminalSession? currentSession)
    {
        if (currentSession is null) return expectedSession is not null;
        if (expectedSession is not null && !ReferenceEquals(expectedSession, currentSession)) return true;
        return !string.Equals(currentSession.CurrentLinkId, callerTerminalLinkId, StringComparison.Ordinal);
    }

    private bool IsPendingDeliverySupersededLocked(string targetItemId, PendingExpectation pending)
    {
        if (pending.SettledExplicitly) return true;
        if (!string.IsNullOrWhiteSpace(pending.ThreadId)
            && pending.AcceptedThreadRevision is { } rev
            && _ledger.GetThreadTurnRevision(pending.ThreadId) > rev)
        {
            return true;
        }
        return _ledger.HasNewerAcceptedPendingOnDifferentBridge(targetItemId, pending.ThreadId, pending);
    }

    /* ==================== Peer & Agent Discovery ==================== */

    public IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group")
    {
        var visibleProjects = ResolveVisibleProjects(callerItemId, scope);
        var result = new List<CollabPeerInfo>();
        foreach (var project in visibleProjects)
        {
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                var agentId = item.AgentId ?? "terminal";
                var agentName = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
                var surface = item.Kind == ProjectItemKind.Agent && item.Surface == AgentSurface.Gui ? "gui" : "terminal";
                var status = DescribeStatus(item.Id);
                var cwd = string.IsNullOrWhiteSpace(item.WorkingDirectory) ? project.Path : item.WorkingDirectory!;
                var branch = item.WorkspaceId is { } wid ? _index.FindWorkspace(project, wid)?.Branch : null;
                var summary = BuildOneLineSummary(item.Id);
                result.Add(new CollabPeerInfo(
                    item.Id,
                    agentId,
                    agentName,
                    item.DisplayTitle,
                    surface,
                    status,
                    cwd,
                    branch,
                    item.ParentItemId,
                    item.CollabIsolation,
                    summary));
            }
        }
        var remotes = RemoteHosts;
        foreach (var project in VisibleRemoteProjects())
        {
            var hostName = remotes!.HostName(project.RemoteHost!);
            foreach (var item in _index.ItemsOf(project))
            {
                if (item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal)) continue;
                result.Add(new CollabPeerInfo(
                    item.Id,
                    item.AgentId ?? "terminal",
                    item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal",
                    item.DisplayTitle,
                    "remote",
                    DescribeStatus(item.Id),
                    project.Path,
                    null,
                    item.ParentItemId,
                    item.CollabIsolation,
                    BuildOneLineSummary(item.Id),
                    hostName));
            }
        }
        return result;
    }

    /// <summary>
    /// Paired computers whose agents may be mentioned and delegated to: their switch is on here (design/27 D1). Not
    /// gated by <see cref="CollabSettings.AllowRemoteHosts"/>, which governs sessions of remote projects only.
    /// </summary>
    public IReadOnlyList<CollabDeviceInfo> ListDevices()
    {
        var collab = _settings.Current.Agents.Collab;
        if (!collab.Enabled || _remoteHostsFactory?.Invoke() is not { } remotes) return [];
        return [.. remotes.ListDevices().Where(d => collab.IsDeviceMentionable(d.DeviceId))];
    }

    private ICollabRemoteHosts? RemoteHosts =>
        _settings.Current.Agents.Collab.AllowRemoteHosts ? _remoteHostsFactory?.Invoke() : null;

    /// <summary>Projects on paired hosts that the user added to this computer's sidebar; their sessions are reachable peers.</summary>
    private IReadOnlyList<Project> VisibleRemoteProjects() =>
        RemoteHosts is null
            ? []
            : _index.Projects.Where(p => ProjectLocation.IsOnRemoteHost(p) && p.RemoteHost is { Length: > 0 } && p.RemoteId is { Length: > 0 }).ToList();

    public IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents()
    {
        var installedIds = new HashSet<string>(_scanner.Current.Installations.Select(i => i.AgentId), StringComparer.OrdinalIgnoreCase);
        var settings = _settings.Current.Agents;
        var list = new List<CollabAvailableAgentInfo>();

        foreach (var def in _catalog.Definitions)
        {
            if (!settings.ProfileOf(def.Id).Enabled) continue;
            // Show installed agents first (and always allow known scanned ones; when no scan ran yet in tests, include verified catalog items).
            if (installedIds.Count > 0 && !installedIds.Contains(def.Id)) continue;
            var surface = AgentSurfaceResolver.Resolve(def, settings, acpAvailable: true);
            var aliases = ExtraAliases.TryGetValue(def.Id, out var a) ? a : [def.Id];
            list.Add(new CollabAvailableAgentInfo(
                def.Id,
                def.Name,
                def.SupportsAcp,
                surface == AgentSurface.Gui ? "gui" : "terminal",
                aliases));
        }
        return list;
    }

    public string? ResolveAgentAlias(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        var needle = input.Trim().TrimStart('@');
        if (_catalog.Find(needle) is { } exact) return exact.Id;

        foreach (var (agentId, aliases) in ExtraAliases)
        {
            if (aliases.Any(a => string.Equals(a, needle, StringComparison.OrdinalIgnoreCase))
                && _catalog.Find(agentId) is not null)
            {
                return agentId;
            }
        }
        var byName = _catalog.Definitions.FirstOrDefault(d =>
            string.Equals(d.Name, needle, StringComparison.OrdinalIgnoreCase)
            || d.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
        return byName?.Id;
    }

    public string FormatMentionContextBlock(string callerItemId, IReadOnlyList<CollabMentionReference> mentions)
    {
        if (mentions.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("<octopus-mentions>");
        var order = 0;
        foreach (var m in mentions)
        {
            if (m.Kind == "session")
            {
                var status = DescribeStatus(m.TargetId);
                var item = _index.FindItem(m.TargetId);
                var surface = item?.Surface == AgentSurface.Gui ? "gui" : "terminal";
                sb.Append("  <session order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .Append("\" agent=\"").Append(EscapeXml(m.AgentId ?? item?.AgentId ?? "terminal"))
                  .Append("\" surface=\"").Append(surface)
                  .Append("\" status=\"").Append(status).Append('"');
                if (!string.IsNullOrWhiteSpace(m.Branch))
                {
                    sb.Append(" branch=\"").Append(EscapeXml(m.Branch)).Append('"');
                }
                sb.AppendLine(" />");
            }
            else if (m.Kind == CollabMentionKinds.DeviceAgent
                     && CollabMentionKinds.TryParseDeviceAgent(m.TargetId, out var deviceHost, out var deviceAgent))
            {
                var deviceName = _remoteHostsFactory?.Invoke()?.HostName(deviceHost) ?? deviceHost;
                sb.Append("  <device-agent order=\"").Append(++order)
                  .Append("\" device_id=\"").Append(EscapeXml(deviceHost))
                  .Append("\" device=\"").Append(EscapeXml(deviceName))
                  .Append("\" agent=\"").Append(EscapeXml(deviceAgent))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate\" />");
            }
            else if (m.Kind == "agent")
            {
                sb.Append("  <agent order=\"").Append(++order)
                  .Append("\" id=\"").Append(EscapeXml(m.TargetId))
                  .Append("\" label=\"").Append(EscapeXml(m.DisplayLabel))
                  .AppendLine("\" action=\"delegate_or_spawn\" />");
            }
        }
        if (order > 1)
        {
            sb.AppendLine("  <!-- The user addressed these participants inline (each label appears verbatim in the message). Give each the part the sentence assigns to it, dispatch them in parallel, then await_events for their results. -->");
        }
        sb.AppendLine("  <!-- Use octopus-collab MCP tools: send_message(target_session_id, ...) or read_session(target_session_id) for <session>, and delegate_task(target, goal) for <agent>. -->");
        if (mentions.Any(m => m.Kind == CollabMentionKinds.DeviceAgent))
        {
            sb.AppendLine("  <!-- For <device-agent>, call delegate_task(target=<agent>, device=<device_id>, goal): it runs on that computer in a new git worktree of this project. -->");
        }
        sb.Append("</octopus-mentions>");
        return sb.ToString();
    }

    public async Task<CollabThreadRecord?> SendUserDirectMessageAsync(string fromItemId, string targetItemId, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var res = await SendMessageInternalAsync(
            callerItemId: fromItemId,
            targetItemId: targetItemId,
            message: text.Trim(),
            threadId: null,
            title: TruncateTitle(text.Trim()),
            expectReply: false,
            maxTurnsOverride: null,
            isDirectUserRelay: true,
            ct: ct).ConfigureAwait(false);
        return res.Thread;
    }

    public async Task<CollabThreadRecord?> SendUserBroadcastAsync(string fromItemId, IReadOnlyList<string> targetItemIds, string text, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var targets = targetItemIds
            .Where(id => !string.IsNullOrWhiteSpace(id) && !string.Equals(id, fromItemId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (targets.Count == 0) return null;
        if (targets.Count == 1) return await SendUserDirectMessageAsync(fromItemId, targets[0], text, ct).ConfigureAwait(false);

        var body = text.Trim();
        var labels = targets.Select(id => _index.FindItem(id) is { } item ? "@" + FormatCallerLabel(item) : id).ToList();
        // Every delivery counts as a hop; widen the new thread's budget so the fan-out itself does not eat the replies'.
        var defaultMaxHops = _policy.DefaultMaxHops;
        CollabThreadRecord? thread = null;
        for (var i = 0; i < targets.Count; i++)
        {
            var others = labels.Where((_, j) => j != i);
            var message = $"{body}\n\n(Also addressed in this message: {string.Join(", ", others)}.)";
            var res = await SendMessageInternalAsync(
                callerItemId: fromItemId,
                targetItemId: targets[i],
                message: message,
                threadId: thread?.ThreadId,
                title: TruncateTitle(body),
                expectReply: false,
                maxTurnsOverride: thread is null ? defaultMaxHops + targets.Count - 1 : null,
                isDirectUserRelay: true,
                ct: ct).ConfigureAwait(false);
            thread ??= res.Thread;
        }
        return thread;
    }

    public async Task<bool> InterjectInThreadAsync(string threadId, string text, bool extendBudget = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        List<string> participants;
        int round;
        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread)) return false;
            if (extendBudget)
            {
                thread.MaxHops = Math.Min(CollabSettings.MaxAllowedNegotiationHops, thread.MaxHops + 4);
                if (thread.Status == CollabThreadStatus.PausedBudget) _ledger.SetThreadStatus(thread, CollabThreadStatus.Active);
            }
            round = thread.Hops;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = threadId,
                FromItemId = "user",
                FromLabel = "User",
                Round = round,
                Text = text.Trim(),
                IsUserInterjection = true,
            });
            participants = [.. thread.ParticipantItemIds];
        }

        var envelope = CollabEnvelope.Interjection(threadId, text);
        foreach (var pid in participants)
        {
            await DeliverEnvelopeAsync(pid, envelope, threadId, taskId: null, expectReply: false, callerItemId: "user", ct).ConfigureAwait(false);
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, participants);
        return true;
    }

    /* ==================== MCP Tool Dispatch ==================== */

    public async Task<JsonObject> CallToolAsync(string callerItemId, string toolName, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (!_settings.Current.Agents.Collab.Enabled)
        {
            return ToolError("Multi-agent collaboration is currently disabled in Octopus Settings → Agents.");
        }

        if (_tools.Find(toolName) is not { } tool)
        {
            return CollabToolResult.Error($"Unknown collaboration tool: {toolName}");
        }
        return await tool.CallAsync(this, callerItemId, new CollabToolArgs(arguments), cancellationToken).ConfigureAwait(false);
    }

    public JsonArray ListTools() => _tools.Schemas();

    /// <summary>
    /// Whether this host can substantiate a strict isolation boundary for a delegate. It offers worktree, read_only and
    /// shared workspaces, none of which it can prove confines the child process, so the capability stays false.
    /// </summary>
    private const bool HostCanSubstantiateStrictIsolation = false;

    /// <summary>
    /// Strict isolation is opt-in and refused when the host cannot substantiate it. Ordinary worktree and read_only
    /// isolation remain best-effort and are never reported or accepted as strict confinement.
    /// </summary>
    public JsonObject DescribeCapabilities() => new()
    {
        ["strict_isolation"] = HostCanSubstantiateStrictIsolation,
    };

    public CollabIsolationMode DefaultIsolation => _settings.Current.Agents.Collab.DefaultIsolation;

    public IReadOnlyList<CollabRemoteProjectInfo> ListRemoteProjects()
    {
        if (RemoteHosts is not { } remotes) return [];
        return [.. VisibleRemoteProjects().Select(p => new CollabRemoteProjectInfo(p.Id, p.Name, remotes.HostName(p.RemoteHost!), p.Path))];
    }

    public async Task<JsonObject> ReadSessionAsync(string callerItemId, string targetSessionId, int maxTurns, CancellationToken ct)
    {
        var targetId = targetSessionId;
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return ToolError("target_session_id is required.");
        }
        if (!IsPeerVisible(callerItemId, targetId))
        {
            return ToolError($"Session '{targetId}' is not found in your current project or merged workspace group.");
        }

        var item = _index.FindItem(targetId)!;
        if (_index.FindProjectOf(targetId) is { } targetProject && ProjectLocation.IsOnRemoteHost(targetProject))
        {
            await _sessions.EnsureAsync(targetProject, item, ct).ConfigureAwait(false);
        }
        var summary = ReadSessionContent(item, maxTurns);

        CancelStaleWakeupsForPeer(callerItemId, targetId);

        return ToolOk(new JsonObject
        {
            ["session_id"] = item.Id,
            ["agent_id"] = item.AgentId ?? "terminal",
            ["title"] = item.DisplayTitle,
            ["surface"] = item.Surface == AgentSurface.Gui ? "gui" : "terminal",
            ["status"] = DescribeStatus(item.Id),
            ["summary"] = summary,
        });
    }

    public async Task<JsonObject> DelegateTaskAsync(string callerItemId, CollabDelegateRequest request, CancellationToken ct)
    {
        var target = request.Target;
        var goal = request.Goal;
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(goal))
        {
            return ToolError("Both 'target' and 'goal' are required.");
        }
        // The guard runs before target resolution, reuse, remote connection, worktree creation or any process/UI side
        // effect, and never degrades a strict request into worktree, read_only or shared.
        if (request.StrictIsolation && !HostCanSubstantiateStrictIsolation)
        {
            return ToolError("""{"error":"isolation_unavailable","message":"Strict isolation was requested, but this host cannot guarantee that a delegate stays inside its workspace. Worktree, read_only and shared isolation are best-effort. Retry with strict_isolation omitted or false if best-effort isolation is acceptable."}""");
        }
        if (request.Account is not null && string.IsNullOrWhiteSpace(request.Account))
        {
            return ToolError("'account' must be a nonblank string when present.");
        }

        if (_budgetGuard is not null)
        {
            var callerProjectPath = _index.FindProjectOf(callerItemId)?.Path;
            var budgetDecision = _budgetGuard.CheckLaunch(ResolveAgentAlias(target) ?? target, callerProjectPath, isBackground: true, consumeOneTimeBypass: false);
            if (!budgetDecision.Allowed)
            {
                return ToolError($"Usage budget limit reached: {budgetDecision.BlockedReason}");
            }
        }

        var collabCfg = _settings.Current.Agents.Collab;
        var batchId = string.IsNullOrWhiteSpace(request.BatchId) ? null : request.BatchId.Trim();
        var memberStage = string.IsNullOrWhiteSpace(request.Stage) ? null : request.Stage.Trim();
        using var batchOperationGate = batchId is null
            ? null
            : await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false);
        if (batchId is not null)
        {
            lock (_ledger.Gate)
            {
                if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                {
                    return ToolError(batchError);
                }
            }
        }
        var depth = ComputeDelegationDepth(callerItemId);
        if (depth >= _policy.MaxDelegationDepth)
        {
            return ToolError($"Delegation depth limit ({_policy.MaxDelegationDepth}) reached; complete the task directly or ask the user.");
        }

        // Snapshot caller ownership context before acquiring _ledger.Gate.
        var callerActiveTurn = ReadCallerActiveTurn(callerItemId);
        var callerTerminal = _terminalSessions?.Find(callerItemId);
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        // An agent of another computer, in a new branch workspace of the caller's project there (design/27 §7.4).
        if (!string.IsNullOrWhiteSpace(request.Device))
        {
            if (batchId is not null)
            {
                return ToolError("batch_id is not supported for delegations to other computers; delegate locally within the batch.");
            }
            if (!string.IsNullOrWhiteSpace(request.Account))
            {
                return ToolError("Account selection applies to agents started on this computer; another computer uses its own accounts.");
            }
            if (!string.IsNullOrWhiteSpace(request.ProjectId))
            {
                return ToolError("Pass either 'device' (a branch workspace of your project on that computer) or 'project_id' (a remote project), not both.");
            }
            return await DelegateToDeviceAsync(callerItemId, request.Device.Trim(), target, request, callerActiveTurn, callerTerminalLinkId, ct).ConfigureAwait(false);
        }

        // Case 1: Target matches an existing visible session id -> route directly into that session.
        if (_index.FindItem(target) is { } existingItem && IsPeerVisible(callerItemId, existingItem.Id))
        {
            if (existingItem.Id == callerItemId)
            {
                return ToolError("Cannot delegate a task to yourself.");
            }
            var targetProject = _index.FindProjectOf(existingItem.Id);
            if (targetProject is not null && ProjectLocation.IsOnRemoteHost(targetProject))
            {
                if (batchId is not null)
                {
                    return ToolError("batch_id is not supported for remote sessions or projects; delegate locally within the batch.");
                }
                if (!string.IsNullOrWhiteSpace(request.Account))
                {
                    return ToolError("Account selection applies to agents started on this computer; a remote project uses the remote host's accounts.");
                }
            }
            if (request.RemoteGuarantees is { Count: > 0 })
            {
                if (ValidateGuaranteeNames(request.RemoteGuarantees) is { } reusedNameError)
                {
                    return ToolError(reusedNameError);
                }
                if (targetProject is null || !ProjectLocation.IsOnRemoteHost(targetProject))
                {
                    return ToolError("'remote_guarantees' applies only to a delegate running on another computer; omit it for local sessions.");
                }
                // The host-wide capability is not enough: a reused terminal item has no attributed GUI turns.
                var effectiveGui = existingItem.Surface == AgentSurface.Gui
                    || (existingItem.Surface is null
                        && existingItem.Kind == ProjectItemKind.Agent
                        && existingItem.Launch?.CollabDeliveryId is not null);
                if (!effectiveGui)
                {
                    return ToolError($"'{existingItem.Id}' on {RemoteHosts?.HostName(targetProject.RemoteHost!) ?? targetProject.RemoteHost} is a terminal session, so {string.Join(", ", request.RemoteGuarantees)} cannot be guaranteed there; delegate to a new GUI agent on that computer, or omit remote_guarantees.");
                }
                if (RemoteHosts is not { } targetRemotes)
                {
                    return ToolError("Delegating to other computers is turned off in Octopus settings (Agents → collaboration).");
                }
                var targetHostId = targetProject.RemoteHost!;
                ICollabRemoteHost targetHost;
                try
                {
                    targetHost = await targetRemotes.ConnectAsync(targetHostId, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    return ToolError($"{targetRemotes.HostName(targetHostId)} cannot be reached right now ({e.Message}).");
                }
                if (CheckRemoteGuarantees(targetHost, targetRemotes.HostName(targetHostId), request.RemoteGuarantees) is { } guaranteeError)
                {
                    return ToolError(guaranteeError);
                }
            }
            if (targetProject is not null
                && existingItem.AgentId is { } directAgentId
                && _catalog.Find(directAgentId) is { } directDefinition
                && StoppedTerminalBridgeConflict(targetProject, existingItem, directDefinition) is { } directBridgeConflict)
            {
                return ToolError(directBridgeConflict);
            }
            AgentAccountRecord? existingAccount = null;
            if (!string.IsNullOrWhiteSpace(request.Account))
            {
                if (existingItem.AgentId is not { } existingAgentId || _catalog.Find(existingAgentId) is not { } existingDefinition)
                {
                    return ToolError("Account selection is unavailable for this existing session.");
                }
                var (account, error) = ResolveDelegationAccount(
                    existingDefinition,
                    request.Account,
                    existingItem.Launch?.AccountId);
                if (error is not null) return ToolError(error);
                existingAccount = account!;
                if (await ValidateExistingTargetAccountAsync(existingItem, existingAccount, ct).ConfigureAwait(false) is { } conflict)
                {
                    return ToolError(conflict);
                }
            }
            var title = request.Title ?? TruncateTitle(goal);
            var taskId = _ledger.NextId("task");
            var threadId = _ledger.NextId("t");
            var reusedDeliveryId = _ledger.NextId("dlv");
            var taskRecord = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = existingItem.Id,
                TargetAgentId = existingItem.AgentId ?? "terminal",
                Title = title,
                Goal = goal,
                Isolation = CollabIsolationMode.Shared,
                ThreadId = threadId,
                DeliveryId = reusedDeliveryId,
                AccountId = existingAccount?.Id,
                Status = CollabTaskStatus.Running,
                LatestActivity = "Dispatched to existing session",
            };
            lock (_ledger.Gate)
            {
                if (batchId is not null)
                {
                    if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                    {
                        return ToolError(batchError);
                    }
                    if (!_ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                    {
                        TaskId = taskId,
                        SessionId = existingItem.Id,
                        ThreadId = threadId,
                        Stage = memberStage,
                    }))
                    {
                        return ToolError($"Could not add the task to batch '{batchId}'; delegate a new task.");
                    }
                }
                _ledger.Add(taskRecord);
                RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            }
            if (batchId is not null && !_ledger.Flush())
            {
                lock (_ledger.Gate)
                {
                    _ledger.RemoveTask(taskId);
                    _ledger.RemoveThread(threadId);
                }
                RaiseChanged(callerItemId);
                return ToolError($"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.");
            }
            (bool Succeeded, CollabThreadRecord? Thread, string? Error) sent;
            try
            {
                sent = await SendMessageInternalAsync(
                    callerItemId,
                    existingItem.Id,
                    CollabEnvelope.TaskBody(taskId, goal, request.ContextFiles),
                    threadId: threadId,
                    title: title,
                    expectReply: true,
                    maxTurnsOverride: null,
                    isDirectUserRelay: false,
                    taskId: taskId,
                    deliveryId: reusedDeliveryId,
                    ct: ct).ConfigureAwait(false);
            }
            catch
            {
                var rolledBack = false;
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && !existing.IsFinished)
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                        rolledBack = true;
                    }
                }
                if (rolledBack && batchId is not null) _ledger.Flush();
                RaiseChanged(callerItemId);
                throw;
            }
            if (!sent.Succeeded)
            {
                var wasCancelled = false;
                var rolledBack = false;
                lock (_ledger.Gate)
                {
                    if (_ledger.Tasks.TryGetValue(taskId, out var existing) && existing.IsFinished)
                    {
                        wasCancelled = existing.Status == CollabTaskStatus.Cancelled;
                    }
                    else
                    {
                        _ledger.RemoveTask(taskId);
                        _ledger.RemoveThread(threadId);
                        rolledBack = true;
                    }
                }
                if (rolledBack && batchId is not null) _ledger.Flush();
                RaiseChanged(callerItemId);
                return ToolError(wasCancelled
                    ? "Task was cancelled before delivery completed."
                    : (sent.Error ?? "Failed to deliver task to existing session."));
            }
            CollabTaskStatus currentStatus;
            lock (_ledger.Gate)
            {
                currentStatus = _ledger.Tasks.TryGetValue(taskId, out var current) ? current.Status : taskRecord.Status;
            }
            RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, existingItem.Id);
            var existingResponse = new JsonObject
            {
                ["task_id"] = taskId,
                ["session_id"] = existingItem.Id,
                ["thread_id"] = sent.Thread?.ThreadId ?? threadId,
                ["delivery_id"] = reusedDeliveryId,
                ["reused_existing_session"] = true,
                ["status"] = currentStatus.ToString().ToLowerInvariant(),
                // Strict confinement is never substantiated here; this receipt is a best-effort delegation.
                ["isolation_enforced"] = false,
            };
            if (existingAccount is not null)
            {
                existingResponse["account_id"] = existingAccount.Id;
                existingResponse["account_label"] = existingAccount.Label;
            }
            if (batchId is not null) existingResponse["batch_id"] = batchId;
            if (request.RemoteGuarantees is { Count: > 0 } reusedGuarantees)
            {
                existingResponse["guarantees"] = new JsonArray([.. reusedGuarantees
                    .Select(g => g.Trim().ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal)
                    .Select(g => (JsonNode)JsonValue.Create(g))]);
            }
            return ToolOk(existingResponse);
        }

        // Case 2: Spawn a new child agent session nested under callerItemId.
        var agentId = ResolveAgentAlias(target);
        if (agentId is null || _catalog.Find(agentId) is not { } definition)
        {
            return ToolError($"Unknown target session or agent '{target}'. Call list_peers to see valid session_ids and available agents.");
        }
        if (!string.IsNullOrWhiteSpace(request.Account) && definition.Accounts is null)
        {
            return ToolError($"Agent '{definition.Name}' does not support account selection.");
        }
        if (!string.IsNullOrWhiteSpace(request.Account) && _accounts is null)
        {
            return ToolError("Account selection is unavailable on this computer.");
        }

        if (request.ProjectId is { Length: > 0 } projectId)
        {
            var remoteProject = VisibleRemoteProjects().FirstOrDefault(p => p.Id == projectId);
            if (remoteProject is not null)
            {
                if (batchId is not null)
                {
                    return ToolError("batch_id is not supported for remote projects; delegate locally within the batch.");
                }
                if (!string.IsNullOrWhiteSpace(request.Account))
                {
                    return ToolError("Account selection applies to agents started on this computer; a remote project uses the remote host's accounts.");
                }
                return await DelegateToRemoteAsync(callerItemId, remoteProject, definition, request, callerActiveTurn, callerTerminalLinkId, ct).ConfigureAwait(false);
            }
            if (_index.FindProjectOf(callerItemId)?.Id != projectId)
            {
                return ToolError($"project_id '{projectId}' is neither a remote project from list_peers nor your own project.");
            }
        }
        if (request.RemoteGuarantees is { Count: > 0 })
        {
            return ToolError("'remote_guarantees' applies only to a delegate running on another computer; omit it for local work.");
        }

        var callerProject = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (callerProject is null || callerItem is null)
        {
            return ToolError("Caller session project could not be resolved.");
        }
        if (!ProjectLocation.CanRunAgents(callerProject))
        {
            return ToolError("Agents cannot be spawned inside this remote/SSH project.");
        }

        AgentAccountRecord? selectedAccount = null;
        if (!string.IsNullOrWhiteSpace(request.Account))
        {
            var (account, error) = ResolveDelegationAccount(definition, request.Account);
            if (error is not null) return ToolError(error);
            selectedAccount = account!;
        }

        var isolation = ParseIsolation(request.Isolation) ?? collabCfg.DefaultIsolation;
        var isolationKey = IsolationToKey(isolation);
        var trimmedGoal = goal.Trim();

        CollabTaskRecord? dup;
        lock (_ledger.Gate)
        {
            dup = _ledger.Tasks.Values.FirstOrDefault(t =>
                !t.IsFinished
                && t.CallerItemId == callerItemId
                && string.Equals(t.TargetAgentId, definition.Id, StringComparison.OrdinalIgnoreCase)
                && t.Isolation == isolation
                && string.Equals(t.AccountId, selectedAccount?.Id, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.Goal.Trim(), trimmedGoal, StringComparison.Ordinal));
        }
        if (dup is not null
            && _index.FindItem(dup.TargetItemId) is { } dupItem
            && _index.FindProjectOf(dup.TargetItemId) is { } dupProject)
        {
            // A stopped terminal would be launched again; the current bridge setting decides whether collaboration can
            // deliver its original prompt, for omitted selectors too.
            if (StoppedTerminalBridgeConflict(dupProject, dupItem, definition) is { } bridgeConflict)
            {
                return ToolError(bridgeConflict);
            }
            // A named retry must acknowledge and wake the child it actually reuses. Validate that child before any
            // prospective new-launch check, starting a stopped tab, or returning the ledger's account id.
            if (selectedAccount is not null
                && await ValidateExistingTargetAccountAsync(dupItem, selectedAccount, ct).ConfigureAwait(false) is { } dupConflict)
            {
                return ToolError(dupConflict);
            }
            var memberClaimed = false;
            var alreadyInBatch = false;
            if (batchId is not null)
            {
                lock (_ledger.Gate)
                {
                    if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                    {
                        return ToolError(batchError);
                    }
                    var owningBatch = _ledger.FindBatchForTask(dup.TaskId);
                    if (owningBatch is not null
                        && !string.Equals(owningBatch.BatchId, batchId, StringComparison.Ordinal))
                    {
                        return ToolError($"Task '{dup.TaskId}' already belongs to batch '{owningBatch.BatchId}'; delegate a new task for batch '{batchId}'.");
                    }
                    memberClaimed = _ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                    {
                        TaskId = dup.TaskId,
                        SessionId = dup.TargetItemId,
                        ThreadId = dup.ThreadId,
                        Stage = memberStage,
                    });
                    alreadyInBatch = string.Equals(_ledger.FindBatchForTask(dup.TaskId)?.BatchId, batchId, StringComparison.Ordinal);
                }
                if (!memberClaimed && !alreadyInBatch)
                {
                    return ToolError($"Could not add task '{dup.TaskId}' to batch '{batchId}'; delegate a new task.");
                }
                if (!_ledger.Flush())
                {
                    if (memberClaimed) lock (_ledger.Gate) { _ledger.RemoveBatchMember(dup.TaskId); }
                    return ToolError($"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.");
                }
            }
            await InvokeOnUiAsync(() =>
            {
                var registry = _tabRegistryFactory?.Invoke();
                if (registry is null || registry.TryEnsureAgentGuiStartedHeadless(dupProject, dupItem))
                {
                    return;
                }
                var control = registry.GetOrCreate(dupProject, dupItem);
                if (control is AgentGui.AgentGuiTabView guiView)
                {
                    guiView.EnsureStarted();
                }
                else if (control is Terminals.TerminalTabView termView)
                {
                    termView.EnsureStarted(startWhenHidden: true);
                }
            }).ConfigureAwait(false);
            var dupResponse = new JsonObject
            {
                ["task_id"] = dup.TaskId,
                ["session_id"] = dup.TargetItemId,
                ["thread_id"] = dup.ThreadId,
                ["delivery_id"] = dup.DeliveryId,
                ["agent_id"] = dup.TargetAgentId,
                ["title"] = dup.Title,
                ["status"] = dup.Status.ToString().ToLowerInvariant(),
                ["deduplicated"] = true,
                ["isolation_enforced"] = false,
                ["note"] = "An identical task is already running on this agent; wait for it with await_events or cancel it with cancel_task before re-delegating.",
            };
            if (batchId is not null) dupResponse["batch_id"] = batchId;
            if (dup.AccountId is not null)
            {
                dupResponse["account_id"] = dup.AccountId;
                var label = _accounts?.GetAccounts(definition)
                    .FirstOrDefault(a => string.Equals(a.Id, dup.AccountId, StringComparison.OrdinalIgnoreCase))?.Label;
                if (!string.IsNullOrWhiteSpace(label))
                {
                    dupResponse["account_label"] = label;
                }
            }
            return ToolOk(dupResponse);
        }

        // No duplicate: this request will create a child. A machine-wide keychain account is shared by every session;
        // switching it here would change other live tabs. This check runs after dedup so a named retry of the child
        // that is already running keeps working after the user switches the active account.
        if (selectedAccount is not null && definition.Accounts is { Mode: AccountModes.GlobalKeyring })
        {
            var active = _accounts!.GetActiveGlobalAccountId(definition.Id);
            if (!string.Equals(active, selectedAccount.Id, StringComparison.OrdinalIgnoreCase))
            {
                return ToolError($"Account '{selectedAccount.Id}' is a machine-wide keychain account for '{definition.Name}'. Delegating would change the active account used by other sessions; switch it in Settings first.");
            }
        }

        var requestedSurface = ParseSurface(request.Surface);
        var resolvedSurface = AgentSurfaceResolver.Resolve(
            definition,
            _settings.Current.Agents,
            requestedSurface,
            acpAvailable: ProjectLocation.IsOnThisComputer(callerProject)
                && CanUseSandboxGui(callerProject, callerItem.WorkspaceId));
        var targetCwd = AgentLaunchPaths.EffectiveWorkingDirectory(callerProject, callerItem.WorkingDirectory);

        // No duplicate: this request will create a child, so check the launch the resolved surface will build.
        if (selectedAccount is not null)
        {
            var profile = _settings.Current.Agents.ProfileOf(definition.Id);
            var launchForCheck = new AgentLaunchOptions
            {
                Model = request.Model,
                Effort = request.Effort,
                AccountId = selectedAccount.Id,
                Permission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : null,
            };
            var effectiveAccountId = EffectiveAccountId(definition, profile, callerProject, launchForCheck);
            if (!AccountIdsEqual(effectiveAccountId, selectedAccount.Id))
            {
                return ToolError(BackendAccountConflict(selectedAccount.Id, effectiveAccountId));
            }
            if (ColdLaunchAccountConflict(
                    definition,
                    profile,
                    selectedAccount,
                    WithAccountId(launchForCheck, effectiveAccountId),
                    callerProject,
                    resolvedSurface,
                    targetCwd,
                    relativeWorkingDirectoryKnown: isolation != CollabIsolationMode.Worktree,
                    selectedAccount.IsDefaultOrigin
                        ? await InheritedLaunchEnvironmentAsync(resolvedSurface, ct).ConfigureAwait(false)
                        : null) is { } launchConflict)
            {
                return ToolError(launchConflict);
            }
        }

        if (resolvedSurface == AgentSurface.Terminal && !collabCfg.EnableTerminalBridge)
        {
            return ToolError($"Agent '{definition.Name}' resolves to Terminal mode, but Terminal CLI collaboration bridge is disabled in settings.");
        }

        var taskIdNew = _ledger.NextId("task");
        var threadIdNew = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        var taskTitle = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(taskTitle))
        {
            taskTitle = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        }

        // Resolve the workspace & optional Git Worktree isolation.
        var targetWorkspaceId = callerItem.WorkspaceId;
        string? worktreeBranch = null;
        string? worktreeNote = null;

        if (isolation == CollabIsolationMode.Worktree)
        {
            var wm = _workspaceManagerFactory?.Invoke();
            if (wm is not null)
            {
                var branchSuffix = $"{definition.Id}-{taskIdNew[^4..]}";
                var branchName = $"collab/{branchSuffix}";
                try
                {
                    var wtResult = await wm.CreateAsync(
                        callerProject,
                        new CreateWorkspaceRequest(
                            CreateBranch: true,
                            BranchName: branchName,
                            BaseRef: null,
                            IsRemoteBranch: false,
                            Task: null,
                            InjectTaskPrompt: false,
                            AfterCreate: WorkspaceAfterCreate.None),
                        ct).ConfigureAwait(false);
                    if (wtResult.Succeeded && wtResult.Workspace is { } ws)
                    {
                        targetWorkspaceId = ws.Id;
                        targetCwd = ws.Path;
                        worktreeBranch = ws.Branch;
                        // Mark at creation: even if the settle audit never runs (restart, git failure), scheduled
                        // cleanup must keep unmerged or unresolved work in a delegated worktree.
                        await InvokeOnUiAsync(() =>
                        {
                            if (ws.IsDelegated) return;
                            ws.IsDelegated = true;
                            _projects.UpdateWorkspace(callerProject, ws);
                        }).ConfigureAwait(false);
                    }
                    else
                    {
                        worktreeNote = $"Worktree unavailable ({wtResult.Error ?? "not a git repo"}); fell back to shared workspace.";
                        isolation = CollabIsolationMode.Shared;
                        isolationKey = IsolationToKey(isolation);
                    }
                }
                catch (Exception ex)
                {
                    worktreeNote = $"Worktree creation failed ({ex.Message}); fell back to shared workspace.";
                    isolation = CollabIsolationMode.Shared;
                    isolationKey = IsolationToKey(isolation);
                }
            }
            else
            {
                worktreeNote = "WorkspaceManager unavailable; fell back to shared workspace.";
                isolation = CollabIsolationMode.Shared;
                isolationKey = IsolationToKey(isolation);
            }
        }

        var callerLabel = FormatCallerLabel(callerItem);
        var contextFiles = request.ContextFiles;
        var initialPrompt = CollabEnvelope.Delegation(
            taskIdNew, threadIdNew, callerLabel, goal, contextFiles,
            worktreeBranch: worktreeBranch, readOnly: isolation == CollabIsolationMode.ReadOnly,
            deliveryId: initialDeliveryId);

        var childItem = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = definition.Id,
            Title = taskTitle,
            Surface = resolvedSurface,
            WorkspaceId = targetWorkspaceId,
            WorkingDirectory = targetCwd,
            ParentItemId = callerItemId,
            CollabIsolation = isolationKey,
            Launch = new AgentLaunchOptions
            {
                Model = request.Model,
                Effort = request.Effort,
                AccountId = selectedAccount?.Id,
                Permission = isolation == CollabIsolationMode.ReadOnly ? PermissionModes.Plan : null,
                Surface = resolvedSurface,
                Prompt = initialPrompt,
                CollabThreadId = threadIdNew,
                CollabTaskId = taskIdNew,
                CollabDeliveryId = initialDeliveryId,
            },
        };

        var thread = new CollabThreadRecord
        {
            ThreadId = threadIdNew,
            Title = taskTitle,
            InitiatorItemId = callerItemId,
            ParticipantItemIds = [callerItemId, childItem.Id],
            Hops = 1,
            MaxHops = _policy.DefaultMaxHops,
            Messages =
            [
                new CollabMessageRecord
                {
                    MessageId = _ledger.NextId("msg"),
                    ThreadId = threadIdNew,
                    FromItemId = callerItemId,
                    FromLabel = callerLabel,
                    FromAgentId = callerItem.AgentId,
                    ToItemId = childItem.Id,
                    ToLabel = taskTitle,
                    Round = 1,
                    Text = goal,
                },
            ],
        };

        var record = new CollabTaskRecord
        {
            TaskId = taskIdNew,
            CallerItemId = callerItemId,
            TargetItemId = childItem.Id,
            TargetAgentId = definition.Id,
            Title = taskTitle,
            Goal = goal,
            Isolation = isolation,
            WorktreeBranch = worktreeBranch,
            WorktreePath = worktreeBranch is not null ? targetCwd : null,
            ThreadId = threadIdNew,
            DeliveryId = initialDeliveryId,
            AccountId = selectedAccount?.Id,
            Status = CollabTaskStatus.Running,
            LatestActivity = $"Starting {definition.Name} ({resolvedSurface})",
        };

        PendingExpectation initialPending;
        lock (_ledger.Gate)
        {
            if (batchId is not null)
            {
                if (ValidateBatchForDelegationLocked(callerItemId, batchId) is { } batchError)
                {
                    return ToolError(batchError);
                }
                if (!_ledger.AddBatchMember(_ledger.FindBatch(batchId)!, new CollabBatchMember
                {
                    TaskId = taskIdNew,
                    SessionId = childItem.Id,
                    ThreadId = threadIdNew,
                    Stage = memberStage,
                }))
                {
                    return ToolError($"Could not add the task to batch '{batchId}'; delegate a new task.");
                }
            }
            _ledger.Add(thread);
            _ledger.Add(record);
            RecordDelegatedChildOwnershipLocked(callerItemId, taskIdNew, callerActiveTurn, callerTerminalLinkId);
            initialPending = new PendingExpectation(
                callerItemId,
                taskIdNew,
                threadIdNew,
                DateTimeOffset.UtcNow,
                deliveryId: initialDeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(childItem.Id, threadIdNew),
                AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadIdNew),
            };
            _ledger.EnqueuePending(childItem.Id, initialPending);
            _ledger.SetTaskOwnerDelivery(taskIdNew, initialDeliveryId);
        }
        if (batchId is not null && !_ledger.Flush())
        {
            lock (_ledger.Gate)
            {
                _ledger.RemovePending(childItem.Id, initialPending);
                _ledger.RemoveTask(taskIdNew);
                _ledger.RemoveThread(threadIdNew);
            }
            RaiseChanged(callerItemId);
            return ToolError($"Could not save the membership of batch '{batchId}'; nothing was delivered. Retry the delegation.");
        }

        // Mount the spawned agent underneath its parent in the sidebar and start its session behind the scenes.
        await InvokeOnUiAsync(() =>
        {
            _projects.AddItem(callerProject, childItem, activate: false);
            var registry = _tabRegistryFactory?.Invoke();
            if (registry is null || registry.TryEnsureAgentGuiStartedHeadless(callerProject, childItem))
            {
                return;
            }
            var control = registry.GetOrCreate(callerProject, childItem);
            if (control is AgentGui.AgentGuiTabView guiView)
            {
                guiView.EnsureStarted();
            }
            else if (control is Terminals.TerminalTabView termView)
            {
                termView.EnsureStarted(startWhenHidden: true);
            }
        }).ConfigureAwait(false);

        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, childItem.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskIdNew,
            ["session_id"] = childItem.Id,
            ["thread_id"] = threadIdNew,
            ["delivery_id"] = initialDeliveryId,
            ["agent_id"] = definition.Id,
            ["title"] = taskTitle,
            ["surface"] = resolvedSurface == AgentSurface.Gui ? "gui" : "terminal",
            ["isolation"] = isolationKey,
            ["working_directory"] = targetCwd,
            ["status"] = "running",
            // Spawned worktree/read_only/shared work is best-effort; strict confinement is refused before this point.
            ["isolation_enforced"] = false,
        };
        if (worktreeBranch is not null) response["worktree_branch"] = worktreeBranch;
        if (worktreeNote is not null) response["note"] = worktreeNote;
        if (batchId is not null) response["batch_id"] = batchId;
        if (selectedAccount is not null)
        {
            response["account_id"] = selectedAccount.Id;
            response["account_label"] = selectedAccount.Label;
        }
        return ToolOk(response);
    }

    public async Task<JsonObject> SendMessageAsync(string callerItemId, CollabSendRequest request, CancellationToken ct)
    {
        var targetId = request.TargetSessionId;
        var message = request.Message;
        if (string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'target_session_id' and 'message' are required.");
        }
        var threadId = request.ThreadId;
        var title = request.Title;
        var expectReply = request.ExpectReply;
        var maxTurns = request.MaxTurns;

        var sent = await SendMessageInternalAsync(
            callerItemId, targetId, message, threadId, title, expectReply, maxTurns, isDirectUserRelay: false, ct: ct).ConfigureAwait(false);

        if (!sent.Succeeded)
        {
            return ToolError(sent.Error ?? "Message delivery failed.");
        }

        return ToolOk(new JsonObject
        {
            ["thread_id"] = sent.Thread!.ThreadId,
            ["target_session_id"] = targetId,
            ["round"] = sent.Thread.Hops,
            ["max_hops"] = sent.Thread.MaxHops,
            ["status"] = "delivered",
            ["expect_reply"] = expectReply,
        });
    }

    /// <summary>
    /// True when this thread was initiated by a session on this computer (or already has a local task). Its report is
    /// recorded by the local ledger and must never be duplicated into a synthetic <c>remote:</c> task.
    /// </summary>
    private bool IsLocallyOwnedThreadLocked(CollabThreadRecord thread, string responderItemId)
    {
        if (!string.IsNullOrWhiteSpace(thread.InitiatorItemId)
            && !thread.InitiatorItemId.StartsWith("remote:", StringComparison.Ordinal)
            && !string.Equals(thread.InitiatorItemId, "user", StringComparison.Ordinal))
        {
            return true;
        }
        foreach (var task in _ledger.Tasks.Values)
        {
            if (string.Equals(task.ThreadId, thread.ThreadId, StringComparison.Ordinal)
                && string.Equals(task.TargetItemId, responderItemId, StringComparison.Ordinal)
                && !task.CallerItemId.StartsWith("remote:", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static bool CanReopenHostRemoteTask(CollabTaskRecord task, string? deliveryId) =>
        (string.IsNullOrWhiteSpace(deliveryId)
            || !string.Equals(task.ResultDeliveryId, deliveryId, StringComparison.Ordinal))
        && task.Status == CollabTaskStatus.Completed;

    private const string TypedReportRequiresOpenTurn =
        "This turn's delivery is already closed; a typed report needs an open turn or a new follow-up.";

    private static string? ConflictingReplyDeliveryId(string threadId, string? deliveryId, CollabTurnRef? active) =>
        !string.IsNullOrWhiteSpace(deliveryId)
        && active is { HasIdentity: true }
        && string.Equals(active.ThreadId, threadId, StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(active.DeliveryId)
        && !string.Equals(deliveryId, active.DeliveryId, StringComparison.Ordinal)
            ? active.DeliveryId
            : null;

    private string? PrepareNewStructuredReply(string responderItemId, string threadId, string? requestedDeliveryId)
    {
        var bridge = _sessions.Find(responderItemId);
        if (bridge?.ActiveCollabTurn is not { HasIdentity: true } active
            || !string.Equals(active.ThreadId, threadId, StringComparison.Ordinal))
        {
            return null;
        }
        if (ConflictingReplyDeliveryId(threadId, requestedDeliveryId, active) is { } conflictingDeliveryId)
        {
            return $"delivery_id '{requestedDeliveryId}' is not the active turn; the admitted delivery is '{conflictingDeliveryId}'.";
        }
        // A caller-supplied id cannot admit a tracked turn whose prompt did not provide one.
        if (bridge.TracksActiveDelivery && string.IsNullOrWhiteSpace(active.DeliveryId))
        {
            return TypedReportRequiresOpenTurn;
        }

        var deliveryId = !string.IsNullOrWhiteSpace(active.DeliveryId) ? active.DeliveryId : requestedDeliveryId;
        EnsureRemoteThreadForActiveTurn(responderItemId, threadId, active, deliveryId);
        return null;
    }

    /// <summary>
    /// Gives a host GUI turn whose parent lives on another computer a local thread/task to report against. Only the
    /// active turn's exact thread and delivery may be adopted; a locally owned thread, conflicting delivery, or closed
    /// final delivery is never adopted or reopened.
    /// </summary>
    private void EnsureRemoteThreadForActiveTurn(string responderItemId, string threadId, CollabTurnRef active, string? deliveryId)
    {
        var item = _index.FindItem(responderItemId);
        if (item is null) return;

        var callerLabel = active.CallerLabel;
        var callerId = !string.IsNullOrWhiteSpace(callerLabel)
            ? "remote:" + (string.IsNullOrWhiteSpace(active.CallerDevice) ? "unknown" : active.CallerDevice) + ":" + callerLabel
            : "remote:thread:" + threadId;
        lock (_ledger.Gate)
        {
            if (_ledger.Threads.TryGetValue(threadId, out var existingThread))
            {
                if (IsLocallyOwnedThreadLocked(existingThread, responderItemId)) return;
                if (!string.IsNullOrWhiteSpace(deliveryId) && HasFinalReportForDelivery(existingThread, deliveryId))
                {
                    return;
                }
                _ledger.AddThreadParticipant(existingThread, callerId);
            }
            else
            {
                _ledger.Add(new CollabThreadRecord
                {
                    ThreadId = threadId,
                    Title = $"{item.DisplayTitle} · remote delegate",
                    InitiatorItemId = callerId,
                    ParticipantItemIds = [callerId, responderItemId],
                    Hops = 1,
                    MaxHops = _policy.DefaultMaxHops,
                    Messages = [],
                });
            }

            var task = _ledger.Tasks.Values.FirstOrDefault(t =>
                string.Equals(t.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(t.TargetItemId, responderItemId, StringComparison.Ordinal)
                && string.Equals(t.CallerItemId, callerId, StringComparison.Ordinal));
            if (task is null)
            {
                var taskId = !string.IsNullOrWhiteSpace(active.TaskId) && !_ledger.Tasks.ContainsKey(active.TaskId)
                    ? active.TaskId
                    : _ledger.NextId("task");
                task = new CollabTaskRecord
                {
                    TaskId = taskId,
                    CallerItemId = callerId,
                    TargetItemId = responderItemId,
                    TargetAgentId = item.AgentId ?? "terminal",
                    Title = $"{item.DisplayTitle} · remote delegate",
                    Goal = "A delegated turn from another computer.",
                    Isolation = CollabIsolationMode.Shared,
                    ThreadId = threadId,
                    DeliveryId = deliveryId,
                    Status = CollabTaskStatus.Running,
                    LatestActivity = "Remote delegator awaits this turn's report",
                };
                _ledger.Add(task);
            }
            else if (task.IsFinished)
            {
                if (!CanReopenHostRemoteTask(task, deliveryId))
                {
                    return;
                }
                _ledger.SetTaskStatus(task, CollabTaskStatus.Running, "Remote follow-up", result: null);
            }

            var alreadyPending = _ledger.Pending.TryGetValue(responderItemId, out var pending)
                && pending.Any(p => !p.SettledExplicitly
                    && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
                    && (deliveryId is null || string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)));
            var alreadyAnchoredOnOpenTurn = !string.IsNullOrWhiteSpace(deliveryId)
                && (string.Equals(task.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                    || _ledger.FindSettledPendingByDelivery(responderItemId, threadId, deliveryId) is not null);
            if (!alreadyPending && !alreadyAnchoredOnOpenTurn)
            {
                var expectation = new PendingExpectation(
                    task.CallerItemId,
                    task.TaskId,
                    threadId,
                    DateTimeOffset.UtcNow,
                    deliveryId: deliveryId)
                {
                    Accepted = true,
                    AcceptedSeq = _ledger.RecordAcceptedDelivery(responderItemId, threadId),
                    AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
                };
                _ledger.EnqueuePending(responderItemId, expectation);
            }
            if (!string.IsNullOrWhiteSpace(deliveryId)) _ledger.SetTaskOwnerDelivery(task.TaskId, deliveryId);
            _ledger.Touch(task);
            if (_ledger.Threads.TryGetValue(threadId, out var thread)) _ledger.Touch(thread);
        }
    }

    public async Task<JsonObject> ReplyThreadAsync(string callerItemId, CollabReplyRequest request, CancellationToken ct)
    {
        var threadId = request.ThreadId;
        var message = request.Message;
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(message))
        {
            return ToolError("Both 'thread_id' and 'message' are required.");
        }
        if (request.DeliveryId is not null && string.IsNullOrWhiteSpace(request.DeliveryId))
        {
            return ToolError("'delivery_id' must not be blank; omit it to use the open turn or pass an open delivery id.");
        }
        if (request.IdempotencyKey is not null && string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            return ToolError("'idempotency_key' must not be blank; omit it for an unkeyed reply or pass a non-blank key.");
        }

        var status = CollabResults.NormalizeStatus(request.Status);
        // An unrecognised legacy status keeps its old meaning: continue.
        var outcome = CollabResults.NormalizeOutcome(request.Outcome);
        if (!string.IsNullOrWhiteSpace(request.Outcome) && outcome is null)
        {
            return ToolError($"Invalid outcome '{request.Outcome}'. Use 'agreed', 'continue', 'blocked' or 'needs_input'.");
        }
        if (status is null && outcome is null) status = "continue";
        outcome ??= CollabResults.OutcomeFromStatus(status!);
        var expectedStatus = CollabResults.StatusFromOutcome(outcome);
        if (status is not null && !string.Equals(status, expectedStatus, StringComparison.Ordinal))
        {
            return ToolError($"outcome '{outcome}' is not compatible with status '{status}'; omit one or send '{expectedStatus}'.");
        }
        status = expectedStatus;

        // Bound the summary once at the tool boundary so receipt, durable event and thread/task projections match.
        var summary = TruncateBody(
            string.IsNullOrWhiteSpace(request.Summary) ? message.Trim() : request.Summary.Trim(),
            _policy.MaxReplyChars);
        var referenceError = ValidateStructuredReferences(request.Artifacts, "artifacts")
            ?? ValidateStructuredReferences(request.ModifiedFiles, "modified_files");
        if (referenceError is not null) return ToolError(referenceError);
        var artifacts = ExactStructuredReferences(request.Artifacts);
        var modifiedFiles = ExactStructuredReferences(request.ModifiedFiles);
        var pureConversation = request.DeliveryId is null
            && string.IsNullOrWhiteSpace(request.Status)
            && string.IsNullOrWhiteSpace(request.Outcome)
            && string.IsNullOrWhiteSpace(request.Summary)
            && request.Artifacts.Count == 0
            && request.ModifiedFiles.Count == 0;

        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        if (key is not null)
        {
            return await ReplyThreadDurableAsync(
                callerItemId,
                threadId,
                message.Trim(),
                status,
                outcome!,
                summary,
                artifacts,
                modifiedFiles,
                request.DeliveryId,
                key,
                pureConversation,
                ct).ConfigureAwait(false);
        }

        if (!pureConversation && PrepareNewStructuredReply(callerItemId, threadId, request.DeliveryId) is { } preparationError)
        {
            return ToolError(preparationError);
        }

        var result = await RecordReplyAndWakeAsync(
            callerItemId,
            threadId,
            message.Trim(),
            status,
            isImplicitFallback: false,
            outcome: outcome,
            summary: summary,
            artifacts: artifacts,
            modifiedFiles: modifiedFiles,
            explicitDeliveryId: request.DeliveryId,
            pureConversation: pureConversation,
            ct: ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return ToolError(result.Error ?? "Failed to reply to thread.");
        }

        // The local ledger records this reply; the same typed result rides the running turn so a remote mirror can
        // settle its own task with the identical delivery id and references.
        var publishedDeliveryId = result.BoundDeliveryId ?? request.DeliveryId;
        var publication = PublishStructuredReply(callerItemId, threadId, publishedDeliveryId, pureConversation, result);

        var foreignHostReport = result.RecipientItemId?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var mirrorPublished = publication == CollabReportPublication.Published;
        var deliveryState = foreignHostReport
            ? (mirrorPublished ? "awaiting_mirror" : "failed")
            : result.DeliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered => "delivered",
                ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                ReplyDeliveryOutcome.AwaitingMirror => "awaiting_mirror",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                _ => "skipped",
            };
        var recorded = result.BatchReport ? _ledger.Flush() : true;
        var delivered = result.DeliveryOutcome is ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait;
        var payload = new JsonObject
        {
            ["thread_id"] = threadId,
            ["round"] = result.Round,
            ["status"] = status,
            ["recorded"] = recorded,
            ["delivery"] = deliveryState,
            ["delivered_to"] = delivered ? result.RecipientItemId : null,
            ["recipient_session_id"] = result.RecipientItemId,
            ["wakeup_delivered"] = delivered,
            ["reply_id"] = result.MessageId,
            ["delivery_id"] = result.BoundDeliveryId,
            ["outcome"] = result.Outcome,
            ["summary"] = result.Summary,
            ["artifacts"] = ToJsonArray(result.Artifacts),
            ["modified_files"] = ToJsonArray(result.ModifiedFiles),
            ["exit_reason"] = result.ExitReason,
            ["structured_result"] = StructuredResultJson(result.Outcome, result.Summary, result.Artifacts, result.ModifiedFiles),
        };
        if (foreignHostReport)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["local_publication"] = mirrorPublished ? "accepted" : "not_published";
            if (mirrorPublished)
            {
                payload["note"] = "Reply recorded; the originating computer receives it through its mirrored turn. No remote acknowledgment is implied.";
            }
            else
            {
                payload["delivery_error"] = publication == CollabReportPublication.TurnClosed
                    ? "mirror_turn_closed"
                    : "mirror_not_published";
                payload["note"] = publication == CollabReportPublication.TurnClosed
                    ? "Reply recorded in the host ledger, but its GUI turn had already ended; nothing was published to the originating computer. No remote acknowledgment is implied."
                    : "Reply recorded in the host ledger, but no live GUI turn accepted it for publication; nothing was published to the originating computer. No remote acknowledgment is implied.";
            }
        }
        else if (!recorded)
        {
            payload["delivery"] = "failed";
            payload["delivery_error"] = "storage_not_saved";
            payload["retryable"] = true;
            payload["note"] = "The report and batch state could not be saved; no wake was sent. After storage recovers, "
                + "call batch_seal again to persist the report and settle the batch once; do not resend the report.";
        }
        else if (result.StorageFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "Reply recorded in thread, but the batch settlement could not be saved; no wake was sent. "
                + "After storage recovers, call batch_seal again; it will settle the batch once.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Failed)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "Wakeup prompt could not be delivered to the recipient session.";
            payload["note"] = "Reply recorded in thread, but wakeup prompt could not be delivered to the recipient session.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.BatchedPendingSeal)
        {
            payload["note"] = "Reply recorded in thread; the owning batch sends its single aggregate wake when the batch settles.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.QueuedForIdle)
        {
            payload["note"] = "Reply recorded in thread; the batch settled and its single aggregate wake is queued until the owner's terminal turn ends.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.BatchWakeAlreadyTriggered)
        {
            payload["note"] = "Reply recorded in thread; the batch aggregate wake had already been triggered by another settlement call, "
                + "so this call did not dispatch a wake or send a second one.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.RecipientItemId is not null)
        {
            payload["note"] = "Reply recorded in thread; recipient wake-up was skipped by policy.";
        }
        return ToolOk(payload);
    }

    private CollabReportPublication PublishStructuredReply(
        string callerItemId,
        string threadId,
        string? publishedDeliveryId,
        bool pureConversation,
        ReplyRecord result)
    {
        if (pureConversation || string.IsNullOrWhiteSpace(publishedDeliveryId))
        {
            return CollabReportPublication.NotAttempted;
        }
        return _sessions.Find(callerItemId)?.ReportStructuredResult(
            new CollabTurnRef(threadId, null, publishedDeliveryId),
            new AcpStructuredResultMessage
            {
                Outcome = result.Outcome,
                Summary = result.Summary,
                Artifacts = result.Artifacts.Count > 0 ? [.. result.Artifacts] : null,
                ModifiedFiles = result.ModifiedFiles.Count > 0 ? [.. result.ModifiedFiles] : null,
                DeliveryId = publishedDeliveryId,
                ExitReason = result.ExitReason,
            }) ?? CollabReportPublication.NotAttempted;
    }

    private const string ReplyThreadToolName = "reply_thread";

    private sealed record DurableReplyReservation(
        string EventId,
        long Seq,
        string ThreadId,
        string MessageId,
        int Round,
        bool Duplicate,
        string Message,
        string Status,
        string? Outcome,
        string Summary,
        IReadOnlyList<string> Artifacts,
        IReadOnlyList<string> ModifiedFiles,
        string? DeliveryId,
        string? ExitReason,
        string? TaskOwnerCallerId,
        string? TaskOwnerTaskId,
        bool TaskProjectionBlocked,
        bool PureConversation,
        JsonObject Payload);

    /// <summary>
    /// Records an explicit keyed report durably before acknowledging it: the event (and its idempotency key) is flushed
    /// first, then the thread/task projection happens, then any wakeup. A failed first write records nothing and returns
    /// an error. A retried key returns the original event and its stored structured result without appending or waking again.
    /// </summary>
    private async Task<JsonObject> ReplyThreadDurableAsync(
        string callerItemId,
        string threadId,
        string message,
        string status,
        string outcome,
        string summary,
        IReadOnlyList<string> artifacts,
        IReadOnlyList<string> modifiedFiles,
        string? requestedDeliveryId,
        string key,
        bool pureConversation,
        CancellationToken ct)
    {
        var deliveryId = requestedDeliveryId?.Trim();
        var responderBridge = _sessions.Find(callerItemId);

        DurableReplyReservation reservation;
        string? publicationDeferredEventId = null;
        var liveOwnerActive = false;
        lock (_ledger.Gate)
        {
            var existing = _ledger.FindIdempotentEvent(callerItemId, ReplyThreadToolName, key);
            if (existing is null && !pureConversation
                && PrepareNewStructuredReply(callerItemId, threadId, requestedDeliveryId) is { } preparationError)
            {
                return ToolError(preparationError);
            }
            if (!_ledger.Threads.TryGetValue(threadId, out var thread))
            {
                return ToolError($"Unknown collaboration thread '{threadId}'.");
            }
            if (!thread.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal))
            {
                return ToolError($"You are not a participant of thread '{threadId}'.");
            }

            if (existing is not null)
            {
                if (string.Equals(existing.State, "reserving", StringComparison.Ordinal))
                {
                    // The first call with this key has not finished its durable write. Acknowledging it here would be a
                    // false success if that write fails, and mutating the thread here could duplicate it.
                    return ToolError("A report with this idempotency_key is still being saved; retry shortly.");
                }
                if (!string.IsNullOrWhiteSpace(existing.ThreadId)
                    && !string.Equals(existing.ThreadId, threadId, StringComparison.Ordinal))
                {
                    return ToolError($"idempotency_key '{key}' was already used for thread '{existing.ThreadId}'; use a new key for a different thread.");
                }
                var stored = ParseEventPayload(existing.Payload);
                var storedMessage = stored?["message"]?.GetValue<string>() ?? message;
                var durableSummary = stored?["summary"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(durableSummary)) durableSummary = storedMessage;
                liveOwnerActive = _ledger.IsEventPublicationDeferred(existing.EventId);
                reservation = new DurableReplyReservation(
                    existing.EventId,
                    existing.Seq,
                    string.IsNullOrWhiteSpace(existing.ThreadId) ? threadId : existing.ThreadId,
                    stored?["message_id"]?.GetValue<string>() ?? "",
                    stored?["round"]?.GetValue<int>() ?? thread.Hops,
                    Duplicate: true,
                    storedMessage,
                    stored?["status"]?.GetValue<string>() ?? status,
                    stored?["outcome"]?.GetValue<string>(),
                    durableSummary,
                    ParseStringArray(stored, "artifacts"),
                    ParseStringArray(stored, "modified_files"),
                    stored?["delivery_id"]?.GetValue<string>() ?? existing.DeliveryId,
                    stored?["exit_reason"]?.GetValue<string>(),
                    stored?["task_owner"]?.GetValue<string>(),
                    stored?["task_owner_task"]?.GetValue<string>(),
                    stored?["task_projection_blocked"]?.GetValue<bool>() ?? false,
                    stored?["pure_conversation"]?.GetValue<bool>() ?? false,
                    stored ?? []);
            }
            else
            {
                if (_ledger.IsStorePreserved)
                {
                    return ToolError("Could not save the report to the collaboration ledger because the existing store could not be safely read or round-tripped; nothing was recorded.");
                }

                var tracksActiveDelivery = responderBridge is { TracksActiveDelivery: true };
                var activeTurnDeliveryId = responderBridge?.ActiveTurnDeliveryId;
                var runningTasks = _ledger.Tasks.Values
                    .Where(t => t.ThreadId == threadId && t.TargetItemId == callerItemId && !t.IsFinished)
                    .OrderByDescending(t => t.UpdatedSeq)
                    .ToList();
                var admittedDeliveryId = tracksActiveDelivery ? activeTurnDeliveryId : null;
                var admittedOpen = !string.IsNullOrWhiteSpace(admittedDeliveryId)
                    && !HasFinalReportForDelivery(thread, admittedDeliveryId);
                if (!pureConversation && tracksActiveDelivery && !admittedOpen)
                {
                    return ToolError(TypedReportRequiresOpenTurn);
                }

                var taskProjectionBlocked = false;
                string? effectiveDeliveryId = null;
                string? taskOwnerCallerId = null;
                string? taskOwnerTaskId = null;
                string? settledRecipientId = null;

                if (!string.IsNullOrWhiteSpace(deliveryId))
                {
                    if (tracksActiveDelivery
                        && !string.IsNullOrWhiteSpace(admittedDeliveryId)
                        && !string.Equals(deliveryId, admittedDeliveryId, StringComparison.Ordinal))
                    {
                        return ToolError($"delivery_id '{deliveryId}' is not the active turn; the admitted delivery is '{admittedDeliveryId}'.");
                    }
                    if (_ledger.IsDeliveryClaimedByOther(deliveryId))
                    {
                        return ToolError($"delivery_id '{deliveryId}' is already being settled by another report; no reply was recorded.");
                    }
                    var bound = _ledger.FindPendingByDelivery(callerItemId, threadId, deliveryId);
                    if (bound is not null)
                    {
                        effectiveDeliveryId = bound.DeliveryId;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                        settledRecipientId = bound.CallerItemId;
                    }
                    else
                    {
                        var anchored = runningTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, deliveryId, StringComparison.Ordinal));
                        if (anchored is not null)
                        {
                            effectiveDeliveryId = deliveryId;
                            taskOwnerCallerId = anchored.CallerItemId;
                            taskOwnerTaskId = anchored.TaskId;
                            settledRecipientId = anchored.CallerItemId;
                        }
                        else if (_ledger.Tasks.Values.Any(t =>
                                     t.ThreadId == threadId
                                     && t.TargetItemId == callerItemId
                                     && t.IsFinished
                                     && (string.Equals(t.ResultDeliveryId, deliveryId, StringComparison.Ordinal)
                                         || string.Equals(t.DeliveryId, deliveryId, StringComparison.Ordinal))))
                        {
                            return ToolError($"delivery_id '{deliveryId}' was already settled for this turn; a new turn needs a new delivery.");
                        }
                        else if (tracksActiveDelivery
                            && admittedOpen
                            && string.Equals(deliveryId, admittedDeliveryId, StringComparison.Ordinal)
                            && _ledger.FindSettledPendingByDelivery(callerItemId, threadId, deliveryId) is { } prior)
                        {
                            effectiveDeliveryId = deliveryId;
                            taskOwnerCallerId = prior.CallerItemId;
                            taskOwnerTaskId = prior.TaskId;
                            settledRecipientId = prior.CallerItemId;
                        }
                        else
                        {
                            return ToolError($"delivery_id '{deliveryId}' is not an open delivery for this thread; no reply was recorded.");
                        }
                    }
                }
                else if (!pureConversation && tracksActiveDelivery)
                {
                    // Resolve the admitted foreground turn before flushing so later requests cannot be stolen.
                    var pending = _ledger.FindPendingByDelivery(callerItemId, threadId, admittedDeliveryId!);
                    if (pending is not null)
                    {
                        if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId))
                        {
                            taskProjectionBlocked = true;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                        }
                        else
                        {
                            effectiveDeliveryId = pending.DeliveryId;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                            settledRecipientId = pending.CallerItemId;
                        }
                    }
                    else if (_ledger.IsDeliveryClaimedByOther(admittedDeliveryId))
                    {
                        taskProjectionBlocked = true;
                    }
                    else
                    {
                        effectiveDeliveryId = admittedDeliveryId;
                        var prior = _ledger.FindSettledPendingByDelivery(callerItemId, threadId, admittedDeliveryId!);
                        if (prior is not null)
                        {
                            taskOwnerCallerId = prior.CallerItemId;
                            taskOwnerTaskId = prior.TaskId;
                            settledRecipientId = prior.CallerItemId;
                        }
                        else if (runningTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, admittedDeliveryId, StringComparison.Ordinal)) is { } task)
                        {
                            taskOwnerCallerId = task.CallerItemId;
                            taskOwnerTaskId = task.TaskId;
                            settledRecipientId = task.CallerItemId;
                        }
                    }
                }
                else if (!pureConversation && runningTasks.Count == 1)
                {
                    var task = runningTasks[0];
                    var pending = _ledger.FindPendingForTaskOrCaller(callerItemId, threadId, task.TaskId, task.CallerItemId);
                    if (pending is not null)
                    {
                        if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId))
                        {
                            // Another durable writer already holds this turn; persist the blocked decision so neither
                            // this projection nor any replay can finish the claimed task.
                            taskProjectionBlocked = true;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                        }
                        else
                        {
                            effectiveDeliveryId = pending.DeliveryId;
                            taskOwnerCallerId = pending.CallerItemId;
                            taskOwnerTaskId = pending.TaskId;
                            settledRecipientId = pending.CallerItemId;
                        }
                    }
                    else
                    {
                        var anchor = string.IsNullOrWhiteSpace(task.ResultDeliveryId) ? task.DeliveryId : task.ResultDeliveryId;
                        if (!string.IsNullOrWhiteSpace(anchor))
                        {
                            if (_ledger.IsDeliveryClaimedByOther(anchor))
                            {
                                taskProjectionBlocked = true;
                                taskOwnerCallerId = task.CallerItemId;
                                taskOwnerTaskId = task.TaskId;
                            }
                            else
                            {
                                effectiveDeliveryId = anchor;
                                taskOwnerCallerId = task.CallerItemId;
                                taskOwnerTaskId = task.TaskId;
                                settledRecipientId = task.CallerItemId;
                            }
                        }
                    }
                }
                else if (!pureConversation)
                {
                    // Resolve any open turn now, before the flush. A delivery that arrives while this write is pending
                    // belongs to a later request, not to this report.
                    PendingExpectation? bound = null;
                    if (runningTasks.Count > 1)
                    {
                        var runningTaskIds = runningTasks.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
                        bound = _ledger.FindPendingForRunningTasks(callerItemId, threadId, runningTaskIds);
                    }
                    if (bound is null && !string.IsNullOrWhiteSpace(activeTurnDeliveryId))
                    {
                        bound = _ledger.FindPendingByDelivery(callerItemId, threadId, activeTurnDeliveryId);
                    }
                    if (bound is null)
                    {
                        bound = _ledger.FindPendingForExplicitSettlement(callerItemId, threadId, null);
                    }
                    if (bound is not null && _ledger.IsDeliveryClaimedByOther(bound.DeliveryId))
                    {
                        taskProjectionBlocked = true;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                    }
                    else if (bound is not null)
                    {
                        effectiveDeliveryId = bound.DeliveryId;
                        taskOwnerCallerId = bound.CallerItemId;
                        taskOwnerTaskId = bound.TaskId;
                        settledRecipientId = bound.CallerItemId;
                    }
                }

                var recipientId = !string.IsNullOrWhiteSpace(settledRecipientId)
                    && !string.Equals(settledRecipientId, callerItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(settledRecipientId, StringComparer.Ordinal)
                        ? settledRecipientId
                        : ResolveReplyRecipientLocked(thread, callerItemId);
                var messageId = _ledger.NextId("msg");
                var round = thread.Hops + 1;
                var exitReason = CollabResults.ExitReasonForOutcome(outcome);
                var eventPayload = new JsonObject
                {
                    ["message"] = message,
                    ["status"] = status,
                    ["round"] = round,
                    ["message_id"] = messageId,
                    ["recipient"] = recipientId,
                    ["outcome"] = outcome,
                    ["summary"] = summary,
                    ["artifacts"] = ToJsonArray(artifacts),
                    ["modified_files"] = ToJsonArray(modifiedFiles),
                    ["delivery_id"] = effectiveDeliveryId,
                    ["exit_reason"] = exitReason,
                    ["task_owner"] = taskOwnerCallerId,
                    ["task_owner_task"] = taskOwnerTaskId,
                    ["task_projection_blocked"] = taskProjectionBlocked ? true : null,
                    ["pure_conversation"] = pureConversation ? true : null,
                };
                CollabInboxEvent created;
                try
                {
                    created = _ledger.AppendEvent(
                        recipientId ?? callerItemId,
                        callerItemId,
                        "report",
                        threadId,
                        taskId: taskOwnerTaskId,
                        deliveryId: effectiveDeliveryId,
                        // "reserving" is not an acknowledgement: a concurrent retry must wait until the flush succeeds.
                        state: "reserving",
                        payload: eventPayload.ToJsonString(),
                        tool: ReplyThreadToolName,
                        idempotencyKey: key);
                }
                catch (InvalidOperationException ex)
                {
                    return ToolError(ex.Message);
                }
                if (!_ledger.TryClaimDelivery(created.EventId, effectiveDeliveryId))
                {
                    _ledger.RemoveEvent(created.EventId);
                    return ToolError($"delivery_id '{effectiveDeliveryId}' is already being settled by another report; no reply was recorded.");
                }
                _ledger.DeferEventPublication(created.EventId);
                publicationDeferredEventId = created.EventId;
                reservation = new DurableReplyReservation(
                    created.EventId,
                    created.Seq,
                    threadId,
                    messageId,
                    round,
                    Duplicate: false,
                    message,
                    status,
                    outcome,
                    summary,
                    artifacts,
                    modifiedFiles,
                    effectiveDeliveryId,
                    exitReason,
                    taskOwnerCallerId,
                    taskOwnerTaskId,
                    taskProjectionBlocked,
                    pureConversation,
                    eventPayload);
            }
        }

        // A live writer still owns this event's projection and wake/mirror delivery; return the deduplicated receipt
        // without stealing projection, releasing its delivery claim, or dispatching a second notification.
        if (reservation.Duplicate && liveOwnerActive)
        {
            return BuildDurableReplyReplay(reservation, reservation.Round);
        }

        // A replay for an earlier delivery must leave the newer turn untouched, including when the original event
        // reached disk before its thread projection did.
        if (reservation.Duplicate
            && ConflictingReplyDeliveryId(reservation.ThreadId, reservation.DeliveryId, responderBridge?.ActiveCollabTurn) is not null)
        {
            return BuildDurableReplyReplay(reservation, reservation.Round);
        }

        var recipientBeforeProjection = reservation.Payload["recipient"]?.GetValue<string>()?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var releasePublicationAfterMirror = publicationDeferredEventId is not null && recipientBeforeProjection;
        var recordReplyCompleted = false;
        ReplyRecord result;
        try
        {
            if (!reservation.Duplicate)
            {
                if (!_ledger.Flush())
                {
                    lock (_ledger.Gate) { _ledger.RemoveEvent(reservation.EventId); }
                    return ToolError("Could not save the report to the collaboration ledger; nothing was recorded. Retry with the same idempotency_key.");
                }
                lock (_ledger.Gate) { _ledger.TrySetEventState(reservation.EventId, "recorded"); }
            }

            result = await RecordReplyAndWakeAsync(
                callerItemId,
                reservation.ThreadId,
                reservation.Message,
                reservation.Status,
                isImplicitFallback: false,
                outcome: reservation.Outcome,
                summary: reservation.Summary,
                artifacts: reservation.Artifacts,
                modifiedFiles: reservation.ModifiedFiles,
                resolvedDeliveryId: reservation.DeliveryId,
                settlementResolved: true,
                linkedCallerItemId: reservation.TaskOwnerCallerId,
                linkedTaskId: reservation.TaskOwnerTaskId,
                recipientOverride: reservation.Payload["recipient"]?.GetValue<string>(),
                pureConversation: reservation.PureConversation,
                taskProjectionBlocked: reservation.TaskProjectionBlocked,
                durableEventId: reservation.EventId,
                messageId: string.IsNullOrWhiteSpace(reservation.MessageId) ? null : reservation.MessageId,
                reservedRound: reservation.Round,
                dispatch: !reservation.Duplicate,
                deferDurableDeliveryState: recipientBeforeProjection,
                ct: ct).ConfigureAwait(false);
            recordReplyCompleted = true;
        }
        finally
        {
            if (publicationDeferredEventId is not null && (!releasePublicationAfterMirror || !recordReplyCompleted))
            {
                FinishDurableEventPublication(publicationDeferredEventId);
            }
        }
        if (!result.Succeeded)
        {
            if (publicationDeferredEventId is not null && releasePublicationAfterMirror)
            {
                FinishDurableEventPublication(publicationDeferredEventId);
            }
            return ToolError(result.Error ?? "Failed to reply to thread.");
        }

        var recipient = reservation.Payload["recipient"]?.GetValue<string>();
        var storedOutcome = reservation.Outcome;
        var storedSummary = reservation.Summary;
        var structuredResult = StructuredResultJson(storedOutcome, storedSummary, reservation.Artifacts, reservation.ModifiedFiles);
        var foreignHostReport = recipient?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var publishedDeliveryId = result.BoundDeliveryId ?? reservation.DeliveryId;
        (CollabReportPublication Publication, bool MirrorPublished, string DeliveryState, string PublicationError, string LocalPublication) PublishAndPersistMirrorOutcome()
        {
            var mirrorPublicationAllowed = !foreignHostReport || result.DeliveryOutcome == ReplyDeliveryOutcome.AwaitingMirror;
            var attemptedPublication = reservation.Duplicate || !mirrorPublicationAllowed
                ? CollabReportPublication.NotAttempted
                : PublishStructuredReply(callerItemId, reservation.ThreadId, publishedDeliveryId, pureConversation: false, result);
            var published = attemptedPublication == CollabReportPublication.Published;
            var state = foreignHostReport && result.DeliveryOutcome == ReplyDeliveryOutcome.AwaitingMirror
                ? (published ? "awaiting_mirror" : "failed")
                : result.DeliveryOutcome switch
                {
                    ReplyDeliveryOutcome.Delivered => "delivered",
                    ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                    ReplyDeliveryOutcome.AwaitingMirror => "awaiting_mirror",
                    ReplyDeliveryOutcome.Failed => "failed",
                    ReplyDeliveryOutcome.Ambiguous => "ambiguous",
                    ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                    ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                    _ => "skipped",
                };
            var error = attemptedPublication == CollabReportPublication.TurnClosed
                ? "mirror_turn_closed"
                : attemptedPublication == CollabReportPublication.NotAttempted && result.DeliveryError is not null
                    ? result.DeliveryError
                    : "mirror_not_published";
            var localPublication = published ? "accepted" : "not_published";
            if (!reservation.Duplicate && foreignHostReport)
            {
                var outcomePersisted = SetDurableEventState(
                    reservation.EventId,
                    state == "failed" ? "failed" : "skipped",
                    state,
                    localPublication,
                    published ? null : error);
                if (!outcomePersisted)
                {
                    state = "ambiguous";
                    error = "mirror_outcome_not_saved";
                    localPublication = "unknown";
                    SetDurableEventState(reservation.EventId, "ambiguous", state, localPublication, error);
                }
            }
            return (attemptedPublication, published, state, error, localPublication);
        }

        var mirrorOutcome = releasePublicationAfterMirror
            ? PublishAndPersistMirrorOutcomeWithRelease()
            : PublishAndPersistMirrorOutcome();
        var publication = mirrorOutcome.Publication;
        var mirrorPublished = mirrorOutcome.MirrorPublished;
        var deliveryState = mirrorOutcome.DeliveryState;
        var publicationError = mirrorOutcome.PublicationError;
        var localPublication = mirrorOutcome.LocalPublication;

        (CollabReportPublication Publication, bool MirrorPublished, string DeliveryState, string PublicationError, string LocalPublication) PublishAndPersistMirrorOutcomeWithRelease()
        {
            try
            {
                return PublishAndPersistMirrorOutcome();
            }
            finally
            {
                if (publicationDeferredEventId is not null)
                {
                    FinishDurableEventPublication(publicationDeferredEventId);
                }
            }
        }
        if (reservation.Duplicate)
        {
            // A duplicate may recover a projection lost in the crash window, but it never dispatches a wakeup.
            _ledger.Flush();
            return BuildDurableReplyReplay(reservation, result.Round);
        }
        var delivered = result.DeliveryOutcome is ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait;
        var payload = new JsonObject
        {
            ["thread_id"] = reservation.ThreadId,
            ["round"] = result.Round,
            ["status"] = reservation.Status,
            ["recorded"] = true,
            ["deduplicated"] = false,
            ["event_id"] = reservation.EventId,
            ["seq"] = reservation.Seq,
            ["delivery"] = deliveryState,
            ["delivered_to"] = delivered ? result.RecipientItemId : null,
            ["recipient_session_id"] = result.RecipientItemId,
            ["wakeup_delivered"] = delivered,
            ["reply_id"] = result.MessageId ?? reservation.MessageId,
            ["delivery_id"] = result.BoundDeliveryId,
            ["outcome"] = storedOutcome,
            ["summary"] = storedSummary,
            ["artifacts"] = ToJsonArray(reservation.Artifacts),
            ["modified_files"] = ToJsonArray(reservation.ModifiedFiles),
            ["exit_reason"] = reservation.ExitReason,
            ["structured_result"] = structuredResult,
        };
        if (foreignHostReport)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["local_publication"] = localPublication;
            if (deliveryState == "ambiguous")
            {
                payload["delivery_error"] = publicationError;
                payload["note"] = "Reply recorded durably, but the mirror publication outcome could not be durably confirmed; do not resend it as a new report. The parent can read the recorded thread state with await_events.";
            }
            else if (mirrorPublished)
            {
                payload["note"] = "Reply recorded durably; the originating computer receives it through its mirrored turn. No remote acknowledgment is implied.";
            }
            else
            {
                payload["delivery_error"] = publicationError;
                payload["note"] = publicationError == "dispatch_marker_not_saved"
                    ? "Reply recorded durably; mirror publication was not attempted because its dispatch marker could not be saved. The parent can read the recorded thread state with await_events."
                    : publication == CollabReportPublication.TurnClosed
                        ? "Reply recorded durably in the host ledger, but its GUI turn had already ended; nothing was published to the originating computer. No remote acknowledgment is implied."
                        : "Reply recorded durably in the host ledger, but no live GUI turn accepted it for publication; nothing was published to the originating computer. No remote acknowledgment is implied.";
            }
        }
        else if (result.StorageFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "Reply recorded durably, but the batch settlement could not be saved; no wake was sent. "
                + "After storage recovers, call batch_seal again; it will settle the batch once.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Ambiguous)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "delivery_outcome_not_saved";
            payload["note"] = "Reply recorded durably, but the wakeup delivery outcome could not be durably confirmed; do not resend it as a new report. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Failed)
        {
            payload["recipient_id"] = result.RecipientItemId;
            payload["delivery_error"] = result.DeliveryError ?? "Wakeup prompt could not be delivered to the recipient session.";
            payload["note"] = "Reply recorded durably, but the wakeup prompt could not be delivered to the recipient session.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.BatchedPendingSeal)
        {
            payload["note"] = "Reply recorded durably; the owning batch sends its single aggregate wake when the batch settles.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.QueuedForIdle)
        {
            payload["note"] = "Reply recorded durably; the batch settled and its single aggregate wake is queued until the owner's terminal turn ends.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.BatchWakeAlreadyTriggered)
        {
            payload["note"] = "Reply recorded durably; the batch aggregate wake had already been triggered by another settlement call, "
                + "so this call did not dispatch a wake or send a second one. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryError == "dispatch_marker_not_saved")
        {
            payload["note"] = "Reply recorded durably; the wakeup was not attempted because its dispatch marker could not be saved. The parent can read the recorded thread state with await_events.";
        }
        else if (result.DeliveryOutcome == ReplyDeliveryOutcome.Skipped && result.RecipientItemId is not null)
        {
            payload["note"] = "Reply recorded durably; recipient wake-up was skipped by policy. The parent can read the recorded thread state with await_events.";
        }
        return ToolOk(payload);
    }

    private JsonObject BuildDurableReplyReplay(DurableReplyReservation reservation, int round)
    {
        var recipient = reservation.Payload["recipient"]?.GetValue<string>();
        var foreignHostReport = recipient?.StartsWith("remote:", StringComparison.Ordinal) == true;
        var (state, storedPayload, liveOwnerActive) = ReadEventStateAndPayload(reservation.EventId);
        var effectiveState = state ?? "recorded";
        var eventPayload = storedPayload ?? reservation.Payload;
        var inFlightBeforeDispatch = liveOwnerActive
            && string.Equals(effectiveState, "recorded", StringComparison.Ordinal)
            && eventPayload?["delivery"]?.GetValue<string>() is not ("batched_pending_seal" or "queued_for_idle");
        var delivery = inFlightBeforeDispatch
            ? "ambiguous"
            : DeliveryStateFromEvent(effectiveState, eventPayload);
        var duplicateDelivered = delivery is "delivered" or "delivered_via_await";
        var duplicate = new JsonObject
        {
            ["thread_id"] = reservation.ThreadId,
            ["round"] = round,
            ["status"] = reservation.Status,
            ["recorded"] = true,
            ["deduplicated"] = true,
            ["event_id"] = reservation.EventId,
            ["seq"] = reservation.Seq,
            ["delivery"] = delivery,
            ["delivered_to"] = duplicateDelivered ? recipient : null,
            ["recipient_session_id"] = recipient,
            ["wakeup_delivered"] = duplicateDelivered,
            ["reply_id"] = reservation.MessageId,
            ["delivery_id"] = reservation.DeliveryId,
            ["outcome"] = reservation.Outcome,
            ["summary"] = reservation.Summary,
            ["artifacts"] = ToJsonArray(reservation.Artifacts),
            ["modified_files"] = ToJsonArray(reservation.ModifiedFiles),
            ["exit_reason"] = reservation.ExitReason,
            ["structured_result"] = StructuredResultJson(reservation.Outcome, reservation.Summary, reservation.Artifacts, reservation.ModifiedFiles),
        };
        if (foreignHostReport)
        {
            duplicate["recipient_id"] = recipient;
            duplicate["local_publication"] = eventPayload?["local_publication"]?.GetValue<string>()
                ?? (delivery == "ambiguous" ? "unknown" : "not_published");
        }
        duplicate["note"] = effectiveState switch
        {
            "ambiguous" or "dispatching" => foreignHostReport
                ? "The original report was recorded and mirror publication may have completed when the app stopped; its outcome is unconfirmed and it was not resent. The parent can read the recorded thread state with await_events."
                : "The original report was recorded and a wakeup was in flight when the app stopped; its outcome is unconfirmed and it was not resent. The parent can read the recorded thread state with await_events.",
            "recorded" when delivery == "queued_for_idle" => "Duplicate report (same idempotency_key): the original event was returned; the batch aggregate wake remains the only wake and no second one was sent.",
            "recorded" when delivery == "batched_pending_seal" => "Duplicate report (same idempotency_key): the original event was returned; the owning batch still controls the wake and no second one was sent.",
            "recorded" when inFlightBeforeDispatch => foreignHostReport
                ? "Duplicate report (same idempotency_key): the original report is recorded and mirror publication is still in flight; it was not resent. The parent can read the recorded thread state with await_events."
                : "Duplicate report (same idempotency_key): the original report is recorded and its projection and delivery are still in flight; it was not resent. The parent can read the recorded thread state with await_events.",
            "recorded" => foreignHostReport
                ? "The original report is recorded but mirror publication was never attempted; it was not resent. The parent can read the recorded thread state with await_events."
                : "The original report is recorded but no wakeup was ever dispatched; it was not resent. The parent can read the recorded thread state with await_events.",
            _ => "Duplicate report (same idempotency_key): the original event was returned; no second message or wakeup was sent.",
        };
        return ToolOk(duplicate);
    }

    private static IReadOnlyList<string> ParseStringArray(JsonObject? payload, string key)
    {
        if (payload?[key] is not JsonArray arr) return [];
        var values = new List<string>();
        foreach (var item in arr)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            {
                values.Add(text);
            }
        }
        return values;
    }

    private static JsonObject? ParseEventPayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;
        try
        {
            return JsonNode.Parse(payload) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private (string? State, JsonObject? Payload, bool LiveOwnerActive) ReadEventStateAndPayload(string eventId)
    {
        lock (_ledger.Gate)
        {
            var found = _ledger.FindEvent(eventId);
            var liveOwner = _ledger.IsEventPublicationDeferred(eventId);
            return found is null ? (null, null, false) : (found.State, ParseEventPayload(found.Payload), liveOwner);
        }
    }

    private void UpdateDurableEventPayloadLocked(string eventId, Action<JsonObject> mutate)
    {
        if (_ledger.FindEvent(eventId) is not { } existing) return;
        var payload = ParseEventPayload(existing.Payload) ?? new JsonObject();
        mutate(payload);
        _ledger.TrySetEventState(eventId, existing.State, payload.ToJsonString());
    }

    private bool SetDurableEventState(
        string eventId,
        string state,
        string? delivery = null,
        string? localPublication = null,
        string? deliveryError = null)
    {
        lock (_ledger.Gate)
        {
            string? updatedPayload = null;
            if ((!string.IsNullOrWhiteSpace(delivery) || !string.IsNullOrWhiteSpace(localPublication) || !string.IsNullOrWhiteSpace(deliveryError))
                && _ledger.FindEvent(eventId) is { } existing)
            {
                var payload = ParseEventPayload(existing.Payload) ?? new JsonObject();
                if (!string.IsNullOrWhiteSpace(delivery)) payload["delivery"] = delivery;
                if (!string.IsNullOrWhiteSpace(localPublication)) payload["local_publication"] = localPublication;
                if (!string.IsNullOrWhiteSpace(deliveryError)) payload["delivery_error"] = deliveryError;
                updatedPayload = payload.ToJsonString();
            }
            _ledger.TrySetEventState(eventId, state, updatedPayload);
        }
        return _ledger.Flush();
    }

    private void FinishDurableEventPublication(string eventId)
    {
        var madeAmbiguous = false;
        lock (_ledger.Gate)
        {
            if (_ledger.FindEvent(eventId) is { } existing
                && string.Equals(existing.State, "dispatching", StringComparison.Ordinal))
            {
                _ledger.TrySetEventState(eventId, "ambiguous");
                madeAmbiguous = true;
            }
            _ledger.ReleaseDeliveryClaim(eventId);
            _ledger.ReleaseEventPublication(eventId);
        }
        if (madeAmbiguous) _ledger.Flush();
    }

    private static string DeliveryStateFromEvent(string state, JsonObject? payload = null) => state switch
    {
        "delivered" => string.Equals(payload?["delivery"]?.GetValue<string>(), "delivered_via_await", StringComparison.Ordinal)
            ? "delivered_via_await"
            : "delivered",
        "delivered_via_await" => "delivered_via_await",
        "failed" => "failed",
        "ambiguous" or "dispatching" => "ambiguous",
        "skipped" => string.Equals(payload?["delivery"]?.GetValue<string>(), "awaiting_mirror", StringComparison.Ordinal)
            ? "awaiting_mirror"
            : "skipped",
        "recorded" => payload?["delivery"]?.GetValue<string>() is "batched_pending_seal" or "queued_for_idle"
            ? payload["delivery"]!.GetValue<string>()
            : "skipped",
        _ => "skipped",
    };

    public async Task<JsonObject> AwaitEventsAsync(
        string callerItemId,
        IReadOnlyCollection<string> ids,
        int timeoutSeconds,
        CancellationToken ct,
        long? afterSeq = null)
    {
        if (afterSeq is { } cursor)
        {
            return ReadDurableEvents(callerItemId, ids, Math.Max(0, cursor));
        }

        var watched = new HashSet<string>(ids, StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);

        while (true)
        {
            EventWaiter? waiter = null;
            AwaitSnapshot snap;
            lock (_ledger.Gate)
            {
                snap = BuildAwaitSnapshotLocked(callerItemId, watched);
                var done = snap.HasUpdate || !snap.HasPending || DateTimeOffset.UtcNow >= deadline;
                if (done)
                {
                    _ledger.MarkSeen(callerItemId, snap.Reported);
                }
                else
                {
                    // Registered under the same lock as the snapshot, so no change can slip in between.
                    waiter = new EventWaiter(
                        callerItemId,
                        watched,
                        new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                        ct);
                    _ledger.Waiters.Add(waiter);
                }
            }

            if (waiter is null)
            {
                return FinishAwait(callerItemId, snap);
            }

            try
            {
                var remaining = deadline - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero)
                {
                    await waiter.Tcs.Task.WaitAsync(remaining, ct).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                // Fall through: the next loop iteration takes a final snapshot past the deadline and returns it.
            }
            finally
            {
                lock (_ledger.Gate) { _ledger.Waiters.Remove(waiter); }
            }
        }
    }

    private JsonObject FinishAwait(string callerItemId, AwaitSnapshot snap)
    {
        if (snap.HasUpdate)
        {
            CancelConsumedWakeups(callerItemId, snap.ObservedThreadSeqs, snap.ObservedTaskSeqs);
        }
        if (!snap.HasUpdate && !snap.HasPending)
        {
            snap.Payload["note"] = "Nothing is pending for this session: no delegated task is still running and no thread awaits a reply.";
        }
        return ToolOk(snap.Payload);
    }

    private sealed record AwaitSnapshot(
        JsonObject Payload,
        bool HasUpdate,
        bool HasPending,
        List<(string Id, long Seq)> Reported,
        Dictionary<string, long> ObservedThreadSeqs,
        Dictionary<string, long> ObservedTaskSeqs);

    private const int MaxEventsPerRead = 200;

    private sealed record DurableEventSnapshot(
        string EventId,
        long Seq,
        string Kind,
        string State,
        string OwnerItemId,
        string? ActorItemId,
        DateTimeOffset At,
        string? ThreadId,
        string? TaskId,
        string? DeliveryId,
        string? Payload);

    /// <summary>
    /// The opt-in cursor view of await_events: durable events owned by <paramref name="callerItemId"/> with a sequence
    /// after <paramref name="afterSeq"/>. It never waits, never marks the legacy seen state and never consumes a wakeup,
    /// so a fresh session can recover reports recorded before a restart. IDs of other sessions are reported as unknown.
    /// </summary>
    private JsonObject ReadDurableEvents(string callerItemId, IReadOnlyCollection<string> ids, long afterSeq)
    {
        var watched = new HashSet<string>(ids, StringComparer.Ordinal);
        List<DurableEventSnapshot> events;
        List<string> unknown;
        bool storePreserved;
        bool futureVersion;
        lock (_ledger.Gate)
        {
            storePreserved = _ledger.IsStorePreserved;
            futureVersion = _ledger.HasUnsupportedFutureDocument;
            if (storePreserved)
            {
                events = [];
                unknown = [];
            }
            else
            {
                var known = new HashSet<string>(StringComparer.Ordinal);
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal)) known.Add(task.TaskId);
                }
                foreach (var thread in _ledger.Threads.Values)
                {
                    if (thread.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal)) known.Add(thread.ThreadId);
                }
                foreach (var e in _ledger.Inbox)
                {
                    if (!string.Equals(e.OwnerItemId, callerItemId, StringComparison.Ordinal)
                        || string.Equals(e.State, "reserving", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(e.ThreadId)) known.Add(e.ThreadId);
                    if (!string.IsNullOrWhiteSpace(e.TaskId)
                        && (!_ledger.Tasks.TryGetValue(e.TaskId, out var ownedTask)
                            || string.Equals(ownedTask.CallerItemId, callerItemId, StringComparison.Ordinal)))
                    {
                        known.Add(e.TaskId);
                    }
                }
                unknown = ids.Where(id => !known.Contains(id)).Distinct(StringComparer.Ordinal).ToList();

                List<CollabInboxEvent> rawEvents;
                if (watched.Count == 0)
                {
                    rawEvents = _ledger.ReadEventsAfter(callerItemId, afterSeq, MaxEventsPerRead, filterIds: null);
                }
                else
                {
                    var allowedFilter = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var id in watched)
                    {
                        if (known.Contains(id)) allowedFilter.Add(id);
                    }
                    rawEvents = allowedFilter.Count == 0
                        ? []
                        : _ledger.ReadEventsAfter(callerItemId, afterSeq, MaxEventsPerRead, allowedFilter);
                }

                events = new List<DurableEventSnapshot>(rawEvents.Count);
                foreach (var e in rawEvents)
                {
                    // Guard against disclosing an unrelated caller's task id if a 3-party thread race tagged one.
                    var visibleTaskId = !string.IsNullOrWhiteSpace(e.TaskId)
                        && (!_ledger.Tasks.TryGetValue(e.TaskId, out var linkedTask)
                            || string.Equals(linkedTask.CallerItemId, callerItemId, StringComparison.Ordinal)
                            || string.Equals(linkedTask.TargetItemId, callerItemId, StringComparison.Ordinal))
                        ? e.TaskId
                        : null;
                    events.Add(new DurableEventSnapshot(
                        e.EventId,
                        e.Seq,
                        e.Kind,
                        e.State,
                        e.OwnerItemId,
                        e.ActorItemId,
                        e.At,
                        e.ThreadId,
                        visibleTaskId,
                        e.DeliveryId,
                        e.Payload));
                }
            }
        }

        if (storePreserved)
        {
            return ToolError(futureVersion
                ? "The collaboration ledger on disk was written by a newer app version and was not read; this inbox is unavailable, not empty. Upgrade Octopus to read it."
                : "The collaboration ledger on disk could not be safely read or round-tripped; this inbox is unavailable, not empty.");
        }

        var eventsArray = new JsonArray();
        var cursor = afterSeq;
        foreach (var e in events)
        {
            var item = new JsonObject
            {
                ["event_id"] = e.EventId,
                ["seq"] = e.Seq,
                ["kind"] = e.Kind,
                ["state"] = e.State,
                ["owner_session_id"] = e.OwnerItemId,
                ["actor_session_id"] = e.ActorItemId,
                ["at"] = e.At,
            };
            if (!string.IsNullOrWhiteSpace(e.ThreadId)) item["thread_id"] = e.ThreadId;
            if (!string.IsNullOrWhiteSpace(e.TaskId)) item["task_id"] = e.TaskId;
            if (!string.IsNullOrWhiteSpace(e.DeliveryId)) item["delivery_id"] = e.DeliveryId;
            if (ParsePublicEventPayload(e.Payload) is { } payload) item["payload"] = payload;
            else if (!string.IsNullOrWhiteSpace(e.Payload)) item["payload"] = e.Payload;
            eventsArray.Add((JsonNode)item);
            if (e.Seq > cursor) cursor = e.Seq;
        }

        var result = new JsonObject
        {
            ["events"] = eventsArray,
            ["cursor"] = cursor,
        };
        if (events.Count == 0) result["note"] = "No durable events after this cursor for this session.";
        if (unknown.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var id in unknown) arr.Add((JsonNode)JsonValue.Create(id));
            result["unknown_ids"] = arr;
        }
        return ToolOk(result);
    }

    private static JsonObject? ParsePublicEventPayload(string? payload)
    {
        var parsed = ParseEventPayload(payload);
        if (parsed is null) return null;
        parsed.Remove("task_owner");
        parsed.Remove("task_owner_task");
        parsed.Remove("task_projection_blocked");
        parsed.Remove("pure_conversation");
        return parsed;
    }

    /// <summary>
    /// Builds the await_events view for <paramref name="callerItemId"/>. A task or thread counts as an update only when it
    /// changed since this caller last saw it, so finished work is reported once instead of on every later call. Finished,
    /// already-seen items are omitted unless named in <paramref name="filterIds"/>.
    /// </summary>
    private AwaitSnapshot BuildAwaitSnapshotLocked(string callerItemId, HashSet<string> filterIds)
    {
        var seen = _ledger.Seen.GetValueOrDefault(callerItemId);
        var hasUpdate = false;
        var hasPending = false;
        List<(string, long)> reported = [];
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        var tasksArr = new JsonArray();
        var threadsArr = new JsonArray();

        foreach (var t in _ledger.Tasks.Values.OrderBy(t => t.CreatedAt))
        {
            if (t.CallerItemId != callerItemId) continue;
            var explicitlyNamed = filterIds.Contains(t.TaskId) || (t.ThreadId is not null && filterIds.Contains(t.ThreadId));
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (filterIds.Contains(t.TaskId)) matchedIds.Add(t.TaskId);

            var isNew = t.UpdatedSeq > (seen?.GetValueOrDefault(t.TaskId) ?? 0);
            if (!t.IsFinished)
            {
                hasPending = true;
                // An explicit needs_input report keeps the task open; a task-only waiter must still see it now.
                if (isNew && t.Outcome is not null)
                {
                    hasUpdate = true;
                    observedTasks[t.TaskId] = t.UpdatedSeq;
                    if (t.ThreadId is { Length: > 0 } pendingTid && _ledger.Threads.TryGetValue(pendingTid, out var pendingThread))
                    {
                        observedThreads[pendingTid] = Math.Max(observedThreads.GetValueOrDefault(pendingTid), pendingThread.UpdatedSeq);
                    }
                }
            }
            else if (isNew)
            {
                hasUpdate = true;
                observedTasks[t.TaskId] = t.UpdatedSeq;
                if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                {
                    observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                }
            }
            if (!explicitlyNamed && t.IsFinished && !isNew) continue;

            reported.Add((t.TaskId, t.UpdatedSeq));
            var taskPayload = new JsonObject
            {
                ["task_id"] = t.TaskId,
                ["session_id"] = t.TargetItemId,
                ["agent_id"] = t.TargetAgentId,
                ["title"] = t.Title,
                ["status"] = t.Status.ToString().ToLowerInvariant(),
                ["new"] = isNew,
                ["latest_activity"] = t.LatestActivity,
                ["result"] = t.ResultSummary,
                ["delivery_id"] = t.DeliveryId,
                ["result_delivery_id"] = t.ResultDeliveryId,
                ["outcome"] = t.Outcome,
                ["exit_reason"] = t.ExitReason,
                ["artifacts"] = t.Artifacts.Count > 0 ? ToJsonArray(t.Artifacts) : null,
                ["modified_files"] = t.ModifiedFiles.Count > 0 ? ToJsonArray(t.ModifiedFiles) : null,
                ["account_id"] = t.AccountId,
            };
            // A structured result is report content: an outcome, exact references, or the two conservative
            // attribution values. A transport stop (connect_failed, max_tokens, cancelled_by_user, ...) is a
            // disposition on its own and must not be projected as one.
            if (t.Outcome is not null || t.Artifacts.Count > 0 || t.ModifiedFiles.Count > 0
                || t.ExitReason is CollabResults.TentativeImplicitReport or CollabResults.AmbiguousTerminalOutput)
            {
                taskPayload["structured_result"] = StructuredResultJson(
                    t.Outcome,
                    t.ReportedSummary ?? t.ResultSummary ?? "",
                    t.Artifacts,
                    t.ModifiedFiles);
            }
            tasksArr.Add((JsonNode)taskPayload);
        }

        foreach (var th in _ledger.Threads.Values.OrderBy(th => th.UpdatedAt))
        {
            if (!th.ParticipantItemIds.Contains(callerItemId, StringComparer.Ordinal)) continue;
            var explicitlyNamed = filterIds.Contains(th.ThreadId);
            if (filterIds.Count > 0 && !explicitlyNamed) continue;
            if (explicitlyNamed) matchedIds.Add(th.ThreadId);

            var latest = th.Messages.LastOrDefault();
            var isNew = th.UpdatedSeq > (seen?.GetValueOrDefault(th.ThreadId) ?? 0);
            if (isNew && latest is not null && latest.FromItemId != callerItemId)
            {
                hasUpdate = true;
                observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
            }
            // Still waiting on the other side: the caller spoke last and the thread is open.
            if (!th.IsClosed && latest?.FromItemId == callerItemId) hasPending = true;
            if (!explicitlyNamed && !isNew && (th.IsClosed || latest?.FromItemId != callerItemId)) continue;

            reported.Add((th.ThreadId, th.UpdatedSeq));
            var threadPayload = new JsonObject
            {
                ["thread_id"] = th.ThreadId,
                ["title"] = th.Title,
                ["status"] = th.StatusKey,
                ["new"] = isNew,
                ["hops"] = th.Hops,
                ["max_hops"] = th.MaxHops,
                ["latest_from"] = latest?.FromLabel,
                ["latest_message"] = latest?.Text,
                ["delivery_id"] = latest?.DeliveryId,
                ["exit_reason"] = latest?.ExitReason,
            };
            if (latest is not null
                && (latest.Outcome is not null || latest.Artifacts.Count > 0 || latest.ModifiedFiles.Count > 0
                    || latest.ExitReason is CollabResults.TentativeImplicitReport or CollabResults.AmbiguousTerminalOutput))
            {
                threadPayload["structured_result"] = StructuredResultJson(
                    latest.Outcome,
                    latest.Summary ?? latest.Text,
                    latest.Artifacts,
                    latest.ModifiedFiles);
            }
            threadsArr.Add((JsonNode)threadPayload);
        }

        var payload = new JsonObject
        {
            ["tasks"] = tasksArr,
            ["threads"] = threadsArr,
        };
        // A task id from before a restart that was pruned, or a typo: say so rather than waiting on it forever.
        var unknown = filterIds.Where(id => !matchedIds.Contains(id) && !_ledger.Tasks.Values.Any(t => t.ThreadId == id)).ToList();
        if (unknown.Count > 0)
        {
            var arr = new JsonArray();
            foreach (var id in unknown) arr.Add((JsonNode)JsonValue.Create(id));
            payload["unknown_ids"] = arr;
        }
        return new AwaitSnapshot(payload, hasUpdate, hasPending, reported, observedThreads, observedTasks);
    }

    public async Task<JsonObject> CancelDelegatedTaskAsync(string callerItemId, string taskId, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return ToolError("task_id is required.");
        }
        CollabTaskStatus status;
        lock (_ledger.Gate)
        {
            if (!_ledger.Tasks.TryGetValue(taskId, out var task))
            {
                return ToolError($"Unknown task '{taskId}'.");
            }
            if (task.CallerItemId != callerItemId)
            {
                return ToolError($"Task '{taskId}' was delegated by another session; only its delegator can cancel it.");
            }
            status = task.Status;
        }
        if (status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
        {
            return ToolOk(new JsonObject
            {
                ["task_id"] = taskId,
                ["status"] = status.ToString().ToLowerInvariant(),
                ["note"] = "Task had already finished; nothing to cancel.",
            });
        }

        var cancelResult = await CancelTaskTreeCoreAsync(
            taskId,
            string.IsNullOrWhiteSpace(reason) ? "Cancelled by the delegating agent." : reason,
            ct).ConfigureAwait(false);
        var payload = new JsonObject
        {
            ["task_id"] = taskId,
            ["status"] = "cancelled",
            ["cancelled_count"] = cancelResult.CancelledCount,
        };
        if (cancelResult.UnstoppedLegacyHosts.Count > 0)
        {
            payload["warning"] = $"Remote host(s) ({string.Join(", ", cancelResult.UnstoppedLegacyHosts)}) do not support scoped collab cancel; local tracking was cancelled without interrupting unrelated remote turns.";
        }
        return ToolOk(payload);
    }

    private void CancelConsumedWakeups(
        string callerItemId,
        IReadOnlyDictionary<string, long> observedThreadSeqs,
        IReadOnlyDictionary<string, long> observedTaskSeqs)
    {
        var bridge = _sessions.Find(callerItemId);
        var activeDeliveryId = bridge is { TracksActiveTurn: true, HasActiveTurn: true }
            ? bridge.ActiveCollabTurn?.DeliveryId
            : null;
        List<(string ThreadId, string DeliveryId)> consumed;
        lock (_ledger.Gate)
        {
            consumed = _ledger.ConsumeWakeupsAtOrBelow(callerItemId, observedThreadSeqs, observedTaskSeqs, activeDeliveryId);
        }
        if (consumed.Count == 0) return;

        foreach (var (threadId, deliveryId) in consumed)
        {
            _deliveryTracker.CancelInFlightDelivery(deliveryId);
            _deliveryTracker.UntrackDelivery(bridge, deliveryId);
            bridge?.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, TaskId: null, DeliveryId: deliveryId));
        }
    }

    private void CancelStaleWakeupsForPeer(string callerItemId, string peerItemId)
    {
        var observedThreads = new Dictionary<string, long>(StringComparer.Ordinal);
        var observedTasks = new Dictionary<string, long>(StringComparer.Ordinal);
        lock (_ledger.Gate)
        {
            foreach (var t in _ledger.Tasks.Values)
            {
                if (t.CallerItemId == callerItemId
                    && t.TargetItemId == peerItemId
                    && t.Status is CollabTaskStatus.Completed or CollabTaskStatus.Failed or CollabTaskStatus.Cancelled)
                {
                    observedTasks[t.TaskId] = t.UpdatedSeq;
                    if (t.ThreadId is { Length: > 0 } tid && _ledger.Threads.TryGetValue(tid, out var thForTask))
                    {
                        observedThreads[tid] = Math.Max(observedThreads.GetValueOrDefault(tid), thForTask.UpdatedSeq);
                    }
                }
            }
            foreach (var th in _ledger.GetThreadsForParticipant(callerItemId))
            {
                if (th.ParticipantItemIds.Contains(peerItemId, StringComparer.Ordinal)
                    && th.Messages.LastOrDefault()?.FromItemId == peerItemId)
                {
                    observedThreads[th.ThreadId] = Math.Max(observedThreads.GetValueOrDefault(th.ThreadId), th.UpdatedSeq);
                }
            }
        }
        if (observedThreads.Count > 0 || observedTasks.Count > 0)
        {
            CancelConsumedWakeups(callerItemId, observedThreads, observedTasks);
        }
    }


    /* ==================== Opt-in batches ==================== */

    private static CollabBatchJoinPolicy? ParseBatchJoinPolicy(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "all" => CollabBatchJoinPolicy.All,
        "any" => CollabBatchJoinPolicy.Any,
        "milestone" => CollabBatchJoinPolicy.Milestone,
        "manual" => CollabBatchJoinPolicy.Manual,
        _ => null,
    };

    private static CollabBatchWakePolicy? ParseBatchWakePolicy(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        null or "" or "idle_only" => CollabBatchWakePolicy.IdleOnly,
        _ => null,
    };

    private static string BatchOpenGateKey(string callerItemId, string key) =>
        $"batch-open:{callerItemId.Length}:{callerItemId}{key.Length}:{key}";

    private static string BatchOperationGateKey(string callerItemId, string batchId) =>
        $"batch:{callerItemId.Length}:{callerItemId}{batchId.Length}:{batchId}";

    private Task<IDisposable> AcquireBatchOperationGateAsync(string callerItemId, string batchId, CancellationToken ct) =>
        _batchOperationGates.AcquireAsync(BatchOperationGateKey(callerItemId, batchId), ct);

    public async Task<JsonObject> BatchOpenAsync(string callerItemId, CollabBatchOpenRequest request, CancellationToken ct)
    {
        var joinPolicy = ParseBatchJoinPolicy(request.JoinPolicy);
        if (joinPolicy is null)
        {
            return ToolError("join_policy must be \"all\", \"any\", \"milestone\", or \"manual\".");
        }
        var milestoneTasks = request.MilestoneTasks.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var milestoneStage = string.IsNullOrWhiteSpace(request.MilestoneStage) ? null : request.MilestoneStage.Trim();
        var milestoneConfigured = request.MilestoneCount is not null
            || request.MilestoneRatio is not null
            || milestoneTasks.Count > 0
            || milestoneStage is not null;
        if (joinPolicy.Value != CollabBatchJoinPolicy.Milestone && milestoneConfigured)
        {
            return ToolError("milestone_count, milestone_ratio, milestone_tasks and milestone_stage require join_policy \"milestone\".");
        }
        if (joinPolicy.Value == CollabBatchJoinPolicy.Milestone && !milestoneConfigured)
        {
            return ToolError("A milestone batch requires at least one criterion: milestone_count, milestone_ratio, milestone_tasks or milestone_stage.");
        }
        if (request.MilestoneCount is <= 0)
        {
            return ToolError("milestone_count must be at least 1.");
        }
        if (request.MilestoneRatio is { } milestoneRatio
            && (!double.IsFinite(milestoneRatio) || milestoneRatio <= 0 || milestoneRatio > 1))
        {
            return ToolError("milestone_ratio must be greater than 0 and at most 1.");
        }
        var wakePolicy = ParseBatchWakePolicy(request.WakePolicy);
        if (wakePolicy is null)
        {
            return ToolError(
                "wake_policy must be \"idle_only\" in this build; \"immediate\" and \"none\" are not implemented yet.");
        }
        var key = string.IsNullOrWhiteSpace(request.IdempotencyKey) ? null : request.IdempotencyKey.Trim();
        var title = string.IsNullOrWhiteSpace(request.Title) ? "Batch" : request.Title.Trim();

        using var openGate = key is null
            ? null
            : await _batchOperationGates.AcquireAsync(BatchOpenGateKey(callerItemId, key), ct).ConfigureAwait(false);

        CollabBatchRecord batch;
        lock (_ledger.Gate)
        {
            if (key is not null && _ledger.FindBatchByOpenKey(callerItemId, key) is { } existing)
            {
                return ToolOk(new JsonObject
                {
                    ["batch_id"] = existing.BatchId,
                    ["state"] = existing.State.ToKey(),
                    ["join_policy"] = existing.JoinPolicy.ToKey(),
                    ["wake_policy"] = existing.WakePolicy.ToKey(),
                    ["deduplicated"] = true,
                });
            }
            batch = new CollabBatchRecord
            {
                BatchId = _ledger.NextId("batch"),
                CallerItemId = callerItemId,
                Title = title,
                JoinPolicy = joinPolicy.Value,
                WakePolicy = wakePolicy.Value,
                MilestoneCount = request.MilestoneCount,
                MilestoneRatio = request.MilestoneRatio,
                MilestoneTasks = milestoneTasks,
                MilestoneStage = milestoneStage,
                ExceptionalRules = CollabBatchKeys.DefaultExceptionalRules(joinPolicy.Value),
                OpenKey = key,
            };
            _ledger.AddBatch(batch);
        }

        if (!_ledger.Flush())
        {
            lock (_ledger.Gate) { _ledger.RemoveBatch(batch.BatchId); }
            return ToolError(
                "Could not save the batch to the collaboration ledger; nothing was recorded. Retry with the same idempotency_key.");
        }

        RaiseChanged(callerItemId);
        return ToolOk(new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["state"] = batch.State.ToKey(),
            ["join_policy"] = batch.JoinPolicy.ToKey(),
            ["wake_policy"] = batch.WakePolicy.ToKey(),
            ["deduplicated"] = false,
        });
    }

    public async Task<JsonObject> BatchSealAsync(
        string callerItemId,
        string batchId,
        int? expectedCount,
        string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return ToolError("batch_id is required.");
        var key = string.IsNullOrWhiteSpace(idempotencyKey) ? null : idempotencyKey.Trim();

        CollabBatchRecord batch;
        var retrySettlement = false;
        var deduplicated = false;
        var previousState = CollabBatchState.Open;
        string? previousSealKey = null;
        DateTimeOffset? previousSealedAt = null;
        var previousExpected = 0;
        using (await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                if (key is not null
                    && _ledger.FindBatchBySealKey(callerItemId, key) is { } sealedEarlier
                    && !string.Equals(sealedEarlier.BatchId, batchId, StringComparison.Ordinal))
                {
                    return ToolError($"idempotency_key '{key}' was already used for batch '{sealedEarlier.BatchId}'; use a new key for a different batch.");
                }

                if (_ledger.FindBatch(batchId) is not { } found
                    || !string.Equals(found.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return ToolError($"Unknown batch '{batchId}'.");
                }
                batch = found;

                if (batch.State != CollabBatchState.Open)
                {
                    deduplicated = key is not null && string.Equals(batch.SealKey, key, StringComparison.Ordinal);
                    var evaluation = _ledger.EvaluateBatch(batch);
                    retrySettlement = batch.State == CollabBatchState.Sealed
                        && !batch.Triggered
                        && evaluation.ShouldTrigger;
                    if (!retrySettlement)
                    {
                        return ToolOk(BatchSealPayload(batch, evaluation, deduplicated));
                    }
                }
                else
                {
                    if (batch.Members.Count == 0)
                    {
                        return ToolError($"Batch '{batchId}' has no members; delegate at least one task before sealing.");
                    }
                    if (expectedCount is { } expected && expected != batch.Members.Count)
                    {
                        return ToolError($"expected_count {expected} does not match the {batch.Members.Count} members in batch '{batchId}'.");
                    }
                    if (batch.JoinPolicy == CollabBatchJoinPolicy.Any
                        && !_ledger.AnyCriterionReachable(batch))
                    {
                        return ToolError($"No member of batch '{batchId}' has reported or can still report; delegate a task that is still running before sealing an any batch.");
                    }
                    if (batch.JoinPolicy == CollabBatchJoinPolicy.Milestone
                        && !_ledger.MilestoneCriterionReachable(batch))
                    {
                        return ToolError($"No milestone criterion can be reached by the {batch.Members.Count} members in batch '{batchId}'; adjust milestone_count, milestone_ratio, milestone_tasks or milestone_stage before sealing.");
                    }

                    previousState = batch.State;
                    previousSealKey = batch.SealKey;
                    previousSealedAt = batch.SealedAt;
                    previousExpected = batch.ExpectedMemberCount;
                    if (key is not null) batch.SealKey = key;
                    _ledger.SealBatch(batch, batch.Members.Count);
                }
            }

            if (!retrySettlement && !_ledger.Flush())
            {
                lock (_ledger.Gate)
                {
                    batch.State = previousState;
                    batch.SealKey = previousSealKey;
                    batch.SealedAt = previousSealedAt;
                    batch.ExpectedMemberCount = previousExpected;
                    _ledger.Touch(batch);
                }
                return ToolError($"Could not save the seal of batch '{batchId}'; it is still open. Retry with the same idempotency_key.");
            }
        }

        var settlement = await TrySettleBatchAsync(batch, durableReportEventId: null, ct: ct).ConfigureAwait(false);
        var payload = BatchSealPayload(batch, settlement.Evaluation, deduplicated);
        if (settlement.SaveFailed)
        {
            payload["settlement_saved"] = false;
            payload["retryable"] = true;
            payload["note"] = "The settlement could not be saved; no wake was sent. After storage recovers, call batch_seal again to settle it once.";
        }
        else if (settlement.Triggered)
        {
            payload["wake_delivery"] = settlement.Delivered || settlement.Deferred ? settlement.WakeDeliveryId : null;
            payload["wake_delivered"] = settlement.Delivered;
            payload["delivery"] = settlement.Delivered ? "delivered"
                : settlement.Deferred ? "queued_for_idle"
                : "failed";
            if (settlement.Deferred)
            {
                payload["note"] = "The single aggregate wake is queued and will be sent when the owner's terminal is idle.";
            }
        }
        return ToolOk(payload);
    }

    public async Task<JsonObject> BatchResumeAsync(string callerItemId, string batchId, string? note, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(batchId))
        {
            return ToolError("batch_id is required.");
        }

        CollabBatchRecord batch;
        var resumedPause = false;
        using (await AcquireBatchOperationGateAsync(callerItemId, batchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                if (_ledger.FindBatch(batchId) is not { } found
                    || !string.Equals(found.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return ToolError($"Unknown batch '{batchId}'.");
                }
                batch = found;

                if (batch.State == CollabBatchState.Paused && !batch.Triggered)
                {
                    _ledger.SetBatchState(batch, CollabBatchState.Sealed);
                    resumedPause = true;
                }
                else if (batch.JoinPolicy != CollabBatchJoinPolicy.Manual)
                {
                    return ToolError(
                        $"Batch '{batchId}' settles automatically under join_policy '{batch.JoinPolicy.ToKey()}'; batch_resume is for manual or paused batches.");
                }
                else if (batch.Triggered || batch.State == CollabBatchState.Settled)
                {
                    var evaluation = _ledger.EvaluateBatch(batch);
                    var settledReceipt = CaptureBatchWakeReceipt(batch);
                    var existingWakeState = settledReceipt.WakeDeliveryState;
                    var existingWakeInFlight = existingWakeState is null && settledReceipt.WakeAttemptInFlight;
                    var already = BatchResumePayload(batch.BatchId, settledReceipt, evaluation, deduplicated: true, delivered: existingWakeState == "delivered");
                    already["delivery"] = existingWakeState ?? (existingWakeInFlight ? "in_flight" : "unknown");
                    already["note"] = BatchSettledWakeNote(existingWakeState, existingWakeInFlight);
                    return ToolOk(already);
                }
                else if (batch.State == CollabBatchState.Open)
                {
                    return ToolError($"Batch '{batchId}' is still open; seal it before resuming.");
                }
                else if (batch.State != CollabBatchState.Sealed)
                {
                    return ToolError($"Batch '{batchId}' is {batch.State.ToKey()}; only a sealed manual batch or a paused batch can be resumed.");
                }
            }

            if (resumedPause && !_ledger.Flush())
            {
                lock (_ledger.Gate) { _ledger.SetBatchState(batch, CollabBatchState.Paused); }
                return ToolError($"Could not save the resume of batch '{batchId}'; it is still paused.");
            }
        }

        var settlement = await TrySettleBatchAsync(
            batch,
            durableReportEventId: null,
            ct: ct,
            force: batch.JoinPolicy == CollabBatchJoinPolicy.Manual,
            forcedReason: "manual_resume",
            wakeNote: note).ConfigureAwait(false);
        if (settlement.SaveFailed)
        {
            var retryTool = batch.JoinPolicy == CollabBatchJoinPolicy.Manual ? "batch_resume" : "batch_seal";
            return ToolError(
                $"The settlement of batch '{batchId}' could not be saved; no wake was sent. Retry {retryTool} after storage recovers.");
        }
        var nonOwningOverlap = settlement.Triggered && !settlement.WakeAttemptedByThisCall;
        var receipt = CaptureBatchWakeReceipt(batch);
        var wakeState = receipt.WakeDeliveryState;
        var wakeInFlight = wakeState is null && receipt.WakeAttemptInFlight;
        var payload = BatchResumePayload(
            batch.BatchId,
            receipt,
            settlement.Evaluation,
            deduplicated: nonOwningOverlap,
            delivered: nonOwningOverlap ? wakeState == "delivered" : settlement.Delivered);
        payload["delivery"] = !settlement.Triggered ? "still_running"
            : nonOwningOverlap ? wakeState ?? (wakeInFlight ? "in_flight" : "unknown")
            : settlement.Delivered ? "delivered"
            : settlement.Deferred ? "queued_for_idle"
            : batch.WakePolicy == CollabBatchWakePolicy.IdleOnly ? "failed"
            : "skipped";
        if (nonOwningOverlap)
        {
            payload["note"] = BatchSettledWakeNote(wakeState, wakeInFlight);
        }
        else if (settlement.Deferred)
        {
            payload["note"] = "The single aggregate wake is queued and will be sent when the owner's terminal is idle.";
        }
        return ToolOk(payload);
    }

    private static string BatchSettledWakeNote(string? wakeState, bool wakeInFlight) => wakeState switch
    {
        "delivered" => "This batch already settled and its one wake was delivered; no new wake was sent.",
        "failed" => "This batch already settled but its one wake was not accepted; it was not resent. Read the member threads or use await_events.",
        "queued_for_idle" => "This batch already settled and its one wake was recorded as queued for the owner's idle turn; no new wake was sent.",
        "skipped" => "This batch already settled without a wake by policy; no new wake was sent.",
        "ambiguous" => "This batch already settled, but its one wake outcome is unconfirmed; it was not resent. Read the member threads or use await_events.",
        _ => wakeInFlight
            ? "The single aggregate wake is still in flight under another overlapping batch operation; no new wake was sent."
            : "This batch already settled; its wake outcome is unknown and it was not resent.",
    };

    private static JsonObject BatchResumePayload(
        string batchId,
        BatchWakeReceipt receipt,
        BatchEvaluation evaluation,
        bool deduplicated,
        bool delivered)
    {
        return new JsonObject
        {
            ["batch_id"] = batchId,
            ["state"] = receipt.Triggered ? "settled" : receipt.State.ToKey(),
            ["expected_count"] = evaluation.Expected,
            ["settled_count"] = evaluation.Settled,
            ["failed_count"] = evaluation.Failed,
            ["running_count"] = evaluation.Running,
            ["queued_count"] = evaluation.Queued,
            ["triggered"] = receipt.Triggered,
            ["wake_delivery"] = receipt.Triggered ? receipt.WakeDeliveryId : null,
            ["wake_delivery_state"] = receipt.WakeDeliveryState,
            ["wake_delivered"] = delivered,
            ["deduplicated"] = deduplicated,
        };
    }

    private static JsonObject BatchSealPayload(CollabBatchRecord batch, BatchEvaluation evaluation, bool deduplicated)
    {
        var payload = new JsonObject
        {
            ["batch_id"] = batch.BatchId,
            ["state"] = batch.Triggered ? "settled" : batch.State.ToKey(),
            ["expected_count"] = evaluation.Expected,
            ["settled_count"] = evaluation.Settled,
            ["failed_count"] = evaluation.Failed,
            ["running_count"] = evaluation.Running,
            ["queued_count"] = evaluation.Queued,
            ["triggered"] = batch.Triggered,
            ["wake_delivery"] = batch.WakeDeliveryId,
            ["wake_delivery_state"] = batch.WakeDeliveryState,
            ["deduplicated"] = deduplicated,
        };
        if (deduplicated)
        {
            payload["note"] = "This idempotency_key already sealed the batch; counts are the latest member state and no second wake is sent.";
        }
        return payload;
    }

    private sealed record BatchWakeReceipt(
        CollabBatchState State,
        bool Triggered,
        string? WakeDeliveryId,
        string? WakeDeliveryState,
        bool WakeAttemptInFlight);

    private sealed record BatchSettlementResult(
        bool Triggered,
        bool Delivered,
        bool Deferred,
        bool SaveFailed,
        string? WakeDeliveryId,
        BatchEvaluation Evaluation,
        bool WakeAttemptedByThisCall);

    private sealed record BatchDeliveryResult(bool Delivered, bool Deferred);

    private sealed record DeferredBatchWake(
        string TargetItemId,
        string Envelope,
        string WakeDeliveryId,
        TerminalSession Session,
        long Generation);

    private readonly object _deferredBatchWakeGate = new();
    private readonly Dictionary<string, DeferredBatchWake> _deferredBatchWakes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _batchWakeAttemptsInFlight = new(StringComparer.Ordinal);

    /// <summary>
    /// Evaluates a batch and, when its policy is met for the first time, persists the one-shot latch and sends the single
    /// aggregate wake. Nothing is delivered when the latch cannot be saved; a later seal retry can settle it. Once the
    /// latch is durable, delivery is intentionally at-most-once: a crash after that flush but before the wake is accepted
    /// (or before a keyed report's final delivery state is written) is not replayed after restart, so replay evidence can
    /// remain recorded/ambiguous rather than proving delivery.
    /// </summary>
    private async Task<BatchSettlementResult> TrySettleBatchAsync(
        CollabBatchRecord batch,
        string? durableReportEventId,
        CancellationToken ct,
        bool force = false,
        string? forcedReason = null,
        string? wakeNote = null)
    {
        BatchEvaluation evaluation = null!;
        string? wakeDeliveryId = null;
        string? reportEventStateBeforeDispatch = null;
        var reportEventMarkedDispatching = false;
        var missingDurableReportEvent = false;
        var alreadyTriggered = false;
        string? existingWakeDeliveryId = null;
        var sendWake = false;
        var wakeAttemptInFlight = false;
        using (await AcquireBatchOperationGateAsync(batch.CallerItemId, batch.BatchId, ct).ConfigureAwait(false))
        {
            lock (_ledger.Gate)
            {
                evaluation = _ledger.EvaluateBatch(batch);
                if (batch.Triggered || (!force && !evaluation.ShouldTrigger))
                {
                    return new BatchSettlementResult(batch.Triggered, false, false, false, batch.WakeDeliveryId, evaluation, false);
                }
            }

            var committed = _ledger.TryCommitBatchTransition(
                batch.BatchId,
                stageLocked: () =>
                {
                    evaluation = _ledger.EvaluateBatch(batch);
                    if (batch.Triggered || (!force && !evaluation.ShouldTrigger))
                    {
                        alreadyTriggered = batch.Triggered;
                        existingWakeDeliveryId = batch.WakeDeliveryId;
                        return false;
                    }
                    if (durableReportEventId is not null && _ledger.FindEvent(durableReportEventId) is { } reportEvent)
                    {
                        reportEventStateBeforeDispatch = reportEvent.State;
                        reportEventMarkedDispatching = _ledger.TrySetEventState(durableReportEventId, "dispatching");
                    }
                    if (durableReportEventId is not null && !reportEventMarkedDispatching)
                    {
                        missingDurableReportEvent = true;
                        return false;
                    }
                    var reason = force ? forcedReason ?? "manual_resume" : evaluation.Reason;
                    evaluation = evaluation with { ShouldTrigger = true, Reason = reason };
                    sendWake = batch.WakePolicy == CollabBatchWakePolicy.IdleOnly;
                    wakeDeliveryId = sendWake ? _ledger.NextId("bwake") : null;
                    batch.WakeDeliveryId = wakeDeliveryId;
                    _ledger.MarkBatchTriggered(batch, reason);
                    return true;
                },
                rollbackLocked: () =>
                {
                    if (reportEventMarkedDispatching)
                    {
                        _ledger.TrySetEventState(durableReportEventId!, reportEventStateBeforeDispatch ?? "recorded");
                    }
                    batch.Triggered = false;
                    batch.TriggeredReason = null;
                    batch.State = CollabBatchState.Sealed;
                    batch.SettledAt = null;
                    batch.WakeDeliveryId = null;
                    _ledger.Touch(batch);
                },
                onCommittedLocked: () =>
                {
                    if (sendWake)
                    {
                        _batchWakeAttemptsInFlight.Add(batch.BatchId);
                        wakeAttemptInFlight = true;
                    }
                },
                out var staged);

            if (!staged)
            {
                if (missingDurableReportEvent)
                {
                    return new BatchSettlementResult(false, false, false, true, null, evaluation with { ShouldTrigger = true }, false);
                }
                return new BatchSettlementResult(alreadyTriggered, false, false, false, existingWakeDeliveryId, evaluation, false);
            }
            if (!committed)
            {
                return new BatchSettlementResult(false, false, false, true, null, evaluation with { ShouldTrigger = true }, false);
            }
        }

        try
        {
            RaiseChangedForItems(CollabChangeKind.Topology, batch.CallerItemId);
            if (!sendWake)
            {
                SetBatchWakeState(batch, "skipped");
                return new BatchSettlementResult(true, false, false, false, null, evaluation, true);
            }
            var delivery = await DeliverBatchSettlementAsync(batch, evaluation, wakeDeliveryId!, ct, wakeNote).ConfigureAwait(false);
            SetBatchWakeState(batch, delivery.Delivered ? "delivered" : delivery.Deferred ? "queued_for_idle" : "failed");
            return new BatchSettlementResult(true, delivery.Delivered, delivery.Deferred, false, wakeDeliveryId, evaluation, true);
        }
        finally
        {
            if (wakeAttemptInFlight)
            {
                lock (_ledger.Gate) _batchWakeAttemptsInFlight.Remove(batch.BatchId);
            }
        }
    }

    private BatchWakeReceipt CaptureBatchWakeReceipt(CollabBatchRecord batch)
    {
        lock (_ledger.Gate)
        {
            return new BatchWakeReceipt(
                batch.State,
                batch.Triggered,
                batch.WakeDeliveryId,
                batch.WakeDeliveryState,
                _batchWakeAttemptsInFlight.Contains(batch.BatchId));
        }
    }

    private static bool IsTerminalBatchWakeState(string? state) =>
        state is "delivered" or "failed" or "skipped" or "ambiguous";

    /// <summary>Remembers what became of the one aggregate wake, so a later resume or reseal reports it truthfully.</summary>
    private void SetBatchWakeState(CollabBatchRecord batch, string state)
    {
        lock (_ledger.Gate)
        {
            if (state == "queued_for_idle" && IsTerminalBatchWakeState(batch.WakeDeliveryState)) return;
            batch.WakeDeliveryState = state;
            _ledger.Touch(batch);
        }
        _ledger.Flush();
    }

    /// <summary>Updates the owning batch when a deferred aggregate is finally accepted, declined or requeued.</summary>
    private void UpdateBatchWakeState(string wakeDeliveryId, string state)
    {
        if (string.IsNullOrWhiteSpace(wakeDeliveryId)) return;
        CollabBatchRecord? owner;
        lock (_ledger.Gate)
        {
            owner = _ledger.Batches.Values.FirstOrDefault(b =>
                string.Equals(b.WakeDeliveryId, wakeDeliveryId, StringComparison.Ordinal));
        }
        if (owner is not null) SetBatchWakeState(owner, state);
    }

    private async Task<BatchDeliveryResult> DeliverBatchSettlementAsync(
        CollabBatchRecord batch,
        BatchEvaluation evaluation,
        string wakeDeliveryId,
        CancellationToken ct,
        string? note = null)
    {
        string title;
        string joinPolicy;
        List<(string SessionId, string Status, bool Tentative, string? Result)> members = [];
        lock (_ledger.Gate)
        {
            title = batch.Title;
            joinPolicy = batch.JoinPolicy.ToKey();
            foreach (var member in batch.Members)
            {
                _ledger.Tasks.TryGetValue(member.TaskId, out var task);
                members.Add((
                    member.SessionId,
                    task is not null
                        ? task.Status.ToString().ToLowerInvariant()
                        : member.Reported
                            ? (member.ReportStatus == "blocked" ? "failed" : "completed")
                            : "cancelled",
                    member.TentativeReported && !member.Reported,
                    task?.ResultSummary ?? member.ReportText));
            }
        }

        var envelope = CollabEnvelope.BatchSettlement(
            batch.BatchId,
            title,
            joinPolicy,
            evaluation.Expected,
            evaluation.Settled,
            evaluation.Failed,
            [.. members.Select(m => new CollabEnvelope.BatchSettlementMember(
                _index.FindItem(m.SessionId)?.DisplayTitle ?? m.SessionId,
                m.SessionId,
                m.Status,
                m.Tentative,
                m.Result))],
            note);
        if (TryDeferBatchWake(batch.CallerItemId, wakeDeliveryId, envelope))
        {
            return new BatchDeliveryResult(false, true);
        }
        var delivered = await DeliverEnvelopeCoreAsync(
            batch.CallerItemId,
            envelope,
            threadId: null,
            taskId: null,
            expectReply: false,
            callerItemId: "",
            wakeup: null,
            reopenCompletedTask: false,
            ct: ct,
            reservedDeliveryId: wakeDeliveryId,
            requireIdle: true).ConfigureAwait(false);
        if (!delivered && TryDeferBatchWake(batch.CallerItemId, wakeDeliveryId, envelope))
        {
            return new BatchDeliveryResult(false, true);
        }
        return new BatchDeliveryResult(delivered, false);
    }

    /// <summary>
    /// A terminal owner cannot queue a prompt itself, so a running PTY would receive the aggregate in the middle of its
    /// turn. Hold it here and send it from the owner's idle activity event instead.
    /// </summary>
    private bool TryDeferBatchWake(string ownerItemId, string wakeDeliveryId, string envelope)
    {
        if (_activity is null || _terminalSessions is null) return false;
        if (_index.FindItem(ownerItemId) is not { } owner) return false;
        if (_index.FindProjectOf(ownerItemId) is not { } project) return false;
        var bridge = _sessions.Find(ownerItemId) ?? _sessions.TryAttach(project, owner);
        if (bridge is not TerminalCollabSession { IsBusy: true }) return false;
        if (_terminalSessions.Find(ownerItemId) is not { IsRunning: true } session) return false;
        lock (_deferredBatchWakeGate)
        {
            if (_disposed) return false;
            _deferredBatchWakes[wakeDeliveryId] = new DeferredBatchWake(
                ownerItemId, envelope, wakeDeliveryId, session, session.Generation);
        }
        if (_activity.Of(ownerItemId) is ItemActivity.Idle or ItemActivity.Done)
        {
            bool removed;
            lock (_deferredBatchWakeGate) { removed = _deferredBatchWakes.Remove(wakeDeliveryId); }
            if (removed) return false;
        }
        return true;
    }

    /// <summary>Runs the settle check for every batch a changed task belongs to. Safe to call with none.</summary>
    private void SettleBatchesForTasks(IReadOnlyCollection<string> taskIds)
    {
        if (taskIds.Count == 0) return;
        List<CollabBatchRecord> batches = [];
        lock (_ledger.Gate)
        {
            foreach (var taskId in taskIds)
            {
                var batch = _ledger.FindBatchForTask(taskId);
                if (batch is not null && batches.All(b => !ReferenceEquals(b, batch))) batches.Add(batch);
            }
        }
        if (batches.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var batch in batches)
            {
                await TrySettleBatchAsync(batch, durableReportEventId: null, ct: CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    /* ==================== Routing, Wakeup & Delivery ==================== */

    private async Task<(bool Succeeded, CollabThreadRecord? Thread, string? Error)> SendMessageInternalAsync(
        string callerItemId,
        string targetItemId,
        string message,
        string? threadId,
        string? title,
        bool expectReply,
        int? maxTurnsOverride,
        bool isDirectUserRelay,
        string? taskId = null,
        string? deliveryId = null,
        CancellationToken ct = default)
    {
        if (callerItemId == targetItemId)
        {
            return (false, null, "Cannot send a collaboration message to yourself.");
        }
        if (!IsPeerVisible(callerItemId, targetItemId))
        {
            return (false, null, $"Target session '{targetItemId}' is not visible in this project/group.");
        }

        var callerItem = _index.FindItem(callerItemId);
        var targetItem = _index.FindItem(targetItemId);
        if (callerItem is null || targetItem is null)
        {
            return (false, null, "Source or target session no longer exists.");
        }

        var callerLabel = isDirectUserRelay ? $"User (via {FormatCallerLabel(callerItem)})" : FormatCallerLabel(callerItem);
        var targetLabel = FormatCallerLabel(targetItem);
        var defaultMaxHops = _policy.DefaultMaxHops;
        var callerTerminalLinkId = _terminalSessions?.Find(callerItemId)?.CurrentLinkId;

        CollabThreadRecord thread;
        int round;
        var reopenCompletedTask = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(threadId) && _ledger.Threads.TryGetValue(threadId, out var existing))
            {
                thread = existing;
                _ledger.AddThreadParticipant(thread, callerItemId);
                _ledger.AddThreadParticipant(thread, targetItemId);
            }
            else
            {
                var newId = string.IsNullOrWhiteSpace(threadId) ? _ledger.NextId("t") : threadId;
                thread = new CollabThreadRecord
                {
                    ThreadId = newId,
                    Title = string.IsNullOrWhiteSpace(title) ? TruncateTitle(message, 36) : title.Trim(),
                    InitiatorItemId = callerItemId,
                    ParticipantItemIds = [callerItemId, targetItemId],
                    MaxHops = maxTurnsOverride is { } m
                        ? Math.Clamp(m, CollabSettings.MinNegotiationHops, CollabSettings.MaxAllowedNegotiationHops)
                        : defaultMaxHops,
                };
                _ledger.Add(thread);
            }

            if (thread.Hops >= thread.MaxHops)
            {
                _ledger.SetThreadStatus(thread, CollabThreadStatus.PausedBudget);
                RaiseChanged(callerItemId);
                return (false, thread, $"Negotiation thread '{thread.ThreadId}' reached its hop budget ({thread.Hops}/{thread.MaxHops}). Ask the user to review or extend the thread.");
            }

            thread.Hops++;
            round = thread.Hops;
            thread.Status = CollabThreadStatus.Active;
            _ledger.AppendMessage(thread, new CollabMessageRecord
            {
                MessageId = _ledger.NextId("msg"),
                ThreadId = thread.ThreadId,
                FromItemId = isDirectUserRelay ? "user" : callerItemId,
                FromLabel = callerLabel,
                FromAgentId = callerItem.AgentId,
                ToItemId = targetItemId,
                ToLabel = targetLabel,
                Round = round,
                Text = message,
                IsUserInterjection = isDirectUserRelay,
            });

            foreach (var task in _ledger.Tasks.Values)
            {
                if (task.ThreadId != thread.ThreadId || task.TargetItemId != targetItemId) continue;
                // A different participant's follow-up may use the thread, but it does not own this caller's completed task.
                if (task.Status == CollabTaskStatus.Completed
                    && !string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    continue;
                }
                // A successor terminal link may take over work its predecessor's retirement cancelled; a user
                // cancellation has no retirement marker and stays final.
                if (task.Status == CollabTaskStatus.Completed
                    || (task.Status == CollabTaskStatus.Cancelled
                        && _ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, callerTerminalLinkId, callerItemId)))
                {
                    reopenCompletedTask = true;
                    break;
                }
            }
        }

        var targetIsRemote = _index.FindProjectOf(targetItemId) is { } tp && ProjectLocation.IsOnRemoteHost(tp);
        var envelopeDeliveryId = string.IsNullOrWhiteSpace(deliveryId) ? _ledger.NextId("dlv") : deliveryId;
        var envelope = CollabEnvelope.Message(thread.ThreadId, callerLabel, round, thread.MaxHops, message, expectReply, targetIsRemote, envelopeDeliveryId);
        var delivered = await DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            thread.ThreadId,
            taskId: taskId,
            expectReply: expectReply,
            callerItemId: callerItemId,
            wakeup: null,
            reopenCompletedTask: reopenCompletedTask,
            reservedDeliveryId: envelopeDeliveryId,
            ct: ct).ConfigureAwait(false);
        if (!delivered)
        {
            return (false, thread, $"Could not deliver message to '{targetLabel}' (session not running).");
        }

        lock (_ledger.Gate)
        {
            MarkNeedsInputAnsweredLocked(thread.ThreadId, targetItemId, callerItemId, expectReply);
        }
        _ledger.SignalWaiters();
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, targetItemId);
        return (true, thread, null);
    }

    /// <summary>The caller's answer reached the child: clear the open question and show the next activity.</summary>
    private void MarkNeedsInputAnsweredLocked(string threadId, string targetItemId, string callerItemId, bool expectsResponse)
    {
        foreach (var task in _ledger.Tasks.Values)
        {
            if (task.ThreadId == threadId
                && task.TargetItemId == targetItemId
                && task.CallerItemId == callerItemId
                && !task.IsFinished
                && task.Outcome == CollabResults.NeedsInput)
            {
                // Keep ResultDeliveryId so an inline answer's own final report can still bind to this turn.
                _ledger.ClearReportedResult(task, keepResultDeliveryId: true);
                task.LatestActivity = expectsResponse ? "Caller answered; waiting for delegate response" : "Caller replied";
                _ledger.Touch(task);
            }
        }
    }

    internal sealed record ReplyRecord(
        bool Succeeded,
        string? Error,
        int Round,
        string? RecipientItemId,
        ReplyDeliveryOutcome DeliveryOutcome,
        string? DeliveryError,
        string? MessageId,
        string? BoundDeliveryId,
        string? Outcome,
        string Summary,
        IReadOnlyList<string> Artifacts,
        IReadOnlyList<string> ModifiedFiles,
        string? ExitReason,
        bool BatchReport,
        bool StorageFailed,
        bool BatchWakeAlreadyTriggered = false)
    {
        public static ReplyRecord Fail(string error) =>
            new(false, error, 0, null, ReplyDeliveryOutcome.Failed, null, null, null, null, "", [], [], null, false, false);
    }

    private static JsonArray ToJsonArray(IReadOnlyList<string> values)
    {
        var arr = new JsonArray();
        foreach (var value in values) arr.Add((JsonNode)JsonValue.Create(value));
        return arr;
    }

    private static JsonObject StructuredResultJson(
        string? outcome,
        string summary,
        IReadOnlyList<string> artifacts,
        IReadOnlyList<string> modifiedFiles) => new()
        {
            ["outcome"] = outcome,
            ["summary"] = summary,
            ["artifacts"] = ToJsonArray(artifacts),
            ["modified_files"] = ToJsonArray(modifiedFiles),
        };

    /// <summary>Opaque references are stored exactly as sent: no trimming, truncation, or deduplication.</summary>
    private static IReadOnlyList<string> ExactStructuredReferences(IEnumerable<string>? values)
    {
        if (values is null) return [];
        var exact = new List<string>();
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value)) exact.Add(value);
        }
        return exact;
    }

    /// <summary>Rejects over-limit submissions before any state changes; accepted values are never altered.</summary>
    private static string? ValidateStructuredReferences(IEnumerable<string>? values, string field)
    {
        if (values is null) return null;
        var count = 0;
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value)) continue;
            count++;
            if (value.Length > MaxStructuredReferenceChars)
            {
                return $"'{field}' entry is longer than {MaxStructuredReferenceChars} characters; nothing was recorded.";
            }
        }
        return count > MaxStructuredReferences
            ? $"'{field}' has more than {MaxStructuredReferences} entries; nothing was recorded."
            : null;
    }

    private static bool HasFinalReportForDelivery(CollabThreadRecord thread, string deliveryId) =>
        thread.Messages.Any(message =>
            string.Equals(message.DeliveryId, deliveryId, StringComparison.Ordinal)
            && message.Outcome is CollabResults.Agreed or CollabResults.Blocked);

    internal async Task<ReplyRecord> RecordReplyAndWakeAsync(
        string responderItemId,
        string threadId,
        string message,
        string status,
        bool isImplicitFallback,
        string? outcome = null,
        string? summary = null,
        IReadOnlyList<string>? artifacts = null,
        IReadOnlyList<string>? modifiedFiles = null,
        string? explicitDeliveryId = null,
        string? resolvedDeliveryId = null,
        bool settlementResolved = false,
        string? linkedCallerItemId = null,
        string? linkedTaskId = null,
        string? recipientOverride = null,
        bool pureConversation = false,
        AcpStructuredResultMessage? structuredResult = null,
        string? wireExitReason = null,
        bool fromTurnCompletion = false,
        bool taskProjectionBlocked = false,
        string? supersededDeliveryId = null,
        string? durableEventId = null,
        string? messageId = null,
        int? reservedRound = null,
        bool dispatch = true,
        bool deferDurableDeliveryState = false,
        CancellationToken ct = default)
    {
        var responderItem = _index.FindItem(responderItemId);
        var responderLabel = responderItem is not null ? FormatCallerLabel(responderItem) : responderItemId;
        var responderBridge = _sessions.Find(responderItemId);
        var canReportStructured = responderBridge?.CanReportStructuredResult ?? false;
        var tracksActiveDelivery = responderBridge is { TracksActiveDelivery: true };
        var activeTurnDeliveryId = responderBridge?.ActiveTurnDeliveryId;
        var structuredOutcome = CollabResults.NormalizeReportOutcome(structuredResult?.Outcome);
        var effectiveOutcome = isImplicitFallback ? null : outcome ?? structuredOutcome;
        var effectiveSummary = summary ?? structuredResult?.Summary;
        var effectiveArtifacts = artifacts ?? structuredResult?.Artifacts;
        var effectiveModifiedFiles = modifiedFiles ?? structuredResult?.ModifiedFiles;
        var recordOutcome = isImplicitFallback ? null : effectiveOutcome;
        var exitReason = wireExitReason
            ?? (isImplicitFallback
                ? (canReportStructured ? CollabResults.TentativeImplicitReport : CollabResults.AmbiguousTerminalOutput)
                : CollabResults.ExitReasonForOutcome(effectiveOutcome) ?? structuredResult?.ExitReason);
        var recordArtifacts = ExactStructuredReferences(effectiveArtifacts);
        var recordModifiedFiles = ExactStructuredReferences(effectiveModifiedFiles);
        var recordSummary = TruncateBody(string.IsNullOrWhiteSpace(effectiveSummary) ? message : effectiveSummary.Trim(), _policy.MaxReplyChars);
        var expectsResponse = !isImplicitFallback && !pureConversation
            && recordOutcome is CollabResults.Continue or CollabResults.NeedsInput;

        string? recipientId = null;
        var settledRecipientId = isImplicitFallback ? linkedCallerItemId : null;
        var settledCallerItemId = linkedCallerItemId;
        var settledTaskId = linkedTaskId;
        int round;
        int maxHops;
        string threadTitle;
        long replySeq;
        string? appendedMessageId = null;
        List<(string TaskId, long Seq)> matchingTasks = [];
        List<string>? extraRetiredDeliveries = null;
        List<string>? retiredTaskDeliveries = null;
        string? settledDeliveryId = null;
        var callerActivelyAwaiting = false;
        var alreadyProjected = false;
        CollabBatchRecord? reportBatch = null;
        var suppressIndividualWake = false;

        lock (_ledger.Gate)
        {
            if (!_ledger.Threads.TryGetValue(threadId, out var thread))
            {
                if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
                return ReplyRecord.Fail($"Unknown collaboration thread '{threadId}'.");
            }
            if (!thread.ParticipantItemIds.Contains(responderItemId, StringComparer.Ordinal))
            {
                if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
                return ReplyRecord.Fail($"You are not a participant of thread '{threadId}'.");
            }

            if (!string.IsNullOrWhiteSpace(supersededDeliveryId)
                && _ledger.FindPendingByDelivery(responderItemId, threadId, supersededDeliveryId) is null)
            {
                // This automatic fallback observed a turn that an explicit report already settled. It may have been
                // scheduled before that report acknowledged, but applying it last must not rewrite the authoritative
                // thread result, summary, delivery or status.
                return new ReplyRecord(
                    true, null, thread.Hops, null, ReplyDeliveryOutcome.Skipped, null, null, null, null, "", [], [], null, false, false);
            }

            // A retry of a durable report whose message already reached the thread (or aged out of the 40-message
            // persisted tail) must not append or settle again.
            var projectedMessage = !string.IsNullOrWhiteSpace(messageId)
                ? thread.Messages.FirstOrDefault(m => string.Equals(m.MessageId, messageId, StringComparison.Ordinal))
                : null;
            alreadyProjected = projectedMessage is not null
                || (!string.IsNullOrWhiteSpace(messageId)
                    && reservedRound is { } rr
                    && thread.Messages.Count > 0
                    && rr < thread.Messages[0].Round);

            // A racing cancel may settle the task while this reply is queued. Do not then flip the thread to agreed,
            // append its message or wake the owner: the cancellation owns the whole terminal transition.
            var threadTasks = _ledger.Tasks.Values
                .Where(t => t.ThreadId == threadId && t.TargetItemId == responderItemId)
                .ToList();
            if (fromTurnCompletion && threadTasks.Count > 0 && threadTasks.All(t => t.IsFinished))
            {
                return ReplyRecord.Fail("The task for this reply was already settled; no thread message or wakeup was recorded.");
            }
            if (alreadyProjected)
            {
                round = projectedMessage?.Round ?? reservedRound ?? thread.Hops;
                maxHops = thread.MaxHops;
                threadTitle = thread.Title;
                recipientId = !string.IsNullOrWhiteSpace(recipientOverride)
                    && !string.Equals(recipientOverride, responderItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(recipientOverride, StringComparer.Ordinal)
                        ? recipientOverride
                        : ResolveReplyRecipientLocked(thread, responderItemId);
                replySeq = thread.UpdatedSeq;
                appendedMessageId = messageId;
                settledDeliveryId = resolvedDeliveryId;
                if (!pureConversation && !taskProjectionBlocked)
                {
                    CollabTaskRecord? projectedTask = null;
                    if (!string.IsNullOrWhiteSpace(settledTaskId))
                    {
                        _ledger.Tasks.TryGetValue(settledTaskId, out projectedTask);
                    }
                    else if (!string.IsNullOrWhiteSpace(settledDeliveryId))
                    {
                        projectedTask = threadTasks.FirstOrDefault(t =>
                            string.Equals(t.ResultDeliveryId, settledDeliveryId, StringComparison.Ordinal)
                            || string.Equals(t.DeliveryId, settledDeliveryId, StringComparison.Ordinal));
                    }
                    else if (!string.IsNullOrWhiteSpace(settledCallerItemId))
                    {
                        projectedTask = threadTasks.FirstOrDefault(t =>
                            string.Equals(t.CallerItemId, settledCallerItemId, StringComparison.Ordinal));
                    }
                    if (projectedTask is not null
                        && _ledger.FindBatchForTask(projectedTask.TaskId) is { } memberBatch
                        && string.Equals(memberBatch.CallerItemId, projectedTask.CallerItemId, StringComparison.Ordinal))
                    {
                        reportBatch = memberBatch;
                    }
                }
            }
            else
            {
                void ApplySettled(PendingExpectation settled)
                {
                    settled.SettledExplicitly = true;
                    settledDeliveryId = settled.DeliveryId;
                    settledCallerItemId = settled.CallerItemId;
                    settledTaskId = settled.TaskId;
                    settledRecipientId = settled.CallerItemId;
                    _ledger.RemoveActiveWakeupByDeliveryId(responderItemId, settled.DeliveryId);
                }

                var runningTasks = _ledger.Tasks.Values
                    .Where(t => t.ThreadId == threadId && t.TargetItemId == responderItemId && !t.IsFinished)
                    .OrderByDescending(t => t.UpdatedSeq)
                    .ToList();
                var admittedDeliveryId = tracksActiveDelivery ? activeTurnDeliveryId : null;
                var admittedOpen = !string.IsNullOrWhiteSpace(admittedDeliveryId)
                    && !HasFinalReportForDelivery(thread, admittedDeliveryId);

                // Mark matching pending expectation settled so an explicit reply_thread won't fire again at end_turn
                // while preserving queued follow-ups for other threads/tasks on the same worker.
                if (isImplicitFallback)
                {
                    if (!string.IsNullOrWhiteSpace(explicitDeliveryId)
                        && _ledger.IsDeliveryClaimedByOther(explicitDeliveryId, durableEventId))
                    {
                        taskProjectionBlocked = true;
                        settledDeliveryId = null;
                    }
                    else
                    {
                        settledDeliveryId = string.IsNullOrWhiteSpace(explicitDeliveryId) ? null : explicitDeliveryId;
                    }
                }
                else if (pureConversation)
                {
                    // A pure conversational reply answers the latest speaker; it does not consume a delivery or change a task.
                }
                else if (settlementResolved)
                {
                    // A durable report resolved its settlement before the flush (including "no delivery"); it must
                    // never infer a delivery that arrived later.
                    if (!string.IsNullOrWhiteSpace(resolvedDeliveryId))
                    {
                        var intended = _ledger.FindPendingByDelivery(responderItemId, threadId, resolvedDeliveryId);
                        if (intended is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(intended.DeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                                settledCallerItemId ??= intended.CallerItemId;
                                settledTaskId ??= intended.TaskId;
                            }
                            else
                            {
                                ApplySettled(intended);
                            }
                        }
                        else if (!taskProjectionBlocked)
                        {
                            settledDeliveryId = resolvedDeliveryId;
                        }
                    }
                }
                else if (tracksActiveDelivery && !admittedOpen)
                {
                    // A typed repeat of a closed turn must not append, advance hops, rewrite thread outcome or wake a
                    // different participant. A genuine follow-up needs a new admitted delivery (send_message or a new turn).
                    return ReplyRecord.Fail(TypedReportRequiresOpenTurn);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(explicitDeliveryId))
                    {
                        if (tracksActiveDelivery
                            && !string.IsNullOrWhiteSpace(admittedDeliveryId)
                            && !string.Equals(explicitDeliveryId, admittedDeliveryId, StringComparison.Ordinal))
                        {
                            return ReplyRecord.Fail(
                                $"delivery_id '{explicitDeliveryId}' is not the active turn; the admitted delivery is '{admittedDeliveryId}'.");
                        }
                        if (_ledger.IsDeliveryClaimedByOther(explicitDeliveryId, durableEventId))
                        {
                            return ReplyRecord.Fail(
                                $"delivery_id '{explicitDeliveryId}' is already being settled by another report; no reply was recorded.");
                        }
                        var settled = _ledger.FindPendingByDelivery(responderItemId, threadId, explicitDeliveryId);
                        if (settled is not null)
                        {
                            ApplySettled(settled);
                        }
                        else
                        {
                            var anchored = runningTasks.FirstOrDefault(t =>
                                string.Equals(t.ResultDeliveryId, explicitDeliveryId, StringComparison.Ordinal)
                                || string.Equals(t.DeliveryId, explicitDeliveryId, StringComparison.Ordinal));
                            if (anchored is not null)
                            {
                                // The same turn may report progress and then a final result under one delivery.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = anchored.CallerItemId;
                                settledTaskId = anchored.TaskId;
                                settledRecipientId = anchored.CallerItemId;
                            }
                            else if (!string.IsNullOrWhiteSpace(linkedTaskId)
                                && runningTasks.FirstOrDefault(t => string.Equals(t.TaskId, linkedTaskId, StringComparison.Ordinal)) is { } linkedTask)
                            {
                                // A caller answer opens a new follow-up delivery on the still-running task; turn completion
                                // links that task explicitly, so the new delivery settles it without widening reply_thread.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = linkedTask.CallerItemId;
                                settledTaskId = linkedTask.TaskId;
                                settledRecipientId = linkedTask.CallerItemId;
                            }
                            else if (fromTurnCompletion && !string.IsNullOrWhiteSpace(linkedCallerItemId))
                            {
                                // Turn completion already popped the caller's follow-up pending (for example after reopening
                                // a completed task or on a thread-only remote turn). Keep its exact delivery and caller.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = linkedCallerItemId;
                                settledRecipientId = linkedCallerItemId;
                                var callerRunning = runningTasks
                                    .Where(t => string.Equals(t.CallerItemId, linkedCallerItemId, StringComparison.Ordinal))
                                    .ToList();
                                if (callerRunning.Count == 1)
                                {
                                    settledTaskId = callerRunning[0].TaskId;
                                }
                            }
                            else if (_ledger.Tasks.Values.Any(t =>
                                         t.ThreadId == threadId
                                         && t.TargetItemId == responderItemId
                                         && t.IsFinished
                                         && (string.Equals(t.ResultDeliveryId, explicitDeliveryId, StringComparison.Ordinal)
                                             || string.Equals(t.DeliveryId, explicitDeliveryId, StringComparison.Ordinal))))
                            {
                                return ReplyRecord.Fail(
                                    $"delivery_id '{explicitDeliveryId}' was already settled for this turn; a new turn needs a new delivery.");
                            }
                            else if (tracksActiveDelivery
                                && admittedOpen
                                && string.Equals(explicitDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                                && _ledger.FindSettledPendingByDelivery(responderItemId, threadId, explicitDeliveryId) is { } prior)
                            {
                                // The same admitted turn reported progress already; its final may still use that id.
                                settledDeliveryId = explicitDeliveryId;
                                settledCallerItemId = prior.CallerItemId;
                                settledTaskId = prior.TaskId;
                                settledRecipientId = prior.CallerItemId;
                            }
                            else
                            {
                                return ReplyRecord.Fail($"delivery_id '{explicitDeliveryId}' is not an open delivery for this thread; no reply was recorded.");
                            }
                        }
                    }
                    else if (tracksActiveDelivery)
                    {
                        // A live local GUI/PTY has active-turn evidence. An omitted report binds only to the admitted
                        // turn, stays bound through progress, and becomes unbound after that turn's final/end-turn.
                        if (admittedOpen)
                        {
                            var pending = _ledger.FindPendingByDelivery(responderItemId, threadId, admittedDeliveryId!);
                            if (pending is not null)
                            {
                                if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId, durableEventId))
                                {
                                    taskProjectionBlocked = true;
                                }
                                else
                                {
                                    ApplySettled(pending);
                                }
                            }
                            else if (_ledger.IsDeliveryClaimedByOther(admittedDeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                settledDeliveryId = admittedDeliveryId;
                                var prior = _ledger.FindSettledPendingByDelivery(responderItemId, threadId, admittedDeliveryId!);
                                if (prior is not null)
                                {
                                    settledCallerItemId = prior.CallerItemId;
                                    settledTaskId = prior.TaskId;
                                    settledRecipientId = prior.CallerItemId;
                                }
                                else
                                {
                                    var task = runningTasks.FirstOrDefault(t =>
                                        string.Equals(t.ResultDeliveryId, admittedDeliveryId, StringComparison.Ordinal)
                                        || string.Equals(t.DeliveryId, admittedDeliveryId, StringComparison.Ordinal));
                                    if (task is not null)
                                    {
                                        settledCallerItemId = task.CallerItemId;
                                        settledTaskId = task.TaskId;
                                        settledRecipientId = task.CallerItemId;
                                    }
                                }
                            }
                        }
                    }
                    else if (runningTasks.Count == 1)
                    {
                        var task = runningTasks[0];
                        var pending = _ledger.FindPendingForTaskOrCaller(responderItemId, threadId, task.TaskId, task.CallerItemId);
                        if (pending is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(pending.DeliveryId, durableEventId))
                            {
                                // Another durable writer holds this turn: append unbound text without finishing the task.
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                ApplySettled(pending);
                            }
                        }
                        else
                        {
                            // Inline answers consume no new pending. Keep the running turn's delivery as the anchor for its
                            // own final report instead of falling through to an unrelated participant's pending.
                            var anchor = string.IsNullOrWhiteSpace(task.ResultDeliveryId) ? task.DeliveryId : task.ResultDeliveryId;
                            if (!string.IsNullOrWhiteSpace(anchor))
                            {
                                if (_ledger.IsDeliveryClaimedByOther(anchor, durableEventId))
                                {
                                    taskProjectionBlocked = true;
                                }
                                else
                                {
                                    settledDeliveryId = anchor;
                                    settledCallerItemId = task.CallerItemId;
                                    settledTaskId = task.TaskId;
                                    settledRecipientId = task.CallerItemId;
                                }
                            }
                        }
                    }
                    else
                    {
                        PendingExpectation? settled = null;
                        if (runningTasks.Count > 1)
                        {
                            var runningTaskIds = runningTasks.Select(t => t.TaskId).ToHashSet(StringComparer.Ordinal);
                            settled = _ledger.FindPendingForRunningTasks(responderItemId, threadId, runningTaskIds);
                        }
                        if (settled is null && !string.IsNullOrWhiteSpace(activeTurnDeliveryId))
                        {
                            // Only the turn actually admitted to the foreground can be reported without an explicit id.
                            settled = _ledger.FindPendingByDelivery(responderItemId, threadId, activeTurnDeliveryId);
                        }
                        if (settled is null && !tracksActiveDelivery)
                        {
                            // Legacy/remote bridges have no active-turn evidence; keep their old thread fallback.
                            settled = _ledger.FindPendingForExplicitSettlement(responderItemId, threadId, null);
                        }
                        if (settled is not null)
                        {
                            if (_ledger.IsDeliveryClaimedByOther(settled.DeliveryId, durableEventId))
                            {
                                taskProjectionBlocked = true;
                            }
                            else
                            {
                                ApplySettled(settled);
                            }
                        }
                        // No active delivery match: keep this an unbound supplemental reply. Never fall through to another
                        // participant's queued pending expectation.
                    }
                }

                // A late report may append its message, but it must not turn a cancelled negotiation back into a
                // successful one; cancellation is already the authoritative outcome for this thread.
                if (thread.Status != CollabThreadStatus.Cancelled)
                {
                    thread.Status = status switch
                    {
                        "continue" when thread.Hops >= thread.MaxHops => CollabThreadStatus.PausedBudget,
                        "agreed" => CollabThreadStatus.Agreed,
                        "blocked" => CollabThreadStatus.Blocked,
                        _ => CollabThreadStatus.Active,
                    };
                }

                // A durable report reserved its round before the event was flushed; keep it when it is still the next one.
                var nextRound = Math.Max(thread.Hops + 1, reservedRound ?? 0);
                thread.Hops = nextRound;
                round = nextRound;
                maxHops = thread.MaxHops;
                threadTitle = thread.Title;
                var preferredRecipient = !string.IsNullOrWhiteSpace(recipientOverride) ? recipientOverride : settledRecipientId;
                recipientId = !string.IsNullOrWhiteSpace(preferredRecipient)
                    && !string.Equals(preferredRecipient, responderItemId, StringComparison.Ordinal)
                    && thread.ParticipantItemIds.Contains(preferredRecipient, StringComparer.Ordinal)
                        ? preferredRecipient
                        : ResolveReplyRecipientLocked(thread, responderItemId);

                appendedMessageId = messageId ?? _ledger.NextId("msg");
                _ledger.AppendMessage(thread, new CollabMessageRecord
                {
                    MessageId = appendedMessageId,
                    ThreadId = threadId,
                    FromItemId = responderItemId,
                    FromLabel = responderLabel,
                    FromAgentId = responderItem?.AgentId,
                    ToItemId = recipientId,
                    ToLabel = recipientId is not null && _index.FindItem(recipientId) is { } rec ? FormatCallerLabel(rec) : null,
                    Round = round,
                    Text = TruncateBody(message, _policy.MaxReplyChars),
                    Status = status,
                    Outcome = recordOutcome,
                    Summary = recordSummary,
                    Artifacts = [.. recordArtifacts],
                    ModifiedFiles = [.. recordModifiedFiles],
                    DeliveryId = settledDeliveryId,
                    ExitReason = exitReason,
                });
                replySeq = thread.UpdatedSeq;

                if (durableEventId is not null && round != reservedRound)
                {
                    // A concurrent message advanced the thread while save #1 was in flight; persist the settled round
                    // so live and post-restart replays match the first acknowledgement.
                    UpdateDurableEventPayloadLocked(durableEventId, p => p["round"] = round);
                }

                // A reply answers one delivery. Only that delivery's task, or a thread-only follow-up from the same
                // caller, may change; a pure conversation, a claimed turn or another participant's request leaves tasks alone.
                var taskOwnerItemId = settledCallerItemId;
                if (!pureConversation && !taskProjectionBlocked)
                {
                    foreach (var task in _ledger.Tasks.Values)
                    {
                        if (task.ThreadId != threadId || task.TargetItemId != responderItemId || task.IsFinished) continue;
                        if (!string.IsNullOrWhiteSpace(settledTaskId))
                        {
                            if (!string.Equals(task.TaskId, settledTaskId, StringComparison.Ordinal)) continue;
                        }
                        else if (string.IsNullOrWhiteSpace(taskOwnerItemId)
                            || !string.Equals(task.CallerItemId, taskOwnerItemId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        var memberBatch = _ledger.FindBatchForTask(task.TaskId);
                        var ownedMember = memberBatch is not null
                            && string.Equals(memberBatch.CallerItemId, task.CallerItemId, StringComparison.Ordinal);
                        var batchFinal = ownedMember && !isImplicitFallback
                            && recordOutcome is not (CollabResults.NeedsInput or CollabResults.Continue);
                        if (ownedMember && !batchFinal)
                        {
                            // A batch member's progress or tentative end-of-turn text is recorded, but only an explicit
                            // final report settles its task for an all batch.
                            _ledger.SetTaskStatus(task, CollabTaskStatus.Running, "Progress reported", recordSummary);
                        }
                        else if (recordOutcome is CollabResults.NeedsInput or CollabResults.Continue)
                        {
                            task.LatestActivity = recordOutcome == CollabResults.NeedsInput
                                ? "Waiting for caller input"
                                : "Continuing";
                            task.ResultSummary = recordSummary;
                        }
                        else
                        {
                            _ledger.SetTaskStatus(
                                task,
                                status == "blocked" ? CollabTaskStatus.Failed : CollabTaskStatus.Completed,
                                isImplicitFallback ? "Turn ended (reported automatically)" : status == "agreed" ? "Agreed & completed" : "Blocked",
                                recordSummary,
                                exitReason);
                            // Drop any superseded deferred/follow-up pending bound strictly to this now-finished task.
                            _ledger.RemovePendingByTaskId(responderItemId, task.TaskId, retiredTaskDeliveries ??= [], onlyDeferred: true);
                        }
                        if (ownedMember)
                        {
                            var member = memberBatch!.Members.FirstOrDefault(m => string.Equals(m.TaskId, task.TaskId, StringComparison.Ordinal));
                            if (member is not null)
                            {
                                // A turn-end fallback is only tentative; it must never replace an explicit report.
                                if (isImplicitFallback)
                                {
                                    member.TentativeReported = true;
                                }
                                else
                                {
                                    member.Reported = true;
                                }
                                if (!isImplicitFallback || !member.Reported)
                                {
                                    member.ReportStatus = status;
                                    member.ReportText = recordSummary;
                                    member.ReportedAt = DateTimeOffset.UtcNow;
                                }
                                _ledger.Touch(memberBatch);
                            }
                            reportBatch = memberBatch;
                        }
                        task.Outcome = recordOutcome;
                        task.ExitReason = exitReason;
                        task.ReportedSummary = recordSummary;
                        task.ResultDeliveryId = settledDeliveryId;
                        task.Artifacts = [.. recordArtifacts];
                        task.ModifiedFiles = [.. recordModifiedFiles];
                        _ledger.Touch(task);
                        matchingTasks.Add((task.TaskId, task.UpdatedSeq));
                    }
                }
            }

            suppressIndividualWake = reportBatch is not null;

            // If the recipient is already blocked in await_events watching this thread/task,
            // _ledger.SignalWaiters() will deliver the reply inline — skip queueing a duplicate wakeup turn.
            if (recipientId is not null && dispatch && !suppressIndividualWake)
            {
                var taskIds = matchingTasks.Select(m => m.TaskId).ToList();
                callerActivelyAwaiting = _ledger.Waiters.Any(w =>
                    !w.IsCancelled && w.CallerItemId == recipientId && w.Matches(threadId, taskIds));
                // An inline answer reaches the waiter just as a wakeup prompt does: stop showing the question as open.
                if (callerActivelyAwaiting && !pureConversation)
                {
                    MarkNeedsInputAnsweredLocked(threadId, recipientId, responderItemId, expectsResponse);
                }
            }
            if (retiredTaskDeliveries is { Count: > 0 })
            {
                extraRetiredDeliveries = retiredTaskDeliveries;
            }

            // The reservation has done its job once the thread projection is decided; failed writes and failed
            // projections released it earlier.
            if (durableEventId is not null) _ledger.ReleaseDeliveryClaim(durableEventId);
        }
        FlushReadyDeferredTurns();

        if (!alreadyProjected && !string.IsNullOrWhiteSpace(settledDeliveryId))
        {
            _deliveryTracker.UntrackDelivery(_sessions.Find(responderItemId), settledDeliveryId);
        }
        if (extraRetiredDeliveries is { Count: > 0 })
        {
            _deliveryTracker.UntrackDeliveries(_sessions.Find(responderItemId), extraRetiredDeliveries);
        }

        if (!alreadyProjected)
        {
            var settledTaskIds = matchingTasks.Count > 0 ? matchingTasks.Select(m => m.TaskId).ToList() : null;
            _ledger.SignalWaiters(threadId, settledTaskIds);
            RaiseChangedForItems(CollabChangeKind.Topology, responderItemId, recipientId);
        }

        var batchWakeDelivered = false;
        var batchWakeDeferred = false;
        var batchWakeFailed = false;
        var batchWakeAlreadyTriggered = false;
        var settlementSaveFailed = false;
        var persistedDispatchMarker = false;
        if (reportBatch is not null && dispatch)
        {
            var settlement = await TrySettleBatchAsync(reportBatch, durableEventId, ct).ConfigureAwait(false);
            batchWakeDelivered = settlement.Delivered;
            batchWakeDeferred = settlement.Deferred;
            settlementSaveFailed = settlement.SaveFailed;
            batchWakeAlreadyTriggered = settlement.Triggered && !settlement.WakeAttemptedByThisCall;
            batchWakeFailed = settlement.Triggered && settlement.WakeAttemptedByThisCall && !settlement.Delivered && !settlement.Deferred;
            persistedDispatchMarker = durableEventId is not null && settlement.WakeAttemptedByThisCall;
        }

        var dispatchMarkerSaved = true;
        if (durableEventId is not null && dispatch && !suppressIndividualWake)
        {
            // Written before the bridge is called: after a crash this becomes "ambiguous", never a silent re-send.
            // If it cannot be saved, roll back the in-memory state and do not dispatch: an untracked wake could never
            // be recovered as ambiguous, and a stale in-memory "dispatching" marker must not misclassify skipped reports.
            string? priorState;
            lock (_ledger.Gate) { priorState = _ledger.FindEvent(durableEventId)?.State; }
            dispatchMarkerSaved = SetDurableEventState(durableEventId, "dispatching");
            if (!dispatchMarkerSaved && priorState is not null)
            {
                lock (_ledger.Gate) { _ledger.TrySetEventState(durableEventId, priorState); }
            }
            persistedDispatchMarker = dispatchMarkerSaved;
        }

        var deliveryOutcome = ReplyDeliveryOutcome.Skipped;
        string? deliveryError = null;
        if (recipientId is not null && dispatch)
        {
            if (suppressIndividualWake)
            {
                if (batchWakeDelivered)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Delivered;
                }
                else if (batchWakeDeferred)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.QueuedForIdle;
                }
                else if (batchWakeFailed)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Failed;
                    deliveryError = "batch_settlement_wake_not_delivered";
                }
                else if (batchWakeAlreadyTriggered)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Skipped;
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.BatchedPendingSeal;
                }
            }
            else if (recipientId.StartsWith("remote:", StringComparison.Ordinal))
            {
                if (!dispatchMarkerSaved)
                {
                    deliveryError = "dispatch_marker_not_saved";
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.AwaitingMirror;
                }
            }
            else if (callerActivelyAwaiting)
            {
                deliveryOutcome = ReplyDeliveryOutcome.DeliveredViaAwait;
            }
            else if (!dispatchMarkerSaved)
            {
                deliveryError = "dispatch_marker_not_saved";
            }
            else if (_policy.WakeCallerOnReply)
            {
                var wakeup = CollabEnvelope.Reply(
                    threadId, threadTitle, responderLabel, round, maxHops, status, TruncateBody(message, _policy.MaxReplyChars),
                    autoReportedFromSessionId: isImplicitFallback ? responderItemId : null);
                var shouldExpectFollowUp = status == "continue" && round < maxHops;
                var wakeupDeliveryId = _ledger.NextId("wkp");
                var queuedWakeup = new QueuedWakeup(
                    wakeupDeliveryId,
                    threadId,
                    replySeq,
                    matchingTasks,
                    sessionEpoch: 0);
                var delivered = await DeliverEnvelopeCoreAsync(
                    recipientId,
                    wakeup,
                    threadId,
                    taskId: null,
                    expectReply: shouldExpectFollowUp,
                    callerItemId: responderItemId,
                    wakeup: queuedWakeup,
                    reopenCompletedTask: shouldExpectFollowUp,
                    ct: ct).ConfigureAwait(false);
                if (delivered)
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Delivered;
                    lock (_ledger.Gate)
                    {
                        if (!pureConversation)
                        {
                            MarkNeedsInputAnsweredLocked(threadId, recipientId, responderItemId, expectsResponse);
                        }
                    }
                    _ledger.SignalWaiters();
                    RaiseChangedForItems(CollabChangeKind.Topology, responderItemId, recipientId);
                }
                else
                {
                    deliveryOutcome = ReplyDeliveryOutcome.Failed;
                    deliveryError = "wakeup_not_accepted";
                }
            }
        }

        if (durableEventId is not null && dispatch && !deferDurableDeliveryState)
        {
            var finalState = deliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered or ReplyDeliveryOutcome.DeliveredViaAwait => "delivered",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.BatchedPendingSeal or ReplyDeliveryOutcome.QueuedForIdle => "recorded",
                _ => "skipped",
            };
            var finalDelivery = deliveryOutcome switch
            {
                ReplyDeliveryOutcome.Delivered => "delivered",
                ReplyDeliveryOutcome.DeliveredViaAwait => "delivered_via_await",
                ReplyDeliveryOutcome.Failed => "failed",
                ReplyDeliveryOutcome.BatchedPendingSeal => "batched_pending_seal",
                ReplyDeliveryOutcome.QueuedForIdle => "queued_for_idle",
                _ => "skipped",
            };
            var outcomePersisted = SetDurableEventState(durableEventId, finalState, finalDelivery);
            if (!outcomePersisted && persistedDispatchMarker)
            {
                deliveryOutcome = ReplyDeliveryOutcome.Ambiguous;
                deliveryError = "delivery_outcome_not_saved";
                SetDurableEventState(durableEventId, "ambiguous", "ambiguous", deliveryError: deliveryError);
            }
        }

        return new ReplyRecord(
            true,
            null,
            round,
            recipientId,
            deliveryOutcome,
            deliveryError,
            appendedMessageId,
            settledDeliveryId,
            recordOutcome,
            recordSummary,
            recordArtifacts,
            recordModifiedFiles,
            exitReason,
            reportBatch is not null,
            settlementSaveFailed,
            batchWakeAlreadyTriggered);
    }

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn: null, structuredResult: null, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult: null, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult, exitReason: null);

    public void NotifyTurnCompleted(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason) =>
        NotifyTurnCompletedCore(itemId, finalAssistantText, turn, structuredResult, exitReason);

    private void NotifyTurnCompletedCore(string itemId, string? finalAssistantText, CollabTurnRef? turn, AcpStructuredResultMessage? structuredResult, string? exitReason)
    {
        var hasTurnIdentity = turn is not null;
        // When a bridge explicitly reports a manual/unrelated turn (non-null CollabTurnRef with no identity),
        // never consume any pending collaboration expectation.
        if (hasTurnIdentity && !turn!.HasIdentity)
        {
            return;
        }

        PendingExpectation? pending = null;
        PendingExpectation? claimedPending = null;
        var deferred = false;
        lock (_ledger.Gate)
        {
            var candidate = hasTurnIdentity
                ? _ledger.FindPendingForDelivery(itemId, turn!.ThreadId, turn.TaskId, turn.DeliveryId)
                : (_ledger.Pending.TryGetValue(itemId, out var list)
                    ? list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred)
                    : null);
            if (candidate is not null && _ledger.IsDeliveryClaimedByOther(candidate.DeliveryId))
            {
                // A durable report is already reserving this turn. Do not consume the pending or finish its task;
                // record the automatic text as an unbound tentative message and leave settlement to the owner.
                claimedPending = candidate;
            }
            else if (candidate is { TaskId: { Length: > 0 } candidateTaskId } && _ledger.HasUnfinishedChildTask(candidateTaskId))
            {
                candidate.Deferred = true;
                deferred = true;
            }
            else
            {
                pending = _ledger.TakePendingForTurn(
                    itemId,
                    turn?.ThreadId,
                    turn?.TaskId,
                    hasTurnIdentity: hasTurnIdentity,
                    deliveryId: turn?.DeliveryId);
            }
        }
        if (deferred) return;

        var summary = structuredResult?.Summary is { } structuredSummary && !string.IsNullOrWhiteSpace(structuredSummary)
            ? TruncateBody(structuredSummary.Trim(), _policy.MaxReplyChars)
            : string.IsNullOrWhiteSpace(finalAssistantText)
                ? "(Target session finished its turn with no final text output.)"
                : TruncateBody(finalAssistantText.Trim(), _policy.MaxReplyChars);

        if (claimedPending is not null)
        {
            if (claimedPending.ThreadId is { Length: > 0 } claimedThreadId)
            {
                _ = Task.Run(() => RecordReplyAndWakeAsync(
                    itemId,
                    claimedThreadId,
                    summary,
                    status: _policy.ImplicitReplyStatus,
                    isImplicitFallback: true,
                    linkedCallerItemId: claimedPending.CallerItemId,
                    linkedTaskId: claimedPending.TaskId,
                    taskProjectionBlocked: true,
                    supersededDeliveryId: claimedPending.DeliveryId,
                    dispatch: false,
                    ct: CancellationToken.None));
            }
            return;
        }

        var currentBridge = _sessions.Find(itemId);
        _deliveryTracker.UntrackDelivery(currentBridge, pending?.DeliveryId);
        if (!string.IsNullOrWhiteSpace(turn?.DeliveryId)
            && !string.Equals(turn.DeliveryId, pending?.DeliveryId, StringComparison.Ordinal))
        {
            _deliveryTracker.UntrackDelivery(currentBridge, turn.DeliveryId);
        }

        if (pending is null)
        {
            // Open remote progress keeps its pending expectation deferred until the final report; a turn completion
            // with no matching open pending is already closed/consumed and must not settle another active delivery.
            return;
        }

        var outcome = CollabResults.NormalizeReportOutcome(structuredResult?.Outcome);
        var status = outcome is not null ? CollabResults.StatusFromOutcome(outcome) : _policy.ImplicitReplyStatus;
        if (pending.ThreadId is { } tid)
        {
            _ = Task.Run(() => RecordReplyAndWakeAsync(
                itemId,
                tid,
                summary,
                status,
                isImplicitFallback: outcome is null,
                explicitDeliveryId: pending.DeliveryId,
                linkedCallerItemId: pending.CallerItemId,
                linkedTaskId: pending.TaskId,
                structuredResult: structuredResult,
                wireExitReason: exitReason,
                fromTurnCompletion: true,
                ct: CancellationToken.None));
            return;
        }

        if (pending.TaskId is { } taskId)
        {
            lock (_ledger.Gate)
            {
                if (_ledger.Tasks.TryGetValue(taskId, out var task) && !task.IsFinished)
                {
                    if (structuredResult is not null) ApplyStructuredResult(task, structuredResult);
                    var exit = structuredResult?.ExitReason;
                    if (string.IsNullOrWhiteSpace(exit)) exit = exitReason;
                    if (string.IsNullOrWhiteSpace(exit)) exit = outcome == CollabResults.Agreed ? CollabExitReasons.Agreed : null;
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Completed, "Completed", summary, exit);
                    _ledger.Touch(task);
                }
            }
            FlushReadyDeferredTurns();
            _ledger.SignalWaiters();
            RaiseChangedForItems(CollabChangeKind.Topology, pending.CallerItemId, itemId);
            SettleBatchesForTasks([taskId]);
        }
    }

    private Task<bool> DeliverEnvelopeAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        CancellationToken ct) =>
        DeliverEnvelopeCoreAsync(
            targetItemId,
            envelope,
            threadId,
            taskId,
            expectReply,
            callerItemId,
            wakeup: null,
            reopenCompletedTask: false,
            ct: ct);

    private async Task<bool> DeliverEnvelopeCoreAsync(
        string targetItemId,
        string envelope,
        string? threadId,
        string? taskId,
        bool expectReply,
        string callerItemId,
        QueuedWakeup? wakeup,
        bool reopenCompletedTask,
        CancellationToken ct,
        string? reservedDeliveryId = null,
        bool requireIdle = false)
    {
        if (_index.FindItem(targetItemId) is not { } targetItem || _index.FindProjectOf(targetItemId) is not { } targetProject) return false;
        if (await _sessions.EnsureAsync(targetProject, targetItem, ct).ConfigureAwait(false) is not { } bridge) return false;

        var deliveryId = wakeup?.DeliveryId ?? reservedDeliveryId ?? _ledger.NextId("dlv");
        var lifetime = _deliveryTracker.GetOrCreateLifetime(bridge);
        if (!_deliveryTracker.TryBeginDelivery(lifetime, targetItemId, deliveryId, ct, out var capturedGen, out var inFlight)
            || inFlight is null)
        {
            return false;
        }

        var callerTerminal = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;
        var callerTerminalLinkId = callerTerminal?.CurrentLinkId;

        PendingExpectation? expectation = null;
        var shouldProceed = true;
        var abortedBeforeDelivery = false;
        lock (_ledger.Gate)
        {
            if (!string.IsNullOrWhiteSpace(taskId)
                && _ledger.Tasks.TryGetValue(taskId, out var existingTask)
                && existingTask.IsFinished)
            {
                shouldProceed = false;
                abortedBeforeDelivery = true;
            }
            else if (wakeup is not null)
            {
                if (_ledger.IsWakeupReadConsumed(targetItemId, wakeup))
                {
                    shouldProceed = false;
                }
                else
                {
                    _ledger.AddActiveWakeup(targetItemId, wakeup);
                }
            }

            if (shouldProceed && expectReply)
            {
                // A caller's follow-up/answer on a thread with exactly one running task it owns belongs to that task.
                // Without this, the new delivery would be taskless and its final could not settle the open task.
                var expectationTaskId = taskId;
                if (string.IsNullOrWhiteSpace(expectationTaskId) && !string.IsNullOrWhiteSpace(threadId))
                {
                    var owned = _ledger.Tasks.Values
                        .Where(t => !t.IsFinished
                            && t.ThreadId == threadId
                            && t.TargetItemId == targetItemId
                            && string.Equals(t.CallerItemId, callerItemId, StringComparison.Ordinal))
                        .ToList();
                    if (owned.Count == 1) expectationTaskId = owned[0].TaskId;
                }
                var dispatchedAcceptedSeq = _ledger.GetLatestAcceptedDeliverySeq(targetItemId, threadId);
                expectation = new PendingExpectation(
                    callerItemId,
                    expectationTaskId,
                    threadId,
                    DateTimeOffset.UtcNow,
                    deliveryId: deliveryId,
                    wakeupSeq: wakeup?.ReplySeq,
                    reopenCompletedTask: reopenCompletedTask,
                    callerTerminalLinkId: callerTerminalLinkId,
                    transferCallerTerminalOwnership: !string.IsNullOrWhiteSpace(expectationTaskId) && !string.IsNullOrWhiteSpace(callerTerminalLinkId),
                    expectedInitialTaskOwnershipEpoch: !string.IsNullOrWhiteSpace(expectationTaskId) ? _ledger.GetTaskOwnershipEpoch(expectationTaskId) : null,
                    callerTerminalSession: callerTerminal,
                    dispatchedAcceptedSeq: dispatchedAcceptedSeq);
                _ledger.EnqueuePending(targetItemId, expectation);
            }
        }

        if (!shouldProceed)
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            return !abortedBeforeDelivery; // Already read via await_events/read_session -> true; task cancelled before delivery -> false.
        }

        bool ShouldCommit()
        {
            if (inFlight.IsCancelled || !lifetime.IsActive(capturedGen)) return false;
            if (wakeup is not null && wakeup.Revoked) return false;
            return true;
        }

        var request = new CollabDeliveryRequest(
            PromptText: envelope,
            ThreadId: threadId,
            TaskId: taskId,
            DeliveryId: deliveryId,
            ExpectReply: expectReply,
            ShouldCommit: ShouldCommit,
            RequireIdle: requireIdle,
            CompleteLandedPaste: wakeup is not null && !expectReply);

        var delivered = false;
        var cancelledByDeliverySignal = false;
        try
        {
            delivered = await bridge.DeliverCollabPromptAsync(request, inFlight.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (inFlight.IsCancelled && !ct.IsCancellationRequested)
        {
            cancelledByDeliverySignal = true;
            delivered = false;
        }
        catch
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            throw;
        }
        finally
        {
            _deliveryTracker.EndInFlight(targetItemId, deliveryId, inFlight);
        }

        if (cancelledByDeliverySignal)
        {
            lock (_ledger.Gate)
            {
                if (expectation is not null) _ledger.RemovePending(targetItemId, expectation);
                if (wakeup is not null) _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
            _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            return false;
        }

        var callerTerminalAfter = !string.IsNullOrWhiteSpace(callerItemId) && callerItemId != "user"
            ? _terminalSessions?.Find(callerItemId)
            : null;

        if (delivered)
        {
            var stillValid = true;
            lock (_ledger.Gate)
            {
                if (expectation is not null)
                {
                    if (_ledger.HasPendingReference(targetItemId, expectation) && !expectation.Accepted)
                    {
                        stillValid = AcceptPendingDeliveryLocked(
                            targetItemId,
                            expectation,
                            bridge,
                            callerTerminalAfter,
                            markDispatched: false);
                    }
                    else if (!_ledger.HasPendingReference(targetItemId, expectation))
                    {
                        // Pending was already explicitly settled or removed while DeliverCollabPromptAsync ran (e.g., #40).
                        stillValid = true;
                    }
                }
                if (wakeup is not null && stillValid)
                {
                    _ledger.MarkWakeupManagedLifetime(targetItemId, deliveryId);
                }
            }

            if (!stillValid)
            {
                bridge.CancelQueuedCollabPrompts(new CollabTurnRef(threadId, taskId, deliveryId));
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
                return false;
            }

            // One-way deliveries without pending expectations or active wakeups don't need lifetime retention once dispatched.
            if (!expectReply && wakeup is null)
            {
                _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
            }
            return true;
        }

        // Delivery rejected by bridge -> roll back expectation & wakeup and release lifetime tracking.
        lock (_ledger.Gate)
        {
            if (expectation is not null)
            {
                _ledger.RemovePending(targetItemId, expectation);
            }
            if (wakeup is not null)
            {
                _ledger.RemoveActiveWakeup(targetItemId, wakeup);
            }
        }
        _deliveryTracker.UntrackDeliveryForOwner(lifetime, deliveryId);
        return false;
    }


    private string? ValidateBatchForDelegationLocked(string callerItemId, string? batchId)
    {
        if (string.IsNullOrWhiteSpace(batchId)) return null;
        if (_ledger.FindBatch(batchId) is not { } batch
            || !string.Equals(batch.CallerItemId, callerItemId, StringComparison.Ordinal))
        {
            return $"Unknown batch '{batchId}'.";
        }
        if (batch.State != CollabBatchState.Open)
        {
            return $"Batch '{batchId}' is {batch.State.ToKey()}; delegate before batch_seal.";
        }
        return null;
    }

    /* ==================== Nested Delegation Ownership ==================== */

    private CollabTurnRef? ReadCallerActiveTurn(string callerItemId)
    {
        var bridge = _sessions.Find(callerItemId);
        if (bridge is { TracksActiveTurn: true })
        {
            if (!bridge.HasActiveTurn) return null;
            return bridge.ActiveCollabTurn ?? new CollabTurnRef(ExternalTurnKey: $"manual:{callerItemId}");
        }
        if (bridge is { CanInferPendingOwnership: false })
        {
            return null;
        }
        lock (_ledger.Gate)
        {
            if (_ledger.Pending.TryGetValue(callerItemId, out var list))
            {
                var head = list.FirstOrDefault(p => !p.SettledExplicitly && !p.Deferred);
                if (head is not null)
                {
                    return new CollabTurnRef(head.ThreadId, head.TaskId, head.DeliveryId);
                }
            }
        }
        return null;
    }

    private void RecordDelegatedChildOwnershipLocked(
        string callerItemId,
        string childTaskId,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId)
    {
        if (!string.IsNullOrWhiteSpace(callerTerminalLinkId))
        {
            _ledger.SetCallerTerminalLink(childTaskId, callerTerminalLinkId);
        }
        if (callerActiveTurn is null) return;

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ExternalTurnKey))
        {
            _ledger.SetExternalTurnOwner(childTaskId, callerActiveTurn.ExternalTurnKey);
        }

        // The parent task may exist only on the origin computer; the child still belongs to this host turn.
        _ledger.SetDeferredTurnOwner(childTaskId, callerItemId, callerActiveTurn);

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.TaskId)
            && _ledger.Tasks.TryGetValue(callerActiveTurn.TaskId, out var explicitParent)
            && !explicitParent.IsFinished)
        {
            _ledger.SetParentTask(childTaskId, explicitParent.TaskId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(callerActiveTurn.ThreadId))
        {
            var matchingParent = _ledger.Tasks.Values.FirstOrDefault(t =>
                !t.IsFinished
                && string.Equals(t.TargetItemId, callerItemId, StringComparison.Ordinal)
                && string.Equals(t.ThreadId, callerActiveTurn.ThreadId, StringComparison.Ordinal));
            if (matchingParent is not null)
            {
                _ledger.SetParentTask(childTaskId, matchingParent.TaskId);
            }
        }
    }

    /* ==================== Remote Hosts ==================== */

    /// <summary>The caller needs the mirror to follow its delivery through the host's structured turn attribution.</summary>
    private const string RemoteGuaranteeReplyCorrelation = "reply_correlation";
    /// <summary>The caller needs a typed stop kind so a manual stop, ordinary end and lost agent stay distinct.</summary>
    private const string RemoteGuaranteeStopReasons = "stop_reasons";

    /// <summary>
    /// Checks what a remote delegate needs against what the host advertised in hello. Null when every guarantee is
    /// available (or none was asked for); otherwise a message naming the missing guarantees and the capability.
    /// </summary>
    private static string? ValidateGuaranteeNames(IReadOnlyList<string>? guarantees)
    {
        if (guarantees is not { Count: > 0 }) return null;
        foreach (var raw in guarantees)
        {
            var key = raw.Trim().ToLowerInvariant();
            if (key.Length == 0) continue;
            if (key is not (RemoteGuaranteeReplyCorrelation or RemoteGuaranteeStopReasons))
            {
                return $"Unknown remote guarantee '{raw}'. Supported guarantees: {RemoteGuaranteeReplyCorrelation}, {RemoteGuaranteeStopReasons}.";
            }
        }
        return null;
    }

    private static string? CheckRemoteGuarantees(ICollabRemoteHost host, string hostName, IReadOnlyList<string>? guarantees)
    {
        if (guarantees is not { Count: > 0 }) return null;
        List<string> missing = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var raw in guarantees)
        {
            var key = raw.Trim().ToLowerInvariant();
            if (key.Length > 0 && !seen.Add(key)) continue;
            switch (key)
            {
                case RemoteGuaranteeReplyCorrelation:
                    if (!host.SupportsCollabRemote) missing.Add(key);
                    break;
                case RemoteGuaranteeStopReasons:
                    if (!host.SupportsCollabStopReasons) missing.Add(key);
                    break;
                case "":
                    break;
                default:
                    return $"Unknown remote guarantee '{raw}'. Supported guarantees: {RemoteGuaranteeReplyCorrelation}, {RemoteGuaranteeStopReasons}.";
            }
        }
        if (missing.Count == 0) return null;
        var capability = missing.Contains(RemoteGuaranteeStopReasons, StringComparer.Ordinal)
            ? RemoteMethods.CapabilityCollabStopReasons
            : RemoteMethods.CapabilityCollabRemote;
        return $"{hostName} cannot promise {string.Join(", ", missing)}: Octopus there does not advertise {capability}. Update Octopus on that computer, or omit remote_guarantees.";
    }

    /// <summary>
    /// Starts <paramref name="definition"/> in a project of a paired host and follows it like a spawned child: same task,
    /// thread and wake-up, its permission cards raised here, its answer taken from the host's timeline.
    /// </summary>
    private async Task<JsonObject> DelegateToRemoteAsync(
        string callerItemId,
        Project project,
        AgentDefinition definition,
        CollabDelegateRequest request,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId,
        CancellationToken ct,
        DeviceDelegation? device = null)
    {
        var goal = request.Goal;
        // A device delegation has its own switch (checked by the caller); a remote project needs remote hosts on.
        var remotes = device is null ? RemoteHosts : _remoteHostsFactory?.Invoke();
        if (remotes is null)
        {
            return ToolError("Delegating to other computers is turned off in Octopus settings (Agents → collaboration).");
        }
        var hostId = device?.HostId ?? project.RemoteHost!;
        var hostName = remotes.HostName(hostId);
        var remoteProjectId = device?.Workspace.Device!.RemoteProjectId ?? project.RemoteId!;
        var workingDirectory = device?.Workspace.Path ?? project.Path;
        var isolationKey = device is null ? "shared" : "worktree";
        // The host has no plan mode or collab worktrees over the wire yet; refuse rather than silently widen access.
        var requestedIsolation = device is null ? ParseIsolation(request.Isolation) : CollabIsolationMode.Worktree;
        if (device is null && requestedIsolation is { } wanted && !_policy.AllowsRemoteIsolation(wanted))
        {
            return ToolError($"Isolation '{IsolationToKey(wanted)}' cannot be enforced on {hostName}; omit isolation there, or delegate locally to use it.");
        }
        var callerItem = _index.FindItem(callerItemId);
        if (callerItem is null)
        {
            return ToolError("Caller session could not be resolved.");
        }

        ICollabRemoteHost host;
        try
        {
            host = await remotes.ConnectAsync(hostId, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} cannot be reached right now ({e.Message}).");
        }
        if (!host.SupportsAcpGui)
        {
            return ToolError($"{hostName} runs an Octopus version without GUI conversations, so a delegate there cannot be followed. Update Octopus on that computer.");
        }
        if (ValidateGuaranteeNames(request.RemoteGuarantees) is { } nameError)
        {
            return ToolError(nameError);
        }
        if (ParseSurface(request.Surface) == AgentSurface.Terminal && request.RemoteGuarantees is { Count: > 0 } terminalGuarantees)
        {
            var names = terminalGuarantees.Select(g => g.Trim().ToLowerInvariant()).Distinct(StringComparer.Ordinal);
            return ToolError($"A terminal delegate on {hostName} cannot provide {string.Join(", ", names)} over the remote protocol; request a GUI delegate or omit remote_guarantees.");
        }
        if (CheckRemoteGuarantees(host, hostName, request.RemoteGuarantees) is { } guaranteeError)
        {
            return ToolError(guaranteeError);
        }

        var taskId = _ledger.NextId("task");
        var threadId = _ledger.NextId("t");
        var initialDeliveryId = _ledger.NextId("dlv");
        var title = request.Title?.Trim();
        if (string.IsNullOrWhiteSpace(title)) title = $"{definition.Name} · {TruncateTitle(goal, 28)}";
        var callerLabel = FormatCallerLabel(callerItem);
        if (device is not null)
        {
            goal += $"\n\n(You run on {hostName}, in the git worktree {workingDirectory} on branch {device.Workspace.Branch}, "
                + $"made from {ShortSha(device.BaseCommit)} of the caller's checkout. Commit your work on that branch; nothing is merged automatically.)";
        }
        var prompt = CollabEnvelope.Delegation(taskId, threadId, callerLabel, goal, request.ContextFiles, fromDevice: LocalDeviceName, deliveryId: initialDeliveryId);

        ItemMessage created;
        try
        {
            created = await host.CreateItemAsync(new CreateItemMessage
            {
                ProjectId = remoteProjectId,
                WorkspaceId = device?.Workspace.Device!.RemoteWorkspaceId,
                TunnelProvider = device?.TunnelProvider,
                Kind = ItemKinds.Agent,
                AgentId = definition.Id,
                Model = request.Model,
                Effort = request.Effort,
                Prompt = prompt,
                CollabDeliveryId = initialDeliveryId,
                Surface = ItemSurfaces.Gui,
                Title = title,
                OriginDevice = LocalDeviceName,
                OriginSession = callerLabel,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"{hostName} could not start {definition.Name}: {e.Message}");
        }

        // Mirror the item here now (the sidebar sync would add it too, without its parent), nested under the caller.
        await InvokeOnUiAsync(() =>
        {
            if (_index.FindItem(created.Id) is { } mirrored)
            {
                mirrored.ParentItemId = callerItemId;
                mirrored.CollabIsolation = isolationKey;
                if (device is not null) mirrored.WorkspaceId = device.Workspace.Id;
                if (mirrored.Surface is null) mirrored.Surface = SurfaceOf(created.Surface);
            }
            else
            {
                _projects.AddItem(project, new ProjectItem
                {
                    Id = created.Id,
                    Kind = ProjectItemKind.Agent,
                    AgentId = definition.Id,
                    Title = title,
                    Surface = SurfaceOf(created.Surface),
                    ParentItemId = callerItemId,
                    CollabIsolation = isolationKey,
                    WorkspaceId = device?.Workspace.Id,
                    WorkingDirectory = device?.Workspace.Path,
                    Launch = new AgentLaunchOptions
                    {
                        BackendRef = device?.BackendRef,
                        Model = created.Model,
                        Effort = created.Effort,
                        CollabThreadId = threadId,
                        CollabTaskId = taskId,
                        CollabDeliveryId = initialDeliveryId,
                    },
                }, activate: false);
            }
        }).ConfigureAwait(false);

        var maxHops = _policy.DefaultMaxHops;
        lock (_ledger.Gate)
        {
            var thread = new CollabThreadRecord
            {
                ThreadId = threadId,
                Title = title,
                InitiatorItemId = callerItemId,
                ParticipantItemIds = [callerItemId, created.Id],
                Hops = 1,
                MaxHops = maxHops,
                Messages =
                [
                    new CollabMessageRecord
                    {
                        MessageId = _ledger.NextId("msg"),
                        ThreadId = threadId,
                        FromItemId = callerItemId,
                        FromLabel = callerLabel,
                        FromAgentId = callerItem.AgentId,
                        ToItemId = created.Id,
                        ToLabel = $"{title} @ {hostName}",
                        Round = 1,
                        Text = goal,
                    },
                ],
            };
            var record = new CollabTaskRecord
            {
                TaskId = taskId,
                CallerItemId = callerItemId,
                TargetItemId = created.Id,
                TargetAgentId = definition.Id,
                Title = title,
                Goal = goal,
                Isolation = device is null ? CollabIsolationMode.Shared : CollabIsolationMode.Worktree,
                // The worktree is on that computer: its branch is recorded, its path is not one to audit here.
                WorktreeBranch = device?.Workspace.Branch,
                ThreadId = threadId,
                DeliveryId = initialDeliveryId,
                Status = CollabTaskStatus.Running,
                LatestActivity = $"Starting {definition.Name} on {hostName}",
            };
            _ledger.Add(thread);
            _ledger.Add(record);
            RecordDelegatedChildOwnershipLocked(callerItemId, taskId, callerActiveTurn, callerTerminalLinkId);
            // Set before following the session, so an answer already in its first snapshot is taken as this task's.
            var initialPending = new PendingExpectation(
                callerItemId,
                taskId,
                threadId,
                DateTimeOffset.UtcNow,
                deliveryId: initialDeliveryId)
            {
                Accepted = true,
                AcceptedSeq = _ledger.RecordAcceptedDelivery(created.Id, threadId),
                AcceptedThreadRevision = _ledger.GetThreadTurnRevision(threadId),
            };
            _ledger.EnqueuePending(created.Id, initialPending);
            _ledger.SetTaskOwnerDelivery(taskId, initialDeliveryId);
        }

        var followed = await _remoteProvider.FollowAsync(
            host,
            hostName,
            device is null ? project : new Project { Id = project.Id, Name = project.Name, Path = workingDirectory },
            created.Id,
            definition.Id,
            title,
            callerItemId,
            fresh: true,
            ct,
            initialThreadId: threadId,
            initialTaskId: taskId,
            initialDeliveryId: initialDeliveryId).ConfigureAwait(false);
        if (!followed)
        {
            AbortTasksForTarget(
                created.Id,
                $"Started {definition.Name} on {hostName}, but could not follow its conversation; check it on that computer.",
                failed: true,
                allOpenTasks: false,
                wakeCaller: false,
                exitReason: CollabExitReasons.ConnectFailed);
        }
        remotes.RequestSync(hostId);
        RaiseChangedForItems(CollabChangeKind.Topology, callerItemId, created.Id);

        var response = new JsonObject
        {
            ["task_id"] = taskId,
            ["session_id"] = created.Id,
            ["thread_id"] = threadId,
            ["delivery_id"] = initialDeliveryId,
            ["agent_id"] = definition.Id,
            ["title"] = title,
            ["surface"] = "gui",
            ["isolation"] = isolationKey,
            ["host"] = hostName,
            ["working_directory"] = workingDirectory,
            ["status"] = followed ? "running" : "failed",
            // The host cannot enforce confinement over the wire; this is a best-effort remote delegation.
            ["isolation_enforced"] = false,
        };
        if (request.RemoteGuarantees is { Count: > 0 } confirmedGuarantees)
        {
            response["guarantees"] = new JsonArray([.. confirmedGuarantees.Select(g => (JsonNode)JsonValue.Create(g.Trim().ToLowerInvariant()))]);
        }
        if (device is not null)
        {
            response["device_id"] = hostId;
            response["worktree_branch"] = device.Workspace.Branch;
            response["base_commit"] = device.BaseCommit;
            response["note"] = $"The work stays on {hostName} in branch {device.Workspace.Branch}; the user brings it here with "
                + "\"Fetch to This Computer\" on that workspace in the sidebar. Nothing is merged automatically.";
        }
        else if (requestedIsolation is null && _settings.Current.Agents.Collab.DefaultIsolation != CollabIsolationMode.Shared)
        {
            response["note"] = $"Your default isolation does not apply on {hostName}; the delegate works directly in {project.Path} there.";
        }
        return ToolOk(response);
    }

    /// <summary>A branch workspace of the caller's project made on another computer for one delegate.</summary>
    private sealed record DeviceDelegation(string HostId, ProjectWorkspace Workspace, string BaseCommit, LlmTunnelProviderMessage? TunnelProvider, string? BackendRef);

    private static string ShortSha(string sha) => sha.Length > 10 ? sha[..10] : sha;

    /// <summary>
    /// Starts an agent of another computer for the caller (design/27 §7.4): checks the device's switch and that it is
    /// online with that agent, makes a branch workspace of the caller's project there from the HEAD of the caller's own
    /// checkout (sending the commits it lacks), then follows the agent there like any remote delegate.
    /// </summary>
    private async Task<JsonObject> DelegateToDeviceAsync(
        string callerItemId,
        string deviceId,
        string target,
        CollabDelegateRequest request,
        CollabTurnRef? callerActiveTurn,
        string? callerTerminalLinkId,
        CancellationToken ct)
    {
        if (_remoteHostsFactory?.Invoke() is not { } remotes)
        {
            return ToolError("Other computers are not available in this build of Octopus.");
        }
        var device = ListDevices().FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)
                                                       || string.Equals(d.Name, deviceId, StringComparison.OrdinalIgnoreCase));
        if (device is null)
        {
            return ToolError($"'{deviceId}' is not a computer you may delegate to. Call list_peers for 'devices'; the user turns a computer on in Settings → Agents → collaboration.");
        }
        if (!device.Online)
        {
            return ToolError($"{device.Name} is offline right now.");
        }
        var isolation = ParseIsolation(request.Isolation);
        if (isolation is { } asked && asked != CollabIsolationMode.Worktree)
        {
            return ToolError($"A delegate on {device.Name} always works in its own git worktree there; omit isolation or pass 'worktree'.");
        }
        // The device's own agent ids; aliases of this computer (agy, 反重力) name the same agents.
        var wanted = ResolveAgentAlias(target) ?? target.Trim();
        var agent = device.Agents.FirstOrDefault(a => string.Equals(a.AgentId, wanted, StringComparison.OrdinalIgnoreCase))
                    ?? device.Agents.FirstOrDefault(a => string.Equals(a.Name, target.Trim(), StringComparison.OrdinalIgnoreCase));
        if (agent is null)
        {
            var offered = device.Agents.Count == 0 ? "none reported yet" : string.Join(", ", device.Agents.Select(a => a.AgentId));
            return ToolError($"{device.Name} does not offer '{target}' (it offers: {offered}).");
        }
        var project = _index.FindProjectOf(callerItemId);
        var callerItem = _index.FindItem(callerItemId);
        if (project is null || callerItem is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return ToolError("Delegating to another computer starts from a project on this computer; your session is not in one.");
        }
        var callerWorkspace = ExecutionTargets.FindWorkspace(project, callerItem.WorkspaceId);
        if (callerWorkspace?.IsOnOtherDevice() == true)
        {
            return ToolError("Your session already runs on another computer; delegate from there, or from a session on this computer.");
        }
        var baseDirectory = callerWorkspace?.Path ?? callerItem.WorkingDirectory ?? project.Path;
        var branch = $"collab/{agent.AgentId.ToLowerInvariant()}-{Guid.NewGuid().ToString("N")[..4]}";

        CollabDeviceWorkspace prepared;
        try
        {
            prepared = await remotes.PrepareDeviceWorkspaceAsync(project, device.DeviceId, agent.AgentId, branch, baseDirectory, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return ToolError($"Could not prepare a branch workspace on {device.Name}: {e.Message}");
        }
        // The follow-up only needs the agent's id and name; it may be one this computer does not have.
        var definition = _catalog.Find(agent.AgentId) ?? new AgentDefinition { Id = agent.AgentId, Name = agent.Name };
        return await DelegateToRemoteAsync(
            callerItemId, project, definition, request, callerActiveTurn, callerTerminalLinkId, ct,
            new DeviceDelegation(device.DeviceId, prepared.Workspace, prepared.BaseCommit, prepared.TunnelProvider, prepared.BackendRef)).ConfigureAwait(false);
    }

    /* ==================== Cancellation, Terminal Lifecycle & Aborted Turns ==================== */

    public void NotifyTurnAborted(string itemId, string reason, bool failed, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn: null, cancelDelegationsSince, exitReason: null, structuredResult: null);

    public void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince = null) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn, cancelDelegationsSince, exitReason: null, structuredResult: null);

    public void NotifyTurnAborted(string itemId, string reason, bool failed, CollabTurnRef? turn, string? exitReason, DateTimeOffset? cancelDelegationsSince = null, AcpStructuredResultMessage? structuredResult = null, bool clearStructured = false) =>
        NotifyTurnAbortedCore(itemId, reason, failed, turn, cancelDelegationsSince, exitReason, structuredResult, clearStructured);

    private void NotifyTurnAbortedCore(string itemId, string reason, bool failed, CollabTurnRef? turn, DateTimeOffset? cancelDelegationsSince, string? exitReason, AcpStructuredResultMessage? structuredResult, bool clearStructured = false)
    {
        var hasTurnIdentity = turn is not null;
        if (!hasTurnIdentity || turn!.HasIdentity)
        {
            AbortTasksForTarget(
                itemId,
                reason,
                failed,
                allOpenTasks: false,
                wakeCaller: true,
                turn: turn,
                exitReason: exitReason,
                structuredResult: structuredResult,
                clearStructured: clearStructured);
        }

        if (!_policy.CancelDelegationsWhenStopped) return;

        List<string> delegated;
        lock (_ledger.Gate)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            if (turn is { TaskId: { Length: > 0 } parentTaskId })
            {
                foreach (var childId in _ledger.GetUnfinishedChildTaskIds(parentTaskId))
                {
                    ids.Add(childId);
                }
            }
            if (cancelDelegationsSince is { } since)
            {
                foreach (var t in _ledger.Tasks.Values)
                {
                    if (t.CallerItemId == itemId && !t.IsFinished && t.CreatedAt >= since)
                    {
                        // If this abort is for a specific turn, avoid cancelling unrelated tasks owned by another parent turn.
                        if (hasTurnIdentity && !string.IsNullOrWhiteSpace(turn!.TaskId)
                            && _ledger.GetParentTaskId(t.TaskId) is { Length: > 0 } ownerParent
                            && !string.Equals(ownerParent, turn.TaskId, StringComparison.Ordinal))
                        {
                            continue;
                        }
                        ids.Add(t.TaskId);
                    }
                }
            }
            delegated = [.. ids];
        }
        if (delegated.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in delegated)
            {
                await CancelTaskTreeCoreAsync(taskId, "The delegating session's turn was stopped by the user.", CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public void NotifySessionAborted(
        string itemId,
        string reason,
        bool failed,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        bool clearStructured = false)
    {
        AbortTasksForTarget(
            itemId,
            reason,
            failed,
            allOpenTasks: onlyDeliveryIds is null && onlyOwnerLinkIds is null,
            wakeCaller: true,
            onlyDeliveryIds: onlyDeliveryIds,
            onlyOwnerLinkIds: onlyOwnerLinkIds,
            exitReason: exitReason,
            clearStructured: clearStructured);

        if (onlyOwnerLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, onlyOwnerLinkIds, reason);
        }
    }

    private void NotifyTerminalSessionClosed(string itemId, TerminalSession? closedSession)
    {
        HashSet<string>? closedLinks = null;
        if (closedSession is not null)
        {
            var links = closedSession.SnapshotLinkIds();
            if (links.Count > 0)
            {
                closedLinks = new HashSet<string>(links, StringComparer.Ordinal);
            }
            else if (!string.IsNullOrWhiteSpace(closedSession.LastLinkId))
            {
                closedLinks = new HashSet<string>(StringComparer.Ordinal) { closedSession.LastLinkId };
            }
        }

        AbortTasksForTarget(
            itemId,
            "The terminal session was closed before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: closedLinks);

        if (closedLinks is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, closedLinks, "The delegating terminal session was closed.");
        }
    }

    private void NotifyTerminalSessionRetired(
        string itemId,
        IReadOnlySet<string>? retiredDeliveryIds,
        IReadOnlySet<string>? retiredLinkIds)
    {
        AbortTasksForTarget(
            itemId,
            "The terminal session restarted before it answered.",
            failed: true,
            allOpenTasks: false,
            wakeCaller: true,
            onlyDeliveryIds: retiredDeliveryIds,
            onlyOwnerLinkIds: retiredLinkIds);

        if (retiredLinkIds is { Count: > 0 } && _policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, retiredLinkIds, "The delegating terminal session restarted.");
        }
    }

    private void NotifyTerminalLinkStopped(string itemId, string stoppedLinkId)
    {
        var links = new HashSet<string>(StringComparer.Ordinal) { stoppedLinkId };
        AbortTasksForTarget(
            itemId,
            "The terminal link stopped before it answered.",
            failed: false,
            allOpenTasks: false,
            wakeCaller: true,
            onlyOwnerLinkIds: links);

        if (_policy.CancelDelegationsWhenStopped)
        {
            CancelOutboundTerminalDelegations(itemId, links, "The delegating terminal link stopped.");
        }
    }

    private void NotifyTerminalDeliveryAccepted(string itemId, string deliveryId, string ownerLinkId)
    {
        lock (_ledger.Gate)
        {
            _ledger.SetPendingOwnerLink(itemId, deliveryId, ownerLinkId);
        }
    }

    private void CancelOutboundTerminalDelegations(string callerItemId, IReadOnlySet<string> retiredCallerLinks, string reason)
    {
        List<string> outbound;
        lock (_ledger.Gate)
        {
            outbound = _ledger.GetUnfinishedOutboundTasksForCallerLinks(callerItemId, retiredCallerLinks);
            var retiredLink = retiredCallerLinks.FirstOrDefault();
            foreach (var taskId in outbound)
            {
                _ledger.MarkCancelledByCallerTerminalRetirement(taskId, retiredLink);
            }
        }
        if (outbound.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var taskId in outbound)
            {
                await CancelTaskTreeCoreAsync(taskId, reason, CancellationToken.None).ConfigureAwait(false);
            }
        });
    }

    public async Task<bool> CancelTaskAsync(string taskId, string reason, CancellationToken ct = default) =>
        (await CancelTaskTreeCoreAsync(taskId, reason, ct).ConfigureAwait(false)).CancelledCount > 0;

    /// <summary>
    /// Settles the tasks that <paramref name="targetItemId"/> owed an answer: a specific <paramref name="turn"/>,
    /// specific <paramref name="onlyDeliveryIds"/> / <paramref name="onlyOwnerLinkIds"/>, the head pending task
    /// (<paramref name="allOpenTasks"/> false), or every open one (true, used when the session is removed or fails).
    /// </summary>
    private void AbortTasksForTarget(
        string targetItemId,
        string reason,
        bool failed,
        bool allOpenTasks,
        bool wakeCaller,
        CollabTurnRef? turn = null,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        string? exitReason = null,
        AcpStructuredResultMessage? structuredResult = null,
        bool clearStructured = false)
    {
        var newStatus = failed ? CollabTaskStatus.Failed : CollabTaskStatus.Cancelled;
        var threadStatus = failed ? CollabThreadStatus.Blocked : CollabThreadStatus.Cancelled;
        List<(string CallerId, string? ThreadId, string Title, int Round, int MaxHops, bool Awaiting, long ReplySeq, List<(string TaskId, long Seq)> MatchingTasks)> notify = [];
        var responderLabel = _index.FindItem(targetItemId) is { } responder ? FormatCallerLabel(responder) : targetItemId;
        List<string> removedDeliveryIds = [];
        List<string> settledTaskIds = [];
        var scopedFilter = onlyDeliveryIds is not null || onlyOwnerLinkIds is not null;

        lock (_ledger.Gate)
        {
            List<PendingExpectation> drained;
            if (turn is not null && turn.HasIdentity)
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, turn.ThreadId, turn.TaskId, hasTurnIdentity: true, deliveryId: turn.DeliveryId);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
                if (!string.IsNullOrWhiteSpace(turn.DeliveryId)) removedDeliveryIds.Add(turn.DeliveryId);
            }
            else if (allOpenTasks || scopedFilter)
            {
                drained = _ledger.TakeAllPending(targetItemId, onlyDeliveryIds, onlyOwnerLinkIds, removedDeliveryIds);
            }
            else
            {
                var taken = _ledger.TakePendingForTurn(targetItemId, threadId: null, taskId: null, hasTurnIdentity: false);
                drained = taken is not null ? [taken] : [];
                if (taken?.DeliveryId is { Length: > 0 } takenDelivery) removedDeliveryIds.Add(takenDelivery);
            }

            var skipMutations = drained.Count == 0 && !allOpenTasks && !string.IsNullOrWhiteSpace(turn?.DeliveryId);
            if (!skipMutations && drained.Count == 0 && !allOpenTasks)
            {
                // Still untrack any delivery IDs we drained from wakeups outside the lock.
                if (removedDeliveryIds.Count == 0) return;
            }

            List<(string TaskId, long Seq, string? ThreadId, bool BatchMember)> settledTasks = [];
            var applyStructured = !clearStructured && structuredResult is not null;
            var structuredOutcome = applyStructured ? CollabResults.NormalizeReportOutcome(structuredResult!.Outcome) : null;
            var structuredSummary = applyStructured && !string.IsNullOrWhiteSpace(structuredResult!.Summary)
                ? TruncateBody(structuredResult.Summary.Trim(), _policy.MaxReplyChars)
                : null;
            var structuredArtifacts = applyStructured ? ExactStructuredReferences(structuredResult!.Artifacts) : [];
            var structuredModifiedFiles = applyStructured ? ExactStructuredReferences(structuredResult!.ModifiedFiles) : [];
            var effectiveAbortExitReason = !string.IsNullOrWhiteSpace(exitReason)
                ? exitReason.Trim()
                : applyStructured && !string.IsNullOrWhiteSpace(structuredResult!.ExitReason)
                    ? structuredResult.ExitReason.Trim()
                    : null;
            var abortDeliveryId = applyStructured
                ? (!string.IsNullOrWhiteSpace(turn?.DeliveryId)
                    ? turn.DeliveryId
                    : !string.IsNullOrWhiteSpace(structuredResult!.DeliveryId)
                        ? structuredResult.DeliveryId.Trim()
                        : drained.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.DeliveryId))?.DeliveryId)
                : null;
            if (!skipMutations)
            {
                foreach (var task in _ledger.Tasks.Values)
                {
                    if (task.TargetItemId != targetItemId || task.IsFinished) continue;
                    var owed = (allOpenTasks && !scopedFilter)
                        || drained.Any(p =>
                            (p.TaskId is not null && task.TaskId == p.TaskId)
                            || (p.TaskId is null && p.ThreadId is not null && task.ThreadId == p.ThreadId
                                && string.Equals(p.CallerItemId, task.CallerItemId, StringComparison.Ordinal)))
                        || (turn is { HasIdentity: true }
                            && string.IsNullOrWhiteSpace(turn.DeliveryId)
                            && ((turn.TaskId is not null && task.TaskId == turn.TaskId)
                                || (turn.ThreadId is not null && task.ThreadId == turn.ThreadId)));
                    if (!owed) continue;
                    if (scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, task.ThreadId, task.TaskId)) continue;
                    if (!applyStructured)
                    {
                        // A terminal abort without a structured report (disconnect, manual stop, generic cancel,
                        // max_tokens, process exit, removed session) retires any superseded progress state atomically.
                        _ledger.ClearReportedResult(task, keepResultDeliveryId: false);
                    }
                    else
                    {
                        ApplyStructuredResult(task, structuredResult!);
                        task.Outcome = structuredOutcome;
                        task.ReportedSummary = structuredSummary ?? TruncateBody(reason, _policy.MaxReplyChars);
                        task.Artifacts = [.. structuredArtifacts];
                        task.ModifiedFiles = [.. structuredModifiedFiles];
                        var taskAbortDeliveryId = abortDeliveryId
                            ?? drained.FirstOrDefault(p =>
                                (p.TaskId is not null && p.TaskId == task.TaskId)
                                || (p.TaskId is null && p.ThreadId is not null && p.ThreadId == task.ThreadId
                                    && string.Equals(p.CallerItemId, task.CallerItemId, StringComparison.Ordinal)))?.DeliveryId;
                        task.ResultDeliveryId = string.IsNullOrWhiteSpace(taskAbortDeliveryId) ? null : taskAbortDeliveryId;
                    }
                    var batchMember = _ledger.FindBatchForTask(task.TaskId) is not null;
                    _ledger.SetTaskStatus(task, newStatus, failed ? "Failed" : "Stopped", reason, effectiveAbortExitReason);
                    _ledger.RemovePendingByTaskId(targetItemId, task.TaskId, removedDeliveryIds);
                    settledTasks.Add((task.TaskId, task.UpdatedSeq, task.ThreadId, batchMember));
                    settledTaskIds.Add(task.TaskId);
                }

                // Close the thread(s) the target owed a reply on, recording why, so the other side sees the outcome.
                var threadIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in drained)
                {
                    if (p.ThreadId is { } pendingThread) threadIds.Add(pendingThread);
                }
                if (turn?.ThreadId is { Length: > 0 } turnThread && string.IsNullOrWhiteSpace(turn.DeliveryId))
                {
                    threadIds.Add(turnThread);
                }
                if (allOpenTasks && !scopedFilter)
                {
                    foreach (var th in _ledger.GetThreadsForParticipant(targetItemId))
                    {
                        if (!th.IsClosed) threadIds.Add(th.ThreadId);
                    }
                }
                foreach (var threadId in threadIds)
                {
                    if (!_ledger.Threads.TryGetValue(threadId, out var thread) || thread.IsClosed) continue;
                    if (scopedFilter && _ledger.HasUnsettledPendingFor(targetItemId, threadId, taskId: null)) continue;
                    var callerId = drained.FirstOrDefault(p => p.ThreadId == threadId)?.CallerItemId
                        ?? ResolveReplyRecipientLocked(thread, targetItemId);
                    var settledTask = settledTasks.FirstOrDefault(t => string.Equals(t.ThreadId, threadId, StringComparison.Ordinal));
                    var settledRecord = settledTask.TaskId is not null && _ledger.Tasks.TryGetValue(settledTask.TaskId, out var sr)
                        ? sr
                        : null;
                    var keepThreadOpenForOtherTask = settledRecord is null
                        && !allOpenTasks
                        && _ledger.Tasks.Values.Any(t =>
                            !t.IsFinished
                            && t.TargetItemId == targetItemId
                            && string.Equals(t.ThreadId, threadId, StringComparison.Ordinal));
                    if (!keepThreadOpenForOtherTask)
                    {
                        thread.Status = threadStatus;
                    }
                    _ledger.AppendMessage(thread, new CollabMessageRecord
                    {
                        MessageId = _ledger.NextId("msg"),
                        ThreadId = threadId,
                        FromItemId = targetItemId,
                        FromLabel = responderLabel,
                        ToItemId = callerId,
                        Round = thread.Hops,
                        Text = reason,
                        Status = threadStatus.ToKey(),
                        Outcome = applyStructured ? (settledRecord?.Outcome ?? structuredOutcome) : null,
                        Summary = applyStructured ? (settledRecord?.ReportedSummary ?? structuredSummary ?? reason) : null,
                        Artifacts = applyStructured
                            ? (settledRecord is not null ? [.. settledRecord.Artifacts] : [.. structuredArtifacts])
                            : [],
                        ModifiedFiles = applyStructured
                            ? (settledRecord is not null ? [.. settledRecord.ModifiedFiles] : [.. structuredModifiedFiles])
                            : [],
                        DeliveryId = applyStructured ? (settledRecord?.ResultDeliveryId ?? abortDeliveryId) : null,
                        ExitReason = settledRecord?.ExitReason ?? effectiveAbortExitReason,
                    });
                    if (callerId is not null && callerId != "user")
                    {
                        var matchingSettled = settledTasks
                            .Where(t => string.Equals(t.ThreadId, threadId, StringComparison.Ordinal))
                            .ToList();
                        var batchOwned = matchingSettled.Count > 0 && matchingSettled.All(t => t.BatchMember);
                        if (!batchOwned)
                        {
                            var matchingForThread = matchingSettled.Select(t => (t.TaskId, t.Seq)).ToList();
                            var taskIds = matchingForThread.Select(t => t.TaskId).ToList();
                            var awaiting = _ledger.Waiters.Any(w => !w.IsCancelled && w.CallerItemId == callerId && w.Matches(threadId, taskIds));
                            notify.Add((callerId, threadId, thread.Title, thread.Hops, thread.MaxHops, awaiting, thread.UpdatedSeq, matchingForThread));
                        }
                    }
                }
            }
        }

        if (removedDeliveryIds.Count > 0)
        {
            _deliveryTracker.CancelInFlightDeliveries(removedDeliveryIds);
            _deliveryTracker.UntrackDeliveries(_sessions.Find(targetItemId), removedDeliveryIds);
        }

        SettleBatchesForTasks(settledTaskIds);
        FlushReadyDeferredTurns();
        _ledger.SignalWaiters();
        var affectedItems = new HashSet<string>(StringComparer.Ordinal) { targetItemId };
        foreach (var n in notify) affectedItems.Add(n.CallerId);
        RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);

        foreach (var n in notify)
        {
            if (!wakeCaller || n.Awaiting || !_policy.WakeCallerOnReply) continue;
            var envelope = CollabEnvelope.Reply(n.ThreadId!, n.Title, responderLabel, n.Round, n.MaxHops, threadStatus.ToKey(), reason);
            var queuedWakeup = new QueuedWakeup(_ledger.NextId("wkp"), n.ThreadId!, n.ReplySeq, n.MatchingTasks);
            _ = Task.Run(() => DeliverEnvelopeCoreAsync(
                n.CallerId,
                envelope,
                n.ThreadId,
                taskId: null,
                expectReply: false,
                callerItemId: targetItemId,
                wakeup: queuedWakeup,
                reopenCompletedTask: false,
                ct: CancellationToken.None));
        }
    }

    /// <summary>
    /// Stores what a remote reporting surface proved about a task. References stay opaque; an unknown or absent
    /// outcome leaves the previous value alone, so a late/old peer cannot turn ambiguity into success.
    /// </summary>
    private static void ApplyStructuredResult(CollabTaskRecord task, AcpStructuredResultMessage result)
    {
        var rawOutcome = result.Outcome?.Trim();
        if (!string.IsNullOrWhiteSpace(rawOutcome))
        {
            var normalized = CollabResults.NormalizeOutcome(rawOutcome)
                ?? (string.Equals(rawOutcome, CollabResults.AmbiguousTerminalOutput, StringComparison.OrdinalIgnoreCase)
                    ? CollabResults.AmbiguousTerminalOutput
                    : string.Equals(rawOutcome, CollabResults.TentativeImplicitReport, StringComparison.OrdinalIgnoreCase)
                        ? CollabResults.TentativeImplicitReport
                        : null);
            if (normalized is not null) task.Outcome = normalized;
        }
        if (!string.IsNullOrWhiteSpace(result.Summary)) task.ResultSummary = result.Summary.Trim();
        if (result.Artifacts is { } artifacts)
        {
            // Opaque references are exact; an explicit empty list clears earlier progress references.
            task.Artifacts = [.. artifacts.Where(a => !string.IsNullOrWhiteSpace(a))];
        }
        if (result.ModifiedFiles is { } modified)
        {
            task.ModifiedFiles = [.. modified.Where(f => !string.IsNullOrWhiteSpace(f))];
        }
        if (!string.IsNullOrWhiteSpace(result.ExitReason)) task.ExitReason = result.ExitReason.Trim();
    }

    private sealed record CancelTreeResult(int CancelledCount, List<string> UnstoppedLegacyHosts);

    /// <summary>Cancels <paramref name="rootTaskId"/> and everything its delegate delegated further. Returns count and legacy host warnings.</summary>
    private Task<CancelTreeResult> CancelTaskTreeCoreAsync(string rootTaskId, string reason, CancellationToken ct) =>
        Task.FromResult(CancelTaskTree(rootTaskId, reason, ct));

    private CancelTreeResult CancelTaskTree(string rootTaskId, string reason, CancellationToken ct)
    {
        // Check cancellation ONLY before mutating the ledger so we never leave half-cancelled state without StopDelegate/SignalWaiters.
        ct.ThrowIfCancellationRequested();

        var count = 0;
        List<string> unstoppedLegacyHosts = [];
        var queue = new Queue<(string TaskId, string Reason)>();
        queue.Enqueue((rootTaskId, reason));
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var affectedItems = new HashSet<string>(StringComparer.Ordinal);
        List<string> cancelledTaskIds = [];

        try
        {
            while (queue.TryDequeue(out var next))
            {
                if (!visited.Add(next.TaskId)) continue;
                CollabTaskRecord task;
                bool interruptByLedgerOrder;
                bool wasDeferred;
                List<string> removedDeliveryIds;
                List<string> nested;
                lock (_ledger.Gate)
                {
                    if (!_ledger.Tasks.TryGetValue(next.TaskId, out var found) || found.IsFinished) continue;
                    task = found;
                    // A cancellation wins over any prior progress report: retire its typed state with the status.
                    _ledger.ClearReportedResult(task, keepResultDeliveryId: false);
                    _ledger.SetTaskStatus(task, CollabTaskStatus.Cancelled, "Cancelled", next.Reason);

                    var pendingRemoval = _ledger.RemovePendingForTask(task.TargetItemId, task.ThreadId, task.TaskId);
                    wasDeferred = pendingRemoval.WasDeferred;
                    removedDeliveryIds = pendingRemoval.RemovedDeliveryIds;

                    if (task.ThreadId is { } tid && _ledger.Threads.TryGetValue(tid, out var thread) && !thread.IsClosed)
                    {
                        _ledger.SetThreadStatus(thread, CollabThreadStatus.Cancelled);
                        var callerItem = _index.FindItem(task.CallerItemId);
                        _ledger.AppendMessage(thread, new CollabMessageRecord
                        {
                            MessageId = _ledger.NextId("msg"),
                            ThreadId = tid,
                            FromItemId = task.CallerItemId,
                            FromLabel = callerItem is not null ? FormatCallerLabel(callerItem) : task.CallerItemId,
                            FromAgentId = callerItem?.AgentId,
                            ToItemId = task.TargetItemId,
                            Round = thread.Hops,
                            Text = next.Reason,
                            Status = CollabThreadStatus.Cancelled.ToKey(),
                        });
                    }

                    // A spawned child exists only for this task: stop it and everything it delegated.
                    // A pre-existing session that was merely asked something is only interrupted when this task was at the head
                    // (not queued behind an earlier task and not deferred waiting on its own children).
                    var isDedicatedChild = _index.FindItem(task.TargetItemId)?.ParentItemId == task.CallerItemId;
                    interruptByLedgerOrder = !wasDeferred && (pendingRemoval.WasHead || (isDedicatedChild && !pendingRemoval.HasEarlierPending));

                    var childIds = new HashSet<string>(_ledger.GetUnfinishedChildTaskIds(task.TaskId), StringComparer.Ordinal);
                    if (isDedicatedChild)
                    {
                        foreach (var t in _ledger.Tasks.Values)
                        {
                            if (t.CallerItemId == task.TargetItemId && !t.IsFinished)
                            {
                                childIds.Add(t.TaskId);
                            }
                        }
                    }
                    nested = [.. childIds];
                }

                count++;
                cancelledTaskIds.Add(task.TaskId);
                affectedItems.Add(task.CallerItemId);
                affectedItems.Add(task.TargetItemId);

                // Signal each specific in-flight delivery token BEFORE stopping/untracking so an unsubmitted PTY paste
                // cancels cleanly without sending submit (\r) or spurious Esc (\x1b).
                HashSet<string>? cancelledInFlightIds = null;
                foreach (var id in removedDeliveryIds)
                {
                    if (_deliveryTracker.CancelInFlightDelivery(id))
                    {
                        (cancelledInFlightIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                    }
                }
                if (removedDeliveryIds.Count > 0)
                {
                    _deliveryTracker.UntrackDeliveries(_sessions.Find(task.TargetItemId), removedDeliveryIds);
                }

                foreach (var id in nested) queue.Enqueue((id, "Its delegating task was cancelled."));
                if (StopDelegate(task, interruptByLedgerOrder, wasDeferred, cancelledInFlightIds, removedDeliveryIds, out var legacyHostName)
                    && !string.IsNullOrWhiteSpace(legacyHostName)
                    && !unstoppedLegacyHosts.Contains(legacyHostName, StringComparer.Ordinal))
                {
                    unstoppedLegacyHosts.Add(legacyHostName);
                }
            }
        }
        finally
        {
            if (count > 0)
            {
                _ledger.SignalWaiters();
                RaiseChangedForItems(CollabChangeKind.Topology, affectedItems);
            }
        }

        FlushReadyDeferredTurns();
        SettleBatchesForTasks(cancelledTaskIds);
        return new CancelTreeResult(count, unstoppedLegacyHosts);
    }

    /// <summary>
    /// Withdraws queued prompts and (only when appropriate) cancels the active turn on the target delegate.
    /// Returns true if a legacy remote host lacked scoped cancellation and could not safely be interrupted.
    /// </summary>
    private bool StopDelegate(
        CollabTaskRecord task,
        bool interruptByLedgerOrder,
        bool wasDeferred,
        IReadOnlySet<string>? cancelledInFlightIds,
        IReadOnlyList<string> removedDeliveryIds,
        out string? legacyHostName)
    {
        legacyHostName = null;
        if (_index.FindItem(task.TargetItemId) is not { } item || _index.FindProjectOf(task.TargetItemId) is not { } project)
        {
            return false;
        }
        if (item.ParentItemId == task.CallerItemId && item.Launch is not null)
        {
            item.Launch.Prompt = null;
        }
        if (_sessions.TryAttach(project, item) is not { } bridge)
        {
            return false;
        }

        // Build exact CollabTurnRef target(s) for each removed delivery ID so cancelling multiple expectations
        // never widens to a thread-level wildcard that could withdraw unrelated one-way siblings.
        List<CollabTurnRef> targets = [];
        if (removedDeliveryIds.Count > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var deliveryId in removedDeliveryIds)
            {
                if (!string.IsNullOrWhiteSpace(deliveryId) && seen.Add(deliveryId))
                {
                    targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId, deliveryId));
                }
            }
        }
        if (targets.Count == 0)
        {
            targets.Add(new CollabTurnRef(task.ThreadId, task.TaskId));
        }

        // Withdraw queued prompts using exact CollabTurnRef(s); never fall back to broad 2-arg deletion
        // on bridges supporting exact delivery withdrawal.
        var removedQueued = 0;
        foreach (var target in targets)
        {
            removedQueued += bridge.CancelQueuedCollabPrompts(target);
        }
        if (removedQueued == 0
            && !bridge.SupportsExactDeliveryWithdrawal
            && removedDeliveryIds.Count > 0
            && !string.IsNullOrWhiteSpace(task.TaskId))
        {
            removedQueued = bridge.CancelQueuedCollabPrompts(task.ThreadId, task.TaskId);
        }

        // Skip active-turn cancellation for deliveries that were still in flight inside DeliverCollabPromptAsync
        // and were just signalled via their per-delivery CancellationToken (not yet submitted).
        var activeTargets = cancelledInFlightIds is { Count: > 0 }
            ? targets.Where(t => string.IsNullOrWhiteSpace(t.DeliveryId) || !cancelledInFlightIds.Contains(t.DeliveryId)).ToList()
            : targets;
        if (activeTargets.Count == 0)
        {
            return false;
        }

        List<CollabTurnRef> interruptTargets = [];
        if (wasDeferred)
        {
            // Deferred turns have no active foreground work to stop.
        }
        else if (bridge.TracksActiveTurn)
        {
            // Only interrupt a tracking bridge when its active turn actually matches a removed delivery.
            // Idle, manual, one-way sibling, or successor turns are NEVER interrupted even if removedQueued == 0.
            if (bridge.HasActiveTurn && bridge.ActiveCollabTurn is { } active)
            {
                foreach (var target in activeTargets)
                {
                    if (CollabDeliveryTracker.MatchesTurn(active, target))
                    {
                        interruptTargets.Add(target);
                        break;
                    }
                }
            }
        }
        else if (bridge is RemoteCollabSession remote)
        {
            if (remote.SupportsScopedCancel)
            {
                // Scoped remote host withdraws queued prompts and cancels active turn only when target matches on the host.
                if (interruptByLedgerOrder || removedDeliveryIds.Count > 0)
                {
                    interruptTargets.AddRange(activeTargets);
                }
            }
            else
            {
                // Clear local mirror tracking without interrupting unrelated turns on a legacy remote host.
                foreach (var target in activeTargets)
                {
                    _ = remote.CancelActiveTurnAsync(target);
                }
                if (interruptByLedgerOrder)
                {
                    legacyHostName = remote.HostName;
                    return true;
                }
            }
        }
        else if (interruptByLedgerOrder)
        {
            if (bridge is Sessions.TerminalCollabSession)
            {
                interruptTargets.AddRange(activeTargets);
            }
            else
            {
                interruptTargets.Add(activeTargets[0]);
            }
        }

        if (interruptTargets.Count == 0) return false;

        // Don't wait out the agent's cancel grace period inside an MCP call.
        _ = Task.Run(async () =>
        {
            foreach (var target in interruptTargets)
            {
                try { await bridge.CancelActiveTurnAsync(target).ConfigureAwait(false); }
                catch { /* best effort */ }
            }
        }, CancellationToken.None);
        return false;
    }

    /* ==================== Helpers & Observers ==================== */

    /// <summary>
    /// Who a reply on <paramref name="thread"/> from <paramref name="responderItemId"/> goes to: the session that last wrote
    /// to the responder (so in a three-way thread the answer reaches whoever asked), else the thread's initiator.
    /// A user relay (from "user") is answered to the session the user typed in, which is the initiator.
    /// </summary>
    private static string? ResolveReplyRecipientLocked(CollabThreadRecord thread, string responderItemId)
    {
        for (var i = thread.Messages.Count - 1; i >= 0; i--)
        {
            var m = thread.Messages[i];
            if (m.ToItemId == responderItemId && m.FromItemId != responderItemId && m.FromItemId != "user")
            {
                return m.FromItemId;
            }
        }
        if (thread.InitiatorItemId != responderItemId && thread.InitiatorItemId.Length > 0)
        {
            return thread.InitiatorItemId;
        }
        return thread.ParticipantItemIds.FirstOrDefault(id => id != responderItemId);
    }

    private IReadOnlyList<Project> ResolveVisibleProjects(string callerItemId, string scope)
    {
        var current = _index.FindProjectOf(callerItemId) ?? _index.Current;
        if (current is null) return [];
        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) || current.GroupId is null)
        {
            return [current];
        }
        var group = _index.Groups.FirstOrDefault(g => g.Id == current.GroupId);
        if (group is null || !group.MergeWorkspaces)
        {
            return [current];
        }
        return _index.Projects
            .Where(p => p.GroupId == group.Id && ProjectLocation.IsOnThisComputer(p))
            .ToList();
    }

    private bool IsPeerVisible(string callerItemId, string targetItemId)
    {
        var visibleProjects = ResolveVisibleProjects(callerItemId, "group");
        // One lookup instead of scanning every visible project's items.
        return _index.FindProjectOf(targetItemId) is { } owner
            && (visibleProjects.Contains(owner) || VisibleRemoteProjects().Contains(owner));
    }

    private int ComputeDelegationDepth(string itemId)
    {
        var depth = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cur = _index.FindItem(itemId);
        while (cur?.ParentItemId is { Length: > 0 } parentId && seen.Add(parentId) && depth < 16)
        {
            depth++;
            cur = _index.FindItem(parentId);
        }
        return depth;
    }

    private string DescribeStatus(string itemId)
    {
        if (_sessions.Find(itemId) is { } gui)
        {
            bool hasAcceptedUndispatchedCollabWork;
            lock (_ledger.Gate)
            {
                if (_ledger.Approvals.Any(kv => kv.Key.Child == itemId && !kv.Value.IsResolved)) return "waiting_approval";
                hasAcceptedUndispatchedCollabWork = _ledger.Pending.TryGetValue(itemId, out var pending)
                    && pending.Any(p => p.Accepted && !p.Dispatched && !p.SettledExplicitly);
            }
            return gui.IsBusy && (!gui.TracksActiveTurn || gui.HasActiveTurn || hasAcceptedUndispatchedCollabWork) ? "working" : (gui.IsConnected ? "idle" : "disconnected");
        }
        return (_activity?.Of(itemId) ?? ItemActivity.Idle) switch
        {
            ItemActivity.Working => "working",
            ItemActivity.Waiting => "waiting_approval",
            ItemActivity.Done => "done",
            ItemActivity.Error => "error",
            _ => "idle",
        };
    }

    private string? BuildOneLineSummary(string itemId)
    {
        lock (_ledger.Gate)
        {
            var task = _ledger.Tasks.Values.LastOrDefault(t => t.TargetItemId == itemId);
            if (!string.IsNullOrWhiteSpace(task?.LatestActivity)) return task.LatestActivity;
        }
        if (_sessions.Find(itemId) is { } gui && !string.IsNullOrWhiteSpace(gui.CurrentStatusDetail))
        {
            return gui.CurrentStatusDetail;
        }
        return null;
    }

    private string ReadSessionContent(ProjectItem item, int maxTurns) =>
        _index.FindProjectOf(item.Id) is { } project && _sessions.TryAttach(project, item) is { } bridge
            ? bridge.ReadRecentSummary(maxTurns)
            : "(Session is not active in memory yet.)";

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_disposed || string.IsNullOrEmpty(itemId)) return;
        NotifyRelatedItemObservers(itemId, CollabChangeKind.Activity);
        if (_activity?.Of(itemId) is not (ItemActivity.Idle or ItemActivity.Done)) return;

        List<DeferredBatchWake> ready = [];
        lock (_deferredBatchWakeGate)
        {
            foreach (var wake in _deferredBatchWakes.Values.ToList())
            {
                if (!string.Equals(wake.TargetItemId, itemId, StringComparison.Ordinal)) continue;
                ready.Add(wake);
                _deferredBatchWakes.Remove(wake.WakeDeliveryId);
            }
        }
        if (ready.Count == 0) return;
        _ = Task.Run(async () =>
        {
            foreach (var wake in ready)
            {
                await DeliverDeferredBatchWakeAsync(wake).ConfigureAwait(false);
            }
        });
    }

    private async Task DeliverDeferredBatchWakeAsync(DeferredBatchWake wake)
    {
        if (_disposed) return;
        var current = _terminalSessions?.Find(wake.TargetItemId);
        if (current is null
            || !ReferenceEquals(current, wake.Session)
            || current.Generation != wake.Generation
            || !current.IsRunning)
        {
            UpdateBatchWakeState(wake.WakeDeliveryId, "failed");
            return;
        }
        if (_activity?.Of(wake.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
        {
            RequeueDeferredBatchWake(wake);
            return;
        }
        bool delivered;
        try
        {
            delivered = await DeliverEnvelopeCoreAsync(
                wake.TargetItemId,
                wake.Envelope,
                threadId: null,
                taskId: null,
                expectReply: false,
                callerItemId: "",
                wakeup: null,
                reopenCompletedTask: false,
                ct: CancellationToken.None,
                reservedDeliveryId: wake.WakeDeliveryId,
                requireIdle: true).ConfigureAwait(false);
        }
        catch
        {
            UpdateBatchWakeState(wake.WakeDeliveryId, "ambiguous");
            return;
        }
        if (!delivered)
        {
            var after = _terminalSessions?.Find(wake.TargetItemId);
            if (after is not null
                && ReferenceEquals(after, wake.Session)
                && after.Generation == wake.Generation
                && after.IsRunning
                && _activity?.Of(wake.TargetItemId) is ItemActivity.Working or ItemActivity.Waiting)
            {
                RequeueDeferredBatchWake(wake);
                return;
            }
            UpdateBatchWakeState(wake.WakeDeliveryId, "failed");
            return;
        }
        UpdateBatchWakeState(wake.WakeDeliveryId, "delivered");
    }

    private void RequeueDeferredBatchWake(DeferredBatchWake wake)
    {
        lock (_deferredBatchWakeGate)
        {
            if (_disposed) return;
            _deferredBatchWakes[wake.WakeDeliveryId] = wake;
        }
    }

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (_disposed) return;
        if (e.Kind == ProjectChangeKind.ItemTitle && e.Item is { } renamed)
        {
            NotifyRelatedItemObservers(renamed.Id, CollabChangeKind.Title);
            return;
        }
        if (e.Kind == ProjectChangeKind.Items && e.Item is { } removed && _index.FindItem(removed.Id) is null)
        {
            CleanupRemovedItem(removed, notifyParent: true);
        }
        else if (e.Kind == ProjectChangeKind.Projects && e.Project is { } goneProject
            && _projects.Projects.All(p => p.Id != goneProject.Id))
        {
            var removedIds = new HashSet<string>(goneProject.Items.Select(i => i.Id), StringComparer.Ordinal);
            HashSet<string>? survivingParents = null;
            foreach (var item in goneProject.Items)
            {
                if (_index.FindItem(item.Id) is null)
                {
                    CleanupRemovedItem(item, notifyParent: false);
                }
                if (!string.IsNullOrEmpty(item.ParentItemId) && !removedIds.Contains(item.ParentItemId))
                {
                    (survivingParents ??= new HashSet<string>(StringComparer.Ordinal)).Add(item.ParentItemId);
                }
            }
            if (survivingParents is not null)
            {
                foreach (var parentId in survivingParents)
                {
                    RaiseChanged(parentId);
                }
            }
        }
    }

    private void CleanupRemovedItem(ProjectItem removed, bool notifyParent)
    {
        _server.RevokeToken(removed.Id);
        _cliInjector?.CleanupItem(removed.Id);
        var existingBridge = _sessions.Find(removed.Id);
        _sessions.Remove(removed.Id);
        _deliveryTracker.UnregisterExistingBridge(existingBridge);
        ClearChildApproval(removed.Id);
        // A removed session can never answer: settle every open task it owed, so its delegator stops waiting on it.
        AbortTasksForTarget(removed.Id, "The delegate session was removed before it answered.", failed: false, allOpenTasks: true, wakeCaller: false);
        if (notifyParent)
        {
            RaiseChangedForItems(CollabChangeKind.Topology, removed.Id, removed.ParentItemId);
        }
        else
        {
            RaiseChanged(removed.Id);
        }
    }

    private string FormatCallerLabel(ProjectItem item)
    {
        var agent = item.AgentId is not null ? (_catalog.Find(item.AgentId)?.Name ?? item.AgentId) : "Terminal";
        var label = string.Equals(item.DisplayTitle, agent, StringComparison.OrdinalIgnoreCase)
            ? agent
            : $"{agent} · {item.DisplayTitle}";
        // A session on another computer says where it runs, in every envelope and thread that names it. Read from the
        // sessions followed here (thread-safe) rather than by walking the projects, which belong to the UI thread.
        return _sessions.Find(item.Id) is RemoteCollabSession remote ? $"{label} @ {remote.HostName}" : label;
    }

    private static Task InvokeOnUiAsync(Action action) => CollabUi.InvokeAsync(action);

    private void RaiseChanged(string? itemId, CollabChangeKind kind = CollabChangeKind.Topology)
    {
        _ledger.SchedulePersist();
        if (string.IsNullOrEmpty(itemId))
        {
            NotifyAllItemObservers(null, kind);
        }
        else
        {
            NotifyRelatedItemObservers(itemId, kind);
        }
        Changed?.Invoke(itemId);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, params string?[] itemIds)
    {
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            if (!string.IsNullOrWhiteSpace(id)) unique.Add(id);
        }
        RaiseChangedForItems(kind, unique);
    }

    private void RaiseChangedForItems(CollabChangeKind kind, IReadOnlyCollection<string> itemIds)
    {
        _ledger.SchedulePersist();
        if (itemIds.Count == 0)
        {
            NotifyAllItemObservers(null, kind);
            Changed?.Invoke(null);
            return;
        }

        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in itemIds)
        {
            CollectRelatedObservers(id, targets);
        }

        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        var representative = itemIds.FirstOrDefault();
        foreach (var cb in callbacks)
        {
            cb(representative, kind);
        }
        foreach (var id in itemIds)
        {
            Changed?.Invoke(id);
        }
    }

    private void NotifyAllItemObservers(string? changedItemId, CollabChangeKind kind)
    {
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var list in _itemObservers.Values)
            {
                callbacks.AddRange(list);
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void NotifyRelatedItemObservers(string changedItemId, CollabChangeKind kind)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        CollectRelatedObservers(changedItemId, targets);
        List<Action<string?, CollabChangeKind>> callbacks = [];
        lock (_observerGate)
        {
            foreach (var observerId in targets)
            {
                if (_itemObservers.TryGetValue(observerId, out var list))
                {
                    callbacks.AddRange(list);
                }
            }
        }
        foreach (var cb in callbacks)
        {
            cb(changedItemId, kind);
        }
    }

    private void CollectRelatedObservers(string changedItemId, HashSet<string> targets)
    {
        targets.Add(changedItemId);
        if (_index.FindItem(changedItemId) is { ParentItemId: { Length: > 0 } parentId })
        {
            targets.Add(parentId);
        }
        foreach (var child in GetSpawnedChildren(changedItemId))
        {
            targets.Add(child.Id);
        }
        lock (_ledger.Gate)
        {
            _ledger.CollectRelatedItemsLocked(changedItemId, targets);
        }
    }

    private static JsonObject ToolOk(JsonObject payload) => CollabToolResult.Ok(payload);

    private static JsonObject ToolError(string message) => CollabToolResult.Error(message);

    private static AgentSurface? SurfaceOf(string? surface) => surface switch
    {
        ItemSurfaces.Gui => AgentSurface.Gui,
        ItemSurfaces.Terminal => AgentSurface.Terminal,
        _ => null,
    };

    internal static CollabIsolationMode? ParseIsolation(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "shared" => CollabIsolationMode.Shared,
        "worktree" => CollabIsolationMode.Worktree,
        "read_only" or "readonly" or "plan" => CollabIsolationMode.ReadOnly,
        _ => null,
    };

    public static string IsolationToKey(CollabIsolationMode mode) => mode switch
    {
        CollabIsolationMode.Worktree => "worktree",
        CollabIsolationMode.ReadOnly => "read_only",
        _ => "shared",
    };

    private static AgentSurface? ParseSurface(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "gui" or "acp" => AgentSurface.Gui,
        "terminal" or "cli" => AgentSurface.Terminal,
        _ => null,
    };

    /// <summary>
    /// Checks the final configuration directory an explicit account selection would launch with on the resolved
    /// surface. The launch builders apply the account environment first, then feature, profile and per-tab overrides;
    /// the ACP builder applies the definition's ACP environment last. Only the last value of the account variable
    /// decides the directory. Values are resolved against the child working directory and keys follow the platform's
    /// environment comparison. An empty result means the requested account is the effective identity.
    /// </summary>
    private string? ColdLaunchAccountConflict(
        AgentDefinition definition,
        AgentProfile profile,
        AgentAccountRecord account,
        AgentLaunchOptions? launch,
        Project project,
        AgentSurface surface,
        string workingDirectory,
        bool relativeWorkingDirectoryKnown,
        IReadOnlyDictionary<string, string>? inheritedEnvironment)
    {
        if (definition.Accounts is not { Mode: AccountModes.EnvDir, Env: { Length: > 0 } envName }
            || string.IsNullOrWhiteSpace(account.Directory))
        {
            return null;
        }

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var resolved = _accounts!.Describe(definition, profile, project, launch);
        string? effective = null;
        var protectedKey = false;
        var homeEnvironment = new Dictionary<string, string>(comparer);

        void ApplyHome(IReadOnlyDictionary<string, string>? environment)
        {
            if (environment is null)
            {
                return;
            }
            foreach (var name in new[] { "HOME", "USERPROFILE" })
            {
                if (TryGetPlatformEnvironment(environment, name, comparer, out var value))
                {
                    homeEnvironment[name] = value;
                }
            }
        }

        void Apply(IReadOnlyDictionary<string, string>? environment)
        {
            if (environment is not null && TryGetPlatformEnvironment(environment, envName, comparer, out var value))
            {
                effective = value;
                protectedKey = true;
            }
        }

        // The ACP resolver and the terminal planner both start from the inherited login/shell environment; it is not
        // a protected layer, so an account-isolation unset removes it unless a later layer sets the variable.
        ApplyHome(inheritedEnvironment);
        if (inheritedEnvironment is not null
            && TryGetPlatformEnvironment(inheritedEnvironment, envName, comparer, out var inheritedValue))
        {
            effective = inheritedValue;
        }
        ApplyHome(definition.Capabilities.BaseEnv);
        Apply(definition.Capabilities.BaseEnv);
        ApplyHome(resolved.Environment);
        Apply(resolved.Environment);
        var accountKeyUnset = resolved.UnsetEnvironment?.Any(name => comparer.Equals(name, envName)) == true;

        if (surface == AgentSurface.Terminal)
        {
            var permissionEnvironment = TerminalPermissionEnvironment(definition, profile, launch);
            ApplyHome(permissionEnvironment);
            Apply(permissionEnvironment);
        }
        ApplyHome(FeatureEnvironment(definition.Capabilities.Features, profile, "HOME", comparer));
        ApplyHome(FeatureEnvironment(definition.Capabilities.Features, profile, "USERPROFILE", comparer));
        Apply(FeatureEnvironment(definition.Capabilities.Features, profile, envName, comparer));
        ApplyHome(profile.Env);
        Apply(profile.Env);
        ApplyHome(launch?.Env);
        Apply(launch?.Env);
        if (surface == AgentSurface.Gui)
        {
            ApplyHome(definition.Acp?.Env);
            Apply(definition.Acp?.Env);
        }

        if (account.IsDefaultOrigin)
        {
            // An explicit default selection keeps CLAUDE_CONFIG_DIR absent; what remains is the home directory the
            // child will read ~/.claude.json from. A profile/launch HOME override selects a different account identity.
            var expectedHome = AgentLaunchEnvironment.HomeOfDirectory(account.Directory);
            var effectiveHome = AgentLaunchEnvironment.EffectiveHome(homeEnvironment);
            if (expectedHome is not null
                && (effectiveHome is null || !LaunchPathIdentity.Same(effectiveHome, expectedHome, workingDirectory)))
            {
                return $"The launch configures a different home directory than the default account's authentication home; account '{account.Id}' cannot be guaranteed. Clear the HOME/USERPROFILE override or select the matching account.";
            }
            return null;
        }

        // The ACP resolver strips account-isolation unsets after all overrides; the terminal compiler keeps a
        // variable that any layer already set.
        if (accountKeyUnset && !protectedKey)
        {
            effective = null;
        }

        if (effective is null)
        {
            return $"The launch for account '{account.Id}' would leave '{envName}' unset; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        if (string.IsNullOrWhiteSpace(effective))
        {
            return $"The launch would select a blank configuration directory ('{envName}') for account '{account.Id}'; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        if (!relativeWorkingDirectoryKnown && !Path.IsPathFullyQualified(effective))
        {
            return $"The launch would resolve a relative configuration directory ('{envName}') in a worktree that does not exist yet; account '{account.Id}' cannot be guaranteed before creation. Use the account's absolute directory or a shared launch.";
        }
        if (!LaunchPathIdentity.Same(effective, account.Directory, workingDirectory))
        {
            return $"The launch would select a different configuration directory ('{envName}') than account '{account.Id}'; the requested account cannot be guaranteed. Clear the launch override or select the matching account.";
        }
        return null;
    }

    /// <summary>The permission-mode environment the terminal compiler applies before feature and profile values.</summary>
    private IReadOnlyDictionary<string, string>? TerminalPermissionEnvironment(
        AgentDefinition definition,
        AgentProfile profile,
        AgentLaunchOptions? launch)
    {
        var capability = definition.Capabilities.Permission;
        if (capability is null)
        {
            return null;
        }
        var wanted = string.IsNullOrEmpty(profile.Permission)
            ? _settings.Current.Agents.DefaultPermission
            : profile.Permission;
        var permission = !string.IsNullOrEmpty(wanted) && capability.Modes.ContainsKey(wanted)
            ? wanted
            : capability.Default;
        if (!string.IsNullOrEmpty(launch?.Permission) && capability.Modes.ContainsKey(launch.Permission))
        {
            permission = launch.Permission;
        }
        return permission is not null && capability.Modes.TryGetValue(permission, out var spec) ? spec.Env : null;
    }

    private static IReadOnlyDictionary<string, string>? FeatureEnvironment(
        IReadOnlyList<AgentFeature> features,
        AgentProfile profile,
        string envName,
        StringComparer comparer)
    {
        Dictionary<string, string>? environment = null;
        foreach (var feature in features)
        {
            if (string.IsNullOrEmpty(feature.Env)
                || !comparer.Equals(feature.Env, envName)
                || !AgentLaunchEnvironment.TryGetFeatureValue(feature, profile, out var value))
            {
                continue;
            }
            (environment ??= new(StringComparer.Ordinal))[feature.Env] = value;
        }
        return environment;
    }

    private static bool TryGetPlatformEnvironment(
        IReadOnlyDictionary<string, string> environment,
        string name,
        StringComparer comparer,
        out string value)
    {
        if (environment.TryGetValue(name, out value!))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var (key, candidate) in environment)
            {
                if (comparer.Equals(key, name))
                {
                    value = candidate;
                    return true;
                }
            }
        }
        return false;
    }

    private string? EffectiveAccountId(
        AgentDefinition definition,
        AgentProfile profile,
        Project project,
        AgentLaunchOptions? launch)
    {
        if (_backends is not null)
        {
            return _backends.ResolveEffectiveAccountId(definition, profile, project, launch);
        }
        if (AgentBackendRefs.TryParseAccount(launch?.BackendRef, out var backendAccount)
            && (_accounts?.GetAccounts(definition).Any(a => string.Equals(a.Id, backendAccount, StringComparison.OrdinalIgnoreCase)) ?? false))
        {
            return backendAccount;
        }
        return launch?.AccountId;
    }

    private static bool AccountIdsEqual(string? effective, string requested) =>
        string.Equals(effective, requested, StringComparison.OrdinalIgnoreCase);

    private static string BackendAccountConflict(string requested, string? effective) =>
        effective is null
            ? $"The saved launch backend selects a provider or tunnel, not account '{requested}'; the requested account cannot be guaranteed. Select the matching backend or a new session."
            : $"The saved launch backend selects account '{effective}', not '{requested}'; the requested account cannot be guaranteed. Select the matching account or a new session.";

    private static AgentLaunchOptions WithAccountId(AgentLaunchOptions? source, string? accountId) => new()
    {
        Model = source?.Model,
        Effort = source?.Effort,
        Fast = source?.Fast,
        Permission = source?.Permission,
        AccountId = accountId,
        BackendRef = source?.BackendRef,
        Surface = source?.Surface,
        Prompt = source?.Prompt,
        CollabThreadId = source?.CollabThreadId,
        CollabTaskId = source?.CollabTaskId,
        CollabDeliveryId = source?.CollabDeliveryId,
        Resume = source?.Resume ?? false,
        SessionId = source?.SessionId,
        Env = source?.Env,
        TunnelProvider = source?.TunnelProvider,
        TunnelLoopbackBaseUrl = source?.TunnelLoopbackBaseUrl,
    };

    private string? CachedGuiWorkingDirectory(ProjectItem item)
    {
        var registry = _tabRegistryFactory?.Invoke();
        if (registry is null)
        {
            return null;
        }
        foreach (var model in registry.GetOpenAgentGuis())
        {
            if (string.Equals(model.Item.Id, item.Id, StringComparison.Ordinal))
            {
                return model.WorkingDirectory;
            }
        }
        return null;
    }

    private async Task<IReadOnlyDictionary<string, string>?> InheritedLaunchEnvironmentAsync(
        AgentSurface surface,
        CancellationToken cancellationToken)
    {
        if (surface == AgentSurface.Gui && _acpLaunchResolver is not null)
        {
            return await _acpLaunchResolver.GetLoginEnvironmentAsync(cancellationToken).ConfigureAwait(false);
        }
        if (surface == AgentSurface.Terminal && _terminalEnvironment is not null)
        {
            return _terminalEnvironment.Build();
        }
        return null;
    }

    private string? StoppedTerminalBridgeConflict(Project project, ProjectItem item, AgentDefinition definition)
    {
        // The terminal bridge setting is local to this computer. A session on another host is delivered by that
        // host's own bridge, so this setting must not reject direct reuse of it.
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            return null;
        }
        if (_settings.Current.Agents.Collab.EnableTerminalBridge)
        {
            return null;
        }
        var surface = Workspace.AgentTabSurface.Resolve(
            project,
            item,
            definition,
            CanUseSandboxGui(project, item));
        if (surface != AgentSurface.Terminal || IsSessionRunning(item))
        {
            return null;
        }
        return $"Agent '{definition.Name}' resolves to Terminal mode, but Terminal CLI collaboration bridge is disabled in settings.";
    }

    private bool CanUseSandboxGui(Project project, ProjectItem item) =>
        CanUseSandboxGui(project, item.WorkspaceId);

    private bool CanUseSandboxGui(Project project, string? workspaceId)
    {
        if (_sandboxes is null)
        {
            return true;
        }
        var workspace = !string.IsNullOrEmpty(workspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == workspaceId)
            : null;
        return !_sandboxes.IsSandboxed(project, workspace) || _sandboxes.SupportsAcpStdio(project, workspace);
    }

    /// <summary>
    /// Verifies that an existing target's actual surface, backend and config directory match the account a receipt
    /// would name. Shared by direct routing and named deduplication so both re-check the child they touch.
    /// </summary>
    private async Task<string?> ValidateExistingTargetAccountAsync(
        ProjectItem item,
        AgentAccountRecord requested,
        CancellationToken cancellationToken)
    {
        if (item.AgentId is not { } agentId || _catalog.Find(agentId) is not { } definition)
        {
            return "Account selection is unavailable for this existing session.";
        }
        var currentAccountId = item.Launch?.AccountId;
        if (string.IsNullOrWhiteSpace(currentAccountId))
        {
            // A null launch account is the user's default, but it does not record which account that was.
            return $"Session '{item.Id}' started without an explicit account; its running identity cannot be verified. Delegate a new session to select an account.";
        }
        if (!string.Equals(currentAccountId, requested.Id, StringComparison.OrdinalIgnoreCase))
        {
            return $"This session already uses account '{currentAccountId}'; a running session keeps its identity. Delegate a new session to use '{requested.Id}'.";
        }
        var project = _index.FindProjectOf(item.Id);
        if (project is null)
        {
            return "Session project could not be resolved.";
        }
        var profile = _settings.Current.Agents.ProfileOf(definition.Id);
        if (!IsSessionRunning(item))
        {
            var effectiveAccountId = EffectiveAccountId(definition, profile, project, item.Launch);
            if (!AccountIdsEqual(effectiveAccountId, requested.Id))
            {
                return BackendAccountConflict(requested.Id, effectiveAccountId);
            }
            var surface = Workspace.AgentTabSurface.Resolve(
                project,
                item,
                definition,
                CanUseSandboxGui(project, item));
            var workingDirectory = surface == AgentSurface.Gui
                ? CachedGuiWorkingDirectory(item)
                    ?? AgentLaunchPaths.EffectiveWorkingDirectory(project, item)
                : AgentLaunchPaths.EffectiveWorkingDirectory(project, item);
            var inheritedEnvironment = requested.IsDefaultOrigin
                ? await InheritedLaunchEnvironmentAsync(surface, cancellationToken).ConfigureAwait(false)
                : null;
            var conflict = ColdLaunchAccountConflict(
                definition,
                profile,
                requested,
                WithAccountId(item.Launch, effectiveAccountId),
                project,
                surface,
                workingDirectory,
                relativeWorkingDirectoryKnown: true,
                inheritedEnvironment);
            if (conflict is not null)
            {
                return conflict;
            }
            if (definition.Accounts is { Mode: AccountModes.GlobalKeyring })
            {
                var active = _accounts!.GetActiveGlobalAccountId(definition.Id);
                if (!string.Equals(active, requested.Id, StringComparison.OrdinalIgnoreCase))
                {
                    return $"Session '{item.Id}' is stopped with saved account '{requested.Id}', but the active machine-wide keychain account for '{definition.Name}' is '{active ?? "none"}'. Switch it in Settings before waking this session.";
                }
            }
            return null;
        }
        if (definition.Accounts is null)
        {
            return null;
        }
        // GlobalKeyring sessions carry account identity and backend in their evidence too: a running child launched
        // through a managed provider or tunnel must not be accepted as the requested keychain account.
        var envName = definition.Accounts is { Mode: AccountModes.EnvDir, Env: { Length: > 0 } variable }
            ? variable
            : null;
        return WarmLaunchAccountConflict(item, requested, envName);
    }

    private string? WarmLaunchAccountConflict(ProjectItem item, AgentAccountRecord account, string? envName)
    {
        var evidence = LaunchedEvidence(item, envName ?? account.Directory ?? "");
        if (evidence is null)
        {
            return $"Session '{item.Id}' is running, but its launch evidence is unavailable; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        var evidenceAccountId = evidence.AccountId;
        if (!string.IsNullOrWhiteSpace(evidence.BackendRef)
            && !AgentBackendRefs.TryParseAccount(evidence.BackendRef, out _))
        {
            return $"Session '{item.Id}' was launched through a non-account backend; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (evidenceAccountId is null && AgentBackendRefs.TryParseAccount(evidence.BackendRef, out var backendAccount))
        {
            evidenceAccountId = backendAccount;
        }
        if (!string.IsNullOrWhiteSpace(evidenceAccountId)
            && !string.Equals(evidenceAccountId, account.Id, StringComparison.OrdinalIgnoreCase))
        {
            return BackendAccountConflict(account.Id, evidenceAccountId);
        }
        if (envName is null && string.IsNullOrWhiteSpace(evidenceAccountId) && string.IsNullOrWhiteSpace(evidence.BackendRef))
        {
            return $"Session '{item.Id}' is running without a recorded account identity; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (envName is not null && account.IsDefaultOrigin)
        {
            var expectedHome = AgentLaunchEnvironment.HomeOfDirectory(account.Directory);
            if (evidence.AccountEnvironmentPresent)
            {
                return $"Session '{item.Id}' is running with '{envName}' set, which redirects Claude's default authentication file; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
            }
            if (string.IsNullOrWhiteSpace(evidence.Home)
                || (expectedHome is not null && !LaunchPathIdentity.Same(
                    evidence.Home,
                    expectedHome,
                    evidence.WorkingDirectory ?? Environment.CurrentDirectory)))
            {
                return $"Session '{item.Id}' is running with a home directory that does not belong to default account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account.";
            }
        }
        if (envName is null || string.IsNullOrWhiteSpace(account.Directory))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(evidence.AccountDirectory))
        {
            return evidence.AccountDirectory is null
                ? $"Session '{item.Id}' was launched with a different configuration directory than account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account."
                : $"Session '{item.Id}' was launched with a blank configuration directory; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (string.IsNullOrWhiteSpace(evidence.WorkingDirectory) && !Path.IsPathFullyQualified(evidence.AccountDirectory))
        {
            return $"Session '{item.Id}' was launched with a relative configuration directory and no recorded working directory; account '{account.Id}' cannot be verified. Delegate a new session to use that account.";
        }
        if (!LaunchPathIdentity.Same(
                evidence.AccountDirectory,
                account.Directory,
                evidence.WorkingDirectory ?? Environment.CurrentDirectory))
        {
            return $"Session '{item.Id}' was launched with a different configuration directory than account '{account.Id}'; the running account cannot be verified. Delegate a new session to use that account.";
        }
        return null;
    }

    private sealed record LaunchEvidence(
        string? AccountDirectory,
        string? WorkingDirectory,
        string? AccountId,
        string? BackendRef,
        string? Home,
        bool AccountEnvironmentPresent);

    private LaunchEvidence? LaunchedEvidence(ProjectItem item, string envName)
    {
        // A live terminal owns the spec of its actual process, so it wins when the app also has a bus entry for the
        // item. Otherwise a connected GUI bridge carries the plan it started with.
        var terminal = _terminalSessions?.Find(item.Id);
        if (terminal is { IsRunning: true })
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var configured = TryGetPlatformEnvironment(terminal.Spec.Environment, envName, comparer, out var configuredValue);
            var directory = terminal.Spec.AccountDirectory
                ?? (configured ? configuredValue : null);
            return new LaunchEvidence(
                directory,
                terminal.Spec.WorkingDirectory,
                terminal.Spec.AccountId,
                terminal.Spec.BackendRef,
                AgentLaunchEnvironment.EffectiveHome(terminal.Spec.Environment),
                configured);
        }
        if (_sessions.Find(item.Id) is not { IsConnected: true } bridge)
        {
            return null;
        }
        // One snapshot, so all the facts always describe the same connection/generation.
        var snapshot = bridge.LaunchedEvidence;
        return snapshot is not null
            ? new LaunchEvidence(
                snapshot.AccountDirectory,
                snapshot.WorkingDirectory,
                snapshot.AccountId,
                snapshot.BackendRef,
                snapshot.Home,
                snapshot.AccountEnvironmentPresent)
            : new LaunchEvidence(
                bridge.LaunchedAccountDirectory,
                bridge.LaunchedWorkingDirectory,
                bridge.LaunchedAccountId,
                bridge.LaunchedBackendRef,
                null,
                false);
    }

    /// <summary>
    /// A GUI bridge that is not connected and a terminal without a live connection are both stopped for the purpose
    /// of warming an existing tab; only a live session keeps its already-recorded identity without a new launch.
    /// </summary>
    private bool IsSessionRunning(ProjectItem item)
    {
        if (_sessions.Find(item.Id) is { IsConnected: true })
        {
            return true;
        }
        return _terminalSessions?.Find(item.Id)?.IsRunning == true;
    }

    /// <summary>
    /// Resolves a requested account id through the agent catalog and account service. Only non-secret metadata is used;
    /// a running session keeps the identity it started with.
    /// </summary>
    private (AgentAccountRecord? Account, string? Error) ResolveDelegationAccount(
        AgentDefinition definition,
        string? requestedId,
        string? currentAccountId = null)
    {
        if (string.IsNullOrWhiteSpace(requestedId)) return (null, null);
        if (definition.Accounts is null)
        {
            return (null, $"Agent '{definition.Name}' does not support account selection.");
        }
        if (_accounts is null)
        {
            return (null, "Account selection is unavailable on this computer.");
        }

        var available = _accounts.GetAccounts(definition);
        if (available.Count == 0)
        {
            return (null, $"Agent '{definition.Id}' has no configured accounts to select.");
        }
        var account = available.FirstOrDefault(a => string.Equals(a.Id, requestedId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (account is null)
        {
            return (null, $"Unknown account '{requestedId}' for agent '{definition.Id}'. Known account ids: {string.Join(", ", available.Select(a => a.Id))}.");
        }
        if (!string.IsNullOrWhiteSpace(currentAccountId)
            && !string.Equals(currentAccountId, account.Id, StringComparison.OrdinalIgnoreCase))
        {
            return (null, $"This session already uses account '{currentAccountId}'; a running session keeps its identity. Delegate a new session to use '{account.Id}'.");
        }
        return (account, null);
    }

    private static string TruncateTitle(string text, int max = 32)
    {
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
        return firstLine.Length <= max ? firstLine : firstLine[..max] + "…";
    }

    private static string TruncateBody(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n…(truncated)";

    private static string EscapeXml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
             .Replace("\"", "&quot;", StringComparison.Ordinal)
             .Replace("<", "&lt;", StringComparison.Ordinal)
             .Replace(">", "&gt;", StringComparison.Ordinal);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _projects.Changed -= OnProjectsChanged;
        _activity?.Changed -= OnActivityChanged;
        _budgetGuard?.Tripped -= OnBudgetTripped;
        _ledger.TaskSettled -= OnTaskSettled;
        lock (_observerGate)
        {
            _itemObservers.Clear();
        }
        _index.Dispose();
        _ledger.SignalWaiters();
        _ledger.Dispose();
        _sessions.Dispose();
    }
}
