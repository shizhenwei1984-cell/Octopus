using System.Text;
using Octopus.App.Files;
using Octopus.App.Services;
using Octopus.Platform;

namespace Octopus.App.Collab;

/// <summary>How a persisted ledger read ended: absent, successfully read, or present but unreadable.</summary>
public enum CollabStateReadStatus
{
    Missing,
    Present,
    Unreadable,
}

/// <summary>The result of trying to read the saved ledger. <see cref="Text"/> is set only when present.</summary>
public readonly record struct CollabStateRead(CollabStateReadStatus Status, string? Text);

/// <summary>
/// Keeps the collaboration ledger (tasks, threads, id counters, what each caller has already seen) in
/// <c>collab/state.json</c> under the data directory, so a restart does not forget delegated work.
/// The document is built with <see cref="JsonObject"/> by the coordinator (no reflection, NativeAOT safe).
/// </summary>
public sealed class CollabStateStore(IAppPaths paths)
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private readonly object _writeGate = new();

    public string FilePath => Path.Combine(paths.DataDirectory, "collab", "state.json");

    /// <summary>
    /// Reads the saved ledger and reports whether it was absent, present, or unreadable. Missing never authorizes
    /// replacing a file that exists but cannot be read or traversed. A path lookup failure is retried once; a
    /// genuinely first-run store (missing file or parent) stays <see cref="CollabStateReadStatus.Missing"/>.
    /// </summary>
    public CollabStateRead Load()
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            string path;
            try
            {
                path = FilePath;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 1) return new(CollabStateReadStatus.Unreadable, null);
                continue;
            }

            try
            {
                return new(CollabStateReadStatus.Present, File.ReadAllText(path));
            }
            catch (FileNotFoundException)
            {
                return new(CollabStateReadStatus.Missing, null);
            }
            catch (DirectoryNotFoundException)
            {
                // A missing parent is a real first run. A parent that exists but cannot be traversed is not:
                // File.Exists reports false for both, which previously authorized replacing an existing ledger.
                return DirectoryCannotBeEnumerated(path)
                    ? new(CollabStateReadStatus.Unreadable, null)
                    : new(CollabStateReadStatus.Missing, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 1) return new(CollabStateReadStatus.Unreadable, null);
            }
        }
        return new(CollabStateReadStatus.Unreadable, null);
    }

    private static bool DirectoryCannotBeEnumerated(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return false;
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(parent).GetEnumerator();
            _ = entries.MoveNext();
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    public bool Save(string json) => Save(stream => stream.Write(Utf8NoBom.GetBytes(json)));

    /// <summary>Replaces the saved ledger with the UTF-8 JSON <paramref name="write"/> streams out. False when the write failed.</summary>
    public bool Save(Action<Stream> write)
    {
        lock (_writeGate)
        {
            try
            {
                var path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                AtomicFileWriter.Write(path, write);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                StartupTrace.LogException("collab:state-save", e);
                return false;
            }
        }
    }
}
