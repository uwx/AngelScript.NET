using AngelScript.Compilation;

namespace AngelScript.Execution;

internal sealed unsafe partial class VmMachine
{
    // Called on a dedicated prepared cleanup context in module exit order.
    internal void ReleaseGlobal(ImageGlobal global)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Volatile.Read(ref executing) != 0) throw new InvalidOperationException("The context is executing.");
        if (!prepared || State.FramePointer == null) throw new InvalidOperationException("The cleanup context is not prepared.");
        int id = global.Type.Id;
        if (id < 0 || (id & 0x1c000000) == 0) return;
        void* slot = (void*)State.Image.GetGlobalAddress(global.Id);
        nint value = VmState.Read<nint>(slot);
        if (value == 0) return;
        VmState.Write(slot, (nint)0);
        FreeOwnedValue(global.Type, value);
        DrainObjectReleases();
    }
}
