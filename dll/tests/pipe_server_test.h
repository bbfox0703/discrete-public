// pipe_server_test.h — check macro shared by the self-test files, and the entry
// points of the pipe-server tests.
#pragma once

void CheckImpl(bool cond, const char* expr, const char* file, int line);

#define CHECK(expr) CheckImpl(static_cast<bool>(expr), #expr, __FILE__, __LINE__)

// Runs the real PipeServer over a real named pipe.
void RunPipeServerTests();

// Some of those tests need a second process and start this executable again.
int RunPipeServerChildMode(const char* mode);
