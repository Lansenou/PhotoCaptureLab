// Batch: Unity 2022.3 -batchmode -projectPath <project> -buildTarget WSAPlayer -executeMethod UwpCompileCheck.Run
// Compiles the player scripts for UWP (HoloLens 2) without building a Visual Studio solution.
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Player;
using UnityEngine;

public static class UwpCompileCheck
{
    public static void Run()
    {
        var result = PlayerBuildInterface.CompilePlayerScripts(new ScriptCompilationSettings
        {
            target = BuildTarget.WSAPlayer,
            group = BuildTargetGroup.WSA,
            options = ScriptCompilationOptions.None,
        }, "Temp/UwpCompileCheck");
        var ok = result.assemblies != null && result.assemblies.Contains("Assembly-CSharp.dll");
        Debug.Log("UwpCompileCheck assemblies: " + (result.assemblies == null ? "" : string.Join(", ", result.assemblies)) + " ok=" + ok);
        EditorApplication.Exit(ok ? 0 : 1);
    }
}
