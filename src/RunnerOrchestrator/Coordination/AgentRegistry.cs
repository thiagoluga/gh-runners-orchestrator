using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.Docker;
using RunnerOrchestrator.Pool;

namespace RunnerOrchestrator.Coordination;

/// <summary>
/// The coordinator's picture of every agent (ADR 0009): its last report, the commands waiting
/// for its next poll and the commands it is carrying out. Reports are untrusted input: one that
/// claims a container of another host, or a slot the agent did not declare, is refused whole.
/// Nothing here outlives the process; after a restart the agents' next reports rebuild it.
/// </summary>
internal sealed class AgentRegistry
{
    public const int MaxSlots = 32;
    public const int MaxContainers = 64;
    public const int MaxCommandsPerPoll = 16;
    private const int MaxResults = 64;
    private const int MaxLabels = 32;
    private const int MaxErrorLength = 300;
    private const int PollAfterMilliseconds = 2000;

    private static readonly HashSet<string> States = new(StringComparer.Ordinal)
    {
        "created", "running", "paused", "restarting", "removing", "exited", "dead",
    };

    private readonly Lock _gate = new();
    private readonly Dictionary<string, AgentState> _agents;
    private readonly PoolHosts _names;
    private readonly IOptions<OrchestratorOptions> _options;
    private readonly TimeProvider _time;
    private AgentView _view = AgentView.Empty;

    public AgentRegistry(IOptions<OrchestratorOptions> options, TimeProvider time)
    {
        _options = options;
        _time = time;
        var hosts = options.Value.Agents.Select(a => a.Name).ToList();
        _names = new PoolHosts(string.Empty, hosts, options.Value.TakeOverAfter);
        _agents = hosts.ToDictionary(h => h, _ => new AgentState(), StringComparer.Ordinal);
    }

    /// <summary>Every configured host, in configuration order.</summary>
    public IReadOnlyList<string> Hosts => [.. _options.Value.Agents.Select(a => a.Name)];

    /// <summary>The view the current cycle works with; see <see cref="Freeze"/>.</summary>
    public AgentView View
    {
        get
        {
            lock (_gate)
            {
                return _view;
            }
        }
    }

    /// <summary>The host a runner name belongs to, or null for a name of no configured host.</summary>
    public string? OwnerOf(string runnerName) => _names.OwnerOf(runnerName);

    /// <summary>Records an agent's report and hands it the commands waiting for it.</summary>
    /// <exception cref="AgentReportException">The report breaks a rule; nothing of it is kept.</exception>
    public AgentSyncResponse Sync(string host, AgentSyncRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var slots = request.Slots ?? [];
        var containers = request.Containers ?? [];
        Validate(host, slots, containers, request.Results ?? []);

        lock (_gate)
        {
            var agent = _agents[host];
            agent.LastSeen = _time.GetUtcNow();
            agent.Slots = [.. slots];
            agent.Containers = [.. containers];
            foreach (var result in (request.Results ?? []).Where(r => agent.InFlight.ContainsKey(r.CommandId)))
            {
                agent.InFlight.Remove(result.CommandId, out var waiting);
                waiting!.TrySetResult(Truncate(result));
            }

            var commands = new List<AgentCommand>();
            while (commands.Count < MaxCommandsPerPoll && agent.Pending.TryDequeue(out var next))
            {
                if (agent.Waiting.TryGetValue(next.Id, out var completion))
                {
                    agent.Waiting.Remove(next.Id);
                    agent.InFlight[next.Id] = completion;
                    commands.Add(next);
                }
            }

            return new AgentSyncResponse(commands, PollAfterMilliseconds);
        }
    }

    /// <summary>
    /// Takes the hosts whose last report is fresh, with their slots and containers, as the view
    /// of the next cycle. A host that went silent drops out of it: no slot of it is planned, and
    /// its runners are neither cleaned up nor forgotten (they count as another host's).
    /// </summary>
    public AgentView Freeze()
    {
        var now = _time.GetUtcNow();
        var staleAfter = _options.Value.AgentStaleAfter;
        lock (_gate)
        {
            var fresh = _agents
                .Where(pair => pair.Value.LastSeen is { } seen && now - seen <= staleAfter)
                .ToDictionary(pair => pair.Key, pair => new AgentReport(pair.Value.Slots, pair.Value.Containers), StringComparer.Ordinal);
            _view = new AgentView(fresh);
            return _view;
        }
    }

    /// <summary>The container as the agent last reported it, or null.</summary>
    public AgentContainer? LatestContainer(string host, string containerId)
    {
        lock (_gate)
        {
            return _agents.TryGetValue(host, out var agent)
                ? agent.Containers.FirstOrDefault(c => string.Equals(c.Id, containerId, StringComparison.Ordinal))
                : null;
        }
    }

    /// <summary>
    /// Queues a command for the host's next poll and waits for its result. A command the agent
    /// did not pick up in time is withdrawn, so it never runs late.
    /// </summary>
    /// <exception cref="DockerEngineException">The host is not connected, did not answer in time, or reported a failure.</exception>
    public async Task<AgentCommandResult> SendAsync(string host, AgentCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var completion = new TaskCompletionSource<AgentCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_agents.TryGetValue(host, out var agent) || !IsFresh(agent))
            {
                throw new DockerEngineException($"Agent {host} is not connected.");
            }

            agent.Waiting[command.Id] = completion;
            agent.Pending.Enqueue(command);
        }

        AgentCommandResult result;
        try
        {
            result = await completion.Task.WaitAsync(_options.Value.AgentCommandTimeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (Withdraw(host, command.Id))
            {
                // It polls every 2 s and did not pick the command up: treat it as gone until it
                // syncs again, so the rest of the cycle does not wait on it command by command.
                MarkUnresponsive(host);
            }

            throw new DockerEngineException($"Agent {host} did not carry out {command.Kind} within {_options.Value.AgentCommandTimeout}.");
        }
        catch (OperationCanceledException)
        {
            Withdraw(host, command.Id);
            throw;
        }

        return result.Succeeded
            ? result
            : throw new DockerEngineException($"Agent {host} could not {command.Kind}: {result.Error ?? "no reason given"}");
    }

    /// <summary>A command id that cannot be guessed or repeated.</summary>
    public static string NewCommandId() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    private bool IsFresh(AgentState agent) =>
        agent.LastSeen is { } seen && _time.GetUtcNow() - seen <= _options.Value.AgentStaleAfter;

    /// <summary>Drops the command; true when the agent never picked it up.</summary>
    private bool Withdraw(string host, string commandId)
    {
        lock (_gate)
        {
            var agent = _agents[host];
            agent.InFlight.Remove(commandId);
            return agent.Waiting.Remove(commandId);
        }
    }

    private void MarkUnresponsive(string host)
    {
        lock (_gate)
        {
            _agents[host].LastSeen = null;
        }
    }

    private void Validate(string host, IReadOnlyList<AgentSlot> slots, IReadOnlyList<AgentContainer> containers, IReadOnlyList<AgentCommandResult> results)
    {
        if (!_agents.ContainsKey(host))
        {
            throw new AgentReportException("unknown host");
        }

        if (slots.Count > MaxSlots || containers.Count > MaxContainers || results.Count > MaxResults)
        {
            throw new AgentReportException("too many slots, containers or results");
        }

        if (slots.Any(s => !IsName(s.Name) || !IsCpuset(s.Cpuset) || !ByteSize.TryParse(s.Memory, out _))
            || slots.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != slots.Count)
        {
            throw new AgentReportException("invalid or repeated slot");
        }

        foreach (var container in containers)
        {
            ValidateContainer(host, slots, container);
        }

        if (containers.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() != containers.Count)
        {
            throw new AgentReportException("repeated container");
        }

        if (results.Any(r => !IsCommandId(r.CommandId) || (r.ContainerId is { } id && !IsContainerId(id))))
        {
            throw new AgentReportException("invalid command result");
        }
    }

    private void ValidateContainer(string host, IReadOnlyList<AgentSlot> slots, AgentContainer container)
    {
        var labels = container.Labels ?? new Dictionary<string, string>();
        if (!IsContainerId(container.Id) || !IsRunnerName(container.Name) || !States.Contains(container.State ?? string.Empty)
            || labels.Count > MaxLabels || labels.Any(l => l.Key.Length is 0 or > 128 || (l.Value?.Length ?? 0) > 256))
        {
            throw new AgentReportException("invalid container");
        }

        // An agent reports only about its own slots and its own runners: a runner name of another
        // host would let it have that host's registration deleted.
        if (!labels.TryGetValue(ManagedLabels.Slot, out var slot) || !slots.Any(s => string.Equals(s.Name, slot, StringComparison.OrdinalIgnoreCase)))
        {
            throw new AgentReportException("container in a slot the agent does not have");
        }

        var runnerName = labels.TryGetValue(ManagedLabels.RunnerName, out var named) ? named : container.Name;
        if (!string.Equals(_names.OwnerOf(runnerName), host, StringComparison.Ordinal))
        {
            throw new AgentReportException("container of a runner of another host");
        }
    }

    private static AgentCommandResult Truncate(AgentCommandResult result) =>
        result.Error is { Length: > MaxErrorLength } error ? result with { Error = error[..MaxErrorLength] } : result;

    internal static bool IsName(string? value) =>
        value is { Length: > 0 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool IsContainerId(string? value) =>
        value is { Length: >= 12 and <= 64 } && value.All(char.IsAsciiHexDigitLower);

    private static bool IsCpuset(string? value) =>
        value is { Length: > 0 and <= 64 } && value.All(c => char.IsAsciiDigit(c) || c is ',' or '-');

    private static bool IsRunnerName(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool IsCommandId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigitLower);

    private sealed class AgentState
    {
        public DateTimeOffset? LastSeen { get; set; }

        public IReadOnlyList<AgentSlot> Slots { get; set; } = [];

        public IReadOnlyList<AgentContainer> Containers { get; set; } = [];

        public Queue<AgentCommand> Pending { get; } = new();

        /// <summary>Queued commands not handed out yet.</summary>
        public Dictionary<string, TaskCompletionSource<AgentCommandResult>> Waiting { get; } = new(StringComparer.Ordinal);

        /// <summary>Commands handed to the agent, waiting for their result.</summary>
        public Dictionary<string, TaskCompletionSource<AgentCommandResult>> InFlight { get; } = new(StringComparer.Ordinal);
    }
}

/// <summary>What one fresh agent reported.</summary>
internal sealed record AgentReport(IReadOnlyList<AgentSlot> Slots, IReadOnlyList<AgentContainer> Containers);

/// <summary>The fresh agents at the start of a cycle.</summary>
internal sealed record AgentView(IReadOnlyDictionary<string, AgentReport> Hosts)
{
    public static AgentView Empty { get; } = new(new Dictionary<string, AgentReport>(StringComparer.Ordinal));
}

/// <summary>An agent report that breaks a rule; the message is short and holds no input.</summary>
public sealed class AgentReportException : Exception
{
    public AgentReportException()
    {
    }

    public AgentReportException(string message)
        : base(message)
    {
    }

    public AgentReportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
