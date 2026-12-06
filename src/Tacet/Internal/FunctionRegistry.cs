using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tacet.Internal;

/// <summary>
/// Thread-safe registry that maps function names to typed invocable delegates.
/// All registered functions accept and return <see cref="JsonElement"/> for
/// wire-protocol interoperability.
/// </summary>
internal static partial class FunctionRegistry
{
    private static readonly object _lock = new();

    // name -> wire-level invoker
    private static readonly Dictionary<string, Func<JsonElement, JsonElement>> _registry = new();

    // name -> the delegate the caller registered
    private static readonly Dictionary<string, Delegate> _delegates = new();

    // registered delegate (method + target) -> the names it is registered under
    private static readonly Dictionary<DelegateKey, SortedSet<string>> _names = new();

    /// <summary>
    /// Registers <paramref name="fn"/> under <paramref name="name"/>.
    /// Overwrites any existing registration with the same name.
    /// </summary>
    internal static void Register<T, U>(string name, Func<T, U> fn)
        where T : notnull
        where U : notnull
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(fn);

        Func<JsonElement, JsonElement> invoker = item =>
        {
            var input = item.Deserialize<T>(Protocol.JsonOpts)
                ?? throw new InvalidOperationException($"failed to deserialize item as {typeof(T).Name}");
            var output = fn(input);
            return JsonSerializer.SerializeToElement(output, Protocol.JsonOpts);
        };

        lock (_lock)
        {
            RemoveNameLocked(name);
            _registry[name] = invoker;
            _delegates[name] = fn;
            var key = DelegateKey.Of(fn);
            if (!_names.TryGetValue(key, out var names))
                _names[key] = names = new SortedSet<string>(StringComparer.Ordinal);
            names.Add(name);
        }
    }

    /// <summary>
    /// Invokes the function registered under <paramref name="name"/> with <paramref name="item"/>.
    /// </summary>
    /// <exception cref="TacetSetupException">Thrown if no function is registered under <paramref name="name"/>.</exception>
    internal static JsonElement Call(string name, JsonElement item)
    {
        Func<JsonElement, JsonElement>? fn;
        lock (_lock)
            _registry.TryGetValue(name, out fn);
        if (fn is null)
            throw new TacetSetupException(
                "call",
                $"function '{name}' not registered",
                "call Burst.Register() before Map()");
        return fn(item);
    }

    /// <summary>
    /// Returns true if a function is registered under <paramref name="name"/>.
    /// </summary>
    internal static bool IsRegistered(string name)
    {
        lock (_lock)
            return _registry.ContainsKey(name);
    }

    /// <summary>
    /// Removes the registration for <paramref name="name"/>. Returns true if it was present.
    /// </summary>
    internal static bool Unregister(string name)
    {
        lock (_lock)
            return RemoveNameLocked(name);
    }

    /// <summary>
    /// Clears all registrations. Primarily used in tests.
    /// </summary>
    internal static void Clear()
    {
        lock (_lock)
        {
            _registry.Clear();
            _delegates.Clear();
            _names.Clear();
        }
    }

    /// <summary>
    /// Returns <paramref name="name"/> if a function is registered under it, or throws
    /// <see cref="TacetSetupException"/>.
    /// </summary>
    /// <param name="name">The name the caller passed.</param>
    /// <param name="api">The public method that was called, for error messages.</param>
    internal static string RequireRegistered(string name, string api)
    {
        if (string.IsNullOrEmpty(name))
            throw new TacetSetupException(
                "resolve function",
                $"{api} was given an empty function name",
                "pass the name used in Burst.Register(name, fn)");
        if (!IsRegistered(name))
            throw new TacetSetupException(
                "resolve function",
                $"no function registered under name '{name}'",
                $"call Burst.Register(\"{name}\", fn) before calling {api}");
        return name;
    }

    /// <summary>
    /// Finds the name a caller's function was registered under:
    /// <list type="number">
    ///   <item><description>by identity: the same delegate, or the same method group
    ///   (method and target), that was passed to <see cref="Register{T,U}"/>;</description></item>
    ///   <item><description>otherwise by the method's own name, for named methods and
    ///   local functions.</description></item>
    /// </list>
    /// Lambdas and anonymous methods that were not registered can't be resolved.
    /// </summary>
    /// <param name="fn">The delegate the caller passed. Never a wrapper.</param>
    /// <param name="api">The public method that was called, for error messages.</param>
    /// <exception cref="TacetSetupException">The delegate can't be resolved to exactly one name.</exception>
    internal static string ResolveName(Delegate fn, string api)
    {
        ArgumentNullException.ThrowIfNull(fn);

        if (fn.GetInvocationList().Length != 1)
            throw new TacetSetupException(
                "resolve function",
                $"{api} was given a multicast delegate",
                "pass a single registered function, or its registered name");

        var returnType = fn.Method.ReturnType;
        if (IsAwaitable(returnType))
            throw new TacetSetupException(
                "resolve function",
                $"the function passed to {api} returns {returnType.Name}; workers call registered functions synchronously",
                "register a synchronous Func<T, U> with Burst.Register and pass that function or its name");

        lock (_lock)
        {
            if (_names.TryGetValue(DelegateKey.Of(fn), out var names))
            {
                if (names.Count == 1)
                    return names.Min!;
                throw new TacetSetupException(
                    "resolve function",
                    $"the function passed to {api} is registered under more than one name ({string.Join(", ", names.Select(n => $"'{n}'"))})",
                    "pass the registered name to use");
            }
        }

        var ownName = OwnName(fn.Method);
        if (ownName is null)
            throw new TacetSetupException(
                "resolve function",
                $"the function passed to {api} is a lambda or anonymous method that was not passed to Burst.Register, so its registered name can't be found",
                $"pass the registered name, e.g. {api}<T, U>(items, \"name\"), or pass the same function you registered");

        if (!IsRegistered(ownName))
            throw new TacetSetupException(
                "resolve function",
                $"no function registered under name '{ownName}'",
                $"call Burst.Register(\"{ownName}\", fn) before calling {api}, or pass the registered name");

        return ownName;
    }

    /// <summary>
    /// The source name of a named method or local function, or null for lambdas,
    /// anonymous methods and other compiler-generated methods.
    /// </summary>
    internal static string? OwnName(MethodInfo method)
    {
        var name = method.Name;
        if (!name.Contains('<'))
            return method.IsDefined(typeof(CompilerGeneratedAttribute), false) ? null : name;

        // Local functions compile to "<Outer>g__Name|n_m".
        var m = LocalFunctionName().Match(name);
        return m.Success ? m.Groups["name"].Value : null;
    }

    private static bool IsAwaitable(Type t) =>
        t == typeof(Task) || t == typeof(ValueTask) ||
        (t.IsGenericType && (t.GetGenericTypeDefinition() == typeof(Task<>) ||
                             t.GetGenericTypeDefinition() == typeof(ValueTask<>)));

    private static bool RemoveNameLocked(string name)
    {
        if (!_registry.Remove(name))
            return false;
        if (_delegates.Remove(name, out var old))
        {
            var key = DelegateKey.Of(old);
            if (_names.TryGetValue(key, out var names))
            {
                names.Remove(name);
                if (names.Count == 0)
                    _names.Remove(key);
            }
        }
        return true;
    }

    [GeneratedRegex(@"g__(?<name>[^|]+)\|")]
    private static partial Regex LocalFunctionName();

    /// <summary>
    /// Identity of a single-cast delegate: its method and its target object, compared
    /// by reference. Two conversions of the same method group are equal; two lambdas
    /// are not, even with the same body.
    /// </summary>
    private readonly record struct DelegateKey(MethodInfo Method, object? Target)
    {
        public static DelegateKey Of(Delegate d) => new(d.Method, d.Target);

        public bool Equals(DelegateKey other) =>
            Method.Equals(other.Method) && ReferenceEquals(Target, other.Target);

        public override int GetHashCode() =>
            HashCode.Combine(Method, Target is null ? 0 : RuntimeHelpers.GetHashCode(Target));
    }
}
