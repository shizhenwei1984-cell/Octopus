using System.Text.Json;
using Octopus.Core.Agents;

namespace Octopus.App.Collab.Ledger;

/// <summary>A session owes <see cref="CallerItemId"/> an answer to <see cref="TaskId"/> / <see cref="ThreadId"/>.</summary>
internal sealed class PendingExpectation(
    string callerItemId,
    string? taskId,
    string? threadId,
    DateTimeOffset dispatchedAt,
    string? deliveryId = null,
    long? wakeupSeq = null,
    bool reopenCompletedTask = false,
    string? callerTerminalLinkId = null,
    bool transferCallerTerminalOwnership = false,
    int? expectedInitialTaskOwnershipEpoch = null,
    object? callerTerminalSession = null,
    long dispatchedAcceptedSeq = 0)
{
    public string CallerItemId { get; } = callerItemId;
    public string? TaskId { get; } = taskId;
    public string? ThreadId { get; } = threadId;
    public DateTimeOffset DispatchedAt { get; } = dispatchedAt;
    public string? DeliveryId { get; } = deliveryId;
    public long? WakeupSeq { get; } = wakeupSeq;
    public bool ReopenCompletedTask { get; } = reopenCompletedTask;
    public string? CallerTerminalLinkId { get; } = callerTerminalLinkId;
    public bool TransferCallerTerminalOwnership { get; } = transferCallerTerminalOwnership;
    public int? ExpectedInitialTaskOwnershipEpoch { get; } = expectedInitialTaskOwnershipEpoch;
    public object? CallerTerminalSession { get; } = callerTerminalSession;
    public long DispatchedAcceptedSeq { get; } = dispatchedAcceptedSeq;

    public bool SettledExplicitly { get; set; }
    public bool Deferred { get; set; }
    public bool Dispatched { get; set; }
    public bool Accepted { get; set; }
    public long AcceptedSeq { get; set; }
    public long? AcceptedThreadRevision { get; set; }
    public object? BridgeOwner { get; set; }
    public string? OwningTerminalLinkId { get; set; }
}

/// <summary>A child task delegated during a turn whose parent task lives only on another computer.</summary>
internal sealed record DeferredTurnOwner(string CallerItemId, CollabTurnRef Turn);

/// <summary>An active reply wakeup delivery tracked by its delivery id and triggering ledger sequence.</summary>
internal sealed class QueuedWakeup(
    string deliveryId,
    string threadId,
    long replySeq,
    IReadOnlyList<(string TaskId, long Seq)> matchingTasks,
    long sessionEpoch = 0)
{
    public string DeliveryId { get; } = deliveryId;
    public string ThreadId { get; } = threadId;
    public long ReplySeq { get; } = replySeq;
    public IReadOnlyList<(string TaskId, long Seq)> MatchingTasks { get; } = matchingTasks;
    public long SessionEpoch { get; } = sessionEpoch;
    public bool Dispatched { get; set; }
    public bool ManagedLifetime { get; set; }
    public bool Revoked { get; set; }
}

/// <summary>An await_events call blocked until something changes.</summary>
internal sealed record EventWaiter(
    string CallerItemId,
    HashSet<string> FilterIds,
    TaskCompletionSource<bool> Tcs,
    CancellationToken CancellationToken)
{
    public bool IsCancelled => CancellationToken.IsCancellationRequested;

    public bool Matches(string threadId, IReadOnlyCollection<string> taskIds) =>
        FilterIds.Count == 0 || FilterIds.Contains(threadId) || taskIds.Any(FilterIds.Contains);
}

/// <summary>
/// A durable inbox event for one owner (see <see cref="CollabEventDocument"/>). Instances are owned by the ledger;
/// enumerate or mutate them only while holding <see cref="CollabLedger.Gate"/>. <see cref="State"/> and
/// <see cref="Payload"/> change only through the ledger so readers never observe a partial update.
/// </summary>
internal sealed class CollabInboxEvent(
    string eventId,
    long seq,
    string ownerItemId,
    string? actorItemId,
    string? tool,
    string kind,
    string? threadId,
    string? taskId,
    string? deliveryId,
    DateTimeOffset at)
{
    public string EventId { get; } = eventId;
    public long Seq { get; private set; } = seq;
    public string OwnerItemId { get; } = ownerItemId;
    public string? ActorItemId { get; } = actorItemId;
    public string? Tool { get; } = tool;
    public string Kind { get; } = kind;
    public string? ThreadId { get; } = threadId;
    public string? TaskId { get; } = taskId;
    public string? DeliveryId { get; } = deliveryId;
    public DateTimeOffset At { get; } = at;
    public string State { get; private set; } = "recorded";
    public string? Payload { get; private set; }

    internal void ApplyState(string state, string? payload = null)
    {
        State = state;
        if (payload is not null) Payload = payload;
    }

    internal void ReassignSequence(long seq) => Seq = seq;
}

/// <summary>
/// The state of the collaboration bus: tasks, negotiation threads, open child approvals, pending turn expectations,
/// blocked await_events waiters, and what each caller has already read. One lock (<see cref="Gate"/>) guards the lot;
/// every mutating helper marks the ledger dirty and assigns the next sequence number.
/// </summary>
internal sealed class CollabLedger : IDisposable
{
    private const int PersistDebounceMs = 400;
    private const int PersistRetryBaseMs = 400;
    private const int PersistRetryMaxMs = 3200;
    private const int MaxPersistRetries = 3;
    private const int MaxPersistedTasks = 500;
    private const int MaxPersistedThreads = 300;
    private const int MaxPersistedMessagesPerThread = 40;
    private const int MaxPersistedEvents = 500;
    private const int MaxPersistedIdempotencyEntries = 500;
    private const int MaxPersistedFinishedBatches = 200;
    private const int MaxInMemoryEvents = MaxPersistedEvents * 2;
    /// <summary>Writes use <see cref="CollabLedgerDocument.CurrentVersion"/>; the published v2 shape is imported.</summary>
    private const int MaxReadableVersion = 2;
    private const string RestartInterruptionActivity = "Interrupted by restart";
    private const string RestartInterruptionResult =
        "Octopus restarted before this task finished; the delegate's turn was not resumed. Delegate it again if it is still needed.";
    private static readonly TimeSpan PersistRetention = TimeSpan.FromDays(14);

    private static readonly CollabLedgerJsonContext Json = new(new JsonSerializerOptions
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    private readonly CollabStateStore? _store;
    private readonly object _persistGate = new();
    private Timer? _persistTimer;
    private int _idSeq;
    private long _eventSeq;
    private long _acceptSeq;
    private long _dirtyVersion;
    private long _persistedVersion;
    private long _failedRetryVersion;
    private int _consecutivePersistFailures;
    private bool _disposed;
    /// <summary>True while importing a document so restart recovery saturates instead of throwing or wrapping.</summary>
    private bool _restoring;
    /// <summary>
    /// The store held a shape this build cannot round-trip (a newer version or unknown fields). Its bytes are never
    /// written: the timer, explicit flush and dirty disposal all leave the original file untouched.
    /// </summary>
    private bool _preserveStoreDocument;
    /// <summary>True when preservation was triggered specifically by a document version newer than this build supports.</summary>
    private bool _futureVersionLoaded;

    public CollabLedger(CollabStateStore? store) => _store = store;

    public object Gate { get; } = new();
    public Dictionary<string, CollabTaskRecord> Tasks { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CollabThreadRecord> Threads { get; } = new(StringComparer.Ordinal);
    /// <summary>Opt-in batches by id. Membership is a task index kept in sync by the add/remove helpers.</summary>
    public Dictionary<string, CollabBatchRecord> Batches { get; } = new(StringComparer.Ordinal);
    public Dictionary<(string Child, string Approval), CollabBubbledApproval> Approvals { get; } = [];
    public Dictionary<string, List<PendingExpectation>> Pending { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, List<QueuedWakeup>> ActiveWakeups { get; } = new(StringComparer.Ordinal);
    public List<EventWaiter> Waiters { get; } = [];
    public Dictionary<string, Dictionary<string, long>> Seen { get; } = new(StringComparer.Ordinal);
    /// <summary>Durable events, oldest first, with a monotonic <see cref="CollabInboxEvent.Seq"/>. Hold <see cref="Gate"/> to read or mutate.</summary>
    public List<CollabInboxEvent> Inbox { get; } = [];

    /// <summary>Event-id index over <see cref="Inbox"/>; kept in step by append, restore, removal and pruning.</summary>
    private readonly Dictionary<string, CollabInboxEvent> _eventById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _publicationDeferredEventIds = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Caller, string Tool, string Key), string> _idempotency = new();
    /// <summary>Delivery id → the durable report event that reserved it. Held from reservation through projection.</summary>
    private readonly Dictionary<string, string> _deliveryClaimByEvent = new(StringComparer.Ordinal);
    private HashSet<string> _persistedBatchIds = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised under <see cref="Gate"/> when a task enters a terminal state. Handlers must not re-enter the ledger; the
    /// coordinator uses it to schedule a worktree audit off-thread.
    /// </summary>
    public event Action<CollabTaskRecord>? TaskSettled;

    private readonly Dictionary<string, string> _parentTaskByChildTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _batchByTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _externalTurnByChildTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeferredTurnOwner> _deferredTurnByChildTask = new(StringComparer.Ordinal);
    private List<DeferredTurnOwner>? _readyDeferredTurns;
    private readonly Dictionary<string, string> _callerTerminalLinkByTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _terminalCallerRetiredLinkByTask = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _taskOwnershipEpoch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _taskOwningDelivery = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _threadsByParticipant = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, int>> _approvalParentsByChild = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _threadTurnRevision = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _sessionEpoch = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, long>> _readObservedSeq = new(StringComparer.Ordinal);
    private readonly Dictionary<(string TargetItemId, string ThreadId), long> _latestAcceptedSeqByTargetThread = new();
    private readonly Dictionary<(string TargetItemId, string ThreadId), long> _latestDispatchedSeqByTargetThread = new();

    public string NextId(string prefix) => $"{prefix}_{Interlocked.Increment(ref _idSeq)}_{Guid.NewGuid().ToString("N")[..4]}";

    public long RecordAcceptedDelivery(string targetItemId, string? threadId, bool markDispatched = false)
    {
        var seq = ++_acceptSeq;
        if (!string.IsNullOrWhiteSpace(targetItemId) && !string.IsNullOrWhiteSpace(threadId))
        {
            var key = (targetItemId, threadId);
            _latestAcceptedSeqByTargetThread[key] = seq;
            if (markDispatched)
            {
                _latestDispatchedSeqByTargetThread[key] = seq;
            }
        }
        return seq;
    }

    public void RecordDispatchedDelivery(string targetItemId, string? threadId, long acceptedSeq)
    {
        if (acceptedSeq <= 0 || string.IsNullOrWhiteSpace(targetItemId) || string.IsNullOrWhiteSpace(threadId)) return;
        var key = (targetItemId, threadId);
        if (acceptedSeq > _latestDispatchedSeqByTargetThread.GetValueOrDefault(key))
        {
            _latestDispatchedSeqByTargetThread[key] = acceptedSeq;
        }
    }

    /* ---------- transitions (hold Gate) ---------- */

    public void Add(CollabTaskRecord task)
    {
        EnsureSequenceCapacityLocked();
        Tasks[task.TaskId] = task;
        Touch(task);
    }

    public void Add(CollabThreadRecord thread)
    {
        EnsureSequenceCapacityLocked();
        if (Threads.TryGetValue(thread.ThreadId, out var existing))
        {
            UnindexThreadLocked(existing);
        }
        Threads[thread.ThreadId] = thread;
        IndexThreadLocked(thread);
        Touch(thread);
    }

    public void AddThreadParticipant(CollabThreadRecord thread, string itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return;
        if (!thread.ParticipantItemIds.Contains(itemId, StringComparer.Ordinal))
        {
            thread.ParticipantItemIds.Add(itemId);
        }
        IndexParticipantLocked(itemId, thread.ThreadId);
    }

    public bool RemoveTask(string taskId)
    {
        if (Tasks.ContainsKey(taskId) && FindBatchForTask(taskId)?.AcceptsMembers == true)
        {
            EnsureSequenceCapacityLocked();
        }
        if (!Tasks.Remove(taskId)) return false;
        _parentTaskByChildTask.Remove(taskId);
        _externalTurnByChildTask.Remove(taskId);
        _callerTerminalLinkByTask.Remove(taskId);
        PruneDeferredTurnOwnerLocked(taskId);
        _terminalCallerRetiredLinkByTask.Remove(taskId);
        _taskOwnershipEpoch.Remove(taskId);
        _taskOwningDelivery.Remove(taskId);
        RemoveBatchMember(taskId);
        _dirtyVersion++;
        return true;
    }

    public bool RemoveThread(string threadId)
    {
        if (!Threads.Remove(threadId, out var removed)) return false;
        UnindexThreadLocked(removed);
        _threadTurnRevision.Remove(threadId);
        List<(string TargetItemId, string ThreadId)>? acceptedKeys = null;
        foreach (var key in _latestAcceptedSeqByTargetThread.Keys)
        {
            if (string.Equals(key.ThreadId, threadId, StringComparison.Ordinal))
            {
                (acceptedKeys ??= []).Add(key);
            }
        }
        if (acceptedKeys is not null)
        {
            foreach (var key in acceptedKeys)
            {
                _latestAcceptedSeqByTargetThread.Remove(key);
                _latestDispatchedSeqByTargetThread.Remove(key);
            }
        }
        _dirtyVersion++;
        return true;
    }

    /* ---------- opt-in batches (hold Gate) ---------- */

    public void AddBatch(CollabBatchRecord batch)
    {
        if (string.IsNullOrWhiteSpace(batch.BatchId)) return;
        EnsureSequenceCapacityLocked();
        Batches[batch.BatchId] = batch;
        Touch(batch);
    }

    /// <summary>The batch a task belongs to, when it was delegated with a <c>batch_id</c>.</summary>
    public CollabBatchRecord? FindBatchForTask(string taskId) =>
        _batchByTask.TryGetValue(taskId, out var batchId) ? Batches.GetValueOrDefault(batchId) : null;

    public CollabBatchRecord? FindBatch(string batchId) => Batches.GetValueOrDefault(batchId);

    /// <summary>The caller's own batch opened with <paramref name="key"/>; other callers' batches never match.</summary>
    public CollabBatchRecord? FindBatchByOpenKey(string callerItemId, string key) =>
        Batches.Values.FirstOrDefault(b =>
            string.Equals(b.CallerItemId, callerItemId, StringComparison.Ordinal)
            && string.Equals(b.OpenKey, key, StringComparison.Ordinal));

    public CollabBatchRecord? FindBatchBySealKey(string callerItemId, string key) =>
        Batches.Values.FirstOrDefault(b =>
            string.Equals(b.CallerItemId, callerItemId, StringComparison.Ordinal)
            && string.Equals(b.SealKey, key, StringComparison.Ordinal));

    private static int RequiredMilestoneMemberCount(int memberCount, double ratio)
    {
        if (memberCount <= 0 || double.IsNaN(ratio) || ratio <= 0) return memberCount + 1;
        for (var required = 1; required <= memberCount; required++)
        {
            if (required / (double)memberCount >= ratio) return required;
        }
        return memberCount + 1;
    }

    /// <summary>An any batch can only settle if a member already reported or one can still report.</summary>
    public bool AnyCriterionReachable(CollabBatchRecord batch) =>
        batch.Members.Any(member => member.Reported
            || (Tasks.TryGetValue(member.TaskId, out var task)
                && task.Status is CollabTaskStatus.Queued
                    or CollabTaskStatus.Running
                    or CollabTaskStatus.WaitingApproval));

    /// <summary>True when at least one OR-ed milestone alternative can still be reached by the sealed membership.</summary>
    public bool MilestoneCriterionReachable(CollabBatchRecord batch)
    {
        bool CountedOrCanStillCount(CollabBatchMember member)
        {
            if (member.Reported) return true;
            if (!Tasks.TryGetValue(member.TaskId, out var task)) return false;
            return task.Status is CollabTaskStatus.Queued
                or CollabTaskStatus.Running
                or CollabTaskStatus.WaitingApproval
                or CollabTaskStatus.Completed;
        }

        var reachableMembers = batch.Members.Count(CountedOrCanStillCount);
        if (batch.MilestoneCount is { } count && count <= reachableMembers) return true;
        if (batch.MilestoneRatio is { } ratio
            && RequiredMilestoneMemberCount(batch.Members.Count, ratio) <= reachableMembers)
        {
            return true;
        }
        if (batch.MilestoneTasks.Count > 0)
        {
            var wanted = new HashSet<string>(batch.MilestoneTasks, StringComparer.Ordinal);
            if (batch.Members.Any(m => CountedOrCanStillCount(m) && (wanted.Contains(m.TaskId) || wanted.Contains(m.SessionId))))
            {
                return true;
            }
        }
        if (!string.IsNullOrWhiteSpace(batch.MilestoneStage)
            && batch.Members.Any(m => CountedOrCanStillCount(m)
                && string.Equals(m.Stage, batch.MilestoneStage.Trim(), StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// Counts the members' latest task states and applies the join policy. Only a sealed batch can settle; the caller
    /// decides what to persist and which single wake to send.
    /// </summary>
    public BatchEvaluation EvaluateBatch(CollabBatchRecord batch)
    {
        int settled = 0, failed = 0, running = 0, queued = 0, reported = 0, tentative = 0, reached = 0;
        foreach (var member in batch.Members)
        {
            // Only explicit reports count; a terminal success is the compatible completion proof. Failed or
            // cancelled members never substitute for a report, and tentative turn-end reports never count.
            if (member.Reported)
            {
                reported++;
                reached++;
            }
            if (member.TentativeReported) tentative++;
            if (!Tasks.TryGetValue(member.TaskId, out var task))
            {
                // The task was pruned; a retained explicit report still tells how the member ended.
                if (member.Reported && member.ReportStatus != "blocked") settled++;
                else failed++;
                continue;
            }
            if (!member.Reported && task.Status == CollabTaskStatus.Completed)
            {
                reached++;
            }
            switch (task.Status)
            {
                case CollabTaskStatus.Completed:
                    settled++;
                    break;
                case CollabTaskStatus.Failed:
                case CollabTaskStatus.Cancelled:
                    failed++;
                    break;
                case CollabTaskStatus.Queued:
                    queued++;
                    break;
                default:
                    running++;
                    break;
            }
        }

        var evaluation = new BatchEvaluation(
            ShouldTrigger: false,
            Reason: null,
            Expected: batch.ExpectedMemberCount,
            Settled: settled,
            Failed: failed,
            Running: running,
            Queued: queued,
            Reported: reported,
            Tentative: tentative,
            Reached: reached);
        if (batch.State != CollabBatchState.Sealed) return evaluation;

        var (trigger, reason) = batch.JoinPolicy switch
        {
            CollabBatchJoinPolicy.All => (evaluation.AllTerminal, "all_members_settled"),
            CollabBatchJoinPolicy.Any => (evaluation.Reported > 0, "first_report"),
            CollabBatchJoinPolicy.Milestone => MilestoneReached(batch, evaluation),
            _ => (false, null),
        };
        return evaluation with { ShouldTrigger = trigger, Reason = reason };
    }

    /// <summary>Evaluates milestone alternatives in order; any one reached criterion can settle the batch.</summary>
    private (bool Trigger, string? Reason) MilestoneReached(CollabBatchRecord batch, BatchEvaluation evaluation)
    {
        if (batch.MilestoneCount is { } count && evaluation.Reached >= count)
        {
            return (true, "milestone_count");
        }
        if (batch.MilestoneRatio is { } ratio)
        {
            var required = RequiredMilestoneMemberCount(batch.ExpectedMemberCount, ratio);
            if (required > 0 && evaluation.Reached >= required)
            {
                return (true, "milestone_ratio");
            }
        }

        bool MemberReached(CollabBatchMember member) =>
            member.Reported
            || (Tasks.TryGetValue(member.TaskId, out var task) && task.Status == CollabTaskStatus.Completed);

        if (batch.MilestoneTasks.Count > 0)
        {
            var wanted = new HashSet<string>(batch.MilestoneTasks, StringComparer.Ordinal);
            if (batch.Members.Any(m => MemberReached(m) && (wanted.Contains(m.TaskId) || wanted.Contains(m.SessionId))))
            {
                return (true, "milestone_task");
            }
        }
        if (!string.IsNullOrWhiteSpace(batch.MilestoneStage))
        {
            var stage = batch.MilestoneStage.Trim();
            if (batch.Members.Any(m => MemberReached(m) && string.Equals(m.Stage, stage, StringComparison.Ordinal)))
            {
                return (true, "milestone_stage");
            }
        }
        return (false, null);
    }

    /// <summary>Adds one delegated task to a batch. A task belongs to at most one batch.</summary>
    public bool AddBatchMember(CollabBatchRecord batch, CollabBatchMember member)
    {
        if (!batch.AcceptsMembers || string.IsNullOrWhiteSpace(member.TaskId)) return false;
        if (_batchByTask.TryGetValue(member.TaskId, out var owningId)
            && !string.Equals(owningId, batch.BatchId, StringComparison.Ordinal))
        {
            return false;
        }
        if (batch.Members.Any(m => string.Equals(m.TaskId, member.TaskId, StringComparison.Ordinal))) return false;
        EnsureSequenceCapacityLocked();
        batch.Members.Add(member);
        _batchByTask[member.TaskId] = batch.BatchId;
        Touch(batch);
        return true;
    }

    public bool RemoveBatchMember(string taskId)
    {
        var batch = FindBatchForTask(taskId);
        if (batch is null || !batch.AcceptsMembers) return false;
        EnsureSequenceCapacityLocked();
        _batchByTask.Remove(taskId);
        batch.Members.RemoveAll(m => string.Equals(m.TaskId, taskId, StringComparison.Ordinal));
        Touch(batch);
        return true;
    }

    public bool RemoveBatch(string batchId)
    {
        if (!Batches.Remove(batchId, out var batch)) return false;
        foreach (var member in batch.Members)
        {
            if (_batchByTask.TryGetValue(member.TaskId, out var owningId)
                && string.Equals(owningId, batchId, StringComparison.Ordinal))
            {
                _batchByTask.Remove(member.TaskId);
            }
        }
        _dirtyVersion++;
        return true;
    }

    /// <summary>Freezes membership at seal time and durably records the count the join policy will be measured against.</summary>
    public void SealBatch(CollabBatchRecord batch, int expectedMemberCount)
    {
        if (!batch.AcceptsMembers) return;
        EnsureSequenceCapacityLocked();
        batch.ExpectedMemberCount = expectedMemberCount;
        batch.State = CollabBatchState.Sealed;
        batch.SealedAt = DateTimeOffset.UtcNow;
        Touch(batch);
    }

    public void SetBatchState(CollabBatchRecord batch, CollabBatchState state)
    {
        EnsureSequenceCapacityLocked();
        batch.State = state;
        Touch(batch);
    }

    public void MarkBatchTriggered(CollabBatchRecord batch, string? reason)
    {
        EnsureSequenceCapacityLocked();
        batch.Triggered = true;
        batch.TriggeredReason = reason;
        batch.State = CollabBatchState.Settled;
        batch.SettledAt = DateTimeOffset.UtcNow;
        Touch(batch);
    }

    public void Touch(CollabBatchRecord batch)
    {
        batch.UpdatedSeq = AllocateSequenceLocked();
        _dirtyVersion++;
    }

    public void SetApproval(CollabBubbledApproval approval)
    {
        var key = (approval.ChildItemId, approval.ApprovalId);
        if (Approvals.TryGetValue(key, out var existing))
        {
            UnindexApprovalLocked(existing);
        }
        Approvals[key] = approval;
        IndexApprovalLocked(approval);
    }

    public (List<CollabBubbledApproval> Cleared, bool HasRemainingForChild) ClearApprovals(string childItemId, string? approvalId)
    {
        List<CollabBubbledApproval> cleared = [];
        List<(string Child, string Approval)> keys = [];
        foreach (var (key, value) in Approvals)
        {
            if (string.Equals(key.Child, childItemId, StringComparison.Ordinal)
                && (approvalId is null || string.Equals(key.Approval, approvalId, StringComparison.Ordinal)))
            {
                keys.Add(key);
                cleared.Add(value);
            }
        }
        for (var i = 0; i < keys.Count; i++)
        {
            Approvals.Remove(keys[i]);
            UnindexApprovalLocked(cleared[i]);
        }
        return (cleared, _approvalParentsByChild.ContainsKey(childItemId));
    }

    public bool HasSharedThread(string itemA, string itemB)
    {
        if (!_threadsByParticipant.TryGetValue(itemA, out var setA) || setA.Count == 0) return false;
        if (!_threadsByParticipant.TryGetValue(itemB, out var setB) || setB.Count == 0) return false;
        var (smaller, larger) = setA.Count <= setB.Count ? (setA, setB) : (setB, setA);
        foreach (var threadId in smaller)
        {
            if (larger.Contains(threadId)) return true;
        }
        return false;
    }

    public bool HasApproval(string parentItemId, string childItemId) =>
        _approvalParentsByChild.TryGetValue(childItemId, out var parents)
        && parents.ContainsKey(parentItemId);

    public List<CollabThreadRecord> GetThreadsForParticipant(string itemId)
    {
        if (!_threadsByParticipant.TryGetValue(itemId, out var threadIds) || threadIds.Count == 0) return [];
        var result = new List<CollabThreadRecord>(threadIds.Count);
        foreach (var threadId in threadIds)
        {
            if (Threads.TryGetValue(threadId, out var thread))
            {
                result.Add(thread);
            }
        }
        result.Sort(static (a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
        return result;
    }

    public void CollectRelatedItemsLocked(string changedItemId, HashSet<string> targets)
    {
        if (_threadsByParticipant.TryGetValue(changedItemId, out var threadIds))
        {
            foreach (var threadId in threadIds)
            {
                if (!Threads.TryGetValue(threadId, out var thread)) continue;
                foreach (var participantId in thread.ParticipantItemIds)
                {
                    targets.Add(participantId);
                }
            }
        }
        if (_approvalParentsByChild.TryGetValue(changedItemId, out var parents))
        {
            foreach (var parentId in parents.Keys)
            {
                targets.Add(parentId);
            }
        }
    }

    private void IndexThreadLocked(CollabThreadRecord thread)
    {
        foreach (var participantId in thread.ParticipantItemIds)
        {
            IndexParticipantLocked(participantId, thread.ThreadId);
        }
    }

    private void IndexParticipantLocked(string participantId, string threadId)
    {
        if (string.IsNullOrEmpty(participantId)) return;
        if (!_threadsByParticipant.TryGetValue(participantId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            _threadsByParticipant[participantId] = set;
        }
        set.Add(threadId);
    }

    private void UnindexThreadLocked(CollabThreadRecord thread)
    {
        foreach (var participantId in thread.ParticipantItemIds)
        {
            if (_threadsByParticipant.TryGetValue(participantId, out var set))
            {
                set.Remove(thread.ThreadId);
                if (set.Count == 0)
                {
                    _threadsByParticipant.Remove(participantId);
                }
            }
        }
    }

    private void IndexApprovalLocked(CollabBubbledApproval approval)
    {
        if (!_approvalParentsByChild.TryGetValue(approval.ChildItemId, out var parents))
        {
            parents = new Dictionary<string, int>(StringComparer.Ordinal);
            _approvalParentsByChild[approval.ChildItemId] = parents;
        }
        parents[approval.ParentItemId] = parents.GetValueOrDefault(approval.ParentItemId) + 1;
    }

    private void UnindexApprovalLocked(CollabBubbledApproval approval)
    {
        if (!_approvalParentsByChild.TryGetValue(approval.ChildItemId, out var parents)) return;
        if (!parents.TryGetValue(approval.ParentItemId, out var count)) return;
        if (count <= 1)
        {
            parents.Remove(approval.ParentItemId);
            if (parents.Count == 0)
            {
                _approvalParentsByChild.Remove(approval.ChildItemId);
            }
        }
        else
        {
            parents[approval.ParentItemId] = count - 1;
        }
    }

    public int GetTaskOwnershipEpoch(string taskId) => _taskOwnershipEpoch.GetValueOrDefault(taskId);
    public string? GetTaskOwnerDelivery(string taskId) => _taskOwningDelivery.GetValueOrDefault(taskId);

    public void BumpTaskOwnershipEpoch(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        _taskOwnershipEpoch[taskId] = _taskOwnershipEpoch.GetValueOrDefault(taskId) + 1;
    }

    public void SetTaskOwnerDelivery(string taskId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        BumpTaskOwnershipEpoch(taskId);
        if (!string.IsNullOrWhiteSpace(deliveryId))
        {
            _taskOwningDelivery[taskId] = deliveryId;
        }
    }

    public void SetTaskStatus(CollabTaskRecord task, CollabTaskStatus status, string? activity = null, string? result = null, string? exitReason = null)
    {
        EnsureSequenceCapacityLocked(allowSaturateInRestore: true);
        var wasFinished = task.IsFinished;
        task.Status = status;
        if (wasFinished && !task.IsFinished)
        {
            // A reopened task is a new turn: the previous run's typed result must not leak into its projection.
            ClearReportedResult(task, keepResultDeliveryId: false);
        }
        else if (!task.IsFinished)
        {
            task.ExitReason = null;
            task.Outcome = null;
            task.Artifacts.Clear();
            task.ModifiedFiles.Clear();
        }
        else if (exitReason is not null)
        {
            task.ExitReason = exitReason;
        }
        // The retirement handoff must outlive the cancellation it triggers: a successor terminal link may still
        // accept work queued for the retired one. Only a transition back out of a terminal state ends the window.
        if (wasFinished && !task.IsFinished)
        {
            _terminalCallerRetiredLinkByTask.Remove(task.TaskId);
        }
        if (activity is not null) task.LatestActivity = activity;
        if (result is not null) task.ResultSummary = result;
        task.CompletedAt = task.IsFinished ? DateTimeOffset.UtcNow : null;
        if (task.IsFinished)
        {
            var parentId = _parentTaskByChildTask.GetValueOrDefault(task.TaskId);
            PruneFinishedOwnershipLinks(task.TaskId);
            if (!string.IsNullOrWhiteSpace(parentId)
                && Tasks.TryGetValue(parentId, out var parentTask)
                && !parentTask.IsFinished
                && !HasUnfinishedChildTask(parentId)
                && Pending.TryGetValue(parentTask.TargetItemId, out var parentPending))
            {
                foreach (var p in parentPending)
                {
                    if (p.Deferred && string.Equals(p.TaskId, parentId, StringComparison.Ordinal))
                    {
                        p.Deferred = false;
                    }
                }
            }
        }
        if (wasFinished != task.IsFinished)
        {
            _taskOwningDelivery.Remove(task.TaskId);
            BumpTaskOwnershipEpoch(task.TaskId);
        }
        Touch(task);
        if (!wasFinished && task.IsFinished)
        {
            TaskSettled?.Invoke(task);
        }
    }

    /// <summary>
    /// Drops the visible result of a completed/reported turn. Reopening clears the delivery too; answering a
    /// <c>needs_input</c> question keeps it as the anchor for the still-running turn.
    /// </summary>
    public void ClearReportedResult(CollabTaskRecord task, bool keepResultDeliveryId)
    {
        task.Outcome = null;
        task.ExitReason = null;
        task.ReportedSummary = null;
        task.ResultSummary = null;
        task.Artifacts.Clear();
        task.ModifiedFiles.Clear();
        if (!keepResultDeliveryId) task.ResultDeliveryId = null;
    }

    public void SetParentTask(string childTaskId, string parentTaskId)
    {
        if (string.IsNullOrWhiteSpace(childTaskId)
            || string.IsNullOrWhiteSpace(parentTaskId)
            || string.Equals(childTaskId, parentTaskId, StringComparison.Ordinal))
        {
            return;
        }
        _parentTaskByChildTask[childTaskId] = parentTaskId;
        BumpTaskOwnershipEpoch(parentTaskId);
    }

    public void SetExternalTurnOwner(string childTaskId, string externalTurnKey)
    {
        if (string.IsNullOrWhiteSpace(childTaskId) || string.IsNullOrWhiteSpace(externalTurnKey)) return;
        _externalTurnByChildTask[childTaskId] = externalTurnKey;
    }

    public bool HasUnfinishedExternalTurnChild(string externalTurnKey)
    {
        foreach (var (childId, turnKey) in _externalTurnByChildTask)
        {
            if (string.Equals(turnKey, externalTurnKey, StringComparison.Ordinal)
                && Tasks.TryGetValue(childId, out var child)
                && !child.IsFinished)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Remembers that <paramref name="childTaskId"/> was delegated during <paramref name="turn"/>, so the host turn stays
    /// deferred when the parent task exists only on the origin computer.
    /// </summary>
    public void SetDeferredTurnOwner(string childTaskId, string callerItemId, CollabTurnRef turn)
    {
        if (string.IsNullOrWhiteSpace(childTaskId) || string.IsNullOrWhiteSpace(callerItemId) || !turn.HasIdentity) return;
        _deferredTurnByChildTask[childTaskId] = new DeferredTurnOwner(callerItemId, turn);
    }

    public bool HasUnfinishedDeferredTurnChild(CollabTurnRef turn)
    {
        foreach (var (childId, owner) in _deferredTurnByChildTask)
        {
            if (MatchesTurn(owner.Turn, turn)
                && Tasks.TryGetValue(childId, out var child)
                && !child.IsFinished)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Turns whose last unfinished child finished since the previous call; the caller tells their bridges to publish the final answer.</summary>
    public List<DeferredTurnOwner> TakeReadyDeferredTurns()
    {
        var ready = _readyDeferredTurns;
        _readyDeferredTurns = null;
        return ready ?? [];
    }

    private static bool MatchesTurn(CollabTurnRef candidate, CollabTurnRef target)
    {
        if (!string.IsNullOrWhiteSpace(candidate.DeliveryId) || !string.IsNullOrWhiteSpace(target.DeliveryId))
        {
            return !string.IsNullOrWhiteSpace(candidate.DeliveryId)
                && string.Equals(candidate.DeliveryId, target.DeliveryId, StringComparison.Ordinal);
        }
        if (!string.IsNullOrWhiteSpace(candidate.TaskId) || !string.IsNullOrWhiteSpace(target.TaskId))
        {
            return !string.IsNullOrWhiteSpace(candidate.TaskId)
                && string.Equals(candidate.TaskId, target.TaskId, StringComparison.Ordinal);
        }
        return !string.IsNullOrWhiteSpace(candidate.ThreadId)
            && string.Equals(candidate.ThreadId, target.ThreadId, StringComparison.Ordinal);
    }

    public string? GetParentTaskId(string childTaskId) => _parentTaskByChildTask.GetValueOrDefault(childTaskId);

    public bool HasUnfinishedChildTask(string parentTaskId)
    {
        foreach (var (childId, ownerId) in _parentTaskByChildTask)
        {
            if (string.Equals(ownerId, parentTaskId, StringComparison.Ordinal)
                && Tasks.TryGetValue(childId, out var child)
                && !child.IsFinished)
            {
                return true;
            }
        }
        return false;
    }

    public List<string> GetUnfinishedChildTaskIds(string parentTaskId)
    {
        List<string> children = [];
        foreach (var (childId, ownerId) in _parentTaskByChildTask)
        {
            if (string.Equals(ownerId, parentTaskId, StringComparison.Ordinal)
                && Tasks.TryGetValue(childId, out var child)
                && !child.IsFinished)
            {
                children.Add(childId);
            }
        }
        return children;
    }

    public void SetCallerTerminalLink(string taskId, string callerLinkId)
    {
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(callerLinkId)) return;
        _callerTerminalLinkByTask[taskId] = callerLinkId;
    }

    public string? GetCallerTerminalLink(string taskId) => _callerTerminalLinkByTask.GetValueOrDefault(taskId);
    public void RemoveCallerTerminalLink(string taskId) => _callerTerminalLinkByTask.Remove(taskId);

    public void MarkCancelledByCallerTerminalRetirement(string taskId, string? retiredCallerLinkId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return;
        _terminalCallerRetiredLinkByTask[taskId] = retiredCallerLinkId ?? string.Empty;
    }

    public bool CanReopenFromCallerTerminalRetirement(string taskId, string? callerTerminalLinkId, string? callerItemId = null) =>
        !string.IsNullOrWhiteSpace(taskId)
        && (callerItemId is null
            || (Tasks.TryGetValue(taskId, out var task)
                && string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal)))
        && !string.IsNullOrWhiteSpace(callerTerminalLinkId)
        && _terminalCallerRetiredLinkByTask.TryGetValue(taskId, out var retiredLinkId)
        && !string.Equals(retiredLinkId, callerTerminalLinkId, StringComparison.Ordinal);

    public bool HasUnacceptedInitialDelegation(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return false;
        foreach (var list in Pending.Values)
        {
            foreach (var p in list)
            {
                if (!p.Accepted
                    && !p.SettledExplicitly
                    && p.ExpectedInitialTaskOwnershipEpoch is not null
                    && string.Equals(p.TaskId, taskId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public bool HasUnacceptedInitialDelegationForThread(string threadId, string callerItemId)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(callerItemId)) return false;
        foreach (var list in Pending.Values)
        {
            foreach (var p in list)
            {
                if (!p.Accepted
                    && !p.SettledExplicitly
                    && p.ExpectedInitialTaskOwnershipEpoch is not null
                    && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
                    && string.Equals(p.CallerItemId, callerItemId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        return false;
    }

    public List<string> GetUnfinishedOutboundTasksForCallerLinks(string callerItemId, IReadOnlySet<string> callerLinkIds)
    {
        List<string> result = [];
        List<string>? stale = null;
        foreach (var (taskId, linkId) in _callerTerminalLinkByTask)
        {
            if (!Tasks.TryGetValue(taskId, out var task) || task.IsFinished)
            {
                (stale ??= []).Add(taskId);
                continue;
            }
            if (callerLinkIds.Contains(linkId) && string.Equals(task.CallerItemId, callerItemId, StringComparison.Ordinal))
            {
                result.Add(taskId);
            }
        }
        if (stale is not null)
        {
            foreach (var taskId in stale) _callerTerminalLinkByTask.Remove(taskId);
        }
        return result;
    }

    private void PruneFinishedOwnershipLinks(string finishedTaskId)
    {
        _externalTurnByChildTask.Remove(finishedTaskId);
        _callerTerminalLinkByTask.Remove(finishedTaskId);
        PruneDeferredTurnOwnerLocked(finishedTaskId);
        if (_parentTaskByChildTask.TryGetValue(finishedTaskId, out var parentId)
            && (!Tasks.TryGetValue(parentId, out var parent) || parent.IsFinished))
        {
            _parentTaskByChildTask.Remove(finishedTaskId);
        }
        List<string>? removableChildren = null;
        foreach (var (childId, ownerId) in _parentTaskByChildTask)
        {
            if (string.Equals(ownerId, finishedTaskId, StringComparison.Ordinal)
                && (!Tasks.TryGetValue(childId, out var child) || child.IsFinished))
            {
                (removableChildren ??= []).Add(childId);
            }
        }
        if (removableChildren is not null)
        {
            foreach (var childId in removableChildren) _parentTaskByChildTask.Remove(childId);
        }
    }

    private void PruneDeferredTurnOwnerLocked(string finishedTaskId)
    {
        if (!_deferredTurnByChildTask.Remove(finishedTaskId, out var owner)) return;
        foreach (var remaining in _deferredTurnByChildTask.Values)
        {
            if (MatchesTurn(remaining.Turn, owner.Turn)) return;
        }
        (_readyDeferredTurns ??= []).Add(owner);
    }

    public long GetThreadTurnRevision(string threadId) => _threadTurnRevision.GetValueOrDefault(threadId);

    public long MarkThreadTurnSuperseded(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId)) return 0;
        var current = _threadTurnRevision.GetValueOrDefault(threadId);
        var next = current == long.MaxValue ? long.MaxValue : current + 1;
        _threadTurnRevision[threadId] = next;
        return next;
    }

    public void SetThreadStatus(CollabThreadRecord thread, CollabThreadStatus status)
    {
        EnsureSequenceCapacityLocked(allowSaturateInRestore: true);
        thread.Status = status;
        if (status is CollabThreadStatus.Cancelled or CollabThreadStatus.Interrupted)
        {
            MarkThreadTurnSuperseded(thread.ThreadId);
        }
        Touch(thread);
    }

    public void AppendMessage(CollabThreadRecord thread, CollabMessageRecord message)
    {
        EnsureSequenceCapacityLocked();
        thread.Messages.Add(message);
        Touch(thread);
    }

    /// <summary>
    /// Verifies that the shared sequence counter has capacity for another positive sequence. Outside restore recovery,
    /// throws before the caller mutates any ledger state so exhausted writes never wrap or leave partial updates.
    /// </summary>
    private void EnsureSequenceCapacityLocked(bool allowSaturateInRestore = false)
    {
        if (_eventSeq < long.MaxValue) return;
        if (allowSaturateInRestore && _restoring) return;
        throw new InvalidOperationException(
            "The collaboration ledger sequence is exhausted; no further event or mutation can be recorded.");
    }

    /// <summary>
    /// Allocates the next shared monotonic sequence. Outside restore recovery, refuses at <see cref="long.MaxValue"/>;
    /// during restore cancellation/interruption, saturates at <see cref="long.MaxValue"/> so recovery never wraps or
    /// rewinds the persisted high-water mark.
    /// </summary>
    private long AllocateSequenceLocked(bool allowSaturateInRestore = false)
    {
        EnsureSequenceCapacityLocked(allowSaturateInRestore);
        return _eventSeq == long.MaxValue ? long.MaxValue : ++_eventSeq;
    }

    public void Touch(CollabTaskRecord task)
    {
        task.UpdatedSeq = AllocateSequenceLocked(allowSaturateInRestore: true);
        _dirtyVersion++;
    }

    public void Touch(CollabThreadRecord thread)
    {
        thread.UpdatedSeq = AllocateSequenceLocked(allowSaturateInRestore: true);
        thread.UpdatedAt = DateTimeOffset.UtcNow;
        _dirtyVersion++;
    }

    public void MarkSeen(string callerItemId, IEnumerable<(string Id, long Seq)> reported)
    {
        if (!Seen.TryGetValue(callerItemId, out var map))
        {
            map = new Dictionary<string, long>(StringComparer.Ordinal);
            Seen[callerItemId] = map;
        }
        foreach (var (id, seq) in reported)
        {
            if (seq > map.GetValueOrDefault(id)) map[id] = seq;
        }
        _dirtyVersion++;
    }

    /* ---------- durable inbox (hold Gate) ---------- */

    public long LatestEventSeq => _eventSeq;

    /// <summary>True when the store held bytes this build cannot safely overwrite (newer version, unknown fields or unreadable).</summary>
    public bool IsStorePreserved => _preserveStoreDocument;

    /// <summary>True when the store held a document from a newer app version, so its inbox was not read.</summary>
    public bool HasUnsupportedFutureDocument => _futureVersionLoaded;

    /// <summary>The event a caller already produced with this tool + key, or null when the key is new.</summary>
    public CollabInboxEvent? FindIdempotentEvent(string callerItemId, string tool, string key)
    {
        if (string.IsNullOrWhiteSpace(callerItemId) || string.IsNullOrWhiteSpace(tool) || string.IsNullOrWhiteSpace(key)) return null;
        return _idempotency.TryGetValue((callerItemId, tool, key), out var eventId) ? FindEvent(eventId) : null;
    }

    /// <summary>The event with this id, or null. Call with <see cref="Gate"/> held.</summary>
    public CollabInboxEvent? FindEvent(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return null;
        return _eventById.GetValueOrDefault(eventId);
    }

    /// <summary>
    /// Appends an owner-scoped event with the next monotonic sequence and a stable id. When a tool + key is supplied and
    /// that key already produced an event, that existing event is returned instead (no new event, no new sequence).
    /// The owner, kind and any idempotency identity are validated rather than being silently ignored.
    /// Call with <see cref="Gate"/> held.
    /// </summary>
    public CollabInboxEvent AppendEvent(
        string ownerItemId,
        string? actorItemId,
        string kind,
        string? threadId,
        string? taskId,
        string? deliveryId,
        string state,
        string? payload,
        string? tool = null,
        string? idempotencyKey = null)
    {
        if (_preserveStoreDocument)
        {
            throw new InvalidOperationException(
                "The collaboration store is read-only because its document could not be safely read or round-tripped.");
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        var wantsIdempotency = !string.IsNullOrWhiteSpace(idempotencyKey);
        if (wantsIdempotency)
        {
            if (string.IsNullOrWhiteSpace(actorItemId))
            {
                throw new ArgumentException("An idempotent inbox event needs a non-blank actor.", nameof(actorItemId));
            }
            if (string.IsNullOrWhiteSpace(tool))
            {
                throw new ArgumentException("An idempotent inbox event needs a tool.", nameof(tool));
            }
            if (FindIdempotentEvent(actorItemId, tool, idempotencyKey!) is { } existing)
            {
                return existing;
            }
        }

        var seq = AllocateSequenceLocked();
        var created = new CollabInboxEvent(
            $"evt_{seq}_{Guid.NewGuid().ToString("N")[..4]}",
            seq,
            ownerItemId,
            actorItemId,
            tool,
            kind,
            threadId,
            taskId,
            deliveryId,
            DateTimeOffset.UtcNow);
        created.ApplyState(state, payload);
        Inbox.Add(created);
        _eventById[created.EventId] = created;
        if (wantsIdempotency)
        {
            _idempotency[(actorItemId!, tool!, idempotencyKey!)] = created.EventId;
        }
        _dirtyVersion++;
        return created;
    }

    /// <summary>Removes an event and every idempotency key that points at it (rollback when a durable write failed).</summary>
    public bool RemoveEvent(string eventId)
    {
        if (!_eventById.Remove(eventId, out var removed)) return false;
        Inbox.Remove(removed);
        var keys = _idempotency
            .Where(kv => string.Equals(kv.Value, eventId, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in keys) _idempotency.Remove(key);
        ReleaseDeliveryClaim(eventId);
        _publicationDeferredEventIds.Remove(eventId);
        _dirtyVersion++;
        return true;
    }

    /// <summary>Defers public cursor visibility for a live writer until its receipt reaches a final state. In-memory only; hold <see cref="Gate"/>.</summary>
    public void DeferEventPublication(string eventId)
    {
        if (!string.IsNullOrWhiteSpace(eventId)) _publicationDeferredEventIds.Add(eventId);
    }

    /// <summary>Releases a live writer's publication deferral. In-memory only; hold <see cref="Gate"/>.</summary>
    public void ReleaseEventPublication(string eventId)
    {
        if (!string.IsNullOrWhiteSpace(eventId)) _publicationDeferredEventIds.Remove(eventId);
    }

    /// <summary>True while a live writer still owns this event's projection and delivery finalization. In-memory only; hold <see cref="Gate"/>.</summary>
    public bool IsEventPublicationDeferred(string eventId) =>
        !string.IsNullOrWhiteSpace(eventId) && _publicationDeferredEventIds.Contains(eventId);

    /// <summary>True when another durable report already reserved this delivery while its write is still pending.</summary>
    public bool IsDeliveryClaimedByOther(string? deliveryId, string? eventId = null)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return false;
        return _deliveryClaimByEvent.TryGetValue(deliveryId, out var holder)
            && !string.Equals(holder, eventId, StringComparison.Ordinal);
    }

    /// <summary>Claims a delivery for one reserved report so a competing report cannot settle it as well.</summary>
    public bool TryClaimDelivery(string eventId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || string.IsNullOrWhiteSpace(eventId)) return true;
        if (_deliveryClaimByEvent.TryGetValue(deliveryId, out var holder))
        {
            return string.Equals(holder, eventId, StringComparison.Ordinal);
        }
        _deliveryClaimByEvent[deliveryId] = eventId;
        return true;
    }

    /// <summary>Releases the claims held by an event (failed write, failed projection, or a completed settlement).</summary>
    public void ReleaseDeliveryClaim(string eventId)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return;
        var deliveries = _deliveryClaimByEvent
            .Where(kv => string.Equals(kv.Value, eventId, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToList();
        foreach (var delivery in deliveries) _deliveryClaimByEvent.Remove(delivery);
    }

    /// <summary>
    /// Updates an event's state and optionally its payload. The event's <see cref="CollabInboxEvent.Seq"/> is its
    /// creation order, not a revision, so state changes do not advance it. Call with <see cref="Gate"/> held.
    /// </summary>
    public bool TrySetEventState(string eventId, string state, string? payload = null)
    {
        var found = FindEvent(eventId);
        if (found is null) return false;
        found.ApplyState(state, payload);
        _dirtyVersion++;
        return true;
    }

    /// <summary>
    /// Events this owner may read after <paramref name="afterSeq"/>, oldest first. <see cref="Inbox"/> is kept sorted by
    /// <see cref="CollabInboxEvent.Seq"/> so a limited read never hides a lower sequence behind the cursor.
    /// When <paramref name="filterIds"/> is non-empty, only events matching a named thread or task id are returned.
    /// An uncommitted <c>reserving</c> event or a live publication-deferred receipt stops the page so readers never
    /// observe an unstable write or advance their cursor past it before its final receipt state settles.
    /// Call with <see cref="Gate"/> held.
    /// </summary>
    public List<CollabInboxEvent> ReadEventsAfter(
        string ownerItemId,
        long afterSeq,
        int limit,
        IReadOnlySet<string>? filterIds = null)
    {
        List<CollabInboxEvent> result = [];
        if (string.IsNullOrWhiteSpace(ownerItemId) || limit <= 0) return result;
        var filter = filterIds is { Count: > 0 } ? filterIds : null;
        foreach (var e in Inbox)
        {
            if (e.Seq > afterSeq && string.Equals(e.OwnerItemId, ownerItemId, StringComparison.Ordinal))
            {
                if (filter is not null
                    && !(e.ThreadId is { } threadId && filter.Contains(threadId))
                    && !(e.TaskId is { } taskId && filter.Contains(taskId)))
                {
                    continue;
                }
                if (string.Equals(e.State, "reserving", StringComparison.Ordinal)
                    || _publicationDeferredEventIds.Contains(e.EventId))
                {
                    break;
                }
                result.Add(e);
                if (result.Count >= limit) break;
            }
        }
        return result;
    }

    /// <summary>
    /// A saved "reserving" report survived a write, so the reservation is durable even if the process died before its
    /// caller could mark it recorded. Treat it as recorded; it is never re-sent.
    /// </summary>
    public int MarkReservedReportsRecorded()
    {
        var changed = 0;
        foreach (var e in Inbox)
        {
            if (string.Equals(e.State, "reserving", StringComparison.Ordinal))
            {
                e.ApplyState("recorded");
                changed++;
            }
        }
        if (changed > 0) _dirtyVersion++;
        return changed;
    }

    /// <summary>
    /// Marks events that were durably recorded as being dispatched but never reached a confirmed outcome as
    /// <c>ambiguous</c>. No prompt is replayed; a retried call must not send a second wake.
    /// </summary>
    public int MarkUnconfirmedDispatchesAmbiguous()
    {
        var changed = 0;
        foreach (var e in Inbox)
        {
            if (string.Equals(e.State, "dispatching", StringComparison.Ordinal))
            {
                e.ApplyState("ambiguous");
                changed++;
            }
        }
        if (changed > 0) _dirtyVersion++;
        return changed;
    }

    /* ---------- pending turn expectations & wakeups (hold Gate) ---------- */

    public void EnqueuePending(string targetItemId, PendingExpectation expectation)
    {
        if (!Pending.TryGetValue(targetItemId, out var list))
        {
            list = [];
            Pending[targetItemId] = list;
        }
        list.Add(expectation);
    }

    public bool HasPendingReference(string targetItemId, PendingExpectation exact) =>
        Pending.TryGetValue(targetItemId, out var list)
        && list.Any(p => ReferenceEquals(p, exact) && !p.SettledExplicitly);

    public PendingExpectation? FindPendingForDelivery(string targetItemId, string? threadId, string? taskId, string? deliveryId)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0) return null;
        var idx = FindMatchingPendingIndex(list, threadId, taskId, deliveryId, unsettledOnly: true);
        return idx >= 0 ? list[idx] : null;
    }

    public long GetLatestAcceptedDeliverySeq(string targetItemId, string? threadId) =>
        !string.IsNullOrWhiteSpace(threadId)
            ? _latestAcceptedSeqByTargetThread.GetValueOrDefault((targetItemId, threadId))
            : 0;

    public bool HasNewerAcceptedDelivery(string targetItemId, string? threadId, long acceptedSeq) =>
        !string.IsNullOrWhiteSpace(threadId)
        && _latestAcceptedSeqByTargetThread.TryGetValue((targetItemId, threadId), out var latestSeq)
        && latestSeq > acceptedSeq;

    public bool HasNewerDispatchedDelivery(string targetItemId, string? threadId, long acceptedSeq) =>
        !string.IsNullOrWhiteSpace(threadId)
        && _latestDispatchedSeqByTargetThread.TryGetValue((targetItemId, threadId), out var latestSeq)
        && latestSeq > acceptedSeq;

    public bool HasNewerAcceptedDelivery(string targetItemId, string threadId, PendingExpectation abandoned) =>
        HasNewerAcceptedDelivery(targetItemId, threadId, abandoned.AcceptedSeq);

    public bool HasNewerAcceptedPendingOnDifferentBridge(string targetItemId, string? threadId, PendingExpectation completed)
    {
        if (string.IsNullOrWhiteSpace(threadId)
            || !Pending.TryGetValue(targetItemId, out var list)
            || list.Count == 0)
        {
            return false;
        }
        return list.Any(other =>
            !ReferenceEquals(other, completed)
            && !other.SettledExplicitly
            && other.Accepted
            && string.Equals(other.ThreadId, threadId, StringComparison.Ordinal)
            && other.AcceptedSeq > completed.AcceptedSeq
            && other.BridgeOwner is not null
            && !ReferenceEquals(other.BridgeOwner, completed.BridgeOwner));
    }

    public string? FindDispatchedPendingDeliveryId(
        string targetItemId,
        string? threadId,
        string? taskId,
        IReadOnlySet<string> candidateDeliveryIds)
    {
        if (candidateDeliveryIds.Count == 0
            || (string.IsNullOrWhiteSpace(threadId) && string.IsNullOrWhiteSpace(taskId))
            || !Pending.TryGetValue(targetItemId, out var list)
            || list.Count == 0)
        {
            return null;
        }
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);
        foreach (var p in list)
        {
            if (!p.Dispatched
                || p.SettledExplicitly
                || string.IsNullOrWhiteSpace(p.DeliveryId)
                || !candidateDeliveryIds.Contains(p.DeliveryId))
            {
                continue;
            }
            if (hasTask && !string.Equals(p.TaskId, taskId, StringComparison.Ordinal)) continue;
            if (hasThread && !string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)) continue;
            return p.DeliveryId;
        }
        return null;
    }

    public void UpdatePendingBridgeOwner(string targetItemId, string? deliveryId, object newBridgeOwner)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !Pending.TryGetValue(targetItemId, out var list)) return;
        foreach (var p in list)
        {
            if (string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal))
            {
                p.BridgeOwner = newBridgeOwner;
            }
        }
    }

    public bool HasActiveWakeupByDeliveryId(string recipientItemId, string? deliveryId) =>
        !string.IsNullOrWhiteSpace(deliveryId)
        && ActiveWakeups.TryGetValue(recipientItemId, out var list)
        && list.Any(w => !w.Revoked && string.Equals(w.DeliveryId, deliveryId, StringComparison.Ordinal));

    public bool TryDiscardUnacceptedPendingByDeliveryId(string targetItemId, string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !Pending.TryGetValue(targetItemId, out var list) || list.Count == 0)
        {
            return false;
        }
        var idx = list.FindIndex(p => string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal));
        if (idx < 0 || list[idx].Accepted || list[idx].Dispatched || list[idx].SettledExplicitly)
        {
            return false;
        }
        list.RemoveAt(idx);
        PrunePending(targetItemId, list);
        RemoveActiveWakeupByDeliveryId(targetItemId, deliveryId);
        return true;
    }

    public bool HasActivePendingDelivery(string targetItemId, string? deliveryId, string? threadId, string? taskId)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0) return false;
        if (!string.IsNullOrWhiteSpace(deliveryId))
        {
            return list.Any(p => !p.SettledExplicitly && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal));
        }
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);
        if (hasThread && hasTask)
        {
            return list.Any(p =>
                !p.SettledExplicitly
                && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
                && string.Equals(p.TaskId, taskId, StringComparison.Ordinal));
        }
        if (hasTask) return list.Any(p => !p.SettledExplicitly && string.Equals(p.TaskId, taskId, StringComparison.Ordinal));
        if (hasThread) return list.Any(p => !p.SettledExplicitly && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
        return false;
    }

    public void AddActiveWakeup(string recipientItemId, QueuedWakeup wakeup)
    {
        if (!ActiveWakeups.TryGetValue(recipientItemId, out var list))
        {
            list = [];
            ActiveWakeups[recipientItemId] = list;
        }
        list.Add(wakeup);
    }

    public void RemoveActiveWakeup(string recipientItemId, QueuedWakeup exact)
    {
        exact.Revoked = true;
        RetireActiveWakeup(recipientItemId, exact);
    }

    public void RetireActiveWakeup(string recipientItemId, QueuedWakeup exact)
    {
        if (!ActiveWakeups.TryGetValue(recipientItemId, out var list)) return;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], exact))
            {
                list.RemoveAt(i);
                break;
            }
        }
        if (list.Count == 0) ActiveWakeups.Remove(recipientItemId);
    }

    public void MarkWakeupManagedLifetime(string recipientItemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !ActiveWakeups.TryGetValue(recipientItemId, out var list)) return;
        foreach (var w in list)
        {
            if (string.Equals(w.DeliveryId, deliveryId, StringComparison.Ordinal))
            {
                w.ManagedLifetime = true;
            }
        }
    }

    public void RemoveActiveWakeupByDeliveryId(string recipientItemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !ActiveWakeups.TryGetValue(recipientItemId, out var list)) return;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (string.Equals(list[i].DeliveryId, deliveryId, StringComparison.Ordinal))
            {
                list[i].Revoked = true;
                list.RemoveAt(i);
            }
        }
        if (list.Count == 0) ActiveWakeups.Remove(recipientItemId);
    }

    public bool IsDeliveryDispatched(string recipientItemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return false;
        if (ActiveWakeups.TryGetValue(recipientItemId, out var wakeups)
            && wakeups.Any(w => w.Dispatched && string.Equals(w.DeliveryId, deliveryId, StringComparison.Ordinal)))
        {
            return true;
        }
        if (Pending.TryGetValue(recipientItemId, out var pendingList)
            && pendingList.Any(p => p.Dispatched && !p.SettledExplicitly && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)))
        {
            return true;
        }
        return false;
    }

    public void MarkDeliveryDispatched(string recipientItemId, string? deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)) return;
        if (ActiveWakeups.TryGetValue(recipientItemId, out var wakeups))
        {
            foreach (var w in wakeups)
            {
                if (string.Equals(w.DeliveryId, deliveryId, StringComparison.Ordinal)) w.Dispatched = true;
            }
        }
        if (Pending.TryGetValue(recipientItemId, out var pendingList))
        {
            foreach (var p in pendingList)
            {
                if (string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal))
                {
                    p.Dispatched = true;
                    if (p.Accepted) RecordDispatchedDelivery(recipientItemId, p.ThreadId, p.AcceptedSeq);
                }
            }
        }
    }

    public long GetSessionEpoch(string itemId) => _sessionEpoch.GetValueOrDefault(itemId);

    public bool IsWakeupReadConsumed(string recipientItemId, QueuedWakeup wakeup)
    {
        if (wakeup.Dispatched || !_readObservedSeq.TryGetValue(recipientItemId, out var observed))
        {
            return false;
        }
        if (observed.TryGetValue(wakeup.ThreadId, out var obsThreadSeq) && wakeup.ReplySeq <= obsThreadSeq)
        {
            return true;
        }
        return wakeup.MatchingTasks.Count > 0
            && wakeup.MatchingTasks.All(t => observed.TryGetValue(t.TaskId, out var obsTaskSeq) && t.Seq <= obsTaskSeq);
    }

    public List<(string ThreadId, string DeliveryId)> ConsumeWakeupsAtOrBelow(
        string recipientItemId,
        IReadOnlyDictionary<string, long> observedThreadSeqs,
        IReadOnlyDictionary<string, long> observedTaskSeqs,
        string? activeDeliveryId = null)
    {
        if (observedThreadSeqs.Count > 0 || observedTaskSeqs.Count > 0)
        {
            if (!_readObservedSeq.TryGetValue(recipientItemId, out var observed))
            {
                observed = new Dictionary<string, long>(StringComparer.Ordinal);
                _readObservedSeq[recipientItemId] = observed;
            }
            foreach (var (tid, seq) in observedThreadSeqs)
            {
                if (seq > observed.GetValueOrDefault(tid)) observed[tid] = seq;
            }
            foreach (var (taskId, seq) in observedTaskSeqs)
            {
                if (seq > observed.GetValueOrDefault(taskId)) observed[taskId] = seq;
            }
        }

        List<(string ThreadId, string DeliveryId)> consumed = [];
        HashSet<string>? consumedDeliveryIds = null;

        if (ActiveWakeups.TryGetValue(recipientItemId, out var wakeups))
        {
            for (var i = wakeups.Count - 1; i >= 0; i--)
            {
                var w = wakeups[i];
                if (w.Dispatched
                    || (!string.IsNullOrWhiteSpace(activeDeliveryId)
                        && string.Equals(w.DeliveryId, activeDeliveryId, StringComparison.Ordinal)))
                {
                    continue;
                }
                var coveredByThread = observedThreadSeqs.TryGetValue(w.ThreadId, out var obsThreadSeq)
                    && w.ReplySeq <= obsThreadSeq;
                var coveredByTasks = w.MatchingTasks.Count > 0
                    && w.MatchingTasks.All(t => observedTaskSeqs.TryGetValue(t.TaskId, out var obsTaskSeq) && t.Seq <= obsTaskSeq);
                if (!coveredByThread && !coveredByTasks) continue;

                w.Revoked = true;
                wakeups.RemoveAt(i);
                consumed.Add((w.ThreadId, w.DeliveryId));
                (consumedDeliveryIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(w.DeliveryId);
            }
            if (wakeups.Count == 0) ActiveWakeups.Remove(recipientItemId);
        }

        if (Pending.TryGetValue(recipientItemId, out var pendingList))
        {
            for (var i = pendingList.Count - 1; i >= 0; i--)
            {
                var p = pendingList[i];
                if (p.SettledExplicitly || p.Dispatched || p.WakeupSeq is not { } wSeq) continue;
                if (!string.IsNullOrWhiteSpace(activeDeliveryId)
                    && string.Equals(p.DeliveryId, activeDeliveryId, StringComparison.Ordinal))
                {
                    continue;
                }
                var matchedByDelivery = consumedDeliveryIds is not null
                    && !string.IsNullOrWhiteSpace(p.DeliveryId)
                    && consumedDeliveryIds.Contains(p.DeliveryId);
                var matchedByThreadSeq = p.ThreadId is { } tid
                    && observedThreadSeqs.TryGetValue(tid, out var obsSeq)
                    && wSeq <= obsSeq;
                if (matchedByDelivery || matchedByThreadSeq)
                {
                    pendingList.RemoveAt(i);
                }
            }
            PrunePending(recipientItemId, pendingList);
        }

        consumed.Reverse();
        return consumed;
    }

    public void RemovePending(string targetItemId, PendingExpectation exact)
    {
        if (!Pending.TryGetValue(targetItemId, out var list)) return;
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(list[i], exact))
            {
                list.RemoveAt(i);
                break;
            }
        }
        PrunePending(targetItemId, list);
    }

    public PendingExpectation? FindPendingForExplicitSettlement(string targetItemId, string threadId, string? deliveryId = null)
    {
        if (!Pending.TryGetValue(targetItemId, out var list)) return null;
        var idx = -1;
        if (!string.IsNullOrWhiteSpace(deliveryId))
        {
            idx = list.FindIndex(p =>
                !p.SettledExplicitly
                && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)
                && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
        }
        if (idx < 0)
        {
            idx = list.FindIndex(p => !p.SettledExplicitly && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
        }
        return idx >= 0 ? list[idx] : null;
    }

    /// <summary>The exact open delivery on this thread, or null. Unlike the settlement fallback, it never substitutes another turn.</summary>
    public PendingExpectation? FindPendingByDelivery(string targetItemId, string threadId, string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !Pending.TryGetValue(targetItemId, out var list)) return null;
        return list.FirstOrDefault(p =>
            !p.SettledExplicitly
            && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)
            && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
    }

    /// <summary>A delivery already settled by an intermediate report, kept only for same-turn routing.</summary>
    public PendingExpectation? FindSettledPendingByDelivery(string targetItemId, string threadId, string deliveryId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId) || !Pending.TryGetValue(targetItemId, out var list)) return null;
        return list.FirstOrDefault(p =>
            p.SettledExplicitly
            && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)
            && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
    }

    /// <summary>A task-backed pending first, then a thread-only follow-up from the same caller on this thread.</summary>
    public PendingExpectation? FindPendingForTaskOrCaller(string targetItemId, string threadId, string? taskId, string? callerItemId)
    {
        if (!Pending.TryGetValue(targetItemId, out var list)) return null;
        var taskPending = list.FirstOrDefault(p =>
            !p.SettledExplicitly
            && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(taskId)
            && string.Equals(p.TaskId, taskId, StringComparison.Ordinal));
        if (taskPending is not null) return taskPending;
        return list.FirstOrDefault(p =>
            !p.SettledExplicitly
            && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
            && string.IsNullOrWhiteSpace(p.TaskId)
            && !string.IsNullOrWhiteSpace(callerItemId)
            && string.Equals(p.CallerItemId, callerItemId, StringComparison.Ordinal));
    }

    /// <summary>An unsettled pending whose task is one of the running tasks on this thread.</summary>
    public PendingExpectation? FindPendingForRunningTasks(string targetItemId, string threadId, IReadOnlySet<string> taskIds)
    {
        if (taskIds.Count == 0 || !Pending.TryGetValue(targetItemId, out var list)) return null;
        return list.FirstOrDefault(p =>
            !p.SettledExplicitly
            && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)
            && p.TaskId is { Length: > 0 } tid
            && taskIds.Contains(tid));
    }

    public PendingExpectation? MarkPendingDeferred(string targetItemId, string? threadId, string? taskId, string? deliveryId = null)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0) return null;
        var idx = FindMatchingPendingIndex(list, threadId, taskId, deliveryId, unsettledOnly: true);
        if (idx < 0) return null;
        var matched = list[idx];
        matched.Deferred = true;
        return matched;
    }

    public PendingExpectation? TakePendingForTurn(string targetItemId, string? threadId, string? taskId, bool hasTurnIdentity, string? deliveryId = null)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0)
        {
            if (hasTurnIdentity && !string.IsNullOrWhiteSpace(deliveryId))
            {
                RemoveActiveWakeupByDeliveryId(targetItemId, deliveryId);
            }
            return null;
        }

        if (!hasTurnIdentity)
        {
            var idxUncorrelated = list.FindIndex(p => !p.Deferred);
            if (idxUncorrelated < 0) return null;
            var head = list[idxUncorrelated];
            list.RemoveAt(idxUncorrelated);
            PrunePending(targetItemId, list);
            RemoveActiveWakeupByDeliveryId(targetItemId, head.DeliveryId);
            return head.SettledExplicitly ? null : head;
        }

        var hasDelivery = !string.IsNullOrWhiteSpace(deliveryId);
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);
        if (!hasDelivery && !hasThread && !hasTask) return null;

        var idx = FindMatchingPendingIndex(list, threadId, taskId, deliveryId, unsettledOnly: false);
        if (idx < 0)
        {
            if (hasDelivery) RemoveActiveWakeupByDeliveryId(targetItemId, deliveryId);
            return null;
        }

        var matched = list[idx];
        list.RemoveAt(idx);
        PrunePending(targetItemId, list);
        RemoveActiveWakeupByDeliveryId(targetItemId, matched.DeliveryId ?? deliveryId);
        return matched.SettledExplicitly ? null : matched;
    }

    public bool SetPendingOwnerLink(string targetItemId, string deliveryId, string ownerLinkId)
    {
        if (string.IsNullOrWhiteSpace(deliveryId)
            || string.IsNullOrWhiteSpace(ownerLinkId)
            || !Pending.TryGetValue(targetItemId, out var pendingList))
        {
            return false;
        }
        var matched = false;
        foreach (var p in pendingList)
        {
            if (!p.SettledExplicitly && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal))
            {
                p.OwningTerminalLinkId = ownerLinkId;
                matched = true;
            }
        }
        return matched;
    }

    public List<PendingExpectation> TakeAllPending(
        string targetItemId,
        IReadOnlySet<string>? onlyDeliveryIds = null,
        IReadOnlySet<string>? onlyOwnerLinkIds = null,
        List<string>? removedDeliveryIds = null)
    {
        if (onlyDeliveryIds is null && onlyOwnerLinkIds is null)
        {
            _sessionEpoch[targetItemId] = _sessionEpoch.GetValueOrDefault(targetItemId) + 1;
            if (ActiveWakeups.Remove(targetItemId, out var wakeups))
            {
                foreach (var w in wakeups)
                {
                    w.Revoked = true;
                    if (!string.IsNullOrWhiteSpace(w.DeliveryId)) removedDeliveryIds?.Add(w.DeliveryId);
                }
            }
            if (!Pending.Remove(targetItemId, out var list)) return [];
            List<PendingExpectation> result = [];
            foreach (var p in list)
            {
                if (!string.IsNullOrWhiteSpace(p.DeliveryId)) removedDeliveryIds?.Add(p.DeliveryId);
                if (!p.SettledExplicitly) result.Add(p);
            }
            return result;
        }
        if (onlyDeliveryIds is not null)
        {
            foreach (var deliveryId in onlyDeliveryIds)
            {
                RemoveActiveWakeupByDeliveryId(targetItemId, deliveryId);
                if (!string.IsNullOrWhiteSpace(deliveryId)) removedDeliveryIds?.Add(deliveryId);
            }
        }
        if (!Pending.TryGetValue(targetItemId, out var pendingList) || pendingList.Count == 0)
        {
            return [];
        }
        List<PendingExpectation> taken = [];
        for (var i = pendingList.Count - 1; i >= 0; i--)
        {
            var p = pendingList[i];
            var matchesOwnerLink = onlyOwnerLinkIds is not null
                && !string.IsNullOrWhiteSpace(p.OwningTerminalLinkId)
                && onlyOwnerLinkIds.Contains(p.OwningTerminalLinkId);
            var matchesDelivery = onlyDeliveryIds is not null
                && !string.IsNullOrWhiteSpace(p.DeliveryId)
                && onlyDeliveryIds.Contains(p.DeliveryId);
            if (!matchesOwnerLink && !matchesDelivery)
            {
                continue;
            }
            pendingList.RemoveAt(i);
            RemoveActiveWakeupByDeliveryId(targetItemId, p.DeliveryId);
            if (!string.IsNullOrWhiteSpace(p.DeliveryId)) removedDeliveryIds?.Add(p.DeliveryId);
            if (!p.SettledExplicitly)
            {
                taken.Add(p);
            }
        }
        PrunePending(targetItemId, pendingList);
        taken.Reverse();
        return taken;
    }

    public (bool WasPending, bool WasHead, bool HasEarlierPending, bool WasDeferred, string? RemovedDeliveryId, List<string> RemovedDeliveryIds) RemovePendingForTask(
        string targetItemId,
        string? threadId,
        string? taskId)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0)
        {
            return (false, false, false, false, null, []);
        }

        // Use the exact same cancel predicate for firstIdx and removal so taskless follow-ups on the thread match consistently.
        var firstIdx = list.FindIndex(p => !p.SettledExplicitly && MatchesPendingForCancel(p, threadId, taskId));
        if (firstIdx < 0)
        {
            return (false, false, list.Any(p => !p.SettledExplicitly && !p.Deferred), false, null, []);
        }

        var hasEarlier = false;
        for (var i = 0; i < firstIdx; i++)
        {
            if (!list[i].SettledExplicitly && !list[i].Deferred)
            {
                hasEarlier = true;
                break;
            }
        }

        string? singleDeliveryId = null;
        var removedCount = 0;
        var anyNonDeferred = false;
        List<string> removedDeliveryIds = [];
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].SettledExplicitly && MatchesPendingForCancel(list[i], threadId, taskId))
            {
                var delId = list[i].DeliveryId;
                singleDeliveryId = removedCount == 0 ? delId : null;
                removedCount++;
                if (!string.IsNullOrWhiteSpace(delId)) removedDeliveryIds.Add(delId);
                if (!list[i].Deferred) anyNonDeferred = true;
                list.RemoveAt(i);
                RemoveActiveWakeupByDeliveryId(targetItemId, delId);
            }
        }
        var wasDeferred = removedCount > 0 && !anyNonDeferred;
        var wasHead = !wasDeferred && !hasEarlier;
        removedDeliveryIds.Reverse();
        PrunePending(targetItemId, list);
        return (true, wasHead, hasEarlier, wasDeferred, singleDeliveryId, removedDeliveryIds);
    }

    /// <summary>Removes any remaining unsettled pending expectations explicitly bound to a finished task without touching tombstones or other callers.</summary>
    public void RemovePendingByTaskId(string targetItemId, string taskId, List<string>? removedDeliveryIds = null, bool onlyDeferred = false)
    {
        if (string.IsNullOrWhiteSpace(taskId) || !Pending.TryGetValue(targetItemId, out var list) || list.Count == 0)
        {
            return;
        }
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (!list[i].SettledExplicitly && string.Equals(list[i].TaskId, taskId, StringComparison.Ordinal)
                && (!onlyDeferred || list[i].Deferred))
            {
                var delId = list[i].DeliveryId;
                if (!string.IsNullOrWhiteSpace(delId)) removedDeliveryIds?.Add(delId);
                list.RemoveAt(i);
                RemoveActiveWakeupByDeliveryId(targetItemId, delId);
            }
        }
        PrunePending(targetItemId, list);
    }

    public bool HasUnsettledPendingFor(string targetItemId, string? threadId, string? taskId)
    {
        if (!Pending.TryGetValue(targetItemId, out var list) || list.Count == 0)
        {
            return false;
        }
        return list.Any(p => !p.SettledExplicitly && MatchesPendingForCancel(p, threadId, taskId));
    }

    private static bool MatchesPendingForCancel(PendingExpectation pending, string? threadId, string? taskId)
    {
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);
        if (hasThread && hasTask)
        {
            return (pending.TaskId is null || string.Equals(pending.TaskId, taskId, StringComparison.Ordinal))
                && string.Equals(pending.ThreadId, threadId, StringComparison.Ordinal);
        }
        if (hasTask) return string.Equals(pending.TaskId, taskId, StringComparison.Ordinal);
        if (hasThread) return string.Equals(pending.ThreadId, threadId, StringComparison.Ordinal);
        return false;
    }

    private static int FindMatchingPendingIndex(
        List<PendingExpectation> list,
        string? threadId,
        string? taskId,
        string? deliveryId = null,
        bool unsettledOnly = false)
    {
        var hasDelivery = !string.IsNullOrWhiteSpace(deliveryId);
        var hasThread = !string.IsNullOrWhiteSpace(threadId);
        var hasTask = !string.IsNullOrWhiteSpace(taskId);

        if (hasDelivery)
        {
            return list.FindIndex(p =>
                (!unsettledOnly || !p.SettledExplicitly)
                && string.Equals(p.DeliveryId, deliveryId, StringComparison.Ordinal)
                && (!hasTask || p.TaskId is null || string.Equals(p.TaskId, taskId, StringComparison.Ordinal))
                && (!hasThread || p.ThreadId is null || string.Equals(p.ThreadId, threadId, StringComparison.Ordinal)));
        }

        if (hasThread && hasTask)
        {
            var exact = list.FindIndex(p =>
                (!unsettledOnly || !p.SettledExplicitly)
                && string.Equals(p.TaskId, taskId, StringComparison.Ordinal)
                && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
            if (exact >= 0) return exact;
            // Allow matching a taskless follow-up on the same thread when no task-specific entry matched.
            return list.FindIndex(p =>
                (!unsettledOnly || !p.SettledExplicitly)
                && p.TaskId is null
                && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
        }
        if (hasTask)
        {
            var byTask = list.FindIndex(p =>
                (!unsettledOnly || !p.SettledExplicitly)
                && string.Equals(p.TaskId, taskId, StringComparison.Ordinal));
            if (byTask >= 0) return byTask;
        }
        if (hasThread)
        {
            var byThread = list.FindIndex(p =>
                (!unsettledOnly || !p.SettledExplicitly)
                && string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
            if (byThread >= 0) return byThread;
        }
        return -1;
    }

    private void PrunePending(string targetItemId, List<PendingExpectation> list)
    {
        if (list.Count == 0) Pending.Remove(targetItemId);
    }

    /* ---------- waiters (any thread) ---------- */

    public bool IsReplyConsumed(string callerItemId, string threadId, long replySeq, IReadOnlyList<(string TaskId, long Seq)> matchingTasks)
    {
        if (!Seen.TryGetValue(callerItemId, out var seen)) return false;
        if (seen.GetValueOrDefault(threadId) >= replySeq) return true;
        return matchingTasks.Count > 0 && matchingTasks.All(t => seen.GetValueOrDefault(t.TaskId) >= t.Seq);
    }

    public List<EventWaiter> SignalWaiters(string? threadId = null, IReadOnlyCollection<string>? taskIds = null)
    {
        var hasFilter = !string.IsNullOrEmpty(threadId) || (taskIds is { Count: > 0 });
        List<EventWaiter> copy;
        lock (Gate)
        {
            if (Waiters.Count == 0) return [];
            if (!hasFilter)
            {
                copy = [.. Waiters];
            }
            else
            {
                copy = [];
                var resolvedThreadId = threadId ?? "";
                var resolvedTasks = taskIds ?? [];
                for (var i = 0; i < Waiters.Count; i++)
                {
                    var w = Waiters[i];
                    if (w.IsCancelled) continue;
                    if (w.Matches(resolvedThreadId, resolvedTasks))
                    {
                        copy.Add(w);
                    }
                }
                if (copy.Count == 0) return [];
            }
        }
        List<EventWaiter> signaled = [];
        foreach (var w in copy)
        {
            if (w.IsCancelled) continue;
            if ((w.Tcs.TrySetResult(true) || w.Tcs.Task.IsCompletedSuccessfully) && !w.IsCancelled)
            {
                signaled.Add(w);
            }
        }
        return signaled;
    }

    /* ---------- persistence ---------- */

    public void SchedulePersist()
    {
        if (_store is null) return;
        lock (Gate)
        {
            if (_disposed || _preserveStoreDocument || _dirtyVersion <= _persistedVersion) return;
            if (_consecutivePersistFailures > 0)
            {
                if (_dirtyVersion <= _failedRetryVersion) return;
                _consecutivePersistFailures = 0;
                _failedRetryVersion = 0;
            }
            ArmTimerLocked(PersistDebounceMs);
        }
    }

    /// <summary>Writes dirty state synchronously. Returns false when the store rejected the write.</summary>
    public bool Flush() => FlushCore(isDisposing: false, requiredBatchId: null);

    /// <summary>
    /// Writes dirty state synchronously only if <paramref name="batchId"/> is included in the candidate snapshot.
    /// Returns false without overwriting the previously persisted store document if retention would omit it or the store rejects the write.
    /// </summary>
    public bool FlushBatch(string batchId) => FlushCore(isDisposing: false, requiredBatchId: batchId);

    /// <summary>
    /// Atomically stages a batch transition under <see cref="Gate"/> while holding <see cref="_persistGate"/> so no
    /// concurrent or background flush can observe or persist the staged transition (or a coupled keyed-report dispatch
    /// marker) before it either saves with <paramref name="batchId"/> included in the snapshot or rolls back under
    /// <see cref="Gate"/>. Slow JSON serialization and store I/O run outside <see cref="Gate"/>.
    /// </summary>
    public bool TryCommitBatchTransition(
        string batchId,
        Func<bool> stageLocked,
        Action rollbackLocked,
        Action? onCommittedLocked,
        out bool staged)
    {
        staged = false;
        lock (_persistGate)
        {
            CollabLedgerDocument doc;
            long snapshotVersion;
            HashSet<string> snapshotBatchIds;
            lock (Gate)
            {
                if (!stageLocked()) return true;
                staged = true;

                if (_store is null)
                {
                    onCommittedLocked?.Invoke();
                    return true;
                }
                if (_disposed || _preserveStoreDocument)
                {
                    rollbackLocked();
                    return false;
                }

                snapshotVersion = _dirtyVersion;
                PruneInMemoryIfOversizedLocked();
                doc = ToDocument();
                snapshotBatchIds = doc.Batches.Select(b => b.BatchId).ToHashSet(StringComparer.Ordinal);
                if (!snapshotBatchIds.Contains(batchId))
                {
                    rollbackLocked();
                    return false;
                }
            }

            // Serialize and save outside Gate so concurrent collab operations never stall behind I/O,
            // while _persistGate prevents any other flush from capturing the staged transition before commit or rollback.
            // Stream straight into the file like FlushCore does: a whole-ledger string plus its UTF-8 copy cost about three times the file per save.
            var saved = _store.Save(stream => JsonSerializer.Serialize(stream, doc, Json.CollabLedgerDocument));

            lock (Gate)
            {
                if (saved)
                {
                    RecordPersistSuccessLocked(snapshotVersion, snapshotBatchIds);
                    onCommittedLocked?.Invoke();
                    return true;
                }

                rollbackLocked();
                RecordPersistFailureLocked(snapshotVersion, isDisposing: false);
                return false;
            }
        }
    }

    private bool FlushCore(bool isDisposing, string? requiredBatchId = null)
    {
        if (_store is null) return true;
        lock (_persistGate)
        {
            CollabLedgerDocument doc;
            long snapshotVersion;
            HashSet<string> snapshotBatchIds;
            lock (Gate)
            {
                if (_disposed && !isDisposing) return false;
                if (_preserveStoreDocument) return false;
                if (_dirtyVersion <= _persistedVersion)
                {
                    _consecutivePersistFailures = 0;
                    _failedRetryVersion = 0;
                    if (!_disposed) _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                    return requiredBatchId is null || _persistedBatchIds.Contains(requiredBatchId);
                }
                snapshotVersion = _dirtyVersion;
                PruneInMemoryIfOversizedLocked();
                doc = ToDocument();
                snapshotBatchIds = doc.Batches.Select(b => b.BatchId).ToHashSet(StringComparer.Ordinal);
                if (requiredBatchId is not null && !snapshotBatchIds.Contains(requiredBatchId))
                {
                    return false;
                }
            }

            // Serialize outside Gate so concurrent collab operations never stall behind multi-megabyte JSON formatting, and
            // straight into the file: a whole-ledger string plus its UTF-8 copy cost about three times the file per save.
            var saved = _store.Save(stream => JsonSerializer.Serialize(stream, doc, Json.CollabLedgerDocument));

            lock (Gate)
            {
                if (saved)
                {
                    RecordPersistSuccessLocked(snapshotVersion, snapshotBatchIds);
                }
                else
                {
                    RecordPersistFailureLocked(snapshotVersion, isDisposing);
                }
            }

            return saved;
        }
    }

    private void RecordPersistSuccessLocked(long snapshotVersion, HashSet<string> snapshotBatchIds)
    {
        if (snapshotVersion > _persistedVersion) _persistedVersion = snapshotVersion;
        _persistedBatchIds = snapshotBatchIds;
        _consecutivePersistFailures = 0;
        _failedRetryVersion = 0;
        if (!_disposed && _dirtyVersion <= _persistedVersion)
        {
            _persistTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }
    }

    private void RecordPersistFailureLocked(long snapshotVersion, bool isDisposing)
    {
        if (_dirtyVersion > snapshotVersion)
        {
            _consecutivePersistFailures = 0;
            _failedRetryVersion = snapshotVersion;
            if (!_disposed && !isDisposing) ArmTimerLocked(PersistDebounceMs);
        }
        else
        {
            if (snapshotVersion > _failedRetryVersion)
            {
                _consecutivePersistFailures = 1;
                _failedRetryVersion = snapshotVersion;
            }
            else
            {
                _consecutivePersistFailures++;
            }
            if (!_disposed && !isDisposing && _consecutivePersistFailures <= MaxPersistRetries)
            {
                ArmTimerLocked(ComputeRetryDelayMs(_consecutivePersistFailures));
            }
        }
    }

    private void ArmTimerLocked(int dueTimeMs)
    {
        _persistTimer ??= new Timer(_ => FlushCore(isDisposing: false), null, Timeout.Infinite, Timeout.Infinite);
        _persistTimer.Change(dueTimeMs, Timeout.Infinite);
    }

    private static int ComputeRetryDelayMs(int failureCount)
    {
        var shift = Math.Clamp(failureCount - 1, 0, 10);
        var delay = (long)PersistRetryBaseMs << shift;
        return (int)Math.Min(delay, PersistRetryMaxMs);
    }

    public void Restore()
    {
        if (_store is null) return;
        var read = _store.Load();
        if (read.Status == CollabStateReadStatus.Unreadable)
        {
            lock (Gate) { _preserveStoreDocument = true; }
            return;
        }
        if (read.Status == CollabStateReadStatus.Missing) return;
        var text = read.Text ?? "";
        if (string.IsNullOrWhiteSpace(text))
        {
            // An existing empty or whitespace-only file is not a first run; never replace unreadable content.
            lock (Gate) { _preserveStoreDocument = true; }
            return;
        }

        try
        {
            using var json = JsonDocument.Parse(text);
            if (!TryReadSupportedDocument(json.RootElement, out var version))
            {
                lock (Gate)
                {
                    _preserveStoreDocument = true;
                    if (version > MaxReadableVersion) _futureVersionLoaded = true;
                }
                return;
            }
        }
        catch (JsonException)
        {
            lock (Gate) { _preserveStoreDocument = true; }
            return;
        }

        CollabLedgerDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize(text, Json.CollabLedgerDocument);
        }
        catch (JsonException)
        {
            lock (Gate) { _preserveStoreDocument = true; }
            return;
        }
        if (doc is null || doc.Version < 1 || doc.Version > MaxReadableVersion)
        {
            lock (Gate)
            {
                _preserveStoreDocument = true;
                if (doc is not null && doc.Version > MaxReadableVersion) _futureVersionLoaded = true;
            }
            return;
        }
        if (!TryComputeMaxEventSequence(doc.Inbox, out var maxEventSeq))
        {
            // Two events tied at long.MaxValue cannot both keep a positive paging cursor and be made distinct.
            lock (Gate) { _preserveStoreDocument = true; }
            return;
        }

        var recovered = 0;
        lock (Gate)
        {
            if (_preserveStoreDocument) return;
            _restoring = true;
            try
            {
                FromDocument(doc, maxEventSeq);
                _persistedBatchIds = Batches.Keys.ToHashSet(StringComparer.Ordinal);
            }
            finally
            {
                _restoring = false;
            }
            PruneInboxIfOversizedLocked();
            recovered = MarkReservedReportsRecorded();
            recovered += MarkUnconfirmedDispatchesAmbiguous();
        }
        if (recovered > 0) Flush();
        SchedulePersist();
    }

    /// <summary>
    /// Accepts v1 and the known published/C1 v2 shape when every object contains only fields this build can
    /// round-trip. A newer version or an unknown field is preserved byte-for-byte and all writes are refused.
    /// </summary>
    private static bool TryReadSupportedDocument(JsonElement root, out int version)
    {
        version = CollabLedgerDocument.CurrentVersion;
        if (root.ValueKind != JsonValueKind.Object) return false;
        if (root.TryGetProperty("version", out var versionNode))
        {
            if (versionNode.ValueKind != JsonValueKind.Number || !versionNode.TryGetInt32(out version)) return false;
        }
        if (version < 1 || version > MaxReadableVersion) return false;
        return HasOnlyKnownShape(root) && HasSafeValues(root);
    }

    private static bool HasOnlyKnownShape(JsonElement root)
    {
        if (!HasOnly(root, TopLevelFields)) return false;
        if (root.TryGetProperty("tasks", out var tasks) && !EveryObjectHasOnly(tasks, TaskFields)) return false;
        if (root.TryGetProperty("threads", out var threads) && !EveryObjectHasOnly(threads, ThreadFields, "messages", MessageFields)) return false;
        if (root.TryGetProperty("inbox", out var inbox) && inbox.ValueKind != JsonValueKind.Null
            && !EveryObjectHasOnly(inbox, EventFields))
        {
            return false;
        }
        if (root.TryGetProperty("idempotency", out var idempotency) && idempotency.ValueKind != JsonValueKind.Null
            && !EveryObjectHasOnly(idempotency, IdempotencyFields))
        {
            return false;
        }
        if (root.TryGetProperty("batches", out var batches) && !EveryBatchObjectHasOnly(batches))
        {
            return false;
        }
        return true;
    }

    private static bool EveryBatchObjectHasOnly(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !HasOnly(item, BatchFields)) return false;
            if (item.TryGetProperty("members", out var members)
                && !EveryObjectHasOnly(members, BatchMemberFields))
            {
                return false;
            }
            if (item.TryGetProperty("exceptional_rules", out var rules)
                && !EveryObjectHasOnly(rules, BatchRuleFields))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Values the ledger dereferences while importing must be present and of the right kind. This runs before any
    /// rows are applied, so a malformed supported-version document is preserved instead of throwing or half-loading.
    /// </summary>
    private static bool HasSafeValues(JsonElement root)
    {
        if (root.TryGetProperty("tasks", out var tasks) && !EveryObjectHasStrings(tasks, "task_id", "caller", "target", "agent"))
        {
            return false;
        }
        if (root.TryGetProperty("threads", out var threads))
        {
            if (threads.ValueKind != JsonValueKind.Array) return false;
            foreach (var thread in threads.EnumerateArray())
            {
                if (thread.ValueKind != JsonValueKind.Object) return false;
                if (!IsString(thread, "thread_id") || !IsString(thread, "initiator")) return false;
                if (thread.TryGetProperty("participants", out var participants))
                {
                    if (participants.ValueKind != JsonValueKind.Array) return false;
                    foreach (var participant in participants.EnumerateArray())
                    {
                        if (participant.ValueKind != JsonValueKind.String) return false;
                    }
                }
                if (!thread.TryGetProperty("messages", out var messages)) continue;
                if (messages.ValueKind != JsonValueKind.Array) return false;
                foreach (var message in messages.EnumerateArray())
                {
                    if (message.ValueKind != JsonValueKind.Object) return false;
                    if (!IsString(message, "id") || !IsString(message, "from")
                        || !IsString(message, "from_label") || !IsString(message, "text"))
                    {
                        return false;
                    }
                    if (message.TryGetProperty("round", out var round) && round.ValueKind != JsonValueKind.Number) return false;
                    if (message.TryGetProperty("user", out var user)
                        && user.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        return false;
                    }
                }
            }
        }
        if (root.TryGetProperty("seen", out var seen))
        {
            if (seen.ValueKind != JsonValueKind.Object) return false;
            foreach (var caller in seen.EnumerateObject())
            {
                if (caller.Value.ValueKind != JsonValueKind.Object) return false;
                foreach (var entry in caller.Value.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt64(out _)) return false;
                }
            }
        }
        if (root.TryGetProperty("batches", out var batches) && !HasSafeBatchValues(batches))
        {
            return false;
        }
        return true;
    }

    private static bool HasSafeBatchValues(JsonElement batches)
    {
        if (batches.ValueKind != JsonValueKind.Array) return false;
        var batchIds = new HashSet<string>(StringComparer.Ordinal);
        var memberTaskIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var batch in batches.EnumerateArray())
        {
            if (!IsNonBlankString(batch, "batch_id") || !IsNonBlankString(batch, "caller")) return false;
            var batchId = batch.GetProperty("batch_id").GetString()!;
            if (!batchIds.Add(batchId)) return false;
            if (!IsOptionalString(batch, "title", allowNull: false)
                || !IsOptionalEnumValue(batch, "join_policy", BatchJoinPolicyKeys)
                || !IsOptionalEnumValue(batch, "wake_policy", BatchWakePolicyKeys)
                || !IsOptionalEnumValue(batch, "state", BatchStateKeys)
                || !IsOptionalInt32(batch, "milestone_count", allowNull: true)
                || !IsOptionalDouble(batch, "milestone_ratio", allowNull: true)
                || !IsOptionalStringArray(batch, "milestone_tasks")
                || !IsOptionalString(batch, "milestone_stage", allowNull: true)
                || !IsOptionalInt32(batch, "expected_member_count", allowNull: false)
                || !IsOptionalDateTimeOffset(batch, "created")
                || !IsOptionalDateTimeOffset(batch, "sealed")
                || !IsOptionalDateTimeOffset(batch, "settled")
                || !IsOptionalBoolean(batch, "triggered")
                || !IsOptionalString(batch, "triggered_reason", allowNull: true)
                || !IsOptionalString(batch, "wake_delivery_id", allowNull: true)
                || !IsOptionalEnumValue(batch, "wake_delivery_state", BatchWakeDeliveryStateKeys)
                || !IsOptionalString(batch, "open_key", allowNull: true)
                || !IsOptionalString(batch, "seal_key", allowNull: true)
                || !IsOptionalStringArray(batch, "notified_exceptions")
                || !IsOptionalInt64(batch, "seq", allowNull: false)
                || !HasSafeBatchRules(batch)
                || !HasSafeBatchMembers(batch, memberTaskIds))
            {
                return false;
            }
            if (batch.TryGetProperty("expected_member_count", out var expected)
                && expected.ValueKind == JsonValueKind.Number
                && expected.TryGetInt32(out var expectedCount)
                && expectedCount < 0)
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasSafeBatchRules(JsonElement batch)
    {
        if (!batch.TryGetProperty("exceptional_rules", out var rules)) return true;
        if (rules.ValueKind != JsonValueKind.Array) return false;
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules.EnumerateArray())
        {
            if (!IsNonBlankString(rule, "on") || !IsNonBlankString(rule, "policy")) return false;
            var kind = rule.GetProperty("on").GetString()!;
            var policy = rule.GetProperty("policy").GetString()!;
            if (!BatchExceptionKindKeys.Contains(kind) || !BatchExceptionPolicyKeys.Contains(policy)) return false;
            if (!kinds.Add(kind)) return false;
        }
        return true;
    }

    private static bool HasSafeBatchMembers(JsonElement batch, HashSet<string> memberTaskIds)
    {
        if (!batch.TryGetProperty("members", out var members)) return true;
        if (members.ValueKind != JsonValueKind.Array) return false;
        foreach (var member in members.EnumerateArray())
        {
            if (!IsNonBlankString(member, "task_id") || !IsNonBlankString(member, "session_id")) return false;
            var taskId = member.GetProperty("task_id").GetString()!;
            if (!memberTaskIds.Add(taskId)) return false;
            if (!IsOptionalString(member, "thread_id", allowNull: true)
                || !IsOptionalString(member, "stage", allowNull: true)
                || !IsOptionalBoolean(member, "reported")
                || !IsOptionalBoolean(member, "tentative_reported")
                || !IsOptionalString(member, "report_status", allowNull: true)
                || !IsOptionalString(member, "report_text", allowNull: true)
                || !IsOptionalDateTimeOffset(member, "reported_at"))
            {
                return false;
            }
        }
        return true;
    }

    private static bool IsNonBlankString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var node)
        && node.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(node.GetString());

    private static bool IsOptionalString(JsonElement value, string property, bool allowNull)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        return node.ValueKind == JsonValueKind.String
            || (allowNull && node.ValueKind == JsonValueKind.Null);
    }

    private static bool IsOptionalEnumValue(JsonElement value, string property, HashSet<string> keys)
    {
        if (!value.TryGetProperty(property, out var node) || node.ValueKind == JsonValueKind.Null) return true;
        return node.ValueKind == JsonValueKind.String && keys.Contains(node.GetString()!);
    }

    private static bool IsOptionalStringArray(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        if (node.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return false;
        }
        return true;
    }

    private static bool IsOptionalInt32(JsonElement value, string property, bool allowNull)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        if (node.ValueKind == JsonValueKind.Null) return allowNull;
        return node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out _);
    }

    private static bool IsOptionalInt64(JsonElement value, string property, bool allowNull)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        if (node.ValueKind == JsonValueKind.Null) return allowNull;
        return node.ValueKind == JsonValueKind.Number && node.TryGetInt64(out _);
    }

    private static bool IsOptionalDouble(JsonElement value, string property, bool allowNull)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        if (node.ValueKind == JsonValueKind.Null) return allowNull;
        return node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out _);
    }

    private static bool IsOptionalBoolean(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var node)) return true;
        return node.ValueKind is JsonValueKind.True or JsonValueKind.False;
    }

    private static bool IsOptionalDateTimeOffset(JsonElement value, string property)
    {
        if (!value.TryGetProperty(property, out var node) || node.ValueKind == JsonValueKind.Null) return true;
        return node.ValueKind == JsonValueKind.String && node.TryGetDateTimeOffset(out _);
    }

    private static bool EveryObjectHasStrings(JsonElement value, params string[] required)
    {
        if (value.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !required.All(field => IsString(item, field))) return false;
        }
        return true;
    }

    private static bool IsString(JsonElement value, string property) =>
        value.TryGetProperty(property, out var node) && node.ValueKind == JsonValueKind.String;

    /// <summary>
    /// Every retained event must end with a distinct positive sequence so it can be paged. Ties are repaired by
    /// shifting; if the last positive sequence is already <see cref="long.MaxValue"/> there is no honest value
    /// left for another event, so the document is preserved instead of applying a wrapped sequence.
    /// </summary>
    private static bool TryComputeMaxEventSequence(IReadOnlyList<CollabEventDocument>? events, out long maxSeq)
    {
        maxSeq = 0;
        if (events is null) return true;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sequences = new List<(long Seq, string EventId)>();
        foreach (var e in events)
        {
            if (string.IsNullOrWhiteSpace(e.EventId) || string.IsNullOrWhiteSpace(e.Owner) || e.Seq <= 0) continue;
            if (!seen.Add(e.EventId)) continue;
            sequences.Add((e.Seq, e.EventId));
        }
        sequences.Sort(static (left, right) =>
        {
            var bySeq = left.Seq.CompareTo(right.Seq);
            return bySeq != 0 ? bySeq : string.CompareOrdinal(left.EventId, right.EventId);
        });
        long assigned = 0;
        foreach (var (seq, _) in sequences)
        {
            if (assigned == long.MaxValue) return false;
            assigned = Math.Max(seq, assigned + 1);
        }
        maxSeq = assigned;
        return true;
    }

    private static bool EveryObjectHasOnly(JsonElement value, HashSet<string> fields, string? nested = null, HashSet<string>? nestedFields = null)
    {
        if (value.ValueKind != JsonValueKind.Array) return false;
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !HasOnly(item, fields)) return false;
            if (nested is not null && item.TryGetProperty(nested, out var child)
                && !EveryObjectHasOnly(child, nestedFields ?? []))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasOnly(JsonElement value, HashSet<string> known)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (!known.Contains(property.Name)) return false;
        }
        return true;
    }

    private static readonly HashSet<string> TopLevelFields =
    [
        "version", "id_seq", "event_seq", "tasks", "threads", "seen", "inbox", "idempotency", "batches",
    ];

    private static readonly HashSet<string> BatchFields =
    [
        "batch_id", "caller", "title", "join_policy", "wake_policy", "state", "milestone_count",
        "milestone_ratio", "milestone_tasks", "milestone_stage", "exceptional_rules", "members",
        "expected_member_count", "created", "sealed", "settled", "triggered", "triggered_reason",
        "wake_delivery_id", "wake_delivery_state", "open_key", "seal_key", "notified_exceptions", "seq",
    ];

    private static readonly HashSet<string> BatchMemberFields =
    [
        "task_id", "session_id", "thread_id", "stage", "reported", "tentative_reported",
        "report_status", "report_text", "reported_at",
    ];

    private static readonly HashSet<string> BatchRuleFields =
    [
        "on", "policy",
    ];

    private static readonly HashSet<string> BatchJoinPolicyKeys = ["all", "any", "milestone", "manual"];
    private static readonly HashSet<string> BatchWakePolicyKeys = ["idle_only", "immediate", "none"];
    private static readonly HashSet<string> BatchWakeDeliveryStateKeys = ["delivered", "queued_for_idle", "failed", "skipped", "ambiguous"];
    private static readonly HashSet<string> BatchStateKeys = ["open", "sealed", "paused", "settled", "cancelled"];
    private static readonly HashSet<string> BatchExceptionKindKeys =
        ["error", "timeout", "process_exit", "approval_required", "disconnect", "retries_exhausted"];
    private static readonly HashSet<string> BatchExceptionPolicyKeys =
        ["record_only", "wake_immediately", "fail_fast_cancel_batch", "pause_for_human"];

    private static readonly HashSet<string> TaskFields =
    [
        "task_id", "caller", "target", "agent", "title", "goal", "isolation", "worktree_branch",
        "worktree_path", "thread_id", "status", "activity", "result", "reported_summary", "delivery_id",
        "result_delivery_id", "outcome", "exit_reason", "artifacts", "modified_files", "account_id",
        "created", "completed", "seq",
    ];

    private static readonly HashSet<string> ThreadFields =
    [
        "thread_id", "title", "initiator", "participants", "hops", "max_hops", "status", "updated",
        "seq", "messages",
    ];

    private static readonly HashSet<string> MessageFields =
    [
        "id", "from", "from_label", "from_agent", "to", "to_label", "round", "text", "status", "outcome",
        "summary", "artifacts", "modified_files", "delivery_id", "exit_reason", "user", "at",
    ];

    private static readonly HashSet<string> EventFields =
    [
        "event_id", "seq", "owner", "actor", "tool", "kind", "thread_id", "task_id", "delivery_id",
        "state", "payload", "at",
    ];

    private static readonly HashSet<string> IdempotencyFields =
    [
        "caller", "tool", "key", "event_id", "seq",
    ];

    private const int MaxInMemoryTasks = MaxPersistedTasks * 2;
    private const int MaxInMemoryThreads = MaxPersistedThreads * 2;

    /// <summary>
    /// Bounds long-running in-memory ledger growth by evicting the oldest finished tasks and inactive threads
    /// once counts exceed 2x the persistence cap, while keeping all active or pending records intact.
    /// </summary>
    private void PruneInMemoryIfOversizedLocked()
    {
        if (Tasks.Count > MaxInMemoryTasks)
        {
            var finished = Tasks.Values
                .Where(t => t.IsFinished)
                .OrderBy(t => t.CompletedAt ?? t.CreatedAt)
                .ToList();
            var toRemove = Math.Min(finished.Count, Tasks.Count - MaxPersistedTasks);
            for (var i = 0; i < toRemove; i++)
            {
                RemoveTask(finished[i].TaskId);
            }
        }

        if (Threads.Count > MaxInMemoryThreads)
        {
            var inactive = Threads.Values
                .Where(th => th.Status != CollabThreadStatus.Active)
                .OrderBy(th => th.UpdatedAt)
                .ToList();
            var toRemove = Math.Min(inactive.Count, Threads.Count - MaxPersistedThreads);
            for (var i = 0; i < toRemove; i++)
            {
                RemoveThread(inactive[i].ThreadId);
            }
        }

        PruneInboxIfOversizedLocked();
    }

    /// <summary>Bounds the in-memory inbox and drops idempotency keys whose event is no longer retained.</summary>
    private void PruneInboxIfOversizedLocked()
    {
        if (Inbox.Count <= MaxInMemoryEvents) return;
        var removeCount = Inbox.Count - MaxPersistedEvents;
        var removed = Inbox.GetRange(0, removeCount);
        Inbox.RemoveRange(0, removeCount);
        foreach (var e in removed) _eventById.Remove(e.EventId);

        if (_idempotency.Count > 0)
        {
            List<(string Caller, string Tool, string Key)> stale = [];
            foreach (var (key, eventId) in _idempotency)
            {
                if (!_eventById.ContainsKey(eventId)) stale.Add(key);
            }
            foreach (var key in stale) _idempotency.Remove(key);
        }
        _dirtyVersion++;
    }

    private CollabLedgerDocument ToDocument()
    {
        var cutoff = DateTimeOffset.UtcNow - PersistRetention;
        var tasks = Tasks.Values
            .Where(t => !t.IsFinished || (t.CompletedAt ?? t.CreatedAt) >= cutoff)
            .OrderByDescending(t => t.CreatedAt)
            .Take(MaxPersistedTasks)
            .ToList();
        var threads = Threads.Values
            .Where(t => t.UpdatedAt >= cutoff)
            .OrderByDescending(t => t.UpdatedAt)
            .Take(MaxPersistedThreads)
            .ToList();
        var kept = new HashSet<string>(tasks.Select(t => t.TaskId).Concat(threads.Select(t => t.ThreadId)), StringComparer.Ordinal);
        var inbox = Inbox
            .OrderByDescending(e => e.Seq)
            .Take(MaxPersistedEvents)
            .OrderBy(e => e.Seq)
            .ToList();
        var retainedEventIds = inbox.Select(e => e.EventId).ToHashSet(StringComparer.Ordinal);

        return new CollabLedgerDocument
        {
            IdSeq = Volatile.Read(ref _idSeq),
            EventSeq = _eventSeq,
            Tasks = [.. tasks.Select(t => new CollabTaskDocument
            {
                TaskId = t.TaskId,
                Caller = t.CallerItemId,
                Target = t.TargetItemId,
                Agent = t.TargetAgentId,
                Title = t.Title,
                Goal = t.Goal,
                Isolation = CollabCoordinator.IsolationToKey(t.Isolation),
                WorktreeBranch = t.WorktreeBranch,
                WorktreePath = t.WorktreePath,
                ThreadId = t.ThreadId,
                Status = t.Status.ToString(),
                Activity = t.LatestActivity,
                Result = t.ResultSummary,
                ReportedSummary = t.ReportedSummary,
                DeliveryId = t.DeliveryId,
                ResultDeliveryId = t.ResultDeliveryId,
                Outcome = t.Outcome,
                ExitReason = t.ExitReason,
                Artifacts = t.Artifacts.Count > 0 ? [.. t.Artifacts] : null,
                ModifiedFiles = t.ModifiedFiles.Count > 0 ? [.. t.ModifiedFiles] : null,
                AccountId = t.AccountId,
                Created = t.CreatedAt,
                Completed = t.CompletedAt,
                Seq = t.UpdatedSeq,
            })],
            Threads = [.. threads.Select(th => new CollabThreadDocument
            {
                ThreadId = th.ThreadId,
                Title = th.Title,
                Initiator = th.InitiatorItemId,
                Participants = [.. th.ParticipantItemIds],
                Hops = th.Hops,
                MaxHops = th.MaxHops,
                Status = th.StatusKey,
                Updated = th.UpdatedAt,
                Seq = th.UpdatedSeq,
                Messages = [.. th.Messages.Skip(Math.Max(0, th.Messages.Count - MaxPersistedMessagesPerThread)).Select(m => new CollabMessageDocument
                {
                    Id = m.MessageId,
                    From = m.FromItemId,
                    FromLabel = m.FromLabel,
                    FromAgent = m.FromAgentId,
                    To = m.ToItemId,
                    ToLabel = m.ToLabel,
                    Round = m.Round,
                    Text = m.Text,
                    Status = m.Status,
                    Outcome = m.Outcome,
                    Summary = m.Summary,
                    Artifacts = m.Artifacts.Count > 0 ? [.. m.Artifacts] : null,
                    ModifiedFiles = m.ModifiedFiles.Count > 0 ? [.. m.ModifiedFiles] : null,
                    DeliveryId = m.DeliveryId,
                    ExitReason = m.ExitReason,
                    User = m.IsUserInterjection,
                    At = m.Timestamp,
                })],
            })],
            Seen = Seen
                .Select(kv => (kv.Key, Entries: kv.Value.Where(e => kept.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal)))
                .Where(x => x.Entries.Count > 0)
                .ToDictionary(x => x.Key, x => x.Entries, StringComparer.Ordinal),
            Inbox = [.. inbox.Select(e => new CollabEventDocument
            {
                EventId = e.EventId,
                Seq = e.Seq,
                Owner = e.OwnerItemId,
                Actor = e.ActorItemId,
                Tool = e.Tool,
                Kind = e.Kind,
                ThreadId = e.ThreadId,
                TaskId = e.TaskId,
                DeliveryId = e.DeliveryId,
                State = e.State,
                Payload = e.Payload,
                At = e.At,
            })],
            Idempotency = [.. _idempotency
                .Select(kv => (kv.Key.Caller, kv.Key.Tool, kv.Key.Key, EventId: kv.Value))
                .Where(x => retainedEventIds.Contains(x.EventId) && _eventById.ContainsKey(x.EventId))
                .OrderByDescending(x => _eventById[x.EventId].Seq)
                .Take(MaxPersistedIdempotencyEntries)
                .OrderBy(x => _eventById[x.EventId].Seq)
                .Select(x => new CollabIdempotencyDocument
                {
                    Caller = x.Caller,
                    Tool = x.Tool,
                    Key = x.Key,
                    EventId = x.EventId,
                })],
            Batches = [.. Batches.Values.Where(b => !b.IsFinished)
                .Concat(Batches.Values.Where(b => b.IsFinished)
                    .OrderByDescending(b => b.UpdatedSeq)
                    .ThenByDescending(b => b.SettledAt ?? b.CreatedAt)
                    .ThenByDescending(b => b.CreatedAt)
                    .ThenByDescending(b => b.BatchId, StringComparer.Ordinal)
                    .Take(MaxPersistedFinishedBatches))
                .OrderBy(b => b.CreatedAt)
                .ThenBy(b => b.UpdatedSeq)
                .ThenBy(b => b.BatchId, StringComparer.Ordinal)
                .Select(b => new CollabBatchDocument
                {
                    BatchId = b.BatchId,
                    Caller = b.CallerItemId,
                    Title = b.Title,
                    JoinPolicy = b.JoinPolicy.ToKey(),
                    WakePolicy = b.WakePolicy.ToKey(),
                    State = b.State.ToKey(),
                    MilestoneCount = b.MilestoneCount,
                    MilestoneRatio = b.MilestoneRatio,
                    MilestoneTasks = [.. b.MilestoneTasks],
                    MilestoneStage = b.MilestoneStage,
                    ExceptionalRules = [.. b.ExceptionalRules.Select(r => new CollabBatchRuleDocument
                    {
                        Event = r.Key.ToKey(),
                        Policy = r.Value.ToKey(),
                    })],
                    Members = [.. b.Members.Select(m => new CollabBatchMemberDocument
                    {
                        TaskId = m.TaskId,
                        SessionId = m.SessionId,
                        ThreadId = m.ThreadId,
                        Stage = m.Stage,
                        Reported = m.Reported,
                        TentativeReported = m.TentativeReported,
                        ReportStatus = m.ReportStatus,
                        ReportText = m.ReportText,
                        ReportedAt = m.ReportedAt,
                    })],
                    ExpectedMemberCount = b.ExpectedMemberCount,
                    Created = b.CreatedAt,
                    Sealed = b.SealedAt,
                    Settled = b.SettledAt,
                    Triggered = b.Triggered,
                    TriggeredReason = b.TriggeredReason,
                    WakeDeliveryId = b.WakeDeliveryId,
                    WakeDeliveryState = b.WakeDeliveryState,
                    OpenKey = b.OpenKey,
                    SealKey = b.SealKey,
                    NotifiedExceptions = [.. b.NotifiedExceptions],
                    Seq = b.UpdatedSeq,
                })],
        };
    }

    private void FromDocument(CollabLedgerDocument doc, long maxEventSeq)
    {
        _idSeq = Math.Max(_idSeq, doc.IdSeq);
        var highWater = Math.Max(doc.EventSeq, maxEventSeq);
        foreach (var task in doc.Tasks)
        {
            highWater = Math.Max(highWater, task.Seq);
        }
        foreach (var thread in doc.Threads)
        {
            highWater = Math.Max(highWater, thread.Seq);
        }
        foreach (var batch in doc.Batches ?? [])
        {
            highWater = Math.Max(highWater, batch.Seq);
        }
        foreach (var entries in doc.Seen.Values)
        {
            foreach (var seq in entries.Values)
            {
                highWater = Math.Max(highWater, seq);
            }
        }
        _eventSeq = Math.Max(_eventSeq, highWater);

        foreach (var t in doc.Tasks)
        {
            if (t.TaskId.Length == 0) continue;
            var task = new CollabTaskRecord
            {
                TaskId = t.TaskId,
                CallerItemId = t.Caller,
                TargetItemId = t.Target,
                TargetAgentId = t.Agent,
                Title = t.Title ?? t.TaskId,
                Goal = t.Goal ?? "",
                Isolation = CollabCoordinator.ParseIsolation(t.Isolation) ?? CollabIsolationMode.Shared,
                WorktreeBranch = t.WorktreeBranch,
                WorktreePath = t.WorktreePath,
                ThreadId = t.ThreadId,
                Status = Enum.TryParse<CollabTaskStatus>(t.Status, out var status) ? status : CollabTaskStatus.Cancelled,
                LatestActivity = t.Activity,
                ResultSummary = t.Result,
                ReportedSummary = ImportReportedSummary(doc, t),
                DeliveryId = t.DeliveryId,
                ResultDeliveryId = t.ResultDeliveryId,
                Outcome = t.Outcome,
                ExitReason = t.ExitReason,
                Artifacts = t.Artifacts is { Count: > 0 } ta ? [.. ta] : [],
                ModifiedFiles = t.ModifiedFiles is { Count: > 0 } tm ? [.. tm] : [],
                AccountId = t.AccountId,
                CreatedAt = t.Created ?? DateTimeOffset.UtcNow,
                CompletedAt = t.Completed,
                UpdatedSeq = t.Seq,
            };
            Tasks[task.TaskId] = task;
            if (!task.IsFinished)
            {
                SetTaskStatus(task, CollabTaskStatus.Cancelled, RestartInterruptionActivity, RestartInterruptionResult);
            }
        }

        foreach (var th in doc.Threads)
        {
            if (th.ThreadId.Length == 0) continue;
            var thread = new CollabThreadRecord
            {
                ThreadId = th.ThreadId,
                Title = th.Title ?? th.ThreadId,
                InitiatorItemId = th.Initiator,
                ParticipantItemIds = [.. th.Participants],
                Hops = th.Hops,
                MaxHops = th.MaxHops ?? CollabSettings.DefaultMaxNegotiationHops,
                Status = CollabThreadStatusKeys.Parse(th.Status),
                UpdatedAt = th.Updated ?? DateTimeOffset.UtcNow,
                UpdatedSeq = th.Seq,
                Messages = [.. th.Messages.Select(m => new CollabMessageRecord
                {
                    MessageId = m.Id,
                    ThreadId = th.ThreadId,
                    FromItemId = m.From,
                    FromLabel = m.FromLabel,
                    FromAgentId = m.FromAgent,
                    ToItemId = m.To,
                    ToLabel = m.ToLabel,
                    Round = m.Round,
                    Text = m.Text,
                    Status = m.Status ?? "continue",
                    Outcome = m.Outcome,
                    Summary = m.Summary,
                    Artifacts = m.Artifacts is { Count: > 0 } ma ? [.. ma] : [],
                    ModifiedFiles = m.ModifiedFiles is { Count: > 0 } mm ? [.. mm] : [],
                    DeliveryId = m.DeliveryId,
                    ExitReason = m.ExitReason,
                    IsUserInterjection = m.User,
                    Timestamp = m.At ?? DateTimeOffset.UtcNow,
                })],
            };
            if (Threads.TryGetValue(thread.ThreadId, out var existing))
            {
                UnindexThreadLocked(existing);
            }
            Threads[thread.ThreadId] = thread;
            IndexThreadLocked(thread);
            if (thread.Status == CollabThreadStatus.Active) SetThreadStatus(thread, CollabThreadStatus.Interrupted);
        }

        foreach (var (caller, entries) in doc.Seen)
        {
            Seen[caller] = new Dictionary<string, long>(entries, StringComparer.Ordinal);
        }

        var restoredEvents = new List<CollabInboxEvent>();
        var restoredIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in doc.Inbox ?? [])
        {
            // A positive sequence is the pagination cursor. Events without one can never be read after 0, and a
            // duplicate id would make the in-memory index disagree with the file.
            if (string.IsNullOrWhiteSpace(e.EventId) || string.IsNullOrWhiteSpace(e.Owner) || e.Seq <= 0) continue;
            if (_eventById.ContainsKey(e.EventId) || !restoredIds.Add(e.EventId)) continue;
            var restored = new CollabInboxEvent(
                e.EventId,
                e.Seq,
                e.Owner,
                e.Actor,
                e.Tool,
                e.Kind ?? "",
                e.ThreadId,
                e.TaskId,
                e.DeliveryId,
                e.At ?? DateTimeOffset.UtcNow);
            restored.ApplyState(e.State ?? "", e.Payload);
            restoredEvents.Add(restored);
        }
        restoredEvents.Sort(static (left, right) =>
        {
            var bySeq = left.Seq.CompareTo(right.Seq);
            return bySeq != 0 ? bySeq : string.CompareOrdinal(left.EventId, right.EventId);
        });
        long assignedSeq = 0;
        foreach (var restored in restoredEvents)
        {
            // A tie is malformed/noncanonical, but every retained event must still be pageable. Shift the tied
            // (and following) events just enough to make the sequence strictly increasing.
            var seq = Math.Max(restored.Seq, assignedSeq + 1);
            restored.ReassignSequence(seq);
            assignedSeq = seq;
            Inbox.Add(restored);
            _eventById[restored.EventId] = restored;
            _eventSeq = Math.Max(_eventSeq, seq);
        }

        foreach (var key in doc.Idempotency ?? [])
        {
            if (string.IsNullOrWhiteSpace(key.Caller) || string.IsNullOrWhiteSpace(key.Tool) || string.IsNullOrWhiteSpace(key.Key)
                || string.IsNullOrWhiteSpace(key.EventId))
            {
                continue;
            }
            if (!_eventById.TryGetValue(key.EventId, out var keyedEvent))
            {
                continue;
            }
            // A key is scoped to the actor that produced the event and, for events written with a tool, to that tool.
            if (string.IsNullOrWhiteSpace(keyedEvent.ActorItemId)
                || !string.Equals(keyedEvent.ActorItemId, key.Caller, StringComparison.Ordinal))
            {
                continue;
            }
            if (keyedEvent.Tool is { Length: > 0 } eventTool
                && !string.Equals(eventTool, key.Tool, StringComparison.Ordinal))
            {
                continue;
            }
            _idempotency[(key.Caller, key.Tool, key.Key)] = key.EventId;
        }

        foreach (var b in doc.Batches ?? [])
        {
            if (string.IsNullOrWhiteSpace(b.BatchId) || Batches.ContainsKey(b.BatchId)) continue;
            var joinPolicy = CollabBatchKeys.ParseJoinPolicy(b.JoinPolicy);
            var rules = CollabBatchKeys.DefaultExceptionalRules(joinPolicy);
            foreach (var rule in b.ExceptionalRules ?? [])
            {
                if (CollabBatchKeys.ParseExceptionKind(rule.Event) is { } kind
                    && CollabBatchKeys.ParseExceptionPolicy(rule.Policy) is { } policy)
                {
                    rules[kind] = policy;
                }
            }
            var batch = new CollabBatchRecord
            {
                BatchId = b.BatchId,
                CallerItemId = b.Caller,
                Title = b.Title ?? b.BatchId,
                JoinPolicy = joinPolicy,
                WakePolicy = CollabBatchKeys.ParseWakePolicy(b.WakePolicy),
                State = CollabBatchKeys.ParseState(b.State),
                MilestoneCount = b.MilestoneCount,
                MilestoneRatio = b.MilestoneRatio,
                MilestoneTasks = [.. b.MilestoneTasks ?? []],
                MilestoneStage = b.MilestoneStage,
                ExceptionalRules = rules,
                ExpectedMemberCount = b.ExpectedMemberCount,
                CreatedAt = b.Created ?? DateTimeOffset.UtcNow,
                SealedAt = b.Sealed,
                SettledAt = b.Settled,
                Triggered = b.Triggered,
                TriggeredReason = b.TriggeredReason,
                WakeDeliveryId = b.WakeDeliveryId,
                WakeDeliveryState = b.WakeDeliveryState,
                OpenKey = b.OpenKey,
                SealKey = b.SealKey,
                NotifiedExceptions = [.. b.NotifiedExceptions ?? []],
                UpdatedSeq = b.Seq,
            };
            foreach (var m in b.Members ?? [])
            {
                if (string.IsNullOrWhiteSpace(m.TaskId) || _batchByTask.ContainsKey(m.TaskId)) continue;
                batch.Members.Add(new CollabBatchMember
                {
                    TaskId = m.TaskId,
                    SessionId = m.SessionId,
                    ThreadId = m.ThreadId,
                    Stage = m.Stage,
                    Reported = m.Reported,
                    TentativeReported = m.TentativeReported,
                    ReportStatus = m.ReportStatus,
                    ReportText = m.ReportText,
                    ReportedAt = m.ReportedAt,
                });
                _batchByTask[m.TaskId] = batch.BatchId;
            }
            Batches[batch.BatchId] = batch;
            _eventSeq = Math.Max(_eventSeq, batch.UpdatedSeq);
        }

        // A crash between "dispatching" being written and the bridge confirming it is not evidence of delivery.
        // Restore marks it ambiguous so a later retry never silently turns it into a second prompt.
    }

    /// <summary>
    /// Older ledgers have no <c>reported_summary</c>. Recover it only from an attributable report, before restart
    /// cancellation replaces the legacy result text. A report message is preferred; when it has aged out of the
    /// persisted tail, the task's own result is used only if the task already names a report delivery and outcome.
    /// Tasks without an attributable report, and files whose result was already overwritten by restart, stay null.
    /// </summary>
    private static string? ImportReportedSummary(CollabLedgerDocument doc, CollabTaskDocument task)
    {
        if (!string.IsNullOrWhiteSpace(task.ReportedSummary)) return task.ReportedSummary;
        if (string.IsNullOrWhiteSpace(task.ResultDeliveryId)
            || string.IsNullOrWhiteSpace(task.ThreadId)
            || string.IsNullOrWhiteSpace(task.Target)
            || string.IsNullOrWhiteSpace(task.Outcome))
        {
            return null;
        }
        var thread = doc.Threads.FirstOrDefault(th => string.Equals(th.ThreadId, task.ThreadId, StringComparison.Ordinal));
        if (thread is not null)
        {
            for (var i = thread.Messages.Count - 1; i >= 0; i--)
            {
                var message = thread.Messages[i];
                if (string.Equals(message.DeliveryId, task.ResultDeliveryId, StringComparison.Ordinal)
                    && string.Equals(message.From, task.Target, StringComparison.Ordinal)
                    && string.Equals(message.Outcome, task.Outcome, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(message.Summary))
                {
                    return message.Summary;
                }
            }
        }
        // The 40-message persist tail can drop the report message. The task's result is still the authored report
        // summary when the record was not already overwritten by a lifecycle transition. A real interruption leaves
        // a cancelled task with interruption activity and the diagnostic result; authored text may quote the same
        // diagnostic while the task is still running and attributable.
        if (string.IsNullOrWhiteSpace(task.Result)
            || (Enum.TryParse<CollabTaskStatus>(task.Status, ignoreCase: true, out var parsedStatus)
                && parsedStatus == CollabTaskStatus.Cancelled)
            || string.Equals(task.Activity, RestartInterruptionActivity, StringComparison.Ordinal)
            || task.Activity is "Cancelled" or "Stopped" or "Failed")
        {
            return null;
        }
        return task.Result;
    }

    public void Dispose()
    {
        Timer? timer;
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _persistTimer;
            _persistTimer = null;
        }

        if (timer is not null)
        {
            using var timerDisposed = new ManualResetEvent(false);
            if (timer.Dispose(timerDisposed))
            {
                timerDisposed.WaitOne();
            }
        }

        FlushCore(isDisposing: true);
    }
}
