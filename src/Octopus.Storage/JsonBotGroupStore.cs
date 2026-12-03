using System.Text.Json;
using Octopus.Core.Bots;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// Persists Bot Group definitions in <c>&lt;DataDirectory&gt;/bot-groups.json</c> and per-group message transcripts
/// and pending deliveries in <c>&lt;DataDirectory&gt;/bot-groups/&lt;groupId&gt;.json</c>.
/// Updates mutate in-memory state immediately and debounce disk writes onto a pool thread, avoiding synchronous
/// <c>FlushFileBuffers</c> stalls and write amplification during multi-bot turns. A room is written from a copy taken
/// under the lock and streamed to disk outside it, so a large transcript never holds up the next update. Clean rooms
/// beyond <see cref="MaxCachedRooms"/> are evicted in LRU order to bound resident heap.
/// </summary>
public sealed class JsonBotGroupStore(IAppPaths paths) : IBotGroupStore, IDisposable
{
    private const long WriteDelayMs = 300;
    // Each write of a room is a whole rewrite: a big room waits for a longer pause in a busy round...
    private const long MaxWriteDelayMs = 2000;
    private const long WriteDelayPerMebibyteMs = 60;
    // ...but changes never stay unwritten longer than this while updates keep coming.
    private const long MaxWriteLatencyMs = 5000;
    internal const int MaxCachedRooms = 16;

    private readonly string _indexPath = Path.Combine(paths.DataDirectory, "bot-groups.json");
    private readonly string _roomsDir = Path.Combine(paths.DataDirectory, "bot-groups");
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, LinkedListNode<RoomCacheEntry>> _rooms = new(StringComparer.Ordinal);
    private readonly LinkedList<RoomCacheEntry> _roomLru = new();
    private readonly HashSet<string> _dirtyRooms = new(StringComparer.Ordinal);
    // Rooms copied for writing whose file is not on disk yet: they stay cached so a read cannot get the older file.
    private readonly HashSet<string> _writingRooms = new(StringComparer.Ordinal);
    // Reused by NormalizeRoom under _gate: a set the size of a big transcript is a large-object allocation per update.
    private readonly HashSet<string> _normalizeIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _normalizeOps = new(StringComparer.Ordinal);
    private Timer? _timer;
    private long _dirtySince;
    private long _pendingDelayMs;
    private volatile bool _loaded;
    private bool _indexDirty;
    private bool _disposed;

    private sealed class RoomCacheEntry(string groupId, BotGroupRoomDocument document)
    {
        public string GroupId { get; } = groupId;
        public BotGroupRoomDocument Document { get; set; } = document;
        /// <summary>About how large the room's file is, from its last read or write.</summary>
        public long Bytes { get; set; }
    }

    public BotGroupsDocument Current
    {
        get
        {
            EnsureLoaded();
            return field;
        }
        private set;
    } = new();

    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        Flush();
        lock (_gate)
        {
            Current = ReadIndex();
            _rooms.Clear();
            _roomLru.Clear();
            _dirtyRooms.Clear();
            _loaded = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<BotGroupsDocument> mutate)
    {
        var writeNow = false;
        lock (_gate)
        {
            if (!_loaded)
            {
                Current = ReadIndex();
                _loaded = true;
            }
            mutate(Current);
            Current = Normalize(Current);
            _indexDirty = true;
            if (_disposed)
            {
                writeNow = true;
            }
            else
            {
                ScheduleWriteLocked();
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public BotGroupRoomDocument ReadRoom(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return new BotGroupRoomDocument();
        lock (_gate)
        {
            return GetOrLoadRoomLocked(groupId);
        }
    }

    public BotGroupRoomDocument UpdateRoom(string groupId, Action<BotGroupRoomDocument> mutate)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return new BotGroupRoomDocument();
        BotGroupRoomDocument room;
        var writeNow = false;
        lock (_gate)
        {
            room = GetOrLoadRoomLocked(groupId);
            mutate(room);
            room = NormalizeRoom(room, groupId, _normalizeIds, _normalizeOps);
            PutRoomLocked(groupId, room);
            _dirtyRooms.Add(groupId);
            if (_disposed)
            {
                writeNow = true;
            }
            else
            {
                ScheduleWriteLocked(_rooms.TryGetValue(groupId, out var entry) ? entry.Value.Bytes : 0);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        return room;
    }

    public void DeleteRoom(string groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return;
        lock (_writeGate)
        {
            lock (_gate)
            {
                RemoveRoomLocked(groupId);
                _dirtyRooms.Remove(groupId);
            }
            try
            {
                var path = RoomPath(groupId);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                LastError = e;
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        WritePending();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
        WritePending();
    }

    /// <summary>
    /// Arms the debounced write: after a pause of <see cref="WriteDelayMs"/> (longer for a big room, whose every write
    /// is a whole rewrite), and no later than <see cref="MaxWriteLatencyMs"/> after the first unwritten change.
    /// </summary>
    private void ScheduleWriteLocked(long roomBytes = 0)
    {
        var now = Environment.TickCount64;
        if (_dirtySince == 0) _dirtySince = now;
        _pendingDelayMs = Math.Max(_pendingDelayMs, WriteDelayFor(roomBytes));
        var due = Math.Min(now + _pendingDelayMs, _dirtySince + MaxWriteLatencyMs);
        _timer ??= new Timer(_ => WritePending());
        _timer.Change(TimeSpan.FromMilliseconds(Math.Max(0, due - now)), Timeout.InfiniteTimeSpan);
    }

    internal static long WriteDelayFor(long roomBytes) =>
        Math.Clamp(WriteDelayMs + roomBytes / (1024 * 1024) * WriteDelayPerMebibyteMs, WriteDelayMs, MaxWriteDelayMs);

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[]? indexBytes = null;
            List<(string GroupId, BotGroupRoomDocument Snapshot)>? rooms = null;

            lock (_gate)
            {
                if (!_indexDirty && _dirtyRooms.Count == 0)
                {
                    return;
                }
                _dirtySince = 0;
                _pendingDelayMs = 0;

                if (_indexDirty)
                {
                    _indexDirty = false;
                    indexBytes = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
                }

                if (_dirtyRooms.Count > 0)
                {
                    rooms = new List<(string, BotGroupRoomDocument)>(_dirtyRooms.Count);
                    foreach (var groupId in _dirtyRooms)
                    {
                        if (_rooms.TryGetValue(groupId, out var node))
                        {
                            // Serializing a transcript of many megabytes here would hold every update (and the UI
                            // thread behind it) for as long; copying its objects takes a few milliseconds.
                            rooms.Add((groupId, node.Value.Document.Copy()));
                            _writingRooms.Add(groupId);
                        }
                    }
                    _dirtyRooms.Clear();
                }
            }

            if (indexBytes is not null)
            {
                try
                {
                    AtomicFile.WriteAllBytes(_indexPath, indexBytes);
                    LastError = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    LastError = e;
                    lock (_gate)
                    {
                        _indexDirty = true;
                    }
                }
            }

            if (rooms is not null)
            {
                foreach (var (groupId, snapshot) in rooms)
                {
                    long? written = null;
                    try
                    {
                        UnixFile.EnsurePrivateDirectory(_roomsDir);
                        var path = RoomPath(groupId);
                        AtomicFile.WriteJson(path, snapshot, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
                        written = new FileInfo(path).Length;
                        LastError = null;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        LastError = e;
                    }
                    lock (_gate)
                    {
                        _writingRooms.Remove(groupId);
                        if (_rooms.TryGetValue(groupId, out var node))
                        {
                            if (written is { } bytes) node.Value.Bytes = bytes;
                            else _dirtyRooms.Add(groupId);
                        }
                    }
                }
            }

            lock (_gate)
            {
                EvictCleanRoomsLocked();
            }
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            Current = ReadIndex();
            _loaded = true;
        }
    }

    private BotGroupsDocument ReadIndex()
    {
        if (!File.Exists(_indexPath) || !AtomicFile.TryReadAllText(_indexPath, out var text)) return new BotGroupsDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_indexPath);
            return new BotGroupsDocument();
        }
    }

    private BotGroupRoomDocument GetOrLoadRoomLocked(string groupId)
    {
        if (_rooms.TryGetValue(groupId, out var cachedNode))
        {
            if (cachedNode != _roomLru.First)
            {
                _roomLru.Remove(cachedNode);
                _roomLru.AddFirst(cachedNode);
            }
            return cachedNode.Value.Document;
        }

        var path = RoomPath(groupId);
        BotGroupRoomDocument room;
        long bytes = 0;
        if (!File.Exists(path) || !AtomicFile.TryReadAllText(path, out var text))
        {
            room = NormalizeRoom(null, groupId);
        }
        else
        {
            bytes = text.Length;
            try
            {
                room = NormalizeRoom(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>()), groupId, _normalizeIds, _normalizeOps);
            }
            catch (JsonException)
            {
                AtomicFile.Quarantine(path);
                room = NormalizeRoom(null, groupId);
            }
        }
        PutRoomLocked(groupId, room);
        _rooms[groupId].Value.Bytes = bytes;
        EvictCleanRoomsLocked();
        return room;
    }

    private void PutRoomLocked(string groupId, BotGroupRoomDocument room)
    {
        if (_rooms.TryGetValue(groupId, out var existing))
        {
            existing.Value.Document = room;
            if (existing != _roomLru.First)
            {
                _roomLru.Remove(existing);
                _roomLru.AddFirst(existing);
            }
            return;
        }
        var node = new LinkedListNode<RoomCacheEntry>(new RoomCacheEntry(groupId, room));
        _roomLru.AddFirst(node);
        _rooms[groupId] = node;
    }

    private void RemoveRoomLocked(string groupId)
    {
        if (_rooms.Remove(groupId, out var node))
        {
            _roomLru.Remove(node);
        }
    }

    private void EvictCleanRoomsLocked()
    {
        if (_rooms.Count <= MaxCachedRooms) return;
        var cursor = _roomLru.Last;
        while (_rooms.Count > MaxCachedRooms && cursor is not null)
        {
            var prev = cursor.Previous;
            if (!_dirtyRooms.Contains(cursor.Value.GroupId) && !_writingRooms.Contains(cursor.Value.GroupId))
            {
                _rooms.Remove(cursor.Value.GroupId);
                _roomLru.Remove(cursor);
            }
            cursor = prev;
        }
    }

    private string RoomPath(string groupId)
    {
        var safe = JsonBotStore.SanitizeSlug(groupId, "group");
        return Path.Combine(_roomsDir, $"{safe}.json");
    }

    public static BotGroupsDocument Normalize(BotGroupsDocument? document)
    {
        document ??= new BotGroupsDocument();
        document.Version = Math.Max(1, document.Version);
        document.Groups ??= [];

        var seenGroups = new HashSet<string>(StringComparer.Ordinal);
        document.Groups.RemoveAll(g => g is null || string.IsNullOrWhiteSpace(g.Id) || !seenGroups.Add(g.Id.Trim()));

        foreach (var group in document.Groups)
        {
            group.Id = group.Id.Trim();
            group.Name = string.IsNullOrWhiteSpace(group.Name) ? "Bot Group" : group.Name.Trim();
            group.HostDeviceKey = string.IsNullOrWhiteSpace(group.HostDeviceKey) ? "local" : group.HostDeviceKey.Trim();
            group.Revision = Math.Max(1, group.Revision);
            group.MaxHops = Math.Clamp(group.MaxHops <= 0 ? BotGroupDefinition.DefaultMaxHops : group.MaxHops, 1, 30);
            group.ReplyMode ??= new BotGroupReplyMode();
            group.Members ??= [];
            group.FormerChatIds ??= [];
            group.Threads ??= [];

            NormalizeMembers(group.Members);
            group.FormerChatIds = group.FormerChatIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => id.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var seenThreads = new HashSet<string>(StringComparer.Ordinal);
            group.Threads.RemoveAll(t => t is null || string.IsNullOrWhiteSpace(t.Id) || !seenThreads.Add(t.Id.Trim()));
            foreach (var thread in group.Threads)
            {
                thread.Id = thread.Id.Trim();
                thread.Members ??= [];
                thread.FormerChatIds ??= [];
                NormalizeMembers(thread.Members);
                thread.FormerChatIds = thread.FormerChatIds
                    .Where(id => !string.IsNullOrWhiteSpace(id))
                    .Select(id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (!string.IsNullOrWhiteSpace(thread.Title) && thread.Title.Length > 80)
                {
                    thread.Title = thread.Title[..80];
                }
            }

            if (group.ReplyMode.Kind == BotGroupReplyModeKind.Bot
                && (string.IsNullOrWhiteSpace(group.ReplyMode.BotId)
                    || group.Members.All(m => m.BotId != group.ReplyMode.BotId)))
            {
                group.ReplyMode = new BotGroupReplyMode { Kind = BotGroupReplyModeKind.Mentions };
            }
        }

        return document;
    }

    public static BotGroupRoomDocument NormalizeRoom(BotGroupRoomDocument? room, string groupId) => NormalizeRoom(room, groupId, null, null);

    private static BotGroupRoomDocument NormalizeRoom(BotGroupRoomDocument? room, string groupId, HashSet<string>? idScratch, HashSet<string>? opScratch)
    {
        room ??= new BotGroupRoomDocument();
        room.Version = Math.Max(1, room.Version);
        room.GroupId = groupId.Trim();
        room.Messages ??= [];
        room.PendingDeliveries ??= [];

        var seenMessages = idScratch ?? new HashSet<string>(room.Messages.Count, StringComparer.Ordinal);
        seenMessages.Clear();
        var needsMessageCompact = false;
        for (var i = 0; i < room.Messages.Count; i++)
        {
            var m = room.Messages[i];
            if (m is null || string.IsNullOrWhiteSpace(m.Id) || !seenMessages.Add(m.Id.Trim()))
            {
                needsMessageCompact = true;
                break;
            }
        }
        if (needsMessageCompact)
        {
            seenMessages.Clear();
            room.Messages.RemoveAll(m => m is null || string.IsNullOrWhiteSpace(m.Id) || !seenMessages.Add(m.Id.Trim()));
        }

        var maxSeq = 0L;
        var prevSeq = long.MinValue;
        var isSorted = true;
        var seenOps = opScratch;
        for (var i = 0; i < room.Messages.Count; i++)
        {
            var msg = room.Messages[i];
            msg.Id = msg.Id.Trim();
            msg.GroupId = room.GroupId;
            msg.Turns ??= [];
            if (msg.Turns.Count > 0 && !TurnsAreDistinct(msg.Turns, ref seenOps))
            {
                seenOps ??= new HashSet<string>(StringComparer.Ordinal);
                seenOps.Clear();
                msg.Turns.RemoveAll(t => t is null || string.IsNullOrWhiteSpace(t.OperationId) || !seenOps.Add(t.OperationId.Trim()));
            }
            if (msg.Sequence < prevSeq) isSorted = false;
            prevSeq = msg.Sequence;
            if (msg.Sequence > maxSeq) maxSeq = msg.Sequence;
        }
        if (!isSorted)
        {
            room.Messages.Sort((a, b) => a.Sequence.CompareTo(b.Sequence));
        }
        room.NextSequence = Math.Max(room.NextSequence, maxSeq + 1);

        seenMessages.Clear();
        seenOps?.Clear();
        if (room.PendingDeliveries.Count > 0)
        {
            var seenPending = seenMessages;
            room.PendingDeliveries.RemoveAll(p =>
                p is null
                || string.IsNullOrWhiteSpace(p.OperationId)
                || !seenPending.Add(p.OperationId.Trim()));
        }

        return room;
    }

    // This runs over every message on every update. A message has a handful of turns, and comparing their operation
    // ids pairwise is far cheaper than clearing a set and hashing each of them.
    private static bool TurnsAreDistinct(List<BotGroupTurn> turns, ref HashSet<string>? scratch)
    {
        if (turns.Count <= 16)
        {
            for (var a = 0; a < turns.Count; a++)
            {
                var turn = turns[a];
                if (turn is null || string.IsNullOrWhiteSpace(turn.OperationId)) return false;
                var id = turn.OperationId.AsSpan().Trim();
                for (var b = 0; b < a; b++)
                {
                    if (id.SequenceEqual(turns[b].OperationId.AsSpan().Trim())) return false;
                }
            }
            return true;
        }
        scratch ??= new HashSet<string>(StringComparer.Ordinal);
        scratch.Clear();
        foreach (var turn in turns)
        {
            if (turn is null || string.IsNullOrWhiteSpace(turn.OperationId) || !scratch.Add(turn.OperationId.Trim())) return false;
        }
        return true;
    }

    private static void NormalizeMembers(List<BotGroupMember> members)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        members.RemoveAll(m =>
            m is null
            || string.IsNullOrWhiteSpace(m.BotId)
            || string.IsNullOrWhiteSpace(m.ChatId)
            || !seen.Add(m.BotId.Trim()));
        foreach (var m in members)
        {
            m.BotId = m.BotId.Trim();
            m.ChatId = m.ChatId.Trim();
            m.StoppedThroughSequence = Math.Max(0, m.StoppedThroughSequence);
        }
    }
}
