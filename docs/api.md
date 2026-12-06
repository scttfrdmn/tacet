# API reference

Everything below is in the `Tacet` namespace. The main entry points are static
methods on the static class `Tacet`. Because the class and the namespace share
a name, code outside the namespace calls them as `Tacet.Tacet.MapAsync(...)`
or adds `using static Tacet.Tacet;`.

Every generic map method constrains its type parameters with
`where T : notnull where U : notnull`. Items and results go through
`System.Text.Json` with case-insensitive property matching and default
(unchanged) property names.

## How function names are resolved

Workers never receive your delegate. They receive a function name (in the
`BURST_FUNCTION_NAME` environment variable) and call whatever was passed to
[`Register`](#tacetregistert-ustring-name-funct-u-fn) under that name. Each
map call finds the name like this:

| Call | Name looked up |
|---|---|
| `Tacet.MapAsync<T, U>(items, "name", ...)` | `"name"` |
| `MapAsync`, `MapTolerantAsync`, `MapStreamAsync`, `MapChannel`, `TacetPool.MapAsync`, `SelectBurstAsync`, `AsyncBurstQuery<T>.SelectAsync`, given a named method | The method's name, for example `SquareAsync` |
| The same calls, given a lambda | The name of the method that contains the lambda, taken from the compiler-generated name: `<Main` in top-level statements |
| `Tacet.Map`, `TacetPool.Map`, `SelectBurst` | Always `"Map"` |
| `Tacet.MapTolerant` | Always `"MapTolerant"` |
| `AsyncBurstQuery<T>.Select` | Always `"Select"` |

The last three rows wrap your delegate in a lambda inside tacet before the
name is read, so the delegate you pass has no effect on what runs. Prefer the
string overload of `MapAsync`, or a named method registered under
`nameof(...)`.

If nothing is registered under the name, the call throws
`TacetSetupException` with `Step` set to `"resolve function"`, before reading
the config file or calling AWS.

## `Tacet.Register<T, U>(string name, Func<T, U> fn)`

Registers `fn` under `name` in a process-wide, thread-safe registry.
Registering a name again replaces the earlier function. Call it before the
`IsWorker` check and before any map call.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `name` | `string` | required | Name that map calls and workers use to find the function |
| `fn` | `Func<T, U>` | required | The function workers run on each item |

On a worker, each item is deserialized to `T`, passed to `fn`, and the return
value serialized from `U`. An exception from `fn` becomes that item's error
message. Returns nothing.

## `Tacet.IsWorker`

`public static bool IsWorker { get; }`. True when the environment variable
`BURST_WORKER` is `"1"`. tacet sets it in every worker's task definition.

## `Tacet.RunWorkerAsync()`

Runs one worker: reads its chunk from S3, calls the registered function on each
item in order, writes the result file and a status. Returns `Task<int>`: `0`
when the worker finished (even if some items failed), `1` when the worker
itself failed (missing environment variable, function not registered, task
download or parse failure, result serialization failure). It does not throw;
on failure it writes `tacet worker fatal error: {exception}` to stderr.

```csharp
if (Tacet.Tacet.IsWorker)
    Environment.Exit(await Tacet.Tacet.RunWorkerAsync());
```

It reads `BURST_SESSION_ID`, `BURST_TASK_ID`, `BURST_FUNCTION_NAME`,
`BURST_S3_BUCKET` and `BURST_REGION`. See
[Worker mode](architecture.md#worker-mode).

## `Tacet.MapAsync<T, U>(IEnumerable<T> items, string functionName, MapOptions? opts = null, CancellationToken ct = default)`

Runs the function registered as `functionName` over `items` on ECS workers and
returns the results in input order. `U` cannot be inferred from a string, so
give both type arguments.

| Parameter | Type | Default | Meaning |
|---|---|---|---|
| `items` | `IEnumerable<T>` | required | Items to process. Enumerated once. |
| `functionName` | `string` | required | Name used in `Register` |
| `opts` | `MapOptions?` | `null` | Per-call overrides of the config file; see [`MapOptions`](#mapoptions) |
| `ct` | `CancellationToken` | `default` | Cancels uploads, launches and polling |

Returns `Task<List<U>>`. An empty `items` returns an empty list without
calling AWS, after the config file is read and the cost check runs.

Throws:

- `TacetSetupException`: no function registered under the name; config file
  missing or invalid; no default VPC, default subnets or default security
  group; task definition registration failed; `RunTask` reported a failure.
- `TacetCostLimitException`: estimated hourly cost exceeds `MaxCostUsd`.
  Nothing is uploaded or launched.
- `TacetPartialException`: at least one item or chunk failed. Thrown after
  every chunk has a terminal status.
- `OperationCanceledException`: `ct` was cancelled.
- AWS SDK exceptions from S3, EC2 and ECS calls are not wrapped and propagate
  as they are, except during task definition registration.

## `Tacet.MapAsync<T, U>(IEnumerable<T> items, Func<T, Task<U>> fn, MapOptions? opts = null, CancellationToken ct = default)`

Same as the string overload, but the function name comes from `fn`'s method
name ([how](#how-function-names-are-resolved)). `fn` is not called.

```csharp
Tacet.Tacet.Register(nameof(Jobs.SquareAsync), (int x) => Jobs.Square(x));
List<int> squares = await Tacet.Tacet.MapAsync(items, Jobs.SquareAsync);
```

Returns `Task<List<U>>`. Throws the same exceptions as the string overload.

## `Tacet.Map<T, U>(IEnumerable<T> items, Func<T, U> fn, MapOptions? opts = null)`

Blocking wrapper over `MapAsync` (`GetAwaiter().GetResult()`, so exceptions
are not wrapped in `AggregateException`). Returns `List<U>`.

It always dispatches to the function registered as `"Map"`, whatever `fn` is
([why](#how-function-names-are-resolved)). It takes no cancellation token and
waits until every chunk has a terminal status.

## `Tacet.MapTolerantAsync<T, U>(IEnumerable<T> items, Func<T, Task<U>> fn, MapOptions? opts = null, CancellationToken ct = default)`

Like `MapAsync` with a delegate, but never throws `TacetPartialException`.
Returns `Task<List<TacetResult<U>>>`, one entry per item in input order. A
failed item's `Error` is the worker exception's message, `"chunk {i} failed
entirely"` when its whole chunk failed, or `"null result"` when the result
deserialized to null.

Still throws `TacetSetupException`, `TacetCostLimitException`,
`OperationCanceledException` and AWS SDK exceptions as `MapAsync` does. There
is no string-name overload; pass a named method.

## `Tacet.MapTolerant<T, U>(IEnumerable<T> items, Func<T, U> fn, MapOptions? opts = null)`

Blocking wrapper over `MapTolerantAsync`. Returns `List<TacetResult<U>>`. It
always dispatches to the function registered as `"MapTolerant"`
([why](#how-function-names-are-resolved)) and takes no cancellation token.

## `Tacet.MapStreamAsync<T, U>(IEnumerable<T> items, Func<T, Task<U>> fn, MapOptions? opts = null, CancellationToken ct = default)`

Returns `IAsyncEnumerable<U>`. Launches the same workers as `MapAsync`, then
polls every 2 seconds and yields a chunk's results as soon as that chunk is
done. Results within a chunk are in order; chunks can arrive out of order.

Differences from `MapAsync`:

- No `MaxCostUsd` check and no cost alert.
- Failed items and failed chunks are skipped. No `TacetPartialException` is
  thrown, so the sequence can be shorter than `items`.
- S3 cleanup runs only if you enumerate to the end.

```csharp
await foreach (var sq in Tacet.Tacet.MapStreamAsync(items, Jobs.SquareAsync, opts))
    Console.WriteLine(sq);
```

## `Tacet.MapChannel<T, U>(IEnumerable<T> items, Func<T, Task<U>> fn, MapOptions? opts = null)`

Runs `MapStreamAsync` on a background task and writes each result to an
unbounded channel. Returns `ChannelReader<U>`. The channel completes when the
stream ends, or completes with the exception if the stream throws (including
`TacetSetupException` for an unregistered name), so the exception surfaces
from `ReadAllAsync` or `ReadAsync`. Same limits as `MapStreamAsync`, and no
cancellation token.

```csharp
var reader = Tacet.Tacet.MapChannel(items, Jobs.SquareAsync, opts);
await foreach (var sq in reader.ReadAllAsync())
    Console.WriteLine(sq);
```

## `TacetResult<U>`

`public readonly record struct TacetResult<U>(U? Value, string? Error)`. One
item's outcome from `MapTolerantAsync` or `MapTolerant`.

| Member | Type | Meaning |
|---|---|---|
| `Value` | `U?` | The result when the item succeeded; `default` otherwise |
| `Error` | `string?` | The error message when the item failed; `null` otherwise |
| `IsSuccess` | `bool` | `Error is null` |
| `Success(U value)` | `static TacetResult<U>` | Builds a successful result |
| `Failure(string error)` | `static TacetResult<U>` | Builds a failed result |

## `MapOptions`

`public sealed class MapOptions`. Per-call overrides. Every property is
nullable; `null` means "use the config file value", and the config file's own
defaults apply when a key is missing from the file.

| Property | Type | When null | Meaning |
|---|---|---|---|
| `Workers` | `int?` | `default_workers` (4) | Number of chunks and ECS tasks, capped at the item count |
| `Cpu` | `int?` | `default_cpu` (1) | vCPUs per worker. Sent to ECS as `Cpu * 1024` CPU units |
| `MemoryGb` | `int?` | `default_memory_gb` (2) | Memory per worker. Sent to ECS as `MemoryGb * 1024` MiB |
| `Backend` | `string?` | `backend` (`"fargate"`) | Written to the manifest only. Tasks always launch on Fargate |
| `Spot` | `bool?` | `spot` (false) | `true` launches through the `FARGATE_SPOT` capacity provider |
| `MaxCostUsd` | `double?` | `max_cost_per_job` (0) | Refuse to launch if the estimated hourly cost exceeds this. 0 disables |
| `CostAlertUsd` | `double?` | `cost_alert_threshold` (0) | Write a stderr warning if the estimated hourly cost exceeds this. 0 disables |
| `Region` | `string?` | `region` (`"us-east-1"`) | Region for the S3, ECS and EC2 clients and for workers. The bucket and ECR base URI still come from the config file |
| `ImageUri` | `string?` | `{ecr_base_uri}/burst-workers-csharp:latest` | Worker container image |
| `Arch` | `string?` | `"amd64"` | `"arm64"` sets the task's CPU architecture to ARM64; any other value means X86_64. The image must match |

tacet does not validate `Cpu` or `MemoryGb`. If ECS rejects the resulting task
definition, the call throws `TacetSetupException` with `Step` set to
`"register task definition"`.

## `TacetPool(MapOptions? opts = null)`

`public sealed class TacetPool : IDisposable`. Holds a set of default options
for repeated map calls. Per-call options are merged over the pool's: each
non-null property of the call's `MapOptions` wins. The config file is still
read on every call.

```csharp
using var pool = new TacetPool(new MapOptions { Workers = 8, Cpu = 2, Spot = true });
var r1 = await pool.MapAsync(batch1, Jobs.SquareAsync);
var r2 = await pool.MapAsync(batch2, Jobs.SquareAsync, new MapOptions { Workers = 16 });
```

## `TacetPool.MapAsync<T, U>(IEnumerable<T> items, Func<T, Task<U>> fn, MapOptions? callOpts = null, CancellationToken ct = default)`

Calls `Tacet.MapAsync(items, fn, merged, ct)`. Returns `Task<List<U>>`.
Throws what `MapAsync` throws, and `ObjectDisposedException` after `Dispose`.
There is no string-name overload.

## `TacetPool.Map<T, U>(IEnumerable<T> items, Func<T, U> fn, MapOptions? callOpts = null)`

Calls `Tacet.Map(items, fn, merged)`. Returns `List<U>`. Like `Tacet.Map`, it
always dispatches to the function registered as `"Map"`. Throws
`ObjectDisposedException` after `Dispose`.

## `TacetPool.Dispose()`

Marks the pool disposed. It holds no AWS resources; later `Map` and
`MapAsync` calls throw `ObjectDisposedException`.

## `SelectBurst<T, U>(this IEnumerable<T> source, Func<T, U> fn, MapOptions? opts = null)`

Extension method in `TacetLinqExtensions`. Calls `Tacet.Map(source, fn, opts)`
and returns `List<U>`. Like `Tacet.Map`, it always dispatches to the function
registered as `"Map"`.

## `SelectBurstAsync<T, U>(this IEnumerable<T> source, Func<T, Task<U>> fn, MapOptions? opts = null, CancellationToken ct = default)`

Extension method. Calls `Tacet.MapAsync(source, fn, opts, ct)` and returns
`Task<List<U>>`.

```csharp
List<int> squares = await items.SelectBurstAsync(Jobs.SquareAsync, opts);
```

## `AsParallelBurst<T>(this IEnumerable<T> source, MapOptions? opts = null)`

Extension method. Copies `source` into a list immediately and returns an
`AsyncBurstQuery<T>` holding it and `opts`.

```csharp
List<int> squares = await items
    .AsParallelBurst(new MapOptions { Workers = 16 })
    .SelectAsync(Jobs.SquareAsync);
```

## `AsyncBurstQuery<T>.WithOptions(MapOptions opts)`

Replaces the query's options (no merge) and returns the same query.

## `AsyncBurstQuery<T>.SelectAsync<U>(Func<T, Task<U>> fn, CancellationToken ct = default)`

Calls `Tacet.MapAsync(items, fn, opts, ct)` and returns `Task<List<U>>`.

## `AsyncBurstQuery<T>.Select<U>(Func<T, U> fn, CancellationToken ct = default)`

Returns `Task<List<U>>`. It wraps `fn` in a lambda before calling
`Tacet.MapAsync`, so it always dispatches to the function registered as
`"Select"` ([why](#how-function-names-are-resolved)).

## `TacetConfig`

`public sealed class TacetConfig`. The contents of `~/.burst/config.json`,
which `burst-core setup` writes. Every map call loads it.

| JSON key | Property | Type | Default if missing | Used for |
|---|---|---|---|---|
| `region` | `Region` | `string` | `"us-east-1"` | AWS region |
| `s3_bucket` | `S3Bucket` | `string` | `""` | Bucket for session files |
| `ecs_cluster` | `EcsCluster` | `string` | `"burst-cluster"` | Cluster for `RunTask` |
| `ecr_base_uri` | `EcrBaseUri` | `string` | `""` | Base of the default image URI |
| `execution_role_arn` | `ExecutionRoleArn` | `string` | `""` | Task execution role |
| `task_role_arn` | `TaskRoleArn` | `string` | `""` | Task role (S3 access from workers) |
| `default_cpu` | `DefaultCpu` | `int` | `1` | Default for `MapOptions.Cpu` |
| `default_memory_gb` | `DefaultMemoryGb` | `int` | `2` | Default for `MapOptions.MemoryGb` |
| `default_workers` | `DefaultWorkers` | `int` | `4` | Default for `MapOptions.Workers` |
| `max_cost_per_job` | `MaxCostPerJob` | `double` | `0` | Default for `MapOptions.MaxCostUsd` |
| `cost_alert_threshold` | `CostAlertThreshold` | `double` | `0` | Default for `MapOptions.CostAlertUsd` |
| `backend` | `Backend` | `string` | `"fargate"` | Default for `MapOptions.Backend` |
| `spot` | `Spot` | `bool` | `false` | Default for `MapOptions.Spot` |
| `fargate_quota_vcpu` | `FargateQuotaVcpu` | `double` | `0` | Read, but not used by the current source |

Keys match case-insensitively, and JSON comments are skipped.

## `TacetConfig.Load()`

Reads the file named by `BURST_CONFIG_PATH`, or `~/.burst/config.json` when
that variable is unset or empty. Returns `TacetConfig`. Throws
`TacetSetupException` (`Step` = `"load config"`) if the file is missing,
unreadable, not valid JSON, or deserializes to null.

## Exceptions

All tacet exceptions derive from the abstract `TacetException : Exception`.
They correspond to the burst-core error types as follows:

| burst-core type | tacet type | Fields | Thrown by the current source |
|---|---|---|---|
| `BurstSetupError` | `TacetSetupException` | `Step`, `Cause`, `Remediation` | Yes |
| `BurstPartialError` | `TacetPartialException` | `Results`, `Errors`, `FailedCount`, `SuccessCount` | Yes, by `MapAsync`, `Map` and their wrappers |
| `BurstCostLimitError` | `TacetCostLimitException` | `Limit`, `EstimatedCost` (no partial results) | Yes, before launch |
| `BurstQuotaError` | `TacetQuotaException` | `RequestedWorkers`, `ActualWorkers` (no quota name or value) | No |
| `BurstTimeoutError` | `TacetTimeoutException` | `SessionId` | No; cancellation raises `OperationCanceledException` |

## `TacetSetupException`

Config, function lookup or AWS provisioning failed.

| Property | Type | Meaning |
|---|---|---|
| `Step` | `string` | The step that failed on the client: `"resolve function"`, `"load config"`, `"discover VPC"`, `"discover VPC subnets"`, `"discover security group"`, `"register task definition"` or `"launch worker"` |
| `Cause` | `string` | What went wrong, including the AWS error text where there is one |
| `Remediation` | `string` | A suggested fix |

`Message` is `tacet setup failed at "{Step}": {Cause} — {Remediation}`.

## `TacetPartialException`

Some items failed. Thrown after all chunks finish.

| Property | Type | Meaning |
|---|---|---|
| `Results` | `IReadOnlyList<JsonElement?>` | One entry per item, in input order; `null` where the item failed. Deserialize with `JsonElement.Deserialize<U>()` |
| `Errors` | `IReadOnlyList<string?>` | One entry per item; `null` where the item succeeded |
| `FailedCount` | `int` | Items that failed |
| `SuccessCount` | `int` | Items that succeeded |

`Message` is `tacet: {FailedCount}/{FailedCount + SuccessCount} tasks failed`,
where both counts are items.

## `TacetCostLimitException`

The estimated hourly cost exceeds `MaxCostUsd`; nothing was launched.

| Property | Type | Meaning |
|---|---|---|
| `Limit` | `double` | The `MaxCostUsd` in effect |
| `EstimatedCost` | `double` | The estimated cost per hour, in USD |

`Message` is `tacet: estimated cost ${EstimatedCost:F2}/hr exceeds limit ${Limit:F2}`.

## `TacetQuotaException`

Defined with `RequestedWorkers` and `ActualWorkers` (`int`) and the message
`tacet: quota limited to {actual} workers (requested {requested})`. The
current source never throws it and does not check Fargate quotas.

## `TacetTimeoutException`

Defined with `SessionId` (`string`) and the message
`tacet: session {sessionId} timed out`. The current source never throws it.
A cancelled `CancellationToken` raises `OperationCanceledException`.
