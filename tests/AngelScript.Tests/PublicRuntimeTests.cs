using AngelScript.NativeCompiler;
using System.Runtime.InteropServices;

namespace AngelScript.Tests;

public sealed unsafe class PublicRuntimeTests
{
    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void LongLoopCompletesInForcedDispatchModes(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("long_loop", new ScriptSection("main", "int run() { int x=0; for(int i=0;i<10000000;i++) x+=1; return x; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(10000000, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void UnhandledExceptionExposesScriptCallStack(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("stack_trace", new ScriptSection("trace", "int leaf(int n) { return 1/n; }\nint middle() { return leaf(0); }\nint run() { return middle(); }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        var error = Assert.IsType<ScriptExceptionInfo>(context.Exception);
        Assert.Equal(3, error.ScriptStack.Count);
        Assert.Contains("leaf", error.ScriptStack[0].Declaration);
        Assert.Contains("middle", error.ScriptStack[1].Declaration);
        Assert.Contains("run", error.ScriptStack[2].Declaration);
        Assert.All(error.ScriptStack, frame => Assert.Equal("trace", frame.Section));
        Assert.Equal(new[] { 1, 2, 3 }, error.ScriptStack.Select(frame => frame.Line));
        context.Reset();
        Assert.Equal(3, error.ScriptStack.Count);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void FailedScriptCallReportsCallSiteRatherThanFollowingStatement(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode, MaxCallDepth = 1 });
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("failed_call", new ScriptSection("calls", "void leaf() {}\nvoid run() {\n  leaf();\n  return;\n}"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("void run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        var error = Assert.IsType<ScriptExceptionInfo>(context.Exception);
        Assert.Equal("Stack overflow", error.Description);
        Assert.Equal("calls", error.Section);
        Assert.Equal(3, error.Line);
        var frame = Assert.Single(error.ScriptStack);
        Assert.Contains("run", frame.Declaration);
        Assert.Equal(3, frame.Line);
        context.Reset();
        Assert.Equal(3, frame.Line);
    }

    [Fact]
    public void ListInitializationReleasesTemporaryBuffer()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("list_accounting", new ScriptSection("main", "int run() { array<int> a={3,1,2}; return a[0]+a[1]+a[2]; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        var allocations = module.Linked.Heap.Allocations;
        ulong before = allocations.LiveBytes;
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(6, context.GetReturnValue<int>());
        Assert.Equal(before, allocations.LiveBytes);
    }

    [Fact]
    public void FunctionLookupSelectsExactOverloadAndRejectsMissingDeclaration()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("overloads", new ScriptSection("main", "int choose(int x) { return x+1; } int choose(int x, int y) { return x+y; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int choose(int,int)"));
        context.SetArgument(0, 4);
        context.SetArgument(1, 5);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(9, context.GetReturnValue<int>());
        Assert.Throws<ArgumentException>(() => module.GetFunction("int choose(float)"));
    }

    [Fact]
    public void PublicContextExecutesTenThousandScriptFrames()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("deep", new ScriptSection("main", "int depth(int n) { if(n==0) return 0; return depth(n-1)+1; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int depth(int)"));
        context.SetArgument(0, 10000);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(10000, context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BooleanArgumentsAndReturnsRoundTrip(bool input)
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("boolean", new ScriptSection("main", "bool invert(bool v) { return !v; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("bool invert(bool)"));
        context.SetArgument(0, input);
        Assert.Equal(input, context.GetArgument<bool>(0));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(!input, context.GetReturnValue<bool>());
    }

    [Fact]
    public void CompilationFailureRetainsStructuredDiagnosticsAndEarlierModule()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("good", new ScriptSection("good-section", "int run() { return 42; }"));
        var error = Assert.ThrowsAny<ScriptCompilationException>(() => compiler.Compile("bad", new ScriptSection("bad-section", "int broken( {")));
        Assert.Contains(error.Diagnostics, d => d.Severity == ScriptDiagnosticSeverity.Error && d.Section == "bad-section" && d.Line == 1 && d.Column > 0);
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void FailedGlobalInitializationPreservesPublishedModulesAndAllowsRetry()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var good = compiler.Compile("published", new ScriptSection("main", "int value=7; int read() { return value; }"));
        Assert.Throws<InvalidOperationException>(() => compiler.Compile("retry", new ScriptSection("main", "int zero; int bad=1/zero;")));
        using var retried = compiler.Compile("retry", new ScriptSection("main", "int read() { return 9; }"));
        using var context = engine.CreateContext();
        context.Prepare(good.GetFunction("int read()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(7, context.GetReturnValue<int>());
        context.Prepare(retried.GetFunction("int read()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(9, context.GetReturnValue<int>());
    }

    [Fact]
    public void UncaughtHostFailureRetainsOriginalExceptionAndLocation()
    {
        using var engine = new ScriptEngine();
        var original = new InvalidOperationException("host failure");
        engine.RegisterFunction("void fail()", &ThrowHost, original);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_failure", new ScriptSection("failure-section", "void run() {\n  fail();\n}"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("void run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.NotNull(context.Exception);
        Assert.Same(original, context.Exception.HostException);
        Assert.Equal("failure-section", context.Exception.Section);
        Assert.Equal(2, context.Exception.Line);
        var frame = Assert.Single(context.Exception.ScriptStack);
        Assert.Contains("run", frame.Declaration);
        Assert.Equal(context.Exception.Section, frame.Section);
        Assert.Equal(context.Exception.Line, frame.Line);
    }

    private static void ThrowHost(ref HostCall call) => throw (Exception)call.Target!;

    [Fact]
    public void CompilerCanBeDisposedBeforeRunningGlobalsAndFunctions()
    {
        using var engine = new ScriptEngine();
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("public_globals", new ScriptSection("main", "int value=2; int other=value+4; int sum(int n) { int r=other; for(int i=0;i<n;i++) r+=i; return r; }"));
        using (module)
        using (var context = engine.CreateContext())
        {
            context.Prepare(module.GetFunction("int sum(int)"));
            context.SetArgument(0, 10);
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.Equal(51, context.GetReturnValue<int>());
        }
    }

    [Fact]
    public void ReferenceArgumentsUseOwnedCellsAndSurviveSuspension()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("public_refs", new ScriptSection("main", "void add(int &inout n) { for(int i=0; i<100; i++) n += 0; n += 7; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("void add(int&inout)"));
        context.SetArgument(0, 5);
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(12, context.GetArgument<int>(0));
    }

    [Fact]
    public void RepeatedScalarPrepareDoesNotAllocateAfterWarmup()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("reuse_scalar", new ScriptSection("main", "int run(int n) { return n+1; }"));
        using var context = engine.CreateContext();
        var function = module.GetFunction("int run(int)");
        int checksum = 0;
        for (int i = 0; i < 512; ++i)
        {
            context.Prepare(function);
            context.SetArgument(0, i);
            if (context.Execute() != ScriptExecutionStatus.Finished) throw new InvalidOperationException("Warmup failed.");
            checksum += context.GetReturnValue<int>();
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 256; ++i)
        {
            context.Prepare(function);
            context.SetArgument(0, i);
            if (context.Execute() != ScriptExecutionStatus.Finished) throw new InvalidOperationException("Execution failed.");
            checksum += context.GetReturnValue<int>();
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(164224, checksum);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ReprepareUnwindsSuspensionAndClearsExceptionAndArguments()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("reuse_state", new ScriptSection("main", "int divide(int n) { return 12/n; } void add(int &inout n) { n+=7; }"));
        using var context = engine.CreateContext();
        var divide = module.GetFunction("int divide(int)");
        var add = module.GetFunction("void add(int&inout)");
        context.Prepare(divide);
        context.SetArgument(0, 0);
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.NotNull(context.Exception);
        context.Prepare(divide);
        Assert.Null(context.Exception);
        context.SetArgument(0, 3);
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        context.Prepare(add);
        context.SetArgument(0, 5);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(12, context.GetArgument<int>(0));
        context.Prepare(add);
        Assert.Equal(0, context.GetArgument<int>(0));
        context.SetArgument(0, 1);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(8, context.GetArgument<int>(0));
        context.Reset();
        Assert.Throws<InvalidOperationException>(() => context.Execute());
        context.Prepare(divide);
        context.SetArgument(0, 2);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(6, context.GetReturnValue<int>());
    }

    [Fact]
    public void ReprepareRefreshesImportSnapshotAfterProviderRetires()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        var provider = compiler.Compile("reuse_provider", new ScriptSection("provider", "int get() { return 41; }"));
        using var consumer = compiler.Compile("reuse_consumer", new ScriptSection("consumer", "import int get() from 'reuse_provider'; int run() { return get()+1; }"));
        using var context = engine.CreateContext();
        var function = consumer.GetFunction("int run()");
        context.Prepare(function);
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        provider.Dispose();
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        context.Prepare(function);
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.Equal("Unbound function called", context.Exception!.Description);
        using var replacement = compiler.Compile("reuse_provider", new ScriptSection("provider", "int get() { return 7; }"));
        context.Prepare(function);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(8, context.GetReturnValue<int>());
    }
    [Fact]
    public void RunningContextRejectsReentrantLifecycleOperations()
    {
        using var engine = new ScriptEngine();
        var probe = new ContextReentryProbe();
        engine.RegisterFunction("void probe()", &ProbeContextReentry, probe);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("reuse_reentry", new ScriptSection("main", "int run() { probe(); return 42; }"));
        using var context = engine.CreateContext();
        probe.Context = context;
        probe.Function = module.GetFunction("int run()");
        context.Prepare(probe.Function);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        Assert.Equal(4, probe.Rejected);
        context.Prepare(probe.Function);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(8, probe.Rejected);
    }

    [Fact]
    public void ReprepareUnwindsSuspendedObjectsAndRejectsDestructorReentry()
    {
        using var engine = new ScriptEngine();
        var probe = new ContextReentryProbe();
        engine.RegisterFunction("void probe()", &ProbeContextReentry, probe);
        engine.RegisterFunction("void pause()", &SuspendProbeContext, probe);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("reuse_unwind", new ScriptSection("main", "class Item { ~Item() { probe(); } } int run() { Item item; pause(); return 42; }"));
        using var context = engine.CreateContext();
        probe.Context = context;
        probe.Function = module.GetFunction("int run()");
        context.Prepare(probe.Function);
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(0, probe.Rejected);
        context.Prepare(probe.Function);
        Assert.Equal(4, probe.Rejected);
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(8, probe.Rejected);
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    private static void SuspendProbeContext(ref HostCall call) => ((ContextReentryProbe)call.Target!).Context!.RequestSuspend();

    private sealed class ContextReentryProbe
    {
        internal ScriptContext? Context;
        internal ScriptFunction? Function;
        internal int Rejected;
    }

    private static void ProbeContextReentry(ref HostCall call)
    {
        var probe = (ContextReentryProbe)call.Target!;
        try { probe.Context!.Prepare(probe.Function!); } catch (InvalidOperationException) { ++probe.Rejected; }
        try { probe.Context!.Reset(); } catch (InvalidOperationException) { ++probe.Rejected; }
        try { probe.Context!.Dispose(); } catch (InvalidOperationException) { ++probe.Rejected; }
        try { probe.Context!.Execute(); } catch (InvalidOperationException) { ++probe.Rejected; }
    }


    [Fact]
    public void RegisteredHostFunctionRunsThroughManagedThunk()
    {
        using var engine = new ScriptEngine();
        engine.RegisterFunction("int twice(int)", &Twice);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("public_host", new ScriptSection("main", "int run(int n) { return twice(n)+1; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run(int)"));
        context.SetArgument(0, 20);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(41, context.GetReturnValue<int>());
        Assert.Throws<InvalidOperationException>(() => engine.RegisterFunction("int later()", &Twice));
    }
    private static void Twice(ref HostCall call)
    {
        int value = call.GetArgument<int>(0) * 2;
        call.SetReturnValue(in value);
    }

    [Fact]
    public void HostReferencesPreserveAliasing()
    {
        using var engine = new ScriptEngine();
        engine.RegisterFunction("void bump(int &inout, int &inout)", &Bump);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("public_alias", new ScriptSection("main", "int run() { int n=4; bump(n,n); return n; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(6, context.GetReturnValue<int>());
    }
    private static void Bump(ref HostCall call)
    {
        call.GetArgumentReference<int>(0)++;
        call.GetArgumentReference<int>(1)++;
    }

    [Fact]
    public void EngineRejectsCrossThreadMutationButAllowsSuspendRequests()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("confined", new ScriptSection("main", "int run() { return 42; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { engine.CreateContext(); }
            catch (Exception error) { failure = error; }
            context.RequestSuspend();
        });
        thread.Start();
        thread.Join();
        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void HostReferenceReturnCanAliasContextOwnedArgumentCell()
    {
        using var engine = new ScriptEngine();
        engine.RegisterFunction("int &alias(int &inout)", &Alias);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("public_refreturn", new ScriptSection("main", "void run(int &inout n) { alias(n)=42; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("void run(int&inout)"));
        context.SetArgument(0, 5);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetArgument<int>(0));
    }

    private static void Alias(ref HostCall call) => call.SetReturnReference(ref call.GetArgumentReference<int>(0));

    [Fact]
    public void DisposedModuleDoesNotInvalidatePreparedContext()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("public_unload", new ScriptSection("main", "int run() { return 42; }"));
        var function = module.GetFunction("int run()");
        using var context = engine.CreateContext();
        context.Prepare(function);
        module.Dispose();
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        Assert.Throws<ObjectDisposedException>(() => context.Prepare(function));
    }

    [Fact]
    public void DuplicateLoadedModuleNameDoesNotReplacePublishedModule()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("duplicate", new ScriptSection("first", "int run() { return 13; }"));
        Assert.Throws<InvalidOperationException>(() => compiler.Compile("duplicate", new ScriptSection("second", "int run() { return 99; }")));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(13, context.GetReturnValue<int>());
    }

    [Fact]
    public void DisposedProviderRemainsAliveForPreparedImporterThenCanBeReplaced()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        var provider = compiler.Compile("provider", new ScriptSection("provider", "int value=41; int get() { return value; }"));
        using var consumer = compiler.Compile("consumer", new ScriptSection("consumer", "import int get() from 'provider'; int run() { return get()+1; }"));
        using var context = engine.CreateContext();
        context.Prepare(consumer.GetFunction("int run()"));
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        provider.Dispose();
        using var unbound = engine.CreateContext();
        unbound.Prepare(consumer.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, unbound.Execute());
        Assert.Equal("Unbound function called", unbound.Exception!.Description);
        using var stillUnbound = engine.CreateContext();
        stillUnbound.Prepare(consumer.GetFunction("int run()"));
        Assert.Throws<InvalidOperationException>(() => compiler.Compile("provider", new ScriptSection("provider", "int get() { return 7; }")));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        context.Reset();
        // An unrelated prepared context must not pin the retired provider.
        using var replacement = compiler.Compile("provider", new ScriptSection("provider", "int get() { return 7; }"));
        context.Prepare(consumer.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(8, context.GetReturnValue<int>());
        Assert.Equal(ScriptExecutionStatus.Exception, stillUnbound.Execute());
        Assert.Equal("Unbound function called", stillUnbound.Exception!.Description);
        Assert.Equal("Unbound function called", unbound.Exception!.Description);
    }

    [Fact]
    public void PreparedImporterRetainsTransitiveProviderUntilItsOwnLeaseEnds()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        var provider = compiler.Compile("leaf", new ScriptSection("leaf", "class Item { ~Item() { record(7); } } Item item; int value() { return 41; }"));
        using var middle = compiler.Compile("middle", new ScriptSection("middle", "import int value() from 'leaf'; int get() { return value(); }"));
        using var consumer = compiler.Compile("top", new ScriptSection("top", "import int get() from 'middle'; int run() { return get()+1; }"));
        compiler.Dispose();
        using var oldContext = engine.CreateContext();
        oldContext.Prepare(consumer.GetFunction("int run()"));
        provider.Dispose();
        Assert.Empty(trace);
        using var newContext = engine.CreateContext();
        newContext.Prepare(consumer.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, newContext.Execute());
        Assert.Equal("Unbound function called", newContext.Exception!.Description);
        Assert.Equal(ScriptExecutionStatus.Finished, oldContext.Execute());
        Assert.Equal(42, oldContext.GetReturnValue<int>());
        oldContext.Reset();
        Assert.Equal(new[] { 7 }, trace);
    }

    [Fact]
    public void RetiredImporterGlobalExitUsesItsRetainedProvider()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        var provider = compiler.Compile("exit_provider", new ScriptSection("provider", "class Root { ~Root() { record(2); } } Root root; int get() { return 1; }"));
        var importer = compiler.Compile("exit_importer", new ScriptSection("importer", "import int get() from 'exit_provider'; class Root { ~Root() { record(get()); } } Root root; int run() { return get(); }"));
        using var context = engine.CreateContext();
        context.Prepare(importer.GetFunction("int run()"));
        importer.Dispose();
        provider.Dispose();
        Assert.Empty(trace);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(1, context.GetReturnValue<int>());
        context.Reset();
        Assert.Equal(new[] { 1, 2 }, trace);
    }

    [Fact]
    public void UnrelatedPreparedContextDoesNotDelayGlobalExit()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        using var unrelated = compiler.Compile("unrelated", new ScriptSection("main", "int run() { return 3; }"));
        var retired = compiler.Compile("retired", new ScriptSection("main", "class Item { ~Item() { record(9); } } Item item;"));
        using var context = engine.CreateContext();
        context.Prepare(unrelated.GetFunction("int run()"));
        retired.Dispose();
        Assert.Equal(new[] { 9 }, trace);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(3, context.GetReturnValue<int>());
    }

    [Fact]
    public void GlobalDestructionWaitsForPreparedContextAndUsesNativeIterationOrder()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("globals", new ScriptSection("main", """
            class Item {
                int n;
                Item(int v) { n=v; record(v); }
                ~Item() { record(-n); }
            }
            Item first(1);
            Item second(2);
            string text = "é";
            array<int> numbers = { 4, 5 };
            int run() { return text.length() + numbers[0] + first.n; }
            """));
        int[] initialized = trace.ToArray();
        Assert.Equal(2, initialized.Length);
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        module.Dispose();
        Assert.Equal(initialized, trace);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(7, context.GetReturnValue<int>());
        context.Reset();
        Assert.Equal(initialized.Concat(initialized.Select(x => -x)), trace);
    }

    [Fact]
    public void FailedGlobalInitializerDestroysEarlierObjectsAndAllowsNameReuse()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        engine.RegisterFunction("int fail()", &FailGlobal);
        using var compiler = new NativeScriptCompiler(engine);
        Assert.Throws<InvalidOperationException>(() => compiler.Compile("rollback", new ScriptSection("main", """
            class Item { Item() { record(1); } ~Item() { record(2); } }
            class Bomb { Bomb() { fail(); } }
            Item item;
            Bomb bad;
            """)));
        Assert.Equal(new[] { 1, 2 }, trace);
        using var replacement = compiler.Compile("rollback", new ScriptSection("main", "int run() { return 9; }"));
        using var context = engine.CreateContext();
        context.Prepare(replacement.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(9, context.GetReturnValue<int>());
    }

    private static void Record(ref HostCall call) => ((List<int>)call.Target!).Add(call.GetArgument<int>(0));
    private static void FailGlobal(ref HostCall call) => throw new InvalidOperationException("initialization failed");
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct PackedValue
    {
        public byte Tag;
        public int Count;
        public double Amount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct OtherPackedValue
    {
        public byte Tag;
        public int Count;
        public double Amount;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ThreeBytes { public byte A, B, C; }

    [Fact]
    public void CompilerRegistrationRejectsManualFieldBeyondValueExtent()
    {
        using var engine = new ScriptEngine();
        engine.RegisterValueType<ThreeBytes>("Three", [new("int overflow", 0)]);
        var error = Assert.Throws<InvalidOperationException>(() => new NativeScriptCompiler(engine));
        Assert.Contains("Three", error.Message);
        Assert.Contains("overflow", error.Message);
    }

    [Fact]
    public void InvalidFieldRegistrationDoesNotPoisonEngine()
    {
        using var engine = new ScriptEngine();
        Assert.Throws<ArgumentException>(() => engine.RegisterValueType<ThreeBytes>("Three", [new("uint8 a", 0), new("uint8 a", 1)]));
        engine.RegisterValueType<ThreeBytes>("Three", [new("uint8 a", 0), new("uint8 b", 1), new("uint8 c", 2)]);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("registration_retry", new ScriptSection("main", "int run() { Three v; v.c=7; return v.c; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(7, context.GetReturnValue<int>());
    }

    [Fact]
    public void ThreeByteValueRoundTripsWithoutOverwritingPayload()
    {
        using var engine = new ScriptEngine();
        engine.RegisterValueType<ThreeBytes>("Three", [new("uint8 a", 0), new("uint8 b", 1), new("uint8 c", 2)]);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("three_bytes", new ScriptSection("main", "Three copy(Three v) { v.b+=2; return v; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Three copy(Three)"));
        context.SetArgument(0, new ThreeBytes { A = 1, B = 2, C = 3 });
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var value = context.GetReturnValue<ThreeBytes>();
        Assert.Equal((byte)1, value.A);
        Assert.Equal((byte)4, value.B);
        Assert.Equal((byte)3, value.C);
    }

    [Fact]
    public void PackedValuesRoundTripByValueAndReferenceAcrossResetAndFailure()
    {
        using var engine = new ScriptEngine();
        engine.RegisterValueType<PackedValue>("Packed", [
            new("uint8 tag", 0), new("int count", 1), new("double amount", 5)]);
        engine.RegisterValueType<OtherPackedValue>("OtherPacked", [new("uint8 tag", 0), new("int count", 1), new("double amount", 5)]);
        engine.RegisterFunction("void fail()", &Fail);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("packed_context", new ScriptSection("main", """
            Packed copy(Packed value) { value.count += 3; return value; }
            void update(Packed &inout value, const Packed &in source) {
                value.count += source.count; value.tag = source.tag;
            }
            void failing(Packed value, Packed &inout target) { target.count = value.count; fail(); }
            void output(Packed &out value) { value.tag = 3; value.count = 99; value.amount = 4.5; }
            """));
        using var context = engine.CreateContext();
        var original = new PackedValue { Tag = 7, Count = 12, Amount = 2.5 };
        context.Prepare(module.GetFunction("Packed copy(Packed)"));
        context.SetArgument(0, original);
        Assert.Throws<ArgumentException>(() => context.GetArgument<OtherPackedValue>(0));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var result = context.GetReturnValue<PackedValue>();
        Assert.Equal((byte)7, result.Tag);
        Assert.Equal(15, result.Count);
        Assert.Equal(2.5, result.Amount);
        Assert.Equal(12, context.GetArgument<PackedValue>(0).Count);
        Assert.Throws<ArgumentException>(() => context.GetReturnValue<OtherPackedValue>());

        context.Prepare(module.GetFunction("void update(Packed&inout, const Packed&in)"));
        var target = new PackedValue { Tag = 1, Count = 5, Amount = 9 };
        context.SetArgument(0, target);
        context.SetArgument(1, original);
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        target = context.GetArgument<PackedValue>(0);
        Assert.Equal((byte)7, target.Tag);
        Assert.Equal(17, target.Count);
        Assert.Equal(9, target.Amount);
        Assert.Equal(12, context.GetArgument<PackedValue>(1).Count);

        context.Prepare(module.GetFunction("void output(Packed&out)"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var output = context.GetArgument<PackedValue>(0);
        Assert.Equal((byte)3, output.Tag);
        Assert.Equal(99, output.Count);
        Assert.Equal(4.5, output.Amount);

        context.Prepare(module.GetFunction("void failing(Packed, Packed&inout)"));
        context.SetArgument(0, original);
        context.SetArgument(1, target);
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
        Assert.Equal(12, context.GetArgument<PackedValue>(1).Count);
        context.Reset();
        context.Prepare(module.GetFunction("Packed copy(Packed)"));
        context.SetArgument(0, original);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(15, context.GetReturnValue<PackedValue>().Count);
    }

    [Fact]
    public void ObjectHandlesOwnReferencesAndSupportInOutArguments()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_objects", new ScriptSection("main", """
            class Item { int value; Item(int n) { value=n; } ~Item() { record(value); } }
            class Other { int value; }
            Item@ make() { return Item(41); }
            int read(Item@ item) { return item is null ? -1 : item.value; }
            int readRef(const Item &in item) { return item.value; }
            int wrong(Other@ item) { return 0; }
            void replace(Item@ &out item) { @item=Item(13); }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var item = context.GetObjectReturnValue();
        Assert.NotNull(item);
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, item);
        using (var copy = context.GetObjectArgument(0)) Assert.NotNull(copy);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(41, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int readRef(const Item&in)"));
        context.SetObjectArgument(0, item);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(41, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int wrong(Other@)"));
        Assert.Throws<ArgumentException>(() => context.SetObjectArgument(0, item));
        context.Prepare(module.GetFunction("void replace(Item@&out)"));
        context.SetObjectArgument(0, item);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var replacement = context.GetObjectArgument(0);
        Assert.NotNull(replacement);
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, replacement);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(13, context.GetReturnValue<int>());
        context.Reset();
        item.Dispose();
        Assert.Equal(new[] { 41 }, trace);
        replacement.Dispose();
        Assert.Equal(new[] { 41, 13 }, trace);
    }

    [Fact]
    public void ObjectHandlesAllowBaseAndInterfaceParameters()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_polymorphism", new ScriptSection("main", """
            interface I { int get(); }
            class Base { int get() { return 1; } }
            class Child : Base, I { int get() override { return 42; } }
            Child@ make() { return Child(); }
            int baseValue(Base@ value) { return value.get(); }
            int interfaceValue(I@ value) { return value.get(); }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Child@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var value = context.GetObjectReturnValue();
        Assert.NotNull(value);
        context.Prepare(module.GetFunction("int baseValue(Base@)"));
        context.SetObjectArgument(0, value);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int interfaceValue(I@)"));
        context.SetObjectArgument(0, value);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void ScriptObjectValueReturnCanBeRetainedByHost()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_object_value", new ScriptSection("main", """
            class Item { int n; Item() { n=42; } }
            Item make() { Item value; return value; }
            int read(Item@ value) { return value.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var value = context.GetObjectReturnValue();
        Assert.NotNull(value);
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, value);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
    }

    [Fact]
    public void ScriptClassByValueArgumentIsAnIndependentCopy()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_object_copy", new ScriptSection("main", """
            class Item { int n; Item() { n=41; } }
            Item@ make() { return Item(); }
            int increment(Item value) { value.n++; return value.n; }
            int read(Item@ value) { return value.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var value = context.GetObjectReturnValue();
        Assert.NotNull(value);
        context.Prepare(module.GetFunction("int increment(Item)"));
        context.SetObjectArgument(0, value);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, value);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(41, context.GetReturnValue<int>());
    }

    [Fact]
    public void ClassValueArgumentsUseCustomCopyConstructorsAndKeepHandlesAlive()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_custom_copy", new ScriptSection("main", """
            class Child { int n; Child() { n=7; } ~Child() { record(7); } }
            class Item {
                Child@ child; int n;
                Item() { @child=Child(); n=3; }
                Item(const Item &in other) { @child=other.child; n=other.n+10; }
            }
            Item@ make() { return Item(); }
            int read(Item@ item) { return item.n*10+item.child.n; }
            int consume(Item item) { item.n++; return item.n*10+item.child.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var source = context.GetObjectReturnValue();
        Assert.NotNull(source);
        context.Prepare(module.GetFunction("int consume(Item)"));
        context.SetObjectArgument(0, source);
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(147, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(37, context.GetReturnValue<int>());
        context.Reset();
        Assert.Empty(trace);
        source.Dispose();
        Assert.Equal(new[] { 7 }, trace);
    }

    [Fact]
    public void InheritedAssignmentOperatorMatchesNativeOverloadResolution()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        const string source = """
            class Leaf { int n; Leaf() { n=2; } }
            class Base {
                int n;
                Base &opAssign(const Base &in other) { n=other.n+10; return this; }
            }
            class Derived : Base { Leaf leaf; Leaf@ handle; int extra; }
            int run() {
                Derived a, b;
                b.n=3; b.leaf.n=4; @b.handle=Leaf(); b.handle.n=5; b.extra=6;
                a=b; b.leaf.n=9; @b.handle=null;
                return a.n*1000+a.leaf.n*100+(a.handle is null ? 0 : a.handle.n*10)+a.extra;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var module = compiler.Compile("inherited_assignment", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        var status = context.Execute();
        Assert.True(status == ScriptExecutionStatus.Finished, $"{status}: {context.Exception}");
        Assert.Equal((int)(uint)native.Value, context.GetReturnValue<int>());
    }

    [Fact]
    public void DefaultAssignmentCopiesNestedDerivedValueUsingBaseAssignment()
    {
        const string source = """
            class Leaf { int n; Leaf() { n=2; } }
            class Base {
                int n;
                Base &opAssign(const Base &in other) { n=other.n+10; return this; }
            }
            class Derived : Base { Leaf leaf; Leaf@ handle; int extra; }
            class Holder { Derived value; }
            int run() {
                Holder a, b;
                b.value.n=3; b.value.leaf.n=4; @b.value.handle=Leaf(); b.value.handle.n=5; b.value.extra=6;
                a=b; b.value.leaf.n=9; @b.value.handle=null;
                return a.value.n*1000+a.value.leaf.n*100+a.value.handle.n*10+a.value.extra;
            }
            """;
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("nested_inherited_assignment", new ScriptSection("main", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        var status = context.Execute();
        Assert.True(status == ScriptExecutionStatus.Finished, $"{status}: {context.Exception}");
        Assert.Equal((int)(uint)native.Value, context.GetReturnValue<int>());
    }

    [Fact]
    public void FailedClassCopyLeavesSourceOwnedAndContextReusable()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        engine.RegisterFunction("void fail()", &Fail);
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("failed_host_copy", new ScriptSection("main", """
            class Item {
                int n;
                Item() { n=42; }
                Item(const Item &in other) { fail(); }
                ~Item() { record(n); }
            }
            Item@ make() { return Item(); }
            int consume(Item item) { return item.n; }
            int read(Item@ item) { return item.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var source = context.GetObjectReturnValue();
        Assert.NotNull(source);
        context.Prepare(module.GetFunction("int consume(Item)"));
        Assert.Throws<InvalidOperationException>(() => context.SetObjectArgument(0, source));
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        context.Reset();
        source.Dispose();
        Assert.Equal(1, trace.Count(n => n == 42));
    }

    [Fact]
    public void ClassValueArgumentFallsBackToCustomAssignmentWhenCopyFactoryIsAbsent()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_assignment_copy", new ScriptSection("main", """
            class Item {
                int n;
                Item() { n=1; }
                Item(int value) { n=value; }
                Item &opAssign(const Item &in other) { n=other.n+10; return this; }
            }
            Item@ make() { return Item(3); }
            int read(Item@ item) { return item.n; }
            int consume(Item item) { return item.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var source = context.GetObjectReturnValue();
        Assert.NotNull(source);
        context.Prepare(module.GetFunction("int consume(Item)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(13, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int read(Item@)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(3, context.GetReturnValue<int>());
    }

    [Fact]
    public void ClassValueCopyPreservesBaseAndNestedObjectOwnership()
    {
        using var engine = new ScriptEngine();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_inherited_copy", new ScriptSection("main", """
            class Leaf { int n; Leaf() { n=5; } }
            class Base { int baseValue; Base() { baseValue=2; } }
            class Derived : Base { Leaf leaf; Leaf@ handle; Derived() { @handle=Leaf(); } }
            Derived@ make() { return Derived(); }
            int read(Derived@ item) { return item.baseValue*100+item.leaf.n*10+item.handle.n; }
            int change(Derived item) { item.baseValue=3; item.leaf.n=7; return item.baseValue*100+item.leaf.n*10+item.handle.n; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Derived@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var source = context.GetObjectReturnValue();
        Assert.NotNull(source);
        context.Prepare(module.GetFunction("int change(Derived)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(375, context.GetReturnValue<int>());
        context.Prepare(module.GetFunction("int read(Derived@)"));
        context.SetObjectArgument(0, source);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(255, context.GetReturnValue<int>());
    }

    [Fact]
    public void DelegateHandleKeepsReceiverAliveAndSurvivesSuspendedContext()
    {
        using var engine = new ScriptEngine();
        var trace = new List<int>();
        engine.RegisterFunction("void record(int)", &Record, trace);
        using var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("host_delegate", new ScriptSection("main", """
            funcdef int Op(int);
            class Counter { int add(int n) { return n+40; } ~Counter() { record(1); } }
            Op@ make() { Counter c; return Op(c.add); }
            int invoke(Op@ op, int n) { return op(n); }
            """));
        var invoke = module.GetFunction("int invoke(Op@, int)");
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Op@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var callback = context.GetFunctionReturnValue();
        Assert.NotNull(callback);
        context.Prepare(invoke);
        context.SetFunctionArgument(0, callback);
        context.SetArgument(1, 2);
        callback.Dispose();
        context.RequestSuspend();
        Assert.Equal(ScriptExecutionStatus.Suspended, context.Execute());
        module.Dispose();
        Assert.Empty(trace);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(42, context.GetReturnValue<int>());
        using var retained = context.GetFunctionArgument(0);
        Assert.NotNull(retained);
        context.Reset();
        Assert.Empty(trace);
        retained.Dispose();
        Assert.Equal(new[] { 1 }, trace);
    }

    [Fact]
    public void DelegateHandleCanReleaseReceiverAfterEngineDisposal()
    {
        var trace = new List<int>();
        var engine = new ScriptEngine();
        engine.RegisterFunction("void record(int)", &Record, trace);
        var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("delegate_engine_lifetime", new ScriptSection("main", """
            funcdef int Op(int);
            class Receiver { int get(int n) { return n; } ~Receiver() { record(5); } }
            Op@ make() { Receiver receiver; return Op(receiver.get); }
            """));
        var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Op@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var handle = context.GetFunctionReturnValue();
        Assert.NotNull(handle);
        compiler.Dispose();
        engine.Dispose();
        Assert.Empty(trace);
        handle.Dispose();
        Assert.Equal(new[] { 5 }, trace);
    }

    [Fact]
    public void EngineDisposalRejectsNewWorkFromGlobalDestructor()
    {
        var engine = new ScriptEngine();
        var probe = new EngineDisposalProbe(engine);
        engine.RegisterFunction("void probe()", &ProbeEngineDisposal, probe);
        using var compiler = new NativeScriptCompiler(engine);
        probe.Compiler = compiler;
        var module = compiler.Compile("disposing_engine", new ScriptSection("main", "class Root { ~Root() { probe(); } } Root root;"));

        engine.Dispose();

        Assert.True(probe.ContextRejected);
        Assert.True(probe.CompilationRejected);
        Assert.True(probe.ReentrantDisposeRejected);
        module.Dispose();
    }

    private sealed class EngineDisposalProbe(ScriptEngine engine)
    {
        public ScriptEngine Engine { get; } = engine;
        public NativeScriptCompiler Compiler { get; set; } = null!;
        public bool ContextRejected { get; set; }
        public bool CompilationRejected { get; set; }
        public bool ReentrantDisposeRejected { get; set; }
    }

    private static void ProbeEngineDisposal(ref HostCall call)
    {
        var probe = (EngineDisposalProbe)call.Target!;
        try { using var context = probe.Engine.CreateContext(); }
        catch (ObjectDisposedException) { probe.ContextRejected = true; }
        try { using var module = probe.Compiler.Compile("created_during_dispose", new ScriptSection("main", "int run() { return 1; }")); }
        catch (ObjectDisposedException) { probe.CompilationRejected = true; }
        try { probe.Engine.Dispose(); }
        catch (InvalidOperationException) { probe.ReentrantDisposeRejected = true; }
    }

    [Fact]
    public void GlobalDestructorCanReleaseLastHostHandleDuringEngineDisposal()
    {
        var trace = new List<int>();
        var engine = new ScriptEngine();
        var probe = new HandleReleaseProbe();
        engine.RegisterFunction("void record(int)", &Record, trace);
        engine.RegisterFunction("void releaseHandle()", &ReleaseHandleDuringCleanup, probe);
        var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("dispose_reentrant_handle", new ScriptSection("main", """
            class Item { ~Item() { record(1); } }
            class Root { ~Root() { releaseHandle(); record(2); } }
            Root root;
            Item@ make() { return Item(); }
            """));
        var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        probe.Handle = context.GetObjectReturnValue();
        Assert.NotNull(probe.Handle);
        compiler.Dispose();

        engine.Dispose();

        Assert.Equal(new[] { 1, 2 }, trace);
        probe.Handle!.Dispose();
        module.Dispose();
        context.Dispose();
    }

    private sealed class HandleReleaseProbe { public ScriptObjectHandle? Handle { get; set; } }
    private static void ReleaseHandleDuringCleanup(ref HostCall call) => ((HandleReleaseProbe)call.Target!).Handle!.Dispose();

    [Fact]
    public void HandlesCanBeDisposedAfterEngineAndCompiler()
    {
        var trace = new List<int>();
        var engine = new ScriptEngine();
        engine.RegisterFunction("void record(int)", &Record, trace);
        var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("handle_engine_lifetime", new ScriptSection("main", """
            class Item { ~Item() { record(1); } }
            class Global { ~Global() { record(2); } }
            Global root;
            Item@ make() { return Item(); }
            """));
        var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var handle = context.GetObjectReturnValue();
        Assert.NotNull(handle);
        compiler.Dispose();
        engine.Dispose();
        Assert.Equal(new[] { 2 }, trace);
        handle.Dispose();
        handle.Dispose();
        Assert.Equal(new[] { 2, 1 }, trace);
        context.Dispose();
        module.Dispose();
    }

    [Fact]
    public void ObjectArrayHandleReleasesElementsAfterEngineDisposal()
    {
        var trace = new List<int>();
        var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        engine.RegisterFunction("void record(int)", &Record, trace);
        var compiler = new NativeScriptCompiler(engine);
        var module = compiler.Compile("host_array_objects", new ScriptSection("main", """
            class Item { ~Item() { record(7); } }
            array<Item@>@ make() { array<Item@> a={Item()}; return @a; }
            """));
        var context = engine.CreateContext();
        context.Prepare(module.GetFunction("Item@[]@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        var array = context.GetObjectReturnValue();
        Assert.NotNull(array);
        compiler.Dispose();
        engine.Dispose();
        Assert.Empty(trace);
        array.Dispose();
        Assert.Equal(new[] { 7 }, trace);
    }

    [Fact]
    public void ArrayHandlesRetainValuesAcrossContextReset()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("host_arrays", new ScriptSection("main", """
            array<int>@ make() { array<int> a={3,1,2}; return @a; }
            int sortAndRead(array<int>@ a) { a.sortAsc(); return a[0]*100+a[1]*10+a[2]; }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int[]@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        using var array = context.GetObjectReturnValue();
        Assert.NotNull(array);
        context.Prepare(module.GetFunction("int sortAndRead(int[]@)"));
        context.SetObjectArgument(0, array);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(123, context.GetReturnValue<int>());
        context.Reset();
        context.Prepare(module.GetFunction("int sortAndRead(int[]@)"));
        context.SetObjectArgument(0, array);
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(123, context.GetReturnValue<int>());
    }

    [Fact]
    public void ObjectHandlesRejectOtherEnginesAndRoundTripNull()
    {
        using var first = new ScriptEngine();
        using var second = new ScriptEngine();
        using var compiler1 = new NativeScriptCompiler(first);
        using var compiler2 = new NativeScriptCompiler(second);
        const string source = "class Item {} Item@ make() { return Item(); } int read(Item@ x) { return x is null ? 1 : 0; } Item@ empty() { return null; }";
        using var module1 = compiler1.Compile("one", new ScriptSection("main", source));
        using var module2 = compiler2.Compile("two", new ScriptSection("main", source));
        using var one = first.CreateContext();
        using var two = second.CreateContext();
        one.Prepare(module1.GetFunction("Item@ make()"));
        Assert.Equal(ScriptExecutionStatus.Finished, one.Execute());
        using var handle = one.GetObjectReturnValue();
        Assert.NotNull(handle);
        two.Prepare(module2.GetFunction("int read(Item@)"));
        Assert.Throws<ArgumentException>(() => two.SetObjectArgument(0, handle));
        two.SetObjectArgument(0, null);
        Assert.Null(two.GetObjectArgument(0));
        Assert.Equal(ScriptExecutionStatus.Finished, two.Execute());
        Assert.Equal(1, two.GetReturnValue<int>());
        two.Prepare(module2.GetFunction("Item@ empty()"));
        Assert.Equal(ScriptExecutionStatus.Finished, two.Execute());
        Assert.Null(two.GetObjectReturnValue());
    }

    private static void Fail(ref HostCall call) => throw new InvalidOperationException("expected failure");

}
