// BenchmarkDotNet comparison of script-engine throughput on equivalent workloads.
//
// Engines: managed AngelScript.NET, native AngelScript (upstream VM through the
// test-only reference oracle), Lua-CSharp, MoonSharp, NLua (native Lua 5.4) and
// a hand-written raw .NET baseline. Every engine compiles the same workload once
// outside the measured region and each benchmark invocation calls one compiled
// script function once. Compiled-function invocation cost is included on purpose:
// that is the price an embedder pays per call.
//
// Run all cases with a short job:
//   dotnet run -c Release -- --job short
// Filter one engine:
//   dotnet run -c Release -- --job short --filter '*LuaCSharp*'
using System.Collections.Immutable;
using System.Globalization;
using AngelScript;
using AngelScript.NativeCompiler;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using Lua;
using Lua.Standard;
using MoonSharp.Interpreter;
using NLua;

BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, BuildConfig());
return 0;

static IConfig BuildConfig()
{
    string? root = AppContext.BaseDirectory;
    while (root is not null && !File.Exists(Path.Combine(root, "AngelScript.NET.slnx"))) root = Path.GetDirectoryName(root);
    return DefaultConfig.Instance
        .WithArtifactsPath(Path.Combine(root ?? AppContext.BaseDirectory, "artifacts", "bench-engine-comparison"))
        .WithOptions(ConfigOptions.JoinSummary | ConfigOptions.DisableLogFile);
}

public enum Engine
{
    RawDotNet,
    AngelScriptManaged,
    AngelScriptNative,
    LuaCSharp,
    MoonSharp,
    NLua,
}

[MemoryDiagnoser]
[Orderer(BenchmarkDotNet.Order.SummaryOrderPolicy.Method)]
[GroupBenchmarksBy(BenchmarkDotNet.Configs.BenchmarkLogicalGroupRule.ByMethod)]
[SimpleJob(warmupCount: 5, iterationCount: 10)]
public class EngineComparisonBenchmarks
{
    [Params(Engine.RawDotNet, Engine.AngelScriptManaged, Engine.AngelScriptNative,
        Engine.LuaCSharp, Engine.MoonSharp, Engine.NLua)]
    public Engine Engine;

    private IEngineRunner runner = null!;

    // Expected values of the shared workloads (verified once at setup).
    private static readonly (string Name, int Expected)[] Fixtures =
    [
        ("arithmetic", 59700), ("calls", 100), ("recursion", 50), ("objects", 350),
        ("strings", 25), ("arrays", 15), ("hostcall", 1000),
    ];

    [GlobalSetup]
    public void Setup()
    {
        runner = Engine switch
        {
            Engine.RawDotNet => new RawDotNetRunner(),
            Engine.AngelScriptManaged => new ManagedAngelScriptRunner(),
            Engine.AngelScriptNative => new NativeAngelScriptRunner(),
            Engine.LuaCSharp => new LuaCSharpRunner(),
            Engine.MoonSharp => new MoonSharpRunner(),
            Engine.NLua => new NLuaRunner(),
            _ => throw new ArgumentOutOfRangeException(nameof(Engine)),
        };
        foreach (var (name, expected) in Fixtures)
        {
            int actual = runner.Run(name);
            if (actual != expected)
                throw new InvalidOperationException($"{Engine} {name} returned {actual}, expected {expected}.");
        }
    }

    [GlobalCleanup]
    public void Cleanup() => runner.Dispose();

    [Benchmark] public int Arithmetic() => runner.Run("arithmetic");
    [Benchmark] public int Calls() => runner.Run("calls");
    [Benchmark] public int Recursion() => runner.Run("recursion");
    [Benchmark] public int Objects() => runner.Run("objects");
    [Benchmark] public int Strings() => runner.Run("strings");
    [Benchmark] public int Arrays() => runner.Run("arrays");
    [Benchmark] public int HostCall() => runner.Run("hostcall");
}

internal interface IEngineRunner : IDisposable
{
    int Run(string fixture);
}

internal sealed class RawDotNetRunner : IEngineRunner
{
    private static readonly Dictionary<string, Func<int>> Map = new(StringComparer.Ordinal)
    {
        ["arithmetic"] = Arithmetic,
        ["calls"] = Calls,
        ["recursion"] = Recursion,
        ["objects"] = Objects,
        ["strings"] = Strings,
        ["arrays"] = Arrays,
        ["hostcall"] = HostCall,
    };
    public int Run(string fixture) => Map[fixture]();
    public void Dispose() { }

    // NoInlining keeps the baseline honest: the loops must actually execute.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Arithmetic() { int x = 0; for (int i = 0; i < 200; i++) x += i * 3; return x; }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Calls() { int x = 0; for (int i = 0; i < 100; i++) x = Add(x); return x; }
    private static int Add(int x) => x + 1;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Recursion() => Recurse(50);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Recurse(int n) => n == 0 ? 0 : 1 + Recurse(n - 1);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Objects()
    {
        ICounter counter = new Number(7);
        int x = 0;
        for (int i = 0; i < 50; i++) x += counter.Get();
        return x;
    }
    private interface ICounter { int Get(); }
    private sealed class Number(int value) : ICounter { public int Get() => value; }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Strings()
    {
        string s = "hello";
        for (int i = 0; i < 20; i++) s += "x";
        return s.Length;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Arrays()
    {
        int[] a = [3, 1, 2, 5, 4];
        Array.Sort(a);
        int x = 0;
        foreach (int value in a) x += value;
        return x;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int HostCall() { int x = 0; for (int i = 0; i < 1000; i++) x = AddOne(x); return x; }
    private static int AddOne(int x) => x + 1;
}

internal sealed unsafe class ManagedAngelScriptRunner : IEngineRunner
{
    private readonly ScriptEngine engine;
    private readonly ScriptModule module;
    private readonly ScriptContext context;
    private readonly Dictionary<string, ScriptFunction> functions = new(StringComparer.Ordinal);

    public ManagedAngelScriptRunner()
    {
        engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("int AddOne(int)", &AddOne);
        using var compiler = new NativeScriptCompiler(engine);
        module = compiler.Compile("bench", new ScriptSection("bench", Workloads.AngelScript));
        context = engine.CreateContext();
        // Resolve every entry point once: declaration parsing is embedding setup,
        // not per-call cost, and the other engines resolve their functions too.
        foreach (string name in Workloads.Names)
            functions[name] = module.GetFunction("int " + name + "()");
    }

    public int Run(string fixture)
    {
        context.Prepare(functions[fixture]);
        ScriptExecutionStatus status = context.Execute();
        if (status != ScriptExecutionStatus.Finished)
            throw new InvalidOperationException($"Script returned {status}: {context.Exception}");
        return context.GetReturnValue<int>();
    }

    private static void AddOne(ref HostCall call) => call.SetReturnValue(call.GetArgument<int>(0) + 1);

    public void Dispose()
    {
        context.Dispose();
        module.Dispose();
        engine.Dispose();
    }
}

internal sealed class NativeAngelScriptRunner : IEngineRunner
{
    public NativeAngelScriptRunner() => NativeAngelScript.Initialize(registerHostCall: true);
    public int Run(string fixture) => NativeAngelScript.Invoke(fixture);
    public void Dispose() => NativeAngelScript.Dispose();
}

internal sealed class LuaCSharpRunner : IEngineRunner
{
    private readonly LuaState state = LuaState.Create();
    private readonly Dictionary<string, Lua.LuaFunction> functions = new(StringComparer.Ordinal);

    public LuaCSharpRunner()
    {
        state.OpenStandardLibraries();
        state.Environment["addone"] = new Lua.LuaFunction((call, ct) =>
        {
            call.Return(call.GetArgument<double>(0) + 1);
            return new ValueTask<int>(1);
        });
        var chunk = state.Load(Workloads.Lua.AsSpan(), "bench", state.Environment);
        // Execute the chunk that defines the workload functions.
        state.CallAsync(chunk, ReadOnlySpan<LuaValue>.Empty, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        foreach (string name in Workloads.Names)
            functions[name] = state.Environment[name].Read<Lua.LuaFunction>();
    }

    public int Run(string fixture)
    {
        var results = state.CallAsync(functions[fixture], ReadOnlySpan<LuaValue>.Empty, CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
        double value = results[0].Read<double>();
        return checked((int)value);
    }

    public void Dispose() => state.Dispose();
}

internal sealed class MoonSharpRunner : IEngineRunner
{
    private readonly Script script = new(CoreModules.Preset_SoftSandbox);
    private readonly Dictionary<string, Closure> functions = new(StringComparer.Ordinal);

    public MoonSharpRunner()
    {
        script.Globals["addone"] = DynValue.NewCallback((_, args) => DynValue.NewNumber(args[0].Number + 1));
        script.DoString(Workloads.Lua);
        foreach (string name in Workloads.Names)
            functions[name] = script.Globals.Get(name).Function;
    }

    public int Run(string fixture) => checked((int)functions[fixture].Call().Number);
    public void Dispose() { }
}

internal sealed class NLuaRunner : IEngineRunner
{
    private readonly NLua.Lua lua = new();
    private readonly Dictionary<string, NLua.LuaFunction> functions = new(StringComparer.Ordinal);

    public NLuaRunner()
    {
        lua.LoadCLRPackage();
        lua["addone"] = new Func<double, double>(x => x + 1);
        var chunk = lua.LoadString(Workloads.Lua, "bench");
        chunk.Call();
        foreach (string name in Workloads.Names)
            functions[name] = lua.GetFunction(name);
    }

    public int Run(string fixture) => Convert.ToInt32(functions[fixture].Call()[0], CultureInfo.InvariantCulture);
    public void Dispose() => lua.Dispose();
}
