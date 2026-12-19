using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace MaterialHotReload.EditorTools
{
    public static class HotReloadSceneSmoke
    {
        private const string SmokePrefix = "[HotReloadSceneSmoke] ";
        private const string AppliedMarker = "[HotReloadScene] applied ";
        private static MaterialHotReloadWindow window;
        private static string adbPath;
        private static string serial;
        private static byte[] originalScene;
        private static byte[] originalMaterial;
        private static string previousVersion;
        private static string previousDigest;
        private static int previousObjects;
        private static string beforePrefabDigest;
        private static string installedMetadata;
        private static string initialPid;
        private static string persistedGoodVersion;

        public static void Run()
        {
            bool requested = Array.IndexOf(Environment.GetCommandLineArgs(), "-sceneHotReloadSmoke") >= 0;
            if (!requested)
            {
                Debug.LogWarning(SmokePrefix + "Run requires the -sceneHotReloadSmoke command line argument");
                return;
            }

            int exitCode = 0;
            bool executed = false;
            try
            {
                Execute();
                executed = true;
            }
            catch (Exception exception)
            {
                exitCode = 1;
                Log("FAIL " + exception.Message);
                Debug.LogException(exception);
            }
            bool cleaned = false;
            try
            {
                cleaned = Cleanup();
            }
            catch (Exception exception)
            {
                Log("cleanup-failed " + exception.Message);
                Debug.LogException(exception);
            }
            if (executed && cleaned)
            {
                Log("PASS");
            }
            else if (executed)
            {
                exitCode = 1;
                Log("FAIL source or device restoration did not complete");
            }
            EditorApplication.Exit(exitCode);
        }

        private static void Execute()
        {
            Log("starting on " + Application.platform + " with Unity " + Application.unityVersion);
            originalScene = File.ReadAllBytes(HotReloadPaths.AssetFullPath(HotReloadPaths.DemoScenePath));
            originalMaterial = File.ReadAllBytes(HotReloadPaths.AssetFullPath(HotReloadPaths.DemoMaterialPath));

            adbPath = HotReloadAdb.FindAdbPath(EditorPrefs.GetString("MaterialHotReload.AdbPath", string.Empty));
            if (adbPath == null)
            {
                throw new InvalidOperationException("adb was not found");
            }

            List<AdbDeviceInfo> devices = HotReloadAdb.ListDevices(adbPath);
            string requestedSerial = GetArgumentValue("-hotReloadSerial");
            if (string.IsNullOrEmpty(requestedSerial))
            {
                requestedSerial = EditorPrefs.GetString("MaterialHotReload.UserSelectedSerial", string.Empty);
            }
            int readyCount = devices.FindAll(device => device.state == "device").Count;
            if (!string.IsNullOrEmpty(requestedSerial))
            {
                int match = devices.FindIndex(device => device.serial == requestedSerial && device.state == "device");
                if (match < 0)
                {
                    throw new InvalidOperationException("Selected device is not ready: " + requestedSerial);
                }
                serial = requestedSerial;
            }
            else if (readyCount == 1)
            {
                serial = devices.Find(device => device.state == "device").serial;
            }
            else
            {
                throw new InvalidOperationException("Pass -hotReloadSerial <serial> or select one ready device; found " + readyCount + " ready device(s)");
            }

            EditorPrefs.SetString("MaterialHotReload.AdbPath", adbPath);
            EditorPrefs.SetString("MaterialHotReload.Serial", serial);
            EditorPrefs.SetString("MaterialHotReload.UserSelectedSerial", serial);
            EditorPrefs.SetString("MaterialHotReload.ScenePath", HotReloadPaths.DemoScenePath);
            Log("adb-ready path=" + adbPath + " serial=" + serial);

            window = EditorWindow.GetWindow<MaterialHotReloadWindow>("Scene Hot Reload Smoke");
            window.BindScene(HotReloadPaths.DemoScenePath);
            if (!window.StartServer())
            {
                throw new InvalidOperationException("HTTP server did not start");
            }
            AdbCommandResult reverse = HotReloadAdb.PrepareReverse(adbPath, serial, HotReloadProtocol.DefaultPort, window.Server.Port);
            if (!reverse.Succeeded)
            {
                throw new InvalidOperationException("adb reverse failed: " + reverse.CombinedOutput);
            }
            Log("reverse devicePort=" + HotReloadProtocol.DefaultPort + " hostPort=" + window.Server.Port);

            AdbCommandResult clearLog = HotReloadAdb.Run(adbPath, new[] { "-s", serial, "logcat", "-c" }, 5000);
            if (!clearLog.Succeeded)
            {
                throw new InvalidOperationException("Could not clear logcat: " + clearLog.CombinedOutput);
            }

            Stopwatch installClock = Stopwatch.StartNew();
            AdbCommandResult install = HotReloadAdb.Install(adbPath, serial, HotReloadPaths.ApkFullPath);
            if (!install.Succeeded || install.CombinedOutput.IndexOf("Success", StringComparison.OrdinalIgnoreCase) < 0)
            {
                throw new InvalidOperationException("adb install failed: " + install.CombinedOutput);
            }
            installedMetadata = ReadLastUpdateTime();
            Log("installed elapsedMs=" + installClock.ElapsedMilliseconds + " lastUpdateTime=" + installedMetadata);

            AdbCommandResult launch = HotReloadAdb.Launch(adbPath, serial, HotReloadPaths.AndroidPackageName);
            if (!launch.Succeeded)
            {
                throw new InvalidOperationException("adb launch failed: " + launch.CombinedOutput);
            }

            WaitFor(delegate { return ReadPid() != "missing"; }, 8.0, "app process did not start");
            initialPid = ReadPid();
            Log("launched pid=" + initialPid);

            HotReloadSceneManifest persisted = window.Server.CurrentManifest;
            if (persisted != null)
            {
                previousVersion = persisted.version;
                string initialLine = PollForLog(AppliedMarker + Short(previousVersion) + " ", 15.0);
                previousDigest = Token(initialLine, "digest=");
                previousObjects = int.Parse(Token(initialLine, "objects="));
                persistedGoodVersion = previousVersion;
                Log("baseline source=persisted version=" + Short(previousVersion) + " digest=" + previousDigest + " objects=" + previousObjects);
            }
            else
            {
                Stopwatch baselineClock = Stopwatch.StartNew();
                if (!window.BuildAndPublishScene())
                {
                    throw new InvalidOperationException("Could not publish the initial baseline: " + window.LastBuildStatus);
                }
                HotReloadSceneManifest baseline = window.Server.CurrentManifest;
                string initialLine = PollForLog(AppliedMarker + Short(baseline.version) + " ", 15.0);
                previousVersion = baseline.version;
                persistedGoodVersion = baseline.version;
                previousDigest = Token(initialLine, "digest=");
                previousObjects = int.Parse(Token(initialLine, "objects="));
                Log("baseline source=published version=" + Short(previousVersion) + " digest=" + previousDigest + " objects=" + previousObjects + " clickToPublishedMs=" + window.LastPublishTotalMilliseconds + " clickToVisibleMs=" + baselineClock.ElapsedMilliseconds);
            }

            OpenBoundScene();
            TestTransformAndDisable();
            TestCameraAndLight();
            TestSerializedScriptField();
            TestPrefabLifecycle();
            TestMaterialDependency();
            TestRejectedUpdatesAndOffline();

            string finalPid = ReadPid();
            string finalMetadata = ReadLastUpdateTime();
            Assert(finalPid == initialPid, "PID changed across hot updates");
            Assert(finalMetadata == installedMetadata, "install timestamp changed across hot updates");
            Assert(window.Server.CurrentManifest != null && window.Server.CurrentManifest.version == previousVersion, "last good manifest was not retained");
            Log("RESULT pid=" + finalPid + " pidStable=true lastUpdateTime=" + finalMetadata + " updateTimeStable=true active=" + Short(previousVersion) + " digest=" + previousDigest + " objects=" + previousObjects);
        }

        private static void OpenBoundScene()
        {
            Scene scene = EditorSceneManager.OpenScene(HotReloadPaths.DemoScenePath, OpenSceneMode.Single);
            if (!scene.IsValid())
            {
                throw new InvalidOperationException("Could not open the bound scene");
            }
        }

        private static void TestTransformAndDisable()
        {
            GameObject sphere = FindRoot("Tune Sphere");
            sphere.transform.localPosition = new Vector3(0.58f, 0.12f, 0f);
            sphere.transform.localScale = new Vector3(1.08f, 1.08f, 1.08f);
            FindRoot("Ground").SetActive(false);
            SaveBoundScene();
            string versionBefore = window.Server.CurrentManifest == null ? null : window.Server.CurrentManifest.version;
            long publishBefore = window.LastPublishTotalMilliseconds;
            int appliedBefore = CountOccurrences(ReadLogcat(), AppliedMarker);
            ThreadSleep(900);
            string versionAfter = window.Server.CurrentManifest == null ? null : window.Server.CurrentManifest.version;
            Assert(versionAfter == versionBefore, "Saving the scene published a bundle without clicking");
            Assert(window.LastPublishTotalMilliseconds == publishBefore, "Saving the scene triggered a build without clicking");
            Assert(CountOccurrences(ReadLogcat(), AppliedMarker) == appliedBefore, "Device reloaded after save without clicking");
            Log("save-without-click versionUnchanged=" + Short(versionBefore ?? "none") + " appliedUnchanged=true");
            ClickAndVerify("transform-and-disable", true, null);
        }

        private static void TestCameraAndLight()
        {
            Camera camera = UnityEngine.Object.FindObjectOfType<Camera>();
            if (camera == null)
            {
                throw new InvalidOperationException("Demo camera was not found");
            }
            camera.fieldOfView = 47f;
            camera.backgroundColor = new Color(0.08f, 0.025f, 0.04f, 1f);
            Light keyLight = FindRoot("Key Light").GetComponent<Light>();
            keyLight.color = new Color(1f, 0.72f, 0.48f, 1f);
            keyLight.intensity = 1.15f;
            SaveBoundScene();
            ClickAndVerify("camera-and-light", true, null);
        }

        private static void TestSerializedScriptField()
        {
            SceneReloadProbe probe = FindRoot("Tune Sphere").GetComponent<SceneReloadProbe>();
            if (probe == null)
            {
                throw new InvalidOperationException("Demo script probe was not found");
            }
            probe.revision = 7f;
            probe.note = "edited-script-field";
            probe.focusOffset = new Vector3(0.12f, 0.34f, 0.56f);
            EditorUtility.SetDirty(probe);
            SaveBoundScene();
            ClickAndVerify("serialized-script-field", true, null);
        }

        private static void TestPrefabLifecycle()
        {
            beforePrefabDigest = previousDigest;
            GameObject prefab = AssetDatabase.LoadAssetAtPath<GameObject>(HotReloadPaths.DemoPrefabPath);
            if (prefab == null)
            {
                throw new InvalidOperationException("Demo prefab was not found at " + HotReloadPaths.DemoPrefabPath);
            }
            Scene scene = SceneManager.GetActiveScene();
            GameObject marker = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
            marker.transform.localPosition = new Vector3(1.18f, 0.18f, -0.22f);
            SaveBoundScene();
            ClickAndVerify("prefab-added", true, previousObjects + 1);

            OpenBoundScene();
            SceneReloadProbe markerProbe = FindRoot("DemoMarker").GetComponent<SceneReloadProbe>();
            markerProbe.revision = 77f;
            markerProbe.note = "prefab-instance-edited";
            markerProbe.focusOffset = new Vector3(0.2f, -0.1f, 0.4f);
            EditorUtility.SetDirty(markerProbe);
            SaveBoundScene();
            ClickAndVerify("prefab-modified", true, previousObjects);

            OpenBoundScene();
            UnityEngine.Object.DestroyImmediate(FindRoot("DemoMarker"));
            SaveBoundScene();
            string removedDigest;
            ClickAndVerify("prefab-removed", true, previousObjects - 1, out removedDigest);
            Assert(removedDigest == beforePrefabDigest, "Removing the prefab did not restore the earlier scene content digest");
        }

        private static void TestMaterialDependency()
        {
            Material tune = AssetDatabase.LoadAssetAtPath<Material>(HotReloadPaths.DemoMaterialPath);
            if (tune == null)
            {
                throw new InvalidOperationException("Demo material was not found");
            }
            tune.SetColor("_Color", new Color(0.96f, 0.48f, 0.12f, 1f));
            tune.SetFloat("_Metallic", 0.62f);
            EditorUtility.SetDirty(tune);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh();
            Assert(!EditorSceneManager.GetActiveScene().isDirty, "Scene unexpectedly dirty during material-only change");
            ClickAndVerify("referenced-material", true, previousObjects);
            ClickAndVerify("unchanged-reclick", false, previousObjects);
        }

        private static void TestRejectedUpdatesAndOffline()
        {
            HotReloadSceneManifest good = window.Server.CurrentManifest;
            Assert(good != null, "No good manifest is available");
            int goodAppliedCount = CountApplied(good.version);
            string badDigest = HotReloadSceneBuildService.Sha256Hex(Encoding.UTF8.GetBytes("invalid-" + good.version));
            HotReloadSceneManifest tampered = new HotReloadSceneManifest
            {
                version = badDigest,
                scenePath = good.scenePath,
                bundle = good.bundle,
                sha256 = badDigest,
                size = good.size
            };
            window.Server.SetManifest(tampered);
            string rejection = PollForLog("SHA-256 mismatch; keeping " + Short(good.version), 8.0);
            Log("rejected-bad-hash offered=" + Short(badDigest) + " kept=" + Short(good.version) + " pid=" + ReadPid());
            Assert(rejection != null && CountApplied(good.version) == goodAppliedCount, "Bad hash replaced the active scene");

            string badSizeDigest = HotReloadSceneBuildService.Sha256Hex(Encoding.UTF8.GetBytes("bad-size-" + good.version));
            HotReloadSceneManifest badSize = new HotReloadSceneManifest
            {
                version = badSizeDigest,
                scenePath = good.scenePath,
                bundle = good.bundle,
                sha256 = badSizeDigest,
                size = good.size + 1
            };
            window.Server.SetManifest(badSize);
            PollForLog("Downloaded scene bundle size does not match the manifest; keeping " + Short(good.version), 8.0);
            Log("rejected-bad-size offered=" + Short(badSizeDigest) + " kept=" + Short(good.version) + " pid=" + ReadPid());

            HotReloadSceneManifest missing = new HotReloadSceneManifest
            {
                version = HotReloadSceneBuildService.Sha256Hex(Encoding.UTF8.GetBytes("missing-fields-" + good.version)),
                bundle = good.bundle,
                sha256 = good.sha256,
                size = good.size
            };
            window.Server.SetManifest(missing);
            PollForLog("Scene manifest is missing required fields", 8.0);
            Log("rejected-invalid-manifest kept=" + Short(good.version) + " pid=" + ReadPid());

            string reachableNeedle = "host reachable, active " + Short(good.version);
            int reachableBeforeRecovery = CountOccurrences(ReadLogcat(), reachableNeedle);
            window.Server.SetManifest(good);
            PollForAdditionalOccurrence(reachableNeedle, reachableBeforeRecovery, 10.0);
            Assert(CountApplied(good.version) == goodAppliedCount, "Rejected candidates changed the applied count");
            Log("recovered-after-rejections active=" + Short(good.version) + " pid=" + ReadPid());

            byte[] corruptBytes = Encoding.UTF8.GetBytes("not-an-assetbundle-" + good.version);
            string corruptDigest = HotReloadSceneBuildService.Sha256Hex(corruptBytes);
            string corruptFile = "scenes_" + corruptDigest.Substring(0, 12) + ".bundle";
            string corruptDirectory = Path.Combine(HotReloadPaths.SceneVersionsRoot, corruptDigest);
            Directory.CreateDirectory(corruptDirectory);
            File.WriteAllBytes(Path.Combine(corruptDirectory, corruptFile), corruptBytes);
            HotReloadSceneManifest corrupt = new HotReloadSceneManifest
            {
                version = corruptDigest,
                scenePath = good.scenePath,
                bundle = "bundles/" + corruptDigest + "/" + corruptFile,
                sha256 = corruptDigest,
                size = corruptBytes.LongLength
            };
            window.Server.SetManifest(corrupt);
            PollForLog("Scene bundle could not be opened; keeping " + Short(good.version), 8.0);
            Log("rejected-corrupt-bundle offered=" + Short(corruptDigest) + " kept=" + Short(good.version) + " pid=" + ReadPid());
            int appliedBeforeCorruptRecovery = CountApplied(good.version);
            window.Server.SetManifest(good);
            string reloadedLine = PollForAdditionalApplied(good.version, appliedBeforeCorruptRecovery, 12.0);
            Assert(CountApplied(good.version) > appliedBeforeCorruptRecovery, "Detached scene was not reloaded after rejecting corrupt candidate");
            Assert(Token(reloadedLine, "digest=") == previousDigest, "Reloaded good scene did not restore the expected content");
            goodAppliedCount = CountApplied(good.version);
            Log("recovered-after-corrupt-bundle active=" + Short(good.version) + " reloaded=true digest=" + previousDigest + " pid=" + ReadPid());

            string offlineNeedle = "Host unavailable; keeping " + Short(good.version);
            int reachableBeforeOffline = CountOccurrences(ReadLogcat(), reachableNeedle);
            int offlineBefore = CountOccurrences(ReadLogcat(), offlineNeedle);
            window.StopServer();
            PollForAdditionalOccurrence(offlineNeedle, offlineBefore, 10.0);
            Log("host-offline kept=" + Short(good.version) + " pid=" + ReadPid());
            Assert(ReadPid() == initialPid, "App exited while host was offline");
            if (!window.StartServer())
            {
                throw new InvalidOperationException("HTTP server did not restart");
            }
            PollForAdditionalOccurrence(reachableNeedle, reachableBeforeOffline, 10.0);
            Assert(window.Server.CurrentManifest != null && window.Server.CurrentManifest.version == persistedGoodVersion, "Server did not restore the persisted scene manifest");
            Assert(CountApplied(good.version) == goodAppliedCount, "Offline recovery reloaded or replaced the active scene");
            Log("recovered-after-offline active=" + Short(good.version) + " pid=" + ReadPid());
        }

        private static void ClickAndVerify(string label, bool expectChanged, int? expectedObjects)
        {
            string removedDigest;
            ClickAndVerify(label, expectChanged, expectedObjects, out removedDigest);
        }

        private static void ClickAndVerify(string label, bool expectChanged, int? expectedObjects, out string appliedDigest)
        {
            Stopwatch clickClock = Stopwatch.StartNew();
            bool clicked = window.BuildAndPublishScene();
            long clickToPublished = clickClock.ElapsedMilliseconds;
            if (!clicked)
            {
                throw new InvalidOperationException("Button action failed for " + label + ": " + window.LastBuildStatus);
            }
            HotReloadSceneManifest manifest = window.Server.CurrentManifest;
            if (manifest == null || manifest.version == previousVersion)
            {
                throw new InvalidOperationException("Click did not publish a new version for " + label);
            }
            persistedGoodVersion = manifest.version;
            string appliedLine = PollForLog(AppliedMarker + Short(manifest.version) + " ", 12.0);
            long clickToVisible = clickClock.ElapsedMilliseconds;
            appliedDigest = Token(appliedLine, "digest=");
            int objects = int.Parse(Token(appliedLine, "objects="));
            if (expectChanged)
            {
                Assert(appliedDigest != previousDigest, "Scene digest did not change for " + label);
            }
            if (expectedObjects.HasValue)
            {
                Assert(objects == expectedObjects.Value, "Unexpected object count for " + label + ": " + objects);
            }
            Log("update label=" + label + " version=" + Short(manifest.version) + " bundleBytes=" + manifest.size + " clickToPublishedMs=" + clickToPublished + " buildMs=" + window.LastBuildMilliseconds.ToString("F0") + " clickToVisibleMs=" + clickToVisible + " deviceFetchMs=" + Token(appliedLine, "fetchMs=") + " deviceDownloadMs=" + Token(appliedLine, "downloadMs=") + " deviceLoadMs=" + Token(appliedLine, "loadMs=") + " deviceTotalMs=" + Token(appliedLine, "totalMs=") + " digest=" + appliedDigest + " objects=" + objects + " pid=" + ReadPid());
            previousVersion = manifest.version;
            previousDigest = appliedDigest;
            previousObjects = objects;
        }

        private static GameObject FindRoot(string name)
        {
            GameObject[] roots = SceneManager.GetActiveScene().GetRootGameObjects();
            foreach (GameObject root in roots)
            {
                if (root.name == name)
                {
                    return root;
                }
            }
            throw new InvalidOperationException("Scene object was not found: " + name);
        }

        private static void SaveBoundScene()
        {
            Scene scene = SceneManager.GetActiveScene();
            if (scene.path != HotReloadPaths.DemoScenePath)
            {
                throw new InvalidOperationException("Unexpected active scene: " + scene.path);
            }
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene))
            {
                throw new InvalidOperationException("Could not save the bound scene");
            }
        }

        private static bool Cleanup()
        {
            bool sourceRestored = false;
            bool deviceRestored = false;
            try
            {
                Scene bound = SceneManager.GetSceneByPath(HotReloadPaths.DemoScenePath);
                if (bound.IsValid() && bound.isLoaded)
                {
                    EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                }
                if (originalScene != null)
                {
                    File.WriteAllBytes(HotReloadPaths.AssetFullPath(HotReloadPaths.DemoScenePath), originalScene);
                    AssetDatabase.ImportAsset(HotReloadPaths.DemoScenePath, ImportAssetOptions.ForceUpdate);
                }
                if (originalMaterial != null)
                {
                    File.WriteAllBytes(HotReloadPaths.AssetFullPath(HotReloadPaths.DemoMaterialPath), originalMaterial);
                    AssetDatabase.ImportAsset(HotReloadPaths.DemoMaterialPath, ImportAssetOptions.ForceUpdate);
                }
                AssetDatabase.SaveAssets();
                sourceRestored = originalScene != null && originalMaterial != null;
                Log("source-restored");
            }
            catch (Exception exception)
            {
                Log("source-restore-failed " + exception.Message);
            }

            try
            {
                if (window != null && originalScene != null && originalMaterial != null && ReadPid() != "missing")
                {
                    if (window.BuildAndPublishScene())
                    {
                        HotReloadSceneManifest restored = window.Server.CurrentManifest;
                        PollForLog(AppliedMarker + Short(restored.version) + " ", 12.0);
                        deviceRestored = true;
                        Log("device-restored version=" + Short(restored.version) + " pid=" + ReadPid() + " lastUpdateTime=" + ReadLastUpdateTime());
                    }
                    else
                    {
                        Log("device-restore-skipped " + window.LastBuildStatus);
                    }
                }
            }
            catch (Exception exception)
            {
                Log("device-restore-failed " + exception.Message);
            }

            if (window != null)
            {
                window.StopServer();
            }
            return sourceRestored && deviceRestored;
        }

        private static string ReadLogcat()
        {
            AdbCommandResult result = HotReloadAdb.Run(adbPath, new[] { "-s", serial, "logcat", "-d", "-s", "Unity:I" }, 5000);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("adb logcat failed: " + result.CombinedOutput);
            }
            return result.standardOutput;
        }

        private static string PollForLog(string needle, double timeoutSeconds)
        {
            Stopwatch clock = Stopwatch.StartNew();
            string logs = string.Empty;
            while (clock.Elapsed.TotalSeconds < timeoutSeconds)
            {
                logs = ReadLogcat();
                string line = FindLine(logs, needle);
                if (line != null)
                {
                    return line;
                }
                ThreadSleep(60);
            }
            throw new TimeoutException("Timed out waiting for device log: " + needle + ". Recent logcat tail: " + Tail(logs, 1600));
        }

        private static string PollForAdditionalApplied(string version, int previousCount, double timeoutSeconds)
        {
            return PollForAdditionalOccurrence(AppliedMarker + Short(version) + " ", previousCount, timeoutSeconds);
        }

        private static string PollForAdditionalOccurrence(string needle, int previousCount, double timeoutSeconds)
        {
            Stopwatch clock = Stopwatch.StartNew();
            string logs = string.Empty;
            while (clock.Elapsed.TotalSeconds < timeoutSeconds)
            {
                logs = ReadLogcat();
                if (CountOccurrences(logs, needle) > previousCount)
                {
                    return FindLine(logs, needle);
                }
                ThreadSleep(60);
            }
            throw new TimeoutException("Timed out waiting for another device log: " + needle + ". Recent logcat tail: " + Tail(logs, 1600));
        }

        private static string FindLine(string logs, string needle)
        {
            int index = logs.LastIndexOf(needle, StringComparison.Ordinal);
            if (index < 0)
            {
                return null;
            }
            int start = logs.LastIndexOf('\n', index);
            int end = logs.IndexOf('\n', index);
            if (end < 0)
            {
                end = logs.Length;
            }
            return logs.Substring(start + 1, end - start - 1).Trim();
        }

        private static string Token(string line, string key)
        {
            string marker = " " + key;
            int index = line.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                throw new InvalidOperationException("Missing " + key + " in log line: " + line);
            }
            int start = index + marker.Length;
            int end = line.IndexOf(' ', start);
            if (end < 0)
            {
                end = line.Length;
            }
            return line.Substring(start, end - start).Trim();
        }

        private static int CountApplied(string shortVersion)
        {
            return CountOccurrences(ReadLogcat(), AppliedMarker + Short(shortVersion) + " ");
        }

        private static int CountOccurrences(string logs, string needle)
        {
            int count = 0;
            int start = 0;
            while (true)
            {
                int index = logs.IndexOf(needle, start, StringComparison.Ordinal);
                if (index < 0)
                {
                    return count;
                }
                count++;
                start = index + needle.Length;
            }
        }

        private static void WaitFor(Func<bool> condition, double timeoutSeconds, string failureMessage)
        {
            Stopwatch clock = Stopwatch.StartNew();
            while (clock.Elapsed.TotalSeconds < timeoutSeconds)
            {
                if (condition())
                {
                    return;
                }
                ThreadSleep(80);
            }
            throw new TimeoutException(failureMessage);
        }

        private static string ReadPid()
        {
            AdbCommandResult result = HotReloadAdb.GetPid(adbPath, serial, HotReloadPaths.AndroidPackageName);
            if (!result.Succeeded || string.IsNullOrWhiteSpace(result.standardOutput))
            {
                return "missing";
            }
            return result.standardOutput.Trim();
        }

        private static string ReadLastUpdateTime()
        {
            AdbCommandResult result = HotReloadAdb.Run(adbPath, new[] { "-s", serial, "shell", "dumpsys", "package", HotReloadPaths.AndroidPackageName }, 8000);
            if (!result.Succeeded)
            {
                return "unavailable";
            }
            string marker = "lastUpdateTime=";
            int index = result.standardOutput.IndexOf(marker, StringComparison.Ordinal);
            if (index < 0)
            {
                return "unreported";
            }
            int end = result.standardOutput.IndexOf('\n', index);
            string value = end < 0 ? result.standardOutput.Substring(index + marker.Length) : result.standardOutput.Substring(index + marker.Length, end - index - marker.Length);
            return value.Trim();
        }

        private static string GetArgumentValue(string name)
        {
            string[] arguments = Environment.GetCommandLineArgs();
            for (int index = 0; index < arguments.Length - 1; index++)
            {
                if (arguments[index] == name)
                {
                    return arguments[index + 1];
                }
            }
            return null;
        }

        private static string Short(string version)
        {
            if (string.IsNullOrEmpty(version))
            {
                return "none";
            }
            return version.Substring(0, Math.Min(12, version.Length));
        }

        private static string Tail(string value, int maximum)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maximum)
            {
                return value;
            }
            return value.Substring(value.Length - maximum);
        }

        private static void ThreadSleep(int milliseconds)
        {
            System.Threading.Thread.Sleep(milliseconds);
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }

        private static void Log(string message)
        {
            Debug.Log(SmokePrefix + message);
        }
    }
}
