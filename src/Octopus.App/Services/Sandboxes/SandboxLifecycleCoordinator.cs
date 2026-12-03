using Octopus.App.Common;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox;
using Octopus.Terminal.Avalonia;

namespace Octopus.App.Services.Sandboxes;

/// <summary>
/// Coordinates sandbox persistence sync, startup orphan container reconciliation, project deletion cleanup,
/// and periodic idle sandbox stopping/reaping.
/// </summary>
public sealed class SandboxLifecycleCoordinator : IDisposable
{
    private readonly IProjectService _projects;
    private readonly ISandboxManager _sandboxes;
    private readonly TerminalSessionRegistry? _sessions;
    private readonly ITabContentRegistry? _tabs;
    private readonly TimeProvider _time;
    private readonly TimeSpan _sweepInterval;
    private CancellationTokenSource? _cts;
    private int _started;

    public SandboxLifecycleCoordinator(
        IProjectService projects,
        ISandboxManager sandboxes,
        TerminalSessionRegistry? sessions = null,
        ITabContentRegistry? tabs = null,
        TimeProvider? time = null,
        TimeSpan? sweepInterval = null)
    {
        _projects = projects;
        _sandboxes = sandboxes;
        _sessions = sessions;
        _tabs = tabs;
        _time = time ?? TimeProvider.System;
        _sweepInterval = sweepInterval ?? TimeSpan.FromMinutes(5);
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            return;
        }

        _sandboxes.BindingChanged += OnBindingChanged;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _time, ct).ConfigureAwait(false);
                var snapshot = await SnapshotProjectsAsync().ConfigureAwait(false);
                await _sandboxes.ReconcileOrphansAsync(snapshot, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
        }, ct);

        _ = Task.Run(() => RunIdleSweepLoopAsync(ct), ct);
    }

    public async Task OnProjectRemovedAsync(Project project, CancellationToken cancellationToken = default)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return;
        }
        if (project.Sandbox is null && !project.Workspaces.Any(w => w.Sandbox is not null))
        {
            return;
        }
        try
        {
            await _sandboxes.DestroyProjectSandboxesAsync(project, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Never block project removal when container daemon is stopped/unreachable.
        }
    }

    internal async Task SweepIdleOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var projectsSnapshot = await SnapshotProjectsAsync().ConfigureAwait(false);
        foreach (var project in projectsSnapshot)
        {
            if (!ProjectLocation.IsOnThisComputer(project) || project.Sandbox?.Enabled != true)
            {
                continue;
            }

            foreach (var workspace in project.Workspaces.Where(w => !w.IsOnOtherDevice()).ToList())
            {
                var binding = workspace.Sandbox;
                if (binding is null || binding.State != SandboxInstanceState.Running || string.IsNullOrWhiteSpace(binding.InstanceId))
                {
                    continue;
                }

                var profile = _sandboxes.ResolveProfile(project, workspace);
                if (profile is null || profile.Resources.IdleStopMinutes <= 0)
                {
                    continue;
                }

                if (await HasActiveSessionAsync(project, workspace.Id).ConfigureAwait(false))
                {
                    binding.LastActiveAt = now;
                    continue;
                }

                // A binding with no activity stamp is "just started" as far as the sweep can tell — begin the
                // idle clock now. Falling back to the worktree's creation/activity time could mark a freshly
                // started sandbox as long-idle and reap it on the next sweep.
                if (binding.LastActiveAt is not { } lastActive)
                {
                    binding.LastActiveAt = now;
                    continue;
                }
                if (now - lastActive < TimeSpan.FromMinutes(profile.Resources.IdleStopMinutes))
                {
                    continue;
                }

                try
                {
                    if (profile.LifecyclePolicy == SandboxLifecyclePolicy.Ephemeral)
                    {
                        await _sandboxes.DestroyWorkspaceSandboxAsync(project, workspace, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        await _sandboxes.StopAsync(project, workspace, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch
                {
                }
            }
        }
    }

    /// <summary>
    /// True while an item of the workspace has a live session of any shape: a running terminal, or a
    /// GUI/ACP conversation (open or closed-but-still-running) whose agent is connected or connecting.
    /// </summary>
    private async Task<bool> HasActiveSessionAsync(Project project, string workspaceId)
    {
        foreach (var item in project.Items)
        {
            if (!string.Equals(item.WorkspaceId, workspaceId, StringComparison.Ordinal)
                || item.Kind is not (ProjectItemKind.Agent or ProjectItemKind.Terminal))
            {
                continue;
            }
            if (_sessions?.Find(item.Id) is { IsRunning: true })
            {
                return true;
            }
            // A live session answers for itself; a dead or never-started one does not block reaping. A tab
            // content that throws while answering counts as dead: one bad plugin must not abort the sweep.
            try
            {
                if (_tabs?.Find(item.Id) is { } content && await content.HasLiveSessionAsync().ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch
            {
            }
        }
        return false;
    }

    private void OnBindingChanged(object? sender, SandboxBindingChangedEventArgs e)
    {
        UiContext.PostToUi(() =>
        {
            var project = _projects.Projects.FirstOrDefault(p => string.Equals(p.Id, e.ProjectId, StringComparison.Ordinal));
            if (project is null)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(e.WorkspaceId))
            {
                var ws = project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, e.WorkspaceId, StringComparison.Ordinal));
                if (ws is not null)
                {
                    _projects.UpdateWorkspace(project, ws);
                }
            }
            else if (project.Sandbox is not null)
            {
                _projects.SetProjectSandbox(project.Id, project.Sandbox);
            }
        });
    }

    private async Task RunIdleSweepLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_sweepInterval, _time);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                await SweepIdleOnceAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // A failed sweep is retried on the next tick rather than ending the loop for good.
            }
        }
    }

    private Task<List<Project>> SnapshotProjectsAsync()
    {
        var tcs = new TaskCompletionSource<List<Project>>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiContext.Run(() =>
        {
            try
            {
                tcs.TrySetResult([.. _projects.Projects]);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        _sandboxes.BindingChanged -= OnBindingChanged;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }
}
