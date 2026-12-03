using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.Agents;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Bots;
using TKCode.Arc;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Bots.Groups;

public enum BotGroupRightTab
{
    Team,
    Files,
    Settings
}

/// <summary>One member bot card in the Bot Group right panel (Team tab + Inspector switcher).</summary>
public sealed partial class BotGroupRightMemberViewModel(
    BotDefinition bot,
    BotGroupAvatarTile avatar,
    string agentName,
    string? chatId,
    bool canRemove,
    BotGroupMemberLiveActivity? activity,
    Action<string> mentionBot,
    Action<string, string?> inspectBot,
    Action<string> jumpToBot,
    Func<string, Task> removeMember) : ObservableObject
{
    public string BotId { get; } = bot.Id;
    public string Name { get; } = bot.Name;
    public string? ChatId { get; } = chatId;
    public BotGroupAvatarTile Avatar { get; } = avatar;
    public string AgentName { get; } = agentName;
    public IBrush AgentAccent { get; } = NewBotDialogViewModel.AgentAccent(bot.AgentId);
    public bool IsPaused { get; } = bot.IsPaused;
    public bool CanRemove { get; } = canRemove;
    public bool IsRunning { get; } = activity?.IsRunning ?? false;
    public bool HasPendingApproval { get; } = activity?.HasPendingApproval ?? false;
    public bool IsIdle => !IsRunning && !HasPendingApproval && !IsPaused;
    public string? LiveToolText { get; } = activity?.CurrentToolTitle;
    public bool HasLiveTool => !string.IsNullOrWhiteSpace(LiveToolText);
    public string StatusLabel => HasPendingApproval
        ? PluginText.Get("待确认", "Needs you")
        : IsRunning
            ? PluginText.Get("运行中", "Running")
            : IsPaused
                ? AppLangResources.Get(AppLangResourceKind.BotPausedTag)
                : PluginText.Get("空闲", "Idle");
    public string MentionButtonLabel => PluginText.Get("@ 提及", "@ Mention");
    public string InspectButtonLabel => PluginText.Get("查看过程 ›", "Trace ›");

    [ObservableProperty] public partial bool IsInspectSelected { get; set; }

    [RelayCommand]
    private void Mention() => mentionBot(BotId);

    [RelayCommand]
    private void InspectProcess() => inspectBot(BotId, ChatId);

    [RelayCommand]
    private void JumpToBot() => jumpToBot(BotId);

    [RelayCommand]
    private Task RemoveAsync() => removeMember(BotId);
}

/// <summary>Filter chip for the Files tab (All or a specific Bot).</summary>
public sealed partial class BotGroupFileFilterChipViewModel(
    string? botId,
    string label,
    bool isSelected,
    Action<string?> select) : ObservableObject
{
    public string? BotId { get; } = botId;
    public string Label { get; } = label;

    [ObservableProperty] public partial bool IsSelected { get; set; } = isSelected;

    [RelayCommand]
    private void Select() => select(BotId);
}

/// <summary>Expandable ACP thinking / tool step shown in the inline member process inspector.</summary>
public sealed partial class BotGroupTraceStepViewModel : ObservableObject
{
    public BotGroupTraceStepViewModel(BotGroupTraceStep step)
    {
        Step = step;
        Id = step.Id;
        IsThought = step.IsThought;
        Title = step.Title;
        StatusLabel = step.StatusLabel;
        Body = step.Body;
        HasBody = !string.IsNullOrWhiteSpace(step.Body);
        IsRunning = step.IsRunning;
        IsFailed = step.IsFailed;
        Icon = step.IsThought
            ? LucideIconKind.Brain
            : step.IsFailed
                ? LucideIconKind.CircleAlert
                : LucideIconKind.Wrench;
        // Expand active/failed steps by default; keep completed thinking compact.
        IsExpanded = step.IsRunning || step.IsFailed || !step.IsThought;
    }

    internal BotGroupTraceStep Step { get; }
    public string Id { get; }
    public bool IsThought { get; }
    public string Title { get; }
    public string StatusLabel { get; }
    public string Body { get; }
    public bool HasBody { get; }
    public bool IsRunning { get; }
    public bool IsFailed { get; }
    public LucideIconKind Icon { get; }

    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    [RelayCommand]
    private void ToggleExpanded()
    {
        if (HasBody)
        {
            IsExpanded = !IsExpanded;
        }
    }
}

/// <summary>One aggregated <see cref="BotWorkItem"/> card tagged with its owning member bot.</summary>
public sealed class BotGroupWorkItemCardViewModel
{
    public BotGroupWorkItemCardViewModel(
        BotDefinition bot,
        BotWorkItem item,
        Action<string, string, string?> resolve)
    {
        BotId = bot.Id;
        BotName = bot.Name;
        BotBrush = BotGroupUiHelpers.ParseBrush(bot.Color);
        ItemId = item.Id;
        NumberText = $"#{item.Number}";
        Title = item.Title;
        IsNeedsYou = item.Status == BotWorkItemStatus.NeedsYou;
        Question = item.Question;
        HasQuestion = !string.IsNullOrWhiteSpace(item.Question);
        StatusLabel = item.Status switch
        {
            BotWorkItemStatus.NeedsYou => AppLangResources.Get(AppLangResourceKind.BotStatusWorking),
            BotWorkItemStatus.Working => AppLangResources.Get(AppLangResourceKind.BotStatusWorking),
            _ => item.Status.ToString(),
        };
        Options = [.. item.Options.Select(o => new BotWorkItemOptionViewModel(o, opt => resolve(bot.Id, item.Id, opt)))];
    }

    public string BotId { get; }
    public string BotName { get; }
    public IBrush BotBrush { get; }
    public string ItemId { get; }
    public string NumberText { get; }
    public string Title { get; }
    public bool IsNeedsYou { get; }
    public string? Question { get; }
    public bool HasQuestion { get; }
    public string StatusLabel { get; }
    public IReadOnlyList<BotWorkItemOptionViewModel> Options { get; }
}

/// <summary>
/// Right panel shown in Bot mode when a Bot Group is active:
/// Team Cockpit (Team | Files | Settings) + slide-over inline ACP Process Inspector.
/// </summary>
public sealed partial class BotGroupRightPanelViewModel : ObservableObject, IDisposable
{
    private static readonly int[] DefaultHopPresets = [2, 4, 6, 8, 12, 16, 20];

    private readonly IBotGroupService _groups;
    private readonly IBotService _bots;
    private readonly IDialogService _dialogs;
    private readonly IAgentCatalog _catalog;
    private readonly IProjectIconStore? _icons;
    private readonly EventHandler<BotGroupChangedEventArgs> _onGroupsChanged;
    private readonly EventHandler<BotGroupStreamingEventArgs> _onStreamingUpdated;
    private readonly EventHandler<BotChangedEventArgs> _onBotsChanged;
    private readonly List<BotGroupImpactedFile> _allImpactedFiles = [];
    private bool _hydrating;
    private bool _disposed;
    private string? _lastGroupId;
    private string? _lastThreadId;
    private int _lastGroupRevision = -1;
    private string? _fileFilterBotId;
    private string? _inspectBotId;
    private string? _inspectChatId;
    // What the member list was last built from: rebuilding it makes every avatar again.
    private string? _membersShown;
    private DateTimeOffset _lastInspectorStreamRefresh = DateTimeOffset.MinValue;

    public BotGroupRightPanelViewModel(
        IBotGroupService groups,
        IBotService bots,
        IDialogService dialogs,
        IAgentCatalog catalog,
        IProjectIconStore? icons = null)
    {
        _groups = groups;
        _bots = bots;
        _dialogs = dialogs;
        _catalog = catalog;
        _icons = icons;

        _onGroupsChanged = (_, e) => UiContext.Run(() =>
        {
            if (_disposed)
            {
                return;
            }
            var current = _groups.CurrentGroup;
            if (e.Kind == BotGroupChangeKind.Groups
                && current is not null
                && string.Equals(current.Id, _lastGroupId, StringComparison.Ordinal)
                && string.Equals(_groups.CurrentThreadId, _lastThreadId, StringComparison.Ordinal)
                && current.Revision == _lastGroupRevision)
            {
                return;
            }
            if (e.Kind is BotGroupChangeKind.Messages or BotGroupChangeKind.Approvals)
            {
                // Another group's transcript or approvals: nothing shown here changed.
                if (current is null
                    || (e.GroupId is not null && !string.Equals(e.GroupId, current.Id, StringComparison.Ordinal)))
                {
                    return;
                }
                RefreshLiveTeamAndFiles(current, _groups.CurrentThreadId);
                return;
            }
            Refresh();
        });

        _onStreamingUpdated = (_, e) =>
        {
            if (_disposed || _inspectBotId is null)
            {
                return;
            }
            var now = DateTimeOffset.UtcNow;
            if ((now - _lastInspectorStreamRefresh).TotalMilliseconds < 350)
            {
                return;
            }
            _lastInspectorStreamRefresh = now;
            UiContext.Run(() =>
            {
                if (!_disposed && _inspectBotId is not null && _groups.CurrentGroup is { } g
                    && string.Equals(g.Id, e.GroupId, StringComparison.Ordinal))
                {
                    RefreshInspectorSteps();
                }
            });
        };

        _onBotsChanged = (_, e) =>
        {
            if (e.Kind is BotChangeKind.Files or BotChangeKind.ActiveChat or BotChangeKind.Schedules)
            {
                return;
            }
            UiContext.Run(() =>
            {
                if (!_disposed) Refresh();
            });
        };

        _groups.Changed += _onGroupsChanged;
        _groups.StreamingUpdated += _onStreamingUpdated;
        _bots.Changed += _onBotsChanged;
        ArcLanguage.Changed += OnLanguageChanged;

        BuildStaticOptions();
        Refresh();
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        if (_disposed) return;
        BuildStaticOptions();
        Refresh();
        NotifyLocalizedStringsChanged();
    });

    private void NotifyLocalizedStringsChanged()
    {
        OnPropertyChanged(nameof(TeamTabLabel));
        OnPropertyChanged(nameof(FilesTabLabel));
        OnPropertyChanged(nameof(SettingsTabLabel));
        OnPropertyChanged(nameof(FilesEmptyTitle));
        OnPropertyChanged(nameof(FilesEmptyDescription));
        OnPropertyChanged(nameof(PermissionModeLabel));
        OnPropertyChanged(nameof(InspectorSubtitle));
        OnPropertyChanged(nameof(InspectorEmptyTitle));
        OnPropertyChanged(nameof(InspectorEmptyDescription));
        OnPropertyChanged(nameof(InspectorOpenFullLabel));
        OnPropertyChanged(nameof(InspectorMentionLabel));
        OnPropertyChanged(nameof(InspectorBackTooltip));
        OnPropertyChanged(nameof(WorkItemsSectionTitle));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _groups.Changed -= _onGroupsChanged;
        _groups.StreamingUpdated -= _onStreamingUpdated;
        _bots.Changed -= _onBotsChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }

    public ObservableCollection<BotGroupAvatarTile> GroupAvatars { get; } = [];
    public ObservableCollection<BotGroupRightMemberViewModel> Members { get; } = [];
    public ObservableCollection<BotGroupWorkItemCardViewModel> WorkItems { get; } = [];
    public ObservableCollection<BotGroupFileFilterChipViewModel> FileBotFilters { get; } = [];
    public ObservableCollection<BotGroupImpactedFileItemViewModel> FilteredImpactedFiles { get; } = [];
    public ObservableCollection<BotGroupTraceStepViewModel> InspectorSteps { get; } = [];
    public ObservableCollection<SelectOption> ReplyModeOptions { get; } = [];
    public ObservableCollection<SelectOption> DefaultBotOptions { get; } = [];
    public ObservableCollection<SelectOption> MaxHopsOptions { get; } = [];
    public ObservableCollection<SelectOption> PermissionModeOptions { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabKey), nameof(IsTeamTab), nameof(IsFilesTab), nameof(IsSettingsTab))]
    public partial BotGroupRightTab Tab { get; set; } = BotGroupRightTab.Team;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoGroup), nameof(ShowCockpitChrome), nameof(IsTeamTab), nameof(IsFilesTab), nameof(IsSettingsTab), nameof(IsInspectingMember))]
    public partial bool HasGroup { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCockpitChrome), nameof(IsTeamTab), nameof(IsFilesTab), nameof(IsSettingsTab))]
    public partial bool IsInspectingMember { get; private set; }

    [ObservableProperty] public partial string GroupName { get; private set; } = "";
    [ObservableProperty] public partial string MemberCountText { get; private set; } = "";
    [ObservableProperty] public partial bool HasSingleAvatar { get; private set; }
    [ObservableProperty] public partial bool HasMultiAvatar { get; private set; }
    [ObservableProperty] public partial BotGroupAvatarTile? SingleAvatar { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDefaultBotPicker))]
    public partial string SelectedReplyModeKind { get; set; } = "mentions";

    [ObservableProperty] public partial string SelectedDefaultBotId { get; set; } = "";
    [ObservableProperty] public partial string SelectedMaxHopsKey { get; set; } = BotGroupDefinition.DefaultMaxHops.ToString();
    [ObservableProperty] public partial string SelectedPermissionModeKey { get; set; } = "default";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoWorkItems))]
    public partial bool HasWorkItems { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNeedsCount), nameof(NeedsCountText))]
    public partial int NeedsCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImpactedFiles), nameof(HasNoImpactedFiles), nameof(ImpactedFilesCountText))]
    public partial int ImpactedFileCount { get; private set; }

    [ObservableProperty] public partial string InspectorBotName { get; private set; } = "";
    [ObservableProperty] public partial string InspectorAgentName { get; private set; } = "";
    [ObservableProperty] public partial BotGroupAvatarTile? InspectorAvatar { get; private set; }
    [ObservableProperty] public partial bool HasInspectorSteps { get; private set; }
    [ObservableProperty] public partial bool HasNoInspectorSteps { get; private set; } = true;
    [ObservableProperty] public partial bool CanOpenFullInspectorSession { get; private set; }

    public bool HasNoGroup => !HasGroup;
    public bool ShowCockpitChrome => HasGroup && !IsInspectingMember;
    public bool IsTeamTab => ShowCockpitChrome && Tab == BotGroupRightTab.Team;
    public bool IsFilesTab => ShowCockpitChrome && Tab == BotGroupRightTab.Files;
    public bool IsSettingsTab => ShowCockpitChrome && Tab == BotGroupRightTab.Settings;
    public bool HasNoWorkItems => !HasWorkItems;
    public bool HasNeedsCount => NeedsCount > 0;
    public string NeedsCountText => NeedsCount > 99 ? "99+" : NeedsCount.ToString();
    public bool HasImpactedFiles => ImpactedFileCount > 0;
    public bool HasNoImpactedFiles => ImpactedFileCount == 0;
    public string ImpactedFilesCountText => ImpactedFileCount > 99 ? "99+" : ImpactedFileCount.ToString();
    public string MemberCountShortText => Members.Count.ToString();
    public bool HasMembersCount => Members.Count > 0;
    public bool ShowDefaultBotPicker => string.Equals(SelectedReplyModeKind, "bot", StringComparison.Ordinal) && DefaultBotOptions.Count > 0;

    public string TeamTabLabel => PluginText.Get("团队", "Team");
    public string FilesTabLabel => PluginText.Get("文件", "Files");
    public string SettingsTabLabel => PluginText.Get("设置", "Settings");
    public string FilesEmptyTitle => PluginText.Get("暂无变更文件", "No modified files yet");
    public string FilesEmptyDescription => PluginText.Get("成员 Bot 修改或新建文件后会聚合在此处", "Files created or modified by member bots appear here.");
    public string PermissionModeLabel => PluginText.Get("权限模式", "Permission");
    public string WorkItemsSectionTitle => PluginText.Get("成员待办事项", "Member work items");
    public string InspectorSubtitle => string.IsNullOrWhiteSpace(InspectorAgentName)
        ? PluginText.Get("原地过程检视", "Inline process trace")
        : PluginText.Get($"{InspectorAgentName} · 原地过程检视", $"{InspectorAgentName} · Inline trace");
    public string InspectorEmptyTitle => PluginText.Get("暂无实时工具轨迹", "No live tool steps yet");
    public string InspectorEmptyDescription => PluginText.Get("当该 Bot 在本话题中执行思考或工具调用时，步骤会实时展示在这里", "Thinking and tool steps appear here once this bot runs in this room.");
    public string InspectorOpenFullLabel => PluginText.Get("独立打开完整会话", "Open full session");
    public string InspectorMentionLabel => PluginText.Get($"在群里 @{InspectorBotName}", $"Mention @{InspectorBotName}");
    public string InspectorBackTooltip => PluginText.Get("返回团队面板", "Back to team panel");

    public string TabKey
    {
        get => Tab switch
        {
            BotGroupRightTab.Files => "files",
            BotGroupRightTab.Settings => "settings",
            _ => "team",
        };
        set => Tab = value switch
        {
            "files" => BotGroupRightTab.Files,
            "settings" => BotGroupRightTab.Settings,
            _ => BotGroupRightTab.Team,
        };
    }

    public void HandleOpenRequest(OpenBotGroupRightPanelRequested request)
    {
        if (!string.IsNullOrWhiteSpace(request.InspectBotId))
        {
            OpenInlineInspector(request.InspectBotId!, request.InspectChatId);
            return;
        }
        if (request.Tab is { } targetTab)
        {
            IsInspectingMember = false;
            _inspectBotId = null;
            _inspectChatId = null;
            Tab = targetTab;
        }
    }

    public void OpenInlineInspector(string botId, string? chatId = null)
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        var roomMember = group.GetRoomMembers(_groups.CurrentThreadId)
            .FirstOrDefault(m => string.Equals(m.BotId, botId, StringComparison.Ordinal));
        _inspectBotId = botId;
        _inspectChatId = !string.IsNullOrWhiteSpace(chatId) ? chatId : roomMember?.ChatId;
        CanOpenFullInspectorSession = !string.IsNullOrWhiteSpace(_inspectChatId);

        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        InspectorBotName = bot?.Name ?? botId;
        InspectorAgentName = bot is not null ? (_catalog.Find(bot.AgentId)?.Name ?? bot.AgentId) : "";
        InspectorAvatar = bot is not null
            ? BotGroupUiHelpers.BuildBotAvatar(bot.Id, bot.Name, bot.Color, bot.Icon, bot.Image, _icons)
            : null;
        OnPropertyChanged(nameof(InspectorSubtitle));
        OnPropertyChanged(nameof(InspectorMentionLabel));

        foreach (var m in Members)
        {
            m.IsInspectSelected = string.Equals(m.BotId, botId, StringComparison.Ordinal);
        }

        IsInspectingMember = true;
        RefreshInspectorSteps();
    }

    [RelayCommand]
    private void CloseInspector()
    {
        IsInspectingMember = false;
        _inspectBotId = null;
        _inspectChatId = null;
        foreach (var m in Members)
        {
            m.IsInspectSelected = false;
        }
    }

    [RelayCommand]
    private void RefreshInspector() => RefreshInspectorSteps();

    [RelayCommand]
    private void OpenFullInspectorSession()
    {
        if (!string.IsNullOrWhiteSpace(_inspectBotId) && !string.IsNullOrWhiteSpace(_inspectChatId))
        {
            _groups.OpenMemberSessionInspector(_inspectBotId!, _inspectChatId!);
        }
    }

    [RelayCommand]
    private void MentionInspectedBot()
    {
        if (!string.IsNullOrWhiteSpace(_inspectBotId))
        {
            WeakReferenceMessenger.Default.Send(new InsertBotGroupMentionRequested(_inspectBotId!));
        }
    }

    private void RefreshInspectorSteps()
    {
        if (_groups.CurrentGroup is not { } group || string.IsNullOrWhiteSpace(_inspectBotId))
        {
            if (InspectorSteps.Count > 0) InspectorSteps.Clear();
            HasInspectorSteps = false;
            HasNoInspectorSteps = true;
            return;
        }
        var rawSteps = _groups.GetMemberTraceSteps(group.Id, _groups.CurrentThreadId, _inspectBotId!);
        // Skip tearing down and recreating the entire ItemsControl when the trace steps have not changed.
        if (rawSteps.Count == InspectorSteps.Count)
        {
            var identical = true;
            for (var i = 0; i < rawSteps.Count; i++)
            {
                var cur = InspectorSteps[i].Step;
                var next = rawSteps[i];
                if (!Equals(cur, next))
                {
                    identical = false;
                    break;
                }
            }
            if (identical)
            {
                HasInspectorSteps = InspectorSteps.Count > 0;
                HasNoInspectorSteps = !HasInspectorSteps;
                return;
            }
        }
        InspectorSteps.Clear();
        foreach (var step in rawSteps)
        {
            InspectorSteps.Add(new BotGroupTraceStepViewModel(step));
        }
        HasInspectorSteps = InspectorSteps.Count > 0;
        HasNoInspectorSteps = !HasInspectorSteps;
    }

    partial void OnSelectedReplyModeKindChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group)
        {
            return;
        }
        var mode = value switch
        {
            "all" => new BotGroupReplyMode { Kind = BotGroupReplyModeKind.All },
            "bot" => new BotGroupReplyMode
            {
                Kind = BotGroupReplyModeKind.Bot,
                BotId = !string.IsNullOrWhiteSpace(SelectedDefaultBotId)
                    ? SelectedDefaultBotId
                    : group.Members.FirstOrDefault()?.BotId,
            },
            _ => new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions },
        };
        _ = _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, ReplyMode: mode));
    }

    partial void OnSelectedDefaultBotIdChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group || string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        if (group.ReplyMode.Kind != BotGroupReplyModeKind.Bot
            || string.Equals(group.ReplyMode.BotId, value, StringComparison.Ordinal))
        {
            return;
        }
        _ = _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
            group.Id,
            group.Revision,
            ReplyMode: new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Bot, BotId = value }));
    }

    partial void OnSelectedMaxHopsKeyChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group)
        {
            return;
        }
        if (!int.TryParse(value, out var hops) || hops <= 0 || hops == group.MaxHops)
        {
            return;
        }
        _ = _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, MaxHops: Math.Clamp(hops, 1, 30)));
    }

    partial void OnSelectedPermissionModeKeyChanged(string value)
    {
        if (_hydrating || _groups.CurrentGroup is not { } group)
        {
            return;
        }
        var next = string.Equals(value, "default", StringComparison.Ordinal) ? null : BotGroupPermissionModes.Normalize(value);
        var current = BotGroupPermissionModes.Normalize(group.PermissionMode);
        if (string.Equals(next, current, StringComparison.Ordinal))
        {
            return;
        }
        _ = _groups.SetPermissionModeAsync(group.Id, next);
    }

    private void BuildStaticOptions()
    {
        ReplyModeOptions.Clear();
        ReplyModeOptions.Add(new SelectOption("mentions", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeMentions)));
        ReplyModeOptions.Add(new SelectOption("all", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeAll)));
        ReplyModeOptions.Add(new SelectOption("bot", AppLangResources.Get(AppLangResourceKind.BotGroupReplyModeBot)));

        PermissionModeOptions.Clear();
        PermissionModeOptions.Add(new SelectOption("default", PluginText.Get("默认（跟随各 Bot）", "Default (per bot)")));
        PermissionModeOptions.Add(new SelectOption(BotGroupPermissionModes.Auto, PluginText.Get("自动批准", "Auto-approve")));
        PermissionModeOptions.Add(new SelectOption(BotGroupPermissionModes.AcceptEdits, PluginText.Get("自动接受编辑", "Accept edits")));
        PermissionModeOptions.Add(new SelectOption(BotGroupPermissionModes.Ask, PluginText.Get("每次询问", "Ask every time")));
        PermissionModeOptions.Add(new SelectOption(BotGroupPermissionModes.ReadOnly, PluginText.Get("只读规划", "Read-only / Plan")));

        RebuildMaxHopsOptions(_groups.CurrentGroup?.MaxHops ?? BotGroupDefinition.DefaultMaxHops);
    }

    private void RebuildMaxHopsOptions(int currentHops)
    {
        var clamped = Math.Clamp(currentHops, 1, 30);
        var values = DefaultHopPresets.ToList();
        if (!values.Contains(clamped))
        {
            values.Add(clamped);
            values.Sort();
        }
        MaxHopsOptions.Clear();
        foreach (var h in values)
        {
            MaxHopsOptions.Add(new SelectOption(h.ToString(), AppLangResources.Format(AppLangResourceKind.BotGroupHopsOption, h)));
        }
    }

    public void Refresh()
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            _lastGroupId = null;
            _lastThreadId = null;
            _lastGroupRevision = -1;
            HasGroup = false;
            IsInspectingMember = false;
            _inspectBotId = null;
            _inspectChatId = null;
            GroupName = "";
            MemberCountText = "";
            GroupAvatars.Clear();
            Members.Clear();
            _membersShown = null;
            WorkItems.Clear();
            _allImpactedFiles.Clear();
            FileBotFilters.Clear();
            FilteredImpactedFiles.Clear();
            InspectorSteps.Clear();
            ImpactedFileCount = 0;
            HasWorkItems = false;
            NeedsCount = 0;
            OnPropertyChanged(nameof(MemberCountShortText));
            OnPropertyChanged(nameof(HasMembersCount));
            return;
        }

        var threadId = _groups.CurrentThreadId;
        var switchedRoom = !string.Equals(_lastGroupId, group.Id, StringComparison.Ordinal)
            || !string.Equals(_lastThreadId, threadId, StringComparison.Ordinal);
        _lastGroupId = group.Id;
        _lastThreadId = threadId;
        _lastGroupRevision = group.Revision;

        if (switchedRoom)
        {
            _fileFilterBotId = null;
            if (IsInspectingMember)
            {
                IsInspectingMember = false;
                _inspectBotId = null;
                _inspectChatId = null;
            }
        }

        _hydrating = true;
        try
        {
            HasGroup = true;
            GroupName = group.Name;
            MemberCountText = AppLangResources.Format(AppLangResourceKind.BotGroupMemberCount, group.Members.Count);

            var avatars = BotGroupUiHelpers.BuildAvatarCluster(group, _bots, _icons, 4);
            GroupAvatars.Clear();
            foreach (var tile in avatars)
            {
                GroupAvatars.Add(tile);
            }
            HasSingleAvatar = avatars.Count == 1;
            HasMultiAvatar = avatars.Count > 1;
            SingleAvatar = avatars.Count > 0 ? avatars[0] : null;

            RebuildMembers(group, threadId);

            RebuildMaxHopsOptions(group.MaxHops);
            SelectedReplyModeKind = group.ReplyMode.Kind switch
            {
                BotGroupReplyModeKind.All => "all",
                BotGroupReplyModeKind.Bot => "bot",
                _ => "mentions",
            };
            SelectedDefaultBotId = !string.IsNullOrWhiteSpace(group.ReplyMode.BotId)
                && Members.Any(b => string.Equals(b.BotId, group.ReplyMode.BotId, StringComparison.Ordinal))
                    ? group.ReplyMode.BotId!
                    : (Members.FirstOrDefault()?.BotId ?? "");
            SelectedMaxHopsKey = Math.Clamp(group.MaxHops, 1, 30).ToString();
            SelectedPermissionModeKey = BotGroupPermissionModes.Normalize(group.PermissionMode) ?? "default";

            RebuildWorkItems(group);
            RebuildImpactedFiles(group.Id, threadId);
            if (IsInspectingMember)
            {
                RefreshInspectorSteps();
            }
            OnPropertyChanged(nameof(ShowDefaultBotPicker));
            OnPropertyChanged(nameof(MemberCountShortText));
            OnPropertyChanged(nameof(HasMembersCount));
        }
        finally
        {
            _hydrating = false;
        }
    }

    private void RefreshLiveTeamAndFiles(BotGroupDefinition group, string? threadId)
    {
        RebuildMembers(group, threadId);
        RebuildImpactedFiles(group.Id, threadId);
        if (IsInspectingMember)
        {
            RefreshInspectorSteps();
        }
    }

    private void RebuildMembers(BotGroupDefinition group, string? threadId)
    {
        var roomMembers = group.GetRoomMembers(threadId);
        var canRemove = group.Members.Count > 1;
        var rows = new List<(BotDefinition Bot, BotGroupMember Member, string AgentName, BotGroupMemberLiveActivity? Activity)>(roomMembers.Count);
        var shown = new System.Text.StringBuilder().Append(canRemove).Append('\u001f');
        foreach (var member in roomMembers)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            if (bot is null)
            {
                continue;
            }
            var agentName = _catalog.Find(bot.AgentId)?.Name ?? bot.AgentId;
            var activity = _groups.GetMemberLiveActivity(group.Id, threadId, bot.Id);
            rows.Add((bot, member, agentName, activity));
            BotGroupUiHelpers.AppendMemberKey(shown, bot, agentName, member.ChatId, activity);
        }
        // Most changes of the transcript leave every member as it was.
        var key = shown.ToString();
        if (string.Equals(key, _membersShown, StringComparison.Ordinal))
        {
            return;
        }
        _membersShown = key;

        Members.Clear();
        DefaultBotOptions.Clear();
        foreach (var (bot, member, agentName, activity) in rows)
        {
            var avatar = BotGroupUiHelpers.BuildBotAvatar(bot.Id, bot.Name, bot.Color, bot.Icon, bot.Image, _icons);
            var vm = new BotGroupRightMemberViewModel(
                bot,
                avatar,
                agentName,
                member.ChatId,
                canRemove,
                activity,
                MentionMember,
                OpenInlineInspector,
                JumpToBot,
                RemoveMemberAsync)
            {
                IsInspectSelected = IsInspectingMember && string.Equals(_inspectBotId, bot.Id, StringComparison.Ordinal),
            };
            Members.Add(vm);
            DefaultBotOptions.Add(new SelectOption(bot.Id, bot.Name));
        }
    }

    private void RebuildWorkItems(BotGroupDefinition group)
    {
        WorkItems.Clear();
        var memberBots = group.Members
            .Select(m => _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, m.BotId, StringComparison.Ordinal)))
            .Where(b => b is not null)
            .Cast<BotDefinition>()
            .ToList();

        var aggregated = memberBots
            .SelectMany(b => b.Items
                .Where(i => i.Status != BotWorkItemStatus.Canceled)
                .Select(i => (Bot: b, Item: i)))
            .OrderBy(pair => pair.Item.Status == BotWorkItemStatus.NeedsYou ? 0 : 1)
            .ThenByDescending(pair => pair.Item.Number)
            .ToList();

        var needs = 0;
        foreach (var (bot, item) in aggregated)
        {
            if (item.Status == BotWorkItemStatus.NeedsYou)
            {
                needs++;
            }
            WorkItems.Add(new BotGroupWorkItemCardViewModel(
                bot,
                item,
                (botId, itemId, chosen) => _bots.ResolveWorkItem(botId, itemId, chosen)));
        }
        HasWorkItems = WorkItems.Count > 0;
        NeedsCount = needs;
    }

    private void RebuildImpactedFiles(string groupId, string? threadId)
    {
        var files = _groups.GetImpactedFiles(groupId, threadId);
        // Avoid tearing down FileBotFilters and FilteredImpactedFiles when the file list is unchanged.
        if (files.Count == _allImpactedFiles.Count)
        {
            var identical = true;
            for (var i = 0; i < files.Count; i++)
            {
                if (!Equals(files[i], _allImpactedFiles[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical) return;
        }
        _allImpactedFiles.Clear();
        _allImpactedFiles.AddRange(files);
        ImpactedFileCount = _allImpactedFiles.Count;

        if (_fileFilterBotId is not null && !_allImpactedFiles.Any(f => string.Equals(f.BotId, _fileFilterBotId, StringComparison.Ordinal)))
        {
            _fileFilterBotId = null;
        }

        FileBotFilters.Clear();
        if (_allImpactedFiles.Count > 0)
        {
            FileBotFilters.Add(new BotGroupFileFilterChipViewModel(
                null,
                PluginText.Get($"全部 ({_allImpactedFiles.Count})", $"All ({_allImpactedFiles.Count})"),
                _fileFilterBotId is null,
                SelectFileBotFilter));

            var seenBots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in _allImpactedFiles)
            {
                if (seenBots.Add(file.BotId))
                {
                    FileBotFilters.Add(new BotGroupFileFilterChipViewModel(
                        file.BotId,
                        file.BotName,
                        string.Equals(_fileFilterBotId, file.BotId, StringComparison.Ordinal),
                        SelectFileBotFilter));
                }
            }
        }

        ApplyFileFilter();
    }

    private void SelectFileBotFilter(string? botId)
    {
        _fileFilterBotId = botId;
        foreach (var chip in FileBotFilters)
        {
            chip.IsSelected = string.Equals(chip.BotId, botId, StringComparison.Ordinal);
        }
        ApplyFileFilter();
    }

    private void ApplyFileFilter()
    {
        FilteredImpactedFiles.Clear();
        foreach (var file in _allImpactedFiles)
        {
            if (_fileFilterBotId is not null && !string.Equals(file.BotId, _fileFilterBotId, StringComparison.Ordinal))
            {
                continue;
            }
            FilteredImpactedFiles.Add(new BotGroupImpactedFileItemViewModel(file, OpenMemberImpactedFile));
        }
    }

    private void OpenMemberImpactedFile(string botId, string chatId, string filePath)
    {
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            var candidate = filePath.Trim();
            string? fullPath = null;
            if (Path.IsPathRooted(candidate))
            {
                fullPath = candidate;
            }
            else if (_bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal)) is { } bot)
            {
                var backing = _bots.GetBackingProject(bot);
                if (!string.IsNullOrWhiteSpace(backing.Path))
                {
                    fullPath = Path.Combine(backing.Path, candidate);
                }
            }

            if (!string.IsNullOrWhiteSpace(fullPath) && File.Exists(fullPath) && _bots.OpenFile(botId, fullPath) is not null)
            {
                return;
            }
        }

        if (!string.IsNullOrWhiteSpace(chatId))
        {
            OpenInlineInspector(botId, chatId);
        }
    }

    private void MentionMember(string botId) =>
        WeakReferenceMessenger.Default.Send(new InsertBotGroupMentionRequested(botId));

    private void JumpToBot(string botId) => _bots.SelectBot(botId);

    private async Task RemoveMemberAsync(string botId)
    {
        var group = _groups.CurrentGroup;
        if (group is null || group.Members.Count <= 1)
        {
            return;
        }
        var nextBotIds = group.Members
            .Select(m => m.BotId)
            .Where(id => !string.Equals(id, botId, StringComparison.Ordinal))
            .ToList();
        if (nextBotIds.Count == 0)
        {
            return;
        }
        await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, BotIds: nextBotIds));
    }

    [RelayCommand]
    private async Task ManageMembersAsync()
    {
        var group = _groups.CurrentGroup;
        if (group is null)
        {
            return;
        }
        var result = await _dialogs.AskEditBotGroupAsync(group, _bots.Bots);
        if (result is null)
        {
            return;
        }
        await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(
            group.Id,
            group.Revision,
            result.Name,
            result.BotIds,
            result.ReplyMode,
            result.MaxHops,
            result.WorkingDirectory,
            UpdateWorkingDirectory: true));
    }

    [RelayCommand]
    private async Task CreateThreadAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        await _groups.CreateThreadAsync(group.Id);
    }

    [RelayCommand]
    private async Task RenameGroupAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.BotGroupRenameTitle),
            AppLangResources.Get(AppLangResourceKind.BotGroupDialogNameLabel),
            group.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            await _groups.UpdateGroupAsync(new UpdateBotGroupRequest(group.Id, group.Revision, Name: name));
        }
    }

    [RelayCommand]
    private async Task DeleteGroupAsync()
    {
        if (_groups.CurrentGroup is not { } group)
        {
            return;
        }
        var ok = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.BotGroupDeleteConfirmTitle, group.Name),
            AppLangResources.Get(AppLangResourceKind.BotGroupDeleteConfirmBody),
            AppLangResources.Get(AppLangResourceKind.BotGroupMenuDelete),
            isDanger: true);
        if (ok)
        {
            await _groups.DeleteGroupAsync(group.Id);
        }
    }
}
