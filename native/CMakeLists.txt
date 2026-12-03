cmake_minimum_required(VERSION 3.20)
project(AngelScriptNet LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(BUILD_SHARED_LIBS OFF CACHE BOOL "Build shared library" FORCE)
set(AS_DISABLE_INSTALL ON CACHE BOOL "Disable upstream installation" FORCE)
find_package(Threads REQUIRED)
add_subdirectory(vendor/sdk/angelscript/projects/cmake upstream)

# Keep the differential oracle uninstrumented and give the compiler bridge
# its own instrumented copy of the same upstream sources.
get_target_property(asnet_upstream_sources angelscript SOURCES)
get_target_property(asnet_upstream_dir angelscript SOURCE_DIR)
set(asnet_instrumented_sources)
foreach(source IN LISTS asnet_upstream_sources)
    if(NOT IS_ABSOLUTE "${source}")
        get_filename_component(source "${asnet_upstream_dir}/${source}" ABSOLUTE)
    endif()
    list(APPEND asnet_instrumented_sources "${source}")
endforeach()
add_library(angelscript_instrumented STATIC ${asnet_instrumented_sources})
target_include_directories(angelscript_instrumented PUBLIC vendor/sdk/angelscript/include)
foreach(property INCLUDE_DIRECTORIES COMPILE_DEFINITIONS COMPILE_OPTIONS LINK_LIBRARIES POSITION_INDEPENDENT_CODE)
    get_target_property(value angelscript ${property})
    if(value)
        set_property(TARGET angelscript_instrumented PROPERTY ${property} "${value}")
    endif()
endforeach()
target_compile_definitions(angelscript_instrumented PRIVATE ASNET_CONTEXT_INSTRUMENTATION)

add_library(asnet_compiler_addons STATIC
    vendor/sdk/add_on/scriptarray/scriptarray.cpp
    vendor/sdk/add_on/scriptstdstring/scriptstdstring.cpp)
target_include_directories(asnet_compiler_addons PRIVATE vendor/sdk/angelscript/include)
target_link_libraries(asnet_compiler_addons PUBLIC angelscript_instrumented)

add_library(asnet_addons STATIC
    vendor/sdk/add_on/scriptarray/scriptarray.cpp
    vendor/sdk/add_on/scriptstdstring/scriptstdstring.cpp)
target_link_libraries(asnet_addons PUBLIC angelscript)

add_library(angelscript_net SHARED
    bridge/asnet.cpp bridge/snapshot.cpp bridge/system_identity.cpp
    bridge/snapshot_graph.cpp bridge/snapshot_types.cpp bridge/snapshot_functions.cpp)
target_include_directories(angelscript_net PRIVATE vendor/sdk/angelscript/source)
target_compile_definitions(angelscript_net PRIVATE ASNET_BUILD NOMINMAX)
target_link_libraries(angelscript_net PRIVATE asnet_compiler_addons)
set_target_properties(angelscript_net PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>")

include(CTest)
if(BUILD_TESTING)
    add_library(angelscript_net_reference SHARED tests/reference.cpp)
    target_compile_definitions(angelscript_net_reference PRIVATE
        ASNET_REFERENCE_BUILD
        # Accounting for STL payloads (std::string/std::regex/std::map) that use
        # C++ operator new instead of AngelScript's allocator. The replacement
        # lives in this oracle DLL only and is not global interposition.
        ASNET_REFERENCE_OPERATOR_NEW_ACCOUNTING)
    target_link_libraries(angelscript_net_reference PRIVATE asnet_addons)
    set_target_properties(angelscript_net_reference PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>"
        LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>")
    # Native-only benchmark worker. The managed benchmark spawns this process so
    # native timings and process-private-byte growth are not polluted by the
    # CLR. It links the test-only reference oracle; the production runtime never
    # loads either library.
    add_executable(asnet_bench_worker tests/bench_worker.cpp)
    target_include_directories(asnet_bench_worker PRIVATE vendor/sdk/angelscript/include)
    target_compile_definitions(asnet_bench_worker PRIVATE NOMINMAX)
    target_link_libraries(asnet_bench_worker PRIVATE angelscript_net_reference)
    if(WIN32)
        target_link_libraries(asnet_bench_worker PRIVATE Psapi)
    endif()
    set_target_properties(asnet_bench_worker PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>")
    add_executable(asnet_reference_contract tests/reference_contract.cpp)
    target_include_directories(asnet_reference_contract PRIVATE vendor/sdk/angelscript/include)
    target_link_libraries(asnet_reference_contract PRIVATE angelscript_net_reference)
    set_target_properties(asnet_reference_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>")
    add_test(NAME asnet_reference_contract COMMAND asnet_reference_contract)
    add_executable(asnet_bridge_contract tests/bridge_contract.cpp)
    target_include_directories(asnet_bridge_contract PRIVATE vendor/sdk/angelscript/include)
    target_link_libraries(asnet_bridge_contract PRIVATE angelscript_net)
    set_target_properties(asnet_bridge_contract PROPERTIES
        RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/$<CONFIG>")
    add_test(NAME asnet_bridge_contract COMMAND asnet_bridge_contract)
    add_executable(asnet_relocation_contract tests/relocation_contract.cpp bridge/snapshot.cpp)
    target_link_libraries(asnet_relocation_contract PRIVATE angelscript)
    add_executable(asnet_identity_contract tests/system_identity_contract.cpp
        bridge/asnet.cpp bridge/system_identity.cpp bridge/snapshot.cpp bridge/snapshot_graph.cpp
        bridge/snapshot_types.cpp bridge/snapshot_functions.cpp)
    target_include_directories(asnet_identity_contract PRIVATE vendor/sdk/angelscript/source)
    target_compile_definitions(asnet_identity_contract PRIVATE ASNET_BUILD NOMINMAX)
    target_link_libraries(asnet_identity_contract PRIVATE asnet_compiler_addons)
    add_test(NAME asnet_identity_contract COMMAND asnet_identity_contract)
    add_executable(asnet_snapshot_contract tests/snapshot_contract.cpp
        bridge/asnet.cpp bridge/system_identity.cpp bridge/snapshot.cpp bridge/snapshot_graph.cpp
        bridge/snapshot_types.cpp bridge/snapshot_functions.cpp)
    target_include_directories(asnet_snapshot_contract PRIVATE vendor/sdk/angelscript/source)
    target_compile_definitions(asnet_snapshot_contract PRIVATE ASNET_BUILD NOMINMAX)
    target_link_libraries(asnet_snapshot_contract PRIVATE asnet_compiler_addons)
    add_test(NAME asnet_snapshot_contract COMMAND asnet_snapshot_contract)
    add_test(NAME asnet_relocation_contract COMMAND asnet_relocation_contract)
endif()
