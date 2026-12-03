#include "pch.h"
#include "InputOverlay.h"

std::array<std::atomic<bool>, 256> InputOverlay::s_keys{};
std::array<std::atomic<bool>, 256> InputOverlay::s_scanCodes{};
std::array<std::atomic<bool>, 5> InputOverlay::s_mouse{};
static std::mutex g_mouseLock;
static std::atomic<bool> g_observed{ false };

void InputOverlay::Init()
{
    for (auto& k : s_keys) k = false;
    for (auto& k : s_scanCodes) k = false;
    for (auto& m : s_mouse) m = false;
}

void InputOverlay::SetKey(unsigned vk, bool down)
{
    if (vk < s_keys.size()) s_keys[vk] = down;
}

bool InputOverlay::IsKeyDown(unsigned vk)
{
    return vk < s_keys.size() && s_keys[vk].load();
}

void InputOverlay::SetScanCode(unsigned scanCode, bool down)
{
    if (scanCode < s_scanCodes.size()) s_scanCodes[scanCode] = down;
}

bool InputOverlay::IsScanCodeDown(unsigned scanCode)
{
    return scanCode < s_scanCodes.size() && s_scanCodes[scanCode].load();
}

void InputOverlay::ClearObserved() { g_observed.store(false, std::memory_order_release); }
void InputOverlay::MarkObserved() { g_observed.store(true, std::memory_order_release); }
bool InputOverlay::WasObserved() { return g_observed.load(std::memory_order_acquire); }

void InputOverlay::ReleaseAll()
{
    for (auto& k : s_keys) k = false;
    for (auto& k : s_scanCodes) k = false;
    for (auto& m : s_mouse) m = false;
}

void InputOverlay::SetMouseButton(unsigned idx, bool down)
{
    if (idx < s_mouse.size()) s_mouse[idx] = down;
}

bool InputOverlay::IsMouseDown(unsigned idx)
{
    return idx < s_mouse.size() && s_mouse[idx].load();
}

std::mutex& InputOverlay::MouseLock() { return g_mouseLock; }