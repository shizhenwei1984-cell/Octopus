using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Workspace;

namespace Octopus.Mobile.Hosts;

/// <summary>One tappable inline approval option button on an <see cref="InboxApprovalCardViewModel"/>.</summary>
public sealed partial class InboxApprovalOptionViewModel : ObservableObject
{
    private readonly Func<RemoteApprovalOption, Task> _choose;

    public InboxApprovalOptionViewModel(RemoteApprovalOption option, Func<RemoteApprovalOption, Task> choose)
    {
        Option = option;
        _choose = choose;
    }

    public RemoteApprovalOption Option { get; }
    public string Label => Option.Label;
    public bool IsAllow => Option.IsAllow;
    public bool IsReject => Option.IsReject;

    [RelayCommand]
    private Task ChooseAsync() => _choose(Option);
}

/// <summary>One cross-host unresolved ACP approval card rendered inline in the Activity inbox for 1-tap approval.</summary>
public sealed partial class InboxApprovalCardViewModel : ObservableObject
{
    private readonly Func<RemotePendingApproval, string, Task> _respond;
    private readonly Action<RemotePendingApproval> _openSession;

    public InboxApprovalCardViewModel(
        RemotePendingApproval approval,
        Func<RemotePendingApproval, string, Task> respond,
        Action<RemotePendingApproval> openSession)
    {
        Approval = approval;
        _respond = respond;
        _openSession = openSession;
        Options = [.. approval.Options.Select(o => new InboxApprovalOptionViewModel(o, ChooseOptionAsync))];
    }

    public RemotePendingApproval Approval { get; }
    public string Key => $"{Approval.Host.Id}\0{Approval.ItemId}\0{Approval.EntryId}";
    public string Title => Approval.Title;
    public string ContextLine => $"{Approval.ProjectName} · {Approval.SessionTitle} · {Approval.Host.Name}";
    public string KindBadge => MobileLangResources.Get(
        string.Equals(Approval.Kind, "plan", StringComparison.OrdinalIgnoreCase)
            ? MobileLangResourceKind.InboxApprovalPlanBadge
            : MobileLangResourceKind.InboxApprovalPermBadge);
    public string? Detail => Approval.Detail;
    public bool HasDetail => !string.IsNullOrWhiteSpace(Approval.Detail);
    public string? Warning => Approval.Warning;
    public bool HasWarning => !string.IsNullOrWhiteSpace(Approval.Warning);
    public IReadOnlyList<InboxApprovalOptionViewModel> Options { get; }
    [ObservableProperty] public partial bool IsBusy { get; set; }

    private async Task ChooseOptionAsync(RemoteApprovalOption option)
    {
        if (IsBusy) return;
        IsBusy = true;
        try
        {
            await _respond(Approval, option.Id);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenSession() => _openSession(Approval);
}

/// <summary>One quick-jump project or Desktop project group chip shown inside the root Workspace hero card.</summary>
public sealed partial class WorkspaceQuickChipViewModel : ObservableObject
{
    private readonly Action _open;
    private string? _colorHex;

    public WorkspaceQuickChipViewModel(string key, string label, string? colorHex, int activeCount, bool isGroup, Action open)
    {
        Key = key;
        IsGroup = isGroup;
        _open = open;
        Label = label;
        _colorHex = colorHex;
        HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
        DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        ActiveCount = activeCount;
    }

    public string Key { get; }
    [ObservableProperty] public partial string Label { get; private set; }
    [ObservableProperty] public partial bool HasColorDot { get; private set; }
    [ObservableProperty] public partial IBrush DotBrush { get; private set; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveCount))]
    [NotifyPropertyChangedFor(nameof(CountText))]
    public partial int ActiveCount { get; private set; }
    public bool HasActiveCount => ActiveCount > 0;
    public string CountText => ActiveCount > 0 ? ActiveCount.ToString() : "";
    public bool IsGroup { get; }

    public void Update(string label, string? colorHex, int activeCount)
    {
        Label = label;
        if (!string.Equals(_colorHex, colorHex, StringComparison.Ordinal))
        {
            _colorHex = colorHex;
            HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
            DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        }
        ActiveCount = activeCount;
    }

    [RelayCommand]
    private void Open() => _open();
}

/// <summary>One online paired computer selectable inside the root Device Switcher sheet.</summary>
public sealed partial class DeviceSwitcherRowViewModel : ObservableObject
{
    private readonly Action<RemoteHost> _select;
    private string _lastName;
    private string _lastSubtitle;

    public DeviceSwitcherRowViewModel(RemoteHost host, bool isSelected, Action<RemoteHost> select)
    {
        Host = host;
        IsSelected = isSelected;
        _select = select;
        _lastName = Name;
        _lastSubtitle = Subtitle;
    }

    public RemoteHost Host { get; }
    public string Name => Host.Name;
    public string Subtitle => $"{LinkName(Host.Link)} · {MobileLangResources.Format(MobileLangResourceKind.ProjectCount, Host.Projects.Count)}";
    [ObservableProperty] public partial bool IsSelected { get; private set; }

    public void Update(bool isSelected)
    {
        IsSelected = isSelected;
        var name = Name;
        if (!string.Equals(_lastName, name, StringComparison.Ordinal))
        {
            _lastName = name;
            OnPropertyChanged(nameof(Name));
        }
        var subtitle = Subtitle;
        if (!string.Equals(_lastSubtitle, subtitle, StringComparison.Ordinal))
        {
            _lastSubtitle = subtitle;
            OnPropertyChanged(nameof(Subtitle));
        }
    }

    [RelayCommand]
    private void Select() => _select(Host);

    private static string LinkName(HostLink link) => MobileLangResources.Get(link switch
    {
        HostLink.Lan => MobileLangResourceKind.LinkLan,
        HostLink.Relay => MobileLangResourceKind.LinkRelay,
        _ => MobileLangResourceKind.LinkOffline,
    });
}

/// <summary>One cross-host search result inside the Global Quick Search sheet.</summary>
public sealed partial class QuickSearchHitViewModel : ObservableObject
{
    private readonly Action _open;

    public QuickSearchHitViewModel(string category, string title, string subtitle, string badge, string? colorHex, Action open)
    {
        Category = category;
        Title = title;
        Subtitle = subtitle;
        Badge = badge;
        HasColorDot = !string.IsNullOrWhiteSpace(colorHex);
        DotBrush = HasColorDot ? new SolidColorBrush(ProjectGroup2x2View.ParseGroupColor(colorHex)) : Brushes.Transparent;
        _open = open;
    }

    public string Category { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Badge { get; }
    public bool HasColorDot { get; }
    public IBrush DotBrush { get; }

    [RelayCommand]
    private void Open() => _open();
}

/// <summary>Instant cross-host Global Quick Search over paired hosts, Desktop project groups, projects, sessions, and bots.</summary>
public sealed partial class QuickSearchViewModel : ObservableObject
{
    private readonly IRemoteWorkspace _workspace;
    private readonly INavigator _navigator;

    public QuickSearchViewModel(IRemoteWorkspace workspace, INavigator navigator)
    {
        _workspace = workspace;
        _navigator = navigator;
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    public ObservableCollection<QuickSearchHitViewModel> Results { get; } = [];
    public bool HasResults => Results.Count > 0;
    public bool IsEmpty => Results.Count == 0;

    partial void OnQueryChanged(string value) => Rebuild();

    public void Open()
    {
        Query = "";
        Rebuild();
        IsOpen = true;
    }

    [RelayCommand]
    private void Clear() => Query = "";

    public void Rebuild()
    {
        var q = Query.Trim();
        var hits = new List<QuickSearchHitViewModel>(24);
        const int maxTotal = 28;

        bool Matches(params string?[] fields)
        {
            if (q.Length == 0) return true;
            foreach (var f in fields)
            {
                if (!string.IsNullOrWhiteSpace(f) && f.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        // 1. Sessions (prioritize waiting/working first when query is empty or matches)
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var project in host.Projects)
            {
                foreach (var session in project.Sessions)
                {
                    if (hits.Count >= maxTotal) break;
                    if (q.Length == 0 && session.Activity == SessionActivity.Idle) continue;
                    if (!Matches(session.Title, session.Preview, session.Detail, project.Name, host.Name)) continue;
                    var s = session;
                    hits.Add(new QuickSearchHitViewModel(
                        MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                        s.Title,
                        $"{project.Name} · {host.Name}",
                        MobileLangResources.Get(MobileLangResourceKind.GlobalSearchSessionsHeader),
                        project.Color,
                        () => { IsOpen = false; _navigator.ShowSession(s); }));
                }
            }
        }

        // 2. Projects
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var project in host.Projects)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(project.Name, project.Path, project.DefaultBranch, host.Name)) continue;
                var p = project;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchProjectsHeader),
                    p.Name,
                    $"{host.Name} · {p.Path}",
                    MobileLangResources.Get(MobileLangResourceKind.ProjectHubAction),
                    p.Color,
                    () => { IsOpen = false; _navigator.ShowProjectHub(p); }));
            }
        }

        // 3. Desktop Project Groups
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var group in host.ProjectGroups)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(group.Name, host.Name)) continue;
                var h = host;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader),
                    group.Name,
                    host.Name,
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchGroupsHeader),
                    group.Color,
                    () => { IsOpen = false; _navigator.ShowHost(h); }));
            }
        }

        // 4. Bots
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            foreach (var bot in host.Bots)
            {
                if (hits.Count >= maxTotal) break;
                if (!Matches(bot.Name, bot.Slug, bot.SoulSummary, host.Name)) continue;
                var b = bot;
                hits.Add(new QuickSearchHitViewModel(
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchBotsHeader),
                    b.Name,
                    $"{host.Name} · @{b.Slug}",
                    MobileLangResources.Get(MobileLangResourceKind.GlobalSearchBotsHeader),
                    b.Color,
                    () => { IsOpen = false; _navigator.ShowBot(b); }));
            }
        }

        // 5. Hosts
        foreach (var host in _workspace.Hosts.Where(h => h.IsOnline && h.IsPaired))
        {
            if (hits.Count >= maxTotal) break;
            if (!Matches(host.Name, host.Platform)) continue;
            var h = host;
            hits.Add(new QuickSearchHitViewModel(
                MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                h.Name,
                MobileLangResources.Format(MobileLangResourceKind.ProjectCount, h.Projects.Count),
                MobileLangResources.Get(MobileLangResourceKind.GlobalSearchHostsHeader),
                null,
                () => { IsOpen = false; _navigator.ShowHost(h); }));
        }

        Results.Clear();
        foreach (var hit in hits) Results.Add(hit);
        OnPropertyChanged(nameof(HasResults));
        OnPropertyChanged(nameof(IsEmpty));
    }
}
