using System.Text.Json;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Core.Settings;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Storage;

/// <summary>
/// Stores settings in <c>&lt;DataDirectory&gt;/settings.json</c> and keeps MCP credentials in <see cref="ISecretStore"/>
/// when available. <see cref="Update"/> changes <see cref="Current"/> at once; the file is written a moment later on a
/// pool thread, so a spinner or a typed number does not wait on the disk at every step. <see cref="Flush"/> (and
/// disposing) writes a pending change now. Write failures are recorded in <see cref="LastError"/>, never thrown.
/// </summary>
public sealed class JsonSettingsStore(IAppPaths paths, ISecretStore? secrets = null) : ISettingsStore, IDisposable
{
    /// <summary>How long the file waits after a change; the changes made within it are written once.</summary>
    private static readonly TimeSpan WriteDelay = TimeSpan.FromMilliseconds(400);

    private readonly string _path = Path.Combine(paths.DataDirectory, "settings.json");
    /// <summary>Guards <see cref="Current"/>, the pending flag and the timer.</summary>
    private readonly Lock _gate = new();
    /// <summary>One write at a time; each takes the latest settings once it holds this, so writes never land out of order.</summary>
    private readonly Lock _writeGate = new();
    private readonly Dictionary<string, string> _syncedSecretValues = new(StringComparer.Ordinal);
    private Timer? _timer;
    private bool _dirty;
    private bool _disposed;
    private HashSet<string> _persistedSecretKeys = new(StringComparer.Ordinal);

    public AppSettingsModel Current { get; private set; } = new();

    /// <summary>The last failure to write the file; null when the last write succeeded.</summary>
    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        // A change not on disk yet would otherwise be lost to the older file.
        Flush();
        AppSettingsModel loaded;
        HashSet<string> activeSecretKeys;
        lock (_writeGate)
        {
            _syncedSecretValues.Clear();
            (loaded, activeSecretKeys) = ReadAndMigrate();
        }
        lock (_gate)
        {
            Current = loaded;
            _persistedSecretKeys = activeSecretKeys;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<AppSettingsModel> mutate) => UpdateCore(mutate, notify: true);

    public void UpdateQuiet(Action<AppSettingsModel> mutate) => UpdateCore(mutate, notify: false);

    private void UpdateCore(Action<AppSettingsModel> mutate, bool notify)
    {
        var writeNow = false;
        lock (_gate)
        {
            mutate(Current);
            Current = SettingsNormalizer.Normalize(Current);
            _dirty = true;
            if (_disposed)
            {
                // No timer any more (the app is ending): the change goes to disk right away.
                writeNow = true;
            }
            else
            {
                _timer ??= new Timer(_ => WritePending());
                _timer.Change(WriteDelay, Timeout.InfiniteTimeSpan);
            }
        }
        if (writeNow)
        {
            WritePending();
        }
        if (notify)
        {
            Changed?.Invoke(this, EventArgs.Empty);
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

    /// <summary>Writes a pending change. The container disposes the store at the end of the app (AppHost.Reset).</summary>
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

    private void WritePending()
    {
        lock (_writeGate)
        {
            byte[] utf8;
            bool hasMcpWork;
            HashSet<string> previouslyPersisted;
            lock (_gate)
            {
                if (!_dirty)
                {
                    return;
                }
                _dirty = false;
                hasMcpWork = Current.Agents.McpServers.Count > 0
                    || Current.Agents.AcpMcpServers.Count > 0
                    || _persistedSecretKeys.Count > 0;
                previouslyPersisted = new HashSet<string>(_persistedSecretKeys, StringComparer.Ordinal);
                // Under the gate: Update mutates the same object.
                utf8 = JsonSerializer.SerializeToUtf8Bytes(Current, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            }

            if (hasMcpWork)
            {
                utf8 = ProtectMcpSecretsForDisk(utf8, previouslyPersisted, out var nextPersisted);
                lock (_gate)
                {
                    _persistedSecretKeys = nextPersisted;
                }
            }

            try
            {
                AtomicFile.WriteAllBytes(_path, utf8);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
                // Tried again by the next change or flush.
                lock (_gate)
                {
                    _dirty = true;
                }
            }
        }
    }

    private (AppSettingsModel Model, HashSet<string> ActiveSecretKeys) ReadAndMigrate()
    {
        var emptyKeys = new HashSet<string>(StringComparer.Ordinal);
        if (!File.Exists(_path)) return (new AppSettingsModel(), emptyKeys);

        try
        {
            UnixFile.StripGroupAndOtherPermissions(_path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        if (!AtomicFile.TryReadAllText(_path, out var text)) return (new AppSettingsModel(), emptyKeys);

        AppSettingsModel model;
        try
        {
            var settings = JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            model = SettingsNormalizer.Normalize(settings);
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return (new AppSettingsModel(), emptyKeys);
        }

        var migratedLayout = false;
        if (!model.Layout.StatusBarDefaultMigrated)
        {
            model.Layout.StatusBarDefaultMigrated = true;
            if (model.Layout.ShowStatusBar
                && (string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Classic, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Codex, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(model.Layout.Preset, WorkbenchLayoutPresets.Focus, StringComparison.OrdinalIgnoreCase)))
            {
                model.Layout.ShowStatusBar = false;
            }
            migratedLayout = true;
        }

        if (model.Agents.McpServers.Count == 0 && model.Agents.AcpMcpServers.Count == 0)
        {
            if (migratedLayout)
            {
                try
                {
                    var migratedBytes = JsonSerializer.SerializeToUtf8Bytes(model, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
                    AtomicFile.WriteAllBytes(_path, migratedBytes);
                    LastError = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                {
                    LastError = e;
                }
            }
            return (model, emptyKeys);
        }

        var diskServers = model.Agents.McpServers.Select(s => s.Clone()).ToList();
        var diskAcpServers = model.Agents.AcpMcpServers.Select(CloneAcpServer).ToList();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var migratedAny = migratedLayout;

        RunSecretStoreSync(async () =>
        {
            for (var i = 0; i < model.Agents.McpServers.Count; i++)
            {
                var mem = model.Agents.McpServers[i];
                var disk = diskServers[i];
                if (await LoadOrMigrateMapAsync(mem.Env, disk.Env, k => McpSecretReference.SecretNameForServerEnv(mem.Id, k), activeKeys).ConfigureAwait(false))
                {
                    migratedAny = true;
                }
                if (await LoadOrMigrateMapAsync(mem.Headers, disk.Headers, k => McpSecretReference.SecretNameForServerHeader(mem.Id, k), activeKeys).ConfigureAwait(false))
                {
                    migratedAny = true;
                }
            }

            for (var i = 0; i < model.Agents.AcpMcpServers.Count; i++)
            {
                var mem = model.Agents.AcpMcpServers[i];
                var disk = diskAcpServers[i];
                var serverKey = AcpServerKey(mem, i);
                if (await LoadOrMigrateMapAsync(mem.Env, disk.Env, k => McpSecretReference.SecretNameForAcpEnv(serverKey, k), activeKeys).ConfigureAwait(false))
                {
                    migratedAny = true;
                }
                if (await LoadOrMigrateMapAsync(mem.Headers, disk.Headers, k => McpSecretReference.SecretNameForAcpHeader(serverKey, k), activeKeys).ConfigureAwait(false))
                {
                    migratedAny = true;
                }
            }
        });

        if (migratedAny)
        {
            var memServers = model.Agents.McpServers;
            var memAcp = model.Agents.AcpMcpServers;
            model.Agents.McpServers = diskServers;
            model.Agents.AcpMcpServers = diskAcpServers;
            var migratedBytes = JsonSerializer.SerializeToUtf8Bytes(model, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
            model.Agents.McpServers = memServers;
            model.Agents.AcpMcpServers = memAcp;
            try
            {
                AtomicFile.WriteAllBytes(_path, migratedBytes);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
            }
        }

        return (model, activeKeys);
    }

    private byte[] ProtectMcpSecretsForDisk(byte[] utf8, HashSet<string> previouslyPersisted, out HashSet<string> nextPersisted)
    {
        var diskModel = SettingsNormalizer.Normalize(
            JsonSerializer.Deserialize(utf8, OctopusJsonContext.FileTypeInfo<AppSettingsModel>()));
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        var failedKeys = new HashSet<string>(StringComparer.Ordinal);

        RunSecretStoreSync(async () =>
        {
            foreach (var server in diskModel.Agents.McpServers)
            {
                await ProtectMapForDiskAsync(server.Env, k => McpSecretReference.SecretNameForServerEnv(server.Id, k), activeKeys, failedKeys).ConfigureAwait(false);
                await ProtectMapForDiskAsync(server.Headers, k => McpSecretReference.SecretNameForServerHeader(server.Id, k), activeKeys, failedKeys).ConfigureAwait(false);
            }

            for (var i = 0; i < diskModel.Agents.AcpMcpServers.Count; i++)
            {
                var server = diskModel.Agents.AcpMcpServers[i];
                var serverKey = AcpServerKey(server, i);
                await ProtectMapForDiskAsync(server.Env, k => McpSecretReference.SecretNameForAcpEnv(serverKey, k), activeKeys, failedKeys).ConfigureAwait(false);
                await ProtectMapForDiskAsync(server.Headers, k => McpSecretReference.SecretNameForAcpHeader(serverKey, k), activeKeys, failedKeys).ConfigureAwait(false);
            }

            if (secrets is { IsAvailable: true })
            {
                foreach (var oldKey in previouslyPersisted)
                {
                    if (!activeKeys.Contains(oldKey) && !failedKeys.Contains(oldKey))
                    {
                        await TryDeleteSecretAsync(oldKey).ConfigureAwait(false);
                        _syncedSecretValues.Remove(oldKey);
                    }
                }
            }
        });

        nextPersisted = activeKeys;
        return JsonSerializer.SerializeToUtf8Bytes(diskModel, OctopusJsonContext.FileTypeInfo<AppSettingsModel>());
    }

    private async Task<bool> LoadOrMigrateMapAsync(
        Dictionary<string, string> memoryMap,
        Dictionary<string, string> diskMap,
        Func<string, string> secretNameForKey,
        HashSet<string> activeKeys)
    {
        var migrated = false;
        foreach (var (key, value) in diskMap.ToList())
        {
            if (McpSecretReference.TryParseSecretName(value, out var existingSecretName))
            {
                activeKeys.Add(existingSecretName);
                if (secrets is { IsAvailable: true })
                {
                    var resolved = await TryGetSecretAsync(existingSecretName).ConfigureAwait(false);
                    if (resolved is not null)
                    {
                        memoryMap[key] = resolved;
                        _syncedSecretValues[existingSecretName] = resolved;
                    }
                }
            }
            else if (!string.IsNullOrEmpty(value) && secrets is { IsAvailable: true })
            {
                var secretName = secretNameForKey(key);
                if (await TrySetSecretAsync(secretName, value).ConfigureAwait(false))
                {
                    _syncedSecretValues[secretName] = value;
                    diskMap[key] = McpSecretReference.Prefix + secretName;
                    activeKeys.Add(secretName);
                    migrated = true;
                }
            }
        }
        return migrated;
    }

    private async Task ProtectMapForDiskAsync(
        Dictionary<string, string> diskMap,
        Func<string, string> secretNameForKey,
        HashSet<string> activeKeys,
        HashSet<string> failedKeys)
    {
        foreach (var (key, value) in diskMap.ToList())
        {
            if (McpSecretReference.TryParseSecretName(value, out var existingSecretName))
            {
                activeKeys.Add(existingSecretName);
            }
            else if (!string.IsNullOrEmpty(value) && secrets is { IsAvailable: true })
            {
                var secretName = secretNameForKey(key);
                if (_syncedSecretValues.TryGetValue(secretName, out var synced)
                    && string.Equals(synced, value, StringComparison.Ordinal))
                {
                    diskMap[key] = McpSecretReference.Prefix + secretName;
                    activeKeys.Add(secretName);
                }
                else if (await TrySetSecretAsync(secretName, value).ConfigureAwait(false))
                {
                    _syncedSecretValues[secretName] = value;
                    diskMap[key] = McpSecretReference.Prefix + secretName;
                    activeKeys.Add(secretName);
                }
                else
                {
                    _syncedSecretValues.Remove(secretName);
                    failedKeys.Add(secretName);
                }
            }
        }
    }

    private async Task<string?> TryGetSecretAsync(string secretName)
    {
        try
        {
            return await secrets!.GetAsync(McpSecretReference.SecretServiceName, secretName).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
            return null;
        }
    }

    private async Task<bool> TrySetSecretAsync(string secretName, string value)
    {
        try
        {
            await secrets!.SetAsync(McpSecretReference.SecretServiceName, secretName, value).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
            return false;
        }
    }

    private async Task TryDeleteSecretAsync(string secretName)
    {
        try
        {
            await secrets!.DeleteAsync(McpSecretReference.SecretServiceName, secretName).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsSecretStoreFailure(ex))
        {
        }
    }

    private static bool IsSecretStoreFailure(Exception ex) =>
        ex is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException;

    private static void RunSecretStoreSync(Func<Task> work) =>
        Task.Run(work).GetAwaiter().GetResult();

    private static string AcpServerKey(AcpMcpServerConfig server, int index) =>
        !string.IsNullOrWhiteSpace(server.Name) ? server.Name.Trim() : $"index-{index}";

    private static AcpMcpServerConfig CloneAcpServer(AcpMcpServerConfig server) => new()
    {
        Name = server.Name,
        Transport = server.Transport,
        Command = server.Command,
        Args = [.. server.Args],
        Env = new Dictionary<string, string>(server.Env, StringComparer.Ordinal),
        Url = server.Url,
        Headers = new Dictionary<string, string>(server.Headers, StringComparer.Ordinal),
        Enabled = server.Enabled,
    };
}
