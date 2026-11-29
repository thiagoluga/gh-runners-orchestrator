using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using RunnerOrchestrator.Configuration;
using RunnerOrchestrator.Docker;
using RunnerOrchestrator.GitHub;
using RunnerOrchestrator.Pool;
using RunnerOrchestrator.UnitTests.Support;

namespace RunnerOrchestrator.UnitTests.Pool;

public sealed class PoolCycleTests
{
    private static readonly RepositoryName Sandbox = new("thiagoluga", "runner-pool-sandbox");
    private readonly IGitHubRunnerApi _api = Substitute.For<IGitHubRunnerApi>();
    private readonly IContainerRuntime _runtime = Substitute.For<IContainerRuntime>();
    private readonly ListLogger<PoolCycle> _logger = new();

    private PoolStatus Status { get; } = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly MutableOptionsMonitor<RepositoryListOptions> _repositories = TestOptions.Monitor(TestOptions.Repositories("thiagoluga/runner-pool-sandbox"));

    public PoolCycleTests()
    {
        _api.GetRepositoryAsync(Sandbox, Arg.Any<CancellationToken>()).Returns(new RepositoryInfo(Sandbox, true, "thiagoluga"));
        _api.ListRunIdsAsync(Sandbox, Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns([]);
        _api.GenerateJitConfigAsync(Sandbox, Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => new JitRunner(1, call.ArgAt<string>(1), "jit"));
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([]);
        _runtime.CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>()).Returns("new");
        _api.ListRunnersAsync(Arg.Any<RepositoryName>(), Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    public async Task RunOnce_ExitedContainer_IsInspectedAndRemovedWithItsExitCode()
    {
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", true)]);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "exited", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns(new ContainerState(
            "exited", 0, new DateTimeOffset(2026, 11, 15, 12, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 11, 15, 12, 3, 0, TimeSpan.Zero)));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        await _api.Received(1).DeleteRunnerAsync(Sandbox, 7, Arg.Any<CancellationToken>());
        _logger.AllText.Should().Contain("finished with exit code 0 after 00:03:00");
    }

    [Fact]
    public async Task RunOnce_FinishedContainerVanishesBeforeInspect_LogsAndStillLaunches()
    {
        QueueJobs(1);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "exited", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns<ContainerState>(_ => throw new DockerEngineException("Docker answered 404"));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        _logger.AllText.Should().Contain("not fully removed");
        await _runtime.Received(1).CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_LaunchTimesOut_DoesNotStopTheCycle()
    {
        QueueJobs(2);
        _runtime.CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>()).Returns<string>(_ => throw new TaskCanceledException("timeout"));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(2).CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>());
        await _api.Received(2).DeleteRunnerAsync(Sandbox, 1, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_TwoQueuedJobs_LaunchesOneRunnerPerFreeSlot()
    {
        QueueJobs(3);

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(2).CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>());
        _logger.AllText.Should().Contain("2/2 slots taken").And.Contain("thiagoluga/runner-pool-sandbox=3q/0w");
        var status = Status.Snapshot();
        status.Slots.Should().Be(2);
        status.BusySlots.Should().Be(2);
        status.RunnersLaunched.Should().Be(2);
        status.Demand.Should().ContainSingle().Which.QueuedJobs.Should().Be(3);
    }

    [Fact]
    public async Task RunOnce_RunnerWaitingForTheOnlyJob_LaunchesNothing()
    {
        QueueJobs(1);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(1, "orch-c1", "online", false)]);

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RunOnce_BusyRunnerAndOneMoreJob_LaunchesInTheOtherSlot()
    {
        QueueJobs(1);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(1, "orch-c1", "online", true)]);

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).CreateAsync(Arg.Is<ContainerSpec>(s => s.Cpuset == "5-9"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_RateLimitLow_SkipsDemandButStillRemovesFinishedContainers()
    {
        _api.RateLimit.Returns(new RateLimitStatus(5000, 100, DateTimeOffset.UnixEpoch));
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "dead", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns(new ContainerState("dead", 137, null, null));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        await _api.DidNotReceiveWithAnyArgs().ListRunIdsAsync(default, default!, TestContext.Current.CancellationToken);
        _logger.AllText.Should().Contain("Rate limit low");
        Status.Snapshot().RateLimited.Should().BeTrue();
        Status.Snapshot().RunnersFinished.Should().Be(1);
        Status.Snapshot().BusySlots.Should().Be(0);
        Status.Snapshot().Slots.Should().Be(2);
    }

    [Fact]
    public async Task RunOnce_LaunchFails_DoesNotStopTheCycle()
    {
        QueueJobs(1);
        _runtime.CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>()).Returns<string>(_ => throw new DockerEngineException("no space"));

        var act = () => Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
        Status.Snapshot().LaunchFailures.Should().Be(1);
        Status.Snapshot().RunnersLaunched.Should().Be(0);
    }

    [Fact]
    public async Task RunOnce_ContainerStuckInCreated_IsRemovedAndFreesItsSlot()
    {
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", true)]);
        QueueJobs(1);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "created", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns(new ContainerState("created", 0, null, null));
        _time.Advance(TimeSpan.FromMinutes(3));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        await _api.Received(1).DeleteRunnerAsync(Sandbox, 7, Arg.Any<CancellationToken>());
        await _runtime.Received(1).CreateAsync(Arg.Is<ContainerSpec>(s => s.Cpuset == "0-4"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_ContainerJustCreated_KeepsItsSlot()
    {
        QueueJobs(1);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "created", "slot-1")]);
        _time.Advance(TimeSpan.FromSeconds(30));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().RemoveAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task RunOnce_RunnerIdlePastTimeout_DeletesRunnerThenRemovesContainer()
    {
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", false)]);
        _time.Advance(TimeSpan.FromMinutes(11));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        Received.InOrder(() =>
        {
            _api.DeleteRunnerAsync(Sandbox, 7, Arg.Any<CancellationToken>());
            _runtime.RemoveAsync("c1", Arg.Any<CancellationToken>());
        });
        _logger.AllText.Should().Contain("picked no job before the idle timeout");
    }

    [Fact]
    public async Task RunOnce_IdleRunnerPicksJobBeforeDelete_KeepsContainer()
    {
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", false)]);
        _api.DeleteRunnerAsync(Sandbox, 7, Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new GitHubApiException(System.Net.HttpStatusCode.UnprocessableEntity, "DELETE", "/x", "Runner is still running a job"));
        _time.Advance(TimeSpan.FromMinutes(11));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().RemoveAsync(default!, TestContext.Current.CancellationToken);
        _logger.AllText.Should().Contain("422");
    }

    [Fact]
    public async Task RunOnce_RunnerMissingTwoCyclesInARow_RemovesContainer()
    {
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _time.Advance(TimeSpan.FromMinutes(3));
        var cycle = Create();

        await cycle.RunOnceAsync(TestContext.Current.CancellationToken);
        await _runtime.DidNotReceiveWithAnyArgs().RemoveAsync(default!, TestContext.Current.CancellationToken);
        await cycle.RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        _logger.AllText.Should().Contain("had no runner on GitHub for two cycles");
    }

    [Fact]
    public async Task RunOnce_OfflineOrchRunnerWithoutContainer_IsDeleted()
    {
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([
            new SelfHostedRunner(30, "orch-gone", "offline", false),
            new SelfHostedRunner(31, "vm-dev-1", "offline", false),
        ]);

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _api.Received(1).DeleteRunnerAsync(Sandbox, 30, Arg.Any<CancellationToken>());
        await _api.DidNotReceive().DeleteRunnerAsync(Sandbox, 31, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_RepositoryRemovedFromList_StopsLaunchingButStillCleansUp()
    {
        QueueJobs(2);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "running", "slot-1")]);
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", false)]);
        _repositories.CurrentValue = TestOptions.Repositories();
        _time.Advance(TimeSpan.FromMinutes(11));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RunOnce_KilledRunnerStillBusyOnGitHub_LeavesRegistrationToTheSweep()
    {
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(7, "orch-c1", "online", true)]);
        _runtime.ListByLabelAsync("orchestrator.managed=true", Arg.Any<CancellationToken>()).Returns([Container("c1", "exited", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns(new ContainerState("exited", 137, null, null));
        _api.DeleteRunnerAsync(Sandbox, 7, Arg.Any<CancellationToken>()).Returns<Task>(_ => throw new GitHubApiException(System.Net.HttpStatusCode.UnprocessableEntity, "DELETE", "/x", "currently running a job"));

        await Create().RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        _logger.AllText.Should().Contain("the orphan sweep deletes it once GitHub releases it").And.NotContain("not fully removed");
    }

    [Fact]
    public async Task RunOnce_ManagedContainerWithoutKnownSlot_RefusesNewLaunches()
    {
        QueueJobs(2);
        _runtime.ListByLabelAsync(ManagedLabels.ManagedFilter, Arg.Any<CancellationToken>())
            .Returns([new ContainerSummary("ambiguous", "unknown", "running", new Dictionary<string, string>())]);
        await Create().RunOnceAsync(TestContext.Current.CancellationToken);
        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
        _logger.AllText.Should().Contain("no configured slot");
        Status.Snapshot().Blocked.Should().BeTrue();
        Status.Snapshot().BusySlots.Should().Be(1);
        Status.Snapshot().Demand.Should().ContainSingle().Which.QueuedJobs.Should().Be(2);
    }

    [Fact]
    public async Task RunOnce_FinishedContainerWithInconsistentRunnerId_DoesNotDeleteAnotherRegistration()
    {
        _runtime.ListByLabelAsync(ManagedLabels.ManagedFilter, Arg.Any<CancellationToken>()).Returns([Container("c1", "exited", "slot-1")]);
        _runtime.InspectAsync("c1", Arg.Any<CancellationToken>()).Returns(new ContainerState("exited", 0, null, null));
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(8, "orch-c1", "online", true)]);
        await Create().RunOnceAsync(TestContext.Current.CancellationToken);
        await _runtime.Received(1).RemoveAsync("c1", Arg.Any<CancellationToken>());
        await _api.DidNotReceiveWithAnyArgs().DeleteRunnerAsync(default, default, TestContext.Current.CancellationToken);
    }

    private void QueueJobs(int count)
    {
        _api.ListRunIdsAsync(Sandbox, "queued", Arg.Any<CancellationToken>()).Returns([9L]);
        _api.ListJobsAsync(Sandbox, 9, Arg.Any<CancellationToken>())
            .Returns([.. Enumerable.Range(1, count).Select(i => new WorkflowJob(i, 9, "queued", ["vm-pool"], null))]);
    }

    [Fact]
    public async Task MultiHost_LaunchesOnlyForJobsThisHostOwns()
    {
        QueueJobsAt([10, 11], _time.GetUtcNow());

        await Create(MultiHost()).RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).CreateAsync(Arg.Is<ContainerSpec>(s => s.Name.StartsWith("orch-host-a--thiagoluga-", StringComparison.Ordinal)
            && s.Labels["orchestrator.host"] == "host-a"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MultiHost_TakesOverAnotherHostsJobOnlyAfterSeeingItQueuedForTheDelay()
    {
        // GitHub's creation time is the run's: a job released by `needs` looks old at once.
        QueueJobsAt([11], _time.GetUtcNow() - TimeSpan.FromMinutes(6));
        var cycle = Create(MultiHost());

        await cycle.RunOnceAsync(TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromSeconds(40));
        await cycle.RunOnceAsync(TestContext.Current.CancellationToken);
        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);

        _time.Advance(TimeSpan.FromSeconds(20));
        await cycle.RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.Received(1).CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MultiHost_AnotherHostsJobStillYoung_IsLeftToIt()
    {
        QueueJobsAt([11], _time.GetUtcNow() - TimeSpan.FromSeconds(30));

        await Create(MultiHost()).RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MultiHost_OnlineIdleRunnerOfAnotherHost_CoversTheOldestJob()
    {
        QueueJobsAt([10], _time.GetUtcNow() - TimeSpan.FromMinutes(5));
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(5, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-1-aa", "online", false)]);

        await Create(MultiHost()).RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MultiHost_MaxConcurrentCountsOnlineRunnersOfOtherHosts()
    {
        _repositories.CurrentValue = new RepositoryListOptions { Repositories = { new RepositoryOptions { Name = "thiagoluga/runner-pool-sandbox", MaxConcurrent = 1 } } };
        QueueJobsAt([10], _time.GetUtcNow());
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([new SelfHostedRunner(5, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-1-aa", "online", true)]);

        await Create(MultiHost()).RunOnceAsync(TestContext.Current.CancellationToken);

        await _runtime.DidNotReceiveWithAnyArgs().CreateAsync(default!, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MultiHost_OfflineRunnerOfAnotherHost_IsNeitherDeletedNorCounted()
    {
        _repositories.CurrentValue = new RepositoryListOptions { Repositories = { new RepositoryOptions { Name = "thiagoluga/runner-pool-sandbox", MaxConcurrent = 1 } } };
        QueueJobsAt([10], _time.GetUtcNow());
        _api.ListRunnersAsync(Sandbox, Arg.Any<CancellationToken>()).Returns([
            new SelfHostedRunner(5, "orch-host-b--thiagoluga-runner-pool-sandbox-slot-1-aa", "offline", false),
            new SelfHostedRunner(6, "orch-host-a--thiagoluga-runner-pool-sandbox-slot-1-bb", "offline", false),
        ]);

        await Create(MultiHost()).RunOnceAsync(TestContext.Current.CancellationToken);

        await _api.DidNotReceive().DeleteRunnerAsync(Sandbox, 5, Arg.Any<CancellationToken>());
        await _api.Received(1).DeleteRunnerAsync(Sandbox, 6, Arg.Any<CancellationToken>());
        await _runtime.Received(1).CreateAsync(Arg.Any<ContainerSpec>(), Arg.Any<CancellationToken>());
    }

    private static OrchestratorOptions MultiHost()
    {
        var options = TestOptions.Orchestrator();
        options.Host = "host-a";
        options.PoolHosts.Add("host-a");
        options.PoolHosts.Add("host-b");
        return options;
    }

    private void QueueJobsAt(long[] ids, DateTimeOffset queuedAt)
    {
        _api.ListRunIdsAsync(Sandbox, "queued", Arg.Any<CancellationToken>()).Returns([9L]);
        _api.ListJobsAsync(Sandbox, 9, Arg.Any<CancellationToken>())
            .Returns([.. ids.Select(id => new WorkflowJob(id, 9, "queued", ["vm-pool"], queuedAt))]);
    }

    private static ContainerSummary Container(string id, string state, string slot) => new(id, $"orch-{id}", state, new Dictionary<string, string>
    {
        ["orchestrator.managed"] = "true",
        ["orchestrator.repo"] = "thiagoluga/runner-pool-sandbox",
        ["orchestrator.slot"] = slot,
        ["orchestrator.runner-name"] = $"orch-{id}",
        ["orchestrator.runner-id"] = "7",
        ["orchestrator.created-at"] = "2026-11-15T12:00:00.0000000+00:00",
    });

    private PoolCycle Create(OrchestratorOptions? settings = null)
    {
        var options = TestOptions.Wrap(settings ?? TestOptions.Orchestrator());
        return Create(options, _runtime, new PoolHosts(options));
    }

    private PoolCycle Create(IOptions<OrchestratorOptions> options, IContainerRuntime runtime, IPoolTopology topology)
    {
        var time = _time;
        return new PoolCycle(
            new PoolBoundaries(runtime, _api, time, Status),
            new DemandPoller(_api, options),
            new RepositoryGuard(_api, options, new ListLogger<RepositoryGuard>()),
            new RunnerLauncher(_api, runtime, topology, options, time, new ListLogger<RunnerLauncher>()),
            topology,
            options,
            _repositories,
            _logger);
    }
}
