using Octopus.Acp.Client;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;

namespace Octopus.App.Tests;

/// <summary>Deterministic in-memory ACP session for offline A7 NativeAOT runs (never spawns real CLIs).</summary>
internal sealed class FakeAcpSession : IAcpSession
{
    public FakeAcpSession(AcpLaunchPlan plan, IAcpDialect dialect, AcpSessionCallbacks callbacks)
    {
        Plan = plan;
        Dialect = dialect;
        Callbacks = callbacks;
    }

    public AcpLaunchPlan Plan { get; }
    public AcpSessionCallbacks Callbacks { get; }
    public List<(string Text, IReadOnlyList<AcpPromptAttachment>? Attachments)> SentPrompts { get; } = [];
    public List<string> SetModes { get; } = [];
    public List<string> SetModels { get; } = [];
    public List<(string Id, string Value)> SetConfigs { get; } = [];
    public List<(string Id, bool Value)> SetBoolConfigs { get; } = [];
    public IReadOnlyList<string>? LastAdditionalDirectories { get; private set; }
    public List<string> AuthenticatedMethods { get; } = [];
    public int LogoutCount { get; private set; }
    public List<string> DeletedSessions { get; } = [];
    public int CancelCount { get; private set; }

    public Func<FakeAcpSession, string, IReadOnlyList<AcpPromptAttachment>?, CancellationToken, Task<AcpPromptResult>>? PromptHandler { get; set; }
    public Func<FakeAcpSession, Task>? CancelHandler { get; set; }
    public Func<FakeAcpSession, string, CancellationToken, Task>? SetModeHandler { get; set; }
    public Func<FakeAcpSession, string, CancellationToken, Task>? SetModelHandler { get; set; }
    public Func<FakeAcpSession, string, string, CancellationToken, Task>? SetConfigOptionHandler { get; set; }
    public Func<FakeAcpSession, string?, string?, CancellationToken, Task<AcpSessionListResult>>? ListSessionsHandler { get; set; }
    public Func<FakeAcpSession, string?, string?, CancellationToken, Task<AcpSessionStartResult>>? ForkSessionHandler { get; set; }
    public Func<string, AcpTerminalSnapshot?>? TerminalSnapshotHandler { get; set; }

    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _startCount;
    private int _disposeCount;

    public event Action<AcpRuntimeEvent>? EventReceived;

    public int StartCount => Volatile.Read(ref _startCount);
    public int DisposeCount => Volatile.Read(ref _disposeCount);
    public ManualResetEventSlim? DisposeStarted { get; set; }
    public ManualResetEventSlim? DisposeRelease { get; set; }
    public ManualResetEventSlim? StartEntered { get; set; }
    public TaskCompletionSource? StartGate { get; set; }
    public Exception? StartException { get; set; }

    public bool IsConnected { get; set; } = true;
    public Task ProcessExited => _processExited.Task;
    public void SignalProcessExited() => _processExited.TrySetResult();
    public string? SessionId { get; set; } = "fake-acp-session-1";
    public AcpInitializeResult? Initialized { get; set; } = new()
    {
        ProtocolVersion = 1,
        AgentCapabilities = new() { PromptCapabilities = new() { Image = true } },
    };
    public AcpSessionModeState? Modes { get; set; }
    public List<AcpSessionConfigOption> MutableConfigOptions { get; set; } = [];
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => MutableConfigOptions;
    public AcpSessionModelState? Models { get; set; }
    public List<AcpAvailableCommand> MutableCommands { get; set; } = [];
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => MutableCommands;
    public IAcpDialect Dialect { get; }
    public string SourceLabel => Plan.SourceLabel;
    public string StderrText { get; set; } = "";

    public string GetStderrSnapshot() => StderrText;

    public void Emit(AcpRuntimeEvent evt) => EventReceived?.Invoke(evt);

    public Action<FakeAcpSession, string?>? StartHandler { get; set; }
    public Func<FakeAcpSession, string?, CancellationToken, Task<AcpSessionStartResult>>? StartAsyncHandler { get; set; }
    public Action<FakeAcpSession>? DisposeHandler { get; set; }

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _startCount);
        LastAdditionalDirectories = additionalDirectories;
        StartHandler?.Invoke(this, resumeSessionId);
        StartEntered?.Set();
        if (StartGate is not null)
        {
            await StartGate.Task.ConfigureAwait(false);
        }
        if (StartException is not null)
        {
            throw StartException;
        }
        if (StartAsyncHandler is not null)
        {
            return await StartAsyncHandler(this, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        return new AcpSessionStartResult
        {
            Kind = string.IsNullOrEmpty(resumeSessionId) ? "new" : "load",
            SessionId = SessionId ?? "fake-acp-session-1",
            Modes = Modes,
            Models = Models,
            ConfigOptions = [.. MutableConfigOptions],
        };
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default)
    {
        SentPrompts.Add((text, attachments));
        if (PromptHandler is not null)
        {
            return PromptHandler(this, text, attachments, cancellationToken);
        }
        return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
    }

    public bool DeferSubmissionCallback { get; set; }
    public Action? StoredSubmissionCallback { get; private set; }

    public Task<AcpPromptResult> PromptWithSubmissionCallbackAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments,
        Action? onPromptWritten,
        CancellationToken cancellationToken = default)
    {
        if (DeferSubmissionCallback && onPromptWritten is not null)
        {
            StoredSubmissionCallback = onPromptWritten;
        }
        else
        {
            onPromptWritten?.Invoke();
        }
        return PromptAsync(text, attachments, cancellationToken);
    }

    public Task CancelAsync()
    {
        CancelCount++;
        return CancelHandler is not null ? CancelHandler(this) : Task.CompletedTask;
    }

    public async Task SetModeAsync(string modeId, CancellationToken cancellationToken = default)
    {
        SetModes.Add(modeId);
        if (SetModeHandler is not null)
        {
            await SetModeHandler(this, modeId, cancellationToken).ConfigureAwait(false);
        }
        Modes?.CurrentModeId = modeId;
    }

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default)
    {
        SetModels.Add(modelId);
        return SetModelHandler is not null ? SetModelHandler(this, modelId, cancellationToken) : Task.CompletedTask;
    }

    public bool RejectUnknownConfigValues { get; set; }
    public bool EmitConfigOptionsOnSet { get; set; }

    public async Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default)
    {
        SetConfigs.Add((configId, value));
        if (SetConfigOptionHandler is not null)
        {
            await SetConfigOptionHandler(this, configId, value, cancellationToken).ConfigureAwait(false);
        }
        var opt = MutableConfigOptions.FirstOrDefault(o => string.Equals(o.Id, configId, StringComparison.OrdinalIgnoreCase));
        if (opt is null) return;
        if (RejectUnknownConfigValues
            && opt.Options.Count > 0
            && !opt.Options.Any(o => string.Equals(o.Value, value, StringComparison.OrdinalIgnoreCase)))
        {
            Emit(new AcpConfigOptionsUpdatedEvent([.. MutableConfigOptions]));
            return;
        }
        opt.CurrentValue = value;
        if (EmitConfigOptionsOnSet)
        {
            Emit(new AcpConfigOptionsUpdatedEvent([.. MutableConfigOptions]));
        }
    }

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default)
    {
        SetBoolConfigs.Add((configId, value));
        return Task.CompletedTask;
    }

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default)
    {
        AuthenticatedMethods.Add(methodId);
        return Task.CompletedTask;
    }

    public Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        LogoutCount++;
        return Task.CompletedTask;
    }

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        ListSessionsHandler is not null
            ? ListSessionsHandler(this, workingDirectory, cursor, cancellationToken)
            : Task.FromResult(new AcpSessionListResult());

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        ForkSessionHandler is not null
            ? ForkSessionHandler(this, workingDirectory, cursorId, cancellationToken)
            : Task.FromResult(new AcpSessionStartResult { Kind = "fork", SessionId = $"{SessionId}-fork" });

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        DeletedSessions.Add(sessionId);
        return Task.CompletedTask;
    }

    public AcpTerminalSnapshot? TryGetTerminalSnapshot(string terminalId) =>
        TerminalSnapshotHandler?.Invoke(terminalId);

    public ValueTask DisposeAsync()
    {
        Interlocked.Increment(ref _disposeCount);
        IsConnected = false;
        DisposeStarted?.Set();
        DisposeRelease?.Wait(TimeSpan.FromSeconds(10));
        _processExited.TrySetResult();
        DisposeHandler?.Invoke(this);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeAcpSessionFactory(AcpDialectRegistry dialects) : IAcpSessionFactory
{
    public List<FakeAcpSession> Created { get; } = [];
    public Action<FakeAcpSession>? ConfigureNext { get; set; }
    public Func<AcpLaunchPlan, AcpSessionCallbacks, IAcpSession>? CreateOverride { get; set; }

    public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
    {
        if (CreateOverride is not null)
        {
            return CreateOverride(plan, callbacks);
        }
        var session = new FakeAcpSession(plan, dialects.Resolve(plan.DialectId), callbacks);
        ConfigureNext?.Invoke(session);
        Created.Add(session);
        return session;
    }
}
