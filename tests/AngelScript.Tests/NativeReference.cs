using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace AngelScript.Tests;

// Test-only differential oracle. The production runtime never loads this DLL.
internal static unsafe partial class NativeReference
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Text(byte* data, uint length) { internal byte* Data = data; internal uint Length = length; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Section(Text name, Text source) { internal Text Name = name; internal Text Source = source; }

    internal readonly record struct Result(int State, ulong Value, string? Exception);
    internal readonly record struct HostRegistration(ulong Id, string Declaration, uint Kind = 3, string Type = "");
    internal readonly record struct ValueProperty(string Declaration, uint Offset);
    internal readonly record struct ValueRegistration(string Name, uint Size, ulong Flags, ValueProperty[] Properties);
    [StructLayout(LayoutKind.Sequential)]
    internal struct AllocationStats
    {
        internal ulong LiveBytes;
        internal ulong TotalAllocatedBytes;
        internal ulong TotalFreedBytes;
    }

    internal static Result Execute(string source, string declaration, ReadOnlySpan<uint> arguments) =>
        Execute(source, declaration, arguments, 0, []);

    // Empty entries request a complete GC between calls on the same module.
    internal static uint[] ExecuteWithCollections(string source, params string[] steps)
    {
        nint engine = 0, context = 0;
        byte[] sourceBytes = Encoding.UTF8.GetBytes(source);
        var results = new List<uint>();
        try
        {
            Check(Create(0, 0, out engine), engine);
            Check(ManualGc(engine), engine);
            fixed (byte* script = sourceBytes)
            fixed (byte* module = "module"u8)
            fixed (byte* section = "test"u8)
            {
                Text moduleText = new(module, 6);
                Section input = new(new Text(section, 4), new Text(script, checked((uint)sourceBytes.Length)));
                Check(Compile(engine, moduleText, &input, 1), engine);
                Check(CreateContext(engine, out context), engine);
                foreach (string step in steps)
                {
                    if (step.Length == 0) { Check(Collect(engine), engine); continue; }
                    byte[] declaration = Encoding.UTF8.GetBytes(step);
                    fixed (byte* declarationPointer = declaration)
                        Check(Prepare(context, moduleText, new Text(declarationPointer, checked((uint)declaration.Length))), engine);
                    Check(Run(context, out int state), engine);
                    if (state != 0) throw new InvalidOperationException($"Native reference execution state {state}: {Diagnostic(engine)}");
                    uint result = 0;
                    Check(GetReturn(context, 3, &result, sizeof(uint)), engine);
                    results.Add(result);
                }
            }
            return results.ToArray();
        }
        finally
        {
            if (context != 0) DestroyContext(context);
            if (engine != 0) Destroy(engine);
        }
    }

    // Each empty declaration requests a full collection on this same engine.
    internal static uint[] ExecuteModulesWithCollections(
        (string Name, string Source)[] modules, (string Module, string Declaration)[] steps)
    {
        nint engine = 0, context = 0;
        var results = new List<uint>();
        try
        {
            Check(Create(0, 0, out engine), engine);
            Check(ManualGc(engine), engine);
            foreach (var item in modules)
            {
                byte[] name = Encoding.UTF8.GetBytes(item.Name);
                byte[] source = Encoding.UTF8.GetBytes(item.Source);
                fixed (byte* module = name)
                fixed (byte* script = source)
                fixed (byte* section = "test"u8)
                {
                    Section input = new(new Text(section, 4), new Text(script, checked((uint)source.Length)));
                    Check(Compile(engine, new Text(module, checked((uint)name.Length)), &input, 1), engine);
                }
            }
            Check(CreateContext(engine, out context), engine);
            foreach (var item in steps)
            {
                if (item.Declaration.Length == 0) { Check(Collect(engine), engine); continue; }
                byte[] module = Encoding.UTF8.GetBytes(item.Module);
                byte[] declaration = Encoding.UTF8.GetBytes(item.Declaration);
                fixed (byte* modulePointer = module)
                fixed (byte* declarationPointer = declaration)
                    Check(Prepare(context, new Text(modulePointer, checked((uint)module.Length)),
                        new Text(declarationPointer, checked((uint)declaration.Length))), engine);
                Check(Run(context, out int state), engine);
                if (state != 0) throw new InvalidOperationException($"Native reference execution state {state}: {Diagnostic(engine)}");
                uint result = 0;
                Check(GetReturn(context, 3, &result, sizeof(uint)), engine);
                results.Add(result);
            }
            return results.ToArray();
        }
        finally
        {
            if (context != 0) DestroyContext(context);
            if (engine != 0) Destroy(engine);
        }
    }

    internal static Result Execute(string source, string declaration, ReadOnlySpan<uint> arguments,
        nint callback, ReadOnlySpan<HostRegistration> registrations, ReadOnlySpan<ValueRegistration> values = default,
        bool unprepareAfterAbort = false)
    {
        nint engine = 0, context = 0;
        byte[] sourceBytes = Encoding.UTF8.GetBytes(source);
        byte[] declarationBytes = Encoding.UTF8.GetBytes(declaration);
        try
        {
            Check(Create(callback, 0, out engine), engine);
            foreach (var value in values)
            {
                byte[] name = Encoding.UTF8.GetBytes(value.Name);
                fixed (byte* namePointer = name)
                {
                    Text type = new(namePointer, checked((uint)name.Length));
                    Check(RegisterType(engine, type, value.Size, value.Flags), engine);
                    foreach (var property in value.Properties)
                    {
                        byte[] declarationUtf8 = Encoding.UTF8.GetBytes(property.Declaration);
                        fixed (byte* declarationPointer = declarationUtf8)
                            Check(RegisterProperty(engine, type, new Text(declarationPointer, checked((uint)declarationUtf8.Length)), property.Offset), engine);
                    }
                }
            }
            foreach (var registration in registrations)
            {
                byte[] declarationUtf8 = Encoding.UTF8.GetBytes(registration.Declaration);
                byte[] typeUtf8 = Encoding.UTF8.GetBytes(registration.Type);
                fixed (byte* name = declarationUtf8)
                fixed (byte* type = typeUtf8)
                    Check(RegisterFunction(engine, registration.Kind, new Text(type, checked((uint)typeUtf8.Length)),
                        new Text(name, checked((uint)declarationUtf8.Length)), 0, registration.Id), engine);
            }
            fixed (byte* script = sourceBytes)
            fixed (byte* declarationPointer = declarationBytes)
            fixed (byte* module = "module"u8)
            fixed (byte* section = "test"u8)
            {
                Text moduleText = new(module, 6);
                Section input = new(new Text(section, 4), new Text(script, checked((uint)sourceBytes.Length)));
                Check(Compile(engine, moduleText, &input, 1), engine);
                Check(CreateContext(engine, out context), engine);
                Check(Prepare(context, moduleText, new Text(declarationPointer, checked((uint)declarationBytes.Length))), engine);
                for (uint i = 0; i < arguments.Length; ++i)
                {
                    uint value = arguments[(int)i];
                    Check(SetArgument(context, i, 3, &value, sizeof(uint)), engine);
                }
                Check(Run(context, out int state), engine);
                if (state == 2 && unprepareAfterAbort) Check(Unprepare(context), engine);
                if (state == 3) return new Result(state, 0, Diagnostic(engine));
                if (state != 0) return new Result(state, 0, null);
                uint result = 0;
                Check(GetReturn(context, 3, &result, sizeof(uint)), engine);
                return new Result(state, result, null);
            }
        }
        finally
        {
            if (context != 0) DestroyContext(context);
            if (engine != 0) Destroy(engine);
        }
    }

    private static void Check(int status, nint engine)
    {
        if (status != 0) throw new InvalidOperationException($"Native reference status {status}: {Diagnostic(engine)}");
    }
    private static string Diagnostic(nint engine)
    {
        if (engine == 0 || GetDiagnostic(engine, out Text text) != 0) return "<unavailable>";
        return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(text.Data, checked((int)text.Length)));
    }

    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Create(nint callback, nint user, out nint engine);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Destroy(nint engine);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_diagnostic")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetDiagnostic(nint engine, out Text text);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_allocation_snapshot")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int AllocationSnapshot(nint engine, out AllocationStats stats);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_register_type")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RegisterType(nint engine, Text name, uint size, ulong flags);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_register_property")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RegisterProperty(nint engine, Text type, Text declaration, uint offset);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_register_function")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RegisterFunction(nint engine, uint kind, Text type, Text declaration, uint behaviour, ulong bindingId);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_call_argument")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int CallArgument(nint call, uint index, out int typeId, out uint flags, out nint address);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_call_abort")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int CallAbort(nint call);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_call_receiver")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int CallReceiver(nint call, out int typeId, out nint address);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_call_return")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int CallReturn(nint call, uint kind, void* value, uint size);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_compile")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Compile(nint engine, Text module, Section* sections, uint count);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_manual_gc")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int ManualGc(nint engine);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_collect")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Collect(nint engine);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_context_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int CreateContext(nint engine, out nint context);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_context_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int DestroyContext(nint context);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_unprepare")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Unprepare(nint context);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_prepare")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Prepare(nint context, Text module, Text declaration);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_set_argument")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int SetArgument(nint context, uint index, uint kind, void* value, uint size);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_execute")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Run(nint context, out int state);
    [LibraryImport("angelscript_net_reference", EntryPoint = "asnet_ref_get_return")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetReturn(nint context, uint kind, void* value, uint size);
}

public sealed class NativeAllocationTrackerTests
{
    [Xunit.Fact]
    public unsafe void StringShrinkRetainsRequestedCapacityUntilDestroyed()
    {
        var allocations = new AngelScript.Memory.NativeAllocationTracker();
        using var strings = new AngelScript.StandardLibrary.Utf8StringStorage(allocations);
        byte* slot = stackalloc byte[32];
        AngelScript.StandardLibrary.Utf8StringStorage.Initialize(slot, 32);
        strings.Resize(slot, 64);
        ulong retained = allocations.LiveBytes;
        Xunit.Assert.True(retained > 64);
        strings.Resize(slot, 1);
        Xunit.Assert.Equal(retained, allocations.LiveBytes);
        Xunit.Assert.Equal(0UL, allocations.TotalFreedBytes);
        strings.Destroy(slot);
        Xunit.Assert.Equal(0UL, allocations.LiveBytes);
        Xunit.Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Xunit.Fact]
    public void FailedArrayConstructionReleasesHeaderAndBackingBuffer()
    {
        var allocations = new AngelScript.Memory.NativeAllocationTracker();
        int created = 0, released = 0;
        var type = new AngelScript.StandardLibrary.VmArrayElementType(1,
            AngelScript.StandardLibrary.VmArrayElementKind.Object,
            Create: () => ++created == 1 ? (nint)1 : throw new InvalidOperationException("construction failed"),
            Assign: (_, _) => { }, Release: _ => ++released);
        Xunit.Assert.Throws<InvalidOperationException>(() =>
            new AngelScript.StandardLibrary.VmArrayStorage(type, 3, allocations));
        Xunit.Assert.Equal(1, released);
        Xunit.Assert.True(allocations.TotalAllocatedBytes > 0);
        Xunit.Assert.Equal(0UL, allocations.LiveBytes);
        Xunit.Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Xunit.Fact]
    public unsafe void ReplacingInactiveStackSegmentsAccountsForPhysicalFrees()
    {
        var allocations = new AngelScript.Memory.NativeAllocationTracker();
        using var stack = new AngelScript.Execution.VmStack(256 * 1024, allocations);
        Xunit.Assert.True(stack.TryReserve(-1, null, 0, 16000, out int first, out uint* frame));
        Xunit.Assert.True(stack.TryReserve(first, frame - 16000, 0, 3000, out _, out _));
        Xunit.Assert.Equal(192UL * 1024, allocations.LiveBytes);
        Xunit.Assert.True(stack.TryReserve(-1, null, 0, 40000, out _, out _));
        Xunit.Assert.Equal(192UL * 1024, allocations.TotalFreedBytes);
        Xunit.Assert.Equal(160016UL, allocations.LiveBytes);
        stack.Dispose();
        Xunit.Assert.Equal(0UL, allocations.LiveBytes);
        Xunit.Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Xunit.Fact]
    public unsafe void HeapReusesClearedBlocksAndAccountsForRetainedMemory()
    {
        var image = new AngelScript.Compilation.ImageType(1, 0, "Tiny", "", 0xau, 3,
            0, false, "", 0, [], [], [], [], [], [], [], [], [], false, false,
            0, [], [], null, 0, 0);
        var type = new AngelScript.Compilation.LinkedType(1, 0, image);
        using var heap = new AngelScript.Memory.VmHeap();
        using var other = new AngelScript.Memory.VmHeap();
        nint first = heap.AllocatePod(type);
        ((byte*)first)[0] = 123;
        ((byte*)first)[3] = 45; // DWORD padding is cleared too.
        Xunit.Assert.True(heap.BeginDestructor(first));
        ulong allocated = heap.Allocations.TotalAllocatedBytes;
        heap.FreePod(first);
        Xunit.Assert.Equal(0, heap.ActiveAllocations);
        Xunit.Assert.Equal(allocated, heap.Allocations.LiveBytes);
        Xunit.Assert.False(heap.Contains((nuint)first, 1));
        Xunit.Assert.Empty(heap.ScriptObjects());
        nint reused = heap.AllocatePod(type);
        Xunit.Assert.Equal(first, reused);
        Xunit.Assert.Equal(0, ((byte*)reused)[0]);
        Xunit.Assert.Equal(0, ((byte*)reused)[3]);
        Xunit.Assert.True(heap.BeginDestructor(reused));
        Xunit.Assert.Equal(allocated, heap.Allocations.TotalAllocatedBytes);
        Xunit.Assert.Equal(1, heap.ActiveAllocations);
        Xunit.Assert.Equal(0UL, other.Allocations.LiveBytes);
        heap.FreePod(reused);
        heap.Dispose();
        Xunit.Assert.Equal(0UL, heap.Allocations.LiveBytes);
        Xunit.Assert.Equal(allocated, heap.Allocations.TotalFreedBytes);
    }

    [Xunit.Fact]
    public void CachedCollectorObjectsAreNotTraversedAndMetadataIsReset()
    {
        var image = new AngelScript.Compilation.ImageType(1, 0, "Object", "", 0x200005u, 16,
            0, false, "", 0, [], [], [], [], [], [], [], [], [], false, false,
            0, [], [], null, 0, 0);
        var type = new AngelScript.Compilation.LinkedType(1, 0, image);
        using var heap = new AngelScript.Memory.VmHeap();
        nint first = heap.AllocateScriptObject(type, 0);
        Xunit.Assert.Single(heap.NewGcNodes);
        Xunit.Assert.True(heap.BeginDestructor(first));
        heap.DropReference(first);
        heap.ForgetCollectorReference(first);
        heap.DropReference(first);
        Xunit.Assert.Empty(heap.ScriptObjects());
        Xunit.Assert.Empty(heap.NewGcNodes);
        Xunit.Assert.False(heap.Contains((nuint)first, 1));
        nint reused = heap.AllocateScriptObject(type, 0);
        Xunit.Assert.Equal(first, reused);
        Xunit.Assert.True(heap.BeginDestructor(reused));
        Xunit.Assert.Equal(2, heap.ReferenceCount(reused));
        Xunit.Assert.Single(heap.NewGcNodes);
        heap.DropReference(reused);
        heap.ForgetCollectorReference(reused);
        heap.DropReference(reused);
        heap.Dispose();
        Xunit.Assert.Equal(heap.Allocations.TotalAllocatedBytes, heap.Allocations.TotalFreedBytes);
    }

    [Xunit.Fact]
    public void HeapBoundsEachCachedSizeClass()
    {
        var image = new AngelScript.Compilation.ImageType(1, 0, "Tiny", "", 0xau, 3,
            0, false, "", 0, [], [], [], [], [], [], [], [], [], false, false,
            0, [], [], null, 0, 0);
        var type = new AngelScript.Compilation.LinkedType(1, 0, image);
        using var heap = new AngelScript.Memory.VmHeap();
        var blocks = new nint[10];
        for (int i = 0; i < blocks.Length; ++i) blocks[i] = heap.AllocatePod(type);
        ulong blockSize = heap.Allocations.TotalAllocatedBytes / (ulong)blocks.Length;
        foreach (nint block in blocks) heap.FreePod(block);
        Xunit.Assert.Equal(0, heap.ActiveAllocations);
        Xunit.Assert.Equal(8 * blockSize, heap.Allocations.LiveBytes);
        Xunit.Assert.Equal(2 * blockSize, heap.Allocations.TotalFreedBytes);
        heap.Dispose();
        Xunit.Assert.Equal(0UL, heap.Allocations.LiveBytes);
        Xunit.Assert.Equal(heap.Allocations.TotalAllocatedBytes, heap.Allocations.TotalFreedBytes);
    }
    [Xunit.Fact]
    public void AutomaticSweepUsesThreeSweepStartsBeforePromotion()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        heap.RegisterGcNode(0, (nint)1);
        for (int sweep = 0; sweep < 3; ++sweep)
        {
            Xunit.Assert.True(heap.BeginAutomaticSweep());
            Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var node));
            Xunit.Assert.Equal((nint)1, node.Value);
            heap.CompleteAutomaticSweepNode(node, true, false);
            heap.EndAutomaticSweep();
            if (sweep < 2)
            {
                Xunit.Assert.Single(heap.NewGcNodes);
                Xunit.Assert.Empty(heap.OldGcNodes);
                Xunit.Assert.True(heap.BeginAutomaticSweep());
                Xunit.Assert.False(heap.TryGetAutomaticSweepNode(out _));
                heap.EndAutomaticSweep();
            }
        }
        Xunit.Assert.Empty(heap.NewGcNodes);
        Xunit.Assert.Single(heap.OldGcNodes);
    }

    [Xunit.Fact]
    public void AutomaticSweepTracksSwapRemovalAndReusedAddresses()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        for (int i = 1; i <= 12; ++i) heap.RegisterGcNode(0, (nint)i);
        Xunit.Assert.True(heap.BeginAutomaticSweep());
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var removed));
        heap.ForgetGcNode(removed.Value);
        heap.RegisterGcNode(0, removed.Value);
        Xunit.Assert.False(heap.IsGcNodeRegistered(removed));
        heap.CompleteAutomaticSweepNode(removed, false, true);
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var swapped));
        Xunit.Assert.Equal((nint)12, swapped.Value);
        heap.CompleteAutomaticSweepNode(swapped, true, false);
        int inspected = 2;
        while (heap.TryGetAutomaticSweepNode(out var node))
        {
            ++inspected;
            heap.CompleteAutomaticSweepNode(node, true, false);
        }
        Xunit.Assert.Equal(10, inspected);
        heap.EndAutomaticSweep();
        Xunit.Assert.Equal(12, heap.NewGcNodes.Count);
    }

    [Xunit.Fact]
    public void AutomaticSweepGuardsReentryAndRestartsAfterCollection()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        heap.RegisterGcNode(0, (nint)1);
        heap.RegisterGcNode(0, (nint)2);
        Xunit.Assert.True(heap.BeginAutomaticSweep());
        Xunit.Assert.False(heap.BeginAutomaticSweep());
        Xunit.Assert.False(heap.BeginCollection());
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var first));
        heap.RegisterGcNode(0, (nint)3);
        heap.ForgetGcNode(first.Value);
        heap.CompleteAutomaticSweepNode(first, false, true);
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var swapped));
        Xunit.Assert.Equal((nint)3, swapped.Value);
        heap.CompleteAutomaticSweepNode(swapped, true, false);
        Xunit.Assert.False(heap.TryGetAutomaticSweepNode(out _));
        heap.EndAutomaticSweep();
        Xunit.Assert.True(heap.BeginCollection());
        heap.PromoteGcNodes();
        heap.EndCollection();
        Xunit.Assert.False(heap.BeginAutomaticSweep());
        Xunit.Assert.Equal(2, heap.OldGcNodes.Count);
    }

    [Xunit.Fact]
    public void AutomaticSweepRestartsAfterCollectorOnlyResurrection()
    {
        using var heap = new AngelScript.Memory.VmHeap();
        heap.RegisterGcNode(0, (nint)1);
        heap.RegisterGcNode(0, (nint)2);
        Xunit.Assert.True(heap.BeginAutomaticSweep());
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var first));
        heap.CompleteAutomaticSweepNode(first, true, true);
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var second));
        heap.CompleteAutomaticSweepNode(second, true, false);
        heap.EndAutomaticSweep();
        Xunit.Assert.True(heap.BeginAutomaticSweep());
        Xunit.Assert.True(heap.TryGetAutomaticSweepNode(out var again));
        Xunit.Assert.Equal(first, again);
        heap.CompleteAutomaticSweepNode(again, true, false);
        heap.EndAutomaticSweep();
    }
}
