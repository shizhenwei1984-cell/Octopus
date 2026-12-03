using System.Collections.Concurrent;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Collab;
using Octopus.App.Common;
using Octopus.App.Workspace;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Core.Projects;
using Octopus.Storage;

namespace Octopus.App.Bots.Groups;

/// <summary>
/// Full runtime for multi-bot Group Rooms inspired by Orca's <c>bot-group-runtime</c>,
/// <c>bot-group-delivery</c>, <c>bot-group-mention-handoffs</c>, and <c>bot-group-stop</c>.
/// </summary>
public sealed class BotGroupService : IBotGroupService, IDisposable
{
    private readonly IBotGroupStore _store;
    private readonly IBotService _bots;
    private readonly Func<ITabContentRegistry?> _tabs;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _groupLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightDeliveries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _streamingPreviews = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string GroupId, string? ThreadId, string MessageId, string BotId, string ChatId)> _activeOperations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _operationCts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, BotGroupPendingApproval> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WiredTabRegistration> _wiredTabs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RoomDigest> _roomDigests = new(StringComparer.Ordinal);
    private readonly object _wireGate = new();
    private bool _loaded;

    private sealed class WiredTabRegistration(
        AgentGuiTabViewModel vm,
        Action<string, string?> onTurnStarted,
        Action<string, string?, string> onTurnStreaming,
        Action<string, string?, string?, bool, string?> onTurnFinished,
        Action<AgentGuiPendingApproval> onApprovalAdded,
        Action<string> onApprovalCleared)
    {
        public AgentGuiTabViewModel ViewModel { get; } = vm;

        public void Unsubscribe()
        {
            ViewModel.TurnStarted -= onTurnStarted;
            ViewModel.TurnStreaming -= onTurnStreaming;
            ViewModel.TurnFinished -= onTurnFinished;
            ViewModel.PermissionApprovalAdded -= onApprovalAdded;
            ViewModel.PermissionApprovalCleared -= onApprovalCleared;
        }
    }

    public BotGroupService(
        IBotGroupStore store,
        IBotService bots,
        Func<ITabContentRegistry?> tabs)
    {
        _store = store;
        _bots = bots;
        _tabs = tabs;
        _bots.Changed += OnBotsChanged;
    }

    /// <summary>Test hook replacing live ACP delivery: (bot, chatId, operationId, promptBody) -> delivered.</summary>
    internal Func<BotDefinition, string, string, string, Task<bool>>? DeliverOverride { get; set; }

    /// <summary>Test hook replacing live ACP turn cancellation: (botId, chatId) -> completed.</summary>
    internal Func<string, string, Task>? StopOverride { get; set; }

    /// <summary>Test hook observing permission mode propagation: (botId, chatId, effectiveAgentPermissionMode).</summary>
    internal Action<string, string, string?>? PermissionModeAppliedOverride { get; set; }

    public IReadOnlyList<BotGroupDefinition> Groups
    {
        get
        {
            EnsureLoaded();
            return _store.Current.Groups;
        }
    }

    public BotGroupDefinition? CurrentGroup
    {
        get
        {
            EnsureLoaded();
            var id = _bots.ActiveGroupId;
            return string.IsNullOrWhiteSpace(id) ? null : FindGroup(id);
        }
    }

    public string? CurrentThreadId => CurrentGroup is null ? null : _bots.ActiveGroupThreadId;

    public event EventHandler<BotGroupChangedEventArgs>? Changed;
    public event EventHandler<BotGroupStreamingEventArgs>? StreamingUpdated;

    public void Load()
    {
        _store.Load();
        _roomDigests.Clear();
        _loaded = true;
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups));
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        _ = _store.Current;
    }

    public BotGroupDefinition? FindGroup(string groupId)
    {
        EnsureLoaded();
        return _store.Current.Groups.FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.Ordinal));
    }

    public BotGroupDefinition CreateGroup(CreateBotGroupRequest request)
    {
        EnsureLoaded();
        var name = string.IsNullOrWhiteSpace(request.Name) ? "Bot Group" : request.Name.Trim();
        var distinctIds = (request.BotIds ?? [])
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.Ordinal)
            .Take(BotGroupDefinition.MaxMembers)
            .ToList();

        var resolvedBots = distinctIds
            .Select(id => _bots.Bots.FirstOrDefault(b => b.Id == id))
            .Where(b => b is not null)
            .Cast<BotDefinition>()
            .ToList();

        if (resolvedBots.Count == 0)
        {
            throw new InvalidOperationException("A bot group must contain at least one existing bot.");
        }

        var groupId = Guid.NewGuid().ToString("N");
        var hostKey = resolvedBots[0].HostDeviceKey;
        var members = new List<BotGroupMember>(resolvedBots.Count);
        foreach (var bot in resolvedBots)
        {
            var chat = _bots.CreateGroupMemberChat(bot.Id, groupId, threadId: null, title: $"{name} (Group)")
                ?? throw new InvalidOperationException($"Could not create group room session for bot '{bot.Name}'.");
            members.Add(new BotGroupMember { BotId = bot.Id, ChatId = chat.Id });
        }

        var replyMode = NormalizeReplyMode(request.ReplyMode, members);
        var group = new BotGroupDefinition
        {
            Id = groupId,
            Name = name,
            HostDeviceKey = hostKey,
            WorkingDirectory = NormalizeWorkingDirectory(request.WorkingDirectory),
            Revision = 1,
            ReplyMode = replyMode,
            MaxHops = Math.Clamp(request.MaxHops <= 0 ? BotGroupDefinition.DefaultMaxHops : request.MaxHops, 1, 30),
            Members = members,
            IsExpanded = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        _store.Update(d => d.Groups.Insert(0, group));
        var created = FindGroup(groupId)!;
        PropagateWorkingDirectoryToAllMembers(created);
        _bots.SelectGroup(created.Id);
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, created.Id));
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, created.Id));
        return created;
    }

    public async Task<BotGroupDefinition> UpdateGroupAsync(UpdateBotGroupRequest request, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var gate = GateFor(request.GroupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = FindGroup(request.GroupId)
                ?? throw new InvalidOperationException("Bot group not found.");
            if (request.Revision > 0 && existing.Revision != request.Revision)
            {
                throw new InvalidOperationException("Group was modified concurrently; please retry.");
            }

            List<string>? targetBotIds = null;
            if (request.BotIds is not null)
            {
                targetBotIds = request.BotIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .Take(BotGroupDefinition.MaxMembers)
                    .Where(id => _bots.Bots.Any(b => b.Id == id))
                    .ToList();
                if (targetBotIds.Count == 0)
                {
                    throw new InvalidOperationException("A bot group must keep at least one bot.");
                }
            }

            var newName = string.IsNullOrWhiteSpace(request.Name) ? existing.Name : request.Name.Trim();

            _store.Update(d =>
            {
                if (d.Groups.FirstOrDefault(g => g.Id == request.GroupId) is not { } target) return;
                target.Name = newName;
                if (request.MaxHops is { } hops) target.MaxHops = Math.Clamp(hops, 1, 30);
                if (request.UpdateWorkingDirectory) target.WorkingDirectory = NormalizeWorkingDirectory(request.WorkingDirectory);

                if (targetBotIds is not null)
                {
                    SyncRoomMembers(target.Id, null, newName, target.Members, target.FormerChatIds, targetBotIds);
                    foreach (var thread in target.Threads)
                    {
                        var threadLabel = string.IsNullOrWhiteSpace(thread.Title) ? newName : $"{newName} · {thread.Title}";
                        SyncRoomMembers(target.Id, thread.Id, threadLabel, thread.Members, thread.FormerChatIds, targetBotIds);
                    }
                }

                if (request.ReplyMode is not null)
                {
                    target.ReplyMode = NormalizeReplyMode(request.ReplyMode, target.Members);
                }
                else
                {
                    target.ReplyMode = NormalizeReplyMode(target.ReplyMode, target.Members);
                }

                if (request.UpdatePermissionMode)
                {
                    target.PermissionMode = BotGroupPermissionModes.Normalize(request.PermissionMode);
                }

                target.Revision++;
            });

            var updated = FindGroup(request.GroupId)!;
            if (request.UpdateWorkingDirectory)
            {
                PropagateWorkingDirectoryToAllMembers(updated);
            }
            if (request.UpdatePermissionMode)
            {
                PropagatePermissionModeToAllMembers(updated, resetToDefaultWhenNull: true);
                if (string.Equals(updated.PermissionMode, BotGroupPermissionModes.Auto, StringComparison.Ordinal))
                {
                    AutoApprovePendingForGroup(updated.Id);
                }
            }
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, updated.Id));
            return updated;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<BotGroupDefinition> SetPermissionModeAsync(
        string groupId,
        string? permissionMode,
        CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var normalized = BotGroupPermissionModes.Normalize(permissionMode);
        BotGroupDefinition updated;
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = FindGroup(groupId)
                ?? throw new InvalidOperationException("Bot group not found.");
            if (string.Equals(existing.PermissionMode, normalized, StringComparison.Ordinal))
            {
                updated = existing;
            }
            else
            {
                _store.Update(d =>
                {
                    if (d.Groups.FirstOrDefault(g => g.Id == groupId) is not { } target) return;
                    target.PermissionMode = normalized;
                    target.Revision++;
                });
                updated = FindGroup(groupId)!;
            }
        }
        finally
        {
            gate.Release();
        }

        PropagatePermissionModeToAllMembers(updated, resetToDefaultWhenNull: true);
        if (string.Equals(updated.PermissionMode, BotGroupPermissionModes.Auto, StringComparison.Ordinal))
        {
            AutoApprovePendingForGroup(updated.Id);
        }
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, updated.Id));
        return updated;
    }

    public async Task DeleteGroupAsync(string groupId, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return;

            await StopRoomLockedAsync(group, null, null, cancellationToken).ConfigureAwait(false);
            foreach (var thread in group.Threads)
            {
                await StopRoomLockedAsync(group, thread.Id, null, cancellationToken).ConfigureAwait(false);
            }

            UnwireMembers(group.Members);
            foreach (var thread in group.Threads)
            {
                UnwireMembers(thread.Members);
            }
            ClearApprovalsForGroup(groupId);
            _store.Update(d => d.Groups.RemoveAll(g => g.Id == groupId));
            _store.DeleteRoom(groupId);
            _roomDigests.TryRemove(groupId, out _);

            if (string.Equals(_bots.ActiveGroupId, groupId, StringComparison.Ordinal))
            {
                _bots.ClearActiveGroup();
            }
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection));
        }
        finally
        {
            gate.Release();
            _groupLocks.TryRemove(groupId, out _);
        }
    }

    public async Task<BotGroupThread> CreateThreadAsync(string groupId, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId)
                ?? throw new InvalidOperationException("Bot group not found.");

            var threadId = Guid.NewGuid().ToString("N");
            var members = new List<BotGroupMember>(group.Members.Count);
            foreach (var m in group.Members)
            {
                var chat = _bots.CreateGroupMemberChat(m.BotId, group.Id, threadId, $"{group.Name} · Thread");
                if (chat is null) continue;
                members.Add(new BotGroupMember { BotId = m.BotId, ChatId = chat.Id });
            }

            var thread = new BotGroupThread
            {
                Id = threadId,
                Members = members,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            _store.Update(d =>
            {
                if (d.Groups.FirstOrDefault(g => g.Id == groupId) is not { } target) return;
                target.Threads.Add(thread);
                target.IsExpanded = true;
                target.Revision++;
            });

            _bots.SelectGroup(groupId, threadId);
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, threadId));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, groupId, threadId));
            return thread;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DeleteThreadAsync(string groupId, string threadId, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(threadId)) return;

        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return;
            var thread = group.Threads.FirstOrDefault(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
            if (thread is null) return;

            await StopRoomLockedAsync(group, threadId, null, cancellationToken).ConfigureAwait(false);
            UnwireMembers(thread.Members);
            var clearedApprovals = ClearApprovalsForThread(groupId, threadId);

            UpdateRoomTracked(groupId, doc =>
            {
                doc.Messages.RemoveAll(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal));
                doc.PendingDeliveries.RemoveAll(p => string.Equals(p.ThreadId, threadId, StringComparison.Ordinal));
            });

            _store.Update(d =>
            {
                if (d.Groups.FirstOrDefault(g => g.Id == groupId) is not { } target) return;
                target.Threads.RemoveAll(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
                target.Revision++;
            });

            var wasSelected = string.Equals(_bots.ActiveGroupId, groupId, StringComparison.Ordinal)
                && string.Equals(_bots.ActiveGroupThreadId, threadId, StringComparison.Ordinal);
            if (wasSelected)
            {
                _bots.SelectGroup(groupId, null);
            }

            if (clearedApprovals)
            {
                Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId, threadId));
            }
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, threadId));
            if (wasSelected)
            {
                Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, groupId, null));
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public void SelectGroup(string groupId, string? threadId = null)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null) return;
        if (!string.IsNullOrWhiteSpace(threadId) && group.Threads.All(t => t.Id != threadId))
        {
            threadId = null;
        }
        MarkGroupRead(groupId);
        _bots.SelectGroup(groupId, threadId);
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Selection, groupId, threadId));
    }

    public void SetGroupExpanded(string groupId, bool expanded)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null || group.IsExpanded == expanded) return;
        _store.Update(d =>
        {
            if (d.Groups.FirstOrDefault(g => g.Id == groupId) is { } target)
            {
                target.IsExpanded = expanded;
            }
        });
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId));
    }

    public void MarkGroupRead(string groupId)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null || !group.IsUnread) return;
        _store.Update(d =>
        {
            if (d.Groups.FirstOrDefault(g => g.Id == groupId) is { } target)
            {
                target.IsUnread = false;
            }
        });
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId));
    }

    public BotGroupRoomPage ReadRoom(string groupId, string? threadId = null, long? beforeSequence = null, int limit = 60)
    {
        EnsureLoaded();
        var group = FindGroup(groupId)
            ?? throw new InvalidOperationException("Bot group not found.");
        var room = _store.ReadRoom(groupId);
        var normalizedThread = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        var clampedLimit = Math.Clamp(limit, 1, 200);

        // room.Messages is kept sorted in ascending Sequence order by NormalizeRoom: scan backwards in O(limit).
        var messages = room.Messages;
        var page = new List<BotGroupMessage>(Math.Min(clampedLimit, messages.Count));
        var hasEarlier = false;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            if (!string.Equals(m.ThreadId, normalizedThread, StringComparison.Ordinal))
            {
                continue;
            }
            if (beforeSequence is { } before && m.Sequence >= before)
            {
                continue;
            }
            if (page.Count < clampedLimit)
            {
                page.Add(m);
            }
            else
            {
                hasEarlier = true;
                break;
            }
        }
        page.Reverse();
        var approvals = GetPendingApprovals(groupId, normalizedThread);

        return new BotGroupRoomPage(group, normalizedThread, page, approvals, hasEarlier);
    }

    public async Task<BotGroupMessage> SendMessageAsync(
        string groupId,
        int revision,
        string text,
        string? threadId = null,
        string? messageId = null,
        CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0) throw new ArgumentException("Message text is required.", nameof(text));

        var normalizedThread = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        var msgId = string.IsNullOrWhiteSpace(messageId) ? Guid.NewGuid().ToString("N") : messageId.Trim();

        BotGroupMessage stored;
        var isReplay = false;
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var room = _store.ReadRoom(groupId);
            var existing = room.Messages.FirstOrDefault(m => string.Equals(m.Id, msgId, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (!string.Equals(existing.GroupId, groupId, StringComparison.Ordinal)
                    || !string.Equals(existing.ThreadId, normalizedThread, StringComparison.Ordinal)
                    || !string.Equals(existing.Text, trimmed, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Message id was reused for a different message.");
                }
                stored = existing;
                isReplay = true;
            }
            else
            {
                var group = FindGroup(groupId)
                    ?? throw new InvalidOperationException("Bot group not found.");
                if (revision > 0 && group.Revision != revision)
                {
                    throw new InvalidOperationException("Group changed before send; please retry.");
                }
                if (normalizedThread is not null && group.Threads.All(t => t.Id != normalizedThread))
                {
                    throw new InvalidOperationException("This thread is no longer in the group.");
                }

                var roomMembers = group.GetRoomMembers(normalizedThread);
                if (roomMembers.Count == 0)
                {
                    throw new InvalidOperationException("This group has no members.");
                }

                var namedMembers = ResolveNamedMembers(roomMembers);
                var audience = BotGroupMentionParser.ResolveAudience(trimmed, group.ReplyMode, namedMembers);
                if (!audience.IsValid)
                {
                    throw new InvalidOperationException(audience.Error switch
                    {
                        BotGroupAudienceError.AmbiguousMention => "Mention matches multiple bots with the same name.",
                        BotGroupAudienceError.UnknownLeadingMention => "Unknown @mention at the start of the message.",
                        BotGroupAudienceError.DefaultReplierNotMember => "The default replier is no longer in this group.",
                        _ => "Invalid message audience.",
                    });
                }

                var roomHistory = room.Messages
                    .Where(m => string.Equals(m.ThreadId, normalizedThread, StringComparison.Ordinal))
                    .TakeLast(40)
                    .ToList();

                var reserved = ReserveTurns(roomMembers, roomHistory, audience.BotIds, out var contexts);
                var now = DateTimeOffset.UtcNow;
                BotGroupMessage? appended = null;
                UpdateRoomTracked(groupId, doc =>
                {
                    var seq = doc.NextSequence++;
                    appended = new BotGroupMessage
                    {
                        Id = msgId,
                        GroupId = groupId,
                        ThreadId = normalizedThread,
                        Sequence = seq,
                        IsOwner = true,
                        Text = trimmed,
                        HopDepth = 0,
                        Turns = reserved,
                        CreatedAt = now,
                    };
                    doc.Messages.Add(appended);
                    foreach (var turn in reserved)
                    {
                        doc.PendingDeliveries.Add(new BotGroupPendingDelivery
                        {
                            OperationId = turn.OperationId,
                            MessageId = appended.Id,
                            GroupId = groupId,
                            ThreadId = normalizedThread,
                            ContextJson = contexts.GetValueOrDefault(turn.OperationId, "[]"),
                            CreatedAt = now,
                        });
                    }
                });
                stored = appended!;

                _store.Update(d =>
                {
                    if (d.Groups.FirstOrDefault(g => g.Id == groupId) is not { } target) return;
                    target.IsUnread = false;
                    target.Latest = new BotGroupLatestPreview
                    {
                        AuthorName = null,
                        Text = SummarizePreview(trimmed),
                        At = now,
                    };
                    if (normalizedThread is not null
                        && target.Threads.FirstOrDefault(t => t.Id == normalizedThread) is { } thread
                        && string.IsNullOrWhiteSpace(thread.Title))
                    {
                        thread.Title = SummarizeTitle(trimmed);
                    }
                });
            }
        }
        finally
        {
            gate.Release();
        }

        if (!isReplay)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, normalizedThread));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, normalizedThread));
            foreach (var turn in stored.Turns)
            {
                _ = DeliverTurnAsync(groupId, stored.Id, turn.OperationId, cancellationToken);
            }
        }
        return stored;
    }

    public async Task StopAsync(string groupId, string? threadId = null, string? botId = null, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var normalizedThread = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        List<StopCancelTarget> cancelTargets;
        List<BotGroupPendingApproval> clearedApprovals;
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return;
            (cancelTargets, clearedApprovals) = StopRoomLocked(group, normalizedThread, botId);
        }
        finally
        {
            gate.Release();
        }
        // Notify UI immediately after persisting Stopped state so spinners and Stop buttons clear right away,
        // rather than waiting on sequential per-bot cancel grace timeouts while holding the group gate.
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, normalizedThread));
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId, normalizedThread));
        if (clearedApprovals.Count > 0)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId, normalizedThread));
        }
        await CancelStoppedTargetsAsync(cancelTargets, clearedApprovals).ConfigureAwait(false);
    }

    public async Task StopAllRoomsAsync(string groupId, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var allCancelTargets = new List<StopCancelTarget>();
        var allClearedApprovals = new List<BotGroupPendingApproval>();
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return;
            var roomIds = new List<string?>(1 + group.Threads.Count) { null };
            foreach (var thread in group.Threads)
            {
                roomIds.Add(thread.Id);
            }
            foreach (var rid in roomIds)
            {
                var (targets, approvals) = StopRoomLocked(group, rid, botId: null);
                allCancelTargets.AddRange(targets);
                allClearedApprovals.AddRange(approvals);
            }
        }
        finally
        {
            gate.Release();
        }
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId));
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, groupId));
        if (allClearedApprovals.Count > 0)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId));
        }
        await CancelStoppedTargetsAsync(allCancelTargets, allClearedApprovals).ConfigureAwait(false);
    }

    public async Task<bool> ContinueHandoffAsync(string groupId, string pausedMessageId, int extraHops = 3, CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        var toDeliver = new List<(string MessageId, string OperationId)>();
        string? threadId = null;
        var gate = GateFor(groupId);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return false;
            var room = _store.ReadRoom(groupId);
            var pausedMsg = room.Messages.FirstOrDefault(m =>
                string.Equals(m.Id, pausedMessageId, StringComparison.Ordinal)
                && m.PausedByHopLimit);
            if (pausedMsg is null || pausedMsg.PausedTargetBotIds is not { Count: > 0 } targetIds) return false;

            threadId = pausedMsg.ThreadId;
            var roomMembers = group.GetRoomMembers(threadId);
            var rootSeq = pausedMsg.EffectiveRootSequence;
            var rootReqId = pausedMsg.EffectiveRootRequestId;
            var activeTargets = targetIds
                .Where(id => IsMemberActiveForRoot(roomMembers, id, rootSeq))
                .ToList();
            if (activeTargets.Count == 0) return false;

            // Locate the source turn that paused so we can quote its reply.
            var sourceTurn = room.Messages
                .SelectMany(m => m.Turns)
                .FirstOrDefault(t => string.Equals(t.OperationId, pausedMsg.PausedSourceOperationId, StringComparison.Ordinal));

            var roomHistory = room.Messages
                .Where(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal))
                .TakeLast(40)
                .ToList();

            var reserved = ReserveTurns(roomMembers, roomHistory, activeTargets, out var contexts);
            var now = DateTimeOffset.UtcNow;
            var nextHop = Math.Max(1, pausedMsg.HopDepth - Math.Max(1, extraHops) + 1);

            UpdateRoomTracked(groupId, doc =>
            {
                if (doc.Messages.FirstOrDefault(m => m.Id == pausedMessageId) is { } target)
                {
                    target.PausedByHopLimit = false;
                    target.PausedTargetBotIds = null;
                }
                foreach (var turn in reserved)
                {
                    var lineId = $"handoff-resume:{pausedMessageId}:{turn.BotId}";
                    if (doc.Messages.Any(m => m.Id == lineId)) continue;
                    var msg = new BotGroupMessage
                    {
                        Id = lineId,
                        GroupId = groupId,
                        ThreadId = threadId,
                        Sequence = doc.NextSequence++,
                        IsOwner = false,
                        AuthorBotId = sourceTurn?.BotId ?? pausedMsg.AuthorBotId,
                        AuthorBotName = sourceTurn?.BotName ?? pausedMsg.AuthorBotName,
                        Text = $"{sourceTurn?.BotName ?? "Bot"} asked {turn.BotName} (continued)",
                        RootRequestId = rootReqId,
                        RootSequence = rootSeq,
                        HopDepth = nextHop,
                        RequesterBotId = sourceTurn?.BotId ?? pausedMsg.RequesterBotId,
                        RequesterBotName = sourceTurn?.BotName ?? pausedMsg.RequesterBotName,
                        IsMentionHandoff = true,
                        HandoffSourceOperationId = sourceTurn?.OperationId ?? pausedMsg.PausedSourceOperationId,
                        HandoffContent = BotGroupContextBuilder.ExtractHandoffContent(sourceTurn?.Reply),
                        Turns = [turn],
                        CreatedAt = now,
                    };
                    doc.Messages.Add(msg);
                    doc.PendingDeliveries.Add(new BotGroupPendingDelivery
                    {
                        OperationId = turn.OperationId,
                        MessageId = msg.Id,
                        GroupId = groupId,
                        ThreadId = threadId,
                        ContextJson = contexts.GetValueOrDefault(turn.OperationId, "[]"),
                        CreatedAt = now,
                    });
                    toDeliver.Add((msg.Id, turn.OperationId));
                }
            });
        }
        finally
        {
            gate.Release();
        }

        if (toDeliver.Count == 0) return false;
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
        foreach (var (msgId, opId) in toDeliver)
        {
            _ = DeliverTurnAsync(groupId, msgId, opId, cancellationToken);
        }
        return true;
    }

    public async Task ResumePendingDeliveriesAsync(CancellationToken cancellationToken = default)
    {
        EnsureLoaded();
        foreach (var group in Groups.ToList())
        {
            var room = _store.ReadRoom(group.Id);
            // Settle orphaned Running turns left behind by a previous process crash without dirtying clean rooms.
            var pendingOps = room.PendingDeliveries.Count > 0
                ? room.PendingDeliveries.Select(p => p.OperationId).ToHashSet(StringComparer.Ordinal)
                : null;
            var needsRepair = false;
            foreach (var msg in room.Messages)
            {
                foreach (var turn in msg.Turns)
                {
                    if (turn.Status == BotGroupTurnStatus.Running && (pendingOps is null || !pendingOps.Contains(turn.OperationId)))
                    {
                        needsRepair = true;
                        break;
                    }
                }
                if (needsRepair) break;
            }

            if (needsRepair)
            {
                var repaired = false;
                UpdateRoomTracked(group.Id, doc =>
                {
                    foreach (var msg in doc.Messages)
                    {
                        foreach (var turn in msg.Turns)
                        {
                            if (turn.Status == BotGroupTurnStatus.Running && (pendingOps is null || !pendingOps.Contains(turn.OperationId)))
                            {
                                turn.Status = BotGroupTurnStatus.Stopped;
                                turn.Error ??= "Interrupted before completion.";
                                turn.CompletedAt ??= DateTimeOffset.UtcNow;
                                repaired = true;
                            }
                        }
                    }
                });
                if (repaired)
                {
                    Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, group.Id));
                }
            }
            else
            {
                _roomDigests[group.Id] = RoomDigest.Of(room);
            }

            foreach (var pending in room.PendingDeliveries.ToList())
            {
                await DeliverTurnAsync(group.Id, pending.MessageId, pending.OperationId, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public IReadOnlyList<BotGroupPendingApproval> GetPendingApprovals(string? groupId = null, string? threadId = null)
    {
        var query = _approvals.Values.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(groupId))
        {
            query = query.Where(a => string.Equals(a.GroupId, groupId, StringComparison.Ordinal));
            if (threadId is not null)
            {
                query = query.Where(a => string.Equals(a.ThreadId, threadId, StringComparison.Ordinal));
            }
        }
        return query.ToList();
    }

    public bool RespondApproval(string approvalId, string? optionId)
    {
        if (!_approvals.TryGetValue(approvalId, out var approval)) return false;
        var ok = approval.Respond(optionId);
        if (ok)
        {
            _approvals.TryRemove(approvalId, out _);
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, approval.GroupId, approval.ThreadId));
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, approval.GroupId, approval.ThreadId));
        }
        return ok;
    }

    public string? GetStreamingPreview(string operationId) =>
        _streamingPreviews.TryGetValue(operationId, out var text) ? text : null;

    internal void PublishStreamingPreview(string groupId, string? threadId, string operationId, string previewText)
    {
        _streamingPreviews[operationId] = previewText;
        StreamingUpdated?.Invoke(this, new BotGroupStreamingEventArgs(groupId, threadId, operationId, previewText));
    }

    public IReadOnlyList<BotGroupImpactedFile> GetImpactedFiles(string groupId, string? threadId = null)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null)
        {
            return [];
        }

        var normalizedThread = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        var recorded = DigestOf(groupId).FilesByThread.GetOrAdd(normalizedThread ?? "", _ => CollectPersistedFiles(_store.ReadRoom(groupId), normalizedThread));
        var merged = new Dictionary<string, ImpactedFileAccumulator>(StringComparer.OrdinalIgnoreCase);
        var persistedByChatPath = recorded.ByChatPath;
        foreach (var file in recorded.Files)
        {
            var botDef = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, file.BotId, StringComparison.Ordinal));
            merged[file.Path] = new ImpactedFileAccumulator(
                file.Path,
                file.Kind,
                file.BotId,
                botDef?.Name ?? file.BotName,
                botDef?.Color ?? file.BotColor,
                file.ChatId,
                file.AddedLines,
                file.RemovedLines,
                file.UpdatedAt);
        }

        // Also scan any open live member sessions so edits appear immediately during active turns.
        var roomMembers = group.GetRoomMembers(normalizedThread);
        foreach (var member in roomMembers)
        {
            var liveVm = TryGetLiveAgentTab(member.ChatId);
            if (liveVm is null)
            {
                continue;
            }
            var liveChanges = ExtractLiveFileChanges(liveVm, latestTurnOnly: false);
            if (liveChanges.Count == 0)
            {
                continue;
            }
            var botDef = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            var botName = botDef?.Name ?? member.BotId;
            var botColor = botDef?.Color ?? "#5b5bd6";
            var now = DateTimeOffset.UtcNow;

            foreach (var change in liveChanges)
            {
                var path = change.Path;
                var kind = NormalizeFileChangeKind(change.Kind);
                persistedByChatPath.TryGetValue((member.ChatId, path), out var persisted);
                var deltaAdded = Math.Max(0, change.AddedLines - persisted.Added);
                var deltaRemoved = Math.Max(0, change.RemovedLines - persisted.Removed);

                if (merged.TryGetValue(path, out var acc))
                {
                    if (deltaAdded > 0 || deltaRemoved > 0)
                    {
                        acc.Kind = kind;
                        acc.BotId = member.BotId;
                        acc.BotName = botName;
                        acc.BotColor = botColor;
                        acc.ChatId = member.ChatId;
                        acc.AddedLines += deltaAdded;
                        acc.RemovedLines += deltaRemoved;
                        acc.UpdatedAt = now;
                    }
                }
                else
                {
                    merged[path] = new ImpactedFileAccumulator(
                        path,
                        kind,
                        member.BotId,
                        botName,
                        botColor,
                        member.ChatId,
                        change.AddedLines,
                        change.RemovedLines,
                        now);
                }
            }
        }

        return merged.Values
            .OrderByDescending(v => v.UpdatedAt)
            .ThenBy(v => v.Path, StringComparer.OrdinalIgnoreCase)
            .Select(v => v.ToRecord())
            .ToList();
    }

    // The recorded part of GetImpactedFiles: the same merge as before, over messages already in Sequence order
    // (NormalizeRoom keeps them so), with each turn's own bot name and color standing in until they are resolved.
    private static PersistedFiles CollectPersistedFiles(BotGroupRoomDocument room, string? normalizedThread)
    {
        var merged = new Dictionary<string, ImpactedFileAccumulator>(StringComparer.OrdinalIgnoreCase);
        var byChatPath = new Dictionary<(string ChatId, string Path), (int Added, int Removed)>(ChatPathComparer.Instance);
        foreach (var msg in room.Messages)
        {
            if (!string.Equals(msg.ThreadId, normalizedThread, StringComparison.Ordinal))
            {
                continue;
            }
            foreach (var turn in msg.Turns)
            {
                if (turn.ImpactedFiles is not { Count: > 0 })
                {
                    continue;
                }
                var updatedAt = turn.CompletedAt ?? turn.CreatedAt;
                foreach (var change in turn.ImpactedFiles)
                {
                    if (string.IsNullOrWhiteSpace(change.Path))
                    {
                        continue;
                    }
                    var path = change.Path.Trim();
                    var kind = NormalizeFileChangeKind(change.Kind);
                    if (merged.TryGetValue(path, out var acc))
                    {
                        acc.Kind = kind;
                        acc.BotId = turn.BotId;
                        acc.BotName = turn.BotName;
                        acc.BotColor = turn.BotColor;
                        acc.ChatId = turn.ChatId;
                        acc.AddedLines += change.AddedLines;
                        acc.RemovedLines += change.RemovedLines;
                        if (updatedAt > acc.UpdatedAt)
                        {
                            acc.UpdatedAt = updatedAt;
                        }
                    }
                    else
                    {
                        merged[path] = new ImpactedFileAccumulator(
                            path,
                            kind,
                            turn.BotId,
                            turn.BotName,
                            turn.BotColor,
                            turn.ChatId,
                            change.AddedLines,
                            change.RemovedLines,
                            updatedAt);
                    }

                    var key = (turn.ChatId, path);
                    byChatPath[key] = byChatPath.TryGetValue(key, out var prev)
                        ? (prev.Added + change.AddedLines, prev.Removed + change.RemovedLines)
                        : (change.AddedLines, change.RemovedLines);
                }
            }
        }
        return new PersistedFiles([.. merged.Values.Select(a => a.ToRecord())], byChatPath);
    }

    internal void RecordTurnFileChanges(string groupId, string operationId, IReadOnlyList<BotGroupFileChange> changes)
    {
        if (string.IsNullOrWhiteSpace(groupId) || string.IsNullOrWhiteSpace(operationId) || changes.Count == 0)
        {
            return;
        }
        string? threadId = null;
        var updated = false;
        UpdateRoomTracked(groupId, doc =>
        {
            foreach (var msg in doc.Messages)
            {
                var turn = msg.Turns.FirstOrDefault(t => string.Equals(t.OperationId, operationId, StringComparison.Ordinal));
                if (turn is null) continue;
                threadId = msg.ThreadId;
                turn.ImpactedFiles = NormalizeFileChanges(changes);
                updated = true;
                break;
            }
        });
        if (updated)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
        }
    }

    internal bool RegisterPendingApproval(BotGroupPendingApproval approval)
    {
        if (TryAutoApproveIfAllowed(approval.GroupId, approval.BotId, approval.WarningMessage, approval.Options, approval.Respond))
        {
            return false;
        }
        _approvals[approval.ApprovalId] = approval;
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, approval.GroupId, approval.ThreadId));
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, approval.GroupId, approval.ThreadId));
        return true;
    }

    public int TotalPendingApprovalCount() => _approvals.Count;

    public bool HasWorkingGroups() => Groups.Any(g => IsGroupWorking(g.Id));

    public bool IsGroupWorking(string groupId)
    {
        foreach (var v in _activeOperations.Values)
        {
            if (string.Equals(v.GroupId, groupId, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return DigestOf(groupId).IsWorking;
    }

    // Every change of a room goes through here, so its digest is worked out once per change instead of on every look.
    private BotGroupRoomDocument UpdateRoomTracked(string groupId, Action<BotGroupRoomDocument> mutate) =>
        _store.UpdateRoom(groupId, doc =>
        {
            mutate(doc);
            _roomDigests[groupId] = RoomDigest.Of(doc);
        });

    private RoomDigest DigestOf(string groupId) =>
        _roomDigests.GetOrAdd(groupId, static (id, store) => RoomDigest.Of(store.ReadRoom(id)), _store);

    /// <summary>
    /// What a room's turns amount to, worked out once per change of the room (<see cref="UpdateRoomTracked"/> is the only
    /// writer) rather than by scanning the whole transcript on every look: which members have a turn queued or running,
    /// and, per thread, the files finished turns changed.
    /// </summary>
    private sealed class RoomDigest
    {
        private readonly HashSet<string> _busy;

        private RoomDigest(HashSet<string> busy) => _busy = busy;

        public bool IsWorking => _busy.Count > 0;

        public ConcurrentDictionary<string, PersistedFiles> FilesByThread { get; } = new(StringComparer.Ordinal);

        public bool IsBusy(string? threadId, string botId) => _busy.Contains(Key(threadId, botId));

        public static RoomDigest Of(BotGroupRoomDocument doc)
        {
            var busy = new HashSet<string>(StringComparer.Ordinal);
            var messages = doc.Messages;
            for (var i = 0; i < messages.Count; i++)
            {
                var turns = messages[i].Turns;
                for (var t = 0; t < turns.Count; t++)
                {
                    if (turns[t].Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running)
                    {
                        busy.Add(Key(messages[i].ThreadId, turns[t].BotId));
                    }
                }
            }
            return new RoomDigest(busy);
        }

        private static string Key(string? threadId, string botId) => (threadId ?? "") + "\n" + botId;
    }

    /// <summary>The files a room's recorded turns changed in one thread, merged in transcript order; bot names are resolved when read.</summary>
    private sealed class PersistedFiles(IReadOnlyList<BotGroupImpactedFile> files, Dictionary<(string ChatId, string Path), (int Added, int Removed)> byChatPath)
    {
        public IReadOnlyList<BotGroupImpactedFile> Files { get; } = files;
        public IReadOnlyDictionary<(string ChatId, string Path), (int Added, int Removed)> ByChatPath { get; } = byChatPath;
    }

    public void OpenMemberSessionInspector(string botId, string chatId)
    {
        _bots.OpenChat(botId, chatId);
    }

    public BotGroupMemberLiveActivity? GetMemberLiveActivity(string groupId, string? threadId, string botId)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null)
        {
            return null;
        }
        var member = group.GetRoomMembers(threadId)
            .FirstOrDefault(m => string.Equals(m.BotId, botId, StringComparison.Ordinal));
        if (member is null)
        {
            return null;
        }

        var hasPending = GetPendingApprovals(groupId, threadId)
            .Any(a => string.Equals(a.BotId, botId, StringComparison.Ordinal));
        var isRunning = false;
        string? currentTool = null;
        var toolCount = 0;

        try
        {
            isRunning = DigestOf(groupId).IsBusy(threadId, botId);

            if (TryGetLiveAgentTab(member.ChatId) is { } liveVm)
            {
                var lastTurn = LastAssistantTurn(liveVm.Timeline);
                if (lastTurn is not null)
                {
                    if (lastTurn.IsStreaming)
                    {
                        isRunning = true;
                    }
                    var tools = lastTurn.ToolCalls.ToArray();
                    toolCount = tools.Length;
                    var activeTool = tools.LastOrDefault(t => t.IsRunning) ?? tools.LastOrDefault();
                    if (activeTool is not null && (isRunning || hasPending))
                    {
                        currentTool = !string.IsNullOrWhiteSpace(activeTool.DisplayTitle)
                            ? activeTool.DisplayTitle
                            : activeTool.PrimaryPath;
                    }
                }
            }
        }
        catch (Exception)
        {
            // Defensive: live timeline may mutate concurrently.
        }

        return new BotGroupMemberLiveActivity(
            botId,
            member.ChatId,
            isRunning,
            currentTool,
            toolCount,
            hasPending);
    }

    // From the end: a member session's timeline only grows, and this runs for every streamed preview.
    private static AssistantTurnItem? LastAssistantTurn(AgentTimelineCollection timeline)
    {
        for (var i = timeline.Count - 1; i >= 0; i--)
        {
            if (timeline[i] is AssistantTurnItem turn)
            {
                return turn;
            }
        }
        return null;
    }

    public IReadOnlyList<BotGroupTraceStep> GetMemberTraceSteps(string groupId, string? threadId, string botId)
    {
        EnsureLoaded();
        var group = FindGroup(groupId);
        if (group is null)
        {
            return [];
        }
        var member = group.GetRoomMembers(threadId)
            .FirstOrDefault(m => string.Equals(m.BotId, botId, StringComparison.Ordinal));
        if (member is null)
        {
            return [];
        }

        var steps = new List<BotGroupTraceStep>();
        try
        {
            if (TryGetLiveAgentTab(member.ChatId) is { } liveVm)
            {
                var turns = liveVm.Timeline.ToArray().OfType<AssistantTurnItem>().TakeLast(2).ToList();
                var seq = 0;
                foreach (var turn in turns)
                {
                    var workSteps = turn.WorkSteps.ToArray();
                    foreach (var ws in workSteps)
                    {
                        seq++;
                        if (ws.IsThought && !string.IsNullOrWhiteSpace(ws.ThoughtText))
                        {
                            var text = ws.ThoughtText.Trim();
                            if (text.Length > 1200)
                            {
                                text = text[..1200] + "…";
                            }
                            steps.Add(new BotGroupTraceStep(
                                $"thought-{seq}",
                                IsThought: true,
                                Title: Plugins.PluginText.Get("思考过程", "Thinking"),
                                StatusLabel: ws.IsRunning
                                    ? Plugins.PluginText.Get("进行中", "Running")
                                    : Plugins.PluginText.Get("已完成", "Done"),
                                Body: text,
                                IsRunning: ws.IsRunning,
                                IsFailed: false));
                        }
                        else if (ws.IsTool && ws.Tool is { } tool)
                        {
                            var body = FormatTraceToolBody(tool);
                            var statusLabel = tool.IsRunning
                                ? Plugins.PluginText.Get("进行中", "Running")
                                : tool.IsFailed
                                    ? Plugins.PluginText.Get("失败", "Failed")
                                    : Plugins.PluginText.Get("已完成", "Done");
                            steps.Add(new BotGroupTraceStep(
                                $"tool-{seq}",
                                IsThought: false,
                                Title: string.IsNullOrWhiteSpace(tool.DisplayTitle) ? tool.Kind : tool.DisplayTitle,
                                StatusLabel: statusLabel,
                                Body: body,
                                IsRunning: tool.IsRunning,
                                IsFailed: tool.IsFailed));
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            // Defensive: live timeline may mutate concurrently.
        }

        return steps;
    }

    private static string FormatTraceToolBody(ToolCallItemViewModel tool)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(tool.CommandText))
        {
            parts.Add(tool.CommandText!.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(tool.InputSummary))
        {
            parts.Add(tool.InputSummary!.Trim());
        }
        else if (!string.IsNullOrWhiteSpace(tool.PrimaryPath))
        {
            parts.Add(tool.PrimaryPath!.Trim());
        }

        if (tool.HasDiff && (tool.AddedLines > 0 || tool.RemovedLines > 0))
        {
            parts.Add($"+{tool.AddedLines} / -{tool.RemovedLines}");
        }

        var output = !string.IsNullOrWhiteSpace(tool.Stderr)
            ? tool.Stderr!
            : !string.IsNullOrWhiteSpace(tool.Stdout)
                ? tool.Stdout!
                : tool.OutputText;
        if (!string.IsNullOrWhiteSpace(output))
        {
            var trimmed = output.Trim();
            if (trimmed.Length > 600)
            {
                trimmed = trimmed[..600] + "…";
            }
            parts.Add(trimmed);
        }
        return parts.Count > 0 ? string.Join("\n", parts) : "";
    }

    public string? ResolveHandoffContent(string groupId, BotGroupMessage message)
    {
        if (!message.IsMentionHandoff)
        {
            return null;
        }
        if (!string.IsNullOrWhiteSpace(message.HandoffContent))
        {
            return message.HandoffContent;
        }

        EnsureLoaded();
        var room = _store.ReadRoom(groupId);
        var sourceOpId = message.HandoffSourceOperationId;
        if (string.IsNullOrWhiteSpace(sourceOpId))
        {
            if (message.Id.StartsWith("handoff:", StringComparison.Ordinal))
            {
                var parts = message.Id.Split(':');
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[1]))
                {
                    sourceOpId = parts[1];
                }
            }
            else if (message.Id.StartsWith("handoff-resume:", StringComparison.Ordinal))
            {
                var parts = message.Id.Split(':');
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[1]))
                {
                    var paused = room.Messages.FirstOrDefault(m => string.Equals(m.Id, parts[1], StringComparison.Ordinal));
                    sourceOpId = paused?.PausedSourceOperationId;
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(sourceOpId))
        {
            var sourceTurn = room.Messages
                .SelectMany(m => m.Turns)
                .FirstOrDefault(t => string.Equals(t.OperationId, sourceOpId, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(sourceTurn?.Reply))
            {
                return BotGroupContextBuilder.ExtractHandoffContent(sourceTurn.Reply);
            }
        }

        return null;
    }

    /// <summary>
    /// Internal test/runtime entrypoint to settle a turn's completion directly (used both by live AgentGuiTabViewModel hooks and unit tests).
    /// </summary>
    internal async Task HandleTurnSettledAsync(
        string chatId,
        string? operationId,
        string? finalMarkdown,
        bool cancelled,
        string? error,
        IReadOnlyList<BotGroupFileChange>? impactedFiles = null)
    {
        var resolvedOpId = operationId;
        if (string.IsNullOrWhiteSpace(resolvedOpId))
        {
            resolvedOpId = _activeOperations
                .FirstOrDefault(kv => string.Equals(kv.Value.ChatId, chatId, StringComparison.Ordinal))
                .Key;
        }
        if (string.IsNullOrWhiteSpace(resolvedOpId)) return;
        if (!_activeOperations.TryRemove(resolvedOpId, out var meta)) return;

        _streamingPreviews.TryRemove(resolvedOpId, out _);

        var resolvedFileChanges = impactedFiles is { Count: > 0 }
            ? NormalizeFileChanges(impactedFiles)
            : ExtractLiveFileChangesForChat(meta.ChatId, latestTurnOnly: true);

        var clippedReply = BotGroupContextBuilder.ClipReplyForHistory(finalMarkdown);
        var mayHaveMentions = !cancelled
            && string.IsNullOrWhiteSpace(error)
            && !string.IsNullOrWhiteSpace(finalMarkdown)
            && finalMarkdown.Contains('@');
        BotGroupMessage? updatedMessage = null;
        BotGroupTurn? updatedTurn = null;

        var gate = GateFor(meta.GroupId);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            UpdateRoomTracked(meta.GroupId, doc =>
            {
                var msg = doc.Messages.FirstOrDefault(m => m.Id == meta.MessageId);
                var turn = msg?.Turns.FirstOrDefault(t => t.OperationId == resolvedOpId);
                if (msg is null || turn is null) return;

                if (cancelled)
                {
                    turn.Status = BotGroupTurnStatus.Stopped;
                    if (!string.IsNullOrWhiteSpace(clippedReply)) turn.Reply = clippedReply;
                }
                else if (!string.IsNullOrWhiteSpace(error))
                {
                    turn.Status = BotGroupTurnStatus.Failed;
                    turn.Error = error;
                }
                else
                {
                    turn.Status = BotGroupTurnStatus.Completed;
                    turn.Reply = clippedReply;
                    turn.Error = null;
                    if (!mayHaveMentions && turn.HandedOff is null)
                    {
                        turn.HandedOff = [];
                    }
                }
                if (resolvedFileChanges is { Count: > 0 })
                {
                    turn.ImpactedFiles = resolvedFileChanges;
                }
                turn.CompletedAt = DateTimeOffset.UtcNow;
                updatedMessage = msg;
                updatedTurn = turn;
            });

            if (updatedTurn is { Status: BotGroupTurnStatus.Completed, Reply.Length: > 0 })
            {
                var isVisible = string.Equals(_bots.ActiveGroupId, meta.GroupId, StringComparison.Ordinal)
                    && string.Equals(_bots.ActiveGroupThreadId, meta.ThreadId, StringComparison.Ordinal);
                _store.Update(d =>
                {
                    if (d.Groups.FirstOrDefault(g => g.Id == meta.GroupId) is not { } g) return;
                    g.Latest = new BotGroupLatestPreview
                    {
                        AuthorName = updatedTurn.BotName,
                        Text = SummarizePreview(updatedTurn.Reply!),
                        At = updatedTurn.CompletedAt ?? DateTimeOffset.UtcNow,
                    };
                    if (!isVisible) g.IsUnread = true;
                });
            }
        }
        finally
        {
            gate.Release();
        }

        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, meta.GroupId, meta.ThreadId));
        Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, meta.GroupId, meta.ThreadId));

        if (mayHaveMentions
            && updatedMessage is not null
            && updatedTurn is { Status: BotGroupTurnStatus.Completed })
        {
            await HandOffMentionsAsync(meta.GroupId, updatedMessage.Id, updatedTurn.OperationId, finalMarkdown!).ConfigureAwait(false);
        }
    }

    private async Task DeliverTurnAsync(string groupId, string messageId, string operationId, CancellationToken cancellationToken)
    {
        if (!_inFlightDeliveries.TryAdd(operationId, 0)) return;
        string? threadId = null;
        CancellationTokenSource? opCts = null;
        try
        {
            BotGroupDefinition? group;
            BotDefinition? bot;
            BotGroupTurn? turn;
            string promptEnvelope;
            string roomKey;

            // Atomically verify active status + stop watermark and claim _activeOperations under the group gate
            // so a concurrent StopAsync/StopAllRoomsAsync can never race and get overwritten back to Running.
            var gate = GateFor(groupId);
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                group = FindGroup(groupId);
                var room = _store.ReadRoom(groupId);
                var pending = room.PendingDeliveries.FirstOrDefault(p => p.OperationId == operationId);
                var message = room.Messages.FirstOrDefault(m => m.Id == messageId);
                turn = message?.Turns.FirstOrDefault(t => t.OperationId == operationId);
                if (group is null || pending is null || message is null || turn is null
                    || turn.Status is BotGroupTurnStatus.Stopped or BotGroupTurnStatus.Completed or BotGroupTurnStatus.Failed)
                {
                    ClearPending(groupId, operationId);
                    return;
                }

                threadId = message.ThreadId;
                roomKey = $"bot-group:{groupId}:{threadId ?? "main"}";
                var roomMembers = group.GetRoomMembers(threadId);
                if (!IsTurnActive(roomMembers, message, turn, out var inactiveReason))
                {
                    MarkTurnFailedOrStopped(groupId, messageId, operationId, stopped: true, inactiveReason);
                    ClearPending(groupId, operationId);
                    return;
                }

                bot = _bots.Bots.FirstOrDefault(b => b.Id == turn.BotId);
                if (bot is null || bot.IsPaused)
                {
                    MarkTurnFailedOrStopped(groupId, messageId, operationId, stopped: false, "Bot is paused or unavailable.");
                    ClearPending(groupId, operationId);
                    return;
                }

                var original = message.IsMentionHandoff && !string.IsNullOrWhiteSpace(message.RootRequestId)
                    ? room.Messages.FirstOrDefault(m => m.Id == message.RootRequestId)
                    : null;
                var memberNames = ResolveNamedMembers(roomMembers).Select(m => m.Name).ToList();
                promptEnvelope = BotGroupContextBuilder.BuildTurnPromptEnvelope(
                    group.Name,
                    bot.Name,
                    memberNames,
                    pending.ContextJson,
                    message,
                    original);

                opCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                _operationCts[operationId] = opCts;
                _activeOperations[operationId] = (groupId, threadId, messageId, bot.Id, turn.ChatId);
                MarkTurnRunning(groupId, messageId, operationId);
            }
            finally
            {
                gate.Release();
            }

            ApplyPermissionModeToMember(group, bot, turn.ChatId, resetToDefaultWhenNull: false);

            bool delivered;
            if (DeliverOverride is { } over)
            {
                delivered = await over(bot, turn.ChatId, operationId, promptEnvelope).ConfigureAwait(false);
            }
            else
            {
                delivered = await DeliverToLiveAgentTabAsync(groupId, threadId, bot, turn.ChatId, operationId, promptEnvelope, opCts.Token).ConfigureAwait(false);
            }

            if (opCts.IsCancellationRequested || !_activeOperations.ContainsKey(operationId))
            {
                // Stop ran while DeliverToLiveAgentTabAsync was in flight: make sure any newly-enqueued prompt is cancelled too.
                _activeOperations.TryRemove(operationId, out _);
                ClearPending(groupId, operationId);
                if (delivered)
                {
                    await CancelStoppedTargetsAsync([new StopCancelTarget(bot.Id, turn.ChatId, roomKey)], []).ConfigureAwait(false);
                }
                return;
            }

            if (!delivered)
            {
                _activeOperations.TryRemove(operationId, out _);
                MarkTurnFailedOrStopped(groupId, messageId, operationId, stopped: false, "The bot session did not accept the prompt.");
            }
            ClearPending(groupId, operationId);
        }
        catch (OperationCanceledException) when (opCts?.IsCancellationRequested == true)
        {
            _activeOperations.TryRemove(operationId, out _);
            ClearPending(groupId, operationId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _activeOperations.TryRemove(operationId, out _);
            if (opCts?.IsCancellationRequested != true)
            {
                MarkTurnFailedOrStopped(groupId, messageId, operationId, stopped: false, ex.Message);
            }
            ClearPending(groupId, operationId);
        }
        finally
        {
            if (opCts is not null)
            {
                if (_operationCts.TryGetValue(operationId, out var current) && ReferenceEquals(current, opCts))
                {
                    _operationCts.TryRemove(operationId, out _);
                }
                opCts.Dispose();
            }
            _inFlightDeliveries.TryRemove(operationId, out _);
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
        }
    }

    private async Task<bool> DeliverToLiveAgentTabAsync(
        string groupId,
        string? threadId,
        BotDefinition bot,
        string chatId,
        string operationId,
        string promptEnvelope,
        CancellationToken cancellationToken)
    {
        var item = _bots.GetGroupMemberBackingItem(bot.Id, chatId);
        if (item is null) return false;
        var group = FindGroup(groupId);
        ApplyWorkingDirectory(group, bot, item);
        var effectiveAgentPerm = BotGroupPermissionModes.ToAgentPermissionMode(group?.PermissionMode, bot.PermissionMode);
        if (!string.IsNullOrEmpty(effectiveAgentPerm))
        {
            item.Launch ??= new AgentLaunchOptions();
            item.Launch.Permission = effectiveAgentPerm;
        }
        var backing = _bots.GetBackingProject(bot);
        var registry = _tabs();
        if (registry is null) return false;

        var control = registry.GetOrCreate(backing, item);
        if (control?.DataContext is not ICollabSessionBridge bridge)
        {
            return false;
        }
        if (control.DataContext is AgentGuiTabViewModel guiVm)
        {
            ApplyEffectivePermissionToTab(group, bot, guiVm, resetToDefaultWhenNull: false);
            WireAgentTab(groupId, threadId, bot, chatId, guiVm);
        }

        var roomKey = $"bot-group:{groupId}:{threadId ?? "main"}";
        return await bridge.DeliverCollabPromptAsync(promptEnvelope, threadId: roomKey, taskId: operationId, cancellationToken).ConfigureAwait(false);
    }

    private void WireAgentTab(string groupId, string? threadId, BotDefinition bot, string chatId, AgentGuiTabViewModel vm)
    {
        lock (_wireGate)
        {
            if (_wiredTabs.TryGetValue(chatId, out var existing))
            {
                if (ReferenceEquals(existing.ViewModel, vm))
                {
                    SyncExistingApprovals(groupId, threadId, bot, chatId, vm);
                    return;
                }
                existing.Unsubscribe();
            }

            Action<string, string?> onTurnStarted = (itemId, opId) =>
            {
                if (!string.IsNullOrWhiteSpace(opId) && _activeOperations.TryGetValue(opId, out var meta))
                {
                    MarkTurnRunning(meta.GroupId, meta.MessageId, opId);
                    Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, meta.GroupId, meta.ThreadId));
                }
            };
            Action<string, string?, string> onTurnStreaming = (itemId, opId, markdown) =>
            {
                var targetOp = !string.IsNullOrWhiteSpace(opId)
                    ? opId
                    : _activeOperations.FirstOrDefault(kv => kv.Value.ChatId == itemId).Key;
                if (string.IsNullOrWhiteSpace(targetOp) || !_activeOperations.TryGetValue(targetOp, out var meta)) return;
                PublishStreamingPreview(meta.GroupId, meta.ThreadId, targetOp, markdown);
            };
            Action<string, string?, string?, bool, string?> onTurnFinished = (itemId, opId, finalMarkdown, cancelled, error) =>
            {
                _ = HandleTurnSettledAsync(itemId, opId, finalMarkdown, cancelled, error);
            };
            Action<AgentGuiPendingApproval> onApprovalAdded = approval =>
            {
                var currentBot = _bots.Bots.FirstOrDefault(b => b.Id == bot.Id) ?? bot;
                var wrapped = new BotGroupPendingApproval(
                    approval.ApprovalId,
                    groupId,
                    threadId,
                    currentBot.Id,
                    currentBot.Name,
                    currentBot.Color,
                    chatId,
                    approval.Title,
                    approval.Detail,
                    approval.WarningMessage,
                    approval.Options,
                    approval.TryRespond);
                RegisterPendingApproval(wrapped);
            };
            Action<string> onApprovalCleared = approvalId =>
            {
                if (_approvals.TryRemove(approvalId, out var removed))
                {
                    Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, removed.GroupId, removed.ThreadId));
                    Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, removed.GroupId, removed.ThreadId));
                }
            };

            vm.TurnStarted += onTurnStarted;
            vm.TurnStreaming += onTurnStreaming;
            vm.TurnFinished += onTurnFinished;
            vm.PermissionApprovalAdded += onApprovalAdded;
            vm.PermissionApprovalCleared += onApprovalCleared;

            _wiredTabs[chatId] = new WiredTabRegistration(
                vm,
                onTurnStarted,
                onTurnStreaming,
                onTurnFinished,
                onApprovalAdded,
                onApprovalCleared);

            SyncExistingApprovals(groupId, threadId, bot, chatId, vm);
        }
    }

    private void UnwireMembers(IReadOnlyList<BotGroupMember> members)
    {
        for (var i = 0; i < members.Count; i++)
        {
            UnwireChat(members[i].ChatId);
        }
    }

    private void UnwireChat(string? chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId))
        {
            return;
        }
        lock (_wireGate)
        {
            if (_wiredTabs.TryRemove(chatId, out var existing))
            {
                existing.Unsubscribe();
            }
        }
    }

    private void SyncExistingApprovals(string groupId, string? threadId, BotDefinition bot, string chatId, AgentGuiTabViewModel vm)
    {
        foreach (var approval in vm.PendingApprovals)
        {
            if (approval.IsResolved || _approvals.ContainsKey(approval.ApprovalId)) continue;
            if (TryAutoApproveIfAllowed(groupId, bot.Id, approval.WarningMessage, approval.Options, approval.TryRespond))
            {
                continue;
            }
            _approvals[approval.ApprovalId] = new BotGroupPendingApproval(
                approval.ApprovalId,
                groupId,
                threadId,
                bot.Id,
                bot.Name,
                bot.Color,
                chatId,
                approval.Title,
                approval.Detail,
                approval.WarningMessage,
                approval.Options,
                approval.TryRespond);
        }
    }

    private void PropagateWorkingDirectoryToAllMembers(BotGroupDefinition group)
    {
        var allMembers = new List<BotGroupMember>(group.Members);
        foreach (var thread in group.Threads)
        {
            allMembers.AddRange(thread.Members);
        }

        foreach (var member in allMembers)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            if (bot is null)
            {
                continue;
            }
            var item = _bots.GetGroupMemberBackingItem(bot.Id, member.ChatId);
            if (item is not null)
            {
                ApplyWorkingDirectory(group, bot, item);
            }
        }
    }

    private void PropagatePermissionModeToAllMembers(BotGroupDefinition group, bool resetToDefaultWhenNull)
    {
        var allMembers = new List<BotGroupMember>(group.Members);
        foreach (var thread in group.Threads)
        {
            allMembers.AddRange(thread.Members);
        }

        foreach (var member in allMembers)
        {
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, member.BotId, StringComparison.Ordinal));
            ApplyPermissionModeToMember(group, bot, member.ChatId, resetToDefaultWhenNull);
        }
    }

    private void ApplyPermissionModeToMember(BotGroupDefinition? group, BotDefinition? bot, string chatId, bool resetToDefaultWhenNull)
    {
        var effectiveAgentPerm = BotGroupPermissionModes.ToAgentPermissionMode(group?.PermissionMode, bot?.PermissionMode);
        if (bot is not null)
        {
            var item = _bots.GetGroupMemberBackingItem(bot.Id, chatId);
            if (item is not null)
            {
                ApplyWorkingDirectory(group, bot, item);
                if (!string.IsNullOrEmpty(effectiveAgentPerm))
                {
                    item.Launch ??= new AgentLaunchOptions();
                    item.Launch.Permission = effectiveAgentPerm;
                }
                else if (resetToDefaultWhenNull && item.Launch is not null)
                {
                    item.Launch.Permission = null;
                }
            }
            PermissionModeAppliedOverride?.Invoke(bot.Id, chatId, effectiveAgentPerm);
        }

        var liveVm = TryGetLiveAgentTab(chatId);
        if (liveVm is not null)
        {
            ApplyEffectivePermissionToTab(group, bot, liveVm, resetToDefaultWhenNull);
        }
    }

    private static string? NormalizeWorkingDirectory(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : path.Trim();

    private void ApplyWorkingDirectory(BotGroupDefinition? group, BotDefinition bot, ProjectItem item)
    {
        item.WorkingDirectory = !string.IsNullOrWhiteSpace(bot.WorkingDirectory)
            ? bot.WorkingDirectory.Trim()
            : !string.IsNullOrWhiteSpace(group?.WorkingDirectory)
                ? group.WorkingDirectory.Trim()
                : _bots.GetHomePath(bot);
    }

    private static void ApplyEffectivePermissionToTab(
        BotGroupDefinition? group,
        BotDefinition? bot,
        AgentGuiTabViewModel vm,
        bool resetToDefaultWhenNull)
    {
        var effectiveAgentPerm = BotGroupPermissionModes.ToAgentPermissionMode(group?.PermissionMode, bot?.PermissionMode);
        var targetPerm = !string.IsNullOrEmpty(effectiveAgentPerm)
            ? effectiveAgentPerm
            : (resetToDefaultWhenNull ? PermissionModes.Default : null);
        if (string.IsNullOrEmpty(targetPerm))
        {
            return;
        }
        UiContext.Run(() =>
        {
            if (!string.Equals(vm.Composer.SelectedPermissionId, targetPerm, StringComparison.OrdinalIgnoreCase))
            {
                vm.Composer.SelectedPermissionId = targetPerm;
            }
        });
    }

    private bool TryAutoApproveIfAllowed(
        string groupId,
        string botId,
        string? warningMessage,
        IReadOnlyList<AcpPermissionOption> options,
        Func<string?, bool> respond)
    {
        if (!string.IsNullOrWhiteSpace(warningMessage))
        {
            return false;
        }
        var group = FindGroup(groupId);
        var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
        var effectiveMode = BotGroupPermissionModes.Normalize(group?.PermissionMode)
            ?? BotGroupPermissionModes.Normalize(bot?.PermissionMode);
        if (!string.Equals(effectiveMode, BotGroupPermissionModes.Auto, StringComparison.Ordinal))
        {
            return false;
        }
        var allowOptionId = FindAutoApproveOptionId(options);
        if (string.IsNullOrEmpty(allowOptionId))
        {
            return false;
        }
        return respond(allowOptionId);
    }

    private void AutoApprovePendingForGroup(string groupId)
    {
        var resolvedAny = false;
        foreach (var kv in _approvals.Where(k => string.Equals(k.Value.GroupId, groupId, StringComparison.Ordinal)).ToList())
        {
            var approval = kv.Value;
            if (!string.IsNullOrWhiteSpace(approval.WarningMessage))
            {
                continue;
            }
            var allowOptionId = FindAutoApproveOptionId(approval.Options);
            if (string.IsNullOrEmpty(allowOptionId))
            {
                continue;
            }
            if (approval.Respond(allowOptionId))
            {
                _approvals.TryRemove(kv.Key, out _);
                resolvedAny = true;
            }
        }
        if (resolvedAny)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Approvals, groupId));
        }
    }

    private static string? FindAutoApproveOptionId(IReadOnlyList<AcpPermissionOption> options) =>
        options.FirstOrDefault(o => string.Equals(o.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))?.OptionId
        ?? options.FirstOrDefault(o => string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase))?.OptionId
        ?? options.FirstOrDefault(o => string.Equals(o.Kind, "allow", StringComparison.OrdinalIgnoreCase))?.OptionId;

    private AgentGuiTabViewModel? TryGetLiveAgentTab(string chatId)
    {
        if (string.IsNullOrWhiteSpace(chatId))
        {
            return null;
        }
        if (_wiredTabs.TryGetValue(chatId, out var wired))
        {
            return wired.ViewModel;
        }
        var registry = _tabs();
        if (registry is null)
        {
            return null;
        }
        if (registry.Find(chatId) is Avalonia.Controls.Control ctrl && ctrl.DataContext is AgentGuiTabViewModel found)
        {
            return found;
        }
        return registry.GetOpenAgentGuis()
            .FirstOrDefault(vm => string.Equals(vm.Item.Id, chatId, StringComparison.Ordinal));
    }

    private List<BotGroupFileChange>? ExtractLiveFileChangesForChat(string chatId, bool latestTurnOnly)
    {
        var liveVm = TryGetLiveAgentTab(chatId);
        if (liveVm is null)
        {
            return null;
        }
        var changes = ExtractLiveFileChanges(liveVm, latestTurnOnly);
        return changes.Count > 0 ? changes : null;
    }

    private static List<BotGroupFileChange> ExtractLiveFileChanges(AgentGuiTabViewModel guiVm, bool latestTurnOnly)
    {
        var result = new List<BotGroupFileChange>();
        try
        {
            var timelineSnapshot = guiVm.Timeline.ToArray();
            var turns = timelineSnapshot.OfType<AssistantTurnItem>();
            if (latestTurnOnly)
            {
                var last = turns.LastOrDefault();
                turns = last is null ? [] : [last];
            }

            var byPath = new Dictionary<string, BotGroupFileChange>(StringComparer.OrdinalIgnoreCase);
            foreach (var turn in turns)
            {
                var toolSnapshot = turn.ToolCalls.ToArray();
                foreach (var tc in toolSnapshot)
                {
                    if (string.IsNullOrWhiteSpace(tc.PrimaryPath))
                    {
                        continue;
                    }
                    if (!tc.HasDiff && !IsFileMutatingToolKind(tc.Kind))
                    {
                        continue;
                    }
                    var path = tc.PrimaryPath.Trim();
                    var kind = ClassifyFileChangeKind(tc);
                    if (byPath.TryGetValue(path, out var existing))
                    {
                        existing.Kind = kind;
                        existing.AddedLines += tc.AddedLines;
                        existing.RemovedLines += tc.RemovedLines;
                    }
                    else
                    {
                        var item = new BotGroupFileChange
                        {
                            Path = path,
                            Kind = kind,
                            AddedLines = tc.AddedLines,
                            RemovedLines = tc.RemovedLines,
                        };
                        byPath[path] = item;
                        result.Add(item);
                    }
                }
            }
        }
        catch (Exception)
        {
            // Defensive: live timeline may mutate concurrently.
        }
        return result;
    }

    private static bool IsFileMutatingToolKind(string? kind) =>
        kind is "edit" or "write" or "create" or "delete" or "move";

    private static string ClassifyFileChangeKind(ToolCallItemViewModel tc)
    {
        if (tc.Kind is "delete" or "move" or "create")
        {
            return tc.Kind;
        }
        if (tc.Kind == "write"
            || (tc.RemovedLines == 0 && tc.AddedLines > 0
                && !string.IsNullOrWhiteSpace(tc.Title)
                && (tc.Title.Contains("create", StringComparison.OrdinalIgnoreCase)
                    || tc.Title.Contains("write", StringComparison.OrdinalIgnoreCase))))
        {
            return "create";
        }
        return "edit";
    }

    private static string NormalizeFileChangeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "create" or "write" or "new" or "add" => "create",
        "delete" or "remove" => "delete",
        "move" or "rename" => "move",
        _ => "edit",
    };

    private static List<BotGroupFileChange> NormalizeFileChanges(IReadOnlyList<BotGroupFileChange> source)
    {
        var byPath = new Dictionary<string, BotGroupFileChange>(StringComparer.OrdinalIgnoreCase);
        var list = new List<BotGroupFileChange>(source.Count);
        foreach (var raw in source)
        {
            if (string.IsNullOrWhiteSpace(raw.Path))
            {
                continue;
            }
            var path = raw.Path.Trim();
            var kind = NormalizeFileChangeKind(raw.Kind);
            if (byPath.TryGetValue(path, out var existing))
            {
                existing.Kind = kind;
                existing.AddedLines += raw.AddedLines;
                existing.RemovedLines += raw.RemovedLines;
            }
            else
            {
                var item = new BotGroupFileChange
                {
                    Path = path,
                    Kind = kind,
                    AddedLines = raw.AddedLines,
                    RemovedLines = raw.RemovedLines,
                };
                byPath[path] = item;
                list.Add(item);
            }
        }
        return list;
    }

    private sealed class ImpactedFileAccumulator(
        string path,
        string kind,
        string botId,
        string botName,
        string botColor,
        string chatId,
        int addedLines,
        int removedLines,
        DateTimeOffset updatedAt)
    {
        public string Path { get; } = path;
        public string Kind { get; set; } = kind;
        public string BotId { get; set; } = botId;
        public string BotName { get; set; } = botName;
        public string BotColor { get; set; } = botColor;
        public string ChatId { get; set; } = chatId;
        public int AddedLines { get; set; } = addedLines;
        public int RemovedLines { get; set; } = removedLines;
        public DateTimeOffset UpdatedAt { get; set; } = updatedAt;

        public BotGroupImpactedFile ToRecord() => new(
            Path,
            Kind,
            BotId,
            BotName,
            BotColor,
            ChatId,
            AddedLines,
            RemovedLines,
            UpdatedAt);
    }

    private sealed class ChatPathComparer : IEqualityComparer<(string ChatId, string Path)>
    {
        public static ChatPathComparer Instance { get; } = new();

        public bool Equals((string ChatId, string Path) x, (string ChatId, string Path) y) =>
            string.Equals(x.ChatId, y.ChatId, StringComparison.Ordinal)
            && string.Equals(x.Path, y.Path, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((string ChatId, string Path) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.ChatId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Path));
    }

    private async Task HandOffMentionsAsync(string groupId, string sourceMessageId, string sourceOperationId, string fullReply)
    {
        var toDeliver = new List<(string MessageId, string OperationId)>();
        string? threadId = null;

        var gate = GateFor(groupId);
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var group = FindGroup(groupId);
            if (group is null) return;
            var room = _store.ReadRoom(groupId);
            var sourceMessage = room.Messages.FirstOrDefault(m => m.Id == sourceMessageId);
            var sourceTurn = sourceMessage?.Turns.FirstOrDefault(t => t.OperationId == sourceOperationId);
            if (sourceMessage is null || sourceTurn is null || sourceTurn.HandedOff is not null) return;

            threadId = sourceMessage.ThreadId;
            var rootReqId = sourceMessage.EffectiveRootRequestId;
            var rootSeq = sourceMessage.EffectiveRootSequence;
            var roomMembers = group.GetRoomMembers(threadId);

            // Speaker must still be an active member past Stop watermark.
            if (!IsMemberActiveForRoot(roomMembers, sourceTurn.BotId, rootSeq, sourceTurn.ChatId))
            {
                MarkHandedOff(groupId, sourceMessageId, sourceOperationId, []);
                return;
            }

            var namedMembers = ResolveNamedMembers(roomMembers);
            var mentioned = BotGroupMentionParser.ExtractReplyMentions(fullReply, namedMembers, sourceTurn.BotId)
                .Where(m => IsMemberActiveForRoot(roomMembers, m.BotId, rootSeq))
                .Where(m => _bots.Bots.Any(b => b.Id == m.BotId && !b.IsPaused))
                .ToList();

            var targetIds = mentioned.Select(m => m.BotId).ToList();
            if (targetIds.Count == 0)
            {
                MarkHandedOff(groupId, sourceMessageId, sourceOperationId, []);
                return;
            }

            var nextHop = sourceMessage.HopDepth + 1;
            if (nextHop > group.MaxHops)
            {
                var now = DateTimeOffset.UtcNow;
                UpdateRoomTracked(groupId, doc =>
                {
                    if (doc.Messages.FirstOrDefault(m => m.Id == sourceMessageId)?.Turns.FirstOrDefault(t => t.OperationId == sourceOperationId) is { } st)
                    {
                        st.HandedOff = targetIds;
                    }
                    var pauseId = $"hop-limit:{sourceOperationId}";
                    if (doc.Messages.Any(m => m.Id == pauseId)) return;
                    doc.Messages.Add(new BotGroupMessage
                    {
                        Id = pauseId,
                        GroupId = groupId,
                        ThreadId = threadId,
                        Sequence = doc.NextSequence++,
                        IsOwner = false,
                        AuthorBotId = sourceTurn.BotId,
                        AuthorBotName = sourceTurn.BotName,
                        Text = $"Auto handoff paused after {group.MaxHops} hops.",
                        RootRequestId = rootReqId,
                        RootSequence = rootSeq,
                        HopDepth = nextHop,
                        RequesterBotId = sourceTurn.BotId,
                        RequesterBotName = sourceTurn.BotName,
                        PausedByHopLimit = true,
                        PausedTargetBotIds = targetIds,
                        PausedSourceOperationId = sourceOperationId,
                        CreatedAt = now,
                    });
                });
                Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
                return;
            }

            var roomHistory = room.Messages
                .Where(m => string.Equals(m.ThreadId, threadId, StringComparison.Ordinal))
                .TakeLast(40)
                .ToList();
            var reserved = ReserveTurns(roomMembers, roomHistory, targetIds, out var contexts);

            // Guarantee each woken member sees the naming excerpt around its @mention.
            foreach (var wokenTurn in reserved)
            {
                var mentionStart = mentioned.FirstOrDefault(m => m.BotId == wokenTurn.BotId)?.Start ?? 0;
                var baseCtx = contexts.GetValueOrDefault(wokenTurn.OperationId, "[]");
                contexts[wokenTurn.OperationId] = BotGroupContextBuilder.WithNamingReply(baseCtx, sourceTurn, fullReply, mentionStart);
            }

            var handoffNow = DateTimeOffset.UtcNow;
            UpdateRoomTracked(groupId, doc =>
            {
                if (doc.Messages.FirstOrDefault(m => m.Id == sourceMessageId)?.Turns.FirstOrDefault(t => t.OperationId == sourceOperationId) is { } st)
                {
                    st.HandedOff = targetIds;
                }
                foreach (var wokenTurn in reserved)
                {
                    var lineId = $"handoff:{sourceOperationId}:{wokenTurn.BotId}";
                    if (doc.Messages.Any(m => m.Id == lineId)) continue;
                    var mentionStart = mentioned.FirstOrDefault(m => m.BotId == wokenTurn.BotId)?.Start ?? 0;
                    var msg = new BotGroupMessage
                    {
                        Id = lineId,
                        GroupId = groupId,
                        ThreadId = threadId,
                        Sequence = doc.NextSequence++,
                        IsOwner = false,
                        AuthorBotId = sourceTurn.BotId,
                        AuthorBotName = sourceTurn.BotName,
                        Text = $"{sourceTurn.BotName} asked {wokenTurn.BotName}",
                        RootRequestId = rootReqId,
                        RootSequence = rootSeq,
                        HopDepth = nextHop,
                        RequesterBotId = sourceTurn.BotId,
                        RequesterBotName = sourceTurn.BotName,
                        IsMentionHandoff = true,
                        HandoffSourceOperationId = sourceOperationId,
                        HandoffContent = BotGroupContextBuilder.ExtractHandoffContent(fullReply, mentionStart),
                        Turns = [wokenTurn],
                        CreatedAt = handoffNow,
                    };
                    doc.Messages.Add(msg);
                    doc.PendingDeliveries.Add(new BotGroupPendingDelivery
                    {
                        OperationId = wokenTurn.OperationId,
                        MessageId = msg.Id,
                        GroupId = groupId,
                        ThreadId = threadId,
                        ContextJson = contexts.GetValueOrDefault(wokenTurn.OperationId, "[]"),
                        CreatedAt = handoffNow,
                    });
                    toDeliver.Add((msg.Id, wokenTurn.OperationId));
                }
            });
        }
        finally
        {
            gate.Release();
        }

        if (toDeliver.Count > 0)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Messages, groupId, threadId));
            foreach (var (msgId, opId) in toDeliver)
            {
                _ = DeliverTurnAsync(groupId, msgId, opId, CancellationToken.None);
            }
        }
    }

    private readonly record struct StopCancelTarget(string BotId, string ChatId, string RoomKey);

    private (List<StopCancelTarget> Targets, List<BotGroupPendingApproval> ClearedApprovals) StopRoomLocked(
        BotGroupDefinition group,
        string? threadId,
        string? botId)
    {
        var normalizedThread = string.IsNullOrWhiteSpace(threadId) ? null : threadId;
        var room = _store.ReadRoom(group.Id);
        var maxSeq = room.Messages
            .Where(m => string.Equals(m.ThreadId, normalizedThread, StringComparison.Ordinal))
            .Select(m => m.Sequence)
            .DefaultIfEmpty(0)
            .Max();

        var stopAllInRoom = string.IsNullOrWhiteSpace(botId);
        var affectedMembers = group.GetRoomMembers(normalizedThread)
            .Where(m => stopAllInRoom || string.Equals(m.BotId, botId, StringComparison.Ordinal))
            .ToList();
        var affectedChatIds = affectedMembers.Select(m => m.ChatId).ToHashSet(StringComparer.Ordinal);
        var extraTargets = new Dictionary<string, string>(StringComparer.Ordinal);

        _store.Update(d =>
        {
            if (d.Groups.FirstOrDefault(g => g.Id == group.Id) is not { } target) return;
            var list = target.GetRoomMembers(normalizedThread);
            foreach (var m in list)
            {
                if (stopAllInRoom || string.Equals(m.BotId, botId, StringComparison.Ordinal))
                {
                    m.StoppedThroughSequence = Math.Max(m.StoppedThroughSequence, maxSeq);
                }
            }
        });

        var roomKey = $"bot-group:{group.Id}:{normalizedThread ?? "main"}";
        UpdateRoomTracked(group.Id, doc =>
        {
            foreach (var msg in doc.Messages.Where(m => string.Equals(m.ThreadId, normalizedThread, StringComparison.Ordinal)))
            {
                foreach (var turn in msg.Turns)
                {
                    if (!stopAllInRoom && !affectedChatIds.Contains(turn.ChatId)) continue;
                    if (turn.Status is BotGroupTurnStatus.Queued or BotGroupTurnStatus.Running)
                    {
                        turn.Status = BotGroupTurnStatus.Stopped;
                        turn.CompletedAt = DateTimeOffset.UtcNow;
                        _activeOperations.TryRemove(turn.OperationId, out _);
                        _streamingPreviews.TryRemove(turn.OperationId, out _);
                        CancelOperationToken(turn.OperationId);
                        doc.PendingDeliveries.RemoveAll(p => p.OperationId == turn.OperationId);
                        if (!affectedChatIds.Contains(turn.ChatId) && !string.IsNullOrWhiteSpace(turn.ChatId))
                        {
                            extraTargets.TryAdd(turn.ChatId, turn.BotId);
                        }
                    }
                }
            }

            if (stopAllInRoom)
            {
                doc.PendingDeliveries.RemoveAll(p =>
                    string.Equals(p.ThreadId, normalizedThread, StringComparison.Ordinal));
            }
        });

        // Clean any stray in-memory active operations for this scope.
        foreach (var kv in _activeOperations.ToList())
        {
            var meta = kv.Value;
            if (!string.Equals(meta.GroupId, group.Id, StringComparison.Ordinal)) continue;
            if (!string.Equals(meta.ThreadId, normalizedThread, StringComparison.Ordinal)) continue;
            if (!stopAllInRoom && !string.Equals(meta.BotId, botId, StringComparison.Ordinal)) continue;
            _activeOperations.TryRemove(kv.Key, out _);
            _streamingPreviews.TryRemove(kv.Key, out _);
            CancelOperationToken(kv.Key);
            if (!affectedChatIds.Contains(meta.ChatId) && !string.IsNullOrWhiteSpace(meta.ChatId))
            {
                extraTargets.TryAdd(meta.ChatId, meta.BotId);
            }
        }

        // Remove matching pending approvals so blocked tool-approval waits unblock immediately.
        var clearedApprovals = new List<BotGroupPendingApproval>();
        foreach (var kv in _approvals.ToList())
        {
            var ap = kv.Value;
            if (!string.Equals(ap.GroupId, group.Id, StringComparison.Ordinal)) continue;
            if (!string.Equals(ap.ThreadId, normalizedThread, StringComparison.Ordinal)) continue;
            if (!stopAllInRoom && !string.Equals(ap.BotId, botId, StringComparison.Ordinal)) continue;
            if (_approvals.TryRemove(kv.Key, out var removed))
            {
                clearedApprovals.Add(removed);
            }
        }

        var targets = new List<StopCancelTarget>(affectedMembers.Count + extraTargets.Count);
        foreach (var member in affectedMembers)
        {
            targets.Add(new StopCancelTarget(member.BotId, member.ChatId, roomKey));
        }
        foreach (var (chatId, targetBotId) in extraTargets)
        {
            targets.Add(new StopCancelTarget(targetBotId, chatId, roomKey));
        }
        return (targets, clearedApprovals);
    }

    private async Task StopRoomLockedAsync(BotGroupDefinition group, string? threadId, string? botId, CancellationToken cancellationToken)
    {
        var (targets, clearedApprovals) = StopRoomLocked(group, threadId, botId);
        await CancelStoppedTargetsAsync(targets, clearedApprovals).ConfigureAwait(false);
    }

    private async Task CancelStoppedTargetsAsync(
        IReadOnlyList<StopCancelTarget> targets,
        IReadOnlyList<BotGroupPendingApproval> clearedApprovals)
    {
        foreach (var approval in clearedApprovals)
        {
            try { approval.Respond(null); } catch { }
        }

        if (targets.Count == 0) return;

        var seen = new HashSet<(string ChatId, string RoomKey)>();
        var tasks = new List<Task>(targets.Count);
        foreach (var target in targets)
        {
            if (!seen.Add((target.ChatId, target.RoomKey))) continue;
            tasks.Add(CancelSingleTargetAsync(target));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task CancelSingleTargetAsync(StopCancelTarget target)
    {
        try
        {
            if (StopOverride is { } stopOver)
            {
                await stopOver(target.BotId, target.ChatId).ConfigureAwait(false);
                return;
            }
            var bridge = TryGetLiveBridge(target.ChatId);
            if (bridge is not null)
            {
                bridge.CancelQueuedCollabPrompts(threadId: target.RoomKey);
                await bridge.CancelActiveTurnAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort cancellation: never let one member block stopping the remaining members.
        }
    }

    private ICollabSessionBridge? TryGetLiveBridge(string chatId)
    {
        if (TryGetLiveAgentTab(chatId) is { } liveVm)
        {
            return liveVm;
        }
        if (_tabs()?.Find(chatId) is Avalonia.Controls.Control avaloniaControl
            && avaloniaControl.DataContext is ICollabSessionBridge bridge)
        {
            return bridge;
        }
        return null;
    }

    private void CancelOperationToken(string operationId)
    {
        if (_operationCts.TryGetValue(operationId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private List<BotGroupTurn> ReserveTurns(
        IReadOnlyList<BotGroupMember> roomMembers,
        IReadOnlyList<BotGroupMessage> roomHistory,
        IReadOnlyList<string> targetBotIds,
        out Dictionary<string, string> contexts)
    {
        contexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var turns = new List<BotGroupTurn>(targetBotIds.Count);
        foreach (var botId in targetBotIds)
        {
            var member = roomMembers.FirstOrDefault(m => string.Equals(m.BotId, botId, StringComparison.Ordinal));
            var bot = _bots.Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal));
            if (member is null || bot is null) continue;

            var opId = Guid.NewGuid().ToString("N");
            contexts[opId] = BotGroupContextBuilder.BuildIncrementalContextJson(roomHistory, member);
            turns.Add(new BotGroupTurn
            {
                OperationId = opId,
                BotId = bot.Id,
                BotName = bot.Name,
                BotColor = bot.Color,
                BotIcon = bot.Icon,
                AgentId = bot.AgentId,
                ChatId = member.ChatId,
                Status = BotGroupTurnStatus.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }
        return turns;
    }

    private void SyncRoomMembers(
        string groupId,
        string? threadId,
        string roomLabel,
        List<BotGroupMember> members,
        List<string> formerChatIds,
        List<string> desiredBotIds)
    {
        var desiredSet = desiredBotIds.ToHashSet(StringComparer.Ordinal);
        for (var i = members.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(members[i].BotId))
            {
                var removedChatId = members[i].ChatId;
                if (!formerChatIds.Contains(removedChatId, StringComparer.Ordinal))
                {
                    formerChatIds.Add(removedChatId);
                }
                members.RemoveAt(i);
                UnwireChat(removedChatId);
            }
        }
        foreach (var botId in desiredBotIds)
        {
            if (members.Any(m => string.Equals(m.BotId, botId, StringComparison.Ordinal))) continue;
            var chat = _bots.CreateGroupMemberChat(botId, groupId, threadId, $"{roomLabel} (Group)");
            if (chat is not null)
            {
                members.Add(new BotGroupMember { BotId = botId, ChatId = chat.Id });
            }
        }
    }

    private void ApplyWorkingDirectoryForBot(BotDefinition bot)
    {
        foreach (var group in _store.Current.Groups)
        {
            foreach (var member in group.Members)
            {
                if (!string.Equals(member.BotId, bot.Id, StringComparison.Ordinal)) continue;
                if (_bots.GetGroupMemberBackingItem(bot.Id, member.ChatId) is { } item)
                {
                    ApplyWorkingDirectory(group, bot, item);
                }
            }
            foreach (var thread in group.Threads)
            {
                foreach (var member in thread.Members)
                {
                    if (!string.Equals(member.BotId, bot.Id, StringComparison.Ordinal)) continue;
                    if (_bots.GetGroupMemberBackingItem(bot.Id, member.ChatId) is { } item)
                    {
                        ApplyWorkingDirectory(group, bot, item);
                    }
                }
            }
        }
    }

    private void OnBotsChanged(object? sender, BotChangedEventArgs e)
    {
        if (e.Kind != BotChangeKind.Bots || e.Bot is null) return;
        // If the bot still exists, re-resolve its member session directories: a bot-level override wins over the group's.
        if (_bots.Bots.FirstOrDefault(b => b.Id == e.Bot.Id) is { } existingBot)
        {
            ApplyWorkingDirectoryForBot(existingBot);
            return;
        }

        // If a bot was deleted, cascade-remove it from every group (preserving former chat ids for history).
        var removedId = e.Bot.Id;

        var changedGroups = new List<string>();
        var removedChatIds = new List<string>();
        _store.Update(d =>
        {
            foreach (var group in d.Groups)
            {
                var touched = RemoveBotFromMemberList(group.Members, group.FormerChatIds, removedId, removedChatIds);
                foreach (var thread in group.Threads)
                {
                    touched |= RemoveBotFromMemberList(thread.Members, thread.FormerChatIds, removedId, removedChatIds);
                }
                if (touched)
                {
                    group.ReplyMode = NormalizeReplyMode(group.ReplyMode, group.Members);
                    group.Revision++;
                    changedGroups.Add(group.Id);
                }
            }
        });

        foreach (var chatId in removedChatIds)
        {
            UnwireChat(chatId);
        }

        foreach (var gid in changedGroups)
        {
            Changed?.Invoke(this, new BotGroupChangedEventArgs(BotGroupChangeKind.Groups, gid));
        }
    }

    private static bool RemoveBotFromMemberList(List<BotGroupMember> members, List<string> former, string botId, List<string> removedChatIds)
    {
        var removed = false;
        for (var i = members.Count - 1; i >= 0; i--)
        {
            if (string.Equals(members[i].BotId, botId, StringComparison.Ordinal))
            {
                var chatId = members[i].ChatId;
                if (!former.Contains(chatId, StringComparer.Ordinal))
                {
                    former.Add(chatId);
                }
                removedChatIds.Add(chatId);
                members.RemoveAt(i);
                removed = true;
            }
        }
        return removed;
    }

    private IReadOnlyList<BotGroupNamedMember> ResolveNamedMembers(IReadOnlyList<BotGroupMember> members)
    {
        var list = new List<BotGroupNamedMember>(members.Count);
        foreach (var m in members)
        {
            var bot = _bots.Bots.FirstOrDefault(b => b.Id == m.BotId);
            if (bot is not null)
            {
                list.Add(new BotGroupNamedMember(bot.Id, bot.Name));
            }
        }
        return list;
    }

    private static bool IsMemberActiveForRoot(
        IReadOnlyList<BotGroupMember> roomMembers,
        string botId,
        long rootSequence,
        string? requiredChatId = null) =>
        roomMembers.Any(m =>
            string.Equals(m.BotId, botId, StringComparison.Ordinal)
            && (requiredChatId is null || string.Equals(m.ChatId, requiredChatId, StringComparison.Ordinal))
            && m.StoppedThroughSequence < rootSequence);

    private static bool IsTurnActive(
        IReadOnlyList<BotGroupMember> roomMembers,
        BotGroupMessage message,
        BotGroupTurn turn,
        out string reason)
    {
        var member = roomMembers.FirstOrDefault(m => string.Equals(m.ChatId, turn.ChatId, StringComparison.Ordinal));
        if (member is null)
        {
            reason = "Bot is no longer a member of this group.";
            return false;
        }
        if (member.StoppedThroughSequence >= message.EffectiveRootSequence)
        {
            reason = "Stopped by owner.";
            return false;
        }
        reason = "";
        return true;
    }

    private void MarkTurnRunning(string groupId, string messageId, string operationId)
    {
        var currentRoom = _store.ReadRoom(groupId);
        var needsUpdate = false;
        var messages = currentRoom.Messages;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (string.Equals(messages[i].Id, messageId, StringComparison.Ordinal))
            {
                var turns = messages[i].Turns;
                for (var t = 0; t < turns.Count; t++)
                {
                    if (string.Equals(turns[t].OperationId, operationId, StringComparison.Ordinal))
                    {
                        needsUpdate = turns[t].Status == BotGroupTurnStatus.Queued;
                        break;
                    }
                }
                break;
            }
        }
        if (!needsUpdate) return;

        UpdateRoomTracked(groupId, doc =>
        {
            for (var i = doc.Messages.Count - 1; i >= 0; i--)
            {
                var m = doc.Messages[i];
                if (!string.Equals(m.Id, messageId, StringComparison.Ordinal)) continue;
                for (var t = 0; t < m.Turns.Count; t++)
                {
                    if (string.Equals(m.Turns[t].OperationId, operationId, StringComparison.Ordinal)
                        && m.Turns[t].Status == BotGroupTurnStatus.Queued)
                    {
                        m.Turns[t].Status = BotGroupTurnStatus.Running;
                    }
                }
                break;
            }
        });
    }

    private void MarkTurnFailedOrStopped(string groupId, string messageId, string operationId, bool stopped, string? error)
    {
        UpdateRoomTracked(groupId, doc =>
        {
            for (var i = doc.Messages.Count - 1; i >= 0; i--)
            {
                var m = doc.Messages[i];
                if (!string.Equals(m.Id, messageId, StringComparison.Ordinal)) continue;
                for (var t = 0; t < m.Turns.Count; t++)
                {
                    if (string.Equals(m.Turns[t].OperationId, operationId, StringComparison.Ordinal))
                    {
                        m.Turns[t].Status = stopped ? BotGroupTurnStatus.Stopped : BotGroupTurnStatus.Failed;
                        m.Turns[t].Error = error;
                        m.Turns[t].CompletedAt = DateTimeOffset.UtcNow;
                        break;
                    }
                }
                break;
            }
        });
    }

    private void MarkHandedOff(string groupId, string messageId, string operationId, List<string> targets)
    {
        UpdateRoomTracked(groupId, doc =>
        {
            for (var i = doc.Messages.Count - 1; i >= 0; i--)
            {
                var m = doc.Messages[i];
                if (!string.Equals(m.Id, messageId, StringComparison.Ordinal)) continue;
                for (var t = 0; t < m.Turns.Count; t++)
                {
                    if (string.Equals(m.Turns[t].OperationId, operationId, StringComparison.Ordinal))
                    {
                        m.Turns[t].HandedOff = targets;
                        break;
                    }
                }
                break;
            }
        });
    }

    private void ClearPending(string groupId, string operationId)
    {
        var pending = _store.ReadRoom(groupId).PendingDeliveries;
        var found = false;
        for (var i = 0; i < pending.Count; i++)
        {
            if (string.Equals(pending[i].OperationId, operationId, StringComparison.Ordinal))
            {
                found = true;
                break;
            }
        }
        if (!found) return;
        UpdateRoomTracked(groupId, doc => doc.PendingDeliveries.RemoveAll(p => string.Equals(p.OperationId, operationId, StringComparison.Ordinal)));
    }

    private void ClearApprovalsForGroup(string groupId)
    {
        foreach (var kv in _approvals.Where(k => string.Equals(k.Value.GroupId, groupId, StringComparison.Ordinal)).ToList())
        {
            _approvals.TryRemove(kv.Key, out _);
        }
    }

    private bool ClearApprovalsForThread(string groupId, string threadId)
    {
        var removed = false;
        foreach (var kv in _approvals.Where(k =>
                     string.Equals(k.Value.GroupId, groupId, StringComparison.Ordinal)
                     && string.Equals(k.Value.ThreadId, threadId, StringComparison.Ordinal)).ToList())
        {
            removed |= _approvals.TryRemove(kv.Key, out _);
        }
        return removed;
    }

    private static BotGroupReplyMode NormalizeReplyMode(BotGroupReplyMode? mode, IReadOnlyList<BotGroupMember> members)
    {
        if (mode is null) return new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions };
        if (mode.Kind == BotGroupReplyModeKind.Bot
            && (string.IsNullOrWhiteSpace(mode.BotId) || members.All(m => m.BotId != mode.BotId)))
        {
            return new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions };
        }
        return mode.Clone();
    }

    private static string SummarizePreview(string text)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length > 200 ? single[..200] + "…" : single;
    }

    private static string SummarizeTitle(string text)
    {
        var firstLine = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? text.Trim();
        return firstLine.Length > 80 ? firstLine[..80] : firstLine;
    }

    private SemaphoreSlim GateFor(string groupId) =>
        _groupLocks.GetOrAdd(groupId, _ => new SemaphoreSlim(1, 1));

    public void Dispose()
    {
        _bots.Changed -= OnBotsChanged;
        lock (_wireGate)
        {
            foreach (var reg in _wiredTabs.Values)
            {
                reg.Unsubscribe();
            }
            _wiredTabs.Clear();
        }
        foreach (var gate in _groupLocks.Values)
        {
            gate.Dispose();
        }
        _groupLocks.Clear();
    }
}
