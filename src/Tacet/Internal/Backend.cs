using Amazon;
using Amazon.EC2;
using Amazon.EC2.Model;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.ServiceQuotas;
using Amazon.ServiceQuotas.Model;
using Ec2Filter = Amazon.EC2.Model.Filter;
using EcsCpuArch = Amazon.ECS.CPUArchitecture;
using EcsKvp = Amazon.ECS.Model.KeyValuePair;
using Task = System.Threading.Tasks.Task;

namespace Tacet.Internal;

/// <summary>Default-VPC networking for worker tasks.</summary>
internal sealed record NetworkConfig(IReadOnlyList<string> Subnets, string SecurityGroup);

/// <summary>What a session's ECS task definition contains.</summary>
internal sealed record TaskDefinitionSpec(
    string Family,
    int Cpu,
    int MemoryGb,
    string Arch,
    string ImageUri,
    IReadOnlyDictionary<string, string> Environment);

/// <summary>One worker launch: chunk <see cref="TaskId"/> of session <see cref="SessionId"/>.</summary>
internal sealed record RunTaskSpec(
    string TaskDefinitionArn,
    string SessionId,
    string TaskId,
    string FunctionName,
    bool Spot,
    NetworkConfig Network);

/// <summary>One container's exit state, from DescribeTasks.</summary>
internal sealed record EcsContainerState(string? Reason, int? ExitCode);

/// <summary>ECS's view of one worker task, from DescribeTasks.</summary>
internal sealed record EcsTaskState(
    string TaskArn,
    string LastStatus,
    string? StopCode,
    string? StoppedReason,
    IReadOnlyList<EcsContainerState> Containers);

/// <summary>
/// The AWS operations a session performs. <see cref="AwsBackend"/> implements them with
/// the AWS SDK; unit tests substitute an in-memory fake.
/// </summary>
internal interface IBurstBackend : IDisposable
{
    /// <summary>Writes an object to the session bucket.</summary>
    Task PutObjectAsync(string key, string body, string contentType, CancellationToken ct);

    /// <summary>Reads an object from the session bucket; null if it doesn't exist.</summary>
    Task<string?> GetObjectAsync(string key, CancellationToken ct);

    /// <summary>Deletes objects from the session bucket. Missing keys are not an error.</summary>
    Task DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken ct);

    /// <summary>Reads a Fargate vCPU quota (service code <c>fargate</c>). Throws if it can't be read.</summary>
    Task<double> GetFargateVcpuQuotaAsync(string quotaCode, CancellationToken ct);

    /// <summary>Finds the default VPC's default subnets and its <c>default</c> security group.</summary>
    Task<NetworkConfig> DiscoverNetworkAsync(CancellationToken ct);

    /// <summary>Registers a task definition and returns its ARN.</summary>
    Task<string> RegisterTaskDefinitionAsync(TaskDefinitionSpec spec, CancellationToken ct);

    /// <summary>Launches one worker task and returns its ARN.</summary>
    /// <exception cref="TacetSetupException">ECS reported a launch failure.</exception>
    Task<string> RunTaskAsync(RunTaskSpec spec, CancellationToken ct);

    /// <summary>Describes tasks by ARN. Tasks ECS no longer knows about are omitted.</summary>
    Task<IReadOnlyList<EcsTaskState>> DescribeTasksAsync(IReadOnlyList<string> taskArns, CancellationToken ct);

    /// <summary>Stops a task.</summary>
    Task StopTaskAsync(string taskArn, string reason, CancellationToken ct);

    /// <summary>Deregisters a task definition revision.</summary>
    Task DeregisterTaskDefinitionAsync(string taskDefinitionArn, CancellationToken ct);
}

/// <summary>
/// <see cref="IBurstBackend"/> on the AWS SDK for .NET, for one region, bucket and cluster.
/// </summary>
internal sealed class AwsBackend : IBurstBackend
{
    private readonly ResolvedOptions _r;
    private readonly AmazonS3Client _s3;
    private readonly AmazonECSClient _ecs;
    private readonly AmazonEC2Client _ec2;
    private readonly AmazonServiceQuotasClient _quotas;

    internal AwsBackend(ResolvedOptions r)
    {
        _r = r;
        _s3 = AwsHelpers.BuildS3Client(r.Region);
        _ecs = AwsHelpers.BuildEcsClient(r.Region);
        _ec2 = AwsHelpers.BuildEc2Client(r.Region);
        _quotas = new AmazonServiceQuotasClient(RegionEndpoint.GetBySystemName(r.Region));
    }

    public void Dispose()
    {
        _s3.Dispose();
        _ecs.Dispose();
        _ec2.Dispose();
        _quotas.Dispose();
    }

    // -------------------------------------------------------------------------
    // S3
    // -------------------------------------------------------------------------

    public async Task PutObjectAsync(string key, string body, string contentType, CancellationToken ct)
    {
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName  = _r.S3Bucket,
            Key         = key,
            ContentBody = body,
            ContentType = contentType,
        }, ct).ConfigureAwait(false);
    }

    public async Task<string?> GetObjectAsync(string key, CancellationToken ct)
    {
        try
        {
            using var resp = await _s3.GetObjectAsync(_r.S3Bucket, key, ct).ConfigureAwait(false);
            using var reader = new StreamReader(resp.ResponseStream);
            return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DeleteObjectsAsync(IReadOnlyList<string> keys, CancellationToken ct)
    {
        // DeleteObjects takes at most 1000 keys per request.
        for (int start = 0; start < keys.Count; start += 1000)
        {
            var batch = keys.Skip(start).Take(1000).Select(k => new KeyVersion { Key = k }).ToList();
            await _s3.DeleteObjectsAsync(new DeleteObjectsRequest
            {
                BucketName = _r.S3Bucket,
                Objects    = batch,
            }, ct).ConfigureAwait(false);
        }
    }

    // -------------------------------------------------------------------------
    // Service Quotas
    // -------------------------------------------------------------------------

    public async Task<double> GetFargateVcpuQuotaAsync(string quotaCode, CancellationToken ct)
    {
        var resp = await _quotas.GetServiceQuotaAsync(new GetServiceQuotaRequest
        {
            ServiceCode = "fargate",
            QuotaCode   = quotaCode,
        }, ct).ConfigureAwait(false);
        return resp.Quota.Value;
    }

    // -------------------------------------------------------------------------
    // EC2
    // -------------------------------------------------------------------------

    public async Task<NetworkConfig> DiscoverNetworkAsync(CancellationToken ct)
    {
        var vpcResp = await _ec2.DescribeVpcsAsync(new DescribeVpcsRequest
        {
            Filters = new List<Ec2Filter> { new() { Name = "isDefault", Values = new List<string> { "true" } } },
        }, ct).ConfigureAwait(false);

        if (vpcResp.Vpcs.Count == 0)
            throw new TacetSetupException(
                "discover VPC",
                "no default VPC found in region",
                "create a default VPC in this region (aws ec2 create-default-vpc), or check the region in ~/.burst/config.json and MapOptions.Region");
        var vpcId = vpcResp.Vpcs[0].VpcId;

        var subnetResp = await _ec2.DescribeSubnetsAsync(new DescribeSubnetsRequest
        {
            Filters = new List<Ec2Filter>
            {
                new() { Name = "vpc-id", Values = new List<string> { vpcId } },
                new() { Name = "defaultForAz", Values = new List<string> { "true" } },
            },
        }, ct).ConfigureAwait(false);

        var subnets = subnetResp.Subnets.Select(s => s.SubnetId).ToList();
        if (subnets.Count == 0)
            throw new TacetSetupException("discover VPC subnets", "no default subnets found",
                "create default subnets in the default VPC (aws ec2 create-default-subnet --availability-zone <az>)");

        var sgResp = await _ec2.DescribeSecurityGroupsAsync(new DescribeSecurityGroupsRequest
        {
            Filters = new List<Ec2Filter>
            {
                new() { Name = "vpc-id", Values = new List<string> { vpcId } },
                new() { Name = "group-name", Values = new List<string> { "default" } },
            },
        }, ct).ConfigureAwait(false);

        var sg = sgResp.SecurityGroups.FirstOrDefault()?.GroupId
            ?? throw new TacetSetupException("discover security group",
                "no default security group found in default VPC",
                "check VPC configuration");

        return new NetworkConfig(subnets, sg);
    }

    // -------------------------------------------------------------------------
    // ECS
    // -------------------------------------------------------------------------

    public async Task<string> RegisterTaskDefinitionAsync(TaskDefinitionSpec spec, CancellationToken ct)
    {
        var req = new RegisterTaskDefinitionRequest
        {
            Family                  = spec.Family,
            NetworkMode             = NetworkMode.Awsvpc,
            RequiresCompatibilities = new List<string> { "FARGATE" },
            Cpu                     = (spec.Cpu * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            Memory                  = (spec.MemoryGb * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ExecutionRoleArn        = _r.ExecutionRoleArn,
            TaskRoleArn             = _r.TaskRoleArn,
            RuntimePlatform = new RuntimePlatform
            {
                CpuArchitecture       = spec.Arch == "arm64" ? EcsCpuArch.ARM64 : EcsCpuArch.X86_64,
                OperatingSystemFamily = OSFamily.LINUX,
            },
            ContainerDefinitions = new List<ContainerDefinition>
            {
                new()
                {
                    Name        = Protocol.ContainerName,
                    Image       = spec.ImageUri,
                    Essential   = true,
                    Environment = spec.Environment.Select(kv => new EcsKvp { Name = kv.Key, Value = kv.Value }).ToList(),
                    LogConfiguration = new LogConfiguration
                    {
                        LogDriver = LogDriver.Awslogs,
                        Options = new Dictionary<string, string>
                        {
                            ["awslogs-group"]         = "/burst/workers",
                            ["awslogs-region"]        = _r.Region,
                            ["awslogs-stream-prefix"] = "burst",
                            ["awslogs-create-group"]  = "true",
                        },
                    },
                },
            },
        };

        try
        {
            var resp = await _ecs.RegisterTaskDefinitionAsync(req, ct).ConfigureAwait(false);
            return resp.TaskDefinition.TaskDefinitionArn;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new TacetSetupException("register task definition", ex.Message,
                "ensure your AWS identity has ecs:RegisterTaskDefinition and iam:PassRole, and that Cpu/MemoryGb is a valid Fargate combination");
        }
    }

    public async Task<string> RunTaskAsync(RunTaskSpec spec, CancellationToken ct)
    {
        var req = new RunTaskRequest
        {
            Cluster        = _r.EcsCluster,
            TaskDefinition = spec.TaskDefinitionArn,
            StartedBy      = spec.SessionId,
            NetworkConfiguration = new NetworkConfiguration
            {
                AwsvpcConfiguration = new AwsVpcConfiguration
                {
                    Subnets        = spec.Network.Subnets.ToList(),
                    SecurityGroups = new List<string> { spec.Network.SecurityGroup },
                    AssignPublicIp = AssignPublicIp.ENABLED,
                },
            },
            Overrides = new TaskOverride
            {
                ContainerOverrides = new List<ContainerOverride>
                {
                    new()
                    {
                        Name = Protocol.ContainerName,
                        Environment = new List<EcsKvp>
                        {
                            new() { Name = "BURST_TASK_ID",       Value = spec.TaskId },
                            new() { Name = "BURST_FUNCTION_NAME", Value = spec.FunctionName },
                        },
                    },
                },
            },
        };

        // Spot uses a capacity provider strategy; on-demand uses LaunchType=FARGATE.
        // Setting both on the same request is an ECS validation error.
        if (spec.Spot)
            req.CapacityProviderStrategy = new List<CapacityProviderStrategyItem>
            {
                new() { CapacityProvider = "FARGATE_SPOT", Weight = 1 },
            };
        else
            req.LaunchType = LaunchType.FARGATE;

        var resp = await _ecs.RunTaskAsync(req, ct).ConfigureAwait(false);
        if (resp.Failures.Count > 0)
        {
            var f = resp.Failures[0];
            throw new TacetSetupException("launch worker",
                $"ECS RunTask failure for {spec.TaskId}: {f.Reason} — {f.Detail}",
                "check ECS cluster capacity, the Fargate vCPU quota and task role permissions");
        }
        if (resp.Tasks.Count == 0)
            throw new TacetSetupException("launch worker",
                $"ECS RunTask returned no task and no failure for {spec.TaskId}",
                "retry; if it persists, check the ECS cluster");
        return resp.Tasks[0].TaskArn;
    }

    public async Task<IReadOnlyList<EcsTaskState>> DescribeTasksAsync(IReadOnlyList<string> taskArns, CancellationToken ct)
    {
        var states = new List<EcsTaskState>(taskArns.Count);
        // DescribeTasks takes at most 100 tasks per request.
        for (int start = 0; start < taskArns.Count; start += 100)
        {
            var resp = await _ecs.DescribeTasksAsync(new DescribeTasksRequest
            {
                Cluster = _r.EcsCluster,
                Tasks   = taskArns.Skip(start).Take(100).ToList(),
            }, ct).ConfigureAwait(false);
            // resp.Failures lists tasks ECS no longer knows; there is nothing to report about them.
            foreach (var t in resp.Tasks)
            {
                states.Add(new EcsTaskState(
                    t.TaskArn,
                    t.LastStatus ?? string.Empty,
                    t.StopCode?.Value,
                    t.StoppedReason,
                    (t.Containers ?? new List<Container>())
                        .Select(c => new EcsContainerState(c.Reason, c.ExitCode))
                        .ToList()));
            }
        }
        return states;
    }

    public async Task StopTaskAsync(string taskArn, string reason, CancellationToken ct)
    {
        await _ecs.StopTaskAsync(new StopTaskRequest
        {
            Cluster = _r.EcsCluster,
            Task    = taskArn,
            Reason  = reason.Length > 255 ? reason[..255] : reason,
        }, ct).ConfigureAwait(false);
    }

    public async Task DeregisterTaskDefinitionAsync(string taskDefinitionArn, CancellationToken ct)
    {
        await _ecs.DeregisterTaskDefinitionAsync(new DeregisterTaskDefinitionRequest
        {
            TaskDefinition = taskDefinitionArn,
        }, ct).ConfigureAwait(false);
    }
}
