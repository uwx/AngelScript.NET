using System.Reflection;
using System.Runtime.Loader;
using AngelScript.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AngelScript.Generators.Tests;

public sealed class HostBindingsGeneratorTests
{
    private const string Contracts = """
        using System;
        namespace AngelScript {
          [AttributeUsage(AttributeTargets.Struct)] public sealed class ScriptValueTypeAttribute(string name) : Attribute { }
          [AttributeUsage(AttributeTargets.Class)] public sealed class ScriptModuleAttribute : Attribute { }
          [AttributeUsage(AttributeTargets.Method | AttributeTargets.Constructor)] public sealed class ScriptExportAttribute(string? declaration = null) : Attribute { }
          [AttributeUsage(AttributeTargets.Property)] public sealed class ScriptPropertyAttribute(string? name = null) : Attribute { }
          [AttributeUsage(AttributeTargets.Field | AttributeTargets.Constructor)] public sealed class ScriptIgnoreAttribute : Attribute { }
          public readonly record struct ScriptFieldDescriptor(string Declaration, int Offset);
          public unsafe class ScriptEngine {
            public ScriptFieldDescriptor[] Fields = Array.Empty<ScriptFieldDescriptor>();
            public delegate* managed<ref HostCall, void> Function;
            public object? Target;
            public System.Collections.Generic.Dictionary<string, nint> Methods = new();
            public void RegisterValueType<T>(string name, ReadOnlySpan<ScriptFieldDescriptor> fields) where T : unmanaged { Fields = fields.ToArray(); }
            public System.Collections.Generic.List<(Type Type, string Name, string Member)> Dependencies = new();
            public void RegisterGeneratedTypeDependency<T>(string name, string member) where T : unmanaged { Dependencies.Add((typeof(T), name, member)); }
            public void RegisterFunction(string declaration, delegate* managed<ref HostCall, void> invoke, object? target = null) { Function = invoke; Target = target; Methods.Add(declaration, (nint)invoke); }
            public void RegisterMethod<T>(string declaration, delegate* managed<ref HostCall, void> invoke) where T : unmanaged { Methods.Add(declaration, (nint)invoke); }
            public void RegisterValueConstructor<T>(string declaration, delegate* managed<ref HostCall, void> invoke) where T : unmanaged { }
          }
          public unsafe ref struct HostCall {
            public object? Target;
            public void* Cell;
            public void* Receiver; public void* Argument; public void* Result;
            public T GetArgument<T>(int index) where T : unmanaged => *(T*)(Argument == null ? Cell : Argument);
            public ref T GetArgumentReference<T>(int index) where T : unmanaged => ref *(T*)(Argument == null ? Cell : Argument);
            public ref T GetReceiver<T>() where T : unmanaged => ref *(T*)(Receiver == null ? Cell : Receiver);
            public void SetReturnValue<T>(in T value) where T : unmanaged { *(T*)(Result == null ? Cell : Result) = value; }
            public void SetReturnReference<T>(ref T value) where T : unmanaged { }
            public string GetStringArgument(int index) => "test";
            public void SetStringReturn(string value) { }
          }
        }
        """;

    [Fact]
    public void GeneratedBindingsCompileAndPreserveLayoutAndAliasing()
    {
        const string source = """
            using AngelScript;
            using System.Runtime.InteropServices;
            [ScriptValueType("Packed"), StructLayout(LayoutKind.Sequential, Pack = 1)]
            public partial struct Packed {
                public byte A; public int B; public double C;
                public Packed(int b) { A = 0; B = b; C = 0; }
                [ScriptExport] public void Add(int n) { B += n; }
                [ScriptProperty] public int Number { get => B; set => B = value; }
            }
            [ScriptModuleAttribute] public static partial class API {
                [ScriptExport] public static void Bump(ref int a, ref int b) { a++; b++; }
            }
            public static unsafe class Consumer {
                public static string Run() {
                    var engine = new ScriptEngine();
                    Packed.RegisterBindings(engine);
                    if (engine.Fields.Length != 3 || engine.Fields[0].Offset != 0 || engine.Fields[1].Offset != 1 || engine.Fields[2].Offset != 5) return "layout";
                    API.RegisterBindings(engine);
                    int value = 3;
                    var call = new HostCall { Cell = &value };
                    engine.Function(ref call);
                    return value == 5 ? "ok" : "alias";
                }
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("host-bindings", isCollectible: true);
        try { Assert.Equal("ok", context.LoadFromStream(stream).GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null)); }
        finally { context.Unload(); }
    }

    [Fact]
    public void NestedFieldAndSignatureDependenciesCarryActualClrType()
    {
        const string source = """
            using AngelScript;
            using System.Runtime.InteropServices;
            public enum Code : ushort { Value = 1 }
            [ScriptValueType("Inner"), StructLayout(LayoutKind.Sequential, Pack = 1)]
            public partial struct Inner { public byte A; public int B; }
            [ScriptValueType("Outer"), StructLayout(LayoutKind.Sequential, Pack = 1)]
            public partial struct Outer { public byte Prefix; public Inner Value; public Code Code; }
            [ScriptModule] public static partial class API {
                [ScriptExport] public static Inner Echo(Inner value) => value;
            }
            public static class Consumer {
                public static string Run() {
                    var engine = new ScriptEngine(); Outer.RegisterBindings(engine); API.RegisterBindings(engine); Inner.RegisterBindings(engine);
                    if (engine.Dependencies.Count != 3) return "count";
                    foreach (var dependency in engine.Dependencies)
                        if (dependency.Type != typeof(Inner) || dependency.Name != "Inner") return "identity";
                    if (!engine.Dependencies[0].Member.Contains("Outer.Value")) return "field";
                    if (!engine.Dependencies[1].Member.Contains("return") || !engine.Dependencies[2].Member.Contains("parameter value")) return "signature";
                    return "ok";
                }
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("host-nested-dependencies", isCollectible: true);
        try { Assert.Equal("ok", context.LoadFromStream(stream).GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null)); }
        finally { context.Unload(); }
    }

    [Fact]
    public void ExplicitServiceInterfaceExportInvokesTargetAndPreservesAliases()
    {
        const string source = """
            using AngelScript;
            public interface ICounter { void Bump(ref int a, ref int b); }
            [ScriptModuleAttribute] public partial class Counter : ICounter {
                public int Calls;
                [ScriptExport] void ICounter.Bump(ref int a, ref int b) { a++; b++; Calls++; }
            }
            public static unsafe class Consumer {
                public static string Run() {
                    var engine = new ScriptEngine(); var counter = new Counter();
                    counter.RegisterBindings(engine);
                    int value = 3;
                    var call = new HostCall { Cell = &value, Target = engine.Target };
                    ((delegate* managed<ref HostCall, void>)engine.Methods["void Bump(int&inout, int&inout)"])(ref call);
                    return value == 5 && counter.Calls == 1 ? "ok" : "alias or target";
                }
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("host-explicit-interface", isCollectible: true);
        try { Assert.Equal("ok", context.LoadFromStream(stream).GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null)); }
        finally { context.Unload(); }
    }

    [Fact]
    public void OperatorsInvokeTypedUnaryBinaryAndReverseOverloads()
    {
        const string source = """
            using AngelScript;
            [ScriptValueType("Number")]
            public partial struct Number {
                public int Value;
                [ScriptExport("Number opNeg() const")] public static Number operator -(Number n) => new Number { Value = -n.Value };
                [ScriptExport("Number opPostInc()") ] public static Number operator ++(Number n) => new Number { Value = n.Value + 1 };
                [ScriptExport("Number opAdd(const Number &in) const")] public static Number operator +(Number a, Number b) => new Number { Value = a.Value + b.Value };
                [ScriptExport("Number opSub_r(int) const")] public static Number operator -(int a, Number b) => new Number { Value = a - b.Value };
            }
            public static unsafe class Consumer {
                public static string Run() {
                    var engine = new ScriptEngine(); Number.RegisterBindings(engine);
                    Number receiver = new() { Value = 4 }, other = new() { Value = 3 }, result = default;
                    var call = new HostCall { Receiver = &receiver, Argument = &other, Result = &result };
                    ((delegate* managed<ref HostCall, void>)engine.Methods["Number opNeg() const"])(ref call);
                    if (result.Value != -4 || receiver.Value != 4) return "unary";
                    ((delegate* managed<ref HostCall, void>)engine.Methods["Number opPostInc()"])(ref call);
                    if (result.Value != 4 || receiver.Value != 5) return "increment";
                    receiver.Value = 4;
                    ((delegate* managed<ref HostCall, void>)engine.Methods["Number opAdd(const Number &in) const"])(ref call);
                    if (result.Value != 7 || other.Value != 3) return "binary";
                    int left = 10; call.Argument = &left;
                    ((delegate* managed<ref HostCall, void>)engine.Methods["Number opSub_r(int) const"])(ref call);
                    return result.Value == 6 && receiver.Value == 4 ? "ok" : "reverse";
                }
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("host-operators", isCollectible: true);
        try { Assert.Equal("ok", context.LoadFromStream(stream).GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null)); }
        finally { context.Unload(); }
    }

    [Fact]
    public void EnumsUseUnderlyingDeclarationsAndPreserveReferenceAliasing()
    {
        const string source = """
            using AngelScript;
            public enum I8 : sbyte { A = -1 } public enum U8 : byte { A = 255 }
            public enum I16 : short { A = -1 } public enum U16 : ushort { A = 65535 }
            public enum I32 : int { A = -1 } public enum U32 : uint { A = 4294967295 }
            public enum I64 : long { A = -1 } public enum U64 : ulong { A = 18446744073709551615 }
            [ScriptValueType("Holder")] public partial struct Holder { public U16 Value; [ScriptProperty] public U16 Number { get => Value; set => Value = value; } }
            [ScriptModule] public static partial class API {
                [ScriptExport] public static I8 A(I8 v) => v;
                [ScriptExport] public static U8 B(U8 v) => v;
                [ScriptExport] public static I16 C(I16 v) => v;
                [ScriptExport] public static U16 D(U16 v) => v;
                [ScriptExport] public static I32 E(I32 v) => v;
                [ScriptExport] public static U32 F(U32 v) => v;
                [ScriptExport] public static I64 G(I64 v) => v;
                [ScriptExport] public static U64 H(U64 v) => v;
                [ScriptExport] public static void Bump(ref I32 a, ref I32 b) { a = (I32)((int)a + 1); b = (I32)((int)b + 1); }
                [ScriptExport] public static void Set(out I32 value) { value = I32.A; }
                [ScriptExport] public static I32 Read(in I32 value) => value;
                [ScriptExport] public static ref I32 Identity(ref I32 value) => ref value;
            }
            public static unsafe class Consumer {
                public static string Run() {
                    var engine = new ScriptEngine(); Holder.RegisterBindings(engine); API.RegisterBindings(engine);
                    if (engine.Fields[0].Declaration != "uint16 Value") return "field";
                    string[] names = { "int8 A(int8)", "uint8 B(uint8)", "int16 C(int16)", "uint16 D(uint16)", "int E(int)", "uint F(uint)", "int64 G(int64)", "uint64 H(uint64)" };
                    foreach (string name in names) if (!engine.Methods.ContainsKey(name)) return name;
                    int value = -7; var call = new HostCall { Cell = &value };
                    ((delegate* managed<ref HostCall, void>)engine.Methods["void Bump(int&inout, int&inout)"])(ref call);
                    if (value != -5) return "alias";
                    ((delegate* managed<ref HostCall, void>)engine.Methods["void Set(int&out)"])(ref call);
                    if (value != -1) return "out";
                    int read = 0; call.Result = &read;
                    ((delegate* managed<ref HostCall, void>)engine.Methods["int Read(int&in)"])(ref call);
                    if (read != -1) return "in";
                    ulong input = ulong.MaxValue, result = 0; call.Argument = &input; call.Result = &result;
                    ((delegate* managed<ref HostCall, void>)engine.Methods["uint64 H(uint64)"])(ref call);
                    return result == input ? "ok" : "value";
                }
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(diagnostics, d => d.Severity == DiagnosticSeverity.Error);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("host-enums", isCollectible: true);
        try { Assert.Equal("ok", context.LoadFromStream(stream).GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null)); }
        finally { context.Unload(); }
    }

    [Fact]
    public void VarargExportIsRejectedWithoutGeneratingATruncatedBinding()
    {
        const string source = """
            [AngelScript.ScriptModuleAttribute] public static partial class API {
                [AngelScript.ScriptExport] public static int Count(int fixedArgument, __arglist) => fixedArgument;
            }
            """;
        var (compilation, diagnostics) = Generate(source);
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        Assert.Contains(diagnostics, d => d.Id == "ASNET002" && d.GetMessage().Contains("vararg", StringComparison.Ordinal));
        Assert.DoesNotContain(compilation.SyntaxTrees, tree => tree.FilePath.EndsWith("Bindings.g.cs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("[AngelScript.ScriptValueType(\"Bad\")] public partial struct Bad { public object Item; }", "ASNET001")]
    [InlineData("[AngelScript.ScriptModuleAttribute] public static partial class Bad { [AngelScript.ScriptExport] public static object F() => null!; }", "ASNET002")]
    [InlineData("[AngelScript.ScriptModuleAttribute] public static class Bad { }", "ASNET003")]
    [InlineData("[AngelScript.ScriptModuleAttribute] public static partial class Bad { [AngelScript.ScriptExport(\"void f()\")] public static void A() {} [AngelScript.ScriptExport(\"void f()\")] public static void B() {} }", "ASNET004")]
    [InlineData("[AngelScript.ScriptValueType(\"Bad\")] public partial struct Bad { [AngelScript.ScriptExport] public static Bad operator -(Bad value) => value; }", "ASNET002")]
    [InlineData("[AngelScript.ScriptValueType(\"Bad\")] public partial struct Bad { [AngelScript.ScriptExport(\"bool opTruth()\")] public static bool operator true(Bad value) => true; public static bool operator false(Bad value) => false; }", "ASNET002")]
    [InlineData("[AngelScript.ScriptValueType(\"Bad\")] public partial struct Bad { [AngelScript.ScriptExport(\"Bad opSub(int)\")] public static Bad operator -(int left, Bad right) => right; }", "ASNET002")]
    public void InvalidDeclarationsProduceDiagnosticsWithoutBrokenOutput(string source, string expected)
    {
        var (compilation, diagnostics) = Generate(source);
        Assert.Contains(diagnostics, d => d.Id == expected && d.Severity == DiagnosticSeverity.Error);
        Assert.DoesNotContain(compilation.SyntaxTrees, tree => tree.FilePath.EndsWith("Bindings.g.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void IncrementalBindingsIgnoreUnrelatedEditsButObserveSignatureAndLayout()
    {
        const string initial = """
            [AngelScript.ScriptValueType("Point")]
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
            public partial struct Point {
                public int X;
                [AngelScript.ScriptExport] public int Scale(int n) => X * n;
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var source = CSharpSyntaxTree.ParseText(initial, path: "Point.cs");
        var unrelated = CSharpSyntaxTree.ParseText("public class Other { }", path: "Other.cs");
        var compilation = CSharpCompilation.Create("IncrementalConsumer",
            new[] { CSharpSyntaxTree.ParseText(Contracts), source, unrelated }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: new[] { new HostBindingsGenerator().AsSourceGenerator() },
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation);

        static IncrementalStepRunReason Reason(GeneratorDriver current) =>
            Assert.Single(Assert.Single(current.GetRunResult().Results).TrackedSteps["ValueBindingModel"]
                .SelectMany(step => step.Outputs)).Reason;

        var changedOther = CSharpSyntaxTree.ParseText("public class Other { public int Value; }", path: "Other.cs");
        compilation = compilation.ReplaceSyntaxTree(unrelated, changedOther);
        driver = driver.RunGenerators(compilation);
        Assert.Contains(Reason(driver), new[] { IncrementalStepRunReason.Unchanged, IncrementalStepRunReason.Cached });
        Assert.All(Assert.Single(driver.GetRunResult().Results).TrackedOutputSteps.SelectMany(pair => pair.Value)
            .SelectMany(step => step.Outputs), output => Assert.Equal(IncrementalStepRunReason.Cached, output.Reason));

        var signature = CSharpSyntaxTree.ParseText(initial.Replace("int Scale(int n)", "int Scale(short n)"), path: "Point.cs");
        compilation = compilation.ReplaceSyntaxTree(source, signature);
        driver = driver.RunGenerators(compilation);
        Assert.Equal(IncrementalStepRunReason.Modified, Reason(driver));
        Assert.Contains("int16", Assert.Single(Assert.Single(driver.GetRunResult().Results).GeneratedSources).SourceText.ToString());

        var layout = CSharpSyntaxTree.ParseText(signature.ToString().Replace("Pack = 1", "Pack = 2"), path: "Point.cs");
        compilation = compilation.ReplaceSyntaxTree(signature, layout);
        driver = driver.RunGenerators(compilation);
        Assert.Equal(IncrementalStepRunReason.Modified, Reason(driver));
    }

    [Fact]
    public void IncrementalDiagnosticsUseCurrentSourceLocations()
    {
        const string invalid = "[AngelScript.ScriptValueType(\"Bad\")] public partial struct Bad { public object Item; }";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var source = CSharpSyntaxTree.ParseText(invalid, path: "Bad.cs");
        var compilation = CSharpCompilation.Create("DiagnosticConsumer",
            new[] { CSharpSyntaxTree.ParseText(Contracts), source }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HostBindingsGenerator().AsSourceGenerator());
        driver = driver.RunGenerators(compilation);
        var updated = CSharpSyntaxTree.ParseText("\n" + invalid, path: "Bad.cs");
        compilation = compilation.ReplaceSyntaxTree(source, updated);
        driver = driver.RunGenerators(compilation);
        var diagnostic = Assert.Single(driver.GetRunResult().Diagnostics, d => d.Id == "ASNET001");
        Assert.Same(updated, diagnostic.Location.SourceTree);
        Assert.Equal(1, diagnostic.Location.GetLineSpan().StartLinePosition.Line);
    }

    private static (Microsoft.CodeAnalysis.Compilation Compilation, IEnumerable<Diagnostic> Diagnostics) Generate(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("HostConsumer_" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(Contracts), CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new HostBindingsGenerator().AsSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (output, diagnostics);
    }
}
