#pragma once
#include <windows.h>
#include <cstdint>
#include <cstddef>

namespace tramp {
    constexpr size_t kMinSteal = 14;

    bool Install(void* target, void* hook, void** outTrampoline, char* err, size_t errLen);
    void Uninstall();
    bool IsInstalled();
    size_t StolenLength();
}