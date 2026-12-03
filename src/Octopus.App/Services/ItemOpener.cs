using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;
using Octopus.Platform;
using Octopus.Ssh;
using Octopus.Storage;

namespace Octopus.App.Services;

public sealed class ItemOpener(
    IProjectService projects,
    IAgentCatalog catalog,
    IAgentScanner scanner,
    ISettingsStore settings,
    IPickerService pickers,
    IDialogService dialogs,
    IShellResolver shells,
    PathComparer paths,
    RemoteFiles remote,
    Octopus.App.Remote.RemoteProjects? remoteProjects = null,
    Octopus.App.Remote.RemoteClientRuntime? remoteHosts = null,
    Octopus.App.Remote.RemoteProjectAccess? access = null,
    IAgentAccountService? accounts = null,
    IAgentBackendResolver? backends = null,
    ISecretStore? secrets = null,
    IGitService? git = null) : IItemOpener
{
    public ProjectItem? OpenTerminal(string? workspaceId = null, string? workingDirectory = null)
    {
        var project = projects.Current;
        if (project is null)
        {
            return null;
        }
        if (ProjectLocation.IsOnRemoteHost(project))
        {
            // Made on the host; it shows up here (and comes to the front) once the host has it.
            _ = CreateOnHostAsync(project, null, null);
            return null;
        }
        if (DeviceTargetOf(project, workspaceId, workingDirectory) is { } device)
        {
            // A branch workspace on another computer: the terminal runs there (design/27).
            _ = CreateOnHostAsync(project, device, null, null);
            return null;
        }
        var (resolvedWorkspaceId, resolvedCwd) = ResolveTarget(project, workspaceId, workingDirectory);
        var chosen = settings.Current.Terminal.Shell;
        var info = string.IsNullOrEmpty(chosen) ? null : shells.Describe(chosen);
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Terminal,
            // On a host the tab says where it is: the shell of this computer is not the one it runs.
            Title = project.SshHost ?? (info ?? shells.GetDefaultShell()).Name,
            WorkspaceId = resolvedWorkspaceId,
            WorkingDirectory = resolvedCwd,
        };
        projects.AddItem(project, item);
        return item;
    }

    public ProjectItem? OpenRunConfiguration(
        ProjectRunConfiguration configuration,
        string? workspaceId = null,
        IReadOnlyDictionary<string, string>? resolvedEnvironment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var project = projects.Current;
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(configuration.Command))
        {
            throw new ArgumentException("Run configuration command cannot be empty.", nameof(configuration));
        }
        if (!RunConfigurationPaths.TryResolveForProject(
            project,
            workspaceId,
            configuration.WorkingDirectory,
            out var workspace,
            out var resolvedCwd,
            out var error))
        {
            throw new InvalidOperationException(error ?? "Invalid run configuration working directory.");
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (configuration.Env is not null)
        {
            foreach (var (key, value) in configuration.Env)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    env[key.Trim()] = value ?? "";
                }
            }
        }
        if (resolvedEnvironment is not null)
        {
            foreach (var (key, value) in resolvedEnvironment)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    env[key.Trim()] = value ?? "";
                }
            }
        }
        else if (configuration.SecretEnvKeys is { Count: > 0 } secretKeys && secrets is { IsAvailable: true })
        {
            var keys = secretKeys.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToArray();
            if (keys.Length > 0)
            {
                var pairs = Task.Run(async () =>
                {
                    var tasks = keys.Select(async key => (
                        Key: key,
                        Value: await secrets.GetAsync(
                            RunConfigSecrets.SecretServiceName,
                            RunConfigSecrets.SecretName(project.Id, configuration.Id, key)).ConfigureAwait(false)));
                    return await Task.WhenAll(tasks).ConfigureAwait(false);
                }).GetAwaiter().GetResult();
                foreach (var (key, secretValue) in pairs)
                {
                    if (secretValue is not null)
                    {
                        env[key] = secretValue;
                    }
                }
            }
        }

        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Terminal,
            Title = string.IsNullOrWhiteSpace(configuration.Name) ? configuration.Command.Trim() : configuration.Name.Trim(),
            WorkspaceId = workspace?.Id,
            WorkingDirectory = resolvedCwd,
            RunConfigurationId = configuration.Id,
            RunCommand = configuration.Command.Trim(),
            RunEnvironment = env,
        };
        projects.AddItem(project, item);
        return item;
    }

    public ProjectItem? OpenAgent(string agentId, AgentLaunchOptions? launch = null, string? workspaceId = null, string? workingDirectory = null, string? parentItemId = null)
    {
        var project = projects.Current;
        if (project is not null && ProjectLocation.IsOnRemoteHost(project))
        {
            // The host's own agent of that id, with the host's settings; only what was chosen here goes along.
            _ = CreateOnHostAsync(project, agentId, launch);
            return null;
        }
        if (project is not null && DeviceTargetOf(project, workspaceId, workingDirectory) is { } device)
        {
            // That computer's own agent of that id, with its settings; only what was chosen here goes along.
            _ = CreateOnHostAsync(project, device, agentId, launch);
            return null;
        }
        var definition = catalog.Find(agentId);
        // Agents need this computer's files, programs and hooks, so they do not start in a project on an SSH host.
        if (project is null || definition is null || !ProjectLocation.CanRunAgents(project))
        {
            return null;
        }
        var (resolvedWorkspaceId, resolvedCwd) = ResolveTarget(project, workspaceId, workingDirectory);
        // For globalKeyring agents (Antigravity CLI), ensure the active keychain snapshot matches the resolved account
        // when launching with an OAuth subscription account (skip when using a managed API-key provider).
        if (accounts is not null && definition.Accounts is { Mode: AccountModes.GlobalKeyring })
        {
            var profile = settings.Current.Agents.ProfileOf(definition.Id);
            var effectiveRef = !string.IsNullOrWhiteSpace(launch?.BackendRef)
                ? launch!.BackendRef
                : backends?.ResolvePreferredBackendRef(definition, profile, project);
            if (!AgentBackendRefs.TryParseProvider(effectiveRef, out _))
            {
                var resolved = accounts.Resolve(definition, profile, project, launch);
                if (resolved.Account is { } targetAccount && accounts.GetActiveGlobalAccountId(definition.Id) != targetAccount.Id)
                {
                    try
                    {
                        Task.Run(() => accounts.SwitchGlobalKeyringAsync(definition, targetAccount.Id)).GetAwaiter().GetResult();
                    }
                    catch
                    {
                        // If the snapshot is missing or keychain refuses, still open the terminal so the CLI can report or re-login.
                    }
                }
            }
        }
        var surface = AgentSurfaceResolver.Resolve(
            definition,
            settings.Current.Agents,
            launch?.Surface,
            acpAvailable: ProjectLocation.IsOnThisComputer(project));
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = agentId,
            Title = definition.Name,
            Launch = launch,
            Surface = surface,
            WorkspaceId = resolvedWorkspaceId,
            WorkingDirectory = resolvedCwd,
            ParentItemId = parentItemId,
        };
        projects.AddItem(project, item);
        return item;
    }

    public ProjectItem? OpenFile(string path)
    {
        var project = projects.Current;
        if (project is null)
        {
            return null;
        }
        var existing = project.Items.FirstOrDefault(i => i.Kind == ProjectItemKind.File && paths.Equals(i.FilePath, path));
        if (existing is not null)
        {
            projects.ActivateItem(existing.Id);
            return existing;
        }
        // Keep the owning git worktree on the file item so opening and closing a worktree file does not flip the
        // right-side Explorer between the worktree and main project root.
        var workspaceId = FindContainingWorkspaceId(project, path);
        var item = new ProjectItem { Kind = ProjectItemKind.File, FilePath = path, Title = Path.GetFileName(path), WorkspaceId = workspaceId };
        projects.AddItem(project, item);
        return item;
    }

    private string? FindContainingWorkspaceId(Project project, string path)
    {
        if (!ProjectLocation.IsOnThisComputer(project) || project.Workspaces.Count == 0 || string.IsNullOrWhiteSpace(path))
        {
            return null;
        }
        string fullFile;
        try { fullFile = Path.GetFullPath(path); }
        catch { return null; }

        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        ProjectWorkspace? best = null;
        var bestLength = -1;
        foreach (var ws in project.Workspaces)
        {
            if (string.IsNullOrWhiteSpace(ws.Path)) continue;
            string wsRoot;
            try { wsRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ws.Path)); }
            catch { continue; }

            if (fullFile.Length > wsRoot.Length
                && fullFile.StartsWith(wsRoot, comparison)
                && (fullFile[wsRoot.Length] == Path.DirectorySeparatorChar || fullFile[wsRoot.Length] == Path.AltDirectorySeparatorChar)
                && wsRoot.Length > bestLength)
            {
                best = ws;
                bestLength = wsRoot.Length;
            }
        }
        return best?.Id;
    }

    public ProjectItem? OpenView(string viewId, string title, string? state = null)
    {
        var project = projects.Current;
        if (project is null)
        {
            return null;
        }
        var item = new ProjectItem { Kind = ProjectItemKind.Plugin, ViewId = viewId, Title = title, ViewState = state };
        projects.AddItem(project, item);
        return item;
    }

    /// <summary>
    /// A file of the project's SSH host: it is copied to this computer (read-only) and opened as a tab that shows the path
    /// on the host. An open tab of the same file is activated. Null when the project is not on a host or the copy failed.
    /// </summary>
    public async Task<ProjectItem?> OpenRemoteFileAsync(string remotePath)
    {
        var project = projects.Current;
        // An SSH host's tree, or that of a computer running Octopus: either way the file is copied here and written back.
        var tree = access?.TreeOf(project, remotePath) ?? (project?.SshHost is { } alias ? remote.TreeFor(alias) : null);
        if (project is null || tree is null || Octopus.App.Remote.RemoteProjectAccess.MachineOf(project, remotePath) is not { } host)
        {
            return null;
        }
        // An open tab of the file is shown as it is: a new copy would replace the edits that are not saved yet.
        var existing = project.Items.FirstOrDefault(i => i.Kind == ProjectItemKind.File && i.RemotePath == remotePath);
        if (existing is not null)
        {
            projects.ActivateItem(existing.Id);
            return existing;
        }
        try
        {
            var copy = await remote.CopyAsync(tree, host, remotePath);
            var name = remotePath.Split('/').LastOrDefault(s => s.Length > 0) ?? remotePath;
            var item = new ProjectItem { Kind = ProjectItemKind.File, FilePath = copy, RemotePath = remotePath, Title = name };
            projects.AddItem(project, item);
            return item;
        }
        catch (Exception e) when (e is SshCommandException or IOException)
        {
            var reason = e is SshFileTooLargeException or Octopus.FileSystem.RemoteFileTooLargeException
                ? AppLangResources.Format(AppLangResourceKind.RemoteFileTooLarge, RemoteFiles.MaxCopyBytes / (1024 * 1024))
                : e.Message;
            await dialogs.ConfirmAsync(
                AppLangResources.Get(AppLangResourceKind.RemoteOpenFailed),
                reason,
                AppLangResources.Get(AppLangResourceKind.RemoteOpenFailedClose));
            return null;
        }
    }

    public async Task<ProjectItem?> PickAndOpenFileAsync(string? workspaceId = null)
    {
        var project = projects.Current;
        // A file on an SSH host is not a file of this computer: the picker would look in the wrong place.
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }
        var (_, cwd) = ResolveTarget(project, workspaceId, null);
        var path = await pickers.PickFileAsync(cwd ?? project.Path);
        return path is null ? null : OpenFile(path);
    }

    public async Task<Project?> PickAndAddProjectAsync()
    {
        var (kind, target) = DeviceKeys.Parse(projects.ActiveDeviceKey);
        var initial = kind switch
        {
            ProjectLocationKind.Remote when target is not null => new NewProjectChoice("", "", RemoteHost: target),
            ProjectLocationKind.Ssh when target is not null => new NewProjectChoice("", "", SshHost: target),
            _ => null,
        };
        var choice = await dialogs.AskNewProjectAsync(initial);
        if (choice is null) return null;
        if (choice.RemoteHost is { } hostId && remoteProjects is not null)
        {
            try
            {
                return await remoteProjects.AddAsync(hostId, choice.Path, choice.Name.Length == 0 ? null : choice.Name);
            }
            catch (Exception e) when (e is IOException or Octopus.Remote.Protocol.RemoteException or Octopus.Remote.Security.HandshakeException)
            {
                await dialogs.ConfirmAsync(AppLangResources.Get(AppLangResourceKind.RemoteProjectFailed), e.Message, AppLangResources.Get(AppLangResourceKind.RemoteOk));
                return null;
            }
        }
        var added = projects.AddProject(choice.Path, choice.Name.Length == 0 ? null : choice.Name, choice.SshHost);
        if (choice.Sandbox is { Enabled: true } && choice.SshHost is null && choice.RemoteHost is null)
        {
            projects.SetProjectSandbox(added.Id, choice.Sandbox);
        }
        return added;
    }

    public async Task<ProjectRelocateResult?> PickAndRelocateProjectAsync(string projectId)
    {
        var project = projects.Projects.FirstOrDefault(p => p.Id == projectId);
        if (project is null || !ProjectLocation.IsOnThisComputer(project))
        {
            return null;
        }
        var initialPath = project.Path;
        string? error = null;
        while (true)
        {
            var picked = await dialogs.AskRelocateProjectAsync(project, initialPath, error);
            if (picked is null)
            {
                return null;
            }
            var result = projects.RelocateProject(project.Id, picked);
            if (result.Succeeded)
            {
                if (git is not null && result.Project is { } relocated)
                {
                    var repair = await WorktreeHealth.RepairAfterRelocateAsync(git, relocated, result.PreviousPath, paths);
                    result = result with { WorktreeRepair = repair };
                    if (repair.HasIssues)
                    {
                        var detail = FormatWorktreeRepairWarning(repair);
                        await dialogs.ConfirmAsync(
                            AppLangResources.Get(AppLangResourceKind.RelocateWorktreeWarningTitle),
                            AppLangResources.Format(AppLangResourceKind.RelocateWorktreeWarningBody, detail),
                            AppLangResources.Get(AppLangResourceKind.RelocateWorktreeWarningClose));
                    }
                }
                return result;
            }
            initialPath = picked;
            error = FormatRelocateError(result);
        }
    }

    private static string FormatWorktreeRepairWarning(WorktreeRepairReport repair)
    {
        var lines = new List<string>();
        foreach (var issue in repair.Issues)
        {
            var reason = issue.Issue == WorkspacePathIssue.Missing
                ? AppLangResources.Get(AppLangResourceKind.WorkspacePathMissingBadge)
                : AppLangResources.Get(AppLangResourceKind.WorkspaceGitLinkBrokenBadge);
            lines.Add($"• {issue.WorkspaceName} ({reason}): {issue.Path}");
        }
        if (!string.IsNullOrWhiteSpace(repair.RepairError))
        {
            lines.Add($"git worktree repair: {repair.RepairError}");
        }
        return lines.Count > 0 ? "\n\n" + string.Join("\n", lines) : "";
    }

    public static string FormatRelocateError(ProjectRelocateResult result) => result.Error switch
    {
        ProjectRelocateError.PathRequired => AppLangResources.Get(AppLangResourceKind.NewProjectFolderRequired),
        ProjectRelocateError.InvalidPath => AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorInvalidPath),
        ProjectRelocateError.NotADirectory => AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorNotDirectory),
        ProjectRelocateError.DirectoryNotFound => AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing),
        ProjectRelocateError.PathAlreadyInUse => AppLangResources.Format(
            AppLangResourceKind.RelocateProjectErrorDuplicate,
            result.ConflictingProject?.Name ?? result.ConflictingProject?.Path ?? ""),
        ProjectRelocateError.UnsupportedLocation => AppLangResources.Get(AppLangResourceKind.RelocateProjectErrorUnsupported),
        _ => AppLangResources.Get(AppLangResourceKind.NewProjectFolderMissing),
    };

    private Task CreateOnHostAsync(Project project, string? agentId, AgentLaunchOptions? launch) =>
        CreateOnHostAsync(project, ExecutionTargets.For(project, (ProjectWorkspace?)null), agentId, launch);

    private async Task CreateOnHostAsync(Project project, ExecutionTarget target, string? agentId, AgentLaunchOptions? launch)
    {
        if (remoteProjects is null) return;
        try
        {
            await remoteProjects.CreateItemAsync(project, target, agentId, launch);
        }
        catch (Exception e) when (e is IOException or Octopus.Remote.Protocol.RemoteException)
        {
            await dialogs.ConfirmAsync(AppLangResources.Get(AppLangResourceKind.RemoteItemFailed), e.Message, AppLangResources.Get(AppLangResourceKind.RemoteOk));
        }
    }

    public ProjectItem? OpenDefaultAgent(string? workspaceId = null, AgentLaunchOptions? launch = null)
    {
        if (projects.Current is { } current && DeviceTargetOf(current, workspaceId, null) is { HostId: { } deviceHost } && remoteHosts is not null)
        {
            // A workspace on another computer: that computer's default agent, or its first one.
            var deviceAgents = remoteHosts.AgentsOf(deviceHost);
            var deviceChoice = deviceAgents.FirstOrDefault(a => a.IsDefault) ?? deviceAgents.FirstOrDefault();
            return deviceChoice is null ? null : OpenAgent(deviceChoice.Id, launch, workspaceId);
        }
        if (projects.Current is { RemoteHost: { } host } && remoteHosts is not null)
        {
            // The host's default agent, or its first one.
            var agents = remoteHosts.AgentsOf(host);
            var chosen = agents.FirstOrDefault(a => a.IsDefault) ?? agents.FirstOrDefault();
            return chosen is null ? null : OpenAgent(chosen.Id, launch, workspaceId);
        }
        var id = settings.Current.Agents.DefaultAgentId;
        if (id is null || scanner.Find(id) is null || !settings.Current.Agents.ProfileOf(id).Enabled)
        {
            id = scanner.Current.Installations
                .Select(i => i.AgentId)
                .FirstOrDefault(a => catalog.Find(a) is not null && settings.Current.Agents.ProfileOf(a).Enabled);
        }
        return id is null ? null : OpenAgent(id, launch, workspaceId);
    }

    /// <summary>
    /// The workspace on another computer an item would be made in (the asked one, or the active tab's when none is
    /// asked), as its target; null when it is made on this computer.
    /// </summary>
    private ExecutionTarget? DeviceTargetOf(Project project, string? workspaceId, string? workingDirectory)
    {
        if (!ProjectLocation.IsOnThisComputer(project) || workspaceId == IItemOpener.DefaultWorkspaceId) return null;
        ProjectWorkspace? workspace = null;
        if (workspaceId is { Length: > 0 })
        {
            workspace = projects.FindWorkspace(project, workspaceId);
        }
        else if (workingDirectory is null && project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId is { Length: > 0 } activeWsId)
        {
            workspace = projects.FindWorkspace(project, activeWsId);
        }
        return workspace is not null && workspace.IsOnOtherDevice() ? ExecutionTargets.For(project, workspace) : null;
    }

    private (string? WorkspaceId, string? WorkingDirectory) ResolveTarget(Project project, string? workspaceId, string? workingDirectory)
    {
        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return (null, null);
        }
        if (workspaceId == IItemOpener.DefaultWorkspaceId)
        {
            return (null, workingDirectory);
        }
        ProjectWorkspace? workspace = null;
        if (workspaceId is { Length: > 0 })
        {
            workspace = projects.FindWorkspace(project, workspaceId);
        }
        else if (workingDirectory is null && project.ActiveItemId is { } activeId
            && project.Items.FirstOrDefault(i => i.Id == activeId)?.WorkspaceId is { Length: > 0 } activeWsId)
        {
            workspace = projects.FindWorkspace(project, activeWsId);
        }
        if (workspace is not null)
        {
            return (workspace.Id, workspace.Path);
        }
        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            var matched = project.Workspaces.FirstOrDefault(w => !w.IsOnOtherDevice() && paths.Equals(w.Path, workingDirectory));
            if (matched is not null) return (matched.Id, matched.Path);
            if (!paths.Equals(project.Path, workingDirectory)) return (null, workingDirectory);
        }
        return (null, null);
    }
}
