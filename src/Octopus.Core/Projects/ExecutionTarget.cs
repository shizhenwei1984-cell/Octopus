namespace Octopus.Core.Projects;

/// <summary>
/// Where a terminal or agent runs: this computer, an SSH host, or another computer running Octopus. A project decides
/// it for its default directory; a branch workspace of a local project can live on another computer
/// (<see cref="ProjectWorkspace.Device"/>, design/27-跨设备分支工作区与设备智能体.md) and then decides it for its items.
/// </summary>
public readonly record struct ExecutionTarget(
    ProjectLocationKind Kind,
    string? HostId = null,
    string? RemoteProjectId = null,
    string? RemoteWorkspaceId = null,
    string? SshHost = null)
{
    public static ExecutionTarget Local { get; } = new(ProjectLocationKind.Local);

    public bool IsLocal => Kind == ProjectLocationKind.Local;

    public bool IsRemote => Kind == ProjectLocationKind.Remote;

    public bool IsSsh => Kind == ProjectLocationKind.Ssh;

    /// <summary>True when the target is a branch workspace on another computer that belongs to a local project.</summary>
    public bool IsDeviceWorkspace => IsRemote && RemoteWorkspaceId is { Length: > 0 };

    /// <summary>Agents need Octopus where they run: everywhere but an SSH host.</summary>
    public bool CanRunAgents => !IsSsh;
}

public static class ExecutionTargets
{
    /// <summary>
    /// The target of a workspace of <paramref name="project"/> (null: the project's default directory). A device
    /// workspace wins over the project's own place; otherwise the project's place is the target.
    /// </summary>
    public static ExecutionTarget For(Project project, ProjectWorkspace? workspace)
    {
        if (workspace?.Device is { HostId.Length: > 0 } device)
        {
            return new ExecutionTarget(ProjectLocationKind.Remote, device.HostId, device.RemoteProjectId, device.RemoteWorkspaceId);
        }
        return project.RemoteHost is { Length: > 0 } host
            ? new ExecutionTarget(ProjectLocationKind.Remote, host, project.RemoteId)
            : project.SshHost is { Length: > 0 } ssh
                ? new ExecutionTarget(ProjectLocationKind.Ssh, SshHost: ssh)
                : ExecutionTarget.Local;
    }

    /// <summary>The target of a workspace given by id; an unknown or null id is the project's default directory.</summary>
    public static ExecutionTarget For(Project project, string? workspaceId) =>
        For(project, FindWorkspace(project, workspaceId));

    /// <summary>The target an item runs on: the one of its workspace.</summary>
    public static ExecutionTarget For(Project project, ProjectItem item) => For(project, item.WorkspaceId);

    /// <summary>True for a workspace whose worktree is on another computer (its path is not one of this computer).</summary>
    public static bool IsOnOtherDevice(this ProjectWorkspace workspace) => workspace.Device is { HostId.Length: > 0 };

    /// <summary>The workspace of the project with that id, or null.</summary>
    public static ProjectWorkspace? FindWorkspace(Project project, string? workspaceId) =>
        string.IsNullOrEmpty(workspaceId)
            ? null
            : project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, workspaceId, StringComparison.Ordinal));

    /// <summary>The device workspace of the project bound to a workspace of that host, or null.</summary>
    public static ProjectWorkspace? FindDeviceWorkspace(Project project, string hostId, string remoteWorkspaceId) =>
        project.Workspaces.FirstOrDefault(w =>
            w.Device is { } d
            && string.Equals(d.HostId, hostId, StringComparison.Ordinal)
            && string.Equals(d.RemoteWorkspaceId, remoteWorkspaceId, StringComparison.Ordinal));
}
