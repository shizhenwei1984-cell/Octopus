using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Avalonia.Threading;
using Octopus.App.AgentGui;
using Octopus.App.Common.Mentions;
using Octopus.App.Localization;
using Octopus.App.Workspace;
using Octopus.Core.Projects;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.App.Remote;

/// <summary>
/// The GUI conversations of this computer as devices see them (design/ui/移动端功能扩展方案.html ④, G-A). The
/// conversation stays in its tab here: a device gets a flattened copy of the tab's timeline and sends prompts, answers
/// and choices back through the same paths the tab's own controls use, so the computer and the device share one
/// conversation. Everything here runs on the UI thread, where the tab's view model lives.
/// </summary>
internal sealed class HostConversations(ITabContentRegistry tabs)
{
    /// <summary>How long changes collect before the devices are told once.</summary>
    internal static readonly TimeSpan CoalesceDelay = TimeSpan.FromMilliseconds(100);

    // One wire message is at most a megabyte (SecureChannel.MaxMessageLength); what a conversation sends stays well
    // below it, whatever the agent printed.
    private const int MessageBudget = 768 * 1024;
    private const int EntryBudget = 256 * 1024;

    // Ids for the life of a timeline item or queued prompt on this computer, the same for every device and every attachment.
    private static readonly ConditionalWeakTable<AgentTimelineItem, string> Ids = new();
    private static readonly ConditionalWeakTable<QueuedPrompt, string> QueuedIds = new();
    private static long s_lastId;
    private static long s_lastQueuedId;

    private readonly Dictionary<string, Conversation> _conversations = new(StringComparer.Ordinal);

    /// <summary>True when any attached GUI agent conversation currently has an active turn running.</summary>
    public bool HasActiveAgentTurns => _conversations.Values.Any(static c => c.IsTurnActive);

    public IAcpAttachment Attach(Project project, ProjectItem item, Action<AcpUpdateMessage> updated)
    {
        var model = ModelOf(project, item);
        if (_conversations.TryGetValue(item.Id, out var conversation) && !ReferenceEquals(conversation.Model, model))
        {
            // The tab was closed and built again: the old view model says nothing any more.
            conversation.Stop();
            conversation = null;
        }
        if (conversation is null)
        {
            conversation = new Conversation(this, item.Id, model);
            _conversations[item.Id] = conversation;
        }
        return conversation.Add(updated);
    }

    public async Task PromptAsync(Project project, ProjectItem item, string text, IReadOnlyList<string> attachments,
        IReadOnlyList<AcpMentionMessage>? mentions = null, bool immediate = false, string? collabDeliveryId = null,
        string? collabSenderDevice = null)
    {
        var model = ModelOf(project, item);
        // Only sessions and agents, and only tokens the text really contains: the rest of the prompt path trusts them.
        var tokens = (mentions ?? [])
            .Where(m => Octopus.Core.Agents.CollabMentionKinds.IsCollab(m.Kind) && !string.IsNullOrWhiteSpace(m.TargetId)
                && m.Text.StartsWith('@') && text.Contains(m.Text, StringComparison.Ordinal))
            .Select(m => new MentionToken(m.Kind, m.TargetId, m.Text, m.AgentId))
            .ToList();
        if (!await model.SendExternalPromptAsync(text, attachments, tokens, immediate, collabDeliveryId, collabSenderDevice))
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "The agent is not connected on the host yet.");
        }
    }

    public AcpMentionTargetsMessage ListMentionTargets(Project project, ProjectItem item, string query)
    {
        var model = ModelOf(project, item);
        var result = new AcpMentionTargetsMessage();
        foreach (var suggestion in model.ListCollabMentionSuggestions(query))
        {
            result.Targets.Add(new AcpMentionTargetMessage
            {
                Kind = suggestion.Kind,
                TargetId = suggestion.TargetId,
                Name = suggestion.IsSession ? model.MentionAgentName(suggestion) : suggestion.RelativePath,
                Detail = suggestion.IsSession ? suggestion.RelativePath : null,
                AgentId = suggestion.AgentId,
                Subtitle = suggestion.Subtitle,
            });
        }
        return result;
    }

    public Task CancelAsync(Project project, ProjectItem item) =>
        CancelAsync(project, item, collabThreadId: null, collabTaskId: null, collabDeliveryId: null);

    public Task CancelAsync(
        Project project,
        ProjectItem item,
        string? collabThreadId,
        string? collabTaskId,
        string? collabDeliveryId)
    {
        var model = ModelOf(project, item);
        var target = new Collab.CollabTurnRef(collabThreadId, collabTaskId, collabDeliveryId);
        if (target.HasIdentity)
        {
            // Collaboration cancellation removes matching queued prompts first, then checks the host's active turn identity.
            var bridge = (Collab.ICollabSessionBridge)model;
            var removedQueued = bridge.CancelQueuedCollabPrompts(target);
            if (string.IsNullOrWhiteSpace(collabDeliveryId) || removedQueued == 0)
            {
                _ = bridge.CancelActiveTurnAsync(target);
            }
            return Task.CompletedTask;
        }
        // Like the stop button: the turn settles in its own time; the device sees it in the updates.
        _ = model.CancelTurnAsync();
        return Task.CompletedTask;
    }

    public void Respond(Project project, ProjectItem item, AcpRespondMessage answer)
    {
        var model = ModelOf(project, item);
        var card = model.Timeline.FirstOrDefault(entry => Ids.TryGetValue(entry, out var id) && id == answer.EntryId)
            ?? throw new RemoteException(RemoteMethods.NotFound, "That card is no longer in the conversation.");
        switch (card)
        {
            case PermissionCardItem permission:
                // Answered here or on another device already: the update that closes the card is on its way.
                if (permission.IsResolved) return;
                var action = permission.Actions.FirstOrDefault(a => a.OptionId == answer.OptionId)
                    ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The card has no such option.");
                action.ChooseCommand.Execute(null);
                break;
            case PlanApprovalCardItem plan:
                if (plan.IsResolved) return;
                if (answer.OptionId is { } optionId)
                {
                    var chosen = plan.Actions.FirstOrDefault(a => a.OptionId == optionId)
                        ?? throw new RemoteException(RemoteProtocol.InvalidParams, "The card has no such option.");
                    chosen.ChooseCommand.Execute(null);
                }
                else if (answer.FreeText?.Values.FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)) is { } feedback)
                {
                    // The plan goes back with what should change, as "revise" does here.
                    plan.FeedbackText = feedback;
                    plan.SubmitFeedbackCommand.Execute(null);
                }
                else
                {
                    throw new RemoteException(RemoteProtocol.InvalidParams, "An option or feedback is needed.");
                }
                break;
            case QuestionCardItem question:
                if (question.IsResolved) return;
                var parsed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var field in question.Fields)
                {
                    if (answer.Answers?.TryGetValue(field.Id, out var ids) == true)
                    {
                        var wanted = ids.ToHashSet(StringComparer.Ordinal);
                        if (wanted.Any(id => field.Choices.All(c => c.Id != id))) throw new RemoteException(RemoteProtocol.InvalidParams, $"The question '{field.Id}' has no such choice.");
                        if (!field.MultiSelect && wanted.Count > 1) throw new RemoteException(RemoteProtocol.InvalidParams, $"The question '{field.Id}' takes one choice.");
                        parsed[field.Id] = wanted;
                    }
                }
                foreach (var field in question.Fields)
                {
                    var hasFree = field.AllowFreeText && answer.FreeText?.TryGetValue(field.Id, out var freeText) == true && !string.IsNullOrWhiteSpace(freeText);
                    if (parsed.TryGetValue(field.Id, out var wanted))
                    {
                        foreach (var choice in field.Choices) choice.IsSelected = wanted.Contains(choice.Id);
                    }
                    else if (answer.Answers is not null || hasFree)
                    {
                        // Avoid keeping the constructor's default first choice selected when the device answered with free text only.
                        foreach (var choice in field.Choices) choice.IsSelected = false;
                    }
                    if (field.AllowFreeText && answer.FreeText?.TryGetValue(field.Id, out var text) == true)
                    {
                        field.FreeText = text;
                    }
                }
                question.SubmitCommand.Execute(null);
                break;
            default:
                throw new RemoteException(RemoteProtocol.InvalidParams, "That entry is not a card.");
        }
    }

    public void SetOption(Project project, ProjectItem item, AcpSetOptionMessage option)
    {
        var composer = ModelOf(project, item).Composer;
        var value = option.Value;
        // The same properties the pickers above the input set: the tab hands the choice on to the agent.
        switch (option.Kind)
        {
            case AcpOptionKinds.Model when composer.ShowModelSelector && composer.ModelChoices.Any(c => c.Id == value):
                composer.SelectedModelId = value;
                break;
            case AcpOptionKinds.Mode when composer.ShowModeSelector && composer.ModeChoices.Any(c => c.Id == value):
                composer.SelectedModeId = value;
                break;
            case AcpOptionKinds.Mode when !composer.ShowModeSelector && composer.ShowPermissionSelector && composer.PermissionChoices.Any(c => c.Id == value):
                composer.SelectedPermissionId = value;
                break;
            case AcpOptionKinds.Effort when composer.ShowEffortSelector && composer.EffortChoices.Any(c => c.Id == value):
                composer.SelectedEffortId = value;
                break;
            default:
                throw new RemoteException(RemoteProtocol.InvalidParams, $"'{value}' is not a {option.Kind} the agent offers.");
        }
    }

    public async Task ManageQueueAsync(Project project, ProjectItem item, AcpQueueActionMessage action)
    {
        var model = ModelOf(project, item);
        switch (action.Action)
        {
            case AcpQueueActions.Clear:
                model.ClearQueuedPromptsCommand.Execute(null);
                return;
            case AcpQueueActions.SendNow:
            case AcpQueueActions.MoveUp:
            case AcpQueueActions.MoveDown:
            case AcpQueueActions.Remove:
            {
                var target = model.QueuedPrompts.FirstOrDefault(q => QueuedIds.TryGetValue(q, out var id) && id == action.PromptId);
                if (target is null) return;
                switch (action.Action)
                {
                    case AcpQueueActions.SendNow:
                        await model.SendQueuedPromptNowAsync(target);
                        break;
                    case AcpQueueActions.MoveUp:
                        model.MoveQueuedPromptUp(target);
                        break;
                    case AcpQueueActions.MoveDown:
                        model.MoveQueuedPromptDown(target);
                        break;
                    case AcpQueueActions.Remove:
                        model.RemoveQueuedPrompt(target);
                        break;
                }
                return;
            }
            default:
                throw new RemoteException(RemoteProtocol.InvalidParams, $"Unknown queue action '{action.Action}'.");
        }
    }

    /// <summary>
    /// Enumerates all unresolved permission and plan-approval cards across already-open GUI conversations without
    /// starting any new tabs, using the exact same timeline entry ids accepted by <see cref="Respond"/>.
    /// </summary>
    public List<PendingApprovalMessage> ListPendingApprovals(IReadOnlyList<Project> projects)
    {
        var result = new List<PendingApprovalMessage>();
        var byItemId = new Dictionary<string, (Project Project, ProjectItem Item)>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            foreach (var item in project.Items)
            {
                byItemId[item.Id] = (project, item);
            }
        }
        foreach (var model in tabs.GetOpenAgentGuis())
        {
            if (!byItemId.TryGetValue(model.Item.Id, out var pair)) continue;
            foreach (var timelineItem in model.Timeline)
            {
                switch (timelineItem)
                {
                    case PermissionCardItem { IsResolved: false } card:
                        result.Add(new PendingApprovalMessage
                        {
                            ItemId = pair.Item.Id,
                            ProjectId = pair.Project.Id,
                            ProjectName = pair.Project.Name,
                            SessionTitle = pair.Item.Title,
                            AgentId = pair.Item.AgentId,
                            EntryId = IdOf(card),
                            Kind = "permission",
                            Title = card.Title,
                            Detail = Tail(Blank(card.ActionDetail), 600),
                            Warning = Blank(card.WarningMessage),
                            Options = [.. card.Actions.Select(ToOption)],
                        });
                        break;
                    case PlanApprovalCardItem { IsResolved: false } plan:
                        result.Add(new PendingApprovalMessage
                        {
                            ItemId = pair.Item.Id,
                            ProjectId = pair.Project.Id,
                            ProjectName = pair.Project.Name,
                            SessionTitle = pair.Item.Title,
                            AgentId = pair.Item.AgentId,
                            EntryId = IdOf(plan),
                            Kind = "plan",
                            Title = plan.Title,
                            Detail = Tail(Blank(plan.PlanMarkdown), 600),
                            Options = [.. plan.Actions.Select(ToOption)],
                        });
                        break;
                }
            }
        }
        return result;
    }

    private AgentGuiTabViewModel ModelOf(Project project, ProjectItem item)
    {
        var tab = tabs.GetOrCreate(project, item);
        if (tab.DataContext is not AgentGuiTabViewModel model)
        {
            throw new RemoteException(RemoteMethods.NotAllowed, "This agent cannot run as a GUI conversation on the host.");
        }
        // The view defers ConnectAsync until attached to the visual tree; a remote device may attach before the tab is shown.
        if (tab is AgentGuiTabView view) view.EnsureStarted();
        return model;
    }

    public void Dispose()
    {
        if (Dispatcher.UIThread.CheckAccess()) StopAll();
        else Dispatcher.UIThread.Post(StopAll);
    }

    private void StopAll()
    {
        foreach (var conversation in _conversations.Values.ToList()) conversation.Stop();
        _conversations.Clear();
    }

    private void Forget(Conversation conversation)
    {
        if (_conversations.TryGetValue(conversation.ItemId, out var current) && ReferenceEquals(current, conversation)) _conversations.Remove(conversation.ItemId);
    }

    private static string IdOf(AgentTimelineItem item) =>
        Ids.GetValue(item, static _ => "e" + Interlocked.Increment(ref s_lastId).ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static string QueuedIdOf(QueuedPrompt item) =>
        QueuedIds.GetValue(item, static _ => "q" + Interlocked.Increment(ref s_lastQueuedId).ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// One tab's conversation while at least one device looks at it: watches the timeline, its items and the composer,
    /// and every <see cref="CoalesceDelay"/> sends what changed since the last time to every device.
    /// </summary>
    private sealed class Conversation
    {
        public bool IsTurnActive => Model.IsTurnActive || Model.IsBusy;
        // Properties that move on their own while a turn runs (a clock, live ticker) or only fold the view here.
        private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal)
        {
            nameof(AssistantTurnItem.LiveElapsedText), nameof(AssistantTurnItem.HasLiveElapsed),
            nameof(AssistantTurnItem.IsWorkExpanded), nameof(AssistantTurnItem.ExpandedWorkSteps),
            nameof(AssistantTurnItem.ShowLiveTicker), nameof(AssistantTurnItem.LiveTicker),
            nameof(AssistantTurnItem.LiveStatusText),
            nameof(AssistantTurnItem.WorkHeaderTitle), nameof(AssistantTurnItem.WorkHeaderCounts),
            nameof(AssistantTurnItem.HasWorkHeaderCounts), nameof(AssistantTurnItem.WorkHeaderFailedText),
            nameof(AssistantTurnItem.HasWorkFailures), nameof(AssistantTurnItem.WorkHeaderDurationText),
            nameof(AssistantTurnItem.HasWorkHeaderDuration), nameof(AssistantTurnItem.ShowWaitingBadge),
            nameof(AssistantTurnItem.HasWorkArea), nameof(AssistantTurnItem.CanExpandWork),
            nameof(AssistantTurnItem.WorkStepCount),
            nameof(PlanApprovalCardItem.IsFeedbackOpen), nameof(PlanApprovalCardItem.FeedbackText),
        };

        private static readonly HashSet<string> Header = new(StringComparer.Ordinal)
        {
            nameof(AgentGuiTabViewModel.State), nameof(AgentGuiTabViewModel.StatusDetail), nameof(AgentGuiTabViewModel.ErrorBanner),
            nameof(AgentGuiTabViewModel.IsAuthRequired), nameof(AgentGuiTabViewModel.QueuedCount),
        };

        private readonly HostConversations _owner;
        private readonly List<Attachment> _attachments = [];
        private readonly Dictionary<AgentTimelineItem, ItemWatcher> _watched = [];
        private readonly HashSet<WorkflowTaskViewModel> _watchedTasks = [];
        private readonly HashSet<AgentTimelineItem> _dirty = [];
        private readonly ToolPartsCache _toolParts = new();

        // What the devices were last told: the ids in order and each entry's byte size + content hash
        // (avoids retaining a duplicate serialized JSON string per timeline turn in memory).
        private List<string> _sentOrder = [];
        private readonly Dictionary<string, (AcpEntryMessage Entry, int ByteLength, ulong Hash)> _sent = new(StringComparer.Ordinal);
        private (string State, string? StatusDetail, string? ErrorText, int QueuedCount) _sentHeader;
        private ulong _sentComposerHash;
        private int _sentComposerLength;
        private ulong _sentTasksHash;
        private int _sentTasksLength;
        private ulong _sentQueuedHash;
        private int _sentQueuedLength;
        private bool _structureChanged;
        private bool _scheduled;
        private int _generation;

        public Conversation(HostConversations owner, string itemId, AgentGuiTabViewModel model)
        {
            _owner = owner;
            ItemId = itemId;
            Model = model;
        }

        public string ItemId { get; }
        public AgentGuiTabViewModel Model { get; }

        public IAcpAttachment Add(Action<AcpUpdateMessage> updated)
        {
            if (_attachments.Count == 0) Start();
            // What changed since the last update goes to the devices that have it, so the snapshot and every view agree.
            else Flush();
            var attachment = new Attachment(this, updated, BuildSnapshot());
            _attachments.Add(attachment);
            return attachment;
        }

        private void Remove(Attachment attachment)
        {
            if (_attachments.Remove(attachment) && _attachments.Count == 0) Stop();
        }

        public void Stop()
        {
            Model.Timeline.CollectionChanged -= OnTimelineChanged;
            Model.WorkflowTasks.CollectionChanged -= OnWorkflowTasksChanged;
            Model.QueuedPrompts.CollectionChanged -= OnQueuedPromptsChanged;
            Model.PropertyChanged -= OnModelChanged;
            Model.Composer.PropertyChanged -= OnComposerChanged;
            Model.Composer.ModelChoices.CollectionChanged -= OnComposerChoicesChanged;
            Model.Composer.ModeChoices.CollectionChanged -= OnComposerChoicesChanged;
            Model.Composer.PermissionChoices.CollectionChanged -= OnComposerChoicesChanged;
            Model.Composer.EffortChoices.CollectionChanged -= OnComposerChoicesChanged;
            foreach (var watcher in _watched.Values) watcher.Dispose();
            _watched.Clear();
            foreach (var task in _watchedTasks) task.PropertyChanged -= OnWorkflowTaskChanged;
            _watchedTasks.Clear();
            _dirty.Clear();
            _sent.Clear();
            _toolParts.Clear();
            _attachments.Clear();
            _generation++;
            _scheduled = false;
            _owner.Forget(this);
        }

        private void Start()
        {
            Model.Timeline.CollectionChanged += OnTimelineChanged;
            Model.WorkflowTasks.CollectionChanged += OnWorkflowTasksChanged;
            Model.QueuedPrompts.CollectionChanged += OnQueuedPromptsChanged;
            Model.PropertyChanged += OnModelChanged;
            Model.Composer.PropertyChanged += OnComposerChanged;
            Model.Composer.ModelChoices.CollectionChanged += OnComposerChoicesChanged;
            Model.Composer.ModeChoices.CollectionChanged += OnComposerChoicesChanged;
            Model.Composer.PermissionChoices.CollectionChanged += OnComposerChoicesChanged;
            Model.Composer.EffortChoices.CollectionChanged += OnComposerChoicesChanged;
            WatchItems();
            WatchWorkflowTasks();
            // What is there now is what the first snapshot shows; updates are measured against it.
            _sent.Clear();
            var order = new List<string>();
            foreach (var item in Model.Timeline)
            {
                if (ToMeasuredEntry(item, _toolParts) is not { } measured) continue;
                order.Add(measured.Entry.Id);
                _sent[measured.Entry.Id] = measured;
            }
            _toolParts.Rotate();
            _sentOrder = order;
            _sentHeader = HeaderNow();
            (_sentComposerLength, _sentComposerHash) = Fingerprint(ComposerNow());
            (_sentTasksLength, _sentTasksHash) = Fingerprint(TasksNow());
            (_sentQueuedLength, _sentQueuedHash) = Fingerprint(QueuedPromptsNow());
            _dirty.Clear();
            _structureChanged = false;
        }

        private AcpSnapshotMessage BuildSnapshot()
        {
            var (state, statusDetail, errorText, queued) = _sentHeader;
            var tasks = TasksNow();
            var queuedPrompts = QueuedPromptsNow();
            var snapshot = new AcpSnapshotMessage
            {
                ItemId = ItemId,
                State = state,
                StatusDetail = statusDetail,
                ErrorText = errorText,
                AgentName = Model.AgentName,
                QueuedCount = queued,
                QueuedPrompts = queuedPrompts,
                Composer = ComposerNow(),
                Tasks = tasks.Count > 0 ? tasks : null,
            };
            // The latest entries, as many as the limit and one message allow; older ones are only counted.
            var budget = MessageBudget;
            var taken = new List<AcpEntryMessage>();
            for (var i = _sentOrder.Count - 1; i >= 0 && taken.Count < AcpLimits.SnapshotEntries; i--)
            {
                var (entry, byteLength, _) = _sent[_sentOrder[i]];
                budget -= byteLength;
                if (budget < 0 && taken.Count > 0) break;
                taken.Add(entry);
            }
            taken.Reverse();
            snapshot.Entries = taken;
            snapshot.HasEarlier = taken.Count < _sentOrder.Count;
            return snapshot;
        }

        private void OnTimelineChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _structureChanged = true;
            WatchItems();
            Schedule();
        }

        // Follows the items that are in the timeline now (including nested tool/plan/attachment collections); a new one counts as changed.
        private void WatchItems()
        {
            var now = Model.Timeline.ToHashSet();
            foreach (var gone in _watched.Keys.Where(item => !now.Contains(item)).ToList())
            {
                _watched[gone].Dispose();
                _watched.Remove(gone);
                _dirty.Remove(gone);
            }
            foreach (var item in now)
            {
                if (_watched.ContainsKey(item)) continue;
                _watched[item] = new ItemWatcher(item, MarkDirty);
                _dirty.Add(item);
            }
        }

        private void MarkDirty(AgentTimelineItem item)
        {
            _dirty.Add(item);
            Schedule();
        }

        private sealed class ItemWatcher : IDisposable
        {
            private readonly AgentTimelineItem _item;
            private readonly Action<AgentTimelineItem> _dirty;
            private readonly HashSet<ToolCallItemViewModel> _tools = [];

            public ItemWatcher(AgentTimelineItem item, Action<AgentTimelineItem> dirty)
            {
                _item = item;
                _dirty = dirty;
                item.PropertyChanged += OnItemPropertyChanged;
                switch (item)
                {
                    case AssistantTurnItem assistant:
                        assistant.Segments.CollectionChanged += OnNestedCollectionChanged;
                        assistant.ToolCalls.CollectionChanged += OnToolCallsChanged;
                        assistant.PlanEntries.CollectionChanged += OnNestedCollectionChanged;
                        assistant.GeneratedImages.CollectionChanged += OnNestedCollectionChanged;
                        SyncTools(assistant);
                        break;
                    case UserTurnItem user:
                        user.Attachments.CollectionChanged += OnNestedCollectionChanged;
                        break;
                }
            }

            public void Dispose()
            {
                _item.PropertyChanged -= OnItemPropertyChanged;
                switch (_item)
                {
                    case AssistantTurnItem assistant:
                        assistant.Segments.CollectionChanged -= OnNestedCollectionChanged;
                        assistant.ToolCalls.CollectionChanged -= OnToolCallsChanged;
                        assistant.PlanEntries.CollectionChanged -= OnNestedCollectionChanged;
                        assistant.GeneratedImages.CollectionChanged -= OnNestedCollectionChanged;
                        foreach (var tool in _tools) UnwatchTool(tool);
                        _tools.Clear();
                        break;
                    case UserTurnItem user:
                        user.Attachments.CollectionChanged -= OnNestedCollectionChanged;
                        break;
                }
            }

            private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName is { } name && Ignored.Contains(name)) return;
                _dirty(_item);
            }

            private void OnNestedCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => _dirty(_item);

            private void OnToolCallsChanged(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (_item is AssistantTurnItem assistant) SyncTools(assistant);
                _dirty(_item);
            }

            private void SyncTools(AssistantTurnItem assistant)
            {
                var current = assistant.ToolCalls.ToHashSet();
                foreach (var gone in _tools.Where(t => !current.Contains(t)).ToList())
                {
                    UnwatchTool(gone);
                    _tools.Remove(gone);
                }
                foreach (var tool in current)
                {
                    if (!_tools.Add(tool)) continue;
                    tool.PropertyChanged += OnToolPropertyChanged;
                    tool.DiffLines.CollectionChanged += OnNestedCollectionChanged;
                }
            }

            private void UnwatchTool(ToolCallItemViewModel tool)
            {
                tool.PropertyChanged -= OnToolPropertyChanged;
                tool.DiffLines.CollectionChanged -= OnNestedCollectionChanged;
            }

            private void OnToolPropertyChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(ToolCallItemViewModel.IsExpanded)) return;
                _dirty(_item);
            }
        }

        private bool _composerDirty;
        private bool _tasksDirty;
        private bool _queuedDirty;

        private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName is null || Header.Contains(e.PropertyName)) Schedule();
        }

        private void OnComposerChanged(object? sender, PropertyChangedEventArgs e)
        {
            _composerDirty = true;
            Schedule();
        }

        private void OnComposerChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _composerDirty = true;
            Schedule();
        }

        private void OnWorkflowTasksChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _tasksDirty = true;
            WatchWorkflowTasks();
            Schedule();
        }

        private void OnQueuedPromptsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            _queuedDirty = true;
            Schedule();
        }

        private void OnWorkflowTaskChanged(object? sender, PropertyChangedEventArgs e)
        {
            _tasksDirty = true;
            Schedule();
        }

        private void WatchWorkflowTasks()
        {
            var current = Model.WorkflowTasks.ToHashSet();
            foreach (var gone in _watchedTasks.Where(t => !current.Contains(t)).ToList())
            {
                gone.PropertyChanged -= OnWorkflowTaskChanged;
                _watchedTasks.Remove(gone);
            }
            foreach (var task in current)
            {
                if (_watchedTasks.Add(task)) task.PropertyChanged += OnWorkflowTaskChanged;
            }
        }

        private void Schedule()
        {
            if (_scheduled || _attachments.Count == 0) return;
            _scheduled = true;
            var generation = _generation;
            _ = Task.Delay(CoalesceDelay).ContinueWith(_ => Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation) Flush();
            }), TaskScheduler.Default);
        }

        /// <summary>Tells every device what changed since the last update, if anything did.</summary>
        private void Flush()
        {
            _scheduled = false;
            _generation++;
            if (_attachments.Count == 0) return;

            var update = new AcpUpdateMessage { ItemId = ItemId };
            var changed = false;
            // No less than what the upserts add to the update when it is written, from the sizes measured for them.
            long upsertBytes = 0;

            if (_structureChanged || _dirty.Count > 0)
            {
                var order = new List<string>();
                string? previous = null;
                foreach (var item in Model.Timeline)
                {
                    var id = IdOf(item);
                    var known = _sent.TryGetValue(id, out var prevSent);
                    if (!known || _dirty.Contains(item))
                    {
                        if (ToMeasuredEntry(item, _toolParts) is not { } measured) continue;
                        var (entry, len, hash) = measured;
                        if (!known || prevSent.ByteLength != len || prevSent.Hash != hash)
                        {
                            var prevEntry = known ? prevSent.Entry : null;
                            _sent[id] = measured;
                            if (prevEntry is not null && TryComputeBlockDeltas(prevEntry, entry) is { Count: > 0 } deltas)
                            {
                                // ACP 2.0 streaming fast path: ship tiny append deltas to v2 peers while keeping
                                // the full v1 upsert in [JsonIgnore] LegacyFallbackUpserts for 1.x peers.
                                update.BlockDeltas ??= [];
                                update.BlockDeltas.AddRange(deltas);
                                update.LegacyFallbackUpserts ??= [];
                                update.LegacyFallbackUpserts.Add(Positioned(entry, previous));
                            }
                            else
                            {
                                // A device that has the entry ignores this; one that lacks it (it was older than its
                                // snapshot) puts it in its place.
                                update.Upserts.Add(Positioned(entry, previous));
                                upsertBytes += PositionedLengthBound(len, previous);
                            }
                        }
                    }
                    order.Add(id);
                    previous = id;
                }
                var present = order.ToHashSet(StringComparer.Ordinal);
                foreach (var id in _sentOrder.Where(id => !present.Contains(id)))
                {
                    update.Removed.Add(id);
                    _sent.Remove(id);
                }
                _sentOrder = order;
                _dirty.Clear();
                _structureChanged = false;
                _toolParts.Rotate();
                changed = update.Upserts.Count > 0 || (update.BlockDeltas?.Count ?? 0) > 0 || update.Removed.Count > 0;
            }

            var header = HeaderNow();
            if (header.State != _sentHeader.State) (update.State, changed) = (header.State, true);
            // Null in an update means "unchanged": a line that went away is sent as an empty one.
            if (header.StatusDetail != _sentHeader.StatusDetail) (update.StatusDetail, changed) = (header.StatusDetail ?? "", true);
            if (header.ErrorText != _sentHeader.ErrorText) (update.ErrorText, changed) = (header.ErrorText ?? "", true);
            if (header.QueuedCount != _sentHeader.QueuedCount) (update.QueuedCount, changed) = (header.QueuedCount, true);
            _sentHeader = header;

            if (_composerDirty)
            {
                _composerDirty = false;
                var composer = ComposerNow();
                var (composerLen, composerHash) = Fingerprint(composer);
                if (composerLen != _sentComposerLength || composerHash != _sentComposerHash)
                {
                    update.Composer = composer;
                    changed = true;
                    _sentComposerLength = composerLen;
                    _sentComposerHash = composerHash;
                }
            }

            if (_tasksDirty)
            {
                _tasksDirty = false;
                var tasks = TasksNow();
                var (tasksLen, tasksHash) = Fingerprint(tasks);
                if (tasksLen != _sentTasksLength || tasksHash != _sentTasksHash)
                {
                    update.Tasks = tasks;
                    changed = true;
                    _sentTasksLength = tasksLen;
                    _sentTasksHash = tasksHash;
                }
            }

            if (_queuedDirty)
            {
                _queuedDirty = false;
                var queuedPrompts = QueuedPromptsNow();
                var (queuedLen, queuedHash) = Fingerprint(queuedPrompts);
                if (queuedLen != _sentQueuedLength || queuedHash != _sentQueuedHash)
                {
                    update.QueuedPrompts = queuedPrompts;
                    changed = true;
                    _sentQueuedLength = queuedLen;
                    _sentQueuedHash = queuedHash;
                }
            }

            if (!changed) return;
            foreach (var part in Split(update, upsertBytes))
            {
                foreach (var attachment in _attachments.ToList()) attachment.Send(part);
            }
        }

        // What Positioned(entry, afterId) is written as at most, from what the entry itself is: one more property,
        // with every character of the id escaped.
        private static long PositionedLengthBound(int length, string? afterId) =>
            afterId is null ? length : length + 32L + 6L * afterId.Length;

        // The entry as kept for snapshots has no position; the one in an update says where it goes.
        private static AcpEntryMessage Positioned(AcpEntryMessage entry, string? afterId) => afterId is null ? entry : new AcpEntryMessage
        {
            Id = entry.Id,
            Kind = entry.Kind,
            AfterId = afterId,
            Text = entry.Text,
            Thought = entry.Thought,
            IsStreaming = entry.IsStreaming,
            ErrorText = entry.ErrorText,
            StopReason = entry.StopReason,
            StopKind = entry.StopKind,
            Duration = entry.Duration,
            Attachments = entry.Attachments,
            Tools = entry.Tools,
            Notes = entry.Notes,
            Plan = entry.Plan,
            Blocks = entry.Blocks,
            Permission = entry.Permission,
            Question = entry.Question,
            Collab = entry.Collab,
            StructuredResult = entry.StructuredResult,
        };

        // An update that would not fit one message goes as several, each with its own number.
        private static IEnumerable<AcpUpdateMessage> Split(AcpUpdateMessage update, long upsertBytes)
        {
            if (FitsOneMessage(update, upsertBytes))
            {
                yield return update;
                yield break;
            }
            var first = true;
            var part = new AcpUpdateMessage { ItemId = update.ItemId };
            var size = 0;
            foreach (var entry in update.Upserts)
            {
                var length = MeasureLength(entry);
                if (part.Upserts.Count > 0 && size + length > MessageBudget)
                {
                    yield return first ? WithHeader(part, update) : part;
                    first = false;
                    part = new AcpUpdateMessage { ItemId = update.ItemId };
                    size = 0;
                }
                part.Upserts.Add(entry);
                size += length;
            }
            yield return first ? WithHeader(part, update) : part;
        }

        // Whether the update goes as one message. Its upserts were measured already, so when the rest of it, at most
        // upsertBytes for them and the commas between them stay within the budget, it is not written out whole to tell.
        private static bool FitsOneMessage(AcpUpdateMessage update, long upsertBytes)
        {
            var upserts = update.Upserts;
            if (upserts.Count > 0)
            {
                int rest;
                update.Upserts = [];
                try
                {
                    rest = MeasureLength(update);
                }
                finally
                {
                    update.Upserts = upserts;
                }
                if (rest + upsertBytes + upserts.Count <= MessageBudget) return true;
            }
            return MeasureLength(update) <= MessageBudget;
        }

        private static AcpUpdateMessage WithHeader(AcpUpdateMessage part, AcpUpdateMessage whole)
        {
            part.BlockDeltas = whole.BlockDeltas;
            part.LegacyFallbackUpserts = whole.LegacyFallbackUpserts;
            part.Removed = whole.Removed;
            part.State = whole.State;
            part.StatusDetail = whole.StatusDetail;
            part.ErrorText = whole.ErrorText;
            part.QueuedCount = whole.QueuedCount;
            part.QueuedPrompts = whole.QueuedPrompts;
            part.Composer = whole.Composer;
            part.Tasks = whole.Tasks;
            return part;
        }

        private (string State, string? StatusDetail, string? ErrorText, int QueuedCount) HeaderNow()
        {
            // A card that waits for an answer is what the device most needs to know, whatever the turn does meanwhile.
            var open = Model.Timeline.Any(item => item is PermissionCardItem { IsResolved: false } or QuestionCardItem { IsResolved: false } or PlanApprovalCardItem { IsResolved: false });
            var state = Model.State switch
            {
                AgentGuiState.Connecting => AcpStates.Connecting,
                AgentGuiState.Disconnected or AgentGuiState.Error => AcpStates.Error,
                _ when open => AcpStates.Waiting,
                AgentGuiState.Working => AcpStates.Working,
                AgentGuiState.Waiting => AcpStates.Waiting,
                _ => AcpStates.Ready,
            };
            string? error = null;
            if (state == AcpStates.Error)
            {
                error = Blank(Model.ErrorBanner)
                    ?? AppLangResources.Get(Model.IsAuthRequired ? AppLangResourceKind.AgentGuiAuthRequiredTitle : AppLangResourceKind.AgentGuiStatusDisconnected);
            }
            return (state, Blank(Model.StatusDetail), error, Model.QueuedCount);
        }

        private AcpComposerMessage ComposerNow()
        {
            var composer = Model.Composer;
            var message = new AcpComposerMessage
            {
                Model = composer.SelectedModelId,
                Effort = composer.ShowEffortSelector ? composer.SelectedEffortId : null,
            };
            if (composer.ShowModelSelector) message.Models = [.. composer.ModelChoices.Select(Option)];
            if (composer.ShowEffortSelector) message.Efforts = [.. composer.EffortChoices.Select(Option)];
            // One list of modes: the agent's own modes when it has them, otherwise its permission levels.
            if (composer.ShowModeSelector)
            {
                message.Modes = [.. composer.ModeChoices.Select(Option)];
                message.Mode = composer.SelectedModeId;
            }
            else if (composer.ShowPermissionSelector)
            {
                message.Modes = [.. composer.PermissionChoices.Select(Option)];
                message.Mode = composer.SelectedPermissionId;
            }
            return message;
        }

        private List<AcpWorkflowTaskMessage> TasksNow() =>
            [.. Model.WorkflowTasks.Select(t => new AcpWorkflowTaskMessage
            {
                Id = t.Id,
                Title = t.Title,
                Status = t.Status,
                ActiveForm = Blank(t.ActiveForm),
                Owner = Blank(t.Owner),
                BlockedBy = t.BlockedBy.Count > 0 ? [.. t.BlockedBy] : null,
            })];

        private List<AcpQueuedPromptMessage> QueuedPromptsNow() =>
            [.. Model.QueuedPrompts.Select(q => new AcpQueuedPromptMessage
            {
                Id = QueuedIdOf(q),
                Text = Tail(q.Text, AcpLimits.TextChars) ?? "",
                Attachments = q.Attachments.Count > 0
                    ? [.. q.Attachments
                        .Where(a => !Octopus.Core.Agents.CollabMentionKinds.IsCollab(a.Kind))
                        .Select(a => string.IsNullOrWhiteSpace(a.DisplayName) ? Path.GetFileName(a.Path) : a.DisplayName)]
                    : null,
            })];

        private static AcpOptionMessage Option(ComposerChoiceItem choice) => new() { Id = choice.Id, Label = choice.Label, Detail = Blank(choice.Description) };

        private sealed class Attachment(Conversation owner, Action<AcpUpdateMessage> updated, AcpSnapshotMessage snapshot) : IAcpAttachment
        {
            private int _disposed;

            public AcpSnapshotMessage Snapshot { get; } = snapshot;

            public void Send(AcpUpdateMessage update)
            {
                if (Volatile.Read(ref _disposed) == 0) updated(update);
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                // From the connection's thread: the conversation itself is only touched on the UI thread.
                if (Dispatcher.UIThread.CheckAccess()) owner.Remove(this);
                else Dispatcher.UIThread.Post(() => owner.Remove(this));
            }
        }
    }

    // ---- the timeline as entries ----

    [ThreadStatic]
    private static FingerprintSink? s_fingerprintSink;

    private static (int ByteLength, ulong Hash) Write<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, bool hash)
    {
        var sink = s_fingerprintSink ??= new FingerprintSink();
        sink.Reset(hash);
        using (var writer = new Utf8JsonWriter(sink))
        {
            JsonSerializer.Serialize(writer, value, typeInfo);
        }
        return (sink.ByteLength, hash ? sink.Hash : 0);
    }

    private static (int ByteLength, ulong Hash) Fingerprint(AcpEntryMessage entry) =>
        Write(entry, RemoteJsonContext.Default.AcpEntryMessage, hash: true);

    private static (int ByteLength, ulong Hash) Fingerprint(AcpComposerMessage composer) =>
        Write(composer, RemoteJsonContext.Default.AcpComposerMessage, hash: true);

    private static (int ByteLength, ulong Hash) Fingerprint(List<AcpWorkflowTaskMessage> tasks) =>
        Write(tasks, RemoteJsonContext.Default.ListAcpWorkflowTaskMessage, hash: true);

    private static (int ByteLength, ulong Hash) Fingerprint(List<AcpQueuedPromptMessage> queuedPrompts) =>
        Write(queuedPrompts, RemoteJsonContext.Default.ListAcpQueuedPromptMessage, hash: true);

    private static int MeasureLength(AcpEntryMessage entry) =>
        Write(entry, RemoteJsonContext.Default.AcpEntryMessage, hash: false).ByteLength;

    private static int MeasureLength(AcpUpdateMessage update) =>
        Write(update, RemoteJsonContext.Default.AcpUpdateMessage, hash: false).ByteLength;

    /// <summary>
    /// Counts the bytes a <see cref="Utf8JsonWriter"/> writes and, when asked, hashes them, without keeping them. The
    /// hash takes eight bytes at a time (one lane of xxHash64's round, then its final mix) and carries a short tail over
    /// to the next chunk, so the same JSON hashes the same however the writer happens to cut it into chunks.
    /// </summary>
    internal sealed class FingerprintSink : System.Buffers.IBufferWriter<byte>
    {
        private const ulong Prime1 = 0x9E3779B185EBCA87UL;
        private const ulong Prime2 = 0xC2B2AE3D27D4EB4FUL;
        private const ulong Prime3 = 0x165667B19E3779F9UL;
        private byte[] _buffer = new byte[16 * 1024];
        private bool _hashing;
        private ulong _state;
        private ulong _tail;
        private int _tailBytes;

        public int ByteLength { get; private set; }

        public ulong Hash
        {
            get
            {
                var hash = _tailBytes > 0 ? Round(_state, _tail) : _state;
                hash ^= (ulong)ByteLength * Prime3;
                hash ^= hash >> 33;
                hash *= Prime2;
                hash ^= hash >> 29;
                hash *= Prime3;
                hash ^= hash >> 32;
                return hash;
            }
        }

        public void Reset(bool hash)
        {
            _hashing = hash;
            ByteLength = 0;
            _state = Prime1;
            _tail = 0;
            _tailBytes = 0;
        }

        private static ulong Round(ulong state, ulong input) => System.Numerics.BitOperations.RotateLeft(state + input * Prime2, 31) * Prime1;

        public void Advance(int count)
        {
            ByteLength += count;
            if (!_hashing) return;
            ReadOnlySpan<byte> data = _buffer.AsSpan(0, count);
            var i = 0;
            if (_tailBytes > 0)
            {
                // Fill up the word the last chunk started.
                for (; _tailBytes < 8 && i < data.Length; i++, _tailBytes++) _tail |= (ulong)data[i] << (8 * _tailBytes);
                if (_tailBytes < 8) return;
                _state = Round(_state, _tail);
                _tail = 0;
                _tailBytes = 0;
            }
            var state = _state;
            for (; i + 8 <= data.Length; i += 8) state = Round(state, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
            _state = state;
            for (; i < data.Length; i++, _tailBytes++) _tail |= (ulong)data[i] << (8 * _tailBytes);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            if (sizeHint > _buffer.Length)
            {
                _buffer = new byte[Math.Max(sizeHint, _buffer.Length * 2)];
            }
            return _buffer;
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            if (sizeHint > _buffer.Length)
            {
                _buffer = new byte[Math.Max(sizeHint, _buffer.Length * 2)];
            }
            return _buffer;
        }
    }

    /// <summary>The entry a timeline item shows as on a device; null for what only this computer's window shows.</summary>
    internal static AcpEntryMessage? ToEntry(AgentTimelineItem item) => ToMeasuredEntry(item, null)?.Entry;

    /// <summary>
    /// <see cref="ToEntry"/> with the size and hash of what the entry is written as. <paramref name="tools"/>, when
    /// given, keeps what is costly to make of a tool call from one update to the next.
    /// </summary>
    private static (AcpEntryMessage Entry, int ByteLength, ulong Hash)? ToMeasuredEntry(AgentTimelineItem item, ToolPartsCache? tools)
    {
        var entry = item switch
        {
            UserTurnItem user => new AcpEntryMessage
            {
                Kind = AcpEntryKinds.User,
                Text = Tail(user.Text, AcpLimits.TextChars),
                Attachments = user.Attachments.Count > 0 ? [.. user.Attachments.Select(a => a.Label)] : null,
                Collab = user.CollabCorrelation,
            },
            AssistantTurnItem turn => CreateAssistantEntry(turn, tools),
            PermissionCardItem card => new AcpEntryMessage
            {
                Kind = AcpEntryKinds.Permission,
                Permission = new AcpPermissionMessage
                {
                    Title = card.Title,
                    Detail = Tail(Blank(card.ActionDetail), AcpLimits.TextChars),
                    Warning = Blank(card.WarningMessage),
                    Options = [.. card.Actions.Select(ToOption)],
                    IsResolved = card.IsResolved,
                    ResolvedSummary = Blank(card.ResolvedSummary),
                },
            },
            // The plan gate is a permission with the plan as what it wants to do; feedback comes back as free text.
            PlanApprovalCardItem plan => new AcpEntryMessage
            {
                Kind = AcpEntryKinds.Permission,
                Permission = new AcpPermissionMessage
                {
                    Title = plan.Title,
                    Detail = Tail(Blank(plan.PlanMarkdown), AcpLimits.TextChars),
                    Options = [.. plan.Actions.Select(ToOption)],
                    IsResolved = plan.IsResolved,
                    ResolvedSummary = Blank(plan.ResolvedSummary),
                },
            },
            QuestionCardItem question => new AcpEntryMessage
            {
                Kind = AcpEntryKinds.Question,
                Question = new AcpQuestionMessage
                {
                    Title = question.Title,
                    Fields =
                    [
                        .. question.Fields.Select(field => new AcpQuestionFieldMessage
                        {
                            Id = field.Id,
                            Prompt = field.Prompt,
                            MultiSelect = field.MultiSelect,
                            AllowFreeText = field.AllowFreeText,
                            Choices = [.. field.Choices.Select(c => new AcpOptionMessage { Id = c.Id, Label = c.Label, Detail = Blank(c.Description) })],
                        }),
                    ],
                    IsResolved = question.IsResolved,
                    ResolvedSummary = Blank(question.ResolvedSummary),
                },
            },
            // The swimlane of sub-agents and background shells is a view of this window's side panels.
            _ => null,
        };
        if (entry is null) return null;
        entry.Id = IdOf(item);
        return Fit(entry);
    }

    private static AcpOptionMessage ToOption(PermissionActionViewModel action) => new() { Id = action.OptionId, Label = action.Label, Detail = action.Kind };

    private static AcpToolMessage ToTool(ToolCallItemViewModel tool, ToolPartsCache? tools)
    {
        var parts = tools?.For(tool);
        return new AcpToolMessage
        {
            Id = tool.ToolCallId,
            Title = tool.DisplayTitle,
            Kind = tool.Kind,
            Status = tool.Status,
            Command = Blank(tool.CommandText),
            Path = Blank(tool.PrimaryPath),
            Added = tool.AddedLines,
            Removed = tool.RemovedLines,
            ExitCode = tool.ExitCode,
            Output = OutputOf(tool, parts),
            Diff = DiffOf(tool, parts),
        };
    }

    // All the tool printed as one text (stdout, stderr, then the rest), cut to its end; the same three texts give
    // the same text, so it is only made again when one of them was replaced.
    private static string? OutputOf(ToolCallItemViewModel tool, ToolParts? parts)
    {
        var (stdout, stderr, text) = (tool.Stdout, tool.Stderr, tool.OutputText);
        if (parts is { HasOutput: true }
            && ReferenceEquals(parts.Stdout, stdout) && ReferenceEquals(parts.Stderr, stderr) && ReferenceEquals(parts.OutputText, text))
        {
            return parts.Output;
        }
        var output = JoinedTail(stdout, stderr, text, AcpLimits.ToolOutputChars);
        if (parts is not null) (parts.Stdout, parts.Stderr, parts.OutputText, parts.Output, parts.HasOutput) = (stdout, stderr, text, output, true);
        return output;
    }

    // Lines that have to be rendered from the raw diffs are kept until the tool's diffs are replaced; the other
    // sources are copies of lines the tool already has. Nothing changes a list once it is in a message, so one list
    // serves every update.
    private static List<string>? DiffOf(ToolCallItemViewModel tool, ToolParts? parts)
    {
        if (parts is null || tool.RemoteDiffBuildSource is not { } source) return tool.GetRemoteDiffLines(AcpLimits.DiffLines);
        if (!ReferenceEquals(parts.DiffSource, source))
        {
            parts.Diff = tool.GetRemoteDiffLines(AcpLimits.DiffLines);
            parts.DiffSource = source;
        }
        return parts.Diff;
    }

    /// <summary>
    /// <see cref="Tail"/> of the parts that are not blank joined by new lines, null when all are blank: what a tool's
    /// outputs are sent as, without joining more of them than the end that is kept.
    /// </summary>
    internal static string? JoinedTail(string? first, string? second, string? third, int max)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(first)) parts.Add(first);
        if (!string.IsNullOrWhiteSpace(second)) parts.Add(second);
        if (!string.IsNullOrWhiteSpace(third)) parts.Add(third);
        if (parts.Count == 0) return null;
        var length = parts.Count - 1;
        foreach (var part in parts) length += part.Length;
        if (length <= max) return parts.Count == 1 ? parts[0] : string.Join("\n", parts);
        var start = length - (max - 1);
        if (char.IsLowSurrogate(JoinedCharAt(parts, start))) start++;
        return string.Create(1 + length - start, (parts, start), static (span, state) =>
        {
            span[0] = '…';
            var written = 1;
            // Where the part (or the new line before it) starts in the joined text.
            var position = 0;
            for (var i = 0; i < state.parts.Count; i++)
            {
                if (i > 0)
                {
                    if (position >= state.start) span[written++] = '\n';
                    position++;
                }
                var part = state.parts[i];
                var from = Math.Max(0, state.start - position);
                if (from < part.Length)
                {
                    part.AsSpan(from).CopyTo(span[written..]);
                    written += part.Length - from;
                }
                position += part.Length;
            }
        });
    }

    private static char JoinedCharAt(List<string> parts, int index)
    {
        for (var i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                if (index == 0) return '\n';
                index--;
            }
            if (index < parts[i].Length) return parts[i][index];
            index -= parts[i].Length;
        }
        throw new ArgumentOutOfRangeException(nameof(index));
    }

    /// <summary>What was made of one tool call for the last update: its output text and, when rendered, its diff lines.</summary>
    private sealed class ToolParts
    {
        public bool HasOutput;
        public string? Stdout;
        public string? Stderr;
        public string? OutputText;
        public string? Output;
        public object? DiffSource;
        public List<string>? Diff;
    }

    /// <summary>
    /// The <see cref="ToolParts"/> of the tool calls whose entries were made in the last two updates: the turn that is
    /// still running is made again on every update, while finished ones fall out and leave nothing behind.
    /// </summary>
    private sealed class ToolPartsCache
    {
        private Dictionary<ToolCallItemViewModel, ToolParts> _current = new(ReferenceEqualityComparer.Instance);
        private Dictionary<ToolCallItemViewModel, ToolParts> _previous = new(ReferenceEqualityComparer.Instance);

        public ToolParts For(ToolCallItemViewModel tool)
        {
            if (_current.TryGetValue(tool, out var parts)) return parts;
            if (!_previous.Remove(tool, out parts)) parts = new ToolParts();
            _current[tool] = parts;
            return parts;
        }

        /// <summary>After an update: what it used is kept for the next one, what it did not use goes.</summary>
        public void Rotate()
        {
            (_previous, _current) = (_current, _previous);
            _current.Clear();
        }

        public void Clear()
        {
            _current.Clear();
            _previous.Clear();
        }
    }

    private static readonly ConditionalWeakTable<object, string> BlockIds = new();
    private static long s_nextBlockId;

    private static string BlockIdOf(object block) =>
        BlockIds.GetValue(block, static _ => $"b{Interlocked.Increment(ref s_nextBlockId)}");

    private static AcpEntryMessage CreateAssistantEntry(AssistantTurnItem turn, ToolPartsCache? tools)
    {
        var (finalText, notes) = turn.GetRemoteTextAndNotes(AcpLimits.TextChars);
        var blocks = BuildBlocks(turn);
        return new AcpEntryMessage
        {
            Kind = AcpEntryKinds.Assistant,
            Text = Tail(Blank(finalText), AcpLimits.TextChars),
            Thought = Tail(Blank(turn.ThoughtText), AcpLimits.TextChars),
            IsStreaming = turn.IsStreaming,
            ErrorText = Blank(turn.ErrorText),
            StopReason = Blank(turn.StopReason),
            StopKind = Blank(turn.StopKind),
            // Snapshot metadata: _sent keeps this entry across ticks, while the timeline mutates the live objects.
            Collab = CloneCollab(turn.CollabCorrelation),
            StructuredResult = CloneStructuredResult(turn.StructuredResult),
            Duration = Blank(turn.DurationText),
            Tools = turn.ToolCalls.Count > 0 ? [.. turn.ToolCalls.Select(tool => ToTool(tool, tools))] : null,
            Notes = notes,
            Plan = turn.PlanEntries.Count > 0 ? [.. turn.PlanEntries.Select(p => new AcpPlanEntryMessage { Content = p.Content, Status = p.Status })] : null,
            Blocks = blocks.Count > 0 ? blocks : null,
        };
    }

    private static AcpCollabCorrelationMessage? CloneCollab(AcpCollabCorrelationMessage? value) => value is null ? null : new AcpCollabCorrelationMessage
    {
        ThreadId = value.ThreadId,
        TaskId = value.TaskId,
        DeliveryId = value.DeliveryId,
        ExpectsReply = value.ExpectsReply,
        Deferred = value.Deferred,
    };

    private static AcpStructuredResultMessage? CloneStructuredResult(AcpStructuredResultMessage? value) => value is null ? null : new AcpStructuredResultMessage
    {
        Outcome = value.Outcome,
        Summary = value.Summary,
        // An explicit empty list is meaningful (it clears prior progress); null means the field was absent.
        Artifacts = value.Artifacts is { } artifacts ? [.. artifacts] : null,
        ModifiedFiles = value.ModifiedFiles is { } modified ? [.. modified] : null,
        DeliveryId = value.DeliveryId,
        ExitReason = value.ExitReason,
    };

    private static List<AcpBlockMessage> BuildBlocks(AssistantTurnItem turn)
    {
        var blocks = new List<AcpBlockMessage>(turn.Segments.Count + 4);
        for (var i = 0; i < turn.Segments.Count; i++)
        {
            switch (turn.Segments[i])
            {
                case WorkClusterSegment cluster:
                    for (var j = 0; j < cluster.Steps.Count; j++)
                    {
                        var step = cluster.Steps[j];
                        switch (step.StepKind)
                        {
                            case WorkStepKind.Thought:
                                if (Blank(step.ThoughtText) is { } thoughtText)
                                {
                                    blocks.Add(new AcpBlockMessage
                                    {
                                        Id = BlockIdOf(step),
                                        Kind = AcpBlockKinds.Thought,
                                        Text = Tail(thoughtText, AcpLimits.TextChars),
                                        IsStreaming = step.IsRunning,
                                    });
                                }
                                break;
                            case WorkStepKind.Tool when step.Tool is { } tool:
                                blocks.Add(new AcpBlockMessage
                                {
                                    Id = BlockIdOf(step),
                                    Kind = AcpBlockKinds.Tool,
                                    ToolId = tool.ToolCallId,
                                    IsStreaming = step.IsRunning,
                                });
                                break;
                            case WorkStepKind.Plan:
                                blocks.Add(new AcpBlockMessage
                                {
                                    Id = BlockIdOf(step),
                                    Kind = AcpBlockKinds.Plan,
                                    Text = Tail(Blank(step.PlanMarkdown), AcpLimits.TextChars),
                                });
                                break;
                            case WorkStepKind.Text:
                                if (Blank(step.NoteText) is { } noteText)
                                {
                                    blocks.Add(new AcpBlockMessage
                                    {
                                        Id = BlockIdOf(step),
                                        Kind = AcpBlockKinds.Markdown,
                                        Text = Tail(noteText, AcpLimits.TextChars),
                                    });
                                }
                                break;
                        }
                    }
                    break;

                case MarkdownSegment md:
                    if (Blank(md.Block.Text) is { } mdText)
                    {
                        blocks.Add(new AcpBlockMessage
                        {
                            Id = BlockIdOf(md),
                            Kind = AcpBlockKinds.Markdown,
                            Text = Tail(mdText, AcpLimits.TextChars),
                            IsStreaming = turn.IsStreaming && md.Block.StaticText is null,
                        });
                    }
                    break;

                case ImageSegment imgSeg:
                    for (var j = 0; j < imgSeg.Images.Count; j++)
                    {
                        var img = imgSeg.Images[j];
                        var status = img.RevealStatus switch
                        {
                            TKCode.Arc.ImageRevealStatus.Queued => "queued",
                            TKCode.Arc.ImageRevealStatus.Generating => "generating",
                            TKCode.Arc.ImageRevealStatus.Error => "error",
                            _ => "done",
                        };
                        blocks.Add(new AcpBlockMessage
                        {
                            Id = BlockIdOf(img),
                            Kind = AcpBlockKinds.Image,
                            IsStreaming = status is "queued" or "generating",
                            Image = new AcpImageMessage
                            {
                                Id = img.Id,
                                Status = status,
                                Progress = img.Progress,
                                AspectRatio = img.AspectRatio,
                                Prompt = Blank(img.Prompt),
                                AltText = Blank(img.AltText),
                                FilePath = Blank(img.FilePath),
                                Uri = Blank(img.SourceUri),
                                ErrorMessage = Blank(img.ErrorMessage),
                            },
                        });
                    }
                    break;
            }
        }

        if (Blank(turn.CompactionNotice) is { } compact)
        {
            blocks.Add(new AcpBlockMessage
            {
                Id = $"notice-compact-{IdOf(turn)}",
                Kind = AcpBlockKinds.Notice,
                NoticeKind = AcpNoticeKinds.Compaction,
                Text = compact,
            });
        }
        if (Blank(turn.StopReasonNotice) is { } stopReason)
        {
            blocks.Add(new AcpBlockMessage
            {
                Id = $"notice-stop-{IdOf(turn)}",
                Kind = AcpBlockKinds.Notice,
                NoticeKind = AcpNoticeKinds.StopReason,
                Text = stopReason,
            });
        }
        return blocks;
    }

    /// <summary>
    /// Computes lightweight ACP 2.0 append deltas when an assistant entry changed ONLY by monotonically
    /// growing or appending streaming Markdown / Thought blocks (zero tool/plan/image/error/state changes).
    /// Returns null whenever a full upsert is required.
    /// </summary>
    internal static List<AcpBlockDeltaMessage>? TryComputeBlockDeltas(AcpEntryMessage prev, AcpEntryMessage next)
    {
        if (prev.Kind != AcpEntryKinds.Assistant || next.Kind != AcpEntryKinds.Assistant) return null;
        if (prev.IsStreaming != next.IsStreaming
            || !string.Equals(prev.ErrorText, next.ErrorText, StringComparison.Ordinal)
            || !string.Equals(prev.Duration, next.Duration, StringComparison.Ordinal)
            || !string.Equals(prev.StopReason, next.StopReason, StringComparison.Ordinal)
            || !string.Equals(prev.StopKind, next.StopKind, StringComparison.Ordinal)
            || !CollabEqual(prev.Collab, next.Collab)
            || !StructuredResultEqual(prev.StructuredResult, next.StructuredResult))
        {
            return null;
        }
        if (!ToolsEqual(prev.Tools, next.Tools) || !PlanEqual(prev.Plan, next.Plan)) return null;
        if (prev.Blocks is not { Count: > 0 } prevBlocks || next.Blocks is not { Count: > 0 } nextBlocks) return null;
        if (nextBlocks.Count < prevBlocks.Count) return null;

        List<AcpBlockDeltaMessage>? deltas = null;
        for (var i = 0; i < prevBlocks.Count; i++)
        {
            var pb = prevBlocks[i];
            var nb = nextBlocks[i];
            if (!string.Equals(pb.Id, nb.Id, StringComparison.Ordinal)
                || !string.Equals(pb.Kind, nb.Kind, StringComparison.Ordinal)
                || !string.Equals(pb.ToolId, nb.ToolId, StringComparison.Ordinal)
                || !string.Equals(pb.NoticeKind, nb.NoticeKind, StringComparison.Ordinal))
            {
                return null;
            }
            if (pb.Kind is AcpBlockKinds.Markdown or AcpBlockKinds.Thought)
            {
                var pt = pb.Text ?? "";
                var nt = nb.Text ?? "";
                if (string.Equals(pt, nt, StringComparison.Ordinal) && pb.IsStreaming == nb.IsStreaming) continue;
                if (nt.Length < pt.Length || !nt.StartsWith(pt, StringComparison.Ordinal)) return null;
                deltas ??= [];
                deltas.Add(new AcpBlockDeltaMessage
                {
                    EntryId = next.Id,
                    BlockId = nb.Id,
                    Kind = nb.Kind,
                    AppendText = nt.Length > pt.Length ? nt[pt.Length..] : null,
                    IsStreaming = pb.IsStreaming != nb.IsStreaming ? nb.IsStreaming : null,
                });
            }
            else
            {
                if (!string.Equals(pb.Text, nb.Text, StringComparison.Ordinal)
                    || pb.IsStreaming != nb.IsStreaming
                    || !ImageEqual(pb.Image, nb.Image))
                {
                    return null;
                }
            }
        }

        var prevId = prevBlocks[^1].Id;
        for (var i = prevBlocks.Count; i < nextBlocks.Count; i++)
        {
            var nb = nextBlocks[i];
            if (nb.Kind is not (AcpBlockKinds.Markdown or AcpBlockKinds.Thought)) return null;
            deltas ??= [];
            deltas.Add(new AcpBlockDeltaMessage
            {
                EntryId = next.Id,
                BlockId = nb.Id,
                Kind = nb.Kind,
                AfterBlockId = prevId,
                AppendText = nb.Text,
                IsStreaming = nb.IsStreaming,
            });
            prevId = nb.Id;
        }

        return deltas;
    }

    private static bool ToolsEqual(List<AcpToolMessage>? a, List<AcpToolMessage>? b)
    {
        var ac = a?.Count ?? 0;
        var bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (var i = 0; i < ac; i++)
        {
            var x = a![i];
            var y = b![i];
            if (!string.Equals(x.Id, y.Id, StringComparison.Ordinal)
                || !string.Equals(x.Title, y.Title, StringComparison.Ordinal)
                || !string.Equals(x.Kind, y.Kind, StringComparison.Ordinal)
                || !string.Equals(x.Status, y.Status, StringComparison.Ordinal)
                || !string.Equals(x.Command, y.Command, StringComparison.Ordinal)
                || !string.Equals(x.Path, y.Path, StringComparison.Ordinal)
                || x.Added != y.Added
                || x.Removed != y.Removed
                || x.ExitCode != y.ExitCode
                || !string.Equals(x.Output, y.Output, StringComparison.Ordinal))
            {
                return false;
            }
            var ad = x.Diff?.Count ?? 0;
            var bd = y.Diff?.Count ?? 0;
            if (ad != bd) return false;
            for (var j = 0; j < ad; j++)
            {
                if (!string.Equals(x.Diff![j], y.Diff![j], StringComparison.Ordinal)) return false;
            }
        }
        return true;
    }

    private static bool CollabEqual(AcpCollabCorrelationMessage? a, AcpCollabCorrelationMessage? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.ThreadId, b.ThreadId, StringComparison.Ordinal)
            && string.Equals(a.TaskId, b.TaskId, StringComparison.Ordinal)
            && string.Equals(a.DeliveryId, b.DeliveryId, StringComparison.Ordinal)
            && a.ExpectsReply == b.ExpectsReply
            && a.Deferred == b.Deferred;
    }

    private static bool StructuredResultEqual(AcpStructuredResultMessage? a, AcpStructuredResultMessage? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.Outcome, b.Outcome, StringComparison.Ordinal)
            && string.Equals(a.Summary, b.Summary, StringComparison.Ordinal)
            && string.Equals(a.DeliveryId, b.DeliveryId, StringComparison.Ordinal)
            && string.Equals(a.ExitReason, b.ExitReason, StringComparison.Ordinal)
            && StringsEqual(a.Artifacts, b.Artifacts)
            && StringsEqual(a.ModifiedFiles, b.ModifiedFiles);
    }

    private static bool StringsEqual(List<string>? a, List<string>? b)
    {
        var ac = a?.Count ?? 0;
        var bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (var i = 0; i < ac; i++)
        {
            if (!string.Equals(a![i], b![i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static bool PlanEqual(List<AcpPlanEntryMessage>? a, List<AcpPlanEntryMessage>? b)
    {
        var ac = a?.Count ?? 0;
        var bc = b?.Count ?? 0;
        if (ac != bc) return false;
        for (var i = 0; i < ac; i++)
        {
            if (!string.Equals(a![i].Content, b![i].Content, StringComparison.Ordinal)
                || !string.Equals(a[i].Status, b[i].Status, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static bool ImageEqual(AcpImageMessage? a, AcpImageMessage? b)
    {
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        return string.Equals(a.Id, b.Id, StringComparison.Ordinal)
            && string.Equals(a.Status, b.Status, StringComparison.Ordinal)
            && a.Progress == b.Progress
            && Math.Abs(a.AspectRatio - b.AspectRatio) < 0.001
            && string.Equals(a.Prompt, b.Prompt, StringComparison.Ordinal)
            && string.Equals(a.AltText, b.AltText, StringComparison.Ordinal)
            && string.Equals(a.FilePath, b.FilePath, StringComparison.Ordinal)
            && string.Equals(a.Uri, b.Uri, StringComparison.Ordinal)
            && string.Equals(a.ErrorMessage, b.ErrorMessage, StringComparison.Ordinal);
    }

    /// <summary>
    /// Makes an entry that is still too large for a message smaller, least useful first: long outputs and diffs of
    /// its tools, then what it thought, then the start of its answer. Returns it with the size and hash of what it is
    /// now written as.
    /// </summary>
    internal static (AcpEntryMessage Entry, int ByteLength, ulong Hash) Fit(AcpEntryMessage entry)
    {
        if (Fits(entry, out var size)) return (entry, size.ByteLength, size.Hash);
        foreach (var tool in entry.Tools ?? [])
        {
            tool.Output = Tail(tool.Output, 512);
            if (tool.Diff is { Count: > 40 } diff) tool.Diff = diff[..40];
        }
        if (Fits(entry, out size)) return (entry, size.ByteLength, size.Hash);
        entry.Thought = Tail(entry.Thought, 2 * 1024);
        if (entry.StructuredResult is not null)
        {
            // Bound a transport copy; the host's report object must retain its original summary and refs.
            var result = CloneStructuredResult(entry.StructuredResult)!;
            result.Summary = Tail(result.Summary, 4 * 1024);
            entry.StructuredResult = result;
        }
        foreach (var note in entry.Notes ?? [])
        {
            note.Text = Tail(note.Text, 1024) ?? "";
        }
        foreach (var block in entry.Blocks ?? [])
        {
            if (block.Kind == AcpBlockKinds.Thought) block.Text = Tail(block.Text, 2 * 1024);
        }
        foreach (var tool in entry.Tools ?? [])
        {
            tool.Output = null;
            tool.Diff = null;
            tool.Command = Tail(tool.Command, 256);
        }
        if (Fits(entry, out size)) return (entry, size.ByteLength, size.Hash);
        entry.Text = Tail(entry.Text, 8 * 1024);
        entry.Thought = null;
        entry.Notes = null;
        foreach (var block in entry.Blocks ?? [])
        {
            if (block.Kind == AcpBlockKinds.Markdown) block.Text = Tail(block.Text, 4 * 1024);
            else if (block.Kind == AcpBlockKinds.Thought) block.Text = Tail(block.Text, 512);
        }
        if (entry.Tools is { Count: > 100 } tools) entry.Tools = tools[^100..];
        size = Fingerprint(entry);
        return (entry, size.ByteLength, size.Hash);
    }

    // Whether the entry is within its budget, measured with its hash when it is. Every character is written as at
    // least a byte, so an entry whose texts alone are longer than the budget is too large without writing it out.
    private static bool Fits(AcpEntryMessage entry, out (int ByteLength, ulong Hash) size)
    {
        size = default;
        if (TextLengthOf(entry) > EntryBudget) return false;
        size = Fingerprint(entry);
        return size.ByteLength <= EntryBudget;
    }

    // The characters of the long texts an entry carries, each written as at least one byte.
    private static long TextLengthOf(AcpEntryMessage entry)
    {
        long length = (entry.Text?.Length ?? 0) + (entry.Thought?.Length ?? 0);
        if (entry.Notes is { } notes)
        {
            foreach (var note in notes) length += note.Text?.Length ?? 0;
        }
        if (entry.Blocks is { } blocks)
        {
            foreach (var block in blocks) length += block.Text?.Length ?? 0;
        }
        if (entry.Tools is { } tools)
        {
            foreach (var tool in tools)
            {
                length += (tool.Output?.Length ?? 0) + (tool.Command?.Length ?? 0);
                if (tool.Diff is { } diff)
                {
                    foreach (var line in diff) length += line?.Length ?? 0;
                }
            }
        }
        return length;
    }

    /// <summary>The end of a long text, marked as cut: what was said last is what a device needs to see.</summary>
    internal static string? Tail(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;
        var start = text.Length - (max - 1);
        // Never half of a character that takes two.
        if (char.IsLowSurrogate(text[start])) start++;
        return "…" + text[start..];
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
