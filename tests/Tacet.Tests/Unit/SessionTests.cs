using System.Text.Json;
using System.Text.RegularExpressions;
using Tacet.Internal;
using Xunit;

namespace Tacet.Tests.Unit;

/// <summary>
/// The session lifecycle against an in-memory backend: results, partial failures,
/// dead workers, timeouts, cancellation, cleanup, quota, cost and console output.
/// Seven items over three workers make chunks of 3, 2 and 2 items.
/// </summary>
public sealed class SessionTests
{
    private static readonly List<int> Items = Enumerable.Range(1, 7).ToList();
    private static readonly List<int> Squares = Items.Select(x => x * x).ToList();

    /// <summary>A regression that hangs a session fails the test instead of the whole run.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    private static Task<List<int>> Run(TestEnv t, MapOptions? opts = null, CancellationToken ct = default) =>
        Session.RunAsync<int, int>(Items, "square", opts, ct, t.Env).WaitAsync(Limit);

    private static Task<List<TacetResult<int>>> RunTolerant(TestEnv t, MapOptions? opts = null) =>
        Session.RunTolerantAsync<int, int>(Items, "square", opts, default, t.Env).WaitAsync(Limit);

    private static IAsyncEnumerable<int> Stream(TestEnv t, MapOptions? opts = null) =>
        Session.StreamAsync<int, int>(Items, "square", opts, new CancellationTokenSource(Limit).Token, t.Env);

    private static JsonElement Manifest(TestEnv t) =>
        JsonDocument.Parse(t.Backend.Objects[Protocol.ManifestKey(t.Backend.SessionId!)]).RootElement;

    private static string Arn(int i) => $"arn:aws:ecs:us-east-1:123:task/burst-cluster/task-{i:0000}";

    // -------------------------------------------------------------------------
    // Success path (#15, #16)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_ReturnsResultsInInputOrder()
    {
        var t = new TestEnv();
        Assert.Equal(Squares, await Run(t));
    }

    [Fact]
    public async Task Run_ManifestGoesInitializingRunningComplete()
    {
        var t = new TestEnv();
        await Run(t);

        Assert.Equal(new[] { "initializing", "running", "complete" }, t.Backend.ManifestStatuses);
        var m = Manifest(t);
        Assert.Equal("complete", m.GetProperty("status").GetString());
        Assert.Equal(3, m.GetProperty("tasks_complete").GetInt32());
        Assert.Equal(0, m.GetProperty("tasks_failed").GetInt32());
        Assert.Equal(3, m.GetProperty("workers_actual").GetInt32());
        Assert.Equal(7, m.GetProperty("task_count").GetInt32());
        Assert.Equal(0, m.GetProperty("workers_active").GetInt32());
        Assert.True(m.TryGetProperty("updated_at", out _));
        Assert.True(m.GetProperty("elapsed_seconds").GetDouble() >= 0);
    }

    [Fact]
    public async Task Run_CleansUpBeforeReturning()
    {
        var t = new TestEnv();
        await Run(t);

        // Awaited, not fire-and-forget: nothing is left when the call returns.
        Assert.Empty(t.Backend.TaskFiles());
        Assert.True(t.Backend.Objects.ContainsKey(Protocol.ManifestKey(t.Backend.SessionId!)));
        Assert.Single(t.Backend.Deregistered);
        Assert.Empty(t.Backend.Stopped);
        Assert.True(t.Backend.Disposed);
    }

    [Fact]
    public async Task Run_TaskDefinitionCarriesBurstLang()
    {
        var t = new TestEnv();
        await Run(t);

        var spec = Assert.Single(t.Backend.Registered);
        Assert.Equal("csharp", spec.Environment["BURST_LANG"]);
        Assert.Equal("1", spec.Environment["BURST_WORKER"]);
        Assert.Equal(t.Backend.SessionId, spec.Environment["BURST_SESSION_ID"]);
        Assert.Equal($"burst-{t.Backend.SessionId}", spec.Family);
    }

    [Fact]
    public async Task Run_PrintsTheContractLinesInOrder()
    {
        var t = new TestEnv();
        await Run(t);

        var lines = t.Lines();
        Assert.Equal("🚀 Starting burst cluster with 3 workers", lines[0]);
        Assert.Equal("💰 Estimated cost: ~$0.15/hour", lines[1]);
        Assert.Equal("📊 Processing 7 items with 3 workers", lines[2]);
        Assert.Equal("📦 Created 3 chunks (avg 2 items per chunk)", lines[3]);
        Assert.Equal("🚀 Submitting tasks...", lines[4]);
        Assert.Equal("✓ Submitted 3 tasks", lines[5]);
        Assert.Matches(@"^⏳ Progress: 3/3 tasks \(\d+\.\ds elapsed\)$", lines[6]);
        Assert.Matches(@"^✓ Completed in \d+\.\ds$", lines[7]);
        Assert.Equal("💰 Actual cost: $0.00", lines[8]);
        Assert.Equal(9, lines.Length);
        Assert.DoesNotContain(lines, l => l.StartsWith("tacet: cost alert", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_CostAlertUsesTheContractLine()
    {
        var t = new TestEnv();
        await Run(t, new MapOptions { CostAlertUsd = 0.10 });
        Assert.Contains("⚠ Estimated cost exceeds alert threshold of $0.10", t.Lines());
    }

    // -------------------------------------------------------------------------
    // Partial failures (#12, #15)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_ItemFailure_ThrowsPartialAfterCleanup()
    {
        var t = new TestEnv();
        t.Backend.Function = x => x == 5 ? throw new InvalidOperationException("bad item 5") : x * x;

        var ex = await Assert.ThrowsAsync<TacetPartialException>(() => Run(t));
        Assert.Equal(1, ex.FailedCount);
        Assert.Equal(6, ex.SuccessCount);
        Assert.Equal("bad item 5", ex.Errors[4]);
        Assert.Null(ex.Results[4]);
        Assert.Equal(36, ex.Results[5]!.Value.GetInt32());

        // Cleanup ran even though items failed.
        Assert.Empty(t.Backend.TaskFiles());
        Assert.Single(t.Backend.Deregistered);
        Assert.Equal("complete", t.Backend.ManifestStatuses[^1]);
        Assert.Equal(1, Manifest(t).GetProperty("tasks_failed").GetInt32());
    }

    [Fact]
    public async Task Run_WholeTaskFailure_EachItemCarriesTheErrorFile()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 1 ? WorkerBehavior.FailWhole : WorkerBehavior.Complete;

        var ex = await Assert.ThrowsAsync<TacetPartialException>(() => Run(t));
        Assert.Equal(2, ex.FailedCount);
        // Chunk 1 holds items 3 and 4.
        Assert.Equal("function 'square' not registered in this worker binary", ex.Errors[3]);
        Assert.Equal("function 'square' not registered in this worker binary", ex.Errors[4]);
        Assert.Null(ex.Errors[2]);
        Assert.Null(ex.Errors[5]);
    }

    // -------------------------------------------------------------------------
    // Dead workers (#12)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_StoppedWorker_FailsItsChunkWithTheEcsReason()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 2 ? WorkerBehavior.Die : WorkerBehavior.Complete;

        var ex = await Assert.ThrowsAsync<TacetPartialException>(() => Run(t));
        const string reason = "ECS task stopped: OutOfMemoryError: Container killed due to memory usage (exit 137)";
        Assert.Equal(reason, ex.Errors[5]);
        Assert.Equal(reason, ex.Errors[6]);
        Assert.Equal(2, ex.FailedCount);

        // The client wrote .error and failed on the worker's behalf.
        var sid = t.Backend.SessionId!;
        Assert.Contains($"PutObject {Protocol.ErrorKey(sid, 2)}", t.Backend.Calls);
        Assert.Contains($"PutObject {Protocol.StatusKey(sid, 2)}", t.Backend.Calls);
    }

    [Fact]
    public async Task RunTolerant_StoppedWorker_GivesPerItemErrors()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 0 ? WorkerBehavior.Die : WorkerBehavior.Complete;

        var r = await RunTolerant(t);
        Assert.Equal(7, r.Count);
        Assert.All(r.Take(3), x => Assert.StartsWith("ECS task stopped: ", x.Error));
        Assert.All(r.Skip(3), x => Assert.True(x.IsSuccess));
        Assert.Equal(Squares.Skip(3), r.Skip(3).Select(x => x.Value));
    }

    [Fact]
    public async Task Run_LivenessUnavailable_WarnsOnce()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 1 ? WorkerBehavior.Hang : WorkerBehavior.Complete;
        t.Backend.DescribeTasksFailure = new InvalidOperationException("AccessDenied: ecs:DescribeTasks");

        await Assert.ThrowsAsync<TacetTimeoutException>(
            () => Run(t, new MapOptions { Timeout = TimeSpan.FromMilliseconds(500) }));
        var warnings = t.Lines().Where(l => l.StartsWith("⚠ Cannot check ECS task state", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.Contains("AccessDenied", warnings[0]);
        Assert.True(t.Backend.Calls.Count(c => c.StartsWith("DescribeTasks", StringComparison.Ordinal)) > 1);
    }

    // -------------------------------------------------------------------------
    // Timeout and cancellation (#12, #15)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_Timeout_ThrowsTimeoutAndStopsUnfinishedTasks()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 1 ? WorkerBehavior.Hang : WorkerBehavior.Complete;

        var ex = await Assert.ThrowsAsync<TacetTimeoutException>(
            () => Run(t, new MapOptions { Timeout = TimeSpan.FromMilliseconds(500) }));
        Assert.Equal(t.Backend.SessionId, ex.SessionId);
        Assert.Equal(1, ex.TimeoutSeconds);
        Assert.Equal(3, ex.Status.TasksTotal);
        Assert.Equal(2, ex.Status.TasksComplete);
        Assert.Equal(1, ex.Status.WorkersActive);
        Assert.Equal("running", ex.Status.Status);

        Assert.Equal(new[] { Arn(1) }, t.Backend.Stopped);
        Assert.Single(t.Backend.Deregistered);
        Assert.Equal("failed", t.Backend.ManifestStatuses[^1]);
        // Files are kept for inspection.
        Assert.NotEmpty(t.Backend.TaskFiles());
    }

    [Fact]
    public async Task Run_Cancelled_StopsTasksAndThrowsOperationCanceled()
    {
        var t = new TestEnv();
        t.Backend.Behavior = _ => WorkerBehavior.Hang;
        using var cts = new CancellationTokenSource();
        // Cancel once every task is running: at the first liveness check.
        t.Backend.OnCall = c => { if (c.StartsWith("DescribeTasks", StringComparison.Ordinal)) cts.Cancel(); };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(t, ct: cts.Token));
        Assert.Equal(new[] { Arn(0), Arn(1), Arn(2) }, t.Backend.Stopped.OrderBy(a => a));
        Assert.Single(t.Backend.Deregistered);
        Assert.Equal("failed", t.Backend.ManifestStatuses[^1]);
    }

    [Fact]
    public async Task Run_LaunchFailure_StopsLaunchedTasks()
    {
        var t = new TestEnv();
        t.Backend.Behavior = _ => WorkerBehavior.Hang;
        t.Backend.FailLaunch.Add(1);

        var ex = await Assert.ThrowsAsync<TacetSetupException>(() => Run(t));
        Assert.Equal("launch worker", ex.Step);
        var launched = t.Backend.Tasks.Keys.OrderBy(a => a).ToList();
        Assert.NotEmpty(launched);
        Assert.Equal(launched, t.Backend.Stopped.OrderBy(a => a));
        Assert.Single(t.Backend.Deregistered);
        Assert.Equal("failed", t.Backend.ManifestStatuses[^1]);
    }

    [Fact]
    public async Task Run_NonPositiveTimeout_IsRejected()
    {
        var t = new TestEnv();
        var ex = await Assert.ThrowsAsync<TacetSetupException>(
            () => Run(t, new MapOptions { Timeout = TimeSpan.Zero }));
        Assert.Equal("resolve options", ex.Step);
        Assert.Equal(0, t.BackendsCreated);
    }

    // -------------------------------------------------------------------------
    // Quota (#13)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_QuotaShort_UsesFewerWorkersAndWarns()
    {
        var t = new TestEnv();
        t.Backend.QuotaVcpu = 2;

        Assert.Equal(Squares, await Run(t));
        var lines = t.Lines();
        Assert.Equal("⚠ Requested 3 workers (3 vCPUs) but quota allows 2 workers (2 vCPUs)", lines[0]);
        Assert.Equal("⚠ Using 2 workers instead. Request quota increase: https://console.aws.amazon.com/servicequotas/", lines[1]);
        Assert.Equal("🚀 Starting burst cluster with 2 workers", lines[2]);
        Assert.Equal(2, t.Backend.Calls.Count(c => c.StartsWith("RunTask", StringComparison.Ordinal)));
        Assert.Equal(2, Manifest(t).GetProperty("workers_actual").GetInt32());
        Assert.Equal(3, Manifest(t).GetProperty("workers_requested").GetInt32());
    }

    [Fact]
    public async Task Run_QuotaFitsNone_ThrowsBeforeAnyUploadOrLaunch()
    {
        var t = new TestEnv();
        t.Backend.QuotaVcpu = 1;

        var ex = await Assert.ThrowsAsync<TacetQuotaException>(() => Run(t, new MapOptions { Cpu = 2 }));
        Assert.Equal(3, ex.RequestedWorkers);
        Assert.Equal(0, ex.ActualWorkers);
        Assert.Equal(Quota.OnDemandName, ex.QuotaName);
        Assert.Equal(1, ex.QuotaValue);
        Assert.DoesNotContain(t.Backend.Calls, c => c.StartsWith("PutObject", StringComparison.Ordinal));
        Assert.DoesNotContain(t.Backend.Calls, c => c.StartsWith("RunTask", StringComparison.Ordinal));
        Assert.DoesNotContain(t.Backend.Calls, c => c.StartsWith("RegisterTaskDefinition", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_ConfiguredQuota_SkipsTheQuotaApi()
    {
        var t = new TestEnv();
        t.Config.FargateQuotaVcpu = 2;

        Assert.Equal(Squares, await Run(t));
        Assert.DoesNotContain(t.Backend.Calls, c => c.StartsWith("GetServiceQuota", StringComparison.Ordinal));
        Assert.Equal(2, t.Backend.Calls.Count(c => c.StartsWith("RunTask", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Run_UnknownQuota_UsesAllWorkers()
    {
        var t = new TestEnv();
        t.Backend.QuotaVcpu = null; // the quota API throws

        Assert.Equal(Squares, await Run(t));
        Assert.Equal(3, t.Backend.Calls.Count(c => c.StartsWith("RunTask", StringComparison.Ordinal)));
        Assert.DoesNotContain(t.Lines(), l => l.StartsWith("⚠", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Run_Spot_ReadsTheSpotQuota()
    {
        var t = new TestEnv();
        t.Backend.QuotaVcpu = 100;

        await Run(t, new MapOptions { Spot = true });
        Assert.Contains($"GetServiceQuota {Quota.SpotCode}", t.Backend.Calls);
        Assert.DoesNotContain($"GetServiceQuota {Quota.OnDemandCode}", t.Backend.Calls);
    }

    [Theory]
    [InlineData(10, 1, 0.0, 10)]
    [InlineData(10, 2, 8.0, 4)]
    [InlineData(10, 4, 40.0, 10)]
    [InlineData(10, 4, 7.5, 1)]
    public void WorkersWithinQuota_CapsAtWhatFits(int requested, int cpu, double quota, int expected)
    {
        Assert.Equal(expected, Quota.WorkersWithinQuota(requested, cpu, "q", quota));
    }

    // -------------------------------------------------------------------------
    // Cost limit, empty input and validation (#25)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task Run_CostLimit_ThrowsBeforeAnyAwsClientExists()
    {
        var t = new TestEnv();
        await Assert.ThrowsAsync<TacetCostLimitException>(() => Run(t, new MapOptions { MaxCostUsd = 0.01 }));
        Assert.Equal(0, t.BackendsCreated);
    }

    [Fact]
    public async Task EmptyInput_ReturnsEmptyWithoutReadingTheConfig()
    {
        var t = new TestEnv();
        Assert.Empty(await Session.RunAsync<int, int>(new List<int>(), "square", null, default, t.Env));
        Assert.Empty(await Session.RunTolerantAsync<int, int>(new List<int>(), "square", null, default, t.Env));
        await foreach (var _ in Session.StreamAsync<int, int>(new List<int>(), "square", null, default, t.Env))
            Assert.Fail("no results expected");
        Assert.Equal(0, t.ConfigLoads);
        Assert.Equal(0, t.BackendsCreated);
    }

    [Fact]
    public async Task ZeroWorkers_ThrowsSetupExceptionBeforeAnyAwsCall()
    {
        var t = new TestEnv();
        var ex = await Assert.ThrowsAsync<TacetSetupException>(() => Run(t, new MapOptions { Workers = 0 }));
        Assert.Equal("resolve options", ex.Step);
        Assert.Contains("MapOptions.Workers", ex.Cause);
        Assert.Equal(0, t.BackendsCreated);
    }

    [Fact]
    public async Task ZeroDefaultMemory_NamesTheConfigKey()
    {
        var t = new TestEnv();
        t.Config.DefaultMemoryGb = 0;
        var ex = await Assert.ThrowsAsync<TacetSetupException>(() => Run(t));
        Assert.Contains("default_memory_gb", ex.Cause);
    }

    // -------------------------------------------------------------------------
    // Streaming (#14)
    // -------------------------------------------------------------------------

    private static async Task<List<int>> Drain(IAsyncEnumerable<int> stream)
    {
        var values = new List<int>();
        await foreach (var v in stream)
            values.Add(v);
        return values;
    }

    [Fact]
    public async Task Stream_YieldsEveryResultAndCleansUp()
    {
        var t = new TestEnv();
        var values = await Drain(Stream(t));

        Assert.Equal(Squares.OrderBy(x => x), values.OrderBy(x => x));
        Assert.Equal("complete", t.Backend.ManifestStatuses[^1]);
        Assert.Empty(t.Backend.TaskFiles());
        Assert.Single(t.Backend.Deregistered);
    }

    [Fact]
    public async Task Stream_ItemFailure_YieldsSuccessesThenThrowsPartial()
    {
        var t = new TestEnv();
        t.Backend.Function = x => x == 5 ? throw new InvalidOperationException("bad item 5") : x * x;

        var values = new List<int>();
        var ex = await Assert.ThrowsAsync<TacetPartialException>(async () =>
        {
            await foreach (var v in Stream(t))
                values.Add(v);
        });
        Assert.Equal(6, values.Count);
        Assert.DoesNotContain(25, values);
        Assert.Equal("bad item 5", ex.Errors[4]);
        Assert.Equal(1, ex.FailedCount);
        Assert.Empty(t.Backend.TaskFiles());
    }

    [Fact]
    public async Task Stream_FailedChunk_IsReportedNotDropped()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 2 ? WorkerBehavior.Die : WorkerBehavior.Complete;

        var ex = await Assert.ThrowsAsync<TacetPartialException>(
            () => Drain(Stream(t)));
        Assert.Equal(2, ex.FailedCount);
        Assert.StartsWith("ECS task stopped: ", ex.Errors[6]);
    }

    [Fact]
    public async Task Stream_CostLimit_ThrowsBeforeAnyAwsClientExists()
    {
        var t = new TestEnv();
        await Assert.ThrowsAsync<TacetCostLimitException>(() => Drain(
            Stream(t, new MapOptions { MaxCostUsd = 0.01 })));
        Assert.Equal(0, t.BackendsCreated);
    }

    [Fact]
    public async Task Stream_PrintsTheCostAlert()
    {
        var t = new TestEnv();
        await Drain(Stream(t, new MapOptions { CostAlertUsd = 0.10 }));
        Assert.Contains("⚠ Estimated cost exceeds alert threshold of $0.10", t.Lines());
    }

    [Fact]
    public async Task Stream_BreakingEarly_StopsTasksAndDeletesFiles()
    {
        var t = new TestEnv();
        t.Backend.Behavior = i => i == 0 ? WorkerBehavior.Complete : WorkerBehavior.Hang;

        await foreach (var v in Stream(t))
        {
            Assert.Equal(1, v);
            break;
        }

        Assert.Equal(new[] { Arn(1), Arn(2) }, t.Backend.Stopped.OrderBy(a => a));
        Assert.Empty(t.Backend.TaskFiles());
        Assert.Single(t.Backend.Deregistered);
        Assert.Equal("failed", t.Backend.ManifestStatuses[^1]);
    }

    [Fact]
    public async Task Channel_ItemFailure_CompletesWithPartial()
    {
        var t = new TestEnv();
        t.Backend.Function = x => x == 5 ? throw new InvalidOperationException("bad item 5") : x * x;

        var reader = Burst.ToChannel(Stream(t), default);
        var values = new List<int>();
        var ex = await Assert.ThrowsAsync<TacetPartialException>(async () =>
        {
            await foreach (var v in reader.ReadAllAsync())
                values.Add(v);
        });
        Assert.Equal(6, values.Count);
        Assert.Equal("bad item 5", ex.Errors[4]);
    }

    // -------------------------------------------------------------------------
    // Console line formats (#16)
    // -------------------------------------------------------------------------

    [Fact]
    public void ConsoleLines_MatchBurstCoreFormats()
    {
        // Expected strings from burst-core internal/cost/cost_test.go.
        Assert.Equal("🚀 Starting burst cluster with 50 workers", ConsoleLines.Start(50));
        Assert.Equal("💰 Estimated cost: ~$2.80/hour", ConsoleLines.CostEstimate(2.80));
        Assert.Equal("📊 Processing 1000 items with 50 workers", ConsoleLines.Processing(1000, 50));
        Assert.Equal("📦 Created 50 chunks (avg 20 items per chunk)", ConsoleLines.Chunks(50, 20));
        Assert.Equal("✓ Submitted 50 tasks", ConsoleLines.Submitted(50));
        Assert.Equal("⏳ Progress: 42/100 tasks (15.3s elapsed)", ConsoleLines.Progress(42, 100, TimeSpan.FromMilliseconds(15300)));
        Assert.Equal("⏳ Progress: 80/100 tasks (2m 4.5s elapsed)",
            ConsoleLines.Progress(80, 100, TimeSpan.FromMinutes(2) + TimeSpan.FromMilliseconds(4500)));
        Assert.Equal("✓ Completed in 45.2s", ConsoleLines.Completed(TimeSpan.FromMilliseconds(45200)));
        Assert.Equal("💰 Actual cost: $1.23", ConsoleLines.ActualCost(1.23));
        var (q0, q1) = ConsoleLines.QuotaWarning(100, 16, 200, 32);
        Assert.Equal("⚠ Requested 100 workers (200 vCPUs) but quota allows 16 workers (32 vCPUs)", q0);
        Assert.Equal("⚠ Using 16 workers instead. Request quota increase: https://console.aws.amazon.com/servicequotas/", q1);
        Assert.Equal("⚠ Estimated cost exceeds alert threshold of $5.00", ConsoleLines.CostAlert(5.00));
    }

    [Fact]
    public void ConsoleLines_UseInvariantCulture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal("💰 Estimated cost: ~$2.80/hour", ConsoleLines.CostEstimate(2.80));
            Assert.Equal("✓ Completed in 45.2s", ConsoleLines.Completed(TimeSpan.FromMilliseconds(45200)));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = old;
        }
    }

    [Fact]
    public void StoppedReason_FallsBackThroughTheEcsFields()
    {
        Assert.Equal("ECS task stopped: OOM (exit 137)",
            SessionRun.StoppedReason(new EcsTaskState("a", "STOPPED", "X", "Y", new[] { new EcsContainerState("OOM", 137) })));
        Assert.Equal("ECS task stopped: Spot interruption",
            SessionRun.StoppedReason(new EcsTaskState("a", "STOPPED", "SpotInterruption", "Spot interruption", new[] { new EcsContainerState(null, null) })));
        Assert.Equal("ECS task stopped: TaskFailedToStart",
            SessionRun.StoppedReason(new EcsTaskState("a", "STOPPED", "TaskFailedToStart", null, Array.Empty<EcsContainerState>())));
        Assert.Equal("ECS task stopped: no reason reported",
            SessionRun.StoppedReason(new EcsTaskState("a", "STOPPED", null, null, Array.Empty<EcsContainerState>())));
    }
}
