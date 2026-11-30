#include "pch.h"
#include "InputOverlay.h"
#include "DinputHook.h"
#include "RawInputHook.h"
#include "HookPipeServer.h"

BOOL WINAPI DllMain(HMODULE hMod, DWORD reason, LPVOID)
{
    switch (reason)
    {
    case DLL_PROCESS_ATTACH:
        DisableThreadLibraryCalls(hMod);
        InputOverlay::Init();
        MH_Initialize();
        DinputHook::Install();
        RawInputHook::Install();
        HookPipeServer::Start(hMod);
        break;

    case DLL_PROCESS_DETACH:
        HookPipeServer::Stop();
        RawInputHook::Remove();
        DinputHook::Remove();
        MH_Uninitialize();
        break;
    }
    return TRUE;
}