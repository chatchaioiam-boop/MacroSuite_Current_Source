#include <windows.h>
#include <stdarg.h>
#include <stdio.h>
#include "Trampoline.h"

static HANDLE  g_pipe = INVALID_HANDLE_VALUE;
static CRITICAL_SECTION g_lock;
static bool    g_lockReady = false;

using GAKS_t = SHORT(WINAPI*)(int);
static GAKS_t g_real = nullptr;
static thread_local bool t_inHook = false;

static void Emit(const char* fmt, ...) {
    if (g_pipe == INVALID_HANDLE_VALUE || t_inHook) return;

    char buf[128]{};
    va_list ap;
    va_start(ap, fmt);
    int n = _vsnprintf_s(buf, sizeof(buf), _TRUNCATE, fmt, ap);
    va_end(ap);

    if (n <= 0) return;

    DWORD w = 0;
    EnterCriticalSection(&g_lock);
    if (g_pipe != INVALID_HANDLE_VALUE) {
        WriteFile(g_pipe, buf, static_cast<DWORD>(n), &w, nullptr);
    }
    LeaveCriticalSection(&g_lock);
}

static SHORT WINAPI Hook_GetAsyncKeyState(int vk) {
    const SHORT r = g_real ? g_real(vk) : 0;
    if (r & 0x8000) { t_inHook = true; Emit("down=%d\n", vk); t_inHook = false; }
    return r;
}

extern "C" __declspec(dllexport) BOOL MsHook_Install(const wchar_t* pipeName) {
    if (tramp::IsInstalled()) return TRUE;
    if (pipeName) {
        g_pipe = CreateFileW(pipeName, GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        if (g_pipe == INVALID_HANDLE_VALUE) return FALSE;
    }

    HMODULE user32 = GetModuleHandleW(L"user32.dll");
    if (!user32) return FALSE;
    void* target = (void*)GetProcAddress(user32, "GetAsyncKeyState");
    if (!target) return FALSE;

    char err[96] = {};
    void* tramp = nullptr;
    if (!tramp::Install(target, (void*)&Hook_GetAsyncKeyState, &tramp, err, sizeof(err))) {
        Emit("error=%s\n", err);
        if (g_pipe != INVALID_HANDLE_VALUE) { CloseHandle(g_pipe); g_pipe = INVALID_HANDLE_VALUE; }
        return FALSE;
    }
    g_real = (GAKS_t)tramp;
    Emit("installed=1\n");
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL MsHook_Uninstall() {
    if (!tramp::IsInstalled()) return TRUE;
    Emit("uninstall=1\n");
    tramp::Uninstall();
    g_real = nullptr;
    if (g_pipe != INVALID_HANDLE_VALUE) { CloseHandle(g_pipe); g_pipe = INVALID_HANDLE_VALUE; }
    return TRUE;
}

extern "C" __declspec(dllexport) BOOL MsHook_IsInstalled() { return tramp::IsInstalled(); }

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        DisableThreadLibraryCalls(h);
        InitializeCriticalSection(&g_lock);
        g_lockReady = true;
    } else if (reason == DLL_PROCESS_DETACH) {
        if (tramp::IsInstalled()) tramp::Uninstall();
        if (g_lockReady) DeleteCriticalSection(&g_lock);
    }
    return TRUE;
}