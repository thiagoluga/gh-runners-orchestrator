namespace RunnerOrchestrator.Configuration;

/// <summary>How this process runs (ADR 0009).</summary>
public enum OrchestratorMode
{
    /// <summary>Plans and drives the local Docker Engine, alone or as a peer (ADR 0013).</summary>
    Standalone,

    /// <summary>Plans for every agent's slots and has no Docker socket of its own.</summary>
    Coordinator,
}
