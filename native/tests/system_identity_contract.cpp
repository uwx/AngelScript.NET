#include "../bridge/asnet.h"
#include "../bridge/system_identity.h"
#include "../bridge/snapshot_graph.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_module.h"
#include "../vendor/sdk/angelscript/source/as_scriptfunction.h"

#include <cstdint>
#include <cstring>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

using namespace asnet_snapshot_detail;
static void u32(std::vector<uint8_t> &out, uint32_t v) { for (unsigned i=0; i<4; ++i) out.push_back(static_cast<uint8_t>(v >> (8*i))); }
static void u64(std::vector<uint8_t> &out, uint64_t v) { for (unsigned i=0; i<8; ++i) out.push_back(static_cast<uint8_t>(v >> (8*i))); }
static void text(std::vector<uint8_t> &out, const std::string &s) { u32(out, static_cast<uint32_t>(s.size())); out.insert(out.end(), s.begin(), s.end()); }
static void check(int status, asnet_diagnostic &d) {
    if (status) throw std::runtime_error(std::string(reinterpret_cast<char *>(d.data), d.length < d.capacity ? d.length : d.capacity));
}
int main() {
    asnet_compiler *compiler = nullptr;
    uint8_t bytes[8192]{}; asnet_diagnostic d{bytes, sizeof(bytes), 0};
    try {
        check(asnet_create(&compiler, &d), d);
        std::vector<uint8_t> registration;
        u32(registration, 1); u32(registration, 2);
        u32(registration, 6); u64(registration, 0); u64(registration, 0); text(registration, ""); text(registration, "");
        u32(registration, 3); u64(registration, 0); u64(registration, 42); text(registration, ""); text(registration, "int host(int)");
        check(asnet_register(compiler, registration.data(), static_cast<uint32_t>(registration.size()), &d), d);
        std::vector<uint8_t> request;
        u32(request, 1); text(request, "module"); u32(request, 1); text(request, "test");
        text(request, "int global = 7; class C { int x; } int f() { array<int> a={3,1,2}; a.sortAsc(); string s='hello'; return host(a[0]+s.length()+global); } int probe() { return 1; }");
        check(asnet_compile(compiler, request.data(), static_cast<uint32_t>(request.size()), &d), d);
        auto *engine = static_cast<asCScriptEngine *>(asnet_internal_engine(compiler));
        auto *identities = asnet_internal_identities(compiler);
        unsigned hosts = 0, builtins = 0, addons = 0;
        for (asUINT i=0; i<engine->scriptFunctions.GetLength(); ++i) {
            auto *function = engine->scriptFunctions[i];
            if (!function || function->funcType != asFUNC_SYSTEM) continue;
            auto identity = identities->classify(function);
            if (identity.kind == system_kind::host) { if (identity.id != 42) throw std::runtime_error("incorrect host identity"); ++hosts; }
            else if (identity.kind == system_kind::intrinsic) ++builtins;
            else if (identity.kind == system_kind::standard_library) ++addons;
        }
        if (!hosts || !builtins || !addons) throw std::runtime_error("missing function identity category");
        auto *module = static_cast<asCModule *>(asnet_internal_module(compiler, "module"));
        snapshot_graph graph(compiler, engine, module, identities);
        for (asUINT i=0; i<module->m_scriptFunctions.GetLength(); ++i)
            graph.add_function(module->m_scriptFunctions[i]);
        size_t relocations = 0;
        for (size_t i=0; i<graph.functions.size(); ++i) {
            auto *function = graph.functions[i];
            if (!function->scriptData) continue;
            auto code = relocate_bytecode(function->GetDeclaration(), function->scriptData->byteCode.AddressOf(),
                                          function->scriptData->byteCode.GetLength(), snapshot_graph::resolve_callback, &graph);
            relocations += code.relocations.size();
        }
        if (!relocations || graph.globals.empty() || graph.constants.empty())
            throw std::runtime_error("real module relocation missed a function, global or string constant");
        size_t ti = 0, fi = 0, gi = 0;
        while (ti < graph.types.size() || fi < graph.functions.size() || gi < graph.globals.size()) {
            if (ti < graph.types.size()) {
                binary_writer record;
                write_type_record(graph, graph.types[ti++], record);
                if (record.data.empty()) throw std::runtime_error("empty type record");
            } else if (fi < graph.functions.size()) {
                binary_writer record;
                write_function_record(graph, graph.functions[fi++], record);
                if (record.data.empty()) throw std::runtime_error("empty function record");
            } else {
                binary_writer record;
                write_global_record(graph, graph.globals[gi++], record);
                if (record.data.empty()) throw std::runtime_error("empty global record");
            }
        }
        auto before = asnet_context_execution_count();
        auto *context = engine->CreateContext();
        if (!context) throw std::runtime_error("failed to create probe context");
        auto *probe = module->GetFunctionByDecl("int probe()");
        if (!probe || context->Prepare(probe) < 0 || context->Execute() != asEXECUTION_FINISHED) {
            context->Release();
            throw std::runtime_error("failed to execute native instrumentation probe");
        }
        context->Release();
        if (asnet_context_execution_count() != before + 1)
            throw std::runtime_error("native execution counter did not increment");
        check(asnet_destroy(compiler, &d), d); compiler = nullptr;
        return 0;
    } catch (const std::exception &error) {
        std::cerr << error.what() << '\n';
        if (compiler) asnet_destroy(compiler, nullptr);
        return 1;
    }
}
