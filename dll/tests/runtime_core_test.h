// runtime_core_test.h — entry point of runtime_core_test.cpp.
#pragma once

#include <atomic>

// Adds its check and failure counts to the caller's.
void RunRuntimeCoreTests(std::atomic<int>& checks, std::atomic<int>& failures);
