using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.GitHub;
using RunnerOrchestrator.Pool;

namespace RunnerOrchestrator.Coordination;

/// <summary>
/// The pool as the coordinator plans it (ADR 0009): the slots of every agent that reported
/// recently, named <c>&lt;host&gt;/&lt;slot&gt;</c>. Runners of a host that went silent are
/// another host's for that cycle: counted for coverage and limits, never cleaned up.
/// </summary>
internal sealed class AgentTopology(AgentRegistry registry) : IPoolTopology
{
    public const char SlotSeparator = '/';

    private AgentView _view = AgentView.Empty;
    private IReadOnlyList<SlotOptions> _slots = [];

    public IReadOnlyList<SlotOptions> Slots => _slots;

    public bool IsMultiHost => true;

    public void Refresh()
    {
        _view = registry.Freeze();
        _slots = [.. registry.Hosts
            .Where(_view.Hosts.ContainsKey)
            .SelectMany(host => _view.Hosts[host].Slots.Select(slot => new SlotOptions
            {
                Name = Join(host, slot.Name),
                Cpuset = slot.Cpuset,
                Memory = slot.Memory,
            }))];
    }

    public bool IsOwn(string runnerName) => registry.OwnerOf(runnerName) is { } host && _view.Hosts.ContainsKey(host);

    public bool IsForeign(string runnerName) => registry.OwnerOf(runnerName) is { } host && !_view.Hosts.ContainsKey(host);

    public bool MayServe(WorkflowJob job, DateTimeOffset firstSeenQueued, DateTimeOffset now) => true;

    public SlotPlacement Place(SlotOptions slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        var (host, local) = Split(slot.Name) ?? throw new InvalidOperationException($"Slot {slot.Name} names no host.");
        return new SlotPlacement(PoolHosts.RunnerPrefix + host + PoolHosts.HostSeparator, local, host);
    }

    public string Describe() => $"the agents {string.Join(", ", registry.Hosts)}";

    public static string Join(string host, string local) => host + SlotSeparator + local;

    public static (string Host, string Local)? Split(string value)
    {
        var at = value.IndexOf(SlotSeparator, StringComparison.Ordinal);
        return at > 0 && at < value.Length - 1 ? (value[..at], value[(at + 1)..]) : null;
    }
}
