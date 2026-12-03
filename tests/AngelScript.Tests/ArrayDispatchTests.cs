using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript.NativeCompiler;
using AngelScript.StandardLibrary;

namespace AngelScript.Tests;

public sealed unsafe class ArrayDispatchTests
{
    private static readonly VmArrayElementType Int = new(1, VmArrayElementKind.Int32);
    private static nint List(VmArrayOperations heap, params int[] values) =>
        heap.CreateList(Int, (uint)values.Length, MemoryMarshal.AsBytes(values.AsSpan()));
    private static int Read(VmArrayOperations heap, nint array, uint index) =>
        Unsafe.ReadUnaligned<int>((void*)heap.Index(array, index));

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleArraysCompareIdenticalAndNullElements(ScriptDispatchMode mode)
    {
        const string source = "class C {} int run() { C@ c = C(); array<C@> a = {c, null}; array<C@> b = {c, null}; return a == b ? 1 : 0; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(1u, (uint)native.Value);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("handle_equality", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(1, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionRunsDuringArrayAllocations(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { Node@ next; ~Node() { destroyed++; } }
            int run() {
                for (int i=0; i<30; i++) {
                    Node n;
                    array<Node@> a={n};
                }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_array_gc", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(AngelScript.Execution.VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionDuringNestedAndListArrayConstructionMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { Node@ next; ~Node() { destroyed++; } }
            int run() {
                for (int i=0; i<30; i++) {
                    array<array<Node@>> nested(2);
                    Node n;
                    array<Node@> values={n};
                    nested[0]=values;
                }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_nested_array_gc", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(AngelScript.Execution.VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionPreservesFactoryValueAndFailedConstruction(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed, calls, zero;
            Node@ root;
            class Node {
                Node@ next;
                Node() { if (++calls == 35) { int x=1/zero; } }
                ~Node() { destroyed++; if (destroyed == 2) @root=null; }
            }
            int run() {
                @root=Node();
                for (int i=0; i<30; i++) { Node n; }
                array<Node@> values(2, root);
                try { array<Node> failing(5); } catch { }
                return destroyed*100 + (values[0] is null ? 0 : 10) + calls;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_array_registration", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, 3)]
    [InlineData(ScriptDispatchMode.Switch, 4)]
    [InlineData(ScriptDispatchMode.Threaded, 3)]
    [InlineData(ScriptDispatchMode.Threaded, 4)]
    public void FailedValueFactoryCopiesConstructedElementsBeforeUnwind(ScriptDispatchMode mode, int failAt)
    {
        string source = """
            int calls, destroyed, zero;
            class Watcher { ~Watcher() { destroyed++; } }
            class Node {
                Watcher@ edge;
                Node() { if (++calls == FAIL_AT) { int x=1/zero; } }
            }
            int run() {
                Node value;
                @value.edge=Watcher();
                try { array<Node> failing(4, value); } catch { }
                @value.edge=null;
                return destroyed;
            }
            """.Replace("FAIL_AT", failAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(0u, (uint)native.Value);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("failed_value_factory_copy", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayFactoryValueReadsReferenceAfterRegistrationSweep(ScriptDispatchMode mode)
    {
        const string source = """
            Node@ root;
            int destroyed;
            class Node {
                Node@ next; int id;
                ~Node() { destroyed++; if (id == 1) @root=null; }
            }
            int run() {
                @root=Node();
                { Node old; old.id=1; }
                array<Node@> values(2, root);
                return destroyed*10 + (values[0] is null ? 0 : 1);
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("array_factory_sweep_order", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCycleDetectionHandlesArrayObjectCycles(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { array<Node@> children; ~Node() { destroyed++; } }
            int run() {
                { Node n; n.children.insertLast(n); }
                for (int i=0; i<250; ++i) { Node n; }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_array_cycle", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(AngelScript.Execution.VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void RegisteredComparatorIdentityIsRecognizedExactly()
    {
        Assert.True(VmArrayOperations.IsComparatorSort(0x71f3c6c644a035d1UL));
        Assert.False(VmArrayOperations.Supports(0x71f3c6c644a035d0UL));
    }

    [Fact]
    public void ArrayTemplateCallbackIsRecognizedAsCompilerOnly()
    {
        const ulong identity = 0xbf48403ed4ed129bUL;
        Assert.True(VmArrayOperations.Supports(identity));
        Assert.True(VmArrayOperations.IsCompilerOnly(identity));
        Assert.False(VmArrayOperations.IsComparatorSort(identity));
        Assert.False(VmArrayOperations.Supports(identity ^ 1));
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayForeachMatchesNative(ScriptDispatchMode mode)
    {
        const string source = "int run() { array<int> values={3,1,2}; int sum=0; foreach (auto value, auto index : values) { sum=sum*10+value+int(index); } return sum; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(324u, (uint)native.Value);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("foreach_array", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData("array<int> a={3,1,2}; a.sortAsc(); a[1]=7; return a[0]*100+a[1]*10+a[2];")]
    [InlineData("array<uint8> a={1,2,3,4}; a.insertAt(1, uint8(8)); a.removeRange(2,2); return int(a[0])*100+int(a[1])*10+int(a[2]);")]
    [InlineData("array<int> a(4, 7); a.resize(6); a[5]=3; a.reverse(); return int(a.length())*100+a[0]*10+a[1];")]
    [InlineData("array<int> a={4,2,4}; array<int> b=a; b[0]=8; return a[0]*100+b[0]*10+b.find(4);")]
    [InlineData("array<int>@ a=array<int>(2); @a=array<int>(3); a[2]=9; return int(a.length())*10+a[2];")]
    [InlineData("array<double> a={2.0,1.0,3.0}; a.sortDesc(); return int(a[0]*100+a[1]*10+a[2]);")]
    [InlineData("array<int> a={1,4}; array<int> b={2,3}; a.insertAt(1,b); return a[0]*1000+a[1]*100+a[2]*10+a[3];")]
    [InlineData("array<int> a={1,2}; a.insertAt(1,a); return a[0]*1000+a[1]*100+a[2]*10+a[3];")]
    public void PrimitiveArrayScriptsMatchNativeAfterCompilerDisposal(string body)
    {
        string source = $"int run() {{ {body} }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = ScriptDispatchMode.Switch });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("arrays", new ScriptSection("arrays", source));
        using (module)
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
        }
    }

    [Theory]
    [InlineData("array<string> a={'b','a','c'}; a.sortAsc(); a.insertAt(1, 'z'); a.removeAt(0); return int(a[0][0])*10000+int(a[1][0])*100+int(a[2][0]);")]
    [InlineData("array<string> a={'one','two'}; array<string> b=a; b[0]='x'; return int(a[0].length())*100+int(b[0].length())*10+int(b.find('two')); ")]
    [InlineData("array<array<int>> a={{1,2},{3,4}}; array<array<int>> b=a; b[0][1]=9; return a[0][1]*100+b[0][1]*10+a[1][0];")]
    [InlineData("array<array<int>@> a; array<int>@ b=array<int>(2,7); a.insertLast(b); a.insertLast(b); @a[0]=null; return int(a[1].length())*10+a[1][1];")]
    [InlineData("array<Node@> a; Node@ n=Node(); n.value=7; a.insertLast(n); a.insertLast(n); @a[0]=null; return a[1].value*10+a.findByRef(n);")]
    [InlineData("array<Node@> a; Node@ n=Node(); n.value=3; a.insertLast(n); @n=Node(); n.value=1; a.insertLast(n); @n=Node(); n.value=2; a.insertLast(n); a.sortAsc(); return a[0].value*100+a[1].value*10+a[2].value;")]
    [InlineData("array<Node@> a; Node@ n=Node(); n.value=3; a.insertLast(n); @n=Node(); n.value=7; a.insertLast(n); @n=Node(); n.value=7; return a.find(n)*10+a.find(1,n);")]
    public void ObjectAndHandleArraysMatchNative(string body)
    {
        string source = "class Node { int value; int opCmp(const Node &in other) const { return value-other.value; } } int run() { " + body + " }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = ScriptDispatchMode.Switch });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("objects", new ScriptSection("objects", source));
        using (module)
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
        }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, "array<Node> a(2); a[0].value=4; a[1].value=7; a.resize(3); return a[0].value*100+a[1].value*10+a[2].value;")]
    [InlineData(ScriptDispatchMode.Threaded, "array<Node> a(2); a[0].value=4; a[1].value=7; a.resize(3); return a[0].value*100+a[1].value*10+a[2].value;")]
    [InlineData(ScriptDispatchMode.Switch, "Node n; n.value=6; array<Node> a(2,n); array<Node> b; b=a; b[0].value=9; return a[0].value*100+b[0].value*10+b[1].value;")]
    [InlineData(ScriptDispatchMode.Threaded, "Node n; n.value=6; array<Node> a(2,n); array<Node> b; b=a; b[0].value=9; return a[0].value*100+b[0].value*10+b[1].value;")]
    [InlineData(ScriptDispatchMode.Switch, "array<Node> a(2); a[0].value=3; a[1].value=5; a.insertAt(1,a); return a[0].value*1000+a[1].value*100+a[2].value*10+a[3].value;")]
    [InlineData(ScriptDispatchMode.Threaded, "array<Node> a(2); a[0].value=3; a[1].value=5; a.insertAt(1,a); return a[0].value*1000+a[1].value*100+a[2].value*10+a[3].value;")]
    public void ScriptClassValueOperationsMatchNative(ScriptDispatchMode mode, string body)
    {
        string source = "class Node { int value; Node() { value=2; } } int run() { " + body + " }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("class_values", new ScriptSection("class_values", source));
        using (module)
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
        }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ScriptClassArrayAssignmentInvokesScriptOperator(ScriptDispatchMode mode)
    {
        const string source = """
            int calls;
            class Node {
                int value;
                Node() { value = 1; }
                Node &opAssign(const Node &in other) { calls++; value = other.value + 1; return this; }
            }
            int run() { Node n; n.value=4; array<Node> a(2,n); return calls*100+a[0].value*10+a[1].value; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("class_assign", new ScriptSection("class_assign", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ScriptClassArrayCopiesObjectMembersIndependently(ScriptDispatchMode mode)
    {
        const string source = """
            class Node { string text; Node() { text = 'abc'; } }
            int run() {
                array<Node> a(1); array<Node> b; b=a;
                b[0].text[0] = 120;
                return int(a[0].text[0])*1000 + int(b[0].text[0]);
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_value", new ScriptSection("nested_value", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Fact]
    public void NestedScriptValueArraysCopyIndependently()
    {
        const string source = "class Node { int value; Node() { value=2; } } int run() { array<array<Node>> a(1); a[0].resize(1); a[0][0].value=7; array<array<Node>> b=a; b[0][0].value=9; return a[0][0].value*10+b[0][0].value; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_values", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        var status = context.Execute();
        Assert.True(status == ScriptExecutionStatus.Finished, $"{status}: {context.Exception}");
        Assert.Equal((int)(uint)native.Value, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedArrayMembersOfClassValuesMatchNative(ScriptDispatchMode mode)
    {
        const string source = """
            class Leaf { int value; }
            class Container { array<array<Leaf>> values; }
            int run() {
                array<Container> a(1); a[0].values.resize(1); a[0].values[0].resize(1);
                a[0].values[0][0].value=3; array<Container> b; b=a;
                b[0].values[0][0].value=8;
                return a[0].values[0][0].value*10+b[0].values[0][0].value;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_members", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void DeepNestedArrayAssignmentsAndAliasingMatchNative(ScriptDispatchMode mode)
    {
        const string source = """
            class Node { int value; Node() { value=2; } }
            int run() {
                array<array<array<Node>>> a(1); a[0].resize(1); a[0][0].resize(2);
                a[0][0][0].value=4; a[0][0][1].value=7;
                array<array<array<Node>>> b; b=a; b[0][0][0].value=9;
                a.insertAt(1,a); a[1][0][0].value=5; a=a;
                return a[0][0][0].value*1000+a[1][0][0].value*100+b[0][0][0].value*10+b[0][0][1].value;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("deep_nested", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void UncaughtArrayAssignmentFailurePreservesCallbackStack(ScriptDispatchMode mode)
    {
        const string source = """
            int zero;
            class Node {
                Node &opAssign(const Node &in other) { int value=1/zero; return this; }
            }
            void run() { array<Node> a(1), b; b=a; }
            """;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("assignment_stack", new ScriptSection("assignment", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("void run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        var error = Assert.IsType<ScriptExceptionInfo>(context.Exception);
        Assert.Contains("opAssign", error.ScriptStack[0].Declaration);
        Assert.Equal("assignment", error.ScriptStack[0].Section);
        Assert.Contains(error.ScriptStack, frame => frame.Declaration.Contains("run", StringComparison.Ordinal));
        context.Reset();
        Assert.Contains("opAssign", error.ScriptStack[0].Declaration);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedArrayAssignmentExceptionMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int calls; int zero;
            class Node {
                int value;
                Node &opAssign(const Node &in other) { calls++; if (calls == 2) { int x=1/zero; } value=other.value; return this; }
            }
            int run() {
                array<array<Node>> a(1); a[0].resize(3); a[0][2].value=7;
                array<array<Node>> b;
                try { b=a; } catch { return calls*10+b[0][2].value; }
                return -1;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_failure", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ObjectArrayMemberFailureCopiesRemainingProperties(ScriptDispatchMode mode)
    {
        const string source = """
            int calls; int zero; int destroyed;
            class Leaf {
                int value;
                ~Leaf() { destroyed++; }
                Leaf &opAssign(const Leaf &in other) {
                    calls++; if (calls == 2) { int x=1/zero; }
                    value=other.value; return this;
                }
            }
            class Box { array<array<Leaf>> values; int tail; string text; array<int> numbers; }
            class Outer { Box box; int after; }
            int copy() {
                Outer a; a.box.values.resize(1); a.box.values[0].resize(3);
                a.box.values[0][2].value=7; a.box.tail=4; a.box.text='xyz';
                a.box.numbers.resize(1); a.box.numbers[0]=8; a.after=5;
                Outer b;
                try { b=a; } catch {
                    if (b.box.tail != 4 || b.after != 5 || b.box.text != 'xyz' ||
                        b.box.numbers.length() != 1 || b.box.numbers[0] != 8) return -100;
                    return calls*10+b.box.values[0][2].value;
                }
                return -200;
            }
            int run() { int result=copy(); return result*100+destroyed; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.True(unchecked((int)native.Value) >= 0);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("object_array_failure", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayOfDerivedObjectsContinuesAfterMemberFailure(ScriptDispatchMode mode)
    {
        const string source = """
            int calls; int zero;
            class Leaf {
                int value;
                Leaf &opAssign(const Leaf &in other) {
                    calls++; if (calls == 1) { int x=1/zero; }
                    value=other.value; return this;
                }
            }
            class Base { array<Leaf> values; int baseTail; }
            class Derived : Base { int derivedTail; }
            int run() {
                array<Derived> a(2); a[0].values.resize(2); a[1].values.resize(1);
                a[0].values[1].value=3; a[1].values[0].value=8;
                a[0].baseTail=4; a[0].derivedTail=5;
                a[1].baseTail=6; a[1].derivedTail=7;
                array<Derived> b;
                try { b=a; } catch {
                    if (b[0].baseTail != 4 || b[0].derivedTail != 5 ||
                        b[1].baseTail != 6 || b[1].derivedTail != 7) return -1;
                    return calls*100+b[0].values[1].value*10+b[1].values[0].value;
                }
                return -2;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.True(unchecked((int)native.Value) >= 0);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("derived_array_failure", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }


    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedObjectArrayCallbackCatchesRemainLocal(ScriptDispatchMode mode)
    {
        const string source = """
            int zero; int caught; int calls;
            class Leaf {
                int value;
                Leaf &opAssign(const Leaf &in other) {
                    calls++; try { int x=1/zero; } catch { caught++; }
                    value=other.value; return this;
                }
            }
            class Box { array<Leaf> values; int tail; }
            int run() {
                array<Box> a(1); a[0].values.resize(2); a[0].values[1].value=7; a[0].tail=4;
                array<Box> b; b=a;
                return calls*1000+caught*100+b[0].tail*10+b[0].values[1].value;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("object_array_local_catch", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }



    [Theory]
    [InlineData(ScriptDispatchMode.Switch, 2)]
    [InlineData(ScriptDispatchMode.Switch, 3)]
    [InlineData(ScriptDispatchMode.Threaded, 2)]
    [InlineData(ScriptDispatchMode.Threaded, 3)]
    public void FailedArrayFactoryRegistersBeforeUnwindingCaller(ScriptDispatchMode mode, int failAt)
    {
        string source = """
            int calls; int trace; int zero;
            class Guard { int id; ~Guard() { trace = trace*10 + id; } }
            class Node {
                Node@ edge; int id;
                Node() {
                    id = ++calls;
                    if (id == FAIL_AT) { Guard inner; inner.id=3; int x=1/zero; }
                }
                ~Node() { trace = trace*10 + id; }
            }
            void construct() { Guard outer; outer.id=8; array<Node> values(4); }
            int run() { try { construct(); } catch { trace=trace*10+9; } return trace; }
            """.Replace("FAIL_AT", failAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("failed_array_gc_order", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayFactoryFailureInsideCollectorDestructorMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int calls; int trace; int zero;
            class Guard { ~Guard() { trace=trace*10+4; } }
            class Bomb {
                Bomb@ edge; int id;
                Bomb() { id=++calls; if (id == 2) { Guard g; int x=1/zero; } }
                ~Bomb() { trace=trace*10+id; }
            }
            class Victim {
                Victim@ edge; int id;
                ~Victim() {
                    trace=trace*10+id;
                    if (id == 5) {
                        try { array<Bomb> bombs(3); }
                        catch { trace=trace*10+7; }
                    }
                }
            }
            int run() {
                { Victim first; first.id=5; }
                { Victim trigger; trigger.id=6; }
                return trace;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_collector_failure", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, 1)]
    [InlineData(ScriptDispatchMode.Switch, 2)]
    [InlineData(ScriptDispatchMode.Switch, 3)]
    [InlineData(ScriptDispatchMode.Threaded, 1)]
    [InlineData(ScriptDispatchMode.Threaded, 2)]
    [InlineData(ScriptDispatchMode.Threaded, 3)]
    public void ScriptClassArrayConstructorFailureMatchesNative(ScriptDispatchMode mode, int failAt)
    {
        string source = """
            int created; int destroyed; int zero;
            class Node {
                Node() { created++; if (created == FAIL_AT) { int x = 1 / zero; } }
                ~Node() { destroyed++; }
            }
            int run() { try { array<Node> a(3); } catch { return created*10+destroyed; } return -1; }
            int destroyedCount() { return destroyed; }
            """.Replace("FAIL_AT", failAt.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("constructor_failure", new ScriptSection("constructor_failure", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
        context.Dispose();
        using var observer = engine.CreateContext();
        observer.Prepare(module.GetFunction("int destroyedCount()"));
        Assert.Equal(ScriptExecutionStatus.Finished, observer.Execute());
        Assert.Equal(failAt, observer.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, "a.sort(less);", 1234)]
    [InlineData(ScriptDispatchMode.Threaded, "a.sort(less);", 1234)]
    [InlineData(ScriptDispatchMode.Switch, "a.sort(less, 1, 2);", 4132)]
    [InlineData(ScriptDispatchMode.Threaded, "a.sort(less, 1, 2);", 4132)]
    [InlineData(ScriptDispatchMode.Switch, "a.sort(less, 1, 100);", 4123)]
    [InlineData(ScriptDispatchMode.Threaded, "a.sort(less, 1, 100);", 4123)]
    public void ComparatorSortMatchesNative(ScriptDispatchMode mode, string operation, int expected)
    {
        string source = "bool less(const int &in a, const int &in b) { return a < b; } " +
            "int run() { array<int> a={4,3,1,2}; " + operation +
            " return a[0]*1000+a[1]*100+a[2]*10+a[3]; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(expected, unchecked((int)native.Value));
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("sort", new ScriptSection("sort", source));
        using (module)
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(expected, context.GetReturnValue<int>());
        }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayElementDestructorCanReadOwningArray(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node { int id; ~Node() { trace = a[0].id; } }
            array<Node> a(1);
            int run() { a[0].id=7; a.resize(0); return trace; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("array_reentry", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayDestructorCanMutateAnotherElement(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node {
                int id;
                ~Node() {
                    if (id == 1) { a[1].id = 4; trace = a[0].id; }
                    else { trace = trace * 10 + id; }
                }
            }
            array<Node> a(2);
            int run() { a[0].id=1; a[1].id=2; a.resize(0); return trace; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("array_element_reentry", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ArrayDestructorCanReverseSingleElementArray(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node { ~Node() { a.reverse(); trace=1; } }
            array<Node> a(1);
            int run() { a.resize(0); return trace; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("array_structural_reentry", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, 1)]
    [InlineData(ScriptDispatchMode.Switch, 2)]
    [InlineData(ScriptDispatchMode.Threaded, 1)]
    [InlineData(ScriptDispatchMode.Threaded, 2)]
    public void ArrayDestructorCanSortEmptyOrSingleElementRanges(ScriptDispatchMode mode, int length)
    {
        string source = """
            int trace, comparisons;
            class Node {
                int opCmp(const Node &in other) const { comparisons++; return 0; }
                ~Node() {
                    a.sortAsc(999, 0); a.sortDesc(999, 1);
                    a.sort(less, 999, 0); a.sort(less, 999, 1);
                    if (a.length() == 1) { a.sortAsc(); a.sortDesc(); }
                    trace += 10;
                }
            }
            bool less(const Node &in left, const Node &in right) { comparisons++; return false; }
            array<Node> a(LENGTH);
            int run() { a.resize(0); return trace + comparisons; }
            """.Replace("LENGTH", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(length * 10, unchecked((int)native.Value));
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("array_noop_sort_reentry", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleArrayAssignmentReleasesEachOldElementBeforeCopyingNext(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node {
                int id;
                ~Node() { if (id <= 2) trace = trace * 10 + a[1].id; }
            }
            array<Node@> a(2), b(2);
            Node@ make(int id) { Node n; n.id=id; return n; }
            int run() {
                @a[0]=make(1); @a[1]=make(2);
                @b[0]=make(3); @b[1]=make(4);
                a=b;
                return trace * 100 + a[0].id * 10 + a[1].id;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("handle_assignment_order", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleDestructorCanAppendBeyondRemovalRange(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node {
                int id;
                ~Node() { if (id == 1) { Node@ empty; a.insertLast(empty); trace = int(a.length()); } }
            }
            array<Node@> a;
            Node@ make(int id) { Node n; n.id=id; return n; }
            int run() {
                a.reserve(4); a.insertLast(make(1)); a.insertLast(make(2));
                a.removeAt(0);
                return trace * 100 + int(a.length()) * 10 + a[0].id;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("handle_removal_reentry", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleAssignmentShrinksBeforeReplacingElements(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node { int id; ~Node() { if (id <= 3) trace = trace * 10 + id; } }
            array<Node@> a(3), b(1);
            Node@ make(int id) { Node n; n.id=id; return n; }
            int run() {
                @a[0]=make(1); @a[1]=make(2); @a[2]=make(3); @b[0]=make(4);
                a=b;
                return trace * 10 + a[0].id;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("handle_assignment_shrink", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleDestructorCanRemoveDisjointSuffix(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Node {
                int id;
                ~Node() { if (id == 1) a.removeLast(); trace = trace * 10 + id; }
            }
            array<Node@> a;
            Node@ make(int id) { Node n; n.id=id; return n; }
            int run() {
                a.reserve(3); a.insertLast(make(1)); a.insertLast(make(2)); a.insertLast(make(3));
                a.removeAt(0);
                return trace * 100 + int(a.length()) * 10 + a[0].id;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_handle_removal", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedArrayRemovalOrderMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Leaf { int id; ~Leaf() { trace=trace*10+id; } }
            class Outer { array<Leaf> children; int id; ~Outer() { trace=trace*10+id; } }
            int run() {
                array<Outer> a(2);
                a[0].id=1; a[0].children.resize(1); a[0].children[0].id=2;
                a[1].id=3; a[1].children.resize(1); a[1].children[0].id=4;
                a.resize(0);
                return trace;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_removal", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void NestedArrayElementDestructionOrderMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int trace;
            class Leaf { int id; ~Leaf() { trace = trace * 10 + id; } }
            class Outer { array<Leaf> children; int id; ~Outer() { trace = trace * 10 + id; } }
            int run() {
                {
                    array<Outer> a(2);
                    a[0].id=1; a[0].children.resize(1); a[0].children[0].id=2;
                    a[1].id=3; a[1].children.resize(1); a[1].children[0].id=4;
                }
                return trace;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_destructors", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void HandleComparisonAndObjectArrayEqualityMatchNative(ScriptDispatchMode mode)
    {
        const string source = """
            class Node {
                int value;
                int opCmp(const Node@ other) const { return value - other.value; }
                bool opEquals(const Node@ other) const { return value == other.value; }
            }
            int run() {
                Node a; a.value=3; Node b; b.value=1; Node c; c.value=3;
                array<Node@> left={a,b}; array<Node@> right={c,b};
                int result = left == right ? 100 : 0;
                result += left.find(c) * 10;
                left.sortAsc();
                return result + left[0].value;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("handle_comparison", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    private sealed class InterruptState
    {
        internal ScriptContext? Context;
        internal bool Abort;
        internal int Calls;
    }

    private static void Interrupt(ref HostCall call)
    {
        var state = (InterruptState)call.Target!;
        if (state.Calls++ != 0) return;
        if (state.Abort) state.Context!.Abort();
        else state.Context!.RequestSuspend();
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticSweepDestructorAbortReleasesGuardOnReset(ScriptDispatchMode mode)
    {
        var interrupt = new InterruptState { Abort = true };
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("void interrupt()", &Interrupt, interrupt);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_gc_abort", new ScriptSection("main", """
            class Node { Node@ next; ~Node() { interrupt(); } }
            int run() { for (int i=0; i<30; i++) { Node n; array<Node@> a={n}; } return 1; }
            int again() { Node n; return 42; }
            """));
        using var context = engine.CreateContext();
        interrupt.Context = context;
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Aborted, context.Execute());
        Assert.True(interrupt.Calls > 0);
        context.Reset();
        context.Prepare(module.GetFunction("int again()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void NestedArrayAssignmentCanSuspendOrAbort(ScriptDispatchMode mode, bool abort)
    {
        var interrupt = new InterruptState { Abort = abort };
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("void interrupt()", &Interrupt, interrupt);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_interrupt", new ScriptSection("main", """
            class Node {
                int value;
                Node &opAssign(const Node &in other) { interrupt(); value=other.value; return this; }
            }
            int run() {
                array<array<Node>> a(1); a[0].resize(1); a[0][0].value=7;
                array<array<Node>> b; b=a; return b[0][0].value;
            }
            """));
        using var context = engine.CreateContext();
        interrupt.Context = context;
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(abort ? ScriptExecutionStatus.Aborted : ScriptExecutionStatus.Suspended, context.Execute());
        if (!abort)
        {
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(7, context.GetReturnValue<int>());
        }
        context.Reset();
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void ObjectArrayMemberDeferredFailureCanSuspendOrAbort(ScriptDispatchMode mode, bool abort)
    {
        var interrupt = new InterruptState { Abort = abort };
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("void interrupt()", &Interrupt, interrupt);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("object_array_interrupt", new ScriptSection("main", """
            int zero; int calls;
            class Leaf {
                int value;
                Leaf &opAssign(const Leaf &in other) {
                    calls++; if (calls == 1) { int x=1/zero; }
                    interrupt(); value=other.value; return this;
                }
            }
            class Box { array<array<Leaf>> values; int tail; }
            int run() {
                Box a; a.values.resize(1); a.values[0].resize(2); a.values[0][1].value=7; a.tail=4;
                Box b; try { b=a; } catch { return calls*100+b.tail*10+b.values[0][1].value; }
                return -1;
            }
            """));
        using var context = engine.CreateContext();
        interrupt.Context = context;
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(abort ? ScriptExecutionStatus.Aborted : ScriptExecutionStatus.Suspended, context.Execute());
        if (!abort)
        {
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(247, context.GetReturnValue<int>());
        }
        context.Reset();
    }



    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ComparatorCanSuspendOrAbort(bool abort)
    {
        var interrupt = new InterruptState { Abort = abort };
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("void interrupt()", &Interrupt, interrupt);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("interrupt", new ScriptSection("interrupt", """
            bool less(const int &in a, const int &in b) { interrupt(); return a < b; }
            int run() { array<int> a={3,1,2}; a.sort(less); return a[0]*100+a[1]*10+a[2]; }
            """));
        using var context = engine.CreateContext();
        interrupt.Context = context;
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(abort ? ScriptExecutionStatus.Aborted : ScriptExecutionStatus.Suspended, context.Execute());
        if (!abort)
        {
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(123, context.GetReturnValue<int>());
        }
        context.Reset();
    }

    [Fact]
    public void ComparatorExceptionUnwindsToCallerCatch()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("failure", new ScriptSection("failure", """
            int zero;
            bool less(const int &in a, const int &in b) { return (a / zero) < b; }
            int run() { array<int> a={3,1,2}; try { a.sort(less); } catch { return 42; } return 0; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void OutOfBoundsIndexRaisesScriptException()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("bounds", new ScriptSection("bounds", "int run() { array<int> a={1}; return a[1]; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
    }

    [Fact]
    public void PrimitiveOperationsMatchNativeSequence()
    {
        using var heap = new VmArrayOperations();
        nint a = List(heap, 3, 1, 2);
        int four = 4;
        heap.Insert(a, 1, (nint)(&four));
        heap.Sort(a);
        heap.RemoveAt(a, 1);
        heap.Reverse(a);
        int result = Read(heap, a, 0) * 100 + Read(heap, a, 1) * 10 + Read(heap, a, 2);
        const string script = "int run() { array<int> a={3,1,2}; a.insertAt(1,4); a.sortAsc(); a.removeAt(1); a.reverse(); return a[0]*100+a[1]*10+a[2]; }";
        var native = NativeReference.Execute(script, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), result);
        heap.Release(a);
    }

    [Fact]
    public void SelfInsertionAssignmentAndSearchMatchNative()
    {
        using var heap = new VmArrayOperations();
        nint a = List(heap, 1, 2, 3), b = heap.Create(Int);
        heap.InsertArray(a, 1, a);
        heap.Assign(b, a);
        int two = 2;
        int result = (int)heap.Length(b) * 100000 + Read(heap, b, 1) * 10000 + Read(heap, b, 3) * 1000 + Read(heap, b, 4) * 100 + heap.Find(b, (nint)(&two)) * 10 + (heap.Equals(a, b) ? 1 : 0);
        const string script = "int run() { array<int> a={1,2,3}; a.insertAt(1,a); array<int> b; b=a; return int(b.length())*100000+b[1]*10000+b[3]*1000+b[4]*100+b.find(2)*10+(a==b?1:0); }";
        var native = NativeReference.Execute(script, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), result);
        heap.Release(a); heap.Release(b);
    }

    [Fact]
    public void FactoryResizeRangeSortAndSearchMatchNative()
    {
        using var heap = new VmArrayOperations();
        int value = 7;
        nint a = heap.Create(Int, 3, (nint)(&value));
        int one = 1, four = 4;
        heap.Insert(a, 1, (nint)(&one));
        heap.InsertLast(a, (nint)(&four));
        heap.Sort(a, 1, 3, false);
        heap.RemoveRange(a, 2, 2);
        heap.Resize(a, 4);
        int result = Read(heap, a, 0) * 1000 + Read(heap, a, 1) * 100 + Read(heap, a, 2) * 10 + heap.Find(a, (nint)(&four));
        const string script = "int run() { array<int> a(3,7); a.insertAt(1,1); a.insertLast(4); a.sortDesc(1,3); a.removeRange(2,2); a.resize(4); return a[0]*1000+a[1]*100+a[2]*10+a.find(4); }";
        var native = NativeReference.Execute(script, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), result);
        heap.Release(a);
    }

    [Fact]
    public void HandlesRemainStableAndReferenceCountedAcrossGrowth()
    {
        using var heap = new VmArrayOperations();
        nint a = List(heap, 1, 2);
        heap.AddRef(a);
        heap.Reserve(a, 100);
        heap.Release(a);
        Assert.Equal(2u, heap.Length(a));
        Assert.Equal(2, Read(heap, a, 1));
        heap.Release(a);
        Assert.Throws<InvalidOperationException>(() => heap.Length(a));
    }

    [Fact]
    public void ArrayCollectorReferenceIsRegisteredAfterDeferredConstruction()
    {
        using var objectHeap = new AngelScript.Memory.VmHeap();
        using var arrays = new VmArrayOperations();
        var type = new VmArrayElementType(4, VmArrayElementKind.Int32, CollectorHeap: objectHeap);
        Assert.Throws<InvalidOperationException>(() => arrays.Create(type));
        Assert.Empty(objectHeap.NewGcNodes);
        nint array = arrays.Create(type, deferCollector: true);
        var pending = Assert.Single(arrays.Snapshot());
        Assert.False(pending.CollectorOwned);
        Assert.Equal(1u, pending.References);
        Assert.Empty(objectHeap.NewGcNodes);
        Assert.Empty(objectHeap.OldGcNodes);
        arrays.CompleteVmConstruction(array);
        var registered = Assert.Single(arrays.Snapshot());
        Assert.True(registered.CollectorOwned);
        Assert.Equal(2u, registered.References);
        var node = Assert.Single(objectHeap.NewGcNodes);
        Assert.Equal((byte)2, node.Kind);
        Assert.Equal(array, node.Value);
        objectHeap.PromoteGcNodes();
        Assert.Empty(objectHeap.NewGcNodes);
        Assert.Equal(node, Assert.Single(objectHeap.OldGcNodes));
        arrays.CompleteVmConstruction(array);
        Assert.Equal(2u, Assert.Single(arrays.Snapshot()).References);
        arrays.Release(array);
        Assert.True(arrays.CanSweepCollectorReference(array));
        var storage = arrays.DetachForVmCollectorRelease(array);
        Assert.NotNull(storage);
        arrays.FinishVmRelease(array, storage!);
        Assert.Empty(objectHeap.OldGcNodes);
        Assert.Empty(arrays.Snapshot());
    }

    [Fact]
    public void HandleCopiesAndSelfInsertionRetainExactlyOneReferencePerSlot()
    {
        using var heap = new VmArrayOperations();
        int references = 0;
        var type = new VmArrayElementType(42, VmArrayElementKind.Handle,
            AddRef: _ => references++, Release: _ => references--);
        nint value = 1234;
        nint a = heap.Create(type), b = heap.Create(type);
        heap.InsertLast(a, (nint)(&value));
        heap.InsertLast(a, (nint)(&value));
        heap.Assign(b, a);
        heap.InsertArray(a, 1, a);
        Assert.Equal(6, references);
        heap.RemoveAt(a, 0);
        Assert.Equal(5, references);
        heap.Release(a);
        Assert.Equal(2, references);
        heap.Release(b);
        Assert.Equal(0, references);
    }

    [Fact]
    public void ObjectCopiesPreserveIndependentPayloadsAndReleaseEachValue()
    {
        using var heap = new VmArrayOperations();
        int allocations = 0;
        var type = new VmArrayElementType(43, VmArrayElementKind.Object,
            Create: () => { allocations++; return (nint)NativeMemory.AllocZeroed(4); },
            Assign: (destination, source) => Unsafe.WriteUnaligned((void*)destination, Unsafe.ReadUnaligned<int>((void*)source)),
            Release: value => { allocations--; NativeMemory.Free((void*)value); });
        int value = 7;
        nint a = heap.Create(type, 2, (nint)(&value));
        nint b = heap.Create(type);
        heap.Assign(b, a);
        heap.InsertArray(a, 1, a);
        Unsafe.WriteUnaligned((void*)heap.Index(a, 0), 9);
        Assert.Equal(7, Unsafe.ReadUnaligned<int>((void*)heap.Index(b, 0)));
        Assert.Equal(7, Unsafe.ReadUnaligned<int>((void*)heap.Index(a, 1)));
        heap.Release(a);
        heap.Release(b);
        Assert.Equal(0, allocations);
    }

    [Fact]
    public void BoundsTypesAndPayloadAreChecked()
    {
        using var heap = new VmArrayOperations();
        nint a = heap.Create(Int);
        Assert.Throws<IndexOutOfRangeException>(() => heap.RemoveLast(a));
        Assert.Throws<IndexOutOfRangeException>(() => heap.Index(a, 0));
        Assert.Throws<ArgumentException>(() => heap.CreateList(Int, 1, new byte[3]));
        Assert.Throws<ArgumentException>(() => heap.Create(new(2, VmArrayElementKind.Handle)));
        nint b = heap.Create(new(3, VmArrayElementKind.Float));
        Assert.Throws<InvalidOperationException>(() => heap.Assign(a, b));
        heap.Release(a); heap.Release(b);
    }

    [Fact]
    public void FloatingEqualityUsesNativeNumericComparison()
    {
        using var heap = new VmArrayOperations();
        var type = new VmArrayElementType(2, VmArrayElementKind.Float);
        float zero = 0, negativeZero = -0f, nan = float.NaN;
        nint a = heap.Create(type, 1, (nint)(&zero));
        nint b = heap.Create(type, 1, (nint)(&negativeZero));
        Assert.True(heap.Equals(a, b));
        Unsafe.WriteUnaligned((void*)heap.Index(a, 0), nan);
        Unsafe.WriteUnaligned((void*)heap.Index(b, 0), nan);
        Assert.False(heap.Equals(a, b));
        Assert.Equal(-1, heap.Find(a, (nint)(&nan)));
        heap.Release(a); heap.Release(b);
    }
}
