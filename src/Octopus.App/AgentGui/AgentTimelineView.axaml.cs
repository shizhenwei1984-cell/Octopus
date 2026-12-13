using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Localization;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.Core.Common;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Shared, lightweight pure-text Agent message timeline control (Scheme C: zero-card work area,
/// 5-line sliding live ticker, lazy-mounted tool details, frozen Markdown blocks, smart auto-scroll).
/// Preserves non-virtualized streaming for active and recent turns while automatically freezing and
/// collapsing completed historical turns beyond <see cref="RecentExpandedTurnCount"/> (#98).
/// </summary>
public partial class AgentTimelineView : UserControl
{
    private const double BottomPinThreshold = 42.0;
    internal const int DefaultVisibleItems = 256;
    internal const int DefaultRecentExpandedTurns = 6;
    private const int ExpandWindowStep = 64;

    private sealed record TimelineTurn(
        int TurnIndex,
        object AnchorItem,
        List<AgentTimelineItem> Items,
        UserTurnItem? UserTurn,
        AssistantTurnItem? AssistantTurn,
        bool IsCompleted);

    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<AgentTimelineView, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<int> RecentExpandedTurnCountProperty =
        AvaloniaProperty.Register<AgentTimelineView, int>(nameof(RecentExpandedTurnCount), DefaultRecentExpandedTurns);

    public static readonly StyledProperty<bool> AutoCollapseHistoricalTurnsProperty =
        AvaloniaProperty.Register<AgentTimelineView, bool>(nameof(AutoCollapseHistoricalTurns), true);

    public static readonly StyledProperty<string?> SearchQueryProperty =
        AvaloniaProperty.Register<AgentTimelineView, string?>(nameof(SearchQuery));

    public static readonly DirectProperty<AgentTimelineView, bool> HasHiddenEarlierProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(HasHiddenEarlier), o => o.HasHiddenEarlier);

    public static readonly DirectProperty<AgentTimelineView, string> HiddenEarlierLabelProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, string>(nameof(HiddenEarlierLabel), o => o.HiddenEarlierLabel);

    public static readonly DirectProperty<AgentTimelineView, int> TotalTurnCountProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, int>(nameof(TotalTurnCount), o => o.TotalTurnCount);

    public static readonly DirectProperty<AgentTimelineView, int> CollapsedTurnCountProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, int>(nameof(CollapsedTurnCount), o => o.CollapsedTurnCount);

    public static readonly DirectProperty<AgentTimelineView, int> ExpandedTurnCountProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, int>(nameof(ExpandedTurnCount), o => o.ExpandedTurnCount);

    public static readonly DirectProperty<AgentTimelineView, bool> ShowHistoricalTurnsBarProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(ShowHistoricalTurnsBar), o => o.ShowHistoricalTurnsBar);

    public static readonly DirectProperty<AgentTimelineView, string> HistoricalTurnsSummaryTextProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, string>(nameof(HistoricalTurnsSummaryText), o => o.HistoricalTurnsSummaryText);

    public static readonly DirectProperty<AgentTimelineView, bool> CanExpandAllTurnsProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(CanExpandAllTurns), o => o.CanExpandAllTurns);

    public static readonly DirectProperty<AgentTimelineView, bool> CanCollapseOlderTurnsProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(CanCollapseOlderTurns), o => o.CanCollapseOlderTurns);

    public static readonly DirectProperty<AgentTimelineView, bool> IsSearchBarOpenProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, bool>(nameof(IsSearchBarOpen), o => o.IsSearchBarOpen, (o, v) => o.IsSearchBarOpen = v);

    public static readonly DirectProperty<AgentTimelineView, string> SearchMatchSummaryProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, string>(nameof(SearchMatchSummary), o => o.SearchMatchSummary);

    public static readonly DirectProperty<AgentTimelineView, string> TimelineDiagnosticSummaryProperty =
        AvaloniaProperty.RegisterDirect<AgentTimelineView, string>(nameof(TimelineDiagnosticSummary), o => o.TimelineDiagnosticSummary);

    public static readonly StyledProperty<Thickness> StreamPaddingProperty =
        AvaloniaProperty.Register<AgentTimelineView, Thickness>(nameof(StreamPadding), new Thickness(14, 10, 14, 12));

    public static readonly StyledProperty<double> MaxContentWidthProperty =
        AvaloniaProperty.Register<AgentTimelineView, double>(nameof(MaxContentWidth), double.PositiveInfinity);

    public static readonly StyledProperty<bool> IsPinnedToBottomProperty =
        AvaloniaProperty.Register<AgentTimelineView, bool>(nameof(IsPinnedToBottom), true, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> ShowJumpToBottomProperty =
        AvaloniaProperty.Register<AgentTimelineView, bool>(nameof(ShowJumpToBottom));

    public static readonly StyledProperty<ICommand?> JumpToBottomCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(JumpToBottomCommand));

    public static readonly StyledProperty<string?> WorkingDirectoryProperty =
        AvaloniaProperty.Register<AgentTimelineView, string?>(nameof(WorkingDirectory));

    public static readonly StyledProperty<string?> RemoteHostIdProperty =
        AvaloniaProperty.Register<AgentTimelineView, string?>(nameof(RemoteHostId));

    public static readonly StyledProperty<ICommand?> OpenPlanPreviewCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(OpenPlanPreviewCommand));

    static AgentTimelineView()
    {
        ItemsSourceProperty.Changed.AddClassHandler<AgentTimelineView>((v, e) => v.OnItemsSourceChanged(e.NewValue as IEnumerable));
        RecentExpandedTurnCountProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.RebuildVisibleWindow(v.ItemsSource));
        AutoCollapseHistoricalTurnsProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.RebuildVisibleWindow(v.ItemsSource));
        SearchQueryProperty.Changed.AddClassHandler<AgentTimelineView>((v, e) => v.OnSearchQueryChanged(e.NewValue as string));
        WorkingDirectoryProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.SyncMarkdownImageBase());
        RemoteHostIdProperty.Changed.AddClassHandler<AgentTimelineView>((v, _) => v.SyncMarkdownImageBase());
    }

    private readonly ObservableCollection<object> _visibleItems = [];
    private readonly List<TimelineTurn> _turns = [];
    private readonly HashSet<object> _manuallyExpandedAnchors = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<INotifyPropertyChanged> _watchedActiveItems = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, int> _turnVisibleIndices = new(ReferenceEqualityComparer.Instance);
    // The rows standing in for historical turns, by the turn's first item, kept while they still say the same so the
    // visible list keeps the same objects from one rebuild to the next.
    private Dictionary<object, CollapsedTurnItem> _collapsedRows = new(ReferenceEqualityComparer.Instance);
    private Dictionary<object, ExpandedTurnBannerItem> _bannerRows = new(ReferenceEqualityComparer.Instance);
    private readonly List<int> _searchMatchTurnIndices = [];
    private INotifyCollectionChanged? _subscribedSource;
    private int _visibleTurnLimit = DefaultVisibleItems;
    private int _visibleStartTurnIndex;
    private int _hiddenEarlierCount;
    private bool _hasHiddenEarlier;
    private string _hiddenEarlierLabel = "";
    private bool _expandAllActive;
    private int _totalTurnCount;
    private int _collapsedTurnCount;
    private int _expandedTurnCount;
    private bool _showHistoricalTurnsBar;
    private string _historicalTurnsSummaryText = "";
    private bool _canExpandAllTurns;
    private bool _canCollapseOlderTurns;
    private bool _isSearchBarOpen;
    private string _searchMatchSummary = "";
    private string _timelineDiagnosticSummary = "";
    private int _activeSearchMatchPos = -1;
    private bool _isAttached;

    private ScrollArea? _timelineScroller;
    private TopLevel? _topLevel;
    private bool _scrollQueued;
    private bool _forceScrollQueued;
    private bool _pointerPressedInTimeline;
    private bool _adjustingScroll;
    private bool _selectionResyncQueued;

    public AgentTimelineView()
    {
        InitializeComponent();
        TimelineList.TemplateApplied += OnTimelineTemplateApplied;
        TimelineList.ContainerPrepared += OnTimelineContainerPrepared;
        MarkdownServices.SetServices(this, MarkdownImageCacheService.TryCurrent?.AgentServices ?? AgentMarkdownLinks.Services);
        // Markdown images in replies show as thumbnails in the same box as tool images, decoded at that size; clicking one
        // opens StreamMark's viewer with the full picture.
        MarkdownServices.SetImageMaxSize(this, ImageGenerationItemViewModel.ThumbnailMaxSize);
        AddHandler(TKCode.Arc.Markdown.LinkClickedEvent, OnMarkdownLinkClicked);
        AddHandler(TextSegmentView.ImageClickedEvent, OnMarkdownImageClicked);
        InitializeSelectionBar();
        InitializeBlockCopy();
    }

    /// <summary>Bounded realized slice of <see cref="ItemsSource"/> currently rendered in the visual tree.</summary>
    public ObservableCollection<object> VisibleItems => _visibleItems;

    public int RecentExpandedTurnCount
    {
        get => GetValue(RecentExpandedTurnCountProperty);
        set => SetValue(RecentExpandedTurnCountProperty, value);
    }

    public bool AutoCollapseHistoricalTurns
    {
        get => GetValue(AutoCollapseHistoricalTurnsProperty);
        set => SetValue(AutoCollapseHistoricalTurnsProperty, value);
    }

    public string? SearchQuery
    {
        get => GetValue(SearchQueryProperty);
        set => SetValue(SearchQueryProperty, value);
    }

    public bool HasHiddenEarlier
    {
        get => _hasHiddenEarlier;
        private set => SetAndRaise(HasHiddenEarlierProperty, ref _hasHiddenEarlier, value);
    }

    public string HiddenEarlierLabel
    {
        get => _hiddenEarlierLabel;
        private set => SetAndRaise(HiddenEarlierLabelProperty, ref _hiddenEarlierLabel, value);
    }

    public int TotalTurnCount
    {
        get => _totalTurnCount;
        private set => SetAndRaise(TotalTurnCountProperty, ref _totalTurnCount, value);
    }

    public int CollapsedTurnCount
    {
        get => _collapsedTurnCount;
        private set => SetAndRaise(CollapsedTurnCountProperty, ref _collapsedTurnCount, value);
    }

    public int ExpandedTurnCount
    {
        get => _expandedTurnCount;
        private set => SetAndRaise(ExpandedTurnCountProperty, ref _expandedTurnCount, value);
    }

    public bool ShowHistoricalTurnsBar
    {
        get => _showHistoricalTurnsBar;
        private set => SetAndRaise(ShowHistoricalTurnsBarProperty, ref _showHistoricalTurnsBar, value);
    }

    public string HistoricalTurnsSummaryText
    {
        get => _historicalTurnsSummaryText;
        private set => SetAndRaise(HistoricalTurnsSummaryTextProperty, ref _historicalTurnsSummaryText, value);
    }

    public bool CanExpandAllTurns
    {
        get => _canExpandAllTurns;
        private set => SetAndRaise(CanExpandAllTurnsProperty, ref _canExpandAllTurns, value);
    }

    public bool CanCollapseOlderTurns
    {
        get => _canCollapseOlderTurns;
        private set => SetAndRaise(CanCollapseOlderTurnsProperty, ref _canCollapseOlderTurns, value);
    }

    public bool IsSearchBarOpen
    {
        get => _isSearchBarOpen;
        set => SetAndRaise(IsSearchBarOpenProperty, ref _isSearchBarOpen, value);
    }

    public string SearchMatchSummary
    {
        get => _searchMatchSummary;
        private set => SetAndRaise(SearchMatchSummaryProperty, ref _searchMatchSummary, value);
    }

    /// <summary>Lightweight diagnostic summary of total turns, expanded/collapsed counts, and realized visual items.</summary>
    public string TimelineDiagnosticSummary
    {
        get => _timelineDiagnosticSummary;
        private set => SetAndRaise(TimelineDiagnosticSummaryProperty, ref _timelineDiagnosticSummary, value);
    }

    private void OnItemsSourceChanged(IEnumerable? next)
    {
        UnsubscribeSource();
        ClearWatchedActiveItems();
        ClearActiveModelSelection();
        ClearFocusedStandaloneBlock();
        _trackedPointerBlockView = null;
        _lastPointerPositionInTimeline = null;
        HideBlockCopyOverlay();
        StopEdgeAutoScroll();
        _manuallyExpandedAnchors.Clear();
        _expandAllActive = false;
        _visibleTurnLimit = DefaultVisibleItems;
        RebuildVisibleWindow(next);
        if (_isAttached && next is INotifyCollectionChanged incc)
        {
            _subscribedSource = incc;
            _subscribedSource.CollectionChanged += OnSourceCollectionChanged;
        }
    }

    private void UnsubscribeSource()
    {
        _subscribedSource?.CollectionChanged -= OnSourceCollectionChanged;
        _subscribedSource = null;
    }

    private void ClearWatchedActiveItems()
    {
        foreach (var item in _watchedActiveItems)
        {
            item.PropertyChanged -= OnWatchedActiveItemPropertyChanged;
        }
        _watchedActiveItems.Clear();
    }

    private void SyncWatchedActiveItems(IEnumerable<INotifyPropertyChanged> activeItems)
    {
        var desired = new HashSet<INotifyPropertyChanged>(activeItems, ReferenceEqualityComparer.Instance);
        var toRemove = new List<INotifyPropertyChanged>();
        foreach (var existing in _watchedActiveItems)
        {
            if (!desired.Contains(existing))
            {
                existing.PropertyChanged -= OnWatchedActiveItemPropertyChanged;
                toRemove.Add(existing);
            }
        }
        for (var i = 0; i < toRemove.Count; i++)
        {
            _watchedActiveItems.Remove(toRemove[i]);
        }
        foreach (var next in desired)
        {
            if (_watchedActiveItems.Add(next))
            {
                next.PropertyChanged += OnWatchedActiveItemPropertyChanged;
            }
        }
    }

    private void OnWatchedActiveItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AssistantTurnItem.IsStreaming)
            or nameof(PermissionCardItem.IsResolved)
            or nameof(QuestionCardItem.IsResolved)
            or nameof(UrlElicitationCardItem.IsResolved)
            or nameof(PlanApprovalCardItem.IsResolved))
        {
            RebuildVisibleWindow(ItemsSource);
        }
    }

    private void RebuildVisibleWindow(IEnumerable? source)
    {
        _turns.Clear();
        _turnVisibleIndices.Clear();

        if (source is null)
        {
            ClearWatchedActiveItems();
            _collapsedRows.Clear();
            _bannerRows.Clear();
            _visibleItems.Clear();
            _visibleStartTurnIndex = 0;
            UpdateHiddenEarlier(0);
            UpdateTurnStats(0, 0, 0, 0);
            return;
        }

        var rawList = new List<object>();
        if (source is IList list)
        {
            rawList.Capacity = list.Count;
            for (var i = 0; i < list.Count; i++)
            {
                if (list[i] is { } item) rawList.Add(item);
            }
        }
        else
        {
            foreach (var item in source)
            {
                if (item is not null) rawList.Add(item);
            }
        }

        var passThroughItems = new List<object>();
        var activeWatchTargets = new List<INotifyPropertyChanged>();
        BuildTurns(rawList, _turns, passThroughItems, activeWatchTargets);
        SyncWatchedActiveItems(activeWatchTargets);

        // If the source holds non-AgentTimelineItem objects (e.g. standalone MarkdownBlockViewModel), render them directly.
        if (_turns.Count == 0 && passThroughItems.Count > 0)
        {
            var start = Math.Max(0, passThroughItems.Count - _visibleTurnLimit);
            _visibleStartTurnIndex = 0;
            ReconcileVisibleItems(passThroughItems.GetRange(start, passThroughItems.Count - start));
            UpdateHiddenEarlier(start);
            UpdateTurnStats(0, 0, 0, rawList.Count);
            return;
        }

        var recentKeep = Math.Max(0, RecentExpandedTurnCount);
        var collapseEnabled = AutoCollapseHistoricalTurns;

        // Identify which completed turns fall within the recent expanded window (counted from the tail).
        var completedKept = 0;
        var isRecentOrActive = new bool[_turns.Count];
        for (var i = _turns.Count - 1; i >= 0; i--)
        {
            if (!_turns[i].IsCompleted)
            {
                isRecentOrActive[i] = true;
            }
            else if (!collapseEnabled || completedKept < recentKeep)
            {
                isRecentOrActive[i] = true;
                completedKept++;
            }
        }

        var startTurn = Math.Max(0, _turns.Count - Math.Max(1, _visibleTurnLimit));
        _visibleStartTurnIndex = startTurn;
        var hiddenItemsCount = 0;
        for (var i = 0; i < startTurn; i++)
        {
            hiddenItemsCount += _turns[i].Items.Count;
        }

        var desired = new List<object>(Math.Max(16, (_turns.Count - startTurn) * 2));
        var collapsedCount = 0;
        var expandedCount = 0;
        var collapsedRows = new Dictionary<object, CollapsedTurnItem>(ReferenceEqualityComparer.Instance);
        var bannerRows = new Dictionary<object, ExpandedTurnBannerItem>(ReferenceEqualityComparer.Instance);

        for (var i = 0; i < _turns.Count; i++)
        {
            var turn = _turns[i];
            var isHistorical = !isRecentOrActive[i];
            var isManuallyExpanded = _expandAllActive || _manuallyExpandedAnchors.Contains(turn.AnchorItem);
            var shouldCollapse = isHistorical && !isManuallyExpanded;

            if (shouldCollapse)
            {
                collapsedCount++;
                for (var j = 0; j < turn.Items.Count; j++)
                {
                    if (turn.Items[j] is AssistantTurnItem a)
                    {
                        a.FreezeForHistory();
                    }
                }
            }
            else
            {
                expandedCount++;
            }

            if (i < startTurn) continue;

            if (shouldCollapse)
            {
                _turnVisibleIndices[turn.AnchorItem] = desired.Count;
                // Reuse existing CollapsedTurnItem for already-frozen historical turns without allocating a throwaway VM.
                if (!_collapsedRows.TryGetValue(turn.AnchorItem, out var row)
                    || row.TurnIndex != turn.TurnIndex
                    || !ReferenceEquals(row.UserTurn, turn.UserTurn)
                    || !ReferenceEquals(row.AssistantTurn, turn.AssistantTurn)
                    || (turn.AssistantTurn is { IsFrozen: false }))
                {
                    CollapsedTurnItem candidate = new(
                        turn.TurnIndex,
                        turn.Items,
                        turn.UserTurn,
                        turn.AssistantTurn,
                        OnCollapsedTurnExpandRequested);
                    row = _collapsedRows.TryGetValue(turn.AnchorItem, out var shown) && AreVisibleItemsEquivalent(shown, candidate)
                        ? shown
                        : candidate;
                }
                collapsedRows[turn.AnchorItem] = row;
                desired.Add(row);
            }
            else
            {
                _turnVisibleIndices[turn.AnchorItem] = desired.Count;
                if (isHistorical)
                {
                    var snippet = turn.UserTurn?.DisplayText is { Length: > 0 } ut
                        ? ToolCallItemViewModel.ToSingleLine(ut) ?? ""
                        : ToolCallItemViewModel.ToSingleLine(turn.AssistantTurn?.MarkdownText) ?? "";
                    if (snippet.Length > 64) snippet = string.Concat(snippet.AsSpan(0, 63), "…");
                    var anchor = turn.AnchorItem;
                    var banner = _bannerRows.TryGetValue(anchor, out var shownBanner) && shownBanner.TurnIndex == turn.TurnIndex && shownBanner.Snippet == snippet
                        ? shownBanner
                        : new ExpandedTurnBannerItem(turn.TurnIndex, snippet, () => CollapseTurnByAnchor(anchor));
                    bannerRows[anchor] = banner;
                    desired.Add(banner);
                }
                for (var j = 0; j < turn.Items.Count; j++)
                {
                    desired.Add(turn.Items[j]);
                }
            }
        }

        _collapsedRows = collapsedRows;
        _bannerRows = bannerRows;
        ReconcileVisibleItems(desired);
        UpdateHiddenEarlier(hiddenItemsCount);
        UpdateTurnStats(_turns.Count, collapsedCount, expandedCount, rawList.Count);
    }

    private static void BuildTurns(
        List<object> rawList,
        List<TimelineTurn> turns,
        List<object> passThroughItems,
        List<INotifyPropertyChanged> watchTargets)
    {
        List<AgentTimelineItem>? currentItems = null;
        UserTurnItem? currentUser = null;
        AssistantTurnItem? currentAssistant = null;

        void FlushTurn()
        {
            if (currentItems is null || currentItems.Count == 0) return;
            var hasAssistant = false;
            var isCompleted = true;
            for (var i = 0; i < currentItems.Count; i++)
            {
                switch (currentItems[i])
                {
                    case AssistantTurnItem a:
                        hasAssistant = true;
                        if (a.IsStreaming)
                        {
                            isCompleted = false;
                            watchTargets.Add(a);
                        }
                        break;
                    case PermissionCardItem p when !p.IsResolved:
                        isCompleted = false;
                        watchTargets.Add(p);
                        break;
                    case QuestionCardItem q when !q.IsResolved:
                        isCompleted = false;
                        watchTargets.Add(q);
                        break;
                    case UrlElicitationCardItem u when !u.IsResolved:
                        isCompleted = false;
                        watchTargets.Add(u);
                        break;
                    case PlanApprovalCardItem pl when !pl.IsResolved:
                        isCompleted = false;
                        watchTargets.Add(pl);
                        break;
                }
            }
            if (!hasAssistant) isCompleted = false;

            turns.Add(new TimelineTurn(
                turns.Count,
                currentItems[0],
                currentItems,
                currentUser,
                currentAssistant,
                isCompleted));
            currentItems = null;
            currentUser = null;
            currentAssistant = null;
        }

        for (var i = 0; i < rawList.Count; i++)
        {
            if (rawList[i] is not AgentTimelineItem item)
            {
                passThroughItems.Add(rawList[i]);
                continue;
            }

            if (item is UserTurnItem user)
            {
                FlushTurn();
                currentItems = [user];
                currentUser = user;
                currentAssistant = null;
                continue;
            }

            currentItems ??= [];
            currentItems.Add(item);
            if (item is AssistantTurnItem assistant)
            {
                currentAssistant ??= assistant;
            }
        }
        FlushTurn();
    }

    private void ReconcileVisibleItems(List<object> desired)
    {
        // Rows are matched by identity (rows for historical turns are reused while unchanged), and each one is kept,
        // removed or inserted: when a new turn pushes the oldest one out of the window, only that turn's rows leave
        // and the new turn's rows arrive, instead of every row in between being replaced by its neighbour and its
        // visuals (and Markdown) built again. Rows that stay keep their visuals, whatever moved around them.
        var wanted = new HashSet<object>(desired, ReferenceEqualityComparer.Instance);
        var shown = new HashSet<object>(_visibleItems, ReferenceEqualityComparer.Instance);
        var at = 0;
        foreach (var next in desired)
        {
            while (at < _visibleItems.Count && !wanted.Contains(_visibleItems[at]))
            {
                shown.Remove(_visibleItems[at]);
                _visibleItems.RemoveAt(at);
            }
            if (at >= _visibleItems.Count || !ReferenceEquals(_visibleItems[at], next))
            {
                // A row that is shown further down moves up; any other is new.
                var from = shown.Contains(next) ? IndexOfReference(_visibleItems, next, at + 1) : -1;
                if (from >= 0)
                {
                    _visibleItems.Move(from, at);
                }
                else
                {
                    _visibleItems.Insert(at, next);
                    shown.Add(next);
                }
            }
            wanted.Remove(next);
            at++;
        }
        while (_visibleItems.Count > at)
        {
            _visibleItems.RemoveAt(_visibleItems.Count - 1);
        }
    }

    private static int IndexOfReference(IList<object> items, object item, int start)
    {
        for (var i = start; i < items.Count; i++)
        {
            if (ReferenceEquals(items[i], item)) return i;
        }
        return -1;
    }

    private static bool AreVisibleItemsEquivalent(object cur, object next)
    {
        if (ReferenceEquals(cur, next)) return true;
        return cur is CollapsedTurnItem c1
            && next is CollapsedTurnItem c2
            && c1.TurnIndex == c2.TurnIndex
            && ReferenceEquals(c1.UserTurn, c2.UserTurn)
            && ReferenceEquals(c1.AssistantTurn, c2.AssistantTurn)
            && c1.ToolCallCount == c2.ToolCallCount
            && c1.DurationText == c2.DurationText
            && c1.StatusLabel == c2.StatusLabel
            && c1.PromptSnippet == c2.PromptSnippet;
    }

    private void UpdateTurnStats(int totalTurns, int collapsedTurns, int expandedTurns, int rawCount)
    {
        TotalTurnCount = totalTurns;
        CollapsedTurnCount = collapsedTurns;
        ExpandedTurnCount = expandedTurns;
        CanExpandAllTurns = collapsedTurns > 0;
        CanCollapseOlderTurns = _expandAllActive || _manuallyExpandedAnchors.Count > 0;
        ShowHistoricalTurnsBar = collapsedTurns > 0 || CanCollapseOlderTurns;
        HistoricalTurnsSummaryText = collapsedTurns > 0
            ? PluginText.Get(
                $"已折叠 {collapsedTurns} 轮历史对话 · 展开 {expandedTurns} 轮",
                $"{collapsedTurns} older turns collapsed · {expandedTurns} expanded")
            : CanCollapseOlderTurns
                ? PluginText.Get(
                    $"已展开全部 {totalTurns} 轮对话",
                    $"All {totalTurns} turns expanded")
                : "";
        TimelineDiagnosticSummary =
            $"turns={totalTurns} (expanded={expandedTurns}, collapsed={collapsedTurns}), visibleItems={_visibleItems.Count}, rawItems={rawCount}, recentWindow={Math.Max(0, RecentExpandedTurnCount)}";
    }

    private void OnCollapsedTurnExpandRequested(CollapsedTurnItem item)
    {
        ExpandTurn(item.TurnIndex);
    }

    private void CollapseTurnByAnchor(object anchor)
    {
        _expandAllActive = false;
        _manuallyExpandedAnchors.Remove(anchor);
        RebuildVisibleWindow(ItemsSource);
    }

    /// <summary>Programmatically expands a collapsed historical turn by its 0-based turn index.</summary>
    public bool ExpandTurn(int turnIndex)
    {
        if (turnIndex < 0 || turnIndex >= _turns.Count) return false;
        var turn = _turns[turnIndex];
        var changed = _manuallyExpandedAnchors.Add(turn.AnchorItem);
        if (turnIndex < _visibleStartTurnIndex)
        {
            _visibleTurnLimit = Math.Max(_visibleTurnLimit, _turns.Count - turnIndex);
            changed = true;
        }
        if (changed) RebuildVisibleWindow(ItemsSource);
        return true;
    }

    /// <summary>Programmatically collapses a historical turn back into its summary header.</summary>
    public bool CollapseTurn(int turnIndex)
    {
        if (turnIndex < 0 || turnIndex >= _turns.Count) return false;
        var turn = _turns[turnIndex];
        var changed = _manuallyExpandedAnchors.Remove(turn.AnchorItem);
        if (_expandAllActive)
        {
            _expandAllActive = false;
            changed = true;
        }
        if (changed) RebuildVisibleWindow(ItemsSource);
        return true;
    }

    /// <summary>Expands all collapsed historical turns in the timeline.</summary>
    public void ExpandAllTurns()
    {
        if (_turns.Count == 0) return;
        _expandAllActive = true;
        _visibleTurnLimit = Math.Max(_visibleTurnLimit, _turns.Count);
        RebuildVisibleWindow(ItemsSource);
    }

    /// <summary>Re-collapses all historical turns older than <see cref="RecentExpandedTurnCount"/>.</summary>
    public void CollapseOlderTurns()
    {
        _expandAllActive = false;
        _manuallyExpandedAnchors.Clear();
        RebuildVisibleWindow(ItemsSource);
    }

    /// <summary>
    /// Ensures the specified 0-based turn is in the visible window, expands it if collapsed, and scrolls it into view.
    /// </summary>
    public int JumpToTurn(int turnIndex)
    {
        if (turnIndex < 0 || turnIndex >= _turns.Count) return -1;
        IsPinnedToBottom = false;
        ExpandTurn(turnIndex);
        var anchor = _turns[turnIndex].AnchorItem;
        if (_turnVisibleIndices.TryGetValue(anchor, out var visibleIndex) && visibleIndex >= 0 && visibleIndex < _visibleItems.Count)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (visibleIndex < _visibleItems.Count && TimelineList.ContainerFromIndex(visibleIndex) is Control container)
                {
                    container.BringIntoView();
                }
            }, DispatcherPriority.Loaded);
        }
        return turnIndex;
    }

    /// <summary>
    /// Searches all turns in <see cref="ItemsSource"/> (including collapsed/off-window turns) for <paramref name="query"/>.
    /// When <paramref name="expandMatches"/> is true, matching collapsed turns are expanded and the first match is jumped to.
    /// </summary>
    public IReadOnlyList<int> SearchTurns(string? query, bool expandMatches = false)
    {
        _searchMatchTurnIndices.Clear();
        _activeSearchMatchPos = -1;
        if (string.IsNullOrWhiteSpace(query))
        {
            SearchMatchSummary = "";
            return [];
        }

        var trimmed = query.Trim();
        for (var i = 0; i < _turns.Count; i++)
        {
            if (TurnMatchesQuery(_turns[i], trimmed))
            {
                _searchMatchTurnIndices.Add(i);
            }
        }

        if (_searchMatchTurnIndices.Count == 0)
        {
            SearchMatchSummary = PluginText.Get("无匹配", "0 matches");
            return [];
        }

        _activeSearchMatchPos = 0;
        SearchMatchSummary = $"1 / {_searchMatchTurnIndices.Count}";
        if (expandMatches)
        {
            // Only expand the active match (not every matching turn) so typing a common character
            // in a 100+ turn conversation never synchronously mounts hundreds of Markdown subtrees.
            var firstMatch = _searchMatchTurnIndices[0];
            _manuallyExpandedAnchors.Add(_turns[firstMatch].AnchorItem);
            if (firstMatch < _visibleStartTurnIndex)
            {
                _visibleTurnLimit = Math.Max(_visibleTurnLimit, _turns.Count - firstMatch);
            }
            RebuildVisibleWindow(ItemsSource);
            JumpToTurn(firstMatch);
        }
        return _searchMatchTurnIndices.ToArray();
    }

    private static bool TurnMatchesQuery(TimelineTurn turn, string query)
    {
        if (turn.UserTurn is { } u && u.DisplayText.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        for (var i = 0; i < turn.Items.Count; i++)
        {
            if (turn.Items[i] is AssistantTurnItem a)
            {
                if (a.MarkdownText.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
                for (var t = 0; t < a.ToolCalls.Count; t++)
                {
                    var tool = a.ToolCalls[t];
                    if (tool.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || (tool.PrimaryPath?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (tool.CommandText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private DispatcherTimer? _searchDebounceTimer;

    private void OnSearchQueryChanged(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            _searchDebounceTimer?.Stop();
            SearchTurns(query, expandMatches: false);
            return;
        }
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                _searchDebounceTimer.Stop();
                SearchTurns(SearchQuery, expandMatches: !string.IsNullOrWhiteSpace(SearchQuery));
            };
        }
        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnExpandAllTurnsClick(object? sender, RoutedEventArgs e) => ExpandAllTurns();
    private void OnCollapseOlderTurnsClick(object? sender, RoutedEventArgs e) => CollapseOlderTurns();
    private void OnToggleSearchClick(object? sender, RoutedEventArgs e)
    {
        IsSearchBarOpen = !IsSearchBarOpen;
        if (!IsSearchBarOpen)
        {
            SearchQuery = null;
        }
    }

    private void OnNextSearchMatchClick(object? sender, RoutedEventArgs e)
    {
        if (_searchMatchTurnIndices.Count == 0) return;
        _activeSearchMatchPos = (_activeSearchMatchPos + 1) % _searchMatchTurnIndices.Count;
        SearchMatchSummary = $"{_activeSearchMatchPos + 1} / {_searchMatchTurnIndices.Count}";
        JumpToTurn(_searchMatchTurnIndices[_activeSearchMatchPos]);
    }

    private void OnSourceCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (ItemsSource is not IList list)
        {
            RebuildVisibleWindow(ItemsSource);
            return;
        }

        // Fast path: appending an active streaming turn item at the tail without altering completed historical turns.
        if (e.Action == NotifyCollectionChangedAction.Add
            && e.NewItems is { Count: 1 } added
            && e.NewStartingIndex == list.Count - 1
            && _turns.Count > 0)
        {
            if (added[0] is AssistantTurnItem { IsStreaming: true } streamingAssistant
                && !_turns[^1].IsCompleted)
            {
                _turns[^1].Items.Add(streamingAssistant);
                _visibleItems.Add(streamingAssistant);
                SyncWatchedActiveItems(_watchedActiveItems.Append(streamingAssistant));
                UpdateTurnStats(_turns.Count, _collapsedTurnCount, _expandedTurnCount, list.Count);
                return;
            }
        }

        RebuildVisibleWindow(list);
    }

    private void OnLoadEarlierClick(object? sender, RoutedEventArgs e)
    {
        if (ItemsSource is not IList || _visibleStartTurnIndex <= 0) return;

        var prevExtentY = _timelineScroller?.Extent.Height ?? 0;
        var prevOffsetY = _timelineScroller?.Offset.Y ?? 0;

        _visibleTurnLimit += ExpandWindowStep;
        RebuildVisibleWindow(ItemsSource);

        // Preserve reading position after prepending earlier turns above the current viewport.
        if (_timelineScroller is { } scroller)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_timelineScroller is null) return;
                var delta = _timelineScroller.Extent.Height - prevExtentY;
                if (delta > 0.5)
                {
                    _adjustingScroll = true;
                    try
                    {
                        _timelineScroller.Offset = new Vector(_timelineScroller.Offset.X, prevOffsetY + delta);
                    }
                    finally
                    {
                        _adjustingScroll = false;
                    }
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void UpdateHiddenEarlier(int count)
    {
        if (_hiddenEarlierCount == count && HasHiddenEarlier == (count > 0)) return;
        _hiddenEarlierCount = count;
        HasHiddenEarlier = count > 0;
        HiddenEarlierLabel = count > 0
            ? PluginText.Get($"显示更早的 {count} 条消息", $"Show {count} earlier messages")
            : "";
    }

    public IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public Thickness StreamPadding
    {
        get => GetValue(StreamPaddingProperty);
        set => SetValue(StreamPaddingProperty, value);
    }

    public double MaxContentWidth
    {
        get => GetValue(MaxContentWidthProperty);
        set => SetValue(MaxContentWidthProperty, value);
    }

    public bool IsPinnedToBottom
    {
        get => GetValue(IsPinnedToBottomProperty);
        set => SetValue(IsPinnedToBottomProperty, value);
    }

    public bool ShowJumpToBottom
    {
        get => GetValue(ShowJumpToBottomProperty);
        set => SetValue(ShowJumpToBottomProperty, value);
    }

    public ICommand? JumpToBottomCommand
    {
        get => GetValue(JumpToBottomCommandProperty);
        set => SetValue(JumpToBottomCommandProperty, value);
    }

    public string? WorkingDirectory
    {
        get => GetValue(WorkingDirectoryProperty);
        set => SetValue(WorkingDirectoryProperty, value);
    }

    public string? RemoteHostId
    {
        get => GetValue(RemoteHostIdProperty);
        set => SetValue(RemoteHostIdProperty, value);
    }

    private void SyncMarkdownImageBase()
    {
        var cache = MarkdownImageCacheService.TryCurrent;
        if (cache is not null) MarkdownServices.SetServices(this, cache.AgentServices);

        if (!string.IsNullOrWhiteSpace(RemoteHostId))
        {
            cache?.RegisterRemoteHost(RemoteHostId);
            MarkdownServices.SetImageBaseUri(this, RemoteMarkdownImageUri.BuildBaseUri(RemoteHostId, WorkingDirectory));
            return;
        }
        if (!string.IsNullOrWhiteSpace(WorkingDirectory))
        {
            cache?.AllowLocalRoot(WorkingDirectory);
            MarkdownServices.SetImageBaseUri(this, WorkingDirectory);
        }
        else
        {
            MarkdownServices.SetImageBaseUri(this, null);
        }
    }

    public ICommand? OpenPlanPreviewCommand
    {
        get => GetValue(OpenPlanPreviewCommandProperty);
        set => SetValue(OpenPlanPreviewCommandProperty, value);
    }

    /// <summary>Raised when a local file link inside rendered Markdown is clicked.</summary>
    public event EventHandler<string>? LinkOpenRequested;

    /// <summary>Raised with path plus optional 1-based line/column when a local file link inside rendered Markdown is clicked.</summary>
    public event EventHandler<ResolvedFileTarget>? LinkTargetOpenRequested;

    /// <summary>Raised when the user clicks Expand on a Plan Approval card or Plan step (#38).</summary>
    public event EventHandler<PlanPreviewRequest>? PlanPreviewRequested;

    private void OnExpandPlanCardClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: PlanApprovalCardItem { HasPlanMarkdown: true } card })
        {
            e.Handled = true;
            RaisePlanPreview(card.Title, card.PlanMarkdown!);
        }
    }

    private void OnExpandPlanStepClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: WorkStepViewModel { HasPlanContent: true } step })
        {
            e.Handled = true;
            if (!step.TryOpenPlanPreview())
            {
                RaisePlanPreview(AppLangResources.Get(AppLangResourceKind.AgentGuiPlanTitle), step.CopyablePlanMarkdown);
            }
        }
    }

    private ImageGenerationItemViewModel? _openingOriginal;

    /// <summary>
    /// Clicking an inline image thumbnail decodes the full picture and shows it in StreamMark's full-screen viewer; the
    /// full-size decode is released as soon as the viewer closes, so only thumbnails stay resident in the timeline.
    /// </summary>
    private async void OnImageThumbnailTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control { DataContext: ImageGenerationItemViewModel { CanViewOriginal: true } image } anchor) return;
        e.Handled = true;
        if (_openingOriginal is not null) return;

        _openingOriginal = image;
        ConversationOriginalImage? original = null;
        try
        {
            original = await image.LoadOriginalAsync();
        }
        finally
        {
            _openingOriginal = null;
        }

        if (original is null || !anchor.IsAttachedToVisualTree())
        {
            original?.Dispose();
            if (original is null && image.OpenImageCommand.CanExecute(null)) image.OpenImageCommand.Execute(null);
            return;
        }

        var caption = string.IsNullOrWhiteSpace(image.Prompt) ? image.AltText : image.Prompt;
        ConversationImageViewer.Show(anchor, original, caption);
    }

    private void RaisePlanPreview(string title, string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return;
        var request = new PlanPreviewRequest(title, markdown);
        if (OpenPlanPreviewCommand is { } cmd && cmd.CanExecute(request))
        {
            cmd.Execute(request);
            return;
        }
        PlanPreviewRequested?.Invoke(this, request);
    }

    private void OnMarkdownImageClicked(object? sender, ImageClickedEventArgs e) =>
        ConversationImageViewer.EnsureOverlayLayer(this);

    private void OnMarkdownLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        var resolved = !string.IsNullOrWhiteSpace(RemoteHostId)
            ? AgentMarkdownLinks.ResolveRemoteTarget(e.Url, WorkingDirectory)
            : AgentMarkdownLinks.ResolveTarget(e.Url, WorkingDirectory);
        if (resolved is not { } target) return;
        e.Handled = true;
        LinkTargetOpenRequested?.Invoke(this, target);
        LinkOpenRequested?.Invoke(this, target.Path);
    }

    private void OnTimelineTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (_timelineScroller is not null)
        {
            _timelineScroller.ScrollChanged -= OnTimelineScrollChanged;
            _timelineScroller.RemoveHandler(PointerPressedEvent, OnTimelinePointerPressed);
            _timelineScroller.RemoveHandler(PointerReleasedEvent, OnTimelinePointerReleased);
        }

        _timelineScroller = e.NameScope.Find<ScrollArea>("PART_ScrollViewer");
        if (_timelineScroller is not null)
        {
            _timelineScroller.ScrollChanged += OnTimelineScrollChanged;
            _timelineScroller.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
            _timelineScroller.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (IsPinnedToBottom)
            {
                QueueScrollToBottom(force: true);
            }
        }
    }

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e) => _pointerPressedInTimeline = true;

    private void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e) => _pointerPressedInTimeline = false;

    private void OnTopLevelPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _pointerPressedInTimeline = false;
        // Run fallback cleanup only in the Bubble phase so AgentTimelineView.OnSelectionPointerReleased
        // runs first on child Bubble and sees wasCrossDragging == true to call FocusTimelineForCopy().
        if (e.Route == RoutingStrategies.Bubble && (_selectionPointerDown || _crossDragging || IsEdgeAutoScrolling))
        {
            EndCrossDrag(e.Pointer);
        }
    }

    private void OnTimelineContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (!HasActiveModelSelection || _selectionResyncQueued) return;
        _selectionResyncQueued = true;

        void RunResync()
        {
            _selectionResyncQueued = false;
            if (_isAttached && HasActiveModelSelection)
            {
                SyncActiveSelectionToRealizedTargets();
            }
        }

        if (TopLevel.GetTopLevel(this) is { } topLevel)
        {
            topLevel.RequestAnimationFrame(_ => RunResync());
        }
        else
        {
            Dispatcher.UIThread.Post(RunResync, DispatcherPriority.Loaded);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        HideSelectionBar();
        if (_isAttached)
        {
            RefreshBlockCopyOverlayPosition();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        _pointerPressedInTimeline = false;
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.AddHandler(PointerReleasedEvent, OnTopLevelPointerReleased, RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        if (_subscribedSource is null && ItemsSource is INotifyCollectionChanged incc)
        {
            RebuildVisibleWindow(ItemsSource);
            _subscribedSource = incc;
            _subscribedSource.CollectionChanged += OnSourceCollectionChanged;
        }
        if (IsPinnedToBottom)
        {
            QueueScrollToBottom(force: true);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        HideSelectionBar();
        _trackedPointerBlockView = null;
        _lastPointerPositionInTimeline = null;
        _selectionResyncQueued = false;
        HideBlockCopyOverlay();
        ClearFocusedStandaloneBlock();
        DisposeEdgeAutoScrollTimer();
        _searchDebounceTimer?.Stop();
        _activeContextMenu?.Close(returnFocus: false);
        _activeContextMenu = null;
        _selectionPointerDown = false;
        _crossDragging = false;
        _isAttached = false;
        _pointerPressedInTimeline = false;
        UnsubscribeSource();
        ClearWatchedActiveItems();
        _topLevel?.RemoveHandler(PointerReleasedEvent, OnTopLevelPointerReleased);
        _topLevel = null;
    }

    private void OnTimelineScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // The selection moves with the text; the bar does not, so it would be left hanging in the air.
        if (e.OffsetDelta.Y != 0 || e.OffsetDelta.X != 0)
        {
            HideSelectionBar();
            RefreshBlockCopyOverlayPosition();
            if (!_adjustingScroll && _crossDragging && _selectionPointerDown)
            {
                UpdateCrossDragSelectionAt(_lastDragTimelinePoint);
            }
            else if (!_adjustingScroll && HasActiveModelSelection)
            {
                SyncActiveSelectionToRealizedTargets();
            }
        }
        if (_timelineScroller is null || _adjustingScroll) return;
        var extentY = _timelineScroller.Extent.Height;
        var viewportY = _timelineScroller.Viewport.Height;
        if (extentY <= viewportY + 1)
        {
            if (!IsPinnedToBottom) IsPinnedToBottom = true;
            return;
        }

        var distanceFromBottom = extentY - viewportY - _timelineScroller.Offset.Y;
        var maxLayoutClampDrop = Math.Max(0.0, e.ViewportDelta.Y) + Math.Max(0.0, -e.ExtentDelta.Y);

        if (e.OffsetDelta.Y < -(maxLayoutClampDrop + 1.0) && distanceFromBottom > 1.0)
        {
            if (IsPinnedToBottom) IsPinnedToBottom = false;
            return;
        }

        // Realizing the tail can grow the extent in the same pass that scrolls to the previous end.
        var reachedPreviousEnd = e.ExtentDelta.Y > 0.5 && distanceFromBottom - e.ExtentDelta.Y + e.ViewportDelta.Y <= 0.5;
        if (!IsPinnedToBottom && e.OffsetDelta.Y > 0.5 && (distanceFromBottom <= BottomPinThreshold || reachedPreviousEnd))
        {
            IsPinnedToBottom = true;
        }

        if (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5)
        {
            if (IsPinnedToBottom && !_pointerPressedInTimeline && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { _timelineScroller.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
            return;
        }

        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            var nextPinned = distanceFromBottom <= BottomPinThreshold;
            if (IsPinnedToBottom != nextPinned) IsPinnedToBottom = nextPinned;
        }
    }

    public void QueueScrollToBottom(bool force)
    {
        if (!force && _pointerPressedInTimeline) return;
        if (force) _forceScrollQueued = true;
        if (_scrollQueued) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            var forced = _forceScrollQueued;
            _scrollQueued = false;
            _forceScrollQueued = false;
            if (_timelineScroller is null) return;
            if (!forced && (!IsPinnedToBottom || _pointerPressedInTimeline)) return;
            if (forced && !IsPinnedToBottom) IsPinnedToBottom = true;
            var extentY = _timelineScroller.Extent.Height;
            var viewportY = _timelineScroller.Viewport.Height;
            var distanceFromBottom = extentY - viewportY - _timelineScroller.Offset.Y;
            if (extentY > viewportY + 0.5 && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { _timelineScroller.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
        }, DispatcherPriority.Background);
    }
}
