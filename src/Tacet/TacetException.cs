using System.Text.Json;

namespace Tacet;

/// <summary>
/// Base class for all Tacet exceptions.
/// </summary>
public abstract class TacetException : Exception
{
    /// <inheritdoc/>
    protected TacetException(string message) : base(message) { }

    /// <inheritdoc/>
    protected TacetException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Thrown when some tasks complete successfully and some fail.
/// <see cref="Results"/> contains null entries where tasks failed;
/// <see cref="Errors"/> contains null entries where tasks succeeded.
/// </summary>
public sealed class TacetPartialException : TacetException
{
    /// <summary>Results in original item order; null where the corresponding task failed.</summary>
    public IReadOnlyList<JsonElement?> Results { get; }

    /// <summary>Error messages in original item order; null where the corresponding task succeeded.</summary>
    public IReadOnlyList<string?> Errors { get; }

    /// <summary>Number of tasks that failed.</summary>
    public int FailedCount { get; }

    /// <summary>Number of tasks that succeeded.</summary>
    public int SuccessCount { get; }

    /// <summary>Creates a new <see cref="TacetPartialException"/>.</summary>
    public TacetPartialException(
        IReadOnlyList<JsonElement?> results,
        IReadOnlyList<string?> errors,
        int failedCount,
        int successCount)
        : base($"tacet: {failedCount}/{failedCount + successCount} tasks failed")
    {
        Results = results;
        Errors = errors;
        FailedCount = failedCount;
        SuccessCount = successCount;
    }
}

/// <summary>
/// Thrown when the estimated job cost exceeds the configured <see cref="MapOptions.MaxCostUsd"/> limit.
/// No workers are launched.
/// </summary>
public sealed class TacetCostLimitException : TacetException
{
    /// <summary>The configured cost limit in USD.</summary>
    public double Limit { get; }

    /// <summary>The estimated cost per hour in USD.</summary>
    public double EstimatedCost { get; }

    /// <summary>Creates a new <see cref="TacetCostLimitException"/>.</summary>
    public TacetCostLimitException(double limit, double estimatedCost)
        : base($"tacet: estimated cost ${estimatedCost:F2}/hr exceeds limit ${limit:F2}")
    {
        Limit = limit;
        EstimatedCost = estimatedCost;
    }
}

/// <summary>
/// The Fargate vCPU quota fits none of the requested workers. Nothing was uploaded or
/// launched. When the quota fits some of them, tacet prints a warning and runs with
/// fewer workers instead of throwing.
/// </summary>
public sealed class TacetQuotaException : TacetException
{
    /// <summary>The number of workers requested.</summary>
    public int RequestedWorkers { get; }

    /// <summary>The number of workers the quota allows (0 when this is thrown).</summary>
    public int ActualWorkers { get; }

    /// <summary>The quota that limits the workers, e.g. "Fargate On-Demand vCPU resource count (L-3032A538)".</summary>
    public string QuotaName { get; }

    /// <summary>The quota's value, in vCPUs.</summary>
    public double QuotaValue { get; }

    /// <summary>Creates a new <see cref="TacetQuotaException"/>.</summary>
    public TacetQuotaException(int requested, int actual, string quotaName, double quotaValue)
        : base(string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"tacet: quota limited to {actual} workers (requested {requested}); quota \"{quotaName}\" = {quotaValue:F0} vCPUs"))
    {
        RequestedWorkers = requested;
        ActualWorkers = actual;
        QuotaName = quotaName;
        QuotaValue = quotaValue;
    }
}

/// <summary>
/// <see cref="MapOptions.Timeout"/> expired before every task finished. tacet stopped
/// the session's unfinished ECS tasks and marked the manifest <c>failed</c>; the session's
/// S3 files are kept for inspection. Cancelling the caller's token raises
/// <see cref="OperationCanceledException"/> instead.
/// </summary>
public sealed class TacetTimeoutException : TacetException
{
    /// <summary>The session ID that timed out.</summary>
    public string SessionId { get; }

    /// <summary>The timeout that expired, in whole seconds (rounded up).</summary>
    public int TimeoutSeconds { get; }

    /// <summary>The session's status when the timeout expired.</summary>
    public TacetSessionStatus Status { get; }

    /// <summary>Creates a new <see cref="TacetTimeoutException"/>.</summary>
    public TacetTimeoutException(string sessionId, int timeoutSeconds, TacetSessionStatus status)
        : base($"tacet: session {sessionId} timed out after {timeoutSeconds}s ({status.TasksComplete}/{status.TasksTotal} tasks complete)")
    {
        SessionId = sessionId;
        TimeoutSeconds = timeoutSeconds;
        Status = status;
    }
}

/// <summary>
/// A burst session's progress, with the fields of the burst-core contract's
/// <c>SessionStatus</c>.
/// </summary>
/// <param name="SessionId">The session ID.</param>
/// <param name="Status">"initializing", "running", "complete", "failed" or "partial".</param>
/// <param name="TasksTotal">Number of tasks (chunks).</param>
/// <param name="TasksComplete">Tasks whose status is "done".</param>
/// <param name="TasksFailed">Tasks whose status is "failed" or "partial".</param>
/// <param name="WorkersActive">Launched workers that haven't finished.</param>
/// <param name="ElapsedSeconds">Seconds since the session started.</param>
/// <param name="CostActual">Actual cost in USD; 0 until the session completes.</param>
/// <param name="CostEstimate">Estimated cost in USD per hour.</param>
public sealed record TacetSessionStatus(
    string SessionId,
    string Status,
    int TasksTotal,
    int TasksComplete,
    int TasksFailed,
    int WorkersActive,
    double ElapsedSeconds,
    double CostActual,
    double CostEstimate);

/// <summary>Result of a single item from <c>Burst.MapTolerant</c> or <c>Burst.MapTolerantAsync</c>.</summary>
/// <typeparam name="U">The result type on success.</typeparam>
public readonly record struct TacetResult<U>(U? Value, string? Error)
{
    /// <summary>True when this item succeeded.</summary>
    public bool IsSuccess => Error is null;

    /// <summary>Factory for a successful result.</summary>
    public static TacetResult<U> Success(U value) => new(value, null);

    /// <summary>Factory for a failed result.</summary>
    public static TacetResult<U> Failure(string error) => new(default, error);
}

/// <summary>
/// Thrown when AWS resource provisioning fails or the burst configuration is missing or invalid.
/// Check <see cref="Step"/>, <see cref="Cause"/>, and <see cref="Remediation"/> for guidance.
/// </summary>
public sealed class TacetSetupException : TacetException
{
    /// <summary>The setup step that failed (e.g., "load config", "register task definition").</summary>
    public string Step { get; }

    /// <summary>A description of what went wrong.</summary>
    public string Cause { get; }

    /// <summary>A human-readable suggestion for how to fix the problem.</summary>
    public string Remediation { get; }

    /// <summary>Creates a new <see cref="TacetSetupException"/>.</summary>
    public TacetSetupException(string step, string cause, string remediation)
        : base($"tacet setup failed at \"{step}\": {cause} — {remediation}")
    {
        Step = step;
        Cause = cause;
        Remediation = remediation;
    }
}
