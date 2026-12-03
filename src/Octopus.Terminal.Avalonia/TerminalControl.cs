using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia.CommandBlocks;
using Octopus.Terminal.Avalonia.InlineImages;
using TKCode.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Cursor = Avalonia.Input.Cursor;
using DragDrop = Avalonia.Input.DragDrop;
using DragDropEffects = Avalonia.Input.DragDropEffects;
using DragEventArgs = Avalonia.Input.DragEventArgs;
using Key = Avalonia.Input.Key;
using KeyEventArgs = Avalonia.Input.KeyEventArgs;
using RoutingStrategies = Avalonia.Interactivity.RoutingStrategies;
using StandardCursorType = Avalonia.Input.StandardCursorType;

namespace Octopus.Terminal.Avalonia;

/// <summary>
/// A real terminal: give it a <see cref="LaunchSpec"/> and a connection factory with <see cref="Start(LaunchSpec, ITerminalConnectionFactory)"/>. Put it in a
/// layout that stretches (a star-sized grid cell, a dock fill), not in an auto-sized panel.
/// </summary>
public sealed class TerminalControl : Decorator
{
    private static readonly FontFamily DefaultFont = new("Menlo, Cascadia Mono, Consolas, DejaVu Sans Mono, monospace");
    private static readonly TerminalSize DefaultBackgroundGrid = new(80, 24, 0, 0);

    public static readonly StyledProperty<FontFamily> FontFamilyProperty =
        AvaloniaProperty.Register<TerminalControl, FontFamily>(nameof(FontFamily), DefaultFont);

    public static readonly StyledProperty<double> FontSizeProperty =
        AvaloniaProperty.Register<TerminalControl, double>(nameof(FontSize), 13);

    public static readonly StyledProperty<int> ScrollbackLinesProperty =
        AvaloniaProperty.Register<TerminalControl, int>(nameof(ScrollbackLines), 10_000);

    public static readonly StyledProperty<ITerminalKeymap> KeymapProperty =
        AvaloniaProperty.Register<TerminalControl, ITerminalKeymap>(nameof(Keymap), TerminalKeymaps.ForCurrentPlatform());

    public static readonly StyledProperty<string> ExitedMessageFormatProperty =
        AvaloniaProperty.Register<TerminalControl, string>(nameof(ExitedMessageFormat), "Process exited ({0}). Press Enter to restart.");

    public static readonly StyledProperty<string> RecoveryMessageProperty =
        AvaloniaProperty.Register<TerminalControl, string>(
            nameof(RecoveryMessage),
            "Collaboration paste was cancelled before submit. Clear the terminal prompt or restart, then confirm when input is clean.");

    public static readonly StyledProperty<string> RecoveryFocusHintFormatProperty =
        AvaloniaProperty.Register<TerminalControl, string>(
            nameof(RecoveryFocusHintFormat),
            "Press {0} to focus actions.");

    public static readonly StyledProperty<string> RecoveryConfirmLabelProperty =
        AvaloniaProperty.Register<TerminalControl, string>(nameof(RecoveryConfirmLabel), "Input is clean");

    public static readonly StyledProperty<string> RecoveryRestartLabelProperty =
        AvaloniaProperty.Register<TerminalControl, string>(nameof(RecoveryRestartLabel), "Restart");

    public static readonly StyledProperty<bool> ConfirmMultilinePasteProperty =
        AvaloniaProperty.Register<TerminalControl, bool>(nameof(ConfirmMultilinePaste), true);

    public static readonly StyledProperty<bool> EnableInlineImagesProperty =
        AvaloniaProperty.Register<TerminalControl, bool>(nameof(EnableInlineImages), true);

    public static readonly StyledProperty<int> InlineImageMaxMemoryMbProperty =
        AvaloniaProperty.Register<TerminalControl, int>(nameof(InlineImageMaxMemoryMb), 32);

    public static readonly StyledProperty<int> InlineImageMaxSingleMbProperty =
        AvaloniaProperty.Register<TerminalControl, int>(nameof(InlineImageMaxSingleMb), 8);

    public static readonly StyledProperty<bool> EnableShellIntegrationProperty =
        AvaloniaProperty.Register<TerminalControl, bool>(nameof(EnableShellIntegration), true);

    public static readonly StyledProperty<Control?> SearchBarProperty =
        AvaloniaProperty.Register<TerminalControl, Control?>(nameof(SearchBar));

    public static readonly DirectProperty<TerminalControl, string?> TitleProperty =
        AvaloniaProperty.RegisterDirect<TerminalControl, string?>(nameof(Title), o => o.Title);

    public static readonly DirectProperty<TerminalControl, bool> IsRunningProperty =
        AvaloniaProperty.RegisterDirect<TerminalControl, bool>(nameof(IsRunning), o => o.IsRunning);

    public static readonly DirectProperty<TerminalControl, int?> ExitCodeProperty =
        AvaloniaProperty.RegisterDirect<TerminalControl, int?>(nameof(ExitCode), o => o.ExitCode);

    private readonly TerminalView _view = new() { Padding = 8, ClipToBounds = true };
    private readonly TerminalInlineImageLayer _inlineImagesBelow;
    private readonly TerminalInlineImageLayer _inlineImagesAbove;
    private readonly TerminalCommandBlockLayer _commandBlocksLayer;
    private readonly ScrollBar _scrollBar = new()
    {
        Orientation = Orientation.Vertical,
        SmallChange = 3,
        IsVisible = false,
        Focusable = false,
    };
    private bool _updatingScrollBar;
    private double _lastScrollMax = double.NaN;
    private double _lastScrollViewport = double.NaN;
    private double _lastScrollValue = double.NaN;
    private bool _lastScrollVisible;
    private readonly SelectionOverlay _overlay;
    private readonly Border _background = new();
    private readonly Border _dropOverlay = new()
    {
        BorderThickness = new Thickness(2),
        CornerRadius = new CornerRadius(6),
        Margin = new Thickness(6),
        IsVisible = false,
        IsHitTestVisible = false,
    };
    private readonly Border _messageBar;
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Border _recoveryBar;
    private readonly TextBlock _recoveryText = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _markCleanButton = new() { Name = "MarkInputCleanButton", Padding = new Thickness(10, 4), Focusable = true };
    private readonly Button _restartRecoveryButton = new() { Name = "RestartTerminalRecoveryButton", Padding = new Thickness(10, 4), Focusable = true };
    private TerminalSession? _displayedRecoverySession;
    private TerminalPendingInputRecovery? _displayedRecovery;
    private bool _restartingFromRecovery;

    private Func<string, TerminalLaunch?>? _launchFactory;
    private LaunchSpec? _spec;
    private ITerminalConnectionFactory? _factory;
    private TerminalSession? _session;
    private Action<long, string, TerminalExit>? _linkExitedHandler;
    // With a registry the session belongs to it (under _key) and outlives this control; without one it is the control's own.
    private TerminalSessionRegistry? _registry;
    private string? _key;
    private TerminalInputRouter? _router;
    private TopLevel? _topLevel;
    private readonly Border _searchHost = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(0, 10, 14, 0),
        IsVisible = false,
    };
    private FrameSnapshot? _frame;
    private LinkHit? _hoverLink;
    private ViewportPoint _hoverCell = new(-1, -1);
    private bool _lastLinkHeld;
    private readonly Dictionary<string, (string? Resolved, long ExpiresAt)> _pathCache = new(StringComparer.Ordinal);
    private string? _pendingLink;
    private bool _searchOpen;
    private string _searchQuery = string.Empty;
    private long _searchTotal;
    private long? _searchPosition;
    private bool _dark = true;
    private bool _startFailed;
    private bool _startWhenHidden;
    private string? _title;
    private bool _isRunning;
    private int? _exitCode;

    public TerminalControl()
    {
        _view.GlyphProviders.Add(RecordCircleGlyph.Instance);
        _inlineImagesBelow = new TerminalInlineImageLayer(TerminalLayerPlacement.BelowText, () => _session?.InlineImages, () => EnableInlineImages, InvalidateViewIfOnScreen);
        _inlineImagesAbove = new TerminalInlineImageLayer(TerminalLayerPlacement.AboveText, () => _session?.InlineImages, () => EnableInlineImages, InvalidateViewIfOnScreen);
        _commandBlocksLayer = new TerminalCommandBlockLayer(() => _session?.CommandBlocks, () => EnableShellIntegration);
        _view.Layers.Add(_inlineImagesBelow);
        _view.Layers.Add(_inlineImagesAbove);
        _view.Layers.Add(_commandBlocksLayer);
        _overlay = new SelectionOverlay(_view);
        _messageBar = new Border
        {
            VerticalAlignment = VerticalAlignment.Bottom,
            Padding = new Thickness(12, 6),
            IsVisible = false,
            IsHitTestVisible = false,
            Child = _message,
        };
        var recoveryButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            Children = { _markCleanButton, _restartRecoveryButton },
        };
        var recoveryLayout = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(recoveryButtons, Dock.Right);
        recoveryLayout.Children.Add(recoveryButtons);
        recoveryLayout.Children.Add(_recoveryText);
        _recoveryBar = new Border
        {
            Name = "PendingInputRecoveryBar",
            Padding = new Thickness(12, 6),
            BorderThickness = new Thickness(0, 1, 0, 0),
            IsVisible = false,
            Child = recoveryLayout,
        };
        _markCleanButton.Click += (_, _) => OnMarkCleanButtonClicked();
        _restartRecoveryButton.Click += (_, _) => _ = OnRestartRecoveryButtonClickedAsync();
        _recoveryBar.AddHandler(KeyDownEvent, OnRecoveryBarKeyDown, RoutingStrategies.Tunnel);
        ApplyRecoveryText();
        var surface = new Grid { Children = { _view, _overlay, _dropOverlay, _messageBar, _searchHost } };
        Grid.SetRow(surface, 0);
        Grid.SetColumn(surface, 0);
        Grid.SetRow(_scrollBar, 0);
        Grid.SetColumn(_scrollBar, 1);
        Grid.SetRow(_recoveryBar, 1);
        Grid.SetColumn(_recoveryBar, 0);
        Grid.SetColumnSpan(_recoveryBar, 2);
        Grid.SetRow(_background, 0);
        Grid.SetColumn(_background, 0);
        Grid.SetRowSpan(_background, 2);
        Grid.SetColumnSpan(_background, 2);
        Child = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            ColumnDefinitions = new ColumnDefinitions("*,12"),
            Children = { _background, surface, _scrollBar, _recoveryBar },
        };
        _scrollBar.ValueChanged += (_, e) =>
        {
            if (!_updatingScrollBar) _session?.Use(c => c.ScrollViewport(ViewportScroll.ToRow((long)Math.Round(e.NewValue))));
        };
        ClipToBounds = true;
        ApplyColors();

        _view.KeyPressed += OnKeyPressed;
        _view.TextEntered += (_, text) => { if (IsRunning) _router?.HandleText(text); };
        _view.PointerChanged += OnPointer;
        _view.SizeChanged += (_, _) => RecomputeGrid();
        _view.GotFocus += (_, _) => _router?.HandleFocus(true);
        _view.LostFocus += (_, _) => _router?.HandleFocus(false);
        EffectiveViewportChanged += (_, _) => _session?.SetVisible(IsOnScreen());
        ActualThemeVariantChanged += (_, _) => ApplyTheme();

        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnDragOver);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    /// <summary>Terminal font. Changing it recomputes the grid.</summary>
    public FontFamily FontFamily { get => GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }

    /// <summary>Terminal font size in DIP. Changing it recomputes the grid.</summary>
    public double FontSize { get => GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }

    /// <summary>Scrollback limit in lines. Read when the process starts.</summary>
    public int ScrollbackLines { get => GetValue(ScrollbackLinesProperty); set => SetValue(ScrollbackLinesProperty, value); }

    /// <summary>Application shortcuts (copy, paste, clear, select all).</summary>
    public ITerminalKeymap Keymap { get => GetValue(KeymapProperty); set => SetValue(KeymapProperty, value); }

    /// <summary>Text shown after the process exited. <c>{0}</c> is the exit code. Meant to be localised.</summary>
    public string ExitedMessageFormat { get => GetValue(ExitedMessageFormatProperty); set => SetValue(ExitedMessageFormatProperty, value); }

    /// <summary>Message shown in the recovery strip when a collaboration paste was cancelled before submit. Meant to be localised.</summary>
    public string RecoveryMessage { get => GetValue(RecoveryMessageProperty); set => SetValue(RecoveryMessageProperty, value); }

    /// <summary>Shortcut hint format appended to <see cref="RecoveryMessage"/> (<c>{0}</c> is the focus-recovery shortcut). Meant to be localised.</summary>
    public string RecoveryFocusHintFormat { get => GetValue(RecoveryFocusHintFormatProperty); set => SetValue(RecoveryFocusHintFormatProperty, value); }

    /// <summary>Label for the action that confirms terminal input is clean. Meant to be localised.</summary>
    public string RecoveryConfirmLabel { get => GetValue(RecoveryConfirmLabelProperty); set => SetValue(RecoveryConfirmLabelProperty, value); }

    /// <summary>Label for the action that restarts the terminal from the recovery strip. Meant to be localised.</summary>
    public string RecoveryRestartLabel { get => GetValue(RecoveryRestartLabelProperty); set => SetValue(RecoveryRestartLabelProperty, value); }

    /// <summary>Ask before pasting text with more than one line (not needed when the program uses bracketed paste).</summary>
    public bool ConfirmMultilinePaste { get => GetValue(ConfirmMultilinePasteProperty); set => SetValue(ConfirmMultilinePasteProperty, value); }

    /// <summary>Whether Kitty graphics and iTerm2 (OSC 1337) inline images are rendered.</summary>
    public bool EnableInlineImages { get => GetValue(EnableInlineImagesProperty); set => SetValue(EnableInlineImagesProperty, value); }

    /// <summary>Per-terminal memory cap (MB) for inline image LRU cache.</summary>
    public int InlineImageMaxMemoryMb { get => GetValue(InlineImageMaxMemoryMbProperty); set => SetValue(InlineImageMaxMemoryMbProperty, value); }

    /// <summary>Maximum decoded size (MB) allowed for a single inline image.</summary>
    public int InlineImageMaxSingleMb { get => GetValue(InlineImageMaxSingleMbProperty); set => SetValue(InlineImageMaxSingleMbProperty, value); }

    /// <summary>
    /// Shows the confirmation for a multi-line paste and returns true to paste. Without one the text is pasted
    /// as is. Arguments: the text and its preview.
    /// </summary>
    public Func<string, PastePreview, Task<bool>>? PasteConfirmer { get; set; }

    /// <summary>The search bar shown at the top right while searching. Its content is up to the host.</summary>
    public Control? SearchBar { get => GetValue(SearchBarProperty); set => SetValue(SearchBarProperty, value); }

    /// <summary>True while the search bar is open.</summary>
    public bool IsSearchOpen => _searchOpen;

    /// <summary>The text being searched for.</summary>
    public string SearchQuery => _searchQuery;

    /// <summary>Matches in the screen and the scrollback.</summary>
    public long SearchTotal => _searchTotal;

    /// <summary>Position of the current match, 1-based in reading order (oldest first); null when none is current.</summary>
    public long? SearchPosition => _searchPosition;

    /// <summary>The search bar opened (or was asked for again), closed, or its result changed.</summary>
    public event EventHandler? SearchChanged;

    /// <summary>The search bar was asked for: it should take the keyboard focus and select its text.</summary>
    public event EventHandler? SearchFocusRequested;

    /// <summary>A link was followed with the link modifier held. The argument is an http or https URL.</summary>
    public event EventHandler<string>? LinkActivated;

    /// <summary>
    /// A file path was followed with the link modifier held: the full path of an existing file or folder, and the line and
    /// column printed after it (<c>src/a.cs:12:5</c>) when there were some.
    /// </summary>
    public event EventHandler<TerminalPathActivatedEventArgs>? PathActivated;

    /// <summary>
    /// Whether file paths in the output are links. Relative paths are read against the folder the program started in.
    /// Off for a terminal whose files are not on this computer.
    /// </summary>
    public bool PathLinksEnabled { get; set; } = true;

    /// <summary>
    /// The terminal shows a session that another computer runs (see <see cref="TerminalSession.IsMirror"/>). Read when
    /// the control starts a session of its own; a session taken from a registry keeps what it is.
    /// </summary>
    public bool IsMirror { get; set; }

    /// <summary>The window title the program set; null before it set one.</summary>
    public string? Title { get => _title; private set => SetAndRaise(TitleProperty, ref _title, value); }

    /// <summary>True while the process runs.</summary>
    public bool IsRunning { get => _isRunning; private set => SetAndRaise(IsRunningProperty, ref _isRunning, value); }

    /// <summary>Exit code of the last process (128 + signal when it was killed by a signal); null while running.</summary>
    public int? ExitCode { get => _exitCode; private set => SetAndRaise(ExitCodeProperty, ref _exitCode, value); }

    /// <summary>The title changed. The argument is the new title.</summary>
    public event EventHandler<string>? TitleChanged;

    /// <summary>The process exited. The argument is the exit code.</summary>
    public event EventHandler<int?>? Exited;

    /// <summary>A link owned by this control exited, carrying its originating generation and link identifier.</summary>
    public event EventHandler<TerminalLinkExitedEventArgs>? LinkExited;

    /// <summary>Starting the process failed. The argument is the failure.</summary>
    public event EventHandler<Exception>? StartFailed;

    /// <summary>The program rang the bell.</summary>
    public event EventHandler? Bell;

    public bool EnableShellIntegration
    {
        get => GetValue(EnableShellIntegrationProperty);
        set => SetValue(EnableShellIntegrationProperty, value);
    }

    /// <summary>Raised when the user right-clicks a tracked command block (for context menu actions).</summary>
    public event EventHandler<TerminalCommandBlock>? CommandBlockContextRequested;

    public async Task<bool> CopyBlockOutputAsync(long blockId)
    {
        var text = _session?.ReadBlockOutput(blockId);
        if (string.IsNullOrEmpty(text)) return false;
        await SetClipboardTextAsync(text).ConfigureAwait(true);
        return true;
    }

    public bool RerunCommandBlock(long blockId) => _session?.RerunBlock(blockId) == true;
    public bool ToggleCommandBlockCollapse(long blockId) => _session?.CommandBlocks.ToggleCollapse(blockId) == true;
    public bool JumpToPreviousFailedCommand() => _session?.JumpToPreviousFailedCommand() == true;

    public void SearchInCommandBlock(long blockId)
    {
        OpenSearch();
        var block = _session?.CommandBlocks.FindById(blockId);
        if (block is not null && !string.IsNullOrWhiteSpace(block.CommandLine))
        {
            SetSearchQuery(block.CommandLine);
        }
    }

    /// <summary>A new frame was rendered in the terminal viewport.</summary>
    public event EventHandler? FrameUpdated;

    /// <summary>
    /// Active recovery state when a bracketed collaboration paste was cancelled before submit on the live link, or
    /// null when input is clean or no link is running.
    /// </summary>
    public TerminalPendingInputRecovery? PendingInputRecovery => _session?.GetPendingInputRecovery();

    /// <summary>Pending cancelled-paste recovery state changed (entered or cleared).</summary>
    public event EventHandler? PendingInputRecoveryChanged;

    /// <summary>Explicitly confirms terminal input is clean for the active session, unfencing collaboration.</summary>
    public bool MarkInputClean()
    {
        if (_session is not { } session) return false;
        var cleared = session.MarkInputClean();
        if (Dispatcher.UIThread.CheckAccess()) UpdateRecoveryBar();
        return cleared;
    }

    /// <summary>
    /// Runs <paramref name="spec"/>. Safe to call before the control has been laid out: the process starts once the
    /// control has a size, because a pty needs its initial rows and columns. A start failure is shown in the control.
    /// </summary>
    public void Start(LaunchSpec spec, ITerminalConnectionFactory factory) => Start(spec, factory, null, null);

    /// <summary>
    /// Like <see cref="Start(LaunchSpec, ITerminalConnectionFactory)"/>, with the session kept in
    /// <paramref name="registry"/> under <paramref name="key"/>. A session that already runs there (started for a view
    /// on another device before this control existed) is shown as it is, and <paramref name="spec"/> is not started a
    /// second time. Calling this again on a control that shows a session replaces that session with a new run.
    /// </summary>
    public void Start(LaunchSpec spec, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry, string? key, bool startWhenHidden = false) =>
        Start(_ => new TerminalLaunch(spec), factory, registry, key, initialSpec: spec, startWhenHidden: startWhenHidden);

    /// <summary>
    /// Starts the terminal using a deferred launch factory invoked only when a new process is started (not on registry
    /// reattach), keeping per-process credential leases bound to the process lifetime.
    /// </summary>
    public void Start(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry = null, string? key = null, bool startWhenHidden = false) =>
        Start(launchFactory, factory, registry, key, initialSpec: null, startWhenHidden: startWhenHidden);

    private void Start(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSessionRegistry? registry, string? key, LaunchSpec? initialSpec, bool startWhenHidden)
    {
        var old = _session;
        var (oldRegistry, oldKey) = (_registry, _key);
        DetachSession();
        if (old is not null)
        {
            _ = oldRegistry is not null && oldKey is not null ? oldRegistry.CloseAsync(oldKey, old) : old.DisposeAsync().AsTask();
        }
        (_registry, _key) = registry is not null && key is not null ? (registry, key) : (null, null);
        _launchFactory = launchFactory;
        _spec = initialSpec;
        _factory = factory;
        _startFailed = false;
        _startWhenHidden = startWhenHidden;
        Title = null;
        ExitCode = null;
        IsRunning = false;
        HideMessage();
        TryStartSession();
    }

    /// <summary>Starts the configured session immediately with a default grid even before the control has layout bounds.</summary>
    public void EnsureStartedWhenHidden()
    {
        _startWhenHidden = true;
        TryStartSession();
    }

    /// <summary>Restarts the same command (after it exited, or replacing the running process).</summary>
    public async Task RestartAsync()
    {
        if (_launchFactory is null || _factory is null) return;
        if (_session is not { } session)
        {
            _startFailed = false;
            HideMessage();
            TryStartSession();
            return;
        }
        HideMessage();
        ExitCode = null;
        try
        {
            await session.RestartAsync();
            if (ReferenceEquals(_session, session))
            {
                _spec = session.Spec;
                IsRunning = session.IsRunning;
                UpdateRecoveryBar();
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_session, session))
            {
                ShowMessage(ex.Message);
                IsRunning = false;
                UpdateRecoveryBar();
            }
        }
    }

    /// <summary>Ends the process (hangup, then kill after two seconds) and frees the terminal.</summary>
    public async Task CloseAsync()
    {
        var session = _session;
        var (registry, key) = (_registry, _key);
        DetachSession();
        _launchFactory = null;
        _spec = null;
        _factory = null;
        _startWhenHidden = false;
        (_registry, _key) = (null, null);
        IsRunning = false;
        if (session is null) return;
        if (registry is not null && key is not null) await registry.CloseAsync(key, session);
        else await session.DisposeAsync();
    }

    /// <summary>Opens the search bar (or asks the open one to take focus again).</summary>
    public void OpenSearch()
    {
        if (SearchBar is null || _session is null) return;
        _searchOpen = true;
        _searchHost.IsVisible = true;
        SearchChanged?.Invoke(this, EventArgs.Empty);
        SearchFocusRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Closes the search bar, removes the highlights and gives the focus back to the terminal.</summary>
    public void CloseSearch()
    {
        if (!_searchOpen) return;
        _searchOpen = false;
        _searchHost.IsVisible = false;
        _searchQuery = string.Empty;
        (_searchTotal, _searchPosition) = (0, null);
        _session?.SetSearch(string.Empty);
        SearchChanged?.Invoke(this, EventArgs.Empty);
        FocusTerminal();
    }

    /// <summary>Searches screen and scrollback for <paramref name="query"/>; the first match is made current and scrolled into view.</summary>
    public void SetSearchQuery(string query)
    {
        _searchQuery = query;
        _session?.SetSearch(query);
        if (query.Length == 0) (_searchTotal, _searchPosition) = (0, null);
        SearchChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Makes the next match (further down, wrapping) the current one.</summary>
    public void SearchNext() => _session?.SearchForward();

    /// <summary>Makes the previous match (further up, wrapping) the current one.</summary>
    public void SearchPrevious() => _session?.SearchBackward();

    /// <summary>Gives the keyboard focus to the terminal.</summary>
    public void FocusTerminal() => _view.Focus();

    /// <summary>Moves keyboard focus to the recovery strip's primary action when the strip is visible.</summary>
    public bool FocusRecovery()
    {
        if (!_recoveryBar.IsVisible) return false;
        if (_markCleanButton.IsEffectivelyEnabled && _markCleanButton.Focus()) return true;
        if (_restartRecoveryButton.IsEffectivelyEnabled && _restartRecoveryButton.Focus()) return true;
        return false;
    }

    /// <summary>True when the foreground process in the terminal is not the shell itself (ask before closing).</summary>
    public Task<bool> HasRunningChildAsync() => _session?.HasRunningChildAsync() ?? Task.FromResult(false);

    /// <summary>Sends text to the process as if it had been typed (no paste wrapping).</summary>
    public void SendText(string text) => _session?.Send(text);

    /// <summary>
    /// Inserts dropped file or folder paths into the running terminal as shell-safe absolute paths (honoring
    /// bracketed paste) and focuses the terminal. Returns false when nothing is running or no valid path was given.
    /// </summary>
    public bool DropPaths(IEnumerable<string> paths)
    {
        if (!IsRunning || _router is null) return false;
        var formatted = TerminalFileDrop.FormatPaths(paths);
        if (string.IsNullOrEmpty(formatted)) return false;
        ReclaimSize();
        _router.PasteText(formatted);
        FocusTerminal();
        return true;
    }

    /// <summary>Sends a key as if it had been pressed (a key of a touch key bar), encoded for the terminal's current modes.</summary>
    public void SendKey(TerminalKey key, KeyMods mods = KeyMods.None) => _router?.SendKey(key, mods);

    /// <summary>Screen and scrollback as plain text. Empty when nothing runs.</summary>
    public string ReadScreenText() => _session?.ReadText() ?? string.Empty;

    /// <summary>All distinct http/https URLs visible in the current viewport (rejoining soft-wrapped URLs).</summary>
    public IReadOnlyList<string> ExtractVisibleWebUrls() =>
        _frame is { } frame ? TerminalLinks.ExtractWebUrls(frame) : [];

    /// <summary>The last non-empty lines currently rendered in the viewport, without exporting scrollback history.</summary>
    public string ReadVisibleTailText(int maxLines = 16)
    {
        var frame = _frame ?? _session?.Read(static c => c.CaptureFrame(force: true));
        if (frame is null || frame.Rows.Length == 0 || maxLines <= 0) return string.Empty;
        var rows = frame.Rows;
        var lastRow = rows.Length - 1;
        while (lastRow >= 0 && IsRowBlank(rows[lastRow])) lastRow--;
        if (lastRow < 0) return string.Empty;
        var firstRow = Math.Max(0, lastRow - maxLines + 1);
        var sb = new System.Text.StringBuilder((lastRow - firstRow + 1) * 64);
        for (var r = firstRow; r <= lastRow; r++)
        {
            if (r > firstRow) sb.Append('\n');
            AppendRowTrimmed(sb, rows[r]);
        }
        return sb.ToString();
    }

    private static bool IsRowBlank(RowSnapshot row)
    {
        var cells = row.Cells;
        for (var i = 0; i < cells.Length; i++)
        {
            var cp = TCell.Codepoint(cells[i]);
            if (cp > ' ') return false;
        }
        return true;
    }

    private static void AppendRowTrimmed(System.Text.StringBuilder sb, RowSnapshot row)
    {
        var cells = row.Cells;
        var end = cells.Length - 1;
        while (end >= 0)
        {
            var w = TCell.Width(cells[end]);
            if (w is CellWidth.SpacerTail or CellWidth.SpacerHead) { end--; continue; }
            var cp = TCell.Codepoint(cells[end]);
            if (cp == 0 || cp == ' ') { end--; continue; }
            break;
        }
        for (var c = 0; c <= end; c++)
        {
            var cell = cells[c];
            if (TCell.Width(cell) is CellWidth.SpacerTail or CellWidth.SpacerHead) continue;
            if (TCell.HasGrapheme(cell))
            {
                sb.Append(row.TextAt(c) ?? " ");
                continue;
            }
            var cp = TCell.Codepoint(cell);
            if (cp == 0) sb.Append(' ');
            else if (cp <= 0xFFFF) sb.Append((char)cp);
            else sb.Append(char.ConvertFromUtf32((int)cp));
        }
    }

    /// <summary>
    /// The grid this view holds at its present size, whatever grid the terminal has: for a mirror the two differ while
    /// another view decides the size. Null before the control is laid out.
    /// </summary>
    public (int Columns, int Rows)? ViewGridSize
    {
        get
        {
            if (_view.Bounds is not { Width: > 0, Height: > 0 } bounds) return null;
            var grid = _view.GridSizeFor(bounds.Size);
            return grid.Columns < 2 ? null : (grid.Columns, grid.Rows);
        }
    }

    /// <summary>Current grid size, or null before the process started.</summary>
    public (int Columns, int Rows)? GridSize =>
        _session?.Read(c => ((int, int)?)(c.Size.Columns, c.Size.Rows));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty) _session?.SetVisible(IsOnScreen());
        if (change.Property == SearchBarProperty) _searchHost.Child = SearchBar;
        if (change.Property == RecoveryMessageProperty
            || change.Property == RecoveryFocusHintFormatProperty
            || change.Property == RecoveryConfirmLabelProperty
            || change.Property == RecoveryRestartLabelProperty
            || change.Property == KeymapProperty)
        {
            ApplyRecoveryText();
        }
        if (change.Property == FontFamilyProperty)
        {
            _view.FontFamily = FontFamily;
            RefitGrid();
        }
        else if (change.Property == FontSizeProperty)
        {
            _view.FontSize = FontSize;
            RefitGrid();
        }
        else if (change.Property == EnableInlineImagesProperty
            || change.Property == InlineImageMaxMemoryMbProperty
            || change.Property == InlineImageMaxSingleMbProperty)
        {
            ApplyInlineImageSettings();
        }
        else if (change.Property == EnableShellIntegrationProperty)
        {
            if (_session is { } session) session.EnableShellIntegration = EnableShellIntegration;
            _view.InvalidateVisual();
        }
    }

    private void ApplyInlineImageSettings()
    {
        if (_session is { } session)
        {
            session.InlineImages.MaxMemoryBytes = Math.Clamp(InlineImageMaxMemoryMb, 4, 256) * 1024L * 1024L;
            session.InlineImages.MaxSingleImageBytes = Math.Clamp(InlineImageMaxSingleMb, 1, 64) * 1024L * 1024L;
            session.EnableInlineImages = EnableInlineImages;
        }
        if (!EnableInlineImages)
        {
            _inlineImagesBelow.ClearBitmaps();
            _inlineImagesAbove.ClearBitmaps();
        }
        _view.InvalidateVisual();
    }

    private void InvalidateViewIfOnScreen()
    {
        if (IsOnScreen()) _view.InvalidateVisual();
    }

    public void SetHostVisible(bool visible)
    {
        _session?.SetVisible(visible && IsOnScreen());
    }

    private void OnInlineImagesChanged() => Dispatcher.UIThread.Post(InvalidateViewIfOnScreen, DispatcherPriority.Render);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        _topLevel?.ScalingChanged += OnScalingChanged;
        TerminalPalettes.Changed += OnPaletteChanged;
        ApplyTheme();
        ApplyColors();
        if (_session is not null)
        {
            _session.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
            RecomputeGrid();
            _session.SetVisible(IsOnScreen());
            if (_view.Snapshot is null) _session.ForceFlush();
        }
        else
        {
            RecomputeGrid();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        TerminalPalettes.Changed -= OnPaletteChanged;
        _topLevel?.ScalingChanged -= OnScalingChanged;
        _topLevel = null;
        _dropOverlay.IsVisible = false;
        _session?.SetVisible(false);
        // The process is deliberately left alone: a tab that is switched away comes back.
    }

    private void OnPaletteChanged(object? sender, EventArgs e)
    {
        ApplyColors();
        _session?.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        RecomputeGrid();
        _session?.ForceFlush();
    }

    private void RefitGrid()
    {
        RecomputeGrid();
        _session?.ForceFlush();
    }

    private void RecomputeGrid()
    {
        if (_view.Bounds is not { Width: > 0, Height: > 0 } bounds || TopLevel.GetTopLevel(this) is null) return;
        if (_session is null)
        {
            TryStartSession();
            return;
        }
        _session.Resize(_view.GridSizeFor(bounds.Size));
    }

    private void TryStartSession()
    {
        if (_session is not null || _startFailed || _launchFactory is null || _factory is null) return;
        TerminalSize grid;
        if (_view.Bounds is { Width: > 0, Height: > 0 } bounds && TopLevel.GetTopLevel(this) is not null)
        {
            grid = _view.GridSizeFor(bounds.Size);
            if (grid.Columns < 2) return;
        }
        else if (_startWhenHidden)
        {
            grid = DefaultBackgroundGrid;
        }
        else
        {
            return;
        }

        TerminalSession? session;
        var created = true;
        try
        {
            if (_registry is not null && _key is not null)
            {
                session = _registry.TryGetOrStart(_key, _launchFactory, _factory, grid, TerminalPalettes.For(_dark),
                    TerminalPalettes.SchemeFor(_dark), Math.Max(100, ScrollbackLines), out created);
            }
            else
            {
                var ownedSession = new TerminalSession(_launchFactory, _factory, grid, TerminalPalettes.For(_dark),
                    TerminalPalettes.SchemeFor(_dark), Math.Max(100, ScrollbackLines), IsOnScreen)
                { IsMirror = IsMirror };
                try
                {
                    if (ownedSession.TryStart())
                    {
                        session = ownedSession;
                    }
                    else
                    {
                        _ = ownedSession.DisposeAsync().AsTask();
                        session = null;
                    }
                }
                catch
                {
                    _ = ownedSession.DisposeAsync().AsTask();
                    throw;
                }
            }
        }
        catch (Exception ex)
        {
            _startFailed = true;
            IsRunning = false;
            ShowMessage(ex.Message);
            StartFailed?.Invoke(this, ex);
            return;
        }
        if (session is null)
        {
            _startFailed = true;
            IsRunning = false;
            return;
        }
        _spec = session.Spec;
        session.FrameReady += OnFrame;
        session.TitleChanged += OnTitle;
        session.Bell += OnBell;
        Action<long, string, TerminalExit> linkExitedHandler = (generation, linkId, exit) =>
        {
            if (!ReferenceEquals(_session, session)) return;
            OnLinkExited(session, generation, linkId, exit);
        };
        _linkExitedHandler = linkExitedHandler;
        session.LinkExited += linkExitedHandler;
        session.SizeOwnerChanged += OnSizeOwnerChanged;
        session.PendingInputRecoveryChanged += OnPendingInputRecoveryChanged;
        session.InlineImages.Changed += OnInlineImagesChanged;
        session.CommandBlocks.Changed += OnCommandBlocksChanged;
        _session = session;
        session.EnableShellIntegration = EnableShellIntegration;
        ApplyInlineImageSettings();
        _router = new TerminalInputRouter(session, () => Keymap, GetClipboardTextAsync, SaveClipboardImageAsync, SetClipboardTextAsync, AllowPasteAsync, OpenSearch, FocusRecovery);
        IsRunning = session.IsRunning;
        UpdateRecoveryBar();
        if (!created)
        {
            // It ran before this control existed: take what it has (its program's title, how it ended) and give it this
            // control's colors and size.
            _spec = session.Spec;
            if (session.Title is { } title) Title = title;
            session.SetPalette(TerminalPalettes.For(_dark), TerminalPalettes.SchemeFor(_dark));
            session.Resize(grid);
            if (!session.IsRunning && session.LastExit is { } exit) ShowExit(exit);
        }
        session.SetViewer(IsOnScreen);
    }

    private void DetachSession()
    {
        if (_session is { } session)
        {
            session.FrameReady -= OnFrame;
            session.TitleChanged -= OnTitle;
            session.Bell -= OnBell;
            if (_linkExitedHandler is { } linkExitedHandler)
            {
                session.LinkExited -= linkExitedHandler;
                _linkExitedHandler = null;
            }
            session.SizeOwnerChanged -= OnSizeOwnerChanged;
            session.PendingInputRecoveryChanged -= OnPendingInputRecoveryChanged;
            session.InlineImages.Changed -= OnInlineImagesChanged;
            session.CommandBlocks.Changed -= OnCommandBlocksChanged;
            session.SetViewer(null);
        }
        _inlineImagesBelow.ClearBitmaps();
        _inlineImagesAbove.ClearBitmaps();
        _router?.Dispose();
        _router = null;
        _session = null;
        _displayedRecoverySession = null;
        _displayedRecovery = null;
        _recoveryBar.IsVisible = false;
        _view.Snapshot = null;
        _frame = null;
        _scrollBar.IsVisible = false;
        _overlay.Update(null);
        _hoverCell = new(-1, -1);
        _lastLinkHeld = false;
        _pathCache.Clear();
        SetHover(null);
        if (_searchOpen)
        {
            _searchOpen = false;
            _searchHost.IsVisible = false;
            _searchQuery = string.Empty;
            (_searchTotal, _searchPosition) = (0, null);
            SearchChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool IsOnScreen() => TopLevel.GetTopLevel(this) is not null && IsEffectivelyVisible;

    private void OnFrame(FrameSnapshot frame)
    {
        _view.Snapshot = frame;
        _frame = frame;
        _overlay.Update(frame);
        var scroll = frame.Scrollbar;
        var nextMax = (double)Math.Max(0, scroll.Total - scroll.Length);
        var nextViewport = (double)scroll.Length;
        var nextValue = (double)scroll.Offset;
        var nextVisible = nextMax > 0 && _session?.CachedInputModes.AlternateScreen != true;
        if (nextMax != _lastScrollMax || nextViewport != _lastScrollViewport || nextValue != _lastScrollValue || nextVisible != _lastScrollVisible)
        {
            _updatingScrollBar = true;
            try
            {
                if (nextMax != _lastScrollMax)
                {
                    _scrollBar.Maximum = nextMax;
                    _lastScrollMax = nextMax;
                }
                if (nextViewport != _lastScrollViewport)
                {
                    _scrollBar.ViewportSize = nextViewport;
                    _scrollBar.LargeChange = Math.Max(1, scroll.Length - 1);
                    _lastScrollViewport = nextViewport;
                }
                if (nextValue != _lastScrollValue)
                {
                    _scrollBar.Value = nextValue;
                    _lastScrollValue = nextValue;
                }
                if (nextVisible != _lastScrollVisible)
                {
                    _scrollBar.IsVisible = nextVisible;
                    _lastScrollVisible = nextVisible;
                }
            }
            finally { _updatingScrollBar = false; }
        }
        if (_hoverLink is not null) SetHover(FindLink(_hoverCell));
        if (_searchOpen)
        {
            var total = _searchQuery.Length == 0 ? 0 : frame.Search?.TotalMatches ?? 0;
            // The core counts from the newest match (0); the bar counts from the oldest (1).
            long? position = frame.Search?.SelectedIndex is { } index && total > 0 ? total - index : null;
            if (total != _searchTotal || position != _searchPosition)
            {
                (_searchTotal, _searchPosition) = (total, position);
                SearchChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        FrameUpdated?.Invoke(this, EventArgs.Empty);
    }

    private void OnTitle(string title)
    {
        Title = title;
        TitleChanged?.Invoke(this, title);
    }

    private void OnBell() => Bell?.Invoke(this, EventArgs.Empty);

    private void OnLinkExited(TerminalSession session, long generation, string linkId, TerminalExit exit)
    {
        var isCurrentLink = ReferenceEquals(_session, session)
            && session.Generation == generation
            && string.Equals(session.CurrentLinkId, linkId, StringComparison.Ordinal);
        var code = exit.ExitCode ?? (exit.Signal is { } s ? 128 + s : null);
        if (isCurrentLink)
        {
            ShowExit(exit);
            Exited?.Invoke(this, code);
        }
        LinkExited?.Invoke(this, new TerminalLinkExitedEventArgs(session, generation, linkId, code, isCurrentLink));
    }

    private int? ShowExit(TerminalExit exit)
    {
        var code = exit.ExitCode ?? (exit.Signal is { } s ? 128 + s : null);
        IsRunning = false;
        ExitCode = code;
        ShowMessage(string.Format(ExitedMessageFormat, code?.ToString() ?? "?"));
        return code;
    }

    // A view on another device took the say over the size, or gave it back: in the second case this view's size applies again.
    private void OnSizeOwnerChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_session is { SizeOwner: null }) RecomputeGrid();
    });

    private void OnPendingInputRecoveryChanged() => Dispatcher.UIThread.Post(() =>
    {
        UpdateRecoveryBar();
        PendingInputRecoveryChanged?.Invoke(this, EventArgs.Empty);
    });

    private void ApplyRecoveryText()
    {
        var shortcut = Keymap?.FormatShortcut(TerminalShortcut.FocusRecovery);
        var hint = FormatRecoveryFocusHint(RecoveryFocusHintFormat, shortcut);
        var message = CombineRecoveryMessage(RecoveryMessage, hint);
        var confirmLabel = RecoveryConfirmLabel;
        var restartLabel = RecoveryRestartLabel;
        _recoveryText.Text = message;
        _markCleanButton.Content = confirmLabel;
        _restartRecoveryButton.Content = restartLabel;
        AutomationProperties.SetName(_recoveryBar, message);
        AutomationProperties.SetName(_markCleanButton, confirmLabel);
        AutomationProperties.SetName(_restartRecoveryButton, restartLabel);
        ToolTip.SetTip(_markCleanButton, hint);
    }

    private static string? FormatRecoveryFocusHint(string? format, string? shortcut)
    {
        if (string.IsNullOrWhiteSpace(format) || string.IsNullOrWhiteSpace(shortcut)) return null;
        return format.Contains("{0}", StringComparison.Ordinal)
            ? string.Format(format, shortcut)
            : format;
    }

    private static string CombineRecoveryMessage(string? message, string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return message ?? string.Empty;
        if (string.IsNullOrWhiteSpace(message)) return hint;
        return message.EndsWith('。') ? message + hint : $"{message} {hint}";
    }

    private void OnRecoveryBarKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            FocusTerminal();
        }
    }

    private void UpdateRecoveryBar()
    {
        var session = _session;
        var recovery = session?.GetPendingInputRecovery();
        if (session is null || recovery is null)
        {
            _displayedRecoverySession = null;
            _displayedRecovery = null;
            _recoveryBar.IsVisible = false;
            return;
        }
        _displayedRecoverySession = session;
        _displayedRecovery = recovery;
        _restartRecoveryButton.IsEnabled = !_restartingFromRecovery;
        _recoveryBar.IsVisible = true;
    }

    private void OnMarkCleanButtonClicked()
    {
        var session = _session;
        if (session is null
            || !ReferenceEquals(_displayedRecoverySession, session)
            || _displayedRecovery is not { } displayed)
        {
            UpdateRecoveryBar();
            return;
        }
        if (session.MarkInputClean(displayed.RecoveryId))
        {
            UpdateRecoveryBar();
            FocusTerminal();
        }
        else
        {
            UpdateRecoveryBar();
        }
    }

    private async Task OnRestartRecoveryButtonClickedAsync()
    {
        if (_restartingFromRecovery) return;
        var session = _session;
        if (session is null
            || !ReferenceEquals(_displayedRecoverySession, session)
            || _displayedRecovery is not { } displayed
            || session.GetPendingInputRecovery()?.RecoveryId != displayed.RecoveryId)
        {
            UpdateRecoveryBar();
            return;
        }
        _restartingFromRecovery = true;
        _restartRecoveryButton.IsEnabled = false;
        try
        {
            await RestartAsync();
            if (ReferenceEquals(_session, session) && IsRunning)
            {
                FocusTerminal();
            }
        }
        finally
        {
            _restartingFromRecovery = false;
            _restartRecoveryButton.IsEnabled = true;
            UpdateRecoveryBar();
        }
    }

    /// <summary>
    /// The person is using this view: the terminal takes this view's size again if a view on another device had it
    /// (the view that was last used decides, design/12-远程操作.md §6.5).
    /// </summary>
    private void ReclaimSize()
    {
        if (_session is not { SizeOwner: not null } session) return;
        if (_view.Bounds is not { Width: > 0, Height: > 0 } bounds) return;
        session.ClaimSize(null, _view.GridSizeFor(bounds.Size));
    }

    private void OnKeyPressed(object? sender, TerminalKeyEventArgs e)
    {
        if (e.Input.Action == KeyAction.Press) ReclaimSize();
        if (!IsRunning)
        {
            // Nothing to type into: Enter starts the command again.
            if (e.Input is { Key: TerminalKey.Enter, Action: KeyAction.Press } && _spec is not null)
            {
                _ = RestartAsync();
                e.Handled = true;
            }
            return;
        }
        _router?.HandleKey(e);
    }

    // One for every terminal: a cursor holds a platform resource, and the pointer crosses links often.
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);

    private const KeyMods ModifierMask = KeyMods.Shift | KeyMods.Ctrl | KeyMods.Alt | KeyMods.Super;

    private void OnPointer(object? sender, TerminalPointerEventArgs e)
    {
        var held = (e.Mouse.Mods & ModifierMask) == Keymap.LinkModifier;
        switch (e.Kind)
        {
            case TerminalPointerKind.Move:
                if (e.Cell != _hoverCell || held != _lastLinkHeld)
                {
                    _hoverCell = e.Cell;
                    _lastLinkHeld = held;
                    SetHover(held ? FindLink(e.Cell) : null);
                    UpdateCommandBlockTooltip(e.Cell);
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Left && !held:
                ReclaimSize();
                if (TryToggleCommandBlockAtGutter(e))
                {
                    e.Handled = true;
                    return;
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Right:
                if (TryRaiseCommandBlockContext(e))
                {
                    e.Handled = true;
                    return;
                }
                break;
            case TerminalPointerKind.Press when e.Mouse.Button == MouseButton.Left && held:
                if (FindLink(e.Cell) is { } link)
                {
                    _pendingLink = link.Url;
                    e.Handled = true;
                    return; // not a selection start, and not reported to a program that tracks the mouse
                }
                break;
            case TerminalPointerKind.Release when e.Mouse.Button == MouseButton.Left && _pendingLink is { } url:
                _pendingLink = null;
                e.Handled = true;
                if (held && FindLink(e.Cell) is { } released && released.Url == url)
                {
                    if (released.IsPath)
                    {
                        if (ResolvePath(released.Url) is { } full) PathActivated?.Invoke(this, new TerminalPathActivatedEventArgs(full, released.Line, released.Column));
                    }
                    else if (TerminalLinks.IsWebUrl(url))
                    {
                        LinkActivated?.Invoke(this, url);
                    }
                }
                return;
        }
        _router?.HandlePointer(e);
    }

    private void OnCommandBlocksChanged(object? sender, EventArgs e) => OnInlineImagesChanged();

    private TerminalCommandBlock? CommandBlockAtCell(ViewportPoint cell)
    {
        if (!EnableShellIntegration || _frame is not { } frame || _session is not { } session || !session.CommandBlocks.HasBlocks)
            return null;
        return session.CommandBlocks.BlockAtAbsoluteRow(frame.Scrollbar.Offset + cell.Row);
    }

    private bool TryToggleCommandBlockAtGutter(TerminalPointerEventArgs e)
    {
        if (e.Cell.Column > 0) return false;
        var block = CommandBlockAtCell(e.Cell);
        if (block is null || block.OutputStartRow is null) return false;
        // Toggle when clicking the gutter bar (column 0 on prompt row or any collapsed output row).
        var absRow = _frame!.Scrollbar.Offset + e.Cell.Row;
        if (absRow == block.PromptRow || block.IsCollapsed)
        {
            return _session?.CommandBlocks.ToggleCollapse(block.Id) == true;
        }
        return false;
    }

    private bool TryRaiseCommandBlockContext(TerminalPointerEventArgs e)
    {
        if (CommandBlockContextRequested is null) return false;
        var block = CommandBlockAtCell(e.Cell);
        if (block is null) return false;
        CommandBlockContextRequested.Invoke(this, block);
        return true;
    }

    private void UpdateCommandBlockTooltip(ViewportPoint cell)
    {
        if (cell.Column > 1 || !EnableShellIntegration)
        {
            ToolTip.SetTip(_view, null);
            return;
        }
        var block = CommandBlockAtCell(cell);
        if (block is null)
        {
            ToolTip.SetTip(_view, null);
            return;
        }
        var status = block.IsRunning
            ? "Running"
            : (block.ExitCode is { } code ? $"Exit {code}" : block.State.ToString());
        var tip = string.IsNullOrWhiteSpace(block.CommandLine)
            ? status
            : $"{block.CommandLine} ({status})";
        ToolTip.SetTip(_view, tip);
    }

    private LinkHit? FindLink(ViewportPoint cell) =>
        _frame is { } frame ? TerminalLinks.Find(frame, cell.Row, cell.Column, PathLinksEnabled ? PathExists : null) : null;

    private bool PathExists(string path) => ResolvePath(path) is not null;

    /// <summary>The full path of an existing file or folder that <paramref name="path"/> names, or null.</summary>
    private string? ResolvePath(string path)
    {
        var now = Environment.TickCount64;
        if (_pathCache.TryGetValue(path, out var cached) && cached.ExpiresAt > now)
        {
            return cached.Resolved;
        }
        string? resolved = null;
        try
        {
            var candidate = path;
            if (candidate.StartsWith("~/", StringComparison.Ordinal) || candidate.StartsWith("~\\", StringComparison.Ordinal))
                candidate = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), candidate[2..]);
            var full = Path.IsPathRooted(candidate)
                ? Path.GetFullPath(candidate)
                : _spec?.WorkingDirectory is { Length: > 0 } directory ? Path.GetFullPath(Path.Combine(directory, candidate)) : null;
            resolved = full is not null && (File.Exists(full) || Directory.Exists(full)) ? full : null;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            resolved = null;
        }
        if (_pathCache.Count >= 256) _pathCache.Clear();
        _pathCache[path] = (resolved, now + 3000);
        return resolved;
    }

    private void SetHover(LinkHit? link)
    {
        if (link?.Url == _hoverLink?.Url && link?.Spans.Count == _hoverLink?.Spans.Count
            && (link is null || link.Spans[0] == _hoverLink!.Spans[0]))
        {
            return;
        }

        _hoverLink = link;
        _overlay.SetLink(link);
        _view.Cursor = link is null ? null : HandCursor;
        // A program's hyperlink can say anything on the screen: show where it really goes before it is clicked.
        ToolTip.SetTip(_view, link is { IsHyperlink: true } ? link.Url : null);
    }

    private async Task<bool> AllowPasteAsync(string text, bool bracketed)
    {
        if (!TerminalPasteGuard.NeedsConfirmation(text, bracketed, ConfirmMultilinePaste) || PasteConfirmer is not { } confirm)
            return true;
        return await confirm(text, TerminalPasteGuard.Preview(text)).ConfigureAwait(true);
    }

    private void ApplyTheme()
    {
        var variant = ActualThemeVariant;
        var dark = variant == ThemeVariant.Dark || variant?.InheritVariant == ThemeVariant.Dark;
        if (dark == _dark && _session is null) { ApplyColors(); return; }
        if (dark == _dark) return;
        _dark = dark;
        ApplyColors();
        _session?.SetPalette(TerminalPalettes.For(dark), TerminalPalettes.SchemeFor(dark));
    }

    private void ApplyColors()
    {
        var palette = TerminalPalettes.For(_dark);
        var fg = ToColor(palette.Foreground);
        var bgOpacity = TerminalPalettes.BackgroundOpacityFor(_dark);
        _background.Background = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(ToColor(palette.Background), bgOpacity);
        _dropOverlay.Background = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg, 0.06);
        _dropOverlay.BorderBrush = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg, 0.45);
        _messageBar.Background = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg, 0.14);
        _message.Foreground = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg);
        _recoveryBar.Background = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(ToColor(palette.Background));
        _recoveryBar.BorderBrush = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg, 0.35);
        _recoveryText.Foreground = new global::Avalonia.Media.Immutable.ImmutableSolidColorBrush(fg);
        _overlay.SetSelectionColor(TerminalPalettes.SelectionColorFor(_dark));
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var canDrop = IsRunning && _router is not null && TerminalFileDrop.HasFiles(e.DataTransfer);
        e.DragEffects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        _dropOverlay.IsVisible = canDrop;
    }

    private void OnDragLeave(object? sender, DragEventArgs e) => _dropOverlay.IsVisible = false;

    private void OnDrop(object? sender, DragEventArgs e)
    {
        _dropOverlay.IsVisible = false;
        if (!IsRunning || _router is null)
        {
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        var paths = TerminalFileDrop.ExtractLocalPaths(e.DataTransfer);
        e.DragEffects = paths.Count > 0 && DropPaths(paths) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private static Color ToColor(TerminalRgb rgb) => Color.FromRgb(rgb.R, rgb.G, rgb.B);

    private void ShowMessage(string text)
    {
        _message.Text = text;
        _messageBar.IsVisible = true;
    }

    private void HideMessage() => _messageBar.IsVisible = false;

    private async Task<string?> GetClipboardTextAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return null;
        return await clipboard.TryGetTextAsync();
    }

    /// <summary>Writes an image on the clipboard to a temporary PNG and returns its path; null when there is none.</summary>
    private async Task<string?> SaveClipboardImageAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return null;
        try
        {
            if (!(await clipboard.GetDataFormatsAsync()).Contains(global::Avalonia.Input.DataFormat.Bitmap)) return null;
            using var bitmap = await clipboard.TryGetBitmapAsync();
            if (bitmap is null) return null;
            return ClipboardImages.Save(bitmap);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
    }

    private Task SetClipboardTextAsync(string text) =>
        TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard ? clipboard.SetTextAsync(text) : Task.CompletedTask;

}

/// <summary>A file path followed in the terminal (see <see cref="TerminalControl.PathActivated"/>).</summary>
/// <param name="path">Full path of an existing file or folder.</param>
public sealed class TerminalPathActivatedEventArgs(string path, int? line, int? column) : EventArgs
{
    public string Path { get; } = path;
    public int? Line { get; } = line;
    public int? Column { get; } = column;
}

/// <summary>Exit event for a specific terminal link generation (see <see cref="TerminalControl.LinkExited"/>).</summary>
public sealed class TerminalLinkExitedEventArgs(TerminalSession session, long generation, string linkId, int? exitCode, bool isCurrentLink) : EventArgs
{
    public TerminalSession Session { get; } = session;
    public long Generation { get; } = generation;
    public string LinkId { get; } = linkId;
    public int? ExitCode { get; } = exitCode;
    public bool IsCurrentLink { get; } = isCurrentLink;
}
