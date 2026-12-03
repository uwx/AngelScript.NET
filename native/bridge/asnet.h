#ifndef ASNET_H
#define ASNET_H

#include <stdint.h>

#if defined(_WIN32)
#if defined(ASNET_BUILD)
#define ASNET_API __declspec(dllexport)
#else
#define ASNET_API __declspec(dllimport)
#endif
#define ASNET_CALL __cdecl
#else
#define ASNET_API __attribute__((visibility("default")))
#define ASNET_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct asnet_compiler asnet_compiler;
typedef struct asnet_snapshot asnet_snapshot;

typedef enum asnet_status {
    ASNET_OK = 0,
    ASNET_INVALID_ARGUMENT = 1,
    ASNET_COMPILER_ERROR = 2,
    ASNET_INVALID_STATE = 3,
    ASNET_OUT_OF_MEMORY = 4,
    ASNET_INTERNAL_ERROR = 5
} asnet_status;

/* Caller-owned diagnostic storage. length receives the complete UTF-8 byte
   count, excluding any terminator. At most capacity bytes are copied; no NUL
   terminator is written. data may be NULL only if capacity is zero. Diagnostic
   storage is reset on each call. Callers must not alias it with request data.
   If length exceeds capacity, retrieve the complete result with
   asnet_read_diagnostic before making another call on the same compiler. */
typedef struct asnet_diagnostic {
    uint8_t *data;
    uint32_t capacity;
    uint32_t length;
} asnet_diagnostic;

typedef struct asnet_layout {
    uint32_t pointer_width;
    uint32_t boolean_size;
    uint32_t boolean_true;
    uint32_t script_object_header_size;
} asnet_layout;

/* Borrowed UTF-8 slices remain valid until the next operation on the compiler
   or its destruction. row and column use AngelScript's one-based positions;
   kind is asEMsgType from the pinned AngelScript version. */
typedef struct asnet_message_view {
    const uint8_t *section;
    uint32_t section_length;
    const uint8_t *message;
    uint32_t message_length;
    int32_t row;
    int32_t column;
    int32_t kind;
} asnet_message_view;

/* Requests use little-endian integers and length-prefixed UTF-8 strings:
   string = u32 byte count followed by exactly that many bytes. Names and
   declarations must be nonempty and contain no NUL. No alignment/padding.

   Registration request: u32 version (1), u32 record count, then records:
     u32 kind, u64 value, u64 binding_id, string object, string declaration
   Kinds:
     1: object type: object=name, declaration empty, value=logical size,
        binding_id=64-bit AngelScript object flags.
     2: object property: object=type, declaration=property, value=byte offset.
     3: global function: object empty, declaration=function, value=0.
     4: object method: object=type, declaration=method, value=0.
     5: object behaviour: object=type, declaration=behaviour, value=native
        asEBehaviours value.
     6: standard library: object and declaration empty, value=0, binding_id=0.
        Registers upstream string and default array add-ons; this must be the
        first registration record in the session.
   binding_id is opaque and must be nonzero for kinds 3-5, zero for 2 and 6.
   It is stored as a stable uint64_t address in the function's auxiliary data,
   available to the snapshot exporter via asIScriptFunction::GetAuxiliary().
   Object flags and behaviour constants are those of pinned AngelScript 2.38.0.
   Register all object types before members needing cross-type signatures.
   Each registration request validates registered value-property extents using
   AngelScript's resolved property types and the value type's logical size.
   Overlapping properties are allowed; an invalid extent poisons the session.

   Compile request: u32 version (1), string module name, u32 section count,
   followed by section count pairs of string section name, string source.
   Sources may contain NUL; section names may be empty but may not contain NUL.
   There must be at least one section. Duplicate module names are rejected and
   a failed build discards only the new module. Registration freezes on the
   first compile attempt. Registration failure after mutation poisons the
   compiler session.

   Compiler handles are thread-confined. Snapshots, when supported, own an
   immutable buffer independent of the compiler until asnet_free_snapshot.
   No API retains request or diagnostic pointers after returning. */
ASNET_API int32_t ASNET_CALL asnet_create(asnet_compiler **out_compiler, asnet_diagnostic *diagnostic);
/* Monotonic count of actual native context executions in this bridge's copy
   of AngelScript. The separate reference library has its own counter. */
ASNET_API uint64_t ASNET_CALL asnet_context_execution_count(void);
ASNET_API int32_t ASNET_CALL asnet_get_layout(asnet_compiler *compiler, asnet_layout *layout, asnet_diagnostic *diagnostic);
ASNET_API int32_t ASNET_CALL asnet_read_diagnostic(asnet_compiler *compiler, asnet_diagnostic *diagnostic);
ASNET_API int32_t ASNET_CALL asnet_message_count(asnet_compiler *compiler, uint32_t *count);
ASNET_API int32_t ASNET_CALL asnet_message_at(asnet_compiler *compiler, uint32_t index, asnet_message_view *message);
ASNET_API int32_t ASNET_CALL asnet_register(asnet_compiler *compiler, const uint8_t *request, uint32_t request_length, asnet_diagnostic *diagnostic);
ASNET_API int32_t ASNET_CALL asnet_compile(asnet_compiler *compiler, const uint8_t *request, uint32_t request_length, asnet_diagnostic *diagnostic);
/* Discard a native module when managed validation, linking or initialization
   failed. Published modules remain owned by the compiler session. */
ASNET_API int32_t ASNET_CALL asnet_discard_module(asnet_compiler *compiler, const uint8_t *module, uint32_t module_length, asnet_diagnostic *diagnostic);
/* Native compile success only means a module was built; the managed adapter
   must not publish it until snapshot export, validation and linking succeed.
   module is a UTF-8 name with explicit length; data/length refer to immutable
   snapshot-owned storage. */
ASNET_API int32_t ASNET_CALL asnet_get_snapshot(asnet_compiler *compiler, const uint8_t *module, uint32_t module_length, asnet_snapshot **out_snapshot, const uint8_t **out_data, uint32_t *out_length, asnet_diagnostic *diagnostic);
ASNET_API int32_t ASNET_CALL asnet_free_snapshot(asnet_snapshot *snapshot, asnet_diagnostic *diagnostic);
ASNET_API int32_t ASNET_CALL asnet_destroy(asnet_compiler *compiler, asnet_diagnostic *diagnostic);

#ifdef __cplusplus
}

class asIScriptEngine;
class asIScriptModule;
namespace asnet_snapshot_detail { class system_identities; }
/* Internal C++ integration for snapshot.cpp. Pointers remain owned by the
   compiler and must not be retained after its destruction. */
asIScriptEngine *asnet_internal_engine(asnet_compiler *compiler) noexcept;
asIScriptModule *asnet_internal_module(asnet_compiler *compiler, const char *name) noexcept;
bool asnet_internal_binding_id(const asnet_compiler *compiler, const void *auxiliary, uint64_t *binding_id) noexcept;
asnet_snapshot_detail::system_identities *asnet_internal_identities(asnet_compiler *compiler) noexcept;
uint64_t asnet_internal_registration_fingerprint(const asnet_compiler *compiler) noexcept;
#endif
#endif
