using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.GitHub;

namespace RunnerOrchestrator.Pool;

/// <summary>
/// Where the pool's slots are and which runners and jobs this process manages: one host
/// (<see cref="PoolHosts"/>, also the peers of ADR 0013) or every agent of a coordinator
/// (ADR 0009). The cycle reads it once per pass after <see cref="Refresh"/>, so the slots and
/// the containers it sees come from the same moment.
/// </summary>
internal interface IPoolTopology
{
    /// <summary>Takes the view the next cycle works with.</summary>
    void Refresh();

    /// <summary>The slots of the current view; names are unique across the pool.</summary>
    IReadOnlyList<SlotOptions> Slots { get; }

    /// <summary>True when other hosts' runners share the label (ADR 0013) or the pool spans agents.</summary>
    bool IsMultiHost { get; }

    /// <summary>A runner this process may clean up.</summary>
    bool IsOwn(string runnerName);

    /// <summary>A pool runner this process must not clean up, but counts for coverage and limits.</summary>
    bool IsForeign(string runnerName);

    /// <summary>Whether this process may start a runner for the job now.</summary>
    bool MayServe(WorkflowJob job, DateTimeOffset firstSeenQueued, DateTimeOffset now);

    /// <summary>The runner name prefix, slot name for the runner name, and host label for a launch in this slot.</summary>
    SlotPlacement Place(SlotOptions slot);

    /// <summary>One line for the start log.</summary>
    string Describe();
}

/// <param name="NamePrefix">Start of the runner name, such as <c>orch-</c> or <c>orch-host--</c>.</param>
/// <param name="SlotName">The slot as it appears in the runner name.</param>
/// <param name="Host">Value of the host label; empty with one host.</param>
internal sealed record SlotPlacement(string NamePrefix, string SlotName, string Host);
