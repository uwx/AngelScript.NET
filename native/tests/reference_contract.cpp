#include "reference.h"
#include "angelscript.h"

#include <cstdint>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <string>

static asnet_ref_text text(const char *s) {
    return {reinterpret_cast<const uint8_t *>(s), static_cast<uint32_t>(std::strlen(s))};
}
static void check(int status) {
    if (status != ASNET_REF_OK) throw std::runtime_error("native reference error " + std::to_string(status));
}
static int32_t ASNET_REF_CALL callback(void *, uint64_t id, asnet_ref_call *call,
                                       uint8_t *error, uint32_t capacity, uint32_t *length) {
    if (id == 2) {
        const char *message = "host failure";
        *length = static_cast<uint32_t>(std::strlen(message));
        if (capacity >= *length) std::memcpy(error, message, *length);
        return 1;
    }
    if (id == 3 || id == 5) {
        int32_t type; uint32_t flags; void *a; void *b;
        if (asnet_ref_call_argument(call, 0, &type, &flags, &a) ||
            asnet_ref_call_argument(call, 1, &type, &flags, &b) || !a || a != b) return 1;
        if (id == 3) {
            ++*static_cast<int32_t *>(a);
            ++*static_cast<int32_t *>(b);
        } else {
            ++*static_cast<float *>(a);
            ++*static_cast<float *>(b);
        }
        return 0;
    }
    if (id != 1) return 1;
    int32_t type; uint32_t flags; void *argument;
    if (asnet_ref_call_argument(call, 0, &type, &flags, &argument) || !argument) return 1;
    int32_t value = *static_cast<int32_t *>(argument) * 2;
    return asnet_ref_call_return(call, ASNET_REF_DWORD, &value, sizeof(value));
}
int main() {
    asnet_ref_engine *engine = nullptr;
    asnet_ref_engine *other = nullptr;
    asnet_ref_context *context = nullptr;
    asnet_ref_context *other_context = nullptr;
    try {
        asnet_ref_allocation_stats before{}, after{}, other_before{}, other_after{};
        check(asnet_ref_create(callback, nullptr, &engine));
        check(asnet_ref_allocation_snapshot(engine, &before));
        if (!before.live_bytes || before.live_bytes != before.total_allocated_bytes - before.total_freed_bytes)
            throw std::runtime_error("invalid initial allocation accounting");
        check(asnet_ref_create(callback, nullptr, &other));
        check(asnet_ref_allocation_snapshot(other, &other_before));
        check(asnet_ref_register_type(engine, text("Vec3"), 12,
            asOBJ_VALUE | asOBJ_POD | asOBJ_APP_CLASS | asOBJ_APP_CLASS_ALLFLOATS));
        check(asnet_ref_register_property(engine, text("Vec3"), text("float x"), 0));
        check(asnet_ref_register_function(engine, 3, text(""), text("int twice(int)"), 0, 1));
        check(asnet_ref_register_function(engine, 3, text(""), text("void fail()"), 0, 2));
        check(asnet_ref_register_function(engine, 3, text(""), text("void bump(int &inout, int &inout)"), 0, 3));
        check(asnet_ref_register_function(engine, 3, text(""), text("void bumpVec(Vec3 &inout, Vec3 &inout)"), 0, 5));
        asnet_ref_section section{text("test"), text(
            "int sum(int n) { int r=0; for(int i=0;i<n;i++) r+=i; return r; } "
            "int call_host() { return twice(3); } "
            "int alias() { int x=1; bump(x,x); return x; } "
            "int vecAlias() { Vec3 v; v.x=1; bumpVec(v,v); return int(v.x); } "
            "void raises() { fail(); } "
            "string shared = \"allocator-shared-literal\"; "
            "array<int>@ held; "
            "void growArray() { @held = array<int>(100000); } "
            "void dropArray() { @held = null; }")};
        check(asnet_ref_compile(engine, text("test"), &section, 1));
        check(asnet_ref_context_create(engine, &context));
        check(asnet_ref_allocation_snapshot(engine, &after));
        if (after.total_allocated_bytes <= before.total_allocated_bytes ||
            after.live_bytes != after.total_allocated_bytes - after.total_freed_bytes)
            throw std::runtime_error("native allocations were not counted");
        // Array storage uses the add-on's default asAllocMem allocator. Keep
        // the array alive across calls so the buffer's attribution is visible.
        check(asnet_ref_prepare(context, text("test"), text("void growArray()")));
        asnet_ref_allocation_stats array_before{}, array_grown{}, array_dropped{};
        check(asnet_ref_allocation_snapshot(engine, &array_before));
        int32_t array_state = -1;
        check(asnet_ref_execute(context, &array_state));
        if (array_state != 0) throw std::runtime_error("array growth did not finish");
        check(asnet_ref_allocation_snapshot(engine, &array_grown));
        if (array_grown.live_bytes < array_before.live_bytes + 400000 ||
            array_grown.live_bytes != array_grown.total_allocated_bytes - array_grown.total_freed_bytes)
            throw std::runtime_error("array buffer allocation was not attributed");
        check(asnet_ref_allocation_snapshot(other, &other_after));
        if (other_before.live_bytes != other_after.live_bytes ||
            other_before.total_allocated_bytes != other_after.total_allocated_bytes ||
            other_before.total_freed_bytes != other_after.total_freed_bytes)
            throw std::runtime_error("array allocation was attributed to another engine");
        check(asnet_ref_prepare(context, text("test"), text("void dropArray()")));
        check(asnet_ref_execute(context, &array_state));
        if (array_state != 0) throw std::runtime_error("array release did not finish");
        check(asnet_ref_collect(engine));
        check(asnet_ref_allocation_snapshot(engine, &array_dropped));
        if (array_dropped.total_freed_bytes < array_grown.total_freed_bytes + 400000 ||
            array_dropped.live_bytes != array_dropped.total_allocated_bytes - array_dropped.total_freed_bytes)
            throw std::runtime_error("array buffer release was not attributed");
        check(asnet_ref_prepare(context, text("test"), text("int sum(int)")));
        int32_t input = 10, result = 0, state = -1;
        check(asnet_ref_set_argument(context, 0, ASNET_REF_DWORD, &input, sizeof(input)));
        check(asnet_ref_execute(context, &state));
        if (state != 0) throw std::runtime_error("sum did not finish");
        check(asnet_ref_get_return(context, ASNET_REF_DWORD, &result, sizeof(result)));
        if (result != 45) throw std::runtime_error("incorrect native sum");
        check(asnet_ref_prepare(context, text("test"), text("int call_host()")));
        check(asnet_ref_execute(context, &state));
        if (state != 0) throw std::runtime_error("host call did not finish");
        check(asnet_ref_get_return(context, ASNET_REF_DWORD, &result, sizeof(result)));
        if (result != 6) throw std::runtime_error("host callback result lost");
        check(asnet_ref_prepare(context, text("test"), text("int alias()")));
        check(asnet_ref_execute(context, &state));
        if (state != 0) throw std::runtime_error("alias did not finish");
        check(asnet_ref_get_return(context, ASNET_REF_DWORD, &result, sizeof(result)));
        if (result != 3) throw std::runtime_error("reference aliasing lost");
        check(asnet_ref_prepare(context, text("test"), text("int vecAlias()")));
        check(asnet_ref_execute(context, &state));
        if (state != 0) throw std::runtime_error("value alias did not finish");
        check(asnet_ref_get_return(context, ASNET_REF_DWORD, &result, sizeof(result)));
        if (result != 3) throw std::runtime_error("value reference aliasing lost");
        check(asnet_ref_prepare(context, text("test"), text("void raises()")));
        check(asnet_ref_execute(context, &state));
        if (state != 3) throw std::runtime_error("host exception was not propagated");
        asnet_ref_text diagnostic{}; check(asnet_ref_diagnostic(engine, &diagnostic));
        if (std::string(reinterpret_cast<const char *>(diagnostic.data), diagnostic.length).find("host failure") == std::string::npos)
            throw std::runtime_error("host exception diagnostic lost");
        check(asnet_ref_context_destroy(context)); context = nullptr;
        check(asnet_ref_allocation_snapshot(engine, &after));
        if (!after.total_freed_bytes || after.live_bytes != after.total_allocated_bytes - after.total_freed_bytes)
            throw std::runtime_error("native frees were not counted");
        check(asnet_ref_allocation_snapshot(other, &other_after));
        if (other_before.live_bytes != other_after.live_bytes ||
            other_before.total_allocated_bytes != other_after.total_allocated_bytes ||
            other_before.total_freed_bytes != other_after.total_freed_bytes)
            throw std::runtime_error("allocation counters leaked between engines");
        // Both engines use the add-on's shared string factory. Destroying the
        // first must not invalidate the second engine's constants or state.
        asnet_ref_section other_section{text("other"), text(
            "string shared = \"allocator-shared-literal\"; "
            "int verify() { string copy = shared; copy += \"x\"; "
            "return copy == \"allocator-shared-literalx\" ? 1 : 0; }")};
        check(asnet_ref_compile(other, text("other"), &other_section, 1));
        check(asnet_ref_context_create(other, &other_context));
        check(asnet_ref_prepare(other_context, text("other"), text("int verify()")));
        check(asnet_ref_destroy(engine)); engine = nullptr;
        check(asnet_ref_allocation_snapshot(other, &other_before));
        if (other_before.live_bytes != other_before.total_allocated_bytes - other_before.total_freed_bytes)
            throw std::runtime_error("surviving engine allocation accounting is invalid");
        check(asnet_ref_execute(other_context, &state));
        if (state != 0) throw std::runtime_error("surviving engine did not finish");
        check(asnet_ref_get_return(other_context, ASNET_REF_DWORD, &result, sizeof(result)));
        if (result != 1) throw std::runtime_error("surviving engine string was invalidated");
        check(asnet_ref_allocation_snapshot(other, &other_after));
        if (other_after.live_bytes != other_after.total_allocated_bytes - other_after.total_freed_bytes)
            throw std::runtime_error("surviving engine allocation accounting changed incorrectly");
        check(asnet_ref_context_destroy(other_context)); other_context = nullptr;
        check(asnet_ref_destroy(other)); other = nullptr;
        // A resizable array element may be invalidated during a callback.
        // The safe extension must reject it rather than expose a dangling ref.
        check(asnet_ref_create(callback, nullptr, &engine));
        check(asnet_ref_register_function(engine, 3, text(""), text("void bump(int &inout, int &inout)"), 0, 3));
        check(asnet_ref_register_function(engine, 3, text(""), text("int &hostref(int &inout)"), 0, 4));
        asnet_ref_section unsafe{text("unsafe"), text("void f() { array<int> a={1}; bump(a[0],a[0]); }")};
        if (asnet_ref_compile(engine, text("unsafe"), &unsafe, 1) != ASNET_REF_ERROR)
            throw std::runtime_error("array element was accepted as an inout argument");
        asnet_ref_section unsafeRef{text("unsafe-ref"), text("void f(array<int> &in a) { bump(a[0],a[0]); }")};
        if (asnet_ref_compile(engine, text("unsafe-ref"), &unsafeRef, 1) != ASNET_REF_ERROR)
            throw std::runtime_error("array reference element was accepted as an inout argument");
        asnet_ref_section escape{text("escape"), text("int &leak(int &inout x) { return x; }")};
        if (asnet_ref_compile(engine, text("escape"), &escape, 1) != ASNET_REF_ERROR)
            throw std::runtime_error("escaping local reference was accepted");
        asnet_ref_section indirect{text("indirect"), text("int &bad() { int x=1; return hostref(x); }")};
        if (asnet_ref_compile(engine, text("indirect"), &indirect, 1) != ASNET_REF_ERROR)
            throw std::runtime_error("host-returned local reference was accepted");
        check(asnet_ref_destroy(engine)); engine = nullptr;
        return 0;
    } catch (const std::exception &error) {
        if (engine) {
            asnet_ref_text diagnostic{};
            if (!asnet_ref_diagnostic(engine, &diagnostic) && diagnostic.data)
                std::cerr << std::string(reinterpret_cast<const char *>(diagnostic.data), diagnostic.length) << '\n';
        }
        std::cerr << error.what() << '\n';
        if (context) asnet_ref_context_destroy(context);
        if (other_context) asnet_ref_context_destroy(other_context);
        if (other) asnet_ref_destroy(other);
        if (engine) asnet_ref_destroy(engine);
        return 1;
    }
}
