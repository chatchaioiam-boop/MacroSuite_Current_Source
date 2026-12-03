#include "DinputHook.h"
#include "InputOverlay.h"
#include <Windows.h>
#define DIRECTINPUT_VERSION 0x0800
#include <dinput.h>
#include <MinHook.h>
#include <unordered_set>
#include <atomic>
#include <mutex>

namespace {
    using DirectInput8CreateFn = HRESULT (WINAPI*)(HINSTANCE, DWORD, REFIID, LPVOID*, LPUNKNOWN);
    using CreateDeviceFn = HRESULT (WINAPI*)(IDirectInput8W*, REFGUID, LPDIRECTINPUTDEVICE8W*, LPUNKNOWN);
    using GetDeviceStateFn = HRESULT (WINAPI*)(IDirectInputDevice8W*, DWORD, LPVOID);
    using GetCapabilitiesFn = HRESULT (WINAPI*)(IDirectInputDevice8W*, LPDIDEVCAPS);
    using ReleaseFn = ULONG (WINAPI*)(IUnknown*);
    DirectInput8CreateFn g_originalCreate = nullptr;
    CreateDeviceFn g_originalCreateDevice = nullptr;
    GetDeviceStateFn g_originalGetDeviceState = nullptr;
    ReleaseFn g_originalRelease = nullptr;
    std::mutex g_deviceMutex;
    std::mutex g_hookMutex;
    std::unordered_set<IDirectInputDevice8W*> g_keyboards;
    std::atomic_bool g_initialized{ false };
    std::atomic_bool g_shuttingDown{ false };
    std::atomic_uint g_activeCallbacks{ 0 };
    struct CallbackGuard {
        CallbackGuard() noexcept { g_activeCallbacks.fetch_add(1, std::memory_order_acq_rel); }
        ~CallbackGuard() { g_activeCallbacks.fetch_sub(1, std::memory_order_acq_rel); }
    };

    HRESULT WINAPI HookGetDeviceState(IDirectInputDevice8W* self, DWORD size, LPVOID data) {
        CallbackGuard callback;
        HRESULT hr = g_originalGetDeviceState(self, size, data);
        if (SUCCEEDED(hr) && data && size >= 256) {
            bool keyboard = false;
            {
                std::lock_guard lock(g_deviceMutex);
                keyboard = g_keyboards.contains(self);
            }
            if (!keyboard) {
                auto** table = *reinterpret_cast<void***>(self);
                auto getCapabilities = reinterpret_cast<GetCapabilitiesFn>(table[3]);
                DIDEVCAPS capabilities{};
                capabilities.dwSize = sizeof(capabilities);
                if (getCapabilities && SUCCEEDED(getCapabilities(self, &capabilities)) &&
                    (capabilities.dwDevType & 0xFFu) == DI8DEVTYPE_KEYBOARD) {
                    if (g_originalRelease) {
                        std::lock_guard lock(g_deviceMutex);
                        g_keyboards.insert(self);
                    }
                    keyboard = true;
                }
            }
            if (keyboard) {
                auto* state = static_cast<BYTE*>(data);
                bool injectedDown = false;
                for (UINT i = 0; i < 256; ++i) if (InputOverlay::IsScanCodeDown(i)) { state[i] |= 0x80; injectedDown = true; }
                if (injectedDown) InputOverlay::MarkObserved();
            }
        }
        return hr;
    }

    ULONG WINAPI HookRelease(IUnknown* self) {
        CallbackGuard callback;
        ULONG remaining = g_originalRelease(self);
        if (remaining == 0) { std::lock_guard lock(g_deviceMutex); g_keyboards.erase(reinterpret_cast<IDirectInputDevice8W*>(self)); }
        return remaining;
    }

    HRESULT WINAPI HookCreateDevice(IDirectInput8W* self, REFGUID guid, LPDIRECTINPUTDEVICE8W* out, LPUNKNOWN outer) {
        CallbackGuard callback;
        HRESULT hr = g_originalCreateDevice(self, guid, out, outer);
        if (SUCCEEDED(hr) && out && *out && IsEqualGUID(guid, GUID_SysKeyboard) &&
            !g_shuttingDown.load(std::memory_order_acquire)) {
            auto** table = *reinterpret_cast<void***>(*out);
            bool stateHookReady = false;
            {
                std::lock_guard hookLock(g_hookMutex);
                if (g_shuttingDown.load(std::memory_order_acquire)) return hr;
                if (!g_originalGetDeviceState && MH_CreateHook(table[9], reinterpret_cast<void*>(&HookGetDeviceState), reinterpret_cast<void**>(&g_originalGetDeviceState)) == MH_OK) {
                    if (MH_EnableHook(table[9]) != MH_OK) { MH_RemoveHook(table[9]); g_originalGetDeviceState = nullptr; }
                }
                if (!g_originalRelease && MH_CreateHook(table[2], reinterpret_cast<void*>(&HookRelease), reinterpret_cast<void**>(&g_originalRelease)) == MH_OK) {
                    if (MH_EnableHook(table[2]) != MH_OK) { MH_RemoveHook(table[2]); g_originalRelease = nullptr; }
                }
                stateHookReady = g_originalGetDeviceState != nullptr && g_originalRelease != nullptr;
            }
            if (stateHookReady) { std::lock_guard deviceLock(g_deviceMutex); g_keyboards.insert(*out); }
        }
        return hr;
    }

    HRESULT WINAPI HookDirectInput8Create(HINSTANCE instance, DWORD version, REFIID iid, LPVOID* out, LPUNKNOWN outer) {
        CallbackGuard callback;
        HRESULT hr = g_originalCreate(instance, version, iid, out, outer);
        if (SUCCEEDED(hr) && out && *out &&
            !g_shuttingDown.load(std::memory_order_acquire)) {
            auto* di = static_cast<IDirectInput8W*>(*out);
            auto** table = *reinterpret_cast<void***>(di);
            std::lock_guard hookLock(g_hookMutex);
            if (g_shuttingDown.load(std::memory_order_acquire)) return hr;
            if (!g_originalCreateDevice && MH_CreateHook(table[3], reinterpret_cast<void*>(&HookCreateDevice), reinterpret_cast<void**>(&g_originalCreateDevice)) == MH_OK) {
                if (MH_EnableHook(table[3]) != MH_OK) { MH_RemoveHook(table[3]); g_originalCreateDevice = nullptr; }
            }
        }
        return hr;
    }
}

namespace DinputHook {
    bool Install() noexcept {
        if (g_initialized.load(std::memory_order_acquire))
            return !g_shuttingDown.load(std::memory_order_acquire);
        if (g_initialized.exchange(true, std::memory_order_acq_rel))
            return !g_shuttingDown.load(std::memory_order_acquire);
        g_shuttingDown.store(false, std::memory_order_release);

        HMODULE module = GetModuleHandleW(L"dinput8.dll");
        if (!module) module = LoadLibraryW(L"dinput8.dll");
        if (!module) { g_initialized = false; return false; }
        auto target = reinterpret_cast<void*>(GetProcAddress(module, "DirectInput8Create"));
        if (!target) { g_initialized = false; return false; }

        {
            std::lock_guard hookLock(g_hookMutex);
            const auto initStatus = MH_Initialize();
            if (initStatus != MH_OK) {
                g_initialized = false;
                return false;
            }
            if (MH_CreateHook(target, reinterpret_cast<void*>(&HookDirectInput8Create), reinterpret_cast<void**>(&g_originalCreate)) != MH_OK) {
                MH_Uninitialize();
                g_originalCreate = nullptr;
                g_initialized = false;
                return false;
            }
            if (MH_EnableHook(target) != MH_OK) {
                MH_RemoveHook(target);
                MH_Uninitialize();
                g_originalCreate = nullptr;
                g_initialized = false;
                return false;
            }
        }

        // Create a temporary system-keyboard device after the API hook is active.
        // This primes the shared DirectInput device vtable so an already-created
        // game keyboard device can also be intercepted when it calls GetDeviceState.
        auto create = reinterpret_cast<DirectInput8CreateFn>(target);
        IDirectInput8W* directInput = nullptr;
        HRESULT createResult = create(GetModuleHandleW(nullptr), DIRECTINPUT_VERSION,
            IID_IDirectInput8W, reinterpret_cast<void**>(&directInput), nullptr);
        if (SUCCEEDED(createResult) && directInput) {
            IDirectInputDevice8W* keyboard = nullptr;
            if (SUCCEEDED(directInput->CreateDevice(GUID_SysKeyboard, &keyboard, nullptr)) && keyboard)
                keyboard->Release();
            directInput->Release();
        }

        if (!g_originalGetDeviceState) {
            Remove();
            return false;
        }
        return true;
    }
    bool Remove() noexcept {
        if (!g_initialized.load(std::memory_order_acquire)) return true;
        g_shuttingDown.store(true, std::memory_order_release);
        {
            std::lock_guard hookLock(g_hookMutex);
            const auto disableStatus = MH_DisableHook(MH_ALL_HOOKS);
            if (disableStatus != MH_OK && disableStatus != MH_ERROR_DISABLED) return false;
        }
        Sleep(50); // allow threads resumed by MinHook to enter/leave any already-dispatched detour
        // Never unload code while a game thread is still executing one of our detours.
        for (int i = 0; i < 200 && g_activeCallbacks.load(std::memory_order_acquire) != 0; ++i) Sleep(10);
        if (g_activeCallbacks.load(std::memory_order_acquire) != 0) return false;
        {
            std::lock_guard hookLock(g_hookMutex);
            if (MH_Uninitialize() != MH_OK) return false;
        }
        g_initialized.store(false, std::memory_order_release);
        std::lock_guard lock(g_deviceMutex);
        g_keyboards.clear();
        g_originalCreate = nullptr; g_originalCreateDevice = nullptr; g_originalGetDeviceState = nullptr; g_originalRelease = nullptr;
        return true;
    }
}
