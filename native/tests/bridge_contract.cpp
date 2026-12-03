#include "../bridge/asnet.h"
#include "angelscript.h"

#include <cstdint>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
using bytes = std::vector<uint8_t>;

void u32(bytes &out, uint32_t value) {
    for (unsigned i = 0; i != 4; ++i) out.push_back(static_cast<uint8_t>(value >> (8 * i)));
}
void u64(bytes &out, uint64_t value) {
    for (unsigned i = 0; i != 8; ++i) out.push_back(static_cast<uint8_t>(value >> (8 * i)));
}
void text(bytes &out, const std::string &value) {
    u32(out, static_cast<uint32_t>(value.size()));
    out.insert(out.end(), value.begin(), value.end());
}
void record(bytes &out, uint32_t kind, uint64_t value, uint64_t id,
            const std::string &object, const std::string &declaration) {
    u32(out, kind); u64(out, value); u64(out, id); text(out, object); text(out, declaration);
}
struct diagnostic {
    uint8_t buffer[8192]{};
    asnet_diagnostic value{buffer, sizeof(buffer), 0};
    std::string message() const {
        return std::string(reinterpret_cast<const char *>(buffer),
                           value.length < sizeof(buffer) ? value.length : sizeof(buffer));
    }
};
void expect(int actual, int expected, const diagnostic &diag) {
    if (actual != expected) throw std::runtime_error("unexpected status " + std::to_string(actual) + ": " + diag.message());
}
bytes compile_request(const std::string &name, const std::string &source) {
    bytes out; u32(out, 1); text(out, name); u32(out, 1); text(out, "test"); text(out, source); return out;
}
void property_layout_contract() {
    asnet_compiler *compiler = nullptr;
    diagnostic diag;
    expect(asnet_create(&compiler, &diag.value), ASNET_OK, diag);
    try {
        const uint64_t flags = asOBJ_VALUE | asOBJ_POD | asOBJ_APP_CLASS;
        bytes valid; u32(valid, 1); u32(valid, 9);
        record(valid, 1, 5, flags, "Packed", "");
        record(valid, 1, 4, flags, "Union", "");
        record(valid, 1, 9, flags, "Nested", "");
        record(valid, 2, 0, 0, "Packed", "uint8 first");
        record(valid, 2, 1, 0, "Packed", "int second");
        record(valid, 2, 0, 0, "Union", "int bits");
        record(valid, 2, 0, 0, "Union", "float value");
        record(valid, 2, 0, 0, "Nested", "Packed packed");
        record(valid, 2, 5, 0, "Nested", "Union overlay");
        expect(asnet_register(compiler, valid.data(), static_cast<uint32_t>(valid.size()), &diag.value), ASNET_OK, diag);

        bytes invalid; u32(invalid, 1); u32(invalid, 2);
        record(invalid, 1, 3, flags, "Three", "");
        record(invalid, 2, 0, 0, "Three", "int overflow");
        expect(asnet_register(compiler, invalid.data(), static_cast<uint32_t>(invalid.size()), &diag.value), ASNET_COMPILER_ERROR, diag);
        if (diag.message().find("Three") == std::string::npos || diag.message().find("overflow") == std::string::npos)
            throw std::runtime_error("layout diagnostic omitted the type or property");
        auto request = compile_request("poisoned", "void f() {}");
        expect(asnet_compile(compiler, request.data(), static_cast<uint32_t>(request.size()), &diag.value), ASNET_INVALID_STATE, diag);
    } catch (...) {
        asnet_destroy(compiler, nullptr);
        throw;
    }
    expect(asnet_destroy(compiler, &diag.value), ASNET_OK, diag);
}
}

int main() {
    asnet_compiler *compiler = nullptr;
    asnet_snapshot *snapshot = nullptr;
    diagnostic diag;
    try {
        property_layout_contract();
        expect(asnet_create(&compiler, &diag.value), ASNET_OK, diag);
        bytes registration; u32(registration, 1); u32(registration, 6);
        record(registration, 6, 0, 0, "", "");
        record(registration, 3, 0, 1, "", "int host()");
        record(registration, 1, 12, asOBJ_VALUE | asOBJ_POD | asOBJ_APP_CLASS | asOBJ_APP_CLASS_ALLFLOATS, "Vec3", "");
        record(registration, 2, 0, 0, "Vec3", "float x");
        record(registration, 5, asBEHAVE_CONSTRUCT, 2, "Vec3", "void f()");
        record(registration, 4, 0, 3, "Vec3", "void bump()");
        expect(asnet_register(compiler, registration.data(), static_cast<uint32_t>(registration.size()), &diag.value), ASNET_OK, diag);
        auto compile = [&](const std::string &name, const std::string &source, int expected) {
            auto request = compile_request(name, source);
            expect(asnet_compile(compiler, request.data(), static_cast<uint32_t>(request.size()), &diag.value), expected, diag);
        };
        // A compiler-only callback raises if native global initialization runs.
        compile("ok", "int g = host(); int f() { Vec3 v; v.x = 1; v.bump(); return g; }", ASNET_OK);
        auto invalid = compile_request("bad", "int broken( {");
        uint8_t short_buffer[3]{};
        asnet_diagnostic short_diag{short_buffer, sizeof(short_buffer), 0};
        expect(asnet_compile(compiler, invalid.data(), static_cast<uint32_t>(invalid.size()), &short_diag), ASNET_COMPILER_ERROR, diag);
        if (short_diag.length <= sizeof(short_buffer)) throw std::runtime_error("diagnostic was not truncated");
        expect(asnet_read_diagnostic(compiler, &diag.value), ASNET_OK, diag);
        if (diag.value.length != short_diag.length || diag.message().find("error") == std::string::npos)
            throw std::runtime_error("full compiler diagnostic was not retained");
        compile("ok", "int f() { return 1; }", ASNET_INVALID_STATE);
        compile("bad", "int f() { return 1; }", ASNET_OK);
        const uint8_t *image = nullptr;
        uint32_t image_length = 0;
        const uint8_t module[] = {'o', 'k'};
        expect(asnet_get_snapshot(compiler, module, sizeof(module), &snapshot, &image, &image_length, &diag.value), ASNET_OK, diag);
        if (!snapshot || !image || image_length < 84 || std::memcmp(image, "ASNM", 4) != 0)
            throw std::runtime_error("invalid snapshot header");
        auto *finished = compiler;
        compiler = nullptr;
        expect(asnet_destroy(finished, &diag.value), ASNET_OK, diag);
        if (std::memcmp(image, "ASNM", 4) != 0) throw std::runtime_error("snapshot did not survive compiler disposal");
        expect(asnet_free_snapshot(snapshot, &diag.value), ASNET_OK, diag);
        snapshot = nullptr;
        return 0;
    } catch (const std::exception &error) {
        std::cerr << error.what() << '\n';
        if (snapshot) asnet_free_snapshot(snapshot, nullptr);
        if (compiler) asnet_destroy(compiler, nullptr);
        return 1;
    }
}
