using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.Coordination;
using RunnerOrchestrator.Docker;
using RunnerOrchestrator.GitHub;
using RunnerOrchestrator.Pool;
using RunnerOrchestrator.UnitTests.Support;

namespace RunnerOrchestrator.UnitTests.Coordination;

public sealed class CoordinatorTests
{
    private const string TokenA = "token-of-host-a-0123456789abcdef";
    private const string TokenB = "token-of-host-b-0123456789abcdef";
    private const string ContainerA = "aaaaaaaaaaaa1111";
    private static readonly RepositoryName Sandbox = new("thiagoluga", "runner-pool-sandbox");

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly IGitHubRunnerApi _api = Substitute.For<IGitHubRunnerApi>();
    private readonly ListLogger<PoolCycle> _cycleLogger = new();
    private readonly ListLogger<RunnerLauncher> _launcherLogger = new();
    private readonly IOptions<OrchestratorOptions> _options;
    private readonly AgentRegistry _registry;

    public CoordinatorTests()
    {
        var options = TestOptions.Orchestrator();
        options.Slots.Clear();
        options.Mode = OrchestratorMode.Coordinator;
        options.Agents.Add(new AgentOptions { Name = "host-a", TokenSha256 = Hash(TokenA) });
        options.Agents.Add(new AgentOptions { Name = "host-b", TokenSha256 = Hash(TokenB) });
        _options = TestOptions.Wrap(options);
        _registry = new AgentRegistry(_options, _time);

        _api.GetRepositoryAsync(Sandbox, Arg.Any<CancellationToken>()).Returns(new RepositoryInfo(Sandbox, true, "thiagoluga"));
        _api.ListRunIdsAsync(Sandbox, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        _api.ListRunnersAsync(Arg.Any<RepositoryName>(), Arg.Any<CancellationToken>()).Returns([]);
        _api.GenerateJitConfigAsync(Sandbox, Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new JitRunner(1, call.ArgAt<string>(1), "secret-jit"));
    }

    [Fact]
    public void Validator_AcceptsACoordinatorWithoutSlotsOrSocket()
    {
        var options = _options.Value;
        options.DockerSocketGroupId = 0;
        options.RunnerImage = string.Empty;

        new OrchestratorOptionsValidator().Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("slots")]
    [InlineData("no-agents")]
    [InlineData("bad-hash")]
    [InlineData("same-hash")]
    [InlineData("account-name")]
    public void Validator_RefusesAnUnsafeCoordinator(string problem)
    {
        var options = _options.Value;
        switch (problem)
        {
            case "slots": options.Slots.Add(new SlotOptions { Name = "slot-1", Cpuset = "0", Memory = "1g" }); break;
            case "no-agents": options.Agents.Clear(); break;
            case "bad-hash": options.Agents[0].TokenSha256 = "ABC"; break;
            case "same-hash": options.Agents[1].TokenSha256 = options.Agents[0].TokenSha256; break;
            default: options.Agents[0].Name = "thiagoluga"; break;
        }

        new OrchestratorOptionsValidator().Validate(null, options).Succeeded.Should().BeFalse();
    }

    [Fact]
    public void Validator_RefusesAgentsOnAStandaloneOrchestrator()
    {
        var options = TestOptions.Orchestrator();
        options.Agents.Add(new AgentOptions { Name = "host-a", TokenSha256 = Hash(TokenA) });

        new OrchestratorOptionsValidator().Validate(null, options).Succeeded.Should().BeFalse();
    }

    [Theory]
    [InlineData("GET", AgentEndpoint.SyncPath, "Bearer " + TokenA, 405)]
    [InlineData("POST", "/other", "Bearer " + TokenA, 404)]
    [InlineData("POST", AgentEndpoint.SyncPath, null, 401)]
    [InlineData("POST", AgentEndpoint.SyncPath, "Bearer not-a-token", 401)]
    [InlineData("POST", AgentEndpoint.SyncPath, "Basic " + TokenA, 401)]
    public async Task Endpoint_RefusesWrongRequests(string method, string path, string? authorization, int code)
    {
        using var requestBody = Body("{}");
        var (status, _, _) = await Endpoint().HandleAsync(method, path, authorization, 2, requestBody, TestContext.Current.CancellationToken);

        status.Should().Be(code);
    }

    [Fact]
    public async Task Endpoint_RefusesABodyOverTheLimit()
    {
        using var big = new MemoryStream(new byte[AgentEndpoint.MaxBodyBytes + 1]);

        var (declared, _, _) = await Endpoint().HandleAsync("POST", AgentEndpoint.SyncPath, "Bearer " + TokenA, big.Length, big, TestContext.Current.CancellationToken);
        big.Position = 0;
        var (streamed, _, _) = await Endpoint().HandleAsync("POST", AgentEndpoint.SyncPath, "Bearer " + TokenA, null, big, TestContext.Current.CancellationToken);

        declared.Should().Be(413);
        streamed.Should().Be(413);
    }

    [Fact]
    public async Task Endpoint_RefusesInvalidJson()
    {
        using var requestBody = Body("{not json");
        var (status, _, _) = await Endpoint().HandleAsync("POST", AgentEndpoint.SyncPath, "Bearer " + TokenA, null, requestBody, TestContext.Current.CancellationToken);

        status.Should().Be(400);
    }

    [Fact]
    public async Task Endpoint_AuthenticatesEachHostByItsOwnToken()
    {
        var endpoint = Endpoint();
        var report = JsonSerializer.Serialize(new AgentSyncRequest([new AgentSlot("slot-1", "0-4", "16g")], [], []), AgentJsonContext.Default.AgentSyncRequest);

        using var requestBody = Body(report);
        var (status, contentType, body) = await endpoint.HandleAsync("POST", AgentEndpoint.SyncPath, "Bearer " + TokenB, null, requestBody, TestContext.Current.CancellationToken);

        status.Should().Be(200);
        contentType.Should().StartWith("application/json");
        JsonSerializer.Deserialize(body, AgentJsonContext.Default.AgentSyncResponse)!.Commands.Should().BeEmpty();
        _registry.Freeze().Hosts.Keys.Should().Equal("host-b");
    }

    [Fact]
    public async Task Endpoint_ReportOfAnotherHostsRunner_IsRefusedWhole()
    {
        var report = JsonSerializer.Serialize(new AgentSyncRequest(
            [new AgentSlot("slot-1", "0-4", "16g")],
            [Container(ContainerA, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-1-aa", "slot-1")],
            []), AgentJsonContext.Default.AgentSyncRequest);
        var logger = new ListLogger<AgentEndpoint>();

        using var requestBody = Body(report);
        var (status, _, _) = await Endpoint(logger).HandleAsync("POST", AgentEndpoint.SyncPath, "Bearer " + TokenA, null, requestBody, TestContext.Current.CancellationToken);

        status.Should().Be(422);
        _registry.Freeze().Hosts.Should().BeEmpty();
        logger.AllText.Should().Contain("Report of agent host-a refused: container of a runner of another host");
    }

    [Fact]
    public async Task Listener_AnswersASyncOverHttpAndStopsWithTheHost()
    {
        var options = _options.Value;
        options.AgentPort = FreePort();
        // Windows (http.sys) only lets a non-administrator listen on localhost.
        options.AgentHost = OperatingSystem.IsWindows() ? "localhost" : "+";
        var logger = new ListLogger<AgentEndpoint>();
        using var endpoint = Endpoint(logger);
        var cancellation = TestContext.Current.CancellationToken;

        await endpoint.StartAsync(cancellation);
        try
        {
            (await endpoint.Listening.WaitAsync(TimeSpan.FromSeconds(10), cancellation)).Should().BeTrue();
            using var client = new HttpClient { BaseAddress = new Uri(OperatingSystem.IsWindows() ? $"http://localhost:{options.AgentPort}/" : $"http://127.0.0.1:{options.AgentPort}/") };
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(AgentEndpoint.SyncPath.TrimStart('/'), UriKind.Relative))
            {
                Content = new StringContent(JsonSerializer.Serialize(new AgentSyncRequest([new AgentSlot("slot-1", "0-4", "16g")], [], []), AgentJsonContext.Default.AgentSyncRequest), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TokenA);
            using var response = await client.SendAsync(request, cancellation);

            response.StatusCode.Should().Be(System.Net.HttpStatusCode.OK);
            response.Headers.CacheControl!.NoStore.Should().BeTrue();
            _registry.Freeze().Hosts.Keys.Should().Equal("host-a");
            logger.AllText.Should().Contain($"listening on port {options.AgentPort}");
        }
        finally
        {
            await endpoint.StopAsync(cancellation);
        }
    }

    [Fact]
    public void Sync_ContainerInASlotTheAgentDidNotDeclare_IsRefused()
    {
        var act = () => _registry.Sync("host-a", new AgentSyncRequest(
            [new AgentSlot("slot-1", "0-4", "16g")],
            [Container(ContainerA, "orch-host-a--thiagoluga-runner-pool-sandbox-slot-9-aa", "slot-9")],
            []));

        act.Should().Throw<AgentReportException>();
    }

    [Theory]
    [InlineData("bad id", "orch-host-a--x", "running")]
    [InlineData(ContainerA, "orch-host-a--x", "exploded")]
    [InlineData(ContainerA, "not-a-runner", "running")]
    public void Sync_InvalidContainer_IsRefused(string id, string name, string state)
    {
        var act = () => _registry.Sync("host-a", new AgentSyncRequest(
            [new AgentSlot("slot-1", "0-4", "16g")],
            [Container(id, name, "slot-1") with { State = state }],
            []));

        act.Should().Throw<AgentReportException>();
    }

    [Fact]
    public async Task Send_ToAHostThatNeverSynced_FailsAtOnce()
    {
        var act = () => _registry.SendAsync("host-a", Remove(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<DockerEngineException>().WithMessage("*not connected*");
    }

    [Fact]
    public async Task Send_NotPickedUpInTime_IsWithdrawnSoItNeverRunsLate()
    {
        Report("host-a");
        var sent = _registry.SendAsync("host-a", Remove(), TestContext.Current.CancellationToken);

        _time.Advance(_options.Value.AgentCommandTimeout);

        await sent.Invoking(t => t).Should().ThrowAsync<DockerEngineException>().WithMessage("*did not carry out remove*");
        Report("host-a").Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Send_AfterAHostLetACommandTimeOut_FailsAtOnceUntilItSyncsAgain()
    {
        Report("host-a");
        var first = _registry.SendAsync("host-a", Remove(), TestContext.Current.CancellationToken);
        _time.Advance(_options.Value.AgentCommandTimeout);
        await first.Invoking(t => t).Should().ThrowAsync<DockerEngineException>();

        var second = () => _registry.SendAsync("host-a", Remove(), TestContext.Current.CancellationToken);

        await second.Should().ThrowAsync<DockerEngineException>().WithMessage("*not connected*");
        Report("host-a");
        _registry.Freeze().Hosts.Keys.Should().Equal("host-a");
    }

    [Fact]
    public async Task Runtime_RemoveGoesToTheContainersHostWithItsLocalId()
    {
        Report("host-a");
        Report("host-b");
        var removing = new AgentContainerRuntime(_registry).RemoveAsync($"host-b/{ContainerA}", TestContext.Current.CancellationToken);

        Report("host-a").Commands.Should().BeEmpty();
        var command = Report("host-b").Commands.Should().ContainSingle().Subject;
        Report("host-b", results: [new AgentCommandResult(command.Id, true, null, null)]);
        await removing;

        command.Kind.Should().Be(AgentCommand.Remove);
        command.ContainerId.Should().Be(ContainerA);
    }

    [Fact]
    public async Task Send_FailedResult_ThrowsTheAgentsReason()
    {
        Report("host-a");
        var command = Remove();
        var sent = _registry.SendAsync("host-a", command, TestContext.Current.CancellationToken);
        Report("host-a").Commands.Should().ContainSingle().Which.Id.Should().Be(command.Id);

        Report("host-a", results: [new AgentCommandResult(command.Id, false, null, "no such container")]);

        await sent.Invoking(t => t).Should().ThrowAsync<DockerEngineException>().WithMessage("*no such container*");
    }

    [Fact]
    public void Freeze_DropsAHostThatWentSilent()
    {
        Report("host-a");
        _time.Advance(TimeSpan.FromSeconds(20));
        Report("host-b");
        _time.Advance(TimeSpan.FromSeconds(15));

        _registry.Freeze().Hosts.Keys.Should().Equal("host-b");
    }

    [Fact]
    public async Task Runtime_ListsEveryHostsContainersWithTheHostInIdAndSlot()
    {
        Report("host-a", [Container(ContainerA, "orch-host-a--thiagoluga-runner-pool-sandbox-slot-1-aa", "slot-1")]);
        _registry.Freeze();

        var listed = await new AgentContainerRuntime(_registry).ListByLabelAsync(ManagedLabels.ManagedFilter, TestContext.Current.CancellationToken);

        var container = listed.Should().ContainSingle().Subject;
        container.Id.Should().Be($"host-a/{ContainerA}");
        container.Labels[ManagedLabels.Slot].Should().Be("host-a/slot-1");
        container.Labels[ManagedLabels.Host].Should().Be("host-a");
        var state = await new AgentContainerRuntime(_registry).InspectAsync(container.Id, TestContext.Current.CancellationToken);
        state.Status.Should().Be("running");
    }

    [Fact]
    public async Task Cycle_LaunchesThroughTheAgentWithItsLocalSlotAndHostPrefix()
    {
        QueueJobs(1);
        Report("host-a");
        var cycle = Cycle();

        var run = cycle.RunOnceAsync(TestContext.Current.CancellationToken);
        var command = await NextCommandAsync("host-a");
        Report("host-a", results: [new AgentCommandResult(command.Id, true, "bbbbbbbbbbbb2222", null)]);
        await run;

        command.Kind.Should().Be(AgentCommand.StartRunner);
        command.Slot.Should().Be("slot-1");
        command.Name.Should().StartWith("orch-host-a--thiagoluga-runner-pool-sandbox-slot-1-");
        command.JitConfig.Should().Be("secret-jit");
        command.Labels![ManagedLabels.Slot].Should().Be("slot-1");
        command.Labels[ManagedLabels.Host].Should().Be("host-a");
        command.ToString().Should().NotContain("secret-jit");
        (_cycleLogger.AllText + _launcherLogger.AllText).Should().NotContain("secret-jit");
    }

    [Fact]
    public async Task Cycle_RunnerOfASilentHost_IsCountedButNeverDeleted()
    {
        _repositories.CurrentValue = new RepositoryListOptions { Repositories = { new RepositoryOptions { Name = "thiagoluga/runner-pool-sandbox", MaxConcurrent = 1 } } };
        QueueJobs(1);
        Report("host-a");
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([
            new SelfHostedRunner(5, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-1-aa", "online", true),
            new SelfHostedRunner(6, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-2-bb", "offline", false),
        ]);

        await Cycle().RunOnceAsync(TestContext.Current.CancellationToken);

        await _api.DidNotReceiveWithAnyArgs().DeleteRunnerAsync(default!, default, TestContext.Current.CancellationToken);
        Report("host-a").Commands.Should().BeEmpty();
    }

    [Fact]
    public async Task Cycle_NoAgentConnected_PlansNothing()
    {
        QueueJobs(2);

        await Cycle().RunOnceAsync(TestContext.Current.CancellationToken);

        await _api.DidNotReceiveWithAnyArgs().GenerateJitConfigAsync(default!, default!, default!, TestContext.Current.CancellationToken);
        _cycleLogger.AllText.Should().Contain("0/0 slots taken");
    }

    private readonly MutableOptionsMonitor<RepositoryListOptions> _repositories = TestOptions.Monitor(TestOptions.Repositories("thiagoluga/runner-pool-sandbox"));

    private PoolCycle Cycle()
    {
        var runtime = new AgentContainerRuntime(_registry);
        var topology = new AgentTopology(_registry);
        return new PoolCycle(
            new PoolBoundaries(runtime, _api, _time, new PoolStatus(), topology),
            new DemandPoller(_api, _options),
            new RepositoryGuard(_api, _options, new ListLogger<RepositoryGuard>()),
            new RunnerLauncher(_api, runtime, topology, _options, _time, _launcherLogger),
            _options,
            _repositories,
            _cycleLogger);
    }

    private async Task<AgentCommand> NextCommandAsync(string host)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (Report(host).Commands is [var command, ..])
            {
                return command;
            }

            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        throw new InvalidOperationException("The coordinator sent no command.");
    }

    private AgentSyncResponse Report(string host, IReadOnlyList<AgentContainer>? containers = null, IReadOnlyList<AgentCommandResult>? results = null) =>
        _registry.Sync(host, new AgentSyncRequest([new AgentSlot("slot-1", "0-4", "16g")], containers ?? [], results ?? []));

    private void QueueJobs(int count)
    {
        _api.ListRunIdsAsync(Sandbox, "queued", Arg.Any<CancellationToken>()).Returns([9L]);
        _api.ListJobsAsync(Sandbox, 9, Arg.Any<CancellationToken>())
            .Returns([.. Enumerable.Range(1, count).Select(i => new WorkflowJob(i, 9, "queued", ["vm-pool"], null))]);
    }

    private AgentEndpoint Endpoint(ListLogger<AgentEndpoint>? logger = null) => new(_registry, _options, logger ?? new ListLogger<AgentEndpoint>());

    private static AgentCommand Remove() => new(AgentRegistry.NewCommandId(), AgentCommand.Remove, ContainerId: ContainerA);

    private static AgentContainer Container(string id, string runnerName, string slot) => new(id, runnerName, "running",
        new Dictionary<string, string>
        {
            [ManagedLabels.Managed] = "true",
            [ManagedLabels.Repository] = "thiagoluga/runner-pool-sandbox",
            [ManagedLabels.Slot] = slot,
            [ManagedLabels.RunnerName] = runnerName,
        },
        0, null, null);

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        return ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static MemoryStream Body(string text) => new(Encoding.UTF8.GetBytes(text));

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
