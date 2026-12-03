using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Localization;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.App.Settings.Sandboxes;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;

namespace Octopus.App.Sidebar;

/// <summary>
/// One workspace group in the sidebar tree (Scheme C): either the project's default folder (<see cref="IsDefault"/>) or
/// a git worktree created under <c>~/.octopus/workspaces/&lt;project&gt;/&lt;branch&gt;</c>.
/// </summary>
public sealed partial class WorkspaceGroupViewModel : ObservableObject
{
    private readonly Action<WorkspaceGroupViewModel, bool> _onCollapsedChanged;
    private readonly Action<WorkspaceGroupViewModel> _reveal;
    private readonly Action<WorkspaceGroupViewModel>? _openTask;
    private readonly Action<WorkspaceGroupViewModel, bool>? _togglePin;
    private readonly Func<WorkspaceGroupViewModel, Task>? _remove;
    private readonly Func<WorkspaceGroupViewModel, Task>? _startSandbox;
    private readonly Func<WorkspaceGroupViewModel, Task>? _stopSandbox;
    private readonly Func<WorkspaceGroupViewModel, Task>? _resetSandbox;
    private readonly Func<WorkspaceGroupViewModel, Task>? _viewSandboxLogs;
    private readonly Func<WorkspaceGroupViewModel, Task>? _pushBranch;
    private readonly Action<string>? _openUrl;
    private readonly Func<WorkspaceGroupViewModel, Task>? _fetchBack;

    public WorkspaceGroupViewModel(
        ProjectWorkspace? workspace,
        string displayName,
        string fullPath,
        string shortPath,
        bool isExpanded,
        IEnumerable<ItemRowViewModel> items,
        Action<WorkspaceGroupViewModel, bool> onCollapsedChanged,
        Action<WorkspaceGroupViewModel> reveal,
        Action<WorkspaceGroupViewModel>? openTask = null,
        Func<WorkspaceGroupViewModel, Task>? remove = null,
        Action<WorkspaceGroupViewModel, bool>? togglePin = null,
        bool hasSandbox = false,
        Func<WorkspaceGroupViewModel, Task>? startSandbox = null,
        Func<WorkspaceGroupViewModel, Task>? stopSandbox = null,
        Func<WorkspaceGroupViewModel, Task>? resetSandbox = null,
        Action<string>? openUrl = null,
        Func<WorkspaceGroupViewModel, Task>? viewSandboxLogs = null,
        SandboxInstanceState? sandboxStateOverride = null,
        IReadOnlyList<SandboxPortMapping>? sandboxPortsOverride = null,
        Func<WorkspaceGroupViewModel, Task>? pushBranch = null,
        bool isPathMissing = false,
        WorkspacePathIssue? pathIssue = null,
        Func<WorkspaceGroupViewModel, Task>? fetchBack = null)
    {
        _fetchBack = fetchBack;
        Workspace = workspace;
        IsDefault = workspace is null;
        WorkspaceId = workspace?.Id ?? IItemOpener.DefaultWorkspaceId;
        DisplayName = displayName;
        FullPath = fullPath;
        ShortPath = shortPath;
        PathIssue = pathIssue ?? (isPathMissing ? WorkspacePathIssue.Missing : WorkspacePathIssue.None);
        TaskKey = workspace?.Task?.Key;
        TaskTitle = workspace?.Task?.Title;
        TaskUrl = workspace?.Task?.Url;
        IsPinned = workspace?.IsPinned == true;
        IsExpanded = isExpanded;
        HasSandbox = hasSandbox || workspace?.Sandbox is not null;
        SandboxState = sandboxStateOverride ?? workspace?.Sandbox?.State ?? SandboxInstanceState.NotCreated;
        SandboxPorts = sandboxPortsOverride ?? workspace?.Sandbox?.PortMappings ?? [];
        _onCollapsedChanged = onCollapsedChanged;
        _reveal = reveal;
        _openTask = openTask;
        _togglePin = togglePin;
        _remove = remove;
        _startSandbox = startSandbox;
        _stopSandbox = stopSandbox;
        _resetSandbox = resetSandbox;
        _viewSandboxLogs = viewSandboxLogs;
        _pushBranch = pushBranch;
        _openUrl = openUrl;
        foreach (var item in items)
        {
            Items.Add(item);
        }
        HasActiveItem = Items.Any(i => i.IsActiveOrHasActiveChild);
    }

    public ProjectWorkspace? Workspace { get; }

    /// <summary>True when the worktree is on another computer (design/27): no local folder, no sandbox here.</summary>
    public bool IsOnDevice => Workspace?.IsOnOtherDevice() == true;
    public string DeviceName => Workspace?.Device?.HostName is { Length: > 0 } name ? name : Workspace?.Device?.HostId ?? "";
    /// <summary>The device reported that the workspace no longer exists there.</summary>
    public bool IsDeviceMissing => Workspace?.Device?.Missing == true;
    public string DeviceTip => IsDeviceMissing
        ? Octopus.App.Plugins.PluginText.Get($"「{DeviceName}」上已找不到这个工作区", $"This workspace is no longer on \"{DeviceName}\"")
        : Octopus.App.Plugins.PluginText.Get($"在「{DeviceName}」上运行", $"Runs on \"{DeviceName}\"");
    public bool CanReveal => !IsOnDevice;
    public bool CanFetchBack => IsOnDevice && !IsDeviceMissing && _fetchBack is not null;
    public string FetchBackLabel => Octopus.App.Plugins.PluginText.Get("取回到本机…", "Fetch to This Computer…");
    public bool IsDefault { get; }
    public bool IsWorktree => !IsDefault;
    /// <summary>Value passed to <see cref="Launcher.LauncherRequest.Raise"/>: <c>""</c> for default, or the worktree id.</summary>
    public string WorkspaceId { get; }
    public string DisplayName { get; }
    public string FullPath { get; }
    public string ShortPath { get; }
    public WorkspacePathIssue PathIssue { get; }
    public bool IsPathMissing => PathIssue == WorkspacePathIssue.Missing;
    public bool IsGitLinkBroken => PathIssue == WorkspacePathIssue.BrokenGitLink;
    public bool HasPathIssue => PathIssue != WorkspacePathIssue.None;
    public string MissingBadgeText => PathIssue == WorkspacePathIssue.BrokenGitLink
        ? AppLangResources.Get(AppLangResourceKind.WorkspaceGitLinkBrokenBadge)
        : AppLangResources.Get(AppLangResourceKind.WorkspacePathMissingBadge);
    public string MissingTip => PathIssue == WorkspacePathIssue.BrokenGitLink
        ? AppLangResources.Get(AppLangResourceKind.WorkspaceGitLinkBrokenTip)
        : AppLangResources.Get(AppLangResourceKind.WorkspacePathMissingTip);
    public string? TaskKey { get; }
    public string? TaskTitle { get; }
    public string? TaskUrl { get; }
    public bool HasTask => !string.IsNullOrEmpty(TaskKey);
    public bool HasTaskUrl => !string.IsNullOrWhiteSpace(TaskUrl);
    public bool IsPinned { get; }
    public bool CanPin => IsWorktree && _togglePin is not null;
    public bool CanRemove => IsWorktree && _remove is not null;
    public bool HasSandbox { get; }
    public SandboxInstanceState SandboxState { get; }
    public IReadOnlyList<SandboxPortMapping> SandboxPorts { get; }
    public bool CanManageSandbox => HasSandbox && _startSandbox is not null;
    public string SandboxBadgeText => SandboxState switch
    {
        SandboxInstanceState.Running => SandboxText.Get("沙盒运行中", "SBX"),
        SandboxInstanceState.Starting => SandboxText.Get("启动中", "SBX…"),
        SandboxInstanceState.Error => SandboxText.Get("沙盒异常", "SBX!"),
        _ => SandboxText.Get("沙盒", "SBX"),
    };
    public string SandboxTip => SandboxPorts.Count > 0
        ? $"{SandboxBadgeText}\n" + string.Join("\n", SandboxPorts.Select(p => p.PreviewUrl is not null ? $"{p.ContainerPort} → {p.PreviewUrl}" : $"{p.ContainerPort} → :{p.HostPort}"))
        : SandboxBadgeText;
    public string StartSandboxLabel => SandboxText.Get("启动沙盒", "Start Sandbox");
    public string StopSandboxLabel => SandboxText.Get("停止沙盒", "Stop Sandbox");
    public string ResetSandboxLabel => SandboxText.Get("重置沙盒（重建容器）", "Reset Sandbox");
    public string ViewSandboxLogsLabel => SandboxText.Get("查看沙盒日志", "View Sandbox Logs");
    public bool CanViewSandboxLogs => _viewSandboxLogs is not null;
    public string PushBranchLabel => SandboxText.Get("推送分支到远端（宿主机凭据）", "Push Branch (Host Credentials)");
    public bool CanPushBranch => HasSandbox && _pushBranch is not null;

    public string HeaderTip => (HasTask && !string.IsNullOrWhiteSpace(TaskTitle)
        ? $"{DisplayName} ({TaskKey}: {TaskTitle})\n{ShortPath}"
        : $"{DisplayName}\n{ShortPath}") + (IsOnDevice ? "\n" + DeviceTip : "");

    public string AddItemTip => AppLangResources.Format(AppLangResourceKind.WorkspaceNewInTip, DisplayName);
    public string OpenTaskLabel => AppLangResources.Format(AppLangResourceKind.WorkspaceOpenLinkedTask, TaskKey ?? "");
    public string PinLabel => AppLangResources.Get(IsPinned ? AppLangResourceKind.WorkspaceUnpin : AppLangResourceKind.WorkspacePin);

    public ObservableCollection<ItemRowViewModel> Items { get; } = [];
    public bool IsEmpty => Items.Count == 0;

    [ObservableProperty] public partial bool IsExpanded { get; set; }
    [ObservableProperty] public partial bool HasActiveItem { get; set; }

    public void RefreshActive() => HasActiveItem = Items.Any(i => i.IsActiveOrHasActiveChild);

    [RelayCommand]
    private void Toggle()
    {
        IsExpanded = !IsExpanded;
        _onCollapsedChanged(this, !IsExpanded);
    }

    [RelayCommand]
    private void Reveal() => _reveal(this);

    [RelayCommand]
    private void OpenTask() => _openTask?.Invoke(this);

    [RelayCommand]
    private void TogglePin() => _togglePin?.Invoke(this, !IsPinned);

    [RelayCommand]
    private Task RemoveAsync() => _remove is null ? Task.CompletedTask : _remove(this);

    [RelayCommand]
    private Task StartSandboxAsync() => _startSandbox is null ? Task.CompletedTask : _startSandbox(this);

    [RelayCommand]
    private Task StopSandboxAsync() => _stopSandbox is null ? Task.CompletedTask : _stopSandbox(this);

    [RelayCommand]
    private Task ResetSandboxAsync() => _resetSandbox is null ? Task.CompletedTask : _resetSandbox(this);

    [RelayCommand]
    private Task ViewSandboxLogsAsync() => _viewSandboxLogs is null ? Task.CompletedTask : _viewSandboxLogs(this);

    [RelayCommand]
    private Task FetchBackAsync() => _fetchBack is null ? Task.CompletedTask : _fetchBack(this);

    [RelayCommand]
    private Task PushBranchAsync() => _pushBranch is null ? Task.CompletedTask : _pushBranch(this);

    [RelayCommand]
    private void OpenPreviewUrl(string? url)
    {
        if (!string.IsNullOrWhiteSpace(url))
        {
            _openUrl?.Invoke(url);
        }
    }
}
