// mono_compile_test.h — entry point of mono_compile_test.cpp.
#pragma once

#include <atomic>

// Adds its check and failure counts to the caller's.
void RunMonoCompileTests(std::atomic<int>& checks, std::atomic<int>& failures);
