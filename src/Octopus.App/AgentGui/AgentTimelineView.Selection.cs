using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.App.Localization;
using StreamMark.Avalonia;
using StreamMark.Avalonia.Rendering;
using StreamMark.Avalonia.Selection;
using StreamMark.Core.Model;
using StreamMark.Core.Parsing;
using TKCode.Arc;

namespace Octopus.App.AgentGui;

/// <summary>
/// Unified timeline text selection, edge auto-scroll, Shift+Click extension, virtualization-safe model selection,
/// copy, context menu, and floating selection bar (#173, #206, #207, #217, #218).
/// <para>
/// Coordinates selection across both user message bubbles (<see cref="SelectableTextBlock"/>) and rendered
/// assistant Markdown replies (<see cref="MarkdownView"/>), supporting single-message drag, double-click word
/// selection, triple-click paragraph selection, cross-message drag with smooth viewport-edge auto-scroll,
/// Shift+Click range extension (including across recycled/collapsed historical turns), <c>⌘C</c>/<c>Ctrl+C</c>
/// dual-format (HTML + plain text) copy with focused standalone-box fallback, and a unified right-click context menu.
/// </para>
/// </summary>
public partial class AgentTimelineView
{
    private const double SelectionBarGap = 12;
    private const double SelectionBarEdge = 8;
    private const double CrossDragThreshold = 4.0;

    internal const double EdgeAutoScrollZonePx = 44.0;
    internal const double EdgeAutoScrollMinSpeedPxPerSec = 45.0;
    internal const double EdgeAutoScrollMaxInsideSpeedPxPerSec = 520.0;
    internal const double EdgeAutoScrollMaxOutsideSpeedPxPerSec = 1800.0;
    internal const double EdgeAutoScrollOutsideRampPx = 120.0;
    private static readonly TimeSpan EdgeAutoScrollInterval = TimeSpan.FromMilliseconds(16);

    public static readonly StyledProperty<ICommand?> QuoteSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(QuoteSelectionCommand));

    public static readonly StyledProperty<ICommand?> SideQuestSelectionCommandProperty =
        AvaloniaProperty.Register<AgentTimelineView, ICommand?>(nameof(SideQuestSelectionCommand));

    internal enum TimelineTargetKind : byte
    {
        UserText,
        MarkdownBlock,
        AssistantError,
        ControlFallback,
    }

    /// <summary>
    /// View-independent identity for a selectable message or Markdown segment so selection anchors and ranges
    /// remain valid even after visual containers scroll off-screen, are recycled, or collapse (#217, #98).
    /// </summary>
    internal readonly struct TimelineTargetKey(object owner, TimelineTargetKind kind) : IEquatable<TimelineTargetKey>
    {
        public object Owner { get; } = owner;
        public TimelineTargetKind Kind { get; } = kind;

        public bool Equals(TimelineTargetKey other) => ReferenceEquals(Owner, other.Owner) && Kind == other.Kind;
        public override bool Equals(object? obj) => obj is TimelineTargetKey other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(RuntimeHelpers.GetHashCode(Owner), (int)Kind);
        public static bool operator ==(TimelineTargetKey left, TimelineTargetKey right) => left.Equals(right);
        public static bool operator !=(TimelineTargetKey left, TimelineTargetKey right) => !left.Equals(right);
    }

    private readonly record struct SelectableTarget(
        TimelineTargetKey Key,
        Control Control,
        SelectableTextBlock? TextBlock,
        MarkdownView? Markdown)
    {
        public bool IsTextBlock => TextBlock is not null;
        public bool IsMarkdown => Markdown is not null;
    }

    private readonly record struct LogicalTarget(
        TimelineTargetKey Key,
        UserTurnItem? UserTurn,
        MarkdownBlockViewModel? MarkdownBlock,
        AssistantTurnItem? AssistantError,
        SelectableTarget? FallbackRealized);

    internal readonly record struct TimelinePosition(
        TimelineTargetKey Key,
        int TargetIndex,
        int TextOffset,
        TextPoint? MarkdownPoint)
    {
        public int CompareWithinSameKey(TimelinePosition other)
        {
            if (MarkdownPoint.HasValue && other.MarkdownPoint.HasValue)
            {
                return MarkdownPoint.Value.CompareTo(other.MarkdownPoint.Value);
            }
            return TextOffset.CompareTo(other.TextOffset);
        }
    }

    private string? _selectionText;
    private bool _selectionPointerDown;
    private bool _crossDragging;
    private Point _selectionPressPoint;
    private Point _lastDragTimelinePoint;
    private int _selectionPressTargetIndex = -1;
    private TimelinePosition? _selectionPressAnchor;
    private TimelinePosition? _lastSelectionAnchor;
    private (TimelinePosition Anchor, TimelinePosition Active)? _activeSelectionRange;
    private MenuSurface? _activeContextMenu;

    private DispatcherTimer? _edgeAutoScrollTimer;
    private long _lastAutoScrollTickTimestamp;
    private double _currentAutoScrollVelocity;

    /// <summary>Quote reply: called with the selected text (Markdown for rendered messages). No command, no button.</summary>
    public ICommand? QuoteSelectionCommand
    {
        get => GetValue(QuoteSelectionCommandProperty);
        set => SetValue(QuoteSelectionCommandProperty, value);
    }

    /// <summary>New session with the selection: called with the selected text. No command, no button.</summary>
    public ICommand? SideQuestSelectionCommand
    {
        get => GetValue(SideQuestSelectionCommandProperty);
        set => SetValue(SideQuestSelectionCommandProperty, value);
    }

    /// <summary>True while edge auto-scroll timer is actively running during drag selection (for diagnostics/tests).</summary>
    internal bool IsEdgeAutoScrolling => _edgeAutoScrollTimer?.IsEnabled == true;

    /// <summary>Current vertical edge auto-scroll velocity in px/sec (negative = up, positive = down, 0 = stopped).</summary>
    internal double CurrentEdgeAutoScrollVelocity => _currentAutoScrollVelocity;

    /// <summary>True when a model-backed selection range (cross-message or Shift+Click) is currently active.</summary>
    internal bool HasActiveModelSelection => _activeSelectionRange.HasValue;

    private void InitializeSelectionBar()
    {
        // Tunnel pointer handlers see presses/moves before child controls handle them so we can coordinate
        // cross-message selection, edge auto-scroll, and clearing stale selections while leaving links/buttons intact.
        AddHandler(PointerPressedEvent, OnSelectionPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerMovedEvent, OnSelectionPointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnSelectionPointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnTimelineSelectionKeyDown, RoutingStrategies.Tunnel, handledEventsToo: false);
        AddHandler(ContextRequestedEvent, OnTimelineContextRequested, RoutingStrategies.Tunnel, handledEventsToo: false);
    }

    /// <summary>
    /// Computes vertical auto-scroll velocity (px/sec) based on pointer Y relative to the scroll viewport bounds (#217).
    /// Returns negative values near/above the top edge, positive values near/below the bottom edge, and 0 inside the
    /// safe interior band. Speed increases monotonically as the pointer gets closer to or moves beyond an edge.
    /// </summary>
    internal static double ComputeEdgeScrollVelocityPxPerSec(
        double pointerY,
        double viewportTop,
        double viewportBottom,
        double edgeZone = EdgeAutoScrollZonePx)
    {
        var viewportHeight = viewportBottom - viewportTop;
        if (viewportHeight <= 0 || edgeZone <= 0) return 0.0;

        var effectiveZone = Math.Min(edgeZone, viewportHeight * 0.35);
        if (effectiveZone <= 0) return 0.0;

        var topThreshold = viewportTop + effectiveZone;
        if (pointerY < topThreshold)
        {
            return -ComputeEdgeSpeedMagnitude(topThreshold - pointerY, effectiveZone);
        }

        var bottomThreshold = viewportBottom - effectiveZone;
        if (pointerY > bottomThreshold)
        {
            return ComputeEdgeSpeedMagnitude(pointerY - bottomThreshold, effectiveZone);
        }

        return 0.0;
    }

    private static double ComputeEdgeSpeedMagnitude(double depthIntoZone, double effectiveZone)
    {
        if (depthIntoZone <= effectiveZone)
        {
            var ratio = Math.Clamp(depthIntoZone / effectiveZone, 0.0, 1.0);
            return EdgeAutoScrollMinSpeedPxPerSec
                + (EdgeAutoScrollMaxInsideSpeedPxPerSec - EdgeAutoScrollMinSpeedPxPerSec) * ratio * ratio;
        }

        var overshoot = depthIntoZone - effectiveZone;
        var extraRatio = Math.Clamp(overshoot / EdgeAutoScrollOutsideRampPx, 0.0, 1.0);
        return EdgeAutoScrollMaxInsideSpeedPxPerSec
            + (EdgeAutoScrollMaxOutsideSpeedPxPerSec - EdgeAutoScrollMaxInsideSpeedPxPerSec) * extraRatio;
    }

    /// <summary>Converts edge scroll velocity (px/sec) and frame delta time into a bounded pixel scroll step.</summary>
    internal static double ComputeEdgeScrollDelta(double velocityPxPerSec, double elapsedSeconds)
    {
        if (velocityPxPerSec == 0.0 || elapsedSeconds <= 0.0) return 0.0;
        var clampedDt = Math.Clamp(elapsedSeconds, 0.001, 0.1);
        return velocityPxPerSec * clampedDt;
    }

    private void OnSelectionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (IsInsideSelectionBar(e.Source) || IsInsideBlockCopyOverlay(e.Source)) return;

        var props = e.GetCurrentPoint(this).Properties;
        var isRightOrMacContextClick = props.IsRightButtonPressed
            || (OperatingSystem.IsMacOS() && props.IsLeftButtonPressed && e.KeyModifiers.HasFlag(KeyModifiers.Control));

        // Right-clicking preserves the active selection so the user can open the context menu to copy it.
        if (isRightOrMacContextClick)
        {
            HideSelectionBar();
            return;
        }

        HideSelectionBar();
        StopEdgeAutoScroll();

        if (!props.IsLeftButtonPressed) return;
        if (IsInsideInteractiveNonText(e.Source))
        {
            if (!IsInsideTrackedStandaloneBlock(e.Source))
            {
                ClearFocusedStandaloneBlock();
            }
            return;
        }

        TrackFocusedStandaloneBlock(e.Source);

        var targets = CollectSelectableTargets();
        if (targets.Count == 0) return;

        var sourceVisual = e.Source as Visual;
        var hitIndex = FindContainingTargetIndex(sourceVisual, targets);
        var point = e.GetPosition(this);

        // Double-click (word) and triple-click (paragraph) on user message / plain SelectableTextBlock.
        if (hitIndex >= 0 && targets[hitIndex].TextBlock is { } clickedBlock && e.ClickCount is 2 or 3)
        {
            _activeSelectionRange = null;
            ClearOtherSelections(targets, exceptIndex: hitIndex);
            var text = clickedBlock.Text ?? "";
            var offset = HitTestTextBlockOffset(clickedBlock, point);
            var (start, end) = e.ClickCount == 2
                ? FindWordBounds(text, offset)
                : FindParagraphBounds(text, offset);
            clickedBlock.SelectionStart = start;
            clickedBlock.SelectionEnd = end;
            clickedBlock.Focus();
            _selectionPointerDown = false;
            _crossDragging = false;
            _lastSelectionAnchor = new TimelinePosition(targets[hitIndex].Key, hitIndex, start, null);
            e.Handled = true;
            return;
        }

        // Shift+Click extends the selection from the stored model-backed anchor to the clicked location (#217),
        // working both within the same message and across messages even if the anchor scrolled off-screen/recycled.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && _lastSelectionAnchor is { } existingAnchor)
        {
            var logicalTargets = CollectLogicalTargets(targets);
            if (FindLogicalIndex(logicalTargets, existingAnchor.Key) >= 0)
            {
                var shiftedTarget = HitTestTimeline(point, targets, logicalTargets, preferTargetIndex: hitIndex, anchor: existingAnchor);
                if (shiftedTarget is { } active)
                {
                    ApplyModelSelectionRange(existingAnchor, active, targets, logicalTargets);
                    _selectionPointerDown = false;
                    _crossDragging = false;
                    FocusTimelineForCopy();
                    e.Handled = true;
                    return;
                }
            }
        }

        // Normal left press: clear stale selections in every other target, record model-backed drag anchor,
        // and let the native control handle single-message drag or link clicks normally.
        _activeSelectionRange = null;
        ClearOtherSelections(targets, exceptIndex: hitIndex);
        _selectionPointerDown = true;
        _crossDragging = false;
        _selectionPressPoint = point;
        _lastDragTimelinePoint = point;
        _selectionPressTargetIndex = hitIndex;
        var logical = CollectLogicalTargets(targets);
        _selectionPressAnchor = HitTestTimeline(point, targets, logical, preferTargetIndex: hitIndex, anchor: null);
        _lastSelectionAnchor = _selectionPressAnchor;
    }

    private void OnSelectionPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_selectionPointerDown) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndCrossDrag(e.Pointer);
            return;
        }

        var point = e.GetPosition(this);
        _lastDragTimelinePoint = point;

        var targets = CollectSelectableTargets();
        if (targets.Count == 0)
        {
            StopEdgeAutoScroll();
            return;
        }

        var viewportRect = GetViewportRectInTimeline();
        var edgeVelocity = ComputeEdgeScrollVelocityPxPerSec(point.Y, viewportRect.Top, viewportRect.Bottom);
        var canEdgeScroll = edgeVelocity != 0.0 && CanScrollInDirection(edgeVelocity);

        if (!_crossDragging)
        {
            var dx = point.X - _selectionPressPoint.X;
            var dy = point.Y - _selectionPressPoint.Y;
            if (dx * dx + dy * dy < CrossDragThreshold * CrossDragThreshold) return;

            if (_selectionPressTargetIndex >= 0 && _selectionPressTargetIndex < targets.Count)
            {
                var origin = targets[_selectionPressTargetIndex];
                // Keep native single-control drag while pointer stays inside the originating control AND
                // cannot edge-scroll further (either in interior or already at scroll boundary).
                if (!canEdgeScroll && TryGetTargetRect(origin.Control, out var originRect) && originRect.Contains(point))
                {
                    return;
                }

                // Snapshot the exact starting anchor from the control before taking over unified drag.
                _selectionPressAnchor = CaptureCurrentAnchor(origin, _selectionPressTargetIndex) ?? _selectionPressAnchor;
                if (_selectionPressAnchor is null) return;
                _crossDragging = true;
                _lastSelectionAnchor = _selectionPressAnchor;
                HideBlockCopyOverlay();
                e.Pointer.Capture(this);
            }
            else if (_selectionPressAnchor is not null)
            {
                _crossDragging = true;
                _lastSelectionAnchor = _selectionPressAnchor;
                HideBlockCopyOverlay();
                e.Pointer.Capture(this);
            }
            else
            {
                return;
            }
        }

        UpdateCrossDragSelectionAt(point, targets);
        UpdateEdgeAutoScrollState(edgeVelocity);
        e.Handled = true;
    }

    private void OnSelectionPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var wasCrossDragging = _crossDragging;
        EndCrossDrag(e.Pointer);

        if (wasCrossDragging)
        {
            FocusTimelineForCopy();
        }

        if (IsInsideSelectionBar(e.Source) || IsInsideBlockCopyOverlay(e.Source) || (!wasCrossDragging && IsInsideInteractiveNonText(e.Source))) return;
        if (QuoteSelectionCommand is null && SideQuestSelectionCommand is null) return;

        var source = e.Source as Visual;
        var point = e.GetPosition(this);
        // The controls settle their selection while handling the release; read it afterwards.
        Dispatcher.UIThread.Post(() => ShowSelectionBar(source, point), DispatcherPriority.Background);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_crossDragging || IsEdgeAutoScrolling)
        {
            EndCrossDrag(null);
        }
    }

    private void EndCrossDrag(IPointer? pointer)
    {
        StopEdgeAutoScroll();
        if (_crossDragging && pointer is not null && ReferenceEquals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
        _crossDragging = false;
        _selectionPointerDown = false;
    }

    private void ClearActiveModelSelection()
    {
        _activeSelectionRange = null;
        _lastSelectionAnchor = null;
        _selectionPressAnchor = null;
        _selectionPressTargetIndex = -1;
    }

    private bool CanScrollInDirection(double velocityPxPerSec)
    {
        if (_timelineScroller is null || velocityPxPerSec == 0.0) return false;
        var maxOffsetY = Math.Max(0.0, _timelineScroller.Extent.Height - _timelineScroller.Viewport.Height);
        if (maxOffsetY <= 0.5) return false;
        return velocityPxPerSec > 0.0
            ? _timelineScroller.Offset.Y < maxOffsetY - 0.5
            : _timelineScroller.Offset.Y > 0.5;
    }

    private void UpdateEdgeAutoScrollState(double velocityPxPerSec)
    {
        if (velocityPxPerSec == 0.0 || !CanScrollInDirection(velocityPxPerSec) || !_crossDragging || !_selectionPointerDown || _timelineScroller is null)
        {
            StopEdgeAutoScroll();
            return;
        }

        _currentAutoScrollVelocity = velocityPxPerSec;

        if (_edgeAutoScrollTimer is null)
        {
            _edgeAutoScrollTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = EdgeAutoScrollInterval,
            };
            _edgeAutoScrollTimer.Tick += OnEdgeAutoScrollTick;
        }

        if (!_edgeAutoScrollTimer.IsEnabled)
        {
            _lastAutoScrollTickTimestamp = Stopwatch.GetTimestamp();
            _edgeAutoScrollTimer.Start();
        }
    }

    private void StopEdgeAutoScroll()
    {
        _currentAutoScrollVelocity = 0.0;
        if (_edgeAutoScrollTimer is { IsEnabled: true })
        {
            _edgeAutoScrollTimer.Stop();
        }
    }

    private void DisposeEdgeAutoScrollTimer()
    {
        _currentAutoScrollVelocity = 0.0;
        if (_edgeAutoScrollTimer is not null)
        {
            _edgeAutoScrollTimer.Stop();
            _edgeAutoScrollTimer.Tick -= OnEdgeAutoScrollTick;
            _edgeAutoScrollTimer = null;
        }
    }

    private void OnEdgeAutoScrollTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = _lastAutoScrollTickTimestamp == 0
            ? EdgeAutoScrollInterval.TotalSeconds
            : Stopwatch.GetElapsedTime(_lastAutoScrollTickTimestamp, now).TotalSeconds;
        _lastAutoScrollTickTimestamp = now;

        StepEdgeAutoScroll(elapsed);
    }

    /// <summary>
    /// Advances drag edge auto-scroll by <paramref name="elapsedSeconds"/> and updates the active selection
    /// to match the newly revealed content (#217). Exposed internally for deterministic headless testing.
    /// </summary>
    internal bool StepEdgeAutoScroll(double elapsedSeconds)
    {
        if (!_crossDragging || !_selectionPointerDown || _timelineScroller is null || !_isAttached)
        {
            StopEdgeAutoScroll();
            return false;
        }

        var viewportRect = GetViewportRectInTimeline();
        var velocity = ComputeEdgeScrollVelocityPxPerSec(_lastDragTimelinePoint.Y, viewportRect.Top, viewportRect.Bottom);
        _currentAutoScrollVelocity = velocity;
        if (velocity == 0.0)
        {
            StopEdgeAutoScroll();
            return false;
        }

        var deltaY = ComputeEdgeScrollDelta(velocity, elapsedSeconds);
        var maxOffsetY = Math.Max(0.0, _timelineScroller.Extent.Height - _timelineScroller.Viewport.Height);
        var currentOffsetY = _timelineScroller.Offset.Y;
        var nextOffsetY = Math.Clamp(currentOffsetY + deltaY, 0.0, maxOffsetY);

        var scrolled = Math.Abs(nextOffsetY - currentOffsetY) > 0.05;
        if (scrolled)
        {
            if (nextOffsetY < currentOffsetY && IsPinnedToBottom)
            {
                IsPinnedToBottom = false;
            }
            _adjustingScroll = true;
            try
            {
                _timelineScroller.Offset = new Vector(_timelineScroller.Offset.X, nextOffsetY);
            }
            finally
            {
                _adjustingScroll = false;
            }
            // Refresh visual positions immediately so hit-testing sees the scrolled geometry on this frame.
            _timelineScroller.UpdateLayout();
        }

        UpdateCrossDragSelectionAt(_lastDragTimelinePoint);
        if (!CanScrollInDirection(velocity))
        {
            StopEdgeAutoScroll();
        }
        return scrolled;
    }

    private void UpdateCrossDragSelectionAt(Point timelinePoint, List<SelectableTarget>? existingTargets = null)
    {
        if (_selectionPressAnchor is not { } anchor) return;
        var targets = existingTargets ?? CollectSelectableTargets();
        if (targets.Count == 0) return;
        var logicalTargets = CollectLogicalTargets(targets);
        var active = HitTestTimeline(timelinePoint, targets, logicalTargets, preferTargetIndex: -1, anchor: anchor);
        if (active is { } activePos)
        {
            ApplyModelSelectionRange(anchor, activePos, targets, logicalTargets);
        }
    }

    private void SyncActiveSelectionToRealizedTargets()
    {
        if (_activeSelectionRange is not { } range) return;
        var targets = CollectSelectableTargets();
        if (targets.Count == 0) return;
        var logicalTargets = CollectLogicalTargets(targets);
        ApplySelectionToRealizedTargets(range.Anchor, range.Active, targets, logicalTargets);
    }

    private void FocusTimelineForCopy()
    {
        if (!Focusable) Focusable = true;
        Focus();
    }

    private bool IsInsideSelectionBar(object? source) =>
        source is Visual visual && (ReferenceEquals(visual, SelectionBar) || SelectionBar.IsVisualAncestorOf(visual));

    private static bool IsScrollbarControl(Visual visual) =>
        visual is ScrollBar or Thumb or Track
        || visual is Control { TemplatedParent: ScrollArea, Name: "PART_VerticalTrack" or "PART_HorizontalTrack" };

    private static bool IsInsideInteractiveNonText(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Avalonia.Controls.Button or TextBox or ImageReveal or IconButton || IsScrollbarControl(visual))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsInsideTextInput(object? source)
    {
        for (var visual = source as Visual; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is TextBox) return true;
        }
        return false;
    }

    private void ShowSelectionBar(Visual? source, Point pointer)
    {
        var text = ReadSelection(source);
        if (string.IsNullOrWhiteSpace(text))
        {
            HideSelectionBar();
            return;
        }

        var canQuote = QuoteSelectionCommand?.CanExecute(text) == true;
        var canSideQuest = SideQuestSelectionCommand?.CanExecute(text) == true;
        if (!canQuote && !canSideQuest)
        {
            HideSelectionBar();
            return;
        }

        _selectionText = text;
        QuoteSelectionButton.IsVisible = canQuote;
        SideQuestSelectionButton.IsVisible = canSideQuest;

        // A control that is not visible measures to nothing, so it has to be shown before its size is known.
        SelectionBar.IsVisible = true;
        var size = MeasureMarginFreeSize(SelectionBar);
        var x = Math.Clamp(pointer.X - size.Width / 2, SelectionBarEdge, Math.Max(SelectionBarEdge, Bounds.Width - size.Width - SelectionBarEdge));
        var above = pointer.Y - size.Height - SelectionBarGap;
        var y = above >= SelectionBarEdge ? above : pointer.Y + SelectionBarGap;
        SelectionBar.Margin = new Thickness(x, y, 0, 0);
    }

    private void HideSelectionBar()
    {
        _selectionText = null;
        if (SelectionBar.IsVisible) SelectionBar.IsVisible = false;
    }

    /// <summary>
    /// Reads the current selection across all timeline messages (including off-screen, recycled, or collapsed
    /// turns covered by an active model-backed selection range) as a dual-format <see cref="RichTextPayload"/>.
    /// </summary>
    internal RichTextPayload? ReadSelectionPayload()
    {
        var realizedTargets = CollectSelectableTargets();

        if (_activeSelectionRange is { } modelRange)
        {
            var payload = ReadModelSelectionPayload(modelRange.Anchor, modelRange.Active, realizedTargets);
            if (payload is not null && (!string.IsNullOrEmpty(payload.PlainText) || !string.IsNullOrEmpty(payload.HtmlFragment)))
            {
                return payload;
            }
        }

        if (realizedTargets.Count == 0) return null;

        List<RichTextPayload>? parts = null;
        for (var i = 0; i < realizedTargets.Count; i++)
        {
            var payload = ExtractTargetSelection(realizedTargets[i]);
            if (payload is null || (string.IsNullOrEmpty(payload.PlainText) && string.IsNullOrEmpty(payload.HtmlFragment)))
            {
                continue;
            }
            parts ??= new List<RichTextPayload>(2);
            parts.Add(payload);
        }

        if (parts is null || parts.Count == 0) return null;
        return parts.Count == 1 ? parts[0] : MarkdownRichHtml.Combine(parts);
    }

    private RichTextPayload? ReadModelSelectionPayload(
        TimelinePosition anchor,
        TimelinePosition active,
        List<SelectableTarget> realizedTargets)
    {
        var logicalTargets = CollectLogicalTargets(realizedTargets);
        if (logicalTargets.Count == 0) return null;

        var anchorIdx = FindLogicalIndex(logicalTargets, anchor.Key);
        var activeIdx = FindLogicalIndex(logicalTargets, active.Key);
        if (anchorIdx < 0 || activeIdx < 0) return null;

        var isForward = anchorIdx < activeIdx || (anchorIdx == activeIdx && anchor.CompareWithinSameKey(active) <= 0);
        var (startIdx, startPos, endIdx, endPos) = isForward
            ? (anchorIdx, anchor, activeIdx, active)
            : (activeIdx, active, anchorIdx, anchor);

        var realizedByKey = new Dictionary<TimelineTargetKey, SelectableTarget>(realizedTargets.Count);
        for (var i = 0; i < realizedTargets.Count; i++)
        {
            realizedByKey.TryAdd(realizedTargets[i].Key, realizedTargets[i]);
        }

        var parts = new List<RichTextPayload>(endIdx - startIdx + 1);
        for (var i = startIdx; i <= endIdx; i++)
        {
            var entry = logicalTargets[i];
            realizedByKey.TryGetValue(entry.Key, out var realized);
            var hasRealized = realized.Control is not null;

            RichTextPayload? part;
            if (startIdx == endIdx)
            {
                part = ExtractLogicalSlice(entry, hasRealized ? realized : null, startPos, endPos, isFullItem: false);
            }
            else if (i == startIdx)
            {
                part = ExtractLogicalTail(entry, hasRealized ? realized : null, startPos);
            }
            else if (i == endIdx)
            {
                part = ExtractLogicalHead(entry, hasRealized ? realized : null, endPos);
            }
            else
            {
                // Intermediate messages scrolled off-screen, recycled, or collapsed: read complete text from model (#217).
                part = ExtractLogicalFull(entry, hasRealized ? realized : null);
            }

            if (part is not null && (!string.IsNullOrEmpty(part.PlainText) || !string.IsNullOrEmpty(part.HtmlFragment)))
            {
                parts.Add(part);
            }
        }

        if (parts.Count == 0) return null;
        return parts.Count == 1 ? parts[0] : MarkdownRichHtml.Combine(parts);
    }

    private static RichTextPayload? ExtractLogicalFull(LogicalTarget entry, SelectableTarget? realized)
    {
        if (entry.UserTurn is { } user)
        {
            var text = ResolveUserModelText(user, preferFullPrompt: true);
            return string.IsNullOrEmpty(text) ? null : MarkdownRichHtml.FromPlainText(text, inlineIfSingleParagraph: false);
        }
        if (entry.MarkdownBlock is { } md)
        {
            var text = md.Text;
            return string.IsNullOrEmpty(text) ? null : MarkdownRichHtml.FromMarkdown(text);
        }
        if (entry.AssistantError is { } err)
        {
            return string.IsNullOrEmpty(err.ErrorText) ? null : MarkdownRichHtml.FromPlainText(err.ErrorText, inlineIfSingleParagraph: false);
        }
        if (realized is { } target)
        {
            if (target.TextBlock is { Text: { Length: > 0 } t })
            {
                return MarkdownRichHtml.FromPlainText(t, inlineIfSingleParagraph: false);
            }
            if (target.Markdown is { Snapshot: { Count: > 0 } snapshot })
            {
                if (TryGetMarkdownStartPoint(snapshot) is { } s && TryGetMarkdownEndPoint(snapshot) is { } e)
                {
                    return MarkdownRichHtml.ExtractSelection(snapshot, s, e);
                }
            }
        }
        return null;
    }

    private static RichTextPayload? ExtractLogicalTail(LogicalTarget entry, SelectableTarget? realized, TimelinePosition start)
    {
        if (entry.UserTurn is { } user)
        {
            var full = ResolveUserModelText(user, preferFullPrompt: true);
            var visible = ResolveUserModelText(user, preferFullPrompt: false);
            if (string.IsNullOrEmpty(full)) return null;
            if (start.TextOffset <= 0)
            {
                return MarkdownRichHtml.FromPlainText(full, inlineIfSingleParagraph: false);
            }
            // For a collapsed long UserTurnItem (VisibleText == full[..cut] + "\n…"), any offset before the
            // ellipsis maps 1:1 into full, so slice the complete prompt tail rather than truncating at "…".
            var isCollapsedPreview = visible.Length < full.Length && visible.EndsWith("\n…", StringComparison.Ordinal);
            var prefixLen = isCollapsedPreview ? visible.Length - 2 : visible.Length;
            var sourceText = isCollapsedPreview && start.TextOffset <= prefixLen ? full : visible;
            var offset = Math.Clamp(start.TextOffset, 0, sourceText.Length);
            if (offset >= sourceText.Length) return null;
            return MarkdownRichHtml.FromPlainText(sourceText[offset..], inlineIfSingleParagraph: true);
        }
        if (entry.MarkdownBlock is { } md)
        {
            return ExtractMarkdownModelSlice(md, realized?.Markdown, start.MarkdownPoint, endPoint: null, isSingleTarget: false);
        }
        if (entry.AssistantError is { } err)
        {
            var text = err.ErrorText ?? "";
            var offset = Math.Clamp(start.TextOffset, 0, text.Length);
            return offset < text.Length ? MarkdownRichHtml.FromPlainText(text[offset..], inlineIfSingleParagraph: offset > 0) : null;
        }
        if (realized is { } target)
        {
            return ExtractRealizedRange(target, start, end: null, isSingleTarget: false);
        }
        return null;
    }

    private static RichTextPayload? ExtractLogicalHead(LogicalTarget entry, SelectableTarget? realized, TimelinePosition end)
    {
        if (entry.UserTurn is { } user)
        {
            var visible = ResolveUserModelText(user, preferFullPrompt: false);
            if (string.IsNullOrEmpty(visible)) return null;
            var offset = Math.Clamp(end.TextOffset, 0, visible.Length);
            if (offset <= 0) return null;
            var isWhole = offset >= visible.Length;
            var slice = isWhole ? ResolveUserModelText(user, preferFullPrompt: true) : visible[..offset];
            return MarkdownRichHtml.FromPlainText(slice, inlineIfSingleParagraph: !isWhole);
        }
        if (entry.MarkdownBlock is { } md)
        {
            return ExtractMarkdownModelSlice(md, realized?.Markdown, startPoint: null, end.MarkdownPoint, isSingleTarget: false);
        }
        if (entry.AssistantError is { } err)
        {
            var text = err.ErrorText ?? "";
            var offset = Math.Clamp(end.TextOffset, 0, text.Length);
            return offset > 0 ? MarkdownRichHtml.FromPlainText(text[..offset], inlineIfSingleParagraph: offset < text.Length) : null;
        }
        if (realized is { } target)
        {
            return ExtractRealizedRange(target, start: null, end: end, isSingleTarget: false);
        }
        return null;
    }

    private static RichTextPayload? ExtractLogicalSlice(
        LogicalTarget entry,
        SelectableTarget? realized,
        TimelinePosition start,
        TimelinePosition end,
        bool isFullItem)
    {
        if (entry.UserTurn is { } user)
        {
            var visible = ResolveUserModelText(user, preferFullPrompt: false);
            if (string.IsNullOrEmpty(visible)) return null;
            var s = Math.Clamp(Math.Min(start.TextOffset, end.TextOffset), 0, visible.Length);
            var e = Math.Clamp(Math.Max(start.TextOffset, end.TextOffset), s, visible.Length);
            if (s >= e) return null;
            var isWhole = s == 0 && e >= visible.Length;
            var slice = isWhole ? ResolveUserModelText(user, preferFullPrompt: true) : visible[s..e];
            return MarkdownRichHtml.FromPlainText(slice, inlineIfSingleParagraph: !isWhole && !isFullItem);
        }
        if (entry.MarkdownBlock is { } md)
        {
            return ExtractMarkdownModelSlice(md, realized?.Markdown, start.MarkdownPoint, end.MarkdownPoint, isSingleTarget: true);
        }
        if (entry.AssistantError is { } err)
        {
            var text = err.ErrorText ?? "";
            var s = Math.Clamp(Math.Min(start.TextOffset, end.TextOffset), 0, text.Length);
            var e = Math.Clamp(Math.Max(start.TextOffset, end.TextOffset), s, text.Length);
            return s < e ? MarkdownRichHtml.FromPlainText(text[s..e], inlineIfSingleParagraph: !(s == 0 && e >= text.Length)) : null;
        }
        if (realized is { } target)
        {
            return ExtractRealizedRange(target, start, end, isSingleTarget: true);
        }
        return null;
    }

    private static RichTextPayload? ExtractMarkdownModelSlice(
        MarkdownBlockViewModel md,
        MarkdownView? realizedView,
        TextPoint? startPoint,
        TextPoint? endPoint,
        bool isSingleTarget)
    {
        if (realizedView?.Snapshot is { Count: > 0 } liveSnapshot)
        {
            var s = startPoint ?? TryGetMarkdownStartPoint(liveSnapshot);
            var e = endPoint ?? TryGetMarkdownEndPoint(liveSnapshot);
            if (s is { } sp && e is { } ep)
            {
                var sliced = MarkdownRichHtml.ExtractSelection(liveSnapshot, sp, ep);
                if (!string.IsNullOrEmpty(sliced.PlainText) || !string.IsNullOrEmpty(sliced.HtmlFragment))
                {
                    return sliced;
                }
            }
        }

        // Fallback for virtualized / recycled / collapsed Markdown blocks: parse from the underlying model text!
        var source = md.Text;
        if (string.IsNullOrEmpty(source)) return null;
        if (startPoint is null && endPoint is null)
        {
            return MarkdownRichHtml.FromMarkdown(source);
        }

        var profile = AgentMarkdownLinks.Services.Profile ?? MarkdownProfile.Default;
        var parsedBlocks = MarkdownParser.Parse(source, profile);
        if (parsedBlocks.IsDefaultOrEmpty)
        {
            return isSingleTarget ? null : MarkdownRichHtml.FromMarkdown(source);
        }

        var docStart = TryGetMarkdownStartPoint(parsedBlocks);
        var docEnd = TryGetMarkdownEndPoint(parsedBlocks);
        if (docStart is null || docEnd is null) return null;

        var clampedStart = startPoint is { } st ? ClampTextPointToBlocks(parsedBlocks, st, docStart.Value, docEnd.Value) : docStart.Value;
        var clampedEnd = endPoint is { } en ? ClampTextPointToBlocks(parsedBlocks, en, docStart.Value, docEnd.Value) : docEnd.Value;
        if (clampedStart.CompareTo(clampedEnd) == 0) return null;

        var extracted = MarkdownRichHtml.ExtractSelection(parsedBlocks, clampedStart, clampedEnd);
        return !string.IsNullOrEmpty(extracted.PlainText) || !string.IsNullOrEmpty(extracted.HtmlFragment)
            ? extracted
            : null;
    }

    private static RichTextPayload? ExtractRealizedRange(
        SelectableTarget target,
        TimelinePosition? start,
        TimelinePosition? end,
        bool isSingleTarget)
    {
        if (target.TextBlock is { } block)
        {
            var full = block.Text ?? "";
            if (full.Length == 0) return null;
            var s = start is { } st ? Math.Clamp(st.TextOffset, 0, full.Length) : 0;
            var e = end is { } en ? Math.Clamp(en.TextOffset, 0, full.Length) : full.Length;
            if (s > e) (s, e) = (e, s);
            if (s >= e) return null;
            var isWhole = s == 0 && e >= full.Length;
            return MarkdownRichHtml.FromPlainText(full[s..e], inlineIfSingleParagraph: !isWhole);
        }
        if (target.Markdown is { Snapshot: { Count: > 0 } snapshot })
        {
            var s = start?.MarkdownPoint ?? TryGetMarkdownStartPoint(snapshot);
            var e = end?.MarkdownPoint ?? TryGetMarkdownEndPoint(snapshot);
            if (s is { } sp && e is { } ep && sp.CompareTo(ep) != 0)
            {
                return MarkdownRichHtml.ExtractSelection(snapshot, sp, ep);
            }
        }
        return isSingleTarget ? ExtractTargetSelection(target) : null;
    }

    private static string ResolveUserModelText(UserTurnItem user, bool preferFullPrompt)
    {
        if (preferFullPrompt)
        {
            return user.IsCollabMessage ? user.DisplayText : user.PromptText;
        }
        return user.IsCollabSignal ? user.DisplayText : user.VisibleText;
    }

    /// <summary>The text selected across the timeline (Markdown for rendered messages, plain for user messages).</summary>
    private string? ReadSelection(Visual? source)
    {
        if (ReadSelectionPayload() is { PlainText: { Length: > 0 } unified })
        {
            return unified;
        }

        // Fallback to direct ancestor inspection if a control has a selection outside the realized timeline scan.
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case TKCode.Arc.Markdown markdown when markdown.HasSelection:
                {
                    var selected = markdown.GetSelectedMarkdown();
                    return string.IsNullOrWhiteSpace(selected) ? markdown.GetSelectedText() : selected;
                }
                case SelectableTextBlock block when block.SelectionStart != block.SelectionEnd:
                    return block.SelectedText;
            }
        }
        return null;
    }

    private static RichTextPayload? ExtractTargetSelection(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            if (block.SelectionStart == block.SelectionEnd) return null;
            var text = block.SelectedText;
            if (string.IsNullOrEmpty(text))
            {
                var full = block.Text ?? "";
                var s = Math.Clamp(Math.Min(block.SelectionStart, block.SelectionEnd), 0, full.Length);
                var e = Math.Clamp(Math.Max(block.SelectionStart, block.SelectionEnd), s, full.Length);
                text = full[s..e];
            }
            if (string.IsNullOrEmpty(text)) return null;
            var fullLen = block.Text?.Length ?? 0;
            var isWhole = Math.Min(block.SelectionStart, block.SelectionEnd) == 0
                && Math.Max(block.SelectionStart, block.SelectionEnd) >= fullLen;
            return MarkdownRichHtml.FromPlainText(text, inlineIfSingleParagraph: !isWhole);
        }

        if (target.Markdown is { } view && view.Selection.Range is { } range)
        {
            if (view.Snapshot is { Count: > 0 } snapshot)
            {
                var sliced = MarkdownRichHtml.ExtractSelection(snapshot, range.Start, range.End);
                if (!string.IsNullOrEmpty(sliced.PlainText) || !string.IsNullOrEmpty(sliced.HtmlFragment))
                {
                    return sliced;
                }
            }

            var fallback = view.SelectionController.GetSelectedText();
            if (!string.IsNullOrEmpty(fallback))
            {
                return MarkdownRichHtml.FromPlainText(fallback, inlineIfSingleParagraph: true);
            }
        }

        return null;
    }

    /// <summary>
    /// Copies the active timeline selection to the clipboard (dual HTML + plain text by default,
    /// or plain-text Markdown only when <paramref name="asMarkdown"/> is true).
    /// </summary>
    internal async Task<bool> CopySelectionAsync(bool asMarkdown = false)
    {
        var payload = ReadSelectionPayload();
        if (payload is null || string.IsNullOrEmpty(payload.PlainText)) return false;
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;

        if (asMarkdown)
        {
            await RichClipboardWriter.WritePlainTextAsync(clipboard, payload.PlainText);
        }
        else
        {
            await RichClipboardWriter.WriteAsync(clipboard, payload);
        }
        return true;
    }

    /// <summary>
    /// Programmatically sets a unified selection across two realized timeline positions (used by cross-message interactions and tests).
    /// </summary>
    internal bool SelectRange(int startTargetIndex, int startOffset, int endTargetIndex, int endOffset)
    {
        var targets = CollectSelectableTargets();
        if (startTargetIndex < 0 || startTargetIndex >= targets.Count) return false;
        if (endTargetIndex < 0 || endTargetIndex >= targets.Count) return false;

        var start = MakePosition(targets[startTargetIndex], startTargetIndex, startOffset);
        var end = MakePosition(targets[endTargetIndex], endTargetIndex, endOffset);
        if (start is null || end is null) return false;

        var logical = CollectLogicalTargets(targets);
        ApplyModelSelectionRange(start.Value, end.Value, targets, logical);
        _lastSelectionAnchor = start;
        return true;
    }

    /// <summary>
    /// Programmatically sets a model-backed selection range directly by underlying model object identities,
    /// even when start, middle, or end turns are collapsed or not realized (#217).
    /// </summary>
    internal bool SelectModelRange(
        object startOwner,
        TimelineTargetKind startKind,
        int startOffset,
        TextPoint? startMarkdownPoint,
        object endOwner,
        TimelineTargetKind endKind,
        int endOffset,
        TextPoint? endMarkdownPoint)
    {
        var targets = CollectSelectableTargets();
        var logical = CollectLogicalTargets(targets);
        var startKey = new TimelineTargetKey(startOwner, startKind);
        var endKey = new TimelineTargetKey(endOwner, endKind);
        if (FindLogicalIndex(logical, startKey) < 0 || FindLogicalIndex(logical, endKey) < 0) return false;

        var anchor = new TimelinePosition(startKey, -1, startOffset, startMarkdownPoint);
        var active = new TimelinePosition(endKey, -1, endOffset, endMarkdownPoint);
        ApplyModelSelectionRange(anchor, active, targets, logical);
        _lastSelectionAnchor = anchor;
        return true;
    }

    private static TimelinePosition? MakePosition(SelectableTarget target, int index, int offset)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            return new TimelinePosition(target.Key, index, Math.Clamp(offset, 0, len), null);
        }

        if (target.Markdown is { } view)
        {
            return offset <= 0
                ? TryGetMarkdownStartPoint(view) is { } s ? new TimelinePosition(target.Key, index, 0, s) : null
                : TryGetMarkdownEndPoint(view) is { } e ? new TimelinePosition(target.Key, index, 0, e) : null;
        }
        return null;
    }

    private void OnTimelineSelectionKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var focusedElement = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (IsInsideTextInput(e.Source) || IsInsideTextInput(focusedElement))
        {
            return;
        }

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            _activeSelectionRange = null;
            ClearFocusedStandaloneBlock();
            HideSelectionBar();
            HideBlockCopyOverlay();
            ClearOtherSelections(CollectSelectableTargets(), exceptIndex: -1);
            return;
        }

        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.A && e.KeyModifiers == primary)
        {
            // Clear any prior model-backed cross-message range so Cmd/Ctrl+A + Cmd/Ctrl+C copies the newly
            // selected control instead of stale cross-message state (#217, #218).
            _activeSelectionRange = null;
            var targets = CollectSelectableTargets();
            var focusedIdx = FindContainingTargetIndex(focusedElement as Visual ?? e.Source as Visual, targets);
            if (focusedIdx >= 0)
            {
                ClearOtherSelections(targets, exceptIndex: focusedIdx);
            }
            return;
        }

        if (e.Key == Key.C && e.KeyModifiers == primary)
        {
            // Priority 1: Active text selection always wins over box copy (#206, #207, #218).
            var payload = ReadSelectionPayload();
            if (payload is not null && !string.IsNullOrEmpty(payload.PlainText))
            {
                e.Handled = true;
                if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                {
                    _ = WriteClipboardSafeAsync(clipboard, payload, plainTextOnly: false);
                }
                return;
            }

            // Priority 2 (#218): No active selection, but focus is inside a standalone box -> copy the whole box.
            if (ResolveFocusedStandaloneBlock() is { } focusedBox)
            {
                e.Handled = true;
                _ = CopyStandaloneBlockVisualSafeAsync(focusedBox);
            }
        }
    }

    private static async Task WriteClipboardSafeAsync(Avalonia.Input.Platform.IClipboard clipboard, RichTextPayload payload, bool plainTextOnly)
    {
        try
        {
            if (plainTextOnly)
            {
                await RichClipboardWriter.WritePlainTextAsync(clipboard, payload.PlainText);
            }
            else
            {
                await RichClipboardWriter.WriteAsync(clipboard, payload);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
        }
    }

    private void OnTimelineContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (e.Handled) return;
        if (IsInsideSelectionBar(e.Source) || IsInsideBlockCopyOverlay(e.Source) || IsInsideInteractiveNonText(e.Source)) return;

        var sourceVisual = e.Source as Visual;
        var menu = BuildContextMenu(sourceVisual);
        if (menu is null) return;

        _activeContextMenu?.Close(returnFocus: false);
        _activeContextMenu = menu;
        if (e.TryGetPosition(this, out var pos))
        {
            menu.OpenAt(this, pos, MenuOpenFocus.None);
        }
        else
        {
            menu.Open(this, MenuOpenFocus.First);
        }
        e.Handled = true;
    }

    /// <summary>Builds the timeline right-click menu for the current selection or the clicked message.</summary>
    internal MenuSurface? BuildContextMenu(Visual? source)
    {
        var selection = ReadSelectionPayload();
        var hasSelection = selection is not null && !string.IsNullOrEmpty(selection.PlainText);
        var targets = CollectSelectableTargets();
        var clickedIndex = FindContainingTargetIndex(source, targets);
        var clickedMessage = !hasSelection ? ResolveMessagePayload(source) : null;

        if (!hasSelection && clickedMessage is null && clickedIndex < 0)
        {
            return null;
        }

        var copyPayload = hasSelection ? selection! : clickedMessage;
        var surface = new MenuSurface();

        if (copyPayload is not null && !string.IsNullOrEmpty(copyPayload.PlainText))
        {
            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiCopy),
                Icon = ArcIcons.Copy,
                Command = new RelayCommand(() =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        _ = WriteClipboardSafeAsync(clipboard, copyPayload, plainTextOnly: false);
                    }
                }),
            });

            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiCopyAsMarkdown),
                Icon = ArcIcons.FileText,
                Command = new RelayCommand(() =>
                {
                    if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
                    {
                        _ = WriteClipboardSafeAsync(clipboard, copyPayload, plainTextOnly: true);
                    }
                }),
            });
        }

        if (clickedIndex >= 0 && clickedIndex < targets.Count)
        {
            var target = targets[clickedIndex];
            surface.Items.Add(new MenuEntry
            {
                Header = AppLangResources.Get(AppLangResourceKind.AgentGuiSelectAll),
                Icon = ArcIcons.Check,
                HasSeparatorBefore = surface.Items.Count > 0,
                Command = new RelayCommand(() =>
                {
                    var currentTargets = CollectSelectableTargets();
                    var idx = currentTargets.FindIndex(t => ReferenceEquals(t.Control, target.Control));
                    if (idx < 0) return;
                    _activeSelectionRange = null;
                    ClearOtherSelections(currentTargets, exceptIndex: idx);
                    SelectEntireTarget(currentTargets[idx]);
                    FocusTimelineForCopy();
                }),
            });
        }

        return surface.Items.Count > 0 ? surface : null;
    }

    private RichTextPayload? ResolveMessagePayload(Visual? source)
    {
        for (var visual = source; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            switch (visual.DataContext)
            {
                case UserTurnItem user:
                {
                    var text = user.IsCollabMessage ? user.Text : user.PromptText;
                    return string.IsNullOrEmpty(text) ? null : MarkdownRichHtml.FromPlainText(text);
                }
                case AssistantTurnItem assistant:
                {
                    var md = assistant.MarkdownText;
                    return string.IsNullOrEmpty(md) ? null : MarkdownRichHtml.FromMarkdown(md);
                }
            }
        }
        return null;
    }

    private List<SelectableTarget> CollectSelectableTargets()
    {
        List<SelectableTarget> result = [with(capacity: 8)];
        CollectTargetsRecursive(TimelineList, result);
        return result;
    }

    private void CollectTargetsRecursive(Visual root, List<SelectableTarget> result)
    {
        if (!root.IsVisible) return;
        if (ReferenceEquals(root, SelectionBar) || ReferenceEquals(root, BlockCopyOverlay)) return;
        if (root is TextBox or Avalonia.Controls.Button or IconButton || IsScrollbarControl(root)) return;

        if (root is SelectableTextBlock textBlock)
        {
            if (textBlock.IsEffectivelyVisible
                && !string.IsNullOrEmpty(textBlock.Text)
                && textBlock.Bounds.Width > 0
                && textBlock.Bounds.Height > 0)
            {
                var key = ResolveKeyForTextBlock(textBlock);
                result.Add(new SelectableTarget(key, textBlock, textBlock, null));
            }
            return;
        }

        if (root is MarkdownView markdownView)
        {
            if (markdownView.IsEffectivelyVisible
                && markdownView.Snapshot is { Count: > 0 }
                && markdownView.Bounds.Width > 0
                && markdownView.Bounds.Height > 0)
            {
                var key = ResolveKeyForMarkdownView(markdownView);
                result.Add(new SelectableTarget(key, markdownView, null, markdownView));
            }
            return;
        }

        foreach (var child in root.GetVisualChildren())
        {
            CollectTargetsRecursive(child, result);
        }
    }

    private TimelineTargetKey ResolveKeyForTextBlock(SelectableTextBlock textBlock)
    {
        for (var visual = (Visual?)textBlock; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            // Controls inside expanded tool details / permission cards / work steps stay keyed by control so they
            // never collide with the enclosing turn's primary UserTurnItem or AssistantTurnItem text.
            if (visual.DataContext is ToolCallItemViewModel or WorkStepViewModel or PermissionCardItem or UrlElicitationCardItem or PlanApprovalCardItem or DiffLineViewModel)
            {
                return new TimelineTargetKey(textBlock, TimelineTargetKind.ControlFallback);
            }
            if (visual.DataContext is UserTurnItem user)
            {
                return new TimelineTargetKey(user, TimelineTargetKind.UserText);
            }
            if (visual.DataContext is AssistantTurnItem assistant)
            {
                return assistant.HasError && string.Equals(textBlock.Text, assistant.ErrorText, StringComparison.Ordinal)
                    ? new TimelineTargetKey(assistant, TimelineTargetKind.AssistantError)
                    : new TimelineTargetKey(textBlock, TimelineTargetKind.ControlFallback);
            }
        }
        return new TimelineTargetKey(textBlock, TimelineTargetKind.ControlFallback);
    }

    private TimelineTargetKey ResolveKeyForMarkdownView(MarkdownView markdownView)
    {
        for (var visual = (Visual?)markdownView; visual is not null && !ReferenceEquals(visual, this); visual = visual.GetVisualParent())
        {
            if (visual is BoundMarkdown { Block: { } blockVm })
            {
                return new TimelineTargetKey(blockVm, TimelineTargetKind.MarkdownBlock);
            }
            if (visual.DataContext is WorkStepViewModel or PlanApprovalCardItem)
            {
                return new TimelineTargetKey(markdownView, TimelineTargetKind.ControlFallback);
            }
        }
        return new TimelineTargetKey(markdownView, TimelineTargetKind.ControlFallback);
    }

    /// <summary>
    /// Builds the ordered logical target list from the underlying timeline data model (<see cref="_turns"/> or
    /// <see cref="ItemsSource"/>), including turns whose visual containers are recycled, scrolled off-screen, or
    /// collapsed (#98, #217). Any extra realized fallback controls (such as expanded tool output blocks) are merged
    /// into their relative reading-order slot so selection works seamlessly everywhere.
    /// </summary>
    private List<LogicalTarget> CollectLogicalTargets(List<SelectableTarget> realizedTargets)
    {
        var result = new List<LogicalTarget>(Math.Max(8, _turns.Count * 2));
        var seen = new HashSet<TimelineTargetKey>();

        void AddEntry(LogicalTarget entry)
        {
            if (seen.Add(entry.Key))
            {
                result.Add(entry);
            }
        }

        void AppendModelItem(object item)
        {
            switch (item)
            {
                case UserTurnItem user:
                    if (user.IsRegularUserMessage || user.IsCollabTaskMessage || (user.IsCollabSignal && user.IsCollabSignalExpanded))
                    {
                        var text = ResolveUserModelText(user, preferFullPrompt: false);
                        if (!string.IsNullOrEmpty(text))
                        {
                            AddEntry(new LogicalTarget(new TimelineTargetKey(user, TimelineTargetKind.UserText), user, null, null, null));
                        }
                    }
                    break;
                case AssistantTurnItem assistant:
                    for (var s = 0; s < assistant.Segments.Count; s++)
                    {
                        if (assistant.Segments[s] is MarkdownSegment md && !string.IsNullOrEmpty(md.Block.Text))
                        {
                            AddEntry(new LogicalTarget(new TimelineTargetKey(md.Block, TimelineTargetKind.MarkdownBlock), null, md.Block, null, null));
                        }
                    }
                    if (assistant.HasError && !string.IsNullOrEmpty(assistant.ErrorText))
                    {
                        AddEntry(new LogicalTarget(new TimelineTargetKey(assistant, TimelineTargetKind.AssistantError), null, null, assistant, null));
                    }
                    break;
                case MarkdownBlockViewModel standaloneMd when !string.IsNullOrEmpty(standaloneMd.Text):
                    AddEntry(new LogicalTarget(new TimelineTargetKey(standaloneMd, TimelineTargetKind.MarkdownBlock), null, standaloneMd, null, null));
                    break;
            }
        }

        if (_turns.Count > 0)
        {
            for (var t = 0; t < _turns.Count; t++)
            {
                var turnItems = _turns[t].Items;
                for (var j = 0; j < turnItems.Count; j++)
                {
                    AppendModelItem(turnItems[j]);
                }
            }
        }
        else if (ItemsSource is { } source)
        {
            foreach (var item in source)
            {
                if (item is not null) AppendModelItem(item);
            }
        }

        // Merge any realized ControlFallback targets (e.g., expanded tool output, permission detail, thought prose)
        // at their true chronological turn/item position rather than blindly inserting at index 0 when older
        // historical turns are collapsed (#98, #217).
        var itemLocations = new Dictionary<object, (int TurnIndex, int ItemIndex)>(ReferenceEqualityComparer.Instance);
        for (var t = 0; t < _turns.Count; t++)
        {
            var turnItems = _turns[t].Items;
            for (var j = 0; j < turnItems.Count; j++)
            {
                itemLocations.TryAdd(turnItems[j], (t, j));
            }
        }

        var lastKnownLogicalIndex = -1;
        for (var i = 0; i < realizedTargets.Count; i++)
        {
            var rt = realizedTargets[i];
            var idx = FindLogicalIndex(result, rt.Key);
            if (idx >= 0)
            {
                lastKnownLogicalIndex = idx;
                continue;
            }
            if (!seen.Add(rt.Key)) continue;

            var insertAt = ResolveFallbackInsertIndex(rt.Control, i, realizedTargets, result, itemLocations, lastKnownLogicalIndex);
            result.Insert(insertAt, new LogicalTarget(rt.Key, null, null, null, rt));
            lastKnownLogicalIndex = insertAt;
        }

        return result;
    }

    private int ResolveFallbackInsertIndex(
        Control fallbackControl,
        int realizedIndex,
        List<SelectableTarget> realizedTargets,
        List<LogicalTarget> logicalResult,
        Dictionary<object, (int TurnIndex, int ItemIndex)> itemLocations,
        int lastKnownLogicalIndex)
    {
        if (TryFindOwningSegmentContext(fallbackControl, out var owningAssistant, out var owningSegmentIndex))
        {
            var segmentInsertAt = ResolveSegmentFallbackInsertIndex(owningAssistant, owningSegmentIndex, logicalResult);
            if (segmentInsertAt >= 0)
            {
                while (segmentInsertAt < logicalResult.Count && logicalResult[segmentInsertAt].FallbackRealized is not null)
                {
                    segmentInsertAt++;
                }
                return Math.Clamp(segmentInsertAt, 0, logicalResult.Count);
            }
        }

        // 1. If we already saw a preceding realized model target in this pass, insert right after it unless the
        //    owning timeline item actually belongs to a later turn.
        var ownerItem = FindOwningTimelineItem(fallbackControl);
        if (ownerItem is not null && itemLocations.TryGetValue(ownerItem, out var loc))
        {
            // Look ahead for the first realized model target belonging to the SAME owning item (e.g. a work-step
            // tool detail appearing above its AssistantTurnItem's MarkdownSegment).
            for (var next = realizedIndex + 1; next < realizedTargets.Count; next++)
            {
                var nextLogicalIdx = FindLogicalIndex(logicalResult, realizedTargets[next].Key);
                if (nextLogicalIdx < 0) continue;
                var nextOwner = FindOwningTimelineItem(realizedTargets[next].Control);
                if (ReferenceEquals(nextOwner, ownerItem))
                {
                    return nextLogicalIdx;
                }
                break;
            }

            // Otherwise locate the last logical model entry belonging to an earlier item in this turn or an earlier turn.
            var afterPrev = FindLastLogicalIndexBefore(loc.TurnIndex, loc.ItemIndex, logicalResult);
            if (afterPrev >= 0)
            {
                return Math.Clamp(Math.Max(afterPrev + 1, lastKnownLogicalIndex + 1), 0, logicalResult.Count);
            }

            // Or before the first logical model entry belonging to this item/turn or a later turn.
            var beforeNext = FindFirstLogicalIndexAtOrAfter(loc.TurnIndex, loc.ItemIndex, logicalResult);
            if (beforeNext >= 0)
            {
                return beforeNext;
            }
        }

        if (lastKnownLogicalIndex >= 0)
        {
            return Math.Clamp(lastKnownLogicalIndex + 1, 0, logicalResult.Count);
        }

        // Fallback when no preceding realized target was seen (e.g. older turns are collapsed):
        // anchor immediately before the next realized model target rather than index 0.
        for (var next = realizedIndex + 1; next < realizedTargets.Count; next++)
        {
            var nextLogicalIdx = FindLogicalIndex(logicalResult, realizedTargets[next].Key);
            if (nextLogicalIdx >= 0)
            {
                return nextLogicalIdx;
            }
        }

        return logicalResult.Count;
    }

    private bool TryFindOwningSegmentContext(
        Visual? visual,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AssistantTurnItem? assistant,
        out int segmentIndex)
    {
        AssistantSegment? segment = null;
        for (var current = visual; current is not null && !ReferenceEquals(current, this); current = current.GetVisualParent())
        {
            if (segment is null && current.DataContext is AssistantSegment candidate)
            {
                segment = candidate;
            }
            if (segment is not null && current.DataContext is AssistantTurnItem owner)
            {
                var index = owner.Segments.IndexOf(segment);
                if (index >= 0)
                {
                    assistant = owner;
                    segmentIndex = index;
                    return true;
                }
            }
        }
        assistant = null;
        segmentIndex = -1;
        return false;
    }

    private static int ResolveSegmentFallbackInsertIndex(
        AssistantTurnItem assistant,
        int segmentIndex,
        List<LogicalTarget> logicalResult)
    {
        for (var i = segmentIndex + 1; i < assistant.Segments.Count; i++)
        {
            if (assistant.Segments[i] is MarkdownSegment next && !string.IsNullOrEmpty(next.Block.Text))
            {
                var nextIndex = FindLogicalIndex(logicalResult, new TimelineTargetKey(next.Block, TimelineTargetKind.MarkdownBlock));
                if (nextIndex >= 0) return nextIndex;
            }
        }

        var errorIndex = FindLogicalIndex(logicalResult, new TimelineTargetKey(assistant, TimelineTargetKind.AssistantError));
        if (errorIndex >= 0) return errorIndex;

        for (var i = segmentIndex - 1; i >= 0; i--)
        {
            if (assistant.Segments[i] is MarkdownSegment previous && !string.IsNullOrEmpty(previous.Block.Text))
            {
                var previousIndex = FindLogicalIndex(logicalResult, new TimelineTargetKey(previous.Block, TimelineTargetKind.MarkdownBlock));
                if (previousIndex >= 0) return previousIndex + 1;
            }
        }
        return -1;
    }

    private AgentTimelineItem? FindOwningTimelineItem(Visual? visual)
    {
        for (var v = visual; v is not null && !ReferenceEquals(v, this); v = v.GetVisualParent())
        {
            if (v.DataContext is AgentTimelineItem item)
            {
                return item;
            }
        }
        return null;
    }

    private int FindLastLogicalIndexBefore(int turnIndex, int itemIndex, List<LogicalTarget> logicalResult)
    {
        for (var t = turnIndex; t >= 0; t--)
        {
            var turnItems = _turns[t].Items;
            var startJ = t == turnIndex ? itemIndex - 1 : turnItems.Count - 1;
            for (var j = startJ; j >= 0; j--)
            {
                var found = FindLastLogicalIndexForItem(turnItems[j], logicalResult);
                if (found >= 0) return found;
            }
        }
        return -1;
    }

    private int FindFirstLogicalIndexAtOrAfter(int turnIndex, int itemIndex, List<LogicalTarget> logicalResult)
    {
        for (var t = turnIndex; t < _turns.Count; t++)
        {
            var turnItems = _turns[t].Items;
            var startJ = t == turnIndex ? itemIndex : 0;
            for (var j = startJ; j < turnItems.Count; j++)
            {
                var found = FindFirstLogicalIndexForItem(turnItems[j], logicalResult);
                if (found >= 0) return found;
            }
        }
        return -1;
    }

    private static int FindFirstLogicalIndexForItem(AgentTimelineItem item, List<LogicalTarget> logicalResult)
    {
        for (var i = 0; i < logicalResult.Count; i++)
        {
            if (LogicalTargetBelongsToItem(logicalResult[i], item)) return i;
        }
        return -1;
    }

    private static int FindLastLogicalIndexForItem(AgentTimelineItem item, List<LogicalTarget> logicalResult)
    {
        for (var i = logicalResult.Count - 1; i >= 0; i--)
        {
            if (LogicalTargetBelongsToItem(logicalResult[i], item)) return i;
        }
        return -1;
    }

    private static bool LogicalTargetBelongsToItem(LogicalTarget target, AgentTimelineItem item)
    {
        if (ReferenceEquals(target.UserTurn, item) || ReferenceEquals(target.AssistantError, item)) return true;
        if (target.MarkdownBlock is { } md && item is AssistantTurnItem assistant)
        {
            for (var s = 0; s < assistant.Segments.Count; s++)
            {
                if (assistant.Segments[s] is MarkdownSegment seg && ReferenceEquals(seg.Block, md))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static int FindLogicalIndex(List<LogicalTarget> logicalTargets, TimelineTargetKey key)
    {
        for (var i = 0; i < logicalTargets.Count; i++)
        {
            if (logicalTargets[i].Key == key) return i;
        }
        return -1;
    }

    private static int FindContainingTargetIndex(Visual? source, List<SelectableTarget> targets)
    {
        for (var visual = source; visual is not null; visual = visual.GetVisualParent())
        {
            for (var i = 0; i < targets.Count; i++)
            {
                if (ReferenceEquals(visual, targets[i].Control)) return i;
            }
        }
        return -1;
    }

    private static void ClearOtherSelections(List<SelectableTarget> targets, int exceptIndex)
    {
        for (var i = 0; i < targets.Count; i++)
        {
            if (i == exceptIndex) continue;
            ClearTargetSelection(targets[i]);
        }
    }

    private static void ClearTargetSelection(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            if (block.SelectionStart != block.SelectionEnd)
            {
                block.ClearSelection();
            }
        }
        else if (target.Markdown is { } view)
        {
            if (!view.Selection.IsEmpty)
            {
                view.Selection.Clear();
            }
        }
    }

    private static void SelectEntireTarget(SelectableTarget target)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            block.SelectionStart = 0;
            block.SelectionEnd = len;
        }
        else if (target.Markdown is { } view)
        {
            if (TryGetMarkdownStartPoint(view) is { } start && TryGetMarkdownEndPoint(view) is { } end)
            {
                view.Selection.Set(start, end);
            }
            else
            {
                view.SelectionController.SelectAll();
            }
        }
    }

    private void ApplyModelSelectionRange(
        TimelinePosition anchor,
        TimelinePosition active,
        List<SelectableTarget> realizedTargets,
        List<LogicalTarget> logicalTargets)
    {
        _activeSelectionRange = (anchor, active);
        ApplySelectionToRealizedTargets(anchor, active, realizedTargets, logicalTargets);
    }

    private static void ApplySelectionToRealizedTargets(
        TimelinePosition anchor,
        TimelinePosition active,
        List<SelectableTarget> realizedTargets,
        List<LogicalTarget> logicalTargets)
    {
        var anchorIdx = FindLogicalIndex(logicalTargets, anchor.Key);
        var activeIdx = FindLogicalIndex(logicalTargets, active.Key);
        if (anchorIdx < 0 || activeIdx < 0) return;

        var isForward = anchorIdx < activeIdx || (anchorIdx == activeIdx && anchor.CompareWithinSameKey(active) <= 0);
        var (startIdx, start, endIdx, end) = isForward
            ? (anchorIdx, anchor, activeIdx, active)
            : (activeIdx, active, anchorIdx, anchor);

        for (var i = 0; i < realizedTargets.Count; i++)
        {
            var target = realizedTargets[i];
            var logicalIdx = FindLogicalIndex(logicalTargets, target.Key);
            if (logicalIdx < startIdx || logicalIdx > endIdx)
            {
                ClearTargetSelection(target);
                continue;
            }

            if (startIdx == endIdx)
            {
                ApplyWithinTarget(target, start, end);
                continue;
            }

            if (logicalIdx == startIdx)
            {
                if (target.TextBlock is { } block)
                {
                    var len = block.Text?.Length ?? 0;
                    block.SelectionStart = Math.Clamp(start.TextOffset, 0, len);
                    block.SelectionEnd = len;
                }
                else if (target.Markdown is { } view
                    && start.MarkdownPoint is { } startPt
                    && TryGetMarkdownEndPoint(view) is { } endPt)
                {
                    // Preserve true drag direction so MarkdownView.Selection.Anchor stays at the mouse-down point.
                    if (isForward) view.Selection.Set(startPt, endPt);
                    else view.Selection.Set(endPt, startPt);
                }
            }
            else if (logicalIdx == endIdx)
            {
                if (target.TextBlock is { } block)
                {
                    var len = block.Text?.Length ?? 0;
                    block.SelectionStart = 0;
                    block.SelectionEnd = Math.Clamp(end.TextOffset, 0, len);
                }
                else if (target.Markdown is { } view
                    && TryGetMarkdownStartPoint(view) is { } startPt
                    && end.MarkdownPoint is { } endPt)
                {
                    if (isForward) view.Selection.Set(startPt, endPt);
                    else view.Selection.Set(endPt, startPt);
                }
            }
            else
            {
                SelectEntireTarget(target);
            }
        }
    }

    private static void ApplyWithinTarget(SelectableTarget target, TimelinePosition start, TimelinePosition end)
    {
        if (target.TextBlock is { } block)
        {
            var len = block.Text?.Length ?? 0;
            block.SelectionStart = Math.Clamp(start.TextOffset, 0, len);
            block.SelectionEnd = Math.Clamp(end.TextOffset, 0, len);
        }
        else if (target.Markdown is { } view && start.MarkdownPoint is { } s && end.MarkdownPoint is { } e)
        {
            view.Selection.Set(s, e);
        }
    }

    private static TimelinePosition? CaptureCurrentAnchor(SelectableTarget origin, int targetIndex)
    {
        if (origin.TextBlock is { } block)
        {
            return new TimelinePosition(origin.Key, targetIndex, Math.Clamp(block.SelectionStart, 0, block.Text?.Length ?? 0), null);
        }
        if (origin.Markdown is { } view && view.Selection.Anchor is { } anchor)
        {
            return new TimelinePosition(origin.Key, targetIndex, 0, anchor);
        }
        return null;
    }

    private TimelinePosition? HitTestTimeline(
        Point timelinePoint,
        List<SelectableTarget> targets,
        List<LogicalTarget> logicalTargets,
        int preferTargetIndex,
        TimelinePosition? anchor)
    {
        if (targets.Count == 0) return null;

        if (preferTargetIndex >= 0 && preferTargetIndex < targets.Count)
        {
            var preferred = HitTestTarget(targets[preferTargetIndex], preferTargetIndex, timelinePoint);
            if (preferred is not null) return preferred;
        }

        // First check targets whose vertical band contains timelinePoint.Y (supports dragging cleanly across
        // right-aligned user bubbles and full-width assistant replies).
        var bestBandIndex = -1;
        var bestBandHorizDist = double.MaxValue;
        var rects = new Rect[targets.Count];
        var hasRect = new bool[targets.Count];

        for (var i = 0; i < targets.Count; i++)
        {
            if (!TryGetTargetRect(targets[i].Control, out var rect)) continue;
            rects[i] = rect;
            hasRect[i] = true;

            if (timelinePoint.Y >= rect.Top && timelinePoint.Y <= rect.Bottom)
            {
                var horizDist = timelinePoint.X < rect.Left
                    ? rect.Left - timelinePoint.X
                    : timelinePoint.X > rect.Right
                        ? timelinePoint.X - rect.Right
                        : 0.0;
                if (horizDist < bestBandHorizDist)
                {
                    bestBandHorizDist = horizDist;
                    bestBandIndex = i;
                }
            }
        }

        if (bestBandIndex >= 0)
        {
            return HitTestTarget(targets[bestBandIndex], bestBandIndex, timelinePoint);
        }

        // Pointer is in a vertical gap above, below, or between targets.
        var lastAbove = -1;
        var firstBelow = -1;
        for (var i = 0; i < targets.Count; i++)
        {
            if (!hasRect[i]) continue;
            if (rects[i].Bottom < timelinePoint.Y)
            {
                lastAbove = i;
            }
            else if (rects[i].Top > timelinePoint.Y && firstBelow < 0)
            {
                firstBelow = i;
            }
        }

        if (lastAbove < 0 && firstBelow >= 0)
        {
            return MakeStartPosition(targets[firstBelow], firstBelow);
        }
        if (firstBelow < 0 && lastAbove >= 0)
        {
            return MakeEndPosition(targets[lastAbove], lastAbove);
        }
        if (lastAbove >= 0 && firstBelow >= 0)
        {
            // When dragging downward, stop at the end of the upper message until entering the lower message;
            // when dragging upward, stop at the start of the lower message until entering the upper message.
            if (anchor is { } a)
            {
                var anchorLogicalIdx = FindLogicalIndex(logicalTargets, a.Key);
                var belowLogicalIdx = FindLogicalIndex(logicalTargets, targets[firstBelow].Key);
                if (anchorLogicalIdx >= 0 && belowLogicalIdx >= 0 && anchorLogicalIdx >= belowLogicalIdx)
                {
                    return MakeStartPosition(targets[firstBelow], firstBelow);
                }
            }
            return MakeEndPosition(targets[lastAbove], lastAbove);
        }

        return null;
    }

    private TimelinePosition? HitTestTarget(SelectableTarget target, int targetIndex, Point timelinePoint)
    {
        if (target.TextBlock is { } block)
        {
            var offset = HitTestTextBlockOffset(block, timelinePoint);
            return new TimelinePosition(target.Key, targetIndex, offset, null);
        }

        if (target.Markdown is { } view)
        {
            var mdPoint = HitTestMarkdownPoint(view, timelinePoint);
            return mdPoint is { } pt ? new TimelinePosition(target.Key, targetIndex, 0, pt) : null;
        }

        return null;
    }

    private int HitTestTextBlockOffset(SelectableTextBlock block, Point timelinePoint)
    {
        var text = block.Text ?? "";
        if (text.Length == 0) return 0;

        var local = this.TranslatePoint(timelinePoint, block) ?? new Point(0, 0);
        if (local.Y < 0) return 0;
        if (local.Y > block.Bounds.Height) return text.Length;

        var x = Math.Clamp(local.X - block.Padding.Left, 0, Math.Max(0, block.Bounds.Width - block.Padding.Left - block.Padding.Right));
        var y = Math.Clamp(local.Y - block.Padding.Top, 0, Math.Max(0, block.Bounds.Height - block.Padding.Top - block.Padding.Bottom));
        var hit = block.TextLayout.HitTestPoint(new Point(x, y));
        return Math.Clamp(hit.TextPosition + (hit.IsTrailing ? 1 : 0), 0, text.Length);
    }

    private TextPoint? HitTestMarkdownPoint(MarkdownView view, Point timelinePoint)
    {
        var host = (ISelectionHost)view;
        ISelectableSegment? hitSeg = null;
        ISelectableSegment? firstSeg = null;
        ISelectableSegment? lastSeg = null;
        ISelectableSegment? nearestAbove = null;
        ISelectableSegment? nearestBelow = null;
        var bestAboveBottom = double.NegativeInfinity;
        var bestBelowTop = double.PositiveInfinity;
        var bestBandHorizDist = double.MaxValue;

        foreach (var seg in host.RealizedSegments())
        {
            firstSeg ??= seg;
            lastSeg = seg;

            if (!TryGetTargetRect(seg.View, out var rect)) continue;

            if (timelinePoint.Y >= rect.Top && timelinePoint.Y <= rect.Bottom)
            {
                var horizDist = timelinePoint.X < rect.Left
                    ? rect.Left - timelinePoint.X
                    : timelinePoint.X > rect.Right
                        ? timelinePoint.X - rect.Right
                        : 0.0;
                if (horizDist < bestBandHorizDist)
                {
                    bestBandHorizDist = horizDist;
                    hitSeg = seg;
                }
            }
            else if (rect.Bottom < timelinePoint.Y && rect.Bottom > bestAboveBottom)
            {
                bestAboveBottom = rect.Bottom;
                nearestAbove = seg;
            }
            else if (rect.Top > timelinePoint.Y && rect.Top < bestBelowTop)
            {
                bestBelowTop = rect.Top;
                nearestBelow = seg;
            }
        }

        if (hitSeg is not null)
        {
            var local = this.TranslatePoint(timelinePoint, hitSeg.View) ?? new Point(0, 0);
            var clamped = new Point(
                Math.Clamp(local.X, 0, Math.Max(0, hitSeg.View.Bounds.Width)),
                Math.Clamp(local.Y, 0, Math.Max(0, hitSeg.View.Bounds.Height)));
            var offset = Math.Clamp(hitSeg.HitTest(clamped), 0, hitSeg.Text.Length);
            return hitSeg.Key.At(offset);
        }

        if (nearestAbove is not null) return nearestAbove.Key.At(nearestAbove.Text.Length);
        if (nearestBelow is not null) return nearestBelow.Key.At(0);
        if (firstSeg is not null && TryGetTargetRect(view, out var viewRect))
        {
            return timelinePoint.Y <= viewRect.Top
                ? TryGetMarkdownStartPoint(view) ?? firstSeg.Key.At(0)
                : TryGetMarkdownEndPoint(view) ?? lastSeg!.Key.At(lastSeg.Text.Length);
        }

        return TryGetMarkdownStartPoint(view);
    }

    private bool TryGetTargetRect(Visual control, out Rect rect)
    {
        var origin = control.TranslatePoint(new Point(0, 0), this);
        if (origin is not { } topLeft)
        {
            rect = default;
            return false;
        }
        rect = new Rect(topLeft, control.Bounds.Size);
        return true;
    }

    private static TimelinePosition? MakeStartPosition(SelectableTarget target, int index) =>
        target.TextBlock is not null
            ? new TimelinePosition(target.Key, index, 0, null)
            : target.Markdown is { } view && TryGetMarkdownStartPoint(view) is { } pt
                ? new TimelinePosition(target.Key, index, 0, pt)
                : null;

    private static TimelinePosition? MakeEndPosition(SelectableTarget target, int index) =>
        target.TextBlock is { } block
            ? new TimelinePosition(target.Key, index, block.Text?.Length ?? 0, null)
            : target.Markdown is { } view && TryGetMarkdownEndPoint(view) is { } pt
                ? new TimelinePosition(target.Key, index, 0, pt)
                : null;

    private static TextPoint? TryGetMarkdownStartPoint(MarkdownView view) =>
        view.Snapshot is { Count: > 0 } snapshot ? TryGetMarkdownStartPoint(snapshot) : null;

    private static TextPoint? TryGetMarkdownEndPoint(MarkdownView view) =>
        view.Snapshot is { Count: > 0 } snapshot ? TryGetMarkdownEndPoint(snapshot) : null;

    private static TextPoint? TryGetMarkdownStartPoint(StreamMark.Core.Streaming.DocumentSnapshot snapshot)
    {
        foreach (var block in snapshot.Blocks)
        {
            var segs = BlockText.Segments(block);
            if (segs.Count > 0)
            {
                return new TextPoint(0, block.Key, 0, 0);
            }
        }
        return null;
    }

    private static TextPoint? TryGetMarkdownEndPoint(StreamMark.Core.Streaming.DocumentSnapshot snapshot)
    {
        TextPoint? last = null;
        foreach (var block in snapshot.Blocks)
        {
            var segs = BlockText.Segments(block);
            if (segs.Count > 0)
            {
                last = new TextPoint(0, block.Key, segs.Count - 1, segs[^1].Length);
            }
        }
        return last;
    }

    private static TextPoint? TryGetMarkdownStartPoint(IReadOnlyList<MarkdownBlock> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var segs = BlockText.Segments(blocks[i]);
            if (segs.Count > 0)
            {
                return new TextPoint(0, blocks[i].Key, 0, 0);
            }
        }
        return null;
    }

    private static TextPoint? TryGetMarkdownEndPoint(IReadOnlyList<MarkdownBlock> blocks)
    {
        TextPoint? last = null;
        for (var i = 0; i < blocks.Count; i++)
        {
            var segs = BlockText.Segments(blocks[i]);
            if (segs.Count > 0)
            {
                last = new TextPoint(0, blocks[i].Key, segs.Count - 1, segs[^1].Length);
            }
        }
        return last;
    }

    private static TextPoint ClampTextPointToBlocks(
        IReadOnlyList<MarkdownBlock> blocks,
        TextPoint point,
        TextPoint docStart,
        TextPoint docEnd)
    {
        if (point.BlockKey < docStart.BlockKey) return docStart;
        if (point.BlockKey > docEnd.BlockKey) return docEnd;

        for (var i = 0; i < blocks.Count; i++)
        {
            var block = blocks[i];
            if (block.Key < point.BlockKey) continue;
            var segs = BlockText.Segments(block);
            if (segs.Count == 0) continue;

            if (block.Key == point.BlockKey)
            {
                var segIdx = Math.Clamp(point.Segment, 0, segs.Count - 1);
                var offset = Math.Clamp(point.Offset, 0, segs[segIdx].Length);
                return new TextPoint(0, block.Key, segIdx, offset);
            }

            // Original block key no longer exists; snap to the start of the next surviving block.
            return new TextPoint(0, block.Key, 0, 0);
        }

        return docEnd;
    }

    /// <summary>Finds word boundaries around <paramref name="offset"/> for double-click word selection.</summary>
    internal static (int Start, int End) FindWordBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var index = Math.Clamp(offset, 0, text.Length - 1);
        if (offset == text.Length && index > 0 && char.IsWhiteSpace(text[index]) && !char.IsWhiteSpace(text[index - 1]))
        {
            index--;
        }

        var kind = ClassifyWordChar(text[index]);
        var start = index;
        while (start > 0 && ClassifyWordChar(text[start - 1]) == kind) start--;
        var end = index + 1;
        while (end < text.Length && ClassifyWordChar(text[end]) == kind) end++;
        return (start, end);
    }

    /// <summary>Finds newline-delimited paragraph boundaries around <paramref name="offset"/> for triple-click selection.</summary>
    internal static (int Start, int End) FindParagraphBounds(string text, int offset)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var index = Math.Clamp(offset, 0, text.Length - 1);
        if (text[index] == '\n' && index > 0 && text[index - 1] != '\n')
        {
            index--;
        }

        var start = index;
        while (start > 0 && text[start - 1] != '\n') start--;
        var end = index;
        while (end < text.Length && text[end] != '\n') end++;
        return (start, end);
    }

    private static int ClassifyWordChar(char ch)
    {
        if (char.IsWhiteSpace(ch)) return 0;
        if (IsCjkChar(ch)) return 2;
        if (char.IsLetterOrDigit(ch) || ch == '_') return 1;
        return 3;
    }

    private static bool IsCjkChar(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3040' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private void OnQuoteSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(QuoteSelectionCommand);

    private void OnSideQuestSelectionClick(object? sender, RoutedEventArgs e) => RunSelectionCommand(SideQuestSelectionCommand);

    private void RunSelectionCommand(ICommand? command)
    {
        // Clicking away clears the selection in the control, so the text was taken when the bar appeared.
        var text = _selectionText;
        HideSelectionBar();
        if (command is not null && text is not null && command.CanExecute(text)) command.Execute(text);
    }

    /// <summary>Shortcuts while the bar is up: quote reply ⌘⇧R, new session ⌘⇧N (Ctrl on Windows and Linux).</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !SelectionBar.IsVisible) return;

        if (e.Key == Key.Escape)
        {
            HideSelectionBar();
            return;
        }

        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.KeyModifiers != (modifier | KeyModifiers.Shift)) return;
        var command = e.Key switch
        {
            Key.R when QuoteSelectionButton.IsVisible => QuoteSelectionCommand,
            Key.N when SideQuestSelectionButton.IsVisible => SideQuestSelectionCommand,
            _ => null,
        };
        if (command is null) return;
        e.Handled = true;
        RunSelectionCommand(command);
    }
}
