using UnityEngine;

namespace MaterialHotReload
{
    public sealed class SceneReloadProbe : MonoBehaviour
    {
        public float revision = 1f;
        public string note = "baseline";
        public Vector3 focusOffset = new Vector3(0f, 0f, 0f);
    }
}
