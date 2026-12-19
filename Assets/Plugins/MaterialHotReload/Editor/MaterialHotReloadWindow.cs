using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MaterialHotReload.EditorTools
{
    public sealed class MaterialHotReloadWindow : EditorWindow
    {
        private const string KeyScene = "MaterialHotReload.ScenePath";
        private const string KeyAdb = "MaterialHotReload.AdbPath";
        private const string KeySerial = "MaterialHotReload.Serial";
        private const string KeyUserSelectedSerial = "MaterialHotReload.UserSelectedSerial";

        private string scenePath;
        private string adbPathSetting;
        private string selectedSerial;
        private List<AdbDeviceInfo> devices = new List<AdbDeviceInfo>();
        private int selectedDeviceIndex;
        private HotReloadHttpServer server;
        private string serverStatus = "Stopped";
        private string buildStatus = "No scene bundle published in this session";
        private string reverseStatus = "USB tunnel not prepared";
        private string installStatus = "APK not installed from this window";
        private string launchStatus = "App not launched from this window";
        private string apkBuildStatus = "APK not built from this window";
        private string deviceStatus;
        private MessageType buildMessageType = MessageType.Info;
        private bool building;
        private double lastBuildMilliseconds;
        private long lastPublishTotalMilliseconds;

        [MenuItem("Tools/Scene Hot Reload/Open")]
        public static void Open()
        {
            MaterialHotReloadWindow window = GetWindow<MaterialHotReloadWindow>("Scene Hot Reload");
            window.minSize = new Vector2(500f, 610f);
            window.Show();
        }

        private void OnEnable()
        {
            scenePath = EditorPrefs.GetString(KeyScene, HotReloadPaths.DemoScenePath);
            adbPathSetting = EditorPrefs.GetString(KeyAdb, string.Empty);
            selectedSerial = EditorPrefs.GetString(KeySerial, string.Empty);
            DetectAdb(false);
            RefreshDevices(false);
        }

        private void OnDisable()
        {
            StopServer();
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("Scene Hot Reload for Android", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Save the bound scene and its assets, then click Build Bundle and Load. The installed development app downloads the published scene and reloads it while the Editor window stays open.", MessageType.Info);
            GUILayout.Space(6f);

            EditorGUILayout.LabelField("Bound scene", EditorStyles.boldLabel);
            SceneAsset boundScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath);
            EditorGUI.BeginChangeCheck();
            SceneAsset picked = (SceneAsset)EditorGUILayout.ObjectField("Scene asset", boundScene, typeof(SceneAsset), false);
            if (EditorGUI.EndChangeCheck())
            {
                scenePath = picked == null ? string.Empty : AssetDatabase.GetAssetPath(picked);
                EditorPrefs.SetString(KeyScene, scenePath);
                buildStatus = "No scene bundle published in this session";
                buildMessageType = MessageType.Info;
            }
            using (new EditorGUI.DisabledScope(true))
            {
                EditorGUILayout.TextField("Asset path", scenePath);
            }
            if (boundScene == null)
            {
                EditorGUILayout.HelpBox("Choose a scene asset under Assets to bind.", MessageType.Warning);
            }
            else if (IsBoundSceneDirty(scenePath))
            {
                EditorGUILayout.HelpBox("The bound scene has unsaved changes. Save it before clicking Build Bundle and Load.", MessageType.Warning);
            }

            GUILayout.Space(6f);
            EditorGUILayout.LabelField("Local HTTP service", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Host endpoint", "http://127.0.0.1:" + (server != null && server.IsRunning ? server.Port : HotReloadProtocol.DefaultPort));
            EditorGUILayout.LabelField("Server", serverStatus);
            HotReloadSceneManifest current = server != null ? server.CurrentManifest : null;
            EditorGUILayout.LabelField("Published version", current == null ? "none" : current.version.Substring(0, 12));
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(server != null && server.IsRunning))
                {
                    if (GUILayout.Button("Start Server"))
                    {
                        StartServer();
                    }
                }
                using (new EditorGUI.DisabledScope(server == null || !server.IsRunning))
                {
                    if (GUILayout.Button("Stop Server"))
                    {
                        StopServer();
                    }
                }
            }

            GUILayout.Space(6f);
            EditorGUILayout.LabelField("Scene bundle", EditorStyles.boldLabel);
            using (new EditorGUI.DisabledScope(building || boundScene == null || IsBoundSceneDirty(scenePath)))
            {
                if (GUILayout.Button("Build Bundle and Load", GUILayout.Height(28f)))
                {
                    BuildAndPublishScene();
                }
            }
            EditorGUILayout.HelpBox(buildStatus, buildMessageType);
            EditorGUILayout.LabelField("Local bundle build", building ? "building..." : lastBuildMilliseconds > 0 ? lastBuildMilliseconds.ToString("F0") + " ms" : "not measured");
            EditorGUILayout.LabelField("Button click to publish", lastPublishTotalMilliseconds > 0 ? lastPublishTotalMilliseconds + " ms" : "not measured");

            GUILayout.Space(6f);
            EditorGUILayout.LabelField("Android over adb", EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            adbPathSetting = EditorGUILayout.TextField("adb executable", adbPathSetting);
            if (EditorGUI.EndChangeCheck())
            {
                EditorPrefs.SetString(KeyAdb, adbPathSetting);
            }
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Auto Detect adb"))
                {
                    DetectAdb(true);
                }
                if (GUILayout.Button("Refresh Devices"))
                {
                    RefreshDevices(true);
                }
            }
            if (devices.Count > 0)
            {
                string[] labels = new string[devices.Count];
                for (int index = 0; index < devices.Count; index++)
                {
                    labels[index] = devices[index].ToString();
                }
                int updatedIndex = EditorGUILayout.Popup("Device", selectedDeviceIndex, labels);
                if (updatedIndex != selectedDeviceIndex)
                {
                    selectedDeviceIndex = updatedIndex;
                    selectedSerial = devices[selectedDeviceIndex].serial;
                    EditorPrefs.SetString(KeySerial, selectedSerial);
                    EditorPrefs.SetString(KeyUserSelectedSerial, selectedSerial);
                }
                AdbDeviceInfo selected = devices[selectedDeviceIndex];
                EditorGUILayout.LabelField("Selected", selected.serial + "  " + selected.details);
            }
            else
            {
                EditorGUILayout.HelpBox(string.IsNullOrEmpty(deviceStatus) ? "No devices reported by adb." : deviceStatus, MessageType.Warning);
            }

            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(GetSelectedDevice() == null))
                {
                    if (GUILayout.Button("Prepare USB Tunnel"))
                    {
                        PrepareReverse();
                    }
                }
                using (new EditorGUI.DisabledScope(building))
                {
                    if (GUILayout.Button("Build APK"))
                    {
                        BuildApk();
                    }
                }
                using (new EditorGUI.DisabledScope(building || GetSelectedDevice() == null || !File.Exists(HotReloadPaths.ApkFullPath)))
                {
                    if (GUILayout.Button("Install APK"))
                    {
                        InstallApk();
                    }
                }
                using (new EditorGUI.DisabledScope(GetSelectedDevice() == null))
                {
                    if (GUILayout.Button("Launch App"))
                    {
                        LaunchApp();
                    }
                }
            }
            EditorGUILayout.LabelField("USB tunnel", reverseStatus);
            EditorGUILayout.LabelField("APK build", apkBuildStatus);
            EditorGUILayout.LabelField("Install", installStatus);
            EditorGUILayout.LabelField("Launch", launchStatus);
            GUILayout.Space(6f);
            EditorGUILayout.LabelField("Expected APK", HotReloadPaths.ApkPath);
            EditorGUILayout.LabelField("Published bundles", Path.Combine("Library", "MaterialHotReload", "scene", "versions"));
        }

        public HotReloadHttpServer Server
        {
            get { return server; }
        }

        public double LastBuildMilliseconds
        {
            get { return lastBuildMilliseconds; }
        }

        public long LastPublishTotalMilliseconds
        {
            get { return lastPublishTotalMilliseconds; }
        }

        public string LastBuildStatus
        {
            get { return buildStatus; }
        }

        public string BoundScenePath
        {
            get { return scenePath; }
        }

        public bool BoundSceneIsDirty
        {
            get { return IsBoundSceneDirty(scenePath); }
        }

        public static bool IsBoundSceneDirty(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
            {
                return false;
            }

            Scene scene = SceneManager.GetSceneByPath(assetPath);
            return scene.IsValid() && scene.isDirty;
        }

        public void BindScene(string assetPath)
        {
            scenePath = assetPath ?? string.Empty;
            EditorPrefs.SetString(KeyScene, scenePath);
            Repaint();
        }

        public bool StartServer()
        {
            if (server != null && server.IsRunning)
            {
                return true;
            }

            Exception lastFailure = null;
            for (int offset = 0; offset < 10; offset++)
            {
                HotReloadHttpServer candidate = new HotReloadHttpServer(HotReloadPaths.PublishedRoot, HotReloadProtocol.DefaultPort + offset, message => UnityEngine.Debug.Log("[HotReloadScene][http] " + message));
                try
                {
                    candidate.Start();
                    server = candidate;
                    serverStatus = "Running on 127.0.0.1:" + server.Port;
                    return true;
                }
                catch (Exception exception)
                {
                    lastFailure = exception;
                    candidate.Dispose();
                }
            }
            serverStatus = "Failed: " + lastFailure.Message;
            UnityEngine.Debug.LogException(lastFailure);
            return false;
        }

        public void StopServer()
        {
            if (server != null)
            {
                server.Dispose();
                server = null;
            }
            serverStatus = "Stopped";
        }

        public bool BuildAndPublishScene()
        {
            if (building)
            {
                return false;
            }

            Stopwatch total = Stopwatch.StartNew();
            building = true;
            buildMessageType = MessageType.Info;
            buildStatus = "Building " + scenePath + "...";
            Repaint();
            try
            {
                SceneAsset boundScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(scenePath);
                if (boundScene == null)
                {
                    throw new InvalidOperationException("Choose a valid scene asset before building.");
                }
                if (IsBoundSceneDirty(scenePath))
                {
                    throw new InvalidOperationException("The bound scene has unsaved changes. Save it before building.");
                }

                AdbDeviceInfo device = GetSelectedDevice();
                if (device == null)
                {
                    RefreshDevices(false);
                    device = GetSelectedDevice();
                }
                if (device == null)
                {
                    throw new InvalidOperationException("No ready Android device is selected.");
                }

                if (!StartServer())
                {
                    throw new InvalidOperationException("The local HTTP server could not start.");
                }

                AdbCommandResult reverse = HotReloadAdb.PrepareReverse(adbPathSetting, device.serial, HotReloadProtocol.DefaultPort, server.Port);
                reverseStatus = reverse.Succeeded ? "Ready: " + device.serial + " localhost:" + HotReloadProtocol.DefaultPort + " -> host 127.0.0.1:" + server.Port : "Failed: " + reverse.CombinedOutput;
                if (!reverse.Succeeded)
                {
                    throw new InvalidOperationException("Could not prepare the adb reverse tunnel: " + reverse.CombinedOutput);
                }

                AdbCommandResult pid = HotReloadAdb.GetPid(adbPathSetting, device.serial, HotReloadPaths.AndroidPackageName);
                if (!pid.Succeeded || string.IsNullOrWhiteSpace(pid.standardOutput))
                {
                    throw new InvalidOperationException("The development app is not running on " + device.serial + ". Install and launch it first.");
                }

                HotReloadSceneBuildResult result = HotReloadSceneBuildService.BuildAndPublish(scenePath);
                lastBuildMilliseconds = result.elapsedMilliseconds;
                server.SetManifest(result.manifest);
                total.Stop();
                lastPublishTotalMilliseconds = total.ElapsedMilliseconds;
                buildStatus = "Published " + result.manifest.version.Substring(0, 12) + " (" + result.bundleBytes + " bytes, built in " + result.elapsedMilliseconds.ToString("F0") + " ms)" + (result.reusedExistingVersion ? " - identical bundle reused" : string.Empty) + ". Waiting for app " + pid.standardOutput.Trim() + " to load it.";
                buildMessageType = MessageType.Info;
                return true;
            }
            catch (Exception exception)
            {
                buildStatus = "Failed: " + exception.Message;
                buildMessageType = MessageType.Error;
                UnityEngine.Debug.LogException(exception);
                return false;
            }
            finally
            {
                building = false;
                Repaint();
            }
        }

        public bool BuildApk()
        {
            if (building)
            {
                return false;
            }

            Stopwatch clock = Stopwatch.StartNew();
            building = true;
            apkBuildStatus = "Building " + HotReloadPaths.ApkPath + "...";
            Repaint();
            try
            {
                if (IsBoundSceneDirty(scenePath))
                {
                    throw new InvalidOperationException("The bound scene has unsaved changes. Save it before building the APK.");
                }

                HotReloadProjectSetup.BuildDevApk();
                clock.Stop();
                FileInfo apk = new FileInfo(HotReloadPaths.ApkFullPath);
                apkBuildStatus = "Built " + apk.Length + " bytes in " + clock.Elapsed.TotalSeconds.ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " s: " + HotReloadPaths.ApkPath;
                return true;
            }
            catch (Exception exception)
            {
                apkBuildStatus = "Failed: " + exception.Message;
                UnityEngine.Debug.LogException(exception);
                return false;
            }
            finally
            {
                building = false;
                Repaint();
            }
        }

        private void DetectAdb(bool report)
        {
            string detected = HotReloadAdb.FindAdbPath(adbPathSetting);
            if (detected != null)
            {
                adbPathSetting = detected;
                EditorPrefs.SetString(KeyAdb, adbPathSetting);
                if (report)
                {
                    deviceStatus = "Using " + adbPathSetting;
                }
            }
            else if (report)
            {
                deviceStatus = "adb was not found. Set its path or add platform-tools to PATH.";
            }
        }

        private void RefreshDevices(bool report)
        {
            devices = HotReloadAdb.ListDevices(adbPathSetting);
            if (devices.Count == 0)
            {
                selectedDeviceIndex = 0;
                deviceStatus = string.IsNullOrEmpty(adbPathSetting) ? "adb was not found." : "adb returned no devices.";
                return;
            }

            int match = devices.FindIndex(device => device.serial == selectedSerial);
            if (match < 0)
            {
                match = devices.FindIndex(device => device.state == "device");
            }
            selectedDeviceIndex = match >= 0 ? match : 0;
            selectedSerial = devices[selectedDeviceIndex].serial;
            EditorPrefs.SetString(KeySerial, selectedSerial);
            if (report)
            {
                deviceStatus = "Found " + devices.Count + " device(s).";
            }
        }

        private AdbDeviceInfo GetSelectedDevice()
        {
            if (selectedDeviceIndex < 0 || selectedDeviceIndex >= devices.Count)
            {
                return null;
            }
            AdbDeviceInfo selected = devices[selectedDeviceIndex];
            return selected.state == "device" ? selected : null;
        }

        private void PrepareReverse()
        {
            AdbDeviceInfo device = GetSelectedDevice();
            if (device == null)
            {
                reverseStatus = "No ready device selected";
                return;
            }

            int hostPort = server != null && server.IsRunning ? server.Port : HotReloadProtocol.DefaultPort;
            AdbCommandResult result = HotReloadAdb.PrepareReverse(adbPathSetting, device.serial, HotReloadProtocol.DefaultPort, hostPort);
            reverseStatus = result.Succeeded ? "Ready: " + device.serial + " localhost:" + HotReloadProtocol.DefaultPort + " -> host 127.0.0.1:" + hostPort : "Failed: " + result.CombinedOutput;
        }

        private void InstallApk()
        {
            AdbDeviceInfo device = GetSelectedDevice();
            if (device == null)
            {
                installStatus = "No ready device selected";
                return;
            }

            installStatus = "Installing " + HotReloadPaths.ApkPath + "...";
            Repaint();
            AdbCommandResult result = HotReloadAdb.Install(adbPathSetting, device.serial, HotReloadPaths.ApkFullPath);
            installStatus = result.Succeeded && result.CombinedOutput.IndexOf("Success", StringComparison.OrdinalIgnoreCase) >= 0 ? "Installed on " + device.serial : "Failed: " + result.CombinedOutput;
        }

        private void LaunchApp()
        {
            AdbDeviceInfo device = GetSelectedDevice();
            if (device == null)
            {
                launchStatus = "No ready device selected";
                return;
            }

            AdbCommandResult result = HotReloadAdb.Launch(adbPathSetting, device.serial, HotReloadPaths.AndroidPackageName);
            launchStatus = result.Succeeded ? "Launch requested on " + device.serial : "Failed: " + result.CombinedOutput;
        }
    }
}
