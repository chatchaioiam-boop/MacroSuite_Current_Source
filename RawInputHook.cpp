#include "pch.h"
#include "RawInputHook.h"
#include "InputOverlay.h"

using GetRawInputData_t = UINT(WINAPI*)(HRAWINPUT, UINT, LPVOID, PUINT, UINT);
static GetRawInputData_t o_GetRawInputData = nullptr;

static UINT WINAPI Hook_GetRawInputData(HRAWINPUT h, UINT cmd, LPVOID data, PUINT size, UINT hdr)
{
    UINT r = o_GetRawInputData(h, cmd, data, size, hdr);
    if (data == nullptr || cmd != RID_INPUT || r == UINT_MAX) return r;

    auto* raw = static_cast<RAWINPUT*>(data);
    if (raw->header.dwType == RIM_TYPEKEYBOARD)
    {
        unsigned vk = raw->data.keyboard.VKey;
        if (vk < 256 && InputOverlay::IsKeyDown(vk))
            raw->data.keyboard.Flags &= ~RI_KEY_BREAK;
    }
    else if (raw->header.dwType == RIM_TYPEMOUSE)
    {
        if (InputOverlay::IsMouseDown(0) && !(raw->data.mouse.usButtonFlags & RI_MOUSE_LEFT_BUTTON_DOWN))
            raw->data.mouse.usButtonFlags |= RI_MOUSE_LEFT_BUTTON_DOWN;
    }
    return r;
}

void RawInputHook::Install()
{
    auto fn = GetProcAddress(GetModuleHandleW(L"user32.dll"), "GetRawInputData");
    if (fn == nullptr) return;
    if (MH_CreateHook(fn, &Hook_GetRawInputData, reinterpret_cast<LPVOID*>(&o_GetRawInputData)) == MH_OK)
        MH_EnableHook(fn);
}

void RawInputHook::Remove()
{
    auto fn = GetProcAddress(GetModuleHandleW(L"user32.dll"), "GetRawInputData");
    if (fn != nullptr) MH_DisableHook(fn);
}