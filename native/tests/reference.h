#ifndef ASNET_REFERENCE_H
#define ASNET_REFERENCE_H
#include <stdint.h>

#if defined(_WIN32)
# if defined(ASNET_REFERENCE_BUILD)
#  define ASNET_REF_API __declspec(dllexport)
# else
#  define ASNET_REF_API __declspec(dllimport)
# endif
# define ASNET_REF_CALL __cdecl
#else
# define ASNET_REF_API __attribute__((visibility("default")))
# define ASNET_REF_CALL
#endif

#ifdef __cplusplus
extern "C" {
#endif

typedef struct asnet_ref_engine asnet_ref_engine;
typedef struct asnet_ref_context asnet_ref_context;
typedef struct asnet_ref_call asnet_ref_call;
typedef struct asnet_ref_text { const uint8_t *data; uint32_t length; } asnet_ref_text;
typedef struct asnet_ref_section { asnet_ref_text name, source; } asnet_ref_section;
/* Requested bytes passing through this oracle DLL's AngelScript allocator.
   The default scriptarray allocator uses this path, including array buffers.
   This is not total native memory: it excludes allocator overhead, C++ new,
   STL storage (including std::string payloads, string caches and regex state),
   and allocations made outside a scoped oracle call. Shared upstream objects
   are attributed to the engine active when they were allocated, not divided
   among engines. Values are cumulative since engine creation. */
typedef struct asnet_ref_allocation_stats {
    uint64_t live_bytes, total_allocated_bytes, total_freed_bytes;
} asnet_ref_allocation_stats;
/* Byte/word/dword/qword include signed integers and floating point bit patterns.
   OBJECT is an AngelScript value object, ADDRESS is a reference or handle.
   ADDRESS points to caller-owned storage for references and must remain live
   through execution. For handles it is the object pointer itself. */
enum asnet_ref_kind { ASNET_REF_BYTE=1, ASNET_REF_WORD=2, ASNET_REF_DWORD=3,
    ASNET_REF_QWORD=4, ASNET_REF_OBJECT=5, ASNET_REF_ADDRESS=6 };
enum asnet_ref_status { ASNET_REF_OK=0, ASNET_REF_INVALID=1,
    ASNET_REF_ERROR=2, ASNET_REF_NOMEM=3 };
/* Callback returns zero on success, otherwise a script exception is raised.
   On failure write an optional UTF-8 message (without needing a terminator) to
   error[0..capacity); set *error_length to its byte length. The callback must
   catch managed exceptions before returning across the unmanaged boundary.
   call and all pointers obtained from it expire when the callback returns. */
typedef int32_t (ASNET_REF_CALL *asnet_ref_callback)(void *user, uint64_t binding_id,
    asnet_ref_call *call, uint8_t *error, uint32_t capacity, uint32_t *error_length);

/* Thread-confined handles; no callback may destroy its engine/context. Text is
   UTF-8 and need not be NUL-terminated. Except script source, it cannot contain
   NUL. All inputs are borrowed only for the duration of a call. Diagnostics
   belong to the engine and remain valid until its next API call (including a
   context or callback accessor); retrieve immediately after an error. Contexts
   must be destroyed before their engine. No C++ exception crosses this ABI. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_create(asnet_ref_callback callback, void *user, asnet_ref_engine **engine);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_destroy(asnet_ref_engine *engine);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_diagnostic(asnet_ref_engine *engine, asnet_ref_text *text);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_allocation_snapshot(asnet_ref_engine *, asnet_ref_allocation_stats *);
/* Registration flags/behaviour are pinned AngelScript 2.38.0 constants. Register
   all types first. Add-ons are registered exactly once by create. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_register_type(asnet_ref_engine *, asnet_ref_text name, uint32_t size, uint64_t flags);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_register_property(asnet_ref_engine *, asnet_ref_text type, asnet_ref_text declaration, uint32_t offset);
/* kind: 3 global, 4 method, 5 behaviour. binding_id must be nonzero. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_register_function(asnet_ref_engine *, uint32_t kind, asnet_ref_text type, asnet_ref_text declaration, uint32_t behaviour, uint64_t binding_id);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_compile(asnet_ref_engine *, asnet_ref_text module, const asnet_ref_section *sections, uint32_t count);
/* Disable automatic collection and run a complete synchronous GC cycle. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_manual_gc(asnet_ref_engine *);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_collect(asnet_ref_engine *);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_context_create(asnet_ref_engine *, asnet_ref_context **);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_context_destroy(asnet_ref_context *);
/* Unprepare performs the native context's pending stack cleanup. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_unprepare(asnet_ref_context *);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_prepare(asnet_ref_context *, asnet_ref_text module, asnet_ref_text declaration);
/* size must match scalar kind; OBJECT is copied by AngelScript and size must
   equal the declared type size. ADDRESS uses value as the pointer itself and
   size must equal sizeof(void*). */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_set_argument(asnet_ref_context *, uint32_t index, uint32_t kind, const void *value, uint32_t size);
/* execution_state receives native asEContextState (0 finished, 1 suspended,
   2 aborted, 3 exception). Exception detail is in diagnostic. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_execute(asnet_ref_context *, int32_t *execution_state);
/* Copy primitive/POD value-object return bytes to caller memory. Non-POD
   objects cannot safely be copied as bytes and are rejected. For ADDRESS,
   destination receives a pointer borrowed until the context is prepared again
   or destroyed. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_get_return(asnet_ref_context *, uint32_t kind, void *destination, uint32_t size);
/* Callback argument address: scalar and value object point at actual storage;
   references resolve to the referenced storage (preserving aliasing), including
   references to handle slots; by-value handles return the object pointer.
   type_id and flags are native values. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_call_argument(asnet_ref_call *, uint32_t index, int32_t *type_id, uint32_t *flags, void **address);
/* Request abortion of the active context from within this callback. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_call_abort(asnet_ref_call *);
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_call_receiver(asnet_ref_call *, int32_t *type_id, void **address);
/* Scalar value is read from value; OBJECT copies the object using native type
   semantics. ADDRESS passes value itself as the returned reference/handle. */
ASNET_REF_API int32_t ASNET_REF_CALL asnet_ref_call_return(asnet_ref_call *, uint32_t kind, const void *value, uint32_t size);
#ifdef __cplusplus
}
#endif
#endif
