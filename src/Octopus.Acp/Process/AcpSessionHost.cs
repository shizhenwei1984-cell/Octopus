using System.Diagnostics;
using System.Text;
using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Core.Agents;

namespace Octopus.Acp.Process;

/// <summary>Live ACP session abstraction consumed by the GUI tab (mockable in headless tests).</summary>
public interface IAcpSession : IAsyncDisposable
{
    private static readonly Task NeverExitedTask = new TaskCompletionSource().Task;

    event Action<AcpRuntimeEvent>? EventReceived;
    bool IsConnected { get; }
    /// <summary>
    /// Completes as soon as the underlying adapter process exits (or when a non-process session closes/disposes),
    /// independently of whether stdout/stderr streams have drained or <see cref="AcpClosedEvent"/> has been emitted.
    /// </summary>
    Task ProcessExited => NeverExitedTask;
    string? SessionId { get; }
    AcpInitializeResult? Initialized { get; }
    AcpSessionModeState? Modes { get; }
    IReadOnlyList<AcpSessionConfigOption> ConfigOptions { get; }
    AcpSessionModelState? Models { get; }
    IReadOnlyList<AcpAvailableCommand> AvailableCommands { get; }
    IAcpDialect Dialect { get; }
    string SourceLabel { get; }
    string GetStderrSnapshot();

    Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default);
    Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default);
    Task CancelAsync();
    Task SetModeAsync(string modeId, CancellationToken cancellationToken = default);
    Task SetModelAsync(string modelId, CancellationToken cancellationToken = default);
    Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default);
    Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default);

    Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task LogoutAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(new AcpSessionListResult());
    Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("ACP session/fork is not supported by this session.");
    /// <summary>
    /// Forks the saved session <paramref name="sourceSessionId"/> in a short-lived second agent process that starts
    /// with this session's launch environment changed by <paramref name="environmentOverrides"/> (a null value unsets
    /// the variable). For an agent that reads the transcript to copy from its own environment while a wrapper
    /// launcher put the transcript elsewhere, which this process cannot be pointed at once it runs.
    /// </summary>
    Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Forking in a separate process is not supported by this session.");
    Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) => null;
}

/// <summary>Creates a live <see cref="IAcpSession"/> for a resolved launch plan.</summary>
public interface IAcpSessionFactory
{
    IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks);
}

public sealed class AcpSessionCallbacks
{
    public int PreferredProtocolVersion { get; init; } = AcpProtocolConstants.DefaultPreferredProtocolVersion;
    public bool EnableFormElicitation { get; init; } = true;
    public bool EnableUrlElicitation { get; init; } = true;
    public bool EnableClientFileSystem { get; init; }
    public bool EnableClientTerminal { get; init; }
    public bool EnableTerminalAuth { get; init; } = true;
    public IReadOnlyList<AcpMcpServerConfig> McpServers { get; init; } = [];
    public IReadOnlyList<string>? AllowedFileSystemRoots { get; init; }
    public Func<string, string?>? TryReadUnsavedBuffer { get; init; }
    public Action<string, string>? OnFileWritten { get; init; }
    public Func<string>? GetActivePermissionMode { get; init; }
    /// <summary>Predicate marking first-party tool calls (the host's own MCP servers) approved without involving the user.</summary>
    public Func<AcpToolCallUpdate, bool>? AutoApproveToolCall { get; init; }
    public Func<AcpPermissionRequest, CancellationToken, Task<string?>>? OnPermissionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<string>>?>>? OnQuestionRequest { get; init; }
    public Func<AcpQuestionRequest, CancellationToken, Task<AcpFormElicitationResponse>>? OnFormElicitationRequest { get; init; }
    public Func<AcpUrlElicitationRequest, CancellationToken, Task<AcpElicitationAction>>? OnUrlElicitationRequest { get; init; }
}

/// <summary>Production factory spawning local stdio ACP subprocesses or remote WebSocket / Streamable HTTP ACP sessions.</summary>
public sealed class AcpProcessSessionFactory(AcpDialectRegistry dialects) : IAcpSessionFactory
{
    public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
    {
        var dialect = dialects.Resolve(plan.DialectId);
        if (AcpLaunchResolver.IsRemoteTransport(plan.Transport))
        {
            return new AcpRemoteSession(plan, dialect, callbacks);
        }
        return new AcpProcessSession(plan, dialect, callbacks);
    }
}

/// <summary>Owns a child ACP OS process, captures its stderr ring buffer, and drives <see cref="AcpSessionRuntime"/>.</summary>
public sealed class AcpProcessSession : IAcpSession
{
    private const int MaxStderrChars = 64 * 1024;

    private readonly AcpLaunchPlan _plan;
    private readonly IAcpDialect _dialect;
    private readonly AcpSessionCallbacks _callbacks;
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrGate = new();
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private System.Diagnostics.Process? _process;
    private EventHandler? _processExitedHandler;
    private AcpSessionRuntime? _runtime;
    private AcpTerminalHandler? _terminalHandler;
    private bool _disposed;
    // Hands a process started on the thread pool over to this session, or to nothing when it was disposed meanwhile.
    private readonly Lock _processGate = new();

    public AcpProcessSession(AcpLaunchPlan plan, IAcpDialect dialect, AcpSessionCallbacks callbacks)
    {
        _plan = plan;
        _dialect = dialect;
        _callbacks = callbacks;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected => _runtime is { IsClosed: false } && _process is { HasExited: false };
    public Task ProcessExited => _processExited.Task;
    public string? SessionId => _runtime?.SessionId;
    public AcpInitializeResult? Initialized => _runtime?.Initialized;
    public AcpSessionModeState? Modes => _runtime?.Modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];
    public AcpSessionModelState? Models => _runtime?.Models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];
    public IAcpDialect Dialect => _dialect;
    public string SourceLabel => _plan.SourceLabel;

    public string GetStderrSnapshot()
    {
        lock (_stderrGate)
        {
            return _stderr.ToString();
        }
    }

    public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) =>
        _terminalHandler?.TryGetSnapshot(terminalId);

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Creating the process (and looking at the folder) can take tens of milliseconds: not on the caller's thread,
        // which is usually the UI thread.
        var (proc, onExited, effectiveCwd) = await Task.Run(() => StartProcess(workingDirectory), cancellationToken).ConfigureAwait(false);
        var adopted = false;
        lock (_processGate)
        {
            if (!_disposed)
            {
                _processExitedHandler = onExited;
                _process = proc;
                adopted = true;
            }
        }
        if (!adopted)
        {
            // Disposed while it was starting: nothing else would stop it.
            try { proc.Exited -= onExited; } catch { }
            try { proc.Kill(entireProcessTree: true); } catch { }
            proc.Dispose();
            _processExited.TrySetResult();
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (SafeHasExited(proc))
        {
            _processExited.TrySetResult();
        }
        var stderrTask = Task.Run(() => PumpStderrAsync(proc.StandardError));

        AcpFileSystemHandler? fsHandler = null;
        if (_callbacks.EnableClientFileSystem)
        {
            fsHandler = new AcpFileSystemHandler(
                _callbacks.AllowedFileSystemRoots,
                _callbacks.TryReadUnsavedBuffer,
                _callbacks.OnFileWritten);
        }
        if (_callbacks.EnableClientTerminal)
        {
            _terminalHandler = new AcpTerminalHandler(effectiveCwd, _plan.Environment);
        }

        var runtime = new AcpSessionRuntime(
            proc.StandardOutput.BaseStream,
            proc.StandardInput.BaseStream,
            new AcpSessionRuntimeOptions
            {
                Dialect = _dialect,
                PermissionStrategy = _plan.PermissionStrategy,
                PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
                EnableFormElicitation = _callbacks.EnableFormElicitation,
                EnableUrlElicitation = _callbacks.EnableUrlElicitation,
                EnableClientFileSystem = _callbacks.EnableClientFileSystem,
                EnableClientTerminal = _callbacks.EnableClientTerminal,
                EnableTerminalAuth = _callbacks.EnableTerminalAuth,
                AgentVersion = _plan.AgentVersion,
                InitializeTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60),
                Environment = _plan.Environment,
                McpServers = _callbacks.McpServers,
                FileSystemHandler = fsHandler,
                TerminalHandler = _terminalHandler,
                GetActivePermissionMode = _callbacks.GetActivePermissionMode,
                AutoApproveToolCall = _callbacks.AutoApproveToolCall,
                OnPermissionRequest = _callbacks.OnPermissionRequest,
                OnQuestionRequest = _callbacks.OnQuestionRequest,
                OnFormElicitationRequest = _callbacks.OnFormElicitationRequest,
                OnUrlElicitationRequest = _callbacks.OnUrlElicitationRequest,
            });
        runtime.EventReceived += evt => EventReceived?.Invoke(evt);
        _runtime = runtime;

        try
        {
            return await runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await DisposeAsync().ConfigureAwait(false);
            try { await stderrTask.WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
            var stderr = GetStderrSnapshot().Trim();
            if (!string.IsNullOrWhiteSpace(stderr) && !ex.Message.Contains(stderr, StringComparison.Ordinal) && ex is not AcpAuthRequiredException)
            {
                var tail = string.Join("\n", stderr.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(6));
                throw new AcpException($"{ex.Message}\n{tail}", ex);
            }
            throw;
        }
    }

    private (System.Diagnostics.Process Process, EventHandler OnExited, string WorkingDirectory) StartProcess(string workingDirectory)
    {
        var effectiveCwd = Directory.Exists(workingDirectory) ? workingDirectory : _plan.WorkingDirectory;
        var psi = new ProcessStartInfo
        {
            FileName = _plan.Executable,
            WorkingDirectory = effectiveCwd,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in _plan.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        psi.Environment.Clear();
        foreach (var (k, v) in _plan.Environment)
        {
            psi.Environment[k] = v;
        }
        foreach (var unset in _plan.UnsetEnvironment)
        {
            psi.Environment.Remove(unset);
        }

        var proc = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
        EventHandler onExited = (_, _) => _processExited.TrySetResult();
        proc.Exited += onExited;
        bool started;
        try
        {
            started = proc.Start();
        }
        catch
        {
            try { proc.Exited -= onExited; } catch { }
            proc.Dispose();
            _processExited.TrySetResult();
            throw;
        }
        if (!started)
        {
            try { proc.Exited -= onExited; } catch { }
            proc.Dispose();
            _processExited.TrySetResult();
            throw new InvalidOperationException($"Failed to start ACP process '{_plan.Executable}'.");
        }
        return (proc, onExited, effectiveCwd);
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken);

    public Task CancelAsync() => _runtime?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().AuthenticateAsync(methodId, meta, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().LogoutAsync(cancellationToken);

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ListSessionsAsync(workingDirectory, cursor, cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ForkSessionAsync(sessionId: null, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken);

    public async Task<AcpSessionStartResult> ForkSessionInSeparateProcessAsync(
        string sourceSessionId,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceSessionId);
        var environment = new Dictionary<string, string>(_plan.Environment);
        var unset = new List<string>(_plan.UnsetEnvironment);
        foreach (var (name, value) in environmentOverrides)
        {
            unset.RemoveAll(u => string.Equals(u, name, StringComparison.Ordinal));
            if (value is null)
            {
                environment.Remove(name);
                unset.Add(name);
            }
            else
            {
                environment[name] = value;
            }
        }

        // Only the fork runs here: no MCP servers, client tools, or prompts to the user.
        var callbacks = new AcpSessionCallbacks
        {
            PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
            EnableFormElicitation = false,
            EnableUrlElicitation = false,
            EnableTerminalAuth = false,
            GetActivePermissionMode = _callbacks.GetActivePermissionMode,
        };
        await using var helper = new AcpProcessSession(_plan with { Environment = environment, UnsetEnvironment = unset }, _dialect, callbacks);
        await helper.StartAsync(workingDirectory, cancellationToken: cancellationToken).ConfigureAwait(false);
        return await helper.RequireRuntime()
            .ForkSessionAsync(sessionId: sourceSessionId, workingDirectory: workingDirectory, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
    }

    public Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        _runtime?.CloseSessionAsync(cancellationToken: cancellationToken) ?? Task.CompletedTask;

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequireRuntime().DeleteSessionAsync(sessionId, cancellationToken);

    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().ArchiveSessionAsync(cancellationToken: cancellationToken);

    public async ValueTask DisposeAsync()
    {
        System.Diagnostics.Process? proc;
        lock (_processGate)
        {
            if (_disposed) return;
            _disposed = true;
            proc = _process;
        }
        var rt = _runtime;
        var termHandler = _terminalHandler;

        if (rt is not null)
        {
            try { await rt.CancelAsync().ConfigureAwait(false); } catch { }
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
                await rt.CloseSessionAsync(cancellationToken: closeCts.Token).ConfigureAwait(false);
            }
            catch { }
            rt.DrainNotifications();
        }

        // Terminate the child process tree and any client-hosted terminals BEFORE disposing the JSON-RPC peer,
        // so stdout hits EOF immediately and AcpJsonRpcPeer.DisposeAsync never blocks waiting on an active pipe read.
        var terminalDisposeTask = termHandler is not null
            ? DisposeTerminalHandlerAsync(termHandler)
            : Task.CompletedTask;

        if (proc is not null)
        {
            try { proc.StandardInput.Close(); } catch { }
            try
            {
                if (!proc.HasExited)
                {
                    using var graceCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
                    try { await proc.WaitForExitAsync(graceCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        try
                        {
                            using var reapCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                            await proc.WaitForExitAsync(reapCts.Token).ConfigureAwait(false);
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        await terminalDisposeTask.ConfigureAwait(false);

        if (rt is not null)
        {
            try { await rt.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (proc is not null)
        {
            if (_processExitedHandler is { } handler)
            {
                try { proc.Exited -= handler; } catch { }
                _processExitedHandler = null;
            }
            proc.Dispose();
        }
        _processExited.TrySetResult();
    }

    private static async Task DisposeTerminalHandlerAsync(AcpTerminalHandler handler)
    {
        try { await handler.DisposeAsync().ConfigureAwait(false); } catch { }
    }

    private static bool SafeHasExited(System.Diagnostics.Process proc)
    {
        try { return proc.HasExited; }
        catch { return true; }
    }

    private AcpSessionRuntime RequireRuntime() =>
        _runtime ?? throw new InvalidOperationException("ACP session has not been started.");

    private async Task PumpStderrAsync(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (_stderrGate)
                {
                    if (_stderr.Length + line.Length + 1 > MaxStderrChars)
                    {
                        var trim = Math.Min(_stderr.Length, MaxStderrChars / 2);
                        _stderr.Remove(0, trim);
                    }
                    _stderr.AppendLine(line);
                }
            }
        }
        catch { /* Stream closed on exit. */ }
    }
}

/// <summary>Remote ACP session communicating over WebSocket (<c>ws</c>/<c>wss</c>) or Streamable HTTP (<c>http</c>/<c>https</c>).</summary>
public sealed class AcpRemoteSession : IAcpSession
{
    private readonly AcpLaunchPlan _plan;
    private readonly IAcpDialect _dialect;
    private readonly AcpSessionCallbacks _callbacks;
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private IAcpTransport? _transport;
    private AcpSessionRuntime? _runtime;
    private AcpTerminalHandler? _terminalHandler;
    private bool _disposed;

    public AcpRemoteSession(AcpLaunchPlan plan, IAcpDialect dialect, AcpSessionCallbacks callbacks)
    {
        _plan = plan;
        _dialect = dialect;
        _callbacks = callbacks;
    }

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected => _runtime is { IsClosed: false };
    public Task ProcessExited => _processExited.Task;
    public string? SessionId => _runtime?.SessionId;
    public AcpInitializeResult? Initialized => _runtime?.Initialized;
    public AcpSessionModeState? Modes => _runtime?.Modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];
    public AcpSessionModelState? Models => _runtime?.Models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];
    public IAcpDialect Dialect => _dialect;
    public string SourceLabel => _plan.SourceLabel;

    public string GetStderrSnapshot() => "";

    public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) =>
        _terminalHandler?.TryGetSnapshot(terminalId);

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (string.IsNullOrWhiteSpace(_plan.Endpoint) || !Uri.TryCreate(_plan.Endpoint, UriKind.Absolute, out var uri))
        {
            throw new InvalidOperationException("Remote ACP endpoint URL is missing or invalid.");
        }

        if (string.Equals(_plan.Transport, "ws", StringComparison.OrdinalIgnoreCase)
            || string.Equals(_plan.Transport, "websocket", StringComparison.OrdinalIgnoreCase))
        {
            var ws = new AcpWebSocketTransport(uri, _plan.Headers);
            await ws.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _transport = ws;
        }
        else
        {
            _transport = new AcpStreamableHttpTransport(uri, _plan.Headers);
        }

        AcpFileSystemHandler? fsHandler = null;
        if (_callbacks.EnableClientFileSystem)
        {
            fsHandler = new AcpFileSystemHandler(
                _callbacks.AllowedFileSystemRoots,
                _callbacks.TryReadUnsavedBuffer,
                _callbacks.OnFileWritten);
        }
        if (_callbacks.EnableClientTerminal)
        {
            _terminalHandler = new AcpTerminalHandler(workingDirectory, _plan.Environment);
        }

        var runtime = new AcpSessionRuntime(
            _transport,
            new AcpSessionRuntimeOptions
            {
                Dialect = _dialect,
                PermissionStrategy = _plan.PermissionStrategy,
                PreferredProtocolVersion = _callbacks.PreferredProtocolVersion,
                EnableFormElicitation = _callbacks.EnableFormElicitation,
                EnableUrlElicitation = _callbacks.EnableUrlElicitation,
                EnableClientFileSystem = _callbacks.EnableClientFileSystem,
                EnableClientTerminal = _callbacks.EnableClientTerminal,
                EnableTerminalAuth = _callbacks.EnableTerminalAuth,
                AgentVersion = _plan.AgentVersion,
                InitializeTimeout = _plan.InitializeTimeout ?? TimeSpan.FromSeconds(60),
                Environment = _plan.Environment,
                McpServers = _callbacks.McpServers,
                FileSystemHandler = fsHandler,
                TerminalHandler = _terminalHandler,
                GetActivePermissionMode = _callbacks.GetActivePermissionMode,
                AutoApproveToolCall = _callbacks.AutoApproveToolCall,
                OnPermissionRequest = _callbacks.OnPermissionRequest,
                OnQuestionRequest = _callbacks.OnQuestionRequest,
                OnFormElicitationRequest = _callbacks.OnFormElicitationRequest,
                OnUrlElicitationRequest = _callbacks.OnUrlElicitationRequest,
            });
        runtime.EventReceived += evt =>
        {
            if (evt is AcpClosedEvent)
            {
                _processExited.TrySetResult();
            }
            EventReceived?.Invoke(evt);
        };
        _runtime = runtime;

        try
        {
            return await runtime.StartSessionAsync(workingDirectory, additionalDirectories, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken);

    public Task CancelAsync() => _runtime?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().AuthenticateAsync(methodId, meta, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().LogoutAsync(cancellationToken);

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ListSessionsAsync(workingDirectory, cursor, cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ForkSessionAsync(sessionId: null, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken);

    public Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        _runtime?.CloseSessionAsync(cancellationToken: cancellationToken) ?? Task.CompletedTask;

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequireRuntime().DeleteSessionAsync(sessionId, cancellationToken);

    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().ArchiveSessionAsync(cancellationToken: cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_runtime is { } rt)
        {
            try { await rt.CancelAsync().ConfigureAwait(false); } catch { }
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                await rt.CloseSessionAsync(cancellationToken: closeCts.Token).ConfigureAwait(false);
            }
            catch { }
            rt.DrainNotifications();
            await rt.DisposeAsync().ConfigureAwait(false);
        }
        if (_terminalHandler is { } termHandler)
        {
            try { await termHandler.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _processExited.TrySetResult();
    }

    private AcpSessionRuntime RequireRuntime() =>
        _runtime ?? throw new InvalidOperationException("ACP remote session has not been started.");
}
