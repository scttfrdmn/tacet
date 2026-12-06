// Regression test for #11. This file has no namespace declaration, like a
// user's Program.cs with top-level statements, so `Tacet` here means the
// namespace. When the entry points lived on a class also named `Tacet`, the
// calls below (spelled `Tacet.Register(...)`) failed to compile with CS0234.
// If this file compiles, the README quick start does too.

using Tacet;
using Tacet.Internal;
using Tacet.Tests.Unit;
using Xunit;

[Collection(GlobalStateCollection.Name)]
public sealed class GlobalNamespaceTests : IDisposable
{
    public GlobalNamespaceTests() => FunctionRegistry.Clear();
    public void Dispose() => FunctionRegistry.Clear();

    [Fact]
    public async Task ReadmeQuickStart_CompilesOutsideTheTacetNamespace()
    {
        Burst.Register("square", (int x) => x * x);

        if (Burst.IsWorker)
            Environment.Exit(await Burst.RunWorkerAsync());

        var old = Environment.GetEnvironmentVariable("BURST_CONFIG_PATH");
        Environment.SetEnvironmentVariable("BURST_CONFIG_PATH",
            Path.Combine(Path.GetTempPath(), $"tacet-missing-{Guid.NewGuid():N}", "config.json"));
        try
        {
            var items = Enumerable.Range(1, 10).ToList();
            var ex = await Assert.ThrowsAsync<TacetSetupException>(
                () => Burst.MapAsync<int, int>(items, "square", new MapOptions { Workers = 4 }));
            Assert.Equal("load config", ex.Step);
        }
        finally
        {
            Environment.SetEnvironmentVariable("BURST_CONFIG_PATH", old);
        }
    }
}
