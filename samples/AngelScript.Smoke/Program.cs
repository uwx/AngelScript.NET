using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AngelScript;
using AngelScript.NativeCompiler;

try
{
    bool selfTest = false, probe = false;
    string dispatch = "both";
    for (int i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--self-test": selfTest = true; break;
            case "--dispatch-probe": probe = true; break;
            case "--dispatch" when i + 1 < args.Length: dispatch = args[++i]; break;
            default: throw new ArgumentException($"Unknown or incomplete argument: {args[i]}");
        }
    }
    ScriptDispatchMode[] modes = dispatch switch
    {
        "both" => [ScriptDispatchMode.Switch, ScriptDispatchMode.Threaded],
        "switch" => [ScriptDispatchMode.Switch],
        "threaded" => [ScriptDispatchMode.Threaded],
        _ => throw new ArgumentException("--dispatch must be both, switch, or threaded.")
    };
    if (!selfTest && !probe) selfTest = true;
    foreach (var mode in modes)
    {
        ulong before = NativeExecutionProbe.Count();
        if (selfTest) Smoke.Run(mode);
        if (probe) Smoke.Probe(mode);
        ulong after = NativeExecutionProbe.Count();
        if (after != before)
            throw new InvalidOperationException($"Native AngelScript executed {after - before} context(s) during {mode} smoke execution.");
    }
    if (selfTest) Console.WriteLine($"AngelScript smoke passed ({string.Join(", ", modes)})");
    if (probe) Console.WriteLine($"AngelScript dispatch probe passed ({string.Join(", ", modes)})");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

[ScriptValueType("Vec3")]
public partial struct Vec3
{
    public float x, y, z;
    public Vec3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
    [ScriptExport] public void Move(float amount) { x += amount; y += amount; z += amount; }
}

[ScriptValueType("Packed")]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public partial struct SmokePacked
{
    public byte tag;
    public int value;
    public double amount;
    [ScriptExport] public void Touch() { tag++; value += 2; amount += 3; }
}

[ScriptValueType("Nested")]
public partial struct SmokeNested { public SmokePacked inner; public int tail; }

[ScriptValueType("Three")]
public partial struct SmokeThree { public byte a, b, c; }

[ScriptValueType("OversizedOffset")]
[StructLayout(LayoutKind.Explicit, Size = 32772)]
public partial struct SmokeOversizedOffset { [FieldOffset(32768)] public int farField; }

[ScriptValueType("Constructed")]
public partial struct SmokeConstructed
{
    public int value;
    public static int Calls, FailAt;
    public SmokeConstructed()
    {
        if (++Calls == FailAt) throw new InvalidOperationException("value constructor failed");
        value = 73;
    }
}

[ScriptValueType("Union")]
[StructLayout(LayoutKind.Explicit)]
public partial struct SmokeUnion
{
    [FieldOffset(0)] public int bits;
    [FieldOffset(0)] public float value;
}

[ScriptValueType("BufferValue")]
public unsafe partial struct SmokeBuffer
{
    public bool enabled;
    public char code;
    public fixed byte data[3];
    [ScriptExport] public void SetByte(uint index, byte value) { if (index < 3) data[index] = value; }
    [ScriptExport] public byte GetByte(uint index) => index < 3 ? data[index] : (byte)0;
}

public enum SmokeNumber : int { }

[ScriptModule]
public static partial class SmokeBindings
{
    public static int Destructions;
    public static int Constructions, LifecycleDestructions;
    public static int CycleDestructions;
    [ScriptExport] public static int Twice(int value) => value * 2;
    [ScriptExport] public static bool Invert(bool value) => !value;
    [ScriptExport] public static void Bump(ref int a, ref int b) { a++; b++; }
    [ScriptExport] public static SmokeNumber TwiceEnum(SmokeNumber value) => (SmokeNumber)((int)value * 2);
    [ScriptExport] public static void BumpEnum(ref SmokeNumber a, ref SmokeNumber b) { a++; b++; }
    [ScriptExport] public static ref SmokeNumber EnumAlias(ref SmokeNumber value) => ref value;
    [ScriptExport] public static ref bool BoolAlias(ref bool value) => ref value;
    [ScriptExport("int &BadReference()")] public static int BadReference() => 42;
    [ScriptExport] public static Vec3 Shift(Vec3 value) => new(value.x + 1, value.y + 1, value.z + 1);
    [ScriptExport] public static void RecordDestruction() => Destructions++;
    [ScriptExport] public static void RecordConstruction() => Constructions++;
    [ScriptExport] public static void RecordLifecycleDestruction() => LifecycleDestructions++;
    [ScriptExport] public static void RecordCycleDestruction() => CycleDestructions++;
}

[ScriptModule]
public partial class SmokeService
{
    private int field;
    [ScriptExport] public ref int EscapingReference() => ref field;
    [ScriptProperty] public int Count { get; set; }
    [ScriptExport] public int AddOffset(int value) => value + 9;
    [ScriptExport] public void Fail() => throw new InvalidOperationException("smoke host failure");
}

public interface ISmokeCounter { void Update(ref int a, ref int b); }
[ScriptModule]
public partial class SmokeExplicitService : ISmokeCounter
{
    [ScriptExport] void ISmokeCounter.Update(ref int a, ref int b) { a++; b++; }
}

internal static class NativeExecutionProbe
{
    [DllImport("angelscript_net", EntryPoint = "asnet_context_execution_count", CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong Count();
}

internal static class Smoke
{
    private const string Source = """
        int initialize() { return 7; }
        int initialized = initialize();
        class Lifecycle {
            int value;
            Lifecycle() { RecordConstruction(); }
            ~Lifecycle() { RecordLifecycleDestruction(); }
        }
        Lifecycle globalLifecycle;
        int lifecycle() { Lifecycle a; Lifecycle b; a.value=42; b=a; return b.value; }
        int sum(int n) { int r=0; for(int i=0;i<n;i++) r+=i; return r; }
        int depth(int n) { if(n==0) return 0; return depth(n-1)+1; }
        void deepRef(int n, int &inout x) { if(n==0) { x++; return; } deepRef(n-1,x); }
        int refAcrossFrames() { int x=4; deepRef(10000,x); return x; }
        void moveRef(Vec3 &inout v) { v.Move(2); }
        void makeOut(Vec3 &out v) { v=Vec3(7,8,9); }
        int bindings() {
            Vec3 v(1,2,3); v.Move(2); Vec3 w=Shift(v);
            int x=3; Bump(x,x);
            return int(w.x*100+w.y*10+w.z) + x + Twice(initialized);
        }
        int enums() { int value=3; BumpEnum(value,value); return TwiceEnum(value); }
        int booleans() { return Invert(false) && !Invert(true) ? 1 : 0; }
        int packedLayout() { Packed p; p.tag=1; p.value=3; p.amount=3; p.Touch(); Union u; u.bits=1065353216; return int(p.tag)*100+p.value*10+int(p.amount)+int(u.value); }
        int bufferLayout() { BufferValue v; v.enabled=true; v.code=65; v.SetByte(0,7); return (v.enabled ? int(v.code) : 0)*10+int(v.GetByte(0)); }
        BufferValue bufferRoundTrip(BufferValue v) { v.enabled=!v.enabled; v.code+=1; v.SetByte(1,42); return v; }
        Three threeRoundTrip(Three v) { v.b += 1; return v; }
        int nestedLayout() { Nested n; n.inner.value=17; n.tail=5; return n.inner.value+n.tail; }
        Vec3 shiftValue(Vec3 v) { return Shift(v); }
        int standardTypes() {
            array<int> a={3,1,2}; a.sortAsc();
            string text="é\0x"; string copy=text; copy[3]=uint8(121);
            return a[0]*10000+a[1]*1000+a[2]*100+int(text.length())*10+int(copy[3]-text[3]);
        }
        bool less(const int &in a, const int &in b) { return a < b; }
        int nestedArrays() {
            array<array<int>> a={{1,2},{3,4}}; array<array<int>> b=a; b[0][1]=9;
            array<int> values={3,1,2}; values.sort(less);
            return a[0][1]*1000+b[0][1]*100+values[2]*10+values[0];
        }
        int foreachArray() { array<int> values={3,1,2}; int sum=0; foreach (auto value, auto index : values) sum=sum*10+value+int(index); return sum; }
        int constructedArray() { array<Constructed> values(2); values.resize(3); return values[0].value+values[1].value+values[2].value; }
        int arrayBounds() { array<int> values={1}; try { return values[1]; } catch { return 42; } }
        int zero;
        bool brokenLess(const int &in a, const int &in b) { return a/zero < b; }
        int comparatorFailure() { array<int> values={3,1,2}; try { values.sort(brokenLess); } catch { return 42; } return 0; }
        class FailingAssign { FailingAssign &opAssign(const FailingAssign &in other) { int x=1/zero; return this; } }
        void deferredFailure() { array<FailingAssign> a(1), b; b=a; }
        int reentryTrace;
        class SortNode {
            int opCmp(const SortNode &in other) const { reentryTrace += 100; return 0; }
            ~SortNode() { reentryNodes.sortAsc(999,0); reentryNodes.sortDesc(999,1); reentryTrace += 10; }
        }
        array<SortNode> reentryNodes(2);
        int noopSortDuringDestruction() { reentryNodes.resize(0); return reentryTrace; }
        int stringUtilities() {
            uint count=0; int64 parsed=parseInt("-123x",10,count);
            int a=0, b=0; uint scanned=scan("12 34",a,b);
            float rounded=0; uint roundedCount=scan("1.0000000596046447753906250000000001",rounded);
            uint matched=0; int position=string("xxab").regexFind("a.",1,matched);
            return parsed == -123 && count == 4 && scanned == 2 && a == 12 && b == 34 &&
                   roundedCount == 1 && rounded > 1.0f && format("{}:{}",a,b) == "12:34" && position == 1 && matched == 2 ? 1 : 0;
        }
        int service() { Count=5; return AddOffset(Count); }
        int explicitService() { int value=3; Update(value,value); return value; }
        int references() { int n=-7; bool b=false; EnumAlias(n)=-5; BoolAlias(b)=true; return b ? n : 0; }
        void badReference() { BadReference(); }
        void escapingReference() { EscapingReference(); }
        int caughtHost() { try { Fail(); } catch { return 42; } return 0; }
        void uncaughtHost() { Fail(); }
        interface Shape { int get(); }
        class Base : Shape { int get() { return 1; } }
        class Derived : Base { int get() { return 7; } }
        int polymorphism() {
            Shape@ shape=Derived(); Derived@ derived=cast<Derived>(shape);
            array<Shape@> values={shape, null};
            return values[0].get()*10 + (derived !is null ? 1 : 0);
        }
        class Cycle { Cycle@ next; ~Cycle() { RecordCycleDestruction(); } }
        void makeCycle() { Cycle a, b; @a.next=b; @b.next=a; }
        int autoDestroyed;
        class AutoNode { AutoNode@ next; ~AutoNode() { autoDestroyed++; } }
        int automaticGc() { for (int i=0; i<30; i++) { AutoNode n; } return autoDestroyed; }
        funcdef int Op(int);
        class Counter { int add(int n) { return n+40; } ~Counter() { RecordDestruction(); } }
        Op@ make() { Counter c; return Op(c.add); }
        int invoke(Op@ op, int n) { return op(n); }
        """;

    public static unsafe void Run(ScriptDispatchMode mode)
    {
        if (Unsafe.SizeOf<Vec3>() != 12) throw new InvalidOperationException("Unexpected Vec3 managed layout.");
        Vec3 layout = default;
        if (Unsafe.ByteOffset(ref layout.x, ref layout.y) != 4 || Unsafe.ByteOffset(ref layout.x, ref layout.z) != 8)
            throw new InvalidOperationException("Unexpected Vec3 field offsets.");
        if (Unsafe.SizeOf<SmokePacked>() != 13 || Unsafe.SizeOf<SmokeUnion>() != 4 || Unsafe.SizeOf<SmokeBuffer>() != 8)
            throw new InvalidOperationException("Unexpected managed value layout.");
        SmokePacked packed = default;
        if (Unsafe.ByteOffset(ref packed.tag, ref Unsafe.As<int, byte>(ref packed.value)) != 1 ||
            Unsafe.ByteOffset(ref packed.tag, ref Unsafe.As<double, byte>(ref packed.amount)) != 5)
            throw new InvalidOperationException("Unexpected packed field offsets.");
        if (Unsafe.SizeOf<SmokeThree>() != 3) throw new InvalidOperationException("Unexpected three-byte layout.");
        using (var invalidEngine = new ScriptEngine())
        {
            bool rejected = false;
            try { SmokeOversizedOffset.RegisterBindings(invalidEngine); }
            catch (ArgumentOutOfRangeException error) when (error.Message.Contains("farField", StringComparison.Ordinal)) { rejected = true; }
            if (!rejected) throw new InvalidOperationException("Oversized field offset was not rejected.");
        }
        SmokeBindings.Destructions = 0;
        SmokeBindings.Constructions = SmokeBindings.LifecycleDestructions = 0;
        SmokeBindings.CycleDestructions = 0;
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        Vec3.RegisterBindings(engine);
        SmokePacked.RegisterBindings(engine);
        SmokeUnion.RegisterBindings(engine);
        SmokeBuffer.RegisterBindings(engine);
        SmokeNested.RegisterBindings(engine);
        SmokeThree.RegisterBindings(engine);
        SmokeConstructed.RegisterBindings(engine);
        SmokeBindings.RegisterBindings(engine);
        new SmokeService().RegisterBindings(engine);
        new SmokeExplicitService().RegisterBindings(engine);
        ScriptModule module, provider, importer;
        using (var compiler = new NativeScriptCompiler(engine))
        {
            module = compiler.Compile("smoke", new ScriptSection("smoke", Source));
            provider = compiler.Compile("provider", new ScriptSection("provider", "int value() { return 41; }"));
            importer = compiler.Compile("importer", new ScriptSection("importer", "import int value() from 'provider'; int run() { return value()+1; }"));
            bool failed = false;
            try { using var rejected = compiler.Compile("retry", new ScriptSection("bad", "int zero; int value=1/zero;")); }
            catch (InvalidOperationException) { failed = true; }
            if (!failed) throw new InvalidOperationException("Failed global initializer was published.");
            using var retried = compiler.Compile("retry", new ScriptSection("retry", "int run() { return 9; }"));
            using var retryContext = engine.CreateContext();
            CheckInt(retryContext, retried, "int run()", 9);
        }
        using (provider)
        using (importer)
        using (module)
        using (var context = engine.CreateContext())
        {
            var imported = importer.GetFunction("int run()");
            context.Prepare(imported);
            provider.Dispose();
            Finished(context, "import after provider retirement");
            Equal(42, context.GetReturnValue<int>(), "retained import");
            context.Reset();
            CheckInt(context, module, "int automaticGc()", 29);
            context.Prepare(module.GetFunction("void makeCycle()"));
            Finished(context, "cycle creation");
            context.Prepare(module.GetFunction("int sum(int)"));
            context.SetArgument(0, 10);
            Finished(context, "sum");
            Equal(45, context.GetReturnValue<int>(), "sum");
            context.Prepare(module.GetFunction("int depth(int)"));
            context.SetArgument(0, 10000);
            Finished(context, "depth");
            Equal(10000, context.GetReturnValue<int>(), "depth");
            Equal(1, SmokeBindings.Constructions, "global constructor");
            CheckInt(context, module, "int lifecycle()", 42);
            Equal(3, SmokeBindings.Constructions, "script constructors");
            Equal(2, SmokeBindings.LifecycleDestructions, "local destructors");
            CheckInt(context, module, "int refAcrossFrames()", 5);
            CheckInt(context, module, "int bindings()", 475);
            CheckInt(context, module, "int enums()", 10);
            CheckInt(context, module, "int packedLayout()", 257);
            CheckInt(context, module, "int bufferLayout()", 657);
            SmokeBuffer buffer = default;
            MemoryMarshal.CreateSpan(ref Unsafe.As<SmokeBuffer, byte>(ref buffer), Unsafe.SizeOf<SmokeBuffer>()).Fill(0xa5);
            buffer.enabled = true; buffer.code = 'A';
            buffer.data[0] = 5; buffer.data[1] = 6; buffer.data[2] = 7;
            context.Prepare(module.GetFunction("BufferValue bufferRoundTrip(BufferValue)"));
            context.SetArgument(0, buffer);
            Finished(context, "fixed buffer round trip");
            SmokeBuffer outputBuffer = context.GetReturnValue<SmokeBuffer>();
            Span<byte> payload = MemoryMarshal.CreateSpan(ref Unsafe.As<SmokeBuffer, byte>(ref outputBuffer), Unsafe.SizeOf<SmokeBuffer>());
            if (outputBuffer.enabled || outputBuffer.code != 'B' || outputBuffer.data[0] != 5 || outputBuffer.data[1] != 42 || outputBuffer.data[2] != 7 || payload[1] != 0xa5 || payload[7] != 0xa5)
                throw new InvalidOperationException("Fixed buffer payload changed unexpectedly.");
            CheckInt(context, module, "int nestedLayout()", 22);
            context.Prepare(module.GetFunction("Three threeRoundTrip(Three)"));
            context.SetArgument(0, new SmokeThree { a=5, b=6, c=7 });
            Finished(context, "three-byte round trip");
            SmokeThree three = context.GetReturnValue<SmokeThree>();
            if (three.a != 5 || three.b != 7 || three.c != 7) throw new InvalidOperationException("Three-byte payload changed unexpectedly.");
            CheckInt(context, module, "int standardTypes()", 12341);
            CheckInt(context, module, "int nestedArrays()", 2931);
            CheckInt(context, module, "int foreachArray()", 324);
            CheckInt(context, module, "int constructedArray()", 219);
            SmokeConstructed.Calls = 0;
            SmokeConstructed.FailAt = 2;
            context.Prepare(module.GetFunction("int constructedArray()"));
            if (context.Execute() != ScriptExecutionStatus.Exception || context.Exception?.HostException?.Message != "value constructor failed")
                throw new InvalidOperationException("Host array constructor failure was not propagated.");
            SmokeConstructed.FailAt = 0;
            CheckInt(context, module, "int constructedArray()", 219);
            CheckInt(context, module, "int arrayBounds()", 42);
            CheckInt(context, module, "int comparatorFailure()", 42);
            CheckInt(context, module, "int noopSortDuringDestruction()", 20);
            CheckInt(context, module, "int stringUtilities()", 1);
            CheckInt(context, module, "int booleans()", 1);
            CheckInt(context, module, "int service()", 14);
            CheckInt(context, module, "int references()", -5);
            context.Prepare(module.GetFunction("void badReference()"));
            if (context.Execute() != ScriptExecutionStatus.Exception || context.Exception?.Description != "The host return type does not match the script declaration.")
                throw new InvalidOperationException("Mismatched host reference return was accepted.");
            context.Prepare(module.GetFunction("void escapingReference()"));
            if (context.Execute() != ScriptExecutionStatus.Exception || context.Exception?.Description != "A host reference return must point into live VM-owned storage.")
                throw new InvalidOperationException("Managed field reference escaped into script.");
            CheckInt(context, module, "int explicitService()", 5);
            CheckInt(context, module, "int polymorphism()", 71);
            CheckInt(context, module, "int caughtHost()", 42);
            context.Prepare(module.GetFunction("void uncaughtHost()"));
            if (context.Execute() != ScriptExecutionStatus.Exception || context.Exception?.HostException?.Message != "smoke host failure" ||
                context.Exception.ScriptStack.Count == 0 || context.Exception.Section != "smoke")
                throw new InvalidOperationException("Uncaught host failure lost its script context.");
            context.Prepare(module.GetFunction("void deferredFailure()"));
            if (context.Execute() != ScriptExecutionStatus.Exception || context.Exception is not { ScriptStack.Count: >= 2 } deferred ||
                !deferred.ScriptStack[0].Declaration.Contains("opAssign", StringComparison.Ordinal))
                throw new InvalidOperationException("Deferred assignment lost its callback stack.");
            context.Prepare(module.GetFunction("Vec3 shiftValue(Vec3)"));
            context.SetArgument(0, new Vec3(1, 2, 3));
            Finished(context, "Vec3 round trip");
            Vec3 result = context.GetReturnValue<Vec3>();
            if (result.x != 2 || result.y != 3 || result.z != 4)
                throw new InvalidOperationException($"Vec3 round trip: got ({result.x}, {result.y}, {result.z}).");
            context.Prepare(module.GetFunction("void moveRef(Vec3 &inout)"));
            context.SetArgument(0, new Vec3(1, 2, 3));
            Finished(context, "Vec3 inout");
            Vec3 changed = context.GetArgument<Vec3>(0);
            if (changed.x != 3 || changed.y != 4 || changed.z != 5)
                throw new InvalidOperationException("Vec3 inout did not update the argument.");
            context.Prepare(module.GetFunction("void makeOut(Vec3 &out)"));
            Finished(context, "Vec3 out");
            Vec3 output = context.GetArgument<Vec3>(0);
            if (output.x != 7 || output.y != 8 || output.z != 9)
                throw new InvalidOperationException("Vec3 out did not update the argument.");
            context.Prepare(module.GetFunction("Op@ make()"));
            Finished(context, "delegate creation");
            using var callback = context.GetFunctionReturnValue() ?? throw new InvalidOperationException("Missing delegate.");
            context.Prepare(module.GetFunction("int invoke(Op@, int)"));
            context.SetFunctionArgument(0, callback);
            context.SetArgument(1, 2);
            Finished(context, "delegate invocation");
            Equal(42, context.GetReturnValue<int>(), "delegate invocation");
            Equal(0, SmokeBindings.Destructions, "live delegate receiver");
            context.Reset();
            callback.Dispose();
            Equal(1, SmokeBindings.Destructions, "delegate receiver cleanup");
        }
        Equal(3, SmokeBindings.LifecycleDestructions, "global destructor");
        Equal(2, SmokeBindings.CycleDestructions, "cycle destruction");
    }

    public static void Probe(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        ScriptModule module;
        using (var compiler = new NativeScriptCompiler(engine))
            module = compiler.Compile("probe", new ScriptSection("probe", "int run() { int x=0; for(int i=0;i<10000000;i++) { if((i & 1)==0) x++; else x--; } return x; }"));
        using (module)
        using (var context = engine.CreateContext())
            CheckInt(context, module, "int run()", 0);
    }

    private static void CheckInt(ScriptContext context, ScriptModule module, string declaration, int expected)
    {
        context.Prepare(module.GetFunction(declaration));
        Finished(context, declaration);
        Equal(expected, context.GetReturnValue<int>(), declaration);
    }

    private static void Finished(ScriptContext context, string operation)
    {
        var status = context.Execute();
        if (status != ScriptExecutionStatus.Finished)
            throw new InvalidOperationException($"{operation}: {status}: {context.Exception}");
    }

    private static void Equal(int expected, int actual, string operation)
    {
        if (expected != actual) throw new InvalidOperationException($"{operation}: expected {expected}, got {actual}.");
    }
}
