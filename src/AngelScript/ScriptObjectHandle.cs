using AngelScript.Compilation;

namespace AngelScript;

// A lease owns both the native-layout object reference and all module storage
// needed to execute its eventual destructor.
internal sealed class HandleLease(
    ScriptEngine engine, LinkedImage image, LinkedFunction anchor, int[] imports,
    ImageDataType type, nint value, ScriptModule[] leases) : IDisposable
{
    internal ScriptEngine Engine { get; } = engine;
    internal LinkedImage Image { get; } = image;
    internal LinkedFunction Anchor { get; } = anchor;
    internal int[] Imports { get; } = imports;
    internal ImageDataType Type { get; } = type;
    internal nint Value { get; } = value;
    internal ScriptModule[] Leases { get; } = leases;
    private bool disposed;

    internal void EnsureAvailable()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Engine.EnsureAlive();
    }
    internal void MarkReleased() => disposed = true;


    public void Dispose()
    {
        if (disposed) return;
        Engine.ReleaseHandle(this);
    }
}

/// <summary>An owning reference to a script object or array. Dispose it on the engine's owning thread.</summary>
public sealed class ScriptObjectHandle : IDisposable
{
    internal ScriptObjectHandle(HandleLease lease) => Lease = lease;
    internal HandleLease Lease { get; }
    public void Dispose() => Lease.Dispose();
}
