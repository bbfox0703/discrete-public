# Offline C++ DLL self-tests (built and run for both x64 and x86 via build.ps1).
# Never copied into dist\.

add_library(discrete_pin_probe SHARED
    pin_probe_dll.cpp
)

target_include_directories(discrete_pin_probe PRIVATE
    ${CMAKE_SOURCE_DIR}/dll/src/shared
)

if(MSVC)
    target_compile_options(discrete_pin_probe PRIVATE /W4 /WX)
endif()

set_target_properties(discrete_pin_probe PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
)

add_executable(discrete_dll_test
    dll_core_test.cpp
    foreground_hook_test.cpp     # includes ForegroundHook.cpp
    foreground_hook_test.h
    il2cpp_runtime_test.cpp
    il2cpp_runtime_test.h
    mono_compile_test.cpp
    mono_compile_test.h
    pipe_server_test.cpp
    runtime_core_test.cpp
    runtime_core_test.h
    ${CMAKE_SOURCE_DIR}/dll/src/shared/AobPatternRs.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/BackendDetector.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/GroupMatchRs.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/GroupScanSession.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/Logger.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/MainThreadDispatcher.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/Memory.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/ModuleHelper.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoAddressFinder.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoClassWalker.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoDomain.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoExceptionText.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoFieldXref.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoGenericGuard.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoMethodCompiler.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoMethodInvoker.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoResolver.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/mono/MonoTypeParser.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPAddressFinder.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPClassPointerScanner.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPClassReferenceDiagnostic.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPClassWalker.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPDomain.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPMetadataRegistration.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPMethodInvoker.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPResolver.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPStaticFieldsOffset.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPTypeParser.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/MetadataParserHostPath.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/MetadataParserRs.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/OwnMemory.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/PipeServer.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/SnapshotSession.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/ValueRefineRs.cpp
    ${CMAKE_SOURCE_DIR}/dll/src/shared/ValueScanSession.cpp
)

# Reads x64 unwind data, which a 32-bit build has no API for.
if(CMAKE_SIZEOF_VOID_P EQUAL 8)
    target_sources(discrete_dll_test PRIVATE
        ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPChainDetectorRs.cpp
        ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPFieldXref.cpp
        ${CMAKE_SOURCE_DIR}/dll/src/il2cpp/IL2CPPFieldXrefScanRs.cpp
        ${CMAKE_SOURCE_DIR}/dll/src/shared/RustCore.cpp
    )
    target_include_directories(discrete_dll_test PRIVATE ${CMAKE_BINARY_DIR}/generated)   # BuildInfo.h
endif()

add_dependencies(discrete_dll_test discrete_pin_probe)

# Compiles in the seams that let the tests run the real server on a pipe name of
# their own, and the Mono backend against a stand-in runtime.
target_compile_definitions(discrete_dll_test PRIVATE
    DISCRETE_PIPE_SERVER_TESTING
    DISCRETE_MONO_RESOLVER_TESTING
)

target_link_libraries(discrete_dll_test PRIVATE advapi32 user32 minhook discrete_core)

# The gate test walks the command table of the header itself; the runtime tests read the samples
# tools/verify/mono_runtime_samples.py and il2cpp_runtime_samples.py unpack under out/.
target_compile_definitions(discrete_dll_test PRIVATE
    DISCRETE_MAGIC_STRINGS_H="${CMAKE_SOURCE_DIR}/dll/src/shared/MagicStrings.h"
    DISCRETE_REPO_ROOT="${CMAKE_SOURCE_DIR}"
)

target_include_directories(discrete_dll_test PRIVATE
    ${CMAKE_SOURCE_DIR}/dll/src/shared
    ${CMAKE_SOURCE_DIR}/dll/src/mono
    ${CMAKE_SOURCE_DIR}/dll/src/il2cpp
    ${DISCRETE_NLOHMANN_INCLUDE_DIR}
)

if(MSVC)
    # Match the DLL's /W4 warning level and keep exceptions enabled (/EHsc).
    # Memory.cpp uses SEH (__try/__except) in leaf functions with no C++
    # unwinding inside __try, same compilation model as the DLLs.
    target_compile_options(discrete_dll_test PRIVATE /W4 /WX)
endif()

set_target_properties(discrete_dll_test PROPERTIES
    RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin"
)
