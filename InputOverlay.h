#pragma once
#include <array>
#include <atomic>
#include <mutex>

class InputOverlay
{
public:
    static void Init();
    static void SetKey(unsigned vk, bool down);
    static bool IsKeyDown(unsigned vk);
    static void SetScanCode(unsigned scanCode, bool down);
    static bool IsScanCodeDown(unsigned scanCode);
    static void ReleaseAll();
    static void ClearObserved();
    static void MarkObserved();
    static bool WasObserved();

    static void SetMouseButton(unsigned idx, bool down);
    static bool IsMouseDown(unsigned idx);

    static std::mutex& MouseLock();

private:
    static std::array<std::atomic<bool>, 256> s_keys;
    static std::array<std::atomic<bool>, 256> s_scanCodes;
    static std::array<std::atomic<bool>, 5> s_mouse;
};