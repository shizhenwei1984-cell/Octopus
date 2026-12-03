namespace Octopus.FileSystem;

/// <summary>
/// One <see cref="FileSystemWatcher"/> over a tree that reports that "something changed" once after a quiet period:
/// files created, deleted, renamed or written. Everything inside <c>.git</c> is ignored except the files that say the
/// repository moved: <c>index</c> (git add, commit), <c>HEAD</c> (checkout), <c>packed-refs</c> and <c>refs/</c>.
/// </summary>
internal sealed class ChangeWatcher : IDisposable
{
    /// <summary>A steady stream of writes (a build) still reports after this long.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    private readonly string _root;
    private readonly Action _onChange;
    private readonly Action<bool>? _onTypedChange;
    private readonly TimeSpan _debounce;
    private readonly FileSystemWatcher? _watcher;
    private readonly Func<string, bool>? _filter;
    private readonly Timer _timer;
    private readonly Lock _gate = new();
    private DateTime _firstPending;
    private bool _pending;
    private bool _gitMetadataChanged;
    private bool _disposed;

    public ChangeWatcher(
        string root,
        Action onChange,
        TimeSpan debounce,
        bool recursive = true,
        Func<string, bool>? filter = null,
        Action<bool>? onTypedChange = null)
    {
        _filter = filter;
        _root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (_root.Length == 0) _root = Path.DirectorySeparatorChar.ToString();
        _onChange = onChange;
        _onTypedChange = onTypedChange;
        _debounce = debounce;
        _timer = new Timer(static s => ((ChangeWatcher)s!).Flush(), this, Timeout.Infinite, Timeout.Infinite);
        try
        {
            _watcher = new FileSystemWatcher(_root)
            {
                IncludeSubdirectories = recursive,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = recursive ? 64 * 1024 : 8 * 1024,
            };
            _watcher.Created += (_, e) => Add(e.FullPath);
            _watcher.Deleted += (_, e) => Add(e.FullPath);
            // Windows reports a folder as changed whenever something inside it is written; for .git itself that is noise
            // (its creation and deletion still count, through Created/Deleted).
            _watcher.Changed += (_, e) =>
            {
                if (!e.FullPath.AsSpan().TrimEnd(Separators).EndsWith(".git", StringComparison.Ordinal)) Add(e.FullPath);
            };
            _watcher.Renamed += (_, e) =>
            {
                Add(e.OldFullPath);
                Add(e.FullPath);
            };
            _watcher.Error += (_, _) => Schedule(gitMeta: true);
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception)
        {
            // A folder that cannot be watched simply never reports.
            _watcher?.Dispose();
            _watcher = null;
        }
    }

    private void Add(string path)
    {
        if (Classify(path, out var gitMeta)) Schedule(gitMeta);
    }

    private void Schedule(bool gitMeta = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var now = DateTime.UtcNow;
            if (!_pending)
            {
                _pending = true;
                _firstPending = now;
            }
            _gitMetadataChanged |= gitMeta;
            var wait = _debounce;
            var left = _firstPending + MaxWait - now;
            if (left < wait) wait = left > TimeSpan.Zero ? left : TimeSpan.Zero;
            _timer.Change(wait, Timeout.InfiniteTimeSpan);
        }
    }

    private static readonly char[] Separators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];

    // Runs for every event: thousands a second during a build or an install, so it looks at the path without copying it.
    private bool Classify(string path, out bool gitMeta)
    {
        gitMeta = false;
        if (_filter is not null) return _filter(path);
        if (path.Length <= _root.Length) return true;
        var rest = path.AsSpan(_root.Length).TrimStart(Separators);
        while (true)
        {
            var cut = rest.IndexOfAny(Separators);
            var segment = cut < 0 ? rest : rest[..cut];
            if (segment is ".git")
            {
                // Inside .git only the few files that tell the repository changed are worth a refresh.
                if (cut < 0)
                {
                    gitMeta = true;
                    return true;
                }
                var inner = rest[(cut + 1)..];
                var next = inner.IndexOfAny(Separators);
                var name = next < 0 ? inner : inner[..next];
                if (name is "index") return next < 0;
                if (name is "HEAD" or "packed-refs")
                {
                    gitMeta = next < 0;
                    return gitMeta;
                }
                if (name is "refs")
                {
                    gitMeta = true;
                    return true;
                }
                return false;
            }
            if (cut >= 0 && IsNoisyDirectory(segment)) return false;
            if (cut < 0) return true;
            rest = rest[(cut + 1)..];
        }
    }

    private static bool IsNoisyDirectory(ReadOnlySpan<char> segment) =>
        segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("dist", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("build", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("__pycache__", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".vs", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".gradle", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".cache", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".next", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".nuxt", StringComparison.OrdinalIgnoreCase)
        || segment.Equals(".venv", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("vendor", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("Pods", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("target", StringComparison.OrdinalIgnoreCase);

    private void Flush()
    {
        bool gitMeta;
        lock (_gate)
        {
            if (_disposed || !_pending) return;
            _pending = false;
            gitMeta = _gitMetadataChanged;
            _gitMetadataChanged = false;
        }
        try
        {
            if (_onTypedChange is not null) _onTypedChange(gitMeta);
            else _onChange();
        }
        catch (Exception)
        {
            // A faulty callback must not take the timer down.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _watcher?.Dispose();
        _timer.Dispose();
    }
}
