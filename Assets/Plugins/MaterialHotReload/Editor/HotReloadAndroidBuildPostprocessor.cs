using System.IO;
using System.Text;
using System.Xml.Linq;
using UnityEditor;
using UnityEditor.Android;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace MaterialHotReload.EditorTools
{
    public sealed class HotReloadAndroidBuildPostprocessor : IPostGenerateGradleAndroidProject, IPreprocessBuildWithReport, IPostprocessBuildWithReport
    {
        private static readonly XNamespace AndroidNamespace = "http://schemas.android.com/apk/res/android";
        private static bool captured;
        private static bool currentBuildIsDevelopment;

        public int callbackOrder
        {
            get { return 0; }
        }

        public void OnPreprocessBuild(BuildReport report)
        {
            currentBuildIsDevelopment = (report.summary.options & BuildOptions.Development) != 0;
            captured = true;
        }

        public void OnPostprocessBuild(BuildReport report)
        {
            captured = false;
            currentBuildIsDevelopment = false;
        }

        public void OnPostGenerateGradleAndroidProject(string path)
        {
            if (!captured || !currentBuildIsDevelopment)
            {
                return;
            }

            string manifestPath = FindLibraryManifest(path);
            if (manifestPath == null)
            {
                Debug.LogWarning("[MaterialHotReload] Generated Android manifest was not found under " + path);
                return;
            }

            XDocument document = XDocument.Load(manifestPath, LoadOptions.PreserveWhitespace);
            XElement application = document.Root.Element("application");
            if (application == null)
            {
                Debug.LogWarning("[MaterialHotReload] Generated Android manifest has no application element");
                return;
            }

            string moduleMain = Path.GetDirectoryName(manifestPath);
            string xmlDirectory = Path.Combine(moduleMain, "res", "xml");
            Directory.CreateDirectory(xmlDirectory);
            string configPath = Path.Combine(xmlDirectory, "hot_reload_network_security.xml");
            string config = "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<network-security-config>\n  <base-config cleartextTrafficPermitted=\"true\" />\n</network-security-config>\n";
            File.WriteAllText(configPath, config, new UTF8Encoding(false));

            application.SetAttributeValue(AndroidNamespace + "networkSecurityConfig", "@xml/hot_reload_network_security");
            if (!HasInternetPermission(document.Root))
            {
                document.Root.AddFirst(new XElement("uses-permission", new XAttribute(AndroidNamespace + "name", "android.permission.INTERNET")));
            }

            document.Save(manifestPath, SaveOptions.DisableFormatting);
            Debug.Log("[MaterialHotReload] enabled development-only cleartext policy in " + manifestPath);
        }

        private static bool HasInternetPermission(XElement root)
        {
            foreach (XElement permission in root.Elements("uses-permission"))
            {
                XAttribute name = permission.Attribute(AndroidNamespace + "name");
                if (name != null && name.Value == "android.permission.INTERNET")
                {
                    return true;
                }
            }
            return false;
        }

        private static string FindLibraryManifest(string generationRoot)
        {
            string direct = Path.Combine(generationRoot, "src/main/AndroidManifest.xml");
            if (File.Exists(direct))
            {
                return direct;
            }

            string nested = Path.Combine(generationRoot, "unityLibrary/src/main/AndroidManifest.xml");
            if (File.Exists(nested))
            {
                return nested;
            }

            return null;
        }
    }
}
