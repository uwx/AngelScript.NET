#include "asnet.h"
#include "system_identity.h"
#include "snapshot_graph.h"
#include "thread_lifetime.h"

#include "../vendor/sdk/angelscript/include/angelscript.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_module.h"
#include "../vendor/sdk/angelscript/source/as_objecttype.h"
#include "../vendor/sdk/angelscript/source/as_scriptobject.h"
#include "../vendor/sdk/add_on/scriptarray/scriptarray.h"
#include "../vendor/sdk/add_on/scriptstdstring/scriptstdstring.h"

#include <algorithm>
#include <climits>
#include <cstring>
#include <exception>
#include <memory>
#include <new>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>
extern "C" uint64_t asnet_internal_context_execution_count() noexcept;

struct asnet_snapshot { std::vector<uint8_t> data; };
struct asnet_message_record {
    std::string section;
    std::string message;
    int32_t row;
    int32_t column;
    int32_t kind;
};


struct asnet_compiler {
    asIScriptEngine *engine = nullptr;
    std::vector<std::unique_ptr<uint64_t>> bindings;
    std::unique_ptr<asnet_snapshot_detail::system_identities> system_identities;
    uint64_t registration_fingerprint = UINT64_C(14695981039346656037);
    std::string messages;
    std::vector<asnet_message_record> diagnostics;
    const char *fallback_message = nullptr;
    bool message_allocation_failed = false;
    bool message_error = false;
    bool has_registrations = false;
    bool frozen = false;
    bool poisoned = false;
    bool standard_library = false;

    ~asnet_compiler() {
        system_identities.reset();
        if (engine) engine->ShutDownAndRelease();
    }
};

namespace {
struct request_error : std::runtime_error { using std::runtime_error::runtime_error; };
struct compiler_error : std::runtime_error { using std::runtime_error::runtime_error; };
struct state_error : std::runtime_error { using std::runtime_error::runtime_error; };

void copy_diagnostic(asnet_diagnostic *diagnostic, const char *text, size_t length) noexcept {
    if (!diagnostic) return;
    diagnostic->length = static_cast<uint32_t>(std::min(length, static_cast<size_t>(UINT32_MAX)));
    if (diagnostic->data && diagnostic->capacity)
        std::memcpy(diagnostic->data, text, std::min(length, static_cast<size_t>(diagnostic->capacity)));
}

bool valid_diagnostic(asnet_diagnostic *diagnostic) noexcept {
    if (!diagnostic) return true;
    diagnostic->length = 0;
    return diagnostic->data || diagnostic->capacity == 0;
}

void retain_diagnostic(asnet_compiler *compiler, const char *message) noexcept {
    if (!compiler) return;
    try {
        compiler->messages = message;
        compiler->fallback_message = nullptr;
    } catch (...) {
        compiler->messages.clear();
        compiler->fallback_message = "Out of memory in native compiler bridge";
    }
}

void copy_retained_diagnostic(asnet_compiler *compiler, asnet_diagnostic *diagnostic) noexcept {
    if (compiler->fallback_message) {
        copy_diagnostic(diagnostic, compiler->fallback_message, std::strlen(compiler->fallback_message));
    } else {
        copy_diagnostic(diagnostic, compiler->messages.data(), compiler->messages.size());
    }
}

template<class F>
int32_t invoke(asnet_compiler *compiler, asnet_diagnostic *diagnostic, F &&action) noexcept {
    if (!valid_diagnostic(diagnostic)) return ASNET_INVALID_ARGUMENT;
    if (compiler) {
        compiler->messages.clear();
        compiler->diagnostics.clear();
        compiler->fallback_message = nullptr;
        compiler->message_allocation_failed = false;
        compiler->message_error = false;
    }
    try {
        action();
        if (compiler && compiler->message_allocation_failed) throw std::bad_alloc();
        if (compiler) copy_retained_diagnostic(compiler, diagnostic);
        return ASNET_OK;
    } catch (const std::bad_alloc &) {
        static const char message[] = "Out of memory in native compiler bridge";
        retain_diagnostic(compiler, message);
        if (compiler) copy_retained_diagnostic(compiler, diagnostic);
        else copy_diagnostic(diagnostic, message, sizeof(message) - 1);
        return ASNET_OUT_OF_MEMORY;
    } catch (const std::exception &error) {
        int32_t status = ASNET_INTERNAL_ERROR;
        if (dynamic_cast<const request_error *>(&error)) status = ASNET_INVALID_ARGUMENT;
        else if (dynamic_cast<const compiler_error *>(&error)) status = ASNET_COMPILER_ERROR;
        else if (dynamic_cast<const state_error *>(&error)) status = ASNET_INVALID_STATE;
        if (compiler && !compiler->messages.empty()) {
            copy_retained_diagnostic(compiler, diagnostic);
        } else {
            const char *message = error.what();
            retain_diagnostic(compiler, message);
            if (compiler) copy_retained_diagnostic(compiler, diagnostic);
            else copy_diagnostic(diagnostic, message, std::strlen(message));
        }
        return status;
    } catch (...) {
        static const char message[] = "Unknown exception in native compiler bridge";
        retain_diagnostic(compiler, message);
        if (compiler) copy_retained_diagnostic(compiler, diagnostic);
        else copy_diagnostic(diagnostic, message, sizeof(message) - 1);
        return ASNET_INTERNAL_ERROR;
    }
}

void message_callback(const asSMessageInfo *message, void *user) noexcept {
    auto *compiler = static_cast<asnet_compiler *>(user);
    try {
        compiler->diagnostics.push_back({message->section ? message->section : "",
                                         message->message ? message->message : "",
                                         message->row, message->col, message->type});
        compiler->messages += message->section ? message->section : "";
        compiler->messages += '(';
        compiler->messages += std::to_string(message->row);
        compiler->messages += ',';
        if (message->type == asMSGTYPE_ERROR) compiler->message_error = true;
        compiler->messages += std::to_string(message->col);
        compiler->messages += "): ";
        compiler->messages += message->type == asMSGTYPE_ERROR ? "error: " :
            message->type == asMSGTYPE_WARNING ? "warning: " : "info: ";
        compiler->messages += message->message ? message->message : "";
        compiler->messages += '\n';
    } catch (...) {
        compiler->message_allocation_failed = true;
    }
}

void generic_host_callback(asIScriptGeneric *) noexcept {
    asIScriptContext *context = asGetActiveContext();
    if (context) context->SetException("Compiler-only host callback was executed");
}

void check(int result, const char *operation) {
    if (result < 0) throw compiler_error(std::string(operation) + " failed (AngelScript error " + std::to_string(result) + ")");
}

class reader {
public:
    reader(const uint8_t *data, uint32_t length) : data_(data), length_(length) {
        if (!data && length) throw request_error("Null request with nonzero length");
    }
    uint32_t u32() {
        require(4);
        uint32_t value = uint32_t(data_[offset_]) | (uint32_t(data_[offset_ + 1]) << 8) |
            (uint32_t(data_[offset_ + 2]) << 16) | (uint32_t(data_[offset_ + 3]) << 24);
        offset_ += 4;
        return value;
    }
    uint64_t u64() { uint64_t low = u32(); return low | (uint64_t(u32()) << 32); }
    std::string str(bool nonempty, bool allow_nul = false) {
        uint32_t length = u32();
        require(length);
        if (nonempty && !length) throw request_error("Required string is empty");
        if (!allow_nul && length && std::memchr(data_ + offset_, 0, length))
            throw request_error("NUL in name or declaration");
        std::string result;
        if (length) result.assign(reinterpret_cast<const char *>(data_ + offset_), length);
        offset_ += length;
        return result;
    }
    void finish() const { if (offset_ != length_) throw request_error("Trailing bytes in request"); }
private:
    void require(size_t count) const {
        if (count > length_ - offset_) throw request_error("Truncated request");
    }
    const uint8_t *data_;
    size_t length_;
    size_t offset_ = 0;
};

struct registration {
    uint32_t kind;
    uint64_t value;
    uint64_t binding;
    std::string object;
    std::string declaration;
};

struct section { std::string name; std::string source; };

void version(reader &r) { if (r.u32() != 1) throw request_error("Unsupported request version"); }

void validate(const registration &record) {
    switch (record.kind) {
    case 1:
        if (record.object.empty() || !record.declaration.empty() ||
            record.value > INT_MAX) throw request_error("Invalid object type registration");
        break;
    case 2:
        if (record.object.empty() || record.declaration.empty() || record.binding || record.value > INT16_MAX)
            throw request_error("Invalid object property registration or offset exceeds 32767");
        break;
    case 3:
        if (!record.object.empty() || record.declaration.empty() || record.value || !record.binding)
            throw request_error("Invalid global function registration");
        break;
    case 4:
    case 5:
        if (record.object.empty() || record.declaration.empty() || !record.binding ||
            (record.kind == 4 && record.value) || (record.kind == 5 && record.value > INT_MAX))
            throw request_error("Invalid object function registration");
        break;
    case 6:
        if (!record.object.empty() || !record.declaration.empty() || record.value || record.binding)
            throw request_error("Invalid standard library registration");
        break;
    default: throw request_error("Unknown registration kind");
    }
}

struct module_guard {
    asIScriptEngine *engine;
    const std::string &name;
    bool committed = false;
    ~module_guard() { if (!committed) engine->DiscardModule(name.c_str()); }
};
}

asIScriptEngine *asnet_internal_engine(asnet_compiler *compiler) noexcept {
    return compiler ? compiler->engine : nullptr;
}
asIScriptModule *asnet_internal_module(asnet_compiler *compiler, const char *name) noexcept {
    return compiler && compiler->engine && name ? compiler->engine->GetModule(name, asGM_ONLY_IF_EXISTS) : nullptr;
}
bool asnet_internal_binding_id(const asnet_compiler *compiler, const void *auxiliary, uint64_t *binding_id) noexcept {
    if (!compiler || !auxiliary || !binding_id) return false;
    for (const auto &binding : compiler->bindings) {
        if (binding.get() == auxiliary) {
            *binding_id = *binding;
            return true;
        }
    }
    return false;
}

asnet_snapshot_detail::system_identities *asnet_internal_identities(asnet_compiler *compiler) noexcept {
    return compiler ? compiler->system_identities.get() : nullptr;
}

uint64_t asnet_internal_registration_fingerprint(const asnet_compiler *compiler) noexcept {
    return compiler ? compiler->registration_fingerprint : 0;
}

extern "C" {
uint64_t ASNET_CALL asnet_context_execution_count(void) {
    return asnet_internal_context_execution_count();
}

int32_t ASNET_CALL asnet_get_layout(asnet_compiler *compiler, asnet_layout *layout, asnet_diagnostic *diagnostic) {
    return invoke(compiler, diagnostic, [&] {
        if (!compiler || !layout) throw request_error("Invalid layout request");
        *layout = {static_cast<uint32_t>(sizeof(void *)), AS_SIZEOF_BOOL, VALUE_OF_BOOLEAN_TRUE,
                   static_cast<uint32_t>(sizeof(asCScriptObject))};
    });
}

int32_t ASNET_CALL asnet_read_diagnostic(asnet_compiler *compiler, asnet_diagnostic *diagnostic) {
    if (!compiler || !diagnostic || !valid_diagnostic(diagnostic)) return ASNET_INVALID_ARGUMENT;
    copy_retained_diagnostic(compiler, diagnostic);
    return ASNET_OK;
}

int32_t ASNET_CALL asnet_message_count(asnet_compiler *compiler, uint32_t *count) {
    if (!compiler || !count) return ASNET_INVALID_ARGUMENT;
    if (compiler->diagnostics.size() > UINT32_MAX) return ASNET_INTERNAL_ERROR;
    *count = static_cast<uint32_t>(compiler->diagnostics.size());
    return ASNET_OK;
}

int32_t ASNET_CALL asnet_message_at(asnet_compiler *compiler, uint32_t index, asnet_message_view *message) {
    if (!compiler || !message || index >= compiler->diagnostics.size()) return ASNET_INVALID_ARGUMENT;
    const auto &record = compiler->diagnostics[index];
    if (record.section.size() > UINT32_MAX || record.message.size() > UINT32_MAX) return ASNET_INTERNAL_ERROR;
    *message = {reinterpret_cast<const uint8_t *>(record.section.data()), static_cast<uint32_t>(record.section.size()),
                reinterpret_cast<const uint8_t *>(record.message.data()), static_cast<uint32_t>(record.message.size()),
                record.row, record.column, record.kind};
    return ASNET_OK;
}

int32_t ASNET_CALL asnet_create(asnet_compiler **out_compiler, asnet_diagnostic *diagnostic) {
    if (out_compiler) *out_compiler = nullptr;
    return invoke(nullptr, diagnostic, [&] {
        if (!out_compiler) throw request_error("Null compiler output");
        asnet_prepare_threads();
        auto compiler = std::make_unique<asnet_compiler>();
        compiler->engine = asCreateScriptEngine(ANGELSCRIPT_VERSION);
        if (!compiler->engine) throw compiler_error("Unable to create AngelScript 2.38.0 engine");
        compiler->system_identities = std::make_unique<asnet_snapshot_detail::system_identities>(
            compiler.get(), static_cast<asCScriptEngine *>(compiler->engine));
        check(compiler->engine->SetMessageCallback(asFUNCTION(message_callback), compiler.get(), asCALL_CDECL), "SetMessageCallback");
        check(compiler->engine->SetEngineProperty(asEP_INIT_GLOBAL_VARS_AFTER_BUILD, 0), "Disable global initialization");
        check(compiler->engine->SetEngineProperty(asEP_INCLUDE_JIT_INSTRUCTIONS, 0), "Disable JIT instructions");
        check(compiler->engine->SetEngineProperty(asEP_OPTIMIZE_BYTECODE, 1), "Enable bytecode optimization");
        check(compiler->engine->SetEngineProperty(asEP_BUILD_WITHOUT_LINE_CUES, 0), "Enable line cues");
        check(compiler->engine->SetEngineProperty(asEP_ALLOW_UNSAFE_REFERENCES, 0), "Disable unsafe references");
        check(compiler->engine->SetEngineProperty(asEP_COPY_SCRIPT_SECTIONS, 1), "Copy script sections");
        *out_compiler = compiler.release();
    });
}

int32_t ASNET_CALL asnet_register(asnet_compiler *compiler, const uint8_t *request, uint32_t length, asnet_diagnostic *diagnostic) {
    return invoke(compiler, diagnostic, [&] {
        if (!compiler) throw request_error("Null compiler");
        if (compiler->frozen || compiler->poisoned) throw state_error("Compiler registration is frozen or invalid");
        reader r(request, length);
        version(r);
        uint32_t count = r.u32();
        if (count > length / 28) throw request_error("Invalid registration count");
        std::vector<registration> records;
        records.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            registration record{r.u32(), r.u64(), r.u64(), r.str(false), r.str(false)};
            validate(record);
            records.push_back(std::move(record));
        }
        r.finish();
        struct registered_property { asCObjectType *owner; asCObjectProperty *property; std::string declaration; };
        std::vector<registered_property> properties;
        try {
            for (const auto &record : records) {
                int result = 0;
                switch (record.kind) {
                case 1:
                    result = compiler->engine->RegisterObjectType(record.object.c_str(), static_cast<int>(record.value), record.binding);
                    break;
                case 2:
                    result = compiler->engine->RegisterObjectProperty(record.object.c_str(), record.declaration.c_str(), static_cast<int>(record.value));
                    break;
                case 3: case 4: case 5: {
                    auto binding = std::make_unique<uint64_t>(record.binding);
                    uint64_t *auxiliary = binding.get();
                    compiler->bindings.push_back(std::move(binding));
                    if (record.kind == 3)
                        result = compiler->engine->RegisterGlobalFunction(record.declaration.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(generic_host_callback)), asCALL_GENERIC, auxiliary);
                    else if (record.kind == 4)
                        result = compiler->engine->RegisterObjectMethod(record.object.c_str(), record.declaration.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(generic_host_callback)), asCALL_GENERIC, auxiliary);
                    else
                        result = compiler->engine->RegisterObjectBehaviour(record.object.c_str(), static_cast<asEBehaviours>(record.value), record.declaration.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(generic_host_callback)), asCALL_GENERIC, auxiliary);
                    break;
                }
                case 6: {
                    if (compiler->has_registrations || compiler->standard_library)
                        throw state_error("Standard library must be registered before host bindings");
                    std::lock_guard<std::mutex> lock(asnet_addon_registration_mutex());
                    compiler->system_identities->begin_addon(asnet_snapshot_detail::addon::string);
                    RegisterStdString(compiler->engine);
                    compiler->system_identities->end_addon();
                    compiler->system_identities->begin_addon(asnet_snapshot_detail::addon::array);
                    RegisterScriptArray(compiler->engine, true);
                    compiler->system_identities->end_addon();
                    if (compiler->message_error) throw compiler_error("Standard library registration failed");
                    compiler->standard_library = true;
                    break;
                }
                }
                check(result, "Registration");
                if (record.kind == 2) {
                    auto *owner = static_cast<asCObjectType *>(compiler->engine->GetTypeInfoByDecl(record.object.c_str()));
                    if (!owner || static_cast<asUINT>(result) >= owner->properties.GetLength())
                        throw compiler_error("Unable to inspect registered property " + record.object + "::" + record.declaration);
                    properties.push_back({owner, owner->properties[result], record.declaration});
                }
                compiler->has_registrations = true;
                if (compiler->message_allocation_failed) throw std::bad_alloc();
            }
            // The native parser supplies the actual datatype; references occupy a
            // pointer slot, while value members and handles use their native size.
            for (const auto &entry : properties) {
                if (!(entry.owner->flags & asOBJ_VALUE)) continue;
                const auto &property = *entry.property;
                if (property.compositeOffset || property.isCompositeIndirect)
                    throw compiler_error("Unexpected composite property " + entry.declaration);
                const int size = property.type.IsReference() ? static_cast<int>(sizeof(void *)) : property.type.GetSizeInMemoryBytes();
                if (size <= 0 || property.byteOffset < 0 || property.byteOffset > entry.owner->size ||
                    size > entry.owner->size - property.byteOffset) {
                    std::string message = "Property " + std::string(entry.owner->name.AddressOf()) + "::" +
                        property.name.AddressOf() + " (" + entry.declaration + ") exceeds the registered value type size";
                    compiler->messages = message;
                    throw compiler_error(message);
                }
            }
        } catch (...) {
            compiler->poisoned = true;
            throw;
        }
        // FNV-1a over each complete request preceded by its little-endian
        // length; the managed registration side computes the same fingerprint.
        for (unsigned i = 0; i != 4; ++i) {
            compiler->registration_fingerprint ^= static_cast<uint8_t>(length >> (8 * i));
            compiler->registration_fingerprint *= UINT64_C(1099511628211);
        }
        for (uint32_t i = 0; i < length; ++i) {
            compiler->registration_fingerprint ^= request[i];
            compiler->registration_fingerprint *= UINT64_C(1099511628211);
        }
    });
}

int32_t ASNET_CALL asnet_compile(asnet_compiler *compiler, const uint8_t *request, uint32_t length, asnet_diagnostic *diagnostic) {
    return invoke(compiler, diagnostic, [&] {
        if (!compiler) throw request_error("Null compiler");
        if (compiler->poisoned) throw state_error("Compiler session is invalid after failed registration");
        compiler->frozen = true;
        reader r(request, length);
        version(r);
        std::string name = r.str(true);
        uint32_t count = r.u32();
        if (!count || count > length / 8) throw request_error("Invalid script section count");
        std::vector<section> sections;
        sections.reserve(count);
        for (uint32_t i = 0; i < count; ++i) sections.push_back({r.str(false), r.str(false, true)});
        r.finish();
        if (compiler->engine->GetModule(name.c_str(), asGM_ONLY_IF_EXISTS)) throw state_error("Module name is already in use");
        asIScriptModule *module = compiler->engine->GetModule(name.c_str(), asGM_CREATE_IF_NOT_EXISTS);
        if (!module) throw compiler_error("Unable to create script module");
        module_guard guard{compiler->engine, name};
        for (const auto &item : sections)
            check(module->AddScriptSection(item.name.c_str(), item.source.c_str(), item.source.size()), "AddScriptSection");
        check(module->Build(), "Build");
        if (compiler->message_allocation_failed) throw std::bad_alloc();
        guard.committed = true;
    });
}

int32_t ASNET_CALL asnet_discard_module(asnet_compiler *compiler, const uint8_t *module,
                                        uint32_t length, asnet_diagnostic *diagnostic) {
    return invoke(compiler, diagnostic, [&] {
        if (!compiler || !module || !length || std::memchr(module, 0, length))
            throw request_error("Invalid module name");
        std::string name(reinterpret_cast<const char *>(module), length);
        if (!compiler->engine->GetModule(name.c_str(), asGM_ONLY_IF_EXISTS))
            throw state_error("Module does not exist");
        check(compiler->engine->DiscardModule(name.c_str()), "DiscardModule");
    });
}

int32_t ASNET_CALL asnet_get_snapshot(asnet_compiler *compiler, const uint8_t *module,
                                      uint32_t length, asnet_snapshot **out_snapshot,
                                      const uint8_t **out_data, uint32_t *out_length,
                                      asnet_diagnostic *diagnostic) {
    if (out_snapshot) *out_snapshot = nullptr;
    if (out_data) *out_data = nullptr;
    if (out_length) *out_length = 0;
    return invoke(compiler, diagnostic, [&] {
        if (!compiler || !module || !length || std::memchr(module, 0, length) ||
            !out_snapshot || !out_data || !out_length)
            throw request_error("Invalid snapshot request");
        if (compiler->poisoned) throw state_error("Compiler session is invalid after failed registration");
        std::string name(reinterpret_cast<const char *>(module), length);
        auto *native_module = static_cast<asCModule *>(asnet_internal_module(compiler, name.c_str()));
        if (!native_module) throw state_error("Module does not exist");
        auto snapshot = std::make_unique<asnet_snapshot>();
        snapshot->data = asnet_snapshot_detail::build_snapshot(compiler, native_module);
        if (snapshot->data.size() > UINT32_MAX) throw std::length_error("Snapshot is too large");
        *out_length = static_cast<uint32_t>(snapshot->data.size());
        *out_data = snapshot->data.data();
        *out_snapshot = snapshot.release();
    });
}

int32_t ASNET_CALL asnet_free_snapshot(asnet_snapshot *snapshot, asnet_diagnostic *diagnostic) {
    return invoke(nullptr, diagnostic, [&] {
        if (!snapshot) throw request_error("Null snapshot");
        delete snapshot;
    });
}

int32_t ASNET_CALL asnet_destroy(asnet_compiler *compiler, asnet_diagnostic *diagnostic) {
    return invoke(nullptr, diagnostic, [&] { delete compiler; });
}
}
