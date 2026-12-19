using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MaterialHotReload.EditorTools
{
    public static class HotReloadPaths
    {
        public const string MaterialFolder = "Assets/PlayGround";
        public const string DemoMaterialPath = MaterialFolder + "/DemoTune.mat";
        public const string DemoGroundMaterialPath = MaterialFolder + "/DemoGround.mat";
        public const string DemoMaterialName = "DemoTune";
        public const string DemoScenePath = MaterialFolder + "/DemoScene.unity";
        public const string DemoPrefabPath = MaterialFolder + "/DemoMarker.prefab";
        public const string BuildFolder = "Build/Android";
        public const string ApkPath = BuildFolder + "/MaterialHotReloadDemo.apk";
        public const string AndroidPackageName = "com.matlab.materialhotreloaddemo";

        public static string ProjectRoot
        {
            get { return Path.GetFullPath(Path.Combine(Application.dataPath, "..")); }
        }

        public static string PublishedRoot
        {
            get { return Path.Combine(Path.Combine(ProjectRoot, "Library"), "MaterialHotReload"); }
        }

        public static string SceneRoot
        {
            get { return Path.Combine(PublishedRoot, "scene"); }
        }

        public static string SceneVersionsRoot
        {
            get { return Path.Combine(SceneRoot, "versions"); }
        }

        public static string SceneBuildStagingRoot
        {
            get { return Path.Combine(Path.Combine(Path.Combine(ProjectRoot, "Temp"), "MaterialHotReload"), "scene"); }
        }

        public static string PersistedSceneManifestPath
        {
            get { return Path.Combine(SceneRoot, "current.json"); }
        }

        public static string ApkFullPath
        {
            get { return Path.Combine(ProjectRoot, ApkPath.Replace('/', Path.DirectorySeparatorChar)); }
        }

        public static string AssetFullPath(string assetPath)
        {
            return Path.Combine(ProjectRoot, assetPath.Replace('/', Path.DirectorySeparatorChar));
        }
    }

    public sealed class HotReloadSceneBuildResult
    {
        public HotReloadSceneManifest manifest;
        public string bundlePath;
        public long bundleBytes;
        public double elapsedMilliseconds;
        public bool reusedExistingVersion;
    }

    public static class HotReloadSceneBuildService
    {
        public static HotReloadSceneBuildResult BuildAndPublish(string sceneAssetPath)
        {
            string normalizedPath = (sceneAssetPath ?? string.Empty).Replace('\\', '/').Trim();
            SceneAsset sceneAsset = AssetDatabase.LoadAssetAtPath<SceneAsset>(normalizedPath);
            if (sceneAsset == null)
            {
                throw new ArgumentException("Scene asset not found: " + normalizedPath);
            }

            Scene openScene = SceneManager.GetSceneByPath(normalizedPath);
            if (openScene.IsValid() && openScene.isDirty)
            {
                throw new InvalidOperationException("The bound scene has unsaved changes. Save it before building.");
            }

            string versions = HotReloadPaths.SceneVersionsRoot;
            string staging = Path.Combine(HotReloadPaths.SceneBuildStagingRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            Directory.CreateDirectory(versions);

            Stopwatch stopwatch = Stopwatch.StartNew();
            string builtName = "scenes_" + Guid.NewGuid().ToString("N") + ".bundle";
            AssetBundleBuild build = new AssetBundleBuild
            {
                assetBundleName = builtName,
                assetNames = new[] { normalizedPath }
            };

            AssetBundleManifest manifest = BuildPipeline.BuildAssetBundles(
                staging,
                new[] { build },
                BuildAssetBundleOptions.ChunkBasedCompression,
                BuildTarget.Android);
            if (manifest == null)
            {
                Directory.Delete(staging, true);
                throw new InvalidOperationException("Scene AssetBundle build returned no manifest. See the Editor log.");
            }

            string stagedBundle = Path.Combine(staging, builtName);
            if (!File.Exists(stagedBundle))
            {
                Directory.Delete(staging, true);
                throw new FileNotFoundException("Scene AssetBundle build did not produce the expected bundle.", stagedBundle);
            }

            byte[] bundleBytes = File.ReadAllBytes(stagedBundle);
            string version = Sha256Hex(bundleBytes);
            string bundleFileName = "scenes_" + version.Substring(0, 12) + ".bundle";
            string versionDirectory = Path.Combine(versions, version);
            string finalBundlePath = Path.Combine(versionDirectory, bundleFileName);
            bool reused = false;

            if (File.Exists(finalBundlePath))
            {
                reused = true;
                Directory.Delete(staging, true);
            }
            else
            {
                if (Directory.Exists(versionDirectory))
                {
                    throw new InvalidOperationException("An incomplete published version already exists: " + versionDirectory);
                }

                Directory.Move(staging, versionDirectory);
                File.Move(Path.Combine(versionDirectory, builtName), finalBundlePath);
            }

            HotReloadSceneManifest published = new HotReloadSceneManifest
            {
                version = version,
                scenePath = normalizedPath,
                bundle = "bundles/" + version + "/" + bundleFileName,
                sha256 = version,
                size = bundleBytes.LongLength
            };

            PersistAtomically(JsonUtility.ToJson(published), HotReloadPaths.PersistedSceneManifestPath);
            stopwatch.Stop();

            HotReloadSceneBuildResult result = new HotReloadSceneBuildResult
            {
                manifest = published,
                bundlePath = finalBundlePath,
                bundleBytes = new FileInfo(finalBundlePath).Length,
                elapsedMilliseconds = stopwatch.Elapsed.TotalMilliseconds,
                reusedExistingVersion = reused
            };

            UnityEngine.Debug.Log("[HotReloadScene] published " + version.Substring(0, 12) + " scene=" + normalizedPath + " (" + result.bundleBytes + " bytes) in " + result.elapsedMilliseconds.ToString("F0") + " ms");
            return result;
        }

        public static string Sha256Hex(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(bytes);
                return BitConverter.ToString(digest).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        public static void PersistAtomically(string json, string destination)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, json, new UTF8Encoding(false));
            if (File.Exists(destination))
            {
                File.Replace(temporary, destination, null);
            }
            else
            {
                File.Move(temporary, destination);
            }
        }
    }
}
