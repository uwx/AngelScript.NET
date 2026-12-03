#include "snapshot_relocation.h"
#include "../vendor/sdk/angelscript/include/angelscript.h"

#include <cstring>
#include <limits>
#include <stdexcept>
#include <string>
#include <vector>

namespace asnet_snapshot_detail {
namespace {
[[noreturn]] void fail(const char *name, size_t offset, const char *reason) {
    throw std::runtime_error(std::string(name ? name : "<unnamed>") +
        " at bytecode DWORD " + std::to_string(offset) + ": " + reason);
}

bool is_branch(unsigned op) {
    switch (op) {
    case asBC_JMP: case asBC_JZ: case asBC_JNZ: case asBC_JLowZ:
    case asBC_JLowNZ: case asBC_JS: case asBC_JNS: case asBC_JP:
    case asBC_JNP: return true;
    default: return false;
    }
}
}

relocated_code relocate_bytecode(const char *name, const void *input, size_t count,
                                 resolver resolve, void *context) {
    static_assert(sizeof(asDWORD) == sizeof(uint32_t), "AngelScript DWORD must be 32-bit");
    static_assert(sizeof(void *) == 4 || sizeof(void *) == 8, "Unsupported pointer width");
    if ((!input && count) || !resolve) fail(name, 0, "invalid relocation input");
    if (count > std::numeric_limits<uint32_t>::max() || count > std::numeric_limits<size_t>::max() / sizeof(uint32_t))
        fail(name, 0, "bytecode is too large");
    const size_t pointer_words = sizeof(void *) / sizeof(uint32_t);
    relocated_code result;
    result.words.resize(count);
    if (count) std::memcpy(result.words.data(), input, count * sizeof(uint32_t));
    const uint32_t *words = result.words.data();
    std::vector<uint8_t> boundary(count, 0);

    for (size_t pos = 0; pos < count;) {
        boundary[pos] = 1;
        const unsigned op = words[pos] & 0xffu;
        if (op >= asBC_MAXBYTECODE || asBCInfo[op].bc != op ||
            asBCInfo[op].type <= asBCTYPE_INFO || asBCInfo[op].type > asBCTYPE_rW_DW_DW_ARG)
            fail(name, pos, "invalid or compiler-only opcode");
        if (op == asBC_STR) fail(name, pos, "obsolete STR opcode");
        const size_t size = static_cast<size_t>(asBCTypeSize[asBCInfo[op].type]);
        if (size > count - pos) fail(name, pos, "truncated instruction");

        auto relocate = [&](size_t operand, size_t width, source_kind source,
                            target_kind expected, bool optional, bool global_or_string = false) {
            if (operand > size || width > size - operand || width > 2)
                fail(name, pos, "invalid operand layout");
            uint64_t value = words[pos + operand];
            if (width == 2) value |= uint64_t(words[pos + operand + 1]) << 32;
            if (optional && value == 0) return;
            identity target;
            try {
                target = resolve(context, source, value);
            } catch (const std::exception &error) {
                throw std::runtime_error(std::string(name ? name : "<unnamed>") +
                    " at bytecode DWORD " + std::to_string(pos) + ": " + error.what());
            }
            if (target.kind != expected && !(global_or_string && target.kind == target_kind::string_constant))
                fail(name, pos, "resolver returned the wrong relocation kind");
            result.relocations.push_back({static_cast<uint32_t>(pos), static_cast<uint32_t>(operand),
                                          static_cast<uint8_t>(width), target.kind, target.id});
            for (size_t n = 0; n < width; ++n) result.words[pos + operand + n] = 0;
        };
        switch (op) {
        case asBC_ALLOC:
            relocate(1, pointer_words, source_kind::type_pointer, target_kind::type, false);
            relocate(1 + pointer_words, 1, source_kind::function_id, target_kind::function, true);
            break;
        case asBC_REFCPY: case asBC_RefCpyV: case asBC_OBJTYPE:
            relocate(1, pointer_words, source_kind::type_pointer, target_kind::type, false);
            break;
        case asBC_FREE:
            relocate(1, pointer_words, source_kind::type_pointer, target_kind::type, false);
            break;
        case asBC_TYPEID: case asBC_Cast: case asBC_ADDSi: case asBC_LoadThisR: case asBC_COPY:
            relocate(1, 1, source_kind::type_id, target_kind::type, false);
            break;
        case asBC_LoadRObjR: case asBC_LoadVObjR: case asBC_SetListType:
            relocate(2, 1, source_kind::type_id, target_kind::type, false);
            break;
        case asBC_CALL: case asBC_CALLINTF: case asBC_CALLSYS: case asBC_Thiscall1:
            relocate(1, 1, source_kind::function_id, target_kind::function, false);
            break;
        case asBC_CALLBND:
            relocate(1, 1, source_kind::imported_function_id, target_kind::function, false);
            break;
        case asBC_FuncPtr:
            relocate(1, pointer_words, source_kind::function_pointer, target_kind::function, false);
            break;
        case asBC_PGA: case asBC_PshGPtr:
            relocate(1, pointer_words, source_kind::global_or_string_pointer, target_kind::global, false, true);
            break;
        case asBC_LDG: case asBC_PshG4: case asBC_LdGRdR4: case asBC_CpyGtoV4:
        case asBC_CpyVtoG4: case asBC_SetG4:
            relocate(1, pointer_words, source_kind::global_or_string_pointer, target_kind::global, false);
            break;
        case asBC_JitEntry:
            for (size_t n = 0; n < pointer_words; ++n) result.words[pos + 1 + n] = 0;
            break;
        default: break;
        }
        pos += size;
    }
    for (size_t pos = 0; pos < count;) {
        const unsigned op = words[pos] & 0xffu;
        const size_t size = static_cast<size_t>(asBCTypeSize[asBCInfo[op].type]);
        if (is_branch(op)) {
            int32_t displacement;
            std::memcpy(&displacement, words + pos + 1, sizeof(displacement));
            const int64_t destination = static_cast<int64_t>(pos) + 2 + displacement;
            if (destination < 0 || static_cast<uint64_t>(destination) >= count || !boundary[static_cast<size_t>(destination)])
                fail(name, pos, "branch target is not an instruction boundary");
        }
        if (op == asBC_JMPP && (pos + size >= count ||
            (words[pos + size] & 0xffu) != asBC_JMP))
            fail(name, pos, "jump table does not begin with a JMP instruction");
        pos += size;
    }
    return result;
}
}
