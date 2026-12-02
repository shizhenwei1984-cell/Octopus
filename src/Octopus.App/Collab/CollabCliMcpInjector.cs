using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Collab;

/// <summary>
/// Prepares per-session MCP configuration arguments and environment variables so native terminal CLI tabs can invoke
/// Octopus's local collaboration MCP gateway without exposing bearer tokens in process launch arguments or plaintext
/// config files. The route comes from the agent definition's <see cref="AgentDefinition.CliMcp"/> capability; agents
/// without a known private route fail closed without a token.
/// </summary>
public sealed class CollabCliMcpInjector(
    CollabMcpServer server,
    IAppPaths paths,
    IAgentCatalog catalog,
    IProjectService? projects = null) : IDisposable
{
    private const string FolderName = "collab-mcp";
    private const string OwnershipFileName = "collab-mcp-owners.json";
    internal const string DefaultCliLeaseId = "cli";
    private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

    private sealed record TrackedLease(long Generation, string? ArtifactPath);

    private sealed class LeaseHandle(CollabCliMcpInjector injector, string itemId, string leaseId, long generation) : IDisposable
    {
        private CollabCliMcpInjector? _injector = injector;

        public void Dispose()
        {
            Interlocked.Exchange(ref _injector, null)?.ReleaseLease(itemId, leaseId, generation);
        }
    }

    private readonly object _gate = new();
    private readonly object _ownershipFileGate = new();
    private readonly Dictionary<string, Dictionary<string, TrackedLease>> _trackedLeases = new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>
    /// Computes extra CLI arguments and environment variables that wire <c>octopus-collab</c> into a terminal agent.
    /// Does not modify any of the user's own config files; per-session files live under a private directory inside the
    /// Octopus cache directory and reference runtime environment variables rather than literal bearer tokens.
    /// Returns null (fail-closed, without issuing a token) when the server is stopped, shutting down, the
    /// forwarder is absent, the effective command is not the agent's recognized executable, the installed CLI is older
    /// than the route's <see cref="AgentCliMcpCapability.MinVersion"/>, or the agent lacks a supported private
    /// attachment mechanism.
    /// </summary>
    public CollabCliAttachment? Plan(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable,
        string? installedVersion = null) =>
        PlanCore(definition, item, forwarderExecutable, effectiveExecutable, installedVersion, DefaultCliLeaseId, perLeaseFilename: false);

    /// <summary>
    /// Plans a CLI collaboration attachment bound to a dedicated per-process credential lease and per-lease artifact.
    /// Disposing <see cref="CollabCliAttachment.Lease"/> revokes only that lease generation and removes only its artifact.
    /// </summary>
    internal CollabCliAttachment? PlanLease(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable,
        string? installedVersion = null,
        string? leaseId = null) =>
        PlanCore(
            definition,
            item,
            forwarderExecutable,
            effectiveExecutable,
            installedVersion,
            string.IsNullOrWhiteSpace(leaseId) ? CollabMcpServer.NewLeaseId() : leaseId,
            perLeaseFilename: true);

    private CollabCliAttachment? PlanCore(
        AgentDefinition definition,
        ProjectItem item,
        string? forwarderExecutable,
        string? effectiveExecutable,
        string? installedVersion,
        string leaseId,
        bool perLeaseFilename)
    {
        lock (_gate)
        {
            if (_disposed) return null;
        }

        if (!server.IsRunning || string.IsNullOrWhiteSpace(server.EndpointUrl))
        {
            return null;
        }

        var hasForwarder = !string.IsNullOrWhiteSpace(forwarderExecutable) && File.Exists(forwarderExecutable);
        if (!hasForwarder)
        {
            return null;
        }

        var capability = ResolveCapability(definition, effectiveExecutable, installedVersion);
        if (capability is null)
        {
            // Fail closed: an unknown declaration, an explicit unsupported route, a replaced executable, or a CLI
            // below the route's minimum version gets no config file and no live token.
            return null;
        }

        var args = new List<string>();
        string? artifactPath = null;
        switch (capability.Mode)
        {
            case AgentCliMcpModes.ClaudeConfig:
                artifactPath = WriteClaudeMcpConfig(item.Id, perLeaseFilename ? leaseId : null, forwarderExecutable!);
                if (artifactPath is null)
                {
                    return null;
                }
                args.Add("--mcp-config");
                args.Add(artifactPath);
                break;
            case AgentCliMcpModes.CodexConfig:
                AppendCodexArguments(args, forwarderExecutable!);
                break;
            case AgentCliMcpModes.CursorPlugin:
                artifactPath = WriteCursorPlugin(item.Id, perLeaseFilename ? leaseId : null, forwarderExecutable!);
                if (artifactPath is null)
                {
                    return null;
                }
                args.Add("--plugin-dir");
                args.Add(artifactPath);
                break;
            default:
                return null;
        }

        // Pre-approve the collaboration server's own tools when the CLI offers a flag for it: they are first-party
        // IPC and must never wait on interactive approval or a remote approval review.
        if (capability.ApproveArgs is { Length: > 0 } approveArgs)
        {
            args.AddRange(approveArgs);
        }

        string token;
        string endpointUrl;
        long generation;
        string? replacedArtifactPath = null;
        lock (_gate)
        {
            if (_disposed || !server.TryIssueLease(item.Id, leaseId, out token, out endpointUrl, out generation))
            {
                if (artifactPath is not null) DeleteArtifact(artifactPath);
                return null;
            }
            if (!_trackedLeases.TryGetValue(item.Id, out var map))
            {
                map = new Dictionary<string, TrackedLease>(StringComparer.Ordinal);
                _trackedLeases[item.Id] = map;
            }
            if (map.TryGetValue(leaseId, out var previous)
                && !string.IsNullOrWhiteSpace(previous.ArtifactPath)
                && !string.Equals(previous.ArtifactPath, artifactPath, StringComparison.Ordinal))
            {
                replacedArtifactPath = previous.ArtifactPath;
            }
            map[leaseId] = new TrackedLease(generation, artifactPath);
        }

        string? removedReplacedPath = null;
        if (replacedArtifactPath is not null && DeleteArtifact(replacedArtifactPath))
        {
            removedReplacedPath = replacedArtifactPath;
        }

        if (artifactPath is not null)
        {
            RecordArtifactOwnership(artifactPath, item.Id, removedReplacedPath);
        }
        else if (removedReplacedPath is not null)
        {
            RemoveArtifactOwnership(removedReplacedPath, item.Id);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CollabMcpServer.UrlEnvVariable] = endpointUrl,
            [CollabMcpServer.TokenEnvVariable] = token,
            [CollabMcpServer.ItemIdEnvVariable] = item.Id,
        };

        return new CollabCliAttachment(args, env)
        {
            Lease = new LeaseHandle(this, item.Id, leaseId, generation),
        };
    }

    /// <summary>
    /// Resolves the route from what the definition declares, falling back to the original built-in definition only
    /// when the declaration is absent (a user file written before this metadata existed). An explicit unknown or
    /// unsupported declaration wins and disables attachment. An explicit declaration is matched against the user's
    /// own detect.executables; an inherited built-in route is matched against the built-in identity, and only for a
    /// file that declared at least one detection name (a malformed null block never borrows the built-in names). The
    /// installed CLI must also satisfy the route's minimum version.
    /// </summary>
    private AgentCliMcpCapability? ResolveCapability(
        AgentDefinition definition,
        string? effectiveExecutable,
        string? installedVersion)
    {
        var builtIn = catalog.FindBuiltIn(definition.Id);
        AgentCliMcpCapability? capability;
        AgentDefinition identity;
        if (definition.CliMcp is { } declared)
        {
            capability = declared;
            identity = definition;
        }
        else
        {
            capability = builtIn?.CliMcp;
            identity = builtIn ?? definition;
        }
        if (capability is null
            || (definition.CliMcp is null
                && (definition.HasMalformedDetection || definition.Detect?.Executables is not { Count: > 0 }))
            || !AgentCliMcpModes.IsSupported(capability.Mode)
            || !AgentExecutables.IsRecognized(identity, effectiveExecutable)
            || !AgentVersions.IsAtLeast(installedVersion, capability.MinVersion))
        {
            return null;
        }
        return capability;
    }

    /// <summary>True when attaching this route is gated by a minimum version and therefore needs launch-time binary attestation.</summary>
    internal bool RequiresVersionEvidence(AgentDefinition definition)
    {
        var capability = definition.CliMcp ?? catalog.FindBuiltIn(definition.Id)?.CliMcp;
        if (capability is null
            || !AgentCliMcpModes.IsSupported(capability.Mode)
            || string.IsNullOrWhiteSpace(capability.MinVersion))
        {
            return false;
        }
        return definition.CliMcp is not null
            || (!definition.HasMalformedDetection && definition.Detect?.Executables is { Count: > 0 });
    }

    internal void ReleaseLease(string itemId, string? leaseId, long? expectedGeneration = null)
    {
        if (string.IsNullOrWhiteSpace(itemId) || string.IsNullOrWhiteSpace(leaseId)) return;
        string? artifactPath = null;
        var shouldRevoke = true;
        lock (_gate)
        {
            if (_trackedLeases.TryGetValue(itemId, out var map) && map.TryGetValue(leaseId, out var current))
            {
                if (expectedGeneration is { } expected && current.Generation != expected)
                {
                    shouldRevoke = false;
                }
                else
                {
                    map.Remove(leaseId);
                    artifactPath = current.ArtifactPath;
                    if (map.Count == 0)
                    {
                        _trackedLeases.Remove(itemId);
                    }
                }
            }
        }
        if (shouldRevoke)
        {
            server.RevokeLease(itemId, leaseId, expectedGeneration);
            if (!string.IsNullOrWhiteSpace(artifactPath) && DeleteArtifact(artifactPath))
            {
                RemoveArtifactOwnership(artifactPath, itemId);
            }
        }
    }

    internal void ReleaseDefaultLease(string itemId) => ReleaseLease(itemId, DefaultCliLeaseId);

    public void CleanupItem(string itemId)
    {
        if (string.IsNullOrWhiteSpace(itemId)) return;
        List<string> pathsToDelete = [];
        lock (_gate)
        {
            if (_trackedLeases.Remove(itemId, out var map))
            {
                foreach (var entry in map.Values)
                {
                    if (!string.IsNullOrWhiteSpace(entry.ArtifactPath))
                    {
                        pathsToDelete.Add(entry.ArtifactPath);
                    }
                }
            }
        }
        server.RevokeToken(itemId);
        List<string> deletedPaths = [];
        foreach (var path in pathsToDelete)
        {
            if (DeleteArtifact(path))
            {
                deletedPaths.Add(path);
            }
        }
        if (deletedPaths.Count > 0)
        {
            RemoveArtifactsOwnership(deletedPaths, itemId);
        }
        DeleteConfigFile(itemId, RegisteredItems());
    }

    /// <summary>
    /// The raw and sanitized ids of the items that still exist. A leased artifact's name can also be another item's
    /// own name plus a lease, so this set decides whether an old name is unambiguous. Null means the list could not
    /// be read; the caller then keeps every leased artifact rather than guessing.
    /// </summary>
    private HashSet<(string RawId, string Stem)>? RegisteredItems()
    {
        if (projects is null)
        {
            return null;
        }
        try
        {
            var items = new HashSet<(string RawId, string Stem)>();
            foreach (var project in projects.Projects)
            {
                foreach (var item in project.Items)
                {
                    items.Add((item.Id, Sanitize(item.Id)));
                }
            }
            return items;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        List<(string ItemId, string LeaseId, long Generation, string? ArtifactPath)> snapshot = [];
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var (itemId, map) in _trackedLeases)
            {
                foreach (var (leaseId, entry) in map)
                {
                    snapshot.Add((itemId, leaseId, entry.Generation, entry.ArtifactPath));
                }
            }
            _trackedLeases.Clear();
        }
        foreach (var (itemId, leaseId, generation, path) in snapshot)
        {
            server.RevokeLease(itemId, leaseId, generation);
            if (!string.IsNullOrWhiteSpace(path) && DeleteArtifact(path))
            {
                RemoveArtifactOwnership(path, itemId);
            }
        }
    }

    private static void AppendCodexArguments(List<string> args, string forwarderPath)
    {
        // Codex CLI forwards listed environment variables from the child process environment via env_vars,
        // keeping the collaboration bearer token out of argv.
        var escapedCmd = EscapeTomlString(forwarderPath);
        args.Add("-c");
        args.Add($"mcp_servers.octopus_collab.command=\"{escapedCmd}\"");
        args.Add("-c");
        args.Add("mcp_servers.octopus_collab.args=[\"--mcp\"]");
        args.Add("-c");
        args.Add($"mcp_servers.octopus_collab.env_vars=[\"{CollabMcpServer.UrlEnvVariable}\",\"{CollabMcpServer.TokenEnvVariable}\",\"{CollabMcpServer.ItemIdEnvVariable}\"]");
    }

    private string? WriteClaudeMcpConfig(string itemId, string? leaseId, string forwarderPath)
    {
        string? tempPath = null;
        try
        {
            var dir = EnsurePrivateDirectory();
            if (dir is null)
            {
                return null;
            }

            var fileStem = ArtifactStem(itemId, leaseId);
            var fileName = $"{fileStem}.json";
            var path = Path.Combine(dir, fileName);
            if (IsSymlinkOrReparsePoint(path) || IsLiveArtifactOfAnotherItem(fileName, itemId))
            {
                return null;
            }

            // Claude Code expands ${VAR} references in --mcp-config env entries from the process environment,
            // so the secret bearer token is never written to disk.
            var doc = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [CollabMcpServer.ServerName] = new JsonObject
                    {
                        ["command"] = forwarderPath,
                        ["args"] = new JsonArray("--mcp"),
                        ["env"] = new JsonObject
                        {
                            [CollabMcpServer.UrlEnvVariable] = $"${{{CollabMcpServer.UrlEnvVariable}}}",
                            [CollabMcpServer.TokenEnvVariable] = $"${{{CollabMcpServer.TokenEnvVariable}}}",
                            [CollabMcpServer.ItemIdEnvVariable] = $"${{{CollabMcpServer.ItemIdEnvVariable}}}",
                        },
                    },
                },
            };

            var content = Encoding.UTF8.GetBytes(doc.ToJsonString(IndentedJson));
            tempPath = Path.Combine(dir, $".{fileStem}.{Guid.NewGuid():N}.tmp");
            WritePrivateAtomic(tempPath, path, content);
            tempPath = null;
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (tempPath is not null)
            {
                try { File.Delete(tempPath); } catch { }
            }
            return null;
        }
    }

    private string? WriteCursorPlugin(string itemId, string? leaseId, string forwarderPath)
    {
        string? pluginDir = null;
        try
        {
            var root = EnsurePrivateDirectory();
            if (root is null)
            {
                return null;
            }

            // Cursor loads a local plugin from --plugin-dir and reads .cursor-plugin/plugin.json plus mcp.json.
            // ${env:...} references are resolved from the process environment, so no token is written to disk.
            pluginDir = EnsurePrivateSubdirectory(root, $"{ArtifactStem(itemId, leaseId)}-plugin");
            if (pluginDir is null)
            {
                return null;
            }
            var manifestDir = EnsurePrivateSubdirectory(pluginDir, ".cursor-plugin");
            if (manifestDir is null)
            {
                return null;
            }

            var manifestPath = Path.Combine(manifestDir, "plugin.json");
            var mcpPath = Path.Combine(pluginDir, "mcp.json");
            if (IsSymlinkOrReparsePoint(manifestPath) || IsSymlinkOrReparsePoint(mcpPath))
            {
                return null;
            }

            var manifest = new JsonObject
            {
                ["name"] = CollabMcpServer.ServerName,
                ["version"] = "1.0.0",
                ["mcpServers"] = "./mcp.json",
            };
            var mcp = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    [CollabMcpServer.ServerName] = new JsonObject
                    {
                        ["type"] = "stdio",
                        ["command"] = forwarderPath,
                        ["args"] = new JsonArray("--mcp"),
                        ["env"] = new JsonObject
                        {
                            [CollabMcpServer.UrlEnvVariable] = $"${{env:{CollabMcpServer.UrlEnvVariable}}}",
                            [CollabMcpServer.TokenEnvVariable] = $"${{env:{CollabMcpServer.TokenEnvVariable}}}",
                            [CollabMcpServer.ItemIdEnvVariable] = $"${{env:{CollabMcpServer.ItemIdEnvVariable}}}",
                        },
                    },
                },
            };

            WritePrivateAtomic(
                Path.Combine(manifestDir, $".plugin.{Guid.NewGuid():N}.tmp"),
                manifestPath,
                Encoding.UTF8.GetBytes(manifest.ToJsonString(IndentedJson)));
            WritePrivateAtomic(
                Path.Combine(pluginDir, $".mcp.{Guid.NewGuid():N}.tmp"),
                mcpPath,
                Encoding.UTF8.GetBytes(mcp.ToJsonString(IndentedJson)));
            return pluginDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (pluginDir is not null)
            {
                DeleteArtifact(pluginDir);
            }
            return null;
        }
    }

    private static string? EnsurePrivateSubdirectory(string parent, string name)
    {
        var dir = Path.Combine(parent, name);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return IsSymlinkOrReparsePoint(dir) ? null : dir;
        }

        const UnixFileMode privateDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, privateDirMode);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        File.SetUnixFileMode(dir, privateDirMode);
        return dir;
    }

    private string? EnsurePrivateDirectory()
    {
        var dir = Path.Combine(paths.CacheDirectory, FolderName);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(dir);
            return IsSymlinkOrReparsePoint(dir) ? null : dir;
        }

        const UnixFileMode privateDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(dir, privateDirMode);
        if (IsSymlinkOrReparsePoint(dir))
        {
            return null;
        }
        File.SetUnixFileMode(dir, privateDirMode);
        return dir;
    }

    private static void WritePrivateAtomic(string tempPath, string destinationPath, byte[] content)
    {
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (var fs = new FileStream(tempPath, options))
            {
                fs.Write(content);
                fs.Flush();
            }
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private void DeleteConfigFile(string itemId, HashSet<(string RawId, string Stem)>? registeredItems)
    {
        var dir = Path.Combine(paths.CacheDirectory, FolderName);
        if (IsSymlinkOrReparsePoint(dir)) return;

        // First use explicit on-disk ownership records (written outside collab-mcp/) when present: they attribute
        // artifacts unambiguously across process restarts even when an item id contains hyphens.
        var ownedByOther = DeleteExplicitlyOwnedArtifacts(dir, itemId);

        var stem = Sanitize(itemId);
        var configName = $"{stem}.json";
        var pluginName = $"{stem}-plugin";
        if (CanDeleteUnrecordedDeterministicArtifact(configName, stem, itemId, registeredItems, ownedByOther))
        {
            DeleteArtifact(Path.Combine(dir, configName));
        }
        // Older builds with the deferred Cursor route may have left a plugin directory for this item.
        if (CanDeleteUnrecordedDeterministicArtifact(pluginName, stem, itemId, registeredItems, ownedByOther))
        {
            DeleteArtifact(Path.Combine(dir, pluginName));
        }
        if (registeredItems is not null && !stem.Contains('-'))
        {
            DeleteLeasePluginDirectories(dir, itemId, stem, registeredItems, ownedByOther);
        }
    }

    private bool CanDeleteUnrecordedDeterministicArtifact(
        string fileName,
        string stem,
        string itemId,
        HashSet<(string RawId, string Stem)>? registeredItems,
        HashSet<string> ownedByOther)
    {
        if (ownedByOther.Contains(fileName) || IsLiveArtifactOfAnotherItem(fileName, itemId))
        {
            return false;
        }
        // A hyphenated stem like "pair-slot17" also describes an unregistered historical item's leased artifact
        // ("pair" + lease "slot17"). Without an explicit ownership record, keep it rather than guessing.
        if (CanSplitAsItemAndLease(stem))
        {
            return false;
        }
        if (registeredItems is not null)
        {
            return !CouldBelongToAnotherItem(stem, itemId, registeredItems);
        }
        return string.Equals(stem, itemId, StringComparison.Ordinal);
    }

    /// <summary>
    /// True when <paramref name="stem"/> contains an internal hyphen separating two non-empty tokens, making an
    /// unrecorded deterministic filename indistinguishable from another (possibly unregistered) item's leased artifact.
    /// </summary>
    private static bool CanSplitAsItemAndLease(string stem)
    {
        for (var i = 1; i < stem.Length - 1; i++)
        {
            if (stem[i] == '-')
            {
                return true;
            }
        }
        return false;
    }

    private HashSet<string> DeleteExplicitlyOwnedArtifacts(string dir, string itemId)
    {
        var ownedByOther = new HashSet<string>(StringComparer.Ordinal);
        List<string> ownedByItem = [];
        lock (_ownershipFileGate)
        {
            if (!TryReadOwnershipRecordsLocked(out var records))
            {
                return ownedByOther;
            }
            foreach (var (fileName, owner) in records)
            {
                if (string.Equals(owner, itemId, StringComparison.Ordinal))
                {
                    ownedByItem.Add(fileName);
                }
                else
                {
                    ownedByOther.Add(fileName);
                }
            }
        }

        if (ownedByItem.Count == 0)
        {
            return ownedByOther;
        }

        List<string> removedNames = [];
        foreach (var fileName in ownedByItem)
        {
            if (IsLiveArtifactOfAnotherItem(fileName, itemId))
            {
                continue;
            }
            // Only remove ownership attribution after deletion succeeds or the artifact is confirmed absent;
            // temporary I/O or permission failures retain the marker so a later cleanup or restart can retry.
            if (DeleteArtifact(Path.Combine(dir, fileName)))
            {
                removedNames.Add(fileName);
            }
        }

        if (removedNames.Count > 0)
        {
            lock (_ownershipFileGate)
            {
                if (!TryReadOwnershipRecordsLocked(out var records))
                {
                    return ownedByOther;
                }
                var changed = false;
                foreach (var fileName in removedNames)
                {
                    if (records.TryGetValue(fileName, out var owner)
                        && string.Equals(owner, itemId, StringComparison.Ordinal))
                    {
                        records.Remove(fileName);
                        changed = true;
                    }
                }
                if (changed)
                {
                    WriteOwnershipRecordsLocked(records);
                }
            }
        }
        return ownedByOther;
    }

    private string OwnershipFilePath() => Path.Combine(paths.CacheDirectory, OwnershipFileName);

    private void RecordArtifactOwnership(string artifactPath, string itemId, string? replacedArtifactPath = null)
    {
        var fileName = Path.GetFileName(artifactPath);
        if (!IsSafeArtifactFileName(fileName))
        {
            return;
        }
        var replacedName = replacedArtifactPath is not null ? Path.GetFileName(replacedArtifactPath) : null;
        lock (_ownershipFileGate)
        {
            if (!TryReadOwnershipRecordsLocked(out var records))
            {
                return;
            }
            if (replacedName is not null
                && !string.Equals(replacedName, fileName, StringComparison.Ordinal)
                && records.TryGetValue(replacedName, out var previousOwner)
                && string.Equals(previousOwner, itemId, StringComparison.Ordinal))
            {
                records.Remove(replacedName);
            }
            records[fileName] = itemId;
            WriteOwnershipRecordsLocked(records);
        }
    }

    private void RemoveArtifactOwnership(string artifactPath, string expectedOwner)
    {
        var fileName = Path.GetFileName(artifactPath);
        if (!IsSafeArtifactFileName(fileName))
        {
            return;
        }
        lock (_ownershipFileGate)
        {
            if (!TryReadOwnershipRecordsLocked(out var records))
            {
                return;
            }
            if (records.TryGetValue(fileName, out var owner)
                && string.Equals(owner, expectedOwner, StringComparison.Ordinal))
            {
                records.Remove(fileName);
                WriteOwnershipRecordsLocked(records);
            }
        }
    }

    private void RemoveArtifactsOwnership(IEnumerable<string> artifactPaths, string expectedOwner)
    {
        lock (_ownershipFileGate)
        {
            if (!TryReadOwnershipRecordsLocked(out var records))
            {
                return;
            }
            var changed = false;
            foreach (var artifactPath in artifactPaths)
            {
                var fileName = Path.GetFileName(artifactPath);
                if (IsSafeArtifactFileName(fileName)
                    && records.TryGetValue(fileName, out var owner)
                    && string.Equals(owner, expectedOwner, StringComparison.Ordinal))
                {
                    records.Remove(fileName);
                    changed = true;
                }
            }
            if (changed)
            {
                WriteOwnershipRecordsLocked(records);
            }
        }
    }

    /// <summary>
    /// Reads the explicit ownership index. Returns false when the index exists but cannot be read or parsed (e.g.
    /// permission denial, symlink, directory, or malformed JSON), so callers never overwrite or drop retained entries.
    /// </summary>
    private bool TryReadOwnershipRecordsLocked(out Dictionary<string, string> records)
    {
        records = new Dictionary<string, string>(StringComparer.Ordinal);
        var cacheDir = paths.CacheDirectory;
        var ownersPath = OwnershipFilePath();
        if (IsSymlinkOrReparsePoint(cacheDir) || IsSymlinkOrReparsePoint(ownersPath) || Directory.Exists(ownersPath))
        {
            return false;
        }
        if (IsConfirmedAbsent(ownersPath))
        {
            return true;
        }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(ownersPath));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("owners", out var owners)
                || owners.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            foreach (var entry in owners.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String
                    && IsSafeArtifactFileName(entry.Name)
                    && entry.Value.GetString() is { Length: > 0 } ownerId)
                {
                    records[entry.Name] = ownerId;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void WriteOwnershipRecordsLocked(Dictionary<string, string> records)
    {
        var cacheDir = paths.CacheDirectory;
        var ownersPath = OwnershipFilePath();
        if (IsSymlinkOrReparsePoint(cacheDir) || IsSymlinkOrReparsePoint(ownersPath))
        {
            return;
        }
        try
        {
            if (records.Count == 0)
            {
                if (File.Exists(ownersPath))
                {
                    File.Delete(ownersPath);
                }
                return;
            }
            Directory.CreateDirectory(cacheDir);
            if (IsSymlinkOrReparsePoint(cacheDir) || IsSymlinkOrReparsePoint(ownersPath))
            {
                return;
            }
            var ownersObj = new JsonObject();
            foreach (var (fileName, ownerId) in records)
            {
                if (IsSafeArtifactFileName(fileName) && !string.IsNullOrWhiteSpace(ownerId))
                {
                    ownersObj[fileName] = ownerId;
                }
            }
            var doc = new JsonObject { ["owners"] = ownersObj };
            var content = Encoding.UTF8.GetBytes(doc.ToJsonString(IndentedJson));
            var tempPath = Path.Combine(cacheDir, $".{OwnershipFileName}.{Guid.NewGuid():N}.tmp");
            WritePrivateAtomic(tempPath, ownersPath, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
        }
    }

    private static bool IsSafeArtifactFileName(string? fileName) =>
        !string.IsNullOrEmpty(fileName)
        && fileName is not "." and not ".."
        && !fileName.Contains('/')
        && !fileName.Contains('\\')
        && string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal);

    /// <summary>
    /// True when <paramref name="stem"/> is also the item/lease stem of another live artifact, or another registered
    /// item makes <c>stem</c> their lease artifact. A collision is not evidence of ownership, so keep the file.
    /// </summary>
    private bool IsLiveArtifactOfAnotherItem(string fileName, string itemId)
    {
        foreach (var (otherItem, leaseId) in server.ActiveLeases())
        {
            if (string.Equals(otherItem, itemId, StringComparison.Ordinal))
            {
                continue;
            }
            // A default lease writes <item>.json; a per-process lease writes <item>-<lease>.json. Treat both spellings
            // as live for safety, including an explicit "cli" lease that the default naming would otherwise miss.
            var leaseStem = ArtifactStem(otherItem, leaseId);
            var defaultStem = ArtifactStem(otherItem, null);
            if (string.Equals(fileName, leaseStem + ".json", StringComparison.Ordinal)
                || string.Equals(fileName, leaseStem + "-plugin", StringComparison.Ordinal)
                || string.Equals(fileName, defaultStem + ".json", StringComparison.Ordinal)
                || string.Equals(fileName, defaultStem + "-plugin", StringComparison.Ordinal))
            {
                return true;
            }
        }
        lock (_gate)
        {
            foreach (var (otherItem, leases) in _trackedLeases)
            {
                if (string.Equals(otherItem, itemId, StringComparison.Ordinal))
                {
                    continue;
                }
                foreach (var entry in leases.Values)
                {
                    if (entry.ArtifactPath is { } path
                        && string.Equals(Path.GetFileName(path), fileName, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    private static bool CouldBelongToAnotherItem(
        string stem,
        string itemId,
        HashSet<(string RawId, string Stem)> registeredItems)
    {
        foreach (var other in registeredItems)
        {
            if (string.Equals(other.RawId, itemId, StringComparison.Ordinal))
            {
                continue;
            }
            if (string.Equals(other.Stem, stem, StringComparison.Ordinal))
            {
                return true;
            }
            if (stem.StartsWith(other.Stem + "-", StringComparison.Ordinal))
            {
                var lease = stem[(other.Stem.Length + 1)..];
                if (IsLeaseToken(lease))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsLeaseToken(string lease) =>
        lease.Length is > 0 and <= 128
        && lease.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

    /// <summary>
    /// Removes plugin directories that a previous leased Cursor launch left under <c>&lt;item&gt;-&lt;lease&gt;-plugin</c>.
    /// A fresh process has no lease map, so the name, the surviving item ids and the live leases are the ownership
    /// evidence. A name that could also be another item's lease artifact is preserved, as is anything with a
    /// hyphenated remainder, a live owner, anything without the exact published manifest shape, or a link.
    /// </summary>
    private void DeleteLeasePluginDirectories(
        string dir,
        string itemId,
        string stem,
        HashSet<(string RawId, string Stem)> registeredItems,
        HashSet<string> ownedByOther)
    {
        const string suffix = "-plugin";
        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        var prefix = stem + "-";
        foreach (var entry in entries)
        {
            var name = Path.GetFileName(entry);
            if (!name.StartsWith(prefix, StringComparison.Ordinal)
                || !name.EndsWith(suffix, StringComparison.Ordinal)
                || name.Length <= prefix.Length + suffix.Length)
            {
                continue;
            }
            var lease = name[prefix.Length..^suffix.Length];
            if (!IsLeaseToken(lease))
            {
                continue;
            }
            // A hyphen in the remainder can split into a different item id and lease. Another registered item with
            // this prefix, a same-stem alias, an explicit owner record, or a live artifact is also a competing owner.
            if (lease.Contains('-')
                || ownedByOther.Contains(name)
                || IsLiveArtifactOfAnotherItem(name, itemId)
                || registeredItems.Any(other => !string.Equals(other.RawId, itemId, StringComparison.Ordinal)
                    && (string.Equals(other.Stem, stem, StringComparison.Ordinal)
                        || name.StartsWith(other.Stem + "-", StringComparison.Ordinal))))
            {
                continue;
            }
            // Never follow a link, and never remove a directory that does not look like the retired plugin writer's.
            if (IsSymlinkOrReparsePoint(entry) || !Directory.Exists(entry) || !IsLegacyCollaborationPlugin(entry))
            {
                continue;
            }
            DeleteArtifact(entry);
        }
    }

    private static bool IsLegacyCollaborationPlugin(string directory) =>
        IsExpectedMcpManifest(Path.Combine(directory, "mcp.json"))
        && IsExpectedPluginManifest(Path.Combine(directory, ".cursor-plugin", "plugin.json"));

    private static bool IsExpectedMcpManifest(string path)
    {
        if (IsSymlinkOrReparsePoint(path))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("mcpServers", out var servers)
                || servers.ValueKind != JsonValueKind.Object)
            {
                return false;
            }
            JsonElement? server = null;
            var count = 0;
            foreach (var property in servers.EnumerateObject())
            {
                count++;
                if (property.Name == CollabMcpServer.ServerName)
                {
                    server = property.Value;
                }
            }
            return count == 1
                && server is { ValueKind: JsonValueKind.Object } value
                && value.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() == "stdio"
                && value.TryGetProperty("args", out var args)
                && args.ValueKind == JsonValueKind.Array
                && args.EnumerateArray().Any(arg => arg.ValueKind == JsonValueKind.String && arg.GetString() == "--mcp")
                && value.TryGetProperty("env", out var env)
                && env.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool IsExpectedPluginManifest(string path)
    {
        if (IsSymlinkOrReparsePoint(path))
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("name", out var name)
                && name.ValueKind == JsonValueKind.String
                && name.GetString() == CollabMcpServer.ServerName
                && root.TryGetProperty("mcpServers", out var servers)
                && servers.ValueKind == JsonValueKind.String
                && servers.GetString() == "./mcp.json";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes an artifact (unlinking symlinks/reparse points without touching targets) and returns true only when
    /// deletion succeeds or the path is confirmed absent. Permission or I/O failures return false so ownership
    /// markers remain intact for later retry.
    /// </summary>
    private bool DeleteArtifact(string path)
    {
        try
        {
            var dir = Path.Combine(paths.CacheDirectory, FolderName);
            if (IsSymlinkOrReparsePoint(dir)) return false;
            if (IsSymlinkOrReparsePoint(path))
            {
                // Delete the link itself, never the target. Windows directory symlinks and NTFS junctions reject
                // File.Delete; a non-recursive Directory.Delete removes the link without walking the target.
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: false);
                }
                else
                {
                    File.Delete(path);
                }
            }
            else if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            else if (File.Exists(path))
            {
                File.Delete(path);
            }
            return IsConfirmedAbsent(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsConfirmedAbsent(string path)
    {
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
            {
                return false;
            }
            _ = File.GetAttributes(path);
            return false;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsSymlinkOrReparsePoint(string path)
    {
        try
        {
            // Check lstat/LinkTarget directly without Path.Exists so dangling symlinks are still detected on Unix.
            if (new FileInfo(path).LinkTarget is not null)
            {
                return true;
            }
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string EscapeTomlString(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string ArtifactStem(string itemId, string? leaseId) =>
        string.IsNullOrWhiteSpace(leaseId)
            ? Sanitize(itemId)
            : $"{Sanitize(itemId)}-{Sanitize(leaseId)}";

    private static string Sanitize(string itemId)
    {
        var sb = new StringBuilder(itemId.Length);
        foreach (var ch in itemId)
        {
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length > 0 ? sb.ToString() : "session";
    }
}

public sealed record CollabCliAttachment(
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment)
{
    /// <summary>Per-process credential/config lease handle disposed when the process exits, fails, restarts, or closes.</summary>
    internal IDisposable? Lease { get; init; }
}
