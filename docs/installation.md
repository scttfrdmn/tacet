# Installation

## Requirements

| Requirement | Version or value | Source |
|---|---|---|
| .NET SDK | 10.0 or later | `<TargetFramework>net10.0</TargetFramework>` in `src/Tacet/Tacet.csproj`; CI uses `10.0.x` |
| Your project's target framework | `net10.0` or later | tacet is built for `net10.0` only |
| AWS SDK packages | `AWSSDK.S3`, `AWSSDK.ECS`, `AWSSDK.EC2`, version `3.7.*` | Restored from nuget.org as dependencies |
| AWS credentials | Any source the AWS SDK for .NET default chain reads | tacet creates its clients without explicit credentials |

!!! note
    tacet is not published to NuGet yet, so `dotnet add package Tacet`
    against nuget.org does not work. Use one of the two source builds below.
    The package ID, once published, is `Tacet`.

## Option 1: project reference

Clone the repository and add `src/Tacet/Tacet.csproj` to your project as a
project reference.

```bash
git clone https://github.com/scttfrdmn/tacet.git
cd MyApp
dotnet add reference ../tacet/src/Tacet/Tacet.csproj
dotnet build
```

The tacet source builds with your project. Pull the clone to update it.

## Option 2: local NuGet package

Pack tacet into a folder, then add that folder as a package source. The
package is `Tacet`, version `0.1.0` (from `<PackageId>` and `<Version>` in
the `.csproj`).

```bash
git clone https://github.com/scttfrdmn/tacet.git
dotnet pack tacet/src/Tacet/Tacet.csproj -c Release -o "$PWD/local-packages"
# produces local-packages/Tacet.0.1.0.nupkg

cd MyApp
dotnet new nugetconfig
dotnet nuget add source "$PWD/../local-packages" --name tacet-local --configfile nuget.config
dotnet add package Tacet --version 0.1.0
```

`dotnet new nugetconfig` writes a `nuget.config` that keeps nuget.org, which
is needed for the AWS SDK dependencies. Leave out `--configfile` to add the
source to your user-level NuGet configuration instead.

## burst-core CLI

tacet does not create AWS resources. The `burst-core` CLI does. Install it as
described at [burst-core.dev/installation](https://burst-core.dev/installation/).

## AWS setup

Run `burst-core setup` once per account and region, as described at
[burst-core.dev/setup](https://burst-core.dev/setup/). It writes
`~/.burst/config.json`, which tacet reads on every map call. Set
`BURST_CONFIG_PATH` to read a different file.

tacet also expects, from its own source:

- A default VPC in the region, with default subnets and a security group named
  `default`. Workers launch there with a public IP. There is no option to pick
  other subnets.
- A worker image in ECR that runs your program. tacet does not build or push
  it. The default URI is `{ecr_base_uri}/burst-workers-csharp:latest`; see
  [Worker image](architecture.md#worker-image).
