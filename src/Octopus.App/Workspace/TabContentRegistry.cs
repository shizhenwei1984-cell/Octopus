using Avalonia.Controls;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Services.Sandboxes;
using Octopus.App.Terminals;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Git;
using Octopus.Sandbox;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Workspace;

/// <summary>Creates the control behind each tab (a terminal or a file preview) once and ends it when the item is closed.</summary>
public sealed class TabContentRegistry(
    IItemLaunchService launcher,
    ITerminalConnectionFactory factory,
    ISettingsStore settings,
    IGitService git,
    IFileTreeService files,
    IDialogService dialogs,
    IServiceProvider services,
    Octopus.Terminal.Avalonia.TerminalSessionRegistry? sessions = null,
    Octopus.App.Remote.RemoteProjects? remote = null) : ITabContentRegistry
{
    private readonly record struct ControlEntry(Control Control, AgentGuiTabViewModel? AgentModel);

    private readonly object _gate = new();
    private readonly Dictionary<string, ControlEntry> _controls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Task>> _releasing = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _activeReleases = [];
    private readonly Dictionary<string, List<Func<Task>>> _pendingCapturedReleases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PendingConfirmation>> _pendingConfirmations = new(StringComparer.Ordinal);
    /// <summary>
    /// Agent conversations whose tab was closed but which keep running: the view model (and its session) is kept, the
    /// view is let go. <see cref="GetOrCreate"/> puts a new view over it when the tab opens again.
    /// </summary>
    private readonly Dictionary<string, AgentGuiTabViewModel> _detached = new(StringComparer.Ordinal);

    /// <summary>
    /// Bounded tracking handle for an in-flight close confirmation. Captures the owning agent view model up front so
    /// detaching the tab view (which clears <c>view.DataContext</c>) does not invalidate the confirmation, while
    /// retiring the owner or restarting its terminal session in place invalidates it immediately.
    /// </summary>
    internal sealed class PendingConfirmation : IDisposable
    {
        private readonly TabContentRegistry _owner;
        private readonly string _itemId;
        private readonly Control? _originalControl;
        private readonly AgentGuiTabViewModel? _originalAgentModel;
        private readonly Octopus.Terminal.Avalonia.TerminalSession? _originalSession;
        private readonly long? _originalSessionGeneration;
        private bool _invalidated;
        private bool _disposed;

        internal PendingConfirmation(
            TabContentRegistry owner,
            string itemId,
            Control? originalControl,
            AgentGuiTabViewModel? originalAgentModel,
            Octopus.Terminal.Avalonia.TerminalSession? originalSession)
        {
            _owner = owner;
            _itemId = itemId;
            _originalControl = originalControl;
            _originalAgentModel = originalAgentModel;
            _originalSession = originalSession;
            _originalSessionGeneration = originalSession?.Generation;
        }

        internal void InvalidateLocked() => _invalidated = true;

        internal bool IsStillCurrent()
        {
            ControlEntry currentEntry;
            AgentGuiTabViewModel? currentDetached;
            lock (_owner._gate)
            {
                if (_invalidated)
                {
                    return false;
                }
                _owner._controls.TryGetValue(_itemId, out currentEntry);
                _owner._detached.TryGetValue(_itemId, out currentDetached);
            }

            var currentSession = _owner.FindSession(_itemId);
            if (_originalAgentModel is not null)
            {
                if (!ReferenceEquals(currentDetached, _originalAgentModel)
                    && !ReferenceEquals(currentEntry.AgentModel, _originalAgentModel))
                {
                    return false;
                }
            }
            else if (_originalControl is not null)
            {
                if (!ReferenceEquals(currentEntry.Control, _originalControl))
                {
                    return false;
                }
            }
            else if (_originalSession is null)
            {
                if (currentEntry.Control is not null || currentDetached is not null || currentSession is not null)
                {
                    return false;
                }
            }

            if (_originalSession is not null
                && (!ReferenceEquals(currentSession, _originalSession)
                    || currentSession.Generation != _originalSessionGeneration))
            {
                return false;
            }
            return true;
        }

        public void Dispose()
        {
            lock (_owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                if (_owner._pendingConfirmations.TryGetValue(_itemId, out var list))
                {
                    list.Remove(this);
                    if (list.Count == 0)
                    {
                        _owner._pendingConfirmations.Remove(_itemId);
                    }
                }
            }
        }
    }

    private Octopus.Terminal.Avalonia.TerminalSession? FindSession(string itemId) => sessions?.Find(itemId);

    internal PendingConfirmation BeginConfirmation(string itemId)
    {
        lock (_gate)
        {
            _controls.TryGetValue(itemId, out var entry);
            _detached.TryGetValue(itemId, out var detached);
            var agentModel = entry.AgentModel ?? detached;
            var confirmation = new PendingConfirmation(
                this,
                itemId,
                entry.Control,
                agentModel,
                FindSession(itemId));
            if (!_pendingConfirmations.TryGetValue(itemId, out var list))
            {
                list = [];
                _pendingConfirmations[itemId] = list;
            }
            list.Add(confirmation);
            return confirmation;
        }
    }

    private void InvalidatePendingConfirmationsLocked(string itemId)
    {
        if (_pendingConfirmations.TryGetValue(itemId, out var list))
        {
            foreach (var confirmation in list)
            {
                confirmation.InvalidateLocked();
            }
        }
    }

    public Control GetOrCreate(Project project, ProjectItem item)
    {
        AgentGuiTabViewModel? detached;
        lock (_gate)
        {
            if (_controls.TryGetValue(item.Id, out var existing))
            {
                return existing.Control;
            }
            _detached.Remove(item.Id, out detached);
        }

        if (detached is not null)
        {
            var view = new AgentGuiTabView { DataContext = detached };
            lock (_gate)
            {
                _controls[item.Id] = new ControlEntry(view, detached);
            }
            return view;
        }

        AgentGuiTabViewModel? createdAgentModel = null;
        var sandboxes = services.GetService<ISandboxManager>();
        var workspace = !string.IsNullOrEmpty(item.WorkspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)
            : null;
        var target = ExecutionTargets.For(project, workspace);
        var isSandboxed = target.IsLocal && sandboxes?.IsSandboxed(project, workspace) == true;
        var canUseSandboxGui = isSandboxed && sandboxes is not null && sandboxes.SupportsAcpStdio(project, workspace);
        var sandboxAllowsGui = !isSandboxed || canUseSandboxGui;
        var effectiveFactory = isSandboxed && sandboxes is not null
            ? new SandboxTerminalConnectionFactory(sandboxes, project, workspace)
            : factory;
        var agentDefinition = item.AgentId is null ? null : services.GetService<IAgentCatalog>()?.Find(item.AgentId);
        var control = item.Kind switch
        {
            ProjectItemKind.File => new FileTabView { DataContext = new FileTabViewModel(item, files, settings, dialogs: dialogs) },
            // Resolved here, not injected: the plugin workbench needs the item opener, which needs this registry's peers.
            ProjectItemKind.Plugin => new PluginViewTab(project, item, services.GetRequiredService<PluginWorkbench>(), services.GetRequiredService<IProjectService>()),
            // A project on another computer or Cloud: GUI conversations mirror via acp/*; terminals mirror via session/*.
            // Also a branch workspace of a local project that lives on another computer (design/27).
            _ when target.IsRemote && target.HostId is { } targetHost && remote is not null =>
                TryCreateRemoteAgentGui(project, item, targetHost)
                ?? new TerminalTabView { DataContext = new TerminalTabViewModel(project, item, launcher, remote.TerminalFactory(targetHost, item), settings) { IsMirror = true } },
            // Local or Docker/Podman sandboxed ACP-capable agent opened in GUI surface: structured Style A conversation view.
            _ when AgentTabSurface.Resolve(project, item, agentDefinition, sandboxAllowsGui) == AgentSurface.Gui
                && TryCreateAgentGui(project, item, workspace, canUseSandboxGui ? sandboxes : null, out createdAgentModel) is { } guiTab => guiTab,
            _ => new TerminalTabView
            {
                DataContext = new TerminalTabViewModel(
                    project,
                    item,
                    launcher,
                    effectiveFactory,
                    settings,
                    sessions,
                    services.GetService<Octopus.Platform.IFileOpener>(),
                    services.GetService<Octopus.App.Services.Workspaces.IWorkspaceManager>()?.HomeDirectory,
                    sandboxes),
            },
        };
        lock (_gate)
        {
            _controls[item.Id] = new ControlEntry(control, createdAgentModel);
        }
        StartupTrace.Log("tab:create", $"{item.Kind}/{control.GetType().Name}");
        return control;
    }

    private Control? TryCreateRemoteAgentGui(Project project, ProjectItem item, string hostId)
    {
        if (remote is null || item.Kind != ProjectItemKind.Agent || item.Surface != AgentSurface.Gui)
        {
            return null;
        }
        var vm = new RemoteAgentGuiTabViewModel(
            project,
            item,
            remote.Runtime,
            services.GetService<IItemOpener>(),
            services.GetService<IPickerService>(),
            isCloudHost: remote.IsCloudHost(hostId),
            hostId: hostId);
        return new RemoteAgentGuiTabView { DataContext = vm };
    }

    public bool TryEnsureAgentGuiStartedHeadless(Project project, ProjectItem item)
    {
        if (!ExecutionTargets.For(project, item).IsLocal)
        {
            return false;
        }

        AgentGuiTabView? existingView = null;
        AgentGuiTabViewModel? existingDetached = null;
        lock (_gate)
        {
            if (_controls.TryGetValue(item.Id, out var existing))
            {
                if (existing.Control is AgentGuiTabView guiView)
                {
                    existingView = guiView;
                }
                else
                {
                    return false;
                }
            }
            else if (_detached.TryGetValue(item.Id, out var detached))
            {
                existingDetached = detached;
            }
        }

        if (existingView is not null)
        {
            existingView.EnsureStarted();
            return true;
        }
        if (existingDetached is not null)
        {
            existingDetached.EnsureStarted();
            return true;
        }

        var sandboxes = services.GetService<ISandboxManager>();
        var workspace = !string.IsNullOrEmpty(item.WorkspaceId)
            ? project.Workspaces.FirstOrDefault(w => w.Id == item.WorkspaceId)
            : null;
        var isSandboxed = sandboxes?.IsSandboxed(project, workspace) == true;
        var canUseSandboxGui = isSandboxed && sandboxes is not null && sandboxes.SupportsAcpStdio(project, workspace);
        var sandboxAllowsGui = !isSandboxed || canUseSandboxGui;
        var agentDefinition = item.AgentId is null ? null : services.GetService<IAgentCatalog>()?.Find(item.AgentId);
        if (AgentTabSurface.Resolve(project, item, agentDefinition, sandboxAllowsGui) != AgentSurface.Gui)
        {
            return false;
        }
        if (TryCreateAgentGuiModel(project, item, workspace, canUseSandboxGui ? sandboxes : null) is not { } model)
        {
            return false;
        }

        AgentGuiTabView? raceView = null;
        AgentGuiTabViewModel winner;
        lock (_gate)
        {
            if (_controls.TryGetValue(item.Id, out var racedControl))
            {
                raceView = racedControl.Control as AgentGuiTabView;
                winner = racedControl.AgentModel ?? model;
            }
            else if (_detached.TryGetValue(item.Id, out var racedDetached))
            {
                winner = racedDetached;
            }
            else
            {
                _detached[item.Id] = model;
                winner = model;
            }
        }

        if (!ReferenceEquals(winner, model))
        {
            model.Dispose();
        }
        if (raceView is not null)
        {
            raceView.EnsureStarted();
            return true;
        }
        winner.SetViewVisible(false);
        winner.EnsureStarted();
        return true;
    }

    private Control? TryCreateAgentGui(
        Project project,
        ProjectItem item,
        ProjectWorkspace? workspace,
        ISandboxManager? sandboxForAcp,
        out AgentGuiTabViewModel? createdModel)
    {
        createdModel = TryCreateAgentGuiModel(project, item, workspace, sandboxForAcp);
        return createdModel is null ? null : new AgentGuiTabView { DataContext = createdModel };
    }

    private AgentGuiTabViewModel? TryCreateAgentGuiModel(
        Project project,
        ProjectItem item,
        ProjectWorkspace? workspace,
        ISandboxManager? sandboxForAcp)
    {
        if (item.Surface != AgentSurface.Gui || string.IsNullOrWhiteSpace(item.AgentId))
        {
            return null;
        }
        var catalog = services.GetService<IAgentCatalog>();
        var definition = catalog?.Find(item.AgentId);
        // Hard constraint: any agent without ACP support always opens in a terminal.
        if (definition is null || !definition.SupportsAcp)
        {
            return null;
        }
        var launchResolver = services.GetService<AcpLaunchResolver>();
        var hostSessionFactory = services.GetService<IAcpSessionFactory>();
        var dialects = services.GetService<AcpDialectRegistry>();
        if (launchResolver is null || hostSessionFactory is null || dialects is null)
        {
            return null;
        }
        var sessionFactory = sandboxForAcp is not null
            ? new SandboxAcpSessionFactory(sandboxForAcp, project, workspace, dialects)
            : hostSessionFactory;
        return new AgentGuiTabViewModel(
            project,
            item,
            definition,
            settings,
            services.GetRequiredService<IAgentScanner>(),
            services.GetRequiredService<IAgentCommandCompiler>(),
            launchResolver,
            sessionFactory,
            dialects,
            services.GetRequiredService<IProjectService>(),
            services.GetRequiredService<IItemOpener>(),
            services.GetService<IPickerService>(),
            services.GetService<IItemActivityService>(),
            services.GetService<IAgentAccountService>(),
            () => services.GetService<IWorkspaceCommands>(),
            services.GetService<ISubagentService>(),
            services.GetService<IModelDiscovery>(),
            services.GetService<Octopus.Platform.IFileOpener>(),
            services.GetService<Octopus.App.Bots.IBotService>(),
            services.GetService<Octopus.App.Collab.ICollabCoordinator>(),
            services.GetService<Octopus.App.Bots.BotScheduleMcpServer>(),
            services.GetService<IWorkspaceFileIndex>(),
            services.GetService<Octopus.Agents.Providers.IAgentBackendResolver>(),
            services.GetService<Octopus.Agents.Memory.IProjectMemoryService>(),
            services.GetService<Octopus.Platform.IAppPaths>(),
            services.GetService<ISessionTelemetryService>(),
            services.GetService<PluginMcpServer>(),
            services.GetService<PluginAgentBridge>(),
            services.GetService<ISessionStatsStore>());
    }

    public Control GetOrCreateDiff(DiffTabRequest request)
    {
        lock (_gate)
        {
            if (_controls.TryGetValue(request.Key, out var existing))
            {
                if (existing.Control.DataContext is DiffTabViewModel existingVm)
                {
                    existingVm.UpdateRequest(request);
                }
                return existing.Control;
            }
        }
        // A change of a project on another computer: that computer's git and files answer for it.
        var current = services.GetRequiredService<IProjectService>().Current;
        var access = services.GetService<Octopus.App.Remote.RemoteProjectAccess>();
        var control = new DiffTabView
        {
            DataContext = new DiffTabViewModel(
                request,
                access?.GitOf(current) ?? git,
                access?.GitOf(current) is null ? files : access.TreeOf(current) ?? files,
                settings,
                services.GetService<Octopus.App.Services.Forge.IPullRequestReviewSessionStore>(),
                services.GetService<Octopus.App.Services.Forge.IPullRequestProvider>(),
                services.GetService<IDialogService>()),
        };
        lock (_gate)
        {
            _controls[request.Key] = new ControlEntry(control, null);
        }
        return control;
    }

    public ITabContent? Find(string itemId)
    {
        lock (_gate)
        {
            if (_controls.TryGetValue(itemId, out var entry))
            {
                return entry.Control as ITabContent;
            }
            return _detached.TryGetValue(itemId, out var model) ? new DetachedAgent(model) : null;
        }
    }

    public IReadOnlyList<AgentGuiTabViewModel> GetOpenAgentGuis()
    {
        lock (_gate)
        {
            var result = new List<AgentGuiTabViewModel>(_controls.Count + _detached.Count);
            foreach (var entry in _controls.Values)
            {
                if (entry.Control is AgentGuiTabView { DataContext: AgentGuiTabViewModel vm }) result.Add(vm);
            }
            foreach (var detached in _detached.Values)
            {
                result.Add(detached);
            }
            return result;
        }
    }

    public void Detach(string itemId)
    {
        // Only an agent conversation can live without its view. A terminal's control is what reads its session
        // (title, exit, activity), so it is kept as it is: off screen, nothing of it is laid out or drawn.
        AgentGuiTabView? view;
        AgentGuiTabViewModel? detachedModel;
        lock (_gate)
        {
            if (!_controls.TryGetValue(itemId, out var entry)
                || entry.Control is not AgentGuiTabView agentView
                || entry.AgentModel is not { } model)
            {
                return;
            }
            _controls.Remove(itemId);
            _detached[itemId] = model;
            view = agentView;
            detachedModel = model;
        }
        detachedModel.SetViewVisible(false);
        view.DataContext = null;
    }

    public Func<Task>? CaptureForRelease(string itemId)
    {
        Func<Task>? handle = null;
        var notifySessionChanged = false;
        lock (_gate)
        {
            if (_detached.Remove(itemId, out var model))
            {
                InvalidatePendingConfirmationsLocked(itemId);
                handle = CreateCapturedReleaseLocked(itemId, () => ReleaseDetachedAsync(itemId, model));
            }
            else if (_controls.Remove(itemId, out var entry))
            {
                InvalidatePendingConfirmationsLocked(itemId);
                var retiredSession = entry.Control is TerminalTabView ? sessions?.TakeDetached(itemId) : null;
                notifySessionChanged = retiredSession is not null;
                handle = CreateCapturedReleaseLocked(itemId, () => ReleaseCoreAsync(itemId, entry.Control, retiredSession));
            }
            else if (sessions?.TakeDetached(itemId) is { } headlessSession)
            {
                InvalidatePendingConfirmationsLocked(itemId);
                notifySessionChanged = true;
                handle = CreateCapturedReleaseLocked(itemId, () => ReleaseHeadlessSessionAsync(itemId, headlessSession));
            }
        }

        if (notifySessionChanged)
        {
            sessions!.NotifyChanged(itemId);
        }
        return handle;
    }

    public Task WaitForReleaseAsync(string itemId)
    {
        List<Func<Task>>? pendingHandles = null;
        List<Task>? activeTasks = null;
        lock (_gate)
        {
            if (_pendingCapturedReleases.TryGetValue(itemId, out var pending) && pending.Count > 0)
            {
                pendingHandles = [.. pending];
            }
            if (_releasing.TryGetValue(itemId, out var active) && active.Count > 0)
            {
                activeTasks = [.. active];
            }
        }

        List<Task>? waiting = null;
        if (pendingHandles is not null)
        {
            foreach (var handle in pendingHandles)
            {
                var task = handle();
                if (!task.IsCompletedSuccessfully)
                {
                    waiting ??= [];
                    if (!waiting.Contains(task))
                    {
                        waiting.Add(task);
                    }
                }
            }
        }
        if (activeTasks is not null)
        {
            foreach (var task in activeTasks)
            {
                if (!task.IsCompletedSuccessfully)
                {
                    waiting ??= [];
                    if (!waiting.Contains(task))
                    {
                        waiting.Add(task);
                    }
                }
            }
        }
        return waiting switch
        {
            null or { Count: 0 } => Task.CompletedTask,
            { Count: 1 } => waiting[0],
            _ => Task.WhenAll(waiting),
        };
    }

    public Task ReleaseAsync(string itemId)
    {
        if (CaptureForRelease(itemId) is { } captured)
        {
            var current = captured();
            var all = WaitForReleaseAsync(itemId);
            if (ReferenceEquals(all, current) || all.IsCompletedSuccessfully)
            {
                return current;
            }
            return current.IsCompletedSuccessfully ? all : Task.WhenAll(current, all);
        }
        return WaitForReleaseAsync(itemId);
    }

    public async Task ReleaseAllAsync()
    {
        List<Func<Task>> pendingHandles;
        List<string> liveIds;
        lock (_gate)
        {
            foreach (var list in _pendingConfirmations.Values)
            {
                foreach (var confirmation in list)
                {
                    confirmation.InvalidateLocked();
                }
            }
            _pendingConfirmations.Clear();
            pendingHandles = _pendingCapturedReleases.Values.SelectMany(list => list).ToList();
            liveIds = _controls.Keys.Concat(_detached.Keys).ToList();
        }

        foreach (var pending in pendingHandles)
        {
            _ = pending();
        }
        foreach (var id in liveIds)
        {
            _ = ReleaseAsync(id);
        }

        List<Task> activeReleases;
        lock (_gate)
        {
            activeReleases = [.. _activeReleases];
        }
        if (activeReleases.Count > 0)
        {
            await Task.WhenAll(activeReleases).ConfigureAwait(false);
        }
        // Sessions that never had a tab.
        if (sessions is not null) await sessions.CloseAllAsync().ConfigureAwait(false);
    }

    public async Task<bool> AnyRunningChildAsync()
    {
        List<ITabContent> controls;
        List<AgentGuiTabViewModel> detached;
        lock (_gate)
        {
            controls = _controls.Values.Select(e => e.Control).OfType<ITabContent>().ToList();
            detached = [.. _detached.Values];
        }
        var checks = controls.Select(c => c.HasRunningChildAsync())
            .Concat(detached.Select(m => m.HasRunningChildAsync())).ToList();
        if ((await Task.WhenAll(checks)).Any(running => running)) return true;
        // Sessions that never had a tab count too: quitting ends their programs just the same.
        return sessions is not null && await sessions.AnyRunningChildAsync();
    }

    public async Task<bool> AnyUnsavedChangesAsync()
    {
        List<ITabContent> controls;
        lock (_gate)
        {
            controls = _controls.Values.Select(e => e.Control).OfType<ITabContent>().ToList();
        }
        var checks = controls.Select(c => c.HasUnsavedChangesAsync()).ToList();
        return (await Task.WhenAll(checks)).Any(unsaved => unsaved);
    }

    public IReadOnlySet<string> GetUnsavedFilePaths()
    {
        var paths = new HashSet<string>(PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var entry in _controls.Values)
            {
                switch (entry.Control)
                {
                    case FileTabView { Model: { HasUnsavedChanges: true, Path.Length: > 0 } model }:
                        paths.Add(model.Path);
                        break;
                    case DiffTabView { Model: { HasUnsavedChanges: true } model }:
                        paths.Add(model.Request.FullPath);
                        break;
                }
            }
        }
        return paths;
    }

    private Func<Task> CreateCapturedReleaseLocked(string itemId, Func<Task> body)
    {
        TaskCompletionSource? completion = null;
        Func<Task>? handle = null;
        handle = () =>
        {
            TaskCompletionSource toStart;
            lock (_gate)
            {
                if (completion is not null)
                {
                    return completion.Task;
                }
                if (_pendingCapturedReleases.TryGetValue(itemId, out var pending))
                {
                    pending.Remove(handle!);
                    if (pending.Count == 0)
                    {
                        _pendingCapturedReleases.Remove(itemId);
                    }
                }
                // Register tracked release BEFORE executing cleanup so fast background completion cannot leak it.
                toStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                completion = toStart;
                AddTrackedReleaseLocked(itemId, toStart.Task);
            }
            _ = ExecuteTrackedReleaseAsync(itemId, toStart.Task, toStart, body);
            return toStart.Task;
        };
        if (!_pendingCapturedReleases.TryGetValue(itemId, out var list))
        {
            list = [];
            _pendingCapturedReleases[itemId] = list;
        }
        list.Add(handle);
        return handle;
    }

    private void AddTrackedReleaseLocked(string itemId, Task tracked)
    {
        if (!_releasing.TryGetValue(itemId, out var list))
        {
            list = [];
            _releasing[itemId] = list;
        }
        list.Add(tracked);
        _activeReleases.Add(tracked);
    }

    private void RemoveTrackedRelease(string itemId, Task tracked)
    {
        lock (_gate)
        {
            _activeReleases.Remove(tracked);
            if (_releasing.TryGetValue(itemId, out var list))
            {
                list.Remove(tracked);
                if (list.Count == 0)
                {
                    _releasing.Remove(itemId);
                }
            }
        }
    }

    private async Task ExecuteTrackedReleaseAsync(
        string itemId,
        Task tracked,
        TaskCompletionSource completion,
        Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
            RemoveTrackedRelease(itemId, tracked);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex)
        {
            RemoveTrackedRelease(itemId, tracked);
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            RemoveTrackedRelease(itemId, tracked);
            completion.TrySetException(ex);
        }
    }

    private Task ReleaseDetachedAsync(string itemId, AgentGuiTabViewModel model) =>
        RunOnUiAsync(async () =>
        {
            try
            {
                await model.CloseAsync();
                model.Dispose();
            }
            finally
            {
                ReleaseCredentialLease(itemId);
            }
        });

    /// <summary>What a closed agent tab answers for while it has no view: it runs, ends and restarts like the open one.</summary>
    private sealed class DetachedAgent(AgentGuiTabViewModel model) : ITabContent
    {
        public Task<bool> HasRunningChildAsync() => model.HasRunningChildAsync();
        public Task<bool> HasLiveSessionAsync() => Task.FromResult(model.HasLiveSession);
        public Task CloseAsync() => model.CloseAsync();
        public Task RestartAsync() => model.RestartAsync();
        public void FocusContent() { }
    }

    private async Task ReleaseHeadlessSessionAsync(
        string itemId,
        Octopus.Terminal.Avalonia.TerminalSession session)
    {
        try
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            ReleaseCredentialLease(itemId);
        }
    }

    private async Task ReleaseCoreAsync(
        string itemId,
        Control control,
        Octopus.Terminal.Avalonia.TerminalSession? retiredSession)
    {
        var controlKind = control.GetType().Name;
        StartupTrace.Log("tab:close:begin", controlKind);
        try
        {
            if (control is ITabContent content)
            {
                await RunOnUiAsync(content.CloseAsync).ConfigureAwait(false);
            }
        }
        finally
        {
            // The session was already retired from the registry at capture time so any reopen starts a distinct
            // terminal immediately; dispose the captured instance directly without touching any replacement.
            if (retiredSession is not null)
            {
                await retiredSession.DisposeAsync().ConfigureAwait(false);
            }
            await RunOnUiAsync(() =>
            {
                var dataContext = control.DataContext;
                control.DataContext = null;
                (dataContext as IDisposable)?.Dispose();
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            ReleaseCredentialLease(itemId);
            StartupTrace.Log("tab:close:end", controlKind);
        }
    }

    private void ReleaseCredentialLease(string itemId) =>
        services.GetService<Collab.CollabCliMcpInjector>()?.ReleaseDefaultLease(itemId);

    private static Task RunOnUiAsync(Func<Task> action) =>
        Dispatcher.UIThread.CheckAccess() ? action() : Dispatcher.UIThread.InvokeAsync(action);
}
