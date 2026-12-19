#if UNITY_EDITOR
using System.Linq;
using Shell.Protector;
using UnityEditor;
using UnityEngine;

#if LILTOON
namespace lilToon
{
    public class ShellProtectorInspector : lilToonInspector
    {
        // Custom properties
        MaterialProperty mipTexture;
        MaterialProperty encryptedTexture0;
        MaterialProperty encryptedTexture1;
        MaterialProperty[] key = new MaterialProperty[16];
        MaterialProperty passwordHash;
        MaterialProperty hashMagic;
        // lilToon loads and draws the properties on every repaint, and each LilToonShaders call reads the settings file.
        ShaderObfuscation obfuscation;
        ShaderSecrets secrets;

        private static bool isShowCustomProperties;
		private static bool showPassword = false;
        private const string shaderName = "ShellProtector";

        protected override void LoadCustomProperties(MaterialProperty[] props, Material material)
        {
            isCustomShader = true;

            // If you want to change rendering modes in the editor, specify the shader here
            ReplaceToCustomShaders();
            isShowRenderMode = !material.shader.name.Contains("Optional");

            // If not, set isShowRenderMode to false
            //isShowRenderMode = false;

            //LoadCustomLanguage("");
            obfuscation ??= LilToonShaders.GetObfuscation();
            ShaderObfuscation obf = obfuscation;
            mipTexture = FindProperty(obf.MipTexture, props, false) ?? FindProperty(ShaderProperties.MipTexture, props, false);
            encryptedTexture0 = FindProperty(obf.EncryptTexture0, props, false) ?? FindProperty(ShaderProperties.EncryptTexture0, props, false);
            encryptedTexture1 = FindProperty(obf.EncryptTexture1, props, false) ?? FindProperty(ShaderProperties.EncryptTexture1, props, false);
            passwordHash = FindProperty(obf.PasswordHash, props, false) ?? FindProperty(ShaderProperties.PasswordHash, props, false);
            hashMagic = FindProperty(obf.HashMagic, props, false) ?? FindProperty(ShaderProperties.HashMagic, props, false);

            for (int i = 0; i < key.Length; ++i)
                key[i] = FindProperty(obf.GetKeyProperty(i), props, false) ?? FindProperty(ShaderProperties.KeyPrefix + i, props, false);
        }

        protected override void DrawCustomProperties(Material material)
        {
            // GUIStyles Name   Description
            // ---------------- ------------------------------------
            // boxOuter         outer box
            // boxInnerHalf     inner box
            // boxInner         inner box without label
            // customBox        box (similar to unity default box)
            // customToggleFont label for box

            isShowCustomProperties = Foldout("ShellProtector", "ShellProtector", isShowCustomProperties);
            if(isShowCustomProperties)
            {
                EditorGUILayout.BeginVertical(boxOuter);
                EditorGUILayout.LabelField(GetLoc("ShellProtector"), customToggleFont);
                EditorGUILayout.BeginVertical(boxInnerHalf);

                if (mipTexture != null)
                    m_MaterialEditor.ShaderProperty(mipTexture, "Mip reference texture");
                if(encryptedTexture0 != null)
                    m_MaterialEditor.ShaderProperty(encryptedTexture0, "Encrypted texture0");
                if (encryptedTexture1 != null)
                    m_MaterialEditor.ShaderProperty(encryptedTexture1, "Encrypted texture1");

                EditorGUILayout.EndVertical();
                EditorGUILayout.EndVertical();
				
                if (passwordHash != null)
                    m_MaterialEditor.ShaderProperty(passwordHash, "Password hash");
                if (hashMagic != null)
                    m_MaterialEditor.ShaderProperty(hashMagic, "Hash Salt");

                showPassword = Foldout("Keys", "Keys", showPassword);
                if (showPassword)
                {
                    for (int i = 0; i < key.Length; ++i)
                    {
                        if (key[i] == null)
                            continue;
                        m_MaterialEditor.ShaderProperty(key[i], "Key" + i);
                    }
                }

                if (hashMagic != null && key.All(k => k != null))
                {
                    ShaderObfuscation obf = obfuscation;
                    byte[] decoded = new byte[16];
                    for (int i = 0; i < 16; ++i)
                        decoded[i] = key[i].name == obf.GetKeyProperty(i) ? obf.DecodeKeyValue(i, key[i].floatValue) : (byte)Mathf.RoundToInt(key[i].floatValue);
                    var hash = KeyGenerator.SimpleHash(decoded, (uint)hashMagic.intValue, secrets ??= LilToonShaders.GetSecrets());
                    EditorGUILayout.LabelField("Password hash", hash.ToString());
                }
            }
        }

        protected override void ReplaceToCustomShaders()
        {
            lts         = Shader.Find(shaderName + "/lilToon");
            ltsc        = Shader.Find("Hidden/" + shaderName + "/Cutout");
            ltst        = Shader.Find("Hidden/" + shaderName + "/Transparent");
            ltsot       = Shader.Find("Hidden/" + shaderName + "/OnePassTransparent");
            ltstt       = Shader.Find("Hidden/" + shaderName + "/TwoPassTransparent");

            ltso        = Shader.Find("Hidden/" + shaderName + "/OpaqueOutline");
            ltsco       = Shader.Find("Hidden/" + shaderName + "/CutoutOutline");
            ltsto       = Shader.Find("Hidden/" + shaderName + "/TransparentOutline");
            ltsoto      = Shader.Find("Hidden/" + shaderName + "/OnePassTransparentOutline");
            ltstto      = Shader.Find("Hidden/" + shaderName + "/TwoPassTransparentOutline");

            ltsoo       = Shader.Find(shaderName + "/[Optional] OutlineOnly/Opaque");
            ltscoo      = Shader.Find(shaderName + "/[Optional] OutlineOnly/Cutout");
            ltstoo      = Shader.Find(shaderName + "/[Optional] OutlineOnly/Transparent");

            ltstess     = Shader.Find("Hidden/" + shaderName + "/Tessellation/Opaque");
            ltstessc    = Shader.Find("Hidden/" + shaderName + "/Tessellation/Cutout");
            ltstesst    = Shader.Find("Hidden/" + shaderName + "/Tessellation/Transparent");
            ltstessot   = Shader.Find("Hidden/" + shaderName + "/Tessellation/OnePassTransparent");
            ltstesstt   = Shader.Find("Hidden/" + shaderName + "/Tessellation/TwoPassTransparent");

            ltstesso    = Shader.Find("Hidden/" + shaderName + "/Tessellation/OpaqueOutline");
            ltstessco   = Shader.Find("Hidden/" + shaderName + "/Tessellation/CutoutOutline");
            ltstessto   = Shader.Find("Hidden/" + shaderName + "/Tessellation/TransparentOutline");
            ltstessoto  = Shader.Find("Hidden/" + shaderName + "/Tessellation/OnePassTransparentOutline");
            ltstesstto  = Shader.Find("Hidden/" + shaderName + "/Tessellation/TwoPassTransparentOutline");

            ltsl        = Shader.Find(shaderName + "/lilToonLite");
            ltslc       = Shader.Find("Hidden/" + shaderName + "/Lite/Cutout");
            ltslt       = Shader.Find("Hidden/" + shaderName + "/Lite/Transparent");
            ltslot      = Shader.Find("Hidden/" + shaderName + "/Lite/OnePassTransparent");
            ltsltt      = Shader.Find("Hidden/" + shaderName + "/Lite/TwoPassTransparent");

            ltslo       = Shader.Find("Hidden/" + shaderName + "/Lite/OpaqueOutline");
            ltslco      = Shader.Find("Hidden/" + shaderName + "/Lite/CutoutOutline");
            ltslto      = Shader.Find("Hidden/" + shaderName + "/Lite/TransparentOutline");
            ltsloto     = Shader.Find("Hidden/" + shaderName + "/Lite/OnePassTransparentOutline");
            ltsltto     = Shader.Find("Hidden/" + shaderName + "/Lite/TwoPassTransparentOutline");

            ltsref      = Shader.Find("Hidden/" + shaderName + "/Refraction");
            ltsrefb     = Shader.Find("Hidden/" + shaderName + "/RefractionBlur");
            ltsfur      = Shader.Find("Hidden/" + shaderName + "/Fur");
            ltsfurc     = Shader.Find("Hidden/" + shaderName + "/FurCutout");
            ltsfurtwo   = Shader.Find("Hidden/" + shaderName + "/FurTwoPass");
            ltsfuro     = Shader.Find(shaderName + "/[Optional] FurOnly/Transparent");
            ltsfuroc    = Shader.Find(shaderName + "/[Optional] FurOnly/Cutout");
            ltsfurotwo  = Shader.Find(shaderName + "/[Optional] FurOnly/TwoPass");
            ltsgem      = Shader.Find("Hidden/" + shaderName + "/Gem");
            ltsfs       = Shader.Find(shaderName + "/[Optional] FakeShadow");

            ltsover     = Shader.Find(shaderName + "/[Optional] Overlay");
            ltsoover    = Shader.Find(shaderName + "/[Optional] OverlayOnePass");
            ltslover    = Shader.Find(shaderName + "/[Optional] LiteOverlay");
            ltsloover   = Shader.Find(shaderName + "/[Optional] LiteOverlayOnePass");

            ltsm        = Shader.Find(shaderName + "/lilToonMulti");
            ltsmo       = Shader.Find("Hidden/" + shaderName + "/MultiOutline");
            ltsmref     = Shader.Find("Hidden/" + shaderName + "/MultiRefraction");
            ltsmfur     = Shader.Find("Hidden/" + shaderName + "/MultiFur");
            ltsmgem     = Shader.Find("Hidden/" + shaderName + "/MultiGem");
        }

        // You can create a menu like this
        /*
        [MenuItem("Assets/TemplateFull/Convert material to custom shader", false, 1100)]
        private static void ConvertMaterialToCustomShaderMenu()
        {
            if(Selection.objects.Length == 0) return;
            TemplateFullInspector inspector = new TemplateFullInspector();
            for(int i = 0; i < Selection.objects.Length; i++)
            {
                if(Selection.objects[i] is Material)
                {
                    inspector.ConvertMaterialToCustomShader((Material)Selection.objects[i]);
                }
            }
        }
        */
    }
}
#endif
#endif
