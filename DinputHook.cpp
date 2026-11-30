#include "pch.h"
#include "DinputHook.h"
#include "InputOverlay.h"

using DirectInput8Create_t = HRESULT(WINAPI*)(HINSTANCE, DWORD, REFIID, LPVOID*, LPUNKNOWN);
using CreateDevice_t = HRESULT(STDMETHODCALLTYPE*)(IDirectInput8W*, REFGUID, LPDIRECTINPUTDEVICE8W*, LPUNKNOWN);
using GetDeviceState_t = HRESULT(STDMETHODCALLTYPE*)(IDirectInputDevice8W*, DWORD, LPVOID);

static DirectInput8Create_t o_DirectInput8Create = nullptr;
static CreateDevice_t o_CreateDevice = nullptr;
static GetDeviceState_t o_GetDeviceState = nullptr;
static bool g_isKeyboard = false;

static HRESULT STDMETHODCALLTYPE Hook_GetDeviceState(IDirectInputDevice8W* self, DWORD cb, LPVOID data)
{
    HRESULT hr = o_GetDeviceState(self, cb, data);
    if (FAILED(hr) || data == nullptr) return hr;

    if (g_isKeyboard && cb >= 256)
    {
        auto* ks = static_cast<BYTE*>(data);
        for (unsigned vk = 0; vk < 256; ++vk)
            if (InputOverlay::IsKeyDown(vk)) ks[vk] |= 0x80;
        return DI_OK;
    }

    if (!g_isKeyboard && cb >= sizeof(DIMOUSESTATE))
    {
        auto* ms = static_cast<DIMOUSESTATE*>(data);
        for (unsigned i = 0; i < 4; ++i)
            if (InputOverlay::IsMouseDown(i)) ms->rgbButtons[i] |= 0x80;
        return DI_OK;
    }
    return hr;
}

static HRESULT STDMETHODCALLTYPE Hook_CreateDevice(IDirectInput8W* self, REFGUID guid,
    LPDIRECTINPUTDEVICE8W* outDev, LPUNKNOWN outer)
{
    HRESULT hr = o_CreateDevice(self, guid, outDev, outer);
    if (FAILED(hr) || outDev == nullptr || *outDev == nullptr) return hr;

    g_isKeyboard = IsEqualGUID(guid, GUID_SysKeyboard);

    void** vt = *reinterpret_cast<void***>(*outDev);
    if (MH_CreateHook(vt[9], &Hook_GetDeviceState, reinterpret_cast<LPVOID*>(&o_GetDeviceState)) == MH_OK)
        MH_EnableHook(vt[9]);

    return hr;
}

static HRESULT WINAPI Hook_DirectInput8Create(HINSTANCE hinst, DWORD ver, REFIID riid,
    LPVOID* out, LPUNKNOWN outer)
{
    HRESULT hr = o_DirectInput8Create(hinst, ver, riid, out, outer);
    if (FAILED(hr) || out == nullptr || *out == nullptr) return hr;

    if (IsEqualIID(riid, IID_IDirectInput8W))
    {
        void** vt = *reinterpret_cast<void***>(*out);
        if (MH_CreateHook(vt[3], &Hook_CreateDevice, reinterpret_cast<LPVOID*>(&o_CreateDevice)) == MH_OK)
            MH_EnableHook(vt[3]);
    }
    return hr;
}

void DinputHook::Install()
{
    HMODULE h = GetModuleHandleW(L"dinput8.dll");
    if (h == nullptr) h = LoadLibraryW(L"dinput8.dll");
    if (h == nullptr) return;

    auto fn = GetProcAddress(h, "DirectInput8Create");
    if (fn == nullptr) return;

    if (MH_CreateHook(fn, &Hook_DirectInput8Create, reinterpret_cast<LPVOID*>(&o_DirectInput8Create)) == MH_OK)
        MH_EnableHook(fn);
}

void DinputHook::Remove()
{
    HMODULE h = GetModuleHandleW(L"dinput8.dll");
    if (h == nullptr) return;
    auto fn = GetProcAddress(h, "DirectInput8Create");
    if (fn != nullptr) MH_DisableHook(fn);
}