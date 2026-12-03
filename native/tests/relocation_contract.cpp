#include "../bridge/snapshot_relocation.h"
#include "angelscript.h"

#include <cstdint>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

using namespace asnet_snapshot_detail;

static identity resolve(void *, source_kind kind, uint64_t value) {
    if (kind == source_kind::global_or_string_pointer && value == UINT64_C(0x1234567887654321))
        return {target_kind::global, 42};
    if (kind == source_kind::function_id && value == 123)
        return {target_kind::function, 77};
    throw std::runtime_error("unknown identity");
}
static identity resolve_family(void *, source_kind kind, uint64_t) {
    switch (kind) {
    case source_kind::type_pointer: case source_kind::type_id: return {target_kind::type, 11};
    case source_kind::function_pointer: case source_kind::function_id:
    case source_kind::imported_function_id: return {target_kind::function, 12};
    case source_kind::global_or_string_pointer: return {target_kind::global, 13};
    }
    throw std::runtime_error("unexpected relocation kind");
}

static void require(bool condition, const char *message) {
    if (!condition) throw std::runtime_error(message);
}

static void rejects(const std::vector<uint32_t> &code, const char *reason) {
    try {
        (void)relocate_bytecode("test", code.data(), code.size(), resolve, nullptr);
    } catch (const std::runtime_error &error) {
        require(std::string(error.what()).find(reason) != std::string::npos, error.what());
        return;
    }
    throw std::runtime_error("invalid bytecode was accepted");
}

int main() {
    try {
        static_assert(sizeof(void *) == 8, "Contract test uses 64-bit operands");
        std::vector<uint32_t> code = {asBC_PshGPtr, 0x87654321, 0x12345678,
                                      asBC_CALL, 123, asBC_RET};
        auto result = relocate_bytecode("test", code.data(), code.size(), resolve, nullptr);
        require(result.words[1] == 0 && result.words[2] == 0 && result.words[4] == 0,
                "native identities remained in the image");
        require(result.relocations.size() == 2 && result.relocations[0].target_id == 42 &&
                result.relocations[0].operand_width == 2 && result.relocations[1].target_id == 77,
                "incorrect relocation targets");
        struct operand_case { unsigned opcode, offset, width; target_kind kind; };
        const operand_case cases[] = {
            {asBC_REFCPY,1,2,target_kind::type}, {asBC_RefCpyV,1,2,target_kind::type},
            {asBC_OBJTYPE,1,2,target_kind::type}, {asBC_FREE,1,2,target_kind::type},
            {asBC_TYPEID,1,1,target_kind::type}, {asBC_Cast,1,1,target_kind::type},
            {asBC_ADDSi,1,1,target_kind::type}, {asBC_LoadThisR,1,1,target_kind::type},
            {asBC_COPY,1,1,target_kind::type}, {asBC_LoadRObjR,2,1,target_kind::type},
            {asBC_LoadVObjR,2,1,target_kind::type}, {asBC_SetListType,2,1,target_kind::type},
            {asBC_CALL,1,1,target_kind::function}, {asBC_CALLINTF,1,1,target_kind::function},
            {asBC_CALLSYS,1,1,target_kind::function}, {asBC_Thiscall1,1,1,target_kind::function},
            {asBC_CALLBND,1,1,target_kind::function}, {asBC_FuncPtr,1,2,target_kind::function},
            {asBC_PGA,1,2,target_kind::global}, {asBC_PshGPtr,1,2,target_kind::global},
            {asBC_LDG,1,2,target_kind::global}, {asBC_PshG4,1,2,target_kind::global},
            {asBC_LdGRdR4,1,2,target_kind::global}, {asBC_CpyGtoV4,1,2,target_kind::global},
            {asBC_CpyVtoG4,1,2,target_kind::global}, {asBC_SetG4,1,2,target_kind::global}
        };
        for (const auto &entry : cases) {
            std::vector<uint32_t> instruction(asBCTypeSize[asBCInfo[entry.opcode].type], 0);
            instruction[0] = entry.opcode;
            for (unsigned i=0; i<entry.width; ++i) instruction[entry.offset+i] = 0x12345678;
            auto relocated=relocate_bytecode("family",instruction.data(),instruction.size(),resolve_family,nullptr);
            require(relocated.relocations.size()==1 && relocated.relocations[0].operand_offset==entry.offset &&
                    relocated.relocations[0].operand_width==entry.width && relocated.relocations[0].kind==entry.kind,
                    "incorrect opcode-family relocation");
            for (unsigned i=0; i<entry.width; ++i)
                require(relocated.words[entry.offset+i]==0,"opcode-family operand was not cleared");
        }
        std::vector<uint32_t> alloc = {asBC_ALLOC, 1, 2, 3};
        auto allocation=relocate_bytecode("alloc",alloc.data(),alloc.size(),resolve_family,nullptr);
        require(allocation.relocations.size()==2 && allocation.words[1]==0 && allocation.words[2]==0 &&
                allocation.words[3]==0,"ALLOC operands were not both relocated");
        std::vector<uint32_t> jit = {asBC_JitEntry, 1, 2};
        auto jitResult=relocate_bytecode("jit",jit.data(),jit.size(),resolve_family,nullptr);
        require(jitResult.relocations.empty() && jitResult.words[1]==0 && jitResult.words[2]==0,
                "JitEntry retained a native address");
        rejects({asBC_PshGPtr, 1}, "truncated instruction");
        rejects({asBC_JMP, 1, asBC_PshC4, 0, asBC_RET}, "branch target");
        rejects({asBC_STR}, "obsolete STR");
        rejects({asBC_LINE}, "compiler-only opcode");
        rejects({asBC_FREE, 0, 0}, "unknown identity");
        rejects({asBC_PshGPtr, 0, 0}, "unknown identity");
        return 0;
    } catch (const std::exception &error) {
        std::cerr << error.what() << '\n';
        return 1;
    }
}
