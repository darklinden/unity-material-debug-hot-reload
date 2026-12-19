using System;

namespace MaterialHotReload
{
    [Serializable]
    public sealed class HotReloadSceneManifest
    {
        public string version;
        public string scenePath;
        public string bundle;
        public string sha256;
        public long size;
    }

    public static class HotReloadProtocol
    {
        public const int DefaultPort = 8087;
        public const string SceneManifestPath = "/scene/current.json";
        public const string DefaultSceneManifestUrl = "http://127.0.0.1:8087/scene/current.json";
        public const string DefaultSceneBundleRoute = "/scene/bundles/";
        public const string HealthPath = "/health";
    }
}
