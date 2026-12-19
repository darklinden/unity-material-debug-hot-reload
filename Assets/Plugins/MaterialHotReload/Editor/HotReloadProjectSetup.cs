using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace MaterialHotReload.EditorTools
{
    public static class HotReloadProjectSetup
    {
        public static void EnsureDemo()
        {
            Directory.CreateDirectory(HotReloadPaths.AssetFullPath(HotReloadPaths.MaterialFolder));
            Shader standard = Shader.Find("Standard");
            if (standard == null)
            {
                throw new InvalidOperationException("Built-in Standard shader was not found");
            }

            Material tune = AssetDatabase.LoadAssetAtPath<Material>(HotReloadPaths.DemoMaterialPath);
            if (tune == null)
            {
                tune = new Material(standard);
                tune.name = HotReloadPaths.DemoMaterialName;
                tune.SetColor("_Color", new Color(0.1f, 0.36f, 0.95f, 1f));
                tune.SetFloat("_Metallic", 0.25f);
                tune.SetFloat("_Glossiness", 0.72f);
                AssetDatabase.CreateAsset(tune, HotReloadPaths.DemoMaterialPath);
            }

            Material groundMaterial = AssetDatabase.LoadAssetAtPath<Material>(HotReloadPaths.DemoGroundMaterialPath);
            if (groundMaterial == null)
            {
                groundMaterial = new Material(standard);
                groundMaterial.name = "DemoGround";
                groundMaterial.SetColor("_Color", new Color(0.11f, 0.14f, 0.18f, 1f));
                groundMaterial.SetFloat("_Metallic", 0.05f);
                groundMaterial.SetFloat("_Glossiness", 0.22f);
                AssetDatabase.CreateAsset(groundMaterial, HotReloadPaths.DemoGroundMaterialPath);
            }

            GameObject markerSource = GameObject.CreatePrimitive(PrimitiveType.Cube);
            markerSource.name = "Demo Marker";
            markerSource.transform.localScale = new Vector3(0.42f, 0.42f, 0.42f);
            markerSource.GetComponent<Renderer>().sharedMaterial = groundMaterial;
            SceneReloadProbe markerProbe = markerSource.AddComponent<SceneReloadProbe>();
            markerProbe.revision = 50f;
            markerProbe.note = "prefab-template";
            PrefabUtility.SaveAsPrefabAsset(markerSource, HotReloadPaths.DemoPrefabPath);
            UnityEngine.Object.DestroyImmediate(markerSource);
            AssetDatabase.SaveAssets();

            Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.22f, 0.25f, 0.32f, 1f);

            GameObject cameraObject = new GameObject("Main Camera");
            cameraObject.tag = "MainCamera";
            Camera camera = cameraObject.AddComponent<Camera>();
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(0.018f, 0.028f, 0.052f, 1f);
            camera.fieldOfView = 38f;
            camera.nearClipPlane = 0.1f;
            camera.farClipPlane = 50f;
            cameraObject.transform.position = new Vector3(0f, 1.05f, -4.6f);
            cameraObject.transform.LookAt(new Vector3(0f, 0f, 0f));

            GameObject keyLightObject = CreateDirectionalLight("Key Light", new Vector3(38f, -32f, 0f), new Color(1f, 0.94f, 0.86f, 1f), 1.55f);
            CreateDirectionalLight("Rim Light", new Vector3(25f, 150f, 0f), new Color(0.55f, 0.72f, 1f, 1f), 0.8f);
            keyLightObject.GetComponent<Light>().shadows = LightShadows.Soft;

            GameObject ground = GameObject.CreatePrimitive(PrimitiveType.Plane);
            ground.name = "Ground";
            ground.transform.position = new Vector3(0f, -0.68f, 0f);
            ground.transform.localScale = new Vector3(1.4f, 1f, 1.4f);
            Renderer groundRenderer = ground.GetComponent<Renderer>();
            groundRenderer.sharedMaterial = groundMaterial;

            GameObject sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "Tune Sphere";
            sphere.transform.position = new Vector3(0f, 0f, 0f);
            sphere.transform.localScale = new Vector3(1.32f, 1.32f, 1.32f);
            Renderer sphereRenderer = sphere.GetComponent<Renderer>();
            sphereRenderer.sharedMaterial = tune;
            SceneReloadProbe probe = sphere.AddComponent<SceneReloadProbe>();
            probe.revision = 1f;
            probe.note = "baseline";
            probe.focusOffset = new Vector3(0f, 0f, 0f);

            EditorSceneManager.SaveScene(scene, HotReloadPaths.DemoScenePath);
            EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(HotReloadPaths.DemoScenePath, true) };
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Debug.Log("[HotReloadScene] demo assets ready");
        }

        public static void ConfigurePlayer()
        {
            bool active = EditorUserBuildSettings.activeBuildTarget == BuildTarget.Android;
            if (!active)
            {
                EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
            }

            PlayerSettings.companyName = "MaterialHotReloadLab";
            PlayerSettings.productName = "MaterialHotReloadDemo";
            PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, HotReloadPaths.AndroidPackageName);
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { GraphicsDeviceType.OpenGLES3 });
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.Portrait;
            EditorUserBuildSettings.buildAppBundle = false;
            EditorUserBuildSettings.development = true;
            EditorUserBuildSettings.allowDebugging = true;
            AssetDatabase.SaveAssets();
        }

        public static BuildReport BuildDevApk()
        {
            ConfigurePlayer();
            string apkPath = HotReloadPaths.ApkFullPath;
            Directory.CreateDirectory(Path.GetDirectoryName(apkPath));
            BuildPlayerOptions options = new BuildPlayerOptions
            {
                scenes = new[] { HotReloadPaths.DemoScenePath },
                locationPathName = apkPath,
                target = BuildTarget.Android,
                options = BuildOptions.Development | BuildOptions.AllowDebugging
            };

            BuildReport report = BuildPipeline.BuildPlayer(options);
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException("Android build failed: " + report.summary.result + " with " + report.summary.totalErrors + " error(s)");
            }

            Debug.Log("[HotReloadScene] APK built at " + apkPath + " (" + report.summary.totalSize + " bytes) in " + report.summary.totalTime.TotalSeconds.ToString("F1") + " s");
            return report;
        }

        private static GameObject CreateDirectionalLight(string name, Vector3 rotation, Color color, float intensity)
        {
            GameObject lightObject = new GameObject(name);
            Light light = lightObject.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = color;
            light.intensity = intensity;
            lightObject.transform.rotation = Quaternion.Euler(rotation);
            return lightObject;
        }
    }
}
