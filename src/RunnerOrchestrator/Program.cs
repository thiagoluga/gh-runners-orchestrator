using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RunnerOrchestrator;
using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.Coordination;
using RunnerOrchestrator.Docker;
using RunnerOrchestrator.GitHub;
using RunnerOrchestrator.Pool;

var builder = Host.CreateApplicationBuilder(args);

// Host settings (slots, labels, image) come from one file; changing them needs a restart.
// The repository list is its own file and is reloaded on change (docs/architecture.md).
// Environment variables still win over both.
var settingsFile = builder.Configuration["SettingsFile"] ?? "orchestrator.json";
var repositoriesFile = builder.Configuration["RepositoriesFile"] ?? "repositories.json";
builder.Configuration.AddJsonFile(Path.GetFullPath(settingsFile), optional: true, reloadOnChange: false);
builder.Configuration.AddJsonFile(Path.GetFullPath(repositoriesFile), optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();

builder.Logging.AddSimpleConsole(console =>
{
    console.SingleLine = true;
    console.UseUtcTimestamp = true;
    console.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ ";
});

builder.Services.AddOptions<OrchestratorOptions>()
    .Bind(builder.Configuration.GetSection(OrchestratorOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<OrchestratorOptions>, OrchestratorOptionsValidator>();
builder.Services.AddOptions<RepositoryListOptions>().Bind(builder.Configuration);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => GitHubHttp.CreateClient(sp.GetRequiredService<IOptions<OrchestratorOptions>>().Value.EffectiveApps().First().ApiBaseUrl));
builder.Services.AddSingleton<IGitHubRunnerApi, InstallationRouter>();
// The mode is read before the options are validated; the validator then checks the rest.
var mode = builder.Configuration.GetValue($"{OrchestratorOptions.SectionName}:{nameof(OrchestratorOptions.Mode)}", OrchestratorMode.Standalone);
if (mode == OrchestratorMode.Coordinator)
{
    // No Docker socket: every container operation is a command to an agent (ADR 0009).
    builder.Services.AddSingleton<AgentRegistry>();
    builder.Services.AddSingleton<IContainerRuntime, AgentContainerRuntime>();
    builder.Services.AddSingleton<IPoolTopology, AgentTopology>();
    builder.Services.AddHostedService<AgentEndpoint>();
}
else
{
    builder.Services.AddSingleton<IContainerRuntime>(sp => DockerEngineClient.ForSocket(sp.GetRequiredService<IOptions<OrchestratorOptions>>().Value.DockerSocket));
    builder.Services.AddSingleton<IPoolTopology>(sp => new PoolHosts(sp.GetRequiredService<IOptions<OrchestratorOptions>>()));
}

builder.Services.AddSingleton<PoolBoundaries>();
builder.Services.AddSingleton<DemandPoller>();
builder.Services.AddSingleton<RepositoryGuard>();
builder.Services.AddSingleton<RunnerLauncher>();
builder.Services.AddSingleton<PoolStatus>();
builder.Services.AddSingleton<PoolCycle>();
builder.Services.AddHostedService<OrchestratorWorker>();
builder.Services.AddHostedService<RunnerVersionWatch>();
builder.Services.AddHostedService<StatusEndpoint>();

await builder.Build().RunAsync().ConfigureAwait(false);
