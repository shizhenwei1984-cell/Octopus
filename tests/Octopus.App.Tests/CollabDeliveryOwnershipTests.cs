using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Acp.Protocol;
using Octopus.Agents.Signals;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Collab.Ledger;
using Octopus.App.Collab.Sessions;
using Octopus.App.Composition;
using Octopus.App.Remote;
using Octopus.App.Services;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Terminal;
using Octopus.Terminal.Avalonia;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.App.Tests;

public sealed class CollabDeliveryOwnershipTests
{
    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        private readonly object _gate = new();

        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy { get; set; }
        public bool IsConnected { get; set; } = true;
        public string? CurrentStatusDetail { get; set; }
        public List<string> DeliveredPrompts { get; } = [];
        public Func<string, string?, string?, CancellationToken, Task<bool>>? OnDeliver { get; set; }
        public Func<CollabDeliveryRequest, CancellationToken, Task<bool>>? OnDeliverRequest { get; set; }
        public int ActiveCancelCount { get; private set; }
        public int QueuedCancelReturn { get; set; }
        public bool TracksActiveTurn { get; set; }
        public bool HasActiveTurn { get; set; }
        public CollabTurnRef? ActiveCollabTurn { get; set; }
        public bool SupportsExactDeliveryWithdrawal { get; set; }
        public List<CollabTurnRef> CancelledQueuedTargets { get; } = [];

        public async Task<bool> DeliverCollabPromptAsync(
            string promptText,
            string? threadId = null,
            string? taskId = null,
            CancellationToken cancellationToken = default)
        {
            if (OnDeliver is not null)
            {
                var accepted = await OnDeliver(promptText, threadId, taskId, cancellationToken);
                if (accepted)
                {
                    lock (_gate) DeliveredPrompts.Add(promptText);
                }
                return accepted;
            }
            lock (_gate) DeliveredPrompts.Add(promptText);
            return true;
        }

        public async Task<bool> DeliverCollabPromptAsync(CollabDeliveryRequest request, CancellationToken cancellationToken = default)
        {
            if (OnDeliverRequest is not null)
            {
                var accepted = await OnDeliverRequest(request, cancellationToken);
                if (accepted)
                {
                    lock (_gate) DeliveredPrompts.Add(request.PromptText);
                }
                return accepted;
            }
            if (request.ShouldCommit is not null && !request.ShouldCommit())
            {
                return false;
            }
            return await DeliverCollabPromptAsync(request.PromptText, request.ThreadId, request.TaskId, cancellationToken);
        }

        public int CancelQueuedCollabPrompts(string? threadId = null, string? taskId = null)
        {
            CancelledQueuedTargets.Add(new CollabTurnRef(threadId, taskId));
            return QueuedCancelReturn;
        }

        public int CancelQueuedCollabPrompts(CollabTurnRef target)
        {
            CancelledQueuedTargets.Add(target);
            return QueuedCancelReturn;
        }

        public Task CancelActiveTurnAsync()
        {
            ActiveCancelCount++;
            return Task.CompletedTask;
        }

        public string ReadRecentSummary(int maxTurns = 5) => "Summary";
    }

    private sealed class FakeRemoteHost : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _sequence;

        public bool SupportsAcpGui => true;
        public bool SupportsScopedCancel { get; set; } = true;
        public Task Completion => _closed.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;
        public Func<string, CancellationToken, Task<AcpSnapshotMessage>>? AttachHandler { get; set; }
        public List<string> Cancels { get; } = [];
        public AcpSnapshotMessage InitialSnapshot { get; set; } = new()
        {
            ItemId = "remote-1",
            Sequence = 1,
            State = AcpStates.Ready,
            Entries = [],
        };

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) =>
            throw new NotSupportedException();

        public async Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            if (AttachHandler is not null)
            {
                var snap = await AttachHandler(itemId, ct);
                _sequence = Math.Max(_sequence, snap.Sequence);
                return snap;
            }
            _sequence = Math.Max(_sequence, InitialSnapshot.Sequence);
            return InitialSnapshot;
        }

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;
        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) => Task.CompletedTask;
        public List<(string Text, string? DeliveryId)> Prompts { get; } = [];

        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct)
        {
            Prompts.Add((text, collabDeliveryId));
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, CancellationToken ct)
        {
            Cancels.Add(itemId);
            return Task.CompletedTask;
        }
        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            CancelTurnAsync(itemId, ct);
        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) => Task.CompletedTask;

        public void PushUpdate(string itemId, string state, params AcpEntryMessage[] upserts)
        {
            AcpUpdated?.Invoke(new AcpUpdateMessage
            {
                ItemId = itemId,
                Sequence = Interlocked.Increment(ref _sequence),
                State = state,
                Upserts = [.. upserts],
            });
        }
    }

    private sealed class ControlledTerminalConnection : ITerminalConnection
    {
        private readonly Channel<byte[]> _output = Channel.CreateUnbounded<byte[]>();
        private readonly TaskCompletionSource<TerminalExit> _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Written { get; } = [];
        public int ProcessId => 4242;
        public Task<TerminalExit> Exited => _exited.Task;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadOutputAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var chunk in _output.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return chunk;
            }
        }

        public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask>? WriteHandler { get; set; }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            Written.Add(Encoding.UTF8.GetString(data.Span));
            return WriteHandler is not null ? WriteHandler(data, cancellationToken) : ValueTask.CompletedTask;
        }

        public ValueTask ResizeAsync(int columns, int rows, int pixelWidth = 0, int pixelHeight = 0) => ValueTask.CompletedTask;

        public ValueTask SignalAsync(TerminalSignal signal)
        {
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }

        public ValueTask<string?> GetForegroundProcessNameAsync() => ValueTask.FromResult<string?>(null);

        public void Emit(string text) => _output.Writer.TryWrite(Encoding.UTF8.GetBytes(text));

        public ValueTask DisposeAsync()
        {
            _output.Writer.TryComplete();
            _exited.TrySetResult(new TerminalExit(0, null));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SingleConnectionFactory(ITerminalConnection connection) : ITerminalConnectionFactory
    {
        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows) => connection;
    }

    private sealed class RecordingConnectionFactory(params ControlledTerminalConnection[] scripted) : ITerminalConnectionFactory
    {
        private int _next;
        public List<ControlledTerminalConnection> Created { get; } = [];

        public ITerminalConnection Start(LaunchSpec spec, int columns, int rows)
        {
            var index = Interlocked.Increment(ref _next) - 1;
            var connection = index < scripted.Length ? scripted[index] : new ControlledTerminalConnection();
            lock (Created) Created.Add(connection);
            return connection;
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static async Task<(Project Project, ProjectItem Parent, RecordingBridge ParentBridge, ProjectItem Worker, RecordingBridge WorkerBridge, CollabCoordinator Coordinator)>
        SetUpPairAsync(string prefix)
    {
        await Task.Yield();
        var dir = Directory.CreateTempSubdirectory(prefix).FullName;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(dir);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Parent", Surface = AgentSurface.Gui };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        projects.AddItem(project, worker, activate: false);
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.Server.Start();
        var parentBridge = new RecordingBridge(parent.Id, "claude", parent.Title, dir);
        var workerBridge = new RecordingBridge(worker.Id, "codex", worker.Title, dir);
        coordinator.RegisterGuiSession(parentBridge);
        coordinator.RegisterGuiSession(workerBridge);
        return (project, parent, parentBridge, worker, workerBridge, coordinator);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        for (var i = 0; i < 80 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25, ct);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_reports_structured_delivery_status_for_delivered_and_failed()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, parentBridge, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-reply-");

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Task 1", ["goal"] = "Task 1" },
            ct);
        var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

        parentBridge.OnDeliver = (_, _, _, _) => Task.FromResult(false);
        var failedReply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Attempt 1", ["status"] = "continue" },
            ct);
        var failedBody = Body(failedReply);
        Assert.Equal("failed", failedBody["delivery"]?.GetValue<string>());
        Assert.Equal("wakeup_not_accepted", failedBody["delivery_error"]?.GetValue<string>());
        Assert.Equal(parent.Id, failedBody["recipient_session_id"]?.GetValue<string>());

        parentBridge.OnDeliver = (_, _, _, _) => Task.FromResult(true);
        var okReply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Attempt 2", ["status"] = "agreed" },
            ct);
        var okBody = Body(okReply);
        Assert.Equal("delivered", okBody["delivery"]?.GetValue<string>());
        Assert.Equal(parent.Id, okBody["delivered_to"]?.GetValue<string>());
    }

    [AvaloniaFact, FreshApp]
    public async Task Explicit_reply_for_first_task_followed_by_end_turn_preserves_queued_second_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-order-");

        var firstRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "First", ["goal"] = "First" },
            ct);
        var firstBody = Body(firstRes);
        var firstThreadId = firstBody["thread_id"]!.GetValue<string>();

        var secondRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Second", ["goal"] = "Second" },
            ct);
        var secondTaskId = Body(secondRes)["task_id"]!.GetValue<string>();

        // Worker explicitly replies to Task 1 while Task 2 is queued behind it.
        var replyRes = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = firstThreadId, ["message"] = "First done", ["status"] = "agreed" },
            ct);
        Assert.Null(replyRes["isError"]);

        // Now Task 1's turn finishes with an uncorrelated end-of-turn callback: it must NOT consume Task 2.
        coordinator.NotifyTurnCompleted(worker.Id, "First turn trailing summary");
        await Task.Delay(120, ct);

        var secondTask = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == secondTaskId);
        Assert.Equal(CollabTaskStatus.Running, secondTask.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancelling_queued_second_task_does_not_interrupt_active_first_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-qcancel-");

        await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Active first", ["goal"] = "Active first" },
            ct);

        var secondRes = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Queued second", ["goal"] = "Queued second" },
            ct);
        var secondTaskId = Body(secondRes)["task_id"]!.GetValue<string>();

        var cancelRes = await coordinator.CallToolAsync(
            parent.Id,
            "cancel_task",
            new JsonObject { ["task_id"] = secondTaskId },
            ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Equal(0, workerBridge.ActiveCancelCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task Middle_turn_ending_while_child_task_runs_keeps_parent_task_running()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, root, _, middle, _, coordinator) = await SetUpPairAsync("octopus-slice5-nested-");
        var projects = AppHost.Get<IProjectService>();
        var leaf = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Leaf", Surface = AgentSurface.Gui };
        projects.AddItem(project, leaf, activate: false);
        var leafBridge = new RecordingBridge(leaf.Id, "codex", leaf.Title, project.Path);
        coordinator.RegisterGuiSession(leafBridge);

        var parentTaskRes = await coordinator.CallToolAsync(
            root.Id,
            "delegate_task",
            new JsonObject { ["target"] = middle.Id, ["title"] = "Coordinate", ["goal"] = "Coordinate" },
            ct);
        var parentTaskId = Body(parentTaskRes)["task_id"]!.GetValue<string>();

        var childTaskRes = await coordinator.CallToolAsync(
            middle.Id,
            "delegate_task",
            new JsonObject { ["target"] = leaf.Id, ["title"] = "Subtask", ["goal"] = "Subtask" },
            ct);
        Assert.Null(childTaskRes["isError"]);

        // Middle finishes its turn while leaf is still running; parent task must remain Running (deferred).
        coordinator.NotifyTurnCompleted(middle.Id, "Waiting for leaf to finish");
        await Task.Delay(120, ct);

        var parentTask = coordinator.GetTasksForItem(root.Id).Single(t => t.TaskId == parentTaskId);
        Assert.Equal(CollabTaskStatus.Running, parentTask.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_session_ignores_unrelated_human_turn_on_shared_conversation()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-remote-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var host = new FakeRemoteHost
        {
            InitialSnapshot = new AcpSnapshotMessage
            {
                ItemId = remoteWorker.Id,
                Sequence = 1,
                State = AcpStates.Ready,
                Entries = [],
            },
        };
        using var remote = new RemoteCollabSession(
            host,
            "RemoteBox",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "RemoteBox:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Remote job", ["goal"] = "Remote job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        // An ordinary human prompt and answer finishes on the shared remote conversation: must NOT settle the collab task.
        host.PushUpdate(
            remoteWorker.Id,
            AcpStates.Ready,
            new AcpEntryMessage { Id = "u-human", Kind = AcpEntryKinds.User, Text = "Just a human question" },
            new AcpEntryMessage { Id = "a-human", Kind = AcpEntryKinds.Assistant, Text = "Human answer", IsStreaming = false });

        await Task.Delay(120, ct);
        var task = coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId);
        Assert.Equal(CollabTaskStatus.Running, task.Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_cancelled_bracketed_paste_before_enter_does_not_steal_next_done()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var factory = new SingleConnectionFactory(conn);
        var registry = new TerminalSessionRegistry();
        var spec = new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>());
        var session = registry.GetOrStart(
            "term-item",
            spec,
            factory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        // Enable bracketed paste mode so delivery uses paste + 60ms delay + Enter.
        conn.Emit("\x1b[?2004h");
        await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

        var bridge = new TerminalCollabSession("term-item", "codex", "CLI", Path.GetTempPath(), registry, activity: null);

        using var cancelBeforeEnter = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Trigger cancellation when the fake PTY receives the paste, not on a racing timer.
        conn.WriteHandler = (_, _) =>
        {
            cancelBeforeEnter.Cancel();
            return ValueTask.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            bridge.DeliverCollabPromptAsync("cancelled prompt", "t-1", "task-1", cancelBeforeEnter.Token));
        Assert.Equal("\x1b[200~cancelled prompt\x1b[201~", Assert.Single(conn.Written));

        // Since Enter was never committed, the next terminal Done must not claim an answer for the cancelled prompt.
        conn.Emit("unrelated output\r\n");
        await Task.Delay(40, ct);
        Assert.Null(bridge.TakeAnswer(4000));

        await registry.CloseAsync("term-item");
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_complete_landed_paste_ignores_revocation_after_the_paste()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var factory = new SingleConnectionFactory(conn);
        var registry = new TerminalSessionRegistry();
        var session = registry.GetOrStart(
            "term-after-paste",
            new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>()),
            factory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        conn.Emit("\x1b[?2004h");
        await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);
        var bridge = new TerminalCollabSession("term-after-paste", "codex", "CLI", Path.GetTempPath(), registry, activity: null);
        var commitRevoked = false;
        using var cancelAfterPaste = CancellationTokenSource.CreateLinkedTokenSource(ct);
        conn.WriteHandler = (_, _) =>
        {
            commitRevoked = true;
            cancelAfterPaste.Cancel();
            return ValueTask.CompletedTask;
        };

        var delivered = await bridge.DeliverCollabPromptAsync(
            new CollabDeliveryRequest(
                "wake notification",
                "t-wake",
                TaskId: null,
                DeliveryId: "wkp-wake",
                ExpectReply: false,
                ShouldCommit: () => !commitRevoked,
                CompleteLandedPaste: true),
            cancelAfterPaste.Token);

        Assert.True(delivered);
        Assert.Equal(["\x1b[200~wake notification\x1b[201~", "\r"], conn.Written);
        Assert.Null(session.GetPendingInputRecovery());
        await registry.CloseAsync("term-after-paste");
    }

    [AvaloniaFact, FreshApp]
    public async Task Stale_unaccepted_delivery_is_rejected_cleanly_without_leaving_corrupted_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-stale-");
        var inDeliver = new TaskCompletionSource<CollabDeliveryRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDeliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        workerBridge.OnDeliverRequest = async (req, _) =>
        {
            inDeliver.TrySetResult(req);
            await releaseDeliver.Task;
            return coordinator.TryAcceptCollabDelivery(worker.Id, req);
        };

        var delegateTask = Task.Run(() => coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Stale job", ["goal"] = "Stale job" },
            ct), ct);

        var capturedReq = await inDeliver.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var taskId = Assert.Single(coordinator.GetTasksForItem(parent.Id)).TaskId;
        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);

        releaseDeliver.SetResult();
        var delegateRes = await delegateTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.True(delegateRes["isError"]?.GetValue<bool>());
        Assert.False(coordinator.TryAcceptCollabDelivery(worker.Id, capturedReq));
        Assert.Equal(0, coordinator.TrackedDeliveryCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task StopDelegate_preserves_sibling_queued_prompt_on_same_thread_and_never_interrupts_manual_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, workerBridge, coordinator) = await SetUpPairAsync("octopus-slice5-stop-exact-");
        workerBridge.TracksActiveTurn = true;
        workerBridge.HasActiveTurn = true;
        workerBridge.ActiveCollabTurn = null; // Worker is running an unrelated manual user turn.
        workerBridge.SupportsExactDeliveryWithdrawal = true;
        workerBridge.QueuedCancelReturn = 0;

        var first = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Task 1", ["goal"] = "Task 1" },
            ct);
        var taskId = Body(first)["task_id"]!.GetValue<string>();
        var threadId = Body(first)["thread_id"]!.GetValue<string>();

        // Queue a sibling one-way follow-up on the same thread.
        var follow = await coordinator.CallToolAsync(
            parent.Id,
            "send_message",
            new JsonObject
            {
                ["target_session_id"] = worker.Id,
                ["thread_id"] = threadId,
                ["message"] = "Sibling follow-up",
                ["expect_reply"] = false,
            },
            ct);
        Assert.Null(follow["isError"]);

        // Cancel task 1 while worker is running an unrelated manual turn:
        // must withdraw only task 1 (exact delivery id, no broad 2-arg fallback) and must NOT interrupt the manual turn.
        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Equal(0, workerBridge.ActiveCancelCount);
        Assert.Single(workerBridge.CancelledQueuedTargets);
        Assert.False(string.IsNullOrWhiteSpace(workerBridge.CancelledQueuedTargets[0].DeliveryId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Legacy_remote_host_without_scoped_cancel_warns_without_interrupting_unrelated_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-legacy-remote-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var host = new FakeRemoteHost { SupportsScopedCancel = false };
        using var remote = new RemoteCollabSession(
            host,
            "OldHost",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "OldHost:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Legacy job", ["goal"] = "Legacy job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        var cancelRes = await coordinator.CallToolAsync(parent.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
        Assert.Null(cancelRes["isError"]);
        await Task.Delay(80, ct);

        Assert.Empty(host.Cancels);
        Assert.Contains("OldHost", Body(cancelRes)["warning"]?.GetValue<string>() ?? "", StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_delivery_accepted_after_link_retires_during_commit_still_settles_on_retirement()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var factory = new SingleConnectionFactory(conn);
        var registry = new TerminalSessionRegistry();
        var spec = new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>());
        var session = registry.GetOrStart(
            "term-retire",
            spec,
            factory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        var retiredIds = new List<string>();
        var acceptedIds = new List<string>();
        var bridge = new TerminalCollabSession(
            "term-retire",
            "codex",
            "CLI",
            Path.GetTempPath(),
            registry,
            activity: null,
            onLateRetiredDelivery: id => retiredIds.Add(id),
            onDeliveryAccepted: (id, _) => acceptedIds.Add(id));

        // 1. A delivery whose PTY link exits while WriteAsync is running must be rejected rather than stranded.
        conn.WriteHandler = async (_, _) =>
        {
            await conn.SignalAsync(TerminalSignal.Hangup);
            await WaitUntilAsync(() => !session.IsRunning, ct);
        };
        var deliveredAfterExit = await bridge.DeliverCollabPromptAsync(
            new CollabDeliveryRequest("hello exited", "t-1", "task-1", "dlv-exited-1", ExpectReply: true),
            ct);
        Assert.False(deliveredAfterExit);
        Assert.Empty(acceptedIds);

        // 2. Once a generation is retired (even when onDeliveryAccepted is wired), retirement takes precedence
        //    over acceptance so late-bound deliveries invoke onLateRetiredDelivery instead of stranding (Review §1.1 #3).
        bridge.TakeAcceptedDeliveries(session, session.Generation);
        Assert.True(bridge.ReserveInitialTurn(session, "t-1", "task-1", expectReply: true, deliveryId: "dlv-retire-1"));
        Assert.Contains("dlv-retire-1", retiredIds);
        Assert.DoesNotContain("dlv-retire-1", acceptedIds);

        await registry.CloseAsync("term-retire");
    }

    [AvaloniaFact, FreshApp]
    public async Task Initial_collab_launch_survives_runtime_session_id_discovery()
    {
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-initial-collab-sessionid-").FullName);
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "codex",
            Title = "Cursor-like terminal worker",
            Surface = AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                Prompt = "delegated initial prompt",
                CollabThreadId = "t-initial",
                CollabTaskId = "task-initial",
                CollabDeliveryId = "dlv-initial",
                SessionId = "runtime-discovered-session",
            },
        };
        projects.AddItem(project, item, activate: false);

        var conn = new ControlledTerminalConnection();
        var registry = new TerminalSessionRegistry();
        registry.GetOrStart(
            item.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        using var sessions = new CollabSessions();
        using var index = new CollabProjectIndex(projects);
        using var provider = new TerminalSessionProvider(
            sessions,
            index,
            registry,
            tabs: null,
            AppHost.Get<Octopus.Storage.ISettingsStore>(),
            AppHost.Get<Octopus.Agents.IAgentCatalog>(),
            signals: null,
            activity: null,
            turnEnded: (_, _, _) => { });
        try
        {
            var bridge = Assert.IsType<TerminalCollabSession>(provider.TryAttach(project, item));
            Assert.Equal("dlv-initial", bridge.ActiveTurnDeliveryId);
        }
        finally
        {
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [Fact]
    public void Ledger_RemovePendingForTask_matches_taskless_followup_and_TakeAllPending_preserves_null_delivery_id()
    {
        using var ledger = new CollabLedger(store: null);
        lock (ledger.Gate)
        {
            // 1. Taskless follow-up on thread t-1 must be matched and removed by RemovePendingForTask(t-1, task-1).
            ledger.EnqueuePending("w1", new PendingExpectation("p1", taskId: null, threadId: "t-1", DateTimeOffset.UtcNow, deliveryId: "dlv-followup"));
            var removed = ledger.RemovePendingForTask("w1", "t-1", "task-1");
            Assert.True(removed.WasPending);
            Assert.True(removed.WasHead);
            Assert.Equal("dlv-followup", removed.RemovedDeliveryId);
            Assert.Contains("dlv-followup", removed.RemovedDeliveryIds);

            // 2. TakeAllPending(onlyDeliveryIds) must NOT remove unrelated entries whose DeliveryId is null/empty.
            ledger.EnqueuePending("w2", new PendingExpectation("p1", taskId: "task-null", threadId: "t-null", DateTimeOffset.UtcNow, deliveryId: null));
            ledger.EnqueuePending("w2", new PendingExpectation("p1", taskId: "task-scoped", threadId: "t-scoped", DateTimeOffset.UtcNow, deliveryId: "dlv-scoped"));

            var taken = ledger.TakeAllPending("w2", onlyDeliveryIds: new HashSet<string>(StringComparer.Ordinal) { "dlv-scoped" });
            var only = Assert.Single(taken);
            Assert.Equal("dlv-scoped", only.DeliveryId);
            Assert.True(ledger.HasActivePendingDelivery("w2", deliveryId: null, threadId: "t-null", taskId: "task-null"));
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Delivery_tracker_releases_entries_and_callbacks_run_outside_ledger_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-tracker-");

        // 1. Callbacks in TryAcceptCollabDelivery / TryClaimCollabDelivery must run OUTSIDE _ledger.Gate (no deadlock).
        var acceptCallbackOk = coordinator.TryAcceptCollabDelivery(
            worker.Id,
            new CollabDeliveryRequest("ping", "t-cb", "task-cb", "dlv-cb", ExpectReply: false, ShouldCommit: () =>
            {
                var task = Task.Run(() => coordinator.GetTasksForItem(parent.Id));
                Assert.True(task.Wait(TimeSpan.FromSeconds(2)));
                return true;
            }));
        Assert.True(acceptCallbackOk);

        var claimCallbackOk = coordinator.TryClaimCollabDelivery(
            worker.Id,
            new CollabTurnRef("t-cb", "task-cb", "dlv-cb"),
            shouldDispatch: () =>
            {
                var task = Task.Run(() => coordinator.GetTasksForItem(parent.Id));
                Assert.True(task.Wait(TimeSpan.FromSeconds(2)));
                return true;
            });
        Assert.True(claimCallbackOk);

        // 2. CancelTaskAsync with pre-cancelled token throws without mutating ledger.
        var d1 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Job 1", ["goal"] = "Job 1" },
            ct);
        var task1 = Body(d1)["task_id"]!.GetValue<string>();
        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => coordinator.CancelTaskAsync(task1, "nope", cancelledCts.Token));
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task1).Status);

        // 3. After cancel_task, reply_thread + await_events, and RemoveItem, TrackedDeliveryCount returns to 0.
        Assert.True(await coordinator.CancelTaskAsync(task1, "cancel now", ct));
        Assert.Equal(0, coordinator.TrackedDeliveryCount);

        var d2 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Job 2", ["goal"] = "Job 2" },
            ct);
        var thread2 = Body(d2)["thread_id"]!.GetValue<string>();
        await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = thread2, ["message"] = "Done 2", ["status"] = "agreed" },
            ct);
        await coordinator.CallToolAsync(
            parent.Id,
            "await_events",
            new JsonObject { ["timeout_seconds"] = 1 },
            ct);
        Assert.Equal(0, coordinator.TrackedDeliveryCount);

        AppHost.Get<IProjectService>().RemoveItem(worker.Id);
        Assert.Equal(0, coordinator.TrackedDeliveryCount);
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_session_reattach_after_cancelled_non_fresh_start_does_not_replay_historical_answer()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, remoteWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-reattach-");
        coordinator.UnregisterGuiSession(remoteWorker.Id);

        var attachAttempts = 0;
        var firstAttachEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reattached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var host = new FakeRemoteHost
        {
            AttachHandler = async (_, token) =>
            {
                if (Interlocked.Increment(ref attachAttempts) == 1)
                {
                    firstAttachEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }
                reattached.TrySetResult();
                return new AcpSnapshotMessage
                {
                    ItemId = remoteWorker.Id,
                    Sequence = 5,
                    State = AcpStates.Ready,
                    Entries =
                    [
                        new AcpEntryMessage { Id = "old-u", Kind = AcpEntryKinds.User, Text = "Historical prompt" },
                        new AcpEntryMessage { Id = "old-a", Kind = AcpEntryKinds.Assistant, Text = "Historical answer", IsStreaming = false },
                    ],
                };
            },
        };

        using var remote = new RemoteCollabSession(
            host,
            "RemoteBox",
            remoteWorker.Id,
            "codex",
            remoteWorker.Title,
            "RemoteBox:/repo",
            parent.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);

        using var startCts = new CancellationTokenSource();
        var startTask = remote.StartAsync(startCts.Token);
        await firstAttachEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Deliver a task while initial non-fresh attach is still in flight, then cancel initial attach so ScheduleReattach runs.
        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = remoteWorker.Id, ["title"] = "Fresh job", ["goal"] = "Fresh job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        startCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask);
        await reattached.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await Task.Delay(120, ct);

        // Historical answer from the reattach snapshot must NOT have been replayed as the answer to Fresh job.
        Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGui_ConnectAsync_ordinary_exception_disposes_failed_session_and_atomically_aborts_queued_collab()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-fail-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        FakeAcpSession? failedSession = null;
        factory.ConfigureNext = session =>
        {
            failedSession = session;
            session.StartAsyncHandler = (_, _, _) => throw new InvalidOperationException("simulated connect boom");
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Connect fail job", ["goal"] = "Connect fail job" },
            ct);
        var taskId = Body(delegated)["task_id"]!.GetValue<string>();

        await WaitUntilAsync(() => vm.State == AgentGuiState.Error, ct);
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Failed, ct);

        Assert.NotNull(failedSession);
        Assert.Equal(1, failedSession!.DisposeCount);
        Assert.Empty(vm.QueuedPrompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task AgentGui_double_SendNow_preserves_user_prompts_and_clearing_draft_resets_collab_ownership()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-ux-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var firstTurnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTurnGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        factory.ConfigureNext = session =>
        {
            acp = session;
            session.PromptHandler = async (_, text, _, token) =>
            {
                if (text.Contains("Collab primary", StringComparison.Ordinal))
                {
                    firstTurnStarted.TrySetResult();
                    using var reg = token.Register(() => firstTurnGate.TrySetCanceled(token));
                    return await firstTurnGate.Task;
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);
        await vm.ConnectAsync();
        Frames.Pump();
        Assert.NotNull(acp);

        // 1. Start an active collab turn, then queue a second collab prompt.
        var d1 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Collab primary", ["goal"] = "Collab primary" },
            ct);
        var task1 = Body(d1)["task_id"]!.GetValue<string>();
        await firstTurnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var d2 = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Queued editable", ["goal"] = "Queued editable" },
            ct);
        var task2 = Body(d2)["task_id"]!.GetValue<string>();
        await WaitUntilAsync(() => vm.QueuedPrompts.Count == 1, ct);

        // 2. Edit queued collab prompt, then clear composer text -> _draftCollabTurn must reset & abort task2,
        //    so a subsequent manual message is NOT mis-attributed to task2.
        vm.EditQueuedPrompt(vm.QueuedPrompts[0]);
        vm.InputText = "";
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task2).Status == CollabTaskStatus.Cancelled, ct);

        // 3. Rapid double Send Now while collab primary is active: neither manual steering prompt may be dropped.
        vm.InputText = "steer one";
        var send1 = vm.SendPromptNowAsync();
        vm.InputText = "steer two";
        var send2 = vm.SendPromptNowAsync();
        await Task.WhenAll(send1, send2);
        await WaitUntilAsync(() => !vm.IsTurnActive && vm.QueuedPrompts.Count == 0, ct);

        Assert.Contains(acp!.SentPrompts, p => p.Text == "steer one");
        Assert.Contains(acp.SentPrompts, p => p.Text == "steer two");
        // Turn pumping observes the UI before the coordinator's asynchronous report write publishes the task status.
        await WaitUntilAsync(() => coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task1).Status == CollabTaskStatus.Completed, ct);
        Assert.Equal(CollabTaskStatus.Completed, coordinator.GetTasksForItem(parent.Id).Single(t => t.TaskId == task1).Status);
    }

    [AvaloniaFact, FreshApp]
    public async Task HostConversations_CancelAsync_removes_queued_collab_prompt_without_interrupting_manual_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, _, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-host-cancel-");
        coordinator.UnregisterGuiSession(worker.Id);

        var factory = AppHost.Get<FakeAcpSessionFactory>();
        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        factory.ConfigureNext = session =>
        {
            acp = session;
            session.PromptHandler = async (_, _, _, token) =>
            {
                manualStarted.TrySetResult();
                using var reg = token.Register(() => manualGate.TrySetCanceled(token));
                return await manualGate.Task;
            };
        };

        var tabRegistry = AppHost.Get<ITabContentRegistry>();
        var control = tabRegistry.GetOrCreate(project, worker);
        var vm = Assert.IsType<AgentGuiTabViewModel>(control.DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        vm.InputText = "Human active turn";
        _ = vm.SendPromptAsync();
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var envelope = CollabEnvelope.Delegation("task_remote_1", "t_remote_1", "RemoteLead", "Remote queued work", []);
        Assert.True(await vm.SendExternalPromptAsync(envelope, [], immediate: false, collabDeliveryId: "dlv-remote-q1"));
        Assert.Single(vm.QueuedPrompts);

        var conversations = new HostConversations(tabRegistry);
        await conversations.CancelAsync(
            project,
            worker,
            collabThreadId: "t_remote_1",
            collabTaskId: "task_remote_1",
            collabDeliveryId: "dlv-remote-q1");
        Frames.Pump();

        Assert.Empty(vm.QueuedPrompts);
        Assert.Equal(0, acp!.CancelCount);

        manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
        await WaitUntilAsync(() => !vm.IsTurnActive, ct);
    }

    [AvaloniaFact, FreshApp]
    public async Task Targeted_item_change_subscription_only_notifies_related_observers()
    {
        var (project, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-perf01-");
        var projects = AppHost.Get<IProjectService>();
        var unrelated = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Unrelated", Surface = AgentSurface.Gui };
        projects.AddItem(project, unrelated, activate: false);

        var parentEvents = new List<(string? ItemId, CollabChangeKind Kind)>();
        var unrelatedEvents = new List<(string? ItemId, CollabChangeKind Kind)>();
        using var subParent = coordinator.SubscribeItemChanges(parent.Id, (id, kind) => parentEvents.Add((id, kind)));
        using var subUnrelated = coordinator.SubscribeItemChanges(unrelated.Id, (id, kind) => unrelatedEvents.Add((id, kind)));

        var activity = AppHost.Get<IItemActivityService>();
        activity.ReportStatus(parent.Id, ItemActivity.Working);
        projects.SetItemTitle(parent.Id, "Renamed Parent");

        Assert.Contains(parentEvents, e => e.ItemId == parent.Id && e.Kind == CollabChangeKind.Activity);
        Assert.Contains(parentEvents, e => e.ItemId == parent.Id && e.Kind == CollabChangeKind.Title);
        Assert.Empty(unrelatedEvents);
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancel_task_during_in_flight_terminal_paste_cancels_delivery_without_submit_or_affecting_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-pty-cancel-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI Worker", Surface = AgentSurface.Terminal };
        projects.AddItem(project, caller);
        projects.AddItem(project, cli, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var registry = AppHost.Get<TerminalSessionRegistry>();
        var pasteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstConn = new ControlledTerminalConnection
        {
            WriteHandler = async (data, _) =>
            {
                var text = Encoding.UTF8.GetString(data.Span);
                if (text.Contains("retired-pty-goal", StringComparison.Ordinal))
                {
                    pasteObserved.TrySetResult();
                    await cancelReturned.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                }
            },
        };
        var freshConn = new ControlledTerminalConnection();
        var connectionFactory = new RecordingConnectionFactory(firstConn, freshConn);
        var session = registry.GetOrStart(
            cli.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            connectionFactory,
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            firstConn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            // Start delegation whose bracketed paste is held at the PTY while cancel_task executes.
            var delegation = coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "retired-pty-goal" },
                ct);
            await pasteObserved.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            var taskId = Assert.Single(coordinator.GetTasksForItem(caller.Id)).TaskId;
            var cancelRes = await coordinator.CallToolAsync(caller.Id, "cancel_task", new JsonObject { ["task_id"] = taskId }, ct);
            Assert.Null(cancelRes["isError"]);
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);

            cancelReturned.TrySetResult();
            var delegationRes = await delegation.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Assert.True(delegationRes["isError"]?.GetValue<bool>());
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);
            Assert.Equal(0, coordinator.TrackedDeliveryCount);

            // PTY must have seen only the bracketed paste for the retired prompt: NO Enter (\r) and NO Esc (\x1b).
            Assert.Contains(firstConn.Written, w => w.Contains("retired-pty-goal", StringComparison.Ordinal));
            Assert.DoesNotContain("\r", firstConn.Written);
            Assert.DoesNotContain("\x1b", firstConn.Written);

            // Restart the same logical terminal onto a clean fresh connection before submitting a successor delegation.
            await session.RestartAsync();
            Assert.Equal(2, connectionFactory.Created.Count);
            Assert.Same(freshConn, connectionFactory.Created[1]);
            freshConn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            // A successor delegation to the same logical terminal ID must deliver cleanly (paste + Enter) on the fresh connection.
            var successorRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "successor-pty-goal" },
                ct);
            Assert.Null(successorRes["isError"]);
            var successorTaskId = Body(successorRes)["task_id"]!.GetValue<string>();
            Assert.Contains(freshConn.Written, w => w.Contains("successor-pty-goal", StringComparison.Ordinal));
            Assert.Contains("\r", freshConn.Written);
            Assert.DoesNotContain("\r", firstConn.Written);
            Assert.DoesNotContain("\x1b", firstConn.Written);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == successorTaskId).Status);
        }
        finally
        {
            cancelReturned.TrySetResult();
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Gui_turn_abort_during_in_flight_terminal_paste_cancels_child_delivery_without_submit_or_affecting_older_task()
    {
        var ct = TestContext.Current.CancellationToken;
        var (project, caller, _, olderWorker, _, coordinator) = await SetUpPairAsync("octopus-slice5-gui-abort-pty-");
        var projects = AppHost.Get<IProjectService>();
        var cli = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "CLI Target", Surface = AgentSurface.Terminal };
        projects.AddItem(project, cli, activate: false);

        var olderRes = await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject { ["target"] = olderWorker.Id, ["goal"] = "older-untouched-goal" },
            ct);
        var olderTaskId = Body(olderRes)["task_id"]!.GetValue<string>();

        var turnStartedAt = DateTimeOffset.UtcNow;
        await Task.Delay(5, ct);

        var registry = AppHost.Get<TerminalSessionRegistry>();
        var pasteObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortCascaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var conn = new ControlledTerminalConnection
        {
            WriteHandler = async (data, _) =>
            {
                var text = Encoding.UTF8.GetString(data.Span);
                if (text.Contains("aborted-turn-pty-goal", StringComparison.Ordinal))
                {
                    pasteObserved.TrySetResult();
                    await abortCascaded.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);
                }
            },
        };
        var session = registry.GetOrStart(
            cli.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            conn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            var delegation = coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = cli.Id, ["goal"] = "aborted-turn-pty-goal" },
                ct);
            await pasteObserved.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            var newerTaskId = coordinator.GetTasksForItem(caller.Id).Single(t => t.TargetItemId == cli.Id).TaskId;
            coordinator.NotifyTurnAborted(caller.Id, "The user stopped this session before it finished.", failed: false, cancelDelegationsSince: turnStartedAt);
            await WaitUntilAsync(() => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == newerTaskId).Status == CollabTaskStatus.Cancelled, ct);

            abortCascaded.TrySetResult();
            var delegationRes = await delegation.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Assert.True(delegationRes["isError"]?.GetValue<bool>());

            // Retired PTY delivery must NOT receive Enter (\r) or Esc (\x1b), and the older task stays Running.
            Assert.DoesNotContain("\r", conn.Written);
            Assert.DoesNotContain("\x1b", conn.Written);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == olderTaskId).Status);
        }
        finally
        {
            abortCascaded.TrySetResult();
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    private sealed class InProcessHostConversationsWire(Project project, ProjectItem hostGui, HostConversations conversations) : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _sequence;

        public bool SupportsAcpGui => true;
        public bool SupportsScopedCancel => true;
        public Task Completion => _closed.Task;
        public event Action<AcpUpdateMessage>? AcpUpdated;
        public IAcpAttachment? Attachment { get; private set; }
        public List<AcpEntryMessage> ObservedUpserts { get; } = [];

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            Attachment = conversations.Attach(project, hostGui, update =>
            {
                update.ItemId = itemId;
                update.Sequence = Interlocked.Increment(ref _sequence);
                lock (ObservedUpserts)
                {
                    ObservedUpserts.AddRange(update.Upserts);
                }
                AcpUpdated?.Invoke(update);
            });
            var snapshot = Attachment.Snapshot;
            snapshot.ItemId = itemId;
            snapshot.Sequence = Volatile.Read(ref _sequence);
            return Task.FromResult(snapshot);
        }

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;

        public Task SendPromptAsync(string itemId, string text, CancellationToken ct) =>
            conversations.PromptAsync(project, hostGui, text, []);

        public Task SendPromptAsync(string itemId, string text, string? collabDeliveryId, CancellationToken ct) =>
            conversations.PromptAsync(project, hostGui, text, [], collabDeliveryId: collabDeliveryId);

        public Task CancelTurnAsync(string itemId, CancellationToken ct) =>
            Dispatcher.UIThread.InvokeAsync(() => conversations.CancelAsync(project, hostGui));

        public Task CancelTurnAsync(
            string itemId,
            string? collabThreadId,
            string? collabTaskId,
            string? collabDeliveryId,
            CancellationToken ct) =>
            Dispatcher.UIThread.InvokeAsync(() =>
                conversations.CancelAsync(project, hostGui, collabThreadId, collabTaskId, collabDeliveryId));

        public Task RespondAsync(AcpRespondMessage answer, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [AvaloniaFact, FreshApp]
    public async Task Reused_remote_gui_preserves_expects_reply_through_queue_turn_and_receipt_for_reply_and_one_way()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-remote-expects-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var mirror = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Remote Mirror", Surface = AgentSurface.Gui };
        var hostGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Host GUI", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, mirror, activate: false);
        projects.AddItem(project, hostGui, activate: false);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = fake =>
        {
            factory.ConfigureNext = null;
            fake.PromptHandler = async (session, text, _, _) =>
            {
                if (text == "manual-blocker")
                {
                    manualStarted.TrySetResult();
                    return await manualGate.Task;
                }
                if (text.Contains("one-way note", StringComparison.Ordinal))
                {
                    session.Emit(new AcpTextDeltaEvent("assistant", "one-way-ack", null));
                    return new AcpPromptResult { StopReason = "end_turn" };
                }
                session.Emit(new AcpTextDeltaEvent("assistant", "review-answer", null));
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var vm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, hostGui).DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        var conversations = new HostConversations(tabs);
        var wire = new InProcessHostConversationsWire(project, hostGui, conversations);
        using var remote = new RemoteCollabSession(
            wire,
            "review-host",
            mirror.Id,
            "claude",
            mirror.Title,
            project.Path,
            caller.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        try
        {
            // Hold host GUI busy so both incoming remote envelopes enter the GUI queue first.
            vm.InputText = "manual-blocker";
            var manualTurn = vm.SendPromptAsync();
            await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            // 1. Reply-required delegation to the reused remote GUI.
            var delegationRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = mirror.Id, ["goal"] = "describe a blue pencil" },
                ct);
            Assert.Null(delegationRes["isError"]);
            var delegationBody = Body(delegationRes);
            var taskId = delegationBody["task_id"]!.GetValue<string>();
            var threadId = delegationBody["thread_id"]!.GetValue<string>();

            // 2. One-way follow-up on the same thread (expect_reply = false).
            var oneWayRes = await coordinator.CallToolAsync(
                caller.Id,
                "send_message",
                new JsonObject
                {
                    ["target_session_id"] = mirror.Id,
                    ["thread_id"] = threadId,
                    ["message"] = "one-way note",
                    ["expect_reply"] = false,
                },
                ct);
            Assert.Null(oneWayRes["isError"]);

            await WaitUntilAsync(() => vm.QueuedPrompts.Count == 2, ct);
            var queuedDelegation = Assert.Single(vm.QueuedPrompts, q => q.Text.Contains("describe a blue pencil", StringComparison.Ordinal));
            var queuedOneWay = Assert.Single(vm.QueuedPrompts, q => q.Text.Contains("one-way note", StringComparison.Ordinal));
            Assert.True(queuedDelegation.CollabExpectReply);
            Assert.False(string.IsNullOrWhiteSpace(queuedDelegation.CollabDeliveryId));
            Assert.False(queuedOneWay.CollabExpectReply);

            // Move the one-way prompt ahead of the delegation so it runs while the delegation is still pending.
            vm.MoveQueuedPromptUp(queuedOneWay);
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await manualTurn.WaitAsync(TimeSpan.FromSeconds(4), ct);

            for (var i = 0; i < 60 && coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status != CollabTaskStatus.Completed; i++)
            {
                await Task.Delay(50, ct);
            }

            var task = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
            Assert.True(task.Status == CollabTaskStatus.Completed,
                $"status={task.Status} outcome={task.Outcome} exit={task.ExitReason} activity={task.LatestActivity} result={task.ResultSummary}");
            Assert.Equal("review-answer", task.ResultSummary);

            List<AcpEntryMessage> upserts;
            lock (wire.ObservedUpserts)
            {
                upserts = [.. wire.ObservedUpserts];
            }

            var oneWayAssistant = Assert.Single(
                upserts.Where(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming && e.Text == "one-way-ack")
                    .GroupBy(e => e.Id).Select(g => g.Last()));
            Assert.NotNull(oneWayAssistant.Collab);
            Assert.False(oneWayAssistant.Collab!.ExpectsReply);
            Assert.Equal(threadId, oneWayAssistant.Collab.ThreadId);

            var replyAssistant = Assert.Single(
                upserts.Where(e => e.Kind == AcpEntryKinds.Assistant && !e.IsStreaming && e.Text == "review-answer")
                    .GroupBy(e => e.Id).Select(g => g.Last()));
            Assert.NotNull(replyAssistant.Collab);
            Assert.True(replyAssistant.Collab!.ExpectsReply);
            Assert.Equal(queuedDelegation.CollabDeliveryId, replyAssistant.Collab.DeliveryId);
            Assert.Equal(taskId, replyAssistant.Collab.TaskId);
            Assert.Equal(threadId, replyAssistant.Collab.ThreadId);
        }
        finally
        {
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            wire.Attachment?.Dispose();
            conversations.Dispose();
            await tabs.ReleaseAsync(hostGui.Id);
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Cancel_task_with_multiple_removed_expectations_withdraws_only_removed_deliveries_and_preserves_one_way_sibling_human_and_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-multi-cancel-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var gui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Busy GUI", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, gui, activate: false);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        FakeAcpSession? acp = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = fake =>
        {
            factory.ConfigureNext = null;
            acp = fake;
            fake.PromptHandler = async (session, text, _, _) =>
            {
                if (text == "manual")
                {
                    manualStarted.TrySetResult();
                    return await manualGate.Task;
                }
                if (text.Contains("successor job", StringComparison.Ordinal))
                {
                    session.Emit(new AcpTextDeltaEvent("assistant", "successor-done", null));
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var vm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, gui).DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        vm.InputText = "manual";
        var manualTurn = vm.SendPromptAsync();
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

        try
        {
            var jobRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "initial job" },
                ct);
            Assert.Null(jobRes["isError"]);
            var jobBody = Body(jobRes);
            var taskId = jobBody["task_id"]!.GetValue<string>();
            var threadId = jobBody["thread_id"]!.GetValue<string>();

            var followUpRes = await coordinator.CallToolAsync(
                caller.Id,
                "send_message",
                new JsonObject
                {
                    ["target_session_id"] = gui.Id,
                    ["thread_id"] = threadId,
                    ["message"] = "clarifying question",
                    ["expect_reply"] = true,
                },
                ct);
            Assert.Null(followUpRes["isError"]);

            var oneWayRes = await coordinator.CallToolAsync(
                caller.Id,
                "send_message",
                new JsonObject
                {
                    ["target_session_id"] = gui.Id,
                    ["thread_id"] = threadId,
                    ["message"] = "one-way sibling",
                    ["expect_reply"] = false,
                },
                ct);
            Assert.Null(oneWayRes["isError"]);

            var successorRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "successor job" },
                ct);
            Assert.Null(successorRes["isError"]);
            var successorTaskId = Body(successorRes)["task_id"]!.GetValue<string>();

            Assert.Equal(4, vm.QueuedPrompts.Count);

            var cancelRes = await coordinator.CallToolAsync(
                caller.Id,
                "cancel_task",
                new JsonObject { ["task_id"] = taskId },
                ct);
            Assert.Null(cancelRes["isError"]);

            Assert.Equal(0, acp!.CancelCount);
            Assert.Equal(2, vm.QueuedPrompts.Count);
            Assert.DoesNotContain(vm.QueuedPrompts, q => q.Text.Contains("initial job", StringComparison.Ordinal));
            Assert.DoesNotContain(vm.QueuedPrompts, q => q.Text.Contains("clarifying question", StringComparison.Ordinal));
            Assert.Contains(vm.QueuedPrompts, q => q.Text.Contains("one-way sibling", StringComparison.Ordinal));
            Assert.Contains(vm.QueuedPrompts, q => q.Text.Contains("successor job", StringComparison.Ordinal));
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == successorTaskId).Status);

            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await manualTurn.WaitAsync(TimeSpan.FromSeconds(4), ct);
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == successorTaskId).Status == CollabTaskStatus.Completed,
                ct);

            Assert.Contains(acp.SentPrompts, p => p.Text.Contains("one-way sibling", StringComparison.Ordinal));
            Assert.Equal("successor-done", coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == successorTaskId).ResultSummary);
        }
        finally
        {
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await manualTurn;
            await tabs.ReleaseAsync(gui.Id);
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task TabContentRegistry_ReleaseAsync_drains_all_accepted_gui_deliveries_and_preserves_replacement_ownership()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-release-drain-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var gui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Busy GUI", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, gui, activate: false);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = fake =>
        {
            fake.PromptHandler = async (_, _, _, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return new AcpPromptResult { StopReason = "cancelled" };
            };
        };

        try
        {
            // Part 1: Ordinary ReleaseAsync on a busy GUI with three accepted delegated prompts queued.
            var vm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, gui).DataContext);
            await vm.ConnectAsync();
            Frames.Pump();

            vm.InputText = "manual";
            var manualTurn = vm.SendPromptAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            List<string> taskIds = [];
            List<string> threadIds = [];
            for (var i = 0; i < 3; i++)
            {
                var res = await coordinator.CallToolAsync(
                    caller.Id,
                    "delegate_task",
                    new JsonObject { ["target"] = gui.Id, ["goal"] = "job " + i },
                    ct);
                Assert.Null(res["isError"]);
                var body = Body(res);
                taskIds.Add(body["task_id"]!.GetValue<string>());
                threadIds.Add(body["thread_id"]!.GetValue<string>());
            }
            Assert.Equal(3, vm.QueuedPrompts.Count);

            await tabs.ReleaseAsync(gui.Id);
            await manualTurn.WaitAsync(TimeSpan.FromSeconds(4), ct);

            foreach (var taskId in taskIds)
            {
                var task = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
                Assert.Equal(CollabTaskStatus.Cancelled, task.Status);
            }
            foreach (var threadId in threadIds)
            {
                var thread = coordinator.GetThreadsForItem(caller.Id).Single(th => th.ThreadId == threadId);
                Assert.Equal(CollabThreadStatus.Cancelled, thread.Status);
            }
            Assert.Equal(0, coordinator.TrackedDeliveryCount);

            // Part 2: Retiring GUI drains its own deliveries without cancelling replacement GUI ownership.
            var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            AgentGuiTabViewModel? replacementVm = null;
            AppHost.Get<FakeAcpSessionFactory>().ConfigureNext = fake =>
            {
                fake.PromptHandler = async (_, _, _, token) =>
                {
                    started2.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                    return new AcpPromptResult { StopReason = "cancelled" };
                };
                fake.DisposeHandler = _ =>
                {
                    // Simulate a replacement GUI tab opening for the same item before retiring vm1 finishes Dispose().
                    var nextFactory = AppHost.Get<FakeAcpSessionFactory>();
                    nextFactory.ConfigureNext = nextFake =>
                    {
                        nextFactory.ConfigureNext = null;
                        nextFake.PromptHandler = (session, _, _, _) =>
                        {
                            session.Emit(new AcpTextDeltaEvent("assistant", "replacement-answer", null));
                            return Task.FromResult(new AcpPromptResult { StopReason = "end_turn" });
                        };
                    };
                    replacementVm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, gui).DataContext);
                };
            };

            var retiringVm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, gui).DataContext);
            await retiringVm.ConnectAsync();
            Frames.Pump();

            retiringVm.InputText = "manual-2";
            var manualTurn2 = retiringVm.SendPromptAsync();
            await started2.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            var retiringTask1 = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "retiring job 1" },
                ct))["task_id"]!.GetValue<string>();
            var retiringTask2 = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "retiring job 2" },
                ct))["task_id"]!.GetValue<string>();
            Assert.Equal(2, retiringVm.QueuedPrompts.Count);

            await tabs.ReleaseAsync(gui.Id);
            await manualTurn2.WaitAsync(TimeSpan.FromSeconds(4), ct);

            Assert.NotNull(replacementVm);
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == retiringTask1).Status);
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == retiringTask2).Status);

            await replacementVm!.ConnectAsync();
            Frames.Pump();

            // Also verify a retiring bridge unregistering AFTER the replacement already accepted work
            // drains only the retiring bridge's deliveries without touching the replacement's task or thread.
            var replacementGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replacementSession = AppHost.Get<FakeAcpSessionFactory>().Created.Last();
            replacementSession.PromptHandler = async (session, _, _, _) =>
            {
                replacementStarted.TrySetResult();
                var result = await replacementGate.Task;
                session.Emit(new AcpTextDeltaEvent("assistant", "replacement-answer", null));
                return result;
            };

            var priorBridge = new RecordingBridge(gui.Id, "claude", gui.Title, project.Path);
            coordinator.RegisterGuiSession(priorBridge);
            var priorTask1 = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "prior bridge job 1" },
                ct))["task_id"]!.GetValue<string>();
            var priorTask2 = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "prior bridge job 2" },
                ct))["task_id"]!.GetValue<string>();

            coordinator.RegisterGuiSession(replacementVm);
            var replacementRes = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = gui.Id, ["goal"] = "replacement job" },
                ct);
            Assert.Null(replacementRes["isError"]);
            var replacementBody = Body(replacementRes);
            var replacementTaskId = replacementBody["task_id"]!.GetValue<string>();
            var replacementThreadId = replacementBody["thread_id"]!.GetValue<string>();
            await replacementStarted.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

            coordinator.UnregisterGuiSession(priorBridge);

            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == priorTask1).Status);
            Assert.Equal(CollabTaskStatus.Cancelled, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == priorTask2).Status);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == replacementTaskId).Status);
            Assert.Equal(CollabThreadStatus.Active, coordinator.GetThreadsForItem(caller.Id).Single(th => th.ThreadId == replacementThreadId).Status);

            replacementGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == replacementTaskId).Status == CollabTaskStatus.Completed,
                ct);
            Assert.Equal("replacement-answer", coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == replacementTaskId).ResultSummary);
            Assert.Equal(CollabThreadStatus.Agreed, coordinator.GetThreadsForItem(caller.Id).Single(th => th.ThreadId == replacementThreadId).Status);
        }
        finally
        {
            await tabs.ReleaseAsync(gui.Id);
            projects.RemoveProject(project.Id);
        }
    }

    [Fact]
    public void Retirement_handoff_token_outlives_the_cancellation_status_and_ends_when_the_task_reopens()
    {
        using var ledger = new CollabLedger(store: null);
        var task = new CollabTaskRecord
        {
            TaskId = "task-retired",
            CallerItemId = "caller",
            TargetItemId = "worker",
            TargetAgentId = "codex",
            Title = "Retired work",
            Goal = "Retired work",
            Isolation = CollabIsolationMode.Shared,
        };
        ledger.Add(task);

        ledger.MarkCancelledByCallerTerminalRetirement(task.TaskId, "link-old");
        ledger.SetTaskStatus(task, CollabTaskStatus.Cancelled, "Cancelled", "The delegating terminal session restarted.");

        Assert.True(ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, "link-new"));
        Assert.False(ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, "link-old"));

        ledger.SetTaskStatus(task, CollabTaskStatus.Running, "Follow-up accepted");

        Assert.False(ledger.CanReopenFromCallerTerminalRetirement(task.TaskId, "link-new"));
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_one_way_wakeup_is_released_after_the_mirror_finishes_the_wake_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, caller, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-remote-wake-");
        coordinator.UnregisterGuiSession(caller.Id);

        var host = new FakeRemoteHost
        {
            InitialSnapshot = new AcpSnapshotMessage
            {
                ItemId = caller.Id,
                Sequence = 1,
                State = AcpStates.Ready,
                Entries = [],
            },
        };
        using var remote = new RemoteCollabSession(
            host,
            "RemoteBox",
            caller.Id,
            "claude",
            caller.Title,
            "RemoteBox:/repo",
            parentItemId: null,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        var delegated = await coordinator.CallToolAsync(
            caller.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Remote wake", ["goal"] = "Remote wake" },
            ct);
        var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

        var reply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed" },
            ct);
        Assert.Null(reply["isError"]);

        var wakePrompt = Assert.Single(host.Prompts);
        host.PushUpdate(
            caller.Id,
            AcpStates.Ready,
            new AcpEntryMessage
            {
                Id = "a-wake",
                Kind = AcpEntryKinds.Assistant,
                Text = "Acknowledged",
                IsStreaming = false,
                Collab = new AcpCollabCorrelationMessage
                {
                    ThreadId = threadId,
                    DeliveryId = wakePrompt.DeliveryId,
                    ExpectsReply = false,
                },
            });

        await WaitUntilAsync(() => coordinator.TrackedDeliveryCount == 0 && coordinator.ActiveWakeupCount == 0, ct);

        Assert.Equal(0, coordinator.TrackedDeliveryCount);
        Assert.Equal(0, coordinator.ActiveWakeupCount);
        Assert.False(string.IsNullOrWhiteSpace(wakePrompt.DeliveryId));
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_one_way_wakeup_is_released_after_the_cli_finishes_the_wake_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-terminal-wake-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "CLI Caller", Surface = AgentSurface.Terminal };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, worker, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, project.Path));

        var conn = new ControlledTerminalConnection();
        var registry = AppHost.Get<TerminalSessionRegistry>();
        registry.GetOrStart(
            caller.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            var delegated = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["title"] = "CLI wake", ["goal"] = "CLI wake" },
                ct);
            var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

            var reply = await coordinator.CallToolAsync(
                worker.Id,
                "reply_thread",
                new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed" },
                ct);
            Assert.Null(reply["isError"]);

            await WaitUntilAsync(
                () => conn.Written.Any(w => w.Contains("Collab Reply", StringComparison.Ordinal)),
                ct);
            await Task.Delay(60, ct);
            Assert.Equal(1, coordinator.TrackedDeliveryCount);
            Assert.Equal(1, coordinator.ActiveWakeupCount);

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            AppHost.Get<ISignalHub>().Publish(new AgentSignal("codex", "turn-complete", caller.Id, "", now, now, "{}"));

            await WaitUntilAsync(() => coordinator.TrackedDeliveryCount == 0 && coordinator.ActiveWakeupCount == 0, ct);

            Assert.Equal(0, coordinator.TrackedDeliveryCount);
            Assert.Equal(0, coordinator.ActiveWakeupCount);
        }
        finally
        {
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_answer_carries_the_exact_delivery_id_of_its_reserved_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var conn = new ControlledTerminalConnection();
        var registry = new TerminalSessionRegistry();
        registry.GetOrStart(
            "term-exact",
            new LaunchSpec("sh", [], Path.GetTempPath(), new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            100,
            out _);

        try
        {
            var bridge = new TerminalCollabSession("term-exact", "codex", "CLI", Path.GetTempPath(), registry, activity: null);
            var delivered = await bridge.DeliverCollabPromptAsync(
                new CollabDeliveryRequest("exact delivery goal", "t-exact", "task-exact", "dlv-exact", ExpectReply: true),
                ct);
            Assert.True(delivered);

            conn.Emit("the exact answer\r\n");
            await Task.Delay(60, ct);

            var answer = bridge.TakeAnswer(4000);
            Assert.NotNull(answer);
            Assert.Equal("dlv-exact", answer!.Value.DeliveryId);
            Assert.Equal("t-exact", answer.Value.ThreadId);
            Assert.Equal("task-exact", answer.Value.TaskId);
        }
        finally
        {
            await registry.CloseAllAsync();
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Remote_host_publishes_deferred_correlation_when_a_child_delegation_outlives_the_turn()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-deferred-push-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Caller", Surface = AgentSurface.Gui };
        var mirror = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Remote Mirror", Surface = AgentSurface.Gui };
        var hostGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Host GUI", Surface = AgentSurface.Gui };
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Child", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, mirror, activate: false);
        projects.AddItem(project, hostGui, activate: false);
        projects.AddItem(project, child, activate: false);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.RegisterGuiSession(new RecordingBridge(caller.Id, "claude", caller.Title, project.Path));
        coordinator.RegisterGuiSession(new RecordingBridge(child.Id, "codex", child.Title, project.Path));

        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? childThreadId = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = fake =>
        {
            factory.ConfigureNext = null;
            fake.PromptHandler = async (session, text, _, _) =>
            {
                if (text == "hold")
                {
                    manualStarted.TrySetResult();
                    return await manualGate.Task;
                }
                if (text.Contains("coordinate child", StringComparison.Ordinal))
                {
                    var childRes = await coordinator.CallToolAsync(
                        hostGui.Id,
                        "delegate_task",
                        new JsonObject { ["target"] = child.Id, ["goal"] = "child work" },
                        CancellationToken.None);
                    Assert.Null(childRes["isError"]);
                    childThreadId = Body(childRes)["thread_id"]!.GetValue<string>();
                    session.Emit(new AcpTextDeltaEvent("assistant", "coordination underway", null));
                }
                else
                {
                    session.Emit(new AcpTextDeltaEvent("assistant", "child result acknowledged", null));
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var vm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, hostGui).DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        vm.InputText = "hold";
        var manualTurn = vm.SendPromptAsync();
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

        var conversations = new HostConversations(tabs);
        var wire = new InProcessHostConversationsWire(project, hostGui, conversations);
        using var remote = new RemoteCollabSession(
            wire,
            "deferred-host",
            mirror.Id,
            "claude",
            mirror.Title,
            project.Path,
            caller.Id,
            fresh: false,
            coordinator,
            _ => { });
        coordinator.RegisterGuiSession(remote);
        await remote.StartAsync(ct);

        try
        {
            var delegated = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = mirror.Id, ["goal"] = "coordinate child" },
                ct);
            Assert.True(delegated["isError"] is null, delegated["content"]?[0]?["text"]?.GetValue<string>());
            var taskId = Body(delegated)["task_id"]!.GetValue<string>();

            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await manualTurn.WaitAsync(TimeSpan.FromSeconds(4), ct);

            await WaitUntilAsync(
                () =>
                {
                    lock (wire.ObservedUpserts)
                    {
                        return wire.ObservedUpserts.Any(e =>
                            e.Kind == AcpEntryKinds.Assistant
                            && !e.IsStreaming
                            && e.Text == "coordination underway"
                            && e.Collab?.Deferred == true);
                    }
                },
                ct);

            List<AcpEntryMessage> upserts;
            lock (wire.ObservedUpserts)
            {
                upserts = [.. wire.ObservedUpserts];
            }
            var final = Assert.Single(
                upserts.Where(e => e.Kind == AcpEntryKinds.Assistant && e.Text == "coordination underway")
                    .GroupBy(e => e.Id).Select(g => g.Last()));
            Assert.NotNull(final.Collab);
            Assert.True(final.Collab!.Deferred);
            Assert.Equal(CollabTaskStatus.Running, coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status);

            Assert.NotNull(childThreadId);
            var childReply = await coordinator.CallToolAsync(
                child.Id,
                "reply_thread",
                new JsonObject { ["thread_id"] = childThreadId, ["message"] = "child done", ["status"] = "agreed" },
                ct);
            Assert.Null(childReply["isError"]);

            await WaitUntilAsync(
                () => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId).Status == CollabTaskStatus.Completed,
                ct);

            var settled = coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == taskId);
            Assert.Equal(CollabTaskStatus.Completed, settled.Status);
            Assert.Equal("coordination underway", settled.ResultSummary);
        }
        finally
        {
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            wire.Attachment?.Dispose();
            conversations.Dispose();
            await tabs.ReleaseAsync(hostGui.Id);
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Reply_thread_documents_every_delivery_variant_it_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        var (_, parent, _, worker, _, coordinator) = await SetUpPairAsync("octopus-slice5-reply-variants-");
        var settings = AppHost.Get<Octopus.Storage.ISettingsStore>();
        settings.Update(s => s.Agents.Collab.AutoWakeupCaller = false);

        var delegated = await coordinator.CallToolAsync(
            parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["title"] = "Skipped wake", ["goal"] = "Skipped wake" },
            ct);
        var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

        var reply = await coordinator.CallToolAsync(
            worker.Id,
            "reply_thread",
            new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed" },
            ct);
        var body = Body(reply);
        Assert.Equal("skipped", body["delivery"]?.GetValue<string>());

        var description = new Octopus.App.Collab.Tools.ReplyThreadTool().Description;
        foreach (var variant in new[] { "delivered", "delivered_via_await", "failed", "skipped" })
        {
            Assert.Contains($"'{variant}'", description, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("await_events_signaled", description, StringComparison.Ordinal);
        Assert.Contains("await_events waiter", description, StringComparison.Ordinal);
    }

    [AvaloniaFact, FreshApp]
    public async Task Retired_terminal_caller_successor_restores_its_task_and_explicit_cancellation_stays_final()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-terminal-handoff-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "CLI Caller", Surface = AgentSurface.Terminal };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, worker, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, project.Path));

        var registry = AppHost.Get<TerminalSessionRegistry>();
        var terminal = registry.GetOrStart(
            caller.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new RecordingConnectionFactory(new ControlledTerminalConnection(), new ControlledTerminalConnection()),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            var retired = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["title"] = "Retired work", ["goal"] = "Retired work" },
                ct));
            var retiredTaskId = retired["task_id"]!.GetValue<string>();
            var retiredThreadId = retired["thread_id"]!.GetValue<string>();

            var explicitTask = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["title"] = "Explicit", ["goal"] = "Explicit" },
                ct));
            var explicitTaskId = explicitTask["task_id"]!.GetValue<string>();
            var explicitThreadId = explicitTask["thread_id"]!.GetValue<string>();
            Assert.Null((await coordinator.CallToolAsync(
                caller.Id, "cancel_task", new JsonObject { ["task_id"] = explicitTaskId }, ct))["isError"]);

            var previousLink = terminal.CurrentLinkId;
            await terminal.RestartAsync();
            Assert.NotEqual(previousLink, terminal.CurrentLinkId);

            CollabTaskStatus Status(string id) => coordinator.GetTasksForItem(caller.Id).Single(t => t.TaskId == id).Status;
            await WaitUntilAsync(() => Status(retiredTaskId) == CollabTaskStatus.Cancelled, ct);
            Assert.Equal(CollabTaskStatus.Cancelled, Status(retiredTaskId));

            var explicitSend = await coordinator.CallToolAsync(
                caller.Id,
                "send_message",
                new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "resume explicit", ["thread_id"] = explicitThreadId },
                ct);
            Assert.Equal("delivered", Body(explicitSend)["status"]!.GetValue<string>());
            Assert.Equal(CollabTaskStatus.Cancelled, Status(explicitTaskId));

            var retiredSend = await coordinator.CallToolAsync(
                caller.Id,
                "send_message",
                new JsonObject { ["target_session_id"] = worker.Id, ["message"] = "resume retired", ["thread_id"] = retiredThreadId },
                ct);
            Assert.Equal("delivered", Body(retiredSend)["status"]!.GetValue<string>());
            await WaitUntilAsync(() => Status(retiredTaskId) == CollabTaskStatus.Running, ct);

            Assert.Equal(CollabTaskStatus.Running, Status(retiredTaskId));
            Assert.Equal(CollabTaskStatus.Cancelled, Status(explicitTaskId));

            var fresh = Body(await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["goal"] = "fresh successor task" },
                ct));
            var freshTaskId = fresh["task_id"]!.GetValue<string>();
            Assert.Equal(CollabTaskStatus.Running, Status(freshTaskId));

            await registry.CloseAsync(caller.Id);
            await WaitUntilAsync(
                () => Status(retiredTaskId) == CollabTaskStatus.Cancelled
                    && Status(freshTaskId) == CollabTaskStatus.Cancelled
                    && Status(explicitTaskId) == CollabTaskStatus.Cancelled,
                ct);

            Assert.Equal(CollabTaskStatus.Cancelled, Status(retiredTaskId));
            Assert.Equal(CollabTaskStatus.Cancelled, Status(freshTaskId));
            Assert.Equal(CollabTaskStatus.Cancelled, Status(explicitTaskId));
        }
        finally
        {
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Terminal_wakeup_consumed_while_paste_lands_still_commits_once_and_later_report_wake_is_accepted()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-wake-after-paste-").FullName);
        var caller = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "CLI Caller", Surface = AgentSurface.Terminal };
        var worker = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Worker", Surface = AgentSurface.Gui };
        projects.AddItem(project, caller);
        projects.AddItem(project, worker, activate: false);

        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, project.Path));

        var conn = new ControlledTerminalConnection();
        var pasteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstPaste = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pasteWrites = 0;
        conn.WriteHandler = (data, _) =>
        {
            var text = Encoding.UTF8.GetString(data.Span);
            if (text.StartsWith("\x1b[200~", StringComparison.Ordinal) && Interlocked.Increment(ref pasteWrites) == 1)
            {
                pasteStarted.TrySetResult();
                return new ValueTask(releaseFirstPaste.Task);
            }
            return ValueTask.CompletedTask;
        };

        var registry = AppHost.Get<TerminalSessionRegistry>();
        var session = registry.GetOrStart(
            caller.Id,
            new LaunchSpec("sh", [], project.Path, new Dictionary<string, string>()),
            new SingleConnectionFactory(conn),
            new TerminalSize(80, 24, 0, 0),
            TerminalPalettes.Dark,
            ColorScheme.Dark,
            1000,
            out _);

        try
        {
            conn.Emit("\x1b[?2004h");
            await WaitUntilAsync(() => session.CachedInputModes.BracketedPaste, ct);

            var delegated = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["title"] = "Consumed wake", ["goal"] = "Consumed wake" },
                ct);
            var threadId = Body(delegated)["thread_id"]!.GetValue<string>();

            var replyTask = coordinator.CallToolAsync(
                worker.Id,
                "reply_thread",
                new JsonObject { ["thread_id"] = threadId, ["message"] = "Done", ["status"] = "agreed" },
                ct);
            await pasteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

            var read = await coordinator.CallToolAsync(
                caller.Id,
                "read_session",
                new JsonObject { ["target_session_id"] = worker.Id },
                ct);
            Assert.Null(read["isError"]);
            releaseFirstPaste.SetResult();

            var reply = Body(await replyTask.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal("delivered", reply["delivery"]!.GetValue<string>());
            Assert.Contains(conn.Written, w => w == "\r");
            Assert.Null(session.GetPendingInputRecovery());

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            AppHost.Get<ISignalHub>().Publish(new AgentSignal("codex", "turn-complete", caller.Id, "", now, now, "{}"));
            await WaitUntilAsync(() => coordinator.ActiveWakeupCount == 0, ct);

            var second = await coordinator.CallToolAsync(
                caller.Id,
                "delegate_task",
                new JsonObject { ["target"] = worker.Id, ["title"] = "Successor wake", ["goal"] = "Successor wake" },
                ct);
            var secondThreadId = Body(second)["thread_id"]!.GetValue<string>();
            var secondReply = Body(await coordinator.CallToolAsync(
                worker.Id,
                "reply_thread",
                new JsonObject { ["thread_id"] = secondThreadId, ["message"] = "Done again", ["status"] = "agreed" },
                ct));

            Assert.Equal("delivered", secondReply["delivery"]!.GetValue<string>());
            Assert.True(conn.Written.Count(w => w.Contains("Collab Reply", StringComparison.Ordinal)) >= 2);
            Assert.Null(session.GetPendingInputRecovery());
        }
        finally
        {
            await registry.CloseAllAsync();
            projects.RemoveProject(project.Id);
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Foreign_parent_host_turn_stays_deferred_until_its_local_child_finishes()
    {
        var ct = TestContext.Current.CancellationToken;
        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(Directory.CreateTempSubdirectory("octopus-slice5-foreign-deferred-").FullName);
        var hostGui = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Host GUI", Surface = AgentSurface.Gui };
        var child = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "codex", Title = "Child", Surface = AgentSurface.Gui };
        projects.AddItem(project, hostGui);
        projects.AddItem(project, child, activate: false);

        var tabs = AppHost.Get<ITabContentRegistry>();
        var coordinator = (CollabCoordinator)AppHost.Get<ICollabCoordinator>();
        coordinator.RegisterGuiSession(new RecordingBridge(child.Id, "codex", child.Title, project.Path));

        var manualStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var manualGate = new TaskCompletionSource<AcpPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? childThreadId = null;
        var factory = AppHost.Get<FakeAcpSessionFactory>();
        factory.ConfigureNext = fake =>
        {
            factory.ConfigureNext = null;
            fake.PromptHandler = async (session, text, _, _) =>
            {
                if (text == "hold")
                {
                    manualStarted.TrySetResult();
                    return await manualGate.Task;
                }
                if (text.Contains("coordinate child", StringComparison.Ordinal))
                {
                    var childRes = await coordinator.CallToolAsync(
                        hostGui.Id,
                        "delegate_task",
                        new JsonObject { ["target"] = child.Id, ["goal"] = "child work" },
                        CancellationToken.None);
                    Assert.Null(childRes["isError"]);
                    childThreadId = Body(childRes)["thread_id"]!.GetValue<string>();
                    session.Emit(new AcpTextDeltaEvent("assistant", "coordination underway", null));
                }
                else
                {
                    session.Emit(new AcpTextDeltaEvent("assistant", "child result acknowledged", null));
                }
                return new AcpPromptResult { StopReason = "end_turn" };
            };
        };

        var vm = Assert.IsType<AgentGuiTabViewModel>(tabs.GetOrCreate(project, hostGui).DataContext);
        await vm.ConnectAsync();
        Frames.Pump();

        vm.InputText = "hold";
        var manualTurn = vm.SendPromptAsync();
        await manualStarted.Task.WaitAsync(TimeSpan.FromSeconds(4), ct);

        var observed = new List<AcpEntryMessage>();
        var conversations = new HostConversations(tabs);
        using var attachment = conversations.Attach(project, hostGui, update =>
        {
            lock (observed) observed.AddRange(update.Upserts);
        });
        try
        {
            var envelope = CollabEnvelope.Message("foreign-thread", "other computer", 1, 6,
                CollabEnvelope.TaskBody("foreign-parent", "coordinate child", []), true, toRemote: true);
            await conversations.PromptAsync(project, hostGui, envelope, [], collabDeliveryId: "foreign-delivery");
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            await manualTurn.WaitAsync(TimeSpan.FromSeconds(4), ct);
            Assert.Contains(coordinator.GetTasksForItem(hostGui.Id), t => t.Goal == "child work" && t.Status == CollabTaskStatus.Running);

            using var during = conversations.Attach(project, hostGui, _ => { });
            var deferred = Assert.Single(
                during.Snapshot.Entries.Where(e => e.Kind == AcpEntryKinds.Assistant && e.Text == "coordination underway")
                    .GroupBy(e => e.Id).Select(g => g.Last()));
            Assert.False(deferred.IsStreaming);
            Assert.Equal("foreign-delivery", deferred.Collab!.DeliveryId);
            Assert.True(deferred.Collab.ExpectsReply);
            Assert.True(deferred.Collab.Deferred);

            Assert.NotNull(childThreadId);
            var childReply = await coordinator.CallToolAsync(
                child.Id,
                "reply_thread",
                new JsonObject { ["thread_id"] = childThreadId, ["message"] = "child done", ["status"] = "agreed" },
                ct);
            Assert.Null(childReply["isError"]);

            await WaitUntilAsync(
                () =>
                {
                    lock (observed)
                    {
                        return observed.Any(e =>
                            e.Kind == AcpEntryKinds.Assistant
                            && e.Text == "coordination underway"
                            && e.Collab?.Deferred == false);
                    }
                },
                ct);

            using var after = conversations.Attach(project, hostGui, _ => { });
            var final = Assert.Single(
                after.Snapshot.Entries.Where(e => e.Kind == AcpEntryKinds.Assistant && e.Text == "coordination underway")
                    .GroupBy(e => e.Id).Select(g => g.Last()));
            Assert.False(final.Collab!.Deferred);
            Assert.Equal("foreign-delivery", final.Collab.DeliveryId);
        }
        finally
        {
            manualGate.TrySetResult(new AcpPromptResult { StopReason = "end_turn" });
            attachment.Dispose();
            conversations.Dispose();
            await tabs.ReleaseAsync(hostGui.Id);
            projects.RemoveProject(project.Id);
        }
    }
}
