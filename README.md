# Tacet

Cloud bursting for .NET 10 — distribute CPU-intensive work across AWS ECS/Fargate workers with a single method call.

Tacet is the .NET member of the [burst family](https://burst-core.dev/): cloud bursting libraries for several languages that share one AWS backend and wire protocol, set up by [burst-core](https://github.com/scttfrdmn/burst-core).

## Install

Tacet targets `net10.0` and is not on NuGet yet, so build it from source. Either reference the project:

```bash
git clone https://github.com/scttfrdmn/tacet.git
dotnet add MyApp/MyApp.csproj reference tacet/src/Tacet/Tacet.csproj
```

or pack it into a local package source:

```bash
dotnet pack tacet/src/Tacet/Tacet.csproj -c Release -o ./local-packages
dotnet nuget add source "$PWD/local-packages" --name tacet-local
dotnet add MyApp/MyApp.csproj package Tacet --version 0.1.0
```

## Quickstart

```csharp
using Tacet;

// 1. Register your function at startup, in every process (before the IsWorker check)
Burst.Register("process", (MyInput input) => Process(input));

// 2. Route worker invocations
if (Burst.IsWorker)
    Environment.Exit(await Burst.RunWorkerAsync());

// 3. Distribute work by registered name — results come back in original order
List<MyOutput> results = await Burst.MapAsync<MyInput, MyOutput>(
    items,
    "process",
    new MapOptions { Workers = 8 }
);
```

The entry points are static methods on `Burst`, in the `Tacet` namespace.

## Function names

Workers never receive a delegate. They run the function registered under a name, so every map method takes that name:

```csharp
Burst.Register("square", (int x) => x * x);
List<int> squares = await Burst.MapAsync<int, int>(numbers, "square");
```

Each map method also has an overload that takes a `Func<T, U>` and finds the name it was registered under. Pass the same function you registered, either as the same delegate instance or as the same method group:

```csharp
static int Square(int x) => x * x;

Burst.Register<int, int>("square", Square);
List<int> squares = Burst.Map(numbers, Square);   // dispatches to "square"
```

A named method or local function registered under its own name (`Burst.Register("Square", ...)`) also resolves. A lambda that was not itself passed to `Register` can't be resolved, because its compiler-generated name matches no registration; the call throws `TacetSetupException` (step `resolve function`) before anything is uploaded. The function passed to a map method is never called locally.

## Configuration

Run `burst-core setup` once per account and region; it writes `~/.burst/config.json`. Set `BURST_CONFIG_PATH` to read a different file.

```json
{
  "region": "us-east-1",
  "s3_bucket": "burst-123456789012-us-east-1",
  "ecs_cluster": "burst-cluster",
  "ecr_base_uri": "123456789012.dkr.ecr.us-east-1.amazonaws.com",
  "execution_role_arn": "arn:aws:iam::123456789012:role/burst-execution-role",
  "task_role_arn": "arn:aws:iam::123456789012:role/burst-task-role",
  "default_cpu": 1,
  "default_memory_gb": 2,
  "default_workers": 4
}
```

## API Reference

### `Burst.Register<T, U>(name, fn)`

Registers a function under `name`. Must be called before any `Map*` call and before the `IsWorker` check. Both `T` and `U` must be JSON-serializable. Workers call `fn` synchronously.

### `Burst.IsWorker`

Returns `true` when the process is running inside an ECS worker container (`BURST_WORKER=1`). Check it right after your `Register` calls.

### `Burst.RunWorkerAsync()`

Executes the worker loop. Returns exit code `0` on success, `1` on failure. Pair with `IsWorker`:

```csharp
if (Burst.IsWorker)
    Environment.Exit(await Burst.RunWorkerAsync());
```

### `Burst.Map<T, U>(items, name, opts?, ct?)`

Synchronous blocking map. Distributes `items` across workers and returns results in order. Throws `TacetPartialException` if any item failed.

```csharp
List<int> doubled = Burst.Map<int, int>(numbers, "double");
```

### `Burst.MapAsync<T, U>(items, name, opts?, ct?)`

Async map. Preferred over `Map` in async contexts.

```csharp
List<Output> results = await Burst.MapAsync<Record, Output>(records, "process");
```

### `Burst.MapTolerant<T, U>` / `Burst.MapTolerantAsync<T, U>`

Like `Map` / `MapAsync`, but never throw `TacetPartialException`. They return one `TacetResult<U>` per item, with either `Value` or `Error` set.

### `Burst.MapStreamAsync<T, U>(items, name, opts?, ct?)`

Returns `IAsyncEnumerable<U>`. Yields results as chunks complete; chunks can arrive out of order. Failed items are not yielded: once every chunk is in, the stream throws `TacetPartialException` carrying every item's result or error, as `Map` does. Leaving the loop early (`break`, an exception, disposal) stops the workers that are still running and deletes the session's task files.

```csharp
await foreach (var result in Burst.MapStreamAsync<int, int>(items, "square"))
    Console.WriteLine(result);
```

### `Burst.MapChannel<T, U>(items, name, opts?, ct?)`

Returns an unbounded `ChannelReader<U>`. Results are written to the channel as chunks complete. Useful for producer-consumer pipelines. If an item fails, or the run fails, the channel completes with that exception, so `ReadAllAsync` throws it after the last result.

```csharp
var reader = Burst.MapChannel<int, int>(items, "square");
await foreach (var result in reader.ReadAllAsync())
    await sink.WriteAsync(result);
```

Every method above also has the `Func<T, U>` overload described in [Function names](#function-names).

## What a run does

1. Loads the config and checks `MaxCostUsd`, before any AWS call. Empty input returns at once, without reading the config.
2. Reads the Fargate vCPU quota (`L-3032A538` on-demand, `L-36FBB829` Spot). Set `fargate_quota_vcpu` in the config to skip the lookup. If fewer workers fit than you asked for, it prints a warning and uses that many. If none fit, it throws `TacetQuotaException` before uploading anything. If the quota can't be read, it uses every requested worker.
3. Splits the items into one chunk per worker, uploads them, registers a task definition and launches the workers. If a launch fails, the workers already running are stopped.
4. Polls each chunk's status file. Every 15 seconds it asks ECS about the workers that haven't finished. A worker that stopped without finishing (out of memory, Spot interruption, a crash) fails its chunk with the ECS reason, e.g. `ECS task stopped: OutOfMemoryError: Container killed due to memory usage (exit 137)`, and every item in the chunk carries that error.
5. Collects the results, marks the session `complete` in its manifest, deletes the task files and deregisters the task definition. The cleanup finishes before the call returns.

If the run times out (`MapOptions.Timeout`) or is cancelled, it stops the workers still running, deregisters the task definition and marks the session `failed`, then throws `TacetTimeoutException` or `OperationCanceledException`. The task files stay in S3 so you can inspect them. There is no default timeout.

Progress goes to standard output in the format every burst library uses:

```
🚀 Starting burst cluster with 4 workers
💰 Estimated cost: ~$0.20/hour
📊 Processing 1000 items with 4 workers
📦 Created 4 chunks (avg 250 items per chunk)
🚀 Submitting tasks...
✓ Submitted 4 tasks
⏳ Progress: 2/4 tasks (15.3s elapsed)
⏳ Progress: 4/4 tasks (31.0s elapsed)
✓ Completed in 31.2s
💰 Actual cost: $0.00
```

Besides what `burst-core setup` needs, your AWS identity needs `s3:PutObject`, `s3:GetObject`, `s3:DeleteObject`, `ecs:RegisterTaskDefinition`, `ecs:DeregisterTaskDefinition`, `ecs:RunTask`, `ecs:DescribeTasks`, `ecs:StopTask`, `iam:PassRole` on the two burst roles, `ec2:DescribeVpcs`, `ec2:DescribeSubnets`, `ec2:DescribeSecurityGroups` and `servicequotas:GetServiceQuota`.

## LINQ Extensions

```csharp
using Tacet;

// SelectBurst — synchronous
List<int> results = myList.SelectBurst<int, int>("double");

// SelectBurstAsync — async
List<int> results = await myList.SelectBurstAsync<int, int>("compute");

// AsParallelBurst — fluent builder
List<MyResult> results = await myList
    .AsParallelBurst(new MapOptions { Workers = 16 })
    .Select<MyResult>("transform");
```

## Pool — Reuse Options Across Jobs

`TacetPool` holds default `MapOptions`; per-call options override them property by property.

```csharp
using var pool = new TacetPool(new MapOptions { Workers = 8, Cpu = 2, Spot = true });

var r1 = await pool.MapAsync<int, int>(batch1, "process");
var r2 = await pool.MapAsync<int, int>(batch2, "process");
```

## MapOptions

| Property | Type | Default | Description |
|---|---|---|---|
| `Workers` | `int?` | config | Number of ECS workers |
| `Cpu` | `int?` | config | vCPUs per worker (Fargate: 1, 2, 4, 8, 16) |
| `MemoryGb` | `int?` | config | Memory per worker in GB |
| `Backend` | `string?` | `"fargate"` | Compute backend |
| `Spot` | `bool?` | config | Use Fargate Spot |
| `MaxCostUsd` | `double?` | config | Max estimated cost per hour; throws `TacetCostLimitException` before any AWS call |
| `CostAlertUsd` | `double?` | config | Print a warning if the estimated cost per hour exceeds this |
| `Timeout` | `TimeSpan?` | none | Stop the run and throw `TacetTimeoutException` after this long |
| `Region` | `string?` | config | AWS region override |
| `Arch` | `string` | `"amd64"` | Worker CPU arch: `"amd64"` or `"arm64"` |
| `ImageUri` | `string?` | auto | ECR image URI override |

## Exceptions

| Exception | When |
|---|---|
| `TacetPartialException` | Some tasks failed; `Results`/`Errors` carry per-item details |
| `TacetCostLimitException` | Estimated cost exceeds `MaxCostUsd` |
| `TacetQuotaException` | The Fargate vCPU quota fits no worker; `QuotaName`/`QuotaValue` say which quota |
| `TacetTimeoutException` | `MapOptions.Timeout` elapsed; `Status` has the session's progress. Cancellation raises `OperationCanceledException` |
| `TacetSetupException` | Config missing, AWS permission error, or function not registered or not resolvable |

## License

Apache-2.0
