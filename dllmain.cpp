#include <Windows.h>
#include "HookPipeServer.h"
#include "DinputHook.h"
#include "InputOverlay.h"

extern "C" __declspec(dllexport) BOOL WINAPI DmoHookInitialize(LPVOID) {
    InputOverlay::Init();
    if (!DinputHook::Install()) return FALSE;
    if (!HookPipeServer::Start(GetCurrentProcessId())) {
        DinputHook::Remove();
        return FALSE;
    }
    return TRUE;
}

extern "C" __declspec(dllexport) DWORD WINAPI DmoHookShutdown(LPVOID) {
    HookPipeServer::Stop();
    return DinputHook::Remove() ? 1u : 0u;
}

// Keep DllMain intentionally trivial. Hook/thread/IPC setup is exported and called
// only after LoadLibrary has returned, outside the loader lock.
BOOL WINAPI DllMain(HINSTANCE, DWORD, LPVOID) {
    return TRUE;
}
