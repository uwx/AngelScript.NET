#include "snapshot_graph.h"
#include "asnet.h"
#include "system_identity.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_module.h"
#include "../vendor/sdk/angelscript/source/as_typeinfo.h"
#include "../vendor/sdk/angelscript/source/as_objecttype.h"
#include "../vendor/sdk/angelscript/source/as_scriptfunction.h"
#include "../vendor/sdk/angelscript/source/as_property.h"
#include "../vendor/sdk/angelscript/source/as_scriptobject.h"

namespace asnet_snapshot_detail {
snapshot_graph::snapshot_graph(asnet_compiler *compiler, asCScriptEngine *engine,
                               asCModule *module, system_identities *identities)
    : compiler(compiler), engine(engine), module(module), identities(identities) {
    if (!compiler || !engine || !module || !identities) throw std::invalid_argument("Invalid snapshot graph context");
}

int32_t snapshot_graph::add_type(asCTypeInfo *type) {
    if (!type) return -1;
    if (type->engine != engine) throw std::runtime_error("Type belongs to another compiler session");
    int32_t id;
    if (type == &engine->functionBehaviours) id = -2;
    else if (type == &engine->scriptTypeBehaviours) id = -3;
    else {
        id = type->GetTypeId();
        if (id < 0) throw std::runtime_error("Type has no stable engine ID");
    }
    if (seen_types_.insert(type).second) types.push_back(type);
    return id;
}

int32_t snapshot_graph::add_function(asCScriptFunction *function) {
    if (!function) return -1;
    if (function->engine != engine || function->id < 0) throw std::runtime_error("Function has no stable engine ID");
    const uint32_t id = static_cast<uint32_t>(function->id);
    if (function->funcType == asFUNC_IMPORTED) {
        const uint32_t index = id & ~static_cast<uint32_t>(FUNC_IMPORTED);
        if (!(id & FUNC_IMPORTED) || index >= engine->importedFunctions.GetLength() ||
            !engine->importedFunctions[index] ||
            engine->importedFunctions[index]->importedFunctionSignature != function)
            throw std::runtime_error("Imported function has no stable engine identity");
    } else if ((id & FUNC_IMPORTED) || id >= engine->scriptFunctions.GetLength() ||
               engine->scriptFunctions[id] != function) {
        throw std::runtime_error("Function has no stable engine identity");
    }
    if (seen_functions_.insert(function).second) functions.push_back(function);
    return function->id;
}

uint32_t snapshot_graph::add_global(asCGlobalProperty *global) {
    if (!global || global->id >= engine->globalProperties.GetLength() || engine->globalProperties[global->id] != global)
        throw std::runtime_error("Global has no stable engine ID");
    if (seen_globals_.insert(global).second) globals.push_back(global);
    return global->id;
}

int32_t snapshot_graph::type_id(const asCDataType &type) {
    if (type.GetTypeInfo() == &engine->functionBehaviours) return add_type(type.GetTypeInfo());
    if (type.GetTypeInfo() == &engine->scriptTypeBehaviours) return add_type(type.GetTypeInfo());
    if (type.GetTypeInfo()) add_type(type.GetTypeInfo());
    return engine->GetTypeIdFromDataType(type);
}

void snapshot_graph::write_datatype(binary_writer &out, const asCDataType &type) {
    out.i32(type_id(type));
    uint32_t flags = (type.IsReference() ? 1u : 0u) | (type.IsReadOnly() ? 2u : 0u) |
        (type.IsObjectHandle() ? 4u : 0u) | (type.IsHandleToConst() ? 8u : 0u) |
        (type.HasIfHandleThenConst() ? 16u : 0u) | (type.IsAnyType() ? 32u : 0u) |
        (type.IsAuto() ? 64u : 0u);
    out.u32(flags);
}

identity snapshot_graph::resolve_callback(void *context, source_kind kind, uint64_t value) {
    if (!context) throw std::invalid_argument("Null relocation context");
    return static_cast<snapshot_graph *>(context)->resolve(kind, value);
}

identity snapshot_graph::resolve(source_kind kind, uint64_t value) {
    switch (kind) {
    case source_kind::type_pointer: {
        auto *type = reinterpret_cast<asCTypeInfo *>(static_cast<uintptr_t>(value));
        if (!type) throw std::runtime_error("Null object type relocation");
        return {target_kind::type, static_cast<uint32_t>(add_type(type))};
    }
    case source_kind::type_id: {
        int32_t id = static_cast<int32_t>(static_cast<uint32_t>(value));
        if (id < 0) throw std::runtime_error("Invalid numeric type ID relocation");
        auto *type = static_cast<asCTypeInfo *>(engine->GetTypeInfoById(id));
        if (type) add_type(type);
        else if (id > asTYPEID_DOUBLE) throw std::runtime_error("Unresolved numeric type ID relocation");
        return {target_kind::type, static_cast<uint32_t>(id)};
    }
    case source_kind::function_id: {
        if (value >= engine->scriptFunctions.GetLength() || !engine->scriptFunctions[static_cast<asUINT>(value)])
            throw std::runtime_error("Unresolved function ID relocation");
        return {target_kind::function, static_cast<uint32_t>(add_function(engine->scriptFunctions[static_cast<asUINT>(value)]))};
    }
    case source_kind::imported_function_id: {
        uint32_t id = static_cast<uint32_t>(value);
        if (!(id & FUNC_IMPORTED)) throw std::runtime_error("Invalid imported function ID relocation");
        uint32_t index = id & ~static_cast<uint32_t>(FUNC_IMPORTED);
        if (index >= engine->importedFunctions.GetLength() || !engine->importedFunctions[index])
            throw std::runtime_error("Unresolved imported function ID relocation");
        return {target_kind::function, static_cast<uint32_t>(add_function(engine->importedFunctions[index]->importedFunctionSignature))};
    }
    case source_kind::function_pointer: {
        auto *function = reinterpret_cast<asCScriptFunction *>(static_cast<uintptr_t>(value));
        if (!function) throw std::runtime_error("Null function relocation");
        return {target_kind::function, static_cast<uint32_t>(add_function(function))};
    }
    case source_kind::global_or_string_pointer: {
        auto *address = reinterpret_cast<void *>(static_cast<uintptr_t>(value));
        asSMapNode<void *, asCGlobalProperty *> *node = nullptr;
        if (engine->varAddressMap.MoveTo(&node, address))
            return {target_kind::global, add_global(engine->varAddressMap.GetValue(node))};
        if (!address || !engine->stringFactory) throw std::runtime_error("Unresolved global or string relocation");
        auto found = constant_ids_.find(address);
        if (found != constant_ids_.end()) return {target_kind::string_constant, found->second};
        if (constants.size() >= UINT32_MAX) throw std::length_error("Too many string constants");
        asUINT length = 0;
        if (engine->stringFactory->GetRawStringData(address, nullptr, &length) < 0)
            throw std::runtime_error("Unable to read string constant length");
        std::vector<uint8_t> data(length);
        if (length) {
            asUINT copied = length;
            if (engine->stringFactory->GetRawStringData(address, reinterpret_cast<char *>(data.data()), &copied) < 0 ||
                copied != length)
                throw std::runtime_error("Unable to copy complete string constant");
        }
        uint32_t id = static_cast<uint32_t>(constants.size());
        constants.push_back(std::move(data));
        constant_ids_.emplace(address, id);
        return {target_kind::string_constant, id};
    }
    }
    throw std::runtime_error("Unknown relocation source kind");
}

namespace {
uint32_t count32(size_t count) {
    if (count > UINT32_MAX) throw std::length_error("Snapshot table is too large");
    return static_cast<uint32_t>(count);
}
void hash_byte(uint64_t &hash, uint8_t value) {
    hash ^= value;
    hash *= UINT64_C(1099511628211);
}
uint64_t options_fingerprint(asCScriptEngine *engine) {
    uint64_t hash = UINT64_C(14695981039346656037);
    static const char patch[] = "asnet-safe-pod-inout-jump-tables-v3";
    for (size_t i = 0; i != sizeof(patch) - 1; ++i) hash_byte(hash, static_cast<uint8_t>(patch[i]));
    const asEEngineProp properties[] = {
        asEP_INIT_GLOBAL_VARS_AFTER_BUILD, asEP_INCLUDE_JIT_INSTRUCTIONS,
        asEP_OPTIMIZE_BYTECODE, asEP_BUILD_WITHOUT_LINE_CUES,
        asEP_ALLOW_UNSAFE_REFERENCES, asEP_COPY_SCRIPT_SECTIONS
    };
    for (auto property : properties) {
        uint32_t key = static_cast<uint32_t>(property);
        uint64_t value = engine->GetEngineProperty(property);
        for (unsigned i = 0; i != 4; ++i) hash_byte(hash, static_cast<uint8_t>(key >> (8 * i)));
        for (unsigned i = 0; i != 8; ++i) hash_byte(hash, static_cast<uint8_t>(value >> (8 * i)));
    }
    return hash;
}
void write_table(binary_writer &out, const std::vector<binary_writer> &records) {
    out.u32(count32(records.size()));
    for (const auto &record : records) out.record(record);
}
}

std::vector<uint8_t> build_snapshot(asnet_compiler *compiler, asCModule *module) {
    auto *engine = static_cast<asCScriptEngine *>(asnet_internal_engine(compiler));
    auto *identities = asnet_internal_identities(compiler);
    if (!module || !engine || module->m_engine != engine) throw std::invalid_argument("Invalid snapshot module");
    const uint32_t endian = 1;
    if (*reinterpret_cast<const uint8_t *>(&endian) != 1) throw std::runtime_error("Big-endian compiler images are not supported");
    snapshot_graph graph(compiler, engine, module, identities);

    for (asUINT i = 0; i < module->m_classTypes.GetLength(); ++i) graph.add_type(module->m_classTypes[i]);
    for (asUINT i = 0; i < module->m_enumTypes.GetLength(); ++i) graph.add_type(module->m_enumTypes[i]);
    for (asUINT i = 0; i < module->m_typeDefs.GetLength(); ++i) graph.add_type(module->m_typeDefs[i]);
    for (asUINT i = 0; i < module->m_funcDefs.GetLength(); ++i) graph.add_type(module->m_funcDefs[i]);
    for (asUINT i = 0; i < module->m_templateInstances.GetLength(); ++i) graph.add_type(module->m_templateInstances[i]);
    for (asUINT i = 0; i < module->m_externalTypes.GetLength(); ++i) graph.add_type(module->m_externalTypes[i]);
    for (asUINT i = 0; i < module->m_scriptFunctions.GetLength(); ++i) graph.add_function(module->m_scriptFunctions[i]);
    for (asUINT i = 0; i < module->m_externalFunctions.GetLength(); ++i) graph.add_function(module->m_externalFunctions[i]);

    std::vector<uint32_t> root_globals;
    for (auto it = module->m_scriptGlobals.List(); it; it++)
        root_globals.push_back(graph.add_global(*it));
    std::vector<int32_t> root_functions;
    for (auto it = module->m_globalFunctions.List(); it; it++)
        root_functions.push_back(graph.add_function(*it));
    std::vector<int32_t> root_imports;
    for (asUINT i = 0; i < module->m_bindInformations.GetLength(); ++i) {
        auto *binding = module->m_bindInformations[i];
        if (!binding || !binding->importedFunctionSignature) throw std::runtime_error("Invalid imported function metadata");
        root_imports.push_back(graph.add_function(binding->importedFunctionSignature));
    }

    std::vector<binary_writer> type_records, function_records, global_records;
    size_t ti = 0, fi = 0, gi = 0;
    while (ti < graph.types.size() || fi < graph.functions.size() || gi < graph.globals.size()) {
        binary_writer record;
        if (ti < graph.types.size()) {
            write_type_record(graph, graph.types[ti++], record);
            type_records.push_back(std::move(record));
        } else if (fi < graph.functions.size()) {
            write_function_record(graph, graph.functions[fi++], record);
            function_records.push_back(std::move(record));
        } else {
            write_global_record(graph, graph.globals[gi++], record);
            global_records.push_back(std::move(record));
        }
    }

    binary_writer out;
    static const char magic[] = "ASNM";
    static const char revision[] = "c81df254037524b18cd41a57805cfec76acd05bf";
    out.bytes(magic, 4);
    out.u32(1);
    out.u32(ANGELSCRIPT_VERSION);
    out.bytes(revision, 40);
    out.u32(sizeof(void *));
    out.u32(AS_SIZEOF_BOOL);
    out.u32(VALUE_OF_BOOLEAN_TRUE);
    out.u32(sizeof(asCScriptObject));
    out.u64(options_fingerprint(engine));
    out.u64(asnet_internal_registration_fingerprint(compiler));
    out.text(module->GetName());
    out.u32(count32(root_globals.size()));
    for (auto id : root_globals) out.u32(id);
    out.u32(count32(root_functions.size()));
    for (auto id : root_functions) out.i32(id);
    out.u32(count32(root_imports.size()));
    for (auto id : root_imports) out.i32(id);
    write_table(out, type_records);
    write_table(out, function_records);
    write_table(out, global_records);
    out.u32(count32(graph.constants.size()));
    for (const auto &value : graph.constants) out.blob(value.data(), value.size());
    return std::move(out.data);
}
}
