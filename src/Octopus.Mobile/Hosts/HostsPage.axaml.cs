using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Octopus.Mobile.Bots;
using Octopus.Mobile.Common;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Updates;
using TKCode.Arc.Motion;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Hosts;

/// <summary>Root dashboard page: Activity inbox, Bots, Computers, and Me tabs with lazy-mount zero-detach tab switching and directional slide motion.</summary>
public partial class HostsPage : Page, IClosablePage
{
    /// <summary>How often the list is read again while the page is showing: a computer that came online shows up by itself.</summary>
    private static readonly TimeSpan Refresh = TimeSpan.FromSeconds(10);
    private static readonly SpringSpec TabSlideSpring = SpringSpec.FromVisual(0.26, 0.0);
    private const double TabSlideDistance = 24.0;

    private readonly HostsViewModel _viewModel;
    private readonly DispatcherTimer _refresh;
    private readonly Control[] _tabViews;
    private readonly bool[] _tabMounted;
    private readonly Control[] _overlayOrder;
    private readonly double[] _tabScrollOffsets = new double[4];
    private readonly TranslateTransform _tabSlideTransform = new();
    private readonly MotionValue<double> _tabSlideX;
    private int _lastTabIndex = -1;
    private bool _attached;

    public HostsPage(HostsViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        ActiveTabSlot.RenderTransform = _tabSlideTransform;
        _tabSlideX = new MotionValue<double>(ActiveTabSlot, 0.0, MotionVectors.Double);
        _tabSlideX.Changed += x => _tabSlideTransform.X = x;

        // Detach the 4 tab trees and 9 hidden overlay sheets (preserving XAML NameScope registration) before
        // DataContext propagates so startup pays zero cost for unvisited tabs and closed overlays.
        _tabViews = [ActivityTabContent, BotsTabHost, HostsTabContent, AccountTabContent];
        _tabMounted = new bool[_tabViews.Length];
        TabsStagingHost.Children.Clear();
        _overlayOrder =
        [
            AccountSheet,
            LocalSheet,
            DeviceSwitcherSheet,
            GlobalSearchSheet,
            NewBotGroupSheet,
            NewBotSheet,
            ImportBotSheet,
            QuickNewBotChatSheet,
            UpdateNotesSheet,
        ];
        OverlayStagingHost.Children.Clear();
        DataContext = viewModel;
        MountActiveTab(animate: false);
        SyncLazyOverlays();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.QuickSearch.PropertyChanged += OnQuickSearchPropertyChanged;
        viewModel.Bots.PropertyChanged += OnBotsPropertyChanged;
        viewModel.Updater.PropertyChanged += OnUpdaterPropertyChanged;

        _refresh = new DispatcherTimer { Interval = Refresh };
        _refresh.Tick += (_, _) =>
        {
            if (!MobileHost.IsBackgrounded) _ = viewModel.RefreshAsync();
        };
    }

    /// <summary>Currently active root tab view inside <see cref="ActiveTabSlot"/>, exposed for lazy-mounting tests.</summary>
    internal Control? ActiveTabView => _lastTabIndex >= 0 && _lastTabIndex < _tabViews.Length ? _tabViews[_lastTabIndex] : null;

    /// <summary>Current horizontal slide offset of <see cref="ActiveTabSlot"/>, exposed for tab transition tests.</summary>
    internal double ActiveTabSlideOffsetX => _tabSlideTransform.X;

    // Also when coming back to the dashboard from a host or terminal: what changed meanwhile is shown at once.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        MobileHost.Backgrounded += OnBackgrounded;
        MobileHost.Foregrounded += OnForegrounded;
        if (!MobileHost.IsBackgrounded)
        {
            // Defer workspace refresh past back-navigation frame 1 so popping back to HostsPage stays smooth.
            Dispatcher.UIThread.Post(() =>
            {
                if (_attached && !MobileHost.IsBackgrounded) _ = _viewModel.RefreshAsync();
            }, DispatcherPriority.Background);
            _refresh.Start();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _refresh.Stop();
    }

    /// <summary>Called when a Pop transition finishes revealing this root page: refreshes hosts without stalling the slide.</summary>
    internal void OnRevealed()
    {
        if (!_attached || !IsVisible || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty || !_attached) return;
        if (IsVisible && !MobileHost.IsBackgrounded) _refresh.Start();
        else _refresh.Stop();
    }

    public void OnClosed()
    {
        _attached = false;
        MobileHost.Backgrounded -= OnBackgrounded;
        MobileHost.Foregrounded -= OnForegrounded;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.QuickSearch.PropertyChanged -= OnQuickSearchPropertyChanged;
        _viewModel.Bots.PropertyChanged -= OnBotsPropertyChanged;
        _viewModel.Updater.PropertyChanged -= OnUpdaterPropertyChanged;
        _refresh.Stop();
        _tabSlideX.Stop();
        ActiveTabSlot.Children.Clear();
        _viewModel.Dispose();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HostsViewModel.SelectedTab):
                MountActiveTab(animate: true);
                break;
            case nameof(HostsViewModel.IsAccountOpen):
            case nameof(HostsViewModel.IsLocalOpen):
            case nameof(HostsViewModel.IsDeviceSwitcherOpen):
                SyncHostOverlays();
                break;
        }
    }

    private void OnQuickSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickSearchViewModel.IsOpen) && _viewModel.QuickSearch.IsOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, GlobalSearchSheet, _overlayOrder);
        }
    }

    private void OnBotsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(BotsTabViewModel.IsNewGroupOpen):
            case nameof(BotsTabViewModel.IsNewBotOpen):
            case nameof(BotsTabViewModel.IsImportOpen):
            case nameof(BotsTabViewModel.IsNewChatOpen):
                SyncBotOverlays();
                break;
        }
    }

    private void OnUpdaterPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MobileUpdater.IsNotesOpen) && _viewModel.Updater.IsNotesOpen)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateNotesSheet, _overlayOrder);
        }
    }

    private void SyncLazyOverlays()
    {
        SyncHostOverlays();
        if (_viewModel.QuickSearch.IsOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, GlobalSearchSheet, _overlayOrder);
        SyncBotOverlays();
        if (_viewModel.Updater.IsNotesOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, UpdateNotesSheet, _overlayOrder);
    }

    private void SyncHostOverlays()
    {
        if (_viewModel.IsAccountOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, AccountSheet, _overlayOrder);
        if (_viewModel.IsLocalOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, LocalSheet, _overlayOrder);
        if (_viewModel.IsDeviceSwitcherOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, DeviceSwitcherSheet, _overlayOrder);
    }

    private void SyncBotOverlays()
    {
        var bots = _viewModel.Bots;
        if (bots.IsNewGroupOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, NewBotGroupSheet, _overlayOrder);
        if (bots.IsNewBotOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, NewBotSheet, _overlayOrder);
        if (bots.IsImportOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, ImportBotSheet, _overlayOrder);
        if (bots.IsNewChatOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, QuickNewBotChatSheet, _overlayOrder);
    }

    private void MountActiveTab(bool animate)
    {
        var idx = Math.Clamp(_viewModel.SelectedTab, 0, _tabViews.Length - 1);
        var previousIndex = _lastTabIndex;
        var direction = previousIndex >= 0 && idx < previousIndex ? -1 : 1;
        if (previousIndex >= 0 && previousIndex < _tabScrollOffsets.Length && previousIndex != idx)
        {
            _tabScrollOffsets[previousIndex] = HomeFeedScroll.Offset.Y;
        }

        TabTitleSwap.Direction = direction;
        var changed = previousIndex != idx;
        if (!_tabMounted[idx])
        {
            _tabMounted[idx] = true;
            ActiveTabSlot.Children.Add(_tabViews[idx]);
        }
        for (var i = 0; i < _tabViews.Length; i++)
        {
            _tabViews[i].IsVisible = i == idx;
        }
        _lastTabIndex = idx;

        if (!animate || !changed || previousIndex < 0)
        {
            _tabSlideX.Jump(0.0);
            return;
        }

        HomeFeedScroll.Offset = new Vector(0, _tabScrollOffsets[idx]);

        var motionLevel = ArcMotion.GetEffectiveLevel(this);
        if (motionLevel == ArcMotionLevel.Full)
        {
            _tabSlideX.Jump(direction * TabSlideDistance);
            _ = _tabSlideX.AnimateTo(0.0, MotionSpec.Spring(TabSlideSpring));
        }
        else
        {
            _tabSlideX.Jump(0.0);
        }
    }

    private void OnBackgrounded() => Dispatcher.UIThread.Post(_refresh.Stop);

    private void OnForegrounded() => Dispatcher.UIThread.Post(() =>
    {
        if (!_attached || MobileHost.IsBackgrounded) return;
        _ = _viewModel.RefreshAsync();
        _refresh.Start();
    });
}
