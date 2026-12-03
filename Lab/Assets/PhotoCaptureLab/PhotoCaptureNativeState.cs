using System;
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
    /// The addresses come from Unity's public PDBs and are pinned to exact module builds
    /// (PE TimeDateStamp + SizeOfImage). The StartPhotoMode guard that compares the state
    /// with 3 must also resolve to s_PhotoModeState: on x64 `cmp dword ptr [rip+d], 3`, on
    /// ARM64 (HoloLens 2) `adrp xN, page; ldr wT, [xN, #off]; cmp wT, #3`. On any other build
    /// the probe reports Unsupported and never writes. Regenerate rows with _tools/table.py.
    /// </summary>
    public static class PhotoCaptureNativeState
    {
        public const int Starting = 0, Started = 1, Stopping = 2, Idle = 3;

        readonly struct Build
        {
            public readonly uint TimeDateStamp, SizeOfImage, GuardRva, StateRva, ActiveRva, Arm64AdrpRva;

            /// <param name="guardRva">x64: the cmp instruction. ARM64: the ldr instruction.</param>
            /// <param name="arm64AdrpRva">ARM64: the adrp that sets the ldr base register. 0 on x64.</param>
            public Build(uint timeDateStamp, uint sizeOfImage, uint guardRva, uint stateRva, uint activeRva, uint arm64AdrpRva = 0)
            {
                TimeDateStamp = timeDateStamp;
                SizeOfImage = sizeOfImage;
                GuardRva = guardRva;
                StateRva = stateRva;
                ActiveRva = activeRva;
                Arm64AdrpRva = arm64AdrpRva;
            }
        }

        static readonly Build[] Builds =
        {
            // 6000.3.28f1 Editor Unity.dll
            new Build(0x6AE8A3E9, 0x05837000, 0x8C6BFE, 0x4C48DB8, 0x4D49A20),
            // 6000.3.28f1 win64 players: development il2cpp, development mono, nondevelopment il2cpp, nondevelopment mono
            new Build(0x6AE8A5A9, 0x05811000, 0x13E6D17, 0x35A4A40, 0x54D44D0),
            new Build(0x6AE8A4D0, 0x05824000, 0x13F59E7, 0x35B7A40, 0x54E7CD8),
            new Build(0x6AE8AEDB, 0x0245C000, 0xA659FD, 0x2179A80, 0x2286FB8),
            new Build(0x6AE8AE26, 0x0246C000, 0xA6CC5D, 0x2185A80, 0x22931A8),
            // 2022.3.62f3 Editor Unity.exe
            new Build(0x68FB5AA3, 0x04F42000, 0x14C7AE9, 0x4346C80, 0x49724B8),
            // 2022.3.62f3 win64 players: development mono, nondevelopment mono
            new Build(0x68FB59BD, 0x0377D000, 0x12B73A0, 0x2C49E80, 0x352D510),
            new Build(0x68FB62C2, 0x01E7C000, 0x1229C9, 0x1C58A00, 0x1D35F10),
            // 2022.3.32f1 UWP il2cpp players (HoloLens 2 is ARM64): ARM64 master, ARM64 release, x64 master, x64 release.
            // The Debug configurations are unoptimized with a different guard shape and stay unsupported.
            new Build(0x6657200B, 0x01B77000, 0xCA5440, 0x1A02170, 0x1AE4818, 0xCA543C),
            new Build(0x66571BF9, 0x03F76000, 0x175C8C0, 0x34B6630, 0x3DD0428, 0x175C8BC),
            new Build(0x665720F5, 0x01EE8000, 0xE018EC, 0x1CCDF70, 0x1DB24B0),
            new Build(0x66571CD2, 0x04281000, 0x1823712, 0x36F6870, 0x400F9F8),
        };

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
                : $"native state unsupported on this Unity build; WebCam.Mode={Mode}";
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
                return new Snapshot(false, null, -1, IntPtr.Zero, mode);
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

        static bool Resolve()
        {
            if (s_Resolved)
            {
                return s_State != IntPtr.Zero;
            }
            s_Resolved = true;
            if (Environment.OSVersion.Platform != PlatformID.Win32NT || IntPtr.Size != 8)
            {
                return false;
            }
            foreach (var name in ModuleNames)
            {
                var module = GetModuleHandleW(name);
                if (module == IntPtr.Zero)
                {
                    continue;
                }
                var nt = module + Marshal.ReadInt32(module, 0x3C);
                var stamp = (uint)Marshal.ReadInt32(nt, 8);
                var size = (uint)Marshal.ReadInt32(nt, 0x18 + 0x38);
                foreach (var build in Builds)
                {
                    if (build.TimeDateStamp != stamp || build.SizeOfImage != size || !GuardMatches(module, build))
                    {
                        continue;
                    }
                    s_State = module + (int)build.StateRva;
                    s_Active = module + (int)build.ActiveRva;
                    s_Module = $"{name ?? "main exe"} 0x{stamp:X8}";
                    return true;
                }
            }
            return false;
        }

        static bool GuardMatches(IntPtr module, Build build)
        {
            return build.Arm64AdrpRva == 0 ? X64GuardMatches(module, build) : Arm64GuardMatches(module, build);
        }

        static bool X64GuardMatches(IntPtr module, Build build)
        {
            var guard = module + (int)build.GuardRva;
            if (Marshal.ReadByte(guard, 0) != 0x83 || Marshal.ReadByte(guard, 1) != 0x3D || Marshal.ReadByte(guard, 6) != Idle)
            {
                return false;
            }
            var target = (long)build.GuardRva + 7 + Marshal.ReadInt32(guard, 2);
            return target == build.StateRva;
        }

        static bool Arm64GuardMatches(IntPtr module, Build build)
        {
            var adrp = (uint)Marshal.ReadInt32(module, (int)build.Arm64AdrpRva);
            var ldr = (uint)Marshal.ReadInt32(module, (int)build.GuardRva);
            var cmp = (uint)Marshal.ReadInt32(module, (int)build.GuardRva + 4);
            if ((adrp & 0x9F000000) != 0x90000000 || (ldr & 0xFFC00000) != 0xB9400000)
            {
                return false;
            }
            var baseRegister = adrp & 0x1F;
            var valueRegister = ldr & 0x1F;
            if (((ldr >> 5) & 0x1F) != baseRegister || cmp != (0x71000C1Fu | (valueRegister << 5)))
            {
                return false;
            }
            // ADRP immediate: immhi bits 23..5, immlo bits 30..29, signed 21-bit page count.
            var pages = (long)((((adrp >> 5) & 0x7FFFF) << 2) | ((adrp >> 29) & 0x3));
            if ((pages & 0x100000) != 0)
            {
                pages -= 0x200000;
            }
            var target = ((long)build.Arm64AdrpRva & ~0xFFFL) + (pages << 12) + ((ldr >> 10) & 0xFFF) * 4;
            return target == build.StateRva;
        }

        // The API-set name resolves on desktop Windows and on HoloLens, where kernel32.dll is not guaranteed.
        [DllImport("api-ms-win-core-libraryloader-l1-2-0.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr GetModuleHandleW(string moduleName);
    }
}
