#ifndef ASNET_SNAPSHOT_RELOCATION_H
#define ASNET_SNAPSHOT_RELOCATION_H

#include <cstddef>
#include <cstdint>
#include <vector>

namespace asnet_snapshot_detail {

// The resolver is invoked only during export. Native addresses are transient
// inputs, never included in relocated_code. It must reject unknown addresses,
// IDs and system functions rather than return an invented identity. Type IDs
// include the native handle/const modifier bits; the resolver must preserve
// them explicitly in the image's type identity representation.
enum class source_kind : uint8_t {
    type_pointer, type_id, function_pointer, function_id, imported_function_id,
    global_or_string_pointer
};
enum class target_kind : uint8_t { type, function, global, string_constant };
struct identity {
    target_kind kind;
    uint64_t id;
};
using resolver = identity (*)(void *context, source_kind kind, uint64_t native_value);

struct relocation {
    uint32_t instruction_offset; // DWORDs from function start
    uint32_t operand_offset;     // DWORDs from instruction start
    uint8_t operand_width;       // DWORDs
    target_kind kind;
    uint64_t target_id;
};
struct relocated_code {
    std::vector<uint32_t> words;
    std::vector<relocation> relocations;
};

// Validates instruction sizes and ordinary relative branch boundaries and
// strips all native-address operands listed by the upstream bytecode writer.
// This does not validate JMPP bounds, stack metadata, or prove that the
// resolver traverses all reachable metadata; the image exporter must do so.
// Failure throws std::runtime_error with function name and DWORD offset.
relocated_code relocate_bytecode(const char *function_name, const void *words,
                                 size_t count, resolver resolve, void *context);
}
#endif
