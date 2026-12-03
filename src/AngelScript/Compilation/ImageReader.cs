using System.Buffers.Binary;
using System.Text;

namespace AngelScript.Compilation;

internal static class ImageReader
{
    private const string Revision = "c81df254037524b18cd41a57805cfec76acd05bf";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal static ModuleImage Read(ReadOnlyMemory<byte> bytes, ImageAbi expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var r = new Reader(bytes);
        if (!BitConverter.IsLittleEndian || !r.Bytes(4).Span.SequenceEqual("ASNM"u8) || r.U32() != 1 || r.U32() != 23800 || Encoding.ASCII.GetString(r.Bytes(40).Span) != Revision)
            throw Invalid("incompatible snapshot header");
        uint ptr = r.U32(), boolSize = r.U32(), boolTrue = r.U32(), objectSize = r.U32();
        ulong options = r.U64(), registration = r.U64();
        if (ptr != IntPtr.Size || ptr != expected.PointerWidth || ptr != 8 || boolSize is not (1 or 2 or 4) || boolTrue == 0 || (boolSize == 1 && boolTrue > byte.MaxValue) || (boolSize == 2 && boolTrue > ushort.MaxValue) || objectSize == 0 || boolSize != expected.BoolSize || boolTrue != expected.BoolTrue || objectSize != expected.ObjectHeaderSize || options != expected.OptionsFingerprint || registration != expected.RegistrationFingerprint)
            throw Invalid("incompatible compiler ABI or fingerprints");
        string module = r.Text();
        uint[] rootGlobals = r.Array(x => x.U32());
        int[] rootFunctions = r.Array(x => x.I32());
        int[] rootImports = r.Array(x => x.I32());
        ImageType[] types = r.Records(ReadType);
        ImageFunction[] functions = r.Records(ReadFunction);
        ImageGlobal[] globals = r.Records(ReadGlobal);
        byte[][] constants = r.Array(x => x.Blob().ToArray());
        r.End();
        var result = new ModuleImage(expected, module, rootGlobals, rootFunctions, rootImports, types, functions, globals, constants);
        ImageValidation.Validate(result);
        return result;
    }

    private static ImageType ReadType(Reader r)
    {
        int id = r.I32(); uint category = r.U32(); string name = r.Text(), ns = r.Text(); ulong flags = r.U64();
        int size = r.I32(); uint access = r.U32(); bool hasModule = r.Bool(); string module = r.Text();
        int baseType = -1, listFactory = -1, funcdef = -1, parent = -1;
        ImageInterface[] interfaces = []; ImageProperty[] properties = []; int[] methods = [], vtable = [], behaviours = [], factories = [], constructors = [], children = [];
        ImageDataType[] subtypes = []; ImagePattern[] pattern = []; (string, int)[] values = []; ImageDataType? alias = null;
        bool acceptValue = false, acceptReference = false;
        switch (category)
        {
            case 1:
                baseType = r.I32(); interfaces = r.Array(x => new ImageInterface(x.I32(), x.I32()));
                properties = r.Array(x => new ImageProperty(x.Text(), x.Type(), x.I32(), x.I32(), x.U32(), x.Bool(), x.Bool(), x.Bool(), x.Bool()));
                methods = r.Ints(); vtable = r.Ints(); behaviours = new int[16]; for (int i = 0; i < behaviours.Length; i++) behaviours[i] = r.I32();
                factories = r.Ints(); constructors = r.Ints(); children = r.Ints(); subtypes = r.Array(x => x.Type());
                acceptValue = r.Bool(); acceptReference = r.Bool(); listFactory = r.I32(); pattern = r.Pattern(); break;
            case 2: values = r.Array(x => (x.Text(), x.I32())); break;
            case 3: alias = r.Type(); break;
            case 4: funcdef = r.I32(); parent = r.I32(); break;
            case 5: break;
            default: throw Invalid("unknown type category");
        }
        return new(id, category, name, ns, flags, size, access, hasModule, module, baseType, interfaces, properties, methods, vtable, behaviours, factories, constructors, children, subtypes, acceptValue, acceptReference, listFactory, pattern, values, alias, funcdef, parent);
    }

    private static ImageFunction ReadFunction(Reader r)
    {
        int id = r.I32(); string module = r.Text(); int objectType = r.I32(); uint kind = r.U32(); int funcdef = r.I32();
        string name = r.Text(), ns = r.Text(), declaration = r.Text(); ImageDataType result = r.Type(); uint returnFlags = r.U32();
        ImageParameter[] parameters = r.Array(x => { var type = x.Type(); uint modifiers = x.U32(); string n = x.Text(); return new ImageParameter(type, modifiers, n, x.Bool() ? x.Text() : null); });
        uint traits = r.U32(), access = r.U32(); int arguments = r.I32(), returns = r.I32();
        bool hasThis = r.Bool(), returnOnStack = r.Bool(), dontClean = r.Bool(); int slot = r.I32();
        ImageDataType[] subtypes = r.Array(x => x.Type()); ImagePattern[] pattern = r.Pattern();
        byte systemKind = r.Byte(); ImageSystem? system = null;
        if (systemKind != 0)
        {
            ulong identity = r.U64(); int conv = r.I32(), baseOffset = r.I32(); bool inMemory = r.Bool(), floating = r.Bool();
            int returnSize = r.I32(), paramSize = r.I32(); bool byValue = r.Bool(), autoHandle = r.Bool(); int composite = r.I32(); bool indirect = r.Bool();
            bool[] autoHandles = r.Array(x => x.Bool()); ImageCleanup[] cleanup = r.Array(x => new ImageCleanup(x.I32(), x.I32(), x.I32()));
            system = new(systemKind, identity, conv, baseOffset, inMemory, floating, returnSize, paramSize, byValue, autoHandle, composite, indirect, autoHandles, cleanup);
        }
        string? import = null; int bound = -1; if (r.Bool()) { import = r.Text(); bound = r.I32(); }
        ImageCode? code = null;
        if (r.Bool())
        {
            uint variableSpace = r.U32(); int stack = r.I32(); uint[] words = r.Array(x => x.U32());
            ImageJumpTable[] jumpTables = r.Array(x => new ImageJumpTable(x.U32(), x.U32()));
            ImageRelocation[] relocations = r.Array(x => new ImageRelocation(x.U32(), x.U32(), x.Byte(), x.Byte(), x.U64()));
            ImageLocal[] locals = r.Array(x => new ImageLocal(x.Text(), x.Type(), x.I32(), x.Bool(), x.U32()));
            ImageLifetime[] lifetimes = r.Array(x => new ImageLifetime(x.U32(), x.I32(), x.U32()));
            ImageTryCatch[] catches = r.Array(x => new ImageTryCatch(x.U32(), x.U32(), x.U32()));
            string section = r.Text(); int declared = r.I32();
            var lines = r.Array(x => (x.I32(), x.I32())); var sections = r.Array(x => (x.I32(), x.Text()));
            code = new(variableSpace, stack, words, jumpTables, relocations, locals, lifetimes, catches, section, declared, lines, sections);
        }
        return new(id, module, objectType, kind, funcdef, name, ns, declaration, result, returnFlags, parameters, traits, access, arguments, returns, hasThis, returnOnStack, dontClean, slot, subtypes, pattern, system, import, bound, code);
    }
    private static ImageGlobal ReadGlobal(Reader r) => new(r.U32(), r.Text(), r.Text(), r.Text(), r.Text(), r.Type(), r.I32(), r.I32(), r.Bool(), r.U32(), r.I32(), r.I32());
    internal static InvalidDataException Invalid(string message) => new("Invalid AngelScript image: " + message);

    private sealed class Reader(ReadOnlyMemory<byte> data)
    {
        private int position;
        internal ReadOnlyMemory<byte> Bytes(int count)
        {
            if (count < 0 || count > data.Length - position) throw Invalid("truncated field");
            var result = data.Slice(position, count); position += count; return result;
        }
        internal byte Byte() => Bytes(1).Span[0];
        internal bool Bool() => Byte() switch { 0 => false, 1 => true, _ => throw Invalid("invalid boolean") };
        internal uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4).Span);
        internal int I32() => unchecked((int)U32());
        internal ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(8).Span);
        internal ReadOnlyMemory<byte> Blob() { uint n = U32(); if (n > int.MaxValue) throw Invalid("field too large"); return Bytes((int)n); }
        internal string Text() { try { return StrictUtf8.GetString(Blob().Span); } catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid AngelScript image: invalid UTF-8", e); } }
        internal ImageDataType Type() => new(I32(), U32());
        internal T[] Array<T>(Func<Reader, T> read)
        {
            uint n = U32(); if (n > (uint)(data.Length - position) || n > int.MaxValue) throw Invalid("invalid table count");
            var values = new T[(int)n]; for (int i = 0; i < values.Length; i++) values[i] = read(this); return values;
        }
        internal int[] Ints() => Array(x => x.I32());
        internal ImagePattern[] Pattern() => Array(x => { uint kind = x.U32(); if (kind > 4) throw Invalid("invalid list pattern"); return new ImagePattern(kind, kind == 4 ? x.Type() : null); });
        internal T[] Records<T>(Func<Reader, T> read) => Array(x => { var record = new Reader(x.Blob()); var value = read(record); record.End(); return value; });
        internal void End() { if (position != data.Length) throw Invalid("trailing record data"); }
    }
}
