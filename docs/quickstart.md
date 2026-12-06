# Quickstart

This walk-through builds one console program that is both the client (on your
machine) and the worker (inside ECS). It assumes tacet is referenced
([Installation](installation.md)), `burst-core setup` has written
`~/.burst/config.json` ([setup](https://burst-core.dev/setup/)), and a worker
image of the program is in ECR ([Worker image](architecture.md#worker-image)).

The examples use top-level statements. The static class `Tacet` shares its
name with the `Tacet` namespace, so calls are written `Tacet.Tacet.MapAsync`.
`using static Tacet.Tacet;` also works.

## 1. Register the function

Workers look the function up by name, so every process that might be a worker
must register it.

```csharp
using Tacet;

Tacet.Tacet.Register("square", (int x) => x * x);
```

`Register<T, U>` takes a `Func<T, U>`. `T` and `U` go through
`System.Text.Json`, so use types it can serialize and deserialize. Registering
the same name again replaces the earlier function.

## 2. Route worker invocations

Right after registration, check whether this process is an ECS worker:

```csharp
if (Tacet.Tacet.IsWorker)
    Environment.Exit(await Tacet.Tacet.RunWorkerAsync());
```

`IsWorker` is true when `BURST_WORKER=1`, which tacet sets in the task
definition. `RunWorkerAsync` downloads this task's chunk, runs the registered
function on each item, uploads the results, and returns `0`, or `1` if the
worker itself failed. Registration has to happen before this line, because the
worker checks the registry.

## 3. Map over the items

```csharp
var items = Enumerable.Range(1, 100).ToList();
var opts = new MapOptions { Workers = 4 };

List<int> squares = await Tacet.Tacet.MapAsync<int, int>(items, "square", opts);
```

This overload takes the registered name as a string. With `Workers = 4`, tacet
splits the 100 items into 4 chunks, launches 4 Fargate tasks, polls S3 every
2 seconds until each chunk has a terminal status, and returns 100 results in
input order. Items within a chunk run one after another on that worker.

Unset `MapOptions` properties fall back to `~/.burst/config.json`; see
[`MapOptions`](api.md#mapoptions).

## 4. Pass a method instead of a name

The other entry points (`MapTolerantAsync`, `MapStreamAsync`, `MapChannel`,
`TacetPool.MapAsync`, `SelectBurstAsync`, `AsParallelBurst().SelectAsync`) take
a `Func<T, Task<U>>` instead of a name. tacet does not run that delegate. It
reads the delegate's method name and dispatches to the function registered
under that name. Pass a named method, and register under the same name:

```csharp
Tacet.Tacet.Register(nameof(Jobs.SquareAsync), (int x) => Jobs.Square(x));

List<int> squares = await Tacet.Tacet.MapAsync(items, Jobs.SquareAsync, opts);

static class Jobs
{
    public static int Square(int x) => x * x;

    // Passed to Map* only so tacet can read its name. It does not run.
    public static Task<int> SquareAsync(int x) => Task.FromResult(Square(x));
}
```

!!! warning
    A lambda resolves to the name of the method that contains it (`<Main` in
    top-level statements), not to any registered name, and the call throws
    `TacetSetupException`. The synchronous wrappers `Tacet.Map`,
    `Tacet.MapTolerant`, `SelectBurst`, `TacetPool.Map` and
    `AsParallelBurst().Select` wrap your delegate in a lambda of their own,
    so they always look up `"Map"`, `"MapTolerant"` or `"Select"`. See
    [How function names are resolved](api.md#how-function-names-are-resolved).

## 5. Handle partial failures

If any item throws on a worker, or a whole chunk fails, `MapAsync` throws
`TacetPartialException` after collecting every chunk. It carries per-item
results and errors in input order:

```csharp
using System.Text.Json;

try
{
    List<int> squares = await Tacet.Tacet.MapAsync<int, int>(items, "square", opts);
}
catch (TacetPartialException ex)
{
    Console.Error.WriteLine(ex.Message);   // tacet: 3/100 tasks failed
    for (int i = 0; i < ex.Errors.Count; i++)
    {
        if (ex.Errors[i] is string err)
            Console.Error.WriteLine($"item {i} failed: {err}");
        else
            Console.WriteLine($"item {i} = {ex.Results[i]!.Value.Deserialize<int>()}");
    }
}
```

`Results` holds raw `JsonElement?` values, so deserialize the ones you need.
An item's error is the worker exception's `Message`. If a whole chunk failed,
each of its items gets `"chunk {i} failed entirely"`.

To get a result per item without an exception, use `MapTolerantAsync`:

```csharp
List<TacetResult<int>> outcomes = await Tacet.Tacet.MapTolerantAsync(items, Jobs.SquareAsync, opts);
foreach (var (item, r) in items.Zip(outcomes))
    Console.WriteLine(r.IsSuccess ? $"{item} -> {r.Value}" : $"{item} failed: {r.Error}");
```

## 6. Cost limit and alert

Before uploading anything, tacet estimates the hourly cost of the workers:

```
workers × (cpu × $0.04048 + memory_gb × $0.004445)
```

These are fixed approximations of us-east-1 Fargate on-demand prices. They do
not change with region, Spot or architecture. Two options act on the estimate:

```csharp
var capped = new MapOptions { Workers = 50, Cpu = 4, MemoryGb = 8, MaxCostUsd = 5.00, CostAlertUsd = 2.00 };
try
{
    var squares = await Tacet.Tacet.MapAsync<int, int>(items, "square", capped);
}
catch (TacetCostLimitException ex)
{
    Console.Error.WriteLine($"refused: ${ex.EstimatedCost:F2}/hr > ${ex.Limit:F2}");
}
```

- `MaxCostUsd`: if the hourly estimate is higher, the call throws
  `TacetCostLimitException` (`tacet: estimated cost $9.87/hr exceeds limit $5.00`)
  and launches nothing.
- `CostAlertUsd`: if the hourly estimate is higher, tacet writes one line to
  stderr and continues:
  `tacet: cost alert — estimated $9.87/hr exceeds threshold $2.00/hr`.

That alert is the only cost output. tacet does not print progress or an
actual cost. `MapStreamAsync` and `MapChannel` skip both checks.

## 7. Time limits

tacet has no built-in timeout. If a worker stops without writing a terminal
status, the call keeps polling. Pass a cancellation token:

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
try
{
    var squares = await Tacet.Tacet.MapAsync<int, int>(items, "square", opts, cts.Token);
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("gave up waiting");
}
```

Cancellation raises `OperationCanceledException`, not `TacetTimeoutException`.
tacet does not stop ECS tasks it has launched, and the session's files stay in
S3. `Tacet.Map`, `Tacet.MapTolerant`, `TacetPool.Map` and `SelectBurst` take
no token.

## 8. Stream results

`MapStreamAsync` yields each chunk's results as soon as that chunk finishes:

```csharp
await foreach (var sq in Tacet.Tacet.MapStreamAsync(items, Jobs.SquareAsync, opts))
    Console.WriteLine(sq);
```

Chunks can arrive out of order. Failed items and failed chunks are skipped
without an exception, so you can get fewer results than items.
`MapChannel` does the same through a `ChannelReader<U>`.

## Next

- [API reference](api.md): every public method, type and exception.
- [Architecture](architecture.md): S3 keys, payloads, the task definition and
  the worker image.
