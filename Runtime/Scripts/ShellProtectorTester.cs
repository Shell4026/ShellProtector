#if UNITY_EDITOR
using UnityEngine;
using UnityEngine.Serialization;
using VRC.SDKBase;

namespace Shell.Protector
{
    public class ShellProtectorTester : MonoBehaviour, IEditorOnly
    {
        [FormerlySerializedAs("lang")]
        public string Language = "eng";
        [FormerlySerializedAs("langIdx")]
        public int LanguageIndex;
        [FormerlySerializedAs("userKeyLength")]
        public int UserKeyLength = 4;

        [FormerlySerializedAs("protector")]
        public ShellProtector Protector;

        // Some swap materials only exist in tool components until the upload build generates FX clips.
        [SerializeField, HideInInspector] internal Material[] generatedMaterials;
        [SerializeField, HideInInspector] internal int buildSyncSize;
        [SerializeField, HideInInspector] internal bool buildBroadcastControl;
        [SerializeField, HideInInspector] internal BuildValidation.ParameterSnapshot buildParameters;

        public void CheckEncryption()
        {
            if (Protector == null)
            {
                Debug.LogWarning("First, you need to set protector");
                return;
            }

            // The materials already hold the fixed key bytes of their build, which change on every build, so only the user key bytes are set.
            byte[] passwordBytes = Protector.GetKeyBytes();
            ShaderObfuscation obfuscation = LilToonShaders.GetObfuscation();

            ApplyKey(transform.root.GetComponentsInChildren<MeshRenderer>(true), passwordBytes, obfuscation, false);
            ApplyKey(transform.root.GetComponentsInChildren<SkinnedMeshRenderer>(true), passwordBytes, obfuscation, false);
        }
        public void ResetEncryption()
        {
            ShaderObfuscation obfuscation = LilToonShaders.GetObfuscation();
            ApplyKey(transform.root.GetComponentsInChildren<MeshRenderer>(true), null, obfuscation, true);
            ApplyKey(transform.root.GetComponentsInChildren<SkinnedMeshRenderer>(true), null, obfuscation, true);
        }

        void ApplyKey<T>(T[] renderers, byte[] passwordBytes, ShaderObfuscation obfuscation, bool reset) where T : Renderer
        {
            if (renderers == null)
                return;
            foreach (var r in renderers)
            {
                var mats = r.sharedMaterials;
                if (mats == null)
                {
                    Debug.LogWarning(r.gameObject.name + ": can't find sharedMaterials");
                    continue;
                }
                foreach (var mat in mats)
                {
                    if (mat == null)
                        continue;
                    if (!mat.name.Contains("_encrypted") && !mat.name.Contains("_duplicated"))
                        continue;
                    for (int i = 16 - UserKeyLength; i < 16; ++i)
                    {
                        string prop = obfuscation.GetKeyProperty(i);
                        if (mat.HasProperty(prop))
                            mat.SetFloat(prop, reset ? 0f : obfuscation.EncodeKeyValue(i, passwordBytes[i]));
                        else if (mat.HasProperty(ShaderProperties.KeyPrefix + i))
                            mat.SetFloat(ShaderProperties.KeyPrefix + i, reset ? 0f : passwordBytes[i]);
                    }
                }
            }
        }
    }
}
#endif
