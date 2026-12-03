using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Windows.WebCam;

namespace PhotoCaptureLab
{
    public enum CaptureStatus
    {
        Captured,
        NoCamera,
        CameraUnavailable,
        Timeout,
        SubsystemPoisoned,
    }

    public sealed class CaptureOutcome
    {
        public CaptureStatus Status;
        public long StartHResult, CaptureHResult, StopHResult;
        /// <summary>The parameters passed to StartPhotoModeAsync, with any zero resolution already filled in.</summary>
        public CameraParameters Parameters;
        public bool RepairedNativeState;
        public string Detail;

        public override string ToString() =>
            $"{Status} {Parameters.cameraResolutionWidth}x{Parameters.cameraResolutionHeight} {Parameters.pixelFormat} start={Hr.Describe(StartHResult)} capture={Hr.Describe(CaptureHResult)} stop={Hr.Describe(StopHResult)}"
            + (RepairedNativeState ? " repaired-native-state" : "") + (Detail != null ? " " + Detail : "");
    }

    /// <summary>
    /// One photo per call through UnityEngine.Windows.WebCam.PhotoCapture, built for a camera
    /// that another application may hold:
    /// - one capture at a time per process, because Unity keeps photo mode in globals;
    /// - no PhotoCapture call while Windows reports another app using the camera
    ///   (SkipWhenCameraInUse), so a contention failure cannot poison the globals;
    /// - every native callback awaited with a timeout; with no camera, CreateAsync never calls back;
    /// - StopPhotoModeAsync only after a successful start, because Unity rejects a stop
    ///   unless s_PhotoModeState is Started;
    /// - after Dispose, a poisoned global state is reported, and repaired when
    ///   RepairNativeState is true and PhotoCaptureNativeState supports this Unity build.
    /// Call again later to retry; a repaired process behaves like a fresh one.
    /// </summary>
    public sealed class ResilientPhotoCapture
    {
        static readonly SemaphoreSlim s_Gate = new SemaphoreSlim(1, 1);

        public bool RepairNativeState = true;
        public bool SkipWhenCameraInUse = true;
        public TimeSpan CallbackTimeout = TimeSpan.FromSeconds(10);
        public Action<string> Log = Debug.Log;

        /// <summary>
        /// Takes one photo and passes its PhotoCaptureFrame to onFrame while photo mode is still
        /// running. The frame is disposed when onFrame returns, so copy what you need inside it
        /// (UploadImageDataToTexture, CopyRawImageDataIntoBuffer, TryGetCameraToWorldMatrix,
        /// TryGetProjectionMatrix). onFrame runs on the main thread; an exception from it is
        /// recorded in Detail and does not skip stop or dispose.
        /// Uses the highest supported resolution, BGRA32, and no holograms.
        /// </summary>
        public Task<CaptureOutcome> CaptureFrameAsync(Action<PhotoCaptureFrame> onFrame) =>
            CaptureFrameAsync(new CameraParameters { hologramOpacity = 0f, pixelFormat = CapturePixelFormat.BGRA32 }, onFrame);

        /// <summary>
        /// CaptureFrameAsync with your CameraParameters, passed unchanged to StartPhotoModeAsync,
        /// except that a zero cameraResolutionWidth or cameraResolutionHeight is replaced by the
        /// highest supported resolution. Build them with an initializer, not
        /// new CameraParameters(WebCamMode): that constructor calls SupportedResolutions.First()
        /// and throws when no camera is present. showHolograms goes to PhotoCapture.CreateAsync; on
        /// HoloLens also set hologramOpacity above 0 to see holograms in the photo.
        /// </summary>
        public async Task<CaptureOutcome> CaptureFrameAsync(CameraParameters parameters, Action<PhotoCaptureFrame> onFrame, bool showHolograms = false)
        {
            if (onFrame == null)
            {
                throw new ArgumentNullException(nameof(onFrame));
            }
            await s_Gate.WaitAsync();
            try
            {
                return await CaptureLockedAsync(parameters, showHolograms, onFrame);
            }
            finally
            {
                s_Gate.Release();
            }
        }

        /// <summary>CaptureFrameAsync that uploads the frame into target, or a new BGRA32 texture.</summary>
        public async Task<(CaptureOutcome, Texture2D)> CaptureToTextureAsync(Texture2D target = null)
        {
            Texture2D texture = null;
            var outcome = await CaptureFrameAsync(frame =>
            {
                texture = target != null ? target : new Texture2D(2, 2, TextureFormat.BGRA32, false);
                frame.UploadImageDataToTexture(texture);
            });
            return (outcome, outcome.Status == CaptureStatus.Captured ? texture : null);
        }

        async Task<CaptureOutcome> CaptureLockedAsync(CameraParameters parameters, bool showHolograms, Action<PhotoCaptureFrame> onFrame)
        {
            var outcome = new CaptureOutcome { Parameters = parameters };
            if (!EnsureNotPoisoned(outcome, "before create"))
            {
                return outcome;
            }
            if (SkipWhenCameraInUse)
            {
                var users = CameraUsage.OtherAppsUsingCamera();
                if (users.Count > 0)
                {
                    outcome.Status = CaptureStatus.CameraUnavailable;
                    outcome.Detail = "in use by " + string.Join(", ", users);
                    return outcome;
                }
            }
            var resolution = PhotoCapture.SupportedResolutions.OrderByDescending(r => r.width * r.height).FirstOrDefault();
            if (resolution.width == 0)
            {
                outcome.Status = CaptureStatus.NoCamera;
                outcome.Detail = "PhotoCapture.SupportedResolutions is empty";
                return outcome;
            }
            if (parameters.cameraResolutionWidth == 0 || parameters.cameraResolutionHeight == 0)
            {
                parameters.cameraResolutionWidth = resolution.width;
                parameters.cameraResolutionHeight = resolution.height;
            }
            outcome.Parameters = parameters;

            PhotoCapture capture;
            try
            {
                capture = await Callback<PhotoCapture>(done => PhotoCapture.CreateAsync(showHolograms, c => done(c)), "CreateAsync");
            }
            catch (TimeoutException e)
            {
                outcome.Status = CaptureStatus.Timeout;
                outcome.Detail = e.Message;
                return outcome;
            }
            if (capture == null)
            {
                outcome.Status = CaptureStatus.NoCamera;
                outcome.Detail = "CreateAsync returned null";
                return outcome;
            }

            var started = false;
            try
            {
                var start = await Callback<PhotoCapture.PhotoCaptureResult>(
                    done => capture.StartPhotoModeAsync(parameters, r => done(r)), "StartPhotoModeAsync");
                outcome.StartHResult = start.hResult;
                Log($"[PhotoCapture] start {Hr.Describe(start.hResult)} {PhotoCaptureNativeState.Read()}");
                if (!start.success)
                {
                    outcome.Status = CaptureStatus.CameraUnavailable;
                    return outcome;
                }
                started = true;

                var photo = await Callback<PhotoCapture.PhotoCaptureResult>(
                    done => capture.TakePhotoAsync((r, frame) =>
                    {
                        try
                        {
                            if (r.success && frame != null)
                            {
                                onFrame(frame);
                            }
                        }
                        catch (Exception e)
                        {
                            outcome.Detail = "onFrame threw " + e;
                        }
                        finally
                        {
                            frame?.Dispose();
                            done(r);
                        }
                    }), "TakePhotoAsync");
                outcome.CaptureHResult = photo.hResult;
                outcome.Status = photo.success ? CaptureStatus.Captured : CaptureStatus.CameraUnavailable;
            }
            catch (TimeoutException e)
            {
                outcome.Status = CaptureStatus.Timeout;
                outcome.Detail = e.Message;
            }
            finally
            {
                if (started)
                {
                    try
                    {
                        var stop = await Callback<PhotoCapture.PhotoCaptureResult>(
                            done => capture.StopPhotoModeAsync(r => done(r)), "StopPhotoModeAsync");
                        outcome.StopHResult = stop.hResult;
                    }
                    catch (TimeoutException e)
                    {
                        outcome.Detail = (outcome.Detail + " " + e.Message).Trim();
                    }
                }
                capture.Dispose();
                if (!EnsureNotPoisoned(outcome, "after dispose") && outcome.Status == CaptureStatus.Captured)
                {
                    outcome.Detail = (outcome.Detail + " photo kept; later captures need a repair or restart").Trim();
                }
            }
            return outcome;
        }

        bool EnsureNotPoisoned(CaptureOutcome outcome, string when)
        {
            var snapshot = PhotoCaptureNativeState.Read();
            if (!snapshot.IsPoisoned)
            {
                return true;
            }
            if (RepairNativeState && PhotoCaptureNativeState.TryRepair(out var before))
            {
                outcome.RepairedNativeState = true;
                Log($"[PhotoCapture] repaired poisoned state {when}: {before} -> {PhotoCaptureNativeState.Read()}");
                return true;
            }
            outcome.Status = CaptureStatus.SubsystemPoisoned;
            outcome.Detail = $"{when}: {snapshot}";
            return false;
        }

        async Task<T> Callback<T>(Action<Action<T>> begin, string operation)
        {
            var tcs = new TaskCompletionSource<T>();
            begin(result => tcs.TrySetResult(result));
            if (await Task.WhenAny(tcs.Task, Task.Delay(CallbackTimeout)) != tcs.Task)
            {
                throw new TimeoutException($"{operation} callback did not arrive within {CallbackTimeout.TotalSeconds:0} s");
            }
            return tcs.Task.Result;
        }
    }

    /// <summary>Names for the HRESULTs PhotoCapture surfaces. Unity sign-extends them into a long.</summary>
    public static class Hr
    {
        public static string Describe(long hResult)
        {
            var code = unchecked((uint)hResult);
            return code == 0 ? "S_OK" : $"0x{code:X8} {Name(code)}";
        }

        public static string Name(uint code)
        {
            switch (code)
            {
                case 0x80004005: return "E_FAIL (Unity's own state-machine rejection, e.g. 'Photo Mode has already been started.')";
                case 0x80070005: return "E_ACCESSDENIED (camera privacy setting blocks desktop apps)";
                case 0x80070020: return "HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION)";
                case 0x800700AA: return "HRESULT_FROM_WIN32(ERROR_BUSY)";
                case 0x80070964: return "HRESULT_FROM_WIN32(ERROR_DEVICE_IN_USE)";
                case 0xC00D3704: return "MF_E_HW_MFT_FAILED_START_STREAMING (camera in use by another app)";
                case 0xC00D3EA2: return "MF_E_VIDEO_RECORDING_DEVICE_INVALIDATED";
                case 0xC00D3EA3: return "MF_E_VIDEO_RECORDING_DEVICE_PREEMPTED";
                case 0xC00DABE0: return "MF_E_NO_CAPTURE_DEVICES_AVAILABLE";
                case 0xC00DABE4: return "MF_E_CAPTURE_ENGINE_INVALID_OP";
                case 0xC00D3E85: return "MF_E_SHUTDOWN";
                case 0xC00D36B2: return "MF_E_INVALIDREQUEST";
                case 0xC00D36B4: return "MF_E_INVALIDMEDIATYPE";
                default: return "(unknown)";
            }
        }
    }
}
