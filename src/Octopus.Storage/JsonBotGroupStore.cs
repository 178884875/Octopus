using System.Text.Json;
using Octopus.Core.Bots;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>
/// Persists Bot Group definitions in <c>&lt;DataDirectory&gt;/bot-groups.json</c> and per-group message transcripts
/// and pending deliveries in <c>&lt;DataDirectory&gt;/bot-groups/&lt;groupId&gt;.json</c>.
/// Updates mutate in-memory state immediately and debounce disk writes onto a pool thread, avoiding synchronous
/// <c>FlushFileBuffers</c> stalls and write amplification during multi-bot turns. Clean rooms beyond
/// <see cref="MaxCachedRooms"/> are evicted in LRU order to bound resident heap.
/// </summary>
public sealed class JsonBotGroupStore(IAppPaths paths) : IBotGroupStore, IDisposable
{
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(300);
    internal const int MaxCachedRooms = 16;

    private readonly string _indexPath = Path.Combine(paths.DataDirectory, "bot-groups.json");
    private readonly string _roomsDir = Path.Combine(paths.DataDirectory, "bot-groups");
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, LinkedListNode<RoomCacheEntry>> _rooms = new(StringComparer.Ordinal);
    private readonly LinkedList<RoomCacheEntry> _roomLru = new();
    private readonly HashSet<string> _dirtyRooms = new(StringComparer.Ordinal);
    private Timer? _timer;
    private volatile bool _loaded;
    private bool _indexDirty;
    private bool _disposed;

    private sealed class RoomCacheEntry(string groupId, BotGroupRoomDocument document)
    {
        public string GroupId { get; } = groupId;
        public BotGroupRoomDocument Document { get; set; } = document;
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
            room = NormalizeRoom(room, groupId);
            PutRoomLocked(groupId, room);
            _dirtyRooms.Add(groupId);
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

    private void ScheduleWriteLocked()
    {
        _timer ??= new Timer(_ => WritePending());
        _timer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
    }

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[]? indexBytes = null;
            List<(string GroupId, byte[] Bytes)>? roomPayloads = null;

            lock (_gate)
            {
                if (!_indexDirty && _dirtyRooms.Count == 0)
                {
                    return;
                }

                if (_indexDirty)
                {
                    _indexDirty = false;
                    indexBytes = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<BotGroupsDocument>());
                }

                if (_dirtyRooms.Count > 0)
                {
                    roomPayloads = new List<(string, byte[])>(_dirtyRooms.Count);
                    foreach (var groupId in _dirtyRooms)
                    {
                        if (_rooms.TryGetValue(groupId, out var node))
                        {
                            var bytes = JsonSerializer.SerializeToUtf8Bytes(node.Value.Document, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>());
                            roomPayloads.Add((groupId, bytes));
                        }
                    }
                    _dirtyRooms.Clear();
                }

                EvictCleanRoomsLocked();
            }

            if (indexBytes is not null)
            {
                try
                {
                    WriteBytesAtomic(_indexPath, indexBytes);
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

            if (roomPayloads is not null)
            {
                foreach (var (groupId, bytes) in roomPayloads)
                {
                    try
                    {
                        Directory.CreateDirectory(_roomsDir);
                        WriteBytesAtomic(RoomPath(groupId), bytes);
                        LastError = null;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                    {
                        LastError = e;
                        lock (_gate)
                        {
                            if (_rooms.ContainsKey(groupId))
                            {
                                _dirtyRooms.Add(groupId);
                            }
                        }
                    }
                }
            }
        }
    }

    private static void WriteBytesAtomic(string path, byte[] bytes)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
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
        if (!File.Exists(path) || !AtomicFile.TryReadAllText(path, out var text))
        {
            room = NormalizeRoom(null, groupId);
        }
        else
        {
            try
            {
                room = NormalizeRoom(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<BotGroupRoomDocument>()), groupId);
            }
            catch (JsonException)
            {
                AtomicFile.Quarantine(path);
                room = NormalizeRoom(null, groupId);
            }
        }
        PutRoomLocked(groupId, room);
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
            if (!_dirtyRooms.Contains(cursor.Value.GroupId))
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

    public static BotGroupRoomDocument NormalizeRoom(BotGroupRoomDocument? room, string groupId)
    {
        room ??= new BotGroupRoomDocument();
        room.Version = Math.Max(1, room.Version);
        room.GroupId = groupId.Trim();
        room.Messages ??= [];
        room.PendingDeliveries ??= [];

        var seenMessages = new HashSet<string>(room.Messages.Count, StringComparer.Ordinal);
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
        HashSet<string>? seenOps = null;
        for (var i = 0; i < room.Messages.Count; i++)
        {
            var msg = room.Messages[i];
            msg.Id = msg.Id.Trim();
            msg.GroupId = room.GroupId;
            msg.Turns ??= [];
            if (msg.Turns.Count > 0)
            {
                seenOps ??= new HashSet<string>(StringComparer.Ordinal);
                seenOps.Clear();
                var needsTurnCompact = false;
                for (var t = 0; t < msg.Turns.Count; t++)
                {
                    var turn = msg.Turns[t];
                    if (turn is null || string.IsNullOrWhiteSpace(turn.OperationId) || !seenOps.Add(turn.OperationId.Trim()))
                    {
                        needsTurnCompact = true;
                        break;
                    }
                }
                if (needsTurnCompact)
                {
                    seenOps.Clear();
                    msg.Turns.RemoveAll(t => t is null || string.IsNullOrWhiteSpace(t.OperationId) || !seenOps.Add(t.OperationId.Trim()));
                }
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

        if (room.PendingDeliveries.Count > 0)
        {
            var seenPending = new HashSet<string>(room.PendingDeliveries.Count, StringComparer.Ordinal);
            room.PendingDeliveries.RemoveAll(p =>
                p is null
                || string.IsNullOrWhiteSpace(p.OperationId)
                || !seenPending.Add(p.OperationId.Trim()));
        }

        return room;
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
