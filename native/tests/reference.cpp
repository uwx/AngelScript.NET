#include "reference.h"
#include "../bridge/thread_lifetime.h"
#include "../vendor/sdk/angelscript/include/angelscript.h"
#include "../vendor/sdk/add_on/scriptarray/scriptarray.h"
#include "../vendor/sdk/add_on/scriptstdstring/scriptstdstring.h"
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdlib>
#include <limits>
#include <mutex>
#include <climits>
#include <cstring>
#include <exception>
#include <memory>
#include <new>
#include <stdexcept>
#include <string>
#include <vector>
#if defined(_WIN32)
#include <malloc.h>
#endif
struct allocation_counter {
    std::atomic<uint64_t> live{0}, allocated{0}, freed{0};
    std::atomic<size_t> references{1};
};
static void release_counter(allocation_counter *counter) noexcept {
    if (counter && counter->references.fetch_sub(1, std::memory_order_acq_rel) == 1) delete counter;
}
static thread_local allocation_counter *current_counter = nullptr;
struct allocation_scope {
    allocation_counter *previous;
    explicit allocation_scope(allocation_counter *counter) noexcept : previous(current_counter) { current_counter = counter; }
    ~allocation_scope() { current_counter = previous; }
};
struct alignas(std::max_align_t) allocation_header {
    allocation_counter *counter;
    size_t size;
};
static void *tracked_allocate(size_t size) noexcept {
    if (size > std::numeric_limits<size_t>::max() - sizeof(allocation_header)) return nullptr;
    auto *header = static_cast<allocation_header *>(std::malloc(sizeof(allocation_header) + size));
    if (!header) return nullptr;
    header->counter = current_counter;
    header->size = size;
    if (auto *counter = header->counter) {
        counter->references.fetch_add(1, std::memory_order_relaxed);
        counter->live.fetch_add(size, std::memory_order_relaxed);
        counter->allocated.fetch_add(size, std::memory_order_relaxed);
    }
    return header + 1;
}
static void tracked_free(void *memory) noexcept {
    if (!memory) return;
    auto *header = static_cast<allocation_header *>(memory) - 1;
    auto *counter = header->counter;
    if (counter) {
        counter->live.fetch_sub(header->size, std::memory_order_relaxed);
        counter->freed.fetch_add(header->size, std::memory_order_relaxed);
    }
    std::free(header);
    release_counter(counter);
}
// Size-aware global operator new/delete for this oracle module only. AngelScript's
// own allocations go through asSetGlobalMemoryFunctions above; C++ new is a
// separate path (STL containers, std::string buffers, std::regex state,
// std::stringstream, std::locale facets constructed in this module), so the two
// never count the same block twice. Both attribute bytes to the counter that is
// active on the allocating thread and release that counter reference on delete,
// so ownership survives an engine destroyed before its allocations.
#if defined(ASNET_REFERENCE_OPERATOR_NEW_ACCOUNTING)
namespace {
constexpr size_t operator_new_magic = 0x57454e5445534e41ULL; // "ANSE TNEW"
// magic is the field adjacent to the payload so a foreign block is classified by
// reading exactly one size_t before the pointer (malloc/_aligned_malloc always
// keep their own metadata there), never by trusting a larger prefix.
struct alignas(std::max_align_t) operator_new_header {
    void *raw;
    allocation_counter *counter;
    size_t size;
    size_t magic;
};
static_assert(sizeof(operator_new_header) == 32, "operator new header must stay two pointers wide");
static_assert(alignof(operator_new_header) == alignof(std::max_align_t), "operator new payload alignment");
void *accounted_new(size_t size, size_t alignment) noexcept {
    if (alignment < alignof(std::max_align_t)) alignment = alignof(std::max_align_t);
    const size_t max = std::numeric_limits<size_t>::max();
    if (size > max - sizeof(operator_new_header) - alignment - alignof(std::max_align_t)) return nullptr;
    auto *raw = static_cast<unsigned char *>(std::malloc(size + sizeof(operator_new_header) + alignment));
    if (!raw) return nullptr;
    const auto base = reinterpret_cast<uintptr_t>(raw) + sizeof(operator_new_header);
    const auto aligned = (base + (alignment - 1)) & ~static_cast<uintptr_t>(alignment - 1);
    auto *header = reinterpret_cast<operator_new_header *>(aligned - sizeof(operator_new_header));
    header->magic = operator_new_magic;
    header->size = size;
    header->counter = current_counter;
    header->raw = raw;
    if (auto *counter = header->counter) {
        counter->references.fetch_add(1, std::memory_order_relaxed);
        counter->live.fetch_add(size, std::memory_order_relaxed);
        counter->allocated.fetch_add(size, std::memory_order_relaxed);
    }
    return reinterpret_cast<void *>(aligned);
}
// A block this module did not allocate can still be released here: C++ treats
// replaceable operator new/delete as program-wide, so the linker may bind a
// foreign module's new expression to this definition. The magic word keeps such
// foreign blocks out of this module's counters, and they are released through
// the C run-time heap that MSVC's default operator new uses. Plain and aligned
// default allocations use different CRT heaps (_malloc/_aligned_malloc), which
// is why the delete form's alignment hint selects the matching release.
void accounted_delete(void *memory, bool aligned_hint) noexcept {
    if (!memory) return;
    auto *header = static_cast<operator_new_header *>(memory) - 1;
    if (header->magic != operator_new_magic) {
#if defined(_WIN32)
        if (aligned_hint) _aligned_free(memory); else std::free(memory);
#else
        (void)aligned_hint; std::free(memory);
#endif
        return;
    }
    header->magic = 0;
    auto *counter = header->counter;
    if (counter) {
        counter->live.fetch_sub(header->size, std::memory_order_relaxed);
        counter->freed.fetch_add(header->size, std::memory_order_relaxed);
    }
    std::free(header->raw);
    release_counter(counter);
}
[[noreturn]] void throw_bad_alloc() { throw std::bad_alloc(); }
}
void *operator new(size_t size) { void *p = accounted_new(size, 0); if (!p) throw_bad_alloc(); return p; }
void *operator new[](size_t size) { void *p = accounted_new(size, 0); if (!p) throw_bad_alloc(); return p; }
void *operator new(size_t size, const std::nothrow_t &) noexcept { return accounted_new(size, 0); }
void *operator new[](size_t size, const std::nothrow_t &) noexcept { return accounted_new(size, 0); }
void *operator new(size_t size, std::align_val_t alignment) { void *p = accounted_new(size, static_cast<size_t>(alignment)); if (!p) throw_bad_alloc(); return p; }
void *operator new[](size_t size, std::align_val_t alignment) { void *p = accounted_new(size, static_cast<size_t>(alignment)); if (!p) throw_bad_alloc(); return p; }
void *operator new(size_t size, std::align_val_t alignment, const std::nothrow_t &) noexcept { return accounted_new(size, static_cast<size_t>(alignment)); }
void *operator new[](size_t size, std::align_val_t alignment, const std::nothrow_t &) noexcept { return accounted_new(size, static_cast<size_t>(alignment)); }
void operator delete(void *memory) noexcept { accounted_delete(memory, false); }
void operator delete[](void *memory) noexcept { accounted_delete(memory, false); }
void operator delete(void *memory, size_t) noexcept { accounted_delete(memory, false); }
void operator delete[](void *memory, size_t) noexcept { accounted_delete(memory, false); }
void operator delete(void *memory, const std::nothrow_t &) noexcept { accounted_delete(memory, false); }
void operator delete[](void *memory, const std::nothrow_t &) noexcept { accounted_delete(memory, false); }
void operator delete(void *memory, std::align_val_t) noexcept { accounted_delete(memory, true); }
void operator delete[](void *memory, std::align_val_t) noexcept { accounted_delete(memory, true); }
void operator delete(void *memory, size_t, std::align_val_t) noexcept { accounted_delete(memory, true); }
void operator delete[](void *memory, size_t, std::align_val_t) noexcept { accounted_delete(memory, true); }
void operator delete(void *memory, std::align_val_t, const std::nothrow_t &) noexcept { accounted_delete(memory, true); }
void operator delete[](void *memory, std::align_val_t, const std::nothrow_t &) noexcept { accounted_delete(memory, true); }
#if defined(_DEBUG)
// /MDd new expressions call the CRT debug forms; they are separate replaceable
// functions, so a debug oracle build needs them to keep accounting complete.
void *operator new(size_t size, int, const char *, int) { void *p = accounted_new(size, 0); if (!p) throw_bad_alloc(); return p; }
void *operator new[](size_t size, int, const char *, int) { void *p = accounted_new(size, 0); if (!p) throw_bad_alloc(); return p; }
void operator delete(void *memory, int, const char *, int) noexcept { accounted_delete(memory, false); }
void operator delete[](void *memory, int, const char *, int) noexcept { accounted_delete(memory, false); }
#endif
#endif

static void prepare_allocator() {
    static std::once_flag once;
    std::call_once(once, [] {
        if (asSetGlobalMemoryFunctions(tracked_allocate, tracked_free) < 0)
            throw std::runtime_error("Unable to configure AngelScript allocator");
    });
}

struct binding;
struct asnet_ref_engine {
    asIScriptEngine *native = nullptr;
    allocation_counter *allocations = new allocation_counter();
    asnet_ref_callback callback = nullptr;
    void *user = nullptr;
    std::vector<std::unique_ptr<binding>> bindings;
    std::string diagnostic;
    const char *fallback = nullptr;
    unsigned contexts = 0;
    bool message_failed = false;
    bool message_error = false;
    bool frozen = false;
    ~asnet_ref_engine();
};
struct binding { asnet_ref_engine *owner; uint64_t id; };
asnet_ref_engine::~asnet_ref_engine() {
    allocation_scope scope(allocations);
    if (native) native->ShutDownAndRelease();
    release_counter(allocations);
}
struct asnet_ref_context {
    asnet_ref_engine *owner;
    asIScriptContext *native;
    asIScriptFunction *function = nullptr; // held by the prepared context
};
struct asnet_ref_call { asIScriptGeneric *native; };

namespace {
struct invalid : std::runtime_error { using std::runtime_error::runtime_error; };
void diagnostic(asnet_ref_engine *e, const char *message) noexcept {
    if (!e) return;
    try { e->diagnostic = message; e->fallback = nullptr; }
    catch (...) { e->fallback = "Out of memory in native reference oracle"; }
}
template<class F> int32_t invoke(asnet_ref_engine *e, F &&fn) noexcept {
    allocation_scope scope(e ? e->allocations : nullptr);
    if (e) { e->diagnostic.clear(); e->fallback = nullptr; e->message_failed = false; e->message_error = false; }
    try {
        fn();
        if (e && e->message_failed) throw std::bad_alloc();
        return ASNET_REF_OK;
    } catch (const std::bad_alloc &) {
        diagnostic(e, "Out of memory in native reference oracle"); return ASNET_REF_NOMEM;
    } catch (const invalid &x) {
        diagnostic(e, x.what()); return ASNET_REF_INVALID;
    } catch (const std::exception &x) {
        if (!e || e->diagnostic.empty()) diagnostic(e, x.what());
        return ASNET_REF_ERROR;
    } catch (...) {
        diagnostic(e, "Unknown native reference oracle exception"); return ASNET_REF_ERROR;
    }
}
std::string text(asnet_ref_text t, bool required, bool allow_nul = false) {
    if ((!t.data && t.length) || (required && !t.length)) throw invalid("Invalid text argument");
    if (!allow_nul && t.length && std::memchr(t.data, 0, t.length)) throw invalid("NUL in name or declaration");
    return t.length ? std::string(reinterpret_cast<const char *>(t.data), t.length) : std::string();
}
void check(int result, const char *operation) {
    if (result < 0) throw std::runtime_error(std::string(operation) + " failed (AngelScript error " + std::to_string(result) + ")");
}
void message_callback(const asSMessageInfo *m, void *user) noexcept {
    auto *e = static_cast<asnet_ref_engine *>(user);
    try {
        e->diagnostic += m->section ? m->section : "";
        e->diagnostic += '('; e->diagnostic += std::to_string(m->row);
        e->diagnostic += ','; e->diagnostic += std::to_string(m->col);
        e->diagnostic += "): ";
        e->diagnostic += m->type == asMSGTYPE_ERROR ? "error: " : m->type == asMSGTYPE_WARNING ? "warning: " : "info: ";
        e->diagnostic += m->message ? m->message : ""; e->diagnostic += '\n';
        if (m->type == asMSGTYPE_ERROR) e->message_error = true;
    } catch (...) { e->message_failed = true; }
}
void host_callback(asIScriptGeneric *generic) noexcept {
    auto *b = static_cast<binding *>(generic->GetAuxiliary());
    asIScriptContext *context = asGetActiveContext();
    try {
        if (!b || !b->owner->callback) {
            if (context) context->SetException("Native oracle host callback is not configured");
            return;
        }
        asnet_ref_call call{generic};
        uint8_t error[1024] = {};
        uint32_t length = 0;
        int32_t status = b->owner->callback(b->owner->user, b->id, &call, error, sizeof(error) - 1, &length);
        if (status && context) {
            length = std::min(length, static_cast<uint32_t>(sizeof(error) - 1));
            error[length] = 0;
            context->SetException(length ? reinterpret_cast<const char *>(error) : "Host callback failed");
        }
    } catch (...) {
        if (context) context->SetException("Native oracle host callback threw an exception");
    }
}
void require_engine(asnet_ref_engine *e) { if (!e || !e->native) throw invalid("Null engine"); }
void require_context(asnet_ref_context *c) { if (!c || !c->native) throw invalid("Null context"); }
void require_register(asnet_ref_engine *e) { require_engine(e); if (e->frozen) throw invalid("Registration is frozen after compilation"); }
uint32_t scalar_size(uint32_t kind) {
    switch (kind) { case ASNET_REF_BYTE: return 1; case ASNET_REF_WORD: return 2;
        case ASNET_REF_DWORD: return 4; case ASNET_REF_QWORD: return 8; default: return 0; }
}
bool reference_type(int id, asDWORD flags) { return (flags & asTM_INOUTREF) != 0 || (id & asTYPEID_OBJHANDLE) != 0; }
uint32_t type_size(asIScriptEngine *engine, int id) {
    if (id & asTYPEID_MASK_OBJECT) {
        auto *type = engine->GetTypeInfoById(id);
        if (!type) throw invalid("Unknown object type");
        return type->GetSize();
    }
    int size = engine->GetSizeOfPrimitiveType(id);
    if (size <= 0) {
        auto *type = engine->GetTypeInfoById(id);
        if (type && (type->GetFlags() & asOBJ_ENUM)) return 4;
        throw invalid("Unknown or void type");
    }
    return static_cast<uint32_t>(size);
}
void validate_value(asIScriptEngine *engine, int id, asDWORD flags, uint32_t kind, const void *value, uint32_t size) {
    if (kind == ASNET_REF_ADDRESS) {
        if (!reference_type(id, flags) || size != sizeof(void *)) throw invalid("Expected reference or handle");
        return;
    }
    if (!value || reference_type(id, flags)) throw invalid("Expected non-null by-value argument");
    if (kind == ASNET_REF_OBJECT) {
        if (!(id & asTYPEID_MASK_OBJECT) || size != type_size(engine, id)) throw invalid("Object size or type mismatch");
    } else if (!scalar_size(kind) || (id & asTYPEID_MASK_OBJECT) || size != scalar_size(kind) || size != type_size(engine, id)) {
        throw invalid("Scalar size or type mismatch");
    }
}
template<class T> T load(const void *p) { T v; std::memcpy(&v, p, sizeof(v)); return v; }
template<class T> void store(void *p, T v) { std::memcpy(p, &v, sizeof(v)); }
void execution_diagnostic(asnet_ref_engine *e, asIScriptContext *c) {
    int column = 0; const char *section = nullptr;
    int line = c->GetExceptionLineNumber(&column, &section);
    auto *function = c->GetExceptionFunction();
    e->diagnostic = section ? section : "";
    e->diagnostic += '('; e->diagnostic += std::to_string(line); e->diagnostic += ',';
    e->diagnostic += std::to_string(column); e->diagnostic += "): ";
    if (function) { e->diagnostic += function->GetDeclaration(); e->diagnostic += ": "; }
    const char *description = c->GetExceptionString();
    e->diagnostic += description ? description : "Script exception";
}
}

extern "C" {
int32_t ASNET_REF_CALL asnet_ref_create(asnet_ref_callback cb, void *user, asnet_ref_engine **out) {
    if (out) *out = nullptr;
    return invoke(nullptr, [&] {
        if (!out) throw invalid("Null engine output");
        prepare_allocator();
        asnet_prepare_threads();
        auto e = std::make_unique<asnet_ref_engine>();
        allocation_scope scope(e->allocations);
        e->callback = cb; e->user = user;
        e->native = asCreateScriptEngine(ANGELSCRIPT_VERSION);
        if (!e->native) throw std::runtime_error("Unable to create AngelScript engine");
        check(e->native->SetMessageCallback(asFUNCTION(message_callback), e.get(), asCALL_CDECL), "SetMessageCallback");
        check(e->native->SetEngineProperty(asEP_INCLUDE_JIT_INSTRUCTIONS, 0), "SetEngineProperty");
        check(e->native->SetEngineProperty(asEP_COPY_SCRIPT_SECTIONS, 1), "SetEngineProperty");
        {
            std::lock_guard<std::mutex> lock(asnet_addon_registration_mutex());
            RegisterStdString(e->native); RegisterScriptArray(e->native, true);
        }
        if (e->message_failed) throw std::bad_alloc();
        if (e->message_error) throw std::runtime_error("Standard library registration failed");
        *out = e.release();
    });
}
int32_t ASNET_REF_CALL asnet_ref_destroy(asnet_ref_engine *e) {
    if (!e) return ASNET_REF_INVALID;
    if (e->contexts) { diagnostic(e, "Destroy contexts before engine"); return ASNET_REF_INVALID; }
    try { delete e; return ASNET_REF_OK; }
    catch (...) { return ASNET_REF_ERROR; }
}
int32_t ASNET_REF_CALL asnet_ref_diagnostic(asnet_ref_engine *e, asnet_ref_text *out) {
    if (!e || !out) return ASNET_REF_INVALID;
    const char *p = e->fallback ? e->fallback : e->diagnostic.data();
    size_t n = e->fallback ? std::strlen(e->fallback) : e->diagnostic.size();
    out->data = reinterpret_cast<const uint8_t *>(p); out->length = static_cast<uint32_t>(std::min(n, size_t(UINT32_MAX)));
    return ASNET_REF_OK;
}
int32_t ASNET_REF_CALL asnet_ref_allocation_snapshot(asnet_ref_engine *e, asnet_ref_allocation_stats *out) {
    if (!e || !out) return ASNET_REF_INVALID;
    out->live_bytes = e->allocations->live.load(std::memory_order_relaxed);
    out->total_allocated_bytes = e->allocations->allocated.load(std::memory_order_relaxed);
    out->total_freed_bytes = e->allocations->freed.load(std::memory_order_relaxed);
    return ASNET_REF_OK;
}
int32_t ASNET_REF_CALL asnet_ref_register_type(asnet_ref_engine *e, asnet_ref_text name, uint32_t size, uint64_t flags) {
    return invoke(e, [&] { require_register(e); auto n = text(name, true); if (size > INT_MAX) throw invalid("Type size exceeds native limit"); check(e->native->RegisterObjectType(n.c_str(), static_cast<int>(size), flags), "RegisterObjectType"); });
}
int32_t ASNET_REF_CALL asnet_ref_register_property(asnet_ref_engine *e, asnet_ref_text type, asnet_ref_text declaration, uint32_t offset) {
    return invoke(e, [&] { require_register(e); auto t = text(type, true), d = text(declaration, true); if (offset > INT16_MAX) throw invalid("Property offset exceeds native limit"); check(e->native->RegisterObjectProperty(t.c_str(), d.c_str(), static_cast<int>(offset)), "RegisterObjectProperty"); });
}
int32_t ASNET_REF_CALL asnet_ref_register_function(asnet_ref_engine *e, uint32_t kind, asnet_ref_text type, asnet_ref_text decl, uint32_t behaviour, uint64_t id) {
    return invoke(e, [&] {
        require_register(e); auto t = text(type, kind != 3), d = text(decl, true);
        if (!id || !e->callback || (kind == 3 && (!t.empty() || behaviour)) || (kind == 4 && behaviour) || (kind != 3 && kind != 4 && kind != 5) || behaviour > INT_MAX) throw invalid("Invalid function registration");
        auto b = std::make_unique<binding>(); b->owner = e; b->id = id;
        binding *ptr = b.get(); e->bindings.push_back(std::move(b));
        int result = kind == 3 ? e->native->RegisterGlobalFunction(d.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(host_callback)), asCALL_GENERIC, ptr) :
            kind == 4 ? e->native->RegisterObjectMethod(t.c_str(), d.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(host_callback)), asCALL_GENERIC, ptr) :
            e->native->RegisterObjectBehaviour(t.c_str(), static_cast<asEBehaviours>(behaviour), d.c_str(), asFUNCTION(static_cast<asGENFUNC_t>(host_callback)), asCALL_GENERIC, ptr);
        check(result, "Register function");
    });
}
int32_t ASNET_REF_CALL asnet_ref_compile(asnet_ref_engine *e, asnet_ref_text module, const asnet_ref_section *sections, uint32_t count) {
    return invoke(e, [&] {
        require_engine(e); auto name = text(module, true); if (!sections || !count) throw invalid("At least one section is required");
        if (e->native->GetModule(name.c_str(), asGM_ONLY_IF_EXISTS)) throw invalid("Module already exists");
        e->frozen = true;
        asIScriptModule *m = e->native->GetModule(name.c_str(), asGM_ALWAYS_CREATE);
        if (!m) throw std::runtime_error("Could not create module");
        try {
            for (uint32_t i = 0; i < count; ++i) {
                auto n = text(sections[i].name, false), source = text(sections[i].source, false, true);
                check(m->AddScriptSection(n.c_str(), source.data(), source.size()), "AddScriptSection");
            }
            check(m->Build(), "Build");
        } catch (...) { e->native->DiscardModule(name.c_str()); throw; }
    });
}
int32_t ASNET_REF_CALL asnet_ref_manual_gc(asnet_ref_engine *e) {
    return invoke(e, [&] { require_engine(e); check(e->native->SetEngineProperty(asEP_AUTO_GARBAGE_COLLECT, 0), "Disable automatic GC"); });
}
int32_t ASNET_REF_CALL asnet_ref_collect(asnet_ref_engine *e) {
    return invoke(e, [&] { require_engine(e); check(e->native->GarbageCollect(asGC_FULL_CYCLE), "GarbageCollect"); });
}
int32_t ASNET_REF_CALL asnet_ref_context_create(asnet_ref_engine *e, asnet_ref_context **out) {
    if (out) *out = nullptr;
    return invoke(e, [&] { require_engine(e); if (!out) throw invalid("Null context output");
        auto c = std::make_unique<asnet_ref_context>(); c->owner = e; c->native = e->native->CreateContext();
        if (!c->native) throw std::bad_alloc(); ++e->contexts; *out = c.release(); });
}
int32_t ASNET_REF_CALL asnet_ref_context_destroy(asnet_ref_context *c) {
    auto *e = c ? c->owner : nullptr;
    return invoke(e, [&] { require_context(c); c->native->Release(); --e->contexts; delete c; });
}
int32_t ASNET_REF_CALL asnet_ref_unprepare(asnet_ref_context *c) {
    return invoke(c ? c->owner : nullptr, [&] { require_context(c);
        check(c->native->Unprepare(), "Unprepare"); c->function = nullptr; });
}
int32_t ASNET_REF_CALL asnet_ref_prepare(asnet_ref_context *c, asnet_ref_text module, asnet_ref_text decl) {
    return invoke(c ? c->owner : nullptr, [&] { require_context(c); auto m = text(module, true), d = text(decl, true);
        auto *mod = c->owner->native->GetModule(m.c_str(), asGM_ONLY_IF_EXISTS);
        if (!mod) throw invalid("Module not found"); auto *f = mod->GetFunctionByDecl(d.c_str()); if (!f) throw invalid("Function not found");
        c->function = nullptr; check(c->native->Prepare(f), "Prepare"); c->function = f; });
}
int32_t ASNET_REF_CALL asnet_ref_set_argument(asnet_ref_context *c, uint32_t index, uint32_t kind, const void *value, uint32_t size) {
    return invoke(c ? c->owner : nullptr, [&] { require_context(c); if (!c->function) throw invalid("Context is not prepared");
        int id; asDWORD flags; check(c->function->GetParam(index, &id, &flags), "GetParam");
        validate_value(c->owner->native, id, flags, kind, value, size); int result;
        switch (kind) { case ASNET_REF_BYTE: result = c->native->SetArgByte(index, load<uint8_t>(value)); break;
        case ASNET_REF_WORD: result = c->native->SetArgWord(index, load<uint16_t>(value)); break;
        case ASNET_REF_DWORD: result = c->native->SetArgDWord(index, load<uint32_t>(value)); break;
        case ASNET_REF_QWORD: result = c->native->SetArgQWord(index, load<uint64_t>(value)); break;
        case ASNET_REF_OBJECT: result = c->native->SetArgObject(index, const_cast<void *>(value)); break;
        default: result = c->native->SetArgAddress(index, const_cast<void *>(value)); break; }
        check(result, "Set argument"); });
}
int32_t ASNET_REF_CALL asnet_ref_execute(asnet_ref_context *c, int32_t *state) {
    return invoke(c ? c->owner : nullptr, [&] { require_context(c); if (!state || !c->function) throw invalid("Context is not prepared or state output is null");
        int result = c->native->Execute(); check(result, "Execute"); *state = result;
        if (result == asEXECUTION_EXCEPTION) execution_diagnostic(c->owner, c->native); });
}
int32_t ASNET_REF_CALL asnet_ref_get_return(asnet_ref_context *c, uint32_t kind, void *destination, uint32_t size) {
    return invoke(c ? c->owner : nullptr, [&] { require_context(c); if (!destination || !c->function || c->native->GetState() != asEXECUTION_FINISHED) throw invalid("No finished return value");
        asDWORD flags = 0; int id = c->function->GetReturnTypeId(&flags);
        validate_value(c->owner->native, id, flags, kind, destination, size);
        switch (kind) { case ASNET_REF_BYTE: store(destination, c->native->GetReturnByte()); break;
        case ASNET_REF_WORD: store(destination, c->native->GetReturnWord()); break;
        case ASNET_REF_DWORD: store(destination, c->native->GetReturnDWord()); break;
        case ASNET_REF_QWORD: store(destination, c->native->GetReturnQWord()); break;
        case ASNET_REF_OBJECT: {
            auto *type = c->owner->native->GetTypeInfoById(id);
            if (!type || !(type->GetFlags() & asOBJ_POD)) throw invalid("Raw object return requires a POD value type");
            void *p = c->native->GetReturnObject(); if (!p) throw std::runtime_error("Null object return");
            std::memcpy(destination, p, size); break;
        }
        default: store(destination, c->native->GetReturnAddress()); break; } });
}
int32_t ASNET_REF_CALL asnet_ref_call_argument(asnet_ref_call *call, uint32_t index, int32_t *id, uint32_t *flags, void **address) {
    try { if (!call || !call->native || !id || !flags || !address || index >= static_cast<uint32_t>(call->native->GetArgCount())) return ASNET_REF_INVALID;
        asDWORD f = 0; *id = call->native->GetArgTypeId(index, &f); *flags = f;
        *address = reference_type(*id, f) ? call->native->GetArgAddress(index) : call->native->GetAddressOfArg(index);
        return ASNET_REF_OK;
    } catch (...) { return ASNET_REF_ERROR; }
}
int32_t ASNET_REF_CALL asnet_ref_call_abort(asnet_ref_call *call) {
    try { if (!call || !call->native) return ASNET_REF_INVALID;
        auto *context = asGetActiveContext();
        if (!context || context->GetEngine() != call->native->GetEngine()) return ASNET_REF_INVALID;
        return context->Abort() < 0 ? ASNET_REF_ERROR : ASNET_REF_OK;
    } catch (...) { return ASNET_REF_ERROR; }
}
int32_t ASNET_REF_CALL asnet_ref_call_receiver(asnet_ref_call *call, int32_t *id, void **address) {
    try { if (!call || !call->native || !id || !address) return ASNET_REF_INVALID;
        *id = call->native->GetObjectTypeId(); *address = call->native->GetObject(); return ASNET_REF_OK;
    } catch (...) { return ASNET_REF_ERROR; }
}
int32_t ASNET_REF_CALL asnet_ref_call_return(asnet_ref_call *call, uint32_t kind, const void *value, uint32_t size) {
    try { if (!call || !call->native) return ASNET_REF_INVALID; asDWORD flags = 0;
        int id = call->native->GetReturnTypeId(&flags); validate_value(call->native->GetEngine(), id, flags, kind, value, size); int result;
        switch (kind) { case ASNET_REF_BYTE: result = call->native->SetReturnByte(load<uint8_t>(value)); break;
        case ASNET_REF_WORD: result = call->native->SetReturnWord(load<uint16_t>(value)); break;
        case ASNET_REF_DWORD: result = call->native->SetReturnDWord(load<uint32_t>(value)); break;
        case ASNET_REF_QWORD: result = call->native->SetReturnQWord(load<uint64_t>(value)); break;
        case ASNET_REF_OBJECT: result = call->native->SetReturnObject(const_cast<void *>(value)); break;
        default: result = call->native->SetReturnAddress(const_cast<void *>(value)); break; }
        return result < 0 ? ASNET_REF_ERROR : ASNET_REF_OK;
    } catch (const invalid &) { return ASNET_REF_INVALID; } catch (...) { return ASNET_REF_ERROR; }
}
}
