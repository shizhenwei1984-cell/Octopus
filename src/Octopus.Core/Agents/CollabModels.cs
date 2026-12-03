namespace Octopus.Core.Agents;

/// <summary>Default workspace isolation strategy when one agent delegates a task to another agent.</summary>
public enum CollabIsolationMode
{
    /// <summary>Share the caller's current working directory (default).</summary>
    Shared,
    /// <summary>Create a dedicated git worktree branch workspace when the project is a local git repository.</summary>
    Worktree,
    /// <summary>Launch the delegated agent in read-only / plan mode without modifying files.</summary>
    ReadOnly,
}

/// <summary>Global settings governing inter-agent task delegation, @-mentions, and cross-session negotiation.</summary>
public sealed class CollabSettings
{
    public const int DefaultMaxNegotiationHops = 6;
    public const int MinNegotiationHops = 2;
    public const int MaxAllowedNegotiationHops = 24;
    public const int DefaultMaxDelegationDepth = 2;

    /// <summary>Enables the local Octopus MCP collaboration bus for agent sessions.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Default workspace isolation used when an agent delegates a task without specifying an explicit override.
    /// Defaults to <see cref="CollabIsolationMode.Shared"/>; users can switch to <see cref="CollabIsolationMode.Worktree"/>
    /// or <see cref="CollabIsolationMode.ReadOnly"/> globally and still override per delegation.
    /// </summary>
    public CollabIsolationMode DefaultIsolation { get; set; } = CollabIsolationMode.Shared;

    /// <summary>Maximum back-and-forth rounds permitted on a single negotiation thread before pausing for user approval.</summary>
    public int MaxNegotiationHops { get; set; } = DefaultMaxNegotiationHops;

    /// <summary>Maximum nested delegation depth (e.g. 2 allows Parent → Child → Grandchild and blocks deeper loops).</summary>
    public int MaxDelegationDepth { get; set; } = DefaultMaxDelegationDepth;

    /// <summary>Automatically queues a wakeup prompt back to the calling session when a delegated task or peer reply arrives.</summary>
    public bool AutoWakeupCaller { get; set; } = true;

    /// <summary>Injects the local collaboration MCP server into native terminal agent tabs and bridges PTY input/output via signals.</summary>
    public bool EnableTerminalBridge { get; set; } = true;

    /// <summary>
    /// Lets agents see and delegate to sessions in projects on paired Octopus hosts (projects you added from another
    /// computer). The remote agent runs on that host with that host's permissions; its permission requests surface here.
    /// </summary>
    public bool AllowRemoteHosts { get; set; } = true;

    /// <summary>
    /// Per paired device (key: its device id): whether the device and its agents are offered in <c>@</c> mentions and
    /// accept delegations that make a branch workspace there (design/27-跨设备分支工作区与设备智能体.md §7.1).
    /// A device not listed is off.
    /// </summary>
    public Dictionary<string, CollabDeviceOptions> Devices { get; set; } = [];

    /// <summary>True when the device was switched on for <c>@</c> mentions and device delegation.</summary>
    public bool IsDeviceMentionable(string? hostId) =>
        !string.IsNullOrWhiteSpace(hostId) && Devices?.TryGetValue(hostId, out var options) == true && options.Mentionable;
}

/// <summary>What this computer lets its agents do with one paired device.</summary>
public sealed class CollabDeviceOptions
{
    /// <summary>The device and its agents appear in <c>@</c> mentions; delegating to them makes a branch workspace there.</summary>
    public bool Mentionable { get; set; }
}

/// <summary>
/// Kinds of composer mentions that address collaborators rather than attach files: a session, an agent of this
/// computer, or an agent of another computer (<c>device-agent</c>, target <c>&lt;hostId&gt;/&lt;agentId&gt;</c>; design/27 §7.2).
/// </summary>
public static class CollabMentionKinds
{
    public const string Session = "session";
    public const string Agent = "agent";
    public const string DeviceAgent = "device-agent";

    public static bool IsCollab(string? kind) => kind is Session or Agent or DeviceAgent;

    /// <summary>An agent to start: of this computer or of another one.</summary>
    public static bool IsAgentLike(string? kind) => kind is Agent or DeviceAgent;

    public static string DeviceAgentTarget(string hostId, string agentId) => hostId + "/" + agentId;

    public static bool TryParseDeviceAgent(string? target, out string hostId, out string agentId)
    {
        hostId = agentId = "";
        var slash = target?.LastIndexOf('/') ?? -1;
        if (slash <= 0 || slash == target!.Length - 1) return false;
        hostId = target[..slash];
        agentId = target[(slash + 1)..];
        return true;
    }
}
