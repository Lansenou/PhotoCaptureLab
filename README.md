# PhotoCaptureLab

Root cause, repro harness, and a contention-safe wrapper for
`UnityEngine.Windows.WebCam.PhotoCapture` getting permanently stuck after one
failed capture while another app holds the camera.

## Symptom

After one failed photo, every new `PhotoCapture` instance fails until the app
restarts:

- `StartPhotoModeAsync`: "Photo Mode has already been started."
- `StopPhotoModeAsync`: "Photo Mode has not been started."
- Both return `hResult` `0x80004005` (E_FAIL, `-2147467259` as Unity's long).
- `Dispose` and recreating the instance do not help.

## Root cause

Confirmed by disassembly with Unity's public PDBs, not yet by a live camera run.

The managed class only holds a native pointer. Photo mode lives in two
process-global natives in `PlatformDependent/Win/Webcam/PhotoCapture.cpp`:

| Symbol | Meaning |
|---|---|
| `Unity::PhotoCapture::s_PhotoModeState` | 0 starting, 1 started, 2 stopping, 3 idle |
| `Unity::PhotoCapture::s_ActivateCaptureInstance` | instance that owns photo mode |

- `StartPhotoMode` refuses unless `WebCam.Mode` is None, the state is 3, and
  no instance owns photo mode. On success it sets state 0, the owner, and
  Mode=Photo, then starts the async MediaCapture chain.
- A failed start only reports the HRESULT to the callback. State stays 0.
- `StopPhotoMode` refuses unless the state is 1.
- `Dispose` clears the owner and Mode first, then calls
  `DeactivateLowLagCamera`, which resets the state to 3 only if this instance
  is still the owner. It no longer is, so the state stays 0, or 2 after a
  failed stop.
- Only the successful-stop handler and `MarkExitedPlayMode` (Editor only,
  absent from players) reset the state. In the Editor, leaving Play Mode
  recovers; a built player never does.

Same logic in 2022.3.32f1 (UWP ARM64, the HoloLens 2 player), 2022.3.62f3 and
6000.3.28f1 (Editor, Win64 Mono and IL2CPP players).

Also observed: with no camera present, the `CreateAsync` callback never
arrives, so every callback needs a timeout.

## What is in Lab/Assets/PhotoCaptureLab

- `ResilientPhotoCapture.cs`: `CaptureFrameAsync(frame => ...)` hands you the
  `PhotoCaptureFrame` while photo mode runs.
  `CaptureFrameAsync(cameraParameters, frame => ..., showHolograms)` takes your
  `CameraParameters` unchanged, except that a zero resolution becomes the
  highest supported one. `CaptureOutcome.Parameters` returns the parameters
  actually used. It captures one photo at a time,
  times out every callback, stops only after a successful start, decodes
  HRESULTs, and checks for and repairs the stuck state after `Dispose`.
  `StageChanged` reports each step (`Creating`, `StartingPhotoMode`,
  `Settling`, `TakingPhoto`, ... `Done`) on the calling thread, so a call from
  Unity's main thread can set UI text directly. `SettleTime` (default 0) waits
  between a successful start and the photo. `Settle`, when set, replaces it
  with your own check; returning false stops photo mode and reports
  `NotSteady`. `CallbackTimeout` bounds each
  native callback; pass a `CancellationToken` to bound the whole capture.
- `PhotoCaptureNativeState.cs`: reads the two globals, and writes state 3 only
  when no instance owns photo mode and the state is not idle.
- `PhotoCaptureGuardScan.cs`: finds the two globals in the loaded Unity module,
  with no symbols and no per-version table. It locates the
  "Photo Mode has already been started." string, the code that loads it, and the
  StartPhotoMode guard just before it (x64 `cmp dword [rip+d],3`; ARM64
  `adrp/ldr/cmp #3`), plus the owner compare and store. It needs exactly one
  match in writable data, or it reports Unsupported and never writes. The scan
  runs once per process and takes about 0.1 to 0.35 s; call
  `PhotoCaptureNativeState.Read()` at startup to pay it early.
- `HeadSteadiness.cs`: `WaitUntilSteadyAsync(head, steadyFor, maxDegrees,
  maxMeters, giveUpAfter)` for `Settle`. It checks the pose once per frame,
  restarts the countdown when the head moves past either limit, and returns
  false at `giveUpAfter`. Its `progress` callback gets 0..1 every frame for a
  loader bar, back to 0 when the head moves. `CaptureText.cs` turns stages and
  results into short status text (`stage.ToDisplayText()`). With a simulated head turning at 30 deg/s, 3 s steady:
  no turn took the photo after 3.00 s, a 2 s turn after 4.94 s, and a
  continuous turn returned `NotSteady` at 10 s.
- `MixedRealityCaptureMonitor.cs`: HoloLens (UWP) listener on
  `Windows.Media.Capture.AppCapture`, which reports system Mixed Reality Capture:
  Start menu, voice, Device Portal live stream, Miracast. With
  `SkipWhenCameraInUse`, the wrapper waits up to `MixedRealityCaptureWait` for
  MRC to stop, then reports `CameraUnavailable`. MRC starting between `Creating`
  and the photo stops photo mode and returns `Interrupted`
  (`CancelWhenMixedRealityCaptureStarts`); every change is recorded with its
  stage in `CaptureOutcome.MixedRealityCapture`. With `showHolograms` the photo
  itself goes through MRC, so changes are only recorded. Elsewhere the state is
  `Unavailable`.
- `CameraUsage.cs`: asks Windows' camera consent store which apps are
  streaming, so the wrapper can skip PhotoCapture while the camera is busy.
  Desktop only; returns empty on UWP.
- `PhotoCaptureHarness.cs`: buttons or `-pclScenario naive|resilient|retry|selftest`.
- `Editor/LabBuild.cs`: batch Win64 player build into `Build/`.
- `Editor/UwpCompileCheck.cs`: batch UWP script compile on 2022.3.
- `Editor/UwpBuild.cs`: batch x64 UWP solution build on 2022.3, to run the
  harness as a desktop UWP app (arguments from `LocalState/pcl-args.txt`).
- `Editor/GuardScanCheck.cs`: batch check of the scan against Unity module files.

## Where the scan was checked

The scan is not tied to these versions. `GuardScanCheck` found the PDB addresses
in all 18 optimized modules installed here: the 2022.3.32f1, 2022.3.62f3,
6000.3.28f1 and 6000.5.0b6 Editors and Win64 players, and the 2022.3.32f1 UWP
il2cpp ARM64 and x64 Master and Release players. The unoptimized UWP Debug players
use a different code shape, and the scan correctly reports them as Unsupported.

## Status

- Verified: compile on 6000.3.28f1 and UWP 2022.3.32f1; the in-process scan finds
  the globals in a Win64 player, and a forced poison (state 0, no owner) is
  repaired back to 3.
- Verified live, 6000.3.28f1 Win64 development Mono player, Logitech C920, with
  the Windows Camera app holding the camera:
  - `StartPhotoModeAsync` succeeds (S_OK): Frame Server shares the camera. Then
    `TakePhotoAsync` and `StopPhotoModeAsync` never call back. No error HRESULT
    arrives; contention shows up as hung callbacks.
  - After the timeouts and `Dispose`, the state is 2 (stopping) with no owner.
    With the repair off it stays that way for the life of the process, even
    after the Camera app closes.
  - With the repair on, `retry` failed twice with Timeout while the Camera app
    was open, repaired 2 -> 3 each time, and captured 2304x1536 BGRA32 on the
    first attempt after the Camera app closed.
  - A fresh instance's `StartPhotoModeAsync` and `StopPhotoModeAsync` return
    0x80004005 while the state is stuck, as the disassembly predicted.
  - With `SkipWhenCameraInUse` on (the default), the wrapper reports
    CameraUnavailable from the consent store instead of waiting 20 s for the
    hung callbacks.
- Verified live, 2022.3.32f1 UWP x64 il2cpp development player on the desktop
  (`Editor/UwpBuild.cs`), C920: the scan finds the globals in UnityPlayer.dll
  (state 1 during the photo, 3 after), the photo is captured, and AppCapture
  attaches and reports Idle. UWP il2cpp loads P/Invoke DLLs only from the
  package, so the module base comes from `il2cpp_resolve_icall` and the PE header
  instead of `GetModuleHandleW`; v0.3.0 and earlier threw DllNotFoundException
  there. With the app's camera consent set to Deny, `PhotoCapture.SupportedResolutions`
  never returned.
- Not yet verified: anything on a HoloLens 2, and a real AppCapture change
  (Game Bar did not start recording from a synthetic Win+Alt+R). The MRC
  cancel paths were checked with the `-pclMrcBefore` and `-pclMrcDuring`
  simulation on Win64.

## HRESULTs

| Code | Name |
|---|---|
| 0x80004005 | E_FAIL, Unity's own state check |
| 0xC00D3704 | MF_E_HW_MFT_FAILED_START_STREAMING |
| 0xC00D3EA2 | MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED |
| 0xC00D3EA3 | MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED |
| 0xC00DABE0 | MF_E_NO_CAPTURE_DEVICES_AVAILABLE |
| 0xC00DABE4 | MF_E_CAPTURE_ENGINE_INVALID_OP |
