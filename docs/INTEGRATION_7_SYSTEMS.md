# MacroSuite — 7-System Integration Plan

## Goal

Unify the seven requested capabilities around one Main WPF application while retaining useful DMO macro behavior, avoiding duplicate controllers, and keeping native components architecture-matched to the target process.

## Agreed architecture

- **Main application:** x64 MacroSuite WPF is the central controller.
- **BackgroundCapture:** Windows Graphics Capture (WGC) is primary. GDI BitBlt/PrintWindow is a conditional fallback only when it actually produces a valid frame; it is not guaranteed to capture an occluded window.
- **Capture Diagnostics:** DmoDiag and DwmCap are preflight diagnostics. A real first frame is required before reporting runtime capture success.
- **FrameGrab:** optional Shared Memory Reader/Producer using protocol v2 with explicit bounds and slot selection.
- **Input Testing:** ForegroundInputTest is user-confirmed and separates API `Accepted` from nullable `Observed`. SendMessage observation means only that the window procedure returned, not that game logic consumed the input; its wait is bounded and SendInput restores the cursor.
- **Macro Controller:** Main WPF owns lifecycle and commands. MacroWorker and its state machine are retained; MacroSuiteCaptureProviderAdapter bridges the unified capture orchestrator to the legacy Mat-based pull interface.
- **Injector / Hook:** DMO is x86. Main WPF remains x64 and launches a separate x86 helper. The helper injects only the x86 DmoHookPipe DLL, invokes its exported lifecycle functions, and owns the target-side named-pipe client. The x64 HookDll path is not used for DMO.

## Current source integration

The branch contains the intended `src/MacroSuite.*` project layout while retaining imported root-level source copies. No destructive cleanup has been performed.

The WPF WebView2 controller currently exposes:
- target window enumeration and selection;
- DmoDiag/DwmCap;
- CaptureOrchestrator start/stop and optional Shared Memory Producer;
- MacroWorker start/stop with template paths;
- explicit ForegroundInputTest;
- FrameGrab Reader connection and Live Capture Preview of received external frames;
- input provider selection: Window Message (default), PostMessage (experimental), DirectInput Hook (x86 helper).

SharedFrameRing protocol v2 uses an explicit 64-byte header, producer-selected active slot, per-slot capacity, named-mutex synchronization, exact payload bounds and duplicate-sequence suppression. Protocol tests cover the header, initial state, payload bounds, rotating slots, duplicate sequences, invalid stride, reusable producer buffer and oversize-frame rejection.

The DMO x86 Hook path now has:
- `DmoHookPipe.vcxproj` with Win32 configuration and MinHook x86 static linkage;
- `DmoHookPipe.def` with stable undecorated `DmoHookInitialize` and `DmoHookShutdown` exports;
- `src/MacroSuite.DmoHook.Helper`, published self-contained for `win-x86`;
- WPF-side `HookBridge`, which controls the helper through redirected standard input/output;
- target pipe `DmoMacroHook.v1.{pid}` with handshake and KD/KU commands;
- separate VK and DirectInput scan-code state arrays, including extended-key handling;
- guarded remote lifecycle handling: timed-out remote calls do not trigger unsafe memory release or DLL unload.

The native Hook primes a temporary system-keyboard device to install the DirectInput GetDeviceState hook, and lazily classifies keyboard devices through GetCapabilities. Existing DMO device interception still requires a real runtime test to confirm that the game's device uses the same hooked implementation. RawInputHook source is present but is not installed by DmoHookInitialize.

## CI and verification

Latest Windows CI run `46551792180` passed all jobs: Release x64 WPF/managed build, self-contained x86 helper publish and startup/architecture smoke test, FrameGrab protocol tests, Win32 DmoHookPipe build, PE I386/export verification, and integrated package assembly. Artifact `MacroSuite-integrated-x64` (ID `15441457060`, 100,327,290 bytes) and `dmo-hook-x86` (ID `15440959326`, 113,771 bytes) were uploaded; the workflow verified the x86 helper and Hook DLL are present in the integrated package.

No desktop/runtime acceptance has yet been established for:
- WebView2 startup and WPF dashboard behavior on the user's machine;
- WGC first-frame capture or GDI fallback with DMO;
- DMO x86 Hook injection, existing DirectInput device interception, key delivery and shutdown;
- MacroWorker Search/HP100/HP0 regression with real templates;
- real cross-process Shared Memory Producer/Reader interoperability.

## Consolidation refinements — 2026-11-30

- Live Preview uses a bounded latest-frame `PreviewSink`; image resize/JPEG encoding runs off the capture callback, and asynchronous WebView2 dispatch backpressure prevents queued preview messages from growing without bound.
- The WGC provider now uses the WinRT `GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>()` pattern and the same item IID already present in the legacy WGC provider. The old manual activation-factory path that returned `0x80070057` is removed.
- GDI's 32-bit BI_RGB DIB is normalized to opaque BGRA32 before publishing frames. `DmoDiagProbe` uses `IID_IUnknown` for COM activation tests.
- `GdiAllowed` is evaluated separately from WGC/D3D eligibility. GDI is omitted when DwmCap reports an invalid, cloaked, minimized, or display-affinity-restricted target.
- MacroWorker's `MacroSuiteCaptureProviderAdapter` now shares the Main WPF `CaptureOrchestrator`; the adapter uses `Mat.FromPixelData` and converts the borrowed frame synchronously to an owned BGR Mat.
- The active WPF build excludes the unused x64 HookDll build/copy and legacy x64 NativeInjector/HookClient assembly. Legacy source is retained. The DMO path remains the x86 Helper and `DmoHookPipe.dll`.
- SharedFrameRing Producer reuses a bounded copy buffer and reports frames that exceed its configured slot capacity. CompositeSink logs and disables only the optional output that fails.
- FrameGrab Reader forwards compatible BGRA32 frames into the existing PreviewSink, so external producer frames display in WebView2 Live Capture Preview. Reader and local Capture/Macro are mutually exclusive.

CI does not replace the required live-game acceptance. WGC/GDI image quality, Hook injection and DirectInput delivery, MacroWorker template/state-machine behavior, and external Shared Memory Producer interoperability still require testing against the running DMO client.

## Implementation and acceptance order

1. Pass the latest managed build and FrameGrab protocol tests.
2. Pass Win32 Hook DLL build, PE architecture and export verification.
3. Pass integrated package assembly; verify `hooks/MacroSuite.DmoHook.Helper.exe` and `hooks/DmoHookPipe.dll`.
4. Run desktop smoke tests for WPF, target selection, diagnostics, WGC and conditional GDI fallback.
5. Test DMO x86 Hook lifecycle and DirectInput key delivery. If DMO uses a device/vtable path not covered by the current hook, revise the hook based on observed runtime evidence rather than claiming success.
6. Run real MacroWorker template/state-machine regression and cancellation/emergency-stop tests.
7. Verify FrameGrab against a compatible external Shared Memory Producer.
8. Only after all runtime gates pass, review and remove obsolete source in a separate change.

## Local folder rename

Desired local folder name remains `กำลังทำ_MacroSuite`. GitHub operations cannot rename a folder on the user's Windows machine. Keep the current folders and backups until all path references are audited and a build from the renamed path succeeds.

## Guardrails

- Keep root-level legacy copies and backups until runtime acceptance passes.
- Do not treat preflight diagnostics as runtime verification.
- Never inject x64 DLLs into the x86 DMO process.
- Do not force-unload a hook DLL while remote lifecycle calls or callbacks may still be executing.
- Do not merge Draft PR #1 or delete legacy files before CI and desktop regression evidence is complete.
