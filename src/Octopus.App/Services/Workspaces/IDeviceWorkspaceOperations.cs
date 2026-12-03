using Octopus.Core.Projects;

namespace Octopus.App.Services.Workspaces;

/// <summary>What another computer says about one of its branch workspaces; <see cref="Reachable"/> false: it could not be asked.</summary>
public sealed record DeviceWorkspaceStatus(bool Reachable, bool Exists, int ChangedFiles, int RunningItems, int Ahead, string? Error = null);

/// <summary>The result of removing a workspace on another computer.</summary>
/// <param name="Removed">The host removed it (and the record here went with it).</param>
/// <param name="Kept">The host kept it: it holds work or runs sessions and the call was not forced.</param>
public sealed record DeviceWorkspaceRemoval(bool Removed, bool Kept = false, bool BranchDeleted = false, string? Error = null, DeviceWorkspaceStatus? Status = null);

/// <summary>
/// What fetching a device workspace back brought: its commits as the local branch <see cref="LocalBranch"/>
/// (<c>octopus/device/&lt;device&gt;/&lt;branch&gt;</c>), never merged by the fetch itself.
/// </summary>
public sealed record DeviceFetchResult(
    bool Succeeded,
    string? LocalBranch = null,
    string? HeadSha = null,
    string? DiffStat = null,
    bool Committed = false,
    int LeftUncommitted = 0,
    string? Error = null);

/// <summary>A computer a branch workspace can be made on (a paired desktop running Octopus).</summary>
public sealed record WorkspaceDeviceChoice(string HostId, string Name, bool IsOnline);

/// <summary>
/// Operations on branch workspaces of local projects that live on another computer (design/27-跨设备分支工作区与设备智能体.md).
/// The app's remote layer implements it; the workspace manager calls it for <see cref="ProjectWorkspace.Device"/> workspaces.
/// </summary>
public interface IDeviceWorkspaceOperations
{
    Task<DeviceWorkspaceStatus> GetStatusAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the worktree on its computer (that computer checks it first; <paramref name="force"/> overrides) and, once
    /// it is gone there or was already gone, the record and sessions here.
    /// </summary>
    Task<DeviceWorkspaceRemoval> RemoveAsync(Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, CancellationToken cancellationToken = default);

    /// <summary>The paired computers that can hold branch workspaces, online ones first.</summary>
    IReadOnlyList<WorkspaceDeviceChoice> ListDevices();

    /// <summary>Forgets the workspace here only (its computer cannot be reached or no longer has it).</summary>
    Task ForgetAsync(Project project, ProjectWorkspace workspace);

    /// <summary>
    /// Makes a branch workspace of <paramref name="project"/> on the computer <paramref name="hostId"/>: finds (or clones,
    /// or seeds) the repository there, sends the commits it lacks, creates the worktree in that computer's default
    /// workspace folder, and records it here. <paramref name="progress"/> hears what it is doing.
    /// </summary>
    Task<CreateWorkspaceResult> CreateAsync(Project project, string hostId, CreateWorkspaceRequest request, IProgress<string>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings the workspace's commits here as a local branch (design/27 P3): the device commits its uncommitted work
    /// first when <paramref name="commitDirty"/>, bundles what this computer lacks, and the bundle lands as
    /// <c>octopus/device/&lt;device&gt;/&lt;branch&gt;</c>. Nothing is merged.
    /// </summary>
    Task<DeviceFetchResult> FetchBackAsync(Project project, ProjectWorkspace workspace, bool commitDirty, IProgress<string>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// A workspace for a delegated task: new branch <paramref name="branch"/> from the HEAD of <paramref name="baseDirectory"/>
    /// here (the caller's worktree), marked delegated so that computer's cleanup keeps unmerged work.
    /// </summary>
    Task<CreateWorkspaceResult> CreateDelegatedAsync(Project project, string hostId, string branch, string baseDirectory, CancellationToken cancellationToken = default);
}
