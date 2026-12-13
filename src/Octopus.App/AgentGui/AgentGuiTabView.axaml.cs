using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Octopus.App.Common;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Terminal.Avalonia;
using StreamMark.Avalonia.Extensions;
using StreamMark.Avalonia.Rendering;

namespace Octopus.App.AgentGui;

public partial class AgentGuiTabView : UserControl, ITabContent
{
    private AgentGuiTabViewModel? _model;
    private TextPresenter? _composerTextPresenter;
    private readonly ComposerRichPaste _richPaste;
    private bool _isAttached;
    private bool _isHostVisible = true;

    public AgentGuiTabView()
    {
        InitializeComponent();
        // Expose the shared timeline DataTemplates on AgentGuiTabView too (zero extra controls; preserves template discovery).
        DataTemplates.AddRange(TimelineView.DataTemplates);
        _richPaste = new ComposerRichPaste(ComposerInput);
        TextInputContextMenu.Attach(ComposerInput, TryPasteClipboardImageAsync);
        ComposerLayoutHelper.Attach(ComposerCard, ComposerFooterCaption);
        ComposerResizeGrip.Attach(ComposerHeightGrip, ComposerInput);
        ComposerNativeRedraw.Attach(ComposerInput);
        ComposerInput.AddHandler(KeyDownEvent, OnComposerKeyDown, RoutingStrategies.Tunnel);
        ComposerInput.TemplateApplied += OnComposerTemplateApplied;
        EnsureComposerImePreeditPresenter();
        AddHandler(KeyDownEvent, OnTabKeyDown, RoutingStrategies.Tunnel);
        SessionHistoryPopover.PropertyChanged += OnSessionHistoryPopoverPropertyChanged;
        TimelineView.LinkTargetOpenRequested += OnTimelineLinkTargetOpenRequested;
        TimelineView.PlanPreviewRequested += OnTimelinePlanPreviewRequested;
        MarkdownServices.SetServices(PlanPreviewModal, MarkdownImageCacheService.TryCurrent?.AgentServices ?? AgentMarkdownLinks.Services);
        PlanPreviewModal.AddHandler(TKCode.Arc.Markdown.LinkClickedEvent, OnPlanModalMarkdownLinkClicked);
        PlanPreviewModal.AddHandler(TextSegmentView.ImageClickedEvent, OnPlanModalImageClicked);

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDropAsync);
    }

    private void OnTimelineLinkTargetOpenRequested(object? sender, ResolvedFileTarget target) =>
        _model?.OpenMarkdownLink(target.Path, target.Line, target.Column);

    private void OnTimelinePlanPreviewRequested(object? sender, PlanPreviewRequest request) =>
        _model?.OpenPlanPreview(request.Title, request.Markdown);

    private void OnPlanModalImageClicked(object? sender, ImageClickedEventArgs e) =>
        ConversationImageViewer.EnsureOverlayLayer(this);

    private void OnPlanModalMarkdownLinkClicked(object? sender, LinkClickedEventArgs e)
    {
        if (_model is null) return;
        if (AgentMarkdownLinks.ResolveTarget(e.Url, _model.WorkingDirectory) is not { } target) return;
        e.Handled = true;
        _model.OpenMarkdownLink(target.Path, target.Line, target.Column);
    }

    private void OnPlanPreviewBackdropPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, PlanPreviewModal) && _model?.PlanPreview.IsOpen == true)
        {
            e.Handled = true;
            _model.PlanPreview.Close();
        }
    }

    private void OnTabKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;
        var primaryMod = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.M && e.KeyModifiers == primaryMod && _model.Composer.ShowModelSelector)
        {
            _model.Composer.IsModelPickerOpen = !_model.Composer.IsModelPickerOpen;
            e.Handled = true;
            return;
        }
        if (e.Key == Key.A && e.KeyModifiers == (primaryMod | KeyModifiers.Shift) && _model.CanSwitchAgent)
        {
            // Same popover as the model picker, opened to browse agents.
            if (_model.Composer.IsModelPickerOpen)
            {
                _model.Composer.IsModelPickerOpen = false;
            }
            else
            {
                _model.IsAgentPickerOpen = true;
            }
            e.Handled = true;
            return;
        }
        if (e.Key != Key.Escape) return;
        if (_model.EnginePicker is { IsOpen: true, HasOpenSubOverlay: true } picker)
        {
            // First Esc folds any open sub-overlay (permissions, mode, or provider); the next one closes the picker.
            e.Handled = true;
            picker.CloseSubOverlays();
            return;
        }
        if (_model.Composer.IsModelPickerOpen)
        {
            e.Handled = true;
            _model.Composer.IsModelPickerOpen = false;
            ComposerInput.Focus();
            return;
        }
        if (_model.PlanPreview.IsOpen)
        {
            e.Handled = true;
            _model.PlanPreview.Close();
            return;
        }
        if (_model.ScriptPreview.IsOpen)
        {
            e.Handled = true;
            _model.ScriptPreview.Close();
            return;
        }
        if (_model.IsImpactedFilesOpen)
        {
            e.Handled = true;
            _model.IsImpactedFilesOpen = false;
            return;
        }
        if (_model.IsSessionHistoryOpen)
        {
            e.Handled = true;
            _model.IsSessionHistoryOpen = false;
            return;
        }
        if (_model.IsExportMenuOpen)
        {
            e.Handled = true;
            _model.IsExportMenuOpen = false;
            return;
        }
        if (_model.IsComposerSettingsOpen)
        {
            e.Handled = true;
            _model.IsComposerSettingsOpen = false;
            ComposerInput.Focus();
        }
    }

    private void OnSessionHistoryPopoverPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TKCode.Arc.Popover.IsOpenProperty && e.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!SessionHistoryPopover.IsOpen) return;
                if (SessionHistoryPopover.Content is Visual contentVisual
                    && contentVisual.GetVisualDescendants().OfType<TKCode.Arc.SearchField>().FirstOrDefault() is { IsVisible: true } searchBox)
                {
                    searchBox.Focus();
                }
            }, DispatcherPriority.Input);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model is not null)
        {
            _model.ScrollToBottomRequested -= OnScrollToBottom;
            _model.FocusComposerRequested -= OnFocusComposerRequested;
            _model.CopyTextRequested -= OnCopyTextRequested;
            _model.PropertyChanged -= OnModelPropertyChanged;
        }
        DetachComposerImePreeditPresenter();
        _model = DataContext as AgentGuiTabViewModel;
        if (_model is not null)
        {
            EnsureComposerImePreeditPresenter();
            SyncWorkingDirectoryBase();
            _model.ScrollToBottomRequested += OnScrollToBottom;
            _model.FocusComposerRequested += OnFocusComposerRequested;
            _model.CopyTextRequested += OnCopyTextRequested;
            _model.PropertyChanged += OnModelPropertyChanged;
            if (_isAttached)
            {
                var visible = _isHostVisible && IsVisible;
                _model.SetViewVisible(visible);
                if (visible)
                {
                    TryStartIfVisible();
                    PinAndScrollToBottomOnEntry();
                }
            }
        }
    }

    private void OnCopyTextRequested(object? sender, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            _ = RichClipboardWriter.WritePlainTextAsync(clipboard, text);
        }
    }

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AgentGuiTabViewModel.WorkingDirectory))
        {
            SyncWorkingDirectoryBase();
        }
    }

    private void SyncWorkingDirectoryBase()
    {
        if (_model is null) return;
        var cache = MarkdownImageCacheService.TryCurrent;
        if (cache is not null)
        {
            MarkdownServices.SetServices(PlanPreviewModal, cache.AgentServices);
            cache.AllowLocalRoot(_model.WorkingDirectory);
        }
        MarkdownServices.SetImageBaseUri(PlanPreviewModal, _model.WorkingDirectory);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        EnsureComposerImePreeditPresenter();
        var visible = _isHostVisible && IsVisible;
        _model?.SetViewVisible(visible);
        // First time on screen: only now does the ACP process start (a restored tab that is never shown never runs).
        if (visible)
        {
            TryStartIfVisible();
            // Every time the user enters this GUI tab, keep the timeline pinned to the very bottom.
            PinAndScrollToBottomOnEntry();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _isAttached = false;
        DetachComposerImePreeditPresenter();
        HideTransientOverlays();
        _model?.SetViewVisible(false);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && _isAttached)
        {
            var visible = _isHostVisible && change.GetNewValue<bool>();
            _model?.SetViewVisible(visible);
            if (visible)
            {
                TryStartIfVisible();
                PinAndScrollToBottomOnEntry();
            }
        }
    }

    private void HideTransientOverlays()
    {
        DropOverlay.IsVisible = false;
        UsageStatsHoverCard.Hide();
        ComposerFooterTelemetryHoverCard.Hide();
        // Release transient overlays and pause background UI tick loops when switching away from this tab.
        if (_model is not null)
        {
            _model.IsCommandPopupOpen = false;
            _model.IsFilePopupOpen = false;
            _model.IsImpactedFilesOpen = false;
            _model.IsSessionHistoryOpen = false;
            _model.IsComposerSettingsOpen = false;
            if (_model.PlanPreview.IsOpen) _model.PlanPreview.Close();
            if (_model.ScriptPreview.IsOpen) _model.ScriptPreview.Close();
        }
    }

    private void PinAndScrollToBottomOnEntry()
    {
        if (_model is null) return;
        _model.IsPinnedToBottom = true;
        TimelineView.QueueScrollToBottom(force: true);
    }

    private void TryStartIfVisible()
    {
        if (_isAttached && _isHostVisible && IsVisible)
        {
            _model?.EnsureStarted();
        }
    }

    /// <summary>
    /// Starts the ACP session if it has not been started yet, so a remote device attaching before this tab is ever
    /// shown on screen still brings the conversation up without double-connecting when the tab is later opened here.
    /// </summary>
    internal void EnsureStarted() => _model?.EnsureStarted();

    private void OnFocusComposerRequested(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            ComposerInput.Focus();
            ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
        }, DispatcherPriority.Input);
    }

    private void OnScrollToBottom(object? sender, bool force) => TimelineView.QueueScrollToBottom(force);

    private void OnComposerTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        DetachComposerImePreeditPresenter();
        if (e.NameScope.Find<TextPresenter>("PART_TextPresenter") is { } presenter)
        {
            AttachComposerImePreeditPresenter(presenter);
        }
    }

    private void EnsureComposerImePreeditPresenter()
    {
        if (_composerTextPresenter is not null)
        {
            SyncComposerImeComposing();
            return;
        }
        var presenter = ComposerInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault(p => p.Name == "PART_TextPresenter");
        if (presenter is not null)
        {
            AttachComposerImePreeditPresenter(presenter);
        }
    }

    private void AttachComposerImePreeditPresenter(TextPresenter presenter)
    {
        if (ReferenceEquals(_composerTextPresenter, presenter))
        {
            SyncComposerImeComposing();
            return;
        }
        DetachComposerImePreeditPresenter();
        _composerTextPresenter = presenter;
        _composerTextPresenter.PropertyChanged += OnComposerPreeditPropertyChanged;
        SyncComposerImeComposing();
    }

    private void DetachComposerImePreeditPresenter()
    {
        _composerTextPresenter?.PropertyChanged -= OnComposerPreeditPropertyChanged;
        _composerTextPresenter = null;
        _model?.IsComposerImeComposing = false;
    }

    private void OnComposerPreeditPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextPresenter.PreeditTextProperty)
        {
            SyncComposerImeComposing();
        }
    }

    private void SyncComposerImeComposing()
    {
        _model?.IsComposerImeComposing = !string.IsNullOrEmpty(_composerTextPresenter?.PreeditText);
    }

    private bool HasComposerImePreedit() =>
        !string.IsNullOrEmpty(_composerTextPresenter?.PreeditText)
        || !string.IsNullOrEmpty(ComposerInput.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault()?.PreeditText);

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (_model is null) return;

        // Cmd/Ctrl+C or Cmd/Ctrl+X with pictures in the composer (full or empty selection): write text + pictures
        // ourselves, or the text box would drop the pictures on the way to another window (#325).
        var primaryModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key is Key.C or Key.X
            && e.KeyModifiers == primaryModifier
            && ComposerImageCopy.ShouldInterceptCopyOrCut(ComposerInput.Text, ComposerInput.SelectedText, ComposerImageCopy.HasImages(_model.Attachments)))
        {
            e.Handled = true;
            _ = CopyComposerWithImagesAsync(cut: e.Key == Key.X);
            return;
        }

        // Cmd/Ctrl+Shift+V pastes the clipboard's plain text only: no rich-text links, no image.
        if (ComposerRichPaste.IsPlainPasteGesture(e.Key, e.KeyModifiers))
        {
            e.Handled = true;
            _richPaste.PastePlain();
            return;
        }

        // Cmd/Ctrl+V clipboard image paste when the active agent supports images.
        var pasteModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.V && e.KeyModifiers.HasFlag(pasteModifier) && _model.Composer.SupportsImageAttachments)
        {
            _ = TryPasteClipboardImageAsync();
            return;
        }

        var pickerOpen = _model.IsCommandPopupOpen || _model.IsFilePopupOpen;

        if (e.Key == Key.Escape)
        {
            if (_model.PlanPreview.IsOpen)
            {
                e.Handled = true;
                _model.PlanPreview.Close();
                return;
            }
            if (_model.ScriptPreview.IsOpen)
            {
                e.Handled = true;
                _model.ScriptPreview.Close();
                return;
            }
            if (_model.HasExpandedBackgroundShellLogs)
            {
                e.Handled = true;
                _model.CollapseExpandedShellLogs();
                return;
            }
            if (_model.IsComposerSettingsOpen)
            {
                e.Handled = true;
                _model.IsComposerSettingsOpen = false;
                return;
            }
            if (pickerOpen)
            {
                e.Handled = true;
                _model.DismissInlinePickers();
                return;
            }
            if (_model.IsEditingTurn)
            {
                e.Handled = true;
                _model.CancelEditTurn();
                return;
            }
            if (_model.IsTurnActive)
            {
                e.Handled = true;
                _ = _model.CancelTurnAsync();
                return;
            }
        }

        if (pickerOpen)
        {
            if (e.Key == Key.Up && _model.MovePickerSelection(-1))
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.MovePickerSelection(1))
            {
                e.Handled = true;
                return;
            }
            if ((e.Key == Key.Tab || (e.Key == Key.Enter && !e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
                && _model.CommitSelectedPickerItem())
            {
                e.Handled = true;
                return;
            }
        }
        else if (e.KeyModifiers == KeyModifiers.None)
        {
            if (e.Key == Key.Tab && !HasComposerImePreedit() && _model.TryAcceptPromptSuggestion())
            {
                e.Handled = true;
                ComposerInput.Focus();
                ComposerInput.CaretIndex = ComposerInput.Text?.Length ?? 0;
                return;
            }
            if (e.Key == Key.Up && _model.NavigateHistoryUp())
            {
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && _model.NavigateHistoryDown())
            {
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter && !HasComposerImePreedit())
        {
            var action = ComposerSendShortcut.ClassifyEnter(e.Key, e.KeyModifiers, _model.ComposerSendShortcutMode);
            if (action == ComposerEnterAction.SendNow)
            {
                e.Handled = true;
                if (_model.CanSend)
                {
                    _ = _model.SendPromptNowAsync();
                }
            }
            else if (action == ComposerEnterAction.Send)
            {
                if (_model.CanSend)
                {
                    e.Handled = true;
                    _ = _model.SendPromptAsync();
                }
                else if (_model.ComposerSendShortcutMode == Octopus.Core.Settings.ComposerSendShortcuts.ModEnter)
                {
                    // Prevent Ctrl/Cmd+Enter from inserting a stray newline when input is empty.
                    e.Handled = true;
                }
            }
        }
    }

    private async Task CopyComposerWithImagesAsync(bool cut)
    {
        if (_model is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            await ComposerImageCopy.CopyAsync(ComposerInput, _model.Attachments, clipboard, cut);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.WriteLine($"[Octopus.AgentGui] Failed to copy composer images: {ex.Message}");
        }
    }

    private async Task TryPasteClipboardImageAsync()
    {
        if (_model is null || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            if (!formats.Contains(DataFormat.Bitmap)) return;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null) return;
            using var ms = new MemoryStream();
            bitmap.Save(ms, PngBitmapEncoderOptions.Default);
            _model.AttachImageBytes(ms.ToArray(), $"paste-{DateTime.Now:HHmmss}.png");
        }
        catch
        {
            // Ignore clipboard errors; text paste proceeds normally.
        }
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = _model is not null && TerminalFileDrop.HasFiles(e.DataTransfer);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropOverlay.IsVisible = canDrop;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => DropOverlay.IsVisible = false;

    private async void OnDropAsync(object? sender, DragEventArgs e)
    {
        DropOverlay.IsVisible = false;
        // Extract paths synchronously: the platform disposes e.DataTransfer as soon as the drop event returns.
        var paths = TerminalFileDrop.ExtractLocalPaths(e.DataTransfer);
        if (_model is null || paths.Count == 0)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        try
        {
            await _model.AttachFilePathsAsync(paths);
            ComposerInput.Focus();
        }
        catch
        {
            // Ignore unexpected I/O errors during async drop attachment so the UI thread is never terminated.
        }
    }

    public Task<bool> HasRunningChildAsync() => _model?.HasRunningChildAsync() ?? Task.FromResult(false);

    public Task<bool> HasLiveSessionAsync() => Task.FromResult(_model?.HasLiveSession == true);

    public Task CloseAsync() => _model?.CloseAsync() ?? Task.CompletedTask;

    public Task RestartAsync() => _model?.RestartAsync() ?? Task.CompletedTask;

    public void FocusContent() => ComposerInput.Focus();

    public void SetHostVisible(bool visible)
    {
        if (_isHostVisible == visible) return;
        _isHostVisible = visible;
        var effectivelyVisible = visible && _isAttached && IsVisible;
        _model?.SetViewVisible(effectivelyVisible);
        if (!visible)
        {
            HideTransientOverlays();
            return;
        }
        if (effectivelyVisible)
        {
            _model?.EnsureStarted();
            if (_model?.IsPinnedToBottom == true)
            {
                TimelineView.QueueScrollToBottom(force: false);
            }
        }
    }
}
