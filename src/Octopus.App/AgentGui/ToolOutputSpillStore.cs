using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;

namespace Octopus.App.AgentGui;

/// <summary>
/// Session/turn-scoped temporary disk spill store for tool outputs and diffs that exceed inline timeline bounds.
/// Keeps UI memory bounded while preserving full un-truncated payloads until the owning tool/turn/tab is disposed.
/// Writes are offloaded onto a background sequential worker (coalescing rapid snapshot overwrites) so streaming
/// large tool outputs never blocks the UI thread, while <see cref="ReadAll"/> synchronizes any pending writes.
/// </summary>
public sealed class ToolOutputSpillStore : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly ConcurrentDictionary<string, ToolOutputSpillStore> PathOwners = new(StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly string _rootDirectory;
    private readonly Channel<SpillOp> _ops = Channel.CreateUnbounded<SpillOp>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly ConcurrentDictionary<string, string> _latestSnapshots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _ownedPaths = new(StringComparer.Ordinal);
    private Task? _writerTask;
    private long _enqueuedSeq;
    private long _completedSeq;
    private bool _directoryCreated;
    private bool _disposed;

    public ToolOutputSpillStore(string? rootDirectory = null)
    {
        _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
            ? Path.Combine(Path.GetTempPath(), "octopus-timeline-spill", Guid.NewGuid().ToString("N"))
            : rootDirectory;
    }

    public string RootDirectory => _rootDirectory;

    /// <summary>Queues a snapshot write for a named spill payload and returns its full path without blocking the UI thread.</summary>
    public string? WriteSnapshot(string key, string content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        string path;
        lock (_gate)
        {
            if (_disposed) return null;
            path = ComputeFilePath(key);
            _ownedPaths.Add(path);
            PathOwners[path] = this;
            _latestSnapshots[path] = content;
            _enqueuedSeq++;
            EnsureWriterStartedLocked();
            _ops.Writer.TryWrite(new SpillOp(SpillOpKind.Snapshot, path, null, null, _enqueuedSeq));
        }
        return path;
    }

    /// <summary>
    /// Queues incremental chunk appends to a spill payload on disk. When spilling for the first time,
    /// writes <paramref name="initialPrefix"/> before appending <paramref name="chunks"/>.
    /// </summary>
    public string? AppendChunks(string key, string? initialPrefix, IReadOnlyList<string> chunks)
    {
        if (chunks.Count == 0 && string.IsNullOrEmpty(initialPrefix)) return null;
        string[]? copiedChunks = chunks.Count > 0 ? [.. chunks] : null;
        string path;
        lock (_gate)
        {
            if (_disposed) return null;
            path = ComputeFilePath(key);
            _ownedPaths.Add(path);
            PathOwners[path] = this;
            _enqueuedSeq++;
            EnsureWriterStartedLocked();
            _ops.Writer.TryWrite(new SpillOp(SpillOpKind.Append, path, initialPrefix, copiedChunks, _enqueuedSeq));
        }
        return path;
    }

    /// <summary>Reads a previously spilled payload from disk, flushing any queued background writes first.</summary>
    public static string? ReadAll(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (PathOwners.TryGetValue(path, out var owner))
        {
            owner.FlushPending();
        }
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Utf8NoBom) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Asynchronously flushes any queued writes and reads a previously spilled payload off the caller thread.</summary>
    public static async Task<string?> ReadAllAsync(string? path, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (PathOwners.TryGetValue(path, out var owner))
        {
            await owner.FlushPendingAsync().ConfigureAwait(false);
        }
        try
        {
            return File.Exists(path) ? await File.ReadAllTextAsync(path, Utf8NoBom, cancellationToken).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Waits until all writes queued before this call have finished hitting disk.</summary>
    public void FlushPending() => FlushPendingAsync().GetAwaiter().GetResult();

    /// <summary>Asynchronously completes once all writes queued before this call have hit disk.</summary>
    public Task FlushPendingAsync()
    {
        long target;
        lock (_gate)
        {
            if (_disposed) return Task.CompletedTask;
            target = _enqueuedSeq;
            if (Volatile.Read(ref _completedSeq) >= target || _writerTask is null) return Task.CompletedTask;
        }
        var wait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_disposed || Volatile.Read(ref _completedSeq) >= target) return Task.CompletedTask;
            if (!_ops.Writer.TryWrite(new SpillOp(SpillOpKind.Fence, string.Empty, null, null, target, wait)))
            {
                return Task.CompletedTask;
            }
        }
        return wait.Task;
    }

    private void EnsureWriterStartedLocked()
    {
        _writerTask ??= Task.Run(DrainWritesAsync);
    }

    private async Task DrainWritesAsync()
    {
        try
        {
            await foreach (var op in _ops.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (op.Kind == SpillOpKind.Fence)
                {
                    op.Fence?.TrySetResult();
                    continue;
                }
                if (Volatile.Read(ref _disposed))
                {
                    Volatile.Write(ref _completedSeq, op.Seq);
                    continue;
                }
                try
                {
                    EnsureDirectoryCreated();
                    if (op.Kind == SpillOpKind.Snapshot)
                    {
                        if (_latestSnapshots.TryRemove(op.Path, out var latest))
                        {
                            File.WriteAllText(op.Path, latest, Utf8NoBom);
                        }
                    }
                    else if (op.Kind == SpillOpKind.Append)
                    {
                        var exists = File.Exists(op.Path);
                        using var stream = new FileStream(op.Path, exists ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                        using var writer = new StreamWriter(stream, Utf8NoBom);
                        var hasPrior = exists && stream.Length > 0;
                        if (!exists && !string.IsNullOrEmpty(op.InitialPrefix))
                        {
                            writer.Write(op.InitialPrefix);
                            hasPrior = true;
                        }
                        if (op.Chunks is { Length: > 0 } chunks)
                        {
                            for (var i = 0; i < chunks.Length; i++)
                            {
                                if (hasPrior) writer.Write('\n');
                                writer.Write(chunks[i]);
                                hasPrior = true;
                            }
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                finally
                {
                    Volatile.Write(ref _completedSeq, op.Seq);
                }
            }
        }
        finally
        {
            while (_ops.Reader.TryRead(out var leftover))
            {
                leftover.Fence?.TrySetResult();
            }
        }
    }

    private void EnsureDirectoryCreated()
    {
        if (_directoryCreated) return;
        Directory.CreateDirectory(_rootDirectory);
        _directoryCreated = true;
    }

    private string ComputeFilePath(string key) => Path.Combine(_rootDirectory, SanitizeFileName(key));

    private static string SanitizeFileName(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "payload.log";
        Span<char> buffer = stackalloc char[Math.Min(key.Length, 96)];
        var len = 0;
        foreach (var c in key)
        {
            if (len >= buffer.Length) break;
            buffer[len++] = char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_';
        }
        var trimmed = buffer[..len].Trim('.');
        return trimmed.IsEmpty ? "payload.log" : new string(trimmed);
    }

    public void Dispose()
    {
        Task? writer;
        List<string> paths;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _ops.Writer.TryComplete();
            writer = _writerTask;
            paths = [.. _ownedPaths];
            _ownedPaths.Clear();
        }
        foreach (var p in paths)
        {
            PathOwners.TryRemove(new KeyValuePair<string, ToolOutputSpillStore>(p, this));
        }
        _latestSnapshots.Clear();
        if (writer is not null)
        {
            try { writer.Wait(TimeSpan.FromSeconds(2)); }
            catch (AggregateException) { }
        }
        if (!_directoryCreated) return;
        try
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private enum SpillOpKind : byte
    {
        Snapshot,
        Append,
        Fence,
    }

    private readonly record struct SpillOp(
        SpillOpKind Kind,
        string Path,
        string? InitialPrefix,
        string[]? Chunks,
        long Seq,
        TaskCompletionSource? Fence = null);
}
