using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

// Minimal in-process wrapper over the test-only native reference oracle. This is
// the pinned upstream AngelScript VM; the benchmark project uses it solely as a
// native comparison baseline. Production execution never loads this DLL.
internal static unsafe partial class NativeAngelScript
{
    private const string Library = "angelscript_net_reference";
    private const int Dword = 3; // asnet_ref_kind.ASNET_REF_DWORD
    internal const int ObjectsValue = 350;
    private static nint engine;
    private static nint context;
    private static byte[] module = null!;
    private static readonly Dictionary<string, byte[]> declarations = new(StringComparer.Ordinal);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Text(byte* data, uint length) { internal readonly byte* Data = data; internal readonly uint Length = length; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Section(Text name, Text source) { internal readonly Text Name = name; internal readonly Text Source = source; }

    internal static void Initialize(bool registerHostCall)
    {
        module = "bench"u8.ToArray();
        Check(Create(registerHostCall ? (nint)(delegate* unmanaged[Cdecl]<void*, ulong, nint, byte*, uint, uint*, int>)&Callback : 0, 0, out engine));
        if (registerHostCall)
        {
            byte[] declaration = "int AddOne(int)"u8.ToArray();
            fixed (byte* text = declaration)
                Check(RegisterFunction(engine, 3, new Text(null, 0), new Text(text, (uint)declaration.Length), 0, 1));
        }
        byte[] source = System.Text.Encoding.UTF8.GetBytes(Workloads.AngelScript);
        fixed (byte* script = source)
        fixed (byte* name = module)
        fixed (byte* section = "bench"u8)
        {
            Section input = new(new Text(section, 5), new Text(script, (uint)source.Length));
            Check(Compile(engine, new Text(name, (uint)module.Length), &input, 1));
        }
        Check(CreateContext(engine, out context));
        foreach (string name in Workloads.Names)
            declarations[name] = System.Text.Encoding.UTF8.GetBytes("int " + name + "()");
    }

    internal static int Invoke(string name)
    {
        byte[] declaration = declarations[name];
        fixed (byte* moduleName = module)
        fixed (byte* declarationText = declaration)
        {
            Check(Prepare(context, new Text(moduleName, (uint)module.Length), new Text(declarationText, (uint)declaration.Length)));
            Check(Execute(context, out int state));
            if (state != 0) throw new InvalidOperationException($"Native execution state {state}.");
            int value = 0;
            Check(GetReturn(context, Dword, &value, sizeof(int)));
            return value;
        }
    }

    internal static void Dispose()
    {
        if (context != 0) { DestroyContext(context); context = 0; }
        if (engine != 0) { Destroy(engine); engine = 0; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Callback(void* user, ulong binding, nint call, byte* error, uint capacity, uint* errorLength)
    {
        int type = 0;
        uint flags = 0;
        void* address = null;
        if (CallArgument(call, 0, &type, &flags, &address) != 0 || address == null) return 1;
        int value = *(int*)address + 1;
        return CallReturn(call, Dword, &value, sizeof(int));
    }

    private static void Check(int status)
    {
        if (status != 0) throw new InvalidOperationException($"Native oracle status {status}.");
    }

    [LibraryImport(Library, EntryPoint = "asnet_ref_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Create(nint callback, nint user, out nint engine);
    [LibraryImport(Library, EntryPoint = "asnet_ref_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Destroy(nint engine);
    [LibraryImport(Library, EntryPoint = "asnet_ref_register_function")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int RegisterFunction(nint engine, uint kind, Text type, Text declaration, uint behaviour, ulong binding);
    [LibraryImport(Library, EntryPoint = "asnet_ref_compile")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Compile(nint engine, Text module, Section* sections, uint count);
    [LibraryImport(Library, EntryPoint = "asnet_ref_context_create")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int CreateContext(nint engine, out nint context);
    [LibraryImport(Library, EntryPoint = "asnet_ref_context_destroy")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int DestroyContext(nint context);
    [LibraryImport(Library, EntryPoint = "asnet_ref_prepare")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Prepare(nint context, Text module, Text declaration);
    [LibraryImport(Library, EntryPoint = "asnet_ref_execute")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int Execute(nint context, out int state);
    [LibraryImport(Library, EntryPoint = "asnet_ref_get_return")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int GetReturn(nint context, uint kind, void* destination, uint size);
    [LibraryImport(Library, EntryPoint = "asnet_ref_call_argument")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int CallArgument(nint call, uint index, int* type, uint* flags, void** address);
    [LibraryImport(Library, EntryPoint = "asnet_ref_call_return")]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    private static partial int CallReturn(nint call, uint kind, void* value, uint size);
}
