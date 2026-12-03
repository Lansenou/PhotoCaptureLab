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
- `PhotoCaptureNativeState.cs`: reads the two globals, and writes state 3 only
  when no instance owns photo mode and the state is not idle. Rows are pinned
  to exact module builds (PE TimeDateStamp and SizeOfImage) plus a signature
  check of the StartPhotoMode guard (x64 `cmp [rip+d],3`; ARM64 `adrp/ldr/cmp
  #3`). Any other build reports Unsupported and is never written. Regenerate
  rows for a new Unity version with `_tools/table.py`.
- `CameraUsage.cs`: asks Windows' camera consent store which apps are
  streaming, so the wrapper can skip PhotoCapture while the camera is busy.
  Desktop only; returns empty on UWP.
- `PhotoCaptureHarness.cs`: buttons or `-pclScenario naive|resilient|retry|selftest`.
- `Editor/LabBuild.cs`: batch Win64 player build into `Build/`.
- `Editor/UwpCompileCheck.cs`: batch UWP script compile on 2022.3.

## Supported builds for the repair

2022.3.32f1 UWP il2cpp ARM64 and x64 (Master, Release); 2022.3.62f3 Editor and
Win64 Mono players; 6000.3.28f1 Editor and Win64 Mono and IL2CPP players. UWP
Debug configurations are not supported.

## Status

- Verified: compile on 6000.3.28f1 and UWP 2022.3.32f1; the probe identifies the
  Win64 development player and reads state 3 at startup; the ARM64 guard decoder
  matches both HoloLens player configurations and rejects a mismatched row.
- Not yet verified: a live run with a camera held by another app, the real
  contention HRESULT, the repair restoring capture, and anything on a HoloLens 2.

## HRESULTs

| Code | Name |
|---|---|
| 0x80004005 | E_FAIL, Unity's own state check |
| 0xC00D3704 | MF_E_HW_MFT_FAILED_START_STREAMING |
| 0xC00D3EA2 | MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED |
| 0xC00D3EA3 | MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED |
| 0xC00DABE0 | MF_E_NO_CAPTURE_DEVICES_AVAILABLE |
| 0xC00DABE4 | MF_E_CAPTURE_ENGINE_INVALID_OP |
