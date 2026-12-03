using AngelScript.Execution;

namespace AngelScript.Compilation;

internal static class ImageValidation
{
    internal static void Validate(ModuleImage image)
    {
        var types = Unique(image.Types, x => x.Id, "type");
        var functions = Unique(image.Functions, x => x.Id, "function");
        var globals = Unique(image.Globals, x => x.Id, "global");
        void TypeRef(int id, bool optional = true)
        {
            if (id == -1 && optional) return;
            if (!types.ContainsKey(id)) throw ImageReader.Invalid($"unknown type {id}");
        }
        void DataType(ImageDataType type)
        {
            if ((type.Flags & ~127u) != 0) throw ImageReader.Invalid("unknown datatype flags");
            if (type.Id == -1 && (type.Flags & 96) != 0) return;
            if (type.Id == -2 || type.Id == -3) { TypeRef(type.Id, false); return; }
            uint id = unchecked((uint)type.Id);
            if ((id & 0x80000000u) != 0 || ((id & 0x20000000u) != 0 && (id & 0x40000000u) == 0)) throw ImageReader.Invalid("invalid type modifiers");
            uint baseId = id & ~0x60000000u;
            if (baseId <= 11) { if (id != baseId) throw ImageReader.Invalid("invalid primitive type"); }
            else TypeRef(unchecked((int)baseId), false);
            bool nativeHandleBits = baseId > 11 && (types[unchecked((int)baseId)].Flags & 0x80) == 0;
            if (nativeHandleBits && (((id & 0x40000000u) != 0) != ((type.Flags & 4) != 0) ||
                ((id & 0x20000000u) != 0) != ((type.Flags & 8) != 0)))
                throw ImageReader.Invalid("inconsistent datatype handle modifiers");
        }
        int StorageSize(ImageDataType type)
        {
            if ((type.Flags & 5u) != 0 || type.Id is -2 or -3) return checked((int)image.Abi.PointerWidth);
            uint id = unchecked((uint)type.Id) & ~0x60000000u;
            if (id <= 11) return id switch
            {
                0 => 0, 1 => checked((int)image.Abi.BoolSize), 2 or 6 => 1,
                3 or 7 => 2, 5 or 9 or 11 => 8, _ => 4
            };
            if (!types.TryGetValue(unchecked((int)id), out var target)) throw ImageReader.Invalid("unknown field type");
            if (target.Category == 4 || (target.Flags & 1ul) != 0) return checked((int)image.Abi.PointerWidth);
            return target.Size;
        }
        long StackWords(ImageDataType type)
        {
            int extra = (type.Flags & 32) != 0 ? 1 : 0;
            if ((type.Flags & 1) != 0) return 2 + extra;
            if (type.Id == -1) return (extra != 0 ? 3 : 1) + extra;
            uint id = unchecked((uint)type.Id) & ~0x60000000u;
            if (id > 11 && types.TryGetValue(unchecked((int)id), out var typeInfo) && typeInfo.Category != 2)
                return 2 + extra;
            return ((long)StorageSize(type) + 3) / 4 + extra;
        }
        void FunctionRef(int id, bool optional = true) { if (id == -1 && optional) return; if (!functions.ContainsKey(id)) throw ImageReader.Invalid($"unknown function {id}"); }
        void Pattern(ImagePattern[] pattern)
        {
            foreach (var p in pattern)
            {
                if (p.Kind > 4 || (p.Kind == 4) != p.Type.HasValue)
                    throw ImageReader.Invalid("invalid list pattern");
                if (p.Type is { } t) DataType(t);
            }
        }
        var rootGlobals = new HashSet<uint>();
        int previousOrder = -1;
        foreach (var id in image.RootGlobals)
        {
            if (!rootGlobals.Add(id) || !globals.TryGetValue(id, out var global) || global.Module != image.Module || global.Order != previousOrder + 1)
                throw ImageReader.Invalid($"invalid root global {id}");
            previousOrder = global.Order;
        }
        foreach (var global in image.Globals)
            if (global.Module == image.Module && !rootGlobals.Contains(global.Id))
                throw ImageReader.Invalid($"missing root global {global.Id}");
        var rootFunctions = new HashSet<int>();
        foreach (var id in image.RootFunctions)
            if (!rootFunctions.Add(id) || !functions.TryGetValue(id, out var function) || function.Kind != 1 || function.ObjectType != -1)
                throw ImageReader.Invalid($"invalid root function {id}");
        var rootImports = new HashSet<int>();
        foreach (var id in image.RootImports)
            if (!rootImports.Add(id) || !functions.TryGetValue(id, out var function) || function.Kind != 5 || function.Module != image.Module)
                throw ImageReader.Invalid($"invalid root import {id}");
        foreach (var function in image.Functions)
            if (function.Kind == 5 && function.Module == image.Module && !rootImports.Contains(function.Id))
                throw ImageReader.Invalid($"missing root import {function.Id}");
        // Base links are later traversed without a depth limit during casts.
        // Validate the graph iteratively so malformed images cannot loop or
        // exhaust the CLR stack during linking or execution.
        var inheritance = new Dictionary<int, byte>(types.Count);
        var path = new List<int>();
        foreach (var type in image.Types)
        {
            int id = type.Id;
            while (id != -1)
            {
                if (!types.TryGetValue(id, out var current)) throw ImageReader.Invalid($"unknown type {id}");
                if (inheritance.TryGetValue(id, out byte state))
                {
                    if (state == 1) throw ImageReader.Invalid($"cyclic type inheritance: {current.Name}");
                    break;
                }
                inheritance.Add(id, 1);
                path.Add(id);
                id = current.BaseType;
            }
            foreach (int visited in path) inheritance[visited] = 2;
            path.Clear();
        }
        foreach (var t in image.Types)
        {
            if (t.Category is < 1 or > 5) throw ImageReader.Invalid($"invalid type category: {t.Name}");
            if (t.Id is not (-2 or -3) && (t.Id <= 11 || (t.Id & unchecked((int)0xe0000000u)) != 0))
                throw ImageReader.Invalid($"invalid type identity: {t.Name}");
            if (t.Size < 0) throw ImageReader.Invalid($"negative type size: {t.Name}");
            TypeRef(t.BaseType); TypeRef(t.ParentType); FunctionRef(t.Funcdef); FunctionRef(t.ListFactory);
            foreach (var i in t.Interfaces)
            {
                TypeRef(i.TypeId, false);
                if (i.VtableOffset < -1 || i.VtableOffset > t.Vtable.Length ||
                    (i.VtableOffset >= 0 && (long)i.VtableOffset + types[i.TypeId].Methods.Length > t.Vtable.Length))
                    throw ImageReader.Invalid($"invalid interface vtable offset: {t.Name}");
            }
            foreach (var p in t.Properties)
            {
                DataType(p.Type);
                // Script-object construction, GC and destruction use direct
                // property offsets; composite indirection applies to registered host types.
                if (p.Offset < 0 || p.CompositeOffset < 0 ||
                    ((t.Flags & 0x200000u) != 0 && (p.CompositeOffset != 0 || p.CompositeIndirect)) ||
                    (!p.CompositeIndirect && p.CompositeOffset == 0 &&
                     ((long)p.Offset + StorageSize(p.Type) > t.Size)))
                    throw ImageReader.Invalid($"invalid property offset: {t.Name}.{p.Name}");
            }
            foreach (var id in t.Methods.Concat(t.Vtable).Concat(t.Behaviours).Concat(t.Factories).Concat(t.Constructors)) FunctionRef(id);
            foreach (var id in t.ChildFuncdefs) TypeRef(id, false);
            foreach (var subtype in t.Subtypes) DataType(subtype);
            if (t.Alias is { } alias) DataType(alias);
            Pattern(t.Pattern);
        }
        foreach (var g in image.Globals)
        {
            DataType(g.Type); FunctionRef(g.Initializer);
            if (g.Type.Id <= 0) throw ImageReader.Invalid($"invalid global datatype: {g.Name}");
            if (g.StackSize < 0 || g.MemorySize < 0 || g.Order < 0) throw ImageReader.Invalid($"invalid global layout: {g.Name}");
            if (g.Type.Id is >= 1 and <= 11)
            {
                int size = StorageSize(g.Type);
                if ((g.Type.Flags & 1) != 0 || g.IsObject || g.MemorySize != size || g.StackSize != (size + 3) / 4)
                    throw ImageReader.Invalid($"invalid primitive global layout: {g.Name}");
            }
            else if (g.Type.Id > 11)
            {
                int typeId = g.Type.Id & ~0x60000000;
                var globalType = types[typeId];
                bool handle = (g.Type.Flags & 4) != 0;
                int memorySize = handle ? checked((int)image.Abi.PointerWidth) : globalType.Size;
                bool isObject = globalType.Category == 1 && !handle;
                if ((g.Type.Flags & 1) != 0 || g.IsObject != isObject || g.MemorySize != memorySize ||
                    g.StackSize != StackWords(g.Type))
                    throw ImageReader.Invalid($"invalid object global layout: {g.Name}");
            }
            if (g.Initializer >= 0)
            {
                var init = functions[g.Initializer];
                if (init.Kind != 1 || init.Module != g.Module || init.ObjectType != -1 ||
                    init.Parameters.Length != 0 || init.ReturnType.Id != 0 || init.ReturnType.Flags != 0)
                    throw ImageReader.Invalid($"invalid global initializer: {g.Name}");
            }
        }
        Func<ImageDataType, bool, long> localSize = (type, onHeap) =>
            onHeap ? 2 : (type.Id == -1 ? 1 : ((long)StorageSize(type) + 3) / 4);
        foreach (var f in image.Functions)
        {
            if (f.Id < 0 || f.Kind > 7 || f.Kind == 6 || f.ArgumentSpace < 0 || f.ReturnSpace < 0) throw ImageReader.Invalid($"invalid function metadata: {f.Declaration}");
            if (((f.Id & 0x40000000) != 0) != (f.Kind == 5))
                throw ImageReader.Invalid($"invalid function identity: {f.Declaration}");
            TypeRef(f.ObjectType); TypeRef(f.FuncdefType); DataType(f.ReturnType); FunctionRef(f.BoundFunction);
            foreach (var p in f.Parameters)
            {
                DataType(p.Type);
                if (p.Type.Id == 0 || (p.Modifiers & ~7u) != 0)
                    throw ImageReader.Invalid($"invalid parameter metadata: {f.Declaration}");
            }
            long argumentWords = 0;
            foreach (var parameter in f.Parameters) argumentWords += StackWords(parameter.Type);
            int returnId = f.ReturnType.Id & ~0x60000000;
            bool returnOnStack = f.ReturnType.Id >= 0 && types.TryGetValue(returnId, out var returnType) &&
                (returnType.Flags & 2) != 0 && (f.ReturnType.Flags & 1) == 0;
            if (argumentWords != f.ArgumentSpace || StackWords(f.ReturnType) != f.ReturnSpace ||
                f.HasThis != (f.ObjectType != -1) || f.ReturnOnStack != returnOnStack)
                throw ImageReader.Invalid($"invalid function call layout: {f.Declaration}");
            foreach (var t in f.Subtypes) DataType(t); Pattern(f.Pattern);
            if ((f.Kind == 0) != (f.System != null) || (f.Kind == 5) != (f.ImportModule != null) || (f.Kind == 1 && f.Code == null)) throw ImageReader.Invalid($"inconsistent function kind: {f.Declaration}");
            if (f.System is { } s)
            {
                if (s.Kind is < 1 or > 3 || (s.Kind == 2 && (s.Id < 1 || s.Id > 18)) || image.Abi.ResolveSystemIdentity == null || !image.Abi.ResolveSystemIdentity(s.Kind, s.Id)) throw ImageReader.Invalid($"unresolved system identity {s.Kind}:{s.Id:x16} in {f.Declaration}");
                if (s.ReturnSize < 0 || s.ParameterSize < 0) throw ImageReader.Invalid($"invalid system layout: {f.Declaration}");
                var cleanupOffsets = new HashSet<int>();
                foreach (var c in s.Cleanup)
                {
                    TypeRef(c.TypeId, false);
                    if (c.Operation is < 0 or > 2 || c.Offset < 0 || (long)c.Offset + 2 > s.ParameterSize ||
                        (long)c.Offset + 2 > f.ArgumentSpace || cleanupOffsets.Contains(c.Offset - 1) ||
                        cleanupOffsets.Contains(c.Offset + 1) || !cleanupOffsets.Add(c.Offset))
                        throw ImageReader.Invalid($"invalid system cleanup layout: {f.Declaration}");
                }
            }
            bool isCopyConstructor = f.ObjectType != -1 && types[f.ObjectType].Behaviours.Length > 4 &&
                types[f.ObjectType].Behaviours[4] == f.Id;
            if (f.Code is { } code) ValidateCode(f, code, DataType, localSize, isCopyConstructor, (target, opcode) =>
            {
                if (target.Kind == 0)
                {
                    if (target.Target > uint.MaxValue) return false;
                    int id = unchecked((int)(uint)target.Target);
                    if (target.Width == 2)
                        return types.TryGetValue(id, out var pointerType) && (opcode != VmOpcode.ALLOC || pointerType.Category == 1);
                    if (id is -2 or -3) return opcode != VmOpcode.Cast && types.ContainsKey(id);
                    uint raw = (uint)target.Target;
                    uint bare = raw & ~0x60000000u;
                    if (opcode == VmOpcode.Cast && (!types.TryGetValue((int)bare, out var castType) ||
                        (castType.Flags & 0x200000u) == 0)) return false;
                    if ((raw & 0x80000000u) != 0 || ((raw & 0x20000000u) != 0 && (raw & 0x40000000u) == 0) ||
                        !(bare <= 11 ? bare == raw : types.ContainsKey((int)bare))) return false;
                    if (opcode == VmOpcode.COPY)
                    {
                        // The native reader reconstructs COPY's DWORD count from
                        // its type ID. A handle copies the pointer, not its object.
                        long size = (raw & 0x40000000u) != 0 ? image.Abi.PointerWidth :
                            bare <= 11 ? StorageSize(new ImageDataType((int)bare, 0)) : types[(int)bare].Size;
                        if ((code.Words[target.InstructionOffset] >> 16) != (size + 3) / 4) return false;
                    }
                    return true;
                }
                if (target.Kind == 2)
                {
                    if (target.Target > uint.MaxValue || !globals.TryGetValue((uint)target.Target, out var global)) return false;
                    long capacity = global.IsObject ? image.Abi.PointerWidth : Math.Max((long)global.MemorySize, (long)global.StackSize * 4);
                    return opcode != VmOpcode.PshGPtr || capacity >= image.Abi.PointerWidth;
                }
                if (target.Kind == 1)
                {
                    if (target.Target > int.MaxValue || !functions.TryGetValue((int)target.Target, out var called)) return false;
                    if (opcode == VmOpcode.ALLOC)
                    {
                        ImageRelocation allocated = default;
                        foreach (var relocation in code.Relocations)
                            if (relocation.InstructionOffset == target.InstructionOffset && relocation.OperandOffset == 1 && relocation.Kind == 0)
                            { allocated = relocation; break; }
                        if (allocated.Width != 2 || allocated.Target > int.MaxValue || called.ObjectType != (int)allocated.Target) return false;
                    }
                    return opcode switch
                    {
                        VmOpcode.CALL => called.Kind == 1,
                        VmOpcode.CALLSYS or VmOpcode.Thiscall1 => called.Kind == 0,
                        VmOpcode.CALLINTF => called.Kind is 2 or 3,
                        VmOpcode.CALLBND => called.Kind == 5,
                        VmOpcode.ALLOC => called.Kind is 0 or 1,
                        VmOpcode.FuncPtr => called.Kind is 0 or 1 or 2 or 3 or 5,
                        _ => false
                    };
                }
                return target.Kind == 3 && target.Target < (ulong)image.Constants.Length;
            });
        }
    }
    private static Dictionary<K, T> Unique<K, T>(T[] values, Func<T, K> key, string kind) where K : notnull
    {
        var result = new Dictionary<K, T>(); foreach (var item in values) if (!result.TryAdd(key(item), item)) throw ImageReader.Invalid($"duplicate {kind} ID"); return result;
    }
    private static void ValidateCode(ImageFunction function, ImageCode code, Action<ImageDataType> dataType,
        Func<ImageDataType, bool, long> localSize, bool isCopyConstructor, Func<ImageRelocation, VmOpcode, bool> target)
    {
        void Fail(int pos, string text) => throw ImageReader.Invalid($"{function.Declaration} at bytecode DWORD {pos}: {text}");
        if (code.StackNeeded < 0 || code.VariableSpace > int.MaxValue || code.VariableSpace > code.StackNeeded) Fail(0, "invalid stack requirements");
        var words = code.Words; var boundary = new bool[words.Length];
        if (function.Kind == 1 && words.Length == 0) Fail(0, "empty script bytecode");
        for (int pos = 0; pos < words.Length;)
        {
            boundary[pos] = true; byte op = (byte)words[pos];
            if (op >= VmOpcodeMetadata.ExecutableOpcodeCount || !VmOpcodeMetadata.TryGet(op, out var info) || (VmOpcode)op == VmOpcode.STR || info.Size <= 0) { Fail(pos, "unknown or obsolete opcode"); return; }
            if (info.Size > words.Length - pos) { Fail(pos, "truncated opcode"); return; }
            if ((VmOpcode)op == VmOpcode.RET)
            {
                long popped = words[pos] >> 16;
                long expected = (long)function.ArgumentSpace + (function.HasThis ? 2 : 0) + (function.ReturnOnStack ? 2 : 0);
                // The pinned compiler's synthesized copy constructor returns
                // after popping only its receiver, unlike ordinary methods.
                bool copyConstructor = isCopyConstructor && function.HasThis &&
                    function.ArgumentSpace == 2 && function.Parameters.Length == 1 && popped == 2;
                if (popped != expected && !copyConstructor) Fail(pos, "invalid return argument cleanup");
            }
            var format = info.Format;
            if (format is VmOperandFormat.wW_ARG or VmOperandFormat.rW_ARG or
                VmOperandFormat.rW_DW_ARG or VmOperandFormat.wW_DW_ARG or
                VmOperandFormat.wW_QW_ARG or VmOperandFormat.rW_QW_ARG or
                VmOperandFormat.wW_W_ARG or VmOperandFormat.rW_W_DW_ARG or
                VmOperandFormat.rW_DW_DW_ARG or VmOperandFormat.wW_rW_ARG or
                VmOperandFormat.wW_rW_DW_ARG or VmOperandFormat.rW_rW_ARG or
                VmOperandFormat.wW_rW_rW_ARG)
                CheckOffset(unchecked((short)(words[pos] >> 16)), pos);
            if (format is VmOperandFormat.wW_rW_ARG or VmOperandFormat.wW_rW_DW_ARG or
                VmOperandFormat.rW_rW_ARG or VmOperandFormat.wW_rW_rW_ARG)
                CheckOffset(unchecked((short)words[pos + 1]), pos);
            if (format == VmOperandFormat.wW_rW_rW_ARG)
                CheckOffset(unchecked((short)(words[pos + 1] >> 16)), pos);
            if ((VmOpcode)op is VmOpcode.SetV8 or VmOpcode.PshV8 or VmOpcode.PshVPtr or
                VmOpcode.CpyVtoR8 or VmOpcode.CpyRtoV8 or VmOpcode.NEGd or VmOpcode.NEGi64 or
                VmOpcode.BNOT64 or VmOpcode.dTOi64 or VmOpcode.dTOu64 or VmOpcode.i64TOd or VmOpcode.u64TOd or
                VmOpcode.LOADOBJ or VmOpcode.STOREOBJ or VmOpcode.ClrVPtr or VmOpcode.ChkNullV or VmOpcode.CallPtr or
                VmOpcode.FREE or VmOpcode.RefCpyV or VmOpcode.LoadRObjR or VmOpcode.CmpPtr or VmOpcode.WRTV8 or
                VmOpcode.AllocMem or VmOpcode.SetListSize or VmOpcode.SetListType or VmOpcode.PshListElmnt or
                VmOpcode.CMPd or VmOpcode.CMPi64 or VmOpcode.CMPu64)
                CheckWideOffset(unchecked((short)(words[pos] >> 16)), pos);
            if ((VmOpcode)op is VmOpcode.CpyVtoV8 or VmOpcode.ADDd or VmOpcode.SUBd or VmOpcode.MULd or
                VmOpcode.DIVd or VmOpcode.MODd or VmOpcode.ADDi64 or VmOpcode.SUBi64 or VmOpcode.MULi64 or
                VmOpcode.DIVi64 or VmOpcode.MODi64 or VmOpcode.DIVu64 or VmOpcode.MODu64 or
                VmOpcode.BAND64 or VmOpcode.BOR64 or VmOpcode.BXOR64 or VmOpcode.BSLL64 or VmOpcode.BSRL64 or
                VmOpcode.BSRA64 or VmOpcode.POWd or VmOpcode.POWdi or VmOpcode.POWi64 or VmOpcode.POWu64 or
                VmOpcode.iTOd or VmOpcode.uTOd or VmOpcode.fTOd or VmOpcode.uTOi64 or VmOpcode.iTOi64 or
                VmOpcode.fTOi64 or VmOpcode.fTOu64 or VmOpcode.RDR8)
                CheckWideOffset(unchecked((short)(words[pos] >> 16)), pos);
            if ((VmOpcode)op is VmOpcode.CpyVtoV8 or VmOpcode.CmpPtr or VmOpcode.CMPd or VmOpcode.CMPi64 or VmOpcode.CMPu64 or
                VmOpcode.ADDd or VmOpcode.SUBd or VmOpcode.MULd or VmOpcode.DIVd or VmOpcode.MODd or
                VmOpcode.ADDi64 or VmOpcode.SUBi64 or VmOpcode.MULi64 or VmOpcode.DIVi64 or VmOpcode.MODi64 or
                VmOpcode.DIVu64 or VmOpcode.MODu64 or VmOpcode.BAND64 or VmOpcode.BOR64 or VmOpcode.BXOR64 or
                VmOpcode.BSLL64 or VmOpcode.BSRL64 or VmOpcode.BSRA64 or VmOpcode.POWd or VmOpcode.POWdi or
                VmOpcode.POWi64 or VmOpcode.POWu64 or VmOpcode.dTOi or VmOpcode.dTOu or VmOpcode.dTOf or
                VmOpcode.i64TOi or VmOpcode.i64TOf or VmOpcode.u64TOf)
                CheckWideOffset(unchecked((short)words[pos + 1]), pos);
            if ((VmOpcode)op is VmOpcode.ADDd or VmOpcode.SUBd or VmOpcode.MULd or VmOpcode.DIVd or VmOpcode.MODd or
                VmOpcode.ADDi64 or VmOpcode.SUBi64 or VmOpcode.MULi64 or VmOpcode.DIVi64 or VmOpcode.MODi64 or
                VmOpcode.DIVu64 or VmOpcode.MODu64 or VmOpcode.BAND64 or VmOpcode.BOR64 or VmOpcode.BXOR64 or
                VmOpcode.POWd or VmOpcode.POWi64 or VmOpcode.POWu64)
                CheckWideOffset(unchecked((short)(words[pos + 1] >> 16)), pos);
            pos += info.Size;
        }
        bool IsPosition(uint p) => p < (uint)words.Length && boundary[p];
        void CheckOffset(short offset, int pos)
        {
            long argumentWords = (long)function.ArgumentSpace + (function.HasThis ? 2 : 0) + (function.ReturnOnStack ? 2 : 0);
            if (offset > code.VariableSpace || offset <= -argumentWords)
                Fail(pos, "variable offset outside frame");
        }
        void CheckWideOffset(short offset, int pos)
        {
            long argumentWords = (long)function.ArgumentSpace + (function.HasThis ? 2 : 0) + (function.ReturnOnStack ? 2 : 0);
            if ((offset > 0 && offset < 2) || (offset <= 0 && -(long)offset + 2 > argumentWords))
                Fail(pos, "wide variable operand outside frame");
        }
        foreach (var local in code.Locals)
        {
            dataType(local.Type);
            if (local.Offset > (long)code.VariableSpace || local.Offset < -(long)function.ArgumentSpace - 4 ||
                (local.Offset > 0 && local.Offset < localSize(local.Type, local.OnHeap)) || local.DeclaredAt > words.Length)
                Fail(0, "invalid local variable metadata");
        }
        uint lastLifetimePosition = 0;
        int scopeDepth = 0;
        foreach (var e in code.Lifetimes)
        {
            if (e.Option > 4 || e.Position > words.Length || e.Position < lastLifetimePosition ||
                (e.Option is not 2 and not 3 && (e.Offset > (long)code.VariableSpace || e.Offset < -(long)function.ArgumentSpace - 4)))
                Fail((int)Math.Min(e.Position, int.MaxValue), "invalid object lifetime metadata");
            if (e.Option == 2) ++scopeDepth;
            else if (e.Option == 3 && --scopeDepth < 0) Fail((int)e.Position, "invalid object lifetime scope");
            lastLifetimePosition = e.Position;
        }
        if (scopeDepth != 0) Fail(words.Length, "invalid object lifetime scope");
        uint lastTryPosition = 0;
        var catchEnds = new Stack<uint>();
        foreach (var e in code.TryCatch)
        {
            if (!IsPosition(e.TryPosition) || !IsPosition(e.CatchPosition) || e.TryPosition >= e.CatchPosition ||
                (ulong)e.StackSize + code.VariableSpace > (uint)code.StackNeeded || e.TryPosition < lastTryPosition)
                Fail((int)Math.Min(e.TryPosition, int.MaxValue), "invalid try/catch metadata");
            while (catchEnds.Count != 0 && e.TryPosition >= catchEnds.Peek()) catchEnds.Pop();
            if (catchEnds.Count != 0 && e.CatchPosition > catchEnds.Peek())
                Fail((int)e.TryPosition, "overlapping try/catch metadata");
            catchEnds.Push(e.CatchPosition);
            lastTryPosition = e.TryPosition;
        }
        int lastLinePosition = -1;
        foreach (var e in code.Lines)
        {
            if (e.Position < 0 || e.Position < lastLinePosition || e.Position > words.Length) Fail(0, "invalid line map");
            lastLinePosition = e.Position;
        }
        int lastSectionPosition = -1;
        foreach (var e in code.Sections)
        {
            if (e.Position < 0 || e.Position < lastSectionPosition || e.Position > words.Length) Fail(0, "invalid section map");
            lastSectionPosition = e.Position;
        }
        var jumpTables = new HashSet<uint>();
        var tableEntries = new HashSet<uint>();
        foreach (var table in code.JumpTables)
        {
            if (!IsPosition(table.Position) || (VmOpcode)(byte)words[table.Position] != VmOpcode.JMPP ||
                table.Count == 0 || !jumpTables.Add(table.Position) ||
                (ulong)table.Position + 1 + (ulong)table.Count * 2 > (ulong)words.Length)
                Fail((int)Math.Min(table.Position, int.MaxValue), "invalid jump table");
            for (uint i = 0; i < table.Count; ++i)
            {
                uint entry = table.Position + 1 + i * 2;
                if (!IsPosition(entry) || (VmOpcode)(byte)words[entry] != VmOpcode.JMP || !tableEntries.Add(entry))
                    Fail((int)table.Position, "invalid jump table entry");
            }
        }
        var relocations = new Dictionary<(uint, uint), ImageRelocation>();
        foreach (var r in code.Relocations)
        {
            if (!IsPosition(r.InstructionOffset) || r.Width is < 1 or > 2 || !relocations.TryAdd((r.InstructionOffset, r.OperandOffset), r)) { Fail((int)Math.Min(r.InstructionOffset, int.MaxValue), "invalid relocation"); continue; }
            VmOpcodeMetadata.TryGet((byte)words[r.InstructionOffset], out var info);
            if (r.OperandOffset == 0 || (ulong)r.OperandOffset + r.Width > (uint)info.Size ||
                !target(r, (VmOpcode)(byte)words[r.InstructionOffset])) Fail((int)r.InstructionOffset, "invalid relocation target or width");
            for (uint j = 0; j < r.Width; j++) if (words[r.InstructionOffset + r.OperandOffset + j] != 0) Fail((int)r.InstructionOffset, "nonzero relocated operand");
        }
        for (int pos = 0; pos < words.Length;)
        {
            var op = (VmOpcode)(byte)words[pos]; VmOpcodeMetadata.TryGet((byte)op, out var info);
            if (op is VmOpcode.JMP or VmOpcode.JZ or VmOpcode.JNZ or VmOpcode.JS or VmOpcode.JNS or VmOpcode.JP or VmOpcode.JNP or VmOpcode.JLowZ or VmOpcode.JLowNZ)
            {
                long destination = (long)pos + 2 + unchecked((int)words[pos + 1]);
                if (destination < 0 || destination >= words.Length || !boundary[(int)destination]) Fail(pos, "branch target is not an instruction boundary");
            }
            if (op == VmOpcode.JMPP && !jumpTables.Contains((uint)pos)) Fail(pos, "missing jump table metadata");
            if (op == VmOpcode.JitEntry && (words[pos + 1] != 0 || words[pos + 2] != 0))
                Fail(pos, "nonzero JIT entry");
            foreach (var spec in RelocationSpecs(op))
            {
                if (!relocations.TryGetValue(((uint)pos, spec.Offset), out var r))
                {
                    if (!spec.Optional) Fail(pos, "missing relocation");
                    for (int j = 0; j < spec.Width; j++)
                        if (words[pos + (int)spec.Offset + j] != 0) Fail(pos, "nonzero unrelocated operand");
                }
                else if (r.Width != spec.Width || (r.Kind != spec.Kind && !(spec.Kind == 2 && spec.AllowString && r.Kind == 3))) Fail(pos, "incorrect relocation kind or width");
            }
            pos += info.Size;
        }
        // Only reachable fallthrough is invalid: native bytecode may contain
        // unreachable instructions after a return or unconditional jump.
        if (words.Length != 0)
        {
            var visited = new bool[words.Length];
            var pending = new Stack<int>();
            pending.Push(0);
            foreach (var handler in code.TryCatch) pending.Push(checked((int)handler.CatchPosition));
            while (pending.TryPop(out int pos))
            {
                if (visited[pos]) continue;
                visited[pos] = true;
                var op = (VmOpcode)(byte)words[pos];
                VmOpcodeMetadata.TryGet((byte)op, out var info);
                if (op == VmOpcode.RET) continue;
                if (op == VmOpcode.JMPP)
                {
                    var table = Array.Find(code.JumpTables, t => t.Position == (uint)pos);
                    for (uint i = 0; i < table.Count; ++i)
                        pending.Push(checked(pos + 1 + (int)(i * 2)));
                    continue;
                }
                if (op is VmOpcode.JMP or VmOpcode.JZ or VmOpcode.JNZ or VmOpcode.JS or VmOpcode.JNS or VmOpcode.JP or VmOpcode.JNP or VmOpcode.JLowZ or VmOpcode.JLowNZ)
                {
                    pending.Push(checked((int)((long)pos + 2 + unchecked((int)words[pos + 1]))));
                    if (op == VmOpcode.JMP) continue;
                }
                int next = pos + info.Size;
                if (next == words.Length) Fail(pos, "reachable fallthrough past bytecode");
                pending.Push(next);
            }
        }
        foreach (var r in code.Relocations)
        {
            var op = (VmOpcode)(byte)words[r.InstructionOffset];
            bool found = false;
            foreach (var spec in RelocationSpecs(op))
                if (spec.Offset == r.OperandOffset) { found = true; break; }
            if (!found) Fail((int)r.InstructionOffset, "unexpected relocation");
        }
    }
    private readonly record struct Spec(uint Offset, byte Width, byte Kind, bool Optional = false, bool AllowString = false);
    private static readonly Spec[] AllocationSpecs = [new(1, 2, 0), new(3, 1, 1, true)];
    private static readonly Spec[] TypePointerSpecs = [new(1, 2, 0)];
    private static readonly Spec[] TypeIdSpecs = [new(1, 1, 0)];
    private static readonly Spec[] SecondTypeIdSpecs = [new(2, 1, 0)];
    private static readonly Spec[] FunctionIdSpecs = [new(1, 1, 1)];
    private static readonly Spec[] FunctionPointerSpecs = [new(1, 2, 1)];
    private static readonly Spec[] GlobalOrStringSpecs = [new(1, 2, 2, false, true)];
    private static readonly Spec[] GlobalSpecs = [new(1, 2, 2)];
    private static Spec[] RelocationSpecs(VmOpcode op) => op switch
    {
        VmOpcode.ALLOC => AllocationSpecs,
        VmOpcode.REFCPY or VmOpcode.RefCpyV or VmOpcode.OBJTYPE or VmOpcode.FREE => TypePointerSpecs,
        VmOpcode.TYPEID or VmOpcode.Cast or VmOpcode.ADDSi or VmOpcode.LoadThisR or VmOpcode.COPY => TypeIdSpecs,
        VmOpcode.LoadRObjR or VmOpcode.LoadVObjR or VmOpcode.SetListType => SecondTypeIdSpecs,
        VmOpcode.CALL or VmOpcode.CALLINTF or VmOpcode.CALLSYS or VmOpcode.Thiscall1 or VmOpcode.CALLBND => FunctionIdSpecs,
        VmOpcode.FuncPtr => FunctionPointerSpecs,
        VmOpcode.PGA or VmOpcode.PshGPtr => GlobalOrStringSpecs,
        VmOpcode.LDG or VmOpcode.PshG4 or VmOpcode.LdGRdR4 or VmOpcode.CpyGtoV4 or VmOpcode.CpyVtoG4 or VmOpcode.SetG4 => GlobalSpecs,
        _ => Array.Empty<Spec>()
    };
}
