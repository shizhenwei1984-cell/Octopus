using Avalonia.Threading;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Projects;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// Branch workspaces of local projects on other computers (design/27-跨设备分支工作区与设备智能体.md): asks their
/// computer for their state, removes them there, and keeps the records here in line.
/// </summary>
public sealed class DeviceWorkspaces(
    IProjectService projects,
    RemoteClientRuntime runtime,
    Octopus.Git.IGitService git,
    Octopus.Storage.ISettingsStore? settings = null) : IDeviceWorkspaceOperations
{
    public IReadOnlyList<WorkspaceDeviceChoice> ListDevices() =>
    [
        .. runtime.Hosts.Peers
            .Where(p => p.Kind == Octopus.Remote.Security.DeviceKind.Desktop)
            .Select(p => new WorkspaceDeviceChoice(p.Id, p.Name, runtime.StateOf(p.Id) == RemoteHostState.Connected))
            .OrderByDescending(d => d.IsOnline)
            .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase),
    ];

    public async Task<CreateWorkspaceResult> CreateAsync(
        Project project,
        string hostId,
        CreateWorkspaceRequest request,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var hostName = runtime.HostName(hostId);
        try
        {
            var repoRoot = await git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
            if (repoRoot is null) return Failed(T("这个项目不在 git 仓库里。", "This project is not inside a git repository."));
            var client = await ConnectAsync(hostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return Failed(T($"「{hostName}」上的 Octopus 版本过旧，请先升级。", $"Octopus on \"{hostName}\" is too old. Update it first."));

            var remote = await EnsureRepositoryAsync(project, hostId, client, repoRoot, progress, cancellationToken).ConfigureAwait(false);

            // The base: this computer's commit for the chosen ref, sent over when the device lacks it.
            var rawBranch = request.BranchName.Trim();
            var localBranch = !request.CreateBranch && request.IsRemoteBranch && rawBranch.IndexOf('/') is var slash and >= 0
                ? rawBranch[(slash + 1)..]
                : rawBranch;
            var baseRef = request.CreateBranch ? request.BaseRef ?? "HEAD" : rawBranch;
            var baseCommit = await ResolveLocalAsync(repoRoot, baseRef, request.CreateBranch ? false : request.IsRemoteBranch, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException(T($"本机找不到 {baseRef}。", $"{baseRef} was not found here."));
            await SendMissingCommitsAsync(client, hostName, remote.Id, repoRoot, baseCommit, progress, cancellationToken).ConfigureAwait(false);

            progress?.Report(T($"正在「{hostName}」上创建 worktree…", $"Creating the worktree on \"{hostName}\"…"));
            // An existing branch of this computer is made anew on the device from its commit: the device may not have it.
            var created = await client.CreateWorkspaceAsync(new CreateWorkspaceMessage
            {
                ProjectId = remote.Id,
                CreateBranch = true,
                BranchName = localBranch,
                BaseRef = baseRef,
                BaseCommit = baseCommit,
                IsRemoteBranch = false,
                TaskKind = request.Task?.Kind switch
                {
                    WorkspaceTaskKind.GitHubIssue => "issue",
                    WorkspaceTaskKind.GitHubPr => "pr",
                    WorkspaceTaskKind.Url => "url",
                    WorkspaceTaskKind.Note => "note",
                    _ => null,
                },
                TaskKey = request.Task?.Key,
                TaskTitle = request.Task?.Title,
                TaskUrl = request.Task?.Url,
                OriginDevice = Environment.MachineName,
                IsDelegated = request.IsDelegated,
            }, cancellationToken).ConfigureAwait(false);

            var now = DateTimeOffset.UtcNow;
            var workspace = new ProjectWorkspace
            {
                Name = created.Name.Length > 0 ? created.Name : localBranch,
                Branch = created.Branch.Length > 0 ? created.Branch : localBranch,
                BaseRef = baseRef,
                Path = created.Path,
                Task = request.Task,
                InitialHead = baseCommit,
                CreatedAt = now,
                LastActivityAt = now,
                Device = new WorkspaceDeviceBinding
                {
                    HostId = hostId,
                    HostName = hostName,
                    RemoteProjectId = remote.Id,
                    RemoteWorkspaceId = created.Id,
                },
            };
            var saved = await OnUi(() => projects.AddWorkspace(project, workspace)).ConfigureAwait(false);
            return new CreateWorkspaceResult(true, saved);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or InvalidOperationException
                                      or InvalidDataException or UnauthorizedAccessException or Octopus.Remote.Security.HandshakeException)
        {
            return Failed(e.Message);
        }

        static CreateWorkspaceResult Failed(string error) => new(false, Error: error);
    }

    public async Task<DeviceFetchResult> FetchBackAsync(
        Project project, ProjectWorkspace workspace, bool commitDirty, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        if (workspace.Device is not { } device) return new DeviceFetchResult(false, Error: "Not a workspace of another computer.");
        var hostName = device.HostName is { Length: > 0 } named ? named : runtime.HostName(device.HostId);
        try
        {
            var repoRoot = await git.FindRepositoryRootAsync(project.Path, cancellationToken).ConfigureAwait(false);
            if (repoRoot is null) return new DeviceFetchResult(false, Error: T("这个项目不在 git 仓库里。", "This project is not inside a git repository."));
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceFetchResult(false, Error: UpdateHostText(device));

            var known = (await git.GetRefTipsAsync(repoRoot, cancellationToken).ConfigureAwait(false))
                .Select(t => t.Sha).Distinct(StringComparer.OrdinalIgnoreCase).Take(2000).ToList();
            progress?.Report(T($"正在让「{hostName}」打包…", $"Asking \"{hostName}\" to pack the work…"));
            var export = await client.ExportWorkspaceAsync(new WorkspaceExportRequestMessage
            {
                ProjectId = device.RemoteProjectId,
                WorkspaceId = device.RemoteWorkspaceId,
                CommitDirty = commitDirty,
                CommitMessage = $"WIP: {workspace.DisplayName} on {hostName}",
                Known = known,
            }, cancellationToken).ConfigureAwait(false);

            var localBranch = $"octopus/device/{Slug(hostName)}/{export.Branch}";
            var localRef = "refs/heads/" + localBranch;
            if (export.UploadId is { Length: > 0 } upload)
            {
                var bundle = Path.Combine(Path.GetTempPath(), "octopus-bundle-" + Guid.NewGuid().ToString("N") + ".bundle");
                try
                {
                    await using (var file = new FileStream(bundle, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await client.DownloadBundleAsync(upload, file, Percent(progress, hostName), cancellationToken).ConfigureAwait(false);
                    }
                    var fetched = await git.FetchBundleRefAsync(repoRoot, bundle, "HEAD", localRef, cancellationToken).ConfigureAwait(false);
                    if (!fetched.Succeeded) return new DeviceFetchResult(false, Error: fetched.Error);
                }
                finally
                {
                    TryDelete(bundle);
                }
            }
            else
            {
                // Every commit is here already: the branch only has to point at the device's head.
                var pointed = await git.UpdateRefAsync(repoRoot, localRef, export.HeadSha, cancellationToken).ConfigureAwait(false);
                if (!pointed.Succeeded) return new DeviceFetchResult(false, Error: pointed.Error);
            }
            return new DeviceFetchResult(true, localBranch, export.HeadSha, export.DiffStat, export.Committed, export.ChangedFiles);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or InvalidDataException
                                      or UnauthorizedAccessException or Octopus.Remote.Security.HandshakeException)
        {
            return new DeviceFetchResult(false, Error: e.Message);
        }
    }

    /// <summary>A device name as a ref segment: lower-case letters (any script), digits and dashes.</summary>
    internal static string Slug(string name)
    {
        var chars = name.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "device" : slug;
    }

    public async Task<CreateWorkspaceResult> CreateDelegatedAsync(
        Project project, string hostId, string branch, string baseDirectory, CancellationToken cancellationToken = default)
    {
        var head = await git.GetHeadHashAsync(baseDirectory, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(head)) return new CreateWorkspaceResult(false, Error: $"No commit is checked out in {baseDirectory}.");
        return await CreateAsync(project, hostId, new CreateWorkspaceRequest(
            CreateBranch: true,
            BranchName: branch,
            BaseRef: head,
            IsRemoteBranch: false,
            Task: null,
            InjectTaskPrompt: false,
            AfterCreate: WorkspaceAfterCreate.None,
            DeviceHostId: hostId,
            IsDelegated: true), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The project on the device holding the same repository (design/27 §6.2): the remembered binding, else one whose
    /// origin matches, else a clone from the origin with the device's credentials, else a clone seeded from a bundle.
    /// </summary>
    private async Task<ProjectMessage> EnsureRepositoryAsync(
        Project project, string hostId, RemoteHostClient client, string repoRoot, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var hostName = runtime.HostName(hostId);
        var hostProjects = await client.ListProjectsAsync(cancellationToken).ConfigureAwait(false);
        var bound = await OnUi(() => projects.FindDeviceRepo(project, hostId)).ConfigureAwait(false);
        if (bound is not null && hostProjects.FirstOrDefault(p => p.Id == bound.RemoteProjectId) is { } known) return known;

        var originUrl = Octopus.Git.RepoIdentity.ReadOriginUrl(repoRoot);
        var key = Octopus.Git.RepoIdentity.Normalize(originUrl);
        if (key is not null)
        {
            // A project at the repository's root wins over one in a subfolder of it.
            var match = hostProjects.Where(p => string.Equals(p.RepoKey, key, StringComparison.Ordinal))
                .OrderBy(p => p.Path.Length)
                .FirstOrDefault();
            if (match is not null) return await BindAsync(match, "origin").ConfigureAwait(false);

            progress?.Report(T($"正在「{hostName}」上克隆 {key}…", $"Cloning {key} on \"{hostName}\"…"));
            try
            {
                var cloned = await client.CloneRepositoryAsync(new RepoCloneMessage { Url = originUrl!, Name = project.Name }, cancellationToken).ConfigureAwait(false);
                return await BindAsync(cloned, "cloned").ConfigureAwait(false);
            }
            catch (RemoteException e) when (e.Code == RemoteMethods.GitFailed)
            {
                // The device cannot reach the origin or has no credentials for it: seed it from here instead.
            }
        }

        progress?.Report(T($"正在把仓库发送到「{hostName}」…", $"Sending the repository to \"{hostName}\"…"));
        var bundle = await WriteBundleAsync(repoRoot, ["--branches", "--tags"], [], cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException(T("仓库里没有可发送的提交。", "The repository has no commits to send."));
        try
        {
            var upload = await client.UploadBundleAsync(bundle, Percent(progress, hostName), cancellationToken).ConfigureAwait(false);
            var seeded = await client.ImportBundleAsync(new RepoImportBundleMessage { UploadId = upload, CloneAs = project.Name, OriginUrl = originUrl }, cancellationToken).ConfigureAwait(false);
            return await BindAsync(seeded.Project ?? throw new RemoteException(RemoteProtocol.InternalError, "The device did not say which project it made."), "seeded").ConfigureAwait(false);
        }
        finally
        {
            TryDelete(bundle);
        }

        async Task<ProjectMessage> BindAsync(ProjectMessage remote, string matchedBy)
        {
            await OnUi(() => projects.SetDeviceRepo(project, new DeviceRepoBinding
            {
                HostId = hostId,
                RemoteProjectId = remote.Id,
                RemotePath = remote.Path,
                MatchedBy = matchedBy,
            })).ConfigureAwait(false);
            return remote;
        }
    }

    /// <summary>Sends the commits of <paramref name="commit"/> that the device's repository lacks, as a bundle (design/27 D3).</summary>
    private async Task SendMissingCommitsAsync(
        RemoteHostClient client, string hostName, string remoteProjectId, string repoRoot, string commit, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        var deviceTips = await client.GetRepositoryRefsAsync(remoteProjectId, cancellationToken).ConfigureAwait(false);
        if (deviceTips.Any(t => string.Equals(t.Sha, commit, StringComparison.OrdinalIgnoreCase))) return;
        // Only tips this repository knows can bound the bundle; the rest are the device's own work.
        var known = new List<string>();
        foreach (var sha in deviceTips.Select(t => t.Sha).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await git.HasCommitAsync(repoRoot, sha, cancellationToken).ConfigureAwait(false)) known.Add(sha);
        }
        // A bundle needs a ref to carry the commit: a temporary one pointing at it.
        var carrier = Octopus.Git.GitService.OutgoingRefPrefix + Guid.NewGuid().ToString("N");
        var bundle = await WriteBundleAsync(repoRoot, [], known, cancellationToken, carrier, commit).ConfigureAwait(false);
        if (bundle is null) return;
        try
        {
            progress?.Report(T($"正在发送「{hostName}」上缺少的提交…", $"Sending the commits \"{hostName}\" lacks…"));
            var upload = await client.UploadBundleAsync(bundle, Percent(progress, hostName), cancellationToken).ConfigureAwait(false);
            await client.ImportBundleAsync(new RepoImportBundleMessage { ProjectId = remoteProjectId, UploadId = upload }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(bundle);
        }
    }

    /// <summary>A bundle in the temporary folder, or null when there is nothing to send.</summary>
    private async Task<string?> WriteBundleAsync(
        string repoRoot, IReadOnlyList<string> refs, IReadOnlyList<string> exclude, CancellationToken cancellationToken,
        string? carrierRef = null, string? carrierCommit = null)
    {
        var path = Path.Combine(Path.GetTempPath(), "octopus-bundle-" + Guid.NewGuid().ToString("N") + ".bundle");
        var bundleRefs = refs;
        if (carrierRef is not null)
        {
            // git bundle takes refs, not "commit:ref": make the carrier ref, bundle it, drop it.
            var made = await git.UpdateRefAsync(repoRoot, carrierRef, carrierCommit!, cancellationToken).ConfigureAwait(false);
            if (!made.Succeeded) throw new InvalidOperationException(made.Error ?? "git update-ref failed.");
            bundleRefs = [carrierRef];
        }
        try
        {
            var result = await git.CreateBundleAsync(repoRoot, path, bundleRefs, exclude, cancellationToken).ConfigureAwait(false);
            if (!result.Succeeded) throw new InvalidOperationException(result.Error ?? "git bundle create failed.");
            if (result.Written) return path;
            TryDelete(path);
            return null;
        }
        finally
        {
            if (carrierRef is not null) await git.DeleteRefAsync(repoRoot, carrierRef, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>This computer's commit for a branch, remote branch, tag, commit or HEAD.</summary>
    private async Task<string?> ResolveLocalAsync(string repoRoot, string reference, bool isRemoteBranch, CancellationToken cancellationToken)
    {
        if (reference == "HEAD") return await git.GetHeadHashAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        var tips = await git.GetRefTipsAsync(repoRoot, cancellationToken).ConfigureAwait(false);
        string[] candidates = isRemoteBranch
            ? ["refs/remotes/" + reference]
            : ["refs/heads/" + reference, "refs/remotes/" + reference, "refs/tags/" + reference];
        foreach (var name in candidates)
        {
            if (tips.FirstOrDefault(t => t.Name == name) is { } tip) return tip.Sha;
        }
        return await git.HasCommitAsync(repoRoot, reference, cancellationToken).ConfigureAwait(false) ? reference : null;
    }

    private static IProgress<double>? Percent(IProgress<string>? progress, string hostName) =>
        progress is null ? null : new Progress<double>(share =>
            progress.Report(T($"正在发送到「{hostName}」… {share:P0}", $"Sending to \"{hostName}\"… {share:P0}")));

    private static string T(string zh, string en) => Plugins.PluginText.Get(zh, en);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// Everything this computer kept about a host it no longer pairs with: its workspaces in local projects (with their
    /// sessions), the repository bindings, and whether its agents may be mentioned. The worktrees on it are left alone.
    /// </summary>
    public Task ForgetHostAsync(string hostId) => OnUi(() =>
    {
        foreach (var project in projects.Projects.Where(p => p.RemoteHost is null).ToList())
        {
            foreach (var ws in project.Workspaces.Where(w => w.Device?.HostId == hostId).ToList())
            {
                foreach (var item in project.Items.Where(i => i.WorkspaceId == ws.Id).ToList())
                {
                    projects.RemoveItem(item.Id);
                }
                projects.RemoveWorkspace(project, ws.Id);
            }
            if (projects.FindDeviceRepo(project, hostId) is not null) projects.RemoveDeviceRepo(project, hostId);
        }
        if (settings?.Current.Agents.Collab.Devices?.ContainsKey(hostId) == true)
        {
            settings.Update(s => s.Agents.Collab.Devices.Remove(hostId));
        }
    });

    public async Task<DeviceWorkspaceStatus> GetStatusAsync(Project project, ProjectWorkspace workspace, CancellationToken cancellationToken = default)
    {
        if (workspace.Device is not { } device) return new DeviceWorkspaceStatus(false, false, 0, 0, -1, "Not a workspace of another computer.");
        try
        {
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceWorkspaceStatus(false, true, 0, 0, -1, UpdateHostText(device));
            var status = await client.GetWorkspaceStatusAsync(device.RemoteProjectId, device.RemoteWorkspaceId, cancellationToken).ConfigureAwait(false);
            return ToStatus(status);
        }
        catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
        {
            return new DeviceWorkspaceStatus(true, false, 0, 0, -1);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or Octopus.Remote.Security.HandshakeException)
        {
            return new DeviceWorkspaceStatus(false, true, 0, 0, -1, e.Message);
        }
    }

    public async Task<DeviceWorkspaceRemoval> RemoveAsync(Project project, ProjectWorkspace workspace, bool force, bool deleteBranch, CancellationToken cancellationToken = default)
    {
        if (workspace.Device is not { } device) return new DeviceWorkspaceRemoval(false, Error: "Not a workspace of another computer.");
        RemoveWorkspaceResultMessage result;
        try
        {
            var client = await ConnectAsync(device.HostId, cancellationToken).ConfigureAwait(false);
            if (!client.SupportsWorkspacesV2) return new DeviceWorkspaceRemoval(false, Error: UpdateHostText(device));
            result = await client.RemoveWorkspaceAsync(new RemoveWorkspaceMessage
            {
                ProjectId = device.RemoteProjectId,
                WorkspaceId = device.RemoteWorkspaceId,
                Force = force,
                DeleteBranch = deleteBranch,
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (RemoteException e) when (e.Code == RemoteMethods.NotFound)
        {
            // Already gone there: only the record here is left.
            await ForgetAsync(project, workspace).ConfigureAwait(false);
            return new DeviceWorkspaceRemoval(true);
        }
        catch (Exception e) when (e is IOException or RemoteException or ObjectDisposedException or Octopus.Remote.Security.HandshakeException)
        {
            return new DeviceWorkspaceRemoval(false, Error: e.Message);
        }
        var status = result.Status is { } s ? ToStatus(s) : null;
        if (!result.Removed) return new DeviceWorkspaceRemoval(false, Kept: true, Status: status);
        await ForgetAsync(project, workspace).ConfigureAwait(false);
        return new DeviceWorkspaceRemoval(true, BranchDeleted: result.BranchDeleted, Status: status);
    }

    public Task ForgetAsync(Project project, ProjectWorkspace workspace) => OnUi(() =>
    {
        // The host closed its sessions with the worktree; their mirrors here go, without asking the host again.
        foreach (var item in project.Items.Where(i => i.WorkspaceId == workspace.Id).ToList())
        {
            projects.RemoveItem(item.Id);
        }
        projects.RemoveWorkspace(project, workspace.Id);
    });

    private async Task<RemoteHostClient> ConnectAsync(string hostId, CancellationToken cancellationToken)
    {
        if (runtime.ClientOf(hostId) is { } live) return live;
        return runtime.Hosts.Find(hostId) is not null
            ? await runtime.ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false)
            : await runtime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false);
    }

    private static DeviceWorkspaceStatus ToStatus(WorkspaceStatusMessage status) =>
        new(true, status.Exists, status.ChangedFiles, status.RunningItems, status.Ahead);

    private string UpdateHostText(WorkspaceDeviceBinding device) => Plugins.PluginText.Get(
        $"「{runtime.HostName(device.HostId)}」上的 Octopus 版本过旧，请先升级。",
        $"Octopus on \"{runtime.HostName(device.HostId)}\" is too old. Update it first.");

    private static Task OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static Task<T> OnUi<T>(Func<T> func) =>
        Dispatcher.UIThread.CheckAccess() ? Task.FromResult(func()) : Dispatcher.UIThread.InvokeAsync(func).GetTask();
}
