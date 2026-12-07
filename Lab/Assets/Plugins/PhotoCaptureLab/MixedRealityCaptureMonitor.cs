using System;
using System.Threading.Tasks;

namespace PhotoCaptureLab
{
    public enum MixedRealityCaptureState
    {
        /// <summary>Not a UWP player, or AppCapture.GetForCurrentView returned null.</summary>
        Unavailable,
        Idle,
        /// <summary>System MRC video is running: Start menu, voice, Device Portal live stream or Miracast.</summary>
        Recording,
    }

    /// <summary>
    /// Watches system Mixed Reality Capture through Windows.Media.Capture.AppCapture, the API the
    /// HoloLens docs name for knowing when MRC is active. UWP players only; elsewhere every state
    /// is Unavailable. AppCapture lives on the UI thread, so it is created there; Changed is raised
    /// on Unity's main thread. The listener detaches while the app is suspended, as the docs
    /// require, and reattaches on resume.
    /// </summary>
    public static class MixedRealityCaptureMonitor
    {
        /// <summary>Raised on Unity's main thread with the new state after each change.</summary>
        public static event Action<MixedRealityCaptureState> Changed;

        static volatile MixedRealityCaptureState s_State = MixedRealityCaptureState.Unavailable;

        /// <summary>The last state seen; Unavailable until GetStateAsync has completed once.</summary>
        public static MixedRealityCaptureState State => s_State;

        /// <summary>
        /// Test hook: sets the state and raises Changed on the calling thread, as if AppCapture had
        /// reported it, so MRC handling can be tried on a desktop. A real AppCapture change overwrites it.
        /// </summary>
        public static void Simulate(MixedRealityCaptureState state)
        {
            s_State = state;
            Changed?.Invoke(state);
        }

#if ENABLE_WINMD_SUPPORT
        static Task<MixedRealityCaptureState> s_Started;
        static Windows.Media.Capture.AppCapture s_AppCapture;

        /// <summary>Starts the listener on first use and returns the current state.</summary>
        public static Task<MixedRealityCaptureState> GetStateAsync()
        {
            if (s_Started == null)
            {
                var started = new TaskCompletionSource<MixedRealityCaptureState>(TaskCreationOptions.RunContinuationsAsynchronously);
                s_Started = started.Task;
                UnityEngine.WSA.Application.InvokeOnUIThread(() =>
                {
                    try
                    {
                        Attach();
                        Windows.ApplicationModel.Core.CoreApplication.Suspending += (_, __) => Detach();
                        Windows.ApplicationModel.Core.CoreApplication.Resuming += (_, __) => { Attach(); Publish(); };
                    }
                    catch (Exception e)
                    {
                        UnityEngine.Debug.Log($"[PhotoCapture] AppCapture unavailable: {e.Message}");
                        s_State = MixedRealityCaptureState.Unavailable;
                    }
                    started.TrySetResult(s_State);
                }, false);
                return s_Started;
            }
            return s_Started.IsCompleted ? Task.FromResult(s_State) : s_Started;
        }

        static void Attach()
        {
            s_AppCapture = Windows.Media.Capture.AppCapture.GetForCurrentView();
            if (s_AppCapture == null)
            {
                s_State = MixedRealityCaptureState.Unavailable;
                return;
            }
            s_AppCapture.CapturingChanged += OnCapturingChanged;
            s_State = Read();
        }

        static void Detach()
        {
            if (s_AppCapture != null)
            {
                s_AppCapture.CapturingChanged -= OnCapturingChanged;
                s_AppCapture = null;
            }
        }

        static MixedRealityCaptureState Read() =>
            s_AppCapture == null ? MixedRealityCaptureState.Unavailable
            : s_AppCapture.IsCapturingVideo ? MixedRealityCaptureState.Recording : MixedRealityCaptureState.Idle;

        static void OnCapturingChanged(Windows.Media.Capture.AppCapture sender, object args)
        {
            var state = Read();
            if (state == s_State)
            {
                return;
            }
            s_State = state;
            Publish();
        }

        static void Publish()
        {
            var state = s_State;
            UnityEngine.WSA.Application.InvokeOnAppThread(() => Changed?.Invoke(state), false);
        }
#else
        /// <summary>Unavailable outside a UWP player, unless Simulate set a state.</summary>
        public static Task<MixedRealityCaptureState> GetStateAsync() => Task.FromResult(s_State);
#endif
    }
}
