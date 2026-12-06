using AngelScript.Execution;

namespace AngelScript;

/// <summary>A stack-only view of a managed host invocation.</summary>
public unsafe ref struct HostCall
{
    // Refers to the dispatcher's call record instead of copying it per call.
    private ref VmHostCall call;
    internal HostCall(ref VmHostCall call) => this.call = ref call;
    public object? Target => ((HostBindingTarget)call.Target!).Target;
    public T GetArgument<T>(int index) where T : unmanaged => call.GetArgument<T>(index);
    public ref T GetArgumentReference<T>(int index) where T : unmanaged => ref call.GetArgumentReference<T>(index);
    public ref T GetReceiver<T>() where T : unmanaged => ref call.GetReceiver<T>();
    public void SetReturnValue<T>(in T value) where T : unmanaged => call.SetReturnValue(in value);
    public void SetReturnReference<T>(ref T value) where T : unmanaged => call.SetReturnReference(ref value);
    public string GetStringArgument(int index) => call.GetStringArgument(index);
    public void SetStringReturn(string value) => call.SetStringReturn(value);
}

internal sealed unsafe class HostBindingTarget(delegate* managed<ref HostCall, void> invoke, object? target)
{
    internal readonly delegate* managed<ref HostCall, void> Invoke = invoke;
    internal readonly object? Target = target;
    internal static void Dispatch(ref VmHostCall call)
    {
        var target = (HostBindingTarget)call.Target!;
        var view = new HostCall(ref call);
        target.Invoke(ref view);
    }
}
