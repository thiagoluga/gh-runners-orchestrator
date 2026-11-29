using Microsoft.Extensions.Options;
using RunnerOrchestrator.Pool;

namespace RunnerOrchestrator.Configuration;

/// <summary>Fails the start on a configuration the pool cannot run safely with.</summary>
internal sealed class OrchestratorOptionsValidator : IValidateOptions<OrchestratorOptions>
{
    public ValidateOptionsResult Validate(string? name, OrchestratorOptions options)
    {
        var errors = new List<string>();
        ValidateAccounts(options, errors);

        if (options.PollInterval < TimeSpan.FromSeconds(5))
        {
            errors.Add("Orchestrator:PollInterval must be at least 5 seconds.");
        }

        if (options.IdleRunnerTimeout < TimeSpan.FromMinutes(1))
        {
            errors.Add("Orchestrator:IdleRunnerTimeout must be at least 1 minute.");
        }

        if (options.RunnerLabels.Count == 0 || options.RunnerLabels.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("Orchestrator:RunnerLabels needs at least one non-empty label.");
        }

        ValidateApps(options, errors);

        if (options.StatusPort is < 0 or > 65535)
        {
            errors.Add("Orchestrator:StatusPort must be 0 (off) or a TCP port.");
        }

        if (options.StatusPort != 0 && (string.IsNullOrWhiteSpace(options.StatusHost) || options.StatusHost.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '@')))
        {
            errors.Add("Orchestrator:StatusHost must be a host name, an address, + or *.");
        }

        if (options.Mode == OrchestratorMode.Coordinator)
        {
            ValidateCoordinator(options, errors);
        }
        else
        {
            ValidateStandalone(options, errors);
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static void ValidateAccounts(OrchestratorOptions options, List<string> errors)
    {
        if (options.Accounts.Count == 0)
        {
            if (RepositoryName.TryParse($"{options.Owner}/repository") is null)
            {
                errors.Add("Orchestrator:Owner is required and must be a valid account name.");
            }

            return;
        }

        if (!string.IsNullOrEmpty(options.Owner))
        {
            errors.Add("Use either Orchestrator:Owner or Accounts, never both.");
        }

        if (options.Accounts.Any(a => RepositoryName.TryParse($"{a.Owner}/repository") is null || a.InstallationId <= 0))
        {
            errors.Add("Every account needs a valid Owner and a positive InstallationId.");
        }

        if (options.Accounts.Select(a => a.Owner).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Accounts.Count
            || options.Accounts.Select(a => a.InstallationId).Distinct().Count() != options.Accounts.Count)
        {
            errors.Add("Account owners and installation IDs must be unique.");
        }
    }

    private static void ValidateApps(OrchestratorOptions options, List<string> errors)
    {
        ValidateAppMode(options, errors);

        var apps = options.EffectiveApps().ToList();
        if (apps.Any(app => app.AppId <= 0 || string.IsNullOrWhiteSpace(app.PrivateKeyPath)))
        {
            errors.Add("Every GitHubApp needs a positive AppId and a PrivateKeyPath.");
        }

        if (apps.Select(app => app.AppId).Distinct().Count() != apps.Count)
        {
            errors.Add("GitHubApps AppId values must be unique.");
        }

        if (apps.Any(app => !app.ApiBaseUrl.IsAbsoluteUri || app.ApiBaseUrl.Scheme != Uri.UriSchemeHttps)
            || apps.Select(app => app.ApiBaseUrl).Distinct().Count() != 1)
        {
            errors.Add("All GitHubApps must use the same absolute HTTPS ApiBaseUrl.");
        }

        ValidateAppReferences(options, apps, errors);
    }

    private static void ValidateAppMode(OrchestratorOptions options, List<string> errors)
    {
        if (options.GitHubApps.Count > 0)
        {
            var defaults = new GitHubAppOptions();
            if (options.GitHubApp.AppId != defaults.AppId || options.GitHubApp.PrivateKeyPath != defaults.PrivateKeyPath
                || options.GitHubApp.ApiBaseUrl != defaults.ApiBaseUrl)
            {
                errors.Add("Use either GitHubApp or GitHubApps, never both.");
            }

            if (options.Accounts.Count == 0)
            {
                errors.Add("GitHubApps requires explicit Accounts with AppId references.");
            }
        }
    }

    private static void ValidateAppReferences(OrchestratorOptions options, List<GitHubAppOptions> apps, List<string> errors)
    {
        var registered = apps.Select(app => app.AppId).ToHashSet();
        var references = options.Accounts.Select(account => account.AppId == 0 && options.GitHubApps.Count == 0
            ? options.GitHubApp.AppId : account.AppId);
        if (references.Any(appId => !registered.Contains(appId)))
        {
            errors.Add("Every account AppId must reference a registered GitHubApp.");
        }
    }

    private static void ValidateHosts(OrchestratorOptions options, List<string> errors)
    {
        if (options.PoolHosts.Count == 0)
        {
            if (!string.IsNullOrEmpty(options.Host))
            {
                errors.Add("Orchestrator:Host needs Orchestrator:PoolHosts listing every host of the pool.");
            }

            return;
        }

        if (options.PoolHosts.Any(h => !PoolHosts.IsValidName(h)))
        {
            errors.Add("Orchestrator:PoolHosts names must be 1-16 lower-case letters, digits or single hyphens, starting and ending with a letter or digit.");
        }

        if (options.PoolHosts.Distinct(StringComparer.Ordinal).Count() != options.PoolHosts.Count)
        {
            errors.Add("Orchestrator:PoolHosts must not repeat a host.");
        }

        if (!options.PoolHosts.Contains(options.Host, StringComparer.Ordinal))
        {
            errors.Add("Orchestrator:Host must be one of Orchestrator:PoolHosts.");
        }

        if (options.PoolHosts.Any(h => options.EffectiveAccounts().Any(a => string.Equals(a.Owner, h, StringComparison.OrdinalIgnoreCase))))
        {
            errors.Add("Orchestrator:PoolHosts names must differ from account names.");
        }

        if (options.TakeOverAfter < options.PollInterval * 2)
        {
            errors.Add("Orchestrator:TakeOverAfter must be at least two poll intervals.");
        }
    }

    private static void ValidateStandalone(OrchestratorOptions options, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(options.RunnerImage))
        {
            errors.Add("Orchestrator:RunnerImage is required.");
        }

        if (options.DockerSocketGroupId <= 0)
        {
            errors.Add("Orchestrator:DockerSocketGroupId is required (stat -c %g /var/run/docker.sock).");
        }

        if (options.Agents.Count > 0)
        {
            errors.Add("Orchestrator:Agents needs Orchestrator:Mode Coordinator.");
        }

        ValidateSlots(options.Slots, errors);
        ValidateHosts(options, errors);
    }

    /// <summary>A coordinator has no slots or Docker socket of its own: the agents bring them (ADR 0009).</summary>
    private static void ValidateCoordinator(OrchestratorOptions options, List<string> errors)
    {
        if (options.Slots.Count > 0 || options.PoolHosts.Count > 0 || !string.IsNullOrEmpty(options.Host))
        {
            errors.Add("A coordinator takes its slots from its agents: leave Orchestrator:Slots, Host and PoolHosts empty.");
        }

        ValidateAgents(options, errors);

        if (options.AgentPort is < 1 or > 65535)
        {
            errors.Add("Orchestrator:AgentPort must be a TCP port.");
        }

        if (string.IsNullOrWhiteSpace(options.AgentHost) || options.AgentHost.Any(c => char.IsWhiteSpace(c) || c is '/' or '?' or '#' or '@'))
        {
            errors.Add("Orchestrator:AgentHost must be a host name, an address, + or *.");
        }

        if (options.AgentStaleAfter < TimeSpan.FromSeconds(10) || options.AgentCommandTimeout < TimeSpan.FromSeconds(10))
        {
            errors.Add("Orchestrator:AgentStaleAfter and AgentCommandTimeout must be at least 10 seconds.");
        }
    }

    private static void ValidateAgents(OrchestratorOptions options, List<string> errors)
    {
        var agents = options.Agents;
        if (agents.Count == 0)
        {
            errors.Add("Orchestrator:Agents needs at least one agent.");
        }

        if (agents.Any(a => !PoolHosts.IsValidName(a.Name)))
        {
            errors.Add("Orchestrator:Agents names must be 1-16 lower-case letters, digits or single hyphens, starting and ending with a letter or digit.");
        }

        if (agents.Select(a => a.Name).Distinct(StringComparer.Ordinal).Count() != agents.Count)
        {
            errors.Add("Orchestrator:Agents must not repeat a host.");
        }

        if (agents.Any(a => options.EffectiveAccounts().Any(account => string.Equals(account.Owner, a.Name, StringComparison.OrdinalIgnoreCase))))
        {
            errors.Add("Orchestrator:Agents names must differ from account names.");
        }

        if (agents.Any(a => a.TokenSha256.Length != 64 || !a.TokenSha256.All(char.IsAsciiHexDigitLower))
            || agents.Select(a => a.TokenSha256).Distinct(StringComparer.Ordinal).Count() != agents.Count)
        {
            errors.Add("Every agent needs its own TokenSha256: 64 lower-case hex digits.");
        }
    }

    private static void ValidateSlots(IList<SlotOptions> slots, List<string> errors)
    {
        if (slots.Count == 0)
        {
            errors.Add("Orchestrator:Slots needs at least one slot.");
            return;
        }

        foreach (var slot in slots)
        {
            if (string.IsNullOrWhiteSpace(slot.Name) || string.IsNullOrWhiteSpace(slot.Cpuset))
            {
                errors.Add("Every slot needs a Name and a Cpuset.");
            }

            if (!ByteSize.TryParse(slot.Memory, out _))
            {
                errors.Add($"Slot '{slot.Name}' has an invalid Memory value.");
            }
        }

        if (slots.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != slots.Count)
        {
            errors.Add("Slot names must be unique.");
        }
    }
}
