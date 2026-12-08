# Changelog

## 0.9.0

- A photo with no fuss by default. `SkipWhenMixedRealityCaptureRecording` and
  `CancelWhenMixedRealityCaptureStarts` now default to off, so a running or
  starting MRC stream neither refuses nor stops a capture.
- `Retries` (default 3) and `RetryDelay` (1 s) retry every transient failure:
  `CameraUnavailable`, `Timeout` and `Interrupted`. Refusals you opt into are
  final. `RetriesAfterInterruption` and `RetryDelayAfterInterruption` are
  obsolete aliases. New `CaptureOutcome.RetriedAfter`.
- `StopTimeout` (default 3 s) replaces `CallbackTimeout` for the stop: after
  another app took the camera the stop never called back, which kept
  "Stopping the camera..." up for 10 s.
- Fixed: `Texture` was 2x2. `UploadImageDataToTexture` does not resize, so the
  texture is now created at the photo size, and a passed-in texture is
  reinitialized when its size or format differs.

## 0.8.0

- Installable as a UPM package, `com.lansenou.photocapturelab`: by git URL or
  from the scoped registry `https://unity.lansenou.com`. MIT license.
- After Mixed Reality Capture (for example a Device Portal live stream) starts
  mid-capture, `CaptureAsync` waits `RetryDelayAfterInterruption` (1 s) and
  tries again next to the stream, up to `RetriesAfterInterruption` times
  (default 1). New stage `WaitingToRetry`, new `CaptureOutcome.Attempts`.

## 0.7.0

- The library lives in `Assets/Plugins/PhotoCaptureLab` and compiles into its
  own `PhotoCaptureLab` assembly.

## 0.6.1

- "Done" also clears after `ResultTextDuration` (2 s). `FailureTextDuration`
  is an obsolete alias.

## 0.6.0

- `StatusTextChanged`: stage texts, then the result text, cleared after 2 s.

## 0.5.1

- `SkipWhenCameraInUse` defaults to false: Frame Server shares the camera with
  apps such as OBS. `CaptureOutcome.OtherCameraApps` names them, and
  `SkipWhenMixedRealityCaptureRecording` is a separate setting.

## 0.5.0

- `CaptureAsync` returns a `CaptureResult` (outcome, frame, texture) and takes
  `CameraParameters`; callbacks were removed.
