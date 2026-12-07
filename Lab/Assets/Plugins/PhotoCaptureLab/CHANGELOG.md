# Changelog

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
