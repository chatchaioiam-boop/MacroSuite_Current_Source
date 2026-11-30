# MacroSuite — 7-System Integration Plan

## Goal

Unify the seven requested capabilities around one Main WPF application while retaining useful existing macro behavior and avoiding duplicate providers, duplicate controllers, and unnecessary executables.

## Source-of-truth strategy

- Main application: MacroSuite WPF application.
- Capture reference: verified Windows Graphics Capture (WGC) implementation from the WGC working source.
- Fallback: GDI BitBlt only when diagnostics and observed capture quality indicate it is suitable.
- Diagnostics: DmoDiag and DwmCap as preflight diagnostics; neither may claim capture is verified until a real WGC session produces valid frames.
- FrameGrab: consume frames only from a compatible Shared Memory Producer using a versioned, validated protocol.
- Input testing: ForegroundInputTest, with separate results for API acceptance and observed target delivery.
- Macro behavior: preserve MacroWorker, WindowFinder, State Machine, recording/playback, and existing useful behavior; do not replace these wholesale.
- Injector/Hook: keep orchestration in Main WPF; native components must match target process architecture (x86 or x64).

## Mandatory blockers found in source review

1. Repository layout and solution references are inconsistent: the solution references `src/MacroSuite.*`, while the reviewed repository snapshot has project/source files at repository root and project references use sibling-directory paths.
2. SharedFrameRing header writes the sequence value at offset 16, overlapping the Stride field. Producer rotates slots but Reader always reads slot 0. Producer copy length is based on configured slot size rather than validated frame dimensions. Do not enable this transport until protocol and bounds are corrected.
3. DiagGate currently treats absence of blockers/warnings as `Verified` without creating a WGC session or receiving a valid frame. Rename this result to preflight/eligible or add a separate runtime capture verification stage.
4. HookClient injects the DLL and waits for a pipe, but does not invoke exported `MsHook_Install(pipeName)`. Loading the DLL alone does not install the hook.
5. NativeInjector has unsafe bitness detection and remote-thread handling: target/controller architecture is not reliably determined, LoadLibrary address assumptions are unsafe across bitness, wait and write results are insufficiently checked, and a 64-bit module handle is truncated to 32 bits.
6. The reviewed HookDll project is x64-only, while the DMO target process is x86. An x64 DLL must never be injected into the x86 target. Provide a matching x86 native component and a supported cross-bitness controller/helper boundary, or disable this feature for incompatible targets.
7. ForegroundInputTest currently reports some paths as delivered without observing the target application's response. Distinguish queued/sent/observed outcomes.
8. GDI BitBlt/PrintWindow is not guaranteed to capture an occluded background window. It is a conditional fallback, not a substitute for WGC.

## Target architecture

```
Main WPF App
  ├─ Macro Controller (MacroWorker / State Machine / Recorder / Player)
  ├─ WindowFinder
  ├─ CaptureOrchestrator
  │    ├─ WindowsCaptureProvider (primary)
  │    ├─ GdiBitBltProvider (conditional fallback)
  │    └─ CaptureRuntimeVerifier
  ├─ Capture Diagnostics
  │    ├─ DmoDiag (platform/device preflight)
  │    └─ DwmCap (target-window preflight)
  ├─ FrameGrab (optional Shared Memory Reader)
  ├─ ForegroundInputTest
  └─ Injector / Hook Client
       └─ architecture-matched native helper + Hook DLL
```

## Integration sequence

1. Normalize the repository layout and repair solution/project references without deleting source.
2. Build the existing WPF application and record a clean baseline.
3. Integrate WGC behind the existing capture abstraction; preserve the MacroWorker and State Machine.
4. Make GDI fallback conditional and expose the selected provider and fallback reason.
5. Separate diagnostics preflight from runtime WGC verification.
6. Specify and test a versioned Shared Memory protocol before enabling FrameGrab.
7. Correct input-test reporting so API acceptance is not mistaken for observed game input.
8. Repair Injector/Hook lifecycle and architecture matching; test x86 and x64 independently.
9. Restore the WPF shell: MainWindow.xaml declares a WebView2 control, but the reviewed snapshot has no MainWindow.xaml.cs and the App project does not declare the WebView2 package. Verify the intended UI host and restore its initialization/bridge before treating Main WPF as runnable.
10. Wire MacroWorker to the unified CaptureOrchestrator. The current MacroWorker defaults to ProviderRegistry.GetCapture(\"print-window\") and uses a different DMO.VisualMacro provider contract; do not assume the new MacroSuite ICaptureProvider is already connected.
11. Run build, unit/integration tests, then DMO runtime regression tests.
12. Only after successful validation, identify obsolete files by dependency/reference analysis and remove them in a separate reviewed change.

## Project folder rename

Desired local folder name: `กำลังทำ_MacroSuite`.

The local Windows folder cannot be renamed by a GitHub repository operation. Before renaming, inspect references from scripts, shortcuts, build/publish settings, and other repositories. Keep the existing folder and backups until that check and a build from the renamed path succeed.

## Safety and verification rules

- No source deletion during initial integration.
- No claims of runtime verification based only on static diagnostics.
- No cross-bitness DLL injection.
- No enabling FrameGrab until producer/reader protocol tests pass.
- No merge to `main` until build and regression evidence is available.
