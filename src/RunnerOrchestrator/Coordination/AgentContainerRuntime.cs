using RunnerOrchestrator.Docker;
using RunnerOrchestrator.Pool;

namespace RunnerOrchestrator.Coordination;

/// <summary>
/// The container runtime of a coordinator (ADR 0009): every operation is a command to the
/// agent of the host the slot or container belongs to. Container ids and slot labels carry
/// the host (<c>&lt;host&gt;/&lt;id&gt;</c>, <c>&lt;host&gt;/&lt;slot&gt;</c>), so the planner sees one
/// pool. The agent applies its own image and slot limits; only the name, the labels and the
/// JIT configuration travel.
/// </summary>
internal sealed class AgentContainerRuntime(AgentRegistry registry) : IContainerRuntime
{
    /// <summary>Each agent pulls its own pinned image.</summary>
    public Task EnsureImageAsync(string image, CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task<string> CreateAsync(ContainerSpec spec, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!spec.Labels.TryGetValue(ManagedLabels.Slot, out var slotLabel) || AgentTopology.Split(slotLabel) is not var (host, slot))
        {
            throw new DockerEngineException("The runner's slot names no host.");
        }

        if (!spec.Environment.TryGetValue(RunnerLauncher.JitConfigVariable, out var jitConfig))
        {
            throw new DockerEngineException("The runner has no JIT configuration.");
        }

        var labels = new Dictionary<string, string>(spec.Labels, StringComparer.Ordinal)
        {
            [ManagedLabels.Slot] = slot,
            [ManagedLabels.Host] = host,
        };
        var command = new AgentCommand(AgentRegistry.NewCommandId(), AgentCommand.StartRunner, slot, spec.Name, labels, jitConfig);
        var result = await registry.SendAsync(host, command, cancellationToken).ConfigureAwait(false);
        return AgentRegistry.IsContainerId(result.ContainerId)
            ? Join(host, result.ContainerId!)
            : throw new DockerEngineException($"Agent {host} started a runner without a valid container id.");
    }

    /// <summary>The agent's start-runner already started it.</summary>
    public Task StartAsync(string containerId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<IReadOnlyList<ContainerSummary>> ListByLabelAsync(string label, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(label);
        var at = label.IndexOf('=', StringComparison.Ordinal);
        var key = at < 0 ? label : label[..at];
        string? value = at < 0 ? null : label[(at + 1)..];
        var list = new List<ContainerSummary>();
        foreach (var (host, report) in registry.View.Hosts)
        {
            foreach (var container in report.Containers)
            {
                var labels = new Dictionary<string, string>(container.Labels ?? new Dictionary<string, string>(), StringComparer.Ordinal)
                {
                    [ManagedLabels.Host] = host,
                };
                if (labels.TryGetValue(ManagedLabels.Slot, out var slot))
                {
                    labels[ManagedLabels.Slot] = AgentTopology.Join(host, slot);
                }

                if (labels.TryGetValue(key, out var found) && (value is null || string.Equals(found, value, StringComparison.Ordinal)))
                {
                    list.Add(new ContainerSummary(Join(host, container.Id), container.Name, container.State, labels));
                }
            }
        }

        return Task.FromResult<IReadOnlyList<ContainerSummary>>(list);
    }

    public Task<ContainerState> InspectAsync(string containerId, CancellationToken cancellationToken)
    {
        var (host, id) = Split(containerId);
        var container = registry.LatestContainer(host, id)
            ?? throw new DockerEngineException($"Agent {host} does not report container {id}.");
        return Task.FromResult(new ContainerState(container.State, container.ExitCode, container.StartedAt, container.FinishedAt));
    }

    public async Task RemoveAsync(string containerId, CancellationToken cancellationToken)
    {
        var (host, id) = Split(containerId);
        var command = new AgentCommand(AgentRegistry.NewCommandId(), AgentCommand.Remove, ContainerId: id);
        await registry.SendAsync(host, command, cancellationToken).ConfigureAwait(false);
    }

    private static string Join(string host, string id) => host + AgentTopology.SlotSeparator + id;

    private static (string Host, string Id) Split(string containerId) =>
        AgentTopology.Split(containerId ?? string.Empty) is var (host, id) && AgentRegistry.IsContainerId(id)
            ? (host, id)
            : throw new DockerEngineException("The container id names no host.");
}
