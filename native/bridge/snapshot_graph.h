#ifndef ASNET_SNAPSHOT_GRAPH_H
#define ASNET_SNAPSHOT_GRAPH_H

#include "snapshot_relocation.h"
#include <cstddef>
#include <cstdint>
#include <limits>
#include <stdexcept>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

struct asnet_compiler;
class asCScriptEngine;
class asCModule;
class asCTypeInfo;
class asCScriptFunction;
class asCGlobalProperty;
class asCDataType;

namespace asnet_snapshot_detail {
class system_identities;

// The snapshot is little endian. Every variable-sized string, blob, table and
// table record has an explicit 32-bit byte/count prefix. Nothing in an image is
// a compiler-owned address. Record producers enqueue every referenced entity.
class binary_writer {
public:
    std::vector<uint8_t> data;
    void byte(uint8_t value) { data.push_back(value); }
    void u32(uint32_t value) { for (unsigned i = 0; i != 4; ++i) byte(static_cast<uint8_t>(value >> (8 * i))); }
    void i32(int32_t value) { u32(static_cast<uint32_t>(value)); }
    void u64(uint64_t value) { for (unsigned i = 0; i != 8; ++i) byte(static_cast<uint8_t>(value >> (8 * i))); }
    void bytes(const void *source, size_t count) {
        if (count > UINT32_MAX || count > data.max_size() - data.size()) throw std::length_error("Snapshot field is too large");
        if (count) {
            if (!source) throw std::invalid_argument("Null snapshot field");
            auto *first = static_cast<const uint8_t *>(source);
            data.insert(data.end(), first, first + count);
        }
    }
    void blob(const void *source, size_t count) { if (count > UINT32_MAX) throw std::length_error("Snapshot blob is too large"); u32(static_cast<uint32_t>(count)); bytes(source, count); }
    void text(const std::string &value) { blob(value.data(), value.size()); }
    void record(const binary_writer &value) { blob(value.data.data(), value.data.size()); }
};

// Per-snapshot reachability worklist. Native pointers are transient keys only.
// IDs for types/functions/globals come from the compiler engine; constant IDs
// are dense and local to this image. Implementations add referenced entities
// even when they were produced by a different module in the same session.
class snapshot_graph {
public:
    snapshot_graph(asnet_compiler *compiler, asCScriptEngine *engine,
                   asCModule *module, system_identities *identities);
    asnet_compiler *compiler;
    asCScriptEngine *engine;
    asCModule *module;
    system_identities *identities;
    std::vector<asCTypeInfo *> types;
    std::vector<asCScriptFunction *> functions;
    std::vector<asCGlobalProperty *> globals;
    std::vector<std::vector<uint8_t>> constants;

    int32_t add_type(asCTypeInfo *type);
    int32_t add_function(asCScriptFunction *function);
    uint32_t add_global(asCGlobalProperty *global);
    int32_t type_id(const asCDataType &type);
    // Writes type ID followed by flags: bit 0 reference, bit 1 readonly,
    // bit 2 handle, bit 3 handle-to-const, bit 4 if-handle-then-const,
    // bit 5 wildcard (?), bit 6 auto. These last two have type ID -1.
    void write_datatype(binary_writer &out, const asCDataType &type);
    identity resolve(source_kind kind, uint64_t native_value);
    static identity resolve_callback(void *context, source_kind kind, uint64_t value);
private:
    std::unordered_set<asCTypeInfo *> seen_types_;
    std::unordered_set<asCScriptFunction *> seen_functions_;
    std::unordered_set<asCGlobalProperty *> seen_globals_;
    std::unordered_map<const void *, uint32_t> constant_ids_;
};

// Each function writes exactly one record and enqueues its transitive metadata.
void write_type_record(snapshot_graph &graph, asCTypeInfo *type, binary_writer &out);
void write_function_record(snapshot_graph &graph, asCScriptFunction *function, binary_writer &out);
void write_global_record(snapshot_graph &graph, asCGlobalProperty *global, binary_writer &out);
std::vector<uint8_t> build_snapshot(asnet_compiler *compiler, asCModule *module);
}
#endif
