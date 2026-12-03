// Native-only benchmark worker for the AngelScript reference oracle.
//
// This executable is a separate process from the managed benchmark. It links
// the test-only `angelscript_net_reference` DLL, compiles the exact same eight
// fixture functions and Vec3 host registration used by the managed benchmark,
// and reports timings/checksums through JSON. Process private bytes are
// sampled with GetProcessMemoryInfo(PrivateUsage): this is process private
// memory growth, not AngelScript allocator accounting. It includes the DLL
// image working set touching, the CRT/heap, add-on storage and OS alignment
// effects inside this process. It is never presented as allocator bytes.
#include "reference.h"
#include "angelscript.h"

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iomanip>
#include <iostream>
#include <locale>
#include <stdexcept>
#include <string>
#include <vector>

#ifdef _WIN32
# include <windows.h>
# include <psapi.h>
#endif

namespace {

struct failure : std::runtime_error {
    using std::runtime_error::runtime_error;
};

// Semantically identical to the fixture source in
// benchmarks/AngelScript.Benchmarks/Program.cs (same functions and values;
// line endings may differ, which does not affect results). The module and
// section are both named "bench", matching the managed fixture compilation.
const char *const kSource =
    "int arithmetic() { int x=0; for(int i=0;i<200;i++) x+=i*3; return x; }\n"
    "int branches() { int x=0; for(int i=0;i<200;i++) { if(i%3==0) x+=i; else if(i%3==1) x-=i; else x+=2; } return x; }\n"
    "int add(int x) { return x+1; }\n"
    "int calls() { int x=0; for(int i=0;i<100;i++) x=add(x); return x; }\n"
    "int recurse(int n) { if(n==0) return 0; return 1+recurse(n-1); }\n"
    "int recursion() { return recurse(100); }\n"
    "interface Counter { int get(); }\n"
    "class Number : Counter { int value; Number(int x) { value=x; } int get() { return value; } }\n"
    "int objects() { Counter@ c=Number(7); int x=0; for(int i=0;i<50;i++) x+=c.get(); return x; }\n"
    "int interop() { Vec3 v; v.x=1; v.y=2; v.z=3; for(int i=0;i<100;i++) { v=Shift(v); BumpVector(v); } return int(v.x+v.y+v.z); }\n"
    "int strings() { string s=\"hello\"; for(int i=0;i<20;i++) s+=\"x\"; return int(s.length()); }\n"
    "int arrays() { array<int> a={3,1,2,5,4}; a.sortAsc(); int x=0; for(uint i=0;i<a.length();i++) x+=a[i]; return x; }\n";

const char *const kFixtures[] = {
    "arithmetic", "branches", "calls", "recursion",
    "objects", "interop", "strings", "arrays",
};
constexpr size_t kFixtureCount = sizeof(kFixtures) / sizeof(kFixtures[0]);

asnet_ref_text text(const char *value) {
    return {reinterpret_cast<const uint8_t *>(value), static_cast<uint32_t>(std::strlen(value))};
}

std::string diagnostic(asnet_ref_engine *engine, int status) {
    std::string message = "native reference error " + std::to_string(status);
    asnet_ref_text textValue{};
    if (engine && asnet_ref_diagnostic(engine, &textValue) == ASNET_REF_OK &&
        textValue.data && textValue.length) {
        message += ": ";
        message.append(reinterpret_cast<const char *>(textValue.data), textValue.length);
    }
    return message;
}

void require(int status, asnet_ref_engine *engine, const char *operation) {
    if (status != ASNET_REF_OK)
        throw failure(std::string(operation) + " failed: " + diagnostic(engine, status));
}

int32_t ASNET_REF_CALL host_callback(void *, uint64_t binding, asnet_ref_call *call,
                                     uint8_t *error, uint32_t capacity, uint32_t *error_length) {
    const auto fail = [&](const char *message) -> int32_t {
        if (error_length) *error_length = 0;
        if (message && error && capacity) {
            uint32_t length = static_cast<uint32_t>(std::strlen(message));
            if (length > capacity) length = capacity;
            std::memcpy(error, message, length);
            if (error_length) *error_length = length;
        }
        return 1;
    };
    if (!call) return fail("missing host call");
    int32_t type = 0;
    uint32_t flags = 0;
    void *address = nullptr;
    if (asnet_ref_call_argument(call, 0, &type, &flags, &address) != ASNET_REF_OK || !address)
        return fail("missing Vec3 argument");
    (void)type;
    (void)flags;
    auto *value = static_cast<float *>(address);
    if (binding == 1) { // Shift(Vec3) by value; managed BenchmarkVectorApi.Shift
        float result[3] = {value[0] + 1.0f, value[1] + 1.0f, value[2] + 1.0f};
        return asnet_ref_call_return(call, ASNET_REF_OBJECT, result, sizeof(result)) == ASNET_REF_OK
            ? 0 : fail("Shift return failed");
    }
    if (binding == 2) { // BumpVector(Vec3 &inout); managed BenchmarkVectorApi.BumpVector
        value[0] += 1.0f;
        value[1] += 1.0f;
        value[2] += 1.0f;
        return 0;
    }
    return fail("unknown binding");
}

int64_t process_private_bytes() {
#ifdef _WIN32
    PROCESS_MEMORY_COUNTERS_EX counters{};
    counters.cb = static_cast<DWORD>(sizeof(counters));
    if (!GetProcessMemoryInfo(GetCurrentProcess(),
            reinterpret_cast<PROCESS_MEMORY_COUNTERS *>(&counters), static_cast<DWORD>(sizeof(counters))))
        return -1;
    return static_cast<int64_t>(counters.PrivateUsage);
#else
    return -1;
#endif
}

using clock_type = std::chrono::steady_clock;

double milliseconds_since(clock_type::time_point start) {
    return std::chrono::duration<double, std::milli>(clock_type::now() - start).count();
}

double nanoseconds_between(clock_type::time_point start, clock_type::time_point end) {
    return std::chrono::duration<double, std::nano>(end - start).count();
}

struct fixture_runner {
    asnet_ref_engine *engine = nullptr;
    asnet_ref_context *context = nullptr;
    asnet_ref_text module = text("bench");
    std::string declaration;
    asnet_ref_text declaration_text{};

    void select(const char *name) {
        declaration = std::string("int ") + name + "()";
        declaration_text = {reinterpret_cast<const uint8_t *>(declaration.data()),
                            static_cast<uint32_t>(declaration.size())};
    }

    int32_t invoke_once() {
        require(asnet_ref_prepare(context, module, declaration_text), engine, "asnet_ref_prepare");
        int32_t state = -1;
        require(asnet_ref_execute(context, &state), engine, "asnet_ref_execute");
        if (state != 0) {
            std::string message = "script execution state " + std::to_string(state);
            asnet_ref_text detail{};
            if (asnet_ref_diagnostic(engine, &detail) == ASNET_REF_OK && detail.data && detail.length)
                message += ": " + std::string(reinterpret_cast<const char *>(detail.data), detail.length);
            throw failure(message);
        }
        int32_t result = 0;
        require(asnet_ref_get_return(context, ASNET_REF_DWORD, &result, sizeof(result)),
                engine, "asnet_ref_get_return");
        return result;
    }
};

struct sample_result {
    double nanoseconds_per_operation;
    uint64_t checksum;
    int64_t private_byte_growth;
};

sample_result measure(fixture_runner &runner) {
    const int64_t before = process_private_bytes();
    const auto start = clock_type::now();
    int64_t count = 0;
    uint64_t checksum = 0;
    do {
        for (int i = 0; i < 16; ++i) {
            const int32_t value = runner.invoke_once();
            checksum += static_cast<uint32_t>(value);
            ++count;
        }
    } while (milliseconds_since(start) < 100.0);
    const auto end = clock_type::now();
    const int64_t after = process_private_bytes();
    // Never fabricate a zero growth value: if the OS counter is unreadable the
    // benchmark must fail rather than report a plausible-looking number.
    if (before < 0 || after < 0)
        throw failure("GetProcessMemoryInfo(PrivateUsage) failed during measurement");
    return {nanoseconds_between(start, end) / static_cast<double>(count), checksum, after - before};
}

double median(std::vector<double> values) {
    std::sort(values.begin(), values.end());
    const size_t middle = values.size() / 2;
    return values.size() % 2 == 0 ? (values[middle - 1] + values[middle]) / 2.0 : values[middle];
}

struct fixture_result {
    std::string fixture;
    double nanoseconds_per_operation;
    double operations_per_second;
    uint64_t checksum;
    double native_memory_growth_bytes;
    int32_t result;
};

struct options {
    std::string backend = "native";
    int warmup = 10;
    int samples = 20;
    std::string json;
};

int parse_integer(const std::string &option, const std::string &value, int minimum) {
    size_t consumed = 0;
    int parsed = 0;
    try {
        parsed = std::stoi(value, &consumed);
    } catch (const std::exception &) {
        throw failure("Invalid integer for " + option + ": " + value);
    }
    if (consumed != value.size() || parsed < minimum)
        throw failure("Invalid value for " + option + ": " + value);
    return parsed;
}

options parse_options(int argc, char **argv) {
    options parsed;
    bool saw_json = false;
    for (int i = 1; i < argc; ++i) {
        const std::string key = argv[i];
        if (i + 1 >= argc) throw failure("Missing value for " + key);
        const std::string value = argv[++i];
        if (key == "--backend") parsed.backend = value;
        else if (key == "--warmup") parsed.warmup = parse_integer(key, value, 0);
        else if (key == "--samples") parsed.samples = parse_integer(key, value, 1);
        else if (key == "--json") { parsed.json = value; saw_json = true; }
        else throw failure("Unknown option " + key);
    }
    if (parsed.backend != "native")
        throw failure("This worker only measures the native backend; received --backend " + parsed.backend);
    if (!saw_json || parsed.json.empty()) throw failure("Missing required --json <path>");
    return parsed;
}

void write_json(const std::string &path, const std::vector<fixture_result> &results, uint64_t checksum,
                int64_t private_start, int64_t private_end) {
    std::filesystem::path destination(path);
    if (destination.has_parent_path())
        std::filesystem::create_directories(destination.parent_path());
    std::ofstream out(destination, std::ios::binary | std::ios::trunc);
    if (!out) throw failure("Unable to open JSON output: " + path);
    out.imbue(std::locale::classic());
    out << std::setprecision(17);
    out << "{\n";
    out << "  \"backend\": \"native\",\n";
    out << "  \"checksum\": " << checksum << ",\n";
    out << "  \"nativeMemoryGrowthSource\": \"process private bytes (GetProcessMemoryInfo PrivateUsage) delta per sample\",\n";
    out << "  \"nativeMemoryGrowthNote\": \"Process private bytes of this native worker process. Includes DLL image/heap/CRT/OS allocator effects and is not AngelScript allocator accounting.\",\n";
    out << "  \"processPrivateBytesAtStart\": " << private_start << ",\n";
    out << "  \"processPrivateBytesAtEnd\": " << private_end << ",\n";
    out << "  \"processPrivateBytesTotalGrowth\": " << (private_end - private_start) << ",\n";
    out << "  \"results\": [\n";
    for (size_t i = 0; i < results.size(); ++i) {
        const auto &result = results[i];
        out << "    {\n";
        out << "      \"backend\": \"native\",\n";
        out << "      \"fixture\": \"" << result.fixture << "\",\n";
        out << "      \"medianNsPerOperation\": " << result.nanoseconds_per_operation << ",\n";
        out << "      \"operationsPerSecond\": " << result.operations_per_second << ",\n";
        out << "      \"checksum\": " << result.checksum << ",\n";
        out << "      \"nativeMemoryGrowthBytes\": " << result.native_memory_growth_bytes << ",\n";
        out << "      \"nativeMemoryGrowthSource\": \"process private bytes (GetProcessMemoryInfo PrivateUsage) delta per sample\",\n";
        out << "      \"result\": " << result.result << "\n";
        out << "    }" << (i + 1 == results.size() ? "\n" : ",\n");
    }
    out << "  ]\n";
    out << "}\n";
    if (!out) throw failure("Unable to write JSON output: " + path);
}

struct engine_owner {
    asnet_ref_engine *engine = nullptr;
    ~engine_owner() { if (engine) asnet_ref_destroy(engine); }
};

void register_vec3(asnet_ref_engine *engine) {
    // Matches the managed [ScriptValueType("Vec3")] layout: 12 bytes of POD
    // float payload registered as an app class with three float properties.
    require(asnet_ref_register_type(engine, text("Vec3"), 12,
            asOBJ_VALUE | asOBJ_POD | asOBJ_APP_CLASS), engine, "RegisterObjectType(Vec3)");
    require(asnet_ref_register_property(engine, text("Vec3"), text("float x"), 0),
            engine, "RegisterObjectProperty(Vec3.x)");
    require(asnet_ref_register_property(engine, text("Vec3"), text("float y"), 4),
            engine, "RegisterObjectProperty(Vec3.y)");
    require(asnet_ref_register_property(engine, text("Vec3"), text("float z"), 8),
            engine, "RegisterObjectProperty(Vec3.z)");
    require(asnet_ref_register_function(engine, 3, text(""), text("Vec3 Shift(Vec3)"), 0, 1),
            engine, "RegisterGlobalFunction(Shift)");
    require(asnet_ref_register_function(engine, 3, text(""), text("void BumpVector(Vec3 &inout)"), 0, 2),
            engine, "RegisterGlobalFunction(BumpVector)");
}

int run(const options &parsed) {
#ifdef _WIN32
    if (process_private_bytes() < 0) throw failure("GetProcessMemoryInfo(PrivateUsage) is unavailable");
#else
    throw failure("The native benchmark worker requires Windows GetProcessMemoryInfo(PrivateUsage)");
#endif
    engine_owner engine_guard;
    require(asnet_ref_create(&host_callback, nullptr, &engine_guard.engine), nullptr, "asnet_ref_create");
    register_vec3(engine_guard.engine);

    const asnet_ref_section section{text("bench"), text(kSource)};
    require(asnet_ref_compile(engine_guard.engine, text("bench"), &section, 1),
            engine_guard.engine, "asnet_ref_compile");

    asnet_ref_context *context = nullptr;
    require(asnet_ref_context_create(engine_guard.engine, &context), engine_guard.engine,
            "asnet_ref_context_create");
    struct context_guard {
        asnet_ref_context *context;
        ~context_guard() { if (context) asnet_ref_context_destroy(context); }
    } context_owner{context};
    (void)context_owner;

    fixture_runner runner;
    runner.engine = engine_guard.engine;
    runner.context = context;

    const int64_t private_start = process_private_bytes();
    if (private_start < 0) throw failure("GetProcessMemoryInfo(PrivateUsage) failed at the start of the run");
    std::vector<fixture_result> results;
    results.reserve(kFixtureCount);
    uint64_t total_checksum = 0;
    for (const char *fixture : kFixtures) {
        runner.select(fixture);
        const int32_t result = runner.invoke_once();
        if (std::strcmp(fixture, "interop") == 0 && result != 606)
            throw failure("native interop returned " + std::to_string(result) + ", expected 606");

        uint64_t checksum = 0;
        for (int i = 0; i < parsed.warmup; ++i) measure(runner);

        std::vector<double> times;
        std::vector<double> growth;
        times.reserve(parsed.samples);
        growth.reserve(parsed.samples);
        for (int i = 0; i < parsed.samples; ++i) {
            const sample_result sample = measure(runner);
            checksum += sample.checksum;
            times.push_back(sample.nanoseconds_per_operation);
            growth.push_back(static_cast<double>(sample.private_byte_growth));
        }
        const double ns = median(std::move(times));
        results.push_back({fixture, ns, 1'000'000'000.0 / ns, checksum,
                           median(std::move(growth)), result});
        total_checksum += checksum;
    }

    const int64_t private_end = process_private_bytes();
    if (private_end < 0) throw failure("GetProcessMemoryInfo(PrivateUsage) failed at the end of the run");
    write_json(parsed.json, results, total_checksum, private_start, private_end);
    return 0;
}

} // namespace

int main(int argc, char **argv) {
    try {
        return run(parse_options(argc, argv));
    } catch (const std::exception &error) {
        std::cerr << "asnet_bench_worker: " << error.what() << "\n";
        return 1;
    } catch (...) {
        std::cerr << "asnet_bench_worker: unknown failure\n";
        return 1;
    }
}
