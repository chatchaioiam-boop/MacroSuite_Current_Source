# Integration Status — 7 Systems

Branch: `integration/7-systems-unification`

This document distinguishes source integration, CI evidence, and desktop/runtime verification. A successful compile is not evidence that the game accepted capture or input.

## Current architecture

1. **BackgroundCapture** — Main WPF owns `CaptureOrchestrator`. Windows Graphics Capture is attempted first; GDI BitBlt/PrintWindow is a conditional fallback only when it actually returns a valid frame.
2. **Capture diagnostics** — DmoDiag and DwmCap are preflight inputs. A valid first frame is the runtime capture gate; preflight alone is not reported as capture verification.
3. **FrameGrab** — SharedFrameRing protocol v2 uses an explicit 64-byte header, active slot, per-slot capacity, exact payload bounds and a named mutex. Reader follows the producer's active slot and suppresses duplicate sequences.
4. **Input testing** — ForegroundInputTest remains a deliberate, user-confirmed action. It is not silently run during startup.
5. **Macro Controller** — Main WPF remains the central controller. MacroWorker keeps its existing state machine and receives frames through MacroSuiteCaptureProviderAdapter.
6. **Injector / Hook** — DMO is x86, so the x64 WPF process does not inject an x86 DLL itself. It launches the separate x86 MacroSuite.DmoHook.Helper process. The helper checks target architecture, loads DmoHookPipe.dll, calls the exported lifecycle functions and owns the target-side named-pipe connection.
7. **Input delivery** — Macro Controller exposes Window Message (default), PostMessage (experimental), and DirectInput Hook. The DirectInput Hook sends VK plus DirectInput scan-code/extended-key data; the native overlay keeps VK and DIK state separately.

## Hook protocol and lifecycle

- x86 DLL: root project `DmoHookPipe.vcxproj`, output name `DmoHookPipe.dll`, MinHook x86 static dependency.
- Stable exports are declared in `DmoHookPipe.def`: `DmoHookInitialize` and `DmoHookShutdown`.
- Helper: `src/MacroSuite.DmoHook.Helper`, published self-contained for `win-x86`.
- Controller bridge: `src/MacroSuite.App/LegacyWgc/Services/HookBridge.cs` starts the helper and communicates over redirected stdin/stdout.
- Target pipe: `DmoMacroHook.v1.{pid}`; handshake is `HELLO 1 {pid}`; key commands are `KD vk scan extended` and `KU vk scan extended`.
- The helper keeps remote path memory allocated if remote LoadLibrary times out and deliberately avoids unloading the DLL while a remote lifecycle call may still be executing.
- DirectInput uses scan-code indices, not VK indices. The native overlay now tracks both independently.
- The x86 Hook is opt-in. Window Message remains the default until real DMO input tests pass.
- DmoHookInitialize primes a temporary system-keyboard device to install the shared GetDeviceState hook. The hook also identifies keyboard devices lazily through GetCapabilities, so it can attempt to cover an already-created DMO keyboard device when the implementation shares the same DirectInput vtable function. This behavior still requires a live DMO test.
- RawInputHook remains compiled as source but is not installed by DmoHookInitialize; only the DirectInput path is currently active.
- The legacy x64 HookDll / MsHook_Install path is not the DMO x86 path and is not reported as active.

## Source changes already committed

- Restored the intended `src/MacroSuite.*` source/project structure while retaining root-level imported copies; no source cleanup or destructive rename was performed.
- Added the WPF WebView2 controller and wired window selection, DmoDiag/DwmCap, capture lifecycle, MacroWorker, FrameGrab reader/producer, explicit InputTesting, and Hook readiness.
- Added MacroSuiteCaptureProviderAdapter to bridge push-based CaptureOrchestrator frames to MacroWorker's pull-based OpenCvSharp Mat interface.
- Hardened CaptureOrchestrator lifecycle, first-frame validation, WGC-to-GDI fallback, WGC callback synchronization, and GDI stale-frame rejection.
- Hardened DwmCap and diagnostic verdict semantics.
- Corrected SharedFrameRing protocol v2 and added protocol tests.
- Added the x86 helper, x86 Hook project configuration, export definition, vcpkg MinHook setup, helper lifecycle handling, and Macro Controller provider selection.
- Added CI jobs for managed build/tests, x86 native Hook build, and integrated package assembly. The integrated package is intended to place both Hook artifacts under `hooks/`.

## CI evidence and current state

Latest complete Windows workflow: [run 46364068493](https://github.com/chatchaioiam-boop/MacroSuite_Current_Source/actions/runs/46364068493), commit `c0a58dea87aa187dc047a3afcaaf8a009632f2dd`.

All three jobs passed:
- **Managed build:** Release x64 WPF and managed modules compiled; x86 helper published; helper startup/architecture smoke test passed.
- **FrameGrab:** SharedFrameRing protocol tests passed.
- **Native Hook:** Win32 DmoHookPipe built successfully using the vcpkg MinHook dependency; PE machine verified as I386 and required lifecycle exports verified.
- **Integrated package:** WPF publish succeeded; package verification found `hooks/MacroSuite.DmoHook.Helper.exe` and `hooks/DmoHookPipe.dll`; artifact uploaded.

Artifact: `MacroSuite-integrated-x64` (GitHub Actions artifact ID `15351681327`, approximately 100 MB, expires 2027-02-28). The ZIP was downloaded and checked locally in the working environment: archive integrity passed; `MacroSuite.exe` is PE AMD64; helper and Hook DLL are PE I386.

The helper lifecycle exports accept one `LPVOID` parameter so they match the `CreateRemoteThread` calling convention on x86. The helper validates the Hook DLL's PE machine before injection and confirms the loaded module through the target's module snapshot.

No desktop/runtime acceptance has yet been established for WebView2 startup, WGC/GDI capture against DMO, actual DMO injection, DirectInput key delivery, MacroWorker templates/state transitions, or external Shared Memory Producer interoperability. CI proves compilation and package composition, not successful operation inside the live game.

## Remaining acceptance gates

1. **CI** — Latest commit must pass all three jobs: managed build + FrameGrab tests, Win32 Hook DLL build, and integrated package assembly. Confirm exports with `dumpbin /exports DmoHookPipe.dll`.
2. **Package** — Verify the WPF output contains `hooks/MacroSuite.DmoHook.Helper.exe` and `hooks/DmoHookPipe.dll`; confirm the helper is x86 and the DLL is PE machine I386.
3. **Desktop smoke test** — Launch Main WPF, enumerate/select DMO, run DmoDiag/DwmCap, capture first WGC frame, exercise GDI fallback only where supported, and verify clean start/stop.
4. **Hook runtime** — With DMO x86 running, select DirectInput Hook and verify helper launch, architecture check, remote load, exported initialization, named-pipe handshake, key down/up and clean shutdown. The DLL primes a temporary keyboard device and attempts to classify existing keyboard devices through GetCapabilities; verify that the game's existing device shares the hooked GetDeviceState implementation. RawInputHook source is not currently installed by DmoHookInitialize.
5. **Macro regression** — Run the actual Search/HP100/HP0 templates, verify TAB/attack sequences, repeat interval, cancellation and emergency stop. Confirm no duplicate capture session.
6. **FrameGrab interoperability** — Verify a real compatible Shared Memory Producer and Reader exchange frames across processes.
7. **Cleanup** — Keep root-level legacy copies and backups until all runtime gates pass. Do not merge the Draft PR or remove old sources before acceptance.

## Current PR

Draft PR #1: https://github.com/chatchaioiam-boop/MacroSuite_Current_Source/pull/1

Do not merge until the CI and desktop/runtime acceptance gates above pass.
