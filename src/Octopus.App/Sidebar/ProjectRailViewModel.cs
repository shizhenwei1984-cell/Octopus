using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Activity;
using Octopus.App.Bots;
using Octopus.App.Bots.Groups;
using Octopus.App.Common;
using Octopus.App.Localization;
using Octopus.App.Plugins.Marketplace;
using Octopus.App.Services;
using Octopus.App.Shell;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using TKCode.Arc.Icons.Lucide;
using TKCode.Arc.Localization;

namespace Octopus.App.Sidebar;

/// <summary>One Bot's avatar shown inside the Bots entry frame on the rail (up to four; overflow is omitted).</summary>
public sealed record BotRailAvatarTile(
    string Id,
    string Name,
    string Initial,
    IBrush Background,
    Bitmap? Image,
    LucideIconKind? IconKind)
{
    public bool HasImage => Image is not null;
    public bool HasIcon => !HasImage && IconKind is not null;
    public bool ShowInitial => !HasImage && IconKind is null;
    public LucideIconKind EffectiveIconKind => IconKind ?? LucideIconKind.Bot;
}

/// <summary>The 54 px column of project squares and group folders, "+" and settings. Squares and folders can be dragged.</summary>
public sealed partial class ProjectRailViewModel : ObservableObject, IDisposable
{
    /// <summary>Maximum number of Bot avatars shown inside the Bots rail frame (2x2 grid); extras are omitted.</summary>
    public const int MaxBotRailAvatars = 4;
    private readonly IProjectService _projects;
    private readonly IItemOpener _opener;
    private readonly IDialogService _dialogs;
    private readonly IFileOpener _files;
    private readonly ISettingsNavigator _navigator;
    private readonly IProjectIconStore? _icons;
    private readonly IItemActivityService? _activity;
    private readonly IAgentCatalog? _catalog;
    private readonly IAgentScanner? _scanner;
    private readonly ISettingsStore? _settings;
    private readonly IAgentAccountService? _accounts;
    private readonly IModelProviderService? _providers;
    private readonly DeviceSwitcherViewModel? _devices;
    private readonly IBotService? _bots;
    private readonly IBotGroupService? _botGroups;
    private readonly PluginMarketplaceViewModel? _marketplace;
    /// <summary>The open group as the rail last showed it; null before the first build and when all are closed.</summary>
    private string? _shownExpanded;
    private bool _built;
    private string _agentMenuSignature = "";

    public ProjectRailViewModel(
        IProjectService projects,
        IItemOpener opener,
        IDialogService dialogs,
        IFileOpener files,
        ISettingsNavigator navigator,
        IProjectIconStore? icons = null,
        IItemActivityService? activity = null,
        IAgentCatalog? catalog = null,
        IAgentScanner? scanner = null,
        ISettingsStore? settings = null,
        IAgentAccountService? accounts = null,
        DeviceSwitcherViewModel? devices = null,
        IBotService? bots = null,
        IBotGroupService? botGroups = null,
        IModelProviderService? providers = null,
        PluginMarketplaceViewModel? marketplace = null)
    {
        _icons = icons;
        _activity = activity;
        _catalog = catalog;
        _scanner = scanner;
        _settings = settings;
        _accounts = accounts;
        _providers = providers;
        _devices = devices;
        _bots = bots;
        _botGroups = botGroups;
        _marketplace = marketplace;
        _projects = projects;
        _opener = opener;
        _dialogs = dialogs;
        _files = files;
        _navigator = navigator;
        _projects.Changed += OnProjectsChanged;
        _accounts?.Changed += OnRebuildEvent;
        _providers?.Changed += OnRebuildEvent;
        _settings?.Changed += OnSettingsChangedEvent;
        _scanner?.Changed += OnRebuildEvent;
        _bots?.Changed += OnBotsChanged;
        _botGroups?.Changed += OnBotGroupsChanged;
        if (_marketplace is not null)
        {
            _marketplace.ActiveChanged += OnMarketplaceActiveChanged;
            _marketplace.PropertyChanged += OnMarketplacePropertyChanged;
        }
        ArcLanguage.Changed += OnLanguageChanged;
        _activity?.Changed += OnActivityChanged;
        IsPluginMarketplacePinned = _settings?.Current.Sidebar.IsPluginMarketplacePinned ?? false;
        IsPluginMarketplaceMode = _marketplace?.IsActive ?? false;
        Rebuild();
        RefreshBotState();
    }

    private void OnRebuildEvent(object? sender, EventArgs e) => UiContext.Run(Rebuild);
    private void OnSettingsChangedEvent(object? sender, EventArgs e) => UiContext.Run(OnSettingsChanged);
    private void OnBotsChanged(object? sender, BotChangedEventArgs e) => UiContext.Run(() => RefreshBotState(e.Kind));
    private void OnBotGroupsChanged(object? sender, BotGroupChangedEventArgs e)
    {
        if (e.Kind == BotGroupChangeKind.Messages)
        {
            return;
        }
        UiContext.Run(RefreshBotBadges);
    }

    private void OnActivityChanged(object? sender, string itemId)
    {
        if (_projects.FindProjectOf(itemId) is { } project)
        {
            ShowWork(project);
            return;
        }
        if (_bots is not null && IsBotChatItem(itemId))
        {
            RefreshBotBadges();
        }
    }

    private bool IsBotChatItem(string itemId)
    {
        if (_bots is null || string.IsNullOrEmpty(itemId)) return false;
        foreach (var bot in _bots.Bots)
        {
            foreach (var chat in bot.Chats)
            {
                if (string.Equals(chat.Id, itemId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private void OnLanguageChanged(object? sender, LanguageChangedEventArgs e) => UiContext.Run(() =>
    {
        Rebuild();
        OnPropertyChanged(nameof(MarketplacePinTooltip));
        OnPropertyChanged(nameof(OverflowTooltip));
    });

    private void OnMarketplaceActiveChanged(object? sender, EventArgs e) => UiContext.Run(() =>
    {
        IsPluginMarketplaceMode = _marketplace?.IsActive ?? false;
        UpdateCurrentRings();
    });

    private void OnMarketplacePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PluginMarketplaceViewModel.HasUpgradable) or nameof(PluginMarketplaceViewModel.UpgradableBadgeText))
        {
            UiContext.Run(() =>
            {
                OnPropertyChanged(nameof(HasMarketplaceUpgrades));
                OnPropertyChanged(nameof(MarketplaceUpgradeBadgeText));
                OnPropertyChanged(nameof(ShowOverflowBadgeDot));
                OnPropertyChanged(nameof(ShowOverflowHiddenCount));
            });
        }
    }

    private void OnSettingsChanged()
    {
        if (_settings is not null)
        {
            var pinned = _settings.Current.Sidebar.IsPluginMarketplacePinned;
            if (IsPluginMarketplacePinned != pinned)
            {
                IsPluginMarketplacePinned = pinned;
            }
        }
        var signature = AgentMenuSignature();
        if (string.Equals(signature, _agentMenuSignature, StringComparison.Ordinal))
        {
            return;
        }
        Rebuild();
    }

    private string AgentMenuSignature() =>
        _settings is null
            ? ""
            : string.Join("|", _settings.Current.Agents.Profiles
                .OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => $"{p.Key}:{p.Value.Enabled}:{p.Value.DefaultAccountId}:{p.Value.DefaultBackend}"));

    public void Dispose()
    {
        _projects.Changed -= OnProjectsChanged;
        _accounts?.Changed -= OnRebuildEvent;
        _providers?.Changed -= OnRebuildEvent;
        _settings?.Changed -= OnSettingsChangedEvent;
        _scanner?.Changed -= OnRebuildEvent;
        _bots?.Changed -= OnBotsChanged;
        _botGroups?.Changed -= OnBotGroupsChanged;
        if (_marketplace is not null)
        {
            _marketplace.ActiveChanged -= OnMarketplaceActiveChanged;
            _marketplace.PropertyChanged -= OnMarketplacePropertyChanged;
        }
        _activity?.Changed -= OnActivityChanged;
        ArcLanguage.Changed -= OnLanguageChanged;
    }

    /// <summary>Device switcher bound to the top circular badge on the rail (Option B).</summary>
    public DeviceSwitcherViewModel? Devices => _devices;

    public bool HasDeviceSwitcher => _devices is not null;

    public bool HasBots => _bots is not null;

    /// <summary>Up to <see cref="MaxBotRailAvatars"/> Bot avatars shown in the rail's Bots frame; overflow is omitted.</summary>
    public ObservableCollection<BotRailAvatarTile> BotAvatars { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBotEntryActive), nameof(ShowEmptyBotDashedFrame), nameof(ShowBotIdleFrame), nameof(BotChipOpacity))]
    public partial bool IsBotMode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowBotEntryActive),
        nameof(ShowEmptyBotDashedFrame),
        nameof(ShowBotIdleFrame),
        nameof(BotChipOpacity),
        nameof(ShowPinnedMarketplace),
        nameof(ShowMarketplaceInOverflow),
        nameof(ShowOverflowDock),
        nameof(ShowOverflowSeparator),
        nameof(ShowOverflowBadgeDot),
        nameof(ShowOverflowHiddenCount))]
    public partial bool IsPluginMarketplaceMode { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(ShowPinnedMarketplace),
        nameof(ShowMarketplaceInOverflow),
        nameof(ShowOverflowDock),
        nameof(ShowOverflowSeparator),
        nameof(ShowOverflowBadgeDot),
        nameof(ShowOverflowHiddenCount),
        nameof(MarketplacePinTooltip))]
    public partial bool IsPluginMarketplacePinned { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverflowBadgeDot), nameof(ShowOverflowHiddenCount))]
    public partial bool IsOverflowOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasHiddenProjects),
        nameof(HiddenCountBadgeText),
        nameof(ShowOverflowDock),
        nameof(ShowOverflowSeparator),
        nameof(ShowOverflowHiddenCount),
        nameof(OverflowTooltip))]
    public partial int HiddenProjectCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverflowBadgeDot), nameof(ShowOverflowHiddenCount), nameof(ShowHiddenWorking))]
    public partial bool HasHiddenAttention { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHiddenWorking))]
    public partial bool IsAnyHiddenWorking { get; private set; }

    public bool ShowBotEntryActive => IsBotMode && !IsPluginMarketplaceMode;
    public bool HasHiddenProjects => HiddenProjectCount > 0;
    public string HiddenCountBadgeText => HiddenProjectCount > 9 ? "9+" : HiddenProjectCount.ToString();
    public bool ShowHiddenWorking => !IsOverflowOpen && !HasHiddenAttention && IsAnyHiddenWorking;

    /// <summary>Scheme D: Plugin Marketplace sits permanently above Settings when pinned or currently active.</summary>
    public bool ShowPinnedMarketplace => IsPluginMarketplacePinned || IsPluginMarketplaceMode;
    /// <summary>Scheme D: Otherwise Plugin Marketplace lives inside the bottom-left "..." hover drawer.</summary>
    public bool ShowMarketplaceInOverflow => !ShowPinnedMarketplace;
    /// <summary>Show the "..." overflow trigger whenever there are hidden projects or an unpinned Plugin Marketplace.</summary>
    public bool ShowOverflowDock => HasHiddenProjects || ShowMarketplaceInOverflow;
    public bool ShowOverflowSeparator => HasHiddenProjects && ShowMarketplaceInOverflow;
    public bool HasMarketplaceUpgrades => _marketplace?.HasUpgradable == true;
    public string MarketplaceUpgradeBadgeText => _marketplace?.UpgradableBadgeText ?? "";
    public bool ShowOverflowBadgeDot => !IsOverflowOpen && (HasHiddenAttention || (ShowMarketplaceInOverflow && HasMarketplaceUpgrades));
    public bool ShowOverflowHiddenCount => !IsOverflowOpen && HasHiddenProjects && !ShowOverflowBadgeDot && !ShowHiddenWorking;
    public string MarketplacePinTooltip => AppLangResources.Get(
        IsPluginMarketplacePinned ? AppLangResourceKind.UnpinPluginMarketplace : AppLangResourceKind.PinPluginMarketplace);
    public string OverflowTooltip => HasHiddenProjects
        ? Plugins.PluginText.Get($"更多（{HiddenProjectCount} 个隐藏项目）", $"More ({HiddenProjectCount} hidden)")
        : AppLangResources.Get(AppLangResourceKind.RailOverflowMore);

    /// <summary>Hidden project squares on the current device, revealed inside the bottom-left "..." drawer.</summary>
    public ObservableCollection<ProjectChipViewModel> HiddenChips { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAnyBot), nameof(ShowEmptyBotFrame), nameof(ShowEmptyBotDashedFrame), nameof(ShowBotIdleFrame), nameof(ShowSingleBotAvatar), nameof(ShowBotAvatarGrid), nameof(BotChipOpacity))]
    public partial int VisibleBotAvatarCount { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BotChipOpacity))]
    public partial BotRailAvatarTile? SingleBotAvatar { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBotAttention), nameof(BotAttentionBadgeText), nameof(ShowBotWorking))]
    public partial int BotAttentionCount { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowBotWorking))]
    public partial bool IsAnyBotWorking { get; private set; }

    public bool HasAnyBot => VisibleBotAvatarCount > 0;
    public bool ShowEmptyBotFrame => VisibleBotAvatarCount == 0;
    public bool ShowEmptyBotDashedFrame => !ShowBotEntryActive && ShowEmptyBotFrame;
    public bool ShowBotIdleFrame => !ShowBotEntryActive && HasAnyBot;
    public bool ShowSingleBotAvatar => VisibleBotAvatarCount == 1;
    public bool ShowBotAvatarGrid => VisibleBotAvatarCount > 1;
    public double BotChipOpacity => ShowEmptyBotFrame || ShowBotEntryActive || (ShowSingleBotAvatar && SingleBotAvatar?.HasImage == true) ? 1 : 0.72;

    public bool HasBotAttention => BotAttentionCount > 0;
    public string BotAttentionBadgeText => BotAttentionCount > 99 ? "99+" : BotAttentionCount.ToString();
    public bool ShowBotWorking => !HasBotAttention && IsAnyBotWorking;

    [RelayCommand]
    private void EnterBotMode()
    {
        IsOverflowOpen = false;
        _marketplace?.SetActive(false);
        _bots?.SetBotMode(true);
    }

    [RelayCommand]
    private void TogglePluginMarketplace()
    {
        IsOverflowOpen = false;
        _marketplace?.Toggle();
    }

    [RelayCommand]
    private void TogglePluginMarketplacePin()
    {
        var next = !IsPluginMarketplacePinned;
        IsPluginMarketplacePinned = next;
        _settings?.Update(s => s.Sidebar.IsPluginMarketplacePinned = next);
        if (!ShowOverflowDock)
        {
            IsOverflowOpen = false;
        }
    }

    [RelayCommand]
    private void ToggleOverflow() => IsOverflowOpen = !IsOverflowOpen;

    private void RefreshBotState(BotChangeKind? kind = null)
    {
        if (_bots is null) return;
        IsBotMode = _bots.IsBotMode;
        if (kind is null or BotChangeKind.Bots)
        {
            RefreshBotAvatars();
        }
        RefreshBotBadges();
        UpdateCurrentRings();
    }

    private void RefreshBotAvatars()
    {
        if (_bots is null) return;
        BotAvatars.Clear();
        foreach (var bot in _bots.Bots.Take(MaxBotRailAvatars))
        {
            BotAvatars.Add(CreateBotAvatarTile(bot));
        }
        SingleBotAvatar = BotAvatars.Count == 1 ? BotAvatars[0] : null;
        VisibleBotAvatarCount = BotAvatars.Count;
    }

    private BotRailAvatarTile CreateBotAvatarTile(BotDefinition bot)
    {
        var image = _icons?.Load(bot.Image);
        IBrush background = image is not null
            ? Brushes.Transparent
            : (Color.TryParse(bot.Color, out var color) ? new SolidColorBrush(color) : Brushes.Gray);
        LucideIconKind? iconKind = !string.IsNullOrWhiteSpace(bot.Icon)
            && Enum.TryParse<LucideIconKind>(bot.Icon.Trim(), ignoreCase: true, out var parsed)
                ? parsed
                : null;
        return new BotRailAvatarTile(bot.Id, bot.Name, InitialOfBot(bot.Name), background, image, iconKind);
    }

    private static string InitialOfBot(string name) =>
        string.IsNullOrWhiteSpace(name) ? "B" : char.ConvertFromUtf32(char.ConvertToUtf32(name.Trim(), 0)).ToUpperInvariant();

    private void RefreshBotBadges()
    {
        if (_bots is null)
        {
            return;
        }
        var botAttention = _bots.TotalNeedsAttentionCount();
        var groupApprovals = _botGroups?.TotalPendingApprovalCount() ?? 0;
        var unreadGroups = _botGroups?.Groups.Count(g => g.IsUnread) ?? 0;
        BotAttentionCount = botAttention + groupApprovals + unreadGroups;
        IsAnyBotWorking = _bots.HasWorkingBots() || (_botGroups?.HasWorkingGroups() ?? false);
    }

    /// <summary>Raised whenever the active project selection on the rail changes so the rail can glide its active indicator.</summary>
    public event EventHandler? ActiveSelectionChanged;

    private void UpdateCurrentRings()
    {
        var current = IsBotMode || IsPluginMarketplaceMode ? null : _projects.Current?.Id;
        foreach (var chip in Chips)
        {
            chip.IsCurrent = chip.Id == current;
        }
        foreach (var group in Entries.OfType<ProjectGroupViewModel>())
        {
            group.RefreshCurrent();
        }
        ActiveSelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Every project's square on the currently selected device, in or out of a group.</summary>
    public ObservableCollection<ProjectChipViewModel> Chips { get; } = [];

    /// <summary>What the rail shows, top to bottom: the squares of projects in no group, then the groups.</summary>
    public ObservableCollection<object> Entries { get; } = [];

    /// <summary>The colors a group can take, as the group menu offers them (name, value).</summary>
    public static IReadOnlyList<(AppLangResourceKind Name, string Value)> GroupColors { get; } =
    [
        (AppLangResourceKind.ColorIndigo, ProjectService.Palette[0]),
        (AppLangResourceKind.ColorSky, ProjectService.Palette[1]),
        (AppLangResourceKind.ColorEmerald, ProjectService.Palette[2]),
        (AppLangResourceKind.ColorAmber, ProjectService.Palette[3]),
        (AppLangResourceKind.ColorRed, ProjectService.Palette[4]),
        (AppLangResourceKind.ColorPink, ProjectService.Palette[5]),
        (AppLangResourceKind.ColorViolet, ProjectService.Palette[6]),
        (AppLangResourceKind.ColorTeal, ProjectService.Palette[7]),
    ];

    private void OnProjectsChanged(object? sender, ProjectChangedEventArgs e)
    {
        if (e.Kind is ProjectChangeKind.Projects or ProjectChangeKind.Groups or ProjectChangeKind.ProjectAccounts or ProjectChangeKind.Device)
        {
            Rebuild();
        }
        else if (e.Kind == ProjectChangeKind.CurrentProject)
        {
            // Another project was chosen: only the rings move. The squares and folders stay as they are.
            UpdateCurrentRings();
        }
        else if (e.Kind == ProjectChangeKind.GroupExpanded)
        {
            // In place: the folder views stay and play the change, and the folder that was clicked keeps the focus.
            foreach (var group in Entries.OfType<ProjectGroupViewModel>())
            {
                group.IsExpanded = group.Id == _projects.ExpandedGroupId;
            }
            _shownExpanded = _projects.ExpandedGroupId;
        }
        else if (e.Kind == ProjectChangeKind.Items && e.Project is { } project && e.Item?.Kind != ProjectItemKind.File)
        {
            // A working agent's tab was closed (or one was added).
            ShowWork(project);
        }
    }

    /// <summary>Latest polite screen-reader announcement for project activity changes or keyboard reordering.</summary>
    [ObservableProperty] public partial string LiveAnnouncement { get; private set; } = "";

    public event EventHandler<string>? AccessibilityAnnouncementRequested;

    private void Announce(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        LiveAnnouncement = message;
        AccessibilityAnnouncementRequested?.Invoke(this, message);
    }

    /// <summary>True while any terminal or agent of the project is working on a turn.</summary>
    private bool IsWorking(Project project) =>
        _activity is not null && project.Items.Any(i => _activity.Of(i.Id) == ItemActivity.Working);

    /// <summary>True while any terminal or agent of the project waits for the user.</summary>
    private bool NeedsInput(Project project) =>
        _activity is not null && project.Items.Any(i => _activity.Of(i.Id) == ItemActivity.Waiting);

    /// <summary>True while any terminal or agent of the project ended a turn with an error.</summary>
    private bool IsError(Project project) =>
        _activity is not null && project.Items.Any(i => _activity.Of(i.Id) == ItemActivity.Error);

    /// <summary>True while an agent or terminal of the project has a finished turn that was not looked at.</summary>
    private bool IsDone(Project project) =>
        _activity is not null && project.Items.Any(i => _activity.Of(i.Id) == ItemActivity.Done);

    /// <summary>Updates the project's loading ring and waiting dot in place, and the ones of the folder it is in.</summary>
    private void ShowWork(Project project)
    {
        if (Chips.FirstOrDefault(c => c.Id == project.Id) is not { } chip)
        {
            return;
        }
        var previousAccessibleName = chip.AccessibleName;
        chip.IsWorking = IsWorking(project);
        chip.NeedsInput = NeedsInput(project);
        chip.HasError = IsError(project);
        chip.IsDone = IsDone(project);
        foreach (var group in Entries.OfType<ProjectGroupViewModel>())
        {
            group.IsWorking = group.Chips.Any(c => c.IsWorking);
            group.NeedsInput = group.Chips.Any(c => c.NeedsInput);
            group.HasError = group.Chips.Any(c => c.HasError);
            group.IsDone = group.Chips.Any(c => c.IsDone);
        }
        RefreshHiddenActivity();
        if (!string.Equals(previousAccessibleName, chip.AccessibleName, StringComparison.Ordinal))
        {
            Announce(chip.AccessibleName);
        }
    }

    private void RefreshHiddenActivity()
    {
        HasHiddenAttention = HiddenChips.Any(c => c.NeedsInput);
        IsAnyHiddenWorking = HiddenChips.Any(c => c.IsWorking);
    }

    private void Rebuild()
    {
        _agentMenuSignature = AgentMenuSignature();
        var current = IsBotMode || IsPluginMarketplaceMode ? null : _projects.Current?.Id;
        var activeDeviceKey = _projects.ActiveDeviceKey;
        var (activeKind, activeTarget) = DeviceKeys.Parse(activeDeviceKey);
        var scopedGroups = _projects.Groups
            .Where(g => activeKind == ProjectLocationKind.Remote
                ? string.Equals(g.RemoteHost, activeTarget, StringComparison.Ordinal)
                : g.RemoteHost is null)
            .ToList();
        var choices = scopedGroups.Select(g => new GroupChoice(g.Id, g.Name)).ToList();
        var members = scopedGroups.ToDictionary(g => g.Id, _ => new List<ProjectChipViewModel>());
        var ungrouped = new List<ProjectChipViewModel>();
        Chips.Clear();
        Entries.Clear();
        HiddenChips.Clear();
        foreach (var project in _projects.Projects)
        {
            if (!DeviceKeys.Matches(project, activeDeviceKey))
            {
                continue;
            }
            var chip = new ProjectChipViewModel(
                project, project.Id == current, Select, Rename, Reveal, RemoveAsync, ChangeIconAsync, _icons?.Load(project.Image),
                choices, MoveToGroup, NewGroupAsync, BuildAgentAccountMenus(project), SetProjectAgentAccount, ConfigureSandboxAsync, SetProjectHidden,
                MoveProjectUp, MoveProjectDown, relocate: RelocateAsync)
            {
                IsWorking = IsWorking(project),
                NeedsInput = NeedsInput(project),
                HasError = IsError(project),
                IsDone = IsDone(project),
            };
            Chips.Add(chip);
            if (project.IsHidden)
            {
                HiddenChips.Add(chip);
                continue;
            }
            if (project.GroupId is { } groupId && members.TryGetValue(groupId, out var list))
            {
                list.Add(chip);
            }
            else
            {
                ungrouped.Add(chip);
                Entries.Add(chip);
            }
        }
        for (var i = 0; i < ungrouped.Count; i++)
        {
            if (ungrouped[i].IsRemoteHost) continue;
            ungrouped[i].CanMoveUp = i > 0;
            ungrouped[i].CanMoveDown = i < ungrouped.Count - 1;
        }
        foreach (var list in members.Values)
        {
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i].IsRemoteHost) continue;
                list[i].CanMoveUp = i > 0;
                list[i].CanMoveDown = i < list.Count - 1;
            }
        }
        HiddenProjectCount = HiddenChips.Count;
        RefreshHiddenActivity();
        if (!ShowOverflowDock)
        {
            IsOverflowOpen = false;
        }
        var expanded = _projects.ExpandedGroupId;
        var visibleGroups = new List<ProjectGroupViewModel>();
        foreach (var group in scopedGroups)
        {
            if (activeKind != ProjectLocationKind.Remote
                && members[group.Id].Count == 0
                && _projects.Projects.Any(p => p.GroupId == group.Id))
            {
                continue;
            }
            var isExpanded = group.Id == expanded;
            var groupVm = new ProjectGroupViewModel(
                group, isExpanded, members[group.Id], ToggleGroup, RenameGroupAsync, RemoveGroup, SetGroupColor, SetGroupMergeWorkspaces,
                MoveGroupUp, MoveGroupDown)
            {
                // A group that opened or closed with this change (a new group opens as it is made) plays it.
                AnimateOnAttach = _built && isExpanded != (group.Id == _shownExpanded),
                IsWorking = members[group.Id].Any(c => c.IsWorking),
                NeedsInput = members[group.Id].Any(c => c.NeedsInput),
                HasError = members[group.Id].Any(c => c.HasError),
                IsDone = members[group.Id].Any(c => c.IsDone),
            };
            visibleGroups.Add(groupVm);
            Entries.Add(groupVm);
        }
        for (var i = 0; i < visibleGroups.Count; i++)
        {
            if (visibleGroups[i].IsRemoteHost) continue;
            visibleGroups[i].CanMoveUp = i > 0;
            visibleGroups[i].CanMoveDown = i < visibleGroups.Count - 1;
        }
        _shownExpanded = expanded;
        _built = true;
    }

    private void Select(ProjectChipViewModel chip)
    {
        IsOverflowOpen = false;
        _marketplace?.SetActive(false);
        _projects.SetCurrent(chip.Id);
        _bots?.SetBotMode(false);
    }

    private void SetProjectHidden(ProjectChipViewModel chip, bool hidden) => _projects.SetProjectHidden(chip.Id, hidden);

    private void Rename(ProjectChipViewModel chip)
    {
        if (chip.IsRemoteHost)
        {
            return;
        }
        _projects.SetCurrent(chip.Id);
        WeakReferenceMessenger.Default.Send(new RenameProjectRequested(chip.Id));
    }

    private Task RelocateAsync(ProjectChipViewModel chip) => _opener.PickAndRelocateProjectAsync(chip.Id);

    private void Reveal(ProjectChipViewModel chip) => _files.Reveal(chip.Path);

    private async Task RemoveAsync(ProjectChipViewModel chip)
    {
        if (chip.IsRemoteHost)
        {
            return;
        }
        var project = _projects.Projects.FirstOrDefault(p => p.Id == chip.Id);
        if (project is null || ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        var confirmed = await _dialogs.ConfirmAsync(
            AppLangResources.Format(AppLangResourceKind.RemoveProjectTitle, chip.Name),
            AppLangResources.Get(AppLangResourceKind.RemoveProjectBody),
            AppLangResources.Get(AppLangResourceKind.RemoveProject),
            isDanger: true);
        if (confirmed)
        {
            // Closing the items first ends their processes; the dock layout of the project goes with the project.
            var image = project.Image;
            _ = DestroyProjectSandboxesBestEffortAsync(project);
            _projects.RemoveProject(chip.Id);
            _icons?.Delete(image);
        }
    }

    private async Task ChangeIconAsync(ProjectChipViewModel chip)
    {
        if (chip.IsRemoteHost)
        {
            return;
        }
        if (_projects.Projects.FirstOrDefault(p => p.Id == chip.Id) is not { } project || ProjectLocation.IsOnRemoteHost(project))
        {
            return;
        }
        var choice = await _dialogs.AskProjectAppearanceAsync(project);
        if (choice is null)
        {
            return;
        }
        var previous = project.Image;
        _projects.SetProjectAppearance(project.Id, choice.Color, choice.Icon, choice.Image);
        if (previous is not null && previous != choice.Image)
        {
            _icons?.Delete(previous);
        }
    }

    private static async Task DestroyProjectSandboxesBestEffortAsync(Project project)
    {
        try
        {
            if (Composition.AppHost.Services.GetService(typeof(Services.Sandboxes.SandboxLifecycleCoordinator))
                is Services.Sandboxes.SandboxLifecycleCoordinator coordinator)
            {
                await coordinator.OnProjectRemovedAsync(project).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    private async Task ConfigureSandboxAsync(ProjectChipViewModel chip)
    {
        if (_projects.Projects.FirstOrDefault(p => p.Id == chip.Id) is not { } project)
        {
            return;
        }
        var config = await _dialogs.AskProjectSandboxAsync(project);
        if (config is null)
        {
            return;
        }
        _projects.SetProjectSandbox(project.Id, config);
    }

    // ---- groups ----

    private void MoveToGroup(ProjectChipViewModel chip, string? groupId) => _projects.MoveProjectToGroup(chip.Id, groupId);

    private void SetProjectAgentAccount(ProjectChipViewModel chip, ProjectAgentAccountSelection selection)
    {
        if (selection.AccountId is null)
        {
            _projects.SetProjectAgentBackend(chip.Id, selection.AgentId, null);
            return;
        }
        if (AgentBackendRefs.TryParseProvider(selection.AccountId, out _)
            || AgentBackendRefs.TryParseTunnel(selection.AccountId, out _)
            || AgentBackendRefs.TryParseAccount(selection.AccountId, out _))
        {
            _projects.SetProjectAgentBackend(chip.Id, selection.AgentId, selection.AccountId);
            return;
        }
        _projects.SetProjectAgentAccount(chip.Id, selection.AgentId, selection.AccountId);
    }

    private IReadOnlyList<ProjectAgentAccountMenu> BuildAgentAccountMenus(Project project)
    {
        if (_catalog is null || _settings is null)
        {
            return [];
        }

        var isRemoteHost = project.RemoteHost is not null;
        if (isRemoteHost)
        {
            if (_providers is null) return [];
            var remoteMenus = new List<ProjectAgentAccountMenu>();
            foreach (var remoteAgent in Composition.AppHost.Get<Remote.RemoteClientRuntime>().AgentsOf(project.RemoteHost!))
            {
                var def = _catalog.Find(remoteAgent.Id);
                if (def is null || !def.SupportsManagedProviders) continue;
                var tunnelProviders = _providers.ListCompatibleProviders(def, requireRemoteTunnel: true);
                if (tunnelProviders.Count == 0) continue;

                string? currentRef = null;
                project.AgentBackends?.TryGetValue(def.Id, out currentRef);
                var options = new List<ProjectAgentAccountOption>
                {
                    new(null, AppLangResources.Get(AppLangResourceKind.BackendFollowGlobal), string.IsNullOrEmpty(currentRef)),
                };
                foreach (var prov in tunnelProviders)
                {
                    var refVal = AgentBackendRefs.Tunnel(prov.Id);
                    options.Add(new ProjectAgentAccountOption(refVal, $"⚡ {prov.Name}", refVal == currentRef));
                }
                remoteMenus.Add(new ProjectAgentAccountMenu(def.Id, remoteAgent.Name, options));
            }
            return remoteMenus;
        }

        if (!ProjectLocation.IsOnThisComputer(project) || _scanner is null)
        {
            return [];
        }

        var menus = new List<ProjectAgentAccountMenu>();
        var agentSettings = _settings.Current.Agents;
        foreach (var installation in _scanner.Current.Installations)
        {
            var definition = _catalog.Find(installation.AgentId);
            if (definition is null || !agentSettings.ProfileOf(definition.Id).Enabled)
            {
                continue;
            }
            var accounts = definition.Accounts is not null && _accounts is not null
                ? _accounts.GetAccounts(definition)
                : [];
            var compatProviders = definition.SupportsManagedProviders && _providers is not null
                ? _providers.ListCompatibleProviders(definition)
                : [];

            if (accounts.Count < 2 && compatProviders.Count == 0)
            {
                continue;
            }

            var profile = agentSettings.ProfileOf(definition.Id);
            string globalLabel;
            if (!string.IsNullOrWhiteSpace(profile.DefaultBackend)
                && AgentBackendRefs.TryParseProvider(profile.DefaultBackend, out var defaultPid)
                && _providers?.Find(defaultPid) is { Enabled: true } defaultProv)
            {
                globalLabel = defaultProv.Name;
            }
            else if (accounts.Count > 0 && _accounts is not null)
            {
                var globalPreferredId = _accounts.ResolvePreferredAccountId(definition, profile, project: null);
                var globalPreferred = accounts.FirstOrDefault(a => a.Id == globalPreferredId) ?? accounts[0];
                globalLabel = DisplayAccountLabel(globalPreferred);
            }
            else
            {
                globalLabel = AppLangResources.Get(AppLangResourceKind.AgentDefault);
            }

            string? projectBackendOverride = null;
            if (project.AgentBackends is not null && project.AgentBackends.TryGetValue(definition.Id, out var rawBackend) && !string.IsNullOrWhiteSpace(rawBackend))
            {
                projectBackendOverride = rawBackend;
            }
            else if (project.AgentAccounts.TryGetValue(definition.Id, out var projectAccOverride)
                     && !string.IsNullOrWhiteSpace(projectAccOverride)
                     && accounts.Any(a => a.Id == projectAccOverride))
            {
                projectBackendOverride = AgentBackendRefs.Account(projectAccOverride);
            }

            var options = new List<ProjectAgentAccountOption>
            {
                new(null, AppLangResources.Format(AppLangResourceKind.ProjectAccountFollowDefault, globalLabel), string.IsNullOrEmpty(projectBackendOverride)),
            };
            foreach (var account in accounts)
            {
                var accRef = AgentBackendRefs.Account(account.Id);
                var isChecked = projectBackendOverride == accRef;
                // Keep plain account id when no managed providers are present so existing account selections work identically.
                var optValue = compatProviders.Count == 0 ? account.Id : accRef;
                options.Add(new ProjectAgentAccountOption(optValue, DisplayAccountLabel(account), isChecked));
            }
            var firstProvider = true;
            foreach (var prov in compatProviders)
            {
                var provRef = AgentBackendRefs.Provider(prov.Id);
                options.Add(new ProjectAgentAccountOption(
                    provRef,
                    $"{prov.Name} ({ProviderProtocolNames.DisplayLabel(prov.Protocol)})",
                    projectBackendOverride == provRef,
                    SeparatorBefore: firstProvider && accounts.Count > 0));
                firstProvider = false;
            }
            menus.Add(new ProjectAgentAccountMenu(definition.Id, definition.Name, options));
        }
        return menus;
    }

    private static string DisplayAccountLabel(AgentAccountRecord account) =>
        account.IsDefaultOrigin && account.Label == "Default"
            ? AppLangResources.Get(AppLangResourceKind.AccountDefaultName)
            : account.Label;

    private Task NewGroupAsync(ProjectChipViewModel chip) => NewGroupWithAsync([chip.Id]);

    /// <summary>Asks for a name, then makes a group of the projects (it opens); nothing happens when the dialog is dismissed.</summary>
    private async Task NewGroupWithAsync(IReadOnlyList<string> projectIds)
    {
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.NewGroupTitle),
            AppLangResources.Get(AppLangResourceKind.GroupNameLabel),
            AppLangResources.Get(AppLangResourceKind.NewGroupDefaultName),
            AppLangResources.Get(AppLangResourceKind.CreateGroup));
        if (name is null)
        {
            return;
        }
        _projects.AddGroup(name.Length > 0 ? name : AppLangResources.Get(AppLangResourceKind.NewGroupDefaultName), projectIds);
    }

    /// <summary>Opens the group, closing the open one; an open group closes.</summary>
    private void ToggleGroup(ProjectGroupViewModel group) => _projects.SetExpandedGroup(group.IsExpanded ? null : group.Id);

    private async Task RenameGroupAsync(ProjectGroupViewModel group)
    {
        var name = await _dialogs.AskNameAsync(
            AppLangResources.Get(AppLangResourceKind.RenameGroupTitle),
            AppLangResources.Get(AppLangResourceKind.GroupNameLabel),
            group.Name,
            AppLangResources.Get(AppLangResourceKind.Save));
        if (!string.IsNullOrWhiteSpace(name))
        {
            _projects.RenameGroup(group.Id, name);
        }
    }

    private void RemoveGroup(ProjectGroupViewModel group) => _projects.RemoveGroup(group.Id);

    private void SetGroupColor(ProjectGroupViewModel group, string color) => _projects.SetGroupColor(group.Id, color);

    private void SetGroupMergeWorkspaces(ProjectGroupViewModel group, bool merge) => _projects.SetGroupMergeWorkspaces(group.Id, merge);

    // ---- dragging a square ----

    /// <summary>A square dropped on a group's folder or capsule: the project goes into that group.</summary>
    public void DropOnGroup(string projectId, string groupId)
    {
        var project = _projects.Projects.FirstOrDefault(p => p.Id == projectId);
        var group = _projects.Groups.FirstOrDefault(g => g.Id == groupId);
        if (project is null || group is null || !string.Equals(project.RemoteHost, group.RemoteHost, StringComparison.Ordinal))
        {
            return;
        }
        EnsureUnhidden(projectId);
        _projects.MoveProjectToGroup(projectId, groupId);
    }

    /// <summary>A square dropped on the bottom-left "..." overflow dock: hides the project into the drawer.</summary>
    public void DropOnOverflowDock(string projectId) => _projects.SetProjectHidden(projectId, true);

    /// <summary>A square dropped on the rail outside any group: the project leaves its group (and unhides if it was hidden).</summary>
    public void DropOnRail(string projectId)
    {
        EnsureUnhidden(projectId);
        _projects.MoveProjectToGroup(projectId, null);
    }

    /// <summary>A square dropped on the upper or lower edge of another: it goes right before or after it, in its group.</summary>
    public void DropProjectNextTo(string projectId, string anchorProjectId, bool after)
    {
        var project = _projects.Projects.FirstOrDefault(p => p.Id == projectId);
        var anchor = _projects.Projects.FirstOrDefault(p => p.Id == anchorProjectId);
        if (project is null || anchor is null || ProjectLocation.IsOnRemoteHost(project) || ProjectLocation.IsOnRemoteHost(anchor))
        {
            return;
        }
        EnsureUnhidden(projectId);
        _projects.MoveProject(projectId, anchorProjectId, after);
    }

    private void MoveProjectUp(ProjectChipViewModel chip) => MoveProjectStep(chip.Id, -1);

    private void MoveProjectDown(ProjectChipViewModel chip) => MoveProjectStep(chip.Id, 1);

    public bool MoveProjectStep(string projectId, int delta)
    {
        if (delta == 0) return false;
        var chip = Chips.FirstOrDefault(c => c.Id == projectId);
        if (chip is null || chip.IsHidden || chip.IsRemoteHost) return false;

        var siblings = chip.GroupId is { } groupId
            ? Entries.OfType<ProjectGroupViewModel>().FirstOrDefault(g => g.Id == groupId)?.Chips
            : Entries.OfType<ProjectChipViewModel>().ToList();
        if (siblings is null) return false;

        var index = -1;
        for (var i = 0; i < siblings.Count; i++)
        {
            if (siblings[i].Id == projectId)
            {
                index = i;
                break;
            }
        }
        if (index < 0) return false;
        var targetIndex = index + (delta < 0 ? -1 : 1);
        if (targetIndex < 0 || targetIndex >= siblings.Count) return false;

        _projects.MoveProject(projectId, siblings[targetIndex].Id, after: delta > 0);
        Announce(delta < 0
            ? ProjectRailAccessibilityText.Get($"已将 {chip.Name} 上移到第 {targetIndex + 1} 位", $"Moved {chip.Name} up to position {targetIndex + 1} of {siblings.Count}")
            : ProjectRailAccessibilityText.Get($"已将 {chip.Name} 下移到第 {targetIndex + 1} 位", $"Moved {chip.Name} down to position {targetIndex + 1} of {siblings.Count}"));
        return true;
    }

    private void MoveGroupUp(ProjectGroupViewModel group) => MoveGroupStep(group.Id, -1);

    private void MoveGroupDown(ProjectGroupViewModel group) => MoveGroupStep(group.Id, 1);

    public bool MoveGroupStep(string groupId, int delta)
    {
        if (delta == 0) return false;
        var groups = Entries.OfType<ProjectGroupViewModel>().ToList();
        var index = groups.FindIndex(g => g.Id == groupId);
        if (index < 0) return false;
        var group = groups[index];
        if (group.IsRemoteHost) return false;
        var targetIndex = index + (delta < 0 ? -1 : 1);
        if (targetIndex < 0 || targetIndex >= groups.Count) return false;

        _projects.MoveGroup(groupId, groups[targetIndex].Id, after: delta > 0);
        Announce(delta < 0
            ? ProjectRailAccessibilityText.Get($"已将项目组 {group.Name} 上移到第 {targetIndex + 1} 位", $"Moved group {group.Name} up to position {targetIndex + 1} of {groups.Count}")
            : ProjectRailAccessibilityText.Get($"已将项目组 {group.Name} 下移到第 {targetIndex + 1} 位", $"Moved group {group.Name} down to position {targetIndex + 1} of {groups.Count}"));
        return true;
    }

    private void EnsureUnhidden(string projectId)
    {
        if (_projects.Projects.FirstOrDefault(p => p.Id == projectId)?.IsHidden == true)
        {
            _projects.SetProjectHidden(projectId, false);
        }
    }

    /// <summary>A folder dropped on the upper or lower half of another: it goes right before or after it.</summary>
    public void DropGroupNextTo(string groupId, string anchorGroupId, bool after) => _projects.MoveGroup(groupId, anchorGroupId, after);

    /// <summary>A folder dropped on the rail below the groups: it goes last.</summary>
    public void DropGroupLast(string groupId)
    {
        if (_projects.Groups.LastOrDefault(g => g.RemoteHost is null) is { } last)
        {
            _projects.MoveGroup(groupId, last.Id, after: true);
        }
    }

    /// <summary>
    /// A square dropped on another square: into the other's group when it has one; otherwise the two make a new group
    /// (after asking for its name).
    /// </summary>
    public Task DropOnProjectAsync(string projectId, string targetId)
    {
        var project = _projects.Projects.FirstOrDefault(p => p.Id == projectId);
        var target = _projects.Projects.FirstOrDefault(p => p.Id == targetId);
        if (project is null || target is null || projectId == targetId)
        {
            return Task.CompletedTask;
        }
        if (!string.Equals(project.RemoteHost, target.RemoteHost, StringComparison.Ordinal))
        {
            return Task.CompletedTask;
        }
        if (target.GroupId is { } groupId)
        {
            _projects.MoveProjectToGroup(projectId, groupId);
            return Task.CompletedTask;
        }
        return NewGroupWithAsync([targetId, projectId]);
    }

    [RelayCommand]
    private Task NewProjectAsync() => _opener.PickAndAddProjectAsync();

    [RelayCommand]
    private void OpenSettings() => _navigator.OpenSettings();
}
