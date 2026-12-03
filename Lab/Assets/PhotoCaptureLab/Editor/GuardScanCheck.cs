using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using Debug = UnityEngine.Debug;

namespace PhotoCaptureLab.Editor
{
    /// <summary>
    /// Batch check: runs PhotoCaptureGuardScan over Unity module files and compares the result
    /// with the RVAs from Unity's PDBs. Unity -batchmode -executeMethod PhotoCaptureLab.Editor.GuardScanCheck.Run
    /// </summary>
    public static class GuardScanCheck
    {
        const string Hub = @"C:\Program Files\Unity\Hub\Editor\";
        const string Win64 = @"\Editor\Data\PlaybackEngines\windowsstandalonesupport\Variations\";
        const string Uwp = @"\Editor\Data\PlaybackEngines\MetroSupport\Players\UAP\il2cpp\";

        // Module, s_PhotoModeState RVA, s_ActivateCaptureInstance RVA; 0, 0 means the scan must find nothing.
        static readonly (string, uint, uint)[] Cases =
        {
            ("6000.3.28f1" + @"\Editor\Unity.dll", 0x4C48DB8, 0x4D49A20),
            ("6000.3.28f1" + Win64 + @"win64_player_development_il2cpp\UnityPlayer.dll", 0x35A4A40, 0x54D44D0),
            ("6000.3.28f1" + Win64 + @"win64_player_development_mono\UnityPlayer.dll", 0x35B7A40, 0x54E7CD8),
            ("6000.3.28f1" + Win64 + @"win64_player_nondevelopment_il2cpp\UnityPlayer.dll", 0x2179A80, 0x2286FB8),
            ("6000.3.28f1" + Win64 + @"win64_player_nondevelopment_mono\UnityPlayer.dll", 0x2185A80, 0x22931A8),
            ("2022.3.62f3" + @"\Editor\Unity.exe", 0x4346C80, 0x49724B8),
            ("2022.3.62f3" + Win64 + @"win64_player_development_mono\UnityPlayer.dll", 0x2C49E80, 0x352D510),
            ("2022.3.62f3" + Win64 + @"win64_player_nondevelopment_mono\UnityPlayer.dll", 0x1C58A00, 0x1D35F10),
            ("2022.3.32f1" + Uwp + @"ARM64\master\UnityPlayer.dll", 0x1A02170, 0x1AE4818),
            ("2022.3.32f1" + Uwp + @"ARM64\release\UnityPlayer.dll", 0x34B6630, 0x3DD0428),
            ("2022.3.32f1" + Uwp + @"x64\master\UnityPlayer.dll", 0x1CCDF70, 0x1DB24B0),
            ("2022.3.32f1" + Uwp + @"x64\release\UnityPlayer.dll", 0x36F6870, 0x400F9F8),
            ("2022.3.32f1" + Uwp + @"ARM64\debug\UnityPlayer.dll", 0, 0),
            ("2022.3.32f1" + Uwp + @"x64\debug\UnityPlayer.dll", 0, 0),
            // No PDB lookup for these; values from _tools/scan.py, the same rules in Python.
            ("2022.3.32f1" + @"\Editor\Unity.exe", 0x42BD840, 0x48E94B8),
            ("2022.3.32f1" + Win64 + @"win64_player_development_mono\UnityPlayer.dll", 0x2BF5680, 0x3524D90),
            ("2022.3.32f1" + Win64 + @"win64_player_nondevelopment_mono\UnityPlayer.dll", 0x1C3F780, 0x1D248A8),
            ("6000.5.0b6" + @"\Editor\Unity.dll", 0x5257AC8, 0x533DCE0),
            ("6000.5.0b6" + Win64 + @"win64_player_development_mono\UnityPlayer.dll", 0x4ED6AC8, 0x518FB78),
            ("6000.5.0b6" + Win64 + @"win64_player_nondevelopment_mono\UnityPlayer.dll", 0x21ACD80, 0x225A6C0),
        };

        public static void Run()
        {
            var failures = 0;
            foreach (var (module, state, active) in Cases)
            {
                var path = Hub + module;
                if (!File.Exists(path))
                {
                    Debug.Log($"GuardScanCheck SKIP {module} (not installed)");
                    continue;
                }
                var watch = Stopwatch.StartNew();
                var found = PhotoCaptureGuardScan.TryFind(ModuleImage.FromFile(File.ReadAllBytes(path)), out var s, out var a, out var reason);
                var ok = state == 0 ? !found : found && s == state && a == active;
                failures += ok ? 0 : 1;
                Debug.Log($"GuardScanCheck {(ok ? "PASS" : "FAIL")} {module} found={found} state=0x{s:X} owner=0x{a:X} expected=0x{state:X}/0x{active:X} {reason} {watch.ElapsedMilliseconds} ms");
            }
            Debug.Log($"GuardScanCheck failures={failures}");
            EditorApplication.Exit(failures == 0 ? 0 : 1);
        }
    }
}
