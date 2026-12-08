# PhotoCaptureLab

Root cause, repro harness, and a contention-safe wrapper for
`UnityEngine.Windows.WebCam.PhotoCapture` getting permanently stuck after one
failed capture while another app holds the camera.

## Install

The library is the UPM package `com.lansenou.photocapturelab` (MIT). Install it
one of three ways:

- **Git URL.** Package Manager, `+`, "Install package from git URL...":
  `https://github.com/Lansenou/PhotoCaptureLab.git?path=/Lab/Assets/Plugins/PhotoCaptureLab#v0.9.0`.
  Drop `#v0.9.0` to follow `main`.
- **Scoped registry.** Project Settings, Package Manager, add a scoped registry
  with URL `https://unity.lansenou.com` and scope `com.lansenou`, then install
  "PhotoCaptureLab" from "My Registries". In `Packages/manifest.json` that is:

  ```json
  "scopedRegistries": [
    { "name": "Lansenou", "url": "https://unity.lansenou.com", "scopes": ["com.lansenou"] }
  ],
  "dependencies": { "com.lansenou.photocapturelab": "0.9.0" }
  ```

- **unitypackage.** Import a release `.unitypackage`; the scripts land in
  `Assets/Plugins/PhotoCaptureLab`. To upgrade, delete that folder first:
  Unity matches assets by GUID and would otherwise keep an older file layout.
  Switching to the UPM package also needs that folder deleted, since both
  define the same assembly.

## Usage

The scripts compile into their own `PhotoCaptureLab` assembly
(`PhotoCaptureLab.asmdef`, auto-referenced, all platforms). Code in
`Assembly-CSharp` sees it without setup; your own asmdefs add a reference to
`PhotoCaptureLab`. Keep one `ResilientPhotoCapture`, and call it from Unity's
main thread. Every call returns a `CaptureResult` with the `CaptureOutcome`, the
`PhotoCaptureFrame` and the `Texture2D`; there are no callbacks.

Take a photo into a texture:

```csharp
using PhotoCaptureLab;

var capture = new ResilientPhotoCapture();
using (var result = await capture.CaptureAsync())
{
    if (result.Captured)
    {
        rawImage.texture = result.Texture; // yours: Destroy it when done
    }
    else
    {
        Debug.Log($"{result.Status}: {result.Outcome.ToDisplayText()}");
    }
} // disposes the PhotoCaptureFrame
```

Pass your own `CameraParameters`, reuse a texture, and read the frame:

```csharp
var parameters = new CameraParameters
{
    cameraResolutionWidth = 1920,  // 0 = highest supported
    cameraResolutionHeight = 1080,
    hologramOpacity = 1f,
    pixelFormat = CapturePixelFormat.BGRA32, // Texture needs BGRA32
};
using (var result = await capture.CaptureAsync(parameters, showHolograms: true, texture: m_Photo))
{
    if (!result.Captured)
    {
        return;
    }
    var frame = result.Frame; // still valid after photo mode stopped
    if (frame.hasLocationData && frame.TryGetCameraToWorldMatrix(out var cameraToWorld)
        && frame.TryGetProjectionMatrix(out var projection))
    {
        PlacePhoto(cameraToWorld, projection);
    }
    var bytes = new List<byte>(frame.dataLength);
    frame.CopyRawImageDataIntoBuffer(bytes);
    Debug.Log(result.Outcome.Parameters.cameraResolutionWidth); // the parameters actually used
}
```

With another `pixelFormat` (NV12, JPEG), `Texture` is null and `Outcome.Detail`
says why; read the bytes from `Frame`. Set `UploadToTexture = false` to skip the
upload.

Status text, a steady head, and a timeout:

```csharp
var capture = new ResilientPhotoCapture
{
    CallbackTimeout = TimeSpan.FromSeconds(10),
    Settle = ct => HeadSteadiness.WaitUntilSteadyAsync(Camera.main.transform,
        TimeSpan.FromSeconds(3), maxDegrees: 2f, maxMeters: 0.02f,
        giveUpAfter: TimeSpan.FromSeconds(10), ct, p => loaderBar.fillAmount = p),
};
// Stage texts while it runs, then "Done" or the failure text for
// ResultTextDuration (default 2 s), then "".
capture.StatusTextChanged += text => statusText.text = text;

using (var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(60))) // retries included
using (var result = await capture.CaptureAsync(ResilientPhotoCapture.DefaultParameters, cancellationToken: cancel.Token))
{
    switch (result.Status)
    {
        case CaptureStatus.Captured: Show(result.Texture); break;
        case CaptureStatus.CameraUnavailable: // still busy after every retry; see Outcome.OtherCameraApps
        case CaptureStatus.Timeout:
        case CaptureStatus.Canceled:          // the 60 s ran out
        case CaptureStatus.NotSteady:
            break;
        case CaptureStatus.SubsystemPoisoned: // repair off or unsupported: restart the app
            break;
    }
    Debug.Log(result.Outcome); // status, HRESULTs, parameters, MRC changes, detail
}
```

Subscribe once, right after creating the `ResilientPhotoCapture` (for example
in `Awake`); every capture on that instance then updates the text. Show players
`StatusTextChanged`, not `Log`: `Log` (default `Debug.Log`) is developer
diagnostics with HRESULTs and native state. `Debug.Log(result.Outcome)` gives
the same detail for one capture. `StageChanged` gives the raw `CaptureStage`
if you want your own wording (`stage.ToDisplayText()` is the built-in one).

### A photo with no fuss

By default `CaptureAsync` asks for a photo and keeps at it until it has one:

- It does not refuse because another app or a Mixed Reality Capture recording
  or stream is using the camera, and it does not stop when MRC starts
  mid-capture. Windows Frame Server and HoloLens 2 share the camera.
- A transient failure (`CameraUnavailable`, `Timeout`, `Interrupted`) shows
  "The camera is busy. Trying again...", waits `RetryDelay` (1 s) and tries
  again, up to `Retries` times (default 3). `Outcome.Attempts` and
  `Outcome.RetriedAfter` say what happened.
- A stop that does not call back is abandoned after `StopTimeout` (3 s), not
  `CallbackTimeout`; the stuck native state is repaired before the next try.

Measured with a C920 while the Windows Camera app held it: closing the Camera
app 8 s into the request gave the photo on attempt 3 after 49 s; holding it for
30 s gave the photo on attempt 4 after 53 s. The first attempt after the
Camera app closed still timed out both times. Without contention a photo takes
4 to 5 s, and stops take under 20 ms.

To opt back into the old checks, set `SkipWhenCameraInUse`,
`SkipWhenMixedRealityCaptureRecording` (with `MixedRealityCaptureWait`) or
`CancelWhenMixedRealityCaptureStarts`. Their refusals are final and not
retried. The MRC paths are tested with a simulated AppCapture state on Win64,
not yet on a HoloLens.

`StageChanged`, `StatusTextChanged` and `Settle` are the only delegates left: they report progress
and decide when to shoot while the capture runs, so they cannot be part of the
final result.

## Symptom

After one failed photo, every new `PhotoCapture` instance fails until the app
restarts:

- `StartPhotoModeAsync`: "Photo Mode has already been started."
- `StopPhotoModeAsync`: "Photo Mode has not been started."
- Both return `hResult` `0x80004005` (E_FAIL, `-2147467259` as Unity's long).
- `Dispose` and recreating the instance do not help.

## Root cause

Found by disassembly with Unity's public PDBs. Seen live on 6000.3.28f1 Win64
with a C920: while the Windows Camera app held it, `TakePhotoAsync` and
`StopPhotoModeAsync` never called back, the state was left stuck, and after
the repair the next capture took a photo.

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

## What is in the lab

The library is in `Lab/Assets/Plugins/PhotoCaptureLab`, with
`PhotoCaptureLab.asmdef`; the harness and editor scripts are in
`Lab/Assets/PhotoCaptureLab`.

- `ResilientPhotoCapture.cs`: `CaptureAsync(cameraParameters, showHolograms,
  texture)` returns a disposable `CaptureResult`: `Outcome`, `Frame` (the
  `PhotoCaptureFrame`, readable until the result is disposed) and `Texture`
  (uploaded while photo mode runs, BGRA32 only). It takes your
  `CameraParameters` unchanged, except that a zero resolution becomes the
  highest supported one. `CaptureOutcome.Parameters` returns the parameters
  actually used. The frame outliving `StopPhotoModeAsync` and `Dispose` comes
  from the UnityPlayer disassembly: the native frame holds its own reference to
  the image buffer and its own matrices, and only `PhotoCaptureFrame.Dispose`
  releases them. It captures one photo at a time,
  times out every callback, stops only after a successful start, decodes
  HRESULTs, and checks for and repairs the stuck state after `Dispose`.
  `StageChanged` reports each step (`Creating`, `StartingPhotoMode`,
  `Settling`, `TakingPhoto`, ... `Done`, plus `WaitingToRetry`) on the calling thread, so a call from
  Unity's main thread can set UI text directly. `SettleTime` (default 0) waits
  between a successful start and the photo. `Settle`, when set, replaces it
  with your own check; returning false stops photo mode and reports
  `NotSteady`. `CallbackTimeout` bounds each
  native callback and `StopTimeout` the stop; pass a `CancellationToken` to
  bound the whole capture, retries included. The texture is sized to the photo
  (a passed-in texture is reinitialized if needed), because
  `UploadImageDataToTexture` does not resize: a 2x2 texture stayed 2x2 on D3D12.
  Its rows are bottom-up, so it is the frame flipped vertically.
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
  Start menu, voice, Device Portal live stream, Miracast. It only runs when an
  MRC option is on (both default off). With
  `SkipWhenMixedRealityCaptureRecording`, the wrapper waits up to `MixedRealityCaptureWait` for
  MRC to stop, then reports `CameraUnavailable`. With
  `CancelWhenMixedRealityCaptureStarts`, MRC starting between `Creating`
  and the photo stops photo mode and returns `Interrupted`, which is retried;
  every change is recorded with its
  stage in `CaptureOutcome.MixedRealityCapture`. With `showHolograms` the photo
  itself goes through MRC, so changes are only recorded. Elsewhere the state is
  `Unavailable`.
- `CameraUsage.cs`: asks Windows' camera consent store which apps are
  streaming. The wrapper records them in `CaptureOutcome.OtherCameraApps` and
  names them when a capture fails or times out. It refuses to open the camera
  only with `SkipWhenCameraInUse` (default off): Frame Server shares most
  cameras, so with OBS streaming the C920 PhotoCapture still works, while the
  Windows Camera app hangs the callbacks. Desktop only; returns empty on UWP.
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
  - With `SkipWhenCameraInUse` on, the wrapper reports CameraUnavailable from
    the consent store instead of waiting 20 s for the hung callbacks. It is off
    by default since 0.5.1: OBS listed in the consent store blocked captures
    that work.
- Verified live, 2022.3.32f1 UWP x64 il2cpp development player on the desktop
  (`Editor/UwpBuild.cs`), C920: the scan finds the globals in UnityPlayer.dll
  (state 1 during the photo, 3 after), the photo is captured, and AppCapture
  attaches and reports Idle. UWP il2cpp loads P/Invoke DLLs only from the
  package, so the module base comes from `il2cpp_resolve_icall` and the PE header
  instead of `GetModuleHandleW`; v0.3.0 and earlier threw DllNotFoundException
  there. With the app's camera consent set to Deny, `PhotoCapture.SupportedResolutions`
  never returned.
- `CaptureAsync` (0.5.0) compiles for Win64 6000.3.28f1 and UWP 2022.3.32f1 and
  returns NoCamera with no camera attached. Reading `Frame` after the call
  returned (the harness re-uploads it and compares with `Texture`) is not yet
  run on a camera.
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
