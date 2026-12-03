using System.Text.Json;
using System.Text.Json.Nodes;
using Octopus.Core.Agents;

namespace Octopus.App.Collab.Tools;

/// <summary>
/// One MCP tool of the <c>octopus-collab</c> server: its contract (name, description, input schema) and the mapping
/// from JSON arguments to a typed operation on <see cref="ICollabOperations"/>.
/// <para>
/// To add a tool: write a class implementing this interface and add it to <see cref="CollabToolRegistry.BuiltIn"/> (keep the
/// business logic behind <see cref="ICollabOperations"/>). Tools are stateless. Extra tools can also be registered as
/// <see cref="ICollabTool"/> services; they are offered after the built-in ones and may replace one by name.
/// </para>
/// </summary>
public interface ICollabTool
{
    string Name { get; }
    string Description { get; }
    JsonObject InputSchema { get; }

    /// <summary>Runs the tool for <paramref name="callerItemId"/> (the session the MCP token belongs to); returns an MCP tool result.</summary>
    Task<JsonObject> CallAsync(ICollabOperations ops, string callerItemId, CollabToolArgs args, CancellationToken ct);
}

/// <summary>The operations collaboration tools are built from (implemented by <see cref="CollabCoordinator"/>).</summary>
/// <remarks>The heavier ones still return MCP results (<see cref="CollabToolResult"/>) rather than typed values.</remarks>
public interface ICollabOperations
{
    IReadOnlyList<CollabPeerInfo> ListPeers(string callerItemId, string scope = "group");
    IReadOnlyList<CollabAvailableAgentInfo> ListAvailableAgents();
    /// <summary>Projects on paired computers that agents may delegate into (empty when remote hosts are off).</summary>
    IReadOnlyList<CollabRemoteProjectInfo> ListRemoteProjects();
    /// <summary>Paired computers whose agents may be delegated to (their switch is on); empty when none.</summary>
    IReadOnlyList<CollabDeviceInfo> ListDevices() => [];
    CollabIsolationMode DefaultIsolation { get; }

    Task<JsonObject> ReadSessionAsync(string callerItemId, string targetSessionId, int maxTurns, CancellationToken ct);
    Task<JsonObject> DelegateTaskAsync(string callerItemId, CollabDelegateRequest request, CancellationToken ct);
    Task<JsonObject> SendMessageAsync(string callerItemId, CollabSendRequest request, CancellationToken ct);
    Task<JsonObject> ReplyThreadAsync(string callerItemId, CollabReplyRequest request, CancellationToken ct);
    Task<JsonObject> AwaitEventsAsync(string callerItemId, IReadOnlyCollection<string> ids, int timeoutSeconds, CancellationToken ct, long? afterSeq = null);
    Task<JsonObject> CancelDelegatedTaskAsync(string callerItemId, string taskId, string? reason, CancellationToken ct);
    /// <summary>Opens an opt-in batch owned by the caller; member tasks join it through <c>delegate_task</c>.</summary>
    Task<JsonObject> BatchOpenAsync(string callerItemId, CollabBatchOpenRequest request, CancellationToken ct);
    /// <summary>Freezes an open batch's membership, persists the seal, and sends its one settlement wake if already met.</summary>
    Task<JsonObject> BatchSealAsync(string callerItemId, string batchId, int? expectedCount, string? idempotencyKey, CancellationToken ct);
    /// <summary>Collects a sealed manual batch, or resumes one paused for human action, with one settle wake.</summary>
    Task<JsonObject> BatchResumeAsync(string callerItemId, string batchId, string? note, CancellationToken ct);
    /// <summary>Read-only report of the orchestration guarantees this bus provides (one boolean, pinned by tests).</summary>
    JsonObject DescribeCapabilities();
}

/// <summary>What <c>batch_open</c> asks for. Policies apply only to this batch, never as a global default.</summary>
public sealed record CollabBatchOpenRequest
{
    public string? Title { get; init; }
    /// <summary><c>all</c>, <c>any</c>, <c>milestone</c> or <c>manual</c>.</summary>
    public string JoinPolicy { get; init; } = "all";
    /// <summary>Only <c>idle_only</c> is accepted by this build; other policies are rejected.</summary>
    public string WakePolicy { get; init; } = "idle_only";
    public int? MilestoneCount { get; init; }
    public double? MilestoneRatio { get; init; }
    public IReadOnlyList<string> MilestoneTasks { get; init; } = [];
    public string? MilestoneStage { get; init; }
    public string? IdempotencyKey { get; init; }
}

/// <summary>What <c>delegate_task</c> asks for. Empty <see cref="Target"/> / <see cref="Goal"/> are rejected by the operation.</summary>
public sealed record CollabDelegateRequest(string Target, string Goal)
{
    public string? Title { get; init; }
    /// <summary><c>shared</c>, <c>worktree</c>, <c>read_only</c>; null follows the user's default.</summary>
    public string? Isolation { get; init; }
    /// <summary>
    /// Opt in to a host-guaranteed isolation boundary. The host refuses the delegation with
    /// <c>isolation_unavailable</c> when it cannot substantiate one; it never falls back to worktree, read_only or shared.
    /// </summary>
    public bool StrictIsolation { get; init; }
    /// <summary><c>gui</c> or <c>terminal</c>; null follows the settings.</summary>
    public string? Surface { get; init; }
    public string? Model { get; init; }
    public string? Effort { get; init; }
    public IReadOnlyList<string> ContextFiles { get; init; } = [];
    /// <summary>A remote project to start the agent in (another computer); null for the caller's own project.</summary>
    public string? ProjectId { get; init; }
    /// <summary>
    /// A device id from <c>list_peers.devices</c>: the agent runs on that computer, in a new branch workspace of the
    /// caller's project there (always worktree isolation). Null runs it here.
    /// </summary>
    public string? Device { get; init; }
    /// <summary>
    /// Guarantees a remote delegate must have, checked against the host's hello before any work starts there
    /// (<c>reply_correlation</c>). Empty means best effort: an older host still runs the task with the text fallback.
    /// </summary>
    public IReadOnlyList<string> RemoteGuarantees { get; init; } = [];
    /// <summary>An account id from the agent's configured accounts; null keeps the user's default selection.</summary>
    public string? Account { get; init; }
    /// <summary>An opt-in local batch opened by this caller; the task becomes one of its members.</summary>
    public string? BatchId { get; init; }
    /// <summary>Optional batch-member stage label, used only by milestone batches.</summary>
    public string? Stage { get; init; }
}

/// <summary>What <c>send_message</c> asks for.</summary>
public sealed record CollabSendRequest(string TargetSessionId, string Message)
{
    public string? ThreadId { get; init; }
    public string? Title { get; init; }
    public bool ExpectReply { get; init; } = true;
    public int? MaxTurns { get; init; }
}

/// <summary>
/// What <c>reply_thread</c> asks for. <see cref="Status"/> is the legacy field; <see cref="Outcome"/> is the typed
/// result. Artifact and file references are stored as sent and never read by the host.
/// </summary>
public sealed record CollabReplyRequest(string ThreadId, string Message)
{
    /// <summary><c>continue</c>, <c>agreed</c> or <c>blocked</c>; null derives it from <see cref="Outcome"/>.</summary>
    public string? Status { get; init; }
    /// <summary><c>agreed</c>, <c>continue</c>, <c>blocked</c> or <c>needs_input</c>; null derives it from <see cref="Status"/>.</summary>
    public string? Outcome { get; init; }
    /// <summary>A concise result summary; defaults to the reply text.</summary>
    public string? Summary { get; init; }
    public IReadOnlyList<string> Artifacts { get; init; } = [];
    public IReadOnlyList<string> ModifiedFiles { get; init; } = [];
    /// <summary>The pending delivery this reply answers, when the caller knows it.</summary>
    public string? DeliveryId { get; init; }
    /// <summary>Optional caller-scoped key that makes this report durable before acknowledgement and idempotent on retry.</summary>
    public string? IdempotencyKey { get; init; }
}

/// <summary>A project of a paired computer, as <c>list_peers</c> reports it.</summary>
public sealed record CollabRemoteProjectInfo(string ProjectId, string Name, string Host, string Path);

/// <summary>
/// A paired computer whose agents may be mentioned and delegated to (its switch is on; design/27 §7): a delegate there
/// works in a new branch workspace of the caller's project on that computer.
/// </summary>
public sealed record CollabDeviceInfo(string DeviceId, string Name, bool Online, IReadOnlyList<CollabDeviceAgentInfo> Agents);

public sealed record CollabDeviceAgentInfo(string AgentId, string Name, bool IsDefault);

/// <summary>Typed access to a tool call's JSON arguments.</summary>
public readonly struct CollabToolArgs(JsonObject? args)
{
    /// <summary>True when the caller supplied the key, even with a null value; used to reject a wrong JSON type.</summary>
    public bool Has(string key) => args is not null && args.ContainsKey(key);

    public string? Str(string key) =>
        args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>True when the argument object explicitly carries <paramref name="key"/>, including a JSON null.</summary>
    public bool HasKey(string key) => args is not null && args.ContainsKey(key);

    public bool IsNull(string key) => args is not null && args.ContainsKey(key) && args[key] is null;

    /// <summary>
    /// Reads a string argument while keeping omission distinct from a present value of another JSON type.
    /// <paramref name="present"/> is true for any explicit value; <paramref name="malformed"/> is true when that value
    /// is not a JSON string (null, number, boolean, array or object).
    /// </summary>
    public string? PresentString(string key, out bool present, out bool malformed)
    {
        present = HasKey(key);
        malformed = false;
        if (!present) return null;
        if (args![key] is JsonValue value && value.TryGetValue<string>(out var text)) return text;
        malformed = true;
        return null;
    }

    /// <summary>An explicit array of non-blank strings, kept exactly as sent; omitted means empty.</summary>
    public bool TryExactStringList(string key, out IReadOnlyList<string> values, out string? error)
    {
        values = [];
        error = null;
        if (!HasKey(key)) return true;
        if (args![key] is not JsonArray array)
        {
            error = $"'{key}' must be an array of non-blank strings; nothing was recorded.";
            return false;
        }
        var list = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrWhiteSpace(text))
            {
                error = $"'{key}' must contain only non-blank strings; nothing was recorded.";
                return false;
            }
            list.Add(text);
        }
        values = list;
        return true;
    }

    /// <summary>
    /// A present optional string argument must be a nonblank string. Absent is fine; a JSON null, number, object or
    /// blank string is a malformed selector, not an omission.
    /// </summary>
    public bool TryNonBlankStringIfPresent(string key, out string? value, out string? error)
    {
        value = null;
        error = null;
        if (args is null || !args.TryGetPropertyValue(key, out var node))
        {
            return true;
        }
        if (node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
        {
            value = s.Trim();
            return true;
        }
        error = $"'{key}' must be a nonblank string when present.";
        return false;
    }

    public int? Int(string key) =>
        args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    public long? Long(string key) =>
        args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonValue v && TryReadInt64(v, out var n) ? n : null;

    /// <summary>
    /// Reads an optional non-negative 64-bit integer argument while keeping omission distinct from a malformed or
    /// negative value (null, string, boolean, fraction, array, object, or &lt; 0).
    /// </summary>
    public bool TryOptionalNonNegativeLong(string key, out long? value, out string? error)
    {
        value = null;
        error = null;
        if (args is null || !args.TryGetPropertyValue(key, out var node))
        {
            return true;
        }
        if (node is JsonValue v && TryReadInt64(v, out var n) && n >= 0)
        {
            value = n;
            return true;
        }
        error = $"'{key}' must be a non-negative integer when present.";
        return false;
    }

    private static bool TryReadInt64(JsonValue value, out long result)
    {
        if (value.TryGetValue<long>(out result)) return true;
        if (value.TryGetValue<int>(out var i32)) { result = i32; return true; }
        if (value.TryGetValue<uint>(out var u32)) { result = u32; return true; }
        if (value.TryGetValue<short>(out var i16)) { result = i16; return true; }
        if (value.TryGetValue<ushort>(out var u16)) { result = u16; return true; }
        if (value.TryGetValue<byte>(out var u8)) { result = u8; return true; }
        if (value.TryGetValue<sbyte>(out var i8)) { result = i8; return true; }
        result = 0;
        return false;
    }

    public double? Number(string key) =>
        args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<double>(out var n) ? n : null;

    public bool? Bool(string key) =>
        args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>The non-blank strings of an array argument, trimmed.</summary>
    public IReadOnlyList<string> StringList(string key)
    {
        var list = new List<string>();
        if (args is not null && args.TryGetPropertyValue(key, out var node) && node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
        }
        return list;
    }

    /// <summary>
    /// Reads an optional string array strictly: absent means no value, a present non-array, null entry or blank entry is
    /// an error. Used where silently dropping a malformed value would weaken a guarantee.
    /// </summary>
    public bool TryStringList(string key, out IReadOnlyList<string> list, out string? error)
    {
        list = [];
        error = null;
        if (args is null || !args.TryGetPropertyValue(key, out var node)) return true;
        if (node is not JsonArray arr)
        {
            error = "must be an array of strings";
            return false;
        }
        var values = new List<string>(arr.Count);
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonValue v || !v.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
            {
                error = $"entry {i} must be a non-empty string";
                return false;
            }
            values.Add(value.Trim());
        }
        list = values;
        return true;
    }
}

/// <summary>MCP tool results: a JSON payload as text, or an error message.</summary>
public static class CollabToolResult
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        // Keep CJK and symbols readable for the model (and 6x cheaper) instead of \uXXXX escapes.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject Ok(JsonObject payload) => new()
    {
        ["content"] = new JsonArray
        {
            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString(Options) },
        },
    };

    public static JsonObject Error(string message) => new()
    {
        ["isError"] = true,
        ["content"] = new JsonArray
        {
            (JsonNode)new JsonObject { ["type"] = "text", ["text"] = message },
        },
    };
}

/// <summary>The collaboration tools by name, and their <c>tools/list</c> schemas.</summary>
public sealed class CollabToolRegistry
{
    private readonly Dictionary<string, ICollabTool> _byName = new(StringComparer.Ordinal);
    private readonly List<ICollabTool> _ordered = [];

    /// <param name="tools">Later registrations of the same name replace earlier ones (a build can override a built-in).</param>
    public CollabToolRegistry(IEnumerable<ICollabTool> tools)
    {
        foreach (var tool in tools)
        {
            if (_byName.TryGetValue(tool.Name, out var existing)) _ordered.Remove(existing);
            _byName[tool.Name] = tool;
            _ordered.Add(tool);
        }
    }

    /// <summary>The tools Octopus ships, in the order agents see them.</summary>
    public static IReadOnlyList<ICollabTool> BuiltIn { get; } =
    [
        new ListPeersTool(),
        new ReadSessionTool(),
        new DelegateTaskTool(),
        new SendMessageTool(),
        new ReplyThreadTool(),
        new AwaitEventsTool(),
        new CancelTaskTool(),
        new BatchOpenTool(),
        new BatchSealTool(),
        new BatchResumeTool(),
        new OrchestratorCapabilitiesTool(),
    ];

    public IReadOnlyList<ICollabTool> Tools => _ordered;

    public ICollabTool? Find(string name) => _byName.GetValueOrDefault(name);

    public JsonArray Schemas()
    {
        var arr = new JsonArray();
        foreach (var tool in _ordered)
        {
            arr.Add((JsonNode)new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = tool.InputSchema,
            });
        }
        return arr;
    }
}
