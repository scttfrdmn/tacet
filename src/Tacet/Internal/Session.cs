using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SysTask = System.Threading.Tasks.Task;

namespace Tacet.Internal;

/// <summary>
/// Resolved options after merging <see cref="MapOptions"/> with <see cref="TacetConfig"/> defaults.
/// </summary>
internal sealed record ResolvedOptions(
    int Workers,
    int Cpu,
    int MemoryGb,
    string Backend,
    bool Spot,
    double MaxCostUsd,
    double CostAlertUsd,
    string Region,
    string S3Bucket,
    string EcsCluster,
    string ExecutionRoleArn,
    string TaskRoleArn,
    string ImageUri,
    string Arch,
    TimeSpan? Timeout,
    double FargateQuotaVcpu);

/// <summary>
/// Where a session gets its config, AWS backend and console output, and how often it
/// polls. <see cref="Default"/> is the real thing; unit tests substitute fakes and
/// short intervals.
/// </summary>
internal sealed class SessionEnvironment
{
    internal Func<TacetConfig> LoadConfig { get; init; } = TacetConfig.Load;
    internal Func<ResolvedOptions, IBurstBackend> CreateBackend { get; init; } = r => new AwsBackend(r);

    /// <summary>Where the contract's console lines go; null means <see cref="Console.Out"/>.</summary>
    internal TextWriter? Output { get; init; }

    /// <summary>How often status files are read (contract: every 2 seconds).</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often ECS is asked whether unfinished workers are still alive.</summary>
    internal TimeSpan LivenessInterval { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Upper bound for the cleanup after a run, independent of the caller's token.</summary>
    internal TimeSpan CleanupTimeout { get; init; } = TimeSpan.FromSeconds(30);

    internal static SessionEnvironment Default { get; } = new();
}

/// <summary>
/// Entry points for one burst session: chunk → S3 → manifest → ECS → poll → collect → clean up.
/// </summary>
internal static class Session
{
    /// <summary>
    /// Runs the full burst lifecycle and returns the results in input order.
    /// </summary>
    /// <exception cref="TacetPartialException">Some items failed. Thrown after cleanup.</exception>
    internal static async Task<List<U>> RunAsync<T, U>(
        IEnumerable<T> items,
        string fnName,
        MapOptions? opts,
        CancellationToken ct,
        SessionEnvironment? env = null)
        where T : notnull
        where U : notnull
    {
        var list = items.ToList();
        if (list.Count == 0)
            return new List<U>();

        using var run = SessionRun.Create(list.Count, fnName, opts, env ?? SessionEnvironment.Default, ct);
        await run.RunToCompletionAsync(list).ConfigureAwait(false);
        return run.Results<U>();
    }

    /// <summary>
    /// Tolerant variant of <see cref="RunAsync{T,U}"/>: never throws
    /// <see cref="TacetPartialException"/>. Returns one <see cref="TacetResult{U}"/> per item.
    /// </summary>
    internal static async Task<List<TacetResult<U>>> RunTolerantAsync<T, U>(
        IEnumerable<T> items,
        string fnName,
        MapOptions? opts,
        CancellationToken ct,
        SessionEnvironment? env = null)
        where T : notnull
        where U : notnull
    {
        var list = items.ToList();
        if (list.Count == 0)
            return new List<TacetResult<U>>();

        using var run = SessionRun.Create(list.Count, fnName, opts, env ?? SessionEnvironment.Default, ct);
        await run.RunToCompletionAsync(list).ConfigureAwait(false);
        return run.TolerantResults<U>();
    }

    /// <summary>
    /// Streaming variant: yields each chunk's successful results as the chunk finishes.
    /// After the last chunk, throws <see cref="TacetPartialException"/> if any item failed.
    /// If the caller stops enumerating early, the unfinished tasks are stopped and the
    /// session's files are deleted.
    /// </summary>
    internal static async IAsyncEnumerable<U> StreamAsync<T, U>(
        IEnumerable<T> items,
        string fnName,
        MapOptions? opts,
        [EnumeratorCancellation] CancellationToken ct,
        SessionEnvironment? env = null)
        where T : notnull
        where U : notnull
    {
        var list = items.ToList();
        if (list.Count == 0)
            yield break;

        using var run = SessionRun.Create(list.Count, fnName, opts, env ?? SessionEnvironment.Default, ct);
        try
        {
            await run.GuardAsync(() => run.StartAsync(list)).ConfigureAwait(false);
            while (true)
            {
                var (values, done) = await run.GuardAsync(() => run.NextBatchAsync<U>()).ConfigureAwait(false);
                foreach (var value in values)
                    yield return value;
                if (done)
                    break;
            }
            await run.CompleteAsync().ConfigureAwait(false);
            run.ThrowIfAnyFailed();
        }
        finally
        {
            if (!run.Finished)
                await run.AbortAsync("tacet: result stream abandoned", deleteFiles: true).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The state of one session from launch to cleanup. Not thread-safe; one caller drives it.
/// </summary>
internal sealed class SessionRun : IDisposable
{
    private const int MaxConcurrentUploads = 20;
    private const int MaxConcurrentLaunches = 10;
    private const int MaxConcurrentDownloads = 20;

    private readonly SessionEnvironment _env;
    private readonly ResolvedOptions _r;
    private readonly string _fnName;
    private readonly int _itemCount;
    private readonly IBurstBackend _backend;
    private readonly TextWriter _out;
    private readonly CancellationToken _callerCt;
    private readonly CancellationTokenSource _timeoutCts = new();
    private readonly CancellationTokenSource _cts;
    private readonly Stopwatch _sinceStart = Stopwatch.StartNew();
    private readonly string _createdAt = DateTime.UtcNow.ToString("O");

    private int _workers;
    private double _costPerHour;
    private int[] _chunkSizes = Array.Empty<int>();
    private int[] _offsets = Array.Empty<int>();
    private string?[] _statuses = Array.Empty<string?>();
    private string?[] _taskArns = Array.Empty<string?>();
    private bool[] _collected = Array.Empty<bool>();
    private readonly JsonElement?[] _results;
    private readonly string?[] _errors;
    private bool _manifestWritten;
    private string? _taskDefArn;
    private Stopwatch? _sinceLaunch;
    private TimeSpan _lastLiveness;
    private bool _livenessWarned;
    private int _lastProgress = -1;

    internal string SessionId { get; }

    /// <summary>True once the session completed or was aborted; cleanup has run.</summary>
    internal bool Finished { get; private set; }

    private SessionRun(SessionEnvironment env, ResolvedOptions r, string fnName, int itemCount, CancellationToken ct)
    {
        _env = env;
        _r = r;
        _fnName = fnName;
        _itemCount = itemCount;
        _callerCt = ct;
        _results = new JsonElement?[itemCount];
        _errors = new string?[itemCount];
        SessionId = Protocol.GenerateSessionId();
        _out = env.Output ?? Console.Out;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _timeoutCts.Token);
        if (r.Timeout is { } timeout)
            _timeoutCts.CancelAfter(timeout);
        _backend = env.CreateBackend(r);
    }

    /// <summary>
    /// Loads the config, resolves and validates the options, and checks the cost limit.
    /// Throws before any AWS client exists if any of that fails.
    /// </summary>
    internal static SessionRun Create(
        int itemCount, string fnName, MapOptions? opts, SessionEnvironment env, CancellationToken ct)
    {
        var cfg = env.LoadConfig();
        var r = Resolve(opts, cfg);

        var costPerHour = Protocol.EstimateCostPerHour(r.Cpu, r.MemoryGb, r.Workers);
        if (r.MaxCostUsd > 0 && costPerHour > r.MaxCostUsd)
            throw new TacetCostLimitException(r.MaxCostUsd, costPerHour);

        return new SessionRun(env, r, fnName, itemCount, ct);
    }

    public void Dispose()
    {
        _cts.Dispose();
        _timeoutCts.Dispose();
        _backend.Dispose();
    }

    // -------------------------------------------------------------------------
    // Driving the run
    // -------------------------------------------------------------------------

    /// <summary>Starts the session, waits for every task, collects and cleans up.</summary>
    internal SysTask RunToCompletionAsync<T>(List<T> items) where T : notnull =>
        GuardAsync(async () =>
        {
            await StartAsync(items).ConfigureAwait(false);
            while (!AllTerminal)
                await NextTerminalAsync().ConfigureAwait(false);
            await CollectAllAsync().ConfigureAwait(false);
            await CompleteAsync().ConfigureAwait(false);
        });

    /// <summary>
    /// Runs <paramref name="op"/>. If it throws before the session finished, stops the
    /// unfinished tasks, deregisters the task definition, marks the manifest failed and
    /// rethrows (a timeout as <see cref="TacetTimeoutException"/>). The S3 files stay.
    /// </summary>
    internal async SysTask GuardAsync(Func<SysTask> op)
    {
        try
        {
            await op().ConfigureAwait(false);
        }
        catch (Exception ex) when (!Finished)
        {
            var toThrow = Translate(ex);
            await AbortAsync(AbortReason(toThrow), deleteFiles: false).ConfigureAwait(false);
            if (ReferenceEquals(toThrow, ex))
                throw;
            throw toThrow;
        }
    }

    /// <inheritdoc cref="GuardAsync(Func{SysTask})"/>
    internal async Task<TResult> GuardAsync<TResult>(Func<Task<TResult>> op)
    {
        TResult result = default!;
        // A statement body, so this binds to the non-generic overload instead of recursing.
        await GuardAsync(async () => { result = await op().ConfigureAwait(false); }).ConfigureAwait(false);
        return result;
    }

    // -------------------------------------------------------------------------
    // Start: quota, chunks, manifest, upload, task definition, launch
    // -------------------------------------------------------------------------

    internal async SysTask StartAsync<T>(List<T> items) where T : notnull
    {
        var ct = _cts.Token;

        var (quotaName, quotaVcpu) = await Quota.LookupAsync(_backend, _r.Spot, _r.FargateQuotaVcpu, ct)
            .ConfigureAwait(false);
        var fit = Quota.WorkersWithinQuota(_r.Workers, _r.Cpu, quotaName, quotaVcpu);
        if (fit < _r.Workers)
        {
            var (line1, line2) = ConsoleLines.QuotaWarning(_r.Workers, fit, _r.Workers * _r.Cpu, fit * _r.Cpu);
            Write(line1);
            Write(line2);
        }

        var chunks = ChunkItems(items, Math.Min(fit, items.Count));
        _workers = chunks.Count;
        _costPerHour = Protocol.EstimateCostPerHour(_r.Cpu, _r.MemoryGb, _workers);
        if (_r.CostAlertUsd > 0 && _costPerHour > _r.CostAlertUsd)
            Write(ConsoleLines.CostAlert(_r.CostAlertUsd));

        Write(ConsoleLines.Start(_workers));
        Write(ConsoleLines.CostEstimate(_costPerHour));
        Write(ConsoleLines.Processing(items.Count, _workers));
        Write(ConsoleLines.Chunks(_workers, items.Count / _workers));

        _chunkSizes = chunks.Select(c => c.Count).ToArray();
        _offsets = new int[_workers];
        for (int i = 1; i < _workers; i++)
            _offsets[i] = _offsets[i - 1] + _chunkSizes[i - 1];
        _statuses = new string?[_workers];
        _taskArns = new string?[_workers];
        _collected = new bool[_workers];

        await PutManifestAsync("initializing", 0, ct).ConfigureAwait(false);
        _manifestWritten = true;

        Write(ConsoleLines.Submitting);
        await UploadChunksAsync(chunks, ct).ConfigureAwait(false);

        var network = await _backend.DiscoverNetworkAsync(ct).ConfigureAwait(false);
        _taskDefArn = await _backend.RegisterTaskDefinitionAsync(new TaskDefinitionSpec(
            Family: $"burst-{SessionId}",
            Cpu: _r.Cpu,
            MemoryGb: _r.MemoryGb,
            Arch: _r.Arch,
            ImageUri: _r.ImageUri,
            Environment: new Dictionary<string, string>
            {
                ["BURST_WORKER"]     = "1",
                ["BURST_SESSION_ID"] = SessionId,
                ["BURST_S3_BUCKET"]  = _r.S3Bucket,
                ["BURST_REGION"]     = _r.Region,
                ["BURST_LANG"]       = Protocol.Language,
            }), ct).ConfigureAwait(false);

        _sinceLaunch = Stopwatch.StartNew();
        await LaunchAsync(network, ct).ConfigureAwait(false);
        Write(ConsoleLines.Submitted(_workers));

        await TryAsync(c => PutManifestAsync("running", 0, c), ct).ConfigureAwait(false);
    }

    private async SysTask UploadChunksAsync(List<List<JsonElement>> chunks, CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(MaxConcurrentUploads);
        await SysTask.WhenAll(chunks.Select(async (chunk, i) =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var json = JsonSerializer.Serialize(new TaskPayload(chunk.ToArray(), _fnName, i), Protocol.JsonOpts);
                await _backend.PutObjectAsync(Protocol.TaskKey(SessionId, i), json, "text/plain", ct).ConfigureAwait(false);
            }
            finally
            {
                sem.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// Launches one task per chunk. After the first failure no new launch starts; the
    /// ones in flight finish, so every launched task's ARN is known for the abort.
    /// </summary>
    private async SysTask LaunchAsync(NetworkConfig network, CancellationToken ct)
    {
        using var sem = new SemaphoreSlim(MaxConcurrentLaunches);
        var failed = 0;
        await SysTask.WhenAll(Enumerable.Range(0, _workers).Select(async i =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref failed) != 0)
                    return;
                _taskArns[i] = await _backend.RunTaskAsync(new RunTaskSpec(
                    _taskDefArn!, SessionId, Protocol.TaskId(i), _fnName, _r.Spot, network), ct).ConfigureAwait(false);
            }
            catch
            {
                Interlocked.Exchange(ref failed, 1);
                throw;
            }
            finally
            {
                sem.Release();
            }
        })).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // Watching: status files every PollInterval, ECS liveness every LivenessInterval
    // -------------------------------------------------------------------------

    private bool AllTerminal => _statuses.All(IsTerminal);

    private static bool IsTerminal(string? status) => status is "done" or "partial" or "failed";

    /// <summary>
    /// Waits until at least one more task reaches a terminal status and returns the
    /// indices of the tasks that did. Returns an empty list once every task is terminal.
    /// </summary>
    internal async Task<IReadOnlyList<int>> NextTerminalAsync()
    {
        var ct = _cts.Token;
        var newly = new List<int>();
        while (!AllTerminal)
        {
            await RefreshStatusesAsync(newly, ct).ConfigureAwait(false);
            if (!AllTerminal && _sinceLaunch!.Elapsed - _lastLiveness >= _env.LivenessInterval)
                await CheckLivenessAsync(newly, ct).ConfigureAwait(false);
            ReportProgress();
            if (newly.Count > 0)
                return newly;
            await SysTask.Delay(_env.PollInterval, ct).ConfigureAwait(false);
        }
        return newly;
    }

    /// <summary>Re-reads the status file of every unfinished task. Unreadable means still pending.</summary>
    private async SysTask RefreshStatusesAsync(List<int> newly, CancellationToken ct)
    {
        for (int i = 0; i < _workers; i++)
        {
            if (IsTerminal(_statuses[i]))
                continue;
            string? status;
            try
            {
                status = await _backend.GetObjectAsync(Protocol.StatusKey(SessionId, i), ct).ConfigureAwait(false);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                continue;
            }
            if (status is null)
                continue;
            _statuses[i] = status.Trim();
            if (IsTerminal(_statuses[i]))
                newly.Add(i);
        }
    }

    /// <summary>
    /// Asks ECS about the workers of unfinished tasks. A worker whose ECS task stopped
    /// without writing a terminal status (OOM kill, image pull failure, crash, Spot
    /// interruption) gets <c>.error</c> = the stop reason and status <c>failed</c>, written
    /// on its behalf as aji does. If ECS can't be queried, warns once and carries on with
    /// the status files only.
    /// </summary>
    private async SysTask CheckLivenessAsync(List<int> newly, CancellationToken ct)
    {
        _lastLiveness = _sinceLaunch!.Elapsed;
        var pending = Enumerable.Range(0, _workers)
            .Where(i => !IsTerminal(_statuses[i]) && _taskArns[i] is not null)
            .ToList();
        if (pending.Count == 0)
            return;

        IReadOnlyList<EcsTaskState> states;
        try
        {
            states = await _backend.DescribeTasksAsync(pending.Select(i => _taskArns[i]!).ToList(), ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (!_livenessWarned)
                Write($"⚠ Cannot check ECS task state ({ex.Message}); waiting on S3 status files only");
            _livenessWarned = true;
            return;
        }

        var byArn = new Dictionary<string, EcsTaskState>();
        foreach (var s in states)
            byArn[s.TaskArn] = s;

        foreach (var i in pending)
        {
            if (!byArn.TryGetValue(_taskArns[i]!, out var state) || state.LastStatus != "STOPPED")
                continue;
            try
            {
                // The worker may have written its final status just before it exited.
                var status = await _backend.GetObjectAsync(Protocol.StatusKey(SessionId, i), ct).ConfigureAwait(false);
                if (status is not null && IsTerminal(status.Trim()))
                {
                    _statuses[i] = status.Trim();
                    newly.Add(i);
                    continue;
                }
                await _backend.PutObjectAsync(Protocol.ErrorKey(SessionId, i), StoppedReason(state), "text/plain", ct)
                    .ConfigureAwait(false);
                await _backend.PutObjectAsync(Protocol.StatusKey(SessionId, i), "failed", "text/plain", ct)
                    .ConfigureAwait(false);
                _statuses[i] = "failed";
                newly.Add(i);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Can't tell or can't record it; try again at the next check.
            }
        }
    }

    /// <summary>
    /// Why a worker's ECS task stopped, e.g.
    /// <c>ECS task stopped: OutOfMemoryError: Container killed due to memory usage (exit 137)</c>.
    /// </summary>
    internal static string StoppedReason(EcsTaskState t)
    {
        string? detail = null;
        int? exitCode = null;
        foreach (var c in t.Containers)
        {
            if (string.IsNullOrEmpty(detail))
                detail = c.Reason;
            exitCode ??= c.ExitCode;
        }
        if (string.IsNullOrEmpty(detail)) detail = t.StoppedReason;
        if (string.IsNullOrEmpty(detail)) detail = t.StopCode;
        if (string.IsNullOrEmpty(detail)) detail = "no reason reported";
        var msg = "ECS task stopped: " + detail;
        return exitCode is { } code ? $"{msg} (exit {code})" : msg;
    }

    private void ReportProgress()
    {
        var finished = _statuses.Count(IsTerminal);
        if (finished == _lastProgress)
            return;
        _lastProgress = finished;
        Write(ConsoleLines.Progress(finished, _workers, _sinceLaunch!.Elapsed));
    }

    // -------------------------------------------------------------------------
    // Collecting results
    // -------------------------------------------------------------------------

    private async SysTask CollectAllAsync()
    {
        var ct = _cts.Token;
        using var sem = new SemaphoreSlim(MaxConcurrentDownloads);
        await SysTask.WhenAll(Enumerable.Range(0, _workers).Where(i => !_collected[i]).Select(async i =>
        {
            await sem.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await CollectChunkAsync(i, ct).ConfigureAwait(false);
            }
            finally
            {
                sem.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads task <paramref name="i"/>'s result into the per-item arrays. A failed task
    /// without a result (its worker failed as a whole or died) contributes one error per
    /// item, carrying its <c>.error</c> text.
    /// </summary>
    private async SysTask CollectChunkAsync(int i, CancellationToken ct)
    {
        int n = _chunkSizes[i], offset = _offsets[i];
        var taskId = Protocol.TaskId(i);

        var json = await _backend.GetObjectAsync(Protocol.ResultKey(SessionId, i), ct).ConfigureAwait(false);
        if (json is not null)
        {
            var payload = JsonSerializer.Deserialize<ResultPayload>(json, Protocol.JsonOpts)
                ?? throw new InvalidOperationException($"result payload for {taskId} deserialized to null");
            if (payload.Results.Length != n || payload.Errors.Length != n)
                throw new InvalidOperationException(
                    $"result for {taskId} has {payload.Results.Length} results and {payload.Errors.Length} errors; its chunk has {n} items");
            for (int j = 0; j < n; j++)
            {
                _errors[offset + j] = payload.Errors[j];
                _results[offset + j] = payload.Errors[j] is null ? payload.Results[j] : null;
            }
        }
        else if (_statuses[i] == "failed")
        {
            var text = await _backend.GetObjectAsync(Protocol.ErrorKey(SessionId, i), ct).ConfigureAwait(false);
            var msg = string.IsNullOrWhiteSpace(text) ? "task failed" : text.Trim();
            for (int j = 0; j < n; j++)
            {
                _errors[offset + j] = msg;
                _results[offset + j] = null;
            }
        }
        else
        {
            throw new InvalidOperationException($"result file for {taskId} is missing (status \"{_statuses[i]}\")");
        }
        _collected[i] = true;
    }

    /// <summary>
    /// Streaming: waits for the next finished tasks, collects them, and returns their
    /// successful results. <c>Done</c> is true once every task has been collected.
    /// </summary>
    internal async Task<(List<U> Values, bool Done)> NextBatchAsync<U>() where U : notnull
    {
        var ct = _cts.Token;
        var newly = await NextTerminalAsync().ConfigureAwait(false);
        var values = new List<U>();
        foreach (var i in newly)
        {
            await CollectChunkAsync(i, ct).ConfigureAwait(false);
            for (int k = _offsets[i]; k < _offsets[i] + _chunkSizes[i]; k++)
            {
                if (TryValue<U>(k, out var value))
                    values.Add(value);
            }
        }
        return (values, _collected.All(c => c));
    }

    /// <summary>
    /// Deserializes item <paramref name="k"/>. A missing or null result becomes the item's
    /// error, "null result".
    /// </summary>
    private bool TryValue<U>(int k, out U value) where U : notnull
    {
        value = default!;
        if (_errors[k] is not null)
            return false;
        var v = _results[k] is { } element ? element.Deserialize<U>(Protocol.JsonOpts) : default;
        if (v is null)
        {
            _errors[k] = "null result";
            _results[k] = null;
            return false;
        }
        value = v;
        return true;
    }

    /// <summary>The results in input order.</summary>
    /// <exception cref="TacetPartialException">Some items failed.</exception>
    internal List<U> Results<U>() where U : notnull
    {
        var values = new List<U>(_itemCount);
        for (int k = 0; k < _itemCount; k++)
        {
            if (TryValue<U>(k, out var v))
                values.Add(v);
        }
        ThrowIfAnyFailed();
        return values;
    }

    /// <summary>One result per item, in input order.</summary>
    internal List<TacetResult<U>> TolerantResults<U>() where U : notnull
    {
        var outcomes = new List<TacetResult<U>>(_itemCount);
        for (int k = 0; k < _itemCount; k++)
        {
            outcomes.Add(TryValue<U>(k, out var v)
                ? TacetResult<U>.Success(v)
                : TacetResult<U>.Failure(_errors[k]!));
        }
        return outcomes;
    }

    /// <summary>Throws <see cref="TacetPartialException"/> if any collected item failed.</summary>
    internal void ThrowIfAnyFailed()
    {
        var failed = _errors.Count(e => e is not null);
        if (failed > 0)
            throw new TacetPartialException(_results.ToArray(), _errors.ToArray(), failed, _itemCount - failed);
    }

    // -------------------------------------------------------------------------
    // Finishing: complete or abort
    // -------------------------------------------------------------------------

    /// <summary>
    /// Prints the completion lines, marks the manifest complete, deletes the task files
    /// and deregisters the task definition. The cleanup is awaited, best-effort, and
    /// bounded by <see cref="SessionEnvironment.CleanupTimeout"/> rather than the caller's token.
    /// </summary>
    internal async SysTask CompleteAsync()
    {
        if (Finished)
            return;
        Finished = true;

        var elapsed = _sinceLaunch!.Elapsed;
        var cost = Protocol.EstimateCost(_r.Cpu, _r.MemoryGb, _workers, elapsed.TotalHours);
        Write(ConsoleLines.Completed(elapsed));
        Write(ConsoleLines.ActualCost(cost));

        using var cleanup = new CancellationTokenSource(_env.CleanupTimeout);
        var ct = cleanup.Token;
        await TryAsync(c => PutManifestAsync("complete", cost, c), ct).ConfigureAwait(false);
        await TryAsync(c => _backend.DeleteObjectsAsync(Protocol.TaskFileKeys(SessionId, _workers), c), ct)
            .ConfigureAwait(false);
        await TryAsync(c => _backend.DeregisterTaskDefinitionAsync(_taskDefArn!, c), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// After a failure, timeout, cancellation or abandoned stream: stops the tasks that
    /// haven't finished, deregisters the task definition and marks the manifest failed.
    /// With <paramref name="deleteFiles"/>, also deletes the task files. Best-effort, on
    /// its own <see cref="SessionEnvironment.CleanupTimeout"/> token.
    /// </summary>
    internal async SysTask AbortAsync(string reason, bool deleteFiles)
    {
        if (Finished)
            return;
        Finished = true;

        using var cleanup = new CancellationTokenSource(_env.CleanupTimeout);
        var ct = cleanup.Token;

        await SysTask.WhenAll(Enumerable.Range(0, _taskArns.Length)
            .Where(i => _taskArns[i] is not null && !IsTerminal(_statuses[i]))
            .Select(i => TryAsync(c => _backend.StopTaskAsync(_taskArns[i]!, reason, c), ct)))
            .ConfigureAwait(false);
        if (_taskDefArn is not null)
            await TryAsync(c => _backend.DeregisterTaskDefinitionAsync(_taskDefArn, c), ct).ConfigureAwait(false);
        if (_manifestWritten)
            await TryAsync(c => PutManifestAsync("failed", 0, c), ct).ConfigureAwait(false);
        if (deleteFiles && _manifestWritten)
            await TryAsync(c => _backend.DeleteObjectsAsync(Protocol.TaskFileKeys(SessionId, _workers), c), ct)
                .ConfigureAwait(false);
    }

    /// <summary>Turns a cancellation caused by <see cref="MapOptions.Timeout"/> into <see cref="TacetTimeoutException"/>.</summary>
    private Exception Translate(Exception ex)
    {
        if (ex is OperationCanceledException && _timeoutCts.IsCancellationRequested && !_callerCt.IsCancellationRequested)
            return new TacetTimeoutException(
                SessionId, (int)Math.Ceiling(_r.Timeout!.Value.TotalSeconds), Snapshot("running"));
        return ex;
    }

    private string AbortReason(Exception ex) => ex switch
    {
        TacetTimeoutException => $"tacet: session {SessionId} timed out",
        OperationCanceledException => $"tacet: session {SessionId} cancelled",
        _ => $"tacet: session {SessionId} failed: {ex.GetType().Name}",
    };

    // -------------------------------------------------------------------------
    // Manifest and status
    // -------------------------------------------------------------------------

    private (int Done, int Failed, int Active) Counts()
    {
        int done = _statuses.Count(s => s == "done");
        int failed = _statuses.Count(s => s is "failed" or "partial");
        int active = _taskArns.Where((arn, i) => arn is not null && !IsTerminal(_statuses[i])).Count();
        return (done, failed, active);
    }

    private TacetSessionStatus Snapshot(string status)
    {
        var (done, failed, active) = Counts();
        return new TacetSessionStatus(SessionId, status, _workers, done, failed, active,
            _sinceStart.Elapsed.TotalSeconds, 0, _costPerHour);
    }

    private SysTask PutManifestAsync(string status, double costActual, CancellationToken ct)
    {
        var (done, failed, active) = Counts();
        var manifest = new Manifest(
            SessionId: SessionId,
            Language: Protocol.Language,
            Status: status,
            TasksTotal: _workers,
            TasksComplete: done,
            TasksFailed: failed,
            WorkersActive: status == "running" ? active : 0,
            CostActual: costActual,
            CostEstimatePerHour: _costPerHour,
            CreatedAt: _createdAt,
            UpdatedAt: DateTime.UtcNow.ToString("O"),
            ElapsedSeconds: _sinceStart.Elapsed.TotalSeconds,
            ChunkCount: _workers,
            TaskCount: _itemCount,
            WorkersRequested: _r.Workers,
            WorkersActual: _workers,
            Cpu: _r.Cpu,
            MemoryGb: _r.MemoryGb,
            Backend: _r.Backend,
            Spot: _r.Spot,
            Region: _r.Region,
            EnvHash: string.Empty,
            LibraryVersion: Protocol.LibraryVersion);
        var json = JsonSerializer.Serialize(manifest, Protocol.JsonOpts);
        return _backend.PutObjectAsync(Protocol.ManifestKey(SessionId), json, "application/json", ct);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private void Write(string line) => _out.WriteLine(line);

    /// <summary>Runs a best-effort step, ignoring any failure.</summary>
    private static async SysTask TryAsync(Func<CancellationToken, SysTask> op, CancellationToken ct)
    {
        try
        {
            await op(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort: the result (or the original failure) matters more.
        }
    }

    private static ResolvedOptions Resolve(MapOptions? opts, TacetConfig cfg)
    {
        var workers  = opts?.Workers  ?? cfg.DefaultWorkers;
        var cpu      = opts?.Cpu      ?? cfg.DefaultCpu;
        var memoryGb = opts?.MemoryGb ?? cfg.DefaultMemoryGb;
        RequirePositive(workers, opts?.Workers, "Workers", "default_workers");
        RequirePositive(cpu, opts?.Cpu, "Cpu", "default_cpu");
        RequirePositive(memoryGb, opts?.MemoryGb, "MemoryGb", "default_memory_gb");

        if (opts?.Timeout is { } timeout && timeout <= TimeSpan.Zero)
            throw new TacetSetupException("resolve options",
                $"MapOptions.Timeout is {timeout}; it must be positive",
                "set MapOptions.Timeout to a positive TimeSpan, or leave it null for no timeout");

        return new ResolvedOptions(
            Workers: workers,
            Cpu: cpu,
            MemoryGb: memoryGb,
            Backend: opts?.Backend ?? cfg.Backend,
            Spot: opts?.Spot ?? cfg.Spot,
            MaxCostUsd: opts?.MaxCostUsd ?? cfg.MaxCostPerJob,
            CostAlertUsd: opts?.CostAlertUsd ?? cfg.CostAlertThreshold,
            Region: opts?.Region ?? cfg.Region,
            S3Bucket: cfg.S3Bucket,
            EcsCluster: cfg.EcsCluster,
            ExecutionRoleArn: cfg.ExecutionRoleArn,
            TaskRoleArn: cfg.TaskRoleArn,
            ImageUri: opts?.ImageUri ?? $"{cfg.EcrBaseUri}/burst-workers-csharp:latest",
            Arch: opts?.Arch ?? "amd64",
            Timeout: opts?.Timeout,
            FargateQuotaVcpu: cfg.FargateQuotaVcpu);
    }

    private static void RequirePositive(int value, int? fromOptions, string property, string configKey)
    {
        if (value >= 1)
            return;
        var source = fromOptions is not null ? $"MapOptions.{property}" : $"{configKey} in ~/.burst/config.json";
        throw new TacetSetupException("resolve options",
            $"{property} is {value} (from {source}); it must be at least 1",
            $"set MapOptions.{property} or {configKey} to 1 or more");
    }

    private static List<List<JsonElement>> ChunkItems<T>(List<T> items, int chunkCount) where T : notnull
    {
        var serialized = items
            .Select(item => JsonSerializer.SerializeToElement(item, Protocol.JsonOpts))
            .ToList();

        // Sizes differ by at most one: the first count % chunks chunks get one extra item.
        var chunks = new List<List<JsonElement>>(chunkCount);
        var baseSize = serialized.Count / chunkCount;
        var remainder = serialized.Count % chunkCount;
        int offset = 0;
        for (int i = 0; i < chunkCount; i++)
        {
            var size = baseSize + (i < remainder ? 1 : 0);
            chunks.Add(serialized.GetRange(offset, size));
            offset += size;
        }
        return chunks;
    }
}
