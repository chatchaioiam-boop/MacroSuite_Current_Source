# Integration Status — 7 Systems

Branch: `integration/7-systems-unification`

This is a source-review status, not a build or runtime test report.

## Changes committed on this branch

- Restored the intended `src/MacroSuite.*` directory structure in the Git branch by adding project/source files at their solution-referenced paths. Root-level imported copies are retained for now; no files have been deleted.
- Added a Windows GitHub Actions workflow to build the WPF app and managed project references with native HookDll build skipped, then run the Shared Frame Ring protocol harness. Latest run passed.
- Added `tests/MacroSuite.FrameGrab.ProtocolTests` to check the 64-byte header offsets, empty initial state, exact payload length, rotating slot selection, duplicate-sequence suppression, and invalid-stride rejection.
- Added a WebView2-based WPF MainWindow controller for window selection, DmoDiag/DwmCap, capture start/stop, MacroWorker start/stop, explicit ForegroundInputTest, and Shared Memory producer/reader controls. Hook readiness is shown as blocked rather than pretending it is installed.
- Added `MacroSuiteCaptureProviderAdapter`: MacroWorker now receives BGR Mats from the unified push-based CaptureOrchestrator, while retaining its existing state machine and pull-based provider interface.

- Added `docs/INTEGRATION_7_SYSTEMS.md` describing the target architecture and staged integration.
- Added `docs/SHARED_FRAME_RING_PROTOCOL_V2.md` and changed `SharedFrameRing.cs` to protocol v2:
  - explicit 64-byte header with non-overlapping fields;
  - producer-selected active slot;
  - named-mutex synchronization;
  - checked dimensions and exact payload copy length;
  - reader validates protocol version, explicit SlotCapacity, and mapping capacity;
  - reader can consume the latest published frame after connecting.
- Corrected DwmCap:
  - GetWindowDisplayAffinity is declared as BOOL;
  - x64 GetWindowLongPtr is used for extended styles;
  - DWM composition HRESULT is checked;
  - invalid HWND and cancellation are handled.
- Changed diagnostics verdict semantics:
  - `PreflightPassed` means no preflight blocker/warning;
  - it does not claim capture has been verified;
  - runtime verification is performed separately by waiting for a valid first frame.
- Hardened CaptureOrchestrator:
  - serializes Start/Stop/recovery;
  - waits up to four seconds for the first valid frame;
  - attempts GDI if WGC cannot start or cannot produce a valid first frame;
  - limits WGC-to-GDI recovery to one transition per run.
- Hardened WGC callback:
  - synchronizes callback with stop/dispose;
  - reports callback exceptions as capture faults;
  - no longer advertises ZeroCopy because the provider maps a staging texture.
- Hardened GDI provider:
  - validates HWND and dimensions;
  - checks DC/DIB setup;
  - emits no frame when both BitBlt and PrintWindow fail;
  - reports loop failures instead of silently terminating;
  - rate-limits repeated capture-failure notifications.
- Hardened NativeInjector:
  - validates HWND/PID and DLL path;
  - uses IsWow64Process2, enforces the current x64 HookDll architecture, and rejects mismatched targets;
  - requests narrower process rights;
  - checks remote write length and wait/thread results;
  - does not free the remote path buffer if the remote LoadLibrary thread times out;
  - explicitly does not claim that MsHook_Install or the named pipe is connected.

## Blocking integration work still open

1. **Repository layout:** the current tree has project files and source files at repository root, while `MacroSuite.sln` points to `src/MacroSuite.*` paths and project references point to sibling project directories. This layout must be normalized before a trustworthy solution build.
2. **Main WPF shell:** a WebView2 MainWindow code-behind and inline dashboard are now present. The dashboard wires window selection, diagnostics, capture, MacroWorker, input testing and FrameGrab. It compiles in CI but has not yet been launched on a desktop to verify WebView2 runtime behavior.
3. **MacroWorker integration:** a pull adapter now copies BGRA FrameView data from CaptureOrchestrator into BGR OpenCvSharp Mats and is the default MacroWorker provider. The adapter and WPF controller compile in CI; actual DMO/template runtime behavior still requires a local test.
4. **Hook installation:** NativeInjector currently loads a DLL only. It does not call the exported `MsHook_Install(pipeName)`; HookClient will not receive a pipe connection merely because LoadLibrary succeeded.
5. **DMO architecture:** the confirmed DMO target is x86, while the current HookDll project is x64-only. The corrected injector deliberately rejects mismatched architectures. An x86 HookDll plus an x86 helper/controller boundary is required before DMO hook integration can be enabled.
6. **Native hook lifecycle:** do not unload HookDll until `MsHook_Uninstall` has completed. DllMain must not perform complex trampoline teardown under Loader Lock.
7. **Verification:** Windows CI successfully compiled all managed projects with 0 warnings and 0 errors. The first FrameGrab protocol test run exposed a second-slot read mismatch; protocol v2 now stores SlotCapacity explicitly rather than deriving it from the view capacity. The rerun passed. No WGC runtime test, DMO runtime test, or hook integration test has been run against this branch.

## Next implementation order

1. Normalize source/project layout and restore a reproducible Windows build.
2. Restore a functioning Main WPF shell and central module lifecycle.
3. Add a pull adapter from CaptureOrchestrator frames to the legacy MacroWorker without changing its state machine.
4. Complete HookClient export invocation for same-bitness targets; then build/test the x86 hook/helper path for DMO.
5. Add automated tests for SharedFrame protocol v2 and lifecycle/fallback behavior.
6. Run Windows build and real DMO regression tests.
7. Only then remove duplicate or obsolete source files.
