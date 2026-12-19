#if UNITY_EDITOR
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector
{
    public class PoiyomiInjector : Injector
    {
        public override bool CanHandle(Shader shader)
        {
            return ShaderManager.IsPoiyomi(shader);
        }

        protected override Shader CustomInject(Material mat, string decodeDir, string outputPath, Texture2D tex, bool hasLimTexture = false, bool hasLimTexture2 = false, bool outlineTex = false)
        {
            if (!File.Exists(decodeDir))
            {
                Debug.LogError(decodeDir + " is not exits.");
                return null;
            }

            Shader shader = mat.shader;

            if (!AssetDatabase.IsValidFolder(outputPath))
            {
                AssetDatabase.CreateFolder(Path.GetDirectoryName(outputPath), Path.GetFileName(outputPath));
                AssetDatabase.Refresh();
            }

            string shaderPath = AssetDatabase.GetAssetPath(shader);
            string shaderName = Path.GetFileName(shaderPath);

            string[] files = Directory.GetFiles(Path.GetDirectoryName(shaderPath));
            foreach (string file in files)
            {
                string filename = Path.GetFileName(file);
                if (filename.Contains(".meta"))
                    continue;
                File.Copy(file, Path.Combine(outputPath, filename), true);
            }

            string shaderData = File.ReadAllText(Path.Combine(outputPath, shaderName));
            shaderData = shaderData.Insert(0, "//ShellProtect\n");
            bool decryptVertices = SupportsVertexDecryption(shaderData);

            InsertProperties(ref shaderData, decryptVertices);
            if (shaderData == null)
                return null;

            string declare = Obfuscation.ApplyTextureNames(@"
            UNITY_DECLARE_TEX2D(_MipTex);
            UNITY_DECLARE_TEX2D(_EncryptTex0);
            Texture2D _EncryptTex1;

            float4 _EncryptTex0_TexelSize;
            int ") + Obfuscation.PasswordHash + ";\n";
            const string vertexOut = @"
			struct $1
			{
				int isDecrypted : SHELL0;
				nointerpolation uint shellMeshKey : SHELL1;";

            int version = AssetManager.GetInstance().GetShaderType(shader);
            if(version >= 80)
            {
                // The secrets go in front of every include: whichever include comes first in a pass is the one that counts.
                string emissionDir = Path.Combine(Path.GetDirectoryName(decodeDir), "Emission.cginc").Replace('\\', '/');
                string includeStr = Secrets.ToDefines() + Obfuscation.ToDefines() + string.Format("#include \"{0}\"\n#include \"{1}\"", decodeDir, emissionDir);
                // 11.0 declares _MainTex without a sampler when PROP_MAINTEX is off, so both branches declare the decryption's textures.
                shaderData = Regex.Replace(shaderData, "UNITY_DECLARE_TEX2D(_NOSAMPLER)?\\(_MainTex\\);", "UNITY_DECLARE_TEX2D$1(_MainTex);" + declare);

                shaderData = Regex.Replace(shaderData, "POI2D_SAMPLER_PAN\\((.*?), _MainTex", "POI2D_SAMPLER_PAN($1, " + Obfuscation.MipTexture);
                shaderData = Regex.Replace(shaderData, "UNITY_SAMPLE_TEX2D_SAMPLER_LOD\\((.*?), _MainTex", "UNITY_SAMPLE_TEX2D_SAMPLER_LOD($1, " + Obfuscation.MipTexture);
                shaderData = Regex.Replace(shaderData, "UNITY_SAMPLE_TEX2D_SAMPLER\\((.*?), _MainTex", "UNITY_SAMPLE_TEX2D_SAMPLER($1, " + Obfuscation.MipTexture);
                shaderData = Regex.Replace(shaderData, "float4 frag\\(", includeStr + "\n\t\t\tfloat4 frag(");

                string vertexData = decryptVertices ? "\n\t\t\t\tfloat2 shellVertexData : TEXCOORD6;" : "";
                shaderData = Regex.Replace(shaderData, @"(struct\s+appdata[\r\n]+[ \t]*\{)", "$1\n\t\t\t\tfloat2 shellUvSecret : TEXCOORD7;" + vertexData);
                shaderData = Regex.Replace(shaderData, "struct (VertexOut|v2f)[\r\n]+[ \t]*\\{", string.Format("{0}\r\n{1}", includeStr, vertexOut));
                shaderData = InjectVertexDecryptionState(shaderData, decryptVertices);
				
                string shaderCode = ShaderCodeNoFilter;
                if (Filter == 0)
                    shaderCode = ShaderCodeNoFilter;
                else if (Filter == 1)
                    shaderCode = ShaderCodeBilinear;
                shaderCode = Obfuscation.ApplyTextureNames(shaderCode);

                // Emission.cginc reuses the vertex stage's result instead of hashing the key again per pixel.
                shaderData = Regex.Replace(shaderData, "float4 mainTexture = .*?;", string.Format("_ShellMeshSecret = i.shellMeshKey;\r\nbool isDecrypted = i.isDecrypted == 1;\r\n_ShellDecryptedState = isDecrypted ? 1 : 0;\r\n{0}", shaderCode));
                // 10.0+ declares the rim colors as half4, and 11.0 samples them in ApplySurfaceRimsAtStage, where mainTexture
                // is out of scope. _ShellMainColor is the decrypted main color (0 while locked).
                string rimMainColor = version == 80 ? "float4(poiFragData.baseColor, poiFragData.alpha)" : version >= 100 ? "_ShellMainColor" : "mainTexture";
                if (hasLimTexture)
                    shaderData = Regex.Replace(shaderData, @"\b(float4|half4) rimColor = .*?_RimTex.*?;", "$1 rimColor = " + rimMainColor + ";");
                if (hasLimTexture2)
                    shaderData = Regex.Replace(shaderData, @"\b(float4|half4) rim2Color = .*?_Rim2Tex.*?;", "$1 rim2Color = " + rimMainColor + ";");
                if (outlineTex)
                    shaderData = Regex.Replace(shaderData, @"float4 col = .*?_OutlineTexture.*?\* float4(.*?);", "float4 col = float4(poiFragData.baseColor, poiFragData.alpha) * float4$1;");

                shaderData = EmissionShaderInjector.InjectPoiyomi(shaderData);

            }
            else
            {
                Debug.LogErrorFormat("{0} is unsupported Poiyomi version!", mat.name);
                return null;
            }
            File.WriteAllText(Path.Combine(outputPath, shaderName), shaderData);

            AssetDatabase.Refresh();

            Shader returnShader = AssetDatabase.LoadAssetAtPath(Path.Combine(outputPath, shaderName), typeof(Shader)) as Shader;
            return returnShader;
        }

        // Every pass has to undo the vertex encryption (Vertex.cginc), and only vert gets the code. Triple Outline's
        // poiOutlineLayerVert only checks the layer and calls vert. The tessellated shaders run vert after tessellation, on
        // interpolated vertex data; their vertex function is vertPrePass.
        private static bool SupportsVertexDecryption(string shaderData)
        {
            MatchCollection pragmas = Regex.Matches(shaderData, @"#pragma\s+vertex\s+(\w+)");
            if (pragmas.Count == 0)
                return false;
            foreach (Match pragma in pragmas)
            {
                if (!Regex.IsMatch(pragma.Groups[1].Value, @"^(vert|poiOutlineLayerVert(__\d+)?)$"))
                    return false;
            }
            foreach (Match function in Regex.Matches(shaderData, @"\b(?!return\b)\w+\s+vert\s*\(\s*(\w+)"))
            {
                if (function.Groups[1].Value != "appdata")
                    return false;
            }
            return Regex.IsMatch(shaderData, @"struct\s+appdata[\r\n]+[ \t]*\{");
        }

        private static string InjectVertexDecryptionState(string shaderData, bool decryptVertices)
        {
            // Match a complete vertex function, including nested blocks. Other functions
            // (notably Wrapped lighting's RTWrapFunc) also return a variable named o.
            const string vertexFunction = @"\b(?:VertexOut|v2f)\s+vert\s*\(\s*(?:\#[^\r\n]*\s*)*(\w+)\s+(\w+)[^)]*\)\s*\{
                (?: //[^\r\n]* | /\*[\s\S]*?\*/ | [^{}\/]+ | /(?![/*])
                  | \{ (?<depth>) | \} (?<-depth>) )*
                (?(depth)(?!)) \}";

            string result = Regex.Replace(shaderData, vertexFunction, match =>
            {
                string inputType = match.Groups[1].Value;
                string inputName = match.Groups[2].Value;
                string meshKeyAssign = inputType == "appdata"
                    ? "o.shellMeshKey = ShellPackMeshSecret(" + inputName + ".shellUvSecret);"
                    : "o.shellMeshKey = 0u;";
                return Regex.Replace(match.Value, @"\breturn\s+o\s*;",
                    meshKeyAssign + "\n                _ShellMeshSecret = o.shellMeshKey;\n                o.isDecrypted = IsDecrypted();\n                return o;");
            },
                RegexOptions.IgnorePatternWhitespace);
            if (!decryptVertices)
                return result;

            // Every vert taking appdata, also lil Fur's PoiVertToGeoLilFur vert, whose geometry shader grows the fur from the
            // vertex. First, so everything in the pass reads the decrypted vertex.
            return Regex.Replace(result, @"\b(?!return\b)\w+\s+vert\s*\(\s*appdata\s+(\w+)[^)]*\)\s*\{", match =>
                match.Value + string.Format(
                    "\n                ShellDecryptVertex({0}.vertex, {0}.normal, {0}.tangent, {0}.shellVertexData, {0}.shellUvSecret);", match.Groups[1].Value));
        }

        private void InsertProperties(ref string data, bool decryptVertices)
        {
            data = Regex.Replace(data, "Shader \"(.*?)\"", "Shader \"$1_encrypted\""); //shader name change

            //properties insert
            Match match = Regex.Match(data, "Properties\\W*{");
            if (match.Success)
            {
                int suffixIndex = match.Index + match.Length;
                string properties = Obfuscation.BuildPoiyomiProperties();
                data = data.Insert(suffixIndex, properties + EmissionEncryption.Properties(4) + VertexEncryption.PoiyomiProperty(decryptVertices));
            }
            else
            {
                Debug.LogError("Wrong shader data!");
                data = null;
            }
        }
    }
}
#endif
