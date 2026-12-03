#ifndef ASNET_SYSTEM_IDENTITY_H
#define ASNET_SYSTEM_IDENTITY_H

#include <cstdint>
#include <string>
#include <unordered_map>
#include <unordered_set>

struct asnet_compiler;
class asCScriptEngine;
class asCScriptFunction;

namespace asnet_snapshot_detail {

enum class system_kind : uint8_t { host = 1, intrinsic = 2, standard_library = 3 };
enum class intrinsic : uint64_t {
    object_construct = 1, object_copy, object_addref, object_release,
    object_weakref, object_gc_refcount, object_gc_setflag, object_gc_getflag,
    object_gc_enum, object_gc_release,
    function_addref, function_release, function_gc_refcount, function_gc_setflag,
    function_gc_getflag, function_gc_enum, function_gc_release, delegate_factory
};
enum class addon : uint8_t { string = 1, array = 2 };

struct system_identity {
    system_kind kind;
    uint64_t id;
};

// One instance per compiler, destroyed before its engine. Bracket each complete
// addon registration individually; do not interleave unrelated registrations.
// IDs for add-ons are FNV-1a-64 of the canonical key returned by addon_key:
// "asnet-addon-v1/" + decimal addon ID + "/" + fully qualified declaration.
// Hash collisions are rejected. Only these numeric IDs are image data; native
// pointers in this class are ephemeral compiler-side registration identities.
class system_identities {
public:
    system_identities(asnet_compiler *compiler, asCScriptEngine *engine);
    void begin_addon(addon which);
    void end_addon();
    system_identity classify(const asCScriptFunction *function) const;
    static std::string addon_key(addon which, const asCScriptFunction *function);
private:
    struct registration { system_identity identity; std::string key; };
    asnet_compiler *compiler_;
    asCScriptEngine *engine_;
    bool recording_ = false;
    addon addon_ = addon::string;
    std::unordered_set<const asCScriptFunction *> before_;
    std::unordered_map<const asCScriptFunction *, registration> registrations_;
    std::unordered_map<uint64_t, std::string> keys_;
};
}
#endif
