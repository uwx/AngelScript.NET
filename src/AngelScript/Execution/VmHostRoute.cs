using AngelScript.StandardLibrary;

namespace AngelScript.Execution;

internal enum VmHostCleanupAction : byte { Free, DestroyString, Unsupported }

internal readonly record struct VmHostCleanup(int Offset, VmHostCleanupAction Action);

// The declaration-derived part of a system call: which implementation handles
// it, its receiver and argument words, and how by-value arguments are released.
// Built on first invocation and cached on the linked function.
internal sealed class VmHostRoute(byte kind, VmArrayOperations.Operation? arrayOperation, bool hasThis, uint words,
    int receiverSize, bool variadic, VmHostCleanup[] cleanup)
{
    internal readonly byte Kind = kind;
    internal readonly VmArrayOperations.Operation? ArrayOperation = arrayOperation;
    internal readonly bool HasThis = hasThis;
    internal readonly uint Words = words;
    // Declared size of the receiver type, or zero for global functions.
    internal readonly int ReceiverSize = receiverSize;
    internal readonly bool Variadic = variadic;
    internal readonly VmHostCleanup[] Cleanup = cleanup;
}
