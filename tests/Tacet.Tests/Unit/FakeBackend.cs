using System.Collections.Concurrent;
using System.Text.Json;
using Tacet.Internal;

namespace Tacet.Tests.Unit;

/// <summary>What a simulated worker does when its task is launched.</summary>
internal enum WorkerBehavior
{
    /// <summary>Runs the function on every item, writes the result and done/partial.</summary>
    Complete,
    /// <summary>Writes running, then its ECS task stops without a terminal status.</summary>
    Die,
    /// <summary>Writes running and never finishes; its ECS task stays RUNNING.</summary>
    Hang,
    /// <summary>Fails as a whole: writes .error and failed, no result.</summary>
    FailWhole,
}

/// <summary>
/// In-memory <see cref="IBurstBackend"/>: an S3 bucket as a dictionary, ECS tasks
/// whose workers are simulated per task index, and a log of every call.
/// </summary>
internal sealed class FakeBackend : IBurstBackend
{
    private readonly object _lock = new();
    private readonly List<string> _calls = new();
    private readonly List<string> _manifestStatuses = new();

    public ConcurrentDictionary<string, string> Objects { get; } = new();
    public ConcurrentDictionary<string, EcsTaskState> Tasks { get; } = new();
    public List<TaskDefinitionSpec> Registered { get; } = new();
    public List<string> Deregistered { get; } = new();
    public List<string> Stopped { get; } = new();

    /// <summary>The worker function, on ints. Throwing fails that item.</summary>
    public Func<int, int> Function { get; set; } = x => x * x;

    /// <summary>What each task's worker does, by task index.</summary>
    public Func<int, WorkerBehavior> Behavior { get; set; } = _ => WorkerBehavior.Complete;

    /// <summary>RunTask throws a launch failure for these task indices.</summary>
    public HashSet<int> FailLaunch { get; } = new();

    /// <summary>Quota value returned by the quota API; null makes the API throw.</summary>
    public double? QuotaVcpu { get; set; }

    /// <summary>When set, DescribeTasks throws this.</summary>
    public Exception? DescribeTasksFailure { get; set; }

    public string ContainerReason { get; set; } = "OutOfMemoryError: Container killed due to memory usage";
    public int? ExitCode { get; set; } = 137;

    public bool Disposed { get; private set; }

    public IReadOnlyList<string> Calls { get { lock (_lock) return _calls.ToList(); } }
    public IReadOnlyList<string> ManifestStatuses { get { lock (_lock) return _manifestStatuses.ToList(); } }

    /// <summary>Called after each logged call, e.g. to cancel a run at a known point.</summary>
    public Action<string>? OnCall { get; set; }

    private void Log(string call)
    {
        lock (_lock) _calls.Add(call);
        OnCall?.Invoke(call);
    }

    public string? SessionId { get; private set; }

    public void Dispose() => Disposed = true;

    // S3 -----------------------------------------------------------------------

    public Task PutObjectAsync(string key, string body, string contentType, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Log($"PutObject {key}");
        if (key.EndsWith("/manifest.json", StringComparison.Ordinal))
        {
            var status = JsonDocument.Parse(body).RootElement.GetProperty("status").GetString()!;
            lock (_lock) _manifestStatuses.Add(status);
        }
        Objects[key] = body;
        return Task.CompletedTask;
    }

    public Task<string?> GetObjectAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Objects.TryGetValue(key, out var v) ? v : null);
    }

    public Task DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        Log($"DeleteObjects {keys.Count}");
        foreach (var k in keys)
            Objects.TryRemove(k, out _);
        return Task.CompletedTask;
    }

    // Quotas -------------------------------------------------------------------

    public Task<double> GetFargateVcpuQuotaAsync(string quotaCode, CancellationToken ct)
    {
        Log($"GetServiceQuota {quotaCode}");
        return QuotaVcpu is { } v
            ? Task.FromResult(v)
            : Task.FromException<double>(new InvalidOperationException("AccessDenied"));
    }

    // EC2 ----------------------------------------------------------------------

    public Task<NetworkConfig> DiscoverNetworkAsync(CancellationToken ct)
    {
        Log("DiscoverNetwork");
        return Task.FromResult(new NetworkConfig(new[] { "subnet-1" }, "sg-1"));
    }

    // ECS ----------------------------------------------------------------------

    public Task<string> RegisterTaskDefinitionAsync(TaskDefinitionSpec spec, CancellationToken ct)
    {
        Log($"RegisterTaskDefinition {spec.Family}");
        lock (_lock) Registered.Add(spec);
        return Task.FromResult($"arn:aws:ecs:us-east-1:123:task-definition/{spec.Family}:1");
    }

    public Task<string> RunTaskAsync(RunTaskSpec spec, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Log($"RunTask {spec.TaskId}");
        SessionId = spec.SessionId;
        var index = int.Parse(spec.TaskId["task-".Length..]);
        if (FailLaunch.Contains(index))
            throw new TacetSetupException("launch worker", $"ECS RunTask failure for {spec.TaskId}: RESOURCE:CPU", "test");

        var arn = $"arn:aws:ecs:us-east-1:123:task/burst-cluster/{spec.TaskId}";
        var status = Protocol.StatusKey(spec.SessionId, index);
        switch (Behavior(index))
        {
            case WorkerBehavior.Complete:
                Objects[status] = "running";
                RunWorker(spec.SessionId, index);
                Tasks[arn] = State(arn, "STOPPED", exited: true);
                break;
            case WorkerBehavior.Die:
                Objects[status] = "running";
                Tasks[arn] = State(arn, "STOPPED", exited: false);
                break;
            case WorkerBehavior.Hang:
                Objects[status] = "running";
                Tasks[arn] = State(arn, "RUNNING", exited: false);
                break;
            case WorkerBehavior.FailWhole:
                Objects[Protocol.ErrorKey(spec.SessionId, index)] = "function 'square' not registered in this worker binary";
                Objects[status] = "failed";
                Tasks[arn] = State(arn, "STOPPED", exited: true);
                break;
        }
        return Task.FromResult(arn);
    }

    private EcsTaskState State(string arn, string lastStatus, bool exited) =>
        new(arn, lastStatus,
            lastStatus == "STOPPED" ? "EssentialContainerExited" : null,
            lastStatus == "STOPPED" ? "Essential container in task exited" : null,
            lastStatus == "STOPPED" && !exited
                ? new[] { new EcsContainerState(ContainerReason, ExitCode) }
                : new[] { new EcsContainerState(null, exited ? 0 : null) });

    private void RunWorker(string sessionId, int index)
    {
        var task = JsonSerializer.Deserialize<TaskPayload>(Objects[Protocol.TaskKey(sessionId, index)], Protocol.JsonOpts)!;
        var results = new JsonElement?[task.Items.Length];
        var errors = new string?[task.Items.Length];
        for (int i = 0; i < task.Items.Length; i++)
        {
            try
            {
                results[i] = JsonSerializer.SerializeToElement(Function(task.Items[i].GetInt32()), Protocol.JsonOpts);
            }
            catch (Exception ex)
            {
                errors[i] = ex.Message;
            }
        }
        Objects[Protocol.ResultKey(sessionId, index)] =
            JsonSerializer.Serialize(new ResultPayload(results, errors), Protocol.JsonOpts);
        Objects[Protocol.StatusKey(sessionId, index)] = errors.Any(e => e is not null) ? "partial" : "done";
    }

    public Task<IReadOnlyList<EcsTaskState>> DescribeTasksAsync(IReadOnlyList<string> taskArns, CancellationToken ct)
    {
        Log($"DescribeTasks {taskArns.Count}");
        if (DescribeTasksFailure is not null)
            return Task.FromException<IReadOnlyList<EcsTaskState>>(DescribeTasksFailure);
        IReadOnlyList<EcsTaskState> states = taskArns.Where(Tasks.ContainsKey).Select(a => Tasks[a]).ToList();
        return Task.FromResult(states);
    }

    public Task StopTaskAsync(string taskArn, string reason, CancellationToken ct)
    {
        Log($"StopTask {taskArn}");
        lock (_lock) Stopped.Add(taskArn);
        if (Tasks.TryGetValue(taskArn, out var t))
            Tasks[taskArn] = t with { LastStatus = "STOPPED" };
        return Task.CompletedTask;
    }

    public Task DeregisterTaskDefinitionAsync(string taskDefinitionArn, CancellationToken ct)
    {
        Log($"DeregisterTaskDefinition {taskDefinitionArn}");
        lock (_lock) Deregistered.Add(taskDefinitionArn);
        return Task.CompletedTask;
    }

    /// <summary>Keys under sessions/{id}/tasks/ still in the bucket.</summary>
    public List<string> TaskFiles() =>
        Objects.Keys.Where(k => k.Contains("/tasks/", StringComparison.Ordinal)).OrderBy(k => k).ToList();
}

/// <summary>A <see cref="SessionEnvironment"/> around a <see cref="FakeBackend"/>, with fast polling.</summary>
internal sealed class TestEnv
{
    public FakeBackend Backend { get; } = new();
    public StringWriter Output { get; } = new();
    public TacetConfig Config { get; } = new()
    {
        Region = "us-east-1",
        S3Bucket = "burst-123-us-east-1",
        EcrBaseUri = "123.dkr.ecr.us-east-1.amazonaws.com",
        ExecutionRoleArn = "arn:aws:iam::123:role/burst-execution-role",
        TaskRoleArn = "arn:aws:iam::123:role/burst-task-role",
        DefaultWorkers = 3,
        DefaultCpu = 1,
        DefaultMemoryGb = 2,
    };
    public int BackendsCreated { get; private set; }
    public int ConfigLoads { get; private set; }

    public SessionEnvironment Env => new()
    {
        LoadConfig = () => { ConfigLoads++; return Config; },
        CreateBackend = _ => { BackendsCreated++; return Backend; },
        Output = Output,
        PollInterval = TimeSpan.FromMilliseconds(5),
        LivenessInterval = TimeSpan.FromMilliseconds(20),
        CleanupTimeout = TimeSpan.FromSeconds(5),
    };

    public string[] Lines() =>
        Output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
}
