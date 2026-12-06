namespace Tacet.Internal;

/// <summary>
/// Fargate vCPU quota handling, as in aji (<c>aji/quota.go</c>): the requested workers
/// are capped at what the quota fits, and none fitting is an error.
/// </summary>
internal static class Quota
{
    /// <summary>Service Quotas code of "Fargate On-Demand vCPU resource count".</summary>
    internal const string OnDemandCode = "L-3032A538";

    /// <summary>Service Quotas code of "Fargate Spot vCPU resource count".</summary>
    internal const string SpotCode = "L-36FBB829";

    internal const string OnDemandName = "Fargate On-Demand vCPU resource count (" + OnDemandCode + ")";
    internal const string SpotName = "Fargate Spot vCPU resource count (" + SpotCode + ")";

    /// <summary>
    /// The name and value of the vCPU quota that limits a job's workers. A
    /// <c>fargate_quota_vcpu</c> above 0 in the config is used as is, with no API call.
    /// Otherwise the Spot quota for a Spot job if it can be read, else the on-demand
    /// quota. The value is 0, meaning unknown, if neither can be read.
    /// </summary>
    internal static async Task<(string Name, double Vcpu)> LookupAsync(
        IBurstBackend backend, bool spot, double configured, CancellationToken ct)
    {
        if (configured > 0)
            return (spot ? SpotName : OnDemandName, configured);

        if (spot)
        {
            var v = await TryGetAsync(backend, SpotCode, ct).ConfigureAwait(false);
            if (v is not null)
                return (SpotName, v.Value);
        }
        return (OnDemandName, await TryGetAsync(backend, OnDemandCode, ct).ConfigureAwait(false) ?? 0);
    }

    /// <summary>
    /// How many of <paramref name="requested"/> workers, at <paramref name="cpu"/> vCPUs
    /// each, fit in a quota of <paramref name="quotaVcpu"/>. A quota of 0 is unknown and
    /// allows all of them.
    /// </summary>
    /// <exception cref="TacetQuotaException">Not even one worker fits.</exception>
    internal static int WorkersWithinQuota(int requested, int cpu, string quotaName, double quotaVcpu)
    {
        if (quotaVcpu <= 0 || cpu <= 0)
            return requested;
        var fit = (int)(quotaVcpu / cpu);
        if (fit >= requested)
            return requested;
        if (fit < 1)
            throw new TacetQuotaException(requested, 0, quotaName, quotaVcpu);
        return fit;
    }

    private static async Task<double?> TryGetAsync(IBurstBackend backend, string code, CancellationToken ct)
    {
        try
        {
            return await backend.GetFargateVcpuQuotaAsync(code, ct).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
