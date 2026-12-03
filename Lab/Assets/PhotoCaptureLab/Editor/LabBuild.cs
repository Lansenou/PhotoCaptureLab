using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace PhotoCaptureLab.Editor
{
    /// <summary>
    /// Batch entry: Unity -batchmode -quit -projectPath Lab -executeMethod PhotoCaptureLab.Editor.LabBuild.Build
    /// Writes an empty scene (the harness spawns itself) and a development Win64 Mono player to ../Build.
    /// </summary>
    public static class LabBuild
    {
        public static void Build()
        {
            const string scenePath = "Assets/PhotoCaptureLab/Lab.unity";
            if (!File.Exists(scenePath))
            {
                var scene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                EditorSceneManager.SaveScene(scene, scenePath);
            }
            PlayerSettings.SetScriptingBackend(UnityEditor.Build.NamedBuildTarget.Standalone, ScriptingImplementation.Mono2x);
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.runInBackground = true;
            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { scenePath },
                locationPathName = Path.GetFullPath("../Build/PhotoCaptureLab.exe"),
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.Development,
            });
            Debug.Log("LabBuild result " + report.summary.result);
            EditorApplication.Exit(report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded ? 0 : 1);
        }
    }
}
