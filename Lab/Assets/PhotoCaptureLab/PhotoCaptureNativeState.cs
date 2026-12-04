using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityEngine.Windows.WebCam;

namespace PhotoCaptureLab
{
    /// <summary>
    /// Reads, and on request repairs, the two process-global variables behind
    /// UnityEngine.Windows.WebCam.PhotoCapture:
    ///   Unity::PhotoCapture::s_PhotoModeState         int: 0 starting, 1 started, 2 stopping, 3 idle
    ///   Unity::PhotoCapture::s_ActivateCaptureInstance native PhotoCapture* that owns photo mode
    /// Unity leaves s_PhotoModeState at 0 (or 2) after a failed start (or stop) and only
    /// resets it on a successful stop or, in the Editor, on exiting Play Mode. Once the owning
    /// instance is disposed, nothing can reset it, so StartPhotoModeAsync answers "Photo Mode
    /// has already been started." and StopPhotoModeAsync "Photo Mode has not been started."
    /// for the rest of the process.
    ///
    /// PhotoCaptureGuardScan finds both addresses in the loaded Unity module from the code
    /// shape of the StartPhotoMode guard, so no per-version table is needed. When the scan does
    /// not find exactly one match, Read reports Unsupported and nothing is ever written.
    /// </summary>
    public static class PhotoCaptureNativeState
    {
        public const int Starting = 0, Started = 1, Stopping = 2, Idle = 3;

        public readonly struct Snapshot
        {
            public readonly bool Supported;
            public readonly string Module;
            public readonly int PhotoModeState;
            public readonly IntPtr ActiveInstance;
            public readonly WebCamMode Mode;

            public Snapshot(bool supported, string module, int photoModeState, IntPtr activeInstance, WebCamMode mode)
            {
                Supported = supported;
                Module = module;
                PhotoModeState = photoModeState;
                ActiveInstance = activeInstance;
                Mode = mode;
            }

            /// <summary>No instance owns photo mode, yet the state is not Idle: no Unity code path can recover.</summary>
            public bool IsPoisoned => Supported && ActiveInstance == IntPtr.Zero && PhotoModeState != Idle;

            public override string ToString() => Supported
                ? $"module={Module} s_PhotoModeState={PhotoModeState} s_ActivateCaptureInstance=0x{ActiveInstance.ToInt64():X} WebCam.Mode={Mode} poisoned={IsPoisoned}"
                : $"native state unsupported: {Module}; WebCam.Mode={Mode}";
        }

        static readonly string[] ModuleNames = { "UnityPlayer.dll", "Unity.dll", null };
        static bool s_Resolved;
        static IntPtr s_State, s_Active;
        static string s_Module;

        public static Snapshot Read()
        {
            var mode = WebCam.Mode;
            if (!Resolve())
            {
                return new Snapshot(false, s_Module, -1, IntPtr.Zero, mode);
            }
            return new Snapshot(true, s_Module, Marshal.ReadInt32(s_State), Marshal.ReadIntPtr(s_Active), mode);
        }

        /// <summary>
        /// Sets s_PhotoModeState back to Idle, only when it is poisoned: no active instance
        /// and not Idle. Every in-flight start or stop has a non-null active instance, so this
        /// never interrupts a live operation. Dispose every PhotoCapture before calling.
        /// </summary>
        public static bool TryRepair(out Snapshot before)
        {
            before = Read();
            if (!before.IsPoisoned)
            {
                return false;
            }
            Marshal.WriteInt32(s_State, Idle);
            return true;
        }

        /// <summary>Lab self-test only: forces s_PhotoModeState to reproduce the poisoned state without a camera.</summary>
        public static bool WriteStateForSelfTest(int state)
        {
            if (!Resolve())
            {
                return false;
            }
            Marshal.WriteInt32(s_State, state);
            return true;
        }

        /// <summary>
        /// Scans the loaded Unity module once per process, on first use. That takes a fraction
        /// of a second; call Read early, for example at startup, to pay it before the first photo.
        /// </summary>
        static bool Resolve()
        {
            if (s_Resolved)
            {
                return s_State != IntPtr.Zero;
            }
            s_Resolved = true;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8)
            {
                s_Module = "not a 64-bit Windows process";
                return false;
            }
            var reasons = new List<string>();
            try
            {
                return ResolveFrom(CandidateModules(reasons), reasons);
            }
            catch (Exception e) when (e is DllNotFoundException || e is EntryPointNotFoundException)
            {
                s_Module = $"module lookup unavailable: {e.Message}";
                return false;
            }
        }

        static bool ResolveFrom(IEnumerable<(string, IntPtr)> modules, List<string> reasons)
        {
            foreach (var (label, module) in modules)
            {
                var watch = Stopwatch.StartNew();
                if (!PhotoCaptureGuardScan.TryFind(ModuleImage.FromLoadedModule(module), out var stateRva, out var activeRva, out var reason))
                {
                    reasons.Add($"{label}: {reason}");
                    continue;
                }
                var state = new IntPtr(module.ToInt64() + stateRva);
                var value = Marshal.ReadInt32(state);
                if (value < Starting || value > Idle)
                {
                    reasons.Add($"{label}: state candidate 0x{stateRva:X} holds {value}");
                    continue;
                }
                s_State = state;
                s_Active = new IntPtr(module.ToInt64() + activeRva);
                s_Module = $"{label} state=+0x{stateRva:X} owner=+0x{activeRva:X} scan={watch.ElapsedMilliseconds} ms";
                return true;
            }
            s_Module = reasons.Count > 0 ? string.Join("; ", reasons) : "no Unity module found";
            return false;
        }

#if UNITY_WSA && !UNITY_EDITOR
        // UWP IL2CPP loads P/Invoke libraries with LoadPackagedLibrary, so system DLLs such as
        // kernel32 (GetModuleHandleW) fail with DllNotFoundException. GameAssembly.dll ships in the
        // package: il2cpp_resolve_icall returns the native PhotoCapture icall, which lives in the
        // module that holds the globals, and that module's base is found from its PE header.
        static readonly string[] PhotoCaptureIcalls =
        {
            "UnityEngine.Windows.WebCam.PhotoCapture::GetSupportedResolutions_Internal()",
            "UnityEngine.Windows.WebCam.PhotoCapture::Dispose_Internal()",
            "UnityEngine.Windows.WebCam.PhotoCapture::DisposeThreaded_Internal()",
        };

        static IEnumerable<(string, IntPtr)> CandidateModules(List<string> reasons)
        {
            foreach (var icall in PhotoCaptureIcalls)
            {
                var function = il2cpp_resolve_icall(icall);
                if (function == IntPtr.Zero)
                {
                    continue;
                }
                var module = ImageBaseContaining(function);
                if (module == IntPtr.Zero)
                {
                    reasons.Add($"no PE header below {icall}");
                    continue;
                }
                yield return ($"module of {icall.Substring(icall.IndexOf("::") + 2)}", module);
                yield break;
            }
            reasons.Add("il2cpp_resolve_icall found no PhotoCapture icall");
        }

        /// <summary>
        /// Base of the loaded image containing address: the nearest 64 KB boundary below it with an
        /// MZ and PE header whose SizeOfImage covers it. Every address read lies between that base
        /// and address, inside the mapped image.
        /// </summary>
        static IntPtr ImageBaseContaining(IntPtr address)
        {
            var target = address.ToInt64();
            for (var candidate = target & ~0xFFFFL; candidate > 0 && target - candidate < 0x10000000L; candidate -= 0x10000)
            {
                var b = new IntPtr(candidate);
                if (Marshal.ReadInt16(b) != 0x5A4D)
                {
                    continue;
                }
                var peOffset = Marshal.ReadInt32(b, 0x3C);
                if (peOffset <= 0 || peOffset > 0x1000 || Marshal.ReadInt32(b, peOffset) != 0x4550)
                {
                    continue;
                }
                var sizeOfImage = (uint)Marshal.ReadInt32(b, peOffset + 0x18 + 0x38);
                if (target - candidate < sizeOfImage)
                {
                    return b;
                }
            }
            return IntPtr.Zero;
        }

        [DllImport("GameAssembly.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        static extern IntPtr il2cpp_resolve_icall(string name);
#else
        static IEnumerable<(string, IntPtr)> CandidateModules(List<string> reasons)
        {
            foreach (var name in ModuleNames)
            {
                var module = GetModuleHandleW(name);
                if (module != IntPtr.Zero)
                {
                    yield return (name ?? "main exe", module);
                }
            }
        }

        [DllImport("api-ms-win-core-libraryloader-l1-2-0.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string moduleName);
#endif
    }
}
