using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Windows.WebCam;

namespace PhotoCaptureLab
{
    /// <summary>
    /// Repro and recovery harness. Spawns itself in any scene.
    /// Buttons, or command line for a player run:
    ///   -pclScenario naive|resilient|retry   run once at startup (retry loops until a photo lands)
    ///   -pclScenario selftest                camera-free check of the decoded state machine (needs CreateAsync to call back)
    ///   -pclRepair 0|1                       resilient repair of poisoned native state (default 1)
    ///   -pclSkipInUse 0|1                    resilient skip while Windows reports another app on the camera (default 0)
    ///   -pclRetrySeconds N                   retry interval (default 5)
    ///   -pclSettleSeconds N                  resilient wait between start and take (default 0)
    ///   -pclSteadySeconds N                  resilient Settle on a simulated head held still for N s (2 deg, 3 cm, give up at 10 s)
    ///   -pclWobbleSeconds N                  turn that head at 30 deg/s for the first N s of settling
    ///   -pclHolograms 0|1                    resilient showHolograms (default 0)
    ///   -pclMrcBefore N                      simulate system MRC recording at startup, stopping after N s
    ///   -pclMrcWait N                        resilient MixedRealityCaptureWait (default 0)
    ///   -pclMrcDuring Stage                  simulate system MRC starting when the capture reaches Stage
    ///   -pclRetries N                        resilient Retries (default 3)
    ///   -pclCancelOnMrc 0|1                  resilient CancelWhenMixedRealityCaptureStarts (default 0)
    ///   -pclSkipMrc 0|1                      resilient SkipWhenMixedRealityCaptureRecording (default 0)
    ///   -pclStartDelay N                     resilient: wait N s before the first capture
    ///   -pclRepeat N                         resilient: capture N times, 3 s apart (default 1)
    ///   -pclQuitAfter N                      quit after N seconds
    /// On UWP, which passes no command line, put the arguments in pcl-args.txt in persistentDataPath.
    /// "naive" is the reported pattern: create, start, take photo, then stop and dispose in a
    /// finally, recreating a new PhotoCapture on every attempt.
    /// </summary>
    public sealed class PhotoCaptureHarness : MonoBehaviour
    {
        readonly List<string> m_Lines = new List<string>();
        readonly ResilientPhotoCapture m_Resilient = new ResilientPhotoCapture();
        Texture2D m_LastPhoto;
        bool m_Busy, m_Retrying;
        float m_RetrySeconds = 5f;
        Vector2 m_Scroll;
        Transform m_Head;
        float m_WobbleUntil = -1f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject(nameof(PhotoCaptureHarness));
            DontDestroyOnLoad(go);
            go.AddComponent<PhotoCaptureHarness>();
        }

        void Awake()
        {
            m_Resilient.Log = Print;
            var mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
            m_Resilient.StageChanged += stage =>
                Print($"stage {stage} \"{stage.ToDisplayText()}\" mainThread={System.Threading.Thread.CurrentThread.ManagedThreadId == mainThread}");
            m_Resilient.StatusTextChanged += text =>
                Print($"status text \"{text}\" mainThread={System.Threading.Thread.CurrentThread.ManagedThreadId == mainThread}");
            if (float.TryParse(Arg("-pclSettleSeconds"), out var settle))
            {
                m_Resilient.SettleTime = TimeSpan.FromSeconds(settle);
            }
            if (float.TryParse(Arg("-pclMrcWait"), out var mrcWait))
            {
                m_Resilient.MixedRealityCaptureWait = TimeSpan.FromSeconds(mrcWait);
            }
            if (float.TryParse(Arg("-pclMrcBefore"), out var mrcBefore))
            {
                MixedRealityCaptureMonitor.Simulate(MixedRealityCaptureState.Recording);
                Invoke(nameof(SimulateMrcStop), mrcBefore);
            }
            if (int.TryParse(Arg("-pclRetries"), out var retries))
            {
                m_Resilient.Retries = retries;
            }
            if (Enum.TryParse<CaptureStage>(Arg("-pclMrcDuring"), out var mrcDuring))
            {
                m_Resilient.StageChanged += stage =>
                {
                    if (stage == mrcDuring && MixedRealityCaptureMonitor.State != MixedRealityCaptureState.Recording)
                    {
                        MixedRealityCaptureMonitor.Simulate(MixedRealityCaptureState.Recording);
                    }
                };
            }
            if (float.TryParse(Arg("-pclSteadySeconds"), out var steady))
            {
                UseSimulatedHead(steady, float.TryParse(Arg("-pclWobbleSeconds"), out var wobble) ? wobble : 0f);
            }
            Print($"Unity {Application.unityVersion} {(Application.isEditor ? "Editor" : "Player")} {PhotoCaptureNativeState.Read()}");
            Print("camera in use by: [" + string.Join(", ", CameraUsage.OtherAppsUsingCamera()) + "]");
            m_Resilient.RepairNativeState = Arg("-pclRepair") != "0";
            m_Resilient.SkipWhenCameraInUse = Arg("-pclSkipInUse") == "1";
            m_Resilient.CancelWhenMixedRealityCaptureStarts = Arg("-pclCancelOnMrc") == "1";
            m_Resilient.SkipWhenMixedRealityCaptureRecording = Arg("-pclSkipMrc") == "1";
            if (float.TryParse(Arg("-pclRetrySeconds"), out var seconds))
            {
                m_RetrySeconds = seconds;
            }
            if (float.TryParse(Arg("-pclQuitAfter"), out var quit))
            {
                Invoke(nameof(Quit), quit);
            }
            MixedRealityCaptureMonitor.Changed += state => Print($"AppCapture changed: {state}");
            Run(LogMixedRealityCaptureAsync());
            switch (Arg("-pclScenario"))
            {
                case "naive": Run(NaiveAsync()); break;
                case "resilient": Run(ResilientRepeatAsync()); break;
                case "retry": Run(RetryLoopAsync()); break;
                case "selftest": Run(SelfTestAsync()); break;
            }
        }

        /// <summary>
        /// Settles on a stand-in head that turns at 30 deg/s for wobbleSeconds after Settling begins,
        /// then holds still: expect the photo about wobbleSeconds + steadySeconds later.
        /// </summary>
        void UseSimulatedHead(float steadySeconds, float wobbleSeconds)
        {
            m_Head = new GameObject("SimulatedHead").transform;
            m_Head.SetParent(transform, false);
            m_Resilient.StageChanged += stage =>
            {
                if (stage == CaptureStage.Settling)
                {
                    m_WobbleUntil = Time.realtimeSinceStartup + wobbleSeconds;
                }
            };
            m_Resilient.Settle = async ct =>
            {
                var begin = Time.realtimeSinceStartup;
                var beginFrame = Time.frameCount;
                var resets = 0;
                var last = 0f;
                var steady = await HeadSteadiness.WaitUntilSteadyAsync(m_Head, TimeSpan.FromSeconds(steadySeconds), 2f, 0.03f,
                    TimeSpan.FromSeconds(10), ct, p =>
                    {
                        resets += p < last ? 1 : 0;
                        last = p;
                    });
                Print($"steady={steady} after {Time.realtimeSinceStartup - begin:F2} s, {Time.frameCount - beginFrame} frames, progress resets={resets} last={last:F2}");
                return steady;
            };
        }

        void Update()
        {
            if (m_Head != null && Time.realtimeSinceStartup < m_WobbleUntil)
            {
                m_Head.Rotate(0f, 30f * Time.unscaledDeltaTime, 0f);
            }
        }

        void SimulateMrcStop() => MixedRealityCaptureMonitor.Simulate(MixedRealityCaptureState.Idle);

        void Quit()
        {
            Print("quit " + PhotoCaptureNativeState.Read());
            Application.Quit();
        }

        static string[] s_Args;

        /// <summary>Command-line value, or from pcl-args.txt in persistentDataPath (UWP gets no command line).</summary>
        static string Arg(string name)
        {
            if (s_Args == null)
            {
                var file = System.IO.Path.Combine(Application.persistentDataPath, "pcl-args.txt");
                s_Args = System.IO.File.Exists(file)
                    ? System.IO.File.ReadAllText(file).Split((char[])null, StringSplitOptions.RemoveEmptyEntries)
                    : Environment.GetCommandLineArgs();
            }
            var i = Array.IndexOf(s_Args, name);
            return i >= 0 && i + 1 < s_Args.Length ? s_Args[i + 1] : null;
        }

        void Print(string line)
        {
            line = $"{DateTime.Now:HH:mm:ss.fff} {line}";
            Debug.Log("[PCL] " + line);
            m_Lines.Add(line);
            if (m_Lines.Count > 200)
            {
                m_Lines.RemoveAt(0);
            }
            m_Scroll.y = float.MaxValue;
        }

        async void Run(Task work)
        {
            if (m_Busy)
            {
                Print("busy");
                return;
            }
            m_Busy = true;
            try
            {
                await work;
            }
            catch (Exception e)
            {
                Print("EXCEPTION " + e);
            }
            finally
            {
                m_Busy = false;
            }
        }

        async Task NaiveAsync()
        {
            Print("naive: begin " + PhotoCaptureNativeState.Read());
            var created = new TaskCompletionSource<PhotoCapture>();
            PhotoCapture.CreateAsync(false, c => created.TrySetResult(c));
            var capture = await WithTimeout(created.Task, "CreateAsync");
            if (capture == null)
            {
                Print("naive: CreateAsync returned null");
                return;
            }
            var resolution = PhotoCapture.SupportedResolutions.OrderByDescending(r => r.width * r.height).First();
            try
            {
                var started = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
                capture.StartPhotoModeAsync(new CameraParameters(WebCamMode.PhotoMode)
                {
                    hologramOpacity = 0f,
                    cameraResolutionWidth = resolution.width,
                    cameraResolutionHeight = resolution.height,
                    pixelFormat = CapturePixelFormat.BGRA32,
                }, r => started.TrySetResult(r));
                var start = await WithTimeout(started.Task, "StartPhotoModeAsync");
                Print($"naive: start {Hr.Describe(start.hResult)} {PhotoCaptureNativeState.Read()}");
                if (!start.success)
                {
                    return;
                }
                var taken = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
                capture.TakePhotoAsync((r, f) =>
                {
                    if (r.success)
                    {
                        m_LastPhoto = m_LastPhoto != null ? m_LastPhoto : new Texture2D(resolution.width, resolution.height, TextureFormat.BGRA32, false);
                        f.UploadImageDataToTexture(m_LastPhoto);
                    }
                    f?.Dispose();
                    taken.TrySetResult(r);
                });
                var photo = await WithTimeout(taken.Task, "TakePhotoAsync");
                Print($"naive: photo {Hr.Describe(photo.hResult)} {PhotoCaptureNativeState.Read()}");
            }
            finally
            {
                var stopped = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
                capture.StopPhotoModeAsync(r => stopped.TrySetResult(r));
                var stop = await WithTimeout(stopped.Task, "StopPhotoModeAsync");
                Print($"naive: stop {Hr.Describe(stop.hResult)} {PhotoCaptureNativeState.Read()}");
                capture.Dispose();
                Print("naive: disposed " + PhotoCaptureNativeState.Read());
            }
        }

        async Task LogMixedRealityCaptureAsync() => Print($"AppCapture at startup: {await MixedRealityCaptureMonitor.GetStateAsync()}");

        /// <summary>ResilientAsync after -pclStartDelay seconds, -pclRepeat times (default 1), 3 s apart.</summary>
        async Task ResilientRepeatAsync()
        {
            if (float.TryParse(Arg("-pclStartDelay"), out var delay))
            {
                await Task.Delay(TimeSpan.FromSeconds(delay));
            }
            var repeat = int.TryParse(Arg("-pclRepeat"), out var n) ? n : 1;
            for (var i = 0; i < repeat; i++)
            {
                if (i > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3));
                }
                await ResilientAsync();
            }
        }

        async Task ResilientAsync()
        {
            var parameters = new CameraParameters { hologramOpacity = 0f, pixelFormat = CapturePixelFormat.BGRA32 };
            using (var result = await m_Resilient.CaptureAsync(parameters, Arg("-pclHolograms") == "1", m_LastPhoto))
            {
                Print($"resilient: {result.Outcome} \"{result.Outcome.ToDisplayText()}\" | {PhotoCaptureNativeState.Read()}");
                OnResult(result);
            }
        }

        /// <summary>Mean Rec. 601 luma, 0-255, of every 16th BGRA32 pixel; -1 for other formats.</summary>
        /// <summary>"same", "flipped" (texture rows bottom-up), or "different" with byte ranges, comparing BGRA32 rows.</summary>
        static string CompareRows(Texture2D texture, List<byte> frame)
        {
            if (texture == null)
            {
                return "none";
            }
            var pixels = texture.GetRawTextureData<byte>();
            if (pixels.Length != frame.Count)
            {
                return $"sizes {pixels.Length}/{frame.Count}";
            }
            int stride = texture.width * 4, rows = texture.height;
            bool same = true, flipped = true;
            for (var y = 0; y < rows && (same || flipped); y += 7)
            {
                for (var x = 0; x < stride; x += 52)
                {
                    same &= pixels[y * stride + x] == frame[y * stride + x];
                    flipped &= pixels[y * stride + x] == frame[(rows - 1 - y) * stride + x];
                }
            }
            if (same || flipped)
            {
                return same ? "same" : "flipped";
            }
            byte tMin = 255, tMax = 0, fMin = 255, fMax = 0;
            for (var i = 0; i < frame.Count; i += 4096)
            {
                tMin = Math.Min(tMin, pixels[i]); tMax = Math.Max(tMax, pixels[i]);
                fMin = Math.Min(fMin, frame[i]); fMax = Math.Max(fMax, frame[i]);
            }
            return $"different texture=[{tMin}..{tMax}] frame=[{fMin}..{fMax}]";
        }

        static double MeanLuma(PhotoCaptureFrame frame)
        {
            if (frame.pixelFormat != CapturePixelFormat.BGRA32)
            {
                return -1;
            }
            var bytes = new List<byte>(frame.dataLength);
            frame.CopyRawImageDataIntoBuffer(bytes);
            double sum = 0;
            var count = 0;
            for (var i = 0; i + 3 < bytes.Count; i += 64)
            {
                sum += 0.114 * bytes[i] + 0.587 * bytes[i + 1] + 0.299 * bytes[i + 2];
                count++;
            }
            return count > 0 ? sum / count : -1;
        }

        /// <summary>
        /// Reads the frame after CaptureAsync returned, so photo mode has stopped and the PhotoCapture
        /// is disposed, and checks that a second upload matches the texture made during photo mode.
        /// </summary>
        void OnResult(CaptureResult result)
        {
            if (result.Texture != null)
            {
                m_LastPhoto = result.Texture;
            }
            var frame = result.Frame;
            if (frame == null)
            {
                return;
            }
            var pose = frame.hasLocationData && frame.TryGetCameraToWorldMatrix(out var cameraToWorld) ? cameraToWorld.ToString("F3") : "none";
            var texture = result.Texture != null ? $"{result.Texture.width}x{result.Texture.height}" : "none";
            var parameters = result.Outcome.Parameters;
            var again = new Texture2D(parameters.cameraResolutionWidth, parameters.cameraResolutionHeight, TextureFormat.BGRA32, false);
            try
            {
                frame.UploadImageDataToTexture(again);
                var same = result.Texture != null && again.GetRawTextureData<byte>().SequenceEqual(result.Texture.GetRawTextureData<byte>());
                var bytes = new List<byte>(frame.dataLength);
                frame.CopyRawImageDataIntoBuffer(bytes);
                Print($"frame after stop: texture={texture} format={frame.pixelFormat} bytes={frame.dataLength} cameraToWorld={pose} " +
                    $"meanLuma={MeanLuma(frame):F1} reupload={again.width}x{again.height} sameAsTexture={same} textureVsFrame={CompareRows(result.Texture, bytes)}");
            }
            finally
            {
                Destroy(again);
            }
        }

        async Task RetryLoopAsync()
        {
            m_Retrying = true;
            while (m_Retrying)
            {
                CaptureOutcome outcome;
                using (var result = await m_Resilient.CaptureAsync(ResilientPhotoCapture.DefaultParameters, false, m_LastPhoto))
                {
                    outcome = result.Outcome;
                    Print("retry: " + outcome);
                    OnResult(result);
                }
                if (outcome.Status == CaptureStatus.Captured)
                {
                    break;
                }
                if (outcome.Status == CaptureStatus.SubsystemPoisoned)
                {
                    Print("retry: stopping, PhotoCapture is poisoned and repair is off or unsupported; restart required");
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(m_RetrySeconds));
            }
            m_Retrying = false;
        }

        /// <summary>
        /// Camera-free check of the decoded state machine: poison s_PhotoModeState to Starting
        /// with no active instance (what a failed start leaves after Dispose), then call
        /// Start and Stop on a fresh instance, repair, and call Start again.
        /// </summary>
        async Task SelfTestAsync()
        {
            Print("selftest: initial " + PhotoCaptureNativeState.Read());
            PhotoCaptureNativeState.WriteStateForSelfTest(PhotoCaptureNativeState.Starting);
            Print("selftest: poisoned without an instance " + PhotoCaptureNativeState.Read());
            Print("selftest: repair -> " + PhotoCaptureNativeState.TryRepair(out _) + " " + PhotoCaptureNativeState.Read());
            var created = new TaskCompletionSource<PhotoCapture>();
            PhotoCapture.CreateAsync(false, c => created.TrySetResult(c));
            var capture = await WithTimeout(created.Task, "CreateAsync");
            Print("selftest: CreateAsync -> " + (capture == null ? "null" : "instance"));
            if (capture == null)
            {
                return;
            }
            var parameters = new CameraParameters(WebCamMode.PhotoMode)
            {
                hologramOpacity = 0f, cameraResolutionWidth = 1280, cameraResolutionHeight = 720, pixelFormat = CapturePixelFormat.BGRA32,
            };
            PhotoCaptureNativeState.WriteStateForSelfTest(PhotoCaptureNativeState.Starting);
            Print("selftest: poisoned " + PhotoCaptureNativeState.Read());
            var start = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
            capture.StartPhotoModeAsync(parameters, r => start.TrySetResult(r));
            Print($"selftest: start while poisoned {Hr.Describe((await WithTimeout(start.Task, "start")).hResult)} {PhotoCaptureNativeState.Read()}");
            var stop = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
            capture.StopPhotoModeAsync(r => stop.TrySetResult(r));
            Print($"selftest: stop while poisoned {Hr.Describe((await WithTimeout(stop.Task, "stop")).hResult)} {PhotoCaptureNativeState.Read()}");
            capture.Dispose();
            Print("selftest: disposed " + PhotoCaptureNativeState.Read());
            Print("selftest: repair -> " + PhotoCaptureNativeState.TryRepair(out _) + " " + PhotoCaptureNativeState.Read());
            created = new TaskCompletionSource<PhotoCapture>();
            PhotoCapture.CreateAsync(false, c => created.TrySetResult(c));
            capture = await WithTimeout(created.Task, "CreateAsync");
            start = new TaskCompletionSource<PhotoCapture.PhotoCaptureResult>();
            capture.StartPhotoModeAsync(parameters, r => start.TrySetResult(r));
            Print($"selftest: start after repair {Hr.Describe((await WithTimeout(start.Task, "start")).hResult)} {PhotoCaptureNativeState.Read()}");
            capture.Dispose();
            Print("selftest: disposed after real start attempt " + PhotoCaptureNativeState.Read());
        }

        static async Task<T> WithTimeout<T>(Task<T> task, string operation)
        {
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10))) != task)
            {
                throw new TimeoutException(operation + " callback did not arrive within 10 s");
            }
            return task.Result;
        }

        void OnGUI()
        {
            GUILayout.BeginArea(new Rect(10, 10, Screen.width - 20, Screen.height - 20));
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("Naive (reported pattern)")) Run(NaiveAsync());
            if (GUILayout.Button("Resilient capture")) Run(ResilientAsync());
            if (GUILayout.Button(m_Retrying ? "Stop retry loop" : "Resilient + auto-retry"))
            {
                if (m_Retrying) m_Retrying = false;
                else Run(RetryLoopAsync());
            }
            if (GUILayout.Button("Read native state"))
            {
                Print(PhotoCaptureNativeState.Read() + " | camera in use by: [" + string.Join(", ", CameraUsage.OtherAppsUsingCamera()) + "]");
            }
            if (GUILayout.Button("Repair now"))
            {
                Print(PhotoCaptureNativeState.TryRepair(out var before) ? $"repaired {before}" : "not poisoned, nothing to repair: " + before);
            }
            m_Resilient.RepairNativeState = GUILayout.Toggle(m_Resilient.RepairNativeState, "auto repair");
            m_Resilient.SkipWhenCameraInUse = GUILayout.Toggle(m_Resilient.SkipWhenCameraInUse, "skip when in use");
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            m_Scroll = GUILayout.BeginScrollView(m_Scroll, GUILayout.Width(Screen.width * 0.62f));
            GUILayout.Label(string.Join("\n", m_Lines));
            GUILayout.EndScrollView();
            if (m_LastPhoto != null)
            {
                GUILayout.Box(m_LastPhoto, GUILayout.Width(Screen.width * 0.33f), GUILayout.Height(Screen.width * 0.33f * m_LastPhoto.height / m_LastPhoto.width));
            }
            GUILayout.EndHorizontal();
            GUILayout.EndArea();
        }
    }
}
