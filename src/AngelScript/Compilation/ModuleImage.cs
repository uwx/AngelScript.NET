namespace AngelScript.Compilation;

// Internal compiler boundary. IDs are native engine identities, not process pointers.
internal sealed record ImageAbi(uint PointerWidth, uint BoolSize, uint BoolTrue, uint ObjectHeaderSize,
    ulong OptionsFingerprint, ulong RegistrationFingerprint,
    Func<byte, ulong, bool> ResolveSystemIdentity);
internal readonly record struct ImageDataType(int Id, uint Flags);
internal readonly record struct ImagePattern(uint Kind, ImageDataType? Type);
internal readonly record struct ImageInterface(int TypeId, int VtableOffset);
internal sealed record ImageProperty(string Name, ImageDataType Type, int Offset, int CompositeOffset,
    uint AccessMask, bool CompositeIndirect, bool Private, bool Protected, bool Inherited);
internal sealed record ImageType(int Id, uint Category, string Name, string Namespace, ulong Flags, int Size,
    uint AccessMask, bool HasModule, string Module, int BaseType, ImageInterface[] Interfaces,
    ImageProperty[] Properties, int[] Methods, int[] Vtable, int[] Behaviours, int[] Factories,
    int[] Constructors, int[] ChildFuncdefs, ImageDataType[] Subtypes, bool AcceptValueSubtype,
    bool AcceptReferenceSubtype, int ListFactory, ImagePattern[] Pattern, (string Name, int Value)[] EnumValues,
    ImageDataType? Alias, int Funcdef, int ParentType);
internal sealed record ImageParameter(ImageDataType Type, uint Modifiers, string Name, string? Default);
internal readonly record struct ImageCleanup(int TypeId, int Operation, int Offset);
internal sealed record ImageSystem(byte Kind, ulong Id, int CallingConvention, int BaseOffset,
    bool ReturnInMemory, bool ReturnFloat, int ReturnSize, int ParameterSize, bool TakesObjectByValue,
    bool ReturnAutoHandle, int CompositeOffset, bool CompositeIndirect, bool[] ParameterAutoHandles,
    ImageCleanup[] Cleanup);
internal readonly record struct ImageRelocation(uint InstructionOffset, uint OperandOffset, byte Width, byte Kind, ulong Target);
internal readonly record struct ImageJumpTable(uint Position, uint Count);
internal sealed record ImageLocal(string Name, ImageDataType Type, int Offset, bool OnHeap, uint DeclaredAt);
internal readonly record struct ImageLifetime(uint Position, int Offset, uint Option);
internal readonly record struct ImageTryCatch(uint TryPosition, uint CatchPosition, uint StackSize);
internal sealed record ImageCode(uint VariableSpace, int StackNeeded, uint[] Words, ImageJumpTable[] JumpTables, ImageRelocation[] Relocations,
    ImageLocal[] Locals, ImageLifetime[] Lifetimes, ImageTryCatch[] TryCatch, string Section, int DeclaredAt,
    (int Position, int Line)[] Lines, (int Position, string Section)[] Sections);
internal sealed record ImageFunction(int Id, string Module, int ObjectType, uint Kind, int FuncdefType,
    string Name, string Namespace, string Declaration, ImageDataType ReturnType, uint ReturnFlags,
    ImageParameter[] Parameters, uint Traits, uint AccessMask, int ArgumentSpace, int ReturnSpace,
    bool HasThis, bool ReturnOnStack, bool DontCleanUpOnException, int VirtualSlot,
    ImageDataType[] Subtypes, ImagePattern[] Pattern, ImageSystem? System, string? ImportModule,
    int BoundFunction, ImageCode? Code);
internal sealed record ImageGlobal(uint Id, string Module, string Name, string Namespace, string Declaration,
    ImageDataType Type, int StackSize, int MemorySize, bool IsObject, uint AccessMask, int Order, int Initializer);
internal sealed record ModuleImage(ImageAbi Abi, string Module, uint[] RootGlobals, int[] RootFunctions,
    int[] RootImports, ImageType[] Types, ImageFunction[] Functions, ImageGlobal[] Globals, byte[][] Constants);
