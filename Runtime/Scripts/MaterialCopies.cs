#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Shell.Protector
{
    // NDMF tools that run before the encryption (Light Limit Changer, NyaPPu.LightController) put copies of the
    // materials on the avatar. The settings name the originals, so without this a material listed by hand isn't
    // encrypted where the avatar uses it, and the copies lose their options (an inactive material would be encrypted).
    public static class MaterialCopies
    {
        public static MaterialSnapshot Capture(GameObject avatar)
        {
            return new MaterialSnapshot(avatar);
        }

        public static Func<Material, Material> CombineOriginalLookup(GameObject avatar, MaterialSnapshot snapshot, Func<Material, Material> originalOf)
        {
            if (snapshot == null)
                return originalOf;

            Dictionary<Material, Material> inferred = snapshot.InferOriginals(avatar, originalOf);
            if (inferred.Count == 0)
                return originalOf;

            return material =>
            {
                Material registered = originalOf?.Invoke(material);
                if (registered != null && registered != material)
                    return registered;
                return inferred.TryGetValue(material, out Material original) ? original : registered;
            };
        }

        public static void Apply(GameObject avatar, Func<Material, Material> originalOf, BuildSettings settings)
        {
            var copies = new Dictionary<Material, List<Material>>();
            foreach (Material material in AvatarMaterials(avatar))
            {
                Material original = originalOf(material);
                if (original == null || original == material)
                    continue;
                if (!copies.TryGetValue(original, out List<Material> list))
                    copies[original] = list = new List<Material>();
                list.Add(material);
                settings.OriginalMaterials[material] = original;
            }

            // The original stays in the list: a material swap that VRCFury adds later still points at it.
            var materials = new List<Material>();
            foreach (Material material in settings.Materials)
            {
                materials.Add(material);
                if (copies.TryGetValue(material, out List<Material> list))
                    materials.AddRange(list);
            }
            settings.Materials = materials.Distinct().ToList();

            foreach (Material material in settings.Materials)
            {
                if (settings.MaterialOptions.ContainsKey(material))
                    continue;
                Material original = originalOf(material);
                if (original != null && original != material && settings.MaterialOptions.TryGetValue(original, out ShellProtector.MatOption option))
                    settings.MaterialOptions[material] = option;
            }
        }

        // Modular Avatar has merged its animators into the playable layers by then.
        internal static HashSet<Material> AvatarMaterials(GameObject avatar)
        {
            var materials = new HashSet<Material>();
            foreach (Renderer renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                foreach (Material material in renderer.sharedMaterials)
                {
                    if (material != null)
                        materials.Add(material);
                }
            }

            VRCAvatarDescriptor descriptor = avatar.GetComponent<VRCAvatarDescriptor>();
            if (descriptor == null)
                return materials;
            var layers = (descriptor.baseAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>())
                .Concat(descriptor.specialAnimationLayers ?? Array.Empty<VRCAvatarDescriptor.CustomAnimLayer>());
            foreach (AnimationClip clip in layers.Select(l => l.animatorController as AnimatorController).Where(c => c != null).SelectMany(c => c.animationClips).Distinct())
            {
                if (clip == null)
                    continue;
                foreach (EditorCurveBinding binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
                {
                    foreach (ObjectReferenceKeyframe key in AnimationUtility.GetObjectReferenceCurve(clip, binding))
                    {
                        if (key.value is Material material)
                            materials.Add(material);
                    }
                }
            }
            return materials;
        }
    }

    // Snapshots renderer material slots before Generating so copies made without NDMF's ObjectRegistry
    // (such as NyaPPu.LightController or SeeThroughHair) still trace back to their originals.
    public sealed class MaterialSnapshot
    {
        readonly Dictionary<Renderer, Material[]> slots = new Dictionary<Renderer, Material[]>();

        internal MaterialSnapshot(GameObject avatar)
        {
            if (avatar == null)
                return;
            foreach (Renderer renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                Material[] shared = renderer.sharedMaterials;
                if (shared == null || shared.Length == 0)
                    continue;
                slots[renderer] = (Material[])shared.Clone();
            }
        }

        // Only generated (in-memory or sub-asset) materials are inferred as copies; standalone disk assets
        // swapped in by tools like MA MaterialSetter are left alone.
        public Dictionary<Material, Material> InferOriginals(GameObject avatar, Func<Material, Material> originalOf)
        {
            var inferred = new Dictionary<Material, Material>();
            if (avatar == null)
                return inferred;

            foreach (KeyValuePair<Renderer, Material[]> entry in slots)
            {
                Renderer renderer = entry.Key;
                if (renderer == null)
                    continue;
                Material[] before = entry.Value;
                Material[] after = renderer.sharedMaterials;
                if (after == null)
                    continue;

                int count = Math.Min(before.Length, after.Length);
                for (int i = 0; i < count; ++i)
                {
                    Material original = before[i];
                    Material current = after[i];
                    if (original == null || current == null || original == current)
                        continue;
                    if (inferred.ContainsKey(current))
                        continue;
                    if (!IsGeneratedCopy(current))
                        continue;

                    Material registered = originalOf?.Invoke(current);
                    if (registered != null && registered != current)
                        continue;

                    Material resolvedOriginal = originalOf?.Invoke(original);
                    inferred[current] = resolvedOriginal != null ? resolvedOriginal : original;
                }
            }
            return inferred;
        }

        static bool IsGeneratedCopy(Material material)
        {
            string path = AssetDatabase.GetAssetPath(material);
            return string.IsNullOrEmpty(path) || !AssetDatabase.IsMainAsset(material);
        }
    }
}
#endif
