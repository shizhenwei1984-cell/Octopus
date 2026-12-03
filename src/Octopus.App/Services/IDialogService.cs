using Octopus.Ssh;

namespace Octopus.App.Services;

/// <summary>Confirmations, anchored to the main window.</summary>
public interface IDialogService
{
    /// <summary>True when the confirm button was pressed.</summary>
    Task<bool> ConfirmAsync(string title, string description, string confirmText, bool isDanger = false);

    /// <summary>
    /// Asks the person to pick one of <paramref name="choices"/> (shown as buttons after a Cancel button, the last one
    /// primary); returns the chosen id, or null when dismissed. Without a window: null.
    /// </summary>
    Task<string?> AskChoiceAsync(string title, string description, IReadOnlyList<(string Id, string Label)> choices) =>
        Task.FromResult<string?>(null);

    /// <summary>Asks for the folder and the name of a new project; null when the dialog was dismissed.</summary>
    Task<NewProjectChoice?> AskNewProjectAsync(NewProjectChoice? initial = null);

    /// <summary>Asks for a new local folder path for an existing project; null when the dialog was dismissed.</summary>
    Task<string?> AskRelocateProjectAsync(Octopus.Core.Projects.Project project, string? initialPath = null, string? initialError = null) =>
        Task.FromResult<string?>(null);

    /// <summary>Asks for a host to add to ~/.ssh/config; null when the dialog was dismissed.</summary>
    Task<SshHostDraft?> AskNewSshHostAsync();

    /// <summary>Asks for the changes to a host of ~/.ssh/config (its alias stays); null when the dialog was dismissed.</summary>
    Task<SshHostDraft?> AskEditSshHostAsync(SshHost host);

    /// <summary>
    /// Asks for a tunnel of a project on <paramref name="host"/> (design/11-SSH隧道.md): a new one, or the changes to
    /// <paramref name="initial"/>, which keeps its id. The form comes back until what is typed is valid; null when dismissed.
    /// </summary>
    Task<Octopus.Core.Projects.TunnelSpec?> AskTunnelAsync(Octopus.Core.Projects.TunnelSpec? initial, string host);

    /// <summary>Asks for one name (a new file, a rename); the trimmed name, or null when the dialog was dismissed.</summary>
    Task<string?> AskNameAsync(string title, string label, string? initial, string confirmText);

    /// <summary>Asks for another computer's eight-character access password; normalized, or null when dismissed.</summary>
    Task<string?> AskAccessPasswordAsync(string deviceName, string? errorText = null);

    /// <summary>
    /// Lets the person choose what the project's square shows; null when dismissed. A picture chosen in the dialog is
    /// already a thumbnail in the icon store; ones made and then not kept are deleted by the dialog.
    /// </summary>
    Task<ProjectAppearanceChoice?> AskProjectAppearanceAsync(Octopus.Core.Projects.Project project);

    /// <summary>Opens the project sandbox &amp; per-worktree isolation configuration dialog; null when cancelled.</summary>
    Task<Octopus.Core.Sandboxes.ProjectSandboxConfig?> AskProjectSandboxAsync(Octopus.Core.Projects.Project project) =>
        Task.FromResult<Octopus.Core.Sandboxes.ProjectSandboxConfig?>(null);

    /// <summary>Displays container/sandbox stdout &amp; stderr logs with a refresh button.</summary>
    Task ShowSandboxLogsAsync(string title, Func<Task<string>> loadLogs) => Task.CompletedTask;

    /// <summary>
    /// Lets the person choose what a device's badge shows (the same color, icon or picture choices as projects); null when dismissed.
    /// </summary>
    Task<ProjectAppearanceChoice?> AskDeviceAppearanceAsync(
        string deviceKey,
        string deviceName,
        string subtitle,
        Octopus.Core.Projects.DeviceAppearance? current,
        string defaultColor,
        string? defaultIcon);

    /// <summary>
    /// Shows the agent editor until what it holds is a valid definition (then returns it) or the person cancels (null).
    /// </summary>
    Task<Octopus.Core.Agents.AgentDefinition?> AskAgentDefinitionAsync(Octopus.App.Settings.Agents.AgentEditorModel model);

    /// <summary>
    /// Runs an interactive OAuth login command inside an embedded terminal dialog. Returns true when the command exited
    /// cleanly or the user clicked Done; false when cancelled.
    /// </summary>
    Task<bool> RunAccountLoginAsync(string title, string description, Octopus.Core.Terminals.LaunchSpec spec, bool autoCloseOnSuccess = true);

    /// <summary>
    /// Shows the "New branch workspace" dialog (branch selection, optional GitHub Issue/PR or note binding, path preview).
    /// Returns the validated request, or null when dismissed.
    /// </summary>
    Task<Octopus.App.Services.Workspaces.CreateWorkspaceRequest?> AskCreateWorkspaceAsync(
        Octopus.Core.Projects.Project project,
        string repositoryRoot,
        IReadOnlyList<Octopus.Git.GitBranch> branches,
        IReadOnlyList<Octopus.Git.GitWorktree> worktrees,
        Octopus.App.Services.Workspaces.IGitHubTaskProvider taskProvider,
        Func<string, string> computePath,
        string homeDirectory,
        string? defaultAgentName,
        Octopus.App.Services.Workspaces.CreateWorkspaceRequest? initial = null,
        string? initialError = null);

    /// <summary>As above, also offering other computers to make the workspace on (design/27 §6.1).</summary>
    Task<Octopus.App.Services.Workspaces.CreateWorkspaceRequest?> AskCreateWorkspaceAsync(
        Octopus.Core.Projects.Project project,
        string repositoryRoot,
        IReadOnlyList<Octopus.Git.GitBranch> branches,
        IReadOnlyList<Octopus.Git.GitWorktree> worktrees,
        Octopus.App.Services.Workspaces.IGitHubTaskProvider taskProvider,
        Func<string, string> computePath,
        string homeDirectory,
        string? defaultAgentName,
        IReadOnlyList<Octopus.App.Services.Workspaces.WorkspaceDeviceChoice> devices,
        Octopus.App.Services.Workspaces.CreateWorkspaceRequest? initial = null,
        string? initialError = null) =>
        AskCreateWorkspaceAsync(project, repositoryRoot, branches, worktrees, taskProvider, computePath, homeDirectory, defaultAgentName, initial, initialError);

    /// <summary>
    /// Shows the manual "Inspect workspaces" cleanup dialog listing all branch workspaces across local projects,
    /// allowing the user to review statuses/protections and remove selected ones. Returns the cleanup summary or null if closed.
    /// </summary>
    Task<Octopus.App.Services.Workspaces.WorkspaceCleanupRunSummary?> ShowInspectWorkspacesAsync(
        Octopus.App.Services.Workspaces.IWorkspaceCleanupService cleanup,
        IProjectService projects,
        Octopus.Platform.IFileOpener? fileOpener = null);

    /// <summary>Shows the "New Bot" dialog; returns the creation request or null when dismissed.</summary>
    Task<Octopus.App.Bots.NewBotRequest?> AskNewBotAsync(string? initialTemplateId = null);

    /// <summary>Shows the "Add to &lt;BotName&gt;" connector catalog dialog.</summary>
    Task ShowConnectorCatalogAsync(Octopus.Core.Bots.BotDefinition bot, Octopus.App.Bots.IBotService bots);

    /// <summary>Shows the Bot Avatar Picker dialog (icon carousel, palette, or custom image upload).</summary>
    Task<Octopus.App.Bots.BotAvatarChoice?> AskBotAvatarAsync(Octopus.Core.Bots.BotDefinition bot);

    /// <summary>Shows the Bot Share / Export modal (Soul/Skills/Automations summary, security check, copy link/bundle).</summary>
    Task ShowBotShareAsync(Octopus.Core.Bots.BotDefinition bot, Octopus.App.Bots.IBotService bots);

    /// <summary>Shows the Bot Import confirmation modal for a decoded <c>octopus://bot/import</c> payload.</summary>
    Task<bool> ConfirmBotImportAsync(Octopus.Core.Bots.BotSharePayload payload);

    /// <summary>Shows the "New Bot Group" dialog; returns the group settings or null when dismissed.</summary>
    Task<Octopus.App.Bots.Groups.BotGroupDialogResult?> AskNewBotGroupAsync(IReadOnlyList<Octopus.Core.Bots.BotDefinition> bots) =>
        Task.FromResult<Octopus.App.Bots.Groups.BotGroupDialogResult?>(null);

    /// <summary>Shows the "Manage Bot Group" dialog for an existing group; returns updated settings or null when dismissed.</summary>
    Task<Octopus.App.Bots.Groups.BotGroupDialogResult?> AskEditBotGroupAsync(
        Octopus.Core.Bots.BotGroupDefinition group,
        IReadOnlyList<Octopus.Core.Bots.BotDefinition> bots) =>
        Task.FromResult<Octopus.App.Bots.Groups.BotGroupDialogResult?>(null);

    /// <summary>Shows the "New bot group label" dialog; returns the category name and member bot ids, or null when dismissed.</summary>
    Task<Octopus.App.Bots.BotCategoryDialogResult?> AskNewBotCategoryAsync(IReadOnlyList<Octopus.Core.Bots.BotDefinition> bots) =>
        Task.FromResult<Octopus.App.Bots.BotCategoryDialogResult?>(null);

    /// <summary>Asks whether closing the main window should minimize to the system tray or quit Octopus.</summary>
    Task<CloseWindowPromptResult> AskCloseWindowActionAsync() =>
        Task.FromResult(new CloseWindowPromptResult(CloseWindowDecision.Quit, false));

    /// <summary>Shows the multi-worktree aggregated review &amp; convergence modal for a project.</summary>
    Task<Octopus.App.Services.Workspaces.ConvergenceResult?> ShowWorktreeConvergenceAsync(
        Octopus.Core.Projects.Project project,
        Octopus.App.Services.Workspaces.IWorkspaceConvergenceService convergence,
        Octopus.Git.IGitService git,
        IItemOpener? opener = null,
        Action<Octopus.App.Files.DiffTabRequest>? openDiff = null,
        Action<string>? switchToWorkspace = null) =>
        Task.FromResult<Octopus.App.Services.Workspaces.ConvergenceResult?>(null);

    /// <summary>Prompts for Pull Request metadata (title, Markdown body, base branch, draft, reviewers) before creating a PR.</summary>
    Task<Octopus.App.Services.Forge.CreatePullRequestRequest?> AskCreatePullRequestAsync(
        string currentBranch,
        IReadOnlyList<string> baseBranches,
        string? defaultTitle = null,
        string? defaultBody = null) =>
        Task.FromResult<Octopus.App.Services.Forge.CreatePullRequestRequest?>(null);

    /// <summary>
    /// Prompts the user how to resolve a conflict when adding an ACP Registry entry whose ID or name matches an
    /// existing agent definition in the catalog.
    /// </summary>
    Task<AcpRegistryConflictResolution> AskAcpRegistryConflictAsync(
        string agentName,
        string candidateId,
        string existingId,
        string existingName) =>
        Task.FromResult(AcpRegistryConflictResolution.Cancel);
}

/// <summary>User's choice when an ACP Registry entry collides with an existing agent definition.</summary>
public enum AcpRegistryConflictResolution
{
    Cancel,
    UpdateExisting,
    SaveAsNew,
}

/// <summary>Choice returned by the window-close tray prompt.</summary>
public enum CloseWindowDecision
{
    Cancel,
    MinimizeToTray,
    Quit,
}

/// <summary>The user's decision from <see cref="IDialogService.AskCloseWindowActionAsync"/> and whether to save it.</summary>
public sealed record CloseWindowPromptResult(CloseWindowDecision Decision, bool RememberChoice);

/// <summary>What the project icon dialog returns: the color, a Lucide icon name (null: the initial) and a thumbnail file (null: none).</summary>
public sealed record ProjectAppearanceChoice(string? Color, string? Icon, string? Image);

/// <summary>
/// What the new project dialog returns: a folder and the name to show (empty: the folder's name). With an SSH host the
/// folder is a path on that host and is not checked here; without one it is an existing local folder.
/// </summary>
/// <param name="RemoteHost">The device id of a paired Octopus host when the folder is there; null otherwise.</param>
public sealed record NewProjectChoice(
    string Path,
    string Name,
    string? SshHost = null,
    string? RemoteHost = null,
    Octopus.Core.Sandboxes.ProjectSandboxConfig? Sandbox = null);
