using System.Buffers.Binary;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed class ImageReaderTests
{
    [Fact]
    public void ReadsCompilerImageAndItsExecutableMetadata()
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        Assert.Equal("image", image.Module);
        Assert.Single(image.RootGlobals);
        Assert.Contains(image.Functions, f => f.Declaration.Contains("sum", StringComparison.Ordinal) && f.Code is { Words.Length: > 0 });
        Assert.Contains(image.Globals, g => g.Name == "value");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(52)]
    [InlineData(56)]
    [InlineData(60)]
    [InlineData(64)]
    [InlineData(68)]
    [InlineData(76)]
    public void RejectsIncompatibleHeader(int offset)
    {
        var (bytes, abi) = Compile();
        bytes[offset] ^= 0x80;
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi));
    }

    [Fact]
    public void RejectsTruncationAndUnboundedTableCounts()
    {
        var (bytes, abi) = Compile();
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes.AsMemory(0, bytes.Length - 1), abi));
        // Module name starts at offset 84, followed by root-global count.
        int globalCount = 88 + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(84)));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(globalCount), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi));
    }

    [Fact]
    public void RejectsUnknownRootAndTrailingData()
    {
        var (bytes, abi) = Compile();
        int globalCount = 88 + checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(84)));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(globalCount + 4), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi));
        var (valid, expected) = Compile();
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(valid.Concat(new byte[] { 0 }).ToArray(), expected));
    }

    [Fact]
    public void RejectsEmptyScriptBytecode()
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var empty = function with { Code = function.Code! with { Words = [] } };
        var functions = image.Functions.Select(f => f.Id == function.Id ? empty : f).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = functions }));
        Assert.Contains("empty script bytecode", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsReachableFallthroughPastBytecode(bool conditionalBranch)
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var code = function.Code!;
        uint ret = (uint)VmOpcode.RET | ((uint)function.ArgumentSpace << 16);
        var clean = code with { JumpTables = [], Relocations = [], Locals = [], Lifetimes = [],
            TryCatch = [], Lines = [], Sections = [] };
        ModuleImage WithWords(uint[] words)
        {
            var changed = function with { Code = clean with { Words = words } };
            return image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray() };
        }

        // The trailing instruction is harmless when no execution path reaches it.
        ImageValidation.Validate(WithWords([ret, (uint)VmOpcode.SUSPEND]));
        uint[] invalid = conditionalBranch
            ? [(uint)VmOpcode.JZ, unchecked((uint)-2)]
            : [(uint)VmOpcode.SUSPEND];
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(WithWords(invalid)));
        Assert.Contains("reachable fallthrough past bytecode", error.Message);
        Assert.Contains("sum", error.Message);
    }

    [Fact]
    public void RejectsCatchHandlerFallthroughPastBytecode()
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        uint ret = (uint)VmOpcode.RET | ((uint)function.ArgumentSpace << 16);
        var code = function.Code! with
        {
            Words = [(uint)VmOpcode.SUSPEND, ret, (uint)VmOpcode.SUSPEND],
            JumpTables = [], Relocations = [], Locals = [], Lifetimes = [], Lines = [], Sections = [],
            TryCatch = [new ImageTryCatch(0, 2, 0)]
        };
        var changed = function with { Code = code };
        var invalid = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("reachable fallthrough past bytecode", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsCompositeMetadataOnScriptObjectProperties(bool indirect)
    {
        using var compiler = new NativeCompilerSession();
        using var request = new MemoryStream();
        using (var writer = new BinaryWriter(request, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "composite"); writer.Write(1u); Text(writer, "test");
            Text(writer, "class Node { int value; } int run() { Node n; return n.value; }");
        }
        compiler.Compile(request.ToArray());
        var image = compiler.ReadImage("composite"u8, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
        var type = Assert.Single(image.Types, t => t.Name == "Node");
        var property = Assert.Single(type.Properties);
        var changed = type with { Properties = [property with { CompositeOffset = indirect ? 0 : 1, CompositeIndirect = indirect }] };
        var invalid = image with { Types = image.Types.Select(t => t.Id == type.Id ? changed : t).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("Node.value", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsMalformedObjectLifetimeScopes(bool reversed)
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var code = function.Code!;
        ImageLifetime[] lifetimes = reversed
            ? [new(2, 0, 2), new(1, 0, 3)]
            : [new(1, 0, 3)];
        var changed = function with { Code = code with { Lifetimes = lifetimes } };
        var functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = functions }));
        Assert.Contains("invalid object lifetime", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsOutOfOrderSourceMaps(bool lineMap)
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var code = function.Code!;
        Assert.True(code.Words.Length >= 2);
        var changed = lineMap
            ? code with { Lines = [(2, 10), (1, 20)] }
            : code with { Sections = [(2, "second"), (1, "first")] };
        var functions = image.Functions.Select(f => f.Id == function.Id ? f with { Code = changed } : f).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = functions }));
        Assert.Contains(lineMap ? "invalid line map" : "invalid section map", error.Message);
    }

    [Fact]
    public void RejectsDuplicateAndWrongKindRoots()
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        uint global = Assert.Single(image.RootGlobals);
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootGlobals = [global, global] }));
        var missingOrder = image.Globals.Select(g => g.Id == global ? g with { Order = 1 } : g).ToArray();
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = missingOrder }));
        int function = Assert.Single(image.RootFunctions);
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootFunctions = [function, function] }));
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootImports = [function] }));
        var changed = image.Globals.Select(g => g.Id == global ? g with { Module = "other" } : g).ToArray();
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = changed }));
        var invalidInitializer = image.Globals.Select(g => g.Id == global ? g with { Initializer = function } : g).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = invalidInitializer }));
        Assert.Contains("invalid global initializer", error.Message);
        var invalidLayout = image.Globals.Select(g => g.Id == global ? g with { MemorySize = 0 } : g).ToArray();
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = invalidLayout }));
        Assert.Contains("invalid primitive global layout", error.Message);
        var invalidType = image.Globals.Select(g => g.Id == global ? g with { Type = new ImageDataType(0, 0) } : g).ToArray();
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = invalidType }));
        Assert.Contains("invalid global datatype", error.Message);
        var invalidFunctions = image.Functions.Select(f => f.Id == function ? f with { ArgumentSpace = 0 } : f).ToArray();
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = invalidFunctions }));
        Assert.Contains("invalid function call layout", error.Message);
        invalidFunctions = image.Functions.Select(f => f.Id == function ? f with { ReturnOnStack = true } : f).ToArray();
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = invalidFunctions }));
        Assert.Contains("invalid function call layout", error.Message);
        var originalFunction = Assert.Single(image.Functions, f => f.Id == function);
        var parameter = Assert.Single(originalFunction.Parameters) with { Type = new ImageDataType(0, 0) };
        invalidFunctions = image.Functions.Select(f => f.Id == function ? f with { Parameters = [parameter], ArgumentSpace = 0 } : f).ToArray();
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = invalidFunctions }));
        Assert.Contains("invalid parameter metadata", error.Message);
    }

    [Fact]
    public void RejectsUnknownOpcodeAndBranchIntoOperand()
    {
        var (bytes, abi) = Compile();
        var code = Assert.Single(ImageReader.Read(bytes, abi).Functions, f => f.Name == "sum").Code!;
        byte[] raw = new byte[code.Words.Length * 4];
        for (int i = 0; i < code.Words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4), code.Words[i]);
        int start = bytes.AsSpan().IndexOf(raw);
        Assert.True(start >= 0);
        foreach (byte invalid in new byte[] { 201, 250, 251, 252, 253, 254, 255 })
        {
            var invalidOpcode = (byte[])bytes.Clone();
            invalidOpcode[start] = invalid;
            var invalidError = Assert.Throws<InvalidDataException>(() => ImageReader.Read(invalidOpcode, abi));
            Assert.Contains("sum", invalidError.Message);
            Assert.Contains("DWORD", invalidError.Message);
            Assert.Contains("unknown or obsolete opcode", invalidError.Message);
        }
        int ret = -1;
        for (int p = 0; p < code.Words.Length;)
        {
            if ((VmOpcode)(byte)code.Words[p] == VmOpcode.RET) { ret = p; break; }
            Assert.True(VmOpcodeMetadata.TryGet((byte)code.Words[p], out var info));
            p += info.Size;
        }
        Assert.True(ret >= 0);
        var invalidReturn = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(invalidReturn.AsSpan(start + ret * 4 + 2), ushort.MaxValue);
        var returnError = Assert.Throws<InvalidDataException>(() => ImageReader.Read(invalidReturn, abi));
        Assert.Contains("invalid return argument cleanup", returnError.Message);

        int branch = -1;
        for (int p = 0; p < code.Words.Length;)
        {
            var op = (VmOpcode)(byte)code.Words[p];
            if (op is VmOpcode.JMP or VmOpcode.JZ or VmOpcode.JNZ or VmOpcode.JS or VmOpcode.JNS or VmOpcode.JP or VmOpcode.JNP or VmOpcode.JLowZ or VmOpcode.JLowNZ) { branch = p; break; }
            Assert.True(VmOpcodeMetadata.TryGet((byte)op, out var info));
            p += info.Size;
        }
        Assert.True(branch >= 0);
        // A displacement of -1 targets the branch's own operand.
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(start + (branch + 1) * 4), -1);
        var error = Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi));
        Assert.Contains("branch target", error.Message);
    }

    [Theory]
    [InlineData("AllocMem")]
    [InlineData("SetListSize")]
    [InlineData("SetListType")]
    [InlineData("PshListElmnt")]
    public void RejectsListPointerOperandCrossingFrameBoundary(string opcodeName)
    {
        var opcode = Enum.Parse<VmOpcode>(opcodeName);
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var code = function.Code!;
        Assert.True(code.VariableSpace >= 1);
        Assert.True(VmOpcodeMetadata.TryGet((byte)opcode, out var info));
        var words = new uint[info.Size + 1];
        // Offset 1 addresses only one local DWORD, but these instructions use a pointer.
        words[0] = (uint)opcode | (1u << 16);
        words[info.Size] = (uint)VmOpcode.RET | ((uint)function.ArgumentSpace << 16);
        var changed = function with { Code = code with { Words = words, JumpTables = [], Relocations = [],
            Locals = [], Lifetimes = [], TryCatch = [], Lines = [], Sections = [] } };
        var functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray();
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Functions = functions }));
        Assert.Contains("wide variable operand outside frame", error.Message);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(65535u)]
    public void RejectsCopyWidthInconsistentWithRelocatedType(uint width)
    {
        var (bytes, abi) = Compile();
        var image = ImageReader.Read(bytes, abi);
        var function = Assert.Single(image.Functions, f => f.Name == "sum");
        var code = function.Code!;
        uint ret = (uint)VmOpcode.RET | ((uint)function.ArgumentSpace << 16);
        ModuleImage WithWidth(uint count)
        {
            var changed = function with { Code = code with
            {
                Words = [(uint)VmOpcode.COPY | (count << 16), 0, ret],
                Relocations = [new ImageRelocation(0, 1, 1, 0, 4)], // int32
                JumpTables = [], Locals = [], Lifetimes = [], TryCatch = [], Lines = [], Sections = []
            } };
            return image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changed : f).ToArray() };
        }

        ImageValidation.Validate(WithWidth(1));
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(WithWidth(width)));
        Assert.Contains("invalid relocation target or width", error.Message);
        Assert.Contains("sum", error.Message);
    }

    [Fact]
    public void RejectsInvalidStackAndRelocationTargets()
    {
        var (bytes, abi) = Compile();
        var code = Assert.Single(ImageReader.Read(bytes, abi).Functions, f => f.Name == "sum").Code!;
        byte[] raw = new byte[code.Words.Length * 4];
        for (int i = 0; i < code.Words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4), code.Words[i]);
        int start = bytes.AsSpan().IndexOf(raw);
        Assert.True(start >= 12);
        var badStack = (byte[])bytes.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badStack.AsSpan(start - 8), -1);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(badStack, abi));
        Assert.True(code.VariableSpace > 0);
        BinaryPrimitives.WriteInt32LittleEndian(badStack.AsSpan(start - 8), 0);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(badStack, abi));
        int variableInstruction = -1;
        for (int p = 0; p < code.Words.Length;)
        {
            Assert.True(VmOpcodeMetadata.TryGet((byte)code.Words[p], out var info));
            if (info.Format is VmOperandFormat.rW_ARG or VmOperandFormat.wW_ARG)
            {
                variableInstruction = p;
                break;
            }
            p += info.Size;
        }
        Assert.True(variableInstruction >= 0);
        var badOffset = (byte[])bytes.Clone();
        int operand = start + variableInstruction * 4 + 2;
        BinaryPrimitives.WriteInt16LittleEndian(badOffset.AsSpan(operand), short.MaxValue);
        var offsetError = Assert.Throws<InvalidDataException>(() => ImageReader.Read(badOffset, abi));
        Assert.Contains("variable offset outside frame", offsetError.Message);
        var image = ImageReader.Read(bytes, abi);
        var sum = Assert.Single(image.Functions, f => f.Name == "sum");
        Assert.True(sum.ArgumentSpace > 0);
        var badEnd = (byte[])bytes.Clone();
        BinaryPrimitives.WriteInt16LittleEndian(badEnd.AsSpan(operand), checked((short)-sum.ArgumentSpace));
        var endError = Assert.Throws<InvalidDataException>(() => ImageReader.Read(badEnd, abi));
        Assert.Contains("variable offset outside frame", endError.Message);
        var globalRelocation = Assert.Single(code.Relocations, r => r.Kind == 2);
        uint[] invalidWords = (uint[])code.Words.Clone();
        int globalPc = checked((int)globalRelocation.InstructionOffset);
        invalidWords[globalPc] = (invalidWords[globalPc] & 0xffffff00u) | (byte)VmOpcode.PshGPtr;
        var invalidFunction = sum with { Code = code with { Words = invalidWords } };
        var invalidImage = image with { Functions = image.Functions.Select(f => f.Id == sum.Id ? invalidFunction : f).ToArray() };
        var widthError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid relocation target or width", widthError.Message);
        Assert.NotEmpty(code.Relocations);
        int relocations = start + raw.Length + 4 + code.JumpTables.Length * 8;
        Assert.Equal((uint)code.Relocations.Length, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(relocations)));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(relocations + 4 + 10), ulong.MaxValue);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi));
    }

    [Fact]
    public void ReadsStringConstantsAndRequiresResolvedSystemIdentities()
    {
        using var session = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); writer.Write(6u); writer.Write(0ul); writer.Write(0ul);
            Text(writer, ""); Text(writer, "");
        }
        byte[] request = registration.ToArray();
        session.Register(request);
        using var compilation = new MemoryStream();
        using (var writer = new BinaryWriter(compilation, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "strings"); writer.Write(1u); Text(writer, "test");
            Text(writer, "string value = \"é\"; uint size() { return value.length(); }");
        }
        session.Compile(compilation.ToArray());
        byte[] bytes = session.GetSnapshot("strings"u8);
        ulong hash = 14695981039346656037ul;
        void Add(byte b) { hash = unchecked((hash ^ b) * 1099511628211ul); }
        for (int i = 0; i < 4; i++) Add((byte)((uint)request.Length >> (i * 8)));
        foreach (byte b in request) Add(b);
        var abi = new ImageAbi((uint)IntPtr.Size, 1, 1, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(64)),
            OptionsFingerprint(), hash, static (kind, id) => kind is >= 1 and <= 3 && id != 0);
        var image = ImageReader.Read(bytes, abi);
        Assert.Contains(image.Constants, c => c.SequenceEqual(Encoding.UTF8.GetBytes("é")));
        Assert.Contains(image.Functions, f => f.System != null);
        Assert.Throws<InvalidDataException>(() => ImageReader.Read(bytes, abi with { ResolveSystemIdentity = static (_, _) => false }));
    }

    [Fact]
    public void ObjectAndHandleGlobalsRequireCorrectStorageShape()
    {
        using var session = new NativeCompilerSession();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "globals"); writer.Write(1u); Text(writer, "test");
            Text(writer, "class Box { int value; } Box object; Box@ handle; enum E { A } E number;");
        }
        session.Compile(stream.ToArray());
        var image = session.ReadImage("globals"u8, static (_, _) => true);
        foreach (var global in image.Globals)
        {
            var changed = global with { IsObject = !global.IsObject };
            var globals = image.Globals.Select(g => g.Id == global.Id ? changed : g).ToArray();
            var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = globals }));
            Assert.Contains("global layout", error.Message);
            if ((global.Type.Flags & 4) != 0)
            {
                changed = global with { Type = global.Type with { Flags = global.Type.Flags & ~4u } };
                globals = image.Globals.Select(g => g.Id == global.Id ? changed : g).ToArray();
                error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { Globals = globals }));
                Assert.Contains("inconsistent datatype handle modifiers", error.Message);
            }
        }
    }

    [Fact]
    public void ReadsSharedTypesImportsAndTemplateMetadata()
    {
        using var session = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); writer.Write(6u); writer.Write(0ul); writer.Write(0ul);
            Text(writer, ""); Text(writer, "");
        }
        session.Register(registration.ToArray());
        void CompileModule(string module, string source)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(1u); Text(writer, module); writer.Write(1u); Text(writer, "test"); Text(writer, source);
            }
            session.Compile(stream.ToArray());
        }
        CompileModule("provider", "shared interface I { int value(); int other(); } shared class Base : I { int n; int value() { return n; } int other() { return n+1; } } int supplied(int x) { return x; }");
        CompileModule("consumer", "import int supplied(int) from 'provider'; shared interface I { int value(); int other(); } shared class Base : I { int n; int value() { return n; } int other() { return n+1; } } class Derived : Base { int value() { return n+1; } } int run() { Derived d; I@ i=d; array<int> a={3,1,2}; a.sortAsc(); return supplied(i.value()+a[0]); }");
        byte[] bytes = session.GetSnapshot("consumer"u8);
        var abi = new ImageAbi((uint)IntPtr.Size, 1, 1, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(64)),
            OptionsFingerprint(), session.RegistrationFingerprint, static (kind, id) => kind is >= 1 and <= 3 && id != 0);
        var image = ImageReader.Read(bytes, abi);
        var baseType = Assert.Single(image.Types, t => t.Name == "Base");
        var derivedType = Assert.Single(image.Types, t => t.Name == "Derived");
        var interfaceType = Assert.Single(image.Types, t => t.Name == "I");
        Assert.Equal(baseType.Id, derivedType.BaseType);
        Assert.Contains(baseType.Interfaces, i => i.TypeId == interfaceType.Id);
        Assert.Contains(image.Types, t => t.Name == "array");
        var invalidPatternType = baseType with { Pattern = [new ImagePattern(4, null)] };
        var invalidPatternImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidPatternType : t).ToArray() };
        var patternError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidPatternImage));
        Assert.Contains("invalid list pattern", patternError.Message);
        var import = Assert.Single(image.RootImports);
        Assert.Contains(image.Functions, f => f.Id == import && f.ImportModule == "provider");
        var missingImport = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(image with { RootImports = [] }));
        Assert.Contains("missing root import", missingImport.Message);
        var importedFunction = Assert.Single(image.Functions, f => f.Id == import);
        var invalidImport = importedFunction with { Id = 0x20000000 };
        var invalidIdentity = image with { Functions = [invalidImport, .. image.Functions.Where(f => f.Id != import)], RootImports = [invalidImport.Id] };
        var importError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidIdentity));
        Assert.Contains("invalid function identity", importError.Message);
        var field = Assert.Single(baseType.Properties, p => p.Name == "n");
        var invalidField = field with { Offset = baseType.Size };
        var invalidType = baseType with { Properties = new[] { invalidField } };
        var invalidImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidType : t).ToArray() };
        Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        invalidType = baseType with { Category = 0 };
        invalidImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidType : t).ToArray() };
        var categoryError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid type category", categoryError.Message);
        invalidType = baseType with { Id = 4 };
        invalidImage = image with { Types = [.. image.Types, invalidType] };
        var identityError = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid type identity", identityError.Message);
        var invalidInterface = Assert.Single(baseType.Interfaces) with { VtableOffset = baseType.Vtable.Length + 1 };
        invalidType = baseType with { Interfaces = [invalidInterface] };
        invalidImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidType : t).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid interface vtable offset", error.Message);
        invalidInterface = Assert.Single(baseType.Interfaces) with { VtableOffset = baseType.Vtable.Length - 1 };
        invalidType = baseType with { Interfaces = [invalidInterface] };
        invalidImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidType : t).ToArray() };
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("invalid interface vtable offset", error.Message);
        invalidType = baseType with { BaseType = derivedType.Id };
        invalidImage = image with { Types = image.Types.Select(t => t.Id == baseType.Id ? invalidType : t).ToArray() };
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalidImage));
        Assert.Contains("cyclic type inheritance", error.Message);
    }

    [Fact]
    public void ReadsAndValidatesNativeJumpTables()
    {
        using var session = new NativeCompilerSession();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "switches"); writer.Write(1u); Text(writer, "test");
            Text(writer, "int choose(int n) { switch(n) { case 0: return 10; case 1: return 11; case 2: return 12; case 3: return 13; default: return -1; } }");
        }
        session.Compile(stream.ToArray());
        byte[] imageBytes = session.GetSnapshot("switches"u8);
        var abi = new ImageAbi((uint)IntPtr.Size, 1, 1, BinaryPrimitives.ReadUInt32LittleEndian(imageBytes.AsSpan(64)),
            OptionsFingerprint(), session.RegistrationFingerprint, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
        var image = ImageReader.Read(imageBytes, abi);
        var code = Assert.Single(image.Functions, f => f.Name == "choose").Code!;
        int jump = -1;
        for (int p = 0; p < code.Words.Length;)
        {
            if ((VmOpcode)(byte)code.Words[p] == VmOpcode.JMPP) { jump = p; break; }
            Assert.True(VmOpcodeMetadata.TryGet((byte)code.Words[p], out var info));
            p += info.Size;
        }
        Assert.True(jump >= 0);
        byte[] raw = new byte[code.Words.Length * 4];
        for (int i = 0; i < code.Words.Length; ++i)
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(i * 4), code.Words[i]);
        int start = imageBytes.AsSpan().IndexOf(raw);
        Assert.True(start >= 0);
        var table = Assert.Single(code.JumpTables);
        Assert.Equal((uint)jump, table.Position);
        Assert.True(table.Count >= 2);
        imageBytes[start + (jump + 3) * 4] = (byte)VmOpcode.CALL;
        var error = Assert.Throws<InvalidDataException>(() => ImageReader.Read(imageBytes, abi));
        Assert.Contains("invalid jump table", error.Message);
    }

    [Fact]
    public void DelegateMethodPointersRemainValidImageTargets()
    {
        using var session = new NativeCompilerSession();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "delegates"); writer.Write(1u); Text(writer, "test");
            Text(writer, "funcdef int Op(); class C { int f() { return 3; } } int run() { C c; Op@ d=Op(c.f); return d(); }");
        }
        session.Compile(stream.ToArray());
        var image = session.ReadImage("delegates"u8, static (kind, id) => kind == 2 && id is >= 1 and <= 18);
        Assert.Contains(image.Functions, f => f.Code is { } code && code.Relocations.Any(r =>
            r.Kind == 1 && (VmOpcode)(byte)code.Words[r.InstructionOffset] == VmOpcode.FuncPtr));
    }

    private static (byte[], ImageAbi) Compile()
    {
        using var session = new NativeCompilerSession();
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, "image"); writer.Write(1u); Text(writer, "test");
            Text(writer, "int value = 2; int sum(int n) { int r = value; for (int i = 0; i < n; ++i) r += i; return r; }");
        }
        session.Compile(stream.ToArray());
        byte[] image = session.GetSnapshot("image"u8);
        uint objectHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(64));
        return (image, new ImageAbi((uint)IntPtr.Size, 1, 1, objectHeaderSize, OptionsFingerprint(), 14695981039346656037ul, static (kind, id) => kind == 2 && id is >= 1 and <= 18));
    }
    private static ulong OptionsFingerprint()
    {
        ulong hash = 14695981039346656037ul;
        void Add(byte b) { hash = unchecked((hash ^ b) * 1099511628211ul); }
        foreach (byte b in "asnet-safe-pod-inout-jump-tables-v3"u8) Add(b);
        foreach (var (key, value) in new (uint, ulong)[] { (9, 0), (12, 0), (2, 1), (8, 0), (1, 0), (3, 1) })
        {
            for (int i = 0; i < 4; i++) Add((byte)(key >> (i * 8)));
            for (int i = 0; i < 8; i++) Add((byte)(value >> (i * 8)));
        }
        return hash;
    }
    private static void Text(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value); writer.Write((uint)bytes.Length); writer.Write(bytes);
    }
}
