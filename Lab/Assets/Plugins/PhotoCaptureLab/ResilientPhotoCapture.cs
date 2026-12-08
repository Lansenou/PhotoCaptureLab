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
        Canceled,
        SubsystemPoisoned,
        /// <summary>The Settle check returned false; photo mode was stopped without a photo.</summary>
        NotSteady,
        /// <summary>
        /// System Mixed Reality Capture started before the photo arrived (CancelWhenMixedRealityCaptureStarts);
        /// photo mode was stopped without a photo, and the retries (Retries) were interrupted too.
        /// CaptureOutcome.MixedRealityCapture names the stages.
        /// </summary>
        Interrupted,
    }

    /// <summary>Progress of one capture, reported through ResilientPhotoCapture.StageChanged.</summary>
    public enum CaptureStage
    {
        WaitingForPreviousCapture,
        CheckingNativeState,
        CheckingCameraUsage,
        WaitingForMixedRealityCapture,
        /// <summary>The previous attempt failed with CameraUnavailable, Timeout or Interrupted; waiting RetryDelay.</summary>
        WaitingToRetry,
        Creating,
        StartingPhotoMode,
        Settling,
        TakingPhoto,
        StoppingPhotoMode,
        Disposing,
        RepairingNativeState,
        Done,
    }

    public sealed class CaptureOutcome
    {
        public CaptureStatus Status;
        public long StartHResult, CaptureHResult, StopHResult;
        /// <summary>The parameters passed to StartPhotoModeAsync, with any zero resolution already filled in.</summary>
        public CameraParameters Parameters;
        public bool RepairedNativeState;
        /// <summary>
        /// System Mixed Reality Capture seen during this capture, for example
        /// "recording before create; stopped during WaitingForMixedRealityCapture; started during TakingPhoto".
        /// Null when nothing was seen or AppCapture is unavailable (outside UWP).
        /// </summary>
        public string MixedRealityCapture;

        /// <summary>
        /// Other apps Windows' camera consent store listed as using the camera before the capture,
        /// for example "obs64.exe". Null when none, or on UWP where the store is not readable. Frame
        /// Server shares most cameras, so a listed app does not mean PhotoCapture will fail; when it
        /// does fail or time out, this names the likely reason.
        /// </summary>
        public string OtherCameraApps;

        /// <summary>1, plus one for each retry (ResilientPhotoCapture.Retries).</summary>
        public int Attempts = 1;

        /// <summary>The statuses of the earlier attempts, for example "Timeout, Interrupted"; null without retries.</summary>
        public string RetriedAfter;
        public string Detail;

        /// <summary>A SkipWhen... setting refused to open the camera; such a result is not retried.</summary>
        internal bool Refused;

        public override string ToString() =>
            $"{Status} {Parameters.cameraResolutionWidth}x{Parameters.cameraResolutionHeight} {Parameters.pixelFormat} start={Hr.Describe(StartHResult)} capture={Hr.Describe(CaptureHResult)} stop={Hr.Describe(StopHResult)}"
            + (Attempts > 1 ? $" attempts={Attempts} retried-after=[{RetriedAfter}]" : "")
            + (RepairedNativeState ? " repaired-native-state" : "") + (MixedRealityCapture != null ? " mrc=[" + MixedRealityCapture + "]" : "")
            + (OtherCameraApps != null ? " others=[" + OtherCameraApps + "]" : "") + (Detail != null ? " " + Detail : "");

        internal void NoteMixedRealityCapture(string note) =>
            MixedRealityCapture = MixedRealityCapture == null ? note : MixedRealityCapture + "; " + note;

        internal void AddDetail(string detail) => Detail = Detail == null ? detail : Detail + "; " + detail;
    }

    /// <summary>
    /// What one ResilientPhotoCapture.CaptureAsync call produced. Dispose it to release Frame's
    /// native image memory; Texture is yours to keep or Destroy.
    /// </summary>
    public sealed class CaptureResult : IDisposable
    {
        public CaptureResult(CaptureOutcome outcome) => Outcome = outcome;

        public CaptureOutcome Outcome { get; }

        public CaptureStatus Status => Outcome.Status;

        public bool Captured => Outcome.Status == CaptureStatus.Captured;

        /// <summary>
        /// The photo, null when none was taken. Status is Captured whenever it is set, unless the
        /// native state could not be repaired afterwards (SubsystemPoisoned, photo kept).
        /// It stays readable after photo mode has stopped:
        /// CopyRawImageDataIntoBuffer, TryGetCameraToWorldMatrix, TryGetProjectionMatrix and
        /// UploadImageDataToTexture work until this result is disposed. The native frame holds its
        /// own reference to the image buffer and copies of the matrices, released only by
        /// PhotoCaptureFrame.Dispose (UnityPlayer disassembly; on a C920 all 14155776 bytes and a
        /// second upload still matched after stop and dispose).
        /// </summary>
        public PhotoCaptureFrame Frame { get; internal set; }

        /// <summary>
        /// The photo uploaded into the texture passed to CaptureAsync, or a new BGRA32 texture.
        /// Null unless Frame is set, pixelFormat is BGRA32, the only format UploadImageDataToTexture
        /// accepts, and UploadToTexture true. The upload happens while photo mode is running.
        /// </summary>
        public Texture2D Texture { get; internal set; }

        public void Dispose()
        {
            Frame?.Dispose();
            Frame = null;
        }

        public override string ToString() => Outcome.ToString();
    }

    /// <summary>
    /// One photo per call through UnityEngine.Windows.WebCam.PhotoCapture, built for a camera
    /// that another application may hold:
    /// - one capture at a time per process, because Unity keeps photo mode in globals;
    /// - other apps Windows reports using the camera are recorded in OtherCameraApps, and refused
    ///   only with SkipWhenCameraInUse, because Frame Server usually shares the camera;
    /// - every native callback awaited with a timeout; with no camera, CreateAsync never calls back;
    /// - StopPhotoModeAsync only after a successful start, because Unity rejects a stop
    ///   unless s_PhotoModeState is Started;
    /// - after Dispose, a poisoned global state is reported, and repaired when
    ///   RepairNativeState is true and PhotoCaptureNativeState supports this Unity build.
    /// - CameraUnavailable, Timeout and Interrupted are retried (Retries); a repaired process
    ///   behaves like a fresh one.
    ///
    /// Timeouts: CallbackTimeout bounds each native callback, StopTimeout the stop. For a limit on
    /// the whole capture, retries included, pass a CancellationToken, for example
    /// new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token. Cancellation returns Canceled
    /// at the next callback; photo mode is still stopped and the instance disposed.
    /// </summary>
    public sealed class ResilientPhotoCapture
    {
        static readonly SemaphoreSlim s_Gate = new SemaphoreSlim(1, 1);

        public bool RepairNativeState = true;
        /// <summary>
        /// Desktop: return CameraUnavailable without opening the camera while Windows lists another
        /// app using it. Off by default: shared cameras (OBS, Teams) still take photos, while an
        /// exclusive holder (the Windows Camera app) hangs the callbacks until CallbackTimeout.
        /// </summary>
        public bool SkipWhenCameraInUse;

        /// <summary>
        /// UWP: wait up to MixedRealityCaptureWait for system Mixed Reality Capture to stop, then
        /// return CameraUnavailable without opening the camera. Off by default: HoloLens 2 shares the
        /// camera between an app and MRC, so the capture runs next to the recording or stream.
        /// </summary>
        public bool SkipWhenMixedRealityCaptureRecording;
        public TimeSpan CallbackTimeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Wait for StopPhotoModeAsync before disposing anyway. A C920 stops in about 10 ms; after
        /// another app took the camera the stop callback never arrived, and the native state left
        /// behind is repaired before the next attempt.
        /// </summary>
        public TimeSpan StopTimeout = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Wait between a successful StartPhotoModeAsync and TakePhotoAsync, so exposure, focus and
        /// white balance can settle. Reported as CaptureStage.Settling; cancellation ends it early,
        /// and photo mode is still stopped.
        /// </summary>
        public TimeSpan SettleTime = TimeSpan.Zero;

        /// <summary>
        /// Replaces SettleTime when set: awaited between a successful start and TakePhotoAsync, on the
        /// calling thread, during CaptureStage.Settling. Return true to take the photo, false to stop
        /// photo mode and return NotSteady. For example
        /// ct => HeadSteadiness.WaitUntilSteadyAsync(Camera.main.transform, ..., ct).
        /// </summary>
        public Func<CancellationToken, Task<bool>> Settle;

        /// <summary>
        /// UWP: how long to wait for system Mixed Reality Capture (Start menu, voice, Device Portal
        /// stream, Miracast) to stop before giving up with CameraUnavailable. Zero gives up at once.
        /// Only checked when SkipWhenMixedRealityCaptureRecording is true.
        /// </summary>
        public TimeSpan MixedRealityCaptureWait = TimeSpan.Zero;

        /// <summary>
        /// UWP: when system Mixed Reality Capture starts between Creating and the photo arriving, stop
        /// photo mode and return Interrupted, which Retries then retries. Off by default: the capture
        /// keeps going next to the new stream, and stopping photo mode while a Device Portal stream
        /// started is what hung StopPhotoModeAsync in 0.7.0. Ignored when showHolograms is true,
        /// because that photo is itself composed by MRC and might be what AppCapture reports.
        /// </summary>
        public bool CancelWhenMixedRealityCaptureStarts;

        /// <summary>
        /// Try again this many times after a transient failure: CameraUnavailable, Timeout or
        /// Interrupted, for example while another app or an MRC stream is starting or shutting down.
        /// A refusal by SkipWhenCameraInUse or SkipWhenMixedRealityCaptureRecording is final. Each
        /// retry waits RetryDelay first; CaptureOutcome.Attempts counts the tries. To bound the
        /// total time, pass a CancellationToken. Zero returns the first failure.
        /// </summary>
        public int Retries = 3;

        /// <summary>Wait before each retry, so a camera that is being released or taken can settle.</summary>
        public TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

        [Obsolete("Renamed to Retries; it now covers every transient failure.")]
        public int RetriesAfterInterruption
        {
            get => Retries;
            set => Retries = value;
        }

        [Obsolete("Renamed to RetryDelay.")]
        public TimeSpan RetryDelayAfterInterruption
        {
            get => RetryDelay;
            set => RetryDelay = value;
        }

        /// <summary>Upload BGRA32 photos into CaptureResult.Texture. Turn off when you only read Frame.</summary>
        public bool UploadToTexture = true;
        public Action<string> Log = Debug.Log;

        CaptureStage m_Stage;

        /// <summary>
        /// Raised as each capture moves through its stages, ending with Done. Raised on the thread
        /// that called CaptureAsync, Unity's main thread when you call it from a MonoBehaviour.
        /// </summary>
        public event Action<CaptureStage> StageChanged;

        /// <summary>
        /// Player-facing status for a text field: each stage's ToDisplayText while the capture runs,
        /// then "Done" after a photo or the failure's ToDisplayText, cleared to "" after
        /// ResultTextDuration unless a newer capture has changed it. Raised on the calling thread.
        /// </summary>
        public event Action<string> StatusTextChanged;

        /// <summary>The text StatusTextChanged last raised; "" when idle.</summary>
        public string StatusText { get; private set; } = "";

        /// <summary>How long "Done" or a failure stays in StatusText. Zero keeps it until the next capture.</summary>
        public TimeSpan ResultTextDuration = TimeSpan.FromSeconds(2);

        [Obsolete("Renamed to ResultTextDuration; it now applies to \"Done\" as well.")]
        public TimeSpan FailureTextDuration
        {
            get => ResultTextDuration;
            set => ResultTextDuration = value;
        }

        int m_StatusVersion;

        /// <summary>Highest supported resolution, BGRA32, no holograms.</summary>
        public static CameraParameters DefaultParameters => new CameraParameters { hologramOpacity = 0f, pixelFormat = CapturePixelFormat.BGRA32 };

        /// <summary>CaptureAsync with DefaultParameters and no holograms.</summary>
        public Task<CaptureResult> CaptureAsync(CancellationToken cancellationToken = default) =>
            CaptureAsync(DefaultParameters, false, null, cancellationToken);

        /// <summary>
        /// Takes one photo. parameters go unchanged to StartPhotoModeAsync, except that a zero
        /// cameraResolutionWidth or cameraResolutionHeight is replaced by the highest supported
        /// resolution. Build them with an initializer, not new CameraParameters(WebCamMode): that
        /// constructor calls SupportedResolutions.First() and throws when no camera is present.
        /// showHolograms goes to PhotoCapture.CreateAsync; on HoloLens also set hologramOpacity
        /// above 0 to see holograms in the photo. texture, when given, receives the upload instead
        /// of a new Texture2D. Dispose the result.
        /// </summary>
        public async Task<CaptureResult> CaptureAsync(CameraParameters parameters, bool showHolograms = false, Texture2D texture = null,
            CancellationToken cancellationToken = default)
        {
            if (s_Gate.CurrentCount == 0)
            {
                Report(CaptureStage.WaitingForPreviousCapture);
            }
            try
            {
                await s_Gate.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Report(CaptureStage.Done);
                var canceled = new CaptureResult(new CaptureOutcome
                {
                    Status = CaptureStatus.Canceled, Parameters = parameters, Detail = "canceled while waiting for the previous capture",
                });
                ShowResult(canceled.Outcome);
                return canceled;
            }
            var result = new CaptureResult(new CaptureOutcome { Parameters = parameters });
            var completed = false;
            try
            {
                await CaptureLockedAsync(result, parameters, showHolograms, texture, false, cancellationToken);
                while (ShouldRetry(result.Outcome, cancellationToken))
                {
                    result = await RetryAsync(result, parameters, showHolograms, texture, cancellationToken);
                }
                var outcome = result.Outcome;
                if (outcome.OtherCameraApps != null && !SkipWhenCameraInUse
                    && (outcome.Status == CaptureStatus.Timeout || outcome.Status == CaptureStatus.CameraUnavailable))
                {
                    outcome.AddDetail("camera also in use by " + outcome.OtherCameraApps);
                }
                completed = true;
                return result;
            }
            finally
            {
                s_Gate.Release();
                Report(CaptureStage.Done);
                ShowResult(completed ? result.Outcome : null);
            }
        }

        bool ShouldRetry(CaptureOutcome outcome, CancellationToken cancellationToken) =>
            outcome.Attempts <= Retries && !outcome.Refused && !cancellationToken.IsCancellationRequested
            && (outcome.Status == CaptureStatus.CameraUnavailable || outcome.Status == CaptureStatus.Timeout
                || outcome.Status == CaptureStatus.Interrupted);

        async Task<CaptureResult> RetryAsync(CaptureResult failed, CameraParameters parameters, bool showHolograms,
            Texture2D texture, CancellationToken cancellationToken)
        {
            var previous = failed.Outcome;
            Report(CaptureStage.WaitingToRetry);
            Log($"[PhotoCapture] attempt {previous.Attempts} {previous.Status}: {previous.Detail}; retrying in {RetryDelay.TotalSeconds:0.#} s");
            try
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                previous.AddDetail("canceled while waiting to retry");
                return failed;
            }
            var retry = new CaptureResult(new CaptureOutcome
            {
                Parameters = parameters, Attempts = previous.Attempts + 1, MixedRealityCapture = previous.MixedRealityCapture,
                RepairedNativeState = previous.RepairedNativeState,
                RetriedAfter = previous.RetriedAfter == null ? previous.Status.ToString() : previous.RetriedAfter + ", " + previous.Status,
            });
            await CaptureLockedAsync(retry, parameters, showHolograms, texture, true, cancellationToken);
            return retry;
        }

        /// <param name="retrying">A retry: MRC that is already recording is only noted.</param>
        async Task CaptureLockedAsync(CaptureResult result, CameraParameters parameters, bool showHolograms, Texture2D texture,
            bool retrying, CancellationToken cancellationToken)
        {
            var outcome = result.Outcome;
            Report(CaptureStage.CheckingNativeState);
            if (!EnsureNotPoisoned(outcome, "before create"))
            {
                return;
            }
            if (cancellationToken.IsCancellationRequested)
            {
                outcome.Status = CaptureStatus.Canceled;
                return;
            }
            Report(CaptureStage.CheckingCameraUsage);
            var users = CameraUsage.OtherAppsUsingCamera();
            if (users.Count > 0)
            {
                outcome.OtherCameraApps = string.Join(", ", users);
                if (SkipWhenCameraInUse)
                {
                    outcome.Refused = true;
                    outcome.Status = CaptureStatus.CameraUnavailable;
                    outcome.Detail = "in use by " + outcome.OtherCameraApps;
                    return;
                }
            }
            // GetStateAsync also starts the AppCapture listener that CancelWhenMixedRealityCaptureStarts needs.
            if (SkipWhenMixedRealityCaptureRecording && !retrying)
            {
                if (!await MixedRealityCaptureIdleAsync(outcome, cancellationToken))
                {
                    return;
                }
            }
            else if ((SkipWhenMixedRealityCaptureRecording || CancelWhenMixedRealityCaptureStarts)
                && await MixedRealityCaptureMonitor.GetStateAsync() == MixedRealityCaptureState.Recording)
            {
                outcome.NoteMixedRealityCapture("recording before create");
            }
            var resolution = PhotoCapture.SupportedResolutions.OrderByDescending(r => r.width * r.height).FirstOrDefault();
            if (resolution.width == 0)
            {
                outcome.Status = CaptureStatus.NoCamera;
                outcome.Detail = "PhotoCapture.SupportedResolutions is empty";
                return;
            }
            if (parameters.cameraResolutionWidth == 0 || parameters.cameraResolutionHeight == 0)
            {
                parameters.cameraResolutionWidth = resolution.width;
                parameters.cameraResolutionHeight = resolution.height;
            }
            outcome.Parameters = parameters;

            var interrupted = false;
            using (var interrupt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                void OnMixedRealityCapture(MixedRealityCaptureState state)
                {
                    var stage = m_Stage;
                    outcome.NoteMixedRealityCapture($"{(state == MixedRealityCaptureState.Recording ? "started" : "stopped")} during {stage}");
                    Log($"[PhotoCapture] Mixed Reality Capture {state} during {stage}");
                    var beforePhoto = stage >= CaptureStage.Creating && stage <= CaptureStage.TakingPhoto;
                    if (state == MixedRealityCaptureState.Recording && beforePhoto && CancelWhenMixedRealityCaptureStarts && !showHolograms)
                    {
                        interrupted = true;
                        interrupt.Cancel();
                    }
                }
                MixedRealityCaptureMonitor.Changed += OnMixedRealityCapture;
                try
                {
                    await CaptureCameraAsync(result, parameters, showHolograms, texture, interrupt.Token);
                }
                finally
                {
                    MixedRealityCaptureMonitor.Changed -= OnMixedRealityCapture;
                }
            }
            if (interrupted && outcome.Status == CaptureStatus.Canceled && !cancellationToken.IsCancellationRequested)
            {
                outcome.Status = CaptureStatus.Interrupted;
                outcome.Detail = "Mixed Reality Capture started before the photo; photo mode stopped";
            }
        }

        /// <summary>
        /// False, with CameraUnavailable, when system Mixed Reality Capture is still recording after
        /// MixedRealityCaptureWait. Polls once per frame on the calling thread.
        /// </summary>
        async Task<bool> MixedRealityCaptureIdleAsync(CaptureOutcome outcome, CancellationToken cancellationToken)
        {
            if (await MixedRealityCaptureMonitor.GetStateAsync() != MixedRealityCaptureState.Recording)
            {
                return true;
            }
            outcome.NoteMixedRealityCapture("recording before create");
            if (MixedRealityCaptureWait > TimeSpan.Zero)
            {
                Report(CaptureStage.WaitingForMixedRealityCapture);
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (MixedRealityCaptureMonitor.State == MixedRealityCaptureState.Recording && clock.Elapsed < MixedRealityCaptureWait)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        outcome.Status = CaptureStatus.Canceled;
                        return false;
                    }
                    await Task.Yield();
                }
                if (MixedRealityCaptureMonitor.State != MixedRealityCaptureState.Recording)
                {
                    outcome.NoteMixedRealityCapture($"stopped after {clock.Elapsed.TotalSeconds:F1} s");
                    return true;
                }
            }
            outcome.Refused = true;
            outcome.Status = CaptureStatus.CameraUnavailable;
            outcome.Detail = "Mixed Reality Capture is recording";
            return false;
        }

        async Task CaptureCameraAsync(CaptureResult result, CameraParameters parameters, bool showHolograms, Texture2D texture,
            CancellationToken cancellationToken)
        {
            var outcome = result.Outcome;
            PhotoCapture capture;
            try
            {
                Report(CaptureStage.Creating);
                capture = await Callback<PhotoCapture>(done => PhotoCapture.CreateAsync(showHolograms, c => done(c)), "CreateAsync", cancellationToken);
            }
            catch (Exception e) when (e is TimeoutException || e is OperationCanceledException)
            {
                Fail(outcome, e);
                return;
            }
            if (capture == null)
            {
                outcome.Status = CaptureStatus.NoCamera;
                outcome.Detail = "CreateAsync returned null";
                return;
            }

            var started = false;
            try
            {
                Report(CaptureStage.StartingPhotoMode);
                var start = await Callback<PhotoCapture.PhotoCaptureResult>(
                    done => capture.StartPhotoModeAsync(parameters, r => done(r)), "StartPhotoModeAsync", cancellationToken);
                outcome.StartHResult = start.hResult;
                Log($"[PhotoCapture] start {Hr.Describe(start.hResult)} {PhotoCaptureNativeState.Read()}");
                if (!start.success)
                {
                    outcome.Status = CaptureStatus.CameraUnavailable;
                    return;
                }
                started = true;

                if (Settle != null)
                {
                    Report(CaptureStage.Settling);
                    if (!await Settle(cancellationToken))
                    {
                        outcome.Status = CaptureStatus.NotSteady;
                        return;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                else if (SettleTime > TimeSpan.Zero)
                {
                    Report(CaptureStage.Settling);
                    await Task.Delay(SettleTime, cancellationToken);
                }
                Report(CaptureStage.TakingPhoto);
                // A callback after the timeout finds waiting false and disposes its own frame.
                var waiting = true;
                PhotoCaptureFrame taken = null;
                try
                {
                    var photo = await Callback<PhotoCapture.PhotoCaptureResult>(
                        done => capture.TakePhotoAsync((r, frame) =>
                        {
                            if (waiting && r.success && frame != null)
                            {
                                taken = frame;
                            }
                            else
                            {
                                frame?.Dispose();
                            }
                            done(r);
                        }), "TakePhotoAsync", cancellationToken);
                    outcome.CaptureHResult = photo.hResult;
                    outcome.Status = photo.success ? CaptureStatus.Captured : CaptureStatus.CameraUnavailable;
                }
                finally
                {
                    waiting = false;
                }
                if (taken != null)
                {
                    result.Frame = taken;
                    UploadTexture(result, parameters, texture);
                }
            }
            catch (Exception e) when (e is TimeoutException || e is OperationCanceledException)
            {
                Fail(outcome, e);
            }
            finally
            {
                if (started)
                {
                    try
                    {
                        Report(CaptureStage.StoppingPhotoMode);
                        var stop = await Callback<PhotoCapture.PhotoCaptureResult>(
                            done => capture.StopPhotoModeAsync(r => done(r)), "StopPhotoModeAsync", StopTimeout, CancellationToken.None);
                        outcome.StopHResult = stop.hResult;
                    }
                    catch (TimeoutException e)
                    {
                        outcome.Detail = (outcome.Detail + " " + e.Message).Trim();
                    }
                }
                Report(CaptureStage.Disposing);
                capture.Dispose();
                if (!EnsureNotPoisoned(outcome, "after dispose") && outcome.Status == CaptureStatus.Captured)
                {
                    outcome.Detail = (outcome.Detail + " photo kept; later captures need a repair or restart").Trim();
                }
            }
        }

        bool EnsureNotPoisoned(CaptureOutcome outcome, string when)
        {
            var snapshot = PhotoCaptureNativeState.Read();
            if (!snapshot.IsPoisoned)
            {
                return true;
            }
            if (RepairNativeState)
            {
                Report(CaptureStage.RepairingNativeState);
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

        void Report(CaptureStage stage)
        {
            m_Stage = stage;
            try
            {
                StageChanged?.Invoke(stage);
            }
            catch (Exception e)
            {
                Log($"[PhotoCapture] StageChanged handler threw {e}");
            }
            if (stage != CaptureStage.Done)
            {
                SetStatusText(stage.ToDisplayText());
            }
        }

        /// <summary>"Done" after a photo, otherwise the failure text; either is cleared after ResultTextDuration.</summary>
        void ShowResult(CaptureOutcome outcome)
        {
            if (outcome == null)
            {
                SetStatusText("");
                return;
            }
            var text = outcome.Status == CaptureStatus.Captured ? CaptureStage.Done.ToDisplayText() : outcome.ToDisplayText();
            var version = SetStatusText(text);
            if (ResultTextDuration > TimeSpan.Zero)
            {
                ClearStatusTextAfterAsync(version);
            }
        }

        async void ClearStatusTextAfterAsync(int version)
        {
            await Task.Delay(ResultTextDuration);
            if (m_StatusVersion == version)
            {
                SetStatusText("");
            }
        }

        int SetStatusText(string text)
        {
            m_StatusVersion++;
            if (text == StatusText)
            {
                return m_StatusVersion;
            }
            StatusText = text;
            try
            {
                StatusTextChanged?.Invoke(text);
            }
            catch (Exception e)
            {
                Log($"[PhotoCapture] StatusTextChanged handler threw {e}");
            }
            return m_StatusVersion;
        }

        void UploadTexture(CaptureResult result, CameraParameters parameters, Texture2D texture)
        {
            if (!UploadToTexture)
            {
                return;
            }
            if (parameters.pixelFormat != CapturePixelFormat.BGRA32)
            {
                result.Outcome.AddDetail($"no Texture: UploadImageDataToTexture needs BGRA32, not {parameters.pixelFormat}");
                return;
            }
            // UploadImageDataToTexture does not resize: on Windows D3D12 a 2x2 texture stayed 2x2.
            int width = parameters.cameraResolutionWidth, height = parameters.cameraResolutionHeight;
            var target = texture != null ? texture : new Texture2D(width, height, TextureFormat.BGRA32, false);
            try
            {
                if (target.width != width || target.height != height || target.format != TextureFormat.BGRA32)
                {
                    target.Reinitialize(width, height, TextureFormat.BGRA32, false);
                }
                result.Frame.UploadImageDataToTexture(target);
                result.Texture = target;
            }
            catch (Exception e)
            {
                if (target != texture)
                {
                    UnityEngine.Object.Destroy(target);
                }
                result.Outcome.AddDetail("UploadImageDataToTexture threw " + e.Message);
            }
        }

        static void Fail(CaptureOutcome outcome, Exception e)
        {
            outcome.Status = e is OperationCanceledException ? CaptureStatus.Canceled : CaptureStatus.Timeout;
            outcome.Detail = e.Message;
        }

        Task<T> Callback<T>(Action<Action<T>> begin, string operation, CancellationToken cancellationToken) =>
            Callback(begin, operation, CallbackTimeout, cancellationToken);

        async Task<T> Callback<T>(Action<Action<T>> begin, string operation, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<T>();
            begin(result => tcs.TrySetResult(result));
            using (var delay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                if (await Task.WhenAny(tcs.Task, Task.Delay(timeout, delay.Token)) == tcs.Task)
                {
                    delay.Cancel();
                    return tcs.Task.Result;
                }
            }
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException($"{operation} canceled before its callback arrived", cancellationToken);
            }
            throw new TimeoutException($"{operation} callback did not arrive within {timeout.TotalSeconds:0.#} s");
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
