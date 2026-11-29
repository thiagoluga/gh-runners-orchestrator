using RunnerOrchestrator.Docker;
using RunnerOrchestrator.GitHub;

namespace RunnerOrchestrator.Pool;

/// <summary>
/// The outside world the pool talks to: Docker (or the agents), GitHub, the clock, the status
/// it reports (#22) and where its slots are (ADR 0009). Faked in unit tests.
/// </summary>
internal sealed record PoolBoundaries(IContainerRuntime Runtime, IGitHubRunnerApi Api, TimeProvider Time, PoolStatus Status, IPoolTopology Topology);
