# tacet

Parallel map for .NET, run on ECS Fargate workers in your AWS account.

tacet takes a collection, splits it into chunks, and runs a registered C#
function over each chunk in its own ECS Fargate task. Results come back as a
`List<U>` in input order. It stands in for a local `Select` over a collection,
or PLINQ's `AsParallel().Select(...)`, when the work is CPU-bound and too large
for one machine. Your program is also the worker: the same binary, started
inside an ECS task with `BURST_WORKER=1`, runs the function and writes results
to S3.

## Install

tacet is not on NuGet yet. Build it from source and reference the project:

```bash
git clone https://github.com/scttfrdmn/tacet.git
dotnet add MyApp/MyApp.csproj reference tacet/src/Tacet/Tacet.csproj
```

It targets `net10.0`. See [Installation](installation.md) for the local
package option and the AWS prerequisites.

## Quick example

```csharp
using Tacet;

// Register the function workers run, before the worker check.
Tacet.Tacet.Register("square", (int x) => x * x);

// Inside an ECS task, run the worker loop and exit.
if (Tacet.Tacet.IsWorker)
    Environment.Exit(await Tacet.Tacet.RunWorkerAsync());

// On your machine: fan out, then collect results in input order.
var items = Enumerable.Range(1, 100).ToList();
List<int> squares = await Tacet.Tacet.MapAsync<int, int>(
    items, "square", new MapOptions { Workers = 4 });
```

The static class `Tacet` has the same name as its namespace, so outside the
`Tacet` namespace write `Tacet.Tacet.MapAsync(...)` (or add
`using static Tacet.Tacet;`). The [Quickstart](quickstart.md) covers
partial failures, cost limits and cancellation.

## How it fits

tacet is the C# client of [burst-core](https://burst-core.dev/). `burst-core
setup` creates the shared AWS resources (S3 bucket, IAM roles, ECR, ECS
cluster) and writes `~/.burst/config.json`; tacet reads that file, writes task
files to S3, and launches one ECS Fargate task per chunk in your AWS account.
Workers read their task from S3 and write results back. tacet talks only to
AWS (S3, ECS, EC2) with your credentials; there is no tacet service. The S3 layout follows the burst-core contract, with the
differences listed in [Architecture](architecture.md).

Part of the [burst family](https://burst-core.dev/).
