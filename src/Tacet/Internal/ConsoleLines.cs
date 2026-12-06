using System.Globalization;

namespace Tacet.Internal;

/// <summary>
/// The console lines every burst library prints (ARCHITECTURE.md, "Cost Reporting
/// Format"). The formats match burst-core's <c>internal/cost</c> package exactly.
/// Numbers use the invariant culture, so a de-DE machine still prints <c>$2.80</c>.
/// </summary>
internal static class ConsoleLines
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary><c>🚀 Starting burst cluster with 50 workers</c></summary>
    internal static string Start(int workers) =>
        string.Create(Inv, $"🚀 Starting burst cluster with {workers} workers");

    /// <summary><c>💰 Estimated cost: ~$2.80/hour</c></summary>
    internal static string CostEstimate(double perHour) =>
        string.Create(Inv, $"💰 Estimated cost: ~${perHour:F2}/hour");

    /// <summary><c>📊 Processing 1000 items with 50 workers</c></summary>
    internal static string Processing(int total, int workers) =>
        string.Create(Inv, $"📊 Processing {total} items with {workers} workers");

    /// <summary><c>📦 Created 50 chunks (avg 20 items per chunk)</c></summary>
    internal static string Chunks(int chunks, int avgItems) =>
        string.Create(Inv, $"📦 Created {chunks} chunks (avg {avgItems} items per chunk)");

    /// <summary><c>🚀 Submitting tasks...</c></summary>
    internal const string Submitting = "🚀 Submitting tasks...";

    /// <summary><c>✓ Submitted 50 tasks</c></summary>
    internal static string Submitted(int n) =>
        string.Create(Inv, $"✓ Submitted {n} tasks");

    /// <summary><c>⏳ Progress: 42/100 tasks (15.3s elapsed)</c></summary>
    internal static string Progress(int done, int total, TimeSpan elapsed) =>
        string.Create(Inv, $"⏳ Progress: {done}/{total} tasks ({Duration(elapsed)} elapsed)");

    /// <summary><c>✓ Completed in 45.2s</c></summary>
    internal static string Completed(TimeSpan elapsed) =>
        $"✓ Completed in {Duration(elapsed)}";

    /// <summary><c>💰 Actual cost: $1.23</c></summary>
    internal static string ActualCost(double cost) =>
        string.Create(Inv, $"💰 Actual cost: ${cost:F2}");

    /// <summary>The two-line quota warning.</summary>
    internal static (string, string) QuotaWarning(int requested, int actual, double requestedVcpu, double actualVcpu) =>
        (string.Create(Inv, $"⚠ Requested {requested} workers ({requestedVcpu:F0} vCPUs) but quota allows {actual} workers ({actualVcpu:F0} vCPUs)"),
         string.Create(Inv, $"⚠ Using {actual} workers instead. Request quota increase: https://console.aws.amazon.com/servicequotas/"));

    /// <summary><c>⚠ Estimated cost exceeds alert threshold of $5.00</c></summary>
    internal static string CostAlert(double threshold) =>
        string.Create(Inv, $"⚠ Estimated cost exceeds alert threshold of ${threshold:F2}");

    /// <summary>Formats a duration as <c>15.3s</c> or <c>2m 4.5s</c>.</summary>
    internal static string Duration(TimeSpan d)
    {
        if (d < TimeSpan.FromMinutes(1))
            return string.Create(Inv, $"{d.TotalSeconds:F1}s");
        var mins = (int)d.TotalMinutes;
        var secs = d.TotalSeconds - mins * 60;
        return string.Create(Inv, $"{mins}m {secs:F1}s");
    }
}
