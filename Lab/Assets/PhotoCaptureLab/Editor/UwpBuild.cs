// Batch: Unity 2022.3 -batchmode -projectPath <project> -buildTarget WSAPlayer -executeMethod UwpBuild.Run
// Builds an x64 D3D UWP Visual Studio solution into Build/Uwp, to run the harness as a desktop UWP
// app: the same WinRT code paths as HoloLens 2 (AppCapture, PhotoCapture), with the PC's webcam.
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class UwpBuild
{
    const string ScenePath = "Assets/PhotoCaptureLab/Editor/UwpHarness.unity";

    public static void Run()
    {
        if (!File.Exists(ScenePath))
        {
            var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
            EditorSceneManager.SaveScene(scene, ScenePath);
        }
        PlayerSettings.productName = "PhotoCaptureLab";
        PlayerSettings.WSA.packageName = "PhotoCaptureLabUwp";
        PlayerSettings.WSA.SetCapability(PlayerSettings.WSACapability.WebCam, true);
        PlayerSettings.WSA.SetCapability(PlayerSettings.WSACapability.Microphone, false);
        EditorUserBuildSettings.wsaUWPBuildType = WSAUWPBuildType.D3D;
        EditorUserBuildSettings.wsaArchitecture = "x64";
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            target = BuildTarget.WSAPlayer,
            locationPathName = "Build/Uwp",
            options = BuildOptions.Development,
        });
        Debug.Log("UwpBuild result " + report.summary.result + " errors=" + report.summary.totalErrors);
        EditorApplication.Exit(report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded ? 0 : 1);
    }
}
