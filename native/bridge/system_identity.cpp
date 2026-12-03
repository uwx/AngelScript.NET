#include "system_identity.h"
#include "asnet.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_scriptfunction.h"
#include "../vendor/sdk/angelscript/source/as_objecttype.h"
#include "../vendor/sdk/angelscript/source/as_callfunc.h"

#include <stdexcept>

namespace asnet_snapshot_detail {
namespace {
uint64_t hash_key(const std::string &key) {
    uint64_t hash = UINT64_C(14695981039346656037);
    for (unsigned char c : key) { hash ^= c; hash *= UINT64_C(1099511628211); }
    return hash;
}

[[noreturn]] void unknown(const asCScriptFunction *f) {
    throw std::runtime_error(std::string("Unclassified system function: ") +
        (f ? f->GetDeclaration(true, true, false) : "<null>"));
}

bool intrinsic_id(const asSTypeBehaviour &b, int id, bool object, intrinsic &out) {
    if (!id) return false;
    if (object && id == b.construct) out = intrinsic::object_construct;
    else if (object && id == b.copy) out = intrinsic::object_copy;
    else if (object && id == b.getWeakRefFlag) out = intrinsic::object_weakref;
    else if (id == b.addref) out = object ? intrinsic::object_addref : intrinsic::function_addref;
    else if (id == b.release) out = object ? intrinsic::object_release : intrinsic::function_release;
    else if (id == b.gcGetRefCount) out = object ? intrinsic::object_gc_refcount : intrinsic::function_gc_refcount;
    else if (id == b.gcSetFlag) out = object ? intrinsic::object_gc_setflag : intrinsic::function_gc_setflag;
    else if (id == b.gcGetFlag) out = object ? intrinsic::object_gc_getflag : intrinsic::function_gc_getflag;
    else if (id == b.gcEnumReferences) out = object ? intrinsic::object_gc_enum : intrinsic::function_gc_enum;
    else if (id == b.gcReleaseAllReferences) out = object ? intrinsic::object_gc_release : intrinsic::function_gc_release;
    else return false;
    return true;
}

// Template instance methods are copied position-for-position by the engine.
// A reference template's real factories become its constructors; the script
// factory stubs themselves are ordinary bytecode, not system functions.
int original_for_instance(const asCObjectType *instance, const asCObjectType *base, int id) {
    for (asUINT i = 0; i < instance->methods.GetLength() && i < base->methods.GetLength(); ++i)
        if (instance->methods[i] == id) return base->methods[i];
    const auto &sources = (base->flags & asOBJ_REF) ? base->beh.factories : base->beh.constructors;
    for (asUINT i = 0; i < instance->beh.constructors.GetLength() && i < sources.GetLength(); ++i)
        if (instance->beh.constructors[i] == id) return sources[i];
    if (id == instance->beh.destruct && id) return base->beh.destruct;
    if (id == instance->beh.copy && id) return base->beh.copy;
    if (id == instance->beh.gcEnumReferences && id) return base->beh.gcEnumReferences;
    if (id == instance->beh.gcReleaseAllReferences && id) return base->beh.gcReleaseAllReferences;
    return 0;
}
}

system_identities::system_identities(asnet_compiler *compiler, asCScriptEngine *engine)
    : compiler_(compiler), engine_(engine) {
    if (!compiler || !engine) throw std::invalid_argument("Null compiler or engine for system identities");
}

std::string system_identities::addon_key(addon which, const asCScriptFunction *f) {
    if (!f) throw std::invalid_argument("Null add-on function");
    return std::string("asnet-addon-v1/") + std::to_string(static_cast<unsigned>(which)) + "/" +
        f->GetDeclaration(true, true, false);
}

void system_identities::begin_addon(addon which) {
    if (recording_) throw std::logic_error("Add-on registration already in progress");
    before_.clear();
    for (asUINT i = 0; i < engine_->scriptFunctions.GetLength(); ++i)
        if (engine_->scriptFunctions[i]) before_.insert(engine_->scriptFunctions[i]);
    addon_ = which;
    recording_ = true;
}

void system_identities::end_addon() {
    if (!recording_) throw std::logic_error("No add-on registration in progress");
    for (asUINT i = 0; i < engine_->scriptFunctions.GetLength(); ++i) {
        asCScriptFunction *f = engine_->scriptFunctions[i];
        if (!f || (f->funcType != asFUNC_SYSTEM && f->funcType != asFUNC_TEMPLATE) || before_.count(f)) continue;
        std::string key = addon_key(addon_, f);
        uint64_t id = hash_key(key);
        auto existing = keys_.find(id);
        if (existing != keys_.end() && existing->second != key)
            throw std::runtime_error("Add-on operation identity collision: " + key + " and " + existing->second);
        if (existing != keys_.end())
            throw std::runtime_error("Duplicate add-on operation identity: " + key);
        keys_.emplace(id, key);
        registrations_.emplace(f, registration{{system_kind::standard_library, id}, std::move(key)});
    }
    before_.clear();
    recording_ = false;
}

system_identity system_identities::classify(const asCScriptFunction *f) const {
    if (!f || f->engine != engine_ || f->funcType != asFUNC_SYSTEM || recording_) unknown(f);
    uint64_t binding = 0;
    if (asnet_internal_binding_id(compiler_, f->GetAuxiliary(), &binding))
        return {system_kind::host, binding};
    intrinsic value;
    if (intrinsic_id(engine_->scriptTypeBehaviours.beh, f->id, true, value) ||
        intrinsic_id(engine_->functionBehaviours.beh, f->id, false, value))
        return {system_kind::intrinsic, static_cast<uint64_t>(value)};
    // The engine registers exactly one internal delegate factory under this
    // inaccessible identifier; compare its actual registered identity.
    if (f == engine_->registeredGlobalFuncs.GetFirst(engine_->nameSpaces[0], DELEGATE_FACTORY))
        return {system_kind::intrinsic, static_cast<uint64_t>(intrinsic::delegate_factory)};
    auto found = registrations_.find(f);
    if (found != registrations_.end()) return found->second.identity;

    const asCObjectType *instance = f->objectType;
    if (instance && engine_->generatedTemplateTypes.Exists(const_cast<asCObjectType *>(instance))) {
        for (asUINT i = 0; i < engine_->registeredTemplateTypes.GetLength(); ++i) {
            const asCObjectType *base = engine_->registeredTemplateTypes[i];
            if (base->name != instance->name || base->nameSpace != instance->nameSpace) continue;
            int id = original_for_instance(instance, base, f->id);
            if (id > 0 && static_cast<asUINT>(id) < engine_->scriptFunctions.GetLength()) {
                found = registrations_.find(engine_->scriptFunctions[id]);
                if (found != registrations_.end()) return found->second.identity;
            }
        }
    }
    // Generated global template functions copy the original call interface.
    // Restrict the search to the engine's own template instance and template
    // registration lists and reject ambiguous matches.
    if (engine_->generatedTemplateFunctionInstances.Exists(const_cast<asCScriptFunction *>(f)) && f->sysFuncIntf) {
        const registration *match = nullptr;
        for (asUINT i = 0; i < engine_->registeredTemplateGlobalFuncs.GetLength(); ++i) {
            const asCScriptFunction *base = engine_->registeredTemplateGlobalFuncs[i];
            if (!base || !base->sysFuncIntf || base->name != f->name || base->nameSpace != f->nameSpace ||
                base->sysFuncIntf->func != f->sysFuncIntf->func) continue;
            found = registrations_.find(base);
            if (found == registrations_.end()) continue;
            if (match) unknown(f);
            match = &found->second;
        }
        if (match) return match->identity;
    }
    unknown(f);
}
}
