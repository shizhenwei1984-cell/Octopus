using System.Collections;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Viewport-realized vertical host for the chronological segments inside one assistant turn. It is nested in the
/// timeline's single outer scroller, so it uses the effective viewport instead of owning scrolling itself.
/// </summary>
public sealed class AssistantSegmentVirtualizingPanel : VirtualizingPanel
{
    // Recent short replies participate in cross-turn selection even outside the viewport.
    private const int EagerSegmentLimit = 32;
    private const double OverscanViewports = 0.5;
    private const double DefaultEstimatedItemHeight = 24.0;
    private const double EstimatedMarkdownLineHeight = 20.0;
    private const double EstimatedMarkdownPaddingHeight = 6.0;
    private const double EstimatedCollapsedWorkHeight = 30.0;
    private const double EstimatedActiveWorkHeight = 128.0;
    private const double EstimatedExpandedWorkStepHeight = 24.0;
    private const double EstimatedImageHeight = 180.0;

    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<AssistantSegmentVirtualizingPanel, double>(nameof(Spacing), 8.0);

    private static readonly AttachedProperty<object?> RecycleKeyProperty =
        AvaloniaProperty.RegisterAttached<AssistantSegmentVirtualizingPanel, Control, object?>("RecycleKey");

    private static readonly object ItemIsItsOwnContainer = new();

    private readonly List<RealizedEntry> _realized = [];
    private readonly Dictionary<object, double> _measuredHeights = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, double> _estimatedHeights = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, Stack<Control>> _recyclePool = new();
    private Rect _viewport;
    private bool _hasViewport;
    private double _measureWidth;
    private long _measurePass;

    static AssistantSegmentVirtualizingPanel()
    {
        AffectsMeasure<AssistantSegmentVirtualizingPanel>(SpacingProperty);
    }

    public AssistantSegmentVirtualizingPanel()
    {
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    private sealed class RealizedEntry(int index, Control control, object? recycleKey, bool isOwnContainer)
    {
        public int Index { get; set; } = index;
        public Control Control { get; } = control;
        public object? RecycleKey { get; } = recycleKey;
        public bool IsOwnContainer { get; } = isOwnContainer;
        public long MeasurePass { get; set; }
        public bool ForceMeasure { get; set; }
        public WorkClusterSegment? PinnedWork { get; set; }
    }

    private readonly record struct HeightCorrection(double EndBefore, double Delta);

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = Items;
        var width = ResolveMeasureWidth(availableSize);
        if (Math.Abs(width - _measureWidth) > 0.1)
        {
            _measureWidth = width;
            _measuredHeights.Clear();
            _estimatedHeights.Clear();
        }

        var measurePass = ++_measurePass;
        CaptureExpandedWorkPins();
        var corrections = width > 0 ? MeasureRetainedWork(width, measurePass) : null;
        if (items.Count == 0)
        {
            RecycleAllRealized();
            ApplyHeightCorrections(corrections);
            return default;
        }

        if (items.Count <= EagerSegmentLimit)
        {
            var measuredWidth = MeasureRange(0, items.Count - 1, width, measurePass);
            ApplyHeightCorrections(corrections);
            return new Size(measuredWidth, EstimateTotalHeight(items.Count));
        }
        var totalHeight = EstimateTotalHeight(items.Count);
        if (!_hasViewport || _viewport.Height <= 0 || _viewport.Width <= 0 || width <= 0)
        {
            RecycleUnpinnedRealized();
            ApplyHeightCorrections(corrections);
            return new Size(width, totalHeight);
        }

        var overscan = _viewport.Height * OverscanViewports;
        var viewportStart = Math.Max(0, _viewport.Top - overscan);
        var viewportEnd = Math.Min(totalHeight, _viewport.Bottom + overscan);
        var (first, last) = FindRealizationRange(items.Count, viewportStart, viewportEnd);
        if (first < 0)
        {
            RecycleUnpinnedRealized();
            ApplyHeightCorrections(corrections);
            return new Size(width, totalHeight);
        }

        var maxWidth = 0.0;
        var passes = 0;
        while (true)
        {
            maxWidth = Math.Max(maxWidth, MeasureRange(first, last, width, measurePass));
            var nextTotalHeight = EstimateTotalHeight(items.Count);
            var nextEnd = Math.Min(nextTotalHeight, _viewport.Bottom + overscan);
            var (nextFirst, nextLast) = FindRealizationRange(items.Count, viewportStart, nextEnd);
            if (nextFirst < 0 || (nextFirst == first && nextLast == last) || ++passes > items.Count + 1)
            {
                totalHeight = nextTotalHeight;
                break;
            }
            first = nextFirst;
            last = nextLast;
            totalHeight = nextTotalHeight;
        }

        RecycleOutside(first, last);
        ApplyHeightCorrections(corrections);
        return new Size(maxWidth, totalHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (_realized.Count == 0) return finalSize;
        var index = _realized[0].Index;
        var y = StartOf(index);
        var spacing = Spacing;
        for (var i = 0; i < _realized.Count; i++)
        {
            var entry = _realized[i];
            if (entry.Index >= Items.Count) break;
            while (index < entry.Index)
            {
                y += HeightForIndex(index++) + spacing;
            }
            var height = HeightForIndex(entry.Index);
            entry.Control.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height + spacing;
            index++;
        }
        return finalSize;
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                ShiftRealizedIndices(e.NewStartingIndex, e.NewItems?.Count ?? 1);
                break;
            case NotifyCollectionChangedAction.Remove:
                RemoveMeasuredHeights(e.OldItems);
                RemoveRealizedItems(e.OldStartingIndex, e.OldItems?.Count ?? 1);
                break;
            case NotifyCollectionChangedAction.Replace:
                RemoveMeasuredHeights(e.OldItems);
                RecycleRealizedRange(e.OldStartingIndex, e.OldItems?.Count ?? 1);
                break;
            case NotifyCollectionChangedAction.Reset:
                _measuredHeights.Clear();
                _estimatedHeights.Clear();
                goto case NotifyCollectionChangedAction.Move;
            case NotifyCollectionChangedAction.Move:
                RecycleAllRealized();
                break;
        }
        InvalidateMeasure();
    }

    protected override void OnItemsControlChanged(ItemsControl? oldValue)
    {
        if (ItemsControl is null)
        {
            ReleaseAllPinnedWork();
            _realized.Clear();
            _recyclePool.Clear();
            _measuredHeights.Clear();
            _estimatedHeights.Clear();
            _hasViewport = false;
            _viewport = default;
        }
    }

    protected override Control? ScrollIntoView(int index)
    {
        if (index < 0 || index >= Items.Count) return null;
        if (ContainerFromIndex(index) is { } realized)
        {
            realized.BringIntoView();
            return realized;
        }

        if (this.FindAncestorOfType<ScrollArea>() is { } scroller
            && this.TranslatePoint(new Point(0, StartOf(index)), scroller) is { } point)
        {
            scroller.Offset = new Vector(scroller.Offset.X, Math.Max(0, point.Y + scroller.Offset.Y));
        }
        return null;
    }

    protected override Control? ContainerFromIndex(int index)
    {
        var position = FindRealizedPosition(index, out var exists);
        return exists ? _realized[position].Control : null;
    }

    protected override int IndexFromContainer(Control container)
    {
        for (var i = 0; i < _realized.Count; i++)
        {
            if (ReferenceEquals(_realized[i].Control, container)) return _realized[i].Index;
        }
        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers()
    {
        for (var i = 0; i < _realized.Count; i++)
        {
            yield return _realized[i].Control;
        }
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        if (count == 0) return null;
        var fromIndex = from is Control control ? IndexFromContainer(control) : -1;
        var toIndex = fromIndex;
        switch (direction)
        {
            case NavigationDirection.First:
                toIndex = 0;
                break;
            case NavigationDirection.Last:
                toIndex = count - 1;
                break;
            case NavigationDirection.Next:
            case NavigationDirection.Down:
                ++toIndex;
                break;
            case NavigationDirection.Previous:
            case NavigationDirection.Up:
                --toIndex;
                break;
            default:
                return null;
        }

        if (fromIndex == toIndex) return from;
        if (wrap)
        {
            if (toIndex < 0) toIndex = count - 1;
            else if (toIndex >= count) toIndex = 0;
        }
        return toIndex >= 0 && toIndex < count ? ScrollIntoView(toIndex) : null;
    }

    private double ResolveMeasureWidth(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && availableSize.Width > 0) return availableSize.Width;
        return Bounds.Width > 0 ? Bounds.Width : 0;
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var viewport = e.EffectiveViewport.Intersect(new Rect(Bounds.Size));
        if (_hasViewport && _viewport == viewport) return;
        _viewport = viewport;
        _hasViewport = true;
        if (Items.Count > EagerSegmentLimit) InvalidateMeasure();
    }

    private (int First, int Last) FindRealizationRange(int count, double startY, double endY)
    {
        if (endY <= startY) return (-1, -1);
        var first = -1;
        var last = -1;
        var position = 0.0;
        for (var i = 0; i < count; i++)
        {
            var end = position + HeightForIndex(i) + (i < count - 1 ? Spacing : 0);
            if (first < 0)
            {
                if (end > startY)
                {
                    first = i;
                    if (position < endY) last = i;
                }
            }
            else if (position < endY)
            {
                last = i;
            }
            else
            {
                break;
            }
            position = end;
        }
        return first >= 0 && last >= first ? (first, last) : (-1, -1);
    }

    private double MeasureRange(int first, int last, double width, long measurePass)
    {
        var maxWidth = 0.0;
        var measuredLast = Math.Min(last, Items.Count - 1);
        for (var index = first; index <= measuredLast; index++)
        {
            if (index >= Items.Count) break;
            if (GetOrCreateEntry(index, first, measuredLast) is not { } entry) break;
            if (Items[index] is WorkClusterSegment { IsExpanded: true } work)
            {
                PinWorkPresenter(entry, work);
            }
            if (entry.MeasurePass != measurePass)
            {
                MeasureEntry(entry, index, width, measurePass, trackCorrection: false);
            }
            var desired = entry.Control.DesiredSize;
            if (double.IsFinite(desired.Width)) maxWidth = Math.Max(maxWidth, desired.Width);
        }
        return maxWidth;
    }

    private HeightCorrection? MeasureEntry(RealizedEntry entry, int index, double width, long measurePass, bool trackCorrection)
    {
        entry.MeasurePass = measurePass;
        if (index < 0 || index >= Items.Count) return null;
        var item = Items[index];
        var oldHeight = 0.0;
        var hasOldHeight = item is not null && _measuredHeights.TryGetValue(item, out oldHeight);
        var oldEnd = trackCorrection && hasOldHeight ? StartOf(index) + oldHeight : 0.0;

        entry.Control.Measure(new Size(width, double.PositiveInfinity));
        var desired = entry.Control.DesiredSize;
        if (!double.IsFinite(desired.Height) || desired.Height < 0 || item is null) return null;
        if (hasOldHeight && Math.Abs(oldHeight - desired.Height) <= 0.01) return null;

        _measuredHeights[item] = desired.Height;
        return trackCorrection && hasOldHeight
            ? new HeightCorrection(oldEnd, desired.Height - oldHeight)
            : null;
    }

    private RealizedEntry? GetOrCreateEntry(int index, int first, int last)
    {
        if (index < 0 || index >= Items.Count) return null;
        var position = FindRealizedPosition(index, out var exists);
        if (exists) return _realized[position];

        var generator = ItemContainerGenerator ?? throw new InvalidOperationException("The segment panel is not attached to an ItemsControl.");
        var item = Items[index];
        // Keep compatible presenters on the logical tree. Clearing Content first would discard the
        // recycling data template and reapply every style in the work header for each wheel step.
        if (item is WorkClusterSegment or MarkdownSegment)
        {
            for (var i = 0; i < _realized.Count; i++)
            {
                var candidate = _realized[i];
                if (candidate.Index >= first && candidate.Index <= last) continue;
                if (IsRetainedWorkPresenter(candidate)
                    || candidate.Control is not ContentPresenter { Content: AssistantSegment previous } presenter
                    || previous.GetType() != item.GetType() || presenter.IsKeyboardFocusWithin || presenter.IsPointerOver)
                {
                    continue;
                }

                var oldIndex = candidate.Index;
                candidate.Index = index;
                candidate.MeasurePass = 0;
                _realized.RemoveAt(i);
                if (i < position) position--;
                _realized.Insert(position, candidate);
                if (position != i) Children.Move(i, position);
                presenter.Content = item;
                generator.ItemContainerIndexChanged(presenter, oldIndex, index);
                return candidate;
            }
        }
        if (generator.NeedsContainer(item, index, out var recycleKey))
        {
            Control control;
            if (recycleKey is not null
                && _recyclePool.TryGetValue(recycleKey, out var pool)
                && pool.Count > 0)
            {
                control = pool.Pop();
                control.SetCurrentValue(Visual.IsVisibleProperty, true);
                generator.PrepareItemContainer(control, item, index);
            }
            else
            {
                control = generator.CreateContainer(item, index, recycleKey);
                control.SetValue(RecycleKeyProperty, recycleKey);
                generator.PrepareItemContainer(control, item, index);
            }

            var entry = InsertRealized(position, index, control, recycleKey, isOwnContainer: false);
            generator.ItemContainerPrepared(control, item, index);
            return entry;
        }

        var ownControl = (Control)item!;
        if (!ReferenceEquals(ownControl.GetValue(RecycleKeyProperty), ItemIsItsOwnContainer))
        {
            generator.PrepareItemContainer(ownControl, item, index);
            ownControl.SetValue(RecycleKeyProperty, ItemIsItsOwnContainer);
            var ownEntry = InsertRealized(position, index, ownControl, recycleKey, isOwnContainer: true);
            generator.ItemContainerPrepared(ownControl, item, index);
            ownControl.SetCurrentValue(Visual.IsVisibleProperty, true);
            return ownEntry;
        }

        ownControl.SetCurrentValue(Visual.IsVisibleProperty, true);
        return InsertRealized(position, index, ownControl, recycleKey, isOwnContainer: true);
    }

    private RealizedEntry InsertRealized(int position, int index, Control control, object? recycleKey, bool isOwnContainer)
    {
        var entry = new RealizedEntry(index, control, recycleKey, isOwnContainer);
        _realized.Insert(position, entry);
        InsertInternalChild(position, control);
        return entry;
    }

    private int FindRealizedPosition(int index, out bool exists)
    {
        var low = 0;
        var high = _realized.Count - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) / 2);
            var current = _realized[mid].Index;
            if (current == index)
            {
                exists = true;
                return mid;
            }
            if (current < index) low = mid + 1;
            else high = mid - 1;
        }
        exists = false;
        return low;
    }

    private void CaptureExpandedWorkPins()
    {
        for (var i = 0; i < _realized.Count; i++)
        {
            var entry = _realized[i];
            if (entry.Index >= 0
                && entry.Index < Items.Count
                && Items[entry.Index] is WorkClusterSegment { IsExpanded: true } work)
            {
                PinWorkPresenter(entry, work);
            }
        }
    }

    private List<HeightCorrection>? MeasureRetainedWork(double width, long measurePass)
    {
        List<HeightCorrection>? corrections = null;
        for (var i = 0; i < _realized.Count; i++)
        {
            var entry = _realized[i];
            if (entry.PinnedWork is not { } work) continue;
            if (entry.Index < 0 || entry.Index >= Items.Count || !ReferenceEquals(Items[entry.Index], work))
            {
                UnpinWorkPresenter(entry);
                continue;
            }

            if (entry.ForceMeasure)
            {
                entry.ForceMeasure = false;
                entry.Control.InvalidateMeasure();
            }
            if (MeasureEntry(entry, entry.Index, width, measurePass, trackCorrection: true) is { } correction)
            {
                corrections ??= [];
                corrections.Add(correction);
            }
            if (!work.IsExpanded)
            {
                UnpinWorkPresenter(entry);
            }
        }
        return corrections;
    }

    private bool IsRetainedWorkPresenter(RealizedEntry entry)
    {
        if (entry.PinnedWork is not null) return true;
        return entry.Index >= 0
            && entry.Index < Items.Count
            && Items[entry.Index] is WorkClusterSegment { IsExpanded: true };
    }

    private void PinWorkPresenter(RealizedEntry entry, WorkClusterSegment work)
    {
        if (ReferenceEquals(entry.PinnedWork, work)) return;
        UnpinWorkPresenter(entry);
        entry.PinnedWork = work;
        entry.ForceMeasure = true;
        work.PropertyChanged += OnPinnedWorkPropertyChanged;
    }

    private void UnpinWorkPresenter(RealizedEntry entry)
    {
        if (entry.PinnedWork is not { } work) return;
        entry.PinnedWork = null;
        entry.ForceMeasure = false;
        work.PropertyChanged -= OnPinnedWorkPropertyChanged;
    }

    private void ReleaseAllPinnedWork()
    {
        for (var i = 0; i < _realized.Count; i++)
        {
            UnpinWorkPresenter(_realized[i]);
        }
    }

    private void OnPinnedWorkPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(WorkClusterSegment.IsExpanded)
                or nameof(WorkClusterSegment.ExpandedSteps)
                or nameof(WorkClusterSegment.StepCount)
                or nameof(WorkClusterSegment.ShowLiveTicker)
                or nameof(WorkClusterSegment.LiveTicker))
        {
            for (var i = 0; i < _realized.Count; i++)
            {
                if (ReferenceEquals(_realized[i].PinnedWork, sender))
                {
                    _realized[i].ForceMeasure = true;
                }
            }
            InvalidateMeasure();
        }
    }

    private void ApplyHeightCorrections(List<HeightCorrection>? corrections)
    {
        if (corrections is not { Count: > 0 } || !_hasViewport || _viewport.Height <= 0) return;

        var extentDelta = 0.0;
        var compensation = 0.0;
        for (var i = 0; i < corrections.Count; i++)
        {
            var correction = corrections[i];
            // Ends are captured while measuring, after earlier deltas have already entered the height cache;
            // the viewport is still in pre-correction coordinates, so compare in that coordinate system.
            var originalEnd = correction.EndBefore - extentDelta;
            extentDelta += correction.Delta;
            if (originalEnd <= _viewport.Top + 0.5)
            {
                compensation += correction.Delta;
            }
        }
        if (Math.Abs(compensation) <= 0.01) return;
        if (this.FindAncestorOfType<AgentTimelineView>() is { IsPinnedToBottom: true }) return;
        if (this.FindAncestorOfType<ScrollArea>() is not { } scroller) return;

        var maxOffsetY = Math.Max(0.0, scroller.Extent.Height - scroller.Viewport.Height + extentDelta);
        var targetY = Math.Clamp(scroller.Offset.Y + compensation, 0.0, maxOffsetY);
        if (Math.Abs(targetY - scroller.Offset.Y) <= 0.01) return;
        scroller.Offset = new Vector(scroller.Offset.X, targetY);
    }

    private void RecycleOutside(int first, int last)
    {
        for (var i = _realized.Count - 1; i >= 0; i--)
        {
            var entry = _realized[i];
            var index = entry.Index;
            if ((index < first || index > last) && !IsRetainedWorkPresenter(entry)) RecycleAt(i);
        }
    }

    private void RecycleUnpinnedRealized()
    {
        for (var i = _realized.Count - 1; i >= 0; i--)
        {
            if (!IsRetainedWorkPresenter(_realized[i])) RecycleAt(i);
        }
    }

    private void RecycleAllRealized()
    {
        for (var i = _realized.Count - 1; i >= 0; i--)
        {
            RecycleAt(i);
        }
    }

    private void RecycleRealizedRange(int start, int count)
    {
        var end = start + count;
        for (var i = _realized.Count - 1; i >= 0; i--)
        {
            var index = _realized[i].Index;
            if (index >= start && index < end) RecycleAt(i);
        }
    }

    private void RemoveRealizedItems(int start, int count)
    {
        var end = start + count;
        for (var i = _realized.Count - 1; i >= 0; i--)
        {
            var index = _realized[i].Index;
            if (index >= start && index < end)
            {
                RecycleAt(i);
            }
            else if (index >= end)
            {
                ShiftEntryIndex(i, -count);
            }
        }
    }

    private void RecycleAt(int position)
    {
        var entry = _realized[position];
        UnpinWorkPresenter(entry);
        _realized.RemoveAt(position);
        if (!entry.IsOwnContainer)
        {
            ItemContainerGenerator?.ClearItemContainer(entry.Control);
            if (entry.RecycleKey is { } key)
            {
                if (!_recyclePool.TryGetValue(key, out var pool))
                {
                    pool = new Stack<Control>();
                    _recyclePool[key] = pool;
                }
                pool.Push(entry.Control);
            }
        }
        entry.Control.SetCurrentValue(Visual.IsVisibleProperty, false);
        RemoveInternalChild(entry.Control);
    }

    private void ShiftRealizedIndices(int start, int count)
    {
        for (var i = 0; i < _realized.Count; i++)
        {
            if (_realized[i].Index >= start) ShiftEntryIndex(i, count);
        }
    }

    private void ShiftEntryIndex(int position, int delta)
    {
        var entry = _realized[position];
        var oldIndex = entry.Index;
        entry.Index += delta;
        ItemContainerGenerator?.ItemContainerIndexChanged(entry.Control, oldIndex, entry.Index);
    }

    private void RemoveMeasuredHeights(IList? removedItems)
    {
        if (removedItems is null) return;
        foreach (var item in removedItems)
        {
            if (item is not null)
            {
                _measuredHeights.Remove(item);
                _estimatedHeights.Remove(item);
            }
        }
    }

    private double EstimateTotalHeight(int count)
    {
        var total = 0.0;
        for (var i = 0; i < count; i++)
        {
            total += HeightForIndex(i);
            if (i < count - 1) total += Spacing;
        }
        return total;
    }

    private double StartOf(int index)
    {
        var position = 0.0;
        for (var i = 0; i < index; i++)
        {
            position += HeightForIndex(i) + Spacing;
        }
        return position;
    }

    private double HeightForIndex(int index)
    {
        if (index < 0 || index >= Items.Count) return DefaultEstimatedItemHeight;
        var item = Items[index];
        if (item is null) return DefaultEstimatedItemHeight;
        return _measuredHeights.TryGetValue(item, out var height) ? height : EstimateHeight(item);
    }

    private double EstimateHeight(object item)
    {
        if (item is MarkdownSegment markdown)
        {
            if (_estimatedHeights.TryGetValue(markdown, out var cached)) return cached;
            var text = markdown.Block.StaticText;
            if (text is null) return DefaultEstimatedItemHeight;
            var estimate = EstimateMarkdownHeight(text, _measureWidth);
            _estimatedHeights[markdown] = estimate;
            return estimate;
        }
        if (item is WorkClusterSegment work)
        {
            if (work.IsExpanded) return EstimatedCollapsedWorkHeight + (work.StepCount * EstimatedExpandedWorkStepHeight);
            return work.ShowLiveTicker ? EstimatedActiveWorkHeight : EstimatedCollapsedWorkHeight;
        }
        if (item is ImageSegment images)
        {
            return Math.Max(1, images.Images.Count) * EstimatedImageHeight;
        }
        return DefaultEstimatedItemHeight;
    }

    private static double EstimateMarkdownHeight(string text, double width)
    {
        if (text.Length == 0) return 1;
        var charactersPerLine = Math.Max(24.0, (Math.Max(width, 120.0) - 24.0) / 6.5);
        var visualLines = 0;
        var lineLength = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r') continue;
            if (c != '\n')
            {
                ++lineLength;
                continue;
            }
            visualLines += Math.Max(1, (int)Math.Ceiling(lineLength / charactersPerLine));
            lineLength = 0;
        }
        visualLines += Math.Max(1, (int)Math.Ceiling(lineLength / charactersPerLine));
        return EstimatedMarkdownPaddingHeight + (visualLines * EstimatedMarkdownLineHeight);
    }
}
