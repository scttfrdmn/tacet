using System.Threading.Channels;
using Tacet.Internal;

namespace Tacet;

/// <summary>
/// Cloud bursting for .NET — distribute CPU-intensive work across AWS ECS/Fargate workers.
///
/// <para>Quickstart:</para>
/// <code>
/// // 1. Register your function, in every process (client and workers)
/// Burst.Register("square", (int x) => x * x);
///
/// // 2. After registration, check whether this invocation is a worker
/// if (Burst.IsWorker)
///     Environment.Exit(await Burst.RunWorkerAsync());
///
/// // 3. Distribute work by registered name
/// List&lt;int&gt; results = await Burst.MapAsync&lt;int, int&gt;(items, "square");
/// </code>
///
/// <para>
/// Workers never receive a delegate: they run the function registered under a name.
/// Every map method has an overload that takes that name. The overloads that take a
/// <see cref="Func{T, TResult}"/> instead find the name it was registered under, so
/// pass the same function you passed to <see cref="Register{T,U}"/>: the same
/// delegate instance, or the same method group. A named method or local function
/// registered under its own name also resolves. A lambda that was not registered
/// can't be resolved and throws <see cref="TacetSetupException"/>.
/// </para>
/// </summary>
public static class Burst
{
    // -------------------------------------------------------------------------
    // Worker API
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns <c>true</c> when the current process is running inside an ECS worker container
    /// (i.e., the environment variable <c>BURST_WORKER=1</c> is set).
    ///
    /// <para>Check it right after your <see cref="Register{T,U}"/> calls, before any other
    /// work. Workers look functions up in the registry, so registration must come first:</para>
    /// <code>
    /// Burst.Register("square", (int x) => x * x);
    /// if (Burst.IsWorker)
    ///     Environment.Exit(await Burst.RunWorkerAsync());
    /// </code>
    /// </summary>
    public static bool IsWorker => Worker.IsWorker;

    /// <summary>
    /// Executes the worker loop: downloads the task from S3, runs the registered function
    /// on each item, and uploads results. Should be called when <see cref="IsWorker"/> is true.
    /// </summary>
    /// <returns>Exit code: 0 on success, 1 on failure.</returns>
    public static Task<int> RunWorkerAsync() => Worker.RunAsync();

    // -------------------------------------------------------------------------
    // Function registration
    // -------------------------------------------------------------------------

    /// <summary>
    /// Registers a function under <paramref name="name"/> so it can be invoked by workers.
    /// Must be called before any map call and before the <see cref="IsWorker"/> check.
    ///
    /// <para>Registration is global and thread-safe. Registering the same name twice
    /// overwrites the previous registration.</para>
    /// </summary>
    /// <typeparam name="T">Input type. Must be JSON-deserializable.</typeparam>
    /// <typeparam name="U">Output type. Must be JSON-serializable.</typeparam>
    /// <param name="name">The name workers will use to locate this function.</param>
    /// <param name="fn">The function to register. Workers call it synchronously.</param>
    public static void Register<T, U>(string name, Func<T, U> fn)
        where T : notnull
        where U : notnull
        => FunctionRegistry.Register(name, fn);

    // -------------------------------------------------------------------------
    // Map — synchronous
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/> on ECS workers, blocking until done, and returns the
    /// results in input order.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in original item order.</returns>
    /// <exception cref="TacetPartialException">Some items failed, including when a worker died. Thrown after cleanup.</exception>
    /// <exception cref="TacetCostLimitException">Estimated cost exceeds <see cref="MapOptions.MaxCostUsd"/>.</exception>
    /// <exception cref="TacetQuotaException">The Fargate vCPU quota fits no worker.</exception>
    /// <exception cref="TacetTimeoutException"><see cref="MapOptions.Timeout"/> expired; the unfinished tasks were stopped.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; the unfinished tasks were stopped.</exception>
    /// <exception cref="TacetSetupException">No function registered under the name, or an AWS setup or config error.</exception>
    public static List<U> Map<T, U>(
        IEnumerable<T> items, string functionName, MapOptions? opts = null, CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.Map");
        return Session.RunAsync<T, U>(items, name, opts, ct).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Like <see cref="Map{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>, but finds the
    /// registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in original item order.</returns>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name.</exception>
    public static List<U> Map<T, U>(
        IEnumerable<T> items, Func<T, U> fn, MapOptions? opts = null, CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.Map");
        return Session.RunAsync<T, U>(items, name, opts, ct).GetAwaiter().GetResult();
    }

    // -------------------------------------------------------------------------
    // MapAsync — async/await
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/> on ECS workers and returns the results in input order.
    /// <typeparamref name="U"/> can't be inferred from a name, so give both type arguments.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in original item order.</returns>
    /// <exception cref="TacetPartialException">Some items failed, including when a worker died. Thrown after cleanup.</exception>
    /// <exception cref="TacetCostLimitException">Estimated cost exceeds <see cref="MapOptions.MaxCostUsd"/>.</exception>
    /// <exception cref="TacetQuotaException">The Fargate vCPU quota fits no worker.</exception>
    /// <exception cref="TacetTimeoutException"><see cref="MapOptions.Timeout"/> expired; the unfinished tasks were stopped.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled; the unfinished tasks were stopped.</exception>
    /// <exception cref="TacetSetupException">No function registered under the name, or an AWS setup or config error.</exception>
    public static async Task<List<U>> MapAsync<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.MapAsync");
        return await Session.RunAsync<T, U>(items, name, opts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Like <see cref="MapAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>,
    /// but finds the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Results in original item order.</returns>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name.</exception>
    public static async Task<List<U>> MapAsync<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.MapAsync");
        return await Session.RunAsync<T, U>(items, name, opts, ct).ConfigureAwait(false);
    }

    // -------------------------------------------------------------------------
    // MapTolerant — never throws TacetPartialException
    // -------------------------------------------------------------------------

    /// <summary>
    /// Like <see cref="MapAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>
    /// but never throws <see cref="TacetPartialException"/>. Returns one
    /// <see cref="TacetResult{U}"/> per input item — successful items carry their value;
    /// failed items carry an error message.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of per-item results.</returns>
    /// <exception cref="TacetCostLimitException">Estimated cost exceeds <see cref="MapOptions.MaxCostUsd"/>.</exception>
    /// <exception cref="TacetQuotaException">The Fargate vCPU quota fits no worker.</exception>
    /// <exception cref="TacetTimeoutException"><see cref="MapOptions.Timeout"/> expired; the unfinished tasks were stopped.</exception>
    /// <exception cref="TacetSetupException">No function registered under the name, or an AWS setup or config error.</exception>
    public static async Task<List<TacetResult<U>>> MapTolerantAsync<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull
        where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.MapTolerantAsync");
        return await Session.RunTolerantAsync<T, U>(items, name, opts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Like <see cref="MapTolerantAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>,
    /// but finds the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of per-item results.</returns>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name.</exception>
    public static async Task<List<TacetResult<U>>> MapTolerantAsync<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull
        where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.MapTolerantAsync");
        return await Session.RunTolerantAsync<T, U>(items, name, opts, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Blocking wrapper for
    /// <see cref="MapTolerantAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>.
    /// Never throws <see cref="TacetPartialException"/>.
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of per-item results.</returns>
    public static List<TacetResult<U>> MapTolerant<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull
        where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.MapTolerant");
        return Session.RunTolerantAsync<T, U>(items, name, opts, ct).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Like <see cref="MapTolerant{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>, but finds
    /// the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ordered list of per-item results.</returns>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name.</exception>
    public static List<TacetResult<U>> MapTolerant<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull
        where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.MapTolerant");
        return Session.RunTolerantAsync<T, U>(items, name, opts, ct).GetAwaiter().GetResult();
    }

    // -------------------------------------------------------------------------
    // MapStreamAsync — IAsyncEnumerable streaming
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/> on ECS workers and yields results as individual chunks
    /// complete, rather than waiting for all chunks to finish.
    ///
    /// <para>Results within a chunk are emitted in order, but chunks themselves
    /// may arrive out of order. Failed items are not yielded: after the last chunk, the
    /// sequence throws <see cref="TacetPartialException"/> with every item's result and
    /// error in input order. The same cost checks, quota, timeout and liveness checks
    /// apply as for <c>MapAsync</c>. If you stop enumerating early, the unfinished ECS
    /// tasks are stopped and the session's files are deleted.</para>
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="TacetSetupException">No function registered under the name. Thrown by this call, before enumeration.</exception>
    public static IAsyncEnumerable<U> MapStreamAsync<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.MapStreamAsync");
        return Session.StreamAsync<T, U>(items, name, opts, ct);
    }

    /// <summary>
    /// Like <see cref="MapStreamAsync{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>,
    /// but finds the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name. Thrown by this call, before enumeration.</exception>
    public static IAsyncEnumerable<U> MapStreamAsync<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.MapStreamAsync");
        return Session.StreamAsync<T, U>(items, name, opts, ct);
    }

    // -------------------------------------------------------------------------
    // MapChannel — System.Threading.Channels
    // -------------------------------------------------------------------------

    /// <summary>
    /// Runs the function registered as <paramref name="functionName"/> over
    /// <paramref name="items"/> on ECS workers and returns a <see cref="ChannelReader{T}"/>
    /// that produces results as chunks complete.
    ///
    /// <para>The channel is unbounded. It is completed when all chunks finish, or
    /// completed with the exception if the run fails, including the
    /// <see cref="TacetPartialException"/> that reports failed items after the last chunk.</para>
    /// </summary>
    /// <typeparam name="T">Input item type. Must be JSON-serializable.</typeparam>
    /// <typeparam name="U">Output result type. Must be JSON-serializable.</typeparam>
    /// <param name="items">Items to process.</param>
    /// <param name="functionName">The name used in <see cref="Register{T,U}"/>.</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A channel reader that yields results as workers complete.</returns>
    /// <exception cref="TacetSetupException">No function registered under the name. Thrown by this call.</exception>
    public static ChannelReader<U> MapChannel<T, U>(
        IEnumerable<T> items,
        string functionName,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.RequireRegistered(functionName, "Burst.MapChannel");
        return ToChannel(Session.StreamAsync<T, U>(items, name, opts, ct), ct);
    }

    /// <summary>
    /// Like <see cref="MapChannel{T,U}(IEnumerable{T}, string, MapOptions?, CancellationToken)"/>, but finds
    /// the registered name from <paramref name="fn"/>, the function you passed to
    /// <see cref="Register{T,U}"/>. <paramref name="fn"/> is not called locally.
    /// </summary>
    /// <param name="items">Items to process.</param>
    /// <param name="fn">The registered function (same delegate or method group).</param>
    /// <param name="opts">Optional burst configuration overrides.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A channel reader that yields results as workers complete.</returns>
    /// <exception cref="TacetSetupException"><paramref name="fn"/> can't be resolved to a registered name. Thrown by this call.</exception>
    public static ChannelReader<U> MapChannel<T, U>(
        IEnumerable<T> items,
        Func<T, U> fn,
        MapOptions? opts = null,
        CancellationToken ct = default)
        where T : notnull where U : notnull
    {
        var name = FunctionRegistry.ResolveName(fn, "Burst.MapChannel");
        return ToChannel(Session.StreamAsync<T, U>(items, name, opts, ct), ct);
    }

    // -------------------------------------------------------------------------
    // Internal helpers
    // -------------------------------------------------------------------------

    internal static ChannelReader<U> ToChannel<U>(IAsyncEnumerable<U> stream, CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<U>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
        });

        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (var result in stream.WithCancellation(ct).ConfigureAwait(false))
                    await channel.Writer.WriteAsync(result, ct).ConfigureAwait(false);
                channel.Writer.Complete();
            }
            catch (Exception ex)
            {
                channel.Writer.Complete(ex);
            }
        });

        return channel.Reader;
    }
}
