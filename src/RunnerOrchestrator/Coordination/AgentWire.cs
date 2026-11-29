using System.Text.Json;
using System.Text.Json.Serialization;

namespace RunnerOrchestrator.Coordination;

// Wire shapes of the agent API (ADR 0009): POST /agent/v1/sync, camelCase JSON.
// The agent sends its slots, its managed containers and the results of the commands it ran;
// the answer carries the commands for that host. A start-runner command holds a JIT
// configuration: no record here prints it, and nothing logs a request or a response body.

/// <summary>
/// One agent poll. <see cref="Containers"/> must list every managed container on the host,
/// read after the commands of the last answer ran: the coordinator deletes the registration of
/// an offline runner of a connected host that has no container. An agent that cannot list its
/// containers skips the poll instead of sending a partial list.
/// </summary>
internal sealed record AgentSyncRequest(
    IReadOnlyList<AgentSlot>? Slots,
    IReadOnlyList<AgentContainer>? Containers,
    IReadOnlyList<AgentCommandResult>? Results);

/// <summary>A slot as the agent's local configuration defines it.</summary>
internal sealed record AgentSlot(string Name, string Cpuset, string Memory);

/// <summary>A managed container on the agent's host, with the state the coordinator would inspect.</summary>
internal sealed record AgentContainer(
    string Id,
    string Name,
    string State,
    IReadOnlyDictionary<string, string>? Labels,
    int ExitCode,
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt);

/// <summary>What became of one command; <paramref name="Error"/> is a short reason, never a secret.</summary>
internal sealed record AgentCommandResult(string CommandId, bool Succeeded, string? ContainerId, string? Error);

/// <summary>The commands for the agent, and when to poll next.</summary>
internal sealed record AgentSyncResponse(IReadOnlyList<AgentCommand> Commands, int PollAfterMilliseconds);

/// <summary>
/// <c>start-runner</c>: create and start a runner in <see cref="Slot"/> with <see cref="Name"/>,
/// <see cref="Labels"/> and <see cref="JitConfig"/>, using the agent's own image and slot limits.
/// <c>remove</c>: remove the managed container <see cref="ContainerId"/>.
/// </summary>
internal sealed record AgentCommand(
    string Id,
    string Kind,
    string? Slot = null,
    string? Name = null,
    IReadOnlyDictionary<string, string>? Labels = null,
    string? JitConfig = null,
    string? ContainerId = null)
{
    public const string StartRunner = "start-runner";
    public const string Remove = "remove";

    public override string ToString() => $"AgentCommand {Id} {Kind} {Name ?? ContainerId}";
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentSyncRequest))]
[JsonSerializable(typeof(AgentSyncResponse))]
internal sealed partial class AgentJsonContext : JsonSerializerContext;
