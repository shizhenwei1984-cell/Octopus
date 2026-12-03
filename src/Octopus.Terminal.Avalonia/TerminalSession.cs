using System.Threading.Channels;
using Avalonia.Threading;
using Octopus.Core.Terminals;
using Octopus.Terminal.Avalonia.CommandBlocks;
using Octopus.Terminal.Avalonia.InlineImages;
using TKCode.Terminal.Core;

namespace Octopus.Terminal.Avalonia;

/// <summary>
/// Tracks an exclusive collaboration submission on one live terminal link so disposal knows whether a bracketed
/// paste was accepted by the PTY without a matching submit write.
/// </summary>
public interface ICollabSubmissionScope : IDisposable
{
    /// <summary>Records that a bracketed paste payload was accepted by the PTY before the final submit.</summary>
    void MarkPasteLanded();

    /// <summary>Records that the final submit write was accepted by the PTY.</summary>
    void MarkCommitted();
}

/// <summary>
/// Active recovery state on a live terminal link after a bracketed collaboration paste was cancelled or aborted
/// before submit. Automated collaboration submissions stay paused on this link until the user explicitly confirms
/// the terminal input is clean or the process restarts/exits.
/// </summary>
public sealed record TerminalPendingInputRecovery(long RecoveryId, long Generation);

/// <summary>
/// One terminal: a <see cref="TerminalCore"/> fed by a connection's output. One lock serialises every access to the
/// core. Events are raised on the UI thread. Effect callbacks run inside <c>Write</c>/<c>Resize</c> under that lock,
/// so they only queue work and never touch the core again.
/// </summary>
public sealed class TerminalSession : ITerminalEffects, IAsyncDisposable
{
    private sealed class WriteItem
    {
        private const int StatePending = 0;
        private const int StateStarted = 1;
        private const int StateCancelled = 2;

        private int _state;
        private readonly CancellationTokenRegistration _cancelReg;

        public byte[] Bytes { get; }
        public TaskCompletionSource<bool>? Ack { get; }

        public WriteItem(byte[] bytes, TaskCompletionSource<bool>? ack, CancellationToken callerCancellation)
        {
            Bytes = bytes;
            Ack = ack;
            if (ack is not null && callerCancellation.CanBeCanceled)
            {
                _cancelReg = callerCancellation.Register(static state => ((WriteItem)state!).TryCancelBeforeStart(), this);
            }
        }

        public bool TryBeginWrite()
        {
            var won = Interlocked.CompareExchange(ref _state, StateStarted, StatePending) == StatePending;
            _cancelReg.Dispose();
            return won;
        }

        public void TryCancelBeforeStart()
        {
            if (Interlocked.CompareExchange(ref _state, StateCancelled, StatePending) == StatePending)
            {
                Ack?.TrySetResult(false);
            }
        }

        public void CancelDropped()
        {
            _cancelReg.Dispose();
            Ack?.TrySetResult(false);
        }
    }

    private sealed class Link
    {
        private TerminalLaunch? _launch;

        public const int MaxTrackedManualTurns = 64;

        public required long Generation { get; init; }
        public required string LinkId { get; init; }
        public required long StartedAtMs { get; init; }
        public required ITerminalConnection Connection { get; init; }
        public TerminalLaunch? Launch { init => _launch = value; }
        public Channel<WriteItem> Writes { get; } = Channel.CreateUnbounded<WriteItem>(new UnboundedChannelOptions { SingleReader = true });
        public CancellationTokenSource Cancel { get; } = new();
        public Task? WriteLoop { get; set; }
        public object WriteGate { get; } = new();
        public bool CollabSubmissionHeld;
        public long RecoveryId;
        public List<byte[]> DeferredManualWrites { get; } = [];
        public bool HasManualInputSinceSubmit;
        public long NextTurnOrder;
        public Queue<long> PendingManualTurns { get; } = new();
        public long EvictedManualTurns;
        public volatile bool StopRequested;
        /// <summary>The grid last handed to the connection without it failing; null when the last attempt failed.</summary>
        public TerminalSize? AppliedSize;
        public TaskCompletionSource ReadFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseLaunch() => Interlocked.Exchange(ref _launch, null)?.Dispose();
    }

    private sealed class CollabSubmissionScope(TerminalSession session, Link link) : ICollabSubmissionScope
    {
        private TerminalSession? _session = session;
        private Link? _link = link;
        private int _pasteLanded;
        private int _committed;

        public void MarkPasteLanded() => Volatile.Write(ref _pasteLanded, 1);

        public void MarkCommitted() => Volatile.Write(ref _committed, 1);

        public void Dispose()
        {
            var session = Interlocked.Exchange(ref _session, null);
            var link = Interlocked.Exchange(ref _link, null);
            if (session is not null && link is not null)
            {
                session.EndCollabSubmission(link, Volatile.Read(ref _pasteLanded) != 0, Volatile.Read(ref _committed) != 0);
            }
        }
    }

    private static long s_nextRecoveryId;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Func<string, TerminalLaunch?> _launchFactory;
    private LaunchSpec _spec;
    private readonly ITerminalConnectionFactory _factory;
    private long _lifecycleEpoch;
    private Task? _disposeTask;
    private Func<bool> _isVisible;
    private readonly List<ITerminalTap> _taps = [];
    private readonly TerminalInlineImageStore _inlineImages = new();
    private readonly TerminalInlineImageParser _inlineImageParser;
    private readonly TerminalCommandBlockStore _commandBlocks = new();
    private volatile bool _enableInlineImages = true;
    private volatile bool _enableShellIntegration = true;
    private TerminalHistoryRing? _history;
    // The place in the output a tap is told: every byte takes one position, a resize or a reset takes one too.
    private ulong _head;
    /// <summary>
    /// What one terminal's scrollback may take. A full-screen program (an agent's TUI redraws the screen all the time)
    /// fills it long before the line limit, and the pages are never given back: measured on a running app, seven
    /// terminals at the old 16 MB held 111 MB, nearly all of it untouched and swapped out. 8 MB still keeps a few
    /// thousand wide, fully styled lines (4 MB kept under two thousand, too little to read back).
    /// </summary>
    public const long MaxScrollbackBytes = 8L * 1024 * 1024;
    private static readonly TimeSpan MinFrameInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan MaxRenderHold = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan HistoryIdleRetention = TimeSpan.FromSeconds(60);
    private const long SearchRefreshIntervalMs = 200;

    private readonly object _timerGate = new();
    private readonly int _scrollbackLines;
    private ColorScheme _initialScheme;
    private TerminalPalette _initialPalette;
    // A mirror's last request to its connection; its own grid follows the terminal it mirrors.
    private TerminalSize _requested;
    private object? _sizeOwner;
    // The views on other devices that claimed the size, the latest last: when the one that has the say leaves, it goes
    // back to the one before it, and to this app's own view when none is left.
    private readonly List<object> _claims = [];
    private TerminalCore? _core;
    private TerminalSize _size;
    private volatile Link? _link;
    private volatile bool _isRunning;
    private long _generation;
    private volatile string? _lastLinkId;
    private readonly List<string> _startedLinkIds = [];
    private InputModes _cachedInputModes = InputModes.Defaults;
    private int _inputModesDirty;
    private int _uiGateWaiters;
    private long _lastScrollbarOffset;
    private long _lastSearchUpdateTick;
    private int _titlePostPending;
    private volatile bool _visible;
    private int _flushPending;
    private long _lastFlushTick;
    private Timer? _coalesceTimer;
    private Timer? _renderHoldTimer;
    private Timer? _historyIdleTimer;
    private volatile bool _renderHeld;
    private volatile bool _dirtyDuringHold;
    private volatile bool _dirtyWhileHidden;
    private bool _disposed;

    /// <param name="spec">What to run.</param>
    /// <param name="factory">Starts the pty.</param>
    /// <param name="size">Initial grid.</param>
    /// <param name="palette">Initial default colours.</param>
    /// <param name="scheme">Light or dark.</param>
    /// <param name="scrollbackLines">Scrollback limit in lines (also capped at <see cref="MaxScrollbackBytes"/>).</param>
    /// <param name="isVisible">Whether the view is on screen; frames are only taken then.</param>
    public TerminalSession(LaunchSpec spec, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible)
        : this(_ => new TerminalLaunch(spec), spec, factory, size, palette, scheme, scrollbackLines, isVisible)
    {
    }

    public TerminalSession(Func<string, TerminalLaunch?> launchFactory, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible)
        : this(launchFactory, new LaunchSpec("", [], null, new Dictionary<string, string>()), factory, size, palette, scheme, scrollbackLines, isVisible)
    {
    }

    private TerminalSession(Func<string, TerminalLaunch?> launchFactory, LaunchSpec initialSpec, ITerminalConnectionFactory factory, TerminalSize size,
        TerminalPalette palette, ColorScheme scheme, int scrollbackLines, Func<bool> isVisible)
    {
        _launchFactory = launchFactory;
        _spec = initialSpec;
        _factory = factory;
        _size = size;
        _initialPalette = palette;
        _initialScheme = scheme;
        _scrollbackLines = scrollbackLines;
        _isVisible = isVisible;
        _visible = isVisible();
        _inlineImageParser = new TerminalInlineImageParser(
            _inlineImages,
            GetCurrentCursorAnchorLocked,
            reply =>
            {
                if (!IsMirror && reply.Length > 0) Send(reply);
            });
    }

    /// <summary>Inline images (Kitty graphics and iTerm2 OSC 1337) attached to this terminal session.</summary>
    public TerminalInlineImageStore InlineImages => _inlineImages;

    /// <summary>OSC 133 / 633 command blocks tracked for this session (empty when shell integration is unused).</summary>
    public TerminalCommandBlockStore CommandBlocks => _commandBlocks;

    /// <summary>When false, command block decorations and navigation are disabled.</summary>
    public bool EnableShellIntegration
    {
        get => _enableShellIntegration;
        set
        {
            if (_enableShellIntegration == value) return;
            _enableShellIntegration = value;
            RequestFlush();
        }
    }

    public string? ReadBlockOutput(long blockId)
    {
        var block = _commandBlocks.FindById(blockId);
        if (block is null) return null;
        return Read(core =>
        {
            var records = core.Commands.Records;
            if (records.Count > 0)
            {
                // Match by command line or most recent matching record index.
                for (var i = records.Count - 1; i >= 0; i--)
                {
                    var rec = records[i];
                    if ((!string.IsNullOrWhiteSpace(block.CommandLine) && string.Equals(rec.CommandLine, block.CommandLine, StringComparison.Ordinal))
                        || (rec.ExitCode == block.ExitCode && rec.State == block.State))
                    {
                        var text = core.Commands.ReadOutput(rec);
                        if (!string.IsNullOrEmpty(text)) return text;
                    }
                }
            }
            return null;
        });
    }

    public bool RerunBlock(long blockId)
    {
        var block = _commandBlocks.FindById(blockId);
        if (block is null || string.IsNullOrWhiteSpace(block.CommandLine) || IsMirror) return false;
        Send(System.Text.Encoding.UTF8.GetBytes(block.CommandLine + "\r"));
        return true;
    }

    public bool JumpToPreviousFailedCommand()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Read(c => c.CaptureFrame(force: true)?.Scrollbar.Offset ?? 0);
        var failed = _commandBlocks.FindPreviousFailedBlock(topRow);
        if (failed is null) return false;
        Use(c => c.ScrollViewport(ViewportScroll.ToRow(failed.PromptRow)));
        return true;
    }

    public bool JumpToPreviousPrompt()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Read(c => c.CaptureFrame(force: true)?.Scrollbar.Offset ?? 0);
        var prev = _commandBlocks.FindPreviousBlock(topRow);
        if (prev is not null)
        {
            Use(c => c.ScrollViewport(ViewportScroll.ToRow(prev.PromptRow)));
            return true;
        }
        Use(c => c.ScrollViewport(ViewportScroll.Prompts(-1)));
        return true;
    }

    public bool JumpToNextPrompt()
    {
        if (!_enableShellIntegration || !_commandBlocks.HasBlocks) return false;
        var topRow = Read(c => c.CaptureFrame(force: true)?.Scrollbar.Offset ?? 0);
        var next = _commandBlocks.FindNextBlock(topRow);
        if (next is not null)
        {
            Use(c => c.ScrollViewport(ViewportScroll.ToRow(next.PromptRow)));
            return true;
        }
        Use(c => c.ScrollViewport(ViewportScroll.Prompts(1)));
        return true;
    }

    /// <summary>When false, incoming terminal output skips inline image scanning (zero overhead).</summary>
    public bool EnableInlineImages
    {
        get => _enableInlineImages;
        set
        {
            if (_enableInlineImages == value) return;
            _enableInlineImages = value;
            if (!value)
            {
                lock (_gate)
                {
                    _inlineImageParser.Reset();
                }
                _inlineImages.Clear();
            }
        }
    }

    /// <summary>A new frame is ready to show.</summary>
    public event Action<FrameSnapshot>? FrameReady;

    /// <summary>The program set a new window title.</summary>
    public event Action<string>? TitleChanged;

    /// <summary>The program rang the bell.</summary>
    public event Action? Bell;

    /// <summary>The process ended and its output has been read to the end.</summary>
    public event Action<TerminalExit>? Exited;

    /// <summary>The process for a specific link generation ended and its output has been read to the end.</summary>
    public event Action<long, string, TerminalExit>? LinkExited;

    /// <summary>A live link was explicitly stopped (for example by restart or disposal) before exiting on its own.</summary>
    public event Action<long, string>? LinkStopped;

    /// <summary>Pending cancelled-paste recovery state changed (entered or cleared). Raised on the thread that caused it.</summary>
    public event Action? PendingInputRecoveryChanged;

    /// <summary>True from <see cref="Start"/> until the process exits.</summary>
    public bool IsRunning
    {
        get => _isRunning;
        private set => _isRunning = value;
    }

    /// <summary>Monotonically increasing process start generation (incremented on initial start and each restart).</summary>
    public long Generation => Volatile.Read(ref _generation);

    /// <summary>Unique identifier of the current running link, or null when no link is active.</summary>
    public string? CurrentLinkId => _link?.LinkId;

    /// <summary>Unique identifier of the most recently started link on this session, retained across stop and disposal.</summary>
    public string? LastLinkId => _lastLinkId;

    /// <summary>Returns the identifiers of all process links started on this session, retained across restart, stop, and disposal.</summary>
    public IReadOnlyList<string> SnapshotLinkIds()
    {
        lock (_gate)
        {
            return _startedLinkIds.Count == 0 ? [] : [.. _startedLinkIds];
        }
    }

    /// <summary>UTC Unix millisecond timestamp when the current link started, or 0 when no link is active.</summary>
    public long CurrentLinkStartedAtMs => _link?.StartedAtMs ?? 0;

    /// <summary>What runs.</summary>
    public LaunchSpec Spec => _spec;

    /// <summary>The window title the program last set; null before it set one. Readable from any thread.</summary>
    public string? Title => _title;
    private volatile string? _title;

    /// <summary>How the last process ended; null while one runs or before the first. Readable from any thread.</summary>
    public TerminalExit? LastExit
    {
        get { lock (_gate) return _lastExit; }
        private set { lock (_gate) _lastExit = value; }
    }
    private TerminalExit? _lastExit;

    /// <summary>
    /// A mirror shows a terminal whose process another terminal owns (a session on another computer): it parses the
    /// same output, so it must not answer the program's queries a second time. Its replies are dropped; what the
    /// person types is still sent.
    /// </summary>
    public bool IsMirror { get; init; }

    /// <summary>
    /// The view that shows this session, or none: frames are only taken while <paramref name="isVisible"/> is true.
    /// A session lives without a view (started for another device, or its tab is not built yet) and can get one later.
    /// </summary>
    public void SetViewer(Func<bool>? isVisible)
    {
        _isVisible = isVisible ?? (static () => false);
        _visible = _isVisible();
        if (isVisible is not null && _visible) ForceFlush();
    }

    /// <summary>Updates the cached visibility flag from the UI thread so hidden sessions avoid posting render callbacks.</summary>
    public void SetVisible(bool visible)
    {
        var wasVisible = _visible;
        _visible = visible;
        if (visible && !wasVisible && _dirtyWhileHidden) RequestFlush();
    }

    /// <summary>
    /// Adds a second reader of the output, for a view somewhere else. In one step, with no output in between, it takes
    /// the terminal's state (<see cref="TerminalTapStart.Snapshot"/>, in <paramref name="format"/>) and starts
    /// reporting to <paramref name="tap"/> everything from <see cref="TerminalTapStart.Position"/> on: the snapshot
    /// followed by what the tap is told is exactly what this terminal showed, nothing twice and nothing missing.
    /// Disposing the result ends the reports.
    /// </summary>
    public IDisposable Tap(ITerminalTap tap, TerminalSnapshotFormat format, out TerminalTapStart start) =>
        Tap(tap, format, resumeFrom: null, out start);

    /// <summary>
    /// Adds a second reader of the output, resuming from <paramref name="resumeFrom"/> without encoding a snapshot when
    /// all output since that position is still in the session's 1 MiB history ring buffer. When <paramref name="resumeFrom"/>
    /// is null or no longer in the ring buffer, takes a full snapshot and sets <see cref="TerminalTapStart.Resumed"/> to false.
    /// </summary>
    public IDisposable Tap(ITerminalTap tap, TerminalSnapshotFormat format, ulong? resumeFrom, out TerminalTapStart start)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed || _core is null, this);
            CancelHistoryIdleReleaseLocked();
            if (_history is null)
            {
                _history = new TerminalHistoryRing();
                _history.ResetTo(_head);
            }
            if (resumeFrom is { } from && _history.TryReadFrom(from, _head, out var missed))
            {
                foreach (var item in missed)
                {
                    switch (item.Kind)
                    {
                        case TerminalHistoryKind.Output:
                            tap.OnOutput(item.Position, item.Bytes);
                            break;
                        case TerminalHistoryKind.Resize:
                            tap.OnResize(item.Position, item.Size);
                            break;
                        case TerminalHistoryKind.Reset:
                            tap.OnReset(item.Position);
                            break;
                    }
                }
                start = new TerminalTapStart(from, format, [], _size, Title, Resumed: true);
                _taps.Add(tap);
                return new TapRegistration(this, tap);
            }

            var snapshot = format == TerminalSnapshotFormat.Native
                ? _core.EncodeSnapshot()
                : System.Text.Encoding.UTF8.GetBytes(_core.FormatVt());
            start = new TerminalTapStart(_head, format, snapshot, _size, Title, Resumed: false);
            _taps.Add(tap);
        }
        return new TapRegistration(this, tap);
    }

    /// <summary>True when the foreground process is not the program that was started (a shell running something).</summary>
    public async Task<bool> HasRunningChildAsync()
    {
        if (!IsRunning) return false;
        // What runs on the other computer cannot be looked at from here: as long as the terminal is live, assume it matters.
        if (IsMirror) return true;
        var name = await GetForegroundProcessNameAsync().ConfigureAwait(false);
        return !string.IsNullOrEmpty(name) && !SameProgram(name, _spec.FileName);
    }

    private static bool SameProgram(string running, string started)
    {
        static string Normalize(string s) => Path.GetFileNameWithoutExtension(s.Trim()).TrimStart('-').ToLowerInvariant();
        return Normalize(running) == Normalize(started);
    }

    private sealed class TapRegistration(TerminalSession session, ITerminalTap tap) : IDisposable
    {
        public void Dispose()
        {
            lock (session._gate)
            {
                session._taps.Remove(tap);
                if (session._taps.Count == 0 && !session._disposed && session._history is not null)
                {
                    session.ScheduleHistoryIdleReleaseLocked();
                }
            }
        }
    }

    private void ScheduleHistoryIdleReleaseLocked()
    {
        _historyIdleTimer ??= new Timer(static s => ((TerminalSession)s!).ReleaseIdleHistory(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _historyIdleTimer.Change(HistoryIdleRetention, Timeout.InfiniteTimeSpan);
    }

    private void CancelHistoryIdleReleaseLocked() =>
        _historyIdleTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    private void ReleaseIdleHistory()
    {
        lock (_gate)
        {
            if (!_disposed && _taps.Count == 0)
            {
                _history = null;
            }
        }
    }

    /// <summary>Creates the core and starts the process. Throws when the process cannot start.</summary>
    public void Start()
    {
        if (!TryStart())
        {
            throw new InvalidOperationException("Terminal launch could not be planned.");
        }
    }

    /// <summary>Creates the core and starts the process, returning false without throwing when the launch factory returns null.</summary>
    public bool TryStart()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _core = TerminalCore.Create(Options(_size), this);
            _core.SetDefaultColors(_initialPalette, _initialScheme);
            _cachedInputModes = _core.ReadInputModes();
            _requested = _size;
        }
        try
        {
            if (StartLink(expectedEpoch: null, allowNullLaunch: true, out var abortedConnection))
            {
                return true;
            }
            if (abortedConnection is not null)
            {
                _ = abortedConnection.DisposeAsync().AsTask();
            }
            lock (_gate) { _core?.Dispose(); _core = null; }
            return false;
        }
        catch
        {
            lock (_gate) { _core?.Dispose(); _core = null; }
            throw;
        }
    }

    /// <summary>Ends the current process if any, clears the screen and starts the same command again.</summary>
    public async Task RestartAsync()
    {
        var opEpoch = Interlocked.Increment(ref _lifecycleEpoch);
        await _lifecycleGate.WaitAsync().ConfigureAwait(true);
        try
        {
            await StopLinkAsync().ConfigureAwait(true);
            lock (_gate)
            {
                if (_disposed || _core is null || Volatile.Read(ref _lifecycleEpoch) != opEpoch) return;
                _core.Reset();
                _core.SetDefaultColors(_initialPalette, _initialScheme);
                _cachedInputModes = _core.ReadInputModes();
                _history?.AppendReset(_head);
                foreach (var tap in _taps) tap.OnReset(_head);
                _head++;
            }
            LastExit = null;
            var started = StartLink(expectedEpoch: opEpoch, allowNullLaunch: false, out var abortedConnection);
            if (abortedConnection is not null)
            {
                try { await abortedConnection.DisposeAsync().ConfigureAwait(false); } catch { }
            }
            if (!started) return;
            ForceFlush();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Runs <paramref name="action"/> on the core under the lock. Must not be called from effect callbacks.</summary>
    public T Read<T>(Func<TerminalCore, T> action, T fallback = default!)
    {
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate) return _core is null ? fallback : action(_core);
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
    }

    /// <summary>Runs <paramref name="action"/> on the core under the lock, then refreshes the screen.</summary>
    public void Use(Action<TerminalCore> action)
    {
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate)
            {
                if (_core is null) return;
                action(_core);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
        RequestFlush();
    }

    /// <summary>
    /// The terminal's latest cached input modes. Refreshes lazily only when PTY output contained an escape sequence
    /// since the last read/flush, eliminating ~22 native P/Invokes per PTY chunk in <see cref="PumpAsync"/>.
    /// </summary>
    public InputModes CachedInputModes
    {
        get
        {
            if (Volatile.Read(ref _inputModesDirty) == 0) return _cachedInputModes;
            Interlocked.Increment(ref _uiGateWaiters);
            try
            {
                lock (_gate)
                {
                    if (_core is not null && Interlocked.Exchange(ref _inputModesDirty, 0) != 0)
                    {
                        _cachedInputModes = _core.ReadInputModes();
                    }
                    return _cachedInputModes;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _uiGateWaiters);
            }
        }
    }

    /// <summary>The terminal's current input modes (cursor keys, mouse, bracketed paste ...).</summary>
    public InputModes ReadInputModes() => Read(c => c.ReadInputModes(), InputModes.Defaults);

    /// <summary>Everything on screen and in scrollback as plain text.</summary>
    public string ReadText() => Read(c => c.FormatPlainText(), string.Empty)!;

    /// <summary>Starts, changes or (empty text) ends the search for <paramref name="needle"/>; the first match is selected.</summary>
    public void SetSearch(string needle)
    {
        Use(c =>
        {
            if (needle.Length == 0) { c.EndSearch(); return; }
            var search = c.ActiveSearch ?? c.CreateSearch();
            if (search.Needle == needle) return;
            search.Needle = needle;
            search.Update();
            if (search.TotalMatches > 0 && search.SelectedIndex is null) search.Next();
        });
    }

    /// <summary>Selects the next match in reading order (further down); wraps around.</summary>
    public void SearchForward() => Use(c => { if (c.ActiveSearch is { TotalMatches: > 0 } s) s.Previous(); });

    /// <summary>Selects the previous match in reading order (further up); wraps around.</summary>
    public void SearchBackward() => Use(c => { if (c.ActiveSearch is { TotalMatches: > 0 } s) s.Next(); });

    /// <summary>Queues bytes for the process, in order with the terminal's own replies.</summary>
    public void Send(ReadOnlySpan<byte> bytes) => TrySend(bytes);

    /// <summary>Queues UTF-8 text for the process.</summary>
    public void Send(string text) => TrySend(text);

    /// <summary>Queues manual user bytes for the process and reports whether the live write queue accepted them.</summary>
    public bool TrySend(ReadOnlySpan<byte> bytes) => TrySendManual(bytes.ToArray());

    /// <summary>Queues manual user UTF-8 text for the process and reports whether the live write queue accepted them.</summary>
    public bool TrySend(string text) => TrySendManual(System.Text.Encoding.UTF8.GetBytes(text));

    private bool TrySendManual(byte[] data)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return false;
            if (link.CollabSubmissionHeld)
            {
                link.DeferredManualWrites.Add(data);
                return true;
            }
            if (!link.Writes.Writer.TryWrite(new WriteItem(data, null, CancellationToken.None)))
            {
                return false;
            }
            RecordManualInputLocked(link, data);
            return true;
        }
    }

    private bool TrySendProtocolReply(ReadOnlySpan<byte> bytes)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        return link.Writes.Writer.TryWrite(new WriteItem(bytes.ToArray(), null, CancellationToken.None));
    }

    /// <summary>Sends a collaboration control sequence (such as Esc interrupt) without recording manual user input.</summary>
    public bool TrySendCollabControl(string text, long expectedGeneration)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted) return false;
        return link.Writes.Writer.TryWrite(new WriteItem(System.Text.Encoding.UTF8.GetBytes(text), null, CancellationToken.None));
    }

    /// <summary>
    /// Acquires an exclusive collaboration submission scope on <paramref name="expectedGeneration"/>. Refuses when
    /// another collaboration submission is in flight or an unresolved cancelled collaboration paste is active on the
    /// live link, and defers concurrent manual writes until the scope ends.
    /// </summary>
    public bool TryBeginCollabSubmission(long expectedGeneration, out ICollabSubmissionScope? scope)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted)
        {
            scope = null;
            return false;
        }
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted)
            {
                scope = null;
                return false;
            }
            if (link.CollabSubmissionHeld || link.RecoveryId != 0)
            {
                scope = null;
                return false;
            }
            link.CollabSubmissionHeld = true;
            scope = new CollabSubmissionScope(this, link);
            return true;
        }
    }

    private void EndCollabSubmission(Link link, bool pasteLanded, bool committed)
    {
        var recoveryChanged = false;
        lock (link.WriteGate)
        {
            if (!link.CollabSubmissionHeld) return;
            link.CollabSubmissionHeld = false;
            var live = !_disposed && _isRunning && ReferenceEquals(_link, link) && !link.Connection.Exited.IsCompleted;
            if (live && pasteLanded && !committed)
            {
                link.RecoveryId = Interlocked.Increment(ref s_nextRecoveryId);
                recoveryChanged = true;
            }
            if (live && link.DeferredManualWrites.Count > 0)
            {
                foreach (var data in link.DeferredManualWrites)
                {
                    if (link.Writes.Writer.TryWrite(new WriteItem(data, null, CancellationToken.None)))
                    {
                        RecordManualInputLocked(link, data);
                    }
                }
            }
            link.DeferredManualWrites.Clear();
        }
        if (recoveryChanged)
        {
            PendingInputRecoveryChanged?.Invoke();
        }
    }

    /// <summary>
    /// Queues UTF-8 collaboration text on <paramref name="expectedGeneration"/> and outputs a task that resolves to
    /// true only when the underlying PTY connection accepts the write on the same live link.
    /// </summary>
    public bool TryEnqueueCollabWrite(
        string text,
        long expectedGeneration,
        CancellationToken callerCancellation,
        out Task<bool> completion) =>
        TryEnqueueCollabWrite(text, expectedGeneration, callerCancellation, assignTurnOrder: false, out _, out completion);

    /// <summary>
    /// Queues collaboration UTF-8 text on <paramref name="expectedGeneration"/> and outputs a task that resolves to
    /// true only when the underlying PTY connection accepts the write on the same live link.
    /// </summary>
    public bool TryEnqueueCollabWrite(
        string text,
        long expectedGeneration,
        CancellationToken callerCancellation,
        bool assignTurnOrder,
        out long turnOrder,
        out Task<bool> completion)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted || callerCancellation.IsCancellationRequested)
        {
            turnOrder = 0;
            completion = Task.FromResult(false);
            return false;
        }
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Generation != expectedGeneration || link.Connection.Exited.IsCompleted || callerCancellation.IsCancellationRequested)
            {
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            if (link.RecoveryId != 0)
            {
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            var ack = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var item = new WriteItem(System.Text.Encoding.UTF8.GetBytes(text), ack, callerCancellation);
            if (!link.Writes.Writer.TryWrite(item))
            {
                item.CancelDropped();
                turnOrder = 0;
                completion = Task.FromResult(false);
                return false;
            }
            turnOrder = assignTurnOrder ? ++link.NextTurnOrder : 0;
            completion = ack.Task;
            return true;
        }
    }

    /// <summary>
    /// Returns the active recovery state when a bracketed collaboration paste was cancelled before submit on the live
    /// link, or null when input is clean or no link is running.
    /// </summary>
    public TerminalPendingInputRecovery? GetPendingInputRecovery()
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return null;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return null;
            return link.RecoveryId == 0 ? null : new TerminalPendingInputRecovery(link.RecoveryId, link.Generation);
        }
    }

    /// <summary>Explicitly clears the cancelled-paste fence on the live link so collaboration submissions can resume.</summary>
    public bool MarkInputClean() => MarkInputCleanCore(expectedRecoveryId: null);

    /// <summary>
    /// Clears the cancelled-paste fence only if it still matches <paramref name="expectedRecoveryId"/>, so a stale UI
    /// action cannot clear a newer recovery episode.
    /// </summary>
    public bool MarkInputClean(long expectedRecoveryId) => MarkInputCleanCore(expectedRecoveryId);

    private bool MarkInputCleanCore(long? expectedRecoveryId)
    {
        var link = _link;
        if (_disposed || !_isRunning || link is null || link.Connection.Exited.IsCompleted) return false;
        var changed = false;
        lock (link.WriteGate)
        {
            if (_disposed || !_isRunning || !ReferenceEquals(_link, link) || link.Connection.Exited.IsCompleted) return false;
            if (link.RecoveryId == 0) return false;
            if (expectedRecoveryId is { } id && link.RecoveryId != id) return false;
            link.RecoveryId = 0;
            changed = true;
        }
        if (changed) PendingInputRecoveryChanged?.Invoke();
        return changed;
    }

    private static bool ClearRecoveryState(Link link)
    {
        lock (link.WriteGate)
        {
            link.DeferredManualWrites.Clear();
            if (link.RecoveryId == 0) return false;
            link.RecoveryId = 0;
            return true;
        }
    }

    /// <summary>Drains pending manual turn sequence numbers recorded on <paramref name="expectedGeneration"/>.</summary>
    public void DrainManualTurns(long expectedGeneration, ref List<long>? target, out long evictedCount)
    {
        var link = _link;
        if (link is null || link.Generation != expectedGeneration)
        {
            evictedCount = 0;
            return;
        }
        lock (link.WriteGate)
        {
            if (link.Generation != expectedGeneration)
            {
                evictedCount = 0;
                return;
            }
            evictedCount = link.EvictedManualTurns;
            link.EvictedManualTurns = 0;
            if (link.PendingManualTurns.Count == 0) return;
            target ??= new List<long>(link.PendingManualTurns.Count);
            while (link.PendingManualTurns.Count > 0)
            {
                target.Add(link.PendingManualTurns.Dequeue());
            }
        }
    }

    /// <summary>Consumes one leading manual turn recorded on the current link when a Done signal arrives without a collab bridge.</summary>
    public bool TryConsumeLeadingManualTurn(long? expectedGeneration = null)
    {
        var link = _link;
        if (link is null || (expectedGeneration is { } gen && link.Generation != gen)) return false;
        lock (link.WriteGate)
        {
            if (!ReferenceEquals(_link, link) || (expectedGeneration is { } g && link.Generation != g)) return false;
            if (link.EvictedManualTurns > 0)
            {
                link.EvictedManualTurns--;
                return true;
            }
            if (link.PendingManualTurns.Count > 0)
            {
                link.PendingManualTurns.Dequeue();
                return true;
            }
            return false;
        }
    }

    private static void RecordManualInputLocked(Link link, ReadOnlySpan<byte> bytes)
    {
        var i = 0;
        while (i < bytes.Length)
        {
            var b = bytes[i];
            if (b == 0x1B)
            {
                // Skip CSI escape sequences (focus reports, mouse events, arrows) without marking a prompt draft.
                if (i + 1 < bytes.Length && bytes[i + 1] == (byte)'[')
                {
                    var end = i + 2;
                    while (end < bytes.Length && (bytes[end] < 0x40 || bytes[end] > 0x7E)) end++;
                    i = end < bytes.Length ? end + 1 : bytes.Length;
                    continue;
                }
                i++;
                continue;
            }
            if (b == (byte)'\r')
            {
                if (link.HasManualInputSinceSubmit)
                {
                    link.HasManualInputSinceSubmit = false;
                    var order = ++link.NextTurnOrder;
                    while (link.PendingManualTurns.Count >= Link.MaxTrackedManualTurns)
                    {
                        link.PendingManualTurns.Dequeue();
                        link.EvictedManualTurns++;
                    }
                    link.PendingManualTurns.Enqueue(order);
                }
                i++;
                continue;
            }
            if (b is 0x03 or 0x15)
            {
                link.HasManualInputSinceSubmit = false;
                i++;
                continue;
            }
            if (b >= 0x20 && b != 0x7F)
            {
                link.HasManualInputSinceSubmit = true;
            }
            i++;
        }
    }

    /// <summary>Changes the grid for this app's own view (see <see cref="Resize(TerminalSize, object?)"/>).</summary>
    public bool Resize(TerminalSize size) => Resize(size, null);

    /// <summary>
    /// Changes the grid on behalf of <paramref name="owner"/>: the core first, then the pty (with pixel size). A terminal
    /// has one size and one view decides it (<see cref="SizeOwner"/>); a resize from any other view is not applied and
    /// returns false. A mirror only asks its connection: its grid follows the terminal it mirrors.
    /// </summary>
    public bool Resize(TerminalSize size, object? owner)
    {
        if (size.Columns < 1 || size.Rows < 1) return false;
        Link? link;
        lock (_gate)
        {
            if (_core is null) return false;
            if (IsMirror)
            {
                if (size == _requested && !NeedsConnectionResize(_link, size)) return true;
                _requested = size;
            }
            else
            {
                if (!ReferenceEquals(owner, _sizeOwner)) return false;
                if (size == _size)
                {
                    // The grid is already right; the process may not be (its resize failed, or it started with an older
                    // size): then it is told again, or it keeps drawing for a screen this one does not have.
                    if (!NeedsConnectionResize(_link, size)) return true;
                }
                else
                {
                    _size = size;
                    _core.Resize(size);
                    _history?.AppendResize(_head, size);
                    foreach (var tap in _taps) tap.OnResize(_head, size);
                    _head++;
                }
            }
            link = _link;
        }
        if (link is not null) ResizeConnection(link, size);
        RequestFlush();
        return true;
    }

    private static bool NeedsConnectionResize(Link? link, TerminalSize size) =>
        link is not null && (link.AppliedSize is not { } applied || applied.Columns != size.Columns || applied.Rows != size.Rows);

    /// <summary>
    /// Tells the connection the new size without letting a failure escape: this runs inside the UI layout pass, where
    /// a throw aborts layout and rendering of the whole window, and a resize that loses the race with the process's
    /// exit is harmless. A failure is remembered (<see cref="Link.AppliedSize"/>), so the next resize to the same grid
    /// tries again instead of leaving the process at a size the terminal no longer has.
    /// </summary>
    private void ResizeConnection(Link link, TerminalSize size)
    {
        void Applied(bool ok)
        {
            lock (_gate) link.AppliedSize = ok ? size : null;
        }
        try
        {
            var pending = link.Connection.ResizeAsync(size.Columns, size.Rows, size.PixelWidth, size.PixelHeight);
            if (pending.IsCompletedSuccessfully)
            {
                Applied(true);
                return;
            }
            pending.AsTask().ContinueWith(
                t =>
                {
                    _ = t.Exception;
                    Applied(!t.IsFaulted);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception)
        {
            Applied(false);
        }
    }

    /// <summary>
    /// The view whose size the terminal has: null is the view of this app's own window, anything else stands for a
    /// view somewhere else (design/12-远程操作.md §6.5). The view that was last given the say keeps it until another
    /// claims it.
    /// </summary>
    public object? SizeOwner
    {
        get { lock (_gate) return _sizeOwner; }
    }

    /// <summary>The terminal's current grid.</summary>
    public TerminalSize Size
    {
        get { lock (_gate) return _size; }
    }

    /// <summary>Another view decides the size from now on, or the one that did let go. Raised on the thread that caused it.</summary>
    public event Action? SizeOwnerChanged;

    /// <summary>Makes <paramref name="owner"/> the view that decides the size, and gives the terminal that view's <paramref name="size"/>.</summary>
    public void ClaimSize(object? owner, TerminalSize size)
    {
        bool changed;
        lock (_gate)
        {
            changed = !ReferenceEquals(owner, _sizeOwner);
            if (owner is not null)
            {
                _claims.Remove(owner);
                _claims.Add(owner);
            }
            _sizeOwner = owner;
        }
        Resize(size, owner);
        if (changed) SizeOwnerChanged?.Invoke();
    }

    /// <summary>
    /// The view <paramref name="owner"/> is gone. When it had the say, the say goes to the view that had it before and
    /// is still there, or to this app's own view; whoever gets it applies its size again (<see cref="SizeOwnerChanged"/>).
    /// </summary>
    public void ReleaseSize(object owner)
    {
        lock (_gate)
        {
            _claims.Remove(owner);
            if (!ReferenceEquals(owner, _sizeOwner)) return;
            _sizeOwner = _claims.Count > 0 ? _claims[^1] : null;
        }
        SizeOwnerChanged?.Invoke();
    }

    /// <summary>Changes the default colours. Programs that ask for them get the new ones.</summary>
    public void SetPalette(TerminalPalette palette, ColorScheme scheme)
    {
        lock (_gate)
        {
            (_initialPalette, _initialScheme) = (palette, scheme);
            _core?.SetDefaultColors(palette, scheme);
        }
        ForceFlush();
    }

    private TerminalCoreOptions Options(TerminalSize size) => new(size)
    {
        ScrollbackMaxLines = _scrollbackLines,
        ScrollbackMaxBytes = MaxScrollbackBytes,
        ContinuationMaxBytes = IsMirror ? 0 : 256 * 1024,
        Replies = new TerminalReplyProfile("Octopus", AdvertiseOsc52: false, _initialScheme),
    };

    // A mirror's connection says, at exact places in the output, what else happened to the terminal it mirrors.
    // Called by the pump with the lock held.
    private void ApplyMirrorEvent(ITerminalMirrorConnection mirror)
    {
        if (_core is not null && mirror.TakeEvent() is { } change)
        {
            switch (change.Kind)
            {
                case TerminalMirrorEventKind.Resize when change.Columns > 0 && change.Rows > 0:
                    _size = new TerminalSize(change.Columns, change.Rows, _size.CellWidth, _size.CellHeight);
                    _core.Resize(_size);
                    break;
                case TerminalMirrorEventKind.Reset:
                    _core.Reset();
                    _core.SetDefaultColors(_initialPalette, _initialScheme);
                    _cachedInputModes = _core.ReadInputModes();
                    break;
                case TerminalMirrorEventKind.Snapshot when change.Snapshot is { } snapshot:
                    // The whole terminal as the owning side has it, in place of this one; the colors stay this side's.
                    var restored = TerminalCore.Restore(snapshot, Options(_size), this);
                    _core.Dispose();
                    _core = restored;
                    _size = restored.Size;
                    _core.SetDefaultColors(_initialPalette, _initialScheme);
                    _cachedInputModes = _core.ReadInputModes();
                    _dirtyWhileHidden = true;
                    break;
            }
        }
    }

    /// <summary>Takes a full frame at the next opportunity (after the view became visible or its metrics changed).</summary>
    public void ForceFlush()
    {
        _dirtyWhileHidden = true;
        RequestFlush();
    }

    /// <summary>Name of the foreground process in the pty, or null.</summary>
    public async ValueTask<string?> GetForegroundProcessNameAsync()
    {
        var link = _link;
        return link is null || !IsRunning ? null : await link.Connection.GetForegroundProcessNameAsync().ConfigureAwait(false);
    }

    /// <summary>Sends hangup, waits up to two seconds, kills, and frees the core.</summary>
    public ValueTask DisposeAsync()
    {
        Task disposeTask;
        lock (_gate)
        {
            if (_disposeTask is { } existing)
            {
                return new ValueTask(existing);
            }
            _disposed = true;
            Interlocked.Increment(ref _lifecycleEpoch);
            Timer? coalesce;
            lock (_timerGate)
            {
                coalesce = _coalesceTimer;
                _coalesceTimer = null;
            }
            var hold = _renderHoldTimer;
            _renderHoldTimer = null;
            var historyIdle = _historyIdleTimer;
            _historyIdleTimer = null;
            disposeTask = DisposeCoreAsync(coalesce, hold, historyIdle);
            _disposeTask = disposeTask;
        }
        return new ValueTask(disposeTask);
    }

    private async Task DisposeCoreAsync(Timer? coalesce, Timer? hold, Timer? historyIdle)
    {
        coalesce?.Dispose();
        hold?.Dispose();
        historyIdle?.Dispose();
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLinkAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _core?.Dispose();
                _core = null;
                _history = null;
                _taps.Clear();
                _claims.Clear();
                _sizeOwner = null;
                _inlineImageParser.Reset();
            }
            _inlineImages.Clear();
        }
        finally
        {
            _lifecycleGate.Release();
        }
        _isVisible = static () => false;
        FrameReady = null;
        TitleChanged = null;
        Bell = null;
        Exited = null;
        LinkExited = null;
        LinkStopped = null;
        SizeOwnerChanged = null;
        PendingInputRecoveryChanged = null;
    }

    private bool StartLink(long? expectedEpoch, bool allowNullLaunch, out ITerminalConnection? abortedConnection)
    {
        abortedConnection = null;
        TerminalSize size;
        lock (_gate)
        {
            if (_disposed || _core is null || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch))
            {
                return false;
            }
            size = _size;
        }

        var linkId = Guid.NewGuid().ToString("N");
        var launch = _launchFactory(linkId);
        if (launch is null)
        {
            if (allowNullLaunch) return false;
            throw new InvalidOperationException("Terminal launch could not be planned.");
        }

        lock (_gate)
        {
            if (_disposed
                || _core is null
                || _link is not null
                || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch))
            {
                launch.Dispose();
                return false;
            }
        }

        var spec = WithSignalLinkId(launch.Spec, linkId);
        ITerminalConnection connection;
        try
        {
            connection = _factory.Start(spec, size.Columns, size.Rows);
        }
        catch
        {
            launch.Dispose();
            throw;
        }

        var generation = Interlocked.Increment(ref _generation);
        var startedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var link = new Link
        {
            Generation = generation,
            LinkId = linkId,
            StartedAtMs = startedAtMs,
            Connection = connection,
            Launch = launch,
        };

        bool aborted;
        lock (_gate)
        {
            aborted = _disposed
                || _core is null
                || _link is not null
                || (expectedEpoch is { } epoch && Volatile.Read(ref _lifecycleEpoch) != epoch);
            if (!aborted)
            {
                // The grid may have changed while the launch was planned and the process started (a restart does not
                // block the UI): the process is sized for the grid as it is now, not as it was when this began.
                size = IsMirror ? _requested : _size;
                _spec = spec;
                _link = link;
                _lastLinkId = linkId;
                _startedLinkIds.Add(linkId);
                IsRunning = true;
            }
        }
        if (aborted)
        {
            link.ReleaseLaunch();
            abortedConnection = connection;
            return false;
        }

        // Release this process generation's lease as soon as the native process exits, independently of output drain.
        _ = connection.ProcessExited.ContinueWith(
            static (t, state) =>
            {
                _ = t.Exception;
                ((Link)state!).ReleaseLaunch();
            },
            link,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        link.WriteLoop = Task.Run(() => WriteLoopAsync(link));
        _ = Task.Run(() => PumpAsync(link));
        ResizeConnection(link, size);
        return true;
    }

    private static LaunchSpec WithSignalLinkId(LaunchSpec spec, string linkId)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var hasSignalEnv = false;
        foreach (var key in spec.Environment.Keys)
        {
            if (comparer.Equals(key, "OCTOPUS_SIGNAL_ENDPOINT") || comparer.Equals(key, "OCTOPUS_ITEM_ID"))
            {
                hasSignalEnv = true;
                break;
            }
        }
        if (!hasSignalEnv)
        {
            return spec;
        }
        var env = new Dictionary<string, string>(spec.Environment, comparer)
        {
            ["OCTOPUS_SIGNAL_LINK_ID"] = linkId,
        };
        return spec with { Environment = env };
    }

    private async Task StopLinkAsync()
    {
        Link? link;
        lock (_gate)
        {
            link = _link;
            _link = null;
            IsRunning = false;
        }
        if (link is null) return;
        var wasAlreadyExited = link.Connection.Exited.IsCompleted;
        link.StopRequested = !wasAlreadyExited;
        link.ReleaseLaunch();
        if (ClearRecoveryState(link)) PendingInputRecoveryChanged?.Invoke();
        link.Writes.Writer.TryComplete();
        try { link.Cancel.Cancel(); } catch (ObjectDisposedException) { }
        try { await link.Connection.DisposeAsync().ConfigureAwait(false); } catch { }
        if (link.WriteLoop is { } writeLoop)
        {
            try { await writeLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        DisposeLinkCancelWhenIdle(link);
        if (!wasAlreadyExited)
        {
            LinkStopped?.Invoke(link.Generation, link.LinkId);
        }
    }

    private static void DisposeLinkCancelWhenIdle(Link link)
    {
        if (link.ReadFinished.Task.IsCompleted)
        {
            link.Cancel.Dispose();
            return;
        }
        _ = link.ReadFinished.Task.ContinueWith(
            static (_, state) => ((CancellationTokenSource)state!).Dispose(),
            link.Cancel,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task WriteLoopAsync(Link link)
    {
        try
        {
            await foreach (var item in link.Writes.Reader.ReadAllAsync(link.Cancel.Token).ConfigureAwait(false))
            {
                if (!item.TryBeginWrite())
                {
                    continue;
                }
                if (!ReferenceEquals(_link, link) || !_isRunning || link.Cancel.IsCancellationRequested || link.Connection.Exited.IsCompleted)
                {
                    item.Ack?.TrySetResult(false);
                    break;
                }
                try
                {
                    await link.Connection.WriteAsync(item.Bytes, link.Cancel.Token).ConfigureAwait(false);
                    var stillLive = ReferenceEquals(_link, link) && _isRunning && !link.Cancel.IsCancellationRequested;
                    item.Ack?.TrySetResult(stillLive);
                    if (!stillLive) break;
                }
                catch
                {
                    item.Ack?.TrySetResult(false);
                    throw;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch { /* the process is gone; its exit is reported by the pump */ }
        finally
        {
            link.Writes.Writer.TryComplete();
            while (link.Writes.Reader.TryRead(out var dropped))
            {
                dropped.CancelDropped();
            }
        }
    }

    private async Task PumpAsync(Link link)
    {
        try
        {
            await foreach (var chunk in link.Connection.ReadOutputAsync(link.Cancel.Token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    if (_core is null || _link != link) return;
                    // An empty chunk of a mirror stands for one event, at this place between the chunks around it.
                    if (chunk.IsEmpty && link.Connection is ITerminalMirrorConnection mirror) ApplyMirrorEvent(mirror);
                    if (!chunk.IsEmpty && _core is not null)
                    {
                        _core.Write(chunk.Span);
                        if (_enableInlineImages)
                        {
                            _inlineImageParser.Feed(chunk.Span);
                        }
                        if (chunk.Span.IndexOf((byte)0x1B) >= 0)
                        {
                            Volatile.Write(ref _inputModesDirty, 1);
                        }
                        _history?.AppendOutput(_head, chunk.Span);
                        foreach (var tap in _taps) tap.OnOutput(_head, chunk.Span);
                        _head += (ulong)chunk.Length;
                    }
                }
                RequestFlush();
                // Cooperatively yield if the UI thread (Flush/Resize/Input) is waiting on _gate during output floods.
                if (Volatile.Read(ref _uiGateWaiters) > 0)
                {
                    Thread.Yield();
                }
            }
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            link.ReadFinished.TrySetResult();
        }

        TerminalExit exit;
        try { exit = await link.Connection.Exited.ConfigureAwait(false); }
        catch { exit = new TerminalExit(null, null); }
        link.ReleaseLaunch();
        // Known at once, also where nothing runs the UI thread's queue (a session with no view).
        link.Writes.Writer.TryComplete();
        lock (_gate)
        {
            if (_link == link)
            {
                _lastExit = exit;
                IsRunning = false;
            }
        }
        if (ClearRecoveryState(link)) PendingInputRecoveryChanged?.Invoke();
        Dispatcher.UIThread.Post(() =>
        {
            if (_link != link)
            {
                if (!link.StopRequested)
                {
                    LinkExited?.Invoke(link.Generation, link.LinkId, exit);
                }
                return;
            }
            IsRunning = false;
            Exited?.Invoke(exit);
            LinkExited?.Invoke(link.Generation, link.LinkId, exit);
        });
    }

    private (long AbsoluteRow, int Col) GetCurrentCursorAnchorLocked()
    {
        if (_core is null) return (0, 0);
        try
        {
            // Query cursor directly instead of CaptureFrame(force: true): CaptureFrame throws InvalidOperationException
            // inside libghostty callbacks (SemanticPrompt/UnknownOsc) and forces an extra full-screen capture for inline images.
            var (col, row) = _core.Cursor;
            var absRow = Volatile.Read(ref _lastScrollbarOffset) + Math.Max(0, row);
            return (absRow, Math.Max(0, col));
        }
        catch
        {
            return (0, 0);
        }
    }

    // One UI frame per burst of output, coalesced to ~60 Hz. While hidden or held by Mode 2026 only a dirty flag is kept.
    private void RequestFlush()
    {
        if (_disposed) return;
        if (!_visible)
        {
            _dirtyWhileHidden = true;
            return;
        }
        if (_renderHeld)
        {
            _dirtyDuringHold = true;
            return;
        }
        if (Interlocked.Exchange(ref _flushPending, 1) != 0) return;
        var elapsedMs = Environment.TickCount64 - Interlocked.Read(ref _lastFlushTick);
        if (elapsedMs >= (long)MinFrameInterval.TotalMilliseconds)
        {
            Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
        }
        else
        {
            var delay = Math.Max(1, (long)MinFrameInterval.TotalMilliseconds - elapsedMs);
            lock (_timerGate)
            {
                if (_disposed) return;
                _coalesceTimer ??= new Timer(static s => ((TerminalSession)s!).OnCoalesceTimer(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _coalesceTimer.Change(TimeSpan.FromMilliseconds(delay), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnCoalesceTimer()
    {
        if (_disposed) return;
        if (!_visible)
        {
            _dirtyWhileHidden = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        Dispatcher.UIThread.Post(Flush, DispatcherPriority.Render);
    }

    private void Flush()
    {
        if (!_isVisible())
        {
            _visible = false;
            _dirtyWhileHidden = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        _visible = true;
        if (_renderHeld)
        {
            _dirtyDuringHold = true;
            Volatile.Write(ref _flushPending, 0);
            return;
        }
        FrameSnapshot? frame;
        Interlocked.Increment(ref _uiGateWaiters);
        try
        {
            lock (_gate)
            {
                Volatile.Write(ref _flushPending, 0);
                var now = Environment.TickCount64;
                Interlocked.Exchange(ref _lastFlushTick, now);
                if (_core is null) return;
                if (Interlocked.Exchange(ref _inputModesDirty, 0) != 0)
                {
                    _cachedInputModes = _core.ReadInputModes();
                }
                if (_core.ActiveSearch is { } activeSearch && now - _lastSearchUpdateTick >= SearchRefreshIntervalMs)
                {
                    _lastSearchUpdateTick = now;
                    activeSearch.Update(); // throttle live search refresh during high-throughput streaming
                }
                frame = _core.CaptureFrame(force: _dirtyWhileHidden);
                _dirtyWhileHidden = false;
                if (frame is not null)
                {
                    Volatile.Write(ref _lastScrollbarOffset, frame.Scrollbar.Offset);
                    if (_commandBlocks.HasRunningBlock)
                    {
                        var (row, _, _, _, _, _, _) = frame.Cursor;
                        _commandBlocks.UpdateActiveEndRow(frame.Scrollbar.Offset + Math.Max(0, row));
                    }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _uiGateWaiters);
        }
        if (frame is not null) FrameReady?.Invoke(frame);
    }

    private void ReleaseRenderHold()
    {
        if (!_renderHeld) return;
        _renderHeld = false;
        if (_dirtyDuringHold)
        {
            _dirtyDuringHold = false;
            RequestFlush();
        }
    }

    // ---- ITerminalEffects: called inside Write/Resize with the lock held ----

    void ITerminalEffects.RenderHold(bool hold)
    {
        if (_disposed) return;
        if (hold)
        {
            _renderHeld = true;
            _renderHoldTimer ??= new Timer(static s => ((TerminalSession)s!).ReleaseRenderHold(), this, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _renderHoldTimer.Change(MaxRenderHold, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _renderHoldTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _renderHeld = false;
            if (_dirtyDuringHold)
            {
                _dirtyDuringHold = false;
                RequestFlush();
            }
        }
    }

    void ITerminalEffects.WriteToPty(ReadOnlySpan<byte> reply)
    {
        if (!IsMirror) TrySendProtocolReply(reply);
    }

    void ITerminalEffects.TitleChanged(string title)
    {
        if (_title == title) return;
        _title = title;
        // Coalesce rapid OSC 0/2 title bursts (e.g. CLI braille spinners across multiple background terminals)
        // so at most one UI dispatch is queued in flight per session.
        if (Interlocked.Exchange(ref _titlePostPending, 1) == 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                Volatile.Write(ref _titlePostPending, 0);
                if (!_disposed) TitleChanged?.Invoke(_title);
            });
        }
    }

    void ITerminalEffects.Bell() => Dispatcher.UIThread.Post(() => Bell?.Invoke());

    void ITerminalEffects.SemanticPrompt(in SemanticPromptEvent e)
    {
        if (!_enableShellIntegration) return;
        var (absRow, _) = GetCurrentCursorAnchorLocked();
        var cmdLine = _core?.Commands.Current?.CommandLine;
        _commandBlocks.OnSemanticPrompt(in e, absRow, cmdLine);
    }

    void ITerminalEffects.UnknownOsc(ReadOnlySpan<byte> payload, bool truncated)
    {
        if (!_enableShellIntegration || truncated || payload.IsEmpty) return;
        // Only OSC 133;E (cmdline) and OSC 633;* (VS Code shell integration) are handled by command blocks.
        // Skip CaptureFrame(force: true) for all other OSC payloads (e.g. OSC 7, 9, 52, 1337).
        if (!payload.StartsWith("133;E;"u8) && !payload.StartsWith("633;"u8))
        {
            return;
        }
        var (absRow, _) = GetCurrentCursorAnchorLocked();
        _commandBlocks.OnUnknownOsc(payload, absRow);
    }

    void ITerminalEffects.FullReset()
    {
        _commandBlocks.Clear();
        _inlineImages.Clear();
    }
}
