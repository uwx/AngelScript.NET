using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed unsafe class VmObjectTests
{
    [Fact]
    public void AutomaticOldSweepVisitsOneNodePerEventAndRevisitsSwappedSlot()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        heap.RegisterGcNode(0, (nint)1);
        heap.RegisterGcNode(0, (nint)2);
        heap.PromoteGcNodes();
        heap.RegisterGcNode(0, (nint)3);

        Assert.True(heap.BeginAutomaticSweep());
        Assert.True(heap.TryGetAutomaticSweepNode(out var first));
        Assert.Equal((nint)1, first.Value);
        heap.ForgetGcNode(first.Value);
        heap.CompleteAutomaticSweepNode(first, false, true);
        Assert.True(heap.TryGetAutomaticSweepNode(out var young));
        Assert.Equal((nint)3, young.Value);
        heap.CompleteAutomaticSweepNode(young, true, false);
        Assert.False(heap.TryGetAutomaticSweepNode(out _));
        heap.EndAutomaticSweep();

        Assert.True(heap.BeginAutomaticSweep());
        Assert.True(heap.TryGetAutomaticSweepNode(out var swapped));
        Assert.Equal((nint)2, swapped.Value);
        heap.CompleteAutomaticSweepNode(swapped, true, false);
        while (heap.TryGetAutomaticSweepNode(out var node))
            heap.CompleteAutomaticSweepNode(node, true, false);
        heap.EndAutomaticSweep();
    }

    [Fact]
    public void AutomaticSweepCountsNewNodesRegisteredDuringOldRelease()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        heap.RegisterGcNode(0, (nint)1);
        heap.PromoteGcNodes();
        heap.RegisterGcNode(0, (nint)2);
        Assert.True(heap.BeginAutomaticSweep());
        Assert.True(heap.TryGetAutomaticSweepNode(out var old));
        Assert.Equal((nint)1, old.Value);
        heap.ForgetGcNode(old.Value);
        heap.RegisterGcNode(0, (nint)3);
        heap.CompleteAutomaticSweepNode(old, false, true);
        Assert.True(heap.TryGetAutomaticSweepNode(out var first));
        Assert.Equal((nint)2, first.Value);
        heap.CompleteAutomaticSweepNode(first, true, false);
        Assert.True(heap.TryGetAutomaticSweepNode(out var second));
        Assert.Equal((nint)3, second.Value);
        heap.CompleteAutomaticSweepNode(second, true, false);
        Assert.False(heap.TryGetAutomaticSweepNode(out _));
        heap.EndAutomaticSweep();
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCycleDetectionMatchesNativeWhileRootsChange(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { Node@ next; ~Node() { destroyed++; } }
            Node@ root;
            int run() {
                @root=Node(); @root.next=root;
                for (int i=0; i<45; ++i) { Node n; }
                @root=null;
                for (int i=0; i<250; ++i) { Node n; }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_cycle_detection", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCycleDetectionPreservesObjectsRetainedDuringScanning(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { Node@ next; ~Node() { destroyed++; } }
            Node@ root, survivor;
            int run() {
                @root=Node(); @root.next=root;
                for (int i=0; i<50; ++i) { Node n; }
                @survivor=root; @root=null;
                for (int i=0; i<180; ++i) { Node n; }
                int before=destroyed;
                @survivor.next=null; @survivor=null;
                for (int i=0; i<100; ++i) { Node n; }
                return before*1000+destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_cycle_mutation", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void AbortedContextCleanupRunsDestructorCalls(ScriptDispatchMode mode, bool dispose)
    {
        const string source = """
            void helper(int id) { record(id); }
            class Guard { int id; ~Guard() { helper(id); } }
            int run() { Guard a; a.id=1; Guard b; b.id=2; interrupt(); return 0; }
            int again() { return 42; }
            """;
        var nativeTrace = new List<int>();
        nativeAbortTrace = nativeTrace;
        try
        {
            var native = NativeReference.Execute(source, "int run()", [],
                (nint)(delegate* unmanaged[Cdecl]<nint, ulong, nint, byte*, uint, uint*, int>)&NativeAbortCallback,
                [new(1, "void record(int)"), new(2, "void interrupt()")], unprepareAfterAbort: !dispose);
            Assert.Equal(2, native.State);
        }
        finally { nativeAbortTrace = null; }
        Assert.Equal(2, nativeTrace.Count);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        var trace = new CrossModuleCollectorProbe();
        var abort = new AbortProbe();
        engine.RegisterFunction("void record(int)", &RecordCollectorValue, trace);
        engine.RegisterFunction("void interrupt()", &AbortContext, abort);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("aborted_destructors", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        abort.Context = context;
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Aborted, context.Execute());
        Assert.Empty(trace.Trace);
        if (dispose) context.Dispose();
        else context.Reset();
        Assert.Equal(nativeTrace, trace.Trace);
        if (!dispose)
        {
            context.Prepare(module.GetFunction("int again()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(42, context.GetReturnValue<int>());
        }
    }

    private sealed class AbortProbe { internal ScriptContext? Context; }
    private static void AbortContext(ref HostCall call) => ((AbortProbe)call.Target!).Context!.Abort();

    [ThreadStatic] private static List<int>? nativeAbortTrace;
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int NativeAbortCallback(nint user, ulong id, nint call, byte* error, uint capacity, uint* errorLength)
    {
        try
        {
            if (id == 2) return NativeReference.CallAbort(call);
            if (id != 1 || nativeAbortTrace == null ||
                NativeReference.CallArgument(call, 0, out _, out _, out nint address) != 0) return 1;
            nativeAbortTrace.Add(*(int*)address);
            return 0;
        }
        catch { if (errorLength != null) *errorLength = 0; return 1; }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void PendingDetectorCandidatesDoNotPreventModuleRetirement(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        var probe = new CrossModuleCollectorProbe();
        engine.RegisterFunction("void record(int)", &RecordCollectorValue, probe);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_detector_retirement", new ScriptSection("test", """
            class Node {
                Node@ next; int id;
                ~Node() { if (id == 1) record(71); }
            }
            Node@ root;
            int run() {
                @root=Node(); root.id=1; @root.next=root;
                for (int i=0; i<60; ++i) { Node n; }
                return 1;
            }
            """));
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        }
        module.Dispose();
        Assert.Equal(new[] { 71 }, probe.Trace);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionDuringAllocationsMatchesNative(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            class Node { Node@ next; ~Node() { destroyed++; } }
            int run() { for (int i=0; i<30; i++) { Node n; } return destroyed; }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_gc", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionHandlesDestructorAllocationsAndResurrection(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            Node@ saved;
            class Node {
                Node@ next;
                ~Node() {
                    destroyed++;
                    if (destroyed == 1) { @saved=@this; Node child; }
                }
            }
            int run() {
                for (int i=0; i<30; i++) { Node n; }
                @saved=null;
                for (int i=0; i<30; i++) { Node n; }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_gc_reentry", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionPromotesSurvivingObjects(ScriptDispatchMode mode)
    {
        const string source = """
            int destroyed;
            Node@ root;
            class Node { Node@ next; ~Node() { destroyed++; } }
            int run() {
                @root=Node();
                for (int i=0; i<30; i++) { Node n; }
                @root=null;
                for (int i=0; i<30; i++) { Node n; }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_gc_promotion", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionReleasesDelegateReceivers(ScriptDispatchMode mode)
    {
        const string source = """
            funcdef int F(int);
            int destroyed;
            class Node {
                Node@ next;
                int call(int value) { return value; }
                ~Node() { destroyed++; }
            }
            int run() {
                for (int i=0; i<30; i++) { Node n; F@ f=F(n.call); }
                return destroyed;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("automatic_delegate_gc", new ScriptSection("test", source));
        var function = module.GetFunction("int run()");
        using var vm = engine.CreateMachine(module.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void AutomaticCollectionRunsImportedDestructorCalls(ScriptDispatchMode mode)
    {
        const string providerSource = "int destroyed; int bump() { return ++destroyed; } int read() { return destroyed; }";
        const string body = "class Node { Node@ next; ~Node() { bump(); } } int run() { for (int i=0; i<30; i++) { Node n; } return read(); }";
        var native = NativeReference.Execute(providerSource + body, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var provider = compiler.Compile("gc_provider", new ScriptSection("provider", providerSource));
        using var consumer = compiler.Compile("gc_consumer", new ScriptSection("consumer",
            "import int bump() from 'gc_provider'; import int read() from 'gc_provider'; " + body));
        var function = consumer.GetFunction("int run()");
        using var vm = engine.CreateMachine(consumer.Linked, function.Linked);
        vm.Prepare(function.Linked);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, consumer.Linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void ScriptClassConstructionAndMethodMatchNative()
    {
        const string source = "class Counter { int value; Counter() { value=12; } int get() { return value; } } int run() { Counter c; return c.get(); }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(12u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void ConstructorStackOverflowReleasesPartiallyCreatedObject()
    {
        var image = Compile("class Box { int value; Box() { value=1; } } int run() { Box b; return b.value; }");
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 1);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("Stack overflow", vm.State.ExceptionDescription);
        vm.Prepare(function);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void InheritedInterfaceDispatchMatchesNative()
    {
        const string source = "interface I { int get(); } class Base { int get() { return 10; } } class Child : Base, I { int get() override { return 42; } } int run() { Child c; I@ i=@c; return i.get(); }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Theory]
    [InlineData("class Base { int f(int x) { return x+1; } } class Child : Base { int f(int x) override { return x+10; } } int invoke(Base@ b, int x) { return b.f(x)+b.f(x+1); } int run() { Child c; return invoke(c, 3); }", 27u)]
    [InlineData("interface I { int f(int x); } interface J { int g(int x); } class C : I, J { int f(int x) { return x+2; } int g(int x) { return x+20; } } int run() { C c; I@ i=@c; J@ j=@c; return i.f(3)*10+j.g(4); }", 74u)]
    [InlineData("interface I { int f(int x); } class Base : I { int f(int x) { return x+1; } } class Child : Base { int f(int x) override { return x+10; } } int invoke(I@ i) { return i.f(2); } int run() { Child c; return invoke(c)+invoke(c); }", 24u)]
    [InlineData("funcdef int F(int); int twice(int x) { return x*2; } int run() { F@ f=@twice; return f(3)+f(4); }", 14u)]
    public void DispatchAndCallContinuationsMatchNative(string source, uint expected)
    {
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(expected, vm.State.Low32);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Theory]
    [InlineData("interface I { int f(); } int run() { I@ i; return i.f(); }", "Null pointer access")]
    [InlineData("funcdef int F(int); int run() { F@ f; return f(3); }", "Unbound function called")]
    public void NullCallsMatchNative(string source, string description)
    {
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal(description, vm.State.ExceptionDescription);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(3, native.State);
        Assert.Contains(description, native.Exception!);
    }

    [Fact]
    public void CheckedCastsPreserveOwnershipAndRejectWrongType()
    {
        const string source = "interface I { int get(); } class Child : I { int get() { return 42; } } class Other : I { int get() { return 9; } } int run() { Child c; I@ i=@c; Child@ d=cast<Child@>(i); Other@ wrong=cast<Other@>(i); return d.get()+(wrong is null?100:0); }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(142u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void NestedObjectMembersConstructAndRelease()
    {
        const string source = "class Leaf { int x; Leaf() { x=9; } } class Parent { Leaf child; } int run() { Parent p; return p.child.x; }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(9u, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void FunctionHandleMemberIsReleasedWithObject()
    {
        const string source = "funcdef int Op(int); int twice(int x) { return x*2; } class Holder { Op@ callback; } int run() { Holder h; @h.callback=@twice; return h.callback(7); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData("funcdef int F(int); class C { int bias; C() { bias=40; } int add(int x) { return bias+x; } } F@ make() { C c; return F(c.add); } int run() { F@ f=make(); F@ copy=f; @f=null; return copy(2); }")]
    [InlineData("funcdef int F(int); class Base { int f(int x) { return x+1; } } class Child : Base { int f(int x) override { return x+10; } } int run() { Child c; Base@ b=@c; F@ f=F(b.f); return f(3)+f(4); }")]
    [InlineData("funcdef int F(int); interface I { int f(int x); } class C : I { int f(int x) { return x*3; } } int run() { C c; I@ i=@c; F@ f=F(i.f); return f(4); }")]
    [InlineData("funcdef int F(int); class C { int value; int f(int x) { value+=x; return value; } } int invoke(F@ f) { return f(3); } int run() { C c; F@ f=F(c.f); return invoke(f)*10+invoke(f); }")]
    public void DelegateCallsAndReceiverLifetimeMatchNative(string source)
    {
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void DelegateReceiverCycleIsCollectedOnce()
    {
        const string source = "funcdef int F(int); int count; class Node { F@ callback; int f(int x) { return x+1; } ~Node() { count++; } } int make() { Node n; @n.callback=F(n.f); return n.callback(4); } int read() { return count; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "", "int read()"], [5, 1, 1], 0);
    }

    [Fact]
    public void DelegateReceiverRemainsReachableThroughGlobalRoot()
    {
        const string source = "funcdef int F(int); int count; F@ root; class Node { int f(int x) { return x+8; } ~Node() { count++; } } int make() { Node n; @root=F(n.f); return root(3); } int read() { return count; } int clear() { @root=null; return count; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "int clear()", "", "int read()"], [11, 0, 0, 1], 0);
    }

    [Fact]
    public void RootedDelegateCycleSurvivesUntilRootIsCleared()
    {
        const string source = "funcdef int F(int); int count; F@ root; class Node { F@ callback; int f(int x) { return x+2; } ~Node() { count++; } } int make() { Node n; @root=F(n.f); @n.callback=root; return root(3); } int read() { return count; } int clear() { @root=null; return count; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "int clear()", "", "int read()"], [5, 0, 0, 1], 0);
    }

    [Fact]
    public void DelegateUnwindReleasesReceiver()
    {
        const string source = "funcdef int F(int); int zero; int count; class C { int f(int x) { return x; } ~C() { count++; } } int run() { try { C c; F@ f=F(c.f); int x=1/zero; } catch { return count; } return 99; }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal((uint)native.Value, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void ObjectMemberHandleKeepsTargetAlive()
    {
        const string source = "class Leaf { int x; Leaf() { x=9; } } class Parent { Leaf@ child; } int run() { Parent p; { Leaf l; @p.child=@l; } return p.child.x; }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(9u, vm.State.Low32);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void UnrootedCycleIsCollectedWithoutScanningPayload()
    {
        const string source = "class Node { Node@ next; int value; } int run() { Node a; Node b; @a.next=@b; @b.next=@a; a.value=42; return a.value; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(42u, vm.State.Low32);
        Assert.Equal(2, linked.Heap.ActiveAllocations);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        Assert.Equal(42u, (uint)NativeReference.Execute(source, "int run()", []).Value);
    }

    [Fact]
    public void CollectorHandlesStaticFunctionMemberInCycle()
    {
        const string source = "funcdef int Op(int); int twice(int x) { return x*2; } class Node { Node@ next; Op@ callback; } int run() { Node a; Node b; @a.next=@b; @b.next=@a; @a.callback=@twice; return a.callback(7); }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(14u, vm.State.Low32);
        Assert.Equal(2, linked.Heap.ActiveAllocations);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
    }

    [Fact]
    public void CollectorKeepsReachableCycleUntilGlobalRootIsReleased()
    {
        const string source = "class Node { Node@ next; } Node@ root; int make() { Node a; Node b; @a.next=@b; @b.next=@a; @root=@a; return 1; } int clear() { @root=null; return 2; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var make = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "make").Id);
        using var vm = new VmMachine(linked, make, 128 * 1024, 64);
        vm.Prepare(make);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        vm.CollectCycles();
        Assert.Equal(2, linked.Heap.ActiveAllocations);
        vm.Prepare(linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "clear").Id));
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void CollectingCycleAlsoReleasesNonCyclicChildren()
    {
        const string source = "class Leaf { int value; } class Node { Node@ next; Leaf@ child; } int run() { Node a; Node b; Leaf leaf; @a.next=@b; @b.next=@a; @a.child=@leaf; @b.child=@leaf; return 7; }";
        var image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(3, linked.Heap.ActiveAllocations);
        vm.CollectCycles();
        Assert.Equal(0, linked.Heap.ActiveAllocations);
        Assert.Equal(7u, (uint)NativeReference.Execute(source, "int run()", []).Value);
    }

    [Fact]
    public void CycleDestructorsSeeTheirHandlesAndRunExactlyOnce()
    {
        const string source = "int count; int seen; class Node { Node@ next; ~Node() { count++; if (next !is null) seen++; } } int make() { Node a; Node b; @a.next=@b; @b.next=@a; return 0; } int read() { return count*10+seen; }";
        string[] steps = ["int make()", "", "int read()", "", "int read()"];
        AssertCycleSequence(source, steps, [0, 22, 22], 0);
    }

    [Fact]
    public void ResurrectedCycleObjectIsDestroyedOnlyOnce()
    {
        const string source = "int count; Node@ saved; class Node { Node@ next; ~Node() { count++; @saved=@this; } } int make() { Node a; @a.next=@a; return 0; } int read() { return count*10+(saved is null ? 0 : 1); } int clear() { @saved=null; return count*10; }";
        string[] steps = ["int make()", "", "int read()", "", "int read()", "int clear()", "", "int read()"];
        AssertCycleSequence(source, steps, [0, 11, 11, 10, 10], 0);
    }

    [Fact]
    public void FullCollectionsPreserveOldGenerationSwapOrder()
    {
        const string source = "int trace; Node@ a; Node@ b; Node@ c; Node@ d; class Node { Node@ link; int id; ~Node() { trace=trace*10+id; } } int make() { @a=Node(); a.id=1; @b=Node(); b.id=2; @c=Node(); c.id=3; @d=Node(); d.id=4; return trace; } int dropOne() { @b=null; return trace; } int dropRest() { @a=null; @c=null; @d=null; return trace; } int read() { return trace; }";
        AssertCycleSequence(source, ["int make()", "", "int dropOne()", "", "int read()", "int dropRest()", "", "int read()", "", "int read()"], [0, 0, 2, 2, 2134, 2134], 0);
    }

    [Fact]
    public void DestructorAllocationRemainsNewUntilNextFullCollection()
    {
        const string source = "int trace; class Spawn { Spawn@ next; Node@ parent; ~Spawn() { trace=trace*10+2; } } class Node { Node@ next; ~Node() { trace=trace*10+1; Spawn child; @child.next=@child; @child.parent=@this; } } int make() { Node n; @n.next=@n; return trace; } int read() { return trace; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "", "int read()", "", "int read()"], [0, 1, 12, 12], 0);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void DestructorAllocationCanLinkNewArrayToOldObject(ScriptDispatchMode mode)
    {
        const string source = "int trace; class Spawn { array<Spawn@> children; Node@ parent; ~Spawn() { trace=trace*10+2; } } class Node { Node@ next; ~Node() { trace=trace*10+1; Spawn child; child.children.insertLast(child); @child.parent=@this; } } int make() { Node n; @n.next=@n; return trace; } int read() { return trace; }";
        string[] steps = ["int make()", "", "int read()", "", "int read()", "", "int read()"];
        uint[] native = NativeReference.ExecuteWithCollections(source, steps);
        Assert.Equal(new uint[] { 0, 1, 12, 12 }, native);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("gc_generations", new ScriptSection("test", source));
        var first = module.GetFunction("int make()");
        using var vm = engine.CreateMachine(module.Linked, first.Linked);
        var actual = new List<uint>();
        foreach (string step in steps)
        {
            if (step.Length == 0) { vm.CollectCycles(); continue; }
            vm.Prepare(module.GetFunction(step).Linked);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            actual.Add(vm.State.Low32);
        }
        Assert.Equal(native, actual);
        Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void ResurrectedCycleRetainsValueMembersButReleasesHandles()
    {
        const string source = "int count; Node@ saved; class Leaf { int value; Leaf() { value=37; } ~Leaf() { count++; } } class Node { Node@ next; Leaf child; ~Node() { @saved=@this; } } int make() { Node a; @a.next=@a; return 0; } int read() { return saved.child.value*10+(saved.next is null ? 0 : 1); } int clear() { @saved=null; return count; } int readCount() { return count; }";
        string[] steps = ["int make()", "", "int read()", "int clear()", "", "int readCount()"];
        AssertCycleSequence(source, steps, [0, 370, 0, 1], 0);
    }

    [Fact]
    public void CycleDestructorMayRemoveItsOwnHandle()
    {
        const string source = "int count; class Node { Node@ next; ~Node() { count++; @next=null; } } int make() { Node a; @a.next=@a; return 0; } int read() { return count; }";
        string[] steps = ["int make()", "", "int read()", "", "int read()"];
        AssertCycleSequence(source, steps, [0, 1, 1], 0);
    }

    [Fact]
    public void CycleDestructorRunsDerivedBeforeBaseWithHandlesIntact()
    {
        const string source = "int trace; class Base { ~Base() { trace=trace*10+1; } } class Child : Base { Child@ next; ~Child() { trace=trace*10+(next is null ? 9 : 2); } } int make() { Child a; @a.next=@a; return 0; } int read() { return trace; }";
        string[] steps = ["int make()", "", "int read()", "", "int read()"];
        AssertCycleSequence(source, steps, [0, 21, 21], 0);
    }

    [Fact]
    public void CycleThroughOwnedObjectValueMatchesNative()
    {
        const string source = "int count; class Part { Node@ owner; ~Part() { count++; } } class Node { Part part; ~Node() { count++; } } int make() { Node n; @n.part.owner=@n; return 0; } int read() { return count; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "", "int read()"], [0, 2, 2], 0);
    }

    [Fact]
    public void RootedCycleThroughOwnedValueAndDelegateMatchesNative()
    {
        const string source = "funcdef int F(); int count; Node@ root; class Part { F@ callback; ~Part() { count++; } } class Node { Part part; int value() { return 7; } ~Node() { count++; } } int make() { Node n; @n.part.callback=F(n.value); @root=@n; return root.part.callback(); } int clear() { @root=null; return count; } int read() { return count; }";
        AssertCycleSequence(source, ["int make()", "", "int read()", "int clear()", "", "int read()"], [7, 0, 0, 2], 0);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void NestedArrayMembersReleaseInNativeOrder(ScriptDispatchMode mode, bool unwind)
    {
        string body = unwind
            ? "try { Parent p; @p.first=A(); p.children.resize(1); p.children[0].insertLast(B()); p.children[0].insertLast(B()); @p.last=C(); int x=1/zero; } catch {}"
            : "{ Parent p; @p.first=A(); p.children.resize(1); p.children[0].insertLast(B()); p.children[0].insertLast(B()); @p.last=C(); }";
        string source = "int trace; int zero; class A { ~A() { trace=trace*10+1; } } class B { ~B() { trace=trace*10+2; } } class C { ~C() { trace=trace*10+3; } } class Parent { A@ first; array<array<B@>> children; C@ last; } int run() { " + body + " return 0; } int read() { return trace; }";
        uint[] native = NativeReference.ExecuteWithCollections(source, "int run()", "", "int read()");
        Assert.NotEqual(0u, native[1]);
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("nested_cleanup", new ScriptSection("test", source));
        using (module)
        {
            var run = module.GetFunction("int run()");
            using var vm = engine.CreateMachine(module.Linked, run.Linked);
            vm.Prepare(run.Linked);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            Assert.Equal(native[0], vm.State.Low32);
            vm.CollectCycles();
            vm.Prepare(module.GetFunction("int read()").Linked);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            Assert.Equal(native[1], vm.State.Low32);
        }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ResurrectedCycleRetainsNonGcArrayContents(ScriptDispatchMode mode)
    {
        const string source = "int count; Node@ saved; class Node { Node@ next; array<int> data; ~Node() { count++; @saved=@this; } } int make() { Node n; n.data.insertLast(17); n.data.insertLast(24); @n.next=@n; return 0; } int read() { return int(saved.data.length())*100+saved.data[0]; } int clear() { @saved=null; return count; } int readCount() { return count; }";
        string[] steps = ["int make()", "", "int read()", "int clear()", "", "int readCount()"];
        uint[] native = NativeReference.ExecuteWithCollections(source, steps);
        Assert.Equal(new uint[] { 0, 217, 1, 1 }, native);

        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("resurrected_array", new ScriptSection("test", source));
        using (module)
        {
            var first = module.GetFunction("int make()");
            using var vm = engine.CreateMachine(module.Linked, first.Linked);
            var actual = new List<uint>();
            foreach (string step in steps)
            {
                if (step.Length == 0) { vm.CollectCycles(); continue; }
                vm.Prepare(module.GetFunction(step).Linked);
                Assert.Equal(VmRunStatus.Finished, vm.Execute());
                actual.Add(vm.State.Low32);
            }
            Assert.Equal(native, actual);
            Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
        }
    }

    [Theory]
    [InlineData("int count; Node@ root; class Node { array<Node@> children; ~Node() { count++; } } int make() { Node n; n.children.insertLast(n); @root=@n; return 1; } int clear() { @root=null; return count; } int read() { return count; }")]
    [InlineData("funcdef int F(); int count; Node@ root; class Node { array<F@> callbacks; int f() { return 1; } ~Node() { count++; } } int make() { Node n; F@ f=F(n.f); n.callbacks.insertLast(f); @root=@n; return 1; } int clear() { @root=null; return count; } int read() { return count; }")]
    public void CollectorBreaksCycleThroughArrayAndObject(string source)
    {
        string[] steps = ["int make()", "", "int read()", "int clear()", "", "int read()", "", "int read()"];
        uint[] native = NativeReference.ExecuteWithCollections(source, steps);
        Assert.Equal(new uint[] { 1, 0, 0, 1, 1 }, native);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("array_cycle", new ScriptSection("test", source));
        using (module)
        {
            var first = module.GetFunction("int make()");
            using var vm = engine.CreateMachine(module.Linked, first.Linked);
            var actual = new List<uint>();
            foreach (string step in steps)
            {
                if (step.Length == 0) { vm.CollectCycles(); continue; }
                vm.Prepare(module.GetFunction(step).Linked);
                Assert.Equal(VmRunStatus.Finished, vm.Execute());
                actual.Add(vm.State.Low32);
            }
            Assert.Equal(native, actual);
            Assert.Equal(0, module.Linked.Heap.ActiveAllocations);
        }
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void ForeignCycleCollectionMatchesNative(ScriptDispatchMode mode)
    {
        const string anchorSource = "int run() { return 37; }";
        const string victimSource = "int count; class Node { Node@ next; ~Node() { count++; } } int make() { Node n; @n.next=@n; return 1; } int read() { return count; }";
        uint[] native = NativeReference.ExecuteModulesWithCollections(
            [("anchor", anchorSource), ("victim", victimSource)],
            [("victim", "int make()"), ("anchor", "int run()"), ("", ""),
             ("victim", "int read()"), ("", ""), ("victim", "int read()")]);
        Assert.Equal(new uint[] { 1, 37, 1, 1 }, native);

        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var anchor = compiler.Compile("anchor", new ScriptSection("anchor", anchorSource));
        var function = anchor.GetFunction("int run()");
        using var vm = engine.CreateMachine(anchor.Linked, function.Linked);
        vm.Prepare(function.Linked);
        using var victim = compiler.Compile("victim", new ScriptSection("victim", victimSource));
        using var context = engine.CreateContext();
        context.Prepare(victim.GetFunction("int make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(native[0], (uint)context.GetReturnValue<int>());
        context.Reset();
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(native[1], vm.State.Low32);
        vm.CollectCycles();
        context.Prepare(victim.GetFunction("int read()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(native[2], (uint)context.GetReturnValue<int>());
        context.Reset();
        vm.CollectCycles();
        context.Prepare(victim.GetFunction("int read()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(native[3], (uint)context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void CollectorRefreshesUnrelatedImportBoundAfterCallerPreparation(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        var probe = new CrossModuleCollectorProbe();
        engine.RegisterFunction("void record(int)", &RecordCollectorValue, probe);
        using var compiler = new NativeScriptCompiler(engine);
        using var victim = compiler.Compile("late_victim", new ScriptSection("victim", """
            import int get() from 'late_provider';
            class Node { Node@ next; ~Node() { record(get()); } }
            int make() { Node n; @n.next=@n; return 1; }
            """));
        using var anchor = compiler.Compile("late_anchor", new ScriptSection("anchor", "int run() { return 3; }"));
        var function = anchor.GetFunction("int run()");
        using var vm = engine.CreateMachine(anchor.Linked, function.Linked);
        vm.Prepare(function.Linked);
        using var provider = compiler.Compile("late_provider", new ScriptSection("provider", "int get() { return 19; }"));
        using (var context = engine.CreateContext())
        {
            context.Prepare(victim.GetFunction("int make()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        }
        vm.CollectCycles();
        Assert.Equal(new[] { 19 }, probe.Trace);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(3u, vm.State.Low32);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void FullCollectionUsesForeignBindingsImportsAndModuleLeases(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        var probe = new CrossModuleCollectorProbe();
        engine.RegisterValueType<CollectorPayload>("CollectorPayload", [new("int value", 0)]);
        engine.RegisterFunction("void capture(const CollectorPayload &in)", &CaptureCollectorPayload, probe);
        engine.RegisterFunction("void record(int)", &RecordCollectorValue, probe);
        using var compiler = new NativeScriptCompiler(engine);
        using var anchor = compiler.Compile("collector_anchor", new ScriptSection("anchor", "int run() { return 37; }"));
        var function = anchor.GetFunction("int run()");
        using var vm = engine.CreateMachine(anchor.Linked, function.Linked);
        vm.Prepare(function.Linked);
        vm.RequestSuspend();
        Assert.Equal(VmRunStatus.Suspended, vm.Execute());

        probe.Provider = compiler.Compile("collector_provider", new ScriptSection("provider", """
            class Root { ~Root() { record(99); } }
            Root root;
            int get() { return 41; }
            """));
        probe.Victim = compiler.Compile("collector_victim", new ScriptSection("victim", """
            import int get() from 'collector_provider';
            class Node {
                Node@ next;
                ~Node() { CollectorPayload p; p.value=17; capture(p); record(get()); }
            }
            int make() { Node n; @n.next=@n; return 1; }
            """));
        using (var context = engine.CreateContext())
        {
            context.Prepare(probe.Victim.GetFunction("int make()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(1, context.GetReturnValue<int>());
        }
        Assert.Empty(probe.Trace);
        vm.CollectCycles();
        Assert.Equal(new[] { 17, 41, 99 }, probe.Trace);
        Assert.Equal(VmRunStatus.Suspended, vm.State.Status);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(37u, vm.State.Low32);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CollectorPayload { public int Value; }

    private sealed class CrossModuleCollectorProbe
    {
        internal readonly List<int> Trace = [];
        internal ScriptModule? Provider, Victim;
    }

    private static void CaptureCollectorPayload(ref HostCall call)
    {
        var probe = (CrossModuleCollectorProbe)call.Target!;
        probe.Trace.Add(call.GetArgumentReference<CollectorPayload>(0).Value);
        probe.Provider!.Dispose();
        probe.Victim!.Dispose();
    }

    private static void RecordCollectorValue(ref HostCall call) =>
        ((CrossModuleCollectorProbe)call.Target!).Trace.Add(call.GetArgument<int>(0));

    private static void AssertCycleSequence(string source, string[] steps, uint[] expected, int remainingAllocations)
    {
        uint[] native = NativeReference.ExecuteWithCollections(source, steps);
        Assert.Equal(expected, native);
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var first = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "make").Id);
        using var vm = new VmMachine(linked, first, 128 * 1024, 64);
        var actual = new List<uint>();
        foreach (string step in steps)
        {
            if (step.Length == 0) { vm.CollectCycles(); continue; }
            string name = step[4..step.IndexOf('(')];
            vm.Prepare(linked.GetFunction(Assert.Single(image.Functions, f => f.Name == name).Id));
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            actual.Add(vm.State.Low32);
        }
        Assert.Equal(native, actual);
        Assert.Equal(remainingAllocations, linked.Heap.ActiveAllocations);
    }

    [Theory]
    [InlineData("int trace; class Base { ~Base() { trace=trace*10+1; } } class Child : Base { ~Child() { trace=trace*10+2; } } int run() { { Child c; } return trace; }", 21u)]
    [InlineData("int trace; class Leaf { ~Leaf() { trace=trace*10+3; } } class Parent { Leaf child; ~Parent() { trace=trace*10+2; } } int run() { { Parent p; } return trace; }", 23u)]
    [InlineData("int trace; class Item { ~Item() { trace=trace*10+4; } } int run() { Item@ p=Item(); @p=null; return trace; }", 4u)]
    [InlineData("int trace; class Item { ~Item() { trace=trace*10+4; } } int run() { Item@ p=Item(); @p=Item(); @p=null; return trace; }", 44u)]
    [InlineData("class Item { ~Item() { int x=8*9; } } int answer() { Item p; return 17; } int run() { return answer(); }", 17u)]
    [InlineData("int trace; int zero; class Item { ~Item() { trace=trace*10+4; } } int run() { try { Item p; int x=1/zero; } catch { return trace; } return 99; }", 4u)]
    [InlineData("int trace; int zero; class Base { ~Base() { trace=trace*10+1; } } class Child : Base { ~Child() { trace=trace*10+2; int x=1/zero; } } int run() { { Child c; } return trace; }", 21u)]
    public void DestructorOrderAndUnwindMatchNative(string source, uint expected)
    {
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(expected, (uint)native.Value);
        Assert.Equal(expected, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    [Fact]
    public void MultipleObjectsUnwindInNativeOrder()
    {
        const string source = "int trace; int zero; class A { ~A() { trace=trace*10+1; } } class B { ~B() { trace=trace*10+2; } } int run() { try { A a; B b; int x=1/zero; } catch { return trace; } return 0; }";
        ModuleImage image = Compile(source);
        using var linker = new RuntimeImageLinker(new ObjectServices());
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var function = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linked, function, 128 * 1024, 64);
        vm.Prepare(function);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal((uint)native.Value, vm.State.Low32);
        Assert.Equal(0, linked.Heap.ActiveAllocations);
    }

    private static ModuleImage Compile(string source)
    {
        using var compiler = new NativeCompilerSession();
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "objects"); writer.Write(1u); Text(writer, "test"); Text(writer, source);
        }
        compiler.Compile(request.ToArray());
        return compiler.ReadImage("objects"u8, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
    }
    private static void Text(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }
    private sealed class ObjectServices : IRuntimeImageServices
    {
        public int ResolveSystem(ImageSystem system) => system.Kind == 2 && system.Id is >= 1 and <= 18 ? (int)system.Id : -1;
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes) => throw new InvalidOperationException("String bindings are not registered.");
        public void DestroyStringConstant(nint address) => NativeMemory.Free((void*)address);
    }
}
