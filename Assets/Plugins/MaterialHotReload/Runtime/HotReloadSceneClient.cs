using System;
using System.Collections;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.SceneManagement;

namespace MaterialHotReload
{
    public sealed class HotReloadSceneClient : MonoBehaviour
    {
#if DEVELOPMENT_BUILD && !UNITY_EDITOR
        private const float PollIntervalSeconds = 0.1f;
        private string manifestUrl = HotReloadProtocol.DefaultSceneManifestUrl;
        private AssetBundle activeBundle;
        private string activeVersion;
        private string shownVersion;
        private string status = "Waiting for a scene bundle";
        private string lastError;
        private string failedVersion;
        private int failedAttempts;
        private float retryAfter;
        private float retryAt;
        private GUIStyle labelStyle;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Bootstrap()
        {
            Application.runInBackground = true;
            GameObject host = new GameObject("Hot Reload Scene Client");
            DontDestroyOnLoad(host);
            host.AddComponent<HotReloadSceneClient>();
        }

        private void Start()
        {
            StartCoroutine(PollLoop());
        }

        private void OnDestroy()
        {
            if (activeBundle != null)
            {
                activeBundle.Unload(true);
                activeBundle = null;
            }
        }

        private IEnumerator PollLoop()
        {
            while (true)
            {
                yield return CheckForUpdate();
                yield return new WaitForSecondsRealtime(PollIntervalSeconds);
            }
        }

        private IEnumerator CheckForUpdate()
        {
            if (Time.unscaledTime < retryAt)
            {
                yield break;
            }

            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            long fetchMs = 0;
            long downloadMs = 0;
            long loadMs = 0;
            UnityWebRequest manifestRequest = UnityWebRequest.Get(manifestUrl);
            manifestRequest.timeout = 2;
            yield return manifestRequest.SendWebRequest();
            fetchMs = clock.ElapsedMilliseconds;
            if (manifestRequest.result != UnityWebRequest.Result.Success)
            {
                manifestRequest.Dispose();
                RecordError("Host unavailable; keeping " + DisplayVersion());
                yield break;
            }

            string json = manifestRequest.downloadHandler.text;
            manifestRequest.Dispose();
            HotReloadSceneManifest manifest = null;
            try
            {
                manifest = JsonUtility.FromJson<HotReloadSceneManifest>(json);
            }
            catch (Exception exception)
            {
                RecordError("Invalid scene manifest: " + exception.Message);
                yield break;
            }

            if (!IsValid(manifest))
            {
                RecordError("Scene manifest is missing required fields");
                yield break;
            }

            if (string.Equals(manifest.version, activeVersion, StringComparison.Ordinal))
            {
                if (lastError != null)
                {
                    Debug.Log("[HotReloadScene] host reachable, active " + ShortVersion(activeVersion));
                }
                status = "Live";
                lastError = null;
                failedVersion = null;
                failedAttempts = 0;
                retryAt = 0f;
                yield break;
            }

            if (string.Equals(manifest.version, failedVersion, StringComparison.Ordinal) && Time.unscaledTime < retryAfter)
            {
                yield break;
            }

            Uri baseUri;
            Uri bundleUri;
            if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out baseUri) || !Uri.TryCreate(baseUri, manifest.bundle, out bundleUri))
            {
                RecordError("Invalid scene manifest or bundle URL; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            UnityWebRequest bundleRequest = UnityWebRequest.Get(bundleUri.AbsoluteUri);
            bundleRequest.timeout = 30;
            yield return bundleRequest.SendWebRequest();
            downloadMs = clock.ElapsedMilliseconds - fetchMs;
            if (bundleRequest.result != UnityWebRequest.Result.Success)
            {
                bundleRequest.Dispose();
                RecordError("Scene bundle download failed; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            byte[] bytes = bundleRequest.downloadHandler.data;
            bundleRequest.Dispose();
            if (bytes == null || bytes.Length == 0 || bytes.LongLength != manifest.size)
            {
                RecordError("Downloaded scene bundle size does not match the manifest; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            string digest = Sha256(bytes);
            if (!string.Equals(digest, manifest.sha256, StringComparison.OrdinalIgnoreCase))
            {
                RecordError("SHA-256 mismatch; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            long beforeLoad = clock.ElapsedMilliseconds;
            AssetBundle previousBundle = activeBundle;
            activeBundle = null;
            if (activeVersion != null)
            {
                shownVersion = activeVersion;
            }
            activeVersion = null;
            if (previousBundle != null)
            {
                previousBundle.Unload(false);
            }

            AssetBundleCreateRequest createRequest = AssetBundle.LoadFromMemoryAsync(bytes);
            yield return createRequest;
            AssetBundle candidate = createRequest.assetBundle;
            if (candidate == null)
            {
                RecordError("Scene bundle could not be opened; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            string[] scenePaths = candidate.GetAllScenePaths();
            if (scenePaths == null || Array.IndexOf(scenePaths, manifest.scenePath) < 0)
            {
                candidate.Unload(true);
                RecordError("Scene bundle does not contain " + manifest.scenePath + "; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            status = "Loading " + ShortVersion(manifest.version);
            AsyncOperation operation = null;
            try
            {
                operation = SceneManager.LoadSceneAsync(manifest.scenePath, LoadSceneMode.Single);
            }
            catch (Exception exception)
            {
                candidate.Unload(true);
                loadMs = clock.ElapsedMilliseconds - beforeLoad;
                RecordError("Scene load failed: " + exception.Message + "; keeping " + DisplayVersion(), manifest.version);
                Debug.LogWarning("[HotReloadScene] load-failed version=" + ShortVersion(manifest.version) + " loadMs=" + loadMs);
                yield break;
            }

            if (operation == null)
            {
                candidate.Unload(true);
                loadMs = clock.ElapsedMilliseconds - beforeLoad;
                RecordError("Scene load could not start; keeping " + DisplayVersion(), manifest.version);
                yield break;
            }

            while (!operation.isDone)
            {
                yield return null;
            }

            loadMs = clock.ElapsedMilliseconds - beforeLoad;
            string loadedPath = SceneManager.GetActiveScene().path;
            if (!string.Equals(loadedPath, manifest.scenePath, StringComparison.Ordinal))
            {
                activeBundle = candidate;
                RecordError("Loaded scene path was " + loadedPath + " instead of " + manifest.scenePath, manifest.version);
                yield break;
            }

            activeBundle = candidate;
            activeVersion = manifest.version;
            shownVersion = activeVersion;
            status = "Live";
            lastError = null;
            failedVersion = null;
            failedAttempts = 0;
            retryAt = 0f;
            string sceneDigest;
            int objectCount;
            SummarizeActiveScene(out sceneDigest, out objectCount);
            Debug.Log("[HotReloadScene] applied " + ShortVersion(activeVersion) + " scene=" + loadedPath + " digest=" + sceneDigest + " objects=" + objectCount + " fetchMs=" + fetchMs + " downloadMs=" + downloadMs + " loadMs=" + loadMs + " totalMs=" + clock.ElapsedMilliseconds);
        }

        private static void SummarizeActiveScene(out string digest, out int objectCount)
        {
            StringBuilder builder = new StringBuilder();
            builder.Append("scene:").Append(SceneManager.GetActiveScene().path);
            objectCount = 0;
            GameObject[] roots = SceneManager.GetActiveScene().GetRootGameObjects();
            foreach (GameObject root in roots)
            {
                AppendObject(builder, root.transform, ref objectCount);
            }
            string full = Sha256(Encoding.UTF8.GetBytes(builder.ToString()));
            digest = full.Substring(0, 16);
        }

        private static void AppendObject(StringBuilder builder, Transform transform, ref int objectCount)
        {
            GameObject gameObject = transform.gameObject;
            objectCount++;
            builder.Append("\nobject:").Append(gameObject.name).Append(':').Append(gameObject.activeSelf).Append(':').Append(gameObject.layer).Append(':').Append(gameObject.tag);
            AppendVector(builder, "p", transform.localPosition);
            AppendVector(builder, "r", transform.localEulerAngles);
            AppendVector(builder, "s", transform.localScale);
            Component[] components = gameObject.GetComponents<Component>();
            foreach (Component component in components)
            {
                if (component == null)
                {
                    builder.Append("|missing");
                    continue;
                }
                builder.Append('|').Append(component.GetType().FullName);
                Renderer renderer = component as Renderer;
                if (renderer != null)
                {
                    builder.Append(':').Append(renderer.enabled);
                    Material[] materials = renderer.sharedMaterials;
                    for (int index = 0; index < materials.Length; index++)
                    {
                        Material material = materials[index];
                        builder.Append("|material:");
                        if (material == null)
                        {
                            builder.Append("null");
                            continue;
                        }
                        builder.Append(material.name).Append('@').Append(material.shader == null ? "noshader" : material.shader.name);
                        if (material.HasProperty("_Color"))
                        {
                            AppendColor(builder, material.GetColor("_Color"));
                        }
                        if (material.HasProperty("_Metallic"))
                        {
                            AppendFloat(builder, material.GetFloat("_Metallic"));
                        }
                        if (material.HasProperty("_Glossiness"))
                        {
                            AppendFloat(builder, material.GetFloat("_Glossiness"));
                        }
                        if (material.HasProperty("_MainTex"))
                        {
                            Texture texture = material.GetTexture("_MainTex");
                            builder.Append(':').Append(texture == null ? "null" : texture.name);
                        }
                    }
                }
                Camera camera = component as Camera;
                if (camera != null)
                {
                    builder.Append(':').Append(camera.enabled).Append(':').Append(camera.clearFlags).Append(':').Append(camera.orthographic);
                    AppendFloat(builder, camera.fieldOfView);
                    AppendFloat(builder, camera.orthographicSize);
                    AppendFloat(builder, camera.depth);
                    AppendColor(builder, camera.backgroundColor);
                }
                Light light = component as Light;
                if (light != null)
                {
                    builder.Append(':').Append(light.enabled).Append(':').Append(light.type).Append(':').Append(light.shadows);
                    AppendFloat(builder, light.intensity);
                    AppendFloat(builder, light.range);
                    AppendFloat(builder, light.spotAngle);
                    AppendColor(builder, light.color);
                }
                MeshFilter filter = component as MeshFilter;
                if (filter != null)
                {
                    builder.Append(':').Append(filter.sharedMesh == null ? "null" : filter.sharedMesh.name);
                }
                MonoBehaviour behaviour = component as MonoBehaviour;
                if (behaviour != null)
                {
                    builder.Append(':').Append(behaviour.enabled).Append(':').Append(JsonUtility.ToJson(behaviour));
                }
            }
            for (int index = 0; index < transform.childCount; index++)
            {
                AppendObject(builder, transform.GetChild(index), ref objectCount);
            }
        }

        private static void AppendVector(StringBuilder builder, string label, Vector3 value)
        {
            builder.Append(':').Append(label).Append('(');
            AppendFloat(builder, value.x);
            AppendFloat(builder, value.y);
            AppendFloat(builder, value.z);
            builder.Append(')');
        }

        private static void AppendColor(StringBuilder builder, Color value)
        {
            builder.Append(':');
            AppendFloat(builder, value.r);
            AppendFloat(builder, value.g);
            AppendFloat(builder, value.b);
            AppendFloat(builder, value.a);
        }

        private static void AppendFloat(StringBuilder builder, float value)
        {
            builder.Append(',');
            builder.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        private static bool IsValid(HotReloadSceneManifest manifest)
        {
            if (manifest == null || string.IsNullOrEmpty(manifest.version) || string.IsNullOrEmpty(manifest.scenePath) || string.IsNullOrEmpty(manifest.bundle) || string.IsNullOrEmpty(manifest.sha256) || manifest.size <= 0)
            {
                return false;
            }

            if (!IsLowerHexDigest(manifest.version) || !string.Equals(manifest.version, manifest.sha256, StringComparison.OrdinalIgnoreCase) || !IsLowerHexDigest(manifest.sha256))
            {
                return false;
            }

            return manifest.scenePath.StartsWith("Assets/", StringComparison.Ordinal) && manifest.scenePath.EndsWith(".unity", StringComparison.Ordinal);
        }

        private static bool IsLowerHexDigest(string value)
        {
            if (value == null || value.Length != 64)
            {
                return false;
            }

            foreach (char character in value)
            {
                bool digit = character >= '0' && character <= '9';
                bool letter = character >= 'a' && character <= 'f';
                if (!digit && !letter)
                {
                    return false;
                }
            }

            return true;
        }

        private void RecordError(string message, string version = null)
        {
            status = "Waiting for update";
            if (!string.Equals(lastError, message, StringComparison.Ordinal))
            {
                Debug.LogWarning("[HotReloadScene] " + message);
            }
            lastError = message;
            if (version != null)
            {
                if (!string.Equals(failedVersion, version, StringComparison.Ordinal))
                {
                    failedVersion = version;
                    failedAttempts = 0;
                }
                failedAttempts++;
                float delay = Mathf.Min(5f, 0.5f * Mathf.Pow(2f, failedAttempts - 1));
                retryAfter = Time.unscaledTime + delay;
            }
            else
            {
                retryAt = Time.unscaledTime + 0.5f;
            }
        }

        private string DisplayVersion()
        {
            return shownVersion == null ? "initial scene" : ShortVersion(shownVersion);
        }

        private static string ShortVersion(string version)
        {
            return version.Substring(0, Math.Min(12, version.Length));
        }

        private static string Sha256(byte[] bytes)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] digest = sha.ComputeHash(bytes);
                return BitConverter.ToString(digest).Replace("-", string.Empty).ToLowerInvariant();
            }
        }

        private void OnGUI()
        {
            if (labelStyle == null)
            {
                labelStyle = new GUIStyle(GUI.skin.label);
                labelStyle.fontSize = Math.Max(18, Screen.width / 26);
                labelStyle.normal.textColor = Color.white;
                labelStyle.wordWrap = true;
            }

            float width = Screen.width - Screen.width * 0.1f;
            Rect area = new Rect(Screen.width * 0.05f, Screen.height * 0.035f, width, Screen.height * 0.24f);
            GUI.Box(area, GUIContent.none);
            GUILayout.BeginArea(new Rect(area.x + 16f, area.y + 12f, area.width - 32f, area.height - 24f));
            GUILayout.Label("Scene Hot Reload", labelStyle);
            GUILayout.Label("Version: " + ShortVersion(shownVersion ?? "initial"), labelStyle);
            GUILayout.Label("State: " + status, labelStyle);
            if (!string.IsNullOrEmpty(lastError))
            {
                GUILayout.Label(lastError, labelStyle);
            }
            GUILayout.EndArea();
        }
#endif
    }
}
