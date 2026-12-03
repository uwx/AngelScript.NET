using AngelScript.Execution;
using AngelScript.Memory;

namespace AngelScript.Tests;

public sealed unsafe class VmStackTests
{
    [Fact]
    public void SegmentAccountingTracksReuseAndDisposal()
    {
        var allocations = new NativeAllocationTracker();
        using var stack = new VmStack(160 * 1024, allocations);
        Assert.True(stack.TryReserve(-1, null, 0, 16000, out int first, out uint* frame));
        Assert.True(stack.TryReserve(first, frame - 16000, 0, 3000, out _, out _));
        ulong allocated = allocations.LiveBytes;
        Assert.True(allocated >= 64 * 1024);
        Assert.True(stack.TryReserve(first, frame - 16000, 0, 3000, out _, out _));
        Assert.Equal(allocated, allocations.LiveBytes);
        stack.Dispose();
        Assert.Equal(0UL, allocations.LiveBytes);
        Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Fact]
    public void GrowthPreservesCallerReferencesAndCopiesOnlyArguments()
    {
        using var stack = new VmStack(160 * 1024);
        Assert.True(stack.TryReserve(-1, null, 0, 16000, out int first, out uint* callerFrame));
        uint* callerLocal = callerFrame - 1;
        *callerLocal = 11;
        uint* arguments = callerFrame - 16000;
        *(nint*)arguments = (nint)callerLocal;
        Assert.True(stack.TryReserve(first, arguments, 2, 3000, out int second, out uint* calleeFrame));
        Assert.NotEqual(first, second);
        Assert.Equal((nint)callerLocal, *(nint*)calleeFrame);
        **(uint**)calleeFrame = 42;
        Assert.Equal(42u, *callerLocal);

        // Unwinding to the caller leaves the same inactive segment reusable.
        Assert.True(stack.TryReserve(first, arguments, 2, 3000, out int reused, out uint* reusedFrame));
        Assert.Equal(second, reused);
        Assert.Equal((nint)calleeFrame, (nint)reusedFrame);
        Assert.Equal(42u, *callerLocal);
    }

    [Fact]
    public void ExhaustionDoesNotDamageLiveFramesAndCapacityIsReusable()
    {
        using var stack = new VmStack(64 * 1024);
        Assert.True(stack.TryReserve(-1, null, 0, 100, out int segment, out uint* frame));
        frame[-1] = 123;
        Assert.False(stack.TryReserve(segment, frame - 100, 0, 20000, out _, out _));
        Assert.Equal(123u, frame[-1]);
        Assert.True(stack.TryReserve(segment, frame - 100, 0, 100, out int same, out _));
        Assert.Equal(segment, same);
        Assert.Equal(123u, frame[-1]);
    }

    [Fact]
    public void LargeUnalignedFrameFitsWhenAlignedCapacityIsAvailable()
    {
        using var stack = new VmStack(220_000);
        Assert.True(stack.TryReserve(-1, null, 0, 16000, out int first, out uint* frame));
        frame[-1] = 42;
        Assert.True(stack.TryReserve(first, frame - 16000, 0, 32769, out int second, out uint* callee));
        Assert.NotEqual(first, second);
        Assert.Equal((nuint)0, (nuint)callee & 15);
        Assert.Equal(42u, frame[-1]);
    }

    [Fact]
    public void MaximumMustBePositiveAndSubframeLimitIsEnforced()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new VmStack(0));
        using var stack = new VmStack(15);
        Assert.False(stack.TryReserve(-1, null, 0, 0, out _, out _));
    }
}
