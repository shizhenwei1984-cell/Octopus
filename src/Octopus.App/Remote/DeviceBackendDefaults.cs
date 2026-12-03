using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Projects;

namespace Octopus.App.Remote;

/// <summary>
/// Which model source an agent of another computer starts with when it works for a local project (a branch workspace
/// there, or a delegation to that computer; design/27-跨设备分支工作区与设备智能体.md §6.3, decision D4): a provider of
/// this computer through the encrypted tunnel whenever one fits, otherwise that computer's own configuration (null).
/// </summary>
public static class DeviceBackendDefaults
{
    /// <summary>
    /// <c>tunnel:&lt;provider&gt;</c>, taking the first that fits: the project's binding for the agent (a tunnel, or a
    /// provider that may be tunnelled), the agent's default backend here, a pinned preset of the agent, then the first
    /// compatible tunnelled provider. Null when none fits or the host cannot tunnel: the host's own configuration.
    /// </summary>
    /// <param name="hostSupportsTunnel">False when the host is known not to support tunnelling; null when unknown.</param>
    public static string? Resolve(
        string agentId,
        Project? project,
        IModelProviderService? providers,
        IAgentCatalog catalog,
        AgentProfile profile,
        bool? hostSupportsTunnel)
    {
        if (providers is null || hostSupportsTunnel == false || catalog.Find(agentId) is not { SupportsManagedProviders: true } definition)
        {
            return null;
        }
        var compatible = providers.ListCompatibleProviders(definition, requireRemoteTunnel: true)
            .Where(p => p.Enabled && p.AllowRemoteTunnel)
            .ToList();
        if (compatible.Count == 0) return null;

        string? Fit(string? backendRef) =>
            (AgentBackendRefs.TryParseTunnel(backendRef, out var id) || AgentBackendRefs.TryParseProvider(backendRef, out id))
            && compatible.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal))
                ? AgentBackendRefs.Tunnel(id)
                : null;

        if (project?.AgentBackends is { } bindings && bindings.TryGetValue(agentId, out var bound) && Fit(bound) is { } fromProject)
        {
            return fromProject;
        }
        if (Fit(profile.DefaultBackend) is { } fromProfile)
        {
            return fromProfile;
        }
        foreach (var preset in providers.ListPinnedPresets())
        {
            if (string.Equals(preset.AgentId, agentId, StringComparison.OrdinalIgnoreCase) && Fit(preset.BackendRef) is { } fromPreset)
            {
                return fromPreset;
            }
        }
        return AgentBackendRefs.Tunnel(compatible[0].Id);
    }
}
