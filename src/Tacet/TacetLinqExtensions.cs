namespace Tacet;

/// <summary>
/// LINQ-style extension methods for cloud bursting collections.
/// </summary>
public static class TacetLinqExtensions
{
    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over the source
    /// sequence on ECS workers, blocking until done.
    /// Equivalent to <see cref="Burst.Map{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>.
    ///
    /// <para>Usage:</para>
    /// <code>
    /// Burst.Register("double", (int x) => x * 2);
    /// List&lt;int&gt; results = myList.SelectBurst&lt;int, int&gt;("double");
    /// </code>
    /// </summary>
    /// <typeparam name="T">Input element type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="source">The source collection.</param>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst options.</param>
    /// <returns>Results in the same order as <paramref name="source"/>.</returns>
    public static List<U> SelectBurst<T, U>(
        this IEnumerable<T> source,
        string functionName,
        MapOptions? opts = null)
        where T : notnull where U : notnull
        => Burst.Map<T, U>(source, functionName, opts);

    /// <summary>
    /// Like <see cref="SelectBurst{T,U}(IEnumerable{T}, string, MapOptions?)"/>, but finds
    /// the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Burst.Register{T,U}"/>.
    ///
    /// <para>Usage:</para>
    /// <code>
    /// static int Double(int x) => x * 2;
    /// Burst.Register&lt;int, int&gt;("double", Double);
    /// List&lt;int&gt; results = myList.SelectBurst(Double);
    /// </code>
    /// </summary>
    /// <param name="source">The source collection.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst options.</param>
    /// <returns>Results in the same order as <paramref name="source"/>.</returns>
    public static List<U> SelectBurst<T, U>(
        this IEnumerable<T> source,
        Func<T, U> fn,
        MapOptions? opts = null)
        where T : notnull where U : notnull
        => Burst.Map(source, fn, opts);

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over the source
    /// sequence on ECS workers.
    /// Equivalent to <see cref="Burst.MapAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>.
    ///
    /// <para>Usage:</para>
    /// <code>
    /// Burst.Register("process", (MyItem x) => Process(x));
    /// var results = await myList.SelectBurstAsync&lt;MyItem, MyResult&gt;("process");
    /// </code>
    /// </summary>
    /// <typeparam name="T">Input element type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="source">The source collection.</param>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in the same order as <paramref name="source"/>.</returns>
    public static Task<List<U>> SelectBurstAsync<T, U>(
        this IEnumerable<T> source,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
        => Burst.MapAsync<T, U>(source, functionName, opts, ct);

    /// <summary>
    /// Like <see cref="SelectBurstAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>,
    /// but finds the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Burst.Register{T,U}"/>.
    /// </summary>
    /// <param name="source">The source collection.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in the same order as <paramref name="source"/>.</returns>
    public static Task<List<U>> SelectBurstAsync<T, U>(
        this IEnumerable<T> source,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
        => Burst.MapAsync(source, fn, opts, ct);

    /// <summary>
    /// Wraps a source sequence for cloud bursting. Returns an <see cref="AsyncBurstQuery{T}"/>
    /// that holds the items and options until <c>Select</c> launches the job.
    ///
    /// <para>Usage:</para>
    /// <code>
    /// List&lt;int&gt; results = await myList
    ///     .AsParallelBurst()
    ///     .WithOptions(new MapOptions { Workers = 16 })
    ///     .Select&lt;int&gt;("double");
    /// </code>
    /// </summary>
    /// <typeparam name="T">Element type. Must be JSON-serializable.</typeparam>
    /// <param name="source">The source collection. Copied into a list immediately.</param>
    /// <param name="opts">Optional burst options.</param>
    /// <returns>An <see cref="AsyncBurstQuery{T}"/> that can be further configured.</returns>
    public static AsyncBurstQuery<T> AsParallelBurst<T>(
        this IEnumerable<T> source,
        MapOptions? opts = null)
        where T : notnull
        => new(source.ToList(), opts);
}

/// <summary>
/// A fluent builder for a burst job. Created via <see cref="TacetLinqExtensions.AsParallelBurst{T}"/>.
/// </summary>
/// <typeparam name="T">Source element type.</typeparam>
public sealed class AsyncBurstQuery<T> where T : notnull
{
    private readonly List<T> _items;
    private MapOptions _opts;

    internal AsyncBurstQuery(List<T> items, MapOptions? opts)
    {
        _items = items;
        _opts  = opts ?? new MapOptions();
    }

    /// <summary>Sets or replaces the burst options for this query.</summary>
    public AsyncBurstQuery<T> WithOptions(MapOptions opts)
    {
        _opts = opts;
        return this;
    }

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> on each element
    /// on ECS workers and returns an awaitable task of the result list.
    /// </summary>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<List<U>> Select<U>(string functionName, CancellationToken ct = default)
        where U : notnull
        => Burst.MapAsync<T, U>(_items, functionName, _opts, ct);

    /// <summary>
    /// Like <see cref="Select{U}(string, CancellationToken)"/>, but finds the registered
    /// name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Burst.Register{T,U}"/>.
    /// </summary>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<List<U>> Select<U>(Func<T, U> fn, CancellationToken ct = default)
        where U : notnull
        => Burst.MapAsync(_items, fn, _opts, ct);

    /// <summary>
    /// Same as <see cref="Select{U}(string, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="functionName">The name used in <see cref="Burst.Register{T,U}"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<List<U>> SelectAsync<U>(string functionName, CancellationToken ct = default)
        where U : notnull
        => Select<U>(functionName, ct);

    /// <summary>
    /// Same as <see cref="Select{U}(Func{T, U}, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="U">Output element type. Must be JSON-serializable.</typeparam>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<List<U>> SelectAsync<U>(Func<T, U> fn, CancellationToken ct = default)
        where U : notnull
        => Select(fn, ct);
}
