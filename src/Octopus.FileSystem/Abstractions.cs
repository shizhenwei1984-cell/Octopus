namespace Octopus.FileSystem;

/// <summary>One row of the file tree.</summary>
public sealed record FileEntry(string Name, string FullPath, bool IsDirectory, bool IsHidden);

/// <summary>Lists directories for the file panel. Children are read one directory at a time, when a row is expanded.</summary>
public interface IFileTreeService
{
    /// <summary>
    /// The entries of <paramref name="directory"/>: folders first, then files, each sorted by name the way a file
    /// manager does (case-insensitive, numbers by value). The <c>.git</c> folder is left out. Never throws: an
    /// unreadable or missing directory gives an empty list.
    /// </summary>
    IReadOnlyList<FileEntry> List(string directory);

    /// <summary>
    /// Watches <paramref name="root"/> and everything below it. <paramref name="onChanged"/> gets the directory whose
    /// entries changed (created, deleted or renamed), debounced, on a background thread. Dispose to stop.
    /// </summary>
    IDisposable Watch(string root, Action<string> onChanged);

    /// <summary>
    /// Watches <paramref name="root"/> for any change at all: files created, deleted, renamed or written.
    /// <paramref name="onAnyChange"/> is called once after the changes have stopped for <paramref name="debounce"/>
    /// (at the latest after five seconds of continuous changes), on a background thread. Inside <c>.git</c> only
    /// <c>index</c>, <c>HEAD</c>, <c>packed-refs</c> and <c>refs/</c> count, so <c>git add</c>, <c>commit</c> and
    /// <c>checkout</c> are noticed. Dispose to stop.
    /// </summary>
    IDisposable WatchChanges(string root, Action onAnyChange, TimeSpan debounce);

    /// <summary>
    /// As <see cref="WatchChanges(string, Action, TimeSpan)"/>, passing true when a git reference or HEAD changed
    /// (so commits/branches may have changed) and false when only working-tree files or the index changed.
    /// </summary>
    IDisposable WatchChanges(string root, Action<bool> onChanged, TimeSpan debounce) =>
        WatchChanges(root, () => onChanged(true), debounce);

    /// <summary>
    /// Watches the directory a git repository keeps its state in (found with <c>git rev-parse</c>, so it also works
    /// when the project is a sub-folder of the repository or a linked worktree): <c>HEAD</c>, <c>index</c>,
    /// <c>packed-refs</c> and <c>refs/</c>. <paramref name="commonDirectory"/> is the shared one of a worktree (may be the same).
    /// <paramref name="onChanged"/> is called once after a quiet period, on a background thread.
    /// </summary>
    IDisposable WatchGitDirectory(string gitDirectory, string? commonDirectory, Action onChanged, TimeSpan debounce);

    /// <summary>Watches one file for being written, replaced, renamed or deleted; <paramref name="onChanged"/> is called once after a quiet period, on a background thread.</summary>
    IDisposable WatchFile(string path, Action onChanged, TimeSpan debounce);

    /// <summary>Creates an empty file. Throws <see cref="IOException"/> when the name is taken.</summary>
    Task CreateFileAsync(string path, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This file tree cannot create files.");

    /// <summary>Creates a folder. Throws <see cref="IOException"/> when the name is taken.</summary>
    Task CreateDirectoryAsync(string path, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This file tree cannot create folders.");

    /// <summary>
    /// Creates a folder during a batch operation without triggering a full-tree cache refresh. Defaults to
    /// <see cref="CreateDirectoryAsync"/>; callers are expected to refresh affected directories once the batch ends.
    /// </summary>
    Task CreateDirectoryQuietAsync(string path, CancellationToken cancellationToken = default) =>
        CreateDirectoryAsync(path, cancellationToken);

    /// <summary>
    /// Asynchronously lists a directory's entries when supported (or returns null to signal callers to fall back to
    /// per-file <see cref="ExistsAsync"/> checks). Used by batch upload to collapse N existence checks into 1 round-trip.
    /// </summary>
    Task<IReadOnlyList<FileEntry>?> ListDirectoryAsync(string directory, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<FileEntry>?>(null);

    /// <summary>Renames or moves a file or folder. Throws <see cref="IOException"/> when the new name is taken.</summary>
    Task RenameAsync(string path, string newPath, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This file tree cannot rename.");

    /// <summary>Deletes a file or folder: into the trash where this computer has one, otherwise for good.</summary>
    Task DeleteAsync(string path, bool isDirectory, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This file tree cannot delete.");

    /// <summary>Whether a file or folder already exists at <paramref name="path"/>.</summary>
    Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    /// <summary>
    /// Streams <paramref name="length"/> bytes from <paramref name="content"/> into <paramref name="path"/> atomically
    /// (writing to a temporary file first and swapping it in on completion). <paramref name="bytesWritten"/> receives
    /// cumulative bytes transferred. On failure or cancellation, no partial file is left at <paramref name="path"/>.
    /// </summary>
    Task WriteStreamAsync(
        string path,
        Stream content,
        long length,
        IProgress<long>? bytesWritten = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This file tree cannot stream file writes.");
}

/// <summary>A line of a file that contains the search text.</summary>
/// <param name="Line">1-based.</param>
/// <param name="Column">0-based index of the match in <paramref name="LineText"/>.</param>
/// <param name="MatchLength">Length of the matched span in <paramref name="LineText"/>; 0 means fall back to query length.</param>
public sealed record ContentMatch(string FilePath, int Line, int Column, string LineText, int MatchLength = 0);

/// <summary>Options controlling content search and cross-file replacement.</summary>
public sealed record ContentSearchOptions(
    bool CaseSensitive = false,
    bool WholeWord = false,
    bool UseRegex = false,
    string? IncludeGlob = null,
    string? ExcludeGlob = null);

/// <summary>Outcome of a cross-file replace operation.</summary>
public sealed record FileReplaceSummary(
    int FilesModified,
    int ReplacementsMade,
    IReadOnlyList<string> ModifiedFiles,
    IReadOnlyList<string> SkippedDirtyFiles,
    string? BackupDirectory = null);

/// <summary>Searches a project folder by file name or by file content.</summary>
public interface IFileSearchService
{
    /// <summary>Files and folders whose name contains <paramref name="query"/> (case-insensitive), best matches first.</summary>
    IAsyncEnumerable<FileEntry> SearchNamesAsync(string root, string query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lines that contain <paramref name="query"/> (case-insensitive) in text files below <paramref name="root"/>.
    /// Skips binary files, files over 1 MB and the folders nobody wants searched (.git, node_modules, bin, obj, …).
    /// </summary>
    IAsyncEnumerable<ContentMatch> SearchContentAsync(string root, string query, CancellationToken cancellationToken = default);

    /// <summary>Searches file contents with regex, case-sensitivity, whole-word, and include/exclude glob options.</summary>
    IAsyncEnumerable<ContentMatch> SearchContentAsync(
        string root,
        string query,
        ContentSearchOptions options,
        Action<bool>? onTruncated = null,
        CancellationToken cancellationToken = default) =>
        SearchContentAsync(root, query, cancellationToken);

    /// <summary>Whether this query can use the current content index and start while the user is still typing.</summary>
    bool HasIndexedContentSearch(string root, string query, ContentSearchOptions options) => false;

    /// <summary>
    /// Replaces matching occurrences across files under <paramref name="root"/> with optional backup for undo.
    /// With <paramref name="dryRun"/> nothing is written: the summary reports what would change (the files and the
    /// exact match count), so a confirmation can promise the real numbers instead of the search's capped ones.
    /// </summary>
    Task<FileReplaceSummary> ReplaceInFilesAsync(
        string root,
        string query,
        string replacement,
        ContentSearchOptions options,
        IReadOnlyCollection<string>? targetFiles = null,
        IReadOnlySet<string>? dirtyFiles = null,
        string? backupRootDirectory = null,
        bool dryRun = false,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Cross-file replacement is not supported by this search service.");

    /// <summary>Restores files from a backup directory created by <see cref="ReplaceInFilesAsync"/>.</summary>
    Task<int> RestoreReplaceBackupAsync(string backupDirectory, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Restoring replace backups is not supported by this search service.");
}

/// <summary>One ranked match returned by <see cref="IWorkspaceFileIndex"/>.</summary>
public sealed record WorkspaceFileMatch(string RelativePath, string FullPath, int Score);

/// <summary>
/// Cached, filesystem-watched index of workspace files for instant fuzzy path lookup (such as inline <c>@</c> mentions).
/// </summary>
public interface IWorkspaceFileIndex : IDisposable
{
    /// <summary>
    /// Searches indexed files under <paramref name="root"/> synchronously from the cached snapshot, returning up to
    /// <paramref name="maxResults"/> best-ranked matches. When <paramref name="root"/> is not yet indexed or has
    /// changed on disk, starts a coalesced background refresh and invokes <paramref name="onRefreshed"/> when ready.
    /// </summary>
    IReadOnlyList<WorkspaceFileMatch> Search(
        string root,
        string query,
        int maxResults = 20,
        Action? onRefreshed = null);

    /// <summary>Ensures an up-to-date snapshot is built for <paramref name="root"/> in the background.</summary>
    Task WarmAsync(string root, CancellationToken cancellationToken = default);

    /// <summary>Marks <paramref name="root"/> dirty so the next query refreshes its snapshot.</summary>
    void Invalidate(string root);

    /// <summary>
    /// Evicts cached workspace snapshots and their filesystem watchers to reclaim memory when idle.
    /// When <paramref name="keepRoot"/> is specified, that workspace slot is retained while all others are disposed.
    /// </summary>
    void Trim(string? keepRoot = null) { }
}

/// <summary>
/// A folder tree that is on another machine (an SSH host, a computer that runs Octopus): besides listing it reads and
/// writes whole files, and says how the connection is doing. Nothing is watched: the tree is read again when asked.
/// Failures are <see cref="IOException"/>s whose message is what the other machine said.
/// </summary>
public interface IRemoteFileTree : IFileTreeService
{
    /// <summary>What went wrong the last time the other machine was asked; null when it answered.</summary>
    string? Status { get; }
    /// <summary>Raised on a background thread when <see cref="Status"/> changed.</summary>
    event EventHandler<string?>? StatusChanged;
    /// <summary>True while a request is under way.</summary>
    bool IsBusy { get; }
    /// <summary>Raised on a background thread when <see cref="IsBusy"/> changed.</summary>
    event EventHandler<bool>? BusyChanged;

    /// <summary>The absolute path of a folder there (<c>~</c> and relative paths are that machine's to resolve).</summary>
    Task<string> ResolveAsync(string path, CancellationToken cancellationToken = default);
    /// <summary>The bytes of a file. Throws <see cref="RemoteFileTooLargeException"/> (or the tree's own exception of that meaning) when it has more than <paramref name="maxBytes"/>.</summary>
    Task<byte[]> ReadAsync(string path, long maxBytes, CancellationToken cancellationToken = default);
    /// <summary>Replaces a file's content; the old content stays whole until the new one is complete.</summary>
    Task WriteAsync(string path, byte[] bytes, CancellationToken cancellationToken = default);
}

/// <summary>A file on another machine is larger than what is copied to this one.</summary>
public sealed class RemoteFileTooLargeException(long size, long limit) : IOException($"{size} bytes is more than the {limit} bytes that are copied.")
{
    public long Size { get; } = size;
    public long Limit { get; } = limit;
}
