namespace Tacet;

/// <summary>
/// A set of default <see cref="MapOptions"/> shared by repeated map calls.
///
/// Create a pool once with your shared options, then reuse it for every job:
/// <code>
/// using var pool = new TacetPool(new MapOptions { Workers = 8, Cpu = 2 });
/// var r1 = await pool.MapAsync&lt;int, int&gt;(batch1, "process");
/// var r2 = await pool.MapAsync&lt;int, int&gt;(batch2, "process", new MapOptions { Workers = 16 });
/// </code>
///
/// <para>Each call still reads <c>~/.burst/config.json</c>; the pool only supplies
/// option defaults.</para>
/// </summary>
public sealed class TacetPool : IDisposable
{
    private readonly MapOptions _opts;
    private bool _disposed;

    /// <summary>
    /// Creates a new <see cref="TacetPool"/> with the given default options.
    /// </summary>
    /// <param name="opts">
    /// Options applied as defaults for all jobs run through this pool.
    /// Non-null properties of the per-call options take precedence.
    /// </param>
    public TacetPool(MapOptions? opts = null)
    {
        _opts = opts ?? new MapOptions();
    }

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/>, blocking until done, with the pool's options merged
    /// with <paramref name="callOpts"/>.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">The items to process.</param>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="callOpts">Per-call option overrides.</param>
    /// <returns>Results in the same order as <paramref name="items"/>.</returns>
    public List<U> Map<T, U>(IEnumerable<T> items, string functionName, MapOptions? callOpts = null)
        where T : notnull where U : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Burst.Map<T, U>(items, functionName, Merge(callOpts));
    }

    /// <summary>
    /// Like <see cref="Map{T,U}(IEnumerable{T}, string, MapOptions?)"/>, but finds the
    /// registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Burst.Register{T,U}"/>.
    /// </summary>
    /// <param name="items">The items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="callOpts">Per-call option overrides.</param>
    /// <returns>Results in the same order as <paramref name="items"/>.</returns>
    public List<U> Map<T, U>(IEnumerable<T> items, Func<T, U> fn, MapOptions? callOpts = null)
        where T : notnull where U : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Burst.Map(items, fn, Merge(callOpts));
    }

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/>, with the pool's options merged with
    /// <paramref name="callOpts"/>.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">The items to process.</param>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="callOpts">Per-call option overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in the same order as <paramref name="items"/>.</returns>
    public Task<List<U>> MapAsync<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? callOpts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Burst.MapAsync<T, U>(items, functionName, Merge(callOpts), ct);
    }

    /// <summary>
    /// Like <see cref="MapAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>,
    /// but finds the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Burst.Register{T,U}"/>.
    /// </summary>
    /// <param name="items">The items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="callOpts">Per-call option overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in the same order as <paramref name="items"/>.</returns>
    public Task<List<U>> MapAsync<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? callOpts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Burst.MapAsync(items, fn, Merge(callOpts), ct);
    }

    /// <summary>
    /// Marks the pool disposed. It holds no AWS resources; later map calls throw
    /// <see cref="ObjectDisposedException"/>.
    /// </summary>
    public void Dispose() => _disposed = true;

    private MapOptions Merge(MapOptions? callOpts)
    {
        if (callOpts is null) return _opts;
        return new MapOptions
        {
            Workers      = callOpts.Workers      ?? _opts.Workers,
            Cpu          = callOpts.Cpu          ?? _opts.Cpu,
            MemoryGb     = callOpts.MemoryGb     ?? _opts.MemoryGb,
            Backend      = callOpts.Backend      ?? _opts.Backend,
            Spot         = callOpts.Spot         ?? _opts.Spot,
            MaxCostUsd   = callOpts.MaxCostUsd   ?? _opts.MaxCostUsd,
            CostAlertUsd = callOpts.CostAlertUsd ?? _opts.CostAlertUsd,
            Region       = callOpts.Region       ?? _opts.Region,
            ImageUri     = callOpts.ImageUri     ?? _opts.ImageUri,
            Arch         = callOpts.Arch         ?? _opts.Arch,
            Timeout      = callOpts.Timeout      ?? _opts.Timeout,
        };
    }
}
