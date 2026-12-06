# Architecture

How tacet implements the burst-core contract, taken from its source. The full
cross-language contract is at
[burst-core.dev/burst-core/architecture](https://burst-core.dev/burst-core/architecture/).

## One binary, two roles

tacet is a library linked into your program, and the same program runs in two
places:

- **Client**, on your machine: calls `MapAsync` (or another map method), which
  writes the work to S3, launches ECS tasks and collects the results.
- **Worker**, inside each ECS task: the task definition sets `BURST_WORKER=1`,
  `Tacet.IsWorker` is true, and `Tacet.RunWorkerAsync()` processes one chunk.

Both roles must register the same functions under the same names, which is
why registration comes before the `IsWorker` check.

## What a map call does

For `MapAsync` and `MapTolerantAsync` (and the methods that call them):

1. Load `~/.burst/config.json` (or `BURST_CONFIG_PATH`) and fill unset
   `MapOptions` from it.
2. Estimate the hourly cost as
   `workers × (cpu × 0.04048 + memory_gb × 0.004445)` USD. Throw
   `TacetCostLimitException` if it exceeds `MaxCostUsd`; write the alert line
   to stderr if it exceeds `CostAlertUsd`.
3. Return an empty list if there are no items.
4. Generate a session ID `cs-{yyyyMMdd}-{8 hex}` (UTC date, 4 random bytes),
   for example `cs-20240101-abcd1234`.
5. Serialize each item to JSON and split the list into
   `min(Workers, item count)` contiguous chunks. When the items don't divide
   evenly, the first `count % chunks` chunks get one extra item.
6. Upload one task file per chunk, up to 20 uploads at a time.
7. Write the session manifest.
8. Find the default VPC (`isDefault=true`), its default-for-AZ subnets and its
   security group named `default`.
9. Register a task definition for the session.
10. Call `RunTask` once per chunk, all at once.
11. Poll each chunk's status file every 2 seconds until every chunk is `done`,
    `partial` or `failed`. There is no time limit other than the
    `CancellationToken`.
12. Download the result files of `done` and `partial` chunks and assemble the
    results in chunk order, which is input order.
13. Start a background task that deletes the session's task, result, status
    and error files, and return.

Step 13 runs only on success. After `TacetPartialException` or cancellation,
the files stay in S3. The cleanup task is not awaited, so it may not finish if
the process exits right after the call returns. The manifest is never deleted.

`MapStreamAsync` follows the same steps without step 2, and yields each chunk's
results as soon as its status is `done` or `partial` (step 12 per chunk).

## Serialization

Items and results are JSON, written with `System.Text.Json`. Property names
are left as declared in your types and matched case-insensitively on read.

A task file holds one chunk:

```json
{"items":[1,2,3],"function":"square","chunk_index":0}
```

A result file holds one entry per item in the chunk, with `null` in `results`
where the item failed and `null` in `errors` where it succeeded:

```json
{"results":[1,4,null],"errors":[null,null,"<exception message>"]}
```

The worker takes the function name from `BURST_FUNCTION_NAME`, not from the
task file's `function` field.

## S3 keys

All keys are under the `s3_bucket` from the config file. Task IDs are
`task-{index:0000}`: `task-0000`, `task-0001`, and so on.

| Key | Written by | Content |
|---|---|---|
| `sessions/{session-id}/manifest.json` | Client, once | Manifest JSON (`application/json`) |
| `sessions/{session-id}/tasks/{task-id}.task` | Client | Task payload JSON |
| `sessions/{session-id}/tasks/{task-id}.result` | Worker | Result payload JSON |
| `sessions/{session-id}/tasks/{task-id}.status` | Worker | `running`, then `done`, `partial` or `failed` |
| `sessions/{session-id}/tasks/{task-id}.error` | Worker | Error text, when the whole chunk failed |

A chunk is `done` when every item succeeded and `partial` when at least one
item threw. `failed` means the worker could not process the chunk at all (for
example, the function is not registered in the worker binary); the client then
marks every item in the chunk `"chunk {i} failed entirely"` and does not read
the `.error` file.

## Manifest

Written once, before workers launch, and not updated afterwards.

| Field | Value |
|---|---|
| `session_id` | The session ID |
| `language` | `"csharp"` |
| `status` | `"running"` |
| `tasks_total`, `chunk_count` | Number of chunks |
| `task_count` | Number of items |
| `tasks_complete`, `tasks_failed` | `0` |
| `workers_requested`, `workers_actual`, `workers_active` | `Workers` after config defaults (not capped at the chunk count) |
| `cpu`, `memory_gb`, `backend`, `spot`, `region` | Resolved options |
| `cost_estimate_per_hour` | The step 2 estimate |
| `cost_actual` | `0.0` |
| `created_at` | UTC time, ISO 8601 round-trip format |
| `env_hash` | `""` |
| `library_version` | `"0.1.0"` |

## Worker mode

Environment variables each worker receives:

| Variable | Set in | Value |
|---|---|---|
| `BURST_WORKER` | Task definition | `1` |
| `BURST_SESSION_ID` | Task definition | Session ID |
| `BURST_S3_BUCKET` | Task definition | `s3_bucket` |
| `BURST_REGION` | Task definition | Resolved region |
| `BURST_TASK_ID` | `RunTask` container override | `task-NNNN` for this chunk |
| `BURST_FUNCTION_NAME` | `RunTask` container override | The resolved function name |

`RunWorkerAsync` then:

1. Writes `running` to its status file.
2. If the function is not registered, writes the `.error` file and `failed`,
   and returns `1`.
3. Downloads and parses its task file (on failure: `.error`, `failed`, `1`).
4. Calls the function on each item in order, on one thread. An exception
   records `ex.Message` as that item's error and processing continues.
5. Uploads the result file, then writes `done` or `partial`, and returns `0`.

## ECS task definition and launch

One task definition is registered per session and is not deregistered
afterwards.

| Setting | Value |
|---|---|
| Family | `burst-{session-id}` |
| Network mode | `awsvpc` |
| Compatibility | `FARGATE` |
| CPU | `Cpu * 1024` units |
| Memory | `MemoryGb * 1024` MiB |
| Roles | `execution_role_arn`, `task_role_arn` from the config file |
| Runtime platform | `LINUX`, `ARM64` when `Arch` is `"arm64"`, otherwise `X86_64` |
| Container | Name `worker`, image `ImageUri`, essential, no command override |
| Logs | `awslogs`, group `/burst/workers`, stream prefix `burst`, `awslogs-create-group` = `true` |

Each `RunTask` call uses the `ecs_cluster` from the config file, the default
subnets and security group from step 8, and a public IP. On-demand tasks use
launch type `FARGATE`; with `Spot` they use the `FARGATE_SPOT` capacity
provider with weight 1. `Backend` does not change any of this.

## Worker image

tacet does not build, tag or push images. Workers run `MapOptions.ImageUri`,
or `{ecr_base_uri}/burst-workers-csharp:latest` when it is unset. The task
definition sets no command, so the image's entrypoint must start your program,
and the program must contain the same `Register` calls as the client. The
image architecture must match `Arch`. The repository ships no Dockerfile.

The burst-core CLI can push an image you build:
`burst-core image build --lang csharp --env-hash <tag> --dockerfile <path>`
pushes `{ecr_base_uri}/burst-workers-csharp:<tag>` and prints the URI, which
you then pass as `ImageUri`. It skips the build when that tag already exists,
so use a new tag for each change.

## Config file

tacet reads the file `burst-core setup` writes, at `~/.burst/config.json`, or
the path in `BURST_CONFIG_PATH`. It reads it on every map call and never
writes it. The keys and their defaults are listed under
[`TacetConfig`](api.md#tacetconfig).

## AWS calls

| Service | Client calls | Worker calls |
|---|---|---|
| S3 | `PutObject`, `GetObject`, `DeleteObjects` | `PutObject`, `GetObject` |
| EC2 | `DescribeVpcs`, `DescribeSubnets`, `DescribeSecurityGroups` | None |
| ECS | `RegisterTaskDefinition`, `RunTask` | None |

Clients use the AWS SDK for .NET default credential chain and the resolved
region. The S3 client uses path-style addressing and, when `AWS_ENDPOINT_URL`
is set, sends requests there; tacet does not set an endpoint on the EC2 or ECS
clients.

## Differences from the burst-core contract

| burst-core contract | tacet |
|---|---|
| Container name `burst-worker` | `worker` |
| `BURST_LANG` in the worker environment | Not set. tacet adds `BURST_WORKER` and `BURST_FUNCTION_NAME` |
| Image tagged with the environment hash | Default tag `latest`; manifest `env_hash` is empty |
| Manifest moves from `initializing` to `complete`, with actual cost | Written once as `running` and never updated |
| Status values `pending`, `running`, `done`, `failed` | `running`, `done`, `partial`, `failed` |
| Last chunk absorbs the remainder | The first chunks take one extra item each |
| Quota-aware launch in waves | All chunks launched at once; no quota check |
| Task definition deregistered after collection | Not deregistered |
| Detached sessions (`attach`, `status`, `collect`) | Not implemented |
| Standard cost and progress console output | Only the cost alert line |
