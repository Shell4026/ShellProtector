#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Shell.Protector
{
    public sealed class OutputPaths
    {
        public const string TexFolder = "Tex";
        public const string MatFolder = "Mat";
        public const string ShaderFolder = "Shader";
        public const string AnimFolder = "Anim";
        public const string MeshFolder = "Mesh";
        const string HistoryFile = "EncryptedHistory.asset";

        readonly Dictionary<Material, string> shaderFolderGuids = new Dictionary<Material, string>();

        public OutputPaths(string root, GameObject avatar)
        {
            Root = Normalize(root);
            AvatarName = Sanitize(avatar != null ? avatar.name : "Avatar");
            Avatar = Combine(Root, AvatarName);
            Tex = Combine(Avatar, TexFolder);
            Mat = Combine(Avatar, MatFolder);
            Shader = Combine(Avatar, ShaderFolder);
            Anim = Combine(Avatar, AnimFolder);
            Mesh = Combine(Avatar, MeshFolder);
        }

        public string Root { get; }
        public string AvatarName { get; }
        public string Avatar { get; }
        public string Tex { get; }
        public string Mat { get; }
        public string Shader { get; }
        public string Anim { get; }
        public string Mesh { get; }
        public OutputFolders Folders { get; private set; }

        //public string MipTexture(int size) => Combine(Tex, "mip_" + size + ".asset");
        public string MipTextureName(int size) => "mip_" + size + ".asset";
        // The full mip chain of a BC7 texture's own size (TextureEncryptManager.GenerateRefMipmap).
        public string MipTextureName(int width, int height) => "mip_" + width + "x" + height + "_full.asset";
        //public string EncryptedTexture(Texture2D texture, int index) => Combine(Tex, BaseName(texture) + "_encrypt" + (index == 0 ? "" : index.ToString()) + ".asset");
        public string EncryptedTextureName(Texture2D texture, int index, int variant = 0) => BaseName(texture) + "_encrypt" + (index == 0 ? "" : index.ToString()) + (variant == 0 ? "" : "_" + variant) + ".asset";
        //public string FallbackTexture(Texture2D texture) => Combine(Tex, BaseName(texture) + "_fallback.asset");
        public string FallbackTextureName(Texture2D texture) => BaseName(texture) + "_fallback.asset";
        //public string EncryptedMaterial(Material material) => Combine(Mat, BaseName(material) + "_encrypted.mat");
        public string EncryptedMaterialName(Material material) => BaseName(material) + "_encrypted.mat";
        //public string DuplicatedMaterial(Material material) => Combine(Mat, BaseName(material) + "_duplicated.mat");
        public string DuplicatedMaterialName(Material material) => BaseName(material) + "_duplicated.mat";
        // Materials with the same name must not share a folder: each injects its own copy of the shader under the same
        // file name. The asset GUID keeps a material's folder the same across builds, so a copy reused from an earlier
        // build stays where it is.
        public string ShaderDirectory(Material material) => Combine(Shader, BaseName(material) + GuidSuffix(material));
        //public string Parameters(string name) => Combine(Avatar, Sanitize(name) + ".asset");
        public string ParametersName(string name) => Sanitize(name) + ".asset";
        public string MenuName(string name) => Sanitize(name) + ".asset";
        //public string Controller(RuntimeAnimatorController controller) => Combine(Anim, BaseName(controller) + "_encrypted.controller");
        public string ControllerName(RuntimeAnimatorController controller) => BaseName(controller) + "_encrypted.controller";
        //public string AnimationClip(AnimationClip clip, string suffix) => Combine(Anim, BaseName(clip) + suffix + ".anim");
        public string AnimationClipName(AnimationClip clip, string suffix) => BaseName(clip) + suffix + ".anim";
        //public string MeshAsset(Mesh mesh) => Combine(Mesh, BaseName(mesh) + ".asset");
        public string MeshAssetName(Mesh mesh) => BaseName(mesh) + ".asset";
        public string History() => HistoryPath(Root);
        public string HistoryName() => HistoryFile;
        public static string HistoryPath(string root) => Combine(Normalize(root), HistoryFile);

        public OutputFolders PrepareFolders(AssetWriter writer, bool deleteExistingChildren)
        {
            string rootGuid = writer.EnsureFolderAndGetGuid(Root);
            string avatarGuid = writer.EnsureFolderAndGetGuid(Avatar);

            if (deleteExistingChildren)
            {
                // Not the shaders: this build may reuse them. DeleteUnusedShaders cleans that folder afterwards.
                writer.DeleteAsset(Anim);
                writer.DeleteAsset(Mat);
                writer.DeleteAsset(Tex);
                writer.DeleteAsset(Mesh);
            }

            Folders = new OutputFolders(
                rootGuid,
                avatarGuid,
                writer.EnsureFolderAndGetGuid(Tex),
                writer.EnsureFolderAndGetGuid(Mat),
                writer.EnsureFolderAndGetGuid(Shader),
                writer.EnsureFolderAndGetGuid(Anim),
                writer.EnsureFolderAndGetGuid(Mesh)
            );
            shaderFolderGuids.Clear();
            return Folders;
        }

        public string EnsureShaderFolder(AssetWriter writer, Material material)
        {
            if (material != null && shaderFolderGuids.TryGetValue(material, out string guid))
                return guid;

            string folderGuid = writer.EnsureFolderAndGetGuid(ShaderDirectory(material));
            // A material that isn't an asset has no GUID, so its folder may already belong to another material.
            if (shaderFolderGuids.ContainsValue(folderGuid))
                folderGuid = writer.EnsureFolderAndGetGuid(writer.UniquePath(ShaderDirectory(material)));
            if (material != null)
                shaderFolderGuids[material] = folderGuid;
            return folderGuid;
        }

        public void DeleteUnusedShaders(AssetWriter writer, IEnumerable<Shader> used)
        {
            var usedFolders = new HashSet<string>(used.Select(FolderOf));
            foreach (string folder in AssetDatabase.GetSubFolders(Shader))
            {
                if (!usedFolders.Contains(folder))
                    writer.DeleteAsset(folder);
            }
        }

        static string FolderOf(Shader shader) => Normalize(Path.GetDirectoryName(AssetDatabase.GetAssetPath(shader)));

        // Keeps the folder of a copy reused in this build from going to another material with the same name.
        public void ClaimShaderFolder(Material material, Shader encryptedShader)
        {
            shaderFolderGuids[material] = AssetDatabase.AssetPathToGUID(FolderOf(encryptedShader));
        }

        static string GuidSuffix(Object asset)
        {
            string guid = asset != null ? AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset)) : "";
            return string.IsNullOrEmpty(guid) ? "" : "_" + guid.Substring(0, 8);
        }

        // The avatar folders under root, which also hold the outputs of older versions (folders named by instance ID).
        public static int CountGeneratedFolders(string root)
        {
            return Directory.Exists(root) ? Directory.GetDirectories(root).Count(IsGeneratedFolder) : 0;
        }

        // Deletes every generated avatar folder under root, and the history that refers to them.
        public static void DeleteGenerated(string root)
        {
            AssetDatabase.DeleteAsset(HistoryPath(root));

            if (!Directory.Exists(root))
            {
                Debug.LogError($"The specified path does not exist: {root}");
                return;
            }

            int deletedCount = 0;
            foreach (string dir in Directory.GetDirectories(root))
            {
                if (!IsGeneratedFolder(dir))
                    continue;
                if (AssetDatabase.DeleteAsset(Normalize(dir)))
                {
                    deletedCount++;
                    Debug.Log($"Deleted folder: {dir}");
                }
                else
                    Debug.LogError($"Failed to delete folder {dir}");
            }

            Debug.Log($"Deletion complete. {deletedCount} folders were deleted.");
        }

        static bool IsGeneratedFolder(string path)
        {
            string normalized = Normalize(path);
            if (Regex.IsMatch(Path.GetFileName(normalized), @"^-*\d+$"))
                return true;

            return AssetDatabase.IsValidFolder(Combine(normalized, TexFolder)) ||
                   AssetDatabase.IsValidFolder(Combine(normalized, MatFolder)) ||
                   AssetDatabase.IsValidFolder(Combine(normalized, ShaderFolder)) ||
                   AssetDatabase.IsValidFolder(Combine(normalized, AnimFolder)) ||
                   AssetDatabase.IsValidFolder(Combine(normalized, MeshFolder));
        }

        public static string Combine(params string[] parts)
        {
            return Normalize(Path.Combine(parts));
        }

        public static string Normalize(string path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/');
        }

        public static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "Asset";

            string cleaned = Regex.Replace(name.Trim(), @"[^\w\- .가-힣ぁ-んァ-ヶ一-龠]", "_");
            cleaned = Regex.Replace(cleaned, @"\s+", "_");
            cleaned = cleaned.Trim('.', '_');
            return string.IsNullOrEmpty(cleaned) ? "Asset" : cleaned;
        }

        static string BaseName(Object asset)
        {
            return Sanitize(asset != null ? asset.name : "Asset");
        }
    }

    public sealed class OutputFolders
    {
        public OutputFolders(string rootGuid, string avatarGuid, string texGuid, string matGuid, string shaderGuid, string animGuid, string meshGuid)
        {
            RootGuid = rootGuid;
            AvatarGuid = avatarGuid;
            TexGuid = texGuid;
            MatGuid = matGuid;
            ShaderGuid = shaderGuid;
            AnimGuid = animGuid;
            MeshGuid = meshGuid;
        }

        public string RootGuid { get; }
        public string AvatarGuid { get; }
        public string TexGuid { get; }
        public string MatGuid { get; }
        public string ShaderGuid { get; }
        public string AnimGuid { get; }
        public string MeshGuid { get; }
    }
}
#endif
