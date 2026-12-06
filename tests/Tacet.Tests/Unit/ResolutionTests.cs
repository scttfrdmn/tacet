using Tacet.Internal;
using Xunit;

namespace Tacet.Tests.Unit;

/// <summary>
/// Regression tests for #10: every map entry point dispatches to the name the
/// caller's own function was registered under. <c>BURST_CONFIG_PATH</c> points
/// at a missing file, so a call whose name resolved fails at the next step,
/// "load config", before any AWS call.
/// </summary>
[Collection(GlobalStateCollection.Name)]
public sealed class ResolutionTests : IDisposable
{
    private static readonly List<int> Items = new() { 1, 2, 3 };
    private readonly string? _oldConfigPath;

    public ResolutionTests()
    {
        FunctionRegistry.Clear();
        _oldConfigPath = Environment.GetEnvironmentVariable("BURST_CONFIG_PATH");
        Environment.SetEnvironmentVariable("BURST_CONFIG_PATH",
            Path.Combine(Path.GetTempPath(), $"tacet-missing-{Guid.NewGuid():N}", "config.json"));
        // Registered under names that differ from the method names, so only
        // identity resolution can find them.
        Burst.Register<int, int>("square", Jobs.Square);
        Burst.Register<int, int>("twice", Jobs.Twice);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("BURST_CONFIG_PATH", _oldConfigPath);
        FunctionRegistry.Clear();
    }

    private static void AssertResolved(Action call)
    {
        var ex = Assert.Throws<TacetSetupException>(call);
        Assert.Equal("load config", ex.Step);
    }

    private static async Task AssertResolvedAsync(Func<Task> call)
    {
        var ex = await Assert.ThrowsAsync<TacetSetupException>(call);
        Assert.Equal("load config", ex.Step);
    }

    // -------------------------------------------------------------------------
    // Delegate overloads, given the registered method group
    // -------------------------------------------------------------------------

    [Fact]
    public void Map_MethodGroup_ResolvesRegisteredName() =>
        AssertResolved(() => Burst.Map(Items, Jobs.Square));

    [Fact]
    public void MapTolerant_MethodGroup_ResolvesRegisteredName() =>
        AssertResolved(() => Burst.MapTolerant(Items, Jobs.Square));

    [Fact]
    public void SelectBurst_MethodGroup_ResolvesRegisteredName() =>
        AssertResolved(() => Items.SelectBurst(Jobs.Square));

    [Fact]
    public void PoolMap_MethodGroup_ResolvesRegisteredName()
    {
        using var pool = new TacetPool();
        AssertResolved(() => pool.Map(Items, Jobs.Square));
    }

    [Fact]
    public Task AsParallelBurstSelect_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Items.AsParallelBurst().Select(Jobs.Square));

    [Fact]
    public void Map_DistinguishesTwoRegisteredFunctions()
    {
        // Twice is registered as "twice"; a wrapper that resolved its own
        // name would look up "Map" for both.
        AssertResolved(() => Burst.Map(Items, Jobs.Twice));
    }

    [Fact]
    public Task MapAsync_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Burst.MapAsync(Items, Jobs.Square));

    [Fact]
    public Task MapTolerantAsync_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Burst.MapTolerantAsync(Items, Jobs.Square));

    [Fact]
    public Task MapStreamAsync_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(async () =>
        {
            await foreach (var _ in Burst.MapStreamAsync(Items, Jobs.Square)) { }
        });

    [Fact]
    public Task MapChannel_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Burst.MapChannel(Items, Jobs.Square).Completion);

    [Fact]
    public Task PoolMapAsync_MethodGroup_ResolvesRegisteredName()
    {
        var pool = new TacetPool();
        return AssertResolvedAsync(() => pool.MapAsync(Items, Jobs.Square));
    }

    [Fact]
    public Task SelectBurstAsync_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Items.SelectBurstAsync(Jobs.Square));

    [Fact]
    public Task AsParallelBurstSelectAsync_MethodGroup_ResolvesRegisteredName() =>
        AssertResolvedAsync(() => Items.AsParallelBurst().SelectAsync(Jobs.Square));

    // -------------------------------------------------------------------------
    // Name overloads
    // -------------------------------------------------------------------------

    [Fact]
    public async Task NameOverloads_ResolveOnEveryEntryPoint()
    {
        using var pool = new TacetPool();
        AssertResolved(() => Burst.Map<int, int>(Items, "square"));
        AssertResolved(() => Burst.MapTolerant<int, int>(Items, "square"));
        AssertResolved(() => pool.Map<int, int>(Items, "square"));
        AssertResolved(() => Items.SelectBurst<int, int>("square"));
        await AssertResolvedAsync(() => Burst.MapAsync<int, int>(Items, "square"));
        await AssertResolvedAsync(() => Burst.MapTolerantAsync<int, int>(Items, "square"));
        await AssertResolvedAsync(async () =>
        {
            await foreach (var _ in Burst.MapStreamAsync<int, int>(Items, "square")) { }
        });
        await AssertResolvedAsync(() => Burst.MapChannel<int, int>(Items, "square").Completion);
        await AssertResolvedAsync(() => pool.MapAsync<int, int>(Items, "square"));
        await AssertResolvedAsync(() => Items.SelectBurstAsync<int, int>("square"));
        await AssertResolvedAsync(() => Items.AsParallelBurst().Select<int>("square"));
        await AssertResolvedAsync(() => Items.AsParallelBurst().SelectAsync<int>("square"));
    }

    [Fact]
    public void NameOverload_UnregisteredName_Throws()
    {
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map<int, int>(Items, "nope"));
        Assert.Equal("resolve function", ex.Step);
        Assert.Contains("'nope'", ex.Cause);
    }

    [Fact]
    public void MapStreamAsync_UnregisteredName_ThrowsBeforeEnumeration()
    {
        var ex = Assert.Throws<TacetSetupException>(() => Burst.MapStreamAsync<int, int>(Items, "nope"));
        Assert.Equal("resolve function", ex.Step);
    }

    [Fact]
    public void MapChannel_UnregisteredName_ThrowsFromTheCall()
    {
        var ex = Assert.Throws<TacetSetupException>(() => Burst.MapChannel<int, int>(Items, "nope"));
        Assert.Equal("resolve function", ex.Step);
    }

    // -------------------------------------------------------------------------
    // Delegate resolution rules
    // -------------------------------------------------------------------------

    [Fact]
    public void UnregisteredLambda_ThrowsWithNameRemediation()
    {
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map(Items, (int x) => x * x));
        Assert.Equal("resolve function", ex.Step);
        Assert.Contains("lambda", ex.Cause);
        Assert.Contains("Burst.Map<T, U>(items, \"name\")", ex.Remediation);
    }

    [Fact]
    public async Task UnregisteredAsyncLambda_Throws()
    {
        var ex = await Assert.ThrowsAsync<TacetSetupException>(
            () => Burst.MapAsync(Items, (int x) => Task.FromResult(x)));
        Assert.Equal("resolve function", ex.Step);
        Assert.Contains("synchronously", ex.Cause);
    }

    [Fact]
    public void RegisteredDelegateInstance_ResolvesByIdentity()
    {
        Func<int, int> cube = x => x * x * x;
        Burst.Register("cube", cube);
        AssertResolved(() => Burst.Map(Items, cube));
    }

    [Fact]
    public void NamedMethod_RegisteredUnderItsOwnName_Resolves()
    {
        // Registered through a different delegate, so identity doesn't match;
        // the method's own name does.
        Burst.Register("Negate", (int x) => Jobs.Negate(x));
        AssertResolved(() => Burst.Map(Items, Jobs.Negate));
    }

    [Fact]
    public void LocalFunction_RegisteredUnderItsOwnName_Resolves()
    {
        static int Halve(int x) => x / 2;
        Burst.Register("Halve", (int x) => x / 2);
        AssertResolved(() => Burst.Map(Items, Halve));
    }

    [Fact]
    public void NamedMethod_NotRegistered_ThrowsWithItsName()
    {
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map(Items, Jobs.Negate));
        Assert.Equal("resolve function", ex.Step);
        Assert.Contains("'Negate'", ex.Cause);
    }

    [Fact]
    public void SameFunctionUnderTwoNames_ThrowsAsAmbiguous()
    {
        Burst.Register<int, int>("square-again", Jobs.Square);
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map(Items, Jobs.Square));
        Assert.Equal("resolve function", ex.Step);
        Assert.Contains("'square'", ex.Cause);
        Assert.Contains("'square-again'", ex.Cause);
    }

    [Fact]
    public void ReRegisteringAName_DropsTheOldFunctionsIdentity()
    {
        Burst.Register<int, int>("square", Jobs.Twice);
        // Square is no longer registered under any name, and nothing is
        // registered as "Square", so it can't resolve.
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map(Items, Jobs.Square));
        Assert.Contains("'Square'", ex.Cause);
    }

    [Fact]
    public void Unregister_DropsTheFunctionsIdentity()
    {
        FunctionRegistry.Unregister("twice");
        var ex = Assert.Throws<TacetSetupException>(() => Burst.Map(Items, Jobs.Twice));
        Assert.Contains("'Twice'", ex.Cause);
    }

    [Theory]
    [InlineData("Square", "Square")]
    [InlineData("<Main>b__0_0", null)]
    [InlineData("<<Main>$>b__0_0", null)]
    [InlineData("<<Main>$>g__Square|0_0", "Square")]
    [InlineData("<Run>g__Process|3_1", "Process")]
    public void OwnName_ParsesCompilerGeneratedNames(string methodName, string? expected)
    {
        Assert.Equal(expected, OwnNameOf(methodName));
    }

    private static string? OwnNameOf(string methodName)
    {
        // Build a dynamic method with the given name to feed OwnName.
        var asm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
            new System.Reflection.AssemblyName("names"), System.Reflection.Emit.AssemblyBuilderAccess.Run);
        var type = asm.DefineDynamicModule("names").DefineType("T");
        var mb = type.DefineMethod(methodName,
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Static,
            typeof(void), Type.EmptyTypes);
        mb.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
        var method = type.CreateType().GetMethod(methodName)!;
        return FunctionRegistry.OwnName(method);
    }
}

/// <summary>Functions registered by the resolution tests.</summary>
internal static class Jobs
{
    public static int Square(int x) => x * x;
    public static int Twice(int x) => x * 2;
    public static int Negate(int x) => -x;
}

/// <summary>
/// Tests that change process-wide state (environment variables, the function
/// registry) run in this collection, one at a time.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalStateCollection
{
    public const string Name = "global state";
}
