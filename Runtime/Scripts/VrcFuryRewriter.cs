#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace Shell.Protector
{
    // Rewrites material, clip and controller references stored inside VRCFury components before VRCFury runs.
    // Necessary for both manual builds (which remove ShellProtector before upload) and NDMF builds (VRCFury's
    // FixMipmapStreamingService can clone unencrypted materials/textures into its temp controller before Optimizing).
    // Uses SerializedObject so this assembly doesn't depend on VRCFury being installed.
    public static class VrcFuryRewriter
    {
        public static void Rewrite(
            GameObject avatar,
            Func<Material, Material> resolveMaterial,
            Func<Material, bool> isEncryptedMaterial,
            Func<AnimationClip, AnimationClip> getWritableClip,
            Action flushClips,
            OutputPaths paths,
            AssetWriter writer,
            ISet<GameObject> swapTargetMeshes)
        {
            if (avatar == null)
                return;

            var duplicatedControllers = new Dictionary<AnimatorController, AnimatorController>();
            var pendingClipIds = new List<(Component component, string idPropertyPath, AnimationClip clip)>();

            foreach (MonoBehaviour component in avatar.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (!IsVrcFuryComponent(component))
                    continue;

                var serialized = new SerializedObject(component);
                SerializedProperty prop = serialized.GetIterator();
                bool changed = false;
                bool enterChildren = true;

                while (prop.Next(enterChildren))
                {
                    enterChildren = prop.propertyType != SerializedPropertyType.String;

                    if (prop.propertyType == SerializedPropertyType.ManagedReference || prop.propertyType == SerializedPropertyType.Generic)
                        CollectMaterialActionTarget(prop, resolveMaterial, isEncryptedMaterial, swapTargetMeshes);

                    if (!IsGuidWrapper(prop, out SerializedProperty objRefProp, out SerializedProperty idProp))
                        continue;

                    enterChildren = false;
                    UnityEngine.Object current = objRefProp.objectReferenceValue ?? LoadByVrcfId(idProp.stringValue);
                    if (current == null)
                        continue;

                    if (current is Material material)
                    {
                        Material replacement = resolveMaterial(material);
                        if (replacement != null && replacement != material)
                        {
                            objRefProp.objectReferenceValue = replacement;
                            idProp.stringValue = FormatVrcfObjectId(replacement);
                            changed = true;
                        }
                    }
                    else if (current is AnimationClip clip)
                    {
                        AnimationClip rewritten = AnimatorManager.ReplaceMaterialsInClip(clip, resolveMaterial, getWritableClip);
                        CollectClipEncryptedTargets(rewritten, component.transform, avatar.transform, isEncryptedMaterial, swapTargetMeshes);
                        if (rewritten != null && rewritten != clip)
                        {
                            objRefProp.objectReferenceValue = rewritten;
                            pendingClipIds.Add((component, idProp.propertyPath, rewritten));
                            changed = true;
                        }
                    }
                    else if (current is AnimatorController controller)
                    {
                        AnimatorController targetController = controller;
                        if (AnimatorManager.HasRewritableMaterial(controller, resolveMaterial))
                        {
                            if (!duplicatedControllers.TryGetValue(controller, out AnimatorController copy))
                            {
                                AnimatorController[] copies = AnimatorManager.DuplicateAnimators(new RuntimeAnimatorController[] { controller }, paths, writer);
                                copy = copies != null && copies.Length > 0 ? copies[0] : null;
                                if (copy != null)
                                {
                                    AnimatorManager.ReplaceMaterials(new[] { copy }, resolveMaterial, getWritableClip);
                                    duplicatedControllers[controller] = copy;
                                }
                            }

                            if (copy != null)
                            {
                                targetController = copy;
                                objRefProp.objectReferenceValue = copy;
                                idProp.stringValue = FormatVrcfObjectId(copy);
                                changed = true;
                            }
                        }

                        foreach (AnimationClip ctrlClip in AnimatorManager.CollectClips(targetController))
                            CollectClipEncryptedTargets(ctrlClip, component.transform, avatar.transform, isEncryptedMaterial, swapTargetMeshes);
                    }
                }

                if (changed)
                {
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(component);
                }
            }

            flushClips?.Invoke();

            // VRCFury's GuidWrapper stores both objRef and a GUID/path id string; populate id after clips become assets.
            foreach (var group in pendingClipIds.GroupBy(entry => entry.component))
            {
                var serialized = new SerializedObject(group.Key);
                bool updated = false;
                foreach (var entry in group)
                {
                    SerializedProperty idProp = serialized.FindProperty(entry.idPropertyPath);
                    if (idProp == null || idProp.propertyType != SerializedPropertyType.String)
                        continue;
                    idProp.stringValue = FormatVrcfObjectId(entry.clip);
                    updated = true;
                }
                if (updated)
                {
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    EditorUtility.SetDirty(group.Key);
                }
            }
        }

        static bool IsVrcFuryComponent(MonoBehaviour component)
        {
            if (component == null)
                return false;
            for (Type type = component.GetType(); type != null; type = type.BaseType)
            {
                if (type.FullName == "VF.Model.VRCFury" || type.FullName == "VF.Component.VRCFuryComponent")
                    return true;
            }
            return false;
        }

        static bool IsGuidWrapper(SerializedProperty prop, out SerializedProperty objRefProp, out SerializedProperty idProp)
        {
            objRefProp = null;
            idProp = null;
            if (prop.propertyType != SerializedPropertyType.Generic || prop.isArray)
                return false;
            SerializedProperty objRef = prop.FindPropertyRelative("objRef");
            SerializedProperty id = prop.FindPropertyRelative("id");
            if (objRef == null || objRef.propertyType != SerializedPropertyType.ObjectReference ||
                id == null || id.propertyType != SerializedPropertyType.String)
                return false;
            objRefProp = objRef;
            idProp = id;
            return true;
        }

        static void CollectMaterialActionTarget(
            SerializedProperty prop,
            Func<Material, Material> resolveMaterial,
            Func<Material, bool> isEncryptedMaterial,
            ISet<GameObject> swapTargetMeshes)
        {
            if (swapTargetMeshes == null)
                return;
            SerializedProperty matProp = prop.FindPropertyRelative("mat");
            if (matProp == null || !IsGuidWrapper(matProp, out SerializedProperty objRefProp, out SerializedProperty idProp))
                return;

            SerializedProperty rendererProp = prop.FindPropertyRelative("renderer");
            SerializedProperty objProp = prop.FindPropertyRelative("obj");
            if (rendererProp == null && objProp == null)
                return;

            Material material = (objRefProp.objectReferenceValue ?? LoadByVrcfId(idProp.stringValue)) as Material;
            if (material == null)
                return;
            Material resolved = resolveMaterial(material) ?? material;
            if (!isEncryptedMaterial(resolved))
                return;

            GameObject target = (rendererProp?.objectReferenceValue as Renderer)?.gameObject
                ?? (objProp?.objectReferenceValue as GameObject);
            if (target != null)
                swapTargetMeshes.Add(target);
        }

        static void CollectClipEncryptedTargets(
            AnimationClip clip,
            Transform componentTransform,
            Transform avatarRoot,
            Func<Material, bool> isEncryptedMaterial,
            ISet<GameObject> swapTargetMeshes)
        {
            if (clip == null || swapTargetMeshes == null)
                return;
            foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
            {
                if (!typeof(Renderer).IsAssignableFrom(binding.type) || !binding.propertyName.StartsWith("m_Materials", StringComparison.Ordinal))
                    continue;
                ObjectReferenceKeyframe[] keys = AnimationUtility.GetObjectReferenceCurve(clip, binding);
                if (keys == null || !keys.Any(k => k.value is Material m && isEncryptedMaterial(m)))
                    continue;

                Transform target = ResolveBindingTarget(binding.path, componentTransform, avatarRoot);
                if (target != null)
                    swapTargetMeshes.Add(target.gameObject);
            }
        }

        static Transform ResolveBindingTarget(string path, Transform componentTransform, Transform avatarRoot)
        {
            if (string.IsNullOrEmpty(path))
                return componentTransform != null && componentTransform.GetComponent<Renderer>() != null ? componentTransform : avatarRoot;
            Transform found = componentTransform != null ? componentTransform.Find(path) : null;
            if (found != null)
                return found;
            return avatarRoot != null ? avatarRoot.Find(path) : null;
        }

        // Matches VF.Utils.VrcfObjectId.ObjectToId.
        public static string FormatVrcfObjectId(UnityEngine.Object obj)
        {
            if (obj == null)
                return "";
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long fileId) || string.IsNullOrEmpty(guid))
                return "";
            bool isMainAsset = AssetDatabase.IsMainAsset(obj);
            string assetPath = AssetDatabase.GetAssetPath(obj);
            string result = isMainAsset ? guid : guid + ":" + fileId;
            if (!string.IsNullOrEmpty(assetPath))
                result += "|" + assetPath.Replace("|", "");
            if (!isMainAsset && !string.IsNullOrEmpty(obj.name))
                result += "|" + obj.name.Replace("|", "");
            return result;
        }

        static UnityEngine.Object LoadByVrcfId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;
            string head = id.Split('|')[0];
            string[] parts = head.Split(':');
            string guid = parts.Length > 0 ? parts[0] : "";
            if (string.IsNullOrEmpty(guid))
                return null;
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path))
                return null;

            long fileId = 0;
            if (parts.Length >= 2)
                long.TryParse(parts[1], out fileId);
            if (fileId == 0)
                return AssetDatabase.LoadMainAssetAtPath(path);

            foreach (UnityEngine.Object asset in AssetDatabase.LoadAllAssetsAtPath(path))
            {
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string assetGuid, out long assetFileId) &&
                    assetGuid == guid && assetFileId == fileId)
                    return asset;
            }
            return AssetDatabase.LoadMainAssetAtPath(path);
        }
    }
}
#endif
