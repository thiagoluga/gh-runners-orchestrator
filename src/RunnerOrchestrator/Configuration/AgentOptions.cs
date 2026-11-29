namespace RunnerOrchestrator.Configuration;

/// <summary>One runner host's agent known to the coordinator (ADR 0009).</summary>
public sealed class AgentOptions
{
    /// <summary>The host name, as in runner names (<c>orch-&lt;name&gt;--…</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Lower-case hex SHA-256 of the agent's bearer token. Only the hash lives here; the token
    /// itself is a file secret on the agent's host.
    /// </summary>
    public string TokenSha256 { get; set; } = string.Empty;
}
