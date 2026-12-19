using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace MaterialHotReload.EditorTools
{
    public static class HotReloadBatch
    {
        public static void SetupDemo()
        {
            HotReloadProjectSetup.EnsureDemo();
        }

        public static void BuildSceneBundle()
        {
            HotReloadSceneBuildResult result = HotReloadSceneBuildService.BuildAndPublish(HotReloadPaths.DemoScenePath);
            Debug.Log("[HotReloadScene] batch bundle version " + result.manifest.version.Substring(0, 12));
        }

        public static void BuildApk()
        {
            HotReloadProjectSetup.BuildDevApk();
        }

        public static void SetupAndBuildApk()
        {
            HotReloadProjectSetup.EnsureDemo();
            HotReloadProjectSetup.BuildDevApk();
        }

        public static void BuildReleasePolicyProbe()
        {
            HotReloadProjectSetup.ConfigurePlayer();
            string output = Path.Combine(HotReloadPaths.ProjectRoot, "Build", "Android", "ReleasePolicyProbe.apk");
            Directory.CreateDirectory(Path.GetDirectoryName(output));
            BuildPlayerOptions options = new BuildPlayerOptions
            {
                scenes = new[] { HotReloadPaths.DemoScenePath },
                locationPathName = output,
                target = BuildTarget.Android,
                options = BuildOptions.None
            };
            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException("Release probe build failed: " + report.summary.result);
            }
            Debug.Log("[HotReloadScene] release policy probe built in " + report.summary.totalTime.TotalSeconds.ToString("F1") + " s");
        }
    }
}
