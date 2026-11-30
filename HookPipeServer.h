#pragma once
#include <Windows.h>
namespace HookPipeServer {
    bool Start(DWORD processId) noexcept;
    void Stop() noexcept;
}
