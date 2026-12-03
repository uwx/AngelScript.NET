namespace AngelScript;

/// <summary>An owning reference to a script function or delegate. A delegate retains its receiver.</summary>
public sealed class ScriptFunctionHandle : IDisposable
{
    internal ScriptFunctionHandle(HandleLease lease) => Lease = lease;
    internal HandleLease Lease { get; }
    public void Dispose() => Lease.Dispose();
}
