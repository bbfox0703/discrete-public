// il2cpp_runtime_test.h — entry points of il2cpp_runtime_test.cpp.
#pragma once

#include <atomic>

// Runs every unpacked IL2CPP runtime sample in a child process; adds one check per sample to the caller's.
void RunIl2CppRuntimeSampleTests(std::atomic<int>& checks, std::atomic<int>& failures);

// The child: starts the runtime in `folder` and checks the backend against it. Does not return on success.
int RunIl2CppRuntimeChildMode(const char* folder);
