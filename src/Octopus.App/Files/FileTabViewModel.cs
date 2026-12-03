using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Common;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Projects;
using Octopus.FileSystem;
using Octopus.Storage;

namespace Octopus.App.Files;

/// <summary>
/// One file tab. It decides what the file is (<see cref="FileKinds"/>), creates the viewer for that kind, and feeds it
/// the changes the file watcher reports. What the viewer shows and does (read-only code, an editable document, a
/// picture) lives in the viewer's own model; the tab only passes on what the window around it needs: unsaved edits.
/// </summary>
public sealed class FileTabViewModel : ObservableObject, IDisposable
{
    private readonly UiContext _ui = new();
    private readonly IFileTreeService _files;
    private IDisposable? _watch;
    private bool _disposed;

    public FileTabViewModel(ProjectItem item, IFileTreeService files, ISettingsStore settings, string? projectRoot = null, IDialogService? dialogs = null)
    {
        _files = files;
        Path = item.FilePath ?? "";
        FileName = System.IO.Path.GetFileName(Path);
        var project = (AppHost.Services.GetService(typeof(IProjectService)) as IProjectService)?.FindProjectOf(item.Id);
        var root = projectRoot ?? project?.Path;
        // A copy of a file on an SSH host: the tab names the file where it is there, and the copy is read-only.
        Location = item.RemotePath is { } remote
            ? new FileLocation(Path, remote[..Math.Max(remote.LastIndexOf('/'), 1)], remote)
            : FileLocation.Of(Path, root);
        Kind = Path.Length == 0 ? FileKind.Code : FileKinds.Detect(Path);
        var terminal = settings.Current.Terminal;
        var context = new FileViewerContext(
            Location,
            string.IsNullOrWhiteSpace(terminal.FontFamily) ? null : terminal.FontFamily,
            terminal.FontSize is > 6 and < 60 ? terminal.FontSize : 13,
            dialogs ?? AppHost.Get<IDialogService>(),
            Remote: item.RemotePath is { } remotePath && AppHost.Get<Remote.RemoteProjectAccess>().TreeOf(project, remotePath) is { } tree
                ? new RemoteCopy(tree, remotePath, File.Exists(Path) ? File.ReadAllBytes(Path) : [], dialogs ?? AppHost.Get<IDialogService>(), Remote.RemoteProjectAccess.MachineOf(project, remotePath))
                : null,
            ProjectRoot: root,
            Settings: settings);
        Viewer = FileViewers.For(Kind).CreateModel(context);
        Viewer.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileViewerModel.HasUnsavedChanges)) OnPropertyChanged(nameof(HasUnsavedChanges));
        };
        if (Path.Length > 0)
        {
            _watch = _files.WatchFile(Path, () => _ui.Post(() => _ = Viewer.OnFileChangedAsync()), TimeSpan.FromMilliseconds(300));
        }
        _ = Viewer.LoadAsync();
    }

    public string Path { get; private set; }
    public string FileName { get; private set; }
    public FileLocation Location { get; private set; }
    public FileKind Kind { get; }
    public FileViewerModel Viewer { get; }

    /// <summary>
    /// Rebinds an open (including dirty) local file tab to its remapped path after project relocation so subsequent
    /// saves write to the relocated file rather than a stale pre-relocation path.
    /// </summary>
    public void Relocate(string newPath, string? projectRoot = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(newPath) || string.Equals(Path, newPath, StringComparison.Ordinal))
        {
            return;
        }
        Path = newPath;
        FileName = System.IO.Path.GetFileName(newPath);
        Location = FileLocation.Of(newPath, projectRoot);
        Viewer.Relocate(Location, projectRoot);
        _watch?.Dispose();
        _watch = _files.WatchFile(Path, () => _ui.Post(() => _ = Viewer.OnFileChangedAsync()), TimeSpan.FromMilliseconds(300));
        // The target may be a different existing file rather than the moved bytes: refresh immediately so a dirty
        // editor sees the disk-changed prompt before a save can overwrite that target.
        _ = Viewer.OnFileChangedAsync();
        OnPropertyChanged(nameof(Path));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Location));
        OnPropertyChanged(nameof(FolderText));
        OnPropertyChanged(nameof(FileLabel));
    }

    /// <summary>The folder part of the path shown in the bar, relative to the project when the file is inside it ("src/App/"); empty for a file at the root.</summary>
    public string FolderText => Location.Folder;

    /// <summary>The name shown in the bar.</summary>
    public string FileLabel => Location.Label;

    /// <summary>Edits that are not on disk yet: closing the tab or quitting asks first.</summary>
    public bool HasUnsavedChanges => Viewer.HasUnsavedChanges;

    public bool CanSave => Viewer.CanSave;

    public Task<bool> SaveAsync() => Viewer.SaveAsync();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _watch?.Dispose();
        Viewer.Dispose();
    }
}
