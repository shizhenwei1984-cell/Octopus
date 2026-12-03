using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Acp.Protocol;
using Octopus.App.Files.Images;
using TKCode.Arc.Icons.Lucide;

namespace Octopus.App.AgentGui;

/// <summary>
/// An attachment pill shown in the composer or inside a sent user turn. An image attachment turns into a small thumbnail
/// card as soon as its thumbnail is decoded (off the UI thread); until then, and for every other kind, it is the
/// icon + name pill.
/// </summary>
public sealed class AttachmentChipViewModel : ObservableObject
{
    /// <summary>Longest side an attachment thumbnail is decoded at: a 56–64 dp card at 2× scale.</summary>
    public const int ThumbnailMaxSidePx = 128;

    /// <summary>Pictures bigger than this are not read for a thumbnail from disk (the composer never attaches more than the agent accepts).</summary>
    internal const long MaxThumbnailSourceBytes = 32L * 1024 * 1024;

    private Bitmap? _thumbnail;
    private Func<byte[]?>? _originalBytes;
    private int _previewing;

    /// <summary>
    /// A chip for <paramref name="attachment"/>. A picture's thumbnail is made from its inline data only: a path or name on the
    /// attachment is display text here, never something to open — it can come from a remote host or an agent, and opening it could
    /// read an arbitrary local file or reach a network share (a UNC path). Pictures whose file the user chose on this machine
    /// reach the timeline through <see cref="ForSentMessage"/> with <c>trustLocalFile</c>, which is the only place a path is read.
    /// </summary>
    public AttachmentChipViewModel(AcpPromptAttachment attachment, Action<AttachmentChipViewModel>? onRemove = null)
        : this(attachment, onRemove, InlineSource(attachment), sent: false, trustLocalFile: false)
    {
    }

    private AttachmentChipViewModel(AcpPromptAttachment attachment, Action<AttachmentChipViewModel>? onRemove, Func<byte[]?>? source, bool sent, bool trustLocalFile)
    {
        Attachment = attachment;
        if (onRemove is not null)
        {
            CanRemove = true;
            RemoveChipCommand = new RelayCommand(() => onRemove(this));
        }
        if (source is null) return;

        // A sent picture's source is the (large) Base64 payload: it must not stay referenced from this chip, so the chip
        // only keeps a way to re-read the picture once the thumbnail exists (see LoadThumbnail).
        if (!sent) _originalBytes = source;
        var trustedPath = trustLocalFile ? TrustedLocalPath(attachment) : null;
        ThumbnailTask = Task.Run(() => LoadThumbnail(source, attachment, sent, trustedPath));
    }

    private static Func<byte[]?>? InlineSource(AcpPromptAttachment attachment)
    {
        if (!CanHaveThumbnail(attachment)) return null;
        var base64 = attachment.Base64Data;
        return () => DecodeBase64(base64);
    }

    public AcpPromptAttachment Attachment { get; }

    /// <summary>Completes once the thumbnail decode has finished (with or without a picture); <see cref="Task.CompletedTask"/> for non-images.</summary>
    internal Task ThumbnailTask { get; } = Task.CompletedTask;

    /// <summary>The decoded thumbnail, or null while it is decoding, when it could not be decoded, and for every non-image attachment.</summary>
    public Bitmap? Thumbnail => _thumbnail;

    /// <summary>Show the thumbnail card instead of the icon + name pill.</summary>
    public bool HasThumbnail => _thumbnail is not null;

    /// <summary>Show the icon + name pill: every non-image attachment, and an image whose thumbnail is not (yet) available.</summary>
    public bool ShowPlainChip => _thumbnail is null;

    /// <summary>Whether the chip still references a way to re-read the full picture (it must not once the picture is unusable).</summary>
    internal bool HoldsOriginalSource => Volatile.Read(ref _originalBytes) is not null;

    /// <summary>Whether clicking the thumbnail can open the full picture.</summary>
    public bool CanPreview => _thumbnail is not null && Volatile.Read(ref _originalBytes) is not null;

    public string Label
    {
        get
        {
            var raw = string.IsNullOrWhiteSpace(Attachment.DisplayName)
                ? Attachment.Path
                : Attachment.DisplayName;
            if (string.IsNullOrWhiteSpace(raw)) return "";
            if (Attachment.Kind is "file" or "folder" or "image" && Path.IsPathRooted(raw))
            {
                var trimmed = Path.TrimEndingDirectorySeparator(raw);
                var name = Path.GetFileName(trimmed);
                return string.IsNullOrEmpty(name) ? raw : name;
            }
            return raw;
        }
    }
    public bool HasContext => !string.IsNullOrWhiteSpace(Attachment.TextContent);
    public string? ContextBadge => !HasContext
        ? null
        : string.IsNullOrWhiteSpace(Attachment.ContextBadge) ? "ctx" : Attachment.ContextBadge.Trim();
    public string? Tooltip
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Attachment.Path)) parts.Add(Attachment.Path);
            if (!string.IsNullOrWhiteSpace(Attachment.ContextSource)) parts.Add(Attachment.ContextSource.Trim());
            if (!string.IsNullOrWhiteSpace(Attachment.TextContent))
            {
                var preview = Attachment.TextContent.Trim();
                if (preview.Length > 400) preview = preview[..400] + "…";
                parts.Add(preview);
            }
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }
    }

    /// <summary>Tooltip of a thumbnail card: the file name first (a pasted picture has no path), then the same details as the pill.</summary>
    public string ThumbnailTooltip => Tooltip is { } details && !string.Equals(details, Label, StringComparison.Ordinal)
        ? Label + "\n" + details
        : Label;

    public LucideIconKind Icon => Attachment.Kind switch
    {
        "image" => LucideIconKind.Image,
        "folder" => LucideIconKind.Folder,
        "session" => LucideIconKind.MessageSquare,
        "agent" => LucideIconKind.Bot,
        Octopus.Core.Agents.CollabMentionKinds.DeviceAgent => LucideIconKind.Monitor,
        _ => LucideIconKind.FileText,
    };
    public bool IsCollabMention => Octopus.Core.Agents.CollabMentionKinds.IsCollab(Attachment.Kind);
    public bool CanRemove { get; }
    public IRelayCommand? RemoveChipCommand { get; }

    public static AttachmentChipViewModel Removable(AcpPromptAttachment attachment, Action<AttachmentChipViewModel> onRemove) =>
        new(attachment, onRemove);

    /// <summary>A removable composer chip for a picture whose bytes the caller already holds (e.g. just uploaded to a remote host).</summary>
    public static AttachmentChipViewModel RemovableImage(AcpPromptAttachment attachment, byte[] imageBytes, Action<AttachmentChipViewModel> onRemove) =>
        new(attachment, onRemove, () => imageBytes, sent: false, trustLocalFile: false);

    /// <summary>
    /// The chip a sent (or replayed) user message shows. The Base64 payload is dropped from the stored attachment so a long
    /// conversation does not keep every picture in memory; the thumbnail is decoded from it first. A click can still open the
    /// picture full size: from the file the user attached when <paramref name="trustLocalFile"/> says the attachment's path is
    /// a file this user chose on this machine (and it still matches the sent bytes), otherwise from a copy parked in the
    /// app's private, size-bounded preview cache. Pass <c>false</c> for anything an agent or a remote host described.
    /// </summary>
    public static AttachmentChipViewModel ForSentMessage(AcpPromptAttachment attachment, bool trustLocalFile = false)
    {
        if (string.IsNullOrEmpty(attachment.Base64Data))
        {
            return new AttachmentChipViewModel(attachment);
        }
        var lightweight = new AcpPromptAttachment
        {
            Kind = attachment.Kind,
            Path = attachment.Path,
            DisplayName = attachment.DisplayName,
            MimeType = attachment.MimeType,
        };
        if (attachment.Kind != "image") return new AttachmentChipViewModel(lightweight);
        var base64 = attachment.Base64Data;
        return new AttachmentChipViewModel(lightweight, null, () => DecodeBase64(base64), sent: true, trustLocalFile);
    }

    /// <summary>Whether an attachment is a picture with inline data to make a thumbnail from. Its path, if any, is never opened.</summary>
    public static bool CanHaveThumbnail(AcpPromptAttachment attachment) =>
        attachment.Kind == "image" && !string.IsNullOrEmpty(attachment.Base64Data);

    /// <summary>The attachment's path when it can name a local file (absolute and not a network/device path); else null.</summary>
    private static string? TrustedLocalPath(AcpPromptAttachment attachment)
    {
        var path = attachment.Path;
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) return null;
        // UNC shares and Win32 device paths (\\server\share, \\?\, \\.\) can reach other machines or devices: never opened for a preview.
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return null;
        return path;
    }

    /// <summary>The trusted local file, when it still is the picture that was sent (same size); null otherwise.</summary>
    private static bool LocalFileMatches(string path, long length)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length == length && length <= MaxThumbnailSourceBytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    private static byte[]? DecodeBase64(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return null; }
    }

    private void LoadThumbnail(Func<byte[]?> source, AcpPromptAttachment attachment, bool sent, string? trustedLocalPath)
    {
        var original = sent ? null : source;
        Bitmap? bitmap = null;
        try
        {
            var bytes = source();
            if (bytes is { Length: > 0 })
            {
                bitmap = ImageDecoders.DecodeThumbnail(bytes, ThumbnailMaxSidePx);
                if (bitmap is not null && sent)
                {
                    // The bytes are not kept in memory: the preview re-reads them from the file the user attached, or from a parked copy.
                    if (trustedLocalPath is not null && LocalFileMatches(trustedLocalPath, bytes.Length))
                    {
                        original = () => AttachmentPreviewFiles.ReadLocal(trustedLocalPath);
                    }
                    else if (AttachmentPreviewFiles.Park(bytes, attachment.MimeType) is { } parked)
                    {
                        original = () => AttachmentPreviewFiles.Read(parked);
                    }
                }
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An unreadable or unsupported picture just stays an icon + name pill.
            bitmap = null;
        }

        // Every outcome — decoded, undecodable, or failed — ends with the same state: no source data is left referenced
        // unless there is a picture to preview.
        var keep = bitmap is null ? null : original;
        Volatile.Write(ref _originalBytes, keep);
        if (bitmap is null) return;
        Dispatcher.UIThread.Post(() =>
        {
            _thumbnail = bitmap;
            OnPropertyChanged(nameof(Thumbnail));
            OnPropertyChanged(nameof(HasThumbnail));
            OnPropertyChanged(nameof(ShowPlainChip));
            OnPropertyChanged(nameof(CanPreview));
        }, DispatcherPriority.Background);
    }

    /// <summary>Decodes the full picture for the viewer; the caller disposes it when the viewer closes. Null when it can't be read any more.</summary>
    internal async Task<ConversationOriginalImage?> LoadOriginalAsync(CancellationToken cancellationToken = default)
    {
        var read = Volatile.Read(ref _originalBytes);
        if (!CanPreview || read is null || Interlocked.Exchange(ref _previewing, 1) == 1) return null;
        try
        {
            var bitmap = await Task.Run(() => read() is { } bytes ? ImageDecoders.DecodeOriginal(bytes) : null, cancellationToken).ConfigureAwait(true);
            return bitmap is null ? null : new ConversationOriginalImage(bitmap, bitmap);
        }
        finally
        {
            Volatile.Write(ref _previewing, 0);
        }
    }
}

/// <summary>
/// Copies of sent pictures that let a message's thumbnail open full size without the bytes staying in memory. They live in a
/// private, app-owned folder (under the per-user cache directory — never the shared temp directory), are named by the picture's
/// hash (the same picture is stored once), and are bounded in count, total size and age: every write evicts what is expired,
/// then the oldest files until the budget fits, and the app prunes once at startup.
/// </summary>
internal static class AttachmentPreviewFiles
{
    internal const int MaxFiles = 48;
    internal const long MaxTotalBytes = 192L * 1024 * 1024;
    internal const long MaxFileBytes = 48L * 1024 * 1024;
    internal static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);
    private static readonly TimeSpan StaleTempAge = TimeSpan.FromHours(1);

    private const UnixFileMode PrivateDirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static readonly Lock Gate = new();
    private static string? s_root;

    /// <summary>Where previews are kept: <c>attachment-previews</c> under the app's cache directory; null when no per-user location exists.</summary>
    internal static string? DirectoryPath => Volatile.Read(ref s_root) ?? DefaultRoot();

    /// <summary>Uses the app's cache directory (call once at startup) and clears what earlier runs left behind, in the background.</summary>
    internal static void UseCacheDirectory(string cacheDirectory)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory)) return;
        var root = Path.Combine(cacheDirectory, "attachment-previews");
        if (string.Equals(Interlocked.Exchange(ref s_root, root), root, StringComparison.Ordinal)) return;
        _ = Task.Run(() =>
        {
            if (Directory.Exists(root)) Prune(root, DateTime.UtcNow);
        });
    }

    private static string? DefaultRoot()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return string.IsNullOrWhiteSpace(local) ? null : Path.Combine(local, "Octopus", "Cache", "attachment-previews");
    }

    /// <summary>Stores the picture (once per distinct content) and returns the file's path; null when it is too big or the disk refuses.</summary>
    public static string? Park(byte[] bytes, string? mimeType) => Park(bytes, mimeType, DirectoryPath);

    internal static string? Park(byte[] bytes, string? mimeType, string? directory)
    {
        if (directory is null || bytes.Length == 0 || bytes.Length > MaxFileBytes) return null;
        try
        {
            lock (Gate)
            {
                EnsurePrivateDirectory(directory);
                var ext = mimeType switch
                {
                    "image/jpeg" or "image/jpg" => ".jpg",
                    "image/webp" => ".webp",
                    "image/gif" => ".gif",
                    "image/bmp" => ".bmp",
                    _ => ".png",
                };
                var path = Path.Combine(directory, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) + ext);
                if (File.Exists(path) && new FileInfo(path).Length == bytes.Length)
                {
                    File.SetLastWriteTimeUtc(path, DateTime.UtcNow); // still in use: the newest, so the last to be evicted
                }
                else
                {
                    WritePrivateFile(path, bytes);
                }
                Prune(directory, DateTime.UtcNow);
                return File.Exists(path) ? path : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    public static byte[]? Read(string path) => ReadCapped(path, MaxFileBytes);

    /// <summary>Reads a file the user attached on this machine (the caller has checked it is one).</summary>
    public static byte[]? ReadLocal(string path) => ReadCapped(path, AttachmentChipViewModel.MaxThumbnailSourceBytes);

    private static byte[]? ReadCapped(string path, long max)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length is > 0 && info.Length <= max ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Creates the folder readable by the current user only: mode 0700 on Unix (also tightened when it already exists), and on
    /// Windows the folder inherits the per-user profile's access rules and is kept out of the search index.
    /// </summary>
    private static void EnsurePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            var created = Directory.CreateDirectory(directory);
            if ((created.Attributes & FileAttributes.NotContentIndexed) == 0) created.Attributes |= FileAttributes.NotContentIndexed;
            return;
        }
        Directory.CreateDirectory(directory, PrivateDirectoryMode);
        if (File.GetUnixFileMode(directory) != PrivateDirectoryMode) File.SetUnixFileMode(directory, PrivateDirectoryMode);
    }

    /// <summary>Writes through a hidden temp name and renames, so a reader never sees half a picture; files are 0600 on Unix.</summary>
    private static void WritePrivateFile(string path, byte[] bytes)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PrivateFileMode;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(bytes);
            }
            File.Move(temp, path, overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Another writer stored the same picture first.
        }
        finally
        {
            try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Deletes expired files and leftover temp files, then the oldest files until at most <paramref name="maxFiles"/> files and
    /// <paramref name="maxBytes"/> bytes remain.
    /// </summary>
    internal static void Prune(string directory, DateTime nowUtc, int maxFiles = MaxFiles, long maxBytes = MaxTotalBytes, TimeSpan? maxAge = null)
    {
        try
        {
            var expired = nowUtc - (maxAge ?? MaxAge);
            var staleTemp = nowUtc - StaleTempAge;
            var keep = new List<FileInfo>();
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                var isTemp = file.Name.StartsWith('.') && file.Name.EndsWith(".tmp", StringComparison.Ordinal);
                if (file.LastWriteTimeUtc < (isTemp ? staleTemp : expired)) TryDelete(file);
                else if (!isTemp) keep.Add(file);
            }

            keep.Sort(static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc)); // newest first
            long total = 0;
            for (var i = 0; i < keep.Count; i++)
            {
                total += keep[i].Length;
                if (i >= maxFiles || total > maxBytes)
                {
                    total -= keep[i].Length;
                    TryDelete(keep[i]);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDelete(FileInfo file)
    {
        try { file.Delete(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
