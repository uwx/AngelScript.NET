using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using Microsoft.Win32.SafeHandles;

namespace AngelScript.NativeCompiler;

// Owns only the compiler. Compiled runtime images must not depend on this handle.
internal sealed unsafe class NativeCompilerSession : IDisposable
{
    private readonly CompilerHandle handle;
    internal ulong RegistrationFingerprint { get; private set; } = 14695981039346656037ul;

    internal NativeCompilerSession()
    {
        var owned = new CompilerHandle();
        byte* buffer = stackalloc byte[1024];
        NativeDiagnostic diagnostic = new(buffer, 1024);
        int status;
        nint compiler;
        try
        {
            status = NativeMethods.Create(out compiler, &diagnostic);
        }
        catch (DllNotFoundException exception)
        {
            owned.Dispose();
            throw new DllNotFoundException(
                "Unable to load angelscript_net. Build it with CMake from native/ and add its output directory to the native library search path.", exception);
        }
        catch
        {
            owned.Dispose();
            throw;
        }

        if (status != 0)
        {
            owned.Dispose();
            string message = DecodeDiagnostic(buffer, diagnostic);
            if (diagnostic.Length > diagnostic.Capacity)
                message += " (native diagnostic truncated during compiler creation)";
            throw new NativeCompilerFailure(status, message);
        }
        if (compiler == 0)
        {
            owned.Dispose();
            throw new InvalidOperationException("The native compiler returned an invalid handle.");
        }
        owned.Initialize(compiler);
        handle = owned;
    }

    internal void Register(ReadOnlySpan<byte> request)
    {
        Invoke(request, Operation.Register);
        ulong hash = RegistrationFingerprint;
        uint length = checked((uint)request.Length);
        unchecked
        {
            for (int i = 0; i != 4; ++i)
                hash = (hash ^ (byte)(length >> (8 * i))) * 1099511628211ul;
            foreach (byte value in request)
                hash = (hash ^ value) * 1099511628211ul;
        }
        RegistrationFingerprint = hash;
    }
    internal void Compile(ReadOnlySpan<byte> request) => Invoke(request, Operation.Compile);
    internal void DiscardModule(ReadOnlySpan<byte> utf8Name) => Invoke(utf8Name, Operation.Discard);

    internal ModuleImage ReadImage(ReadOnlySpan<byte> utf8ModuleName, Func<byte, ulong, bool> resolveSystemIdentity)
    {
        ArgumentNullException.ThrowIfNull(resolveSystemIdentity);
        byte* buffer = stackalloc byte[1024];
        NativeDiagnostic diagnostic = new(buffer, 1024);
        int status = NativeMethods.GetLayout(handle, out NativeLayout layout, &diagnostic);
        ThrowIfFailed(status, buffer, diagnostic);
        byte[] image = GetSnapshot(utf8ModuleName);
        var abi = new ImageAbi(layout.PointerWidth, layout.BooleanSize, layout.BooleanTrue,
            layout.ScriptObjectHeaderSize, ExpectedOptionsFingerprint(), RegistrationFingerprint, resolveSystemIdentity);
        return ImageReader.Read(image, abi);
    }

    private static ulong ExpectedOptionsFingerprint()
    {
        ulong hash = 14695981039346656037UL;
        static ulong Add(ulong hash, byte value) => unchecked((hash ^ value) * 1099511628211UL);
        foreach (byte value in "asnet-safe-pod-inout-jump-tables-v3"u8) hash = Add(hash, value);
        ReadOnlySpan<uint> keys = [9, 12, 2, 8, 1, 3];
        ReadOnlySpan<ulong> values = [0, 0, 1, 0, 0, 1];
        for (int n = 0; n < keys.Length; ++n)
        {
            for (int i = 0; i < 4; ++i) hash = Add(hash, (byte)(keys[n] >> (i * 8)));
            for (int i = 0; i < 8; ++i) hash = Add(hash, (byte)(values[n] >> (i * 8)));
        }
        return hash;
    }

    internal byte[] GetSnapshot(ReadOnlySpan<byte> utf8ModuleName)
    {
        byte* buffer = stackalloc byte[1024];
        NativeDiagnostic diagnostic = new(buffer, 1024);
        nint snapshot;
        byte* image;
        uint length;
        int status;
        fixed (byte* name = utf8ModuleName)
            status = NativeMethods.GetSnapshot(handle, name, checked((uint)utf8ModuleName.Length),
                out snapshot, out image, out length, &diagnostic);
        ThrowIfFailed(status, buffer, diagnostic);
        if (snapshot == 0)
            throw new InvalidOperationException("The native compiler returned an invalid snapshot handle.");
        try
        {
            if (image == null || length == 0)
                throw new InvalidOperationException("The native compiler returned invalid snapshot data.");
            return new ReadOnlySpan<byte>(image, checked((int)length)).ToArray();
        }
        finally
        {
            if (NativeMethods.FreeSnapshot(snapshot, null) != 0)
                throw new InvalidOperationException("Unable to free the native compiler snapshot.");
        }
    }

    private enum Operation { Register, Compile, Discard }

    private void Invoke(ReadOnlySpan<byte> request, Operation operation)
    {
        byte* buffer = stackalloc byte[1024];
        NativeDiagnostic diagnostic = new(buffer, 1024);
        int status;
        fixed (byte* data = request)
        {
            status = operation switch
            {
                Operation.Register => NativeMethods.Register(handle, data, checked((uint)request.Length), &diagnostic),
                Operation.Compile => NativeMethods.Compile(handle, data, checked((uint)request.Length), &diagnostic),
                Operation.Discard => NativeMethods.DiscardModule(handle, data, checked((uint)request.Length), &diagnostic),
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };
        }
        ThrowIfFailed(status, buffer, diagnostic);
    }

    private void ThrowIfFailed(int status, byte* buffer, NativeDiagnostic diagnostic)
    {

        if (status == 0) return;
        string message;
        if (diagnostic.Length <= diagnostic.Capacity)
        {
            message = DecodeDiagnostic(buffer, diagnostic);
        }
        else
        {
            byte[] full = new byte[checked((int)diagnostic.Length)];
            fixed (byte* data = full)
            {
                NativeDiagnostic retry = new(data, (uint)full.Length);
                int result = NativeMethods.ReadDiagnostic(handle, &retry);
                if (result != 0 || retry.Length != full.Length)
                    throw new InvalidOperationException("Unable to retrieve the native compiler diagnostic.");
            }
            message = Encoding.UTF8.GetString(full);
        }
        throw new NativeCompilerFailure(status, message, ReadMessages());
    }

    private NativeCompilerMessage[] ReadMessages()
    {
        if (NativeMethods.MessageCount(handle, out uint count) != 0 || count > int.MaxValue)
            throw new InvalidOperationException("Unable to retrieve native compiler diagnostics.");
        var result = new NativeCompilerMessage[(int)count];
        for (uint i = 0; i < count; ++i)
        {
            if (NativeMethods.MessageAt(handle, i, out var item) != 0)
                throw new InvalidOperationException("Unable to retrieve a native compiler diagnostic.");
            result[i] = new NativeCompilerMessage(
                Encoding.UTF8.GetString(new ReadOnlySpan<byte>(item.Section, checked((int)item.SectionLength))),
                item.Row, item.Column, item.Kind,
                Encoding.UTF8.GetString(new ReadOnlySpan<byte>(item.Message, checked((int)item.MessageLength))));
        }
        return result;
    }

    private static string DecodeDiagnostic(byte* buffer, NativeDiagnostic diagnostic) =>
        Encoding.UTF8.GetString(new ReadOnlySpan<byte>(buffer, checked((int)Math.Min(diagnostic.Length, diagnostic.Capacity))));

    public void Dispose() => handle.Dispose();
}

internal sealed class NativeCompilerFailure : ScriptCompilationException
{
    internal NativeCompilerFailure(int status, string message, NativeCompilerMessage[]? diagnostics = null)
        : base(message, (diagnostics ?? []).Select(d => new ScriptDiagnostic(d.Section, d.Row, d.Column,
            d.Kind switch { 0 => ScriptDiagnosticSeverity.Error, 1 => ScriptDiagnosticSeverity.Warning, _ => ScriptDiagnosticSeverity.Information }, d.Message)))
    {
        Status = status;
    }

    internal int Status { get; }
}

internal readonly record struct NativeCompilerMessage(string Section, int Row, int Column, int Kind, string Message);

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeMessageView
{
    internal byte* Section;
    internal uint SectionLength;
    internal byte* Message;
    internal uint MessageLength;
    internal int Row;
    internal int Column;
    internal int Kind;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NativeDiagnostic(byte* data, uint capacity)
{
    internal byte* Data = data;
    internal uint Capacity = capacity;
    internal uint Length = 0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct NativeLayout
{
    internal uint PointerWidth;
    internal uint BooleanSize;
    internal uint BooleanTrue;
    internal uint ScriptObjectHeaderSize;
}

internal sealed class CompilerHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    internal CompilerHandle() : base(ownsHandle: true) { }
    internal void Initialize(nint value) => SetHandle(value);
    protected override unsafe bool ReleaseHandle() => NativeMethods.Destroy(handle, null) == 0;
}

internal static unsafe partial class NativeMethods
{
    private const string Library = "angelscript_net";

    [LibraryImport(Library, EntryPoint = "asnet_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Create(out nint compiler, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_get_layout")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int GetLayout(CompilerHandle compiler, out NativeLayout layout, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_register")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Register(CompilerHandle compiler, byte* request, uint length, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_compile")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Compile(CompilerHandle compiler, byte* request, uint length, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_discard_module")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int DiscardModule(CompilerHandle compiler, byte* name, uint length, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_get_snapshot")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int GetSnapshot(CompilerHandle compiler, byte* name, uint length,
        out nint snapshot, out byte* image, out uint imageLength, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_free_snapshot")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int FreeSnapshot(nint snapshot, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_read_diagnostic")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int ReadDiagnostic(CompilerHandle compiler, NativeDiagnostic* diagnostic);

    [LibraryImport(Library, EntryPoint = "asnet_message_count")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int MessageCount(CompilerHandle compiler, out uint count);

    [LibraryImport(Library, EntryPoint = "asnet_message_at")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int MessageAt(CompilerHandle compiler, uint index, out NativeMessageView message);

    [LibraryImport(Library, EntryPoint = "asnet_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    internal static partial int Destroy(nint compiler, NativeDiagnostic* diagnostic);
}
