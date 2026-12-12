namespace Octopus.FileSystem;

internal sealed class FileContentIndex(TimeProvider timeProvider) : IDisposable
{
    private readonly Lock _gate = new();
    private Workspace? _workspace;
    private bool _disposed;

    public bool IsReady(string root) => GetWorkspace(root)?.IsReady == true;

    public List<string>? FindCandidates(string root, string query, CancellationToken cancellationToken) =>
        GetWorkspace(root)?.FindCandidates(query, cancellationToken);

    private Workspace? GetWorkspace(string root) => Volatile.Read(ref _workspace) is { } workspace && workspace.Root == root ? workspace : null;

    public void Warm(string root)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_workspace?.Root != root)
            {
                _workspace?.Dispose();
                _workspace = new Workspace(root, timeProvider);
            }
            _workspace.Warm();
        }
    }

    public void PathReplaced(string path) => Volatile.Read(ref _workspace)?.PathReplaced(path);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _workspace?.Dispose();
            _workspace = null;
        }
    }

    private sealed class Workspace : IDisposable
    {
        private const int MinimumFiles = 256;
        private const int MaximumFiles = 80_000;
        private static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(5);
        private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

        private readonly Lock _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly HashSet<IndexedFile> _dirty = [];
        private readonly TimeProvider _timeProvider;
        private readonly FileSystemWatcher? _watcher;
        private Snapshot? _snapshot;
        private int _generation;
        private bool _building;
        private bool _refreshing;
        private bool _outsideSizeLimit;
        private bool _unreliable;
        private bool _disposed;

        public Workspace(string root, TimeProvider timeProvider)
        {
            Root = root;
            _timeProvider = timeProvider;
            try
            {
                _watcher = new FileSystemWatcher(Path.GetFullPath(root))
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                        | NotifyFilters.Attributes | NotifyFilters.Security,
                    InternalBufferSize = 64 * 1024,
                };
                _watcher.Changed += (_, e) => OnFileChanged(e.FullPath);
                _watcher.Created += (_, e) => PathReplaced(e.FullPath);
                _watcher.Deleted += (_, e) => PathReplaced(e.FullPath);
                _watcher.Renamed += (_, e) =>
                {
                    PathReplaced(e.OldFullPath);
                    PathReplaced(e.FullPath);
                };
                _watcher.Error += (_, e) => Invalidate(e.GetException() is not InternalBufferOverflowException);
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _watcher?.Dispose();
                _watcher = null;
            }
        }

        public string Root { get; }

        public bool IsReady
        {
            get
            {
                lock (_gate) return CurrentSnapshot is not null;
            }
        }

        private Snapshot? CurrentSnapshot => _snapshot is { } snapshot && _timeProvider.GetElapsedTime(snapshot.CreatedAt) < SnapshotLifetime
            ? snapshot : null;

        public List<string>? FindCandidates(string query, CancellationToken cancellationToken)
        {
            Snapshot? snapshot;
            int generation;
            lock (_gate)
            {
                snapshot = CurrentSnapshot;
                generation = _generation;
            }
            if (snapshot is null) return null;

            var bits = ContentTrigrams.QueryBits(query);
            var candidates = new List<string>();
            foreach (var file in snapshot.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (ContentTrigrams.MightContain(file.Filter, bits)) candidates.Add(file.Path);
            }

            lock (_gate) return generation == _generation ? candidates : null;
        }

        public void Warm()
        {
            lock (_gate)
            {
                if (_disposed || _unreliable || _watcher is null || _outsideSizeLimit || _building || CurrentSnapshot is not null) return;
                _building = true;
                var generation = _generation;
                var cancellationToken = _stop.Token;
                _ = Task.Run(() => Build(generation, cancellationToken));
            }
        }

        private void Build(int generation, CancellationToken cancellationToken)
        {
            try
            {
                var files = FileSearchService.EnumerateContentFiles(Root, cancellationToken).Take(MaximumFiles + 1).ToArray();
                if (files.Length is < MinimumFiles or > MaximumFiles)
                {
                    lock (_gate) _outsideSizeLimit = _generation == generation;
                    return;
                }

                var ordered = new IndexedFile[files.Length];
                var byPath = new Dictionary<string, IndexedFile>(files.Length, StringComparer.Ordinal);
                for (var i = 0; i < files.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (generation != Volatile.Read(ref _generation)) return;
                    var (path, isLink) = files[i];
                    var entry = new IndexedFile(path, isLink ? null : ContentTrigrams.ReadFilter(path));
                    ordered[i] = entry;
                    if (!isLink) byPath.Add(path, entry);
                }
                lock (_gate)
                {
                    if (generation == _generation) _snapshot = new Snapshot(_timeProvider.GetTimestamp(), ordered, byPath);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate) _building = false;
            }
        }

        public void PathReplaced(string path)
        {
            if (_watcher is null) return;
            var relative = Path.GetRelativePath(_watcher.Path, path).AsSpan();
            if (relative is ".." || Path.IsPathRooted(relative)) return;
            var split = relative.IndexOfAny(Separators);
            while (split >= 0)
            {
                var directory = relative[..split];
                if (directory is ".." || FileSearchService.IsSkippedDirectory(directory)) return;
                relative = relative[(split + 1)..];
                split = relative.IndexOfAny(Separators);
            }
            if (FileSearchService.IsSkippedDirectory(relative) && Directory.Exists(path)) return;
            Invalidate();
        }

        private void OnFileChanged(string path)
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (_snapshot is not { } snapshot || !snapshot.ByPath.TryGetValue(path, out var entry))
                {
                    if (_building || _snapshot is not null) PathReplaced(path);
                    return;
                }
                _generation++;
                entry.Filter = null;
                _dirty.Add(entry);
                if (_refreshing) return;
                _refreshing = true;
                _ = Task.Run(RefreshChangedFiles);
            }
        }

        private void RefreshChangedFiles()
        {
            while (true)
            {
                IndexedFile[] dirty;
                Snapshot snapshot;
                lock (_gate)
                {
                    if (_snapshot is not { } current || _dirty.Count == 0)
                    {
                        _refreshing = false;
                        return;
                    }
                    snapshot = current;
                    dirty = [.. _dirty];
                    _dirty.Clear();
                }
                foreach (var file in dirty)
                {
                    var filter = ContentTrigrams.ReadFilter(file.Path);
                    lock (_gate)
                    {
                        if (!ReferenceEquals(snapshot, _snapshot)) break;
                        if (!_dirty.Contains(file)) file.Filter = filter;
                    }
                }
            }
        }

        private void Invalidate(bool unreliable = false)
        {
            lock (_gate)
            {
                _snapshot = null;
                _outsideSizeLimit = false;
                _unreliable |= unreliable;
                _dirty.Clear();
                _generation++;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                Invalidate();
                _stop.Cancel();
                _stop.Dispose();
            }
            _watcher?.Dispose();
        }

        private sealed record Snapshot(long CreatedAt, IndexedFile[] Files, Dictionary<string, IndexedFile> ByPath);

        private sealed class IndexedFile(string path, ulong[]? filter)
        {
            private volatile ulong[]? _filter = filter;
            public string Path { get; } = path;
            public ulong[]? Filter { get => _filter; set => _filter = value; }
        }
    }
}
