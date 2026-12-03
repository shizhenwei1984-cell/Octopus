using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Octopus.Mobile.Common;
using Octopus.Mobile.Localization;
using Octopus.Mobile.Shell;
using Octopus.Mobile.Voice;
using Octopus.Mobile.Workspace;
using TKCode.Arc;
using TKCode.Arc.Mobile;
using Page = TKCode.Arc.Mobile.Page;

namespace Octopus.Mobile.Conversations;

/// <summary>One GUI conversation on a host (design/ui/移动端功能扩展方案.html, G-A).</summary>
public partial class ConversationPage : Page, IClosablePage
{
    private const double BottomPinTolerance = 36;
    private const double MinTimelineBottomClearance = 136;
    private const double TimelineBottomDockMargin = 8;
    private const double TimelineBottomExtraWhitespace = 32;
    private const double PromptMultilineHeightThreshold = 68;
    /// <summary>How far above the bar the finger must go to be over "cancel" or "send" (the targets sit about this high).</summary>
    private const double TargetRise = 72;

    private readonly ConversationViewModel _viewModel;
    private readonly Control[] _overlayOrder;
    private readonly LongPress _timelineLongPress;
    private bool _composerSettingsMounted;
    private bool _pinnedToBottom = true;
    private bool _scrollQueued;
    private bool _pointerPressedInTimeline;
    private bool _adjustingScroll;
    private Point _holdOrigin;
    private bool _holding;

    public ConversationPage(ConversationViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        // Detach hidden overlay sheets (preserving XAML NameScope for FindControl/tests) before DataContext
        // propagates so entering a conversation pays zero template/layout cost for closed sheets.
        _overlayOrder = [VoiceOverlay, ComposerSettingsSheet, SelectTextSheet, ExpandedComposerSheet, OptionSheet];
        OverlayStagingHost.Children.Clear();
        // Every Markdown image in the conversation (replies and tool images) shows as a thumbnail, decoded at that size;
        // tapping one opens StreamMark's viewer with the full picture.
        StreamMark.Avalonia.Extensions.MarkdownServices.SetImageMaxSize(this, new Size(ConversationImageSegment.ThumbnailMaxWidth, ConversationImageSegment.ThumbnailMaxHeight));
        DataContext = viewModel;
        viewModel.SetPickers(
            () => MobileHost.PickImage(Avalonia.Controls.TopLevel.GetTopLevel(this)),
            () => MobileHost.PickFile(Avalonia.Controls.TopLevel.GetTopLevel(this)));
        viewModel.OptionPickerRequested += OnOptionPickerRequested;
        viewModel.AttachPickerRequested += OnAttachPickerRequested;
        viewModel.ComposerOptionsSynced += SyncEffortSliderMarks;
        viewModel.TimelineChanged += OnTimelineChanged;
        viewModel.ScrollToBottomRequested += ScrollToBottomOnEntry;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.Voice.PropertyChanged += OnVoicePropertyChanged;
        EffortSlider.ValueFormatter = FormatEffortSliderValue;
        SyncLazyOverlays();
        ScrollToBottomButton.Click += OnScrollToBottomClick;
        SelectTextCopyAllButton.Click += OnSelectTextCopyAllClick;
        SelectTextQuoteButton.Click += OnSelectTextQuoteClick;
        TimelineScroll.ScrollChanged += OnTimelineScrollChanged;
        TimelineScroll.AddHandler(PointerPressedEvent, OnTimelinePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineScroll.AddHandler(PointerReleasedEvent, OnTimelinePointerReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        TimelineScroll.AddHandler(PointerCaptureLostEvent, OnTimelinePointerCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
        _timelineLongPress = new LongPress(
            TimelineScroll,
            OnTimelineLongPress,
            delay: TimeSpan.FromMilliseconds(650),
            ignoreInteractiveControls: true,
            edgeGuard: 16,
            scrollViewer: TimelineScroll);
        PromptField.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        PromptField.GotFocus += OnPromptGotFocus;
        PromptField.SizeChanged += OnPromptFieldSizeChanged;
        ExpandedPromptField.AddHandler(KeyDownEvent, OnPromptKeyDown, RoutingStrategies.Tunnel);
        BottomDockContent.SizeChanged += OnBottomDockSizeChanged;
        HoldToTalkBar.PointerPressed += OnHoldPressed;
        HoldToTalkBar.PointerMoved += OnHoldMoved;
        HoldToTalkBar.PointerReleased += OnHoldReleased;
        HoldToTalkBar.PointerCaptureLost += OnHoldCaptureLost;
        if (viewModel.IsLoaded) ScrollToBottomOnEntry();
    }

    /// <summary>True while the model/mode/effort picker sheet is open, for tests.</summary>
    public bool IsOptionSheetOpen => OptionSheet.IsOpen;

    /// <summary>True while the unified model &amp; Codex effort slider sheet is open, for tests.</summary>
    public bool IsComposerSettingsOpen => ComposerSettingsSheet.IsOpen;

    /// <summary>True while the free text selection sheet is open, for tests.</summary>
    public bool IsSelectTextSheetOpen => SelectTextSheet.IsOpen;

    /// <summary>True while the WeChat-style expanded multiline composer sheet is open, for tests.</summary>
    public bool IsExpandedComposerOpen => ExpandedComposerSheet.IsOpen;

    /// <summary>Current bottom margin applied to the timeline content stack to clear the floating bottom dock, for tests.</summary>
    internal double TimelineBottomClearance => TimelineContentStack.Margin.Bottom;

    /// <summary>The option labels last shown in the picker sheet, for tests.</summary>
    public IReadOnlyList<string> OptionSheetLabels => [.. OptionSheet.Actions.Select(action => action.Content?.ToString() ?? "")];

    public void OnClosed()
    {
        _timelineLongPress.Dispose();
        _viewModel.OptionPickerRequested -= OnOptionPickerRequested;
        _viewModel.AttachPickerRequested -= OnAttachPickerRequested;
        _viewModel.ComposerOptionsSynced -= SyncEffortSliderMarks;
        _viewModel.TimelineChanged -= OnTimelineChanged;
        _viewModel.ScrollToBottomRequested -= ScrollToBottomOnEntry;
        _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel.Voice.PropertyChanged -= OnVoicePropertyChanged;
        ScrollToBottomButton.Click -= OnScrollToBottomClick;
        SelectTextCopyAllButton.Click -= OnSelectTextCopyAllClick;
        SelectTextQuoteButton.Click -= OnSelectTextQuoteClick;
        TimelineScroll.ScrollChanged -= OnTimelineScrollChanged;
        TimelineScroll.RemoveHandler(PointerPressedEvent, OnTimelinePointerPressed);
        TimelineScroll.RemoveHandler(PointerReleasedEvent, OnTimelinePointerReleased);
        TimelineScroll.RemoveHandler(PointerCaptureLostEvent, OnTimelinePointerCaptureLost);
        PromptField.RemoveHandler(KeyDownEvent, OnPromptKeyDown);
        PromptField.GotFocus -= OnPromptGotFocus;
        PromptField.SizeChanged -= OnPromptFieldSizeChanged;
        ExpandedPromptField.RemoveHandler(KeyDownEvent, OnPromptKeyDown);
        BottomDockContent.SizeChanged -= OnBottomDockSizeChanged;
        HoldToTalkBar.PointerPressed -= OnHoldPressed;
        HoldToTalkBar.PointerMoved -= OnHoldMoved;
        HoldToTalkBar.PointerReleased -= OnHoldReleased;
        HoldToTalkBar.PointerCaptureLost -= OnHoldCaptureLost;
        _viewModel.Dispose();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimelineBottomClearance();
        ScrollToBottomOnEntry();
    }

    /// <summary>Pins and scrolls the conversation timeline to the bottom whenever the user enters this page.</summary>
    internal void ScrollToBottomOnEntry()
    {
        _pinnedToBottom = true;
        UpdateScrollToBottomVisibility();
        UpdateTimelineBottomClearance();
        PostScrollToBottom();
    }

    private void OnBottomDockSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateTimelineBottomClearance();

    private void UpdateTimelineBottomClearance()
    {
        var dockHeight = BottomDockContent.Bounds.Height;
        var clearance = dockHeight > 0
            ? Math.Max(MinTimelineBottomClearance, Math.Ceiling(dockHeight) + TimelineBottomDockMargin + TimelineBottomExtraWhitespace)
            : MinTimelineBottomClearance;
        if (Math.Abs(TimelineContentStack.Margin.Bottom - clearance) > 0.5)
        {
            TimelineContentStack.Margin = new Thickness(14, 10, 14, clearance);
            if (_pinnedToBottom && !_pointerPressedInTimeline) PostScrollToBottom();
        }
    }

    private void OnPromptFieldSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        var wrapped = !string.IsNullOrEmpty(_viewModel.PromptText) && e.NewSize.Height > PromptMultilineHeightThreshold;
        if (_viewModel.IsPromptWrappedMultiline != wrapped) _viewModel.IsPromptWrappedMultiline = wrapped;
    }

    private void SyncLazyOverlays()
    {
        if (_viewModel.Voice.IsRecording) LazyOverlay.EnsureMounted(ActiveOverlayHost, VoiceOverlay, _overlayOrder);
        if (_viewModel.IsComposerSettingsOpen) MountComposerSettingsSheet();
        if (_viewModel.IsExpandedComposerOpen) LazyOverlay.EnsureMounted(ActiveOverlayHost, ExpandedComposerSheet, _overlayOrder);
    }

    private void MountComposerSettingsSheet()
    {
        if (LazyOverlay.EnsureMounted(ActiveOverlayHost, ComposerSettingsSheet, _overlayOrder))
        {
            _composerSettingsMounted = true;
            SyncEffortSliderMarks();
        }
    }

    private void OnVoicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VoiceComposerViewModel.IsRecording) && _viewModel.Voice.IsRecording)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, VoiceOverlay, _overlayOrder);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConversationViewModel.IsComposerSettingsOpen) && _viewModel.IsComposerSettingsOpen)
        {
            MountComposerSettingsSheet();
            return;
        }
        if (e.PropertyName != nameof(ConversationViewModel.IsExpandedComposerOpen) || !_viewModel.IsExpandedComposerOpen) return;

        // Flush any uncommitted text from the inline composer before mounting and focusing the expanded sheet.
        var currentText = PromptField.Text ?? _viewModel.PromptText;
        if (!string.Equals(_viewModel.PromptText, currentText, StringComparison.Ordinal))
        {
            _viewModel.PromptText = currentText;
        }
        LazyOverlay.EnsureMounted(ActiveOverlayHost, ExpandedComposerSheet, _overlayOrder);
        if (!string.Equals(ExpandedPromptField.Text, _viewModel.PromptText, StringComparison.Ordinal))
        {
            ExpandedPromptField.Text = _viewModel.PromptText;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_viewModel.IsExpandedComposerOpen) return;
            ExpandedPromptField.Focus();
            var textLength = ExpandedPromptField.Text?.Length ?? 0;
            ExpandedPromptField.CaretIndex = Math.Clamp(_viewModel.PromptCaretIndex, 0, textLength);
        }, DispatcherPriority.Loaded);
    }

    private void OnScrollToBottomClick(object? sender, RoutedEventArgs e) => ScrollToBottomOnEntry();

    private void UpdateScrollToBottomVisibility() => ScrollToBottomButton.IsVisible = !_pinnedToBottom;

    private string FormatEffortSliderValue(double value)
    {
        var efforts = _viewModel.Composer.Efforts;
        if (efforts.Count == 0) return "";
        var idx = Math.Clamp((int)Math.Round(value), 0, efforts.Count - 1);
        return efforts[idx].Label;
    }

    private void SyncEffortSliderMarks()
    {
        if (!_composerSettingsMounted) return;
        var efforts = _viewModel.Composer.Efforts;
        if (EffortSlider.Marks.Count == efforts.Count)
        {
            var unchanged = true;
            for (var i = 0; i < efforts.Count; i++)
            {
                if (Math.Abs(EffortSlider.Marks[i].Value - i) > 0.001
                    || !string.Equals(EffortSlider.Marks[i].Label, efforts[i].Label, StringComparison.Ordinal))
                {
                    unchanged = false;
                    break;
                }
            }
            if (unchanged) return;
        }
        EffortSlider.Marks.Clear();
        for (var i = 0; i < efforts.Count; i++)
        {
            EffortSlider.Marks.Add(new SliderMark { Value = i, Label = efforts[i].Label });
        }
    }

    // ActionSheets take their rows as controls, not from an ItemsSource.
    private void OnOptionPickerRequested(ConversationOptionKind kind, string title, IReadOnlyList<ConversationOption> options, string? current)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
        OptionSheet.Title = title;
        OptionSheet.Actions.Clear();
        foreach (var option in options)
        {
            var label = option.Id == current ? "✓ " + option.Label : option.Label;
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = label,
                Command = _viewModel.SelectOptionCommand,
                CommandParameter = new ConversationOptionChoice(kind, option.Id),
            });
        }
        OptionSheet.IsOpen = true;
    }

    private void OnAttachPickerRequested()
    {
        OptionSheet.Title = MobileLangResources.Get(
            _viewModel.Voice.IsSupported
                ? MobileLangResourceKind.ConversationPlusMenu
                : MobileLangResourceKind.ConversationAttach);
        OptionSheet.Actions.Clear();
        if (_viewModel.CanAttach && !_viewModel.IsUploading)
        {
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.ConversationAttachImage),
                Command = _viewModel.AttachImageCommand,
            });
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.ConversationAttachFile),
                Command = _viewModel.AttachFileCommand,
            });
        }
        if (_viewModel.Voice.IsSupported)
        {
            OptionSheet.Actions.Add(new ActionSheetItem
            {
                Content = MobileLangResources.Get(MobileLangResourceKind.VoiceSwitchToVoice),
                Command = _viewModel.Voice.ToggleVoiceModeCommand,
            });
        }
        if (OptionSheet.Actions.Count > 0)
        {
            LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
            OptionSheet.IsOpen = true;
        }
    }

    private void OnTimelinePointerPressed(object? sender, PointerPressedEventArgs e) => _pointerPressedInTimeline = true;

    private void OnTimelinePointerReleased(object? sender, PointerReleasedEventArgs e) => _pointerPressedInTimeline = false;

    private void OnTimelinePointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _pointerPressedInTimeline = false;

    private bool OnTimelineLongPress(StyledElement pressed)
    {
        var text = ExtractCopyableText(pressed);
        if (string.IsNullOrWhiteSpace(text)) return false;
        ShowMessageActionsPopup(text);
        return true;
    }

    internal void ShowMessageActionsPopup(string text)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, OptionSheet, _overlayOrder);
        MobileHost.Haptic(Voice.HapticKind.Light);
        OptionSheet.Title = MobileLangResources.Get(MobileLangResourceKind.ConversationMessageActions);
        OptionSheet.Actions.Clear();
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationCopyMessage),
            Command = new RelayCommand(() => _ = CopyTextAsync(text)),
        });
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationQuote),
            Command = new RelayCommand(() => QuoteIntoComposer(text)),
        });
        OptionSheet.Actions.Add(new ActionSheetItem
        {
            Content = MobileLangResources.Get(MobileLangResourceKind.ConversationSelectText),
            Command = new RelayCommand(() => OpenSelectTextSheet(text)),
        });
        OptionSheet.IsOpen = true;
    }

    private void QuoteIntoComposer(string? text)
    {
        _viewModel.AddQuote(text);
        SelectTextSheet.IsOpen = false;
    }

    private void OpenSelectTextSheet(string text)
    {
        LazyOverlay.EnsureMounted(ActiveOverlayHost, SelectTextSheet, _overlayOrder);
        SelectTextField.Text = text;
        SelectTextSheet.IsOpen = true;
    }

    /// <summary>Quotes what is selected in the sheet, or the whole text when nothing is.</summary>
    private void OnSelectTextQuoteClick(object? sender, RoutedEventArgs e)
    {
        var selected = SelectTextField.SelectedText;
        QuoteIntoComposer(string.IsNullOrWhiteSpace(selected) ? SelectTextField.Text : selected);
    }

    private void OnSelectTextCopyAllClick(object? sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(SelectTextField.Text)) return;
        SelectTextSheet.IsOpen = false;
        _ = CopyTextAsync(SelectTextField.Text);
    }

    private string? ExtractCopyableText(StyledElement pressed)
    {
        for (var element = pressed; element is not null && !ReferenceEquals(element, TimelineScroll); element = element.Parent)
        {
            switch (element.DataContext)
            {
                case ConversationMarkdownSegment segment when !string.IsNullOrWhiteSpace(segment.Text):
                    return segment.Text;
                case ConversationNoticeSegment notice when !string.IsNullOrWhiteSpace(notice.Text):
                    return notice.Text;
                case ConversationUserEntry user when !string.IsNullOrWhiteSpace(user.DisplayText):
                    return user.DisplayText;
                case ConversationAssistantEntry assistant:
                {
                    if (assistant.UsesInterleavedSegments)
                    {
                        var parts = assistant.Segments
                            .OfType<ConversationMarkdownSegment>()
                            .Select(s => s.Text)
                            .Where(t => !string.IsNullOrWhiteSpace(t))
                            .ToList();
                        if (parts.Count > 0) return string.Join("\n\n", parts);
                    }
                    if (!string.IsNullOrWhiteSpace(assistant.Text)) return assistant.Text;
                    return null;
                }
            }
        }
        return null;
    }

    private async Task CopyTextAsync(string text)
    {
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(text);
                CopyToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopiedShort));
                return;
            }
        }
        catch
        {
            // Clipboard may be unavailable on headless or restricted environments.
        }
        CopyToast.Show(MobileLangResources.Get(MobileLangResourceKind.DiagnosticsCopyUnavailable));
    }

    private void OnTimelineChanged()
    {
        if (_pinnedToBottom && !_pointerPressedInTimeline) PostScrollToBottom();
    }

    private void OnTimelineScrollChanged(object? sender, Avalonia.Controls.ScrollChangedEventArgs e)
    {
        if (_adjustingScroll) return;
        var extentY = TimelineScroll.Extent.Height;
        var viewportY = TimelineScroll.Viewport.Height;
        if (extentY <= viewportY + 1)
        {
            _pinnedToBottom = true;
            UpdateScrollToBottomVisibility();
            return;
        }

        var distanceFromBottom = extentY - viewportY - TimelineScroll.Offset.Y;
        // When Viewport grows (e.g. multi-line composer clears on send or keyboard hides) or Extent shrinks,
        // Avalonia's CoerceOffset can clamp Offset.Y down before the new Extent is applied.
        var maxLayoutClampDrop = Math.Max(0.0, e.ViewportDelta.Y) + Math.Max(0.0, -e.ExtentDelta.Y);

        if (e.OffsetDelta.Y < -(maxLayoutClampDrop + 1.0) && distanceFromBottom > 1.0)
        {
            _pinnedToBottom = false;
            UpdateScrollToBottomVisibility();
            return;
        }

        if (!_pinnedToBottom && e.OffsetDelta.Y > 0.5 && distanceFromBottom <= BottomPinTolerance)
        {
            _pinnedToBottom = true;
            UpdateScrollToBottomVisibility();
            return;
        }

        if (Math.Abs(e.ExtentDelta.Y) > 0.5 || Math.Abs(e.ViewportDelta.Y) > 0.5)
        {
            if (_pinnedToBottom && !_pointerPressedInTimeline && distanceFromBottom > 0.5)
            {
                _adjustingScroll = true;
                try { TimelineScroll.ScrollToEnd(); }
                finally { _adjustingScroll = false; }
            }
            UpdateScrollToBottomVisibility();
            return;
        }

        if (Math.Abs(e.OffsetDelta.Y) > 0.5)
        {
            _pinnedToBottom = distanceFromBottom <= BottomPinTolerance;
            UpdateScrollToBottomVisibility();
        }
    }

    private void PostScrollToBottom()
    {
        if (_scrollQueued || _pointerPressedInTimeline) return;
        _scrollQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollQueued = false;
            if (!_pinnedToBottom || _pointerPressedInTimeline) return;
            _adjustingScroll = true;
            try { TimelineScroll.ScrollToEnd(); }
            finally { _adjustingScroll = false; }
        }, DispatcherPriority.Background);
    }

    // Hold to talk: the bar captures the finger, so it keeps getting moves while the overlay is drawn over everything.
    private void OnHoldPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_holding || !e.GetCurrentPoint(HoldToTalkBar).Properties.IsLeftButtonPressed) return;
        _holding = true;
        _holdOrigin = e.GetPosition(this);
        e.Pointer.Capture(HoldToTalkBar);
        e.Handled = true;
        _viewModel.Voice.Press();
    }

    private void OnHoldMoved(object? sender, PointerEventArgs e)
    {
        if (!_holding) return;
        var at = e.GetPosition(this);
        _viewModel.Voice.Move(ZoneAt(at, _holdOrigin, Bounds.Width));
    }

    private void OnHoldReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_holding) return;
        _holding = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        _viewModel.Voice.Release();
    }

    // The system took the finger away (a call, a gesture of the OS): nothing half-heard goes anywhere.
    private void OnHoldCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_holding) return;
        _holding = false;
        _viewModel.Voice.Abort();
    }

    /// <summary>Over the bar: fill the field. Dragged up: "cancel" on the left half, "send" on the right.</summary>
    internal static VoiceZone ZoneAt(Point at, Point origin, double width) =>
        origin.Y - at.Y < TargetRise ? VoiceZone.Fill
        : at.X < width / 2 ? VoiceZone.Cancel
        : VoiceZone.Send;

    private void OnPromptGotFocus(object? sender, FocusChangedEventArgs e) => _viewModel.CollapseTaskList();

    private void OnPromptKeyDown(object? sender, KeyEventArgs e)
    {
        // Enter inserts a newline for multi-line prompts; Ctrl+Enter / Cmd+Enter sends on hardware keyboards.
        if (e.Key != Key.Enter) return;
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Meta)) return;
        if (_viewModel.CanSend)
        {
            _viewModel.SendCommand.Execute(null);
            e.Handled = true;
        }
    }
}
