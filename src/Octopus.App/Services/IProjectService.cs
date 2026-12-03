using Octopus.Core.Projects;

namespace Octopus.App.Services;

/// <summary>Authoritative snapshot of a project on a paired remote Octopus host.</summary>
public sealed record RemoteProjectSnapshot(
    string RemoteId,
    string Path,
    string Name,
    string? Color,
    string? Icon,
    string? RemoteImage,
    string? CachedImage,
    string? RemoteGroupId,
    IReadOnlyList<ProjectWorkspace>? Workspaces = null);

/// <summary>Authoritative snapshot of a project group on a paired remote Octopus host.</summary>
public sealed record RemoteProjectGroupSnapshot(
    string RemoteId,
    string Name,
    string? Color,
    bool MergeWorkspaces);

/// <summary>Result of reconciling a remote host's projects and groups into the local project store.</summary>
public sealed record RemoteHostSyncResult(
    int AddedProjects,
    int UpdatedProjects,
    int RemovedProjects,
    IReadOnlyDictionary<string, Project> ProjectsByRemoteId);

/// <summary>The in-memory projects of the app: every change goes through here and is saved after a short pause.</summary>
public interface IProjectService
{
    IReadOnlyList<Project> Projects { get; }
    Project? Current { get; }
    /// <summary>Canonical key of the device currently shown on the sidebar rail (<see cref="DeviceKeys"/>).</summary>
    string ActiveDeviceKey { get; }
    event EventHandler<ProjectChangedEventArgs>? Changed;

    /// <summary>Switches the sidebar rail to show only projects on <paramref name="deviceKey"/> and restores its last active project.</summary>
    void SetActiveDevice(string deviceKey);
    /// <summary>Returns the saved custom appearance for <paramref name="deviceKey"/>, or null when uncustomized.</summary>
    DeviceAppearance? GetDeviceAppearance(string deviceKey);
    /// <summary>Sets the custom color, icon (Lucide or pixel) or picture thumbnail for a device badge.</summary>
    void SetDeviceAppearance(string deviceKey, string? color, string? icon, string? image);

    Task LoadAsync();
    /// <summary>Writes pending changes now (at exit).</summary>
    Task FlushAsync();

    /// <summary>
    /// Adds a project for a directory, or for a folder on the SSH host <paramref name="sshHost"/>; returns the existing
    /// project when that folder is already one.
    /// </summary>
    /// <param name="activate">False adds it without making it the current project (somebody on another device added it).</param>
    Project AddProject(string path, string? name = null, string? sshHost = null, bool activate = true);
    /// <summary>
    /// Adds a project that lives on another computer running Octopus (design/12-远程操作.md): <paramref name="path"/> is
    /// its folder there, <paramref name="remoteId"/> its id there. Returns the existing project when it is already one.
    /// </summary>
    Project AddRemoteProject(string hostId, string remoteId, string path, string name);
    /// <summary>
    /// Reconciles the mirrored projects and (when <paramref name="groups"/> is non-null) project groups for
    /// <paramref name="hostId"/> against the authoritative host snapshot without touching local, SSH, or other hosts'
    /// projects or groups, and without stealing focus from another active device.
    /// </summary>
    RemoteHostSyncResult SyncRemoteHost(
        string hostId,
        IReadOnlyList<RemoteProjectSnapshot> projects,
        IReadOnlyList<RemoteProjectGroupSnapshot>? groups = null);
    /// <summary>Updates the cached local thumbnail file name for a mirrored remote project.</summary>
    void SetRemoteProjectImage(string projectId, string? image);
    void RemoveProject(string projectId);
    /// <summary>
    /// Removes all projects, remembered last-project pointers, and custom device appearance associated with a remote
    /// host (for example when a paired host is removed or a Cloud machine is reset/deleted). Returns how many projects
    /// were removed.
    /// </summary>
    int RemoveRemoteHostProjects(string hostId, string? fallbackDeviceKey = null);
    void RenameProject(string projectId, string name);
    /// <summary>
    /// Points an existing local project at a new directory on disk while preserving its id, name, group, appearance,
    /// items, workspaces, agent bindings, run configurations and sandbox configuration.
    /// </summary>
    ProjectRelocateResult RelocateProject(string projectId, string newPath);
    /// <summary>Updates the recorded path of a mirrored remote-host project after the host relocated it.</summary>
    void UpdateRemoteProjectPath(string projectId, string path) { }
    void SetProjectColor(string projectId, string? color);
    /// <summary>Sets what the project's square shows: a color, a Lucide icon (null: the initial) and a thumbnail file (null: none).</summary>
    void SetProjectAppearance(string projectId, string? color, string? icon, string? image);
    /// <summary>Binds an agent's default subscription account for one project; null or empty clears the override so the project follows global defaults.</summary>
    void SetProjectAgentAccount(string projectId, string agentId, string? accountId);
    /// <summary>Binds an agent's default backend (<c>account:*</c>, <c>provider:*</c>, or <c>tunnel:*</c>) for one project; null clears the override.</summary>
    void SetProjectAgentBackend(string projectId, string agentId, string? backendRef);
    /// <summary>Sets or clears a project's sandbox execution configuration.</summary>
    void SetProjectSandbox(string projectId, Octopus.Core.Sandboxes.ProjectSandboxConfig? sandbox);
    /// <summary>Hides a project into the rail's bottom-left overflow drawer or restores it to the main rail.</summary>
    void SetProjectHidden(string projectId, bool hidden);
    void SetCurrent(string projectId);

    /// <summary>Adds a port forward to a project on an SSH host (design/11-SSH隧道.md); saved after a pause.</summary>
    void AddTunnel(Project project, TunnelSpec tunnel);
    /// <summary>Replaces the tunnel that has the same id with this one (a new object, so that what runs can tell it was edited).</summary>
    void UpdateTunnel(Project project, TunnelSpec tunnel);
    void RemoveTunnel(Project project, string tunnelId);

    /// <summary>Adds a named Run/Test configuration to a project.</summary>
    ProjectRunConfiguration AddRunConfiguration(Project project, ProjectRunConfiguration configuration);
    /// <summary>Replaces an existing Run/Test configuration on a project by id.</summary>
    void UpdateRunConfiguration(Project project, ProjectRunConfiguration configuration);
    /// <summary>Removes a Run/Test configuration from a project by id.</summary>
    void RemoveRunConfiguration(Project project, string configId);

    /// <summary>Finds one of a project's git worktree workspaces by id; null when not found or <paramref name="workspaceId"/> is null/empty.</summary>
    ProjectWorkspace? FindWorkspace(Project project, string? workspaceId);
    /// <summary>Adds a git worktree workspace to a project; returns existing when the same path is already tracked.</summary>
    ProjectWorkspace AddWorkspace(Project project, ProjectWorkspace workspace);
    /// <summary>Updates branch name, task link or path of a tracked workspace.</summary>
    void UpdateWorkspace(Project project, ProjectWorkspace workspace);
    /// <summary>Removes a workspace record from the project (does not touch disk).</summary>
    void RemoveWorkspace(Project project, string workspaceId);
    /// <summary>Persists whether a workspace group is collapsed in the sidebar tree.</summary>
    /// <summary>Marks a workspace of another computer as gone there (or back).</summary>
    void SetWorkspaceDeviceMissing(Project project, string workspaceId, bool missing);
    /// <summary>The project of that host that holds this project's repository (design/27), or null.</summary>
    DeviceRepoBinding? FindDeviceRepo(Project project, string hostId);
    /// <summary>Records (or replaces) the repository of this project on a host.</summary>
    void SetDeviceRepo(Project project, DeviceRepoBinding binding);
    void RemoveDeviceRepo(Project project, string hostId);
    void SetWorkspaceCollapsed(Project project, string workspaceId, bool collapsed);
    /// <summary>Pins or unpins a workspace (pinned workspaces are always protected from automatic cleanup).</summary>
    void SetWorkspacePinned(Project project, string workspaceId, bool pinned);
    /// <summary>Records the latest user or agent activity timestamp for a workspace (throttled, persisted silently).</summary>
    void TouchWorkspaceActivity(Project project, string workspaceId, DateTimeOffset timestamp);

    /// <summary>The groups of the rail, in order.</summary>
    IReadOnlyList<ProjectGroup> Groups { get; }
    /// <summary>The one open group; null when all are closed.</summary>
    string? ExpandedGroupId { get; }
    /// <summary>Adds a group holding the given projects and opens it (closing the open one).</summary>
    ProjectGroup AddGroup(string name, IEnumerable<string>? projectIds = null);
    void RenameGroup(string groupId, string name);
    void SetGroupColor(string groupId, string? color);
    /// <summary>Enables or disables merging the group's local project directories when launching agents that support multiple directories.</summary>
    void SetGroupMergeWorkspaces(string groupId, bool merge);
    /// <summary>Removes the group only: its projects stay, in no group.</summary>
    void RemoveGroup(string groupId);
    /// <summary>Opens a group, closing the one that was open; null closes the open one.</summary>
    void SetExpandedGroup(string? groupId);
    /// <summary>Puts the project last in a group, or last among the projects in no group (null).</summary>
    void MoveProjectToGroup(string projectId, string? groupId);
    /// <summary>Moves the project right after or right before another one, into that one's group (or out of any).</summary>
    void MoveProject(string projectId, string anchorProjectId, bool after);
    /// <summary>Moves the group right after or right before another group.</summary>
    void MoveGroup(string groupId, string anchorGroupId, bool after);

    Project? FindProjectOf(string itemId);
    ProjectItem? FindItem(string itemId);
    /// <summary>
    /// The canonical key one working directory has for per-project spend accounting: the path of the local project it
    /// belongs to — the directory is the project root or inside it, or inside one of its branch workspaces — the
    /// normalized directory itself when no local project owns it, and null when there is no directory. Keys that are
    /// not paths at all (the <c>"?"</c> unattributed bucket) come back unchanged.
    /// </summary>
    string? ProjectKeyOf(string? path);
    /// <summary>True for an item that was loaded from the saved file in this run (not created in it).</summary>
    bool WasRestored(string itemId);

    /// <summary>
    /// Adds the item and activates it. With <paramref name="activate"/> false it is only added: its tab opens behind the
    /// one the person is looking at (an item that somebody on another device created must not take the screen).
    /// </summary>
    void AddItem(Project project, ProjectItem item, bool activate = true);
    /// <summary>Removes the item; the dock layout closes its tab.</summary>
    void RemoveItem(string itemId);
    /// <summary>
    /// Terminal and agent: closes only the item's tab (<see cref="ProjectItem.TabClosed"/>). The item stays in the
    /// project and keeps running; <see cref="ActivateItem"/> opens its tab again.
    /// </summary>
    void CloseItemTab(string itemId);
    /// <summary>Moves the item next to another item of the same project: right after it, or right before it.</summary>
    void MoveItem(string itemId, string anchorItemId, bool after);
    void RenameItem(string itemId, string? customTitle);
    /// <summary>Plugin tabs: the default title the plugin set (the user's own title still wins).</summary>
    void SetItemTitle(string itemId, string title);
    /// <summary>Plugin tabs: the state the plugin saved to come back to; saved after a pause, nothing is redrawn.</summary>
    void SetItemViewState(string itemId, string? state);
    /// <summary>Agents: records the live or resumed session id so restarts can continue the same session; saved after a pause, nothing is redrawn.</summary>
    void SetItemSessionId(string itemId, string? sessionId, bool isAcp = false);
    /// <summary>Makes the item the active one; an item whose tab was closed gets its tab back.</summary>
    void ActivateItem(string itemId);
    /// <summary>Stores the dock layout JSON of a project (saved after a pause).</summary>
    void SetDockLayout(Project project, string? layout);
}
